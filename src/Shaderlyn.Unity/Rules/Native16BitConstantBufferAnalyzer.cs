using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Rules;
using Shaderlyn.Semantics;

namespace Shaderlyn.Unity.Rules;

// 16 ビットの型を有効にした DXC に届く定数バッファのメンバーに、half / min16float などがあれば報告する (UN0205)。
// #pragma require native16bit と、UNITY_DEVICE_SUPPORTS_NATIVE_16BIT が有効な構成は、DXC が -enable-16bit-types でコンパイルする。
// half は 2 バイトの float16_t になり、定数バッファの配置が変わる。Unity は値を 32 ビットで書き込むので、シェーダーは別の値を読む (実測)。
// キーワードの構成で 16 ビットの型を使わないコンパイル先にしか届かないメンバーは報告しない。
internal sealed class Native16BitConstantBufferAnalyzer : SemanticRuleAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [UnityRuleDescriptors.HalfInNative16BitConstantBuffer];

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.Programs.All(p => !p.Tree.Hlsl().CompileTargets.Any(t => t.Dialect.Enable16BitTypes)))
        {
            return;
        }

        HashSet<int> reported = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not VariableDeclarationSyntax { Parent: ConstantBufferDeclarationSyntax buffer } declaration
                || !IsSixteenBitWhenEnabled(declaration.Type.NameToken.Text)
                || !compilation.IsReportable(declaration.Type))
            {
                continue;
            }

            string[] subjects =
            [
                .. CompileTargets.Reaching(compilation, declaration, program)
                    .Where(t => t.Dialect.Enable16BitTypes)
                    .Select(t => t.Subject)
                    .Distinct(StringComparer.Ordinal),
            ];

            if (subjects.Length == 0 || !reported.Add(declaration.Type.NameToken.Span.Start))
            {
                continue;
            }

            string names = string.Join(", ", declaration.Variables.Select(v => v.Name));
            string type = declaration.Type.NameToken.Text;

            context.ReportDiagnostic(Diagnostic.Create(
                UnityRuleDescriptors.HalfInNative16BitConstantBuffer,
                declaration.Type.NameToken.GetLocation(),
                $"定数バッファ{(buffer.Name.Length > 0 ? $" '{buffer.Name}'" : string.Empty)} の {names} は {type} ですが、"
                + $"{string.Join("・", subjects)} では 16 ビットの型になり、Unity が書き込んだ値を正しく読み取れません。"
                + $"{ThirtyTwoBit(type)} で宣言し、使用するところで変換してください。"));
        }
    }

    // 同じ形の 32 ビットの型 (half4 → float4、min16uint2 → uint2)。
    // name は型名。
    // 32 ビットの型名。
    private static string ThirtyTwoBit(string name)
    {
        foreach ((string prefix, string replacement) in (ReadOnlySpan<(string, string)>)[("half", "float"), ("min16float", "float"), ("min16int", "int"), ("min16uint", "uint")])
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return replacement + name[prefix.Length..];
            }
        }

        return name;
    }

    // 16 ビットの型を有効にすると 16 ビットになる型か (half / min16float / min16int / min16uint とそのベクトル・行列)。
    // name は型名。
    // なるなら true。
    private static bool IsSixteenBitWhenEnabled(string name)
        => name.StartsWith("half", StringComparison.Ordinal) || name.StartsWith("min16", StringComparison.Ordinal);
}
