using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Rules;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Symbols;
using Shaderlyn.Unity;

namespace Shaderlyn.Unity.Rules;

// SRP Batcher との互換性を検査する (URP0001 / URP0002)。
// SRP Batcher は「マテリアルごとの値がすべて所定の定数バッファに収まっている」ことを前提に、描画呼び出しをまとめる。1 つでも外れているとそのシェーダーはバッチの対象外になる。
// この不具合はエラーとして現れない。コンパイルは通り、描画結果も変わらず、ただ描画呼び出しが増えて遅くなるだけである。フレームデバッガを開いて初めて気づく種類の問題であり、だからこそ静的解析で先に見つける価値がある。
internal sealed class SrpBatcherAnalyzer : SemanticRuleAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        RenderPipelineRuleDescriptors.SrpBatcherIncompatible,
        RenderPipelineRuleDescriptors.TextureInConstantBuffer,
    ];

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.GetUnity() is not { } unity
            || unity.Profile.MaterialConstantBufferName is not { } bufferName
            || !compilation.HasCompleteDependencies
            || !unity.Profile.AppliesTo(compilation))
        {
            return;
        }

        ImmutableArray<ConstantBufferSymbol> buffers = unity.GetMaterialConstantBuffers();

        // 定数バッファが 1 つも無いシェーダーは、そもそも SRP Batcher を狙っていない。
        // 「全プロパティが入っていない」と全件報告しても、直し方の指示にはならず雑音になる。
        // 対応させるかどうかはシェーダーの設計判断であり、ルールが決めることではない。
        if (buffers.IsEmpty)
        {
            return;
        }

        CheckPropertiesAreInBuffer(context, compilation, bufferName);
        CheckBufferContainsOnlyNumericValues(context, buffers, bufferName, FailsWithDxcOnMetal(compilation));
    }

    // 定数バッファの中のテクスチャがコンパイルエラーになるコンパイル先 (Unity 2022.3 の DXC で Metal 向け) があるかを判定する。
    // あれば true。
    // 2022.3 の #pragma use_dxc で Metal 向けにコンパイルすると、"generated SPIR-V is invalid: OpTypeStruct must not contain an opaque type" になる。
    // 2023.2〜6.6 と、FXC と、ほかの API では通る (実測)。Unity のバージョンが分からなければ、エラーにはしない。
    private static bool FailsWithDxcOnMetal(ShaderCompilation compilation)
    {
        if (compilation.Environment is not UnityHlslEnvironment environment
            || environment.Options.VersionBand != UnityVersionBand.Unity2022_3)
        {
            return false;
        }

        string metal = UnityGraphicsApis.GetName(UnityGraphicsApi.Metal);

        return compilation.Programs.Any(program => program.Tree.Hlsl().CompileTargets.Any(
            target => target.IsUsable
                      && target.Dialect.Compiler == HlslCompiler.Dxc
                      && string.Equals(target.Platform, metal, StringComparison.Ordinal)));
    }

    // マテリアルの uniform が定数バッファの中で宣言されているかを検査する (URP0001)。
    // bufferName は定数バッファの名前。
    // 検査するのは「uniform の宣言がどこにあるか」であって、「Properties の項目が定数バッファに列挙されているか」ではない。
    // SRP Batcher が見ているのは HLSL の uniform 宣言である。
    // Properties にあっても HLSL で uniform を宣言していない項目は、バインドされる値を持たないので互換性に関係しない。
    // Unity 自身のシェーダーには、マテリアルエディタの表示を制御するためだけのProperties 項目が多数あり、これらを指摘するのは誤りである。
    // 逆に、uniform として宣言されているのに定数バッファの外にあるものは、「マテリアルごとの値がバッファの外にある」状態そのものであり、これがバッチを無効にする。
    // テクスチャとサンプラは定数バッファに入れられないため対象外とする。[PerRendererData] が付いたプロパティも、MaterialPropertyBlock から値が来るため定数バッファに入れてはならない。
    private static void CheckPropertiesAreInBuffer(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        string bufferName)
    {
        foreach (PropertySymbol property in compilation.GetUnity()!.Properties)
        {
            if (property.IsPerRendererData())
            {
                continue;
            }

            if (FindUniformOutsideBuffer(compilation, property.Name, bufferName))
            {
                Diagnostic diagnostic = Diagnostic.Create(
                    RenderPipelineRuleDescriptors.SrpBatcherIncompatible,
                    Location.Create(compilation.Text, property.Declaration.NameToken.Span),
                    property.Name,
                    bufferName);

                // バッファが 1 つで、外の宣言を移しても意味が変わらない場合は、移す修正を添える。
                context.ReportDiagnostic(MaterialBufferFix.Create(compilation.Text.Content, property.Name, bufferName) is { } fix
                    ? diagnostic.WithFix(fix)
                    : diagnostic);
            }
        }
    }

    // どれかのコードブロックで、その名前の uniform が定数バッファの外に宣言されているかを判定する。
    // name はプロパティの名前。
    // bufferName は定数バッファの名前。
    // 外にあるブロックがあれば true。
    // Pass ごとに判定する。 SRP Batcher は Pass ごとに定数バッファの形を見る。1 つの Pass でも外にあれば互換性は崩れる。
    // そのブロックの別の構成でだけ定数バッファに入る書き方をしている可能性がある。そのブロックの読み飛ばした分岐やマクロの本体に名前があれば見送る。
    // 別の Pass の読み飛ばしを根拠にしない (ShaderCompilation.AppearsOutsideAnalyzedCode(string, AnalyzedProgram))。
    private static bool FindUniformOutsideBuffer(ShaderCompilation compilation, string name, string bufferName)
    {
        foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            if (compilation.AppearsOutsideAnalyzedCode(name, program))
            {
                continue;
            }

            foreach (UniformSymbol uniform in program.Uniforms)
            {
                // テクスチャとサンプラは定数バッファに入れられない。外にあるのが正しい。
                if (string.Equals(uniform.Name, name, StringComparison.Ordinal)
                    && uniform.TypeClass.IsNumeric()
                    && !uniform.IsInBuffer(bufferName))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // 定数バッファにテクスチャやサンプラが入っていないかを検査する (URP0002)。
    // buffers はマテリアル用の定数バッファ。
    // bufferName は定数バッファの名前。
    // failsOnMetal はUnity 2022.3 の DXC で Metal 向けにコンパイルするか (FailsWithDxcOnMetal)。エラーにする。
    private static void CheckBufferContainsOnlyNumericValues(
        SyntaxTreeAnalysisContext context,
        ImmutableArray<ConstantBufferSymbol> buffers,
        string bufferName,
        bool failsOnMetal)
    {
        // 同じ定数バッファが複数の Pass に現れるため、同じ uniform を重ねて報告しないようにする。
        HashSet<string> reported = new(StringComparer.Ordinal);

        foreach (ConstantBufferSymbol buffer in buffers)
        {
            foreach (UniformSymbol member in buffer.Members)
            {
                if (!member.TypeClass.IsTextureOrSampler() || !reported.Add(member.Name))
                {
                    continue;
                }

                if (member.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(failsOnMetal
                        ? Diagnostic.Create(
                            RenderPipelineRuleDescriptors.TextureInConstantBuffer,
                            location,
                            DiagnosticSeverity.Error,
                            member.Name,
                            bufferName,
                            "Unity 2022.3 の DXC は、Metal 向けのコンパイルでエラーになります。")
                        : Diagnostic.Create(
                            RenderPipelineRuleDescriptors.TextureInConstantBuffer,
                            location,
                            member.Name,
                            bufferName,
                            string.Empty));
                }
            }
        }
    }
}

// そのレンダーパイプラインで推奨されない API の使用を検査する (URP0003)。
// マクロ展開前のコードを見る。UNITY_MATRIX_MVP のようにマクロ自体を対象にしたい場合、展開後のトークン列にはその名前が残っておらず、検出しようがない。
// プロファイルの指定だけでは発火しない。対象のシェーダー自身が SRP のヘッダを取り込んでいることを確認してから適用する。
// Built-in 用のシェーダーにとっては UnityObjectToClipPos が正規の書き方であり、それを指摘するのは端的に誤りである。
internal sealed class ObsoleteApiAnalyzer : SemanticRuleAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [RenderPipelineRuleDescriptors.ObsoleteApi];

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.GetUnity() is not { } unity)
        {
            return;
        }

        ImmutableDictionary<string, string> obsolete = unity.Profile.ObsoleteApis;

        if (obsolete.IsEmpty || !unity.Profile.AppliesTo(compilation))
        {
            return;
        }

        // 利用者が書いて取り込んだヘッダの中の呼び出しも、利用者が直すコードである。
        foreach (ShaderSyntaxToken token in compilation.CodeTokens.Concat(compilation.UserIncludeCodeTokens))
        {
            if (token.Kind != ShaderSyntaxKind.IdentifierToken
                || !obsolete.TryGetValue(token.Text, out string? replacement))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                RenderPipelineRuleDescriptors.ObsoleteApi,
                token.GetLocation(),
                token.Text,
                unity.Profile.DisplayName,
                replacement));
        }
    }
}
