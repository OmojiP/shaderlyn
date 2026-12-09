using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Glsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Glsl;

// サンプラーの作成 (sampler2D(t, s)) の実引数を検査する (GL0306 / GL0001)。
// glslang 16.6.0 の ParseHelper.cpp の samplerConstructorLocationCheck の前の、サンプラーの作成の検査を移したもの。
// 実引数は 2 つで、1 つ目はサンプラーの型と同じ次元と値の型のテクスチャ (sampler2DShadow なら texture2D)、2 つ目は sampler か samplerShadow で、どちらも配列でないもの。
// 実引数が 1 つの書き方 (ハンドルからの作成) は GL_ARB_bindless_texture が要る。
// 型が分からない実引数は見ない。
internal sealed class GlslSamplerConstructorAnalyzer : SemanticRuleAnalyzer
{
    protected override bool AnalyzesGlsl => true;

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [GlslRuleDescriptors.VariableArgumentRequired, GlslRuleDescriptors.NotAvailable];

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsGlsl)
        {
            return;
        }

        HashSet<(string? File, int Start, string Message)> reported = [];
        Dictionary<AnalyzedProgram, GlslRequirements?> requirements = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not InvocationExpressionSyntax { Target: IdentifierExpressionSyntax callee } invocation || !IsCombinedSampler(callee.Name))
            {
                continue;
            }

            if (!requirements.TryGetValue(program, out GlslRequirements? requirement))
            {
                requirement = requirements[program] = GlslRequirements.Create(context, compilation, program, reported);
            }

            if (requirement is null)
            {
                continue;
            }

            ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];
            string name = callee.Name;
            ShaderSyntaxToken at = callee.Identifier;
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            switch (arguments.Length)
            {
                case 0:
                    continue;

                case 1:
                    requirement.RequireExtensions(at, ["GL_ARB_bindless_texture"], $"'{name}' の作成に実引数を 1 つ渡す書き方");
                    continue;

                case > 2:
                    requirement.Report(GlslRuleDescriptors.VariableArgumentRequired, at, name, 3, "書けません。実引数はテクスチャとサンプラーの 2 つです");
                    continue;
            }

            if (TypeOf(binder, arguments[0]) is { } texture)
            {
                string expected = ExpectedTexture(name);

                if (!IsTexture(texture) || IsArrayValue(binder, arguments[0]))
                {
                    requirement.Report(GlslRuleDescriptors.VariableArgumentRequired, at, name, 1, $"配列でないテクスチャの型 ({expected}) でなければなりません (今は {texture})");
                    continue;
                }

                if (texture != expected)
                {
                    requirement.Report(GlslRuleDescriptors.VariableArgumentRequired, at, name, 1, $"{name} と次元と値の型が同じテクスチャ ({expected}) でなければなりません (今は {texture})");
                    continue;
                }
            }

            if (IsArrayValue(binder, arguments[1]))
            {
                requirement.Report(GlslRuleDescriptors.VariableArgumentRequired, at, name, 2, "配列でない sampler か samplerShadow でなければなりません (今は配列)");
            }
            else if (TypeOf(binder, arguments[1]) is { } sampler && sampler is not ("sampler" or "samplerShadow"))
            {
                requirement.Report(GlslRuleDescriptors.VariableArgumentRequired, at, name, 2, $"配列でない sampler か samplerShadow でなければなりません (今は {sampler})");
            }
        }
    }

    // テクスチャとサンプラーを組み合わせたサンプラーの型 (sampler2D、isampler3D、samplerCubeShadow など) か。
    private static bool IsCombinedSampler(string name)
        => name is not ("sampler" or "samplerShadow")
           && GlslKeywords.IsBuiltInType(name)
           && name.TrimStart('i', 'u').StartsWith("sampler", StringComparison.Ordinal)
           && !name.Contains("External", StringComparison.Ordinal);

    // テクスチャの型か。
    private static bool IsTexture(string name)
        => GlslKeywords.IsBuiltInType(name) && name.TrimStart('i', 'u').StartsWith("texture", StringComparison.Ordinal);

    // サンプラーの型に合うテクスチャの型 (sampler2DShadow なら texture2D)。
    private static string ExpectedTexture(string sampler)
    {
        string texture = sampler.Replace("sampler", "texture", StringComparison.Ordinal);
        return texture.EndsWith("Shadow", StringComparison.Ordinal) ? texture[..^"Shadow".Length] : texture;
    }

    // 実引数の型。分からないか構成で変わるなら null。
    private static string? TypeOf(ExpressionTypeBinder binder, ExpressionSyntax expression)
        => binder.GetTypesByConfiguration(expression) is [{ Type: { } name }] ? name : null;

    // 配列そのものの値か。
    private static bool IsArrayValue(ExpressionTypeBinder binder, ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsArrayValue(binder, parenthesized.Expression),
        IdentifierExpressionSyntax identifier => binder.ResolveName(identifier).Candidates.Any(c => c.Type.IsArray),
        _ => false,
    };
}
