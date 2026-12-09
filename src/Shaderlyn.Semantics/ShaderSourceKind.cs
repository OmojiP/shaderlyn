namespace Shaderlyn.Semantics;

// 解析対象のファイルが、どの言語として書かれているか。
internal enum ShaderSourceKind
{
    // ShaderLab。埋め込まれた HLSL をブロックごとに解析する。
    ShaderLab,

    // HLSL 単体。ファイル全体を 1 つのブロックとして解析する。
    Hlsl,
}

// 拡張子から、どの言語として解析するかを決める。
// 入口が 3 つあるので、判断はここに一本化する。CLI・--inspect・エディタ常駐がそれぞれ別に判定すると、「CLI では見るのにエディタでは見ない」という食い違いが生まれる。
// 判断の根拠は拡張子だけである。中身を見て推測はしない。.shader の中に ShaderLab が無ければそれは誤りであり、何も伝えずに別の言語として読み直すと、誤りが指摘されなくなる。
internal static class ShaderSourceKinds
{
    // パスから解析する言語を決める。
    // filePath は対象のファイルパス。
    // 解析する言語。判別できない場合は ShaderSourceKind.ShaderLab。
    // 知らない拡張子を ShaderLab として扱うのは、このツールが元々 .shader のためのものであり、拡張子を持たない入力 (エディタの未保存バッファなど) もこれまでどおり ShaderLab として読まれるべきだからである。
    public static ShaderSourceKind FromPath(string? filePath)
    {
        string extension = filePath is null ? string.Empty : Path.GetExtension(filePath);

        return extension.ToLowerInvariant() switch
        {
            ".compute" or ".hlsl" or ".hlsli" or ".cginc" or ".hlslinc" or ".usf" or ".ush" => ShaderSourceKind.Hlsl,
            _ => ShaderSourceKind.ShaderLab,
        };
    }

    // ほかのシェーダーから取り込まれる前提の断片かどうかを判定する。
    // filePath は対象のファイルパス。
    // .hlsl / .cginc / .hlslinc / .hlsli / .ush なら true。
    // 断片だけでは判断できないことがある。シェーダーステージの #pragma やシンボルの宣言は、取り込む側の .shader に書くのが普通である。
    // 断片を単体で開いたときにそれが「無い」と報告すると、正しいファイルに指摘が並ぶ。
    // .compute は含めない。コンピュートシェーダーは 1 ファイルで完結し、#pragma kernel もシンボルの宣言も同じファイルに書く。
    public static bool IsIncludeFragment(string? filePath)
    {
        string extension = filePath is null ? string.Empty : Path.GetExtension(filePath);

        return extension.ToLowerInvariant() is ".hlsl" or ".hlsli" or ".cginc" or ".hlslinc" or ".ush";
    }
}
