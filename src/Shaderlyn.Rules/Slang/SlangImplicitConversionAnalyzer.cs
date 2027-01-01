using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の <c>extension</c> に書いた <c>__init</c> による変換のうち、変換の方法が 2 つ以上あって決まらないもの (HL0511) と、暗黙には使用できないもの (CF0410) を検査する。</summary>
internal sealed class SlangImplicitConversionAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.AmbiguousCall, HlslRuleDescriptors.ValueNotConvertible];

    /// <summary><c>extension</c> の <c>__init</c> が、構造体の値からの明示的な変換を宣言しているか。</summary>
    internal static bool Converts(CompilationUnitSyntax root, string from, string to)
        => ExtensionsOf(root, to).Any(e => InitializersOf(e).Any(f => f.ParameterList.ToArray() is [{ IsArray: false, Type.NameToken.Text: var type }] && type == from));

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CompilationUnitSyntax root = program.Tree.Root;

            if (!root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>().Any(e => IsExtension(e) && InitializersOf(e).Any()))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
            Dictionary<ShaderSyntaxToken, int> index = new(ReferenceEqualityComparer.Instance);

            for (int i = 0; i < tokens.Length; i++)
            {
                index[tokens[i]] = i;
            }

            bool is202c = SlangLanguageVersion.Of(compilation, root) > 2026;

            foreach (ShaderSyntaxNode node in root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                switch (node)
                {
                    case InvocationExpressionSyntax call when call.ArgumentExpressions.ToArray() is [var only] && StructureOf(call) is var (structure, written):
                        CheckConstruction(structure, written, only);
                        CheckConversion(structure.Name, only);
                        break;

                    case InvocationExpressionSyntax { HasTypeArguments: false, Target: IdentifierExpressionSyntax { Name: var name } } call when compilation.GetFunctionDeclarations(name, program) is [{ GenericParameterTokens.IsDefaultOrEmpty: true } callee]:
                        foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in callee.ParameterList.Zip(call.ArgumentExpressions))
                        {
                            CheckConversion(parameter.IsArray ? null : NameOf(parameter.Type), argument);
                        }

                        break;

                    case InvocationExpressionSyntax { HasTypeArguments: false, Target: IdentifierExpressionSyntax { Name: var name } } call when is202c && call.ArgumentExpressions.ToArray() is [var passed]
                                                                                                                                                   && compilation.GetFunctionDeclarations(name, program) is { Length: > 1 } overloads:
                        CheckOverloads(overloads, passed);
                        break;

                    case VariableDeclaratorSyntax { IsArray: false, Initializer: { } initializer, Parent: VariableDeclarationSyntax declaration }:
                        CheckConversion(NameOf(declaration.Type), initializer);
                        CheckExplicitOnly(NameOf(declaration.Type), initializer);
                        break;

                    case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken, Left: IdentifierExpressionSyntax target } assignment:
                        CheckConversion(DeclaredTypeOf(target) is { } assigned ? NameOf(assigned) : null, assignment.Right);
                        break;
                }
            }

            (StructDeclarationSyntax Structure, ImmutableArray<ShaderSyntaxToken> Arguments)? StructureOf(InvocationExpressionSyntax call)
                => (call.Target switch { GenericNameExpressionSyntax generic => generic.Name, IdentifierExpressionSyntax identifier => identifier.Name, _ => null }) is { } name
                   && program.Structs.Where(s => s.Name == name).ToArray() is [{ BaseType: null } only] ? (only, call.Target is GenericNameExpressionSyntax { TypeArguments: var given } ? given : call.TypeArgumentTokens) : null;

            // __implicit_conversion(100) は構文木に含まれないため、宣言の前のトークンから調べる。
            int? CostOf(FunctionDeclarationSyntax initializer)
            {
                for (int i = index.GetValueOrDefault(initializer.NameToken) - 1; i > 0 && tokens[i].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.SemicolonToken); i--)
                {
                    if (tokens[i].Text == "__implicit_conversion" && int.TryParse(tokens[i + 2].Text, out int cost))
                    {
                        return cost;
                    }
                }

                return null;
            }

            bool IsImplicit(FunctionDeclarationSyntax initializer) => CostOf(initializer) is not null;

            // S(a) の a を、S の __init の仮引数の型 (int64_t と uint64_t) へ変換する extension が 2 つ以上ある。
            void CheckConstruction(StructDeclarationSyntax structure, ImmutableArray<ShaderSyntaxToken> written, ExpressionSyntax argument)
            {
                if (DeclaredTypeOf(argument) is not { } type || program.Structs.Where(s => s.Name == type.NameToken.Text).ToArray() is not [{ BaseType: null }])
                {
                    return;
                }

                FunctionDeclarationSyntax[] accepting = [.. structure.Members.OfType<FunctionDeclarationSyntax>().Where(f => f.Name == "__init" && f.ParameterList.Count() == 1)];

                // 構造体の値をそのまま受け取る __init がある場合は、その __init に決まる。
                if (accepting.Any(f => f.ParameterList.First().Type is var direct && direct.NameToken.Text == type.NameToken.Text && !HasOtherArgument(structure, written, f, direct, type)))
                {
                    return;
                }

                string[] through = [.. accepting.Select(f => f.ParameterList.First().Type.NameToken.Text).Distinct().Where(t => Converts(root, type.NameToken.Text, t))];

                if (through.Length > 1)
                {
                    Report(argument, structure.Name, $"{type.NameToken.Text} から {string.Join(" と ", through)} を経由する {through.Length} 個の変換");
                }
            }

            // 多重定義した関数の仮引数のうち、変換の番号 (__implicit_conversion(100) の 100) が最も小さいものへの変換。
            void CheckOverloads(ImmutableArray<FunctionDeclarationSyntax> overloads, ExpressionSyntax argument)
            {
                if (overloads.Any(o => o.ParameterList.Count() != 1 || !o.GenericParameterTokens.IsDefaultOrEmpty || NameOf(o.ParameterList.First().Type) is not { } name || !program.Structs.Any(s => s.Name == name)))
                {
                    return;
                }

                (string Target, int? Cost)[] costs = [.. overloads.Select(o => NameOf(o.ParameterList.First().Type)!).Distinct()
                    .Select(t => (t, ExtensionsOf(root, t).SelectMany(InitializersOf).Select(CostOf).Min()))];

                if (costs.All(c => c.Cost is not null) && costs.OrderBy(c => c.Cost).ToArray() is [var first, var second, ..] && first.Cost < second.Cost)
                {
                    CheckConversion(first.Target, argument);
                }
            }

            // extension int64_t { __init(S s) } は、int64_t(s) と書いたときだけ使用される。
            void CheckExplicitOnly(string? target, ExpressionSyntax value)
            {
                if (target is not null && compilation.TypeSystem.TryDescribeNumeric(target, out _) && DeclaredTypeOf(value) is { OpenAngle: null } type && Converts(root, type.NameToken.Text, target)
                    && !ExtensionsOf(root, target).SelectMany(InitializersOf).Any(IsImplicit) && compilation.IsReportable(value) && value.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ValueNotConvertible, location, target, type.NameToken.Text, $"extension の __init による変換は、{target}(…) と書いたときだけ使用されます。"));
                }
            }

            // Slang 202c の、__implicit_conversion を付けたジェネリックの __init が 2 つ以上適合する変換。以前のバージョンでは、1 つに決まる。
            void CheckConversion(string? target, ExpressionSyntax value)
            {
                if (target is null || !program.Structs.Any(s => s.Name == target) || binder.GetEvaluatorFor(value).Evaluate(value) is not { } type
                    || !compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
                {
                    return;
                }

                FunctionDeclarationSyntax[] conversions = [.. ExtensionsOf(root, target).SelectMany(InitializersOf).Where(f => f.ParameterList.Count() == 1 && IsImplicit(f))];
                bool?[] accepts = [.. conversions.Select(f => Accepts(f, shape))];
                int count = accepts.Count(a => a == true);

                // 数を受け取る __init が 1 つもない構造体。
                if (count == 0 && conversions.Length > 0 && accepts.All(a => a == false) && ExtensionsOf(root, target).SelectMany(InitializersOf).Count() == conversions.Length
                    && compilation.IsReportable(value) && value.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ValueNotConvertible, location, target, type, $"{target} の __init は、どれも {type} の値を受け取りません。"));
                    return;
                }

                if (is202c && count > 1 && !accepts.Contains(null) && conversions.All(f => !f.GenericParameterTokens.IsDefaultOrEmpty))
                {
                    Report(value, target, $"{type} からの {count} 個の変換");
                }
            }

            // __init<T : IFloat, let N : int>(T value) where T : IWidth<N> が、数の型の値を受け取るか。特定できない制約がある場合は null。
            bool? Accepts(FunctionDeclarationSyntax initializer, ShaderNumericShape shape)
            {
                string parameter = initializer.ParameterList.First().Type.NameToken.Text;

                // where の制約は構文木に含まれないため、仮引数の後ろのトークンから調べる。
                ShaderSyntaxToken[] constraints = index.TryGetValue(initializer.CloseParen, out int close) ? [.. tokens.Skip(close + 1).TakeWhile(t => t.Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken))] : [];

                foreach (string bound in BoundsOf([.. initializer.GenericParameterTokens, .. constraints], parameter))
                {
                    bool? satisfies = bound switch
                    {
                        "IFloat" or "__BuiltinFloatingPointType" => shape.BaseName is "float" or "half" or "double",
                        "IArithmetic" => shape.BaseName != "bool",
                        _ when program.Structs.Any(s => s.Name == bound && s.Keyword.Text == "interface") => ConformsByExtension(shape, bound),
                        _ => null,
                    };

                    if (satisfies != true)
                    {
                        return satisfies;
                    }
                }

                return true;
            }

            // extension vector<T, N> : IWidth<N>
            bool ConformsByExtension(ShaderNumericShape shape, string face)
                => root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>().Where(IsExtension).Any(e => HeaderOf(e) is { Length: > 0 } header
                    && header.SkipWhile(t => t.Kind != ShaderSyntaxKind.ColonToken).Any(t => t.Text == face)
                    && header[0].Text == (shape.Kind switch { ShaderNumericKind.Vector => "vector", ShaderNumericKind.Matrix => "matrix", _ => shape.BaseName }));

            TypeSyntax? DeclaredTypeOf(ExpressionSyntax value)
                => value is IdentifierExpressionSyntax identifier && binder.ResolveName(identifier).Candidates is [{ Type.IsArray: false } candidate]
                    ? candidate.Declarator switch { ParameterSyntax parameter => parameter.Type, VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => declaration.Type, _ => null } is { IsPointer: false } type ? type : null
                    : null;

            void Report(ExpressionSyntax at, string name, string candidates)
            {
                if (compilation.IsReportable(at) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.AmbiguousCall, location, name, candidates, "。変換する型を指定して値を作成してください"));
                }
            }
        }
    }

    /// <summary>構造体の仮引数を使用した <c>__init</c> の仮引数の型 (<c>Foo&lt;U, addrSpace&gt;</c>) に、値の型と異なる型引数があるか。</summary>
    private static bool HasOtherArgument(StructDeclarationSyntax structure, ImmutableArray<ShaderSyntaxToken> written, FunctionDeclarationSyntax initializer, TypeSyntax parameter, TypeSyntax value)
    {
        string[] names = structure.GenericParameterTokens.IsDefaultOrEmpty ? [] : SlangGenericNames.Of(structure.GenericParameterTokens);
        string[] given = Parts(written), expected = Parts(parameter.TemplateArguments), actual = Parts(value.TemplateArguments);
        string[] own = initializer.GenericParameterTokens.IsDefaultOrEmpty ? [] : SlangGenericNames.Of(initializer.GenericParameterTokens);

        return expected.Length == actual.Length && names.Length == given.Length
               && expected.Zip(actual).Any(p => !own.Contains(p.First) && Array.IndexOf(names, p.First) is >= 0 and var index && given[index] != p.Second);

        static string[] Parts(ImmutableArray<ShaderSyntaxToken> tokens)
            => tokens.IsDefaultOrEmpty ? [] : string.Concat(tokens.Select(t => t.Kind == ShaderSyntaxKind.ColonColonToken ? "." : t.Text)).Split(',');
    }

    private static string? NameOf(TypeSyntax type) => type is { IsPointer: false, OpenAngle: null, ArrayRanks.IsEmpty: true } ? type.NameToken.Text : null;

    private static bool IsExtension(IncompleteDeclarationSyntax declaration) => HeaderOf(declaration) is not null;

    /// <summary><c>extension</c> の対象の型から後ろの、本体の前のトークン。</summary>
    private static ShaderSyntaxToken[]? HeaderOf(IncompleteDeclarationSyntax declaration)
    {
        ShaderSyntaxToken[] header = [.. declaration.Tokens.TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBraceToken)];
        int at = Array.FindIndex(header, t => t.Text == "extension");

        if (at < 0)
        {
            return null;
        }

        at++;

        // extension<T> の型の仮引数。
        for (int depth = 0; at < header.Length && (depth > 0 || header[at].Kind == ShaderSyntaxKind.LessThanToken); at++)
        {
            depth += header[at].Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, _ => 0 };
        }

        return header[at..];
    }

    private static IEnumerable<ShaderSyntaxNode> ExtensionsOf(CompilationUnitSyntax root, string type)
        => root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>().Where(e => HeaderOf(e) is [{ } name, ..] && name.Text == type).Cast<ShaderSyntaxNode>()
            // ファイルの構造体への extension のメソッドは、構造体のメンバーになる。
            .Concat(root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.Name == type));

    private static IEnumerable<FunctionDeclarationSyntax> InitializersOf(ShaderSyntaxNode owner)
        => (owner switch { IncompleteDeclarationSyntax extension => extension.BodyMembers, StructDeclarationSyntax structure => structure.Members, _ => [] }).OfType<FunctionDeclarationSyntax>().Where(f => f.Name == "__init");

    /// <summary>型の仮引数の制約 (<c>T : IFloat</c> と <c>where T : IWidth&lt;N&gt;</c>) のインターフェイス。</summary>
    private static IEnumerable<string> BoundsOf(ShaderSyntaxToken[] tokens, string parameter)
    {
        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            if (tokens[i].Text == parameter && tokens[i + 1].Kind == ShaderSyntaxKind.ColonToken)
            {
                yield return tokens[i + 2].Text;
            }
        }
    }
}
