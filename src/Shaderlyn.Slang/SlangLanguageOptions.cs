using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Slang.Parsing;

namespace Shaderlyn.Slang;

/// <summary>Slang の設定 (<see cref="PreprocessorOptions.Language"/>)。</summary>
internal sealed record SlangLanguageOptions : ShaderLanguageOptions
{
    /// <summary>既定の設定。</summary>
    public static SlangLanguageOptions Default { get; } = new();

    /// <summary>
    /// どの列挙型の列挙子も、型の名前で修飾せずに書けるか (slangc の <c>-unscoped-enum</c>、設定ファイルの <c>slang: unscoped-enums</c>)。
    /// 既定は <see langword="false"/> (<c>[UnscopedEnum]</c> を付けた列挙型だけ)。
    /// </summary>
    public bool UnscopedEnums { get; init; }

    /// <summary>
    /// GLSL の関数・型・変数の名前を、<c>import glsl;</c> と <c>#version</c> を書かずに使用できるか (slangc の <c>-allow-glsl</c>、設定ファイルの <c>slang: allow-glsl</c>)。
    /// 既定は <see langword="false"/>。
    /// </summary>
    public bool AllowGlsl { get; init; }

    /// <inheritdoc/>
    public override string DescribeUnavailable() => "Slang";

    /// <inheritdoc/>
    /// <remarks>Slang の <c>#language slang 2026</c> は、言語のバージョンを選ぶ。</remarks>
    public override bool IsLanguageDirective(string name) => name is "language" or "lang";

    /// <inheritdoc/>
    /// <remarks>slangc 2026.19 で確かめた: hlsl_vk_buffer_pointer は 1、知らない名前は 0。</remarks>
    public override bool? HasFeature(string feature) => feature is "hlsl_vk_buffer_pointer";

    /// <inheritdoc/>
    public override bool AllowsBareLineDirective => true;

    /// <inheritdoc/>
    public override bool RejectsExtraDirectiveTokens => true;
}
