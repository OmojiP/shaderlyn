using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Rules;

/// <summary>テンプレートの引数によって決まる型の中の型 (<c>T::type</c>・<c>G&lt;T&gt;::type</c>) に、<c>typename</c> を付けていない箇所を報告する (HL0423)。</summary>
/// <remarks>
/// 規則は DXC 1.8 と 1.10 の実測に基づく。DXC は、<c>typename</c> のない名前を値の名前とみなす。
/// 継承元と、関数テンプレートの明示的な型引数では省略できる。
/// </remarks>
internal sealed class DependentTypeNameAnalyzer : HlslNodeAnalyzer
{
    private const string Typename = "typename";

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.MissingTypename;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (node is TemplateDeclarationSyntax template)
        {
            foreach (HlslTemplateParameter parameter in HlslTemplateParameter.Read(template).Where(p => p is { IsType: true, Default.IsEmpty: false }))
            {
                CheckType(parameter.Default, template, scope, mayOmit: false);
            }

            return;
        }

        if (!node.Ancestors().OfType<TemplateDeclarationSyntax>().Any())
        {
            return;
        }

        switch (node)
        {
            case TypeSyntax type:
                CheckType(HlslTemplates.TokensOf(type), type, scope, mayOmit: type.ModifierTokens.Any(m => m.Text == Typename) || (type.Parent is StructDeclarationSyntax structure && structure.BaseTypes.Contains(type)));
                break;

            case GenericNameExpressionSyntax generic:
                CheckType(HlslTemplates.TokensOf(generic), generic, scope, mayOmit: true);
                break;

            case TypedefDeclarationSyntax or IncompleteDeclarationSyntax when HlslTemplates.AliasTokens(node) is { } aliased:
                CheckType(aliased, node, scope, mayOmit: false);
                break;
        }
    }

    /// <summary>型として書いたトークンの並びと、その中の型引数を検査する。</summary>
    /// <param name="tokens">型のトークン。</param>
    /// <param name="at">名前を解決する位置。</param>
    /// <param name="scope">検査する木と報告先。</param>
    /// <param name="mayOmit">外側の名前に <c>typename</c> が必要でないか。</param>
    private static void CheckType(ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxNode at, Scope scope, bool mayOmit)
    {
        while (tokens is [{ Text: Typename or "const" } prefix, ..])
        {
            tokens = tokens.RemoveAt(0);
            mayOmit |= prefix.Text == Typename;
        }

        if (!tokens.Any(t => t.Kind == ShaderSyntaxKind.ColonColonToken) || HlslTemplates.For(scope.Compilation, scope.Program) is not { } templates)
        {
            return;
        }

        List<Part> parts = Split(tokens);

        if (!mayOmit && parts.Count > 1 && IsDependent(parts, at, templates))
        {
            string name = string.Concat(tokens.Select(t => t.Text));
            scope.Report(at, tokens[0], HlslCompilerSet.Dxc, $"テンプレートの引数によって決まる型 '{name}' の前に、typename が必要です。typename {name} と書いてください");
        }

        for (int i = 0; i < parts.Count; i++)
        {
            for (int k = 0; k < parts[i].Arguments.Count; k++)
            {
                if (templates.IsTypeParameter([.. parts.Take(i + 1).Select(p => p.Name.Text)], k, at))
                {
                    CheckType(parts[i].Arguments[k], at, scope, mayOmit: false);
                }
            }
        }
    }

    /// <summary>最後の名前を探す先が、囲むテンプレートの引数によって決まるか。</summary>
    private static bool IsDependent(List<Part> parts, ShaderSyntaxNode at, HlslTemplates templates)
    {
        HashSet<string> parameters = [.. at.Ancestors().Prepend(at).OfType<TemplateDeclarationSyntax>().SelectMany(t => t.ParameterNames)];

        return !IsCurrentInstantiation(parts[0], at)
            && parts.SkipLast(1).Any(p => p.Arguments.Any(a => Mentions(a, 0)) || (p == parts[0] && p.Arguments.Count == 0 && Mentions([p.Name], 0)));

        // 引数か、引数を使用する型の別名を含むか。値の引数で決まる型 (I<N>) も含む。
        bool Mentions(ImmutableArray<ShaderSyntaxToken> tokens, int depth)
            => tokens.Where((t, i) => t.Kind == ShaderSyntaxKind.IdentifierToken && (i == 0 || tokens[i - 1].Kind is not (ShaderSyntaxKind.ColonColonToken or ShaderSyntaxKind.DotToken)))
                .Any(t => parameters.Contains(t.Text) || (depth < 8 && templates.AliasedTokens(t.Text, at) is { } aliased && Mentions(aliased, depth + 1)));
    }

    /// <summary>囲む構造体のテンプレート自身 (<c>H</c> か <c>H&lt;T&gt;</c>) を指すか。その中の型は、引数を当てはめる前に特定できる。</summary>
    private static bool IsCurrentInstantiation(Part head, ShaderSyntaxNode at)
    {
        foreach (ShaderSyntaxNode ancestor in at.Ancestors().Prepend(at))
        {
            // 構造体の外でのメソッドの定義では、メソッドの名前より後ろだけが、構造体の中として扱われる。
            bool isOwner = ancestor is StructDeclarationSyntax structure ? structure.Name == head.Name.Text
                : ancestor is FunctionDeclarationSyntax { QualifierTokens: [{ } owner, ..] } function && owner.Text == head.Name.Text && !at.Ancestors().Prepend(at).Contains(function.ReturnType);

            if (isOwner && (head.Arguments.Count == 0
                || (ancestor.Parent is TemplateDeclarationSyntax template && head.Arguments.All(a => a.Length == 1) && head.Arguments.Select(a => a[0].Text).SequenceEqual(template.ParameterNames))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>::</c> で区切った名前と、その型引数。</summary>
    private sealed record Part(ShaderSyntaxToken Name, List<ImmutableArray<ShaderSyntaxToken>> Arguments);

    /// <summary>トークンの並びを、<c>::</c> で区切った名前に分ける。名前の後ろの配列の次元などは含めない。</summary>
    private static List<Part> Split(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        List<Part> parts = [];
        int i = tokens is [{ Kind: ShaderSyntaxKind.ColonColonToken }, ..] ? 1 : 0;

        while (i < tokens.Length && tokens[i].Kind == ShaderSyntaxKind.IdentifierToken)
        {
            ShaderSyntaxToken name = tokens[i++];
            List<ImmutableArray<ShaderSyntaxToken>> arguments = [];

            if (i < tokens.Length && tokens[i].Text == "<")
            {
                arguments = VectorTypeArgumentAnalyzer.ReadArguments(tokens, i + 1);
                i = arguments is [.., { IsEmpty: false } last] ? tokens.IndexOf(last[^1], i) + (last[^1].Text == ">>" ? 1 : 2) : i + 2;
            }

            parts.Add(new Part(name, arguments));

            if (i >= tokens.Length || tokens[i].Kind != ShaderSyntaxKind.ColonColonToken)
            {
                break;
            }

            i++;
        }

        return parts;
    }
}
