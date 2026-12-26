using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の組み込みの属性を、付けられない対象に付けたコード (SG0102) と、属性の引数に書いた宣言されていない名前 (CF0310) を報告する。</summary>
/// <remarks>
/// 付けられる対象は、slangc 2026.19 で属性と対象の組をコンパイルした結果に基づく (E31002)。
/// 構文木に含まれない属性もあるため、トークンの並びを解析する。属性の後ろの対象を特定できない場合は報告しない。
/// </remarks>
internal sealed class SlangAttributePlacementAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>属性を付ける対象の種類。</summary>
    [Flags]
    private enum Target
    {
        None = 0,
        Function = 1,

        /// <summary>変数・フィールド・仮引数・定数バッファ。</summary>
        Variable = 2,
        Structure = 4,
        Interface = 8,
        Enumeration = 16,
        Loop = 32,
        If = 64,
        Switch = 128,

        /// <summary><c>{ }</c> か <c>return</c> などの、そのほかの文。</summary>
        Statement = 256,

        /// <summary><c>typedef</c> と <c>extension</c>。</summary>
        OtherDeclaration = 512,

        Declaration = Function | Variable | Structure | Interface | Enumeration | OtherDeclaration,
    }

    private static readonly FrozenDictionary<string, Target> Allowed = new (Target Target, string[] Names)[]
    {
        (Target.Function,
        [
            "ForwardDifferentiable", "BackwardDifferentiable", "Differentiable", "shader", "maxtessfactor", "outputcontrolpoints", "outputtopology", "partitioning",
            "patchconstantfunc", "domain", "maxvertexcount", "instance", "earlydepthstencil", "numthreads", "WaveSize", "mutating", "NoDiscard", "constref", "__ref",
            "ForceInline", "noinline", "DllImport", "PreferRecompute", "PreferCheckpoint", "DerivativeGroupQuad", "DerivativeGroupLinear", "MaximallyReconverges",
            "QuadDerivatives", "RequireFullQuads", "noRefInline", "NonUniformReturn", "__readNone", "__NoSideEffect", "CudaKernel", "TorchEntryPoint",
        ]),
        (Target.Variable,
        [
            "vk::shader_record", "vk::push_constant", "push_constant", "vk::constant_id", "SpecializationConstant", "vk::location", "vk::index",
            "vk::input_attachment_index", "format", "vk::image_format",
        ]),
        (Target.Loop, ["unroll", "ForceUnroll", "loop", "fastopt", "allow_uav_condition", "MaxIters"]),
        (Target.If, ["flatten"]),
        (Target.If | Target.Switch, ["branch"]),
        (Target.Switch, ["forcecase", "call"]),
        (Target.Enumeration, ["UnscopedEnum", "Flags"]),
        (Target.Interface, ["anyValueSize", "Specialize", "COM"]),
        (Target.Structure, ["raypayload"]),
        (Target.Structure | Target.Interface | Target.Enumeration, ["sealed", "open"]),
        (Target.Declaration, ["TreatAsDifferentiable", "vk::binding", "deprecated", "require"]),
    }.SelectMany(g => g.Names.Select(n => (Name: n, g.Target))).ToFrozenDictionary(p => p.Name, p => p.Target, StringComparer.Ordinal);

    /// <summary>引数に書いた名前を slangc が検査する属性。<c>[unroll]</c> の引数は検査しない。</summary>
    private static readonly FrozenSet<string> CheckedArguments = FrozenSet.Create(
        StringComparer.Ordinal, "numthreads", "MaxIters", "ForceUnroll", "instance", "maxvertexcount", "WaveSize", "vk::binding", "vk::location", "anyValueSize");

    private static readonly FrozenSet<string> Modifiers = FrozenSet.Create(
        StringComparer.Ordinal, "static", "const", "uniform", "public", "internal", "private", "override", "groupshared", "precise", "nointerpolation", "noperspective", "linear",
        "centroid", "sample", "in", "out", "inout", "globallycoherent", "coherent", "export", "extern", "constexpr", "volatile", "inline", "row_major", "column_major", "no_diff", "dyn");

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.ModifierNotAllowed, HlslRuleDescriptors.UndeclaredIdentifier];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ShaderSyntaxToken[] tokens = [.. program.Tree.PreprocessResult.Tokens.Where(t => !t.IsMissing)];
            HashSet<string> userAttributes = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>()
                .Select(s => s.Name).Where(n => n.EndsWith("Attribute", StringComparison.Ordinal)).Select(n => n[..^"Attribute".Length])];
            List<ShaderSyntaxToken> arguments = [];

            for (int i = 0; i + 1 < tokens.Length; i++)
            {
                if (tokens[i].Kind != ShaderSyntaxKind.OpenBracketToken || !StartsAttribute(tokens, i) || Parse(tokens, i) is not { } attribute
                    || !Allowed.TryGetValue(attribute.Name, out Target allowed) || userAttributes.Contains(attribute.Name))
                {
                    continue;
                }

                if (CheckedArguments.Contains(attribute.Name))
                {
                    arguments.AddRange(attribute.Arguments.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken));
                }

                Target target = TargetAt(tokens, attribute.End);

                if (target != Target.None && (allowed & target) == 0 && compilation.IsReportable(attribute.At) && attribute.At.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ModifierNotAllowed, location, $"属性 [{attribute.Name}] は、{Describe(allowed)}にだけ付けられます。"));
                }
            }

            ReportUndeclared(context, compilation, tokens, arguments);
        }
    }

    /// <summary>属性の引数にだけ現れる名前を報告する。</summary>
    private static void ReportUndeclared(SyntaxTreeAnalysisContext context, ShaderCompilation compilation, ShaderSyntaxToken[] tokens, List<ShaderSyntaxToken> arguments)
    {
        if (arguments.Count == 0 || !compilation.HasCompleteDependencies || tokens.Any(t => t.Text is "import" or "__include" or "implementing"))
        {
            return;
        }

        HashSet<ShaderSyntaxToken> written = new(arguments, ReferenceEqualityComparer.Instance);
        HashSet<string> others = [.. tokens.Where(t => !written.Contains(t)).Select(t => t.Text)];

        foreach (ShaderSyntaxToken argument in arguments)
        {
            if (!others.Contains(argument.Text) && compilation.IsReportable(argument) && argument.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.UndeclaredIdentifier, location, argument.Text, "どこにも"));
            }
        }
    }

    /// <summary><c>[</c> が、添字ではなく属性の始まりになる位置か。</summary>
    private static bool StartsAttribute(ShaderSyntaxToken[] tokens, int open)
        => open == 0 || tokens[open - 1].Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.CloseBracketToken
               or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.ColonToken
           || tokens[open - 1].Text == "else";

    /// <summary><c>[名前(引数)]</c> か <c>[[名前(引数)]]</c> を解析する。</summary>
    private static (string Name, ShaderSyntaxToken At, ShaderSyntaxToken[] Arguments, int End)? Parse(ShaderSyntaxToken[] tokens, int open)
    {
        bool isDoubled = tokens[open + 1].Kind == ShaderSyntaxKind.OpenBracketToken;
        int at = open + (isDoubled ? 2 : 1);

        if (at + 3 >= tokens.Length)
        {
            return null;
        }

        string name = tokens[at].Text;
        int next = at + 1;

        if (tokens[next].Kind == ShaderSyntaxKind.ColonColonToken)
        {
            name += "::" + tokens[next + 1].Text;
            next += 2;
        }

        int start = next;

        if (tokens[next].Kind == ShaderSyntaxKind.OpenParenToken)
        {
            int depth = 0;

            for (; next < tokens.Length; next++)
            {
                depth += tokens[next].Kind == ShaderSyntaxKind.OpenParenToken ? 1 : tokens[next].Kind == ShaderSyntaxKind.CloseParenToken ? -1 : 0;

                if (depth == 0)
                {
                    next++;
                    break;
                }
            }
        }

        int end = next + (isDoubled ? 2 : 1);
        return end < tokens.Length && tokens[next..end].All(t => t.Kind == ShaderSyntaxKind.CloseBracketToken) ? (name, tokens[at], tokens[start..next], end) : null;
    }

    /// <summary>属性の後ろの対象。特定できない場合は <see cref="Target.None"/>。</summary>
    private static Target TargetAt(ShaderSyntaxToken[] tokens, int start)
    {
        while (start < tokens.Length && tokens[start].Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            int depth = 0;

            for (; start < tokens.Length; start++)
            {
                depth += tokens[start].Kind == ShaderSyntaxKind.OpenBracketToken ? 1 : tokens[start].Kind == ShaderSyntaxKind.CloseBracketToken ? -1 : 0;

                if (depth == 0)
                {
                    start++;
                    break;
                }
            }
        }

        while (start < tokens.Length && Modifiers.Contains(tokens[start].Text))
        {
            start++;
        }

        if (start >= tokens.Length)
        {
            return Target.None;
        }

        return tokens[start].Text switch
        {
            "for" or "while" or "do" => Target.Loop,
            "if" => Target.If,
            "switch" => Target.Switch,
            "{" or "return" => Target.Statement,
            "struct" or "class" => Target.Structure,
            "interface" => Target.Interface,
            "enum" => Target.Enumeration,
            "typedef" or "typealias" or "extension" => Target.OtherDeclaration,
            "cbuffer" or "tbuffer" or "let" or "var" => Target.Variable,
            "func" or "__init" => Target.Function,
            _ => DeclarationAt(tokens, start),
        };
    }

    /// <summary><c>型 名前</c> で始まる宣言の種類。</summary>
    private static Target DeclarationAt(ShaderSyntaxToken[] tokens, int start)
    {
        int angle = 0;

        for (int i = start; i < tokens.Length; i++)
        {
            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.LessThanToken:
                    angle++;
                    break;

                case ShaderSyntaxKind.GreaterThanToken:
                    angle--;
                    break;

                case ShaderSyntaxKind.GreaterThanGreaterThanToken:
                    angle -= 2;
                    break;

                case ShaderSyntaxKind.OpenParenToken when angle <= 0:
                    return IsDeclaredName(i - 1) ? Target.Function : Target.None;

                case ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.ColonToken
                    or ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.CloseParenToken when angle <= 0:
                    return IsDeclaredName(i - 1) ? Target.Variable : Target.None;

                case ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken or ShaderSyntaxKind.AsteriskToken:
                    break;

                default:
                    // 型引数の中には、数値と , を書ける。
                    if (angle <= 0 && !char.IsAsciiLetter(tokens[i].Text.FirstOrDefault()))
                    {
                        return Target.None;
                    }

                    break;
            }
        }

        return Target.None;

        // 名前の前に、型が必要である (float[3] f() の float は名前ではない)。
        bool IsDeclaredName(int name)
            => name > start && tokens[name].Kind == ShaderSyntaxKind.IdentifierToken
               && tokens[name - 1].Kind is not (ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken) && !Modifiers.Contains(tokens[name - 1].Text);
    }

    private static string Describe(Target allowed) => allowed switch
    {
        Target.Function => "関数",
        Target.Variable => "変数・フィールド・仮引数・定数バッファ",
        Target.Loop => "ループ",
        Target.If => "if ",
        Target.If | Target.Switch => "if と switch ",
        Target.Switch => "switch ",
        Target.Enumeration => "列挙型",
        Target.Interface => "インターフェイス",
        Target.Structure => "構造体",
        Target.Declaration => "宣言",
        _ => "型の宣言",
    };
}
