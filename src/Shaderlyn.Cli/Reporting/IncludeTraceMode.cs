namespace Shaderlyn.Cli.Reporting;

/// <summary>
/// ヘッダの中の指摘に、どのシェーダーから取り込んだかの経路 (<see cref="Core.Diagnostics.IncludeRoute"/>) をどこまで出すか(<c>--include-trace</c>、設定ファイルの <c>report: include-trace</c>)。
/// </summary>
public enum IncludeTraceMode
{
    /// <summary>出さない。</summary>
    None,

    /// <summary>最初の 1 本と、ほかに何本あるかを出す (既定)。</summary>
    First,

    /// <summary>すべて出す。</summary>
    All,
}

// IncludeTraceMode の名前 (none / first / all) を読む。
internal static class IncludeTraceModes
{
    // 名前を読む。
    // value は名前。
    // 読めた値。読めなければ null。
    public static IncludeTraceMode? TryParse(string? value) => value switch
    {
        "none" => IncludeTraceMode.None,
        "first" => IncludeTraceMode.First,
        "all" => IncludeTraceMode.All,
        _ => null,
    };
}
