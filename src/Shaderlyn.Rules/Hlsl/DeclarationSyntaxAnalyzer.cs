using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Glsl;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

// 宣言と式の形が成り立っているかを検査する (CF0404 / HL0211 / CF0510)。
// どれも「書かれた数どうしが合っているか」を見るだけで、型の推論も構成の条件も要らない。
// 数字で書かれている場合だけ判定する。添字も配列の長さもマクロや変数で書けるが、その場合の値はここでは分からない。
internal sealed class DeclarationSyntaxAnalyzer : SemanticRuleAnalyzer
{
    protected override bool AnalyzesGlsl => true;

    protected override bool AnalyzesGodot => true;



    protected override bool AnalyzesSlang => true;

    protected override bool AnalyzesWgsl => true;

    // レジスタを指定する修飾の名前。
    private const string RegisterAnnotation = "register";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        HlslRuleDescriptors.ConstructorArgumentMismatch,
        HlslRuleDescriptors.DuplicateRegister,
        HlslRuleDescriptors.ArrayIndexOutOfBounds,
        HlslRuleDescriptors.LiteralTruncated,
        Slang.SlangRuleDescriptors.RemovedDeclaration,
    ];

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 同じコードが Pass ごとに解析されるため、同じ位置を重ねて報告しない。
        ReportedLocations reported = new();

        // レジスタは宣言をまたいで衝突する。コードブロックごとに 1 つの表を持つ。
        // 別の Pass は別々にコンパイルされるので、そこで同じ番号を使っても衝突しない。
        Dictionary<(int Start, string? Kernel), Dictionary<string, List<RegisterOwner>>> registers = [];
        Dictionary<(int Start, string? Kernel), HashSet<string>> used = [];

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
                    AnalyzeConstructor(context, compilation.GetExpressionTypeBinder(program), invocation, compilation.IsGlsl, compilation.IsSlang, reported, compilation.GetConditionMap);
                    break;

                case ElementAccessExpressionSyntax access:
                    AnalyzeIndex(context, compilation.GetExpressionTypeBinder(program), access, reported);
                    break;

                // GLSL の 64 ビットの整数のリテラル (1l / 1ul、GL_ARB_gpu_shader_int64) は 32 ビットに収める必要が無い。
                // Godot は 32 ビットに収まらないリテラルを何も言わずに通す (Godot 4.7.2 で確かめた) ので、報告しない。
                // Slang は 32 ビットに収まらない整数のリテラルを 64 ビットの整数にする (slangc 2026.19。0x1122334455667788、9223372036854775807) ので、報告しない。
                // WGSL の型を書かない整数は 64 ビットまで持てる (AbstractInt)。範囲の検査は WGSL の規則として別に行う。
                case LiteralExpressionSyntax literal
                    when !compilation.IsGodot && !compilation.IsSlang && !compilation.IsWgsl
                         && !(program.Tree.Language is GlslLanguageOptions
                              && compilation.TypeSystem.ForTree(program.Tree).GetLiteralTypeName(literal.Token) is "int64_t" or "uint64_t"):
                    AnalyzeLiteral(context, literal, reported);
                    break;

                case VariableDeclarationSyntax declaration:
                    AnalyzeRegisters(
                        context,
                        compilation,
                        program,
                        declaration,
                        GetOrAdd(registers, program.BlockKey, static () => new(StringComparer.OrdinalIgnoreCase)),
                        () => GetOrAdd(used, program.BlockKey, () => CollectUsedNames(compilation, program)),
                        reported);
                    break;

                default:
                    break;
            }
        }
    }

    // 数値型のコンストラクタの引数を検査する。
    // invocation は検査する呼び出し。
    // glsl はGLSL のファイルか。
    // slang はSlang のファイルか。
    // conditions は出現条件の索引を返す手続き。引数の型が構成によって変わるときだけ使用する。
    // 値を 1 つだけ渡す形は、スカラーの複製 (float3(1)) と成分の切り捨て (float3(v4)) が許される。足りない場合だけ誤りである。
    // 2 つ以上渡す形は、平らにした成分の数がちょうど一致していなければならない。GLSL は、最後の引数の余った成分を捨てる (vec3(v2, v2)。GLSL 4.60 の 5.4.2 節)。
    // 足りないか、最後の引数を 1 つも使わないほど多いときだけ誤りである。
    // GLSL は、行列 1 つから大きさの違う行列を作れる (mat4(mat3)。足りない成分は単位行列で埋める)。
    // GLSL では閉じ括弧の位置で報告する。glslang は呼び出しの位置を閉じ括弧にする (glslang.y の function_call_generic)。
    // 引数の型が構成によって変わるときは、構成ごとに数える (FindInvalidConfiguration)。合わない構成があれば、その構成と引数の型を添えて報告する。
    // 以前は型が決まらないとして検査を省略しており、構成ごとに展開すれば見つかる誤りを、1 本の木に並べると見落としていた。
    private static void AnalyzeConstructor(
        SyntaxTreeAnalysisContext context,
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
        ImmutableArray<ExpressionSyntax> arguments = [.. invocation.ArgumentExpressions];

        if (arguments.IsEmpty)
        {
            return;
        }

        string note = string.Empty;
        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);

        if (CountComponents(binder, arguments, evaluator) is not { } written)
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
                          && arguments.Length > 1
                          && written < required
                          && arguments.Any(a => CountComponents(binder, [a], evaluator) is > 1);

        if ((glsl ? invocation.CloseParen.GetLocation() : invocation.GetLocation()) is not { } location || !reported.Add(location))
        {
            return;
        }

        // 言語のバージョンが 2026 (#language slang 2026) なら、この形は取り除かれている (slangc 2026.19 の E31207)。
        if (deprecated && IsSlang2026(invocation))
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

    // 渡した成分の数が、作る型に合っているかを判定する。
    // shape は作る型の形。
    // arguments は引数。
    // written は渡した成分の数。
    // evaluator は引数の型を求める評価器。
    // 合っていれば true。
    private static bool IsValidConstructor(
        ExpressionTypeBinder binder,
        ShaderNumericShape shape,
        ImmutableArray<ExpressionSyntax> arguments,
        int written,
        ExpressionTypeEvaluator evaluator)
    {
        int required = shape.Rows * shape.Columns;

        // 1 つだけ渡す形は、複製も切り捨ても許される。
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

    // ノードのあるファイルの言語のバージョンが Slang の 2026 以降 (#language slang 2026 か latest) か。
    internal static bool IsSlang2026(ShaderSyntaxNode node)
        => node.FirstToken?.Source is { } source
           && System.Text.RegularExpressions.Regex.IsMatch(source.ToString(), @"^\s*#\s*lang(uage)?\s+(slang\s+)?(2026|latest)\b", System.Text.RegularExpressions.RegexOptions.Multiline);

    // 行列を、行列 1 つから作っているか (GLSL)。
    // shape は作る型の形。
    // argument は引数。
    // evaluator は引数の型を求める評価器。
    // GLSL で、作る型も引数も行列なら true。
    private static bool IsMatrixFromMatrix(ExpressionTypeBinder binder, ShaderNumericShape shape, ExpressionSyntax argument, ExpressionTypeEvaluator evaluator)
        => binder.TypeSystem.ConstructorsDropExtraComponents
           && shape.Kind == ShaderNumericKind.Matrix
           && binder.TypeSystem.TryDescribeNumeric(evaluator.Evaluate(argument), out ShaderNumericShape value)
           && value.Kind == ShaderNumericKind.Matrix;

    // 引数に書かれた成分の個数を数える。
    // arguments は対象の引数。
    // evaluator は引数の型を求める評価器。
    // 個数。1 つでも型が分からない引数があれば null。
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

    // 整数のリテラルが 32 ビットに収まっているかを検査する。
    // literal は検査するリテラル。
    // 浮動小数のリテラルは対象にしない。桁が多くても精度が落ちるだけで、上位の桁が捨てられるわけではない。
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

    // 整数のリテラルが 32 ビットに収まらないかを判定する。
    // token はリテラルのトークン。
    // 収まらないなら true。
    // 表記の見分けは ShaderLiteral に任せる。8 進か 16 進かの判定を書き写すと、片方だけが直されて食い違う。ここに残すのは「何桁を超えたら収まらないか」という、このルール固有の判断だけである。
    // 浮動小数は対象にしない。桁が多くても精度が落ちるだけである。読み取れない形は「収まっている」に倒す。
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

    // 配列の添字が範囲に収まっているかを検査する。
    // binder は名前が指す宣言を引く仕組み。
    // access は検査する添字の式。
    // 配列の長さは、その位置で名前が指している宣言から読む。別の関数に同じ名前で長さの違う配列があっても取り違えない。名前が何を指すか決められない、または候補の長さが 1 つに決まらないなら報告しない。
    private static void AnalyzeIndex(
        SyntaxTreeAnalysisContext context,
        ExpressionTypeBinder binder,
        ElementAccessExpressionSyntax access,
        ReportedLocations reported)
    {
        if (access.Target is not IdentifierExpressionSyntax target
            || binder.ResolveName(target) is not { Kind: DeclaredNameKind.Local or DeclaredNameKind.Global } resolution
            || !resolution.TryGetArrayLength(out int length)
            || access.Index is not LiteralExpressionSyntax literal
            || !ShaderLiteral.TryGetInt64(literal.Token, out long index)
            || index < length
            || access.GetLocation() is not { } location
            || !reported.Add(location))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.ArrayIndexOutOfBounds, location, target.Name, length, index));
    }

    // レジスタの重複を検査する。
    // program は宣言がある木。
    // registers はこのコードブロックですでに使われているレジスタと、使っている宣言。
    // usedNames はこのコードブロックのコードが使っている名前を求める。
    // レジスタの種類ごとに別の空間である。b0 と t0 は衝突しない。指定の文字列をそのまま鍵にすれば、種類も番号もまとめて見られる。
    // 使われていないリソースは衝突しない。 コンパイラは使われていないリソースを取り除いてから割り当てる。
    // HDRP の CopyStencilBuffer.shader は、共通コード片で _HTile と _StencilBufferCopy をどちらも register(u1) に宣言し、Pass ごとにどちらか一方だけを使う。
    // 同時には存在しない宣言どうしも衝突しない。#ifdef _B と #else で別の名前を同じレジスタに宣言しても、1 つの構成には 1 つしか無い。
    // 宣言の出現条件に、その木が表す構成 (ShaderCompilation.GetTreeConfiguration) を掛けて比べる。条件が分からない組は報告しない。
    private static void AnalyzeRegisters(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        VariableDeclarationSyntax declaration,
        Dictionary<string, List<RegisterOwner>> registers,
        Func<HashSet<string>> usedNames,
        ReportedLocations reported)
    {
        SymbolCondition? present = null;

        foreach (VariableDeclaratorSyntax variable in declaration.Variables)
        {
            foreach (SemanticSyntax annotation in variable.Semantics)
            {
                if (!string.Equals(annotation.Name, RegisterAnnotation, StringComparison.OrdinalIgnoreCase)
                    || DescribeRegister(annotation) is not { } register
                    || !usedNames().Contains(variable.Name))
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
                    !string.Equals(owner.Name, variable.Name, StringComparison.Ordinal)
                    && !owner.Condition.IsUnknown
                    && !here.IsUnknown
                    && compilation.GetConditionMap().IsPossible(owner.Condition.And(here)));
                RegisterOwner? conflict = conflictIndex >= 0 ? owners[conflictIndex] : null;

                owners.Add(new RegisterOwner(variable.Name, here));

                if (conflict is not { } found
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

    // レジスタを使っている宣言 1 つ。
    // Name は変数の名前。
    // Condition は宣言が存在する構成。
    private readonly record struct RegisterOwner(string Name, SymbolCondition Condition);

    // コードブロックのコードが名前として使っている識別子を集める。
    // program は対象のコードブロックの木。
    // 同じコードブロックのどの構成の木かで使われている名前。
    // ヘッダのコードも数える。ヘッダの関数から使われるリソースも割り当てられる。
    private static HashSet<string> CollectUsedNames(ShaderCompilation compilation, AnalyzedProgram program)
    {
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

        return names;
    }

    // 辞書から値を引き、無ければ作って入れる。
    // TKey は鍵の型。
    // TValue は値の型。
    // dictionary は対象の辞書。
    // key は鍵。
    // create は値を作る関数。
    // 引いた値か、作った値。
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

    // レジスタの指定を 1 つの文字列にする。
    // annotation は対象の修飾。
    // 指定の文字列。読み取れない場合は null。
    // register(t0) のように 1 つだけ書かれた形を見る。空間の指定を伴う register(t0, space1) は、同じ番号でも衝突しないので対象にしない。
    private static string? DescribeRegister(SemanticSyntax annotation)
    {
        ImmutableArray<ShaderSyntaxToken> arguments = annotation.ArgumentTokens;

        return arguments.Length == 1 && arguments[0].Kind == ShaderSyntaxKind.IdentifierToken
            ? arguments[0].Text
            : null;
    }
}
