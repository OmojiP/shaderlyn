using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Symbols;
using Shaderlyn.ShaderLab.Syntax;
using Shaderlyn.Unity;

namespace Shaderlyn.LanguageServer;

// ShaderLab の入れ物と宣言の説明。
internal static partial class HoverBuilder
{
    // Shader の宣言を説明する。
    // shader は対象の宣言。
    // 説明。
    // シェーダー名はマテリアルの選択メニューの階層そのものである。最後の区切りより後ろが実際に並ぶ名前になる。
    private static HoverResult DescribeShaderDeclaration(
        ShaderCompilation compilation,
        ShaderDeclarationSyntax shader)
    {
        int separator = shader.Name.LastIndexOf('/');

        string menu = separator > 0
            ? $"メニュー: `{shader.Name[..separator]}` の下に `{shader.Name[(separator + 1)..]}` として並ぶ"
            : "メニューの階層が存在しない。`分類/名前` の形にすると探しやすくなる";

        return new HoverResult(
            $"```shaderlab\nShader \"{shader.Name}\"\n```\n\n{menu}"
            + $"\n\nレンダーパイプライン: {compilation.GetUnity()?.Profile.DisplayName}",
            shader.NameToken.Span);
    }

    // SubShader を説明する。
    // subShader は対象の SubShader。
    // 説明。
    // Unity は上から順に、動く最初の SubShader を選ぶ。
    private static HoverResult DescribeSubShader(SubShaderSyntax subShader)
        => new(
            $"```shaderlab\nSubShader\n```\n\n{subShader.Passes.Count()} 件の Pass。"
            + "\n\nUnity は上から順に見て、動く最初の SubShader を使用する。",
            subShader.Keyword.Span);

    // Pass を説明する。
    // pass は対象の Pass。
    // 説明。
    // LightMode はこの Pass がいつ描かれるかを決める。書かれていないと既定の扱いになり、意図した段階で描かれないことがある。
    private static HoverResult DescribePass(ShaderCompilation compilation, PassSyntax pass)
    {
        string name = pass.Body.Statements
            .OfType<CommandSyntax>()
            .Where(c => string.Equals(c.Name, "Name", StringComparison.OrdinalIgnoreCase))
            .SelectMany(c => c.Arguments.OfType<LiteralArgumentSyntax>())
            .Select(a => a.Token.ValueText)
            .FirstOrDefault() ?? "(名前なし)";

        string lightMode = pass.Body.Statements
            .OfType<TagsBlockSyntax>()
            .SelectMany(t => t.Tags)
            .Where(t => string.Equals(t.Key, "LightMode", StringComparison.OrdinalIgnoreCase))
            .Select(t => $"`{t.Value}`")
            .FirstOrDefault() ?? "指定なし";

        return new HoverResult(
            $"```shaderlab\nPass  // {name}\n```\n\nLightMode: {lightMode}"
            + $"\n\nレンダーパイプライン: {compilation.GetUnity()?.Profile.DisplayName}",
            pass.Keyword.Span);
    }

    // プロパティの型を説明する。
    // type は対象の型。
    // 説明。
    // HLSL 側で受ける型が分からないと対応が取れない。Color を float で受けるといった食い違いは、実行して初めて「値が届かない」形で現れる。
    private static HoverResult DescribePropertyType(PropertyTypeSyntax type)
    {
        string hlsl = type.TypeName.ToUpperInvariant() switch
        {
            "COLOR" or "VECTOR" => "HLSL 側は `float4` / `half4` で受ける",
            "FLOAT" or "RANGE" => "HLSL 側は `float` / `half` で受ける",
            "INT" or "INTEGER" => "HLSL 側は `int` で受ける",
            "2D" => "HLSL 側は `TEXTURE2D` と `SAMPLER`。`_ST` を使用する場合は `float4` も必要",
            "3D" => "HLSL 側は `TEXTURE3D`",
            "CUBE" => "HLSL 側は `TEXTURECUBE`",
            "2DARRAY" => "HLSL 側は `TEXTURE2D_ARRAY`",
            _ => "HLSL 側で受ける型は不明",
        };

        string arguments = type.ArgumentTokens.IsEmpty
            ? string.Empty
            : $" ({string.Join("", type.ArgumentTokens.Select(t => t.Text))})";

        return new HoverResult(
            $"```shaderlab\n{type.TypeName}{arguments}\n```\n\nプロパティの型。{hlsl}",
            type.TypeToken.Span);
    }

    // プロパティ属性を説明する。
    // attribute は対象の属性。
    // 説明。
    // 属性は MaterialPropertyDrawer で自由に足せるため、知らない名前を誤りとして扱ってはならない。
    private static HoverResult DescribeAttribute(PropertyAttributeSyntax attribute)
    {
        string meaning = attribute.Name switch
        {
            "MainColor" => "このシェーダーの主色。`Material.color` から読み書きされる",
            "MainTexture" => "このシェーダーの主テクスチャ。`Material.mainTexture` から読み書きされる",
            "HideInInspector" => "インスペクタに出さない。値は保存される",
            "NoScaleOffset" => "テクスチャの Tiling / Offset を出さない。`_ST` も不要になる",
            "Normal" => "法線マップとして扱う。設定を誤ると警告が出る",
            "HDR" => "HDR の色として扱う。1 を超える値を入れられる",
            "PerRendererData" => "マテリアルではなく描画側から与える。インスペクタでは編集できない",
            "Toggle" or "ToggleOff" => "チェックボックスとして出し、対応するシンボルを切り替える",
            "KeywordEnum" => "選択肢として出し、対応するシンボルを切り替える",
            "Enum" => "選択肢として出す",
            "Space" or "Header" => "インスペクタの見た目を整える",
            _ => "このツールが知らない属性。`MaterialPropertyDrawer` で足したものかもしれない",
        };

        return new HoverResult(
            $"```shaderlab\n[{attribute.Name}]\n```\n\n{meaning}",
            attribute.NameToken.Span);
    }

    // 埋め込みコードブロックを説明する。
    // block は対象のブロック。
    // offset はカーソルのオフセット。
    // 説明。
    // HLSLINCLUDE は同じブロック内の各 *PROGRAM の先頭へ差し込まれる。この挙動を知らないと、なぜ他の Pass にも影響するのかが分からない。
    private static HoverResult DescribeProgramBlock(
        ShaderCompilation compilation,
        ProgramBlockSyntax block,
        int offset)
    {
        string keyword = block.Delimiter?.StartKeyword ?? "PROGRAM";

        AnalyzedProgramInfo info = Summarize(compilation, block);

        string note = keyword.EndsWith("INCLUDE", StringComparison.Ordinal)
            ? "同じブロック内の各 PROGRAM の先頭へ差し込まれる共通コード片。"
            : $"{info.Uniforms} 件の uniform を参照できる。";

        return new HoverResult(
            $"```shaderlab\n{keyword}\n```\n\n{note}"
            + (info.Unresolved > 0
                ? $"\n\n**解決できない include が {info.Unresolved} 件ある。**"
                  + "この状態では対応検査を見送る (CF0101)。"
                : string.Empty),
            GetProgramKeywordSpan(block, offset));
    }

    // カーソルが指しているほうのキーワードの範囲を求める。
    // block は対象のブロック。
    // offset はカーソルのオフセット。
    // キーワードの範囲。
    // ブロックのトークンは中身を丸ごと含んでいる。そのまま返すと、エディタは *PROGRAM から END* までを説明の対象として塗る。指したのはキーワード 1 語である。
    private static TextSpan GetProgramKeywordSpan(ProgramBlockSyntax block, int offset)
    {
        TextSpan span = block.Token.Span;

        if (block.Delimiter is not { } delimiter)
        {
            return span;
        }

        TextSpan start = new(span.Start, Math.Min(delimiter.StartKeyword.Length, span.Length));

        return offset <= start.End
            ? start
            : TextSpan.FromBounds(Math.Max(span.Start, span.End - delimiter.EndKeyword.Length), span.End);
    }

    // ブロックの概要。
    // Uniforms は見えている uniform の数。
    // Unresolved は解決できなかった include の数。
    private readonly record struct AnalyzedProgramInfo(int Uniforms, int Unresolved);

    // ブロックに対応する解析結果を要約する。
    // block は対象のブロック。
    // 要約。対応する解析結果が無い場合は 0 件。
    private static AnalyzedProgramInfo Summarize(ShaderCompilation compilation, ProgramBlockSyntax block)
    {
        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (program.GetUnityBlock() is { } unityBlock
                && (ReferenceEquals(unityBlock.Block, block) || unityBlock.IncludeBlocks.Contains(block)))
            {
                return new AnalyzedProgramInfo(program.Uniforms.Length, program.UnresolvedIncludes.Length);
            }
        }

        return default;
    }
}
