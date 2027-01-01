using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Glsl;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>宣言と式の形が成り立っているかを検査する (CF0404 / HL0211 / CF0510)。</summary>
/// <remarks>
/// <para>
/// どれも「書かれた数どうしが合っているか」を見るだけで、
/// 型の推論も構成の条件も要らない。
/// </para>
/// <para>
/// 数字で書かれている場合だけ判定する。
/// 添字も配列の長さもマクロや変数で書けるが、
/// その場合の値はここでは分からない。
/// </para>
/// </remarks>
internal sealed class DeclarationSyntaxAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesGlsl => true;

    /// <inheritdoc/>
    protected override bool AnalyzesGodot => true;



    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    protected override bool AnalyzesWgsl => true;

    /// <summary>レジスタを指定する修飾の名前。</summary>
    private const string RegisterAnnotation = "register";

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        HlslRuleDescriptors.ConstructorArgumentMismatch,
        HlslRuleDescriptors.DuplicateRegister,
        HlslRuleDescriptors.ArrayIndexOutOfBounds,
        HlslRuleDescriptors.LiteralTruncated,
        Slang.SlangRuleDescriptors.RemovedDeclaration,
    ];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 同じコードが Pass ごとに解析されるため、同じ位置を重ねて報告しない。
        ReportedLocations reported = new();

        // レジスタは宣言をまたいで衝突する。コードブロックごとに 1 つの表を持つ。
        // 別の Pass は別々にコンパイルされるので、そこで同じ番号を使っても衝突しない。
        Dictionary<(int Start, string? Kernel), Dictionary<string, List<RegisterOwner>>> registers = [];
        Dictionary<(int Start, string? Kernel), ImmutableArray<HashSet<string>>> used = [];

        // 報告できるのは利用者が書いたコードだけである。
        // 展開後の木の大半はヘッダで、そこを歩いても 1 件も見つからない。
        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (!compilation.IsReportable(node))
            {
                continue;
            }

            switch (node)
            {
                case InvocationExpressionSyntax invocation:
                    AnalyzeConstructor(context, compilation, compilation.GetExpressionTypeBinder(program), invocation, compilation.IsGlsl, compilation.IsSlang, reported, compilation.GetConditionMap);
                    break;

                // HLSL の添字は IndexRangeAnalyzer が検査する。
                case ElementAccessExpressionSyntax access when program.Tree.Language is not HlslLanguageOptions:
                    AnalyzeIndex(context, compilation, program, compilation.GetExpressionTypeBinder(program), access, reported);
                    break;

                // GLSL の 64 ビットの整数のリテラル (1l / 1ul、GL_ARB_gpu_shader_int64) は 32 ビットに収める必要が無い。
                // Godot は 32 ビットに収まらないリテラルを何も言わずに通す (Godot 4.7.2 で確かめた) ので、報告しない。
                // Slang は 32 ビットに収まらない整数のリテラルを 64 ビットの整数にする (slangc 2026.19。0x1122334455667788、9223372036854775807) ので、報告しない。
                // WGSL の型を書かない整数は 64 ビットまで持てる (AbstractInt)。範囲の検査は WGSL の規則として別に行う。
                // DXC は整数のリテラルを 64 ビットの値として扱い、32 ビット以下の整数の型へ変換するときだけ切り捨てる (DXC 1.10 で確かめた)。
                case LiteralExpressionSyntax literal
                    when !compilation.IsGodot && !compilation.IsSlang && !compilation.IsWgsl
                         && !(program.Tree.Language is GlslLanguageOptions
                              && compilation.TypeSystem.ForTree(program.Tree).GetLiteralTypeName(literal.Token) is "int64_t" or "uint64_t")
                         && !(program.Tree.Language is HlslLanguageOptions { Dialects: var dialects }
                              && dialects.All(d => d.Compiler == HlslCompiler.Dxc)
                              && !IsNarrowedToInt32(literal, compilation.GetExpressionTypeBinder(program))):
                    AnalyzeLiteral(context, literal, reported);
                    break;

                case VariableDeclarationSyntax declaration:
                    AnalyzeRegisters(
                        context,
                        compilation,
                        program,
                        declaration,
                        [.. declaration.Variables.Select(v => (v.Name, v.Semantics, (IReadOnlyCollection<string>)[v.Name]))],
                        GetOrAdd(registers, program.BlockKey, static () => new(StringComparer.OrdinalIgnoreCase)),
                        () => GetOrAdd(used, program.BlockKey, () => CollectUsedNames(compilation, program)),
                        reported);
                    break;

                case ConstantBufferDeclarationSyntax buffer when !compilation.IsSlang:
                    AnalyzeRegisters(
                        context,
                        compilation,
                        program,
                        buffer,
                        [(buffer.Name, buffer.Semantics, [.. buffer.Fields.SelectMany(f => f.Variables).Select(v => v.Name)])],
                        GetOrAdd(registers, program.BlockKey, static () => new(StringComparer.OrdinalIgnoreCase)),
                        () => GetOrAdd(used, program.BlockKey, () => CollectUsedNames(compilation, program)),
                        reported);
                    break;

                default:
                    break;
            }
        }
    }

    /// <summary>数値型のコンストラクタに渡した引数の成分数を検査する。</summary>
    /// <remarks>
    /// HLSL は、引数の数によらず成分数の一致が必要になる。ほかの言語は、単一引数ではスカラーの複製や余分な成分の切り捨てを許す。
    /// 複数引数は成分数の一致が必要だが、GLSL は最後の引数の一部を捨てられる。
    /// GLSL では行列から異なる大きさの行列へ変換でき、足りない成分は単位行列から補う。診断は glslang と同じ閉じ括弧に付ける。
    /// 引数の型が構成で異なる場合は <see cref="FindInvalidConfiguration"/> で構成ごとに数える。
    /// </remarks>
    private static void AnalyzeConstructor(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        bool glsl,
        bool slang,
        ReportedLocations reported,
        Func<ConditionMap> conditions)
    {
        // WGSL の型を作る名前 (vec4(1, 2, 3)) も、成分の数は名前で決まる。
        if (invocation.TargetName is not { } name
            || !(binder.TypeSystem.TryDescribeNumeric(name, out ShaderNumericShape shape)
                 || (binder.TypeSystem is WgslTypeSystem && WgslTypeSystem.TryDescribeGenerator(name, out shape))))
        {
            return;
        }

        int required = shape.Rows * shape.Columns;
        ImmutableArray<ExpressionSyntax> arguments = invocation.ArgumentArray;

        if (arguments.IsEmpty)
        {
            return;
        }

        string note = string.Empty;
        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);

        int? counted = CountComponents(binder, arguments, evaluator);

        // HLSL では、配列と構造体の中身も成分として数える。
        if (counted is null && binder.TypeSystem is HlslTypeSystem)
        {
            HlslAggregateTypes types = new(compilation, binder.Program);
            counted = arguments.Aggregate((int?)0, (total, argument) => total + (argument is LiteralExpressionSyntax ? 1 : types.CountComponents(argument)));
        }

        if (counted is not { } written)
        {
            // 引数の型が構成によって変わる場合は (条件ごとに違う型で宣言した変数を渡す)、構成ごとに数える。
            if (FindInvalidConfiguration(binder, conditions(), invocation, shape, arguments) is not { } invalid)
            {
                return;
            }

            (written, note, evaluator) = invalid;
        }
        else if (IsValidConstructor(binder, shape, arguments, written, evaluator))
        {
            return;
        }

        // Slang は、2 つ以上渡して足りない形のうち、ベクトルを含むもの (float4(v.xy, 1)) を非推奨の警告にとどめる (slangc 2026.19 の E31200)。
        // スカラーだけのもの (float4(1, 2, 3)) は、呼び出しが曖昧になるので誤りである。
        bool deprecated = slang
                          && shape.Kind == ShaderNumericKind.Vector
                          && arguments.Length > 1
                          && written < required
                          && arguments.Any(a => CountComponents(binder, [a], evaluator) is > 1);

        if (slang && shape.Kind == ShaderNumericKind.Matrix && arguments.Length > 1 && note.Length == 0)
        {
            note = $"行列は、{shape.Columns} 成分の行を {shape.Rows} 個か、スカラーを {required} 個渡して作成します。";
        }

        if ((glsl ? invocation.CloseParen.GetLocation() : invocation.GetLocation()) is not { } location || !reported.Add(location))
        {
            return;
        }

        // 言語のバージョンが 2026 (#language slang 2026) なら、この形は取り除かれている (slangc 2026.19 の E31207)。
        if (deprecated && Slang.SlangLanguageVersion.Of(compilation, invocation) >= 2026)
        {
            context.ReportDiagnostic(Diagnostic.Create(Slang.SlangRuleDescriptors.RemovedDeclaration, location,
                $"{name} の作成で、ベクトルを含んで成分が不足している形 (成分は {written} 個で、{required} 個が必要です) は、言語のバージョン 2026 で取り除かれています。不足している成分を書いてください。"));
            return;
        }

        Diagnostic diagnostic = Diagnostic.Create(
            HlslRuleDescriptors.ConstructorArgumentMismatch,
            location,
            name,
            required,
            written,
            note);
        context.ReportDiagnostic(deprecated ? diagnostic.WithSeverity(DiagnosticSeverity.Warning) : diagnostic);
    }

    /// <summary>渡した成分の数が、作る型に合っているかを判定する。</summary>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="shape">作る型の形。</param>
    /// <param name="arguments">引数。</param>
    /// <param name="written">渡した成分の数。</param>
    /// <param name="evaluator">引数の型を求める評価器。</param>
    /// <returns>合っていれば <see langword="true"/>。</returns>
    private static bool IsValidConstructor(
        ExpressionTypeBinder binder,
        ShaderNumericShape shape,
        ImmutableArray<ExpressionSyntax> arguments,
        int written,
        ExpressionTypeEvaluator evaluator)
    {
        int required = shape.Rows * shape.Columns;

        // HLSL は、1 つだけ渡す形でも複製と切り捨てをしない (DXC 1.10 と FXC 10.1)。
        if (binder.TypeSystem is HlslTypeSystem)
        {
            return written == required;
        }

        // Slang では、1 つの値からの作成は型変換と同じ規則になる。
        if (binder.TypeSystem is SlangTypeSystem && arguments.Length == 1)
        {
            return evaluator.Evaluate(arguments[0]) is not { } type || !binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape source)
                   || Slang.SlangShapeConversion.IsConvertible(source, shape) is not false;
        }

        if (binder.TypeSystem is SlangTypeSystem && shape.Kind == ShaderNumericKind.Matrix)
        {
            ShaderNumericShape[] sources = [.. arguments.Select(a => binder.TypeSystem.TryDescribeNumeric(a is LiteralExpressionSyntax ? "int" : evaluator.Evaluate(a), out ShaderNumericShape source) ? source : default)];
            return Slang.SlangMatrixConstruction.Accepts(shape, sources) is not false;
        }

        // ほかの言語では、1 つだけ渡す形は、複製も切り捨ても許される。
        return arguments.Length == 1
            ? written == 1 || written >= required || IsMatrixFromMatrix(binder, shape, arguments[0], evaluator)
            : binder.TypeSystem.ConstructorsDropExtraComponents
                ? written >= required && CountComponents(binder, [arguments[^1]], evaluator) is { } last && written - last < required
                : written == required;
    }

    /// <summary>引数の型が構成によって変わる呼び出しで、成分の数が合わない構成を探す。</summary>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="invocation">呼び出し。</param>
    /// <param name="shape">作る型の形。</param>
    /// <param name="arguments">引数。</param>
    /// <returns>合わない構成での成分の数と、その構成を示す文と、その構成の評価器。どの構成でも合っていれば <see langword="null"/>。</returns>
    /// <remarks>
    /// <code>
    /// #ifdef _HIGH_PRECISION
    /// #define PRECISE_VECTOR float3
    /// #else
    /// #define PRECISE_VECTOR float2
    /// #endif
    /// PRECISE_VECTOR v = 0;   // 定義ごとに複製され、v は構成によって float3 か float2 になる
    /// return half4(v, 1);     // _LOW_PRECISION では 2 + 1 で不足する
    /// </code>
    /// 仮定は、すべての引数をまとめて立てる。引数ごとに立てると、同時には成り立たない型の組で数えてしまう。
    /// </remarks>
    private static (int Written, string Note, ExpressionTypeEvaluator Evaluator)? FindInvalidConfiguration(
        ExpressionTypeBinder binder,
        ConditionMap conditions,
        InvocationExpressionSyntax invocation,
        ShaderNumericShape shape,
        ImmutableArray<ExpressionSyntax> arguments)
    {
        foreach (SymbolCondition assumption in binder.EnumerateAssumptions(invocation, arguments, conditions))
        {
            ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation, assumption, conditions);

            if (CountComponents(binder, arguments, evaluator) is not { } written
                || IsValidConstructor(binder, shape, arguments, written, evaluator))
            {
                continue;
            }

            string types = string.Join(", ", arguments.Select(a => a is LiteralExpressionSyntax ? "リテラル" : evaluator.Evaluate(a)));

            return (written, assumption.IsAlways ? string.Empty : $"構成：{assumption} のとき、引数の型は {types} です。", evaluator);
        }

        return null;
    }

    /// <summary>行列を、行列 1 つから作っているか (GLSL)。</summary>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="shape">作る型の形。</param>
    /// <param name="argument">引数。</param>
    /// <param name="evaluator">引数の型を求める評価器。</param>
    /// <returns>GLSL で、作る型も引数も行列なら <see langword="true"/>。</returns>
    private static bool IsMatrixFromMatrix(ExpressionTypeBinder binder, ShaderNumericShape shape, ExpressionSyntax argument, ExpressionTypeEvaluator evaluator)
        => binder.TypeSystem.ConstructorsDropExtraComponents
           && shape.Kind == ShaderNumericKind.Matrix
           && binder.TypeSystem.TryDescribeNumeric(evaluator.Evaluate(argument), out ShaderNumericShape value)
           && value.Kind == ShaderNumericKind.Matrix;

    /// <summary>引数に書かれた成分の個数を数える。</summary>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="arguments">対象の引数。</param>
    /// <param name="evaluator">引数の型を求める評価器。</param>
    /// <returns>個数。1 つでも型が分からない引数があれば <see langword="null"/>。</returns>
    private static int? CountComponents(
        ExpressionTypeBinder binder,
        ImmutableArray<ExpressionSyntax> arguments,
        ExpressionTypeEvaluator evaluator)
    {
        int total = 0;

        foreach (ExpressionSyntax argument in arguments)
        {
            if (argument is LiteralExpressionSyntax)
            {
                total++;
                continue;
            }

            if (!binder.TypeSystem.TryDescribeNumeric(evaluator.Evaluate(argument), out ShaderNumericShape shape))
            {
                return null;
            }

            total += shape.Rows * shape.Columns;
        }

        return total;
    }

    /// <summary>リテラルが、32 ビット以下の整数の型の変数・構築子・型変換・代入へそのまま渡されるか。</summary>
    /// <param name="literal">リテラル。</param>
    /// <param name="binder">式の型を求める。</param>
    /// <returns>受け取る側の型が 32 ビット以下の整数と分かれば <see langword="true"/>。</returns>
    /// <remarks>
    /// DXC はリテラルどうしの演算 (<c>0x100000000 &gt;&gt; 4</c>) も 64 ビットで計算するので、演算の中のリテラルは対象にしない。
    /// 関数の引数など、受け取る側の型をここで求めないものも対象にしない。
    /// </remarks>
    private static bool IsNarrowedToInt32(LiteralExpressionSyntax literal, ExpressionTypeBinder binder)
    {
        Shaderlyn.Core.Syntax.SyntaxNode node = literal;

        while (node.Parent is ParenthesizedExpressionSyntax or PrefixUnaryExpressionSyntax)
        {
            node = node.Parent;
        }

        string? target = node.Parent switch
        {
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } declarator when declarator.Initializer == node => declaration.Type.Name,
            AssignmentExpressionSyntax assignment when assignment.Right == node => binder.GetEvaluatorFor(assignment).Evaluate(assignment.Left),
            CastExpressionSyntax cast => cast.Type.Name,
            InvocationExpressionSyntax { Target: IdentifierExpressionSyntax callee } => callee.Name,
            _ => null,
        };

        return binder.TypeSystem.TryDescribeNumeric(target, out ShaderNumericShape shape)
               && shape.BaseName is "int" or "uint" or "dword" or "bool" or "min16int" or "min16uint" or "min12int"
                   or "int16_t" or "uint16_t" or "int32_t" or "uint32_t";
    }

    /// <summary>整数のリテラルが 32 ビットに収まっているかを検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="literal">検査するリテラル。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>浮動小数のリテラルは対象にしない。桁が多くても精度が落ちるだけで、上位の桁が捨てられるわけではない。</remarks>
    private static void AnalyzeLiteral(
        SyntaxTreeAnalysisContext context,
        LiteralExpressionSyntax literal,
        ReportedLocations reported)
    {
        if (literal.Token.Kind != ShaderSyntaxKind.NumericLiteralToken
            || !IsTruncatedInteger(literal.Token)
            || literal.GetLocation() is not { } location
            || !reported.Add(location))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.LiteralTruncated, location, literal.Token.Text));
    }

    /// <summary>整数のリテラルが 32 ビットに収まらないかを判定する。</summary>
    /// <param name="token">リテラルのトークン。</param>
    /// <returns>収まらないなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 表記の見分けは <see cref="ShaderLiteral"/> に任せる。
    /// 8 進か 16 進かの判定を書き写すと、片方だけが直されて食い違う。
    /// ここに残すのは「何桁を超えたら収まらないか」という、このルール固有の判断だけである。
    /// </para>
    /// <para>
    /// 浮動小数は対象にしない。桁が多くても精度が落ちるだけである。
    /// 読み取れない形は「収まっている」に倒す。
    /// </para>
    /// </remarks>
    private static bool IsTruncatedInteger(ShaderSyntaxToken token)
    {
        string digits = ShaderLiteral.GetDigits(token);

        switch (ShaderLiteral.GetKind(token))
        {
            case ShaderLiteralKind.Hexadecimal:
                return digits[2..].TrimStart('0').Length > 8;

            case ShaderLiteralKind.Binary:
                return digits[2..].TrimStart('0').Length > 32;

            case ShaderLiteralKind.Octal:
                string octal = digits.TrimStart('0');
                return octal.Length > 11 || (octal.Length == 11 && octal[0] > '3');

            case ShaderLiteralKind.Decimal:
                return !ulong.TryParse(digits, out ulong value) || value > uint.MaxValue;

            default:
                return false;
        }
    }

    /// <summary>配列の添字が範囲に収まっているかを検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">コンパイル。</param>
    /// <param name="program">解析対象のプログラム。</param>
    /// <param name="binder">名前が指す宣言を引く仕組み。</param>
    /// <param name="access">検査する添字の式。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// 配列の長さは、その位置で名前が指している宣言から読む。
    /// 別の関数に同じ名前で長さの違う配列があっても取り違えない。
    /// 名前が何を指すか決められない、または候補の長さが 1 つに決まらないなら報告しない。
    /// </remarks>
    private static void AnalyzeIndex(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        ExpressionTypeBinder binder,
        ElementAccessExpressionSyntax access,
        ReportedLocations reported)
    {
        // 長さと添字は構成ごとに求め、値の組み合わせごとに比較する (条件ごとの定数。ExpressionTypeBinder.GetLiteralValues)。
        if (access.Target is not IdentifierExpressionSyntax target
            || binder.ResolveName(target) is not { Kind: DeclaredNameKind.Local or DeclaredNameKind.Global } resolution
            || binder.GetArrayLengths(resolution) is not { IsEmpty: false } lengths
            || access.Index is not LiteralExpressionSyntax literal
            || binder.GetLiteralValues(literal.Token, access) is not { IsEmpty: false } indexes
            || access.GetLocation() is not { } location
            || reported.Contains(location))
        {
            return;
        }

        // 仮定は添字を書いた位置の条件から始める。その位置で成り立たない値の構成 (#if (RADIX == 8) の中の v[7] を RADIX が 2 の構成で) は判定しない。
        ImmutableArray<SymbolCondition> assumptions = binder.EnumerateValueAssumptions(binder.GetConditionAt(access), [lengths, indexes]);

        foreach (SymbolCondition? assumption in assumptions.IsEmpty ? [null] : assumptions.Select(a => (SymbolCondition?)a))
        {
            if (binder.ValueUnder(lengths, assumption) is { } length
                && binder.ValueUnder(indexes, assumption) is { } index
                && index >= length)
            {
                reported.Add(location);

                if ((compilation.IsSlang ? Slang.SlangLiveCode.SeverityOf(compilation, program, access) : DiagnosticSeverity.Error) is { } severity)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        HlslRuleDescriptors.ArrayIndexOutOfBounds, location, target.Name, (int)length, index, Slang.SlangLiveCode.NoteOf(severity)).WithSeverity(severity));
                }

                return;
            }
        }
    }

    /// <summary>同じレジスタを、1 つのエントリポイントが同一構成で参照する複数のリソースに指定していないか検査する。</summary>
    /// <remarks>
    /// 未使用のリソースはコンパイラが割り当て前に除く。レジスタの種類が異なる場合や、宣言が同時に成立しない場合は衝突しない。
    /// 宣言の条件には展開元の木の構成を含める。条件が不明な組は報告しない。
    /// </remarks>
    private static void AnalyzeRegisters(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        DeclarationSyntax declaration,
        ImmutableArray<(string Name, ImmutableArray<SemanticSyntax> Semantics, IReadOnlyCollection<string> Members)> resources,
        Dictionary<string, List<RegisterOwner>> registers,
        Func<ImmutableArray<HashSet<string>>> usedNames,
        ReportedLocations reported)
    {
        SymbolCondition? present = null;

        // DXC は、関数の外の数値の変数に指定したレジスタの重なりを受け付ける。
        bool ignoresConstants = program.Tree.Language is HlslLanguageOptions && !compilation.IsSlang && HlslCompilerSets.Of(program.Tree.Hlsl()) == HlslCompilerSet.Dxc;

        foreach ((string resource, ImmutableArray<SemanticSyntax> semantics, IReadOnlyCollection<string> members) in resources)
        {
            foreach (SemanticSyntax annotation in semantics)
            {
                if (!string.Equals(annotation.Name, RegisterAnnotation, StringComparison.OrdinalIgnoreCase)
                    || DescribeRegister(annotation) is not { } register
                    || (ignoresConstants && register[0] is 'c' or 'C'))
                {
                    continue;
                }

                present ??= compilation.GetEffectiveCondition(declaration, program)
                    .And(compilation.GetTreeConfiguration(program));

                if (!registers.TryGetValue(register, out List<RegisterOwner>? owners))
                {
                    owners = [];
                    registers[register] = owners;
                }

                // 同じ宣言が Pass ごと・構成ごとに現れる。同じ名前どうしは衝突ではない。
                // 同時に存在しうる、別の名前の宣言だけを衝突とみなす。
                SymbolCondition here = present.Value;
                int conflictIndex = owners.FindIndex(owner =>
                    !string.Equals(owner.Name, resource, StringComparison.Ordinal)
                    && !owner.Condition.IsUnknown
                    && !here.IsUnknown
                    && compilation.GetConditionMap().IsPossible(owner.Condition.And(here))
                    && usedNames().Any(names => owner.Members.Any(names.Contains) && members.Any(names.Contains)));
                RegisterOwner? conflict = conflictIndex >= 0 ? owners[conflictIndex] : null;

                owners.Add(new RegisterOwner(resource, here, members));

                if (conflict is not { } found || compilation.EmitsSpirv()
                    || annotation.GetLocation() is not { } location
                    || !reported.Add(location))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(
                    HlslRuleDescriptors.DuplicateRegister, location, register, found.Name));
            }
        }
    }

    /// <summary>レジスタを使っている宣言 1 つ。</summary>
    /// <param name="Name">変数か定数バッファーの名前。</param>
    /// <param name="Condition">宣言が存在する構成。</param>
    /// <param name="Members">どれかを参照すると、宣言を使用する名前。</param>
    private readonly record struct RegisterOwner(string Name, SymbolCondition Condition, IReadOnlyCollection<string> Members);

    /// <summary>コードブロックのコードが参照する名前を、エントリポイントごとに集める。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">対象のコードブロックの木。</param>
    /// <returns>エントリポイントごとの、同じコードブロックのどれかの構成の木で参照する名前。エントリポイントを特定できない場合は、すべての名前の 1 組。</returns>
    /// <remarks>ヘッダのコードも数える。ヘッダの関数から使われるリソースも割り当てられる。</remarks>
    private static ImmutableArray<HashSet<string>> CollectUsedNames(ShaderCompilation compilation, AnalyzedProgram program)
    {
        Dictionary<string, HashSet<string>> byEntry = new(StringComparer.Ordinal);

        foreach (AnalyzedProgram tree in compilation.Programs.Concat(compilation.SymbolVariants).Where(t => t.BlockKey == program.BlockKey))
        {
            foreach ((string entry, HashSet<string> used) in HlslUsedNames.ByEntryPoint(compilation, tree))
            {
                GetOrAdd(byEntry, entry, static () => new(StringComparer.Ordinal)).UnionWith(used);
            }
        }

        if (byEntry.Count > 0)
        {
            return [.. byEntry.Values];
        }

        HashSet<string> names = new(StringComparer.Ordinal);

        foreach (AnalyzedProgram tree in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            if (tree.BlockKey != program.BlockKey)
            {
                continue;
            }

            foreach (SyntaxNode node in tree.Tree.Root.DescendantNodesAndSelf())
            {
                if (node is IdentifierExpressionSyntax identifier)
                {
                    names.Add(identifier.Name);
                }
            }
        }

        return [names];
    }

    /// <summary>辞書から値を引き、無ければ作って入れる。</summary>
    /// <typeparam name="TKey">鍵の型。</typeparam>
    /// <typeparam name="TValue">値の型。</typeparam>
    /// <param name="dictionary">対象の辞書。</param>
    /// <param name="key">鍵。</param>
    /// <param name="create">値を作る関数。</param>
    /// <returns>引いた値か、作った値。</returns>
    private static TValue GetOrAdd<TKey, TValue>(Dictionary<TKey, TValue> dictionary, TKey key, Func<TValue> create)
        where TKey : notnull
    {
        if (!dictionary.TryGetValue(key, out TValue? value))
        {
            value = create();
            dictionary[key] = value;
        }

        return value;
    }

    /// <summary>レジスタの指定を 1 つの文字列にする。</summary>
    /// <param name="annotation">対象の修飾。</param>
    /// <returns>指定の文字列。読み取れない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <c>register(t0)</c> のように 1 つだけ書かれた形を見る。
    /// 空間の指定を伴う <c>register(t0, space1)</c> は、
    /// 同じ番号でも衝突しないので対象にしない。
    /// </remarks>
    private static string? DescribeRegister(SemanticSyntax annotation)
    {
        ImmutableArray<ShaderSyntaxToken> arguments = annotation.ArgumentTokens;

        // register(space1) は空間だけを決め、番号はコンパイラが割り当てる。番号の衝突ではない。
        return arguments.Length == 1 && arguments[0].Kind == ShaderSyntaxKind.IdentifierToken
               && !arguments[0].Text.StartsWith("space", StringComparison.OrdinalIgnoreCase)
            ? arguments[0].Text
            : null;
    }
}
