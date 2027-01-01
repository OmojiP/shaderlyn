using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>言語の規則には反していないが、DXC が異常終了するか、出力を検証できずに失敗する書き方を報告する (HL0424)。</summary>
/// <remarks>規則は、DXC 1.10 と、Unity 2022.3・6.3・6.6 と Unreal Engine 5.5 に付属する DXC の実測に基づく。SPIR-V を出力する場合は、どれも失敗しない。</remarks>
internal sealed class DxcFailureAnalyzer : HlslNodeAnalyzer
{
    private const long MaxUInt32 = 0xffffffff;
    private const int LatestVersion = 110;
    private const int MaxDepth = 4;

    /// <summary>ベクトルを 1 つの命令で書き込むシェーダーモデル (6.9)。</summary>
    private const int VectorStoreModel = 69;

    private const string OverflowMessage
        = "32 ビットの値の積が 32 ビットに収まるかの比較は、DXC の出力が不正になりコンパイルに失敗します。積を計算せずに、x > 0xffffffff / y のように 32 ビットの値で判定してください";

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.CompilerFailure;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (!scope.Compilers.HasFlag(HlslCompilerSet.Dxc))
        {
            return;
        }

        if (node is VariableDeclarationSyntax { Parent: CompilationUnitSyntax } variable)
        {
            CheckUnusedConstant(variable, scope);
            return;
        }

        if (node is not FunctionDeclarationSyntax { Body: { } body } function || !scope.IsUsed(function))
        {
            return;
        }

        bool isEntry = scope.Program.EntryPoints.Any(e => e.Name == function.Name);

        foreach (ExpressionSyntax expression in body.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
        {
            switch (expression)
            {
                case MemberAccessExpressionSyntax { Target: ParenthesizedExpressionSyntax or InvocationExpressionSyntax } member when WrappedResource(member, scope) is { } wrapped:
                    Report(member, member.DescendantTokens().First(), int.MaxValue, $"リソースから変換した構造体 '{wrapped}' のメンバーを直接使用すると、DXC が異常終了します。変数に代入してから使用してください");
                    break;
                case InvocationExpressionSyntax { TargetName: "and" or "or" } logical
                    when scope.Compilation.GetFunctionDeclarations(logical.TargetName, scope.Program).IsDefaultOrEmpty && logical.ArgumentExpressions.FirstOrDefault(a => IsFloat(a, scope)) is { } number:
                    Report(logical, number.DescendantTokens().First(), 108, $"{logical.TargetName} に浮動小数の値を渡すと、DXC の出力が不正になりコンパイルに失敗します。(x != 0) のように比較してください");
                    break;
                case ElementAccessExpressionSyntax { Target: { } target, Index: { } index } element
                    when IsBoolSwizzle(target, scope) && scope.Constants.Evaluate(index) is null && !IsWritten(element) && !IsUnrolled(index, scope) && !IsUnread(element, body):
                    Report(element, element.DescendantTokens().First(), 108, "bool のベクトルのスウィズルを、実行時に決まる添字で参照すると、DXC の出力が不正になりコンパイルに失敗します。スウィズルの結果を変数に代入してから参照してください");
                    break;
                case InitializerListExpressionSyntax { Parent: VariableDeclaratorSyntax local } when IsConvertedInitializer(local, scope):
                    ReportInitializer(local);
                    break;
                case IdentifierExpressionSyntax used when scope.Binder.ResolveName(used) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax shared }] } && IsConvertedInitializer(shared, scope):
                    ReportInitializer(shared);
                    break;
                case IdentifierExpressionSyntax { Name: "this" } self when IsCopied(self):
                    Report(self, self.Identifier, int.MaxValue, "this の値全体をコピーすると、DXC がコンパイルに失敗します。メンバーごとにコピーするか、関数の引数に渡してください");
                    break;
                case BinaryExpressionSyntax comparison when IsOverflowTest(comparison, scope):
                    Report(comparison, comparison.OperatorToken, 109, OverflowMessage);
                    break;
                case { } value when IsCondition(value, scope) && IsHighWord(value, scope, 0):
                    Report(value, value.DescendantTokens().First(), 109, OverflowMessage);
                    break;
                case ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax views }
                    when scope.Compilation.Environment is HlslEnvironment { Options.SupportsTextureBufferArrays: false } && scope.Types.TypeOf(views) is { IsArray: true, Name: "TextureBuffer" }
                        && !new HlslUnusedValue(scope.Constants, scope.Program).IsUnused(expression, body):
                    Report(expression, views.Identifier, int.MaxValue, "TextureBuffer の配列を使用すると、Unreal Engine 5.5 の ShaderCompileWorker が異常終了します。StructuredBuffer を使用してください");
                    break;
                case InvocationExpressionSyntax { Parent: not ExpressionStatementSyntax { Expression: InvocationExpressionSyntax { TargetName: not null } } } or InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax } when CheckCall((InvocationExpressionSyntax)expression):
                    break;
                case { } written when StoredMinimumInteger(written, scope) is { } stored:
                    Report(written, written.DescendantTokens().First(), int.MaxValue, $"シェーダーモデル 6.2 以降では、{stored.Type} をバッファーに書き込むと、DXC がコンパイルに失敗します。32 ビットの型に変換して書き込むか、16 ビットの型を有効にしてください",
                        t => !t.Dialect.Enable16BitTypes && (scope.Program.Unit.Target is { } unit ? unit.Major == 6 && unit.Minor >= 2 && unit.Minor < stored.End - 60
                            : scope.Compilation.Environment is IHlslEnvironment environment && environment.GetShaderModels(scope.Program, t).Any(m => m.Model >= 62 && m.Model < stored.End)));
                    break;
                case AssignmentExpressionSyntax { OperatorToken.Text: "=" } assignment when StaticCopiedToItself(assignment, scope) is { } root:
                    CheckSelfAssignment(assignment, root);
                    break;
                default:
                    break;
            }
        }

        // 組み込み関数とメソッドの、変換に失敗する実引数を報告する。
        bool CheckCall(InvocationExpressionSyntax call)
        {
            ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

            switch (call)
            {
                case { TargetName: "dot4add_i8packed" or "dot4add_u8packed" } when arguments is [_, _, { } sum] && IsUntypedLiteral(sum, isFloat: false):
                    Report(call, sum.DescendantTokens().First(), 108, $"{call.TargetName} の 3 番目の引数に、型を付けない整数のリテラルを渡すと、DXC の出力が不正になりコンパイルに失敗します。0u のように接尾辞を付けるか、変数を渡してください");
                    return true;
                case { TargetName: "dot2add" } when arguments is [_, _, { } sum]:
                    Report(call, call.DescendantTokens().First(), int.MaxValue, "dot2add は、16 ビットの型を有効にしない場合に使用できません。DXC の出力が不正になりコンパイルに失敗します。16 ビットの型を有効にするか、dot で計算してください",
                        t => !t.Dialect.Enable16BitTypes);

                    if (IsUntypedLiteral(sum, isFloat: true))
                    {
                        Report(call, sum.DescendantTokens().First(), 108, "dot2add の 3 番目の引数に、接尾辞のない小数のリテラルを渡すと、DXC の出力が不正になりコンパイルに失敗します。1.0f のように接尾辞を付けてください",
                            t => t.Dialect.Enable16BitTypes);
                    }

                    return true;
                case { Target: MemberAccessExpressionSyntax { Name: "TraceRayInline" } } when arguments is [.., IdentifierExpressionSyntax { } buffer] && scope.Types.TypeOf(buffer) is { IsArray: false, Name: "ConstantBuffer" or "TextureBuffer" }:
                    Report(call, buffer.Identifier, int.MaxValue, $"TraceRayInline に、定数バッファー '{buffer.Name}' を直接渡せません。RayDesc の変数に代入してから渡してください");
                    return true;
                case { Target: MemberAccessExpressionSyntax { Name: "TraceRayInline" } } when arguments is [.., { } ray] && IsInConstantBuffer(ray, scope):
                    Report(call, ray.DescendantTokens().First(), 108, "定数バッファーの RayDesc を TraceRayInline に直接渡すと、DXC が異常終了します。関数の中の変数に代入してから渡してください");
                    return true;
                default:
                    return false;
            }
        }

        void ReportInitializer(VariableDeclaratorSyntax variable)
            => Report(variable, variable.NameToken, int.MaxValue, $"'{variable.Name}' を、スカラーを型変換した値だけを書いた {{ }} で初期化すると、DXC がコンパイルに失敗します。{{ }} を付けずに {variable.Name} = (型)0 の形で書いてください");

        void Report(ShaderSyntaxNode at, ShaderSyntaxToken position, int last, string message, Func<HlslCompileTarget, bool>? isFailing = null)
        {
            if (!StageRestrictedFeatureAnalyzer.MayBeRemoved(at, body, scope.Constants) && WhenCompiledBy(at, last, scope, isFailing) is { } when)
            {
                scope.Report(at, position, HlslCompilerSet.Dxc, message, when);
            }
        }

        void CheckSelfAssignment(AssignmentExpressionSyntax assignment, IdentifierExpressionSyntax root)
        {
            const string Fix = "この代入を削除してください";

            // ローカル変数を経由したコピーは、ほかで書き込まない変数を、エントリポイント以外の関数で代入する場合だけ失敗する。
            if (WithoutParentheses(assignment.Right) is IdentifierExpressionSyntax source && source.Name != root.Name && (isEntry || IsWrittenElsewhere(assignment, root.Name, scope)))
            {
                return;
            }

            if (!isEntry)
            {
                // フィールドが 1 つの構造体だけで異常終了する。
                if (scope.Types.TypeOf(assignment.Left) is { } type && scope.Program.Structs.FirstOrDefault(s => s.Name == type.Name) is { } structure
                    && structure.Fields.Where(f => !f.HasModifier("static")).Sum(f => f.Variables.Count()) != 1)
                {
                    return;
                }

                Report(assignment, assignment.OperatorToken, 108, $"static の構造体 '{root.Name}' を自身に代入すると、DXC が異常終了します。{Fix}");
            }
            else if (WithoutParentheses(assignment.Left) is not ElementAccessExpressionSyntax && !IsWrittenElsewhere(assignment, root.Name, scope))
            {
                Report(assignment, assignment.OperatorToken, int.MaxValue, $"static の構造体 '{root.Name}' を自身に代入すると、DXC のコンパイルが終わりません。{Fix}");
            }
        }
    }

    /// <summary>変数と同じ構造体か配列の型への、スカラーの型変換だけを書いた初期化子か (<c>S s = { (S)0 };</c>)。</summary>
    private static bool IsConvertedInitializer(VariableDeclaratorSyntax variable, Scope scope)
    {
        if (variable is not { IsArray: false, Initializer: InitializerListExpressionSyntax list, Parent: VariableDeclarationSyntax declaration } || list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>().ToArray() is not [{ } value])
        {
            return false;
        }

        while (value is ParenthesizedExpressionSyntax parenthesized)
        {
            value = parenthesized.Expression;
        }

        return value is CastExpressionSyntax cast && cast.Type.Name == declaration.Type.Name && !scope.IsNumeric(declaration.Type.Name)
            && scope.Types.TypeOf(cast.Operand) is { IsArray: false } from && scope.Types.Describe(from) is { Kind: ShaderNumericKind.Scalar };
    }

    private static bool IsFloat(ExpressionSyntax expression, Scope scope)
        => scope.Types.TypeOf(expression) is { IsArray: false } type && scope.Types.Describe(type) is { BaseName: "float" or "half" or "double" or "min16float" or "min10float" or "float16_t" };

    /// <summary>リソースを構造体に変換した式のメンバーを、変数に代入せずに読み書きしている場合の、構造体の名前。</summary>
    private static string? WrappedResource(MemberAccessExpressionSyntax member, Scope scope)
    {
        (string? type, ExpressionSyntax? source) = WithoutParentheses(member.Target) switch
        {
            CastExpressionSyntax cast => (cast.Type.Name, cast.Operand),
            InvocationExpressionSyntax { TargetName: { } name } call when call.ArgumentExpressions.Count() == 1 => (name, call.ArgumentExpressions.First()),
            _ => (null, null),
        };

        if (type is null || source is null || !scope.Binder.IsStructType(type) || scope.Types.TypeOf(source) is not { IsArray: false } resource
            || resource.Name is "SamplerState" or "SamplerComparisonState" || !ResourceElementTypeAnalyzer.IsResource(resource.Name))
        {
            return null;
        }

        ExpressionSyntax value = member;

        while (value.Parent is ParenthesizedExpressionSyntax or ElementAccessExpressionSyntax)
        {
            value = (ExpressionSyntax)value.Parent;
        }

        return value != member || value.Parent is MemberAccessExpressionSyntax ? type : null;
    }

    /// <summary>使用しない <c>static const</c> の構造体を、型の異なるグローバル変数で初期化しているか。</summary>
    private static void CheckUnusedConstant(VariableDeclarationSyntax variable, Scope scope)
    {
        if (!variable.HasModifier("static") || !variable.HasModifier("const") || !scope.Binder.IsStructType(variable.Type.Name)
            || scope.Compilation.GetReachableFunctions(scope.Program) is null)
        {
            return;
        }

        foreach (VariableDeclaratorSyntax declarator in variable.Variables)
        {
            if (declarator.Initializer is { } value
                && (value is CastExpressionSyntax cast ? cast.Operand : value) is IdentifierExpressionSyntax source
                && scope.Binder.ResolveName(source) is { Kind: DeclaredNameKind.Global }
                && scope.Types.TypeOf(source) is { } type && type.Name != variable.Type.Name
                && (type.IsArray || scope.Binder.IsStructType(type.Name))
                && UnusedStage(declarator, scope) is { } entry
                && WhenCompiledBy(declarator, int.MaxValue, scope) is { } when)
            {
                scope.Report(declarator, declarator.NameToken, HlslCompilerSet.Dxc,
                    $"static const の構造体 '{declarator.Name}' を、型の異なるグローバル変数 '{source.Name}' で初期化しています。'{declarator.Name}' を使用しない '{entry}' のコンパイルで、DXC が異常終了します。使用する関数の中で値を作成してください",
                    when);
            }
        }
    }

    /// <summary>変数を使用しないエントリポイントの名前。</summary>
    private static string? UnusedStage(VariableDeclaratorSyntax declarator, Scope scope)
        => scope.Program.EntryPoints.Select(e => e.Name).Distinct().FirstOrDefault(name
            => scope.Program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>().Where(f => f.Name == name && f.IsDefinition).ToArray() is [{ } entry]
               && !scope.Compilation.EnumerateCallees(entry, scope.Program).Select(c => c.Function).Prepend(entry)
                   .SelectMany(f => f.DescendantNodesAndSelf()).OfType<IdentifierExpressionSyntax>().Any(i => i.Name == declarator.Name));

    /// <summary>指定したバージョン以前の DXC で、DXIL を出力する構成。存在しない場合は <see langword="null"/>。</summary>
    private static SymbolCondition? WhenCompiledBy(ShaderSyntaxNode node, int last, Scope scope, Func<HlslCompileTarget, bool>? isFailing = null)
    {
        IHlslEnvironment? environment = scope.Compilation.Environment as IHlslEnvironment;

        if (scope.Program.Tree.Hlsl().CompileTargets.IsDefaultOrEmpty)
        {
            // コンパイルの対象で結果が変わる書き方は、対象が不明な場合に報告しない。
            return (isFailing is null || (scope.Program.Unit.Target is not null && scope.Program.Tree.Hlsl().Dialects.Any(d => d.Compiler == HlslCompiler.Dxc && isFailing(new HlslCompileTarget("", d)))))
                && (environment is null ? LatestVersion : environment.GetDxilCompilerVersion(null)) is { } version && version <= last ? SymbolCondition.Always : null;
        }

        HlslCompileTarget[] failing =
        [
            .. CompileTargets.Reaching(scope.Compilation, node, scope.Program)
                .Where(t => t.Dialect.Compiler == HlslCompiler.Dxc && environment?.GetDxilCompilerVersion(t) is { } version && version <= last && isFailing?.Invoke(t) != false),
        ];

        return failing.Length == 0 ? null : failing.Aggregate(SymbolCondition.Never, (when, target) => when.Or(target.Condition));
    }

    /// <summary>型を付けない数値のリテラルだけの式か。</summary>
    private static bool IsUntypedLiteral(ExpressionSyntax expression, bool isFloat)
    {
        LiteralExpressionSyntax[] literals = [.. expression.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>()];

        return literals.Length > 0 && literals.All(l => l.Token.Text is [>= '0' and <= '9' or '.', ..])
            && expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>().All(e => e is LiteralExpressionSyntax or ParenthesizedExpressionSyntax or PrefixUnaryExpressionSyntax or BinaryExpressionSyntax or ConditionalExpressionSyntax)
            && literals.All(l => IsHex(l) || l.Token.Text[^1] is >= '0' and <= '9' or '.')
            && literals.Any(l => !IsHex(l) && l.Token.Text.AsSpan().IndexOfAny('.', 'e', 'E') >= 0) == isFloat;

        static bool IsHex(LiteralExpressionSyntax literal)
            => literal.Token.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && literal.Token.Text[^1] is not ('u' or 'U' or 'l' or 'L');
    }

    /// <summary>定数バッファーに含まれる値か。</summary>
    private static bool IsInConstantBuffer(ExpressionSyntax expression, Scope scope)
    {
        ExpressionSyntax value = WithoutParentheses(expression) is CastExpressionSyntax cast ? WithoutParentheses(cast.Operand) : WithoutParentheses(expression);

        return HlslWrite.RootOf(value) is { } root && scope.Types.TypeOf(value) is { IsArray: false, Name: "RayDesc" }
            && scope.Binder.ResolveName(root) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }] }
            && !declaration.HasModifier("static") && !declaration.HasModifier("groupshared")
            && (declaration.Type.Name is "ConstantBuffer" or "TextureBuffer" || !ResourceElementTypeAnalyzer.IsResource(declaration.Type.Name));
    }

    /// <summary>構造化バッファーか <c>RWByteAddressBuffer</c> に、最小精度の整数を含む値を書き込む場合の、書き込む型の名前。</summary>
    /// <returns>型の名前と、書き込めるようになるシェーダーモデル。</returns>
    /// <remarks>6.9 は、ベクトル全体を 1 つの命令で書き込む。構造体の構造化バッファーでは、4 つの成分のメンバーは誤りにならない。</remarks>
    private static (string Type, int End)? StoredMinimumInteger(ExpressionSyntax expression, Scope scope)
    {
        return expression switch
        {
            AssignmentExpressionSyntax assignment => InBuffer(assignment.Left),
            PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } prefix => InBuffer(prefix.Operand),
            PostfixUnaryExpressionSyntax postfix => InBuffer(postfix.Operand),
            InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } method } call => InMethod(call, method),
            InvocationExpressionSyntax { TargetName: { } name } call when scope.Compilation.GetFunctionDeclarations(name, scope.Program) is [{ } callee]
                => callee.ParameterList.Zip(call.ArgumentExpressions).Where(p => p.First.ModifierTokens.Concat(p.First.Type.ModifierTokens).Any(t => t.Text is "out" or "inout")).Select(p => InBuffer(p.Second)).FirstOrDefault(n => n is not null),
            _ => null,
        };

        (string, int)? InBuffer(ExpressionSyntax target)
        {
            if (WithoutParentheses(target) is not (ElementAccessExpressionSyntax or MemberAccessExpressionSyntax) || HlslWrite.RootOf(target) is not { } root
                || scope.Types.TypeOf(root) is not { Name: "RWStructuredBuffer" or "RasterizerOrderedStructuredBuffer" } || scope.Types.TypeOf(target) is not { } type)
            {
                return null;
            }

            // ベクトルの一部の成分への書き込みは、6.9 でも成分ごとの命令になる。
            bool isPart = WithoutParentheses(target) is MemberAccessExpressionSyntax part && scope.Types.TypeOf(part.Target) is { } whole && scope.Compilation.TypeSystem.TryDescribeNumeric(whole.Name, out _);

            return Minimum(type.Name, isInStructure: scope.Binder.ResolveName(root) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type.TemplateArguments: [{ } element, ..] } } }] }
                && scope.Binder.IsStructType(element.Text), isPart, 0);
        }

        (string, int)? InMethod(InvocationExpressionSyntax call, MemberAccessExpressionSyntax method) => (scope.Types.TypeOf(method.Target)?.Name, method.Name) switch
        {
            ("RWByteAddressBuffer" or "RasterizerOrderedByteAddressBuffer", "Store") when call.TypeArgumentTokens is [{ } written, ..] => Minimum(written.Text, false, false, 0),
            ("RWByteAddressBuffer" or "RasterizerOrderedByteAddressBuffer", "Store") when call.ArgumentExpressions.ElementAtOrDefault(1) is { } value && TypeOfOperand(value) is { } type => Minimum(type, false, false, 0),
            ("AppendStructuredBuffer", "Append") when HlslWrite.RootOf(method.Target) is { } root
                && scope.Binder.ResolveName(root) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type.TemplateArguments: [{ } element, ..] } } }] } => Minimum(element.Text, scope.Binder.IsStructType(element.Text), false, 0),
            _ => null,
        };

        // 整数のリテラルとの計算は、もう一方の値の型になる。
        string? TypeOfOperand(ExpressionSyntax value) => WithoutParentheses(value) switch
        {
            BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" or "%" or "&" or "|" or "^", Right: LiteralExpressionSyntax { Token.Text: { } text } } binary when text.All(char.IsAsciiDigit) => TypeOfOperand(binary.Left),
            BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" or "%" or "&" or "|" or "^", Left: LiteralExpressionSyntax { Token.Text: { } text } } binary when text.All(char.IsAsciiDigit) => TypeOfOperand(binary.Right),
            var other => scope.Types.TypeOf(other)?.Name,
        };

        (string, int)? Minimum(string type, bool isInStructure, bool isPart, int depth)
            => scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape)
                ? shape.BaseName is "min16int" or "min16uint" or "min12int" && !(isInStructure && shape.Rows * shape.Columns == 4)
                    ? (type, shape.Rows * shape.Columns > 1 && !isPart ? VectorStoreModel : int.MaxValue)
                    : null
                : depth < MaxDepth && scope.Program.Structs.FirstOrDefault(s => s.Name == type) is { } structure
                    ? structure.Fields.Where(f => !f.HasModifier("static")).Select(f => Minimum(f.Type.Name, isInStructure, isPart, depth + 1)).FirstOrDefault(n => n is not null)
                    : null;
    }

    /// <summary><c>this</c> を、戻り値・初期値・代入の値として使用しているか。関数の実引数と、初期化子の要素には使用できる。</summary>
    private static bool IsCopied(IdentifierExpressionSyntax self)
    {
        SyntaxNode value = self;

        while (value.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax)
        {
            value = value.Parent;
        }

        return value.Parent switch
        {
            ReturnStatementSyntax => true,
            VariableDeclaratorSyntax => true,
            InitializerListExpressionSyntax { Parent: VariableDeclaratorSyntax { IsArray: true } } => true,
            AssignmentExpressionSyntax { OperatorToken.Text: "=" } assignment => ReferenceEquals(assignment.Right, value),
            _ => false,
        };
    }

    /// <summary>使用しない変数の初期値か。コンパイラは、使用しない値の計算を取り除く。</summary>
    private static bool IsUnread(ElementAccessExpressionSyntax element, BlockStatementSyntax body)
        => element.Parent is VariableDeclaratorSyntax declarator
           && !body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == declarator.Name);

    /// <summary><c>bool</c> のベクトルの、2 つ以上の成分のスウィズルか。</summary>
    private static bool IsBoolSwizzle(ExpressionSyntax expression, Scope scope)
        => WithoutParentheses(expression) is MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax } swizzle
           && IsBoolVector(swizzle, scope) && IsBoolVector(swizzle.Target, scope);

    private static bool IsBoolVector(ExpressionSyntax expression, Scope scope)
        => scope.Types.TypeOf(expression) is { IsArray: false } type
           && scope.Types.Describe(type) is { Kind: ShaderNumericKind.Vector, BaseName: "bool" } shape && shape.Rows * shape.Columns > 1;

    private static bool IsWritten(ElementAccessExpressionSyntax element)
        => element.Parent is AssignmentExpressionSyntax assignment && ReferenceEquals(assignment.Left, element);

    /// <summary>添字が、展開されて定数になるループの変数だけで決まるか。</summary>
    private static bool IsUnrolled(ExpressionSyntax index, Scope scope)
        => index.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().All(i => scope.Binder.ResolveName(i) is
            { Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: ForStatementSyntax loop } } }] }
            && !loop.Attributes.Any(a => a.Is("loop")) && IndexRangeAnalyzer.ValuesOf(loop, scope.Constants) is not null);

    /// <summary><c>uint</c> から拡張した値の積が、<c>0xffffffff</c> を超えるかの比較か。</summary>
    /// <remarks>LLVM は、この比較を DXIL に存在しない命令 (<c>umul.with.overflow</c>) に置き換える。</remarks>
    private static bool IsOverflowTest(BinaryExpressionSyntax comparison, Scope scope)
    {
        string symbol = comparison.OperatorToken.Text;

        if ((IsHighWord(comparison.Left, scope, 0) && IsZeroTest(symbol, comparison.Right, scope)) || (IsHighWord(comparison.Right, scope, 0) && IsZeroTest(Reverse(symbol), comparison.Left, scope)))
        {
            return true;
        }

        return (IsProduct(comparison.Left, scope, 0) && (IsLimit(symbol, comparison.Right, scope) || IsTruncated(symbol, comparison.Left, comparison.Right, scope)))
            || (IsProduct(comparison.Right, scope, 0) && (IsLimit(Reverse(symbol), comparison.Left, scope) || IsTruncated(symbol, comparison.Right, comparison.Left, scope)));

        static string Reverse(string symbol) => symbol switch { ">" => "<", "<" => ">", ">=" => "<=", "<=" => ">=", _ => symbol };
    }

    /// <summary>符号なしの値が 0 かどうかの比較か。</summary>
    private static bool IsZeroTest(string symbol, ExpressionSyntax bound, Scope scope)
        => scope.Constants.Evaluate(bound)?.Value is { } value && ((value == 0 && symbol is "==" or "!=" or ">" or "<=") || (value == 1 && symbol is "<" or ">="));

    /// <summary>値を真偽値として使用しているか。</summary>
    private static bool IsCondition(ExpressionSyntax expression, Scope scope) => expression.Parent switch
    {
        IfStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax => true,
        ForStatementSyntax loop => ReferenceEquals(loop.Condition, expression),
        ConditionalExpressionSyntax conditional => ReferenceEquals(conditional.Condition, expression)
            && !(expression is IdentifierExpressionSyntax tested && WithoutParentheses(conditional.WhenTrue) is IdentifierExpressionSyntax chosen && chosen.Name == tested.Name),
        BinaryExpressionSyntax { OperatorToken.Text: "&&" or "||" } => true,
        PrefixUnaryExpressionSyntax { OperatorToken.Text: "!" } => true,
        CastExpressionSyntax cast => BaseOf(cast, scope) == "bool",
        VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } => declaration.Type.Name == "bool",
        _ => false,
    };

    /// <summary>積の上位 32 ビットを取り出した値か。</summary>
    private static bool IsHighWord(ExpressionSyntax expression, Scope scope, int depth) => WithoutParentheses(expression) switch
    {
        CastExpressionSyntax cast => IsHighWord(cast.Operand, scope, depth),
        BinaryExpressionSyntax { OperatorToken.Text: ">>" } shifted => IsProduct(shifted.Left, scope, 0) && scope.Constants.Evaluate(shifted.Right)?.Value == 32,
        BinaryExpressionSyntax { OperatorToken.Text: "&" } masked => IsProduct(masked.Left, scope, 0) && scope.Constants.Evaluate(masked.Right)?.Value == unchecked((long)0xffffffff00000000),
        IdentifierExpressionSyntax identifier when depth < MaxDepth => LastWriteOf(identifier, scope) is { Compound: null, Value: { } value } && IsHighWord(value, scope, depth + 1),
        _ => false,
    };

    /// <summary>変数を、比較と、32 ビットに切り捨てる計算だけに使用しているか。64 ビットの値が必要な場合は、命令が置き換わらない。</summary>
    private static bool IsOnlyNarrowed(IdentifierExpressionSyntax identifier, int start, Scope scope)
    {
        return identifier.FirstAncestorOrDefault<FunctionDeclarationSyntax>()?.Body is not { } body
            || body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == identifier.Name && i.Span.Start >= start).All(IsNarrowed);

        bool IsNarrowed(IdentifierExpressionSyntax use)
        {
            SyntaxNode value = use;

            while (value.Parent is ParenthesizedExpressionSyntax)
            {
                value = value.Parent;
            }

            return value.Parent switch
            {
                BinaryExpressionSyntax { OperatorToken.Text: ">>" } shifted => scope.Constants.Evaluate(shifted.Right)?.Value >= 32,
                BinaryExpressionSyntax { OperatorToken.Text: "&" or "|" or "<" or ">" or "<=" or ">=" or "==" or "!=" } => true,
                CastExpressionSyntax cast => BaseOf(cast, scope) == "uint",
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => declaration.Type.Name is "uint" or "uint64_t",
                _ => false,
            };
        }
    }

    private static bool IsLimit(string symbol, ExpressionSyntax bound, Scope scope)
        => scope.Constants.Evaluate(bound) is { } value && symbol switch
        {
            ">" or "<=" => value.Value == MaxUInt32,
            ">=" or "<" => value.Value == MaxUInt32 + 1,
            _ => false,
        };

    /// <summary>積と、積を 32 ビットに切り捨てた値との比較か。</summary>
    private static bool IsTruncated(string symbol, ExpressionSyntax product, ExpressionSyntax other, Scope scope)
    {
        return symbol is "==" or "!=" && WithoutParentheses(other) switch
        {
            CastExpressionSyntax { Type.Name: "uint" } cast => IsSame(cast.Operand),
            BinaryExpressionSyntax { OperatorToken.Text: "&" } masked
                => (IsSame(masked.Left) && scope.Constants.Evaluate(masked.Right)?.Value == MaxUInt32) || (IsSame(masked.Right) && scope.Constants.Evaluate(masked.Left)?.Value == MaxUInt32),
            _ => false,
        };

        bool IsSame(ExpressionSyntax value) => WithoutParentheses(value) is IdentifierExpressionSyntax identifier && WithoutParentheses(product) is IdentifierExpressionSyntax own && identifier.Name == own.Name;
    }

    /// <summary>どちらも 32 ビットの符号なしの値から変換した、<c>uint64_t</c> の積か。</summary>
    private static bool IsProduct(ExpressionSyntax expression, Scope scope, int depth) => WithoutParentheses(expression) switch
    {
        BinaryExpressionSyntax { OperatorToken.Text: "*" } product
            => (BaseOf(product.Left, scope) == "uint64_t" || BaseOf(product.Right, scope) == "uint64_t") && IsExtended(product.Left, scope, 0) && IsExtended(product.Right, scope, 0),
        BinaryExpressionSyntax { OperatorToken.Text: "|" } combined
            => (IsProduct(combined.Left, scope, depth) && IsNarrow(combined.Right, scope)) || (IsProduct(combined.Right, scope, depth) && IsNarrow(combined.Left, scope)),
        IdentifierExpressionSyntax identifier when depth < MaxDepth && BaseOf(identifier, scope) == "uint64_t" => LastWriteOf(identifier, scope) is { } write && IsOnlyNarrowed(identifier, write.End, scope)
            && (write.Compound is { } compound ? IsExtended(compound.Left, scope, 0) && IsExtended(compound.Right, scope, 0) : IsProduct(write.Value, scope, depth + 1)),
        _ => false,
    };

    /// <summary>32 ビットに収まる値か。</summary>
    private static bool IsNarrow(ExpressionSyntax expression, Scope scope)
        => scope.Constants.Evaluate(expression) is { } constant ? constant.Value is >= 0 and <= MaxUInt32 : IsExtended(expression, scope, 0);

    private static bool IsExtended(ExpressionSyntax expression, Scope scope, int depth)
        => scope.Constants.Evaluate(expression) is null && WithoutParentheses(expression) switch
        {
            CastExpressionSyntax cast when BaseOf(cast, scope) == "uint64_t" => BaseOf(cast.Operand, scope) == "uint",
            IdentifierExpressionSyntax identifier when BaseOf(identifier, scope) == "uint64_t" && depth < MaxDepth => LastWriteOf(identifier, scope) is { Compound: null, Value: { } value } && IsExtended(value, scope, depth + 1),
            { } value => BaseOf(value, scope) == "uint",
        };

    private static string? BaseOf(ExpressionSyntax expression, Scope scope)
        => scope.Types.TypeOf(expression) is { IsArray: false } type ? scope.Types.Describe(type)?.BaseName : null;

    /// <summary>ローカル変数を参照する位置で、変数に最後に書き込んだ値。分岐やループの中でも書き込む場合は <see langword="null"/>。</summary>
    /// <returns>書き込んだ値、<c>*=</c> の場合はその代入、書き込みの終わりの位置。</returns>
    private static (ExpressionSyntax Value, AssignmentExpressionSyntax? Compound, int End)? LastWriteOf(IdentifierExpressionSyntax identifier, Scope scope)
    {
        if (scope.Binder.ResolveName(identifier) is not { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false } declarator }] }
            || declarator.Parent?.Parent is not LocalDeclarationStatementSyntax { Parent: BlockStatementSyntax block })
        {
            return null;
        }

        AssignmentExpressionSyntax[] writes =
        [
            .. block.Statements.OfType<ExpressionStatementSyntax>().Select(s => s.Expression).OfType<AssignmentExpressionSyntax>()
                .Where(a => a.OperatorToken.Text is "=" or "*=" && WithoutParentheses(a.Left) is IdentifierExpressionSyntax left && left.Name == identifier.Name),
        ];

        if (IsWrittenIn(block, identifier.Name, writes))
        {
            return null;
        }

        return writes.LastOrDefault(w => w.Span.End <= identifier.Span.Start) is { } last
            ? (last.Right, last.OperatorToken.Text == "*=" ? last : null, last.Span.End)
            : declarator.Initializer is { } value ? (value, null, value.Span.End) : null;
    }

    /// <summary><c>static</c> か <c>groupshared</c> の構造体の値を、同じ場所に代入している場合の変数。</summary>
    private static IdentifierExpressionSyntax? StaticCopiedToItself(AssignmentExpressionSyntax assignment, Scope scope)
    {
        ExpressionSyntax target = WithoutParentheses(assignment.Left);

        return TextOf(target) == TextOf(SourceOf(assignment.Right))
            && scope.Types.TypeOf(target) is { IsArray: false } type && scope.Binder.IsStructType(type.Name)
            && HlslWrite.RootOf(target) is { } root
            && scope.Binder.ResolveName(root) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }] }
            && (declaration.HasModifier("static") || declaration.HasModifier("groupshared"))
                ? root
                : null;

        // 変更しないローカル変数を経由したコピーも、最適化で自身への代入になる。
        ExpressionSyntax SourceOf(ExpressionSyntax value)
            => WithoutParentheses(value) is IdentifierExpressionSyntax copy && LastWriteOf(copy, scope) is { Compound: null, Value: { } source } ? WithoutParentheses(source) : WithoutParentheses(value);

        static string TextOf(ExpressionSyntax value) => string.Join(' ', value.DescendantTokens().Select(t => t.Text));
    }

    private static bool IsWrittenElsewhere(AssignmentExpressionSyntax assignment, string name, Scope scope)
        => scope.Program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>().Any(f => f.Body is { } body && IsWrittenIn(body, name, [assignment]));

    private static bool IsWrittenIn(BlockStatementSyntax body, string name, AssignmentExpressionSyntax[] except)
        => body.DescendantNodesAndSelf().Any(n => n switch
        {
            AssignmentExpressionSyntax written => !except.Contains(written) && HlslWrite.RootOf(written.Left)?.Name == name,
            PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } prefix => HlslWrite.RootOf(prefix.Operand)?.Name == name,
            PostfixUnaryExpressionSyntax postfix => HlslWrite.RootOf(postfix.Operand)?.Name == name,
            InvocationExpressionSyntax call => call.ArgumentExpressions.Any(a => a is not BinaryExpressionSyntax && HlslWrite.RootOf(a)?.Name == name),
            _ => false,
        });

    private static ExpressionSyntax WithoutParentheses(ExpressionSyntax expression)
        => expression is ParenthesizedExpressionSyntax { Expression: { } inner } ? WithoutParentheses(inner) : expression;
}
