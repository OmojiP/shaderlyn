using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;
using Shaderlyn.ShaderLab.Syntax;

namespace Shaderlyn.LanguageServer;

// 定義の位置 1 つ分。
// FilePath は定義があるファイル。
// Range は定義の範囲。
internal readonly record struct DefinitionTarget(string FilePath, LinePositionSpan Range);

// カーソルの下の名前の定義を探す。
// 取り込んだヘッダの中も対象にする。Unity のシェーダーはマクロと関数のほとんどを URP のヘッダから受け取っており、このファイルの中しか探さないのでは、ほとんどの名前で飛べないことになる。
// プロパティと uniform の間も繋ぐ。この 2 つは別の言語で別々に書かれており、対応が取れているかを目で追うのが最も面倒な部分である。
internal static partial class DefinitionBuilder
{
    // 指定した位置にある名前の定義を探す。
    // offset はカーソルのオフセット。
    // 見つかった定義。無い場合は空。
    public static IReadOnlyList<DefinitionTarget> Build(ShaderCompilation compilation, int offset)
    {
        ArgumentNullException.ThrowIfNull(compilation);

        // #include は名前ではなくパスを指しているので、識別子を探す前に見る。
        if (FindInclude(compilation, offset) is { } include)
        {
            return OnlyOpenableFiles(compilation, [include]);
        }

        // 構造体のフィールドは左側の型で決まるため、名前だけの探索より先に見る。
        if (FindShaderLabProperty(compilation, offset) is { } fromProperty)
        {
            return OnlyOpenableFiles(compilation, [fromProperty]);
        }

        if (CursorTarget.FindIdentifier(compilation, offset) is not { } name)
        {
            return [];
        }

        List<DefinitionTarget> targets = [];

        Add(targets, FindStructField(compilation, offset));
        Add(targets, FindLocal(compilation, name));
        Add(targets, FindUniform(compilation, name));
        AddRange(targets, FindFunctionsAndStructs(compilation, name.Text));
        Add(targets, FindMacro(compilation, name.Text));
        Add(targets, FindProperty(compilation, name.Text));

        return OnlyOpenableFiles(compilation, targets);
    }

    // エディタが開ける先を指す定義だけを残す。
    // targets は絞り込む定義。
    // 開ける先を指すもの。
    // 解析の中には、ファイルに対応しない出所がある。定義済みマクロは <定義済みマクロ>、トークン連結や構文エラーからの復元は <トークン連結> や <合成> を出所として持つ。これらはファイル名ではない。
    // そのまま返すと、エディタは作業フォルダーからの相対パスとして解釈し、「ファイルが見つからなかったため、エディターを開くことができませんでした」と書かれたタブを開く。飛べない先を返すくらいなら、何も返さないほうがよい。
    // 何も返さなければ、エディタは「定義が見つかりません」と正しく言う。
    // 解析中のファイル自身は、実在を確かめない。エディタが開いている以上、そこへは必ず飛べる。まだ保存していない新規ファイルはディスクに無いが、そこで自分の関数へ飛べなくなるのは明らかにおかしい。
    private static IReadOnlyList<DefinitionTarget> OnlyOpenableFiles(
        ShaderCompilation compilation,
        List<DefinitionTarget> targets)
    {
        targets.RemoveAll(t =>
            !string.Equals(t.FilePath, compilation.Text.FilePath, StringComparison.Ordinal)
            && !IsRealFile(t.FilePath));

        return targets;
    }

    // パスが実在するファイルを指しているかを判定する。
    // filePath は判定するパス。
    // 実在するファイルであれば true。
    private static bool IsRealFile(string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || filePath.StartsWith('<'))
        {
            return false;
        }

        try
        {
            return File.Exists(filePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 見に行けないものは、飛べるとは言えない。
            return false;
        }
    }

    // 見つかった定義を、重複を避けて加える。
    // targets は加える先。
    // target は加える定義。
    private static void Add(List<DefinitionTarget> targets, DefinitionTarget? target)
    {
        if (target is { } found && !targets.Contains(found))
        {
            targets.Add(found);
        }
    }

    // 見つかった定義をまとめて、重複を避けて加える。
    // targets は加える先。
    // found は加える定義。
    private static void AddRange(List<DefinitionTarget> targets, IEnumerable<DefinitionTarget> found)
    {
        foreach (DefinitionTarget target in found)
        {
            Add(targets, target);
        }
    }

    // 位置を定義として表す。
    // location は対象の位置。
    // 定義。
    private static DefinitionTarget ToTarget(Core.Diagnostics.Location location)
        => new(location.FilePath, location.LineSpan);

    // 位置を定義として表す。
    // 定義。
    private static DefinitionTarget ToTarget(ShaderSyntaxToken token)
        => new(token.Source.FilePath, token.Source.GetLinePositionSpan(token.Span));
}
