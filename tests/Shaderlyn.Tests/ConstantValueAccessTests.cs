using System.Text.RegularExpressions;

namespace Shaderlyn.Tests;

/// <summary>
/// HLSL の意味解析とルールが、リテラルの値を構成ごとの値を求める手段 (<c>ExpressionTypeBinder.GetLiteralValues</c>・<c>GetArrayLengths</c>) で求めていることを検証する。
/// </summary>
/// <remarks>
/// <para>
/// 値を持つシンボルをコードで展開したリテラル (条件ごとの定数) の文字列は、木を展開した構成の値でしかない。
/// 1 本の木で複数の値の構成を表すとき、文字列から値を求めると、ほかの値の構成の検査が抜ける。
/// </para>
/// <para>
/// 文字列から値を求める書き方 (<c>TryGetArrayLength</c>、<c>ShaderLiteral.TryGetInt64</c> などと、リテラルの文字列の <c>TryParse</c>) を探し、
/// 許可した箇所 (値ごとの判定が要らない理由があるもの) にしか無いことを確認する。新しい箇所が見つかったら、構成ごとの値を求める手段で書き直すか、
/// 理由を添えて許可に加える。
/// </para>
/// </remarks>
public sealed class ConstantValueAccessTests
{
    /// <summary>文字列から値を求める書き方。</summary>
    private static readonly Regex RawValueAccess = new(
        @"TryGetArrayLength\(|ShaderLiteral\.(TryGet\w+|GetDigits)\(|TryParse\([^)]*\.Text\b",
        RegexOptions.CultureInvariant);

    /// <summary>調べるディレクトリ (HLSL の経路)。GLSL・Godot・WGSL・Slang だけのルールは、値ごとの木を作るので含めない。</summary>
    private static readonly string[] Directories =
    [
        "src/Shaderlyn.Semantics",
        "src/Shaderlyn.Rules/Hlsl",
        "src/Shaderlyn.Rules/Semantics",
        "src/Shaderlyn.Hlsl",
        "src/Shaderlyn.Unity",
        "src/Shaderlyn.LanguageServer",
    ];

    /// <summary>許可した箇所。ファイル名と、行に含まれる文字列と、理由。</summary>
    private static readonly (string File, string Text, string Reason)[] Allowed =
    [
        ("ExpressionTypeBinder.ConstantValues.cs", "ShaderLiteral.TryGetInt64(token, out long written)", "構成ごとの値を求める手段そのもの"),
        ("HlslNamedConstants.cs", "ShaderLiteral.TryGetInt64(token, out long literal)", "構成によって値が変わるリテラルは求めない (ValueSymbol と ConstantChoices で除く)"),
        ("ExpressionTypeBinder.ConstantValues.cs", "ShaderLiteral.TryGetDouble(token, out double value)", "浮動小数のリテラル。構成ごとの値を持つのは整数だけである"),
        ("ExpressionTypeBinder.cs", "declarator.TryGetArrayLength(out int length)", "条件ごとに複数回宣言した構造体のフィールドの比較。そのフィールドの長さに条件ごとの定数を使用したら、値ごとの木を作る"),
        ("NameResolution.cs", "public bool TryGetArrayLength(out int length)", "公開 API。HLSL のルールは GetArrayLengths を使用する"),
        ("NameResolution.cs", "variable.TryGetArrayLength(out length)", "公開 API の実装"),
        ("NameResolution.cs", "parameter.TryGetArrayLength(out length)", "公開 API の実装"),
        ("NameResolution.cs", "candidate.TryGetArrayLength(out int each)", "公開 API の実装"),
        ("ShaderCompilation.cs", "int.TryParse(literal.Text", "木を展開し終えたときのマクロの値 (コードのトークンではない)"),
        ("TemplateDeduction.cs", "ShaderLiteral.GetDigits(token).Length == token.Text.Length", "接尾辞の有無だけを見る (宣言した値は前処理で接尾辞の無い整数に限っている)"),
        ("TemplateDeduction.cs", "int.TryParse(count.Text, out int columns)", "型の引数 (vector<T, N>) の成分の数。型の引数に条件ごとの定数を使用したら、値ごとの木を作る"),
        ("SpirvLimits.Failures.cs", "int.TryParse(token.Text", "ビットフィールドの幅。幅に条件ごとの定数を使用したら、値ごとの木を作る"),
        ("CallSignatureAnalyzer.cs", "resolution.TryGetArrayLength(out int length) ? $\"{element}[{length}]\"", "GLSL だけの経路 (DescribeGlslArrayArgument)"),
        ("CallSignatureAnalyzer.cs", "field.TryGetArrayLength(out int fieldLength)", "GLSL だけの経路 (DescribeGlslArrayArgument)"),
        ("CallSignatureAnalyzer.cs", "v.IsArray && v.TryGetArrayLength(out _)", "長さが数で書かれているかだけを見る (値によらない)"),
        ("StageRestrictedFeatureAnalyzer.cs", "long.TryParse(literal.Token.Text", "書き方 (接尾辞の無い 10 進の整数) の判定だけ。値は GetLiteralValues で求める"),
        ("ValueConversionAnalyzer.cs", "FindGlslListMismatch(glsl, structs, list, declaration.Type.Name", "GLSL だけの経路"),
        ("ValueConversionAnalyzer.cs", "field.ArrayDimensions == 1 && field.TryGetArrayLength(out int n)", "GLSL だけの経路 (FindGlslListMismatch)"),
        ("DeclarationSyntaxAnalyzer.cs", "ShaderLiteral.GetDigits(token)", "桁あふれの判定。宣言した値は前処理で int に収まるものに限っている"),
    ];

    /// <summary>文字列から値を求める書き方が、許可した箇所にしか無いことを検証する。</summary>
    [Fact]
    public void リテラルの値は構成ごとの値を求める手段で求める()
    {
        string root = TestPaths.RepositoryRoot();
        List<string> unexpected = [];
        HashSet<(string File, string Text)> used = [];

        foreach (string directory in Directories)
        {
            foreach (string path in Directory.EnumerateFiles(Path.Combine(root, directory), "*.cs", SearchOption.AllDirectories))
            {
                if (path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                string file = Path.GetFileName(path);

                // HLSL 以外の言語の型の仕組み (Shaderlyn.Semantics の GlslTypeSystem など) は、値ごとの木を作るので調べない。
                if (file.StartsWith("Glsl", StringComparison.Ordinal) || file.StartsWith("Godot", StringComparison.Ordinal)
                    || file.StartsWith("Wgsl", StringComparison.Ordinal) || file.StartsWith("Slang", StringComparison.Ordinal))
                {
                    continue;
                }
                string[] lines = File.ReadAllLines(path);

                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];

                    if (line.TrimStart().StartsWith("///", StringComparison.Ordinal)
                        || line.TrimStart().StartsWith("//", StringComparison.Ordinal)
                        || !RawValueAccess.IsMatch(line))
                    {
                        continue;
                    }

                    if (Allowed.FirstOrDefault(a => a.File == file && line.Contains(a.Text, StringComparison.Ordinal)) is { File: not null } allowed)
                    {
                        used.Add((allowed.File, allowed.Text));
                        continue;
                    }

                    unexpected.Add($"{Path.GetRelativePath(root, path)}:{i + 1}: {line.Trim()}");
                }
            }
        }

        Assert.True(unexpected.Count == 0, string.Join(Environment.NewLine, unexpected));

        // 書き直して要らなくなった許可は消す。
        Assert.Empty(Allowed.Where(a => !used.Contains((a.File, a.Text))).Select(a => $"{a.File}: {a.Text}"));
    }
}
