using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang で、同じ範囲 (ファイル・名前空間・構造体・ブロック) の同じ名前を 2 つ以上の宣言に使用しているコードを検査する (CF0314)。</summary>
/// <remarks>関数どうし・関数の外の変数どうし・構造体どうしの重複は、ほかの検査が報告する。<c>extension</c> のメンバーは、元の型のメンバーと重複できる。</remarks>
internal sealed class SlangRedeclarationAnalyzer : SemanticRuleAnalyzer
{
    private enum Kind
    {
        Function,
        Variable,
        Property,
        Structure,
        Type,
        Namespace,
        Enumerator,
        ConstantBuffer,
    }

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.Redeclaration];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<Location> reported = [];
        ConditionMap conditions = compilation.GetConditionMap();

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CompilationUnitSyntax root = program.Tree.Root;

            // 同じ名前の名前空間は、1 つの範囲になる。
            Dictionary<string, List<(Kind Kind, ShaderSyntaxToken Name)>> namespaces = new(StringComparer.Ordinal);
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
            Collect(root.Declarations, string.Empty);

            foreach ((string path, List<(Kind, ShaderSyntaxToken)> names) in namespaces)
            {
                Check(names, (first, second) => path.Length == 0 && first == second && first is Kind.Variable or Kind.Structure);
            }

            foreach (ShaderSyntaxNode node in root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                if (node is StructDeclarationSyntax { OpenBrace: { } open, CloseBrace: { } close } structure)
                {
                    // extension のメンバーは、構文解析が元の型のメンバーに追加している。
                    Check(structure.Members.SelectMany(NamesOf).Where(n => n.Name.Span.Start > open.Span.Start && n.Name.Span.End <= close.Span.Start), (first, second) => first == second && first == Kind.Variable);
                }
                else if (node is BlockStatementSyntax block)
                {
                    Check(block.Statements.OfType<LocalDeclarationStatementSyntax>().SelectMany(s => NamesOf(s.Declaration)), (first, second) => first == second && first is Kind.Variable or Kind.Structure);
                }
            }

            void Collect(ImmutableArray<DeclarationSyntax> declarations, string path)
            {
                if (!namespaces.TryGetValue(path, out List<(Kind, ShaderSyntaxToken)>? names))
                {
                    namespaces.Add(path, names = []);
                }

                foreach (DeclarationSyntax declaration in declarations)
                {
                    names.AddRange(NamesOf(declaration));

                    if (declaration is NamespaceDeclarationSyntax { NameToken: { } name } inner)
                    {
                        Collect(inner.Members, path + SlangNamespaceScopes.PathOf(inner, tokens));
                    }
                }
            }
        }

        IEnumerable<(Kind Kind, ShaderSyntaxToken Name)> NamesOf(DeclarationSyntax declaration)
        {
            if (!conditions.IsAlwaysPresent(declaration))
            {
                return [];
            }

            return declaration switch
            {
                FunctionDeclarationSyntax { OwnerName: null } function => [(Kind.Function, function.NameToken)],
                StructDeclarationSyntax { NameToken: { } name } => [(Kind.Structure, name)],
                EnumDeclarationSyntax enumeration => [
                    .. enumeration.NameToken is { } name ? [(Kind.Type, name)] : Array.Empty<(Kind, ShaderSyntaxToken)>(),
                    .. enumeration.MembersNeedQualification ? [] : enumeration.Members.Where(conditions.IsAlwaysPresent).Select(m => (Kind.Enumerator, m.NameToken))],
                VariableDeclarationSyntax variables => variables.Variables.Select(v => (Kind.Variable, v.NameToken)),
                ConstantBufferDeclarationSyntax { NameToken: { } name } => [(Kind.ConstantBuffer, name)],
                NamespaceDeclarationSyntax { NameToken: { } name } => [(Kind.Namespace, name)],
                TypedefDeclarationSyntax typedef when AliasOf(typedef.Tokens) is { } alias => [(Kind.Type, alias)],
                IncompleteDeclarationSyntax incomplete => NameOf(incomplete.Tokens),
                _ => [],
            };
        }

        void Check(IEnumerable<(Kind Kind, ShaderSyntaxToken Name)> names, Func<Kind, Kind, bool> isReportedElsewhere)
        {
            Dictionary<string, List<(Kind Kind, ShaderSyntaxToken Name)>> declared = new(StringComparer.Ordinal);

            foreach ((Kind kind, ShaderSyntaxToken name) in names)
            {
                // 取り込んだファイルの宣言とは比較しない。import したモジュールの名前は、このファイルの宣言で隠せる。
                // 定義の見つからないマクロを前に書いた宣言は、名前が void の変数として解析される。
                if (name.IsMissing || name.Text is "" or "void" || !compilation.IsReportable(name))
                {
                    continue;
                }

                if (!declared.TryGetValue(name.Text, out List<(Kind Kind, ShaderSyntaxToken Name)>? earlier))
                {
                    declared.Add(name.Text, [(kind, name)]);
                    continue;
                }

                if (earlier.FirstOrDefault(e => Conflicts(e.Kind, kind)) is { Name: { } first } conflict
                    && !ReferenceEquals(first, name)
                    && !isReportedElsewhere(conflict.Kind, kind)
                    && first.GetLocation() is { } firstLocation
                    && name.GetLocation() is { } location
                    && firstLocation != location
                    && reported.Add(location))
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.Redeclaration, location, name.Text,
                        (firstLocation.LineSpan.Start.Line + 1).ToString(CultureInfo.InvariantCulture)));
                }

                earlier.Add((kind, name));
            }
        }
    }

    /// <summary>同じ範囲で、同じ名前を使用できない宣言の組か。後に宣言した列挙子は、前の宣言と重複できる。</summary>
    private static bool Conflicts(Kind first, Kind second)
        => first == Kind.ConstantBuffer || second == Kind.ConstantBuffer
            ? first == second
            : second != Kind.Enumerator && (first != second || first is not (Kind.Function or Kind.Namespace));

    /// <summary><c>typedef</c> の別名。配列の長さは含めない。</summary>
    internal static ShaderSyntaxToken? AliasOf(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int end = tokens.Length;

        while (end > 1 && tokens[end - 1].Kind == ShaderSyntaxKind.CloseBracketToken)
        {
            while (end > 1 && tokens[--end].Kind != ShaderSyntaxKind.OpenBracketToken)
            {
            }
        }

        return end > 1 && tokens[end - 1].Kind == ShaderSyntaxKind.IdentifierToken ? tokens[end - 1] : null;
    }

    /// <summary>構文木に残らない宣言 (<c>typealias</c>・<c>associatedtype</c>・<c>property</c>・本体のない <c>struct</c>) の名前。</summary>
    private static IEnumerable<(Kind Kind, ShaderSyntaxToken Name)> NameOf(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        for (int i = 0; i + 1 < tokens.Length && tokens[i].Kind == ShaderSyntaxKind.IdentifierToken; i++)
        {
            switch (tokens[i].Text)
            {
                case "extern" or "export":
                    return [];

                case "typealias" or "associatedtype" or "struct" or "class" when tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken:
                    return [(Kind.Type, tokens[i + 1])];

                // property A : int { … } と property int A { … }
                case "property" when i + 2 < tokens.Length && tokens[i + 2].Kind == ShaderSyntaxKind.ColonToken:
                    return [(Kind.Property, tokens[i + 1])];

                case "property":
                {
                    int end = i + 1;

                    while (end < tokens.Length && tokens[end].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken))
                    {
                        end++;
                    }

                    return tokens[end - 1].Kind == ShaderSyntaxKind.IdentifierToken && end - 1 > i + 1 ? [(Kind.Property, tokens[end - 1])] : [];
                }

                case "import" or "__import" or "module" or "implementing" or "__include" or "extension" or "__extension" or "__subscript" or "__func_extension":
                    return [];
            }
        }

        return [];
    }
}
