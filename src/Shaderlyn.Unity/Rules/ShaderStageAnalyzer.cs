using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Rules;
using Shaderlyn.Semantics;

namespace Shaderlyn.Unity.Rules;

// コードブロックにシェーダーステージの #pragma があるかを検査する (UN0301)。
// 指定した関数があるかは、どの環境にも共通するルール (CF0301) が見る。ここで見るのは、Unity の #pragma でステージを指定しているかどうかだけである。
// 依存関係が完全に解決できている場合にのみ検査する。取り込めなかったヘッダにステージの指定があるかもしれない。
internal sealed class ShaderStageAnalyzer : SemanticRuleAnalyzer
{
    // これがあればシェーダーステージが指定されているとみなす #pragma。
    // raytracing のように、頂点・フラグメント以外の形でステージが決まる書き方も受け入れる。知らない書き方を「指定が無い」と報告すると誤検出になる。
    private static readonly FrozenSet<string> StagePragmas = new[]
    {
        "vertex", "fragment", "surface", "kernel", "raytracing", "geometry", "hull", "domain",
    }.ToFrozenSet(StringComparer.Ordinal);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [UnityRuleDescriptors.MissingShaderStage];

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 取り込まれる前提の断片 (.hlsl など) は、ステージの #pragma を持たないのが普通である。
        // ステージは取り込む側の .shader が決める。
        if (compilation.GetUnity() is null
            || !compilation.HasCompleteDependencies
            || ShaderSourceKinds.IsIncludeFragment(compilation.Text.FilePath))
        {
            return;
        }

        // コンピュートシェーダーの入口は #pragma kernel である。頂点・フラグメントを求めると、直し方を誤らせる。
        bool compute = string.Equals(Path.GetExtension(compilation.Text.FilePath), ".compute", StringComparison.OrdinalIgnoreCase);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (!program.Tree.Pragmas.Any(pragma => StagePragmas.Contains(pragma.Name)))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    UnityRuleDescriptors.MissingShaderStage,
                    program.GetBlockLocation(),
                    compute ? "#pragma kernel" : "#pragma vertex / #pragma fragment",
                    compute ? "" : PassExcluded));
            }
            else if (!compute && MissingVertexOrFragment(program) is { } missing)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    UnityRuleDescriptors.MissingShaderStage, program.GetBlockLocation(), missing, PassExcluded));
            }
        }
    }

    // ステージの指定が足りない Pass について、Unity がすること。
    private const string PassExcluded = "Unity はこの Pass をコンパイルから外し、SubShader ごと使用できなくなります。";

    // 頂点とフラグメントの片方だけを指定しているなら、足りない方の #pragma を返す。
    // program は検査するコードブロック。
    // 足りない #pragma。足りていれば null。
    // Unity は「Both vertex and fragment programs must be present in a shader snippet. Excluding it from compilation.」の警告を出し、その Pass を外す。
    // ほかの Pass が正しくても SubShader ごと使えなくなる (Unity 6.3 で確かめた)。
    // サーフェスシェーダー (surface) とレイトレーシング (raytracing) は、頂点とフラグメントを書かない。
    private static string? MissingVertexOrFragment(AnalyzedProgram program)
    {
        HashSet<string> names = [.. program.Tree.Pragmas.Select(pragma => pragma.Name)];

        if (names.Contains("surface") || names.Contains("raytracing"))
        {
            return null;
        }

        return (names.Contains("vertex"), names.Contains("fragment")) switch
        {
            (true, false) => "#pragma fragment",
            (false, true) => "#pragma vertex",
            (false, false) => "#pragma vertex / #pragma fragment",
            _ => null,
        };
    }
}
