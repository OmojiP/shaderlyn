using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary><c>dyn interface</c> の宣言と、それを継承する型の制約を検査する (SG0381)。</summary>
/// <remarks>フィールドの制約はすべてのバージョンにあり、ほかの制約は言語のバージョン 2026 以降だけにある。</remarks>
internal sealed class SlangDynInterfaceAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.DynInterface];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<ShaderSyntaxToken> reported = new(ReferenceEqualityComparer.Instance);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ShaderSyntaxToken[] tokens = [.. program.Tree.PreprocessResult.Tokens.Where(t => !t.IsMissing)];
            Dictionary<string, bool> interfaces = FindInterfaces(tokens);

            if (!interfaces.ContainsValue(true))
            {
                continue;
            }

            CheckFields(program, tokens, interfaces, Report);

            if (SlangLanguageVersion.Of(compilation, program.Tree.Root) >= 2026)
            {
                CheckDeclarations(tokens, interfaces, Report);
            }
        }

        void Report(ShaderSyntaxToken token, string message)
        {
            if (compilation.IsReportable(token) && token.GetLocation() is { } location && reported.Add(token))
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.DynInterface, location, message));
            }
        }
    }

    /// <summary>インターフェイスの名前と、<c>dyn</c> を付けているか。</summary>
    private static Dictionary<string, bool> FindInterfaces(ShaderSyntaxToken[] tokens)
    {
        Dictionary<string, bool> found = new(StringComparer.Ordinal);

        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Text == "interface" && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                found[tokens[i + 1].Text] = IsDyn(tokens, i);
            }
        }

        return found;
    }

    private static bool IsDyn(ShaderSyntaxToken[] tokens, int keyword)
        => tokens.Take(keyword).Reverse().TakeWhile(t => t.Text is "dyn" or "public" or "internal" or "private" or "export").Any(t => t.Text == "dyn");

    /// <summary>構造体とクラスの、基底の <c>dyn interface</c> で使用できないフィールド (E33079〜E33081)。</summary>
    private static void CheckFields(AnalyzedProgram program, ShaderSyntaxToken[] tokens, Dictionary<string, bool> interfaces, Action<ShaderSyntaxToken, string> report)
    {
        SlangTypeContents types = new(program);

        foreach (StructDeclarationSyntax type in program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>())
        {
            if (type is not { Keyword.Text: "struct" or "class", NameToken: { } name }
                || BaseNames(tokens, Array.IndexOf(tokens, name) + 1).FirstOrDefault(interfaces.GetValueOrDefault) is not { } parent)
            {
                continue;
            }

            foreach (VariableDeclarationSyntax field in type.Fields)
            {
                ShaderSyntaxToken[] fieldType = [.. field.Type.DescendantTokens()];

                // slangc は、Tuple の型引数を検査しない。
                string? kind = field.Type.NameToken.Text == "Tuple" ? null
                    : types.Contains(fieldType, IsOpaque) ? "テクスチャやバッファなどのリソース"
                    : types.Contains(fieldType, n => n is "RayQuery" or "HitObject" || types.Find(n)?.LeadingAttributes.Any(a => a.Name == "__NonCopyableType") == true) ? "コピーできない型"
                    : null;

                foreach (VariableDeclaratorSyntax variable in field.Variables)
                {
                    ImmutableArray<ShaderSyntaxToken> ranks = variable.AllArrayRanks;
                    bool unsized = ranks.Where((t, i) => i > 0 && t.Kind == ShaderSyntaxKind.CloseBracketToken && ranks[i - 1].Kind == ShaderSyntaxKind.OpenBracketToken).Any();

                    if ((unsized ? "大きさを決めない配列" : kind) is { } problem)
                    {
                        report(variable.NameToken, $"dyn interface '{parent}' を継承する '{name.Text}' のフィールドに、{problem}は使用できません。");
                    }
                }
            }
        }
    }

    private static bool IsOpaque(string name)
        => SlangTypeContents.IsShaderResource(name)
           || name is "SamplerState" or "SamplerComparisonState" or "ConstantBuffer" or "TextureBuffer" or "AppendStructuredBuffer" or "ConsumeStructuredBuffer" or "RaytracingAccelerationStructure"
               or "RasterizerOrderedBuffer" or "RasterizerOrderedStructuredBuffer" or "RasterizerOrderedByteAddressBuffer" or "RasterizerOrderedTexture2D"
               or "Sampler1D" or "Sampler2D" or "Sampler3D" or "SamplerCube" or "FeedbackTexture2D" or "FeedbackTexture2DArray";

    private static void CheckDeclarations(ShaderSyntaxToken[] tokens, Dictionary<string, bool> interfaces, Action<ShaderSyntaxToken, string> report)
    {
        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            if (tokens[i].Text is "extension" or "__extension")
            {
                int extended = SkipAngles(tokens, i + 1);

                if (BaseNames(tokens, extended + 1).FirstOrDefault(interfaces.GetValueOrDefault) is { } added)
                {
                    report(tokens[extended], $"extension で dyn interface '{added}' を継承させることはできません。型の宣言で継承してください。");
                }

                continue;
            }

            if (tokens[i].Text is not ("struct" or "class" or "interface") || tokens[i + 1].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                continue;
            }

            ShaderSyntaxToken name = tokens[i + 1];
            bool generic = tokens[i + 2].Kind == ShaderSyntaxKind.LessThanToken;
            bool dyn = tokens[i].Text == "interface" && IsDyn(tokens, i);
            string[] parents = [.. BaseNames(tokens, i + 2)];

            if (dyn && generic)
            {
                report(name, $"dyn interface '{name.Text}' に型引数は書けません。");
            }
            else if (generic && parents.FirstOrDefault(interfaces.GetValueOrDefault) is { } inherited)
            {
                report(name, $"ジェネリックの型 '{name.Text}' は、dyn interface '{inherited}' を継承できません。");
            }
            else if (dyn && parents.FirstOrDefault(p => interfaces.TryGetValue(p, out bool isDyn) ? !isDyn : p is "IDifferentiable" or "IArithmetic" or "IFloat") is { } other)
            {
                report(name, $"dyn interface '{name.Text}' は、dyn の付いていないインターフェイス '{other}' を継承できません。");
            }

            if (dyn && Array.FindIndex(tokens, i, t => t.Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken) is >= 0 and var open
                && tokens[open].Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                CheckMembers(tokens, open + 1, report);
            }
        }
    }

    /// <summary>dyn interface のメンバー (E33073〜E33076)。</summary>
    private static void CheckMembers(ShaderSyntaxToken[] tokens, int start, Action<ShaderSyntaxToken, string> report)
    {
        while (start < tokens.Length && tokens[start].Kind != ShaderSyntaxKind.CloseBraceToken)
        {
            int end = Array.FindIndex(tokens, start, t => t.Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken);

            if (end < 0)
            {
                return;
            }

            CheckMember(tokens[start..end], tokens[end].Kind == ShaderSyntaxKind.OpenBraceToken, report);

            for (int depth = 0; end < tokens.Length; end++)
            {
                depth += tokens[end].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

                if (depth == 0)
                {
                    break;
                }
            }

            start = end + 1;
        }
    }

    private static void CheckMember(ShaderSyntaxToken[] member, bool hasBody, Action<ShaderSyntaxToken, string> report)
    {
        HashSet<string> attributes = [];
        int at = 0;

        while (at + 1 < member.Length && member[at].Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            attributes.Add(member[at + 1].Text);
            at = Array.FindIndex(member, at, t => t.Kind == ShaderSyntaxKind.CloseBracketToken) + 1;

            if (at == 0)
            {
                return;
            }
        }

        if (at < member.Length && member[at].Text == "associatedtype")
        {
            report(member[at], "dyn interface に associatedtype は書けません。");
            return;
        }

        int open = Array.FindIndex(member, at, t => t.Kind == ShaderSyntaxKind.OpenParenToken);

        if (open < 1 || member.Skip(at).Any(t => t.Text is "property" or "__subscript" or "__init"))
        {
            return;
        }

        int name = open - 1;
        bool generic = member[name].Kind == ShaderSyntaxKind.GreaterThanToken;

        if (generic)
        {
            for (int depth = 0; name >= at; name--)
            {
                depth += member[name].Kind switch { ShaderSyntaxKind.GreaterThanToken => 1, ShaderSyntaxKind.LessThanToken => -1, _ => 0 };

                if (depth == 0)
                {
                    break;
                }
            }

            name--;
        }

        if (name <= at || member[name].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return;
        }

        // slangc は、既定の実装を持つメソッドをジェネリックのメソッドとして扱う。
        if (generic || hasBody)
        {
            report(member[0], generic ? $"dyn interface に、ジェネリックのメソッド '{member[name].Text}' は書けません。" : $"dyn interface のメソッド '{member[name].Text}' に、既定の実装は書けません。");
        }

        if (attributes.Contains("mutating"))
        {
            report(member[name], $"dyn interface のメソッド '{member[name].Text}' に、[mutating] は付けられません。");
        }
        else if (attributes.Overlaps(["Differentiable", "ForwardDifferentiable", "BackwardDifferentiable"]))
        {
            report(member[name], $"dyn interface のメソッド '{member[name].Text}' に、微分の属性は付けられません。");
        }
    }

    /// <summary>名前の後ろの <c>: A, B</c> に書いた型の名前。</summary>
    private static IEnumerable<string> BaseNames(ShaderSyntaxToken[] tokens, int start)
    {
        int at = SkipAngles(tokens, start);

        if (at >= tokens.Length || tokens[at].Kind != ShaderSyntaxKind.ColonToken)
        {
            yield break;
        }

        for (at++; at < tokens.Length && tokens[at].Kind == ShaderSyntaxKind.IdentifierToken && tokens[at].Text != "where"; at++)
        {
            yield return tokens[at].Text;
            at = SkipAngles(tokens, at + 1);

            if (at >= tokens.Length || tokens[at].Kind != ShaderSyntaxKind.CommaToken)
            {
                yield break;
            }
        }
    }

    /// <summary>位置に <c>&lt;…&gt;</c> がある場合は、その後ろの位置。</summary>
    private static int SkipAngles(ShaderSyntaxToken[] tokens, int start)
    {
        if (start >= tokens.Length || tokens[start].Kind != ShaderSyntaxKind.LessThanToken)
        {
            return start;
        }

        int depth = 0;

        for (int i = start; i < tokens.Length; i++)
        {
            depth += tokens[i].Kind switch
            {
                ShaderSyntaxKind.LessThanToken => 1,
                ShaderSyntaxKind.GreaterThanToken => -1,
                ShaderSyntaxKind.GreaterThanGreaterThanToken => -2,
                _ => 0,
            };

            if (depth <= 0)
            {
                return i + 1;
            }
        }

        return tokens.Length;
    }
}
