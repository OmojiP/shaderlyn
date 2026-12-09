using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Cookbook;

// 1 つのコードブロックでのテクスチャサンプリングの回数を制限する。
// サンプリングは 2 つの形で現れる。tex2D(...) のような関数の呼び出しと、SAMPLE_TEXTURE2D のようなマクロが展開されてできる_MainTex.Sample(...) の形である。
// どちらも数えないと数が合わない。
// Pass ごとに数える。予算はコンパイルされる 1 つのシェーダーに対するものであり、HLSLINCLUDE のコードは Pass ごとに入る。
// 報告は予算を超えた最初の呼び出しを指す。ブロック全体を指しても、どれを削ればよいかの手がかりにならない。
// 構成ごとに数える。キーワードを有効にした構成にしか無い呼び出しも数えるために、既定の木へ足したノードまで見る(ShaderCompilation.EnumerateOwnNodes)。
// そのうえで、同時には存在しない呼び出しを足し合わせないように、構成ごとに数えた最大を予算と比べる (ShaderCompilation.TryEnumerateConfigurations)。
// #ifdef _A と #else に 1 回ずつ書いたサンプリングは、どの構成でも 1 回である。
public sealed class SampleBudgetAnalyzer(int maxSamples, params string[] functions) : DiagnosticAnalyzer
{
    private readonly ImmutableHashSet<string> _functions = [.. functions];

    // その名前を数えるかどうかを判定する。
    // types は解析した言語の型と組み込み関数 (compilation.TypeSystem)。
    // name は関数またはメソッドの名前。
    // 数えるなら true。
    // 名前を渡さなければ、ツールが知っているサンプリング関数を数える。一覧を自分で持つと、新しい読み方が増えたときに古いままになる。
    private bool Counts(ShaderTypeSystem types, string name)
        => _functions.IsEmpty ? types.IsTextureSamplingFunction(name) : _functions.Contains(name);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.TooManySamples];

    public override void Initialize(AnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterSyntaxTreeAction(c =>
        {
            if (c.Unit.GetModel<ShaderCompilation>() is not { } compilation)
            {
                return;
            }

            foreach (AnalyzedProgram program in compilation.Programs)
            {
                List<(InvocationExpressionSyntax Call, ShaderSyntaxToken Name)> samples =
                [
                    .. compilation.EnumerateOwnNodes(program)
                        .OfType<InvocationExpressionSyntax>()
                        .Select(call => (Call: call, Name: NameToken(call)))
                        .Where(sample => sample.Name is { } name && Counts(compilation.TypeSystem, name.Text))
                        .Select(sample => (sample.Call, sample.Name!)),
                ];

                // 条件が分からない呼び出しがあれば数えない。分からないことを誤りにしてはならない。
                if (samples.Count <= maxSamples
                    || !compilation.TryEnumerateConfigurations(samples.Select(s => s.Call), program, out var configurations))
                {
                    continue;
                }

                // いちばん多い構成で数え、その構成で予算を超えた最初の呼び出しを指す。
                List<ShaderSyntaxToken> worst = configurations
                    .Select(configuration => samples.Where(s => configuration.Contains(s.Call)).Select(s => s.Name).ToList())
                    .MaxBy(present => present.Count) ?? [];

                if (worst.Count > maxSamples)
                {
                    c.ReportDiagnostic(
                        CookbookRules.TooManySamples,
                        worst[maxSamples].Span,
                        CookbookProgramSpan.Describe(program),
                        worst.Count,
                        maxSamples);
                }
            }
        });
    }

    // 呼び出しの名前のトークンを返す。
    // invocation は対象の呼び出し。
    // 名前のトークン。名前で呼んでいない場合は null。
    private static ShaderSyntaxToken? NameToken(InvocationExpressionSyntax invocation) => invocation.Target switch
    {
        IdentifierExpressionSyntax identifier => identifier.Identifier,
        MemberAccessExpressionSyntax member => member.NameToken,
        _ => null,
    };
}
