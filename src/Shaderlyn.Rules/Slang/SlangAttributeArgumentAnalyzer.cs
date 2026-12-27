using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の組み込みの属性の、引数の数と種類を検査する (SG0304)。</summary>
/// <remarks>
/// 規則は、slangc 2026.19 で属性ごとに引数を変えてコンパイルした結果に基づく。
/// 余分な引数を無視する属性 (<c>[numthreads]</c>・<c>[vk::binding]</c> など) は、検査される引数だけを対象にする。
/// </remarks>
internal sealed class SlangAttributeArgumentAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>引数の種類。</summary>
    private enum Form
    {
        /// <summary>引数を書けない。</summary>
        None,

        /// <summary>1 つ以上の文字列。最初の引数だけを検査する。</summary>
        Text,

        /// <summary>1 つの文字列。</summary>
        SingleText,

        /// <summary>1 つの整数のリテラル。</summary>
        IntegerLiteral,

        /// <summary>1 つの数値のリテラル。</summary>
        NumberLiteral,

        /// <summary>整数の定数。最初の引数だけを検査する。</summary>
        Integer,

        /// <summary>整数の定数。省略できる。</summary>
        OptionalInteger,

        /// <summary>1 つか 2 つの整数の定数。</summary>
        IntegerPair,

        /// <summary>3 つまでの整数の定数。</summary>
        IntegerTriple,

        /// <summary>1 つ以上の、能力の名前。</summary>
        Capabilities,
    }

    private static readonly FrozenDictionary<string, Form> Forms = new (Form Form, string[] Names)[]
    {
        (Form.None,
        [
            "loop", "fastopt", "allow_uav_condition", "branch", "flatten", "push_constant", "vk::push_constant", "vk::shader_record", "SpecializationConstant",
            "earlydepthstencil", "ForceInline", "noinline", "mutating", "constref", "ForwardDifferentiable", "PreferCheckpoint", "DerivativeGroupQuad",
            "MaximallyReconverges", "RequireFullQuads", "NonUniformReturn", "__readNone", "__NoSideEffect", "CudaKernel", "TorchEntryPoint",
            "UnscopedEnum", "Flags", "Specialize", "raypayload", "sealed", "open", "TreatAsDifferentiable",
        ]),
        (Form.Text, ["shader", "deprecated", "DllImport", "format", "vk::image_format"]),
        (Form.SingleText, ["domain", "partitioning", "outputtopology", "patchconstantfunc"]),
        (Form.IntegerLiteral, ["outputcontrolpoints"]),
        (Form.NumberLiteral, ["maxtessfactor"]),
        (Form.Integer,
            ["maxvertexcount", "instance", "WaveSize", "MaxIters", "vk::location", "vk::constant_id", "vk::index", "vk::input_attachment_index", "vk::offset", "anyValueSize"]),
        (Form.OptionalInteger, ["ForceUnroll"]),
        (Form.IntegerPair, ["vk::binding"]),
        (Form.IntegerTriple, ["numthreads"]),
        (Form.Capabilities, ["require"]),
    }.SelectMany(g => g.Names.Select(n => (Name: n, g.Form))).ToFrozenDictionary(p => p.Name, p => p.Form, StringComparer.Ordinal);

    /// <summary>画像の形式の名前。<c>_</c> は省略できるため、<c>_</c> を除いて比較する。</summary>
    private static readonly FrozenSet<string> ImageFormats = FrozenSet.Create(
        StringComparer.Ordinal, "unknown", "rgba32f", "rgba16f", "rg32f", "rg16f", "r11fg11fb10f", "r32f", "r16f", "rgba16", "rgb10a2", "rgba8", "rg16", "rg8", "r16", "r8",
        "rgba16snorm", "rgba8snorm", "rg16snorm", "rg8snorm", "r16snorm", "r8snorm", "rgba32i", "rgba16i", "rgba8i", "rg32i", "rg16i", "rg8i", "r32i", "r16i", "r8i",
        "rgba32ui", "rgba16ui", "rgb10a2ui", "rgba8ui", "rg32ui", "rg16ui", "rg8ui", "r32ui", "r16ui", "r8ui", "r64ui", "r64i", "bgra8", "r11g11b10f");

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.InvalidAttributeValue];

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
            Dictionary<ShaderSyntaxToken, AttributeSyntax>? nodes = null;

            foreach (SlangAttribute attribute in SlangAttribute.Find(program, tokens))
            {
                if (!Forms.TryGetValue(attribute.Name, out Form form) || !compilation.IsReportable(attribute.At))
                {
                    continue;
                }

                nodes ??= Nodes(program);
                ShaderSyntaxNode parent = nodes.GetValueOrDefault(attribute.At) ?? (ShaderSyntaxNode)program.Tree.Root;

                if (Check(attribute, form, tokens => CheckInteger(compilation, program, parent, tokens)) is var (at, message) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InvalidAttributeValue, location, $"[{attribute.Name}] {message}"));
                }
            }

            // 能力を必要とすることを示す文も、[require(…)] と同じ名前を使用する。
            for (int i = 0; i + 3 < tokens.Length; i++)
            {
                if (tokens[i] is { Text: "__requireCapability" } && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken && compilation.IsReportable(tokens[i]))
                {
                    foreach (ShaderSyntaxToken name in tokens.Skip(i + 2).TakeWhile(t => t.Kind != ShaderSyntaxKind.CloseParenToken).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken))
                    {
                        if (SlangCapabilityNames.FindIntended(name.Text) is { } intended && name.GetLocation() is { } location)
                        {
                            context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InvalidAttributeValue, location,
                                $"__requireCapability の能力 '{name.Text}' は存在しません。'{intended}' の書き間違いではありませんか。"));
                        }
                    }
                }
            }
        }
    }

    private static Dictionary<ShaderSyntaxToken, AttributeSyntax> Nodes(AnalyzedProgram program)
    {
        Dictionary<ShaderSyntaxToken, AttributeSyntax> nodes = new(ReferenceEqualityComparer.Instance);

        foreach (AttributeSyntax node in program.Tree.Root.DescendantNodesAndSelf().OfType<AttributeSyntax>())
        {
            nodes[node.NameToken] = node;
        }

        return nodes;
    }

    private static (ShaderSyntaxToken At, string Message)? Check(SlangAttribute attribute, Form form, Func<ShaderSyntaxToken[], (ShaderSyntaxToken, string)?> checkInteger)
    {
        IReadOnlyList<ShaderSyntaxToken[]> arguments = attribute.SplitArguments();

        if (form == Form.None)
        {
            return arguments.Count > 0 ? (arguments[0][0], "に引数は書けません。") : null;
        }

        if (arguments.Count == 0)
        {
            return form == Form.OptionalInteger ? null : (attribute.At, "には引数が必要です。");
        }

        ShaderSyntaxToken[] first = arguments[0];

        switch (form)
        {
            case Form.Text:
                if (!IsText(first))
                {
                    return (first[0], "の引数は、文字列のリテラルでなければなりません。");
                }

                return attribute.Name is "format" or "vk::image_format" && first is [var format] && !ImageFormats.Contains(format.Text.Trim('"').Replace("_", string.Empty, StringComparison.Ordinal))
                    ? (format, $"の形式 {format.Text} は存在しません (rgba8・r32f など)。")
                    : null;

            case Form.SingleText:
                return arguments.Count != 1 || !IsText(first) ? (first[0], "の引数は、1 つの文字列のリテラルでなければなりません。") : null;

            case Form.IntegerLiteral:
                return arguments.Count != 1 || !IsNumber(first, allowFloat: false) ? (first[0], "の引数は、1 つの整数のリテラルでなければなりません。") : null;

            case Form.NumberLiteral:
                return arguments.Count != 1 || !IsNumber(first, allowFloat: true) ? (first[0], "の引数は、1 つの数値のリテラルでなければなりません (定数の名前と式は書けません)。") : null;

            case Form.Capabilities:
                return arguments.Select(CheckCapability).FirstOrDefault(r => r is not null);

            default:
                int count = form switch
                {
                    Form.IntegerPair => 2,
                    Form.IntegerTriple => 3,
                    _ => 1,
                };
                return arguments.Take(count).Select(checkInteger).FirstOrDefault(r => r is not null);
        }
    }

    private static bool IsText(ShaderSyntaxToken[] argument) => argument.All(t => t.Kind == ShaderSyntaxKind.StringLiteralToken);

    /// <summary>符号を付けられる 1 つの数値のリテラルか。</summary>
    private static bool IsNumber(ShaderSyntaxToken[] argument, bool allowFloat)
        => (argument is [{ Kind: ShaderSyntaxKind.MinusToken or ShaderSyntaxKind.PlusToken }, _] ? argument[1..] : argument) is [var number]
           && ShaderLiteral.GetKind(number) is not ShaderLiteralKind.None and var kind && (allowFloat || kind != ShaderLiteralKind.Floating);

    private static (ShaderSyntaxToken At, string Message)? CheckCapability(ShaderSyntaxToken[] argument)
        => argument is not [{ Kind: ShaderSyntaxKind.IdentifierToken } name]
            ? argument[0].Kind == ShaderSyntaxKind.IdentifierToken
                ? (argument[1], "の引数に、能力の名前を組み合わせた式は書けません。',' で区切ってください。")
                : (argument[0], "の引数には、能力の名前を \"\" を付けずに書いてください (spirv_1_5・sm_6_6 など)。")
            : SlangCapabilityNames.FindIntended(name.Text) is { } intended
                ? (name, $"の能力 '{name.Text}' は存在しません。'{intended}' の書き間違いではありませんか。")
                : null;

    private static (ShaderSyntaxToken At, string Message)? CheckInteger(ShaderCompilation compilation, AnalyzedProgram program, ShaderSyntaxNode parent, ShaderSyntaxToken[] argument)
    {
        if (argument.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.StringLiteralToken) is { } text)
        {
            return (text, "の引数は、整数の定数でなければなりません。文字列は書けません。");
        }

        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

        if (HlslTokenExpression.Create([.. argument], parent, name => binder.TypeSystem.TryDescribeNumeric(name, out _)) is not { } expression)
        {
            return null;
        }

        if (expression is IdentifierExpressionSyntax whole && binder.ResolveName(whole).Candidates is [{ Type.TypeName: var type }]
            && binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind != ShaderNumericKind.Scalar)
        {
            return (whole.Identifier, $"の引数は、整数の定数でなければなりません ('{whole.Name}' は {type} です)。");
        }

        return SlangNonConstants.FindInvalidInteger(compilation, program, binder, expression) is var (at, reason) ? (at, $"の引数は、整数の定数でなければなりません ({reason})。") : null;
    }
}
