using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Cookbook;

// 呼ばれる先が、禁じた形のオーバーロードである呼び出しを報告する。
// 照合するのは、解決された宣言の仮引数の型である。実引数に書かれた型ではない。HLSL は暗黙の変換を行うので、Mix(1, uv) のように書かれた型が仮引数の型と一致しない呼び出しは普通にある。
// 書かれた型で照合すると、そういう呼び出しを取りこぼす。
// ShaderCompilation.ResolveCall が解決を引き受ける。出現条件での絞り込みと、実引数の型による候補の選択はそちらにある。
// 解決できなかったときは報告しない。候補が絞れなかった、型が分からなかった、組み込み関数だった、のいずれも「その形で呼んでいる」ことの証拠にならない。
// null を渡した位置は何の型でもよい。new BannedOverloadAnalyzer("Mix", null, "float2") のように、気にする位置だけを書ける。
public sealed class BannedOverloadAnalyzer(string function, params string?[] parameterTypes) : ShaderRuleAnalyzer
{
    private readonly ImmutableArray<string?> _parameters = [.. parameterTypes];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CookbookRules.BannedOverload];

    protected override void InitializeShader(ShaderAnalysisContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.RegisterNodeAction<InvocationExpressionSyntax>(c =>
        {
            if (c.Node.TargetName is not { } name
                || !string.Equals(name, function, StringComparison.Ordinal))
            {
                return;
            }

            OverloadResolution resolution = c.Compilation.ResolveCall(c.Node, c.Program);

            // どれが呼ばれるか決まっていないなら、禁じた形だとは言えない。
            if (!resolution.IsResolved || !Matches(resolution.ParameterTypes))
            {
                return;
            }

            c.ReportDiagnostic(
                CookbookRules.BannedOverload,
                c.Node.Target.Span,
                function,
                string.Join(", ", resolution.ParameterTypes));
        });
    }

    // 解決先の形が、禁じた形かを判定する。
    // resolved は解決先の仮引数の型。
    // 禁じた形なら true。
    private bool Matches(ImmutableArray<string> resolved)
    {
        if (resolved.Length != _parameters.Length)
        {
            return false;
        }

        for (int i = 0; i < _parameters.Length; i++)
        {
            if (_parameters[i] is { } expected
                && !string.Equals(resolved[i], expected, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
