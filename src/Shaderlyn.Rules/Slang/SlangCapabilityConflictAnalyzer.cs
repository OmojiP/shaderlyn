using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の <c>[require(…)]</c> に指定したコンパイル先とステージが、対象の型や呼び出す関数の指定と両立するかを検査する (SG0374)。</summary>
/// <remarks>コンパイル先とステージの名前だけを比較する。ほかの機能の名前は、条件を狭めるだけなので無視する。</remarks>
internal sealed class SlangCapabilityConflictAnalyzer : SemanticRuleAnalyzer
{
    private const int All = -1;

    private static readonly string[] TargetNames = ["glsl", "hlsl", "spirv", "metal", "wgsl", "cpp", "cuda"];

    private static readonly string[] StageNames =
    [
        "vertex", "fragment", "compute", "hull", "domain", "geometry", "raygen", "intersection", "anyhit", "closesthit", "miss", "callable", "mesh", "amplification",
    ];

    /// <summary>満たすことができる、コンパイル先とステージの組 (それぞれビットの並び)。</summary>
    private readonly record struct Support(int Targets, int Stages);

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.CapabilityConflict];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

            if (!tokens.Any(t => t.Text == "require"))
            {
                continue;
            }

            void Report(ShaderSyntaxToken at, string message)
            {
                if (compilation.IsReportable(at) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.CapabilityConflict, location, message));
                }
            }

            CompilationUnitSyntax root = program.Tree.Root;
            CheckExtensions(root, new SlangTypeContents(program), Report);
            CheckCalls(root, tokens, Report);
        }
    }

    /// <summary>extension とそのメンバーの指定が、対象の型の指定と両立しないもの (E36100)。</summary>
    private static void CheckExtensions(CompilationUnitSyntax root, SlangTypeContents types, Action<ShaderSyntaxToken, string> report)
    {
        foreach (IncompleteDeclarationSyntax extension in root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>()
            .Where(d => d.Tokens is [{ Text: "extension" or "__extension" }, ..]))
        {
            ImmutableArray<ShaderSyntaxToken> tokens = extension.Tokens;
            int at = 1;

            if (tokens.Length > 1 && tokens[1].Kind == ShaderSyntaxKind.LessThanToken)
            {
                for (int level = 0; at < tokens.Length; at++)
                {
                    level += tokens[at].Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, _ => 0 };

                    if (level == 0)
                    {
                        at++;
                        break;
                    }
                }
            }

            if (at + 1 >= tokens.Length || tokens[at + 1].Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken
                || types.Find(tokens[at].Text) is not { Keyword.Text: "struct" or "class" or "interface" } type
                || Supports(type.LeadingAttributes) is not { } allowed)
            {
                continue;
            }

            if (Supports(extension.LeadingAttributes) is { } declared && AreDisjoint(allowed, declared))
            {
                report(tokens[at], $"'{type.Name}' の extension の [require(…)] は、'{type.Name}' の [require(…)] と両立しません。");
            }

            CheckMembers(tokens, at, type.Name, allowed, report);
        }
    }

    private static void CheckMembers(ImmutableArray<ShaderSyntaxToken> tokens, int start, string type, List<Support> allowed, Action<ShaderSyntaxToken, string> report)
    {
        int depth = 0;
        bool accessors = false;

        for (int i = start; i < tokens.Length; i++)
        {
            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenBraceToken:
                    depth++;
                    continue;

                case ShaderSyntaxKind.CloseBraceToken:
                    depth--;
                    continue;
            }

            if (depth == 1)
            {
                accessors = tokens[i].Text is "property" or "__subscript" || (accessors && tokens[i].Kind != ShaderSyntaxKind.SemicolonToken && tokens[i - 1].Kind != ShaderSyntaxKind.CloseBraceToken);
            }

            if (tokens[i].Kind != ShaderSyntaxKind.OpenBracketToken || (depth != 1 && !(depth == 2 && accessors)))
            {
                continue;
            }

            // 宣言の前の属性をまとめて読み、宣言の名前を探す。
            List<Support> declared = [];
            bool known = true;
            bool found = false;

            while (i + 1 < tokens.Length && tokens[i].Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                int close = i;

                for (int level = 0; close < tokens.Length; close++)
                {
                    level += tokens[close].Kind switch { ShaderSyntaxKind.OpenBracketToken => 1, ShaderSyntaxKind.CloseBracketToken => -1, _ => 0 };

                    if (level == 0)
                    {
                        break;
                    }
                }

                if (tokens[i + 1].Text == "require")
                {
                    found = true;

                    if (Read(tokens.Skip(i + 2).Take(close - i - 2)) is { } support)
                    {
                        declared.Add(support);
                    }
                    else
                    {
                        known = false;
                    }
                }

                i = close + 1;
            }

            if (i >= tokens.Length)
            {
                return;
            }

            if (found && known && AreDisjoint(allowed, declared) && MemberName(tokens, i, depth) is { } name)
            {
                report(name, $"'{type}' の extension のメンバー '{name.Text}' の [require(…)] は、'{type}' の [require(…)] と両立しません。");
            }

            i--;
        }
    }

    /// <summary>属性の後ろの宣言の名前。静的なメンバーの場合は <see langword="null"/>。</summary>
    private static ShaderSyntaxToken? MemberName(ImmutableArray<ShaderSyntaxToken> tokens, int start, int depth)
    {
        for (int i = start; i < tokens.Length; i++)
        {
            if (tokens[i].Text == "static")
            {
                return null;
            }

            if (tokens[i].Text is "__init" or "__subscript" || (depth == 2 && tokens[i].Text is "get" or "set" or "ref"))
            {
                return tokens[i];
            }

            if (tokens[i].Kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EqualsToken)
            {
                return i > start && tokens[i - 1].Kind == ShaderSyntaxKind.IdentifierToken ? tokens[i - 1] : null;
            }
        }

        return null;
    }

    /// <summary>関数の指定と、呼び出す関数の指定が両立しないもの (E36108・E36117) と、両立しない関数を続けて呼び出すもの (E36100)。</summary>
    private static void CheckCalls(CompilationUnitSyntax root, ImmutableArray<ShaderSyntaxToken> tokens, Action<ShaderSyntaxToken, string> report)
    {
        FunctionDeclarationSyntax[] functions = [.. root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()];

        // slangc が関数の機能を確認するのは、module の宣言かエントリポイントがあるファイルだけである。
        if (!functions.Any(f => f.Body is not null && f.Attributes.Any(a => a.Name is "shader" or "numthreads"))
            && !tokens.Where((t, i) => t.Text == "module" && i + 2 < tokens.Length && tokens[i + 2].Kind == ShaderSyntaxKind.SemicolonToken).Any())
        {
            return;
        }

        Dictionary<string, FunctionDeclarationSyntax> unique = functions.GroupBy(f => f.Name, StringComparer.Ordinal).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        Dictionary<FunctionDeclarationSyntax, List<Support>?> effective = new(ReferenceEqualityComparer.Instance);

        foreach (FunctionDeclarationSyntax function in functions.Where(f => f.Body is not null))
        {
            Effective(function);
        }

        foreach (StructDeclarationSyntax type in root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(t => t.NameToken is not null))
        {
            if (Supports(type.LeadingAttributes) is { } allowed)
            {
                foreach (FunctionDeclarationSyntax method in type.Members.OfType<FunctionDeclarationSyntax>()
                    .Where(m => m.Name != "__init" && !m.ModifierTokens.Any(t => t.Text == "static") && Supports(m.Attributes) is { } declared && AreDisjoint(allowed, declared)).Take(1))
                {
                    report(type.NameToken!, $"'{type.Name}' の [require(…)] は、メンバー '{method.Name}' の [require(…)] と両立しません。");
                }
            }
        }

        // 関数を使用できるコンパイル先とステージ。制約がない場合と、特定できない場合は null。
        List<Support>? Effective(FunctionDeclarationSyntax function)
        {
            if (effective.TryGetValue(function, out List<Support>? known))
            {
                return known;
            }

            List<Support>? declared = Supports(function.Attributes);
            effective[function] = declared;

            if (function.Body is null || (declared is null && function.Attributes.Any(a => a.Name == "require")))
            {
                return declared;
            }

            List<Support>? used = null;

            foreach (InvocationExpressionSyntax call in function.Body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (SlangExecutedCode.CalleeName(call) is not { } name || !unique.TryGetValue(name, out FunctionDeclarationSyntax? callee) || callee == function
                    || !(callee.Parent is CompilationUnitSyntax || callee.Parent == function.Parent)
                    || IsInTargetSwitch(call)
                    || Effective(callee) is not { } required)
                {
                    continue;
                }

                if (declared is not null)
                {
                    if (AreDisjoint(declared, required))
                    {
                        report(function.NameToken, $"'{function.Name}' の [require(…)] は、呼び出す関数 '{name}' に必要な機能と両立しません。");
                        return declared;
                    }
                }
                else if (used is null)
                {
                    used = required;
                }
                else if (AreDisjoint(used, required))
                {
                    report(call.DescendantTokens().FirstOrDefault() ?? function.NameToken, $"'{name}' に必要な機能は、'{function.Name}' で先に呼び出している関数に必要な機能と両立しません。");
                    return null;
                }
                else
                {
                    used = [.. used.SelectMany(a => required.Select(b => new Support(a.Targets & b.Targets, a.Stages & b.Stages))).Where(s => s is { Targets: not 0, Stages: not 0 }).Distinct()];
                }
            }

            return effective[function] = declared ?? used;
        }
    }

    /// <summary><c>__target_switch</c>・<c>__stage_switch</c> の中の呼び出しか。分岐ごとに必要な機能が異なるため、比較しない。</summary>
    private static bool IsInTargetSwitch(InvocationExpressionSyntax call)
        => call.Ancestors().TakeWhile(n => n is not FunctionDeclarationSyntax)
            .Any(n => n is ShaderSyntaxNode node && node.DescendantTokens().FirstOrDefault()?.Text is "__target_switch" or "__stage_switch");

    private static bool AreDisjoint(List<Support> left, List<Support> right)
        => left.All(a => right.All(b => (a.Targets & b.Targets) == 0 || (a.Stages & b.Stages) == 0));

    /// <summary>属性の <c>[require(…)]</c> が許す組。指定が存在しない場合と、特定できない場合は <see langword="null"/>。</summary>
    private static List<Support>? Supports(ImmutableArray<AttributeSyntax> attributes)
    {
        List<Support> supports = [];

        foreach (AttributeSyntax attribute in attributes.Where(a => a.Name == "require"))
        {
            if (Read(attribute.ArgumentTokens) is not { } support)
            {
                return null;
            }

            supports.Add(support);
        }

        return supports.Count == 0 ? null : supports;
    }

    /// <summary>1 つの <c>[require(…)]</c> の引数を読む。両立しない名前を並べている場合は <see langword="null"/>。</summary>
    private static Support? Read(IEnumerable<ShaderSyntaxToken> arguments)
    {
        int targets = All;
        int stages = All;

        foreach (ShaderSyntaxToken token in arguments)
        {
            string name = token.Text switch { "pixel" => "fragment", "raygeneration" => "raygen", _ => token.Text };

            if (name is "glsl_spirv" or "hlsl_spirv")
            {
                targets &= (1 << Array.IndexOf(TargetNames, name[..4])) | (1 << Array.IndexOf(TargetNames, "spirv"));
            }
            else if (Array.IndexOf(TargetNames, name) is >= 0 and var target)
            {
                targets &= 1 << target;
            }
            else if (Array.IndexOf(StageNames, name) is >= 0 and var stage)
            {
                stages &= 1 << stage;
            }
        }

        return targets == 0 || stages == 0 ? null : new(targets, stages);
    }
}
