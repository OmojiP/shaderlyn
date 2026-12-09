using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Slang.Parsing;

namespace Shaderlyn.Slang;

// Slang の設定 (PreprocessorOptions.Language)。
internal sealed record SlangLanguageOptions : ShaderLanguageOptions
{
    public static SlangLanguageOptions Default { get; } = new();

    // どの列挙型の列挙子も、型の名前で修飾せずに書けるか (slangc の -unscoped-enum、設定ファイルの slang: unscoped-enums)。
    // 既定は false ([UnscopedEnum] を付けた列挙型だけ)。
    public bool UnscopedEnums { get; init; }

    public override string DescribeUnavailable() => "Slang";

    public override bool IsCompleteUnits(ImmutableArray<ShaderSyntaxToken> tokens) => SlangParser.IsCompleteUnits(tokens);

    // Slang の #language slang 2026 は、言語のバージョンを選ぶ。
    public override bool IsLanguageDirective(string name) => name is "language" or "lang";

    // slangc 2026.19 で確かめた: hlsl_vk_buffer_pointer は 1、知らない名前は 0。
    public override bool? HasFeature(string feature) => feature is "hlsl_vk_buffer_pointer";

    public override bool AllowsBareLineDirective => true;
}
