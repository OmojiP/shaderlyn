using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Cookbook.Environment;

// 独自エンジンの環境の例。エンジン独自の #pragma で、構成の軸とエントリポイントを宣言する。
// このエンジン (架空の「MyEngine」) の決まり:
// #pragma variant QUALITY 0 1 2: 値を持つ構成の軸。先頭の値が既定
// #pragma variant USE_FOG: 定義されるか・されないかの構成の軸
// #pragma entry MainPS ps_6_6: エントリポイントとコンパイルのターゲット
// USE_ で始まる名前は構成の軸の慣習。宣言し忘れを CF0201 で報告させる
// Generated/ で始まる取り込みは、ビルドのときにエンジンが生成する
// エンジンのシェーダーコンパイラは MYENGINE=1 を定義し、DXC (HLSL 2021) でコンパイルする
// 字句解析・プリプロセッサ・型・ルールは組み込みのものがそのまま働く。環境が教えるのは、エンジンの決まりだけである。
public sealed class MyEngineEnvironment : IHlslEnvironment
{
    // 構成の軸を宣言する #pragma。
    private const string VariantPragma = "variant";

    // エントリポイントを指定する #pragma。
    private const string EntryPragma = "entry";

    public string Name => "myengine";

    public PreprocessorOptions ConfigurePreprocessor(PreprocessorOptions options, SemanticsOptions semantics)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(semantics);

        // DXC が定義するマクロと、エンジンのシェーダーコンパイラが定義するマクロ。設定で与えたものが勝つ。
        return options with
        {
            Language = new HlslLanguageOptions { LanguageVersion = HlslLanguageVersion.Hlsl2021 },
            PredefinedMacros = HlslShaderTarget.CreateCommonDxcMacros(HlslLanguageVersion.Hlsl2021)
                .SetItem("MYENGINE", "1")
                .SetItems(semantics.PredefinedMacros ?? ImmutableDictionary<string, string>.Empty),
        };
    }

    public PreprocessorOptions PrepareUnit(
        ShaderCompilationUnit unit,
        ImmutableArray<ShaderSyntaxToken> tokens,
        PreprocessorOptions options,
        string filePath)
    {
        ArgumentNullException.ThrowIfNull(options);

        // #pragma entry のターゲットで決まるマクロ (__SHADER_TARGET_STAGE など) を足す。
        foreach (PragmaDirective pragma in ReadPragmas(tokens))
        {
            if (pragma.Name == EntryPragma
                && pragma.Arguments.Skip(1).FirstOrDefault() is { } target
                && HlslShaderTarget.TryParse(target.Text, out HlslShaderTarget? parsed))
            {
                return options with
                {
                    PredefinedMacros = parsed.Value.CreateDxcMacros(HlslLanguageVersion.Hlsl2021).SetItems(options.PredefinedMacros),
                };
            }
        }

        return options;
    }

    public VariantSpace ReadDeclaredVariants(ShaderCompilationUnit unit, ImmutableArray<ShaderSyntaxToken> tokens)
        => ReadVariantSpace(ReadPragmas(tokens));

    public VariantSpace ReadVariants(ShaderCompilationUnit unit, PreprocessResult result)
        => ReadVariantSpace(result.Pragmas);

    public ImmutableArray<ShaderEntryPoint> ReadEntryPoints(ShaderCompilationUnit unit, PreprocessResult result)
    {
        List<ShaderEntryPoint> entryPoints = [];

        foreach (PragmaDirective pragma in result.Pragmas.Where(pragma => pragma.Name == EntryPragma))
        {
            ImmutableArray<ShaderSyntaxToken> arguments = [.. pragma.Arguments];

            if (arguments.IsEmpty || arguments[0].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                continue;
            }

            // 2 つ目の引数 (ps_6_6 など) からステージが分かれば渡す。
            // ステージを渡すと、システム値のセマンティクスの検査 (CF0302) がこのエントリポイントにも働く。
            HlslShaderStage? stage = arguments.Length > 1
                                     && HlslShaderTarget.TryParse(arguments[1].Text, out HlslShaderTarget? target)
                                     && target.Value.Stage != HlslShaderStage.Library
                ? target.Value.Stage
                : null;

            entryPoints.Add(new ShaderEntryPoint(arguments[0].Text, "#pragma entry", arguments[0].GetLocation(), stage));
        }

        return [.. entryPoints];
    }

    public bool LooksLikeVariantSymbol(string name)
        => name.StartsWith("USE_", StringComparison.Ordinal);

    public bool IsGeneratedInclude(string path)
        => path.Replace('\\', '/').StartsWith("Generated/", StringComparison.Ordinal);

    // #pragma variant から構成の空間を作る。
    // pragmas は読む #pragma。
    // 構成の空間。
    private static VariantSpace ReadVariantSpace(IEnumerable<PragmaDirective> pragmas)
    {
        VariantSpace space = VariantSpace.Empty;

        foreach (PragmaDirective pragma in pragmas.Where(p => p.Name == VariantPragma))
        {
            ImmutableArray<ShaderSyntaxToken> arguments = [.. pragma.Arguments];

            if (arguments.IsEmpty || arguments[0].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                continue;
            }

            ShaderSyntaxToken name = arguments[0];
            List<int> values = [];

            foreach (ShaderSyntaxToken value in arguments.Skip(1))
            {
                if (int.TryParse(value.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
                {
                    values.Add(number);
                }
            }

            // 宣言の位置を持たせると、使っていない宣言を CF0202 で報告できる。
            space = space.Union(values.Count >= 2
                ? VariantSpace.ForValues(name.Text, values, name.GetLocation())
                : new VariantSpace([new VariantDeclaration(name.Text, VariantSymbolKind.Compiled, name.GetLocation())], []));
        }

        return space;
    }

    // 字句解析しただけのトークンから #pragma の行を読む。
    // tokens はトークン。
    // #pragma の行。
    // 展開の前に構成の軸を知るために使う。展開の後は PreprocessResult.Pragmas を読む。
    private static IEnumerable<PragmaDirective> ReadPragmas(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.HashToken
                || !tokens[i].IsAtLineStart
                || tokens[i + 1].Text != "pragma"
                || tokens[i + 2].IsAtLineStart)
            {
                continue;
            }

            int end = i + 2;

            while (end < tokens.Length && !tokens[end].IsAtLineStart && tokens[end].Kind != ShaderSyntaxKind.EndOfFileToken)
            {
                end++;
            }

            ImmutableArray<ShaderSyntaxToken> line = tokens[(i + 2)..end];
            yield return new PragmaDirective(line, line[0]);
            i = end - 1;
        }
    }
}
