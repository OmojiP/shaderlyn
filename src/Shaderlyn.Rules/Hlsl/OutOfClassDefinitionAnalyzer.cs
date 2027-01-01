using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>構造体と名前空間の外に書いた関数 (<c>float S::f(int x) { … }</c>) に対応する宣言が、中に存在しないことを報告する (HL0411)。</summary>
/// <remarks>
/// 規則は、DXC 1.10 と FXC 10.1 の結果に基づく。
/// FXC は、<c>const</c> と <c>row_major</c> の有無や、別名と元の型の違いも、別の仮引数とみなす。
/// </remarks>
internal sealed class OutOfClassDefinitionAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.PrototypeMismatch;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (node is not FunctionDeclarationSyntax { QualifierTokens.IsDefaultOrEmpty: false, NameToken.IsMissing: false, IsOperator: false } function
            || scope.Compilation.IsSlang
            || !scope.Compilation.HasCompleteDependenciesAt(function))
        {
            return;
        }

        string[] path = [.. function.QualifierTokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text)];
        string owner = string.Join("::", path);
        ConditionMap conditions = scope.Compilation.GetConditionMap();

        if (path.Any(n => HlslDeclaredTypes.BuiltInNamespaces.Contains(n) || scope.Compilation.UnanalyzedIdentifiers.Contains(n) || scope.Compilation.Environment.IsDefinedByEngine(n)))
        {
            return;
        }

        if (FindOwners(function, path, scope.Program) is not (var owners, var isEnclosed))
        {
            return;
        }

        SymbolCondition written = PresenceOf(function, conditions);
        HlslAliasedTypes aliased = new(scope.Program.Tree);

        // 別名は、DXC では元の構造体を指す。
        if (owners.Length == 0 && path.Length == 1 && scope.Compilers == HlslCompilerSet.Dxc && aliased.IsAlias(path[0]) && aliased.Describe(path[0]) is { } target)
        {
            (owners, isEnclosed) = FindOwners(function, [target], scope.Program) ?? ([], true);
        }

        if (owners.Length == 0)
        {
            ReportMissingOwner(function, path, owner, scope);
            return;
        }

        if (owners.All(o => o is StructDeclarationSyntax { Keyword.Text: "interface" }) && scope.Compilers.HasFlag(HlslCompilerSet.Fxc))
        {
            scope.Report(function, function.NameToken, HlslCompilerSet.Fxc, $"インターフェース '{owner}' のメソッドは、外で定義できません");
        }

        FunctionDeclarationSyntax[] declared = [.. owners.SelectMany(MembersOf).Where(f => f.Name == function.Name && f.QualifierTokens.IsDefaultOrEmpty && Precedes(f, function))];
        HlslCompilerSet unmatched = HlslCompilerSet.None;
        SymbolCondition missing = SymbolCondition.Never;

        foreach (HlslCompilerSet compiler in new[] { HlslCompilerSet.Dxc, HlslCompilerSet.Fxc }.Where(c => scope.Compilers.HasFlag(c)))
        {
            SymbolCondition found = declared.Where(d => MayMatch(d, function, aliased, compiler, isGeneric: IsGeneric(d) || IsGeneric(function)))
                .Aggregate(SymbolCondition.Never, (all, d) => all.Or(PresenceOf(d, conditions)));
            SymbolCondition present = owners.Aggregate(SymbolCondition.Never, (all, o) => all.Or(conditions.GetCondition(o)));
            SymbolCondition when = written.And(present).And(found.Negate());

            if (!found.IsUnknown && !when.IsUnknown && conditions.IsPossible(when))
            {
                unmatched |= compiler;
                missing = missing.Or(when);
            }
        }

        if (unmatched != HlslCompilerSet.None)
        {
            string kind = owners[0] is NamespaceDeclarationSyntax ? "名前空間" : "構造体";
            string message = declared.Length == 0
                ? $"{kind} '{owner}' に、関数 '{function.Name}' の宣言が存在しません"
                : $"{kind} '{owner}' に、仮引数が同じ関数 '{function.Name}' の宣言が存在しません (宣言は{DescribeLine(declared[0], function)})";
            scope.Report(function, function.NameToken, unmatched, message, missing);
            return;
        }

        if (!isEnclosed)
        {
            scope.Report(function, function.NameToken, HlslCompilerSet.Dxc, $"'{owner}' を囲まない名前空間の中では、関数 '{owner}::{function.Name}' を定義できません");
            return;
        }

        if (function.Parent is not TemplateDeclarationSyntax && owners.All(IsGeneric))
        {
            scope.Report(function, function.NameToken, HlslCompilerSet.Dxc, $"テンプレートの構造体 '{owner}' のメソッドを外で定義する場合は、template<…> を付けてください");
            return;
        }

        foreach (FunctionDeclarationSyntax inner in declared.Where(d => !IsGeneric(d) && !IsGeneric(function) && MayMatch(d, function, aliased, HlslCompilerSet.Dxc, isGeneric: false)))
        {
            SymbolCondition both = PresenceOf(inner, conditions).And(written);

            if (both.IsUnknown || !conditions.IsPossible(both))
            {
                continue;
            }

            if (!function.IsDefinition)
            {
                scope.Report(
                    function,
                    function.NameToken,
                    owners[0] is NamespaceDeclarationSyntax ? HlslCompilerSet.Fxc : HlslCompilerSet.Both,
                    $"'{owner}' の外には、本体のない関数 '{function.Name}' を宣言できません",
                    PresenceOf(inner, conditions));
                return;
            }

            if (inner.IsDefinition)
            {
                scope.Report(function, function.NameToken, HlslCompilerSet.Both, $"関数 '{owner}::{function.Name}' は、{DescribeLine(inner, function)}で定義済みです", PresenceOf(inner, conditions));
                return;
            }
        }
    }

    private static void ReportMissingOwner(FunctionDeclarationSyntax function, string[] path, string owner, Scope scope)
    {
        // 別名は、DXC では元の構造体を指す。FXC では使用できない。
        bool isAlias = scope.Program.Tree.Root.TypeAliases.ContainsKey(path[0])
            || scope.Program.Tree.Root.Declarations.Any(d => d is TypedefDeclarationSyntax or IncompleteDeclarationSyntax { Tokens: [{ Text: "using" }, ..] } && d.DescendantTokens().Any(t => t.Text == path[0]));

        // using namespace で取り込んだ名前空間の構造体は、修飾せずに指定できる。
        if (!isAlias && scope.Program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "using"))
        {
            return;
        }

        scope.Report(
            function,
            function.QualifierTokens.First(t => t.Kind == ShaderSyntaxKind.IdentifierToken),
            isAlias ? HlslCompilerSet.Fxc : HlslCompilerSet.Both,
            isAlias ? $"別名 '{owner}' を使用して、構造体のメソッドを外で定義できません" : $"関数 '{function.Name}' を定義する位置より前に、構造体か名前空間の '{owner}' が宣言されていません");
    }

    /// <summary>修飾が指す構造体か名前空間。構成によって複数存在する場合がある。</summary>
    /// <returns>存在しない場合は空。特定できない場合は <see langword="null"/>。関数を囲む名前空間の中で見つけたかも返す。</returns>
    private static (ShaderSyntaxNode[] Owners, bool IsEnclosed)? FindOwners(FunctionDeclarationSyntax function, string[] path, AnalyzedProgram program)
    {
        string[] outer = [.. function.Ancestors().OfType<NamespaceDeclarationSyntax>().Select(n => n.Name).Reverse()];

        for (int depth = outer.Length; depth >= 0; depth--)
        {
            ShaderSyntaxNode[] current = [program.Tree.Root];

            foreach (string name in outer.Take(depth))
            {
                current = [.. current.SelectMany(Containers).Where(c => c is NamespaceDeclarationSyntax space && space.Name == name)];
            }

            if (!current.SelectMany(Containers).Any(c => NameOf(c) == path[0] && Precedes(c, function)))
            {
                continue;
            }

            foreach (string name in path)
            {
                current = [.. current.SelectMany(Containers).Where(c => NameOf(c) == name && Precedes(c, function))];
            }

            // 基底の構造体の中の型は、派生した構造体を通しても指定できる。
            return current.Length == 0 && path.Length > 1 ? null : (current, depth == outer.Length);
        }

        return ([], true);
    }

    private static string? NameOf(ShaderSyntaxNode container) => container switch
    {
        NamespaceDeclarationSyntax space => space.Name,
        StructDeclarationSyntax structure => structure.NameToken?.Text,
        _ => null,
    };

    /// <summary>中の構造体と名前空間。テンプレートと、変数と一緒に宣言した構造体を含む。</summary>
    private static IEnumerable<ShaderSyntaxNode> Containers(ShaderSyntaxNode container)
        => container.ChildNodesAndTokens().Select(c => c.Node).OfType<ShaderSyntaxNode>().SelectMany(c => c switch
        {
            NamespaceDeclarationSyntax or StructDeclarationSyntax => [c],
            TemplateDeclarationSyntax or VariableDeclarationSyntax => Containers(c),
            _ => Enumerable.Empty<ShaderSyntaxNode>(),
        });

    private static IEnumerable<FunctionDeclarationSyntax> MembersOf(ShaderSyntaxNode owner)
        => (owner switch
        {
            NamespaceDeclarationSyntax space => space.Members,
            StructDeclarationSyntax structure => structure.Members,
            _ => Enumerable.Empty<DeclarationSyntax>(),
        }).Select(m => m is TemplateDeclarationSyntax template ? template.Declaration : m).OfType<FunctionDeclarationSyntax>();

    private static bool IsGeneric(ShaderSyntaxNode node) => node is StructDeclarationSyntax { GenericParameterTokens.IsEmpty: false } || node.Ancestors().Any(a => a is TemplateDeclarationSyntax);

    /// <summary>宣言が、関数より前の位置にあるか。別のファイルの宣言と、マクロで書いた宣言は、前にあるものとして扱う。</summary>
    private static bool Precedes(ShaderSyntaxNode declaration, FunctionDeclarationSyntax function)
        => declaration.FirstToken is not { IsFromMacroExpansion: false } first || function.NameToken.IsFromMacroExpansion || !ReferenceEquals(first.Source, function.NameToken.Source)
           || first.Span.Start < function.NameToken.Span.Start;

    /// <summary>2 つの関数の仮引数が、同じ型になる可能性があるか。</summary>
    private static bool MayMatch(FunctionDeclarationSyntax declared, FunctionDeclarationSyntax defined, HlslAliasedTypes aliased, HlslCompilerSet compiler, bool isGeneric)
    {
        ParameterSyntax[] first = ParametersOf(declared);
        ParameterSyntax[] second = ParametersOf(defined);

        return first.Any(p => p.IsPack) || second.Any(p => p.IsPack)
            || (first.Length == second.Length && first.Zip(second).All(p => MayBeSame(p.First, p.Second)));

        static ParameterSyntax[] ParametersOf(FunctionDeclarationSyntax function) => [.. function.ParameterList.Where(p => p is { IsAbsenceMarker: false } && p.Type.Name != "void")];

        bool MayBeSame(ParameterSyntax before, ParameterSyntax after)
        {
            bool fxc = compiler == HlslCompilerSet.Fxc;

            if (CallCompatibility.DescribeHlslModifiers(before, fxc) != CallCompatibility.DescribeHlslModifiers(after, fxc))
            {
                return false;
            }

            string[] names = [before.Type.NameToken.Text, after.Type.NameToken.Text];

            if (fxc && names[0] != names[1] && names.Any(aliased.IsAlias))
            {
                return false;
            }

            ShaderSyntaxToken[] lengths = [.. before.ArrayRankTokens, .. before.Type.ArrayRanks];
            ShaderSyntaxToken[] others = [.. after.ArrayRankTokens, .. after.Type.ArrayRanks];

            if (lengths.Length != others.Length && !names.Any(aliased.IsAlias)
                && lengths.Concat(others).All(t => t.Kind is ShaderSyntaxKind.NumericLiteralToken or ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.CloseBracketToken))
            {
                return false;
            }

            return !lengths.Zip(others).Any(t => t is { First: { Kind: ShaderSyntaxKind.NumericLiteralToken } a, Second: { Kind: ShaderSyntaxKind.NumericLiteralToken } b } && a.Text != b.Text)
                && !(aliased.Describe(before.Type) is { } left && aliased.Describe(after.Type) is { } right && AreDifferent(left, right));
        }

        // 最小精度の型と固定幅の型は、指定によって同じ型になる。サンプラーとテクスチャには、同じ型を表す名前が複数存在する。
        bool AreDifferent(string left, string right)
        {
            if (left == right)
            {
                return false;
            }

            string[] parts = [HeadOf(left), HeadOf(right)];
            return !parts.All(MayBeAlias)
                && !(isGeneric && parts.Any(p => !HlslKeywords.IsKnownTypeName(p)))
                && !parts.All(p => p.Contains("sampler", StringComparison.OrdinalIgnoreCase))
                && (!string.Equals(parts[0], parts[1], StringComparison.OrdinalIgnoreCase) || parts[0] == parts[1]);
        }

        // 数値のベクトルと行列では、要素の型。
        static string HeadOf(string type)
        {
            string plain = type.StartsWith("const ", StringComparison.Ordinal) ? type["const ".Length..] : type;
            string[] parts = plain.Split('<', ',', '>');
            return parts is ["vector" or "matrix", { } element, ..] ? element : parts[0];
        }

        static bool MayBeAlias(string type) => type.Contains("_t", StringComparison.Ordinal) || type.StartsWith("min1", StringComparison.Ordinal) || type == "half";
    }

    /// <summary>関数がこの仮引数の組み合わせになる条件。マクロで書いた型は、関数の一部だけが構成ごとに複製される。</summary>
    private static SymbolCondition PresenceOf(FunctionDeclarationSyntax function, ConditionMap conditions)
        => function.ParameterList.Aggregate(conditions.GetCondition(function), (when, parameter) => when.And(conditions.GetCondition(parameter)));

    private static string DescribeLine(FunctionDeclarationSyntax declared, FunctionDeclarationSyntax defined)
    {
        Location at = declared.NameToken.GetLocation();
        string line = (at.LineSpan.Start.Line + 1).ToString(CultureInfo.InvariantCulture) + " 行目";
        return at.FilePath == defined.NameToken.GetLocation().FilePath ? $" {line}" : $" {Path.GetFileName(at.FilePath)} の {line}";
    }
}
