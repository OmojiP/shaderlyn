using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Symbols;
using Shaderlyn.Unity;
using Shaderlyn.Rules;

namespace Shaderlyn.Unity.Rules;

// テクスチャプロパティに対して Unity が自動的に用意する uniform を判別する。
// 2D のプロパティ _BaseMap を宣言すると、Unity は_BaseMap_ST (スケールとオフセット) を自動的に埋める。
// これらは Properties に書かないのが正しく、「Properties に対応するものが無い」と指摘してはならない。
// 接尾辞だけで判定してはならない。_Foo_ST という名前の uniform があっても、_Foo というテクスチャプロパティが実在しなければ自動生成されない。対応するテクスチャプロパティの存在まで確かめる必要がある。
internal static class AutoProvidedUniforms
{
    // テクスチャプロパティに付随して自動的に用意される uniform の接尾辞。
    private static readonly string[] Suffixes =
    [
        // スケールとオフセット。TRANSFORM_TEX が参照する。
        "_ST",

        // 幅・高さとその逆数。
        "_TexelSize",

        // HDR テクスチャのデコード情報。
        "_HDR",
    ];

    // uniform がテクスチャプロパティに付随して自動的に用意されるものかを判定する。
    // uniformName はuniform の名前。
    // properties はシェーダーのプロパティ一覧。
    // 自動的に用意されるものであれば true。
    public static bool IsAutoProvided(string uniformName, ImmutableArray<PropertySymbol> properties)
    {
        foreach (string suffix in Suffixes)
        {
            if (!uniformName.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            string baseName = uniformName[..^suffix.Length];

            foreach (PropertySymbol property in properties)
            {
                if (property.Kind.IsTexture() && string.Equals(property.Name, baseName, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // Unity エンジンが値を与える組み込み uniform かを判定する。
    // uniformName はuniform の名前。
    // 組み込み uniform であれば true。
    // Unity の組み込み変数は unity_ 接頭辞を使う規約になっている。マテリアルではなくエンジンが値を与えるため、Properties への公開は不要である。
    public static bool IsEngineProvided(string uniformName)
        => uniformName.StartsWith("unity_", StringComparison.Ordinal);
}

// マテリアル定数バッファの uniform が Properties に公開されているかを検査する (SL1002)。
// 検査対象をマテリアル用の定数バッファに限っている。
// HLSL の大域変数一般を対象にすると、スクリプトから設定する大域 uniform (_GlobalWindDirection のようなもの) がすべて指摘され、誤検出の山になる。
// マテリアル用の定数バッファに置かれた値は、定義上「マテリアルごとの値」である。それが Properties に無いということは、インスペクタからは触れないということであり、指摘する意味がある。
// とはいえスクリプトから設定する内部状態という正当な用途もあるため、既定の重要度は情報にとどめている。
internal sealed class MaterialConstantBufferAnalyzer : SemanticRuleAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [UnityRuleDescriptors.UniformNotExposed];

    // 報告するのは、この .shader 自身が書いた宣言だけである。定数バッファを共有ヘッダで定義し、複数のシェーダーから取り込む構成は普通にある。
    // その場合、バッファの中身はこのシェーダーの Properties とは関係が無い。ヘッダ側の宣言を指摘しても、そのヘッダを共有する他のシェーダーのために変えられないので、直しようがない。
    // Properties を 1 つも持たないシェーダーも対象外とする。描画の下請けとして使われるシェーダーであり、バッファの中身をすべて「公開されていない」と報告しても雑音にしかならない。
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.GetUnity() is not { } unity
            || !compilation.HasCompleteDependencies
            || !unity.Profile.AppliesTo(compilation)
            || unity.Properties.IsEmpty)
        {
            return;
        }

        HashSet<string> propertyNames =
            new(unity.Properties.Select(p => p.Name), StringComparer.Ordinal);

        // 同じ定数バッファが複数の Pass に現れるため、同じ uniform を重ねて報告しないようにする。
        HashSet<string> reported = new(StringComparer.Ordinal);

        foreach (ConstantBufferSymbol buffer in unity.GetMaterialConstantBuffers())
        {
            foreach (UniformSymbol member in buffer.Members)
            {
                if (propertyNames.Contains(member.Name)
                    || AutoProvidedUniforms.IsEngineProvided(member.Name)
                    || AutoProvidedUniforms.IsAutoProvided(member.Name, unity.Properties)
                    || !reported.Add(member.Name))
                {
                    continue;
                }

                // 定数バッファを利用者が書いたヘッダ (シェーダーごとの入力ファイル) に置く書き方も多い。
                if (member.GetLocation() is { } location && compilation.IsUserFile(location.FilePath))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        UnityRuleDescriptors.UniformNotExposed, location, member.Name, buffer.Name));
                }
            }
        }
    }
}
