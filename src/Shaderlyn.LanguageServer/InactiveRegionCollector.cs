using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Unity;

namespace Shaderlyn.LanguageServer;

// 効いていない行の範囲。
// StartLine は最初の行 (0 始まり)。
// EndLine は範囲の次の行 (0 始まり、この行は含まない)。
internal readonly record struct InactiveLineRange(int StartLine, int EndLine);

// 条件が外れて、どの構成でも効いていない範囲を集める。
// 1 つの構成で外れただけでは「効いていない」と言わない。#pragma multi_compile のシンボルで守られた分岐は、既定の構成では外れていても別のバリアントでは通る。
// 薄く表示すると「直しても意味が無いコード」に見え、実際に出荷されるコードが放置される。だから既定の構成とシンボルのバリアントのすべてで外れていた範囲だけを出す。
// 判断の前提が欠けている構成の結果は使わない。ヘッダを取り込めていなければ、そこで定義されるはずのマクロが見えず、通る分岐まで外れて見える。展開しなかったシンボルで守られた分岐も、別の構成では通る。
// 分からないものは、効いていると見なす側へ倒す。
// プラットフォームやバージョンで決まる条件も、効いていると見なす。解析は D3D11・Unity 6 の構成を仮に選んで展開している。
// #if SHADER_API_MOBILE の中はこの構成では外れるが、モバイル向けのビルドでは通る。URP の TerrainLit.shader がこの形の分岐を持っている。
internal static class InactiveRegionCollector
{
    // ビルドの対象や段階によって値が変わる、Unity が定義するマクロの名前の先頭。
    // 解析が仮に選んだ値 (UnityOptions.DefaultPredefinedMacros) に加えて、解析では定義しないが実際のビルドでは定義される側の名前も含める。
    private static readonly string[] EnvironmentMacroPrefixes =
        ["SHADER_API_", "SHADER_STAGE_", "SHADER_TARGET", "UNITY_PLATFORM_", "UNITY_COMPILER_", "UNITY_VERSION"];

    // すべての構成で効いていない範囲を集める。
    // 行の順に並べ、重なりをまとめた範囲。
    public static ImmutableArray<InactiveLineRange> Collect(ShaderCompilation compilation)
        => Collect(compilation, trustSymbolConfiguration: false);

    // 利用者が選んだ 1 つの構成で効いていない範囲を集める。
    // compilation は選んだシンボルだけを有効にし、バリアントも両方の分岐の併記も使わずに組んだセマンティックモデル(AnalysisSession.CreateConfigurationModel)。
    // 行の順に並べ、重なりをまとめた範囲。
    // シンボルで守られた分岐も薄くする。利用者が構成を選んだのだから、選ばなかったシンボルは無効である。
    // バリアントを展開しないモデルでは条件が見ているシンボルがすべて「展開しなかった」側に入るが、ここではそれを「判断できない」とは扱わない。
    // プラットフォームで決まる条件と、ヘッダを取り込めなかった構成は、今までどおり効いていると見なす。シンボルを選んでも、それらの値は分からないままである。
    public static ImmutableArray<InactiveLineRange> CollectSelectedConfiguration(ShaderCompilation compilation)
        => Collect(compilation, trustSymbolConfiguration: true);

    // 範囲を集める。
    // trustSymbolConfiguration は展開しなかったシンボルの分岐も判断に使うかどうか。
    // 行の順に並べ、重なりをまとめた範囲。
    private static ImmutableArray<InactiveLineRange> Collect(ShaderCompilation compilation, bool trustSymbolConfiguration)
    {
        ArgumentNullException.ThrowIfNull(compilation);

        string filePath = compilation.Text.FilePath;

        // 組として同時に有効にする構成を作らなかったシンボルも、判断できない側に入れる。
        // 組でしか通らない分岐は、1 つずつの構成ではどれも無効に見える。
        HashSet<string> unexplored = trustSymbolConfiguration
            ? []
            : new(
                compilation.UnexploredSymbols.Concat(compilation.UnexploredSymbolCombinations.SelectMany(c => c.Symbols)),
                StringComparer.Ordinal);
        ImmutableArray<AnalyzedProgram> programs = [.. compilation.Programs, .. compilation.SymbolVariants];

        // HLSLINCLUDE は Pass ごとに取り込まれるので、同じ範囲が何度も出てくる。
        HashSet<TextSpan> candidates = [];

        foreach (AnalyzedProgram program in programs)
        {
            PreprocessResult result = program.Tree.PreprocessResult;

            if (result.InactiveRegions.IsDefaultOrEmpty || !result.UnresolvedIncludes.IsEmpty)
            {
                continue;
            }

            foreach (InactiveRegion region in result.InactiveRegions)
            {
                if (string.Equals(region.Location.FilePath, filePath, StringComparison.Ordinal)
                    && !region.ConditionSymbols.Any(unexplored.Contains)
                    && !region.ConditionSymbols.Any(IsEnvironmentMacro))
                {
                    candidates.Add(region.Location.Span);
                }
            }
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        List<int> active = CollectActiveOffsets(programs, filePath);
        List<InactiveLineRange> lines = [];

        foreach (TextSpan span in candidates)
        {
            if (ContainsAny(active, span))
            {
                continue;
            }

            // 範囲は指令の名前の終わりから始まる。指令の行そのものは効いているので次の行から数える。
            int start = compilation.Text.GetLinePosition(span.Start).Line + 1;
            int end = compilation.Text.GetLinePosition(span.End).Line;

            if (end > start)
            {
                lines.Add(new InactiveLineRange(start, end));
            }
        }

        return Merge(lines);
    }

    // ビルドの対象や段階によって値が変わるマクロかどうかを判定する。
    // name は条件に書かれた名前。
    // 変わるものであれば true。
    private static bool IsEnvironmentMacro(string name)
        => UnityOptions.DefaultPredefinedMacros.ContainsKey(name)
           || EnvironmentMacroPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

    // いずれかの構成で展開の結果に残った、このファイルのトークンの位置を集める。
    // programs は既定の構成とシンボルのバリアント。
    // filePath はこのファイルのパス。
    // 並べ替えた開始位置。
    // マクロ展開で生まれたトークンも数える。位置は呼び出し側に重なっており、呼び出しが書かれた場所は効いているコードである。
    private static List<int> CollectActiveOffsets(ImmutableArray<AnalyzedProgram> programs, string filePath)
    {
        List<int> offsets = [];

        foreach (AnalyzedProgram program in programs)
        {
            foreach (ShaderSyntaxToken token in program.Tree.PreprocessResult.Tokens)
            {
                if (token.Span.Length > 0
                    && string.Equals(token.Source.FilePath, filePath, StringComparison.Ordinal))
                {
                    offsets.Add(token.Span.Start);
                }
            }
        }

        offsets.Sort();
        return offsets;
    }

    // 範囲の中に始まる位置が 1 つでもあるかを判定する。
    // sorted は並べ替えた位置。
    // span は調べる範囲。
    // あれば true。
    private static bool ContainsAny(List<int> sorted, TextSpan span)
    {
        int index = sorted.BinarySearch(span.Start);

        if (index < 0)
        {
            index = ~index;
        }

        return index < sorted.Count && sorted[index] < span.End;
    }

    // 重なる範囲と接する範囲をまとめる。
    // ranges はまとめる範囲。
    // 行の順に並べた範囲。
    private static ImmutableArray<InactiveLineRange> Merge(List<InactiveLineRange> ranges)
    {
        ranges.Sort((a, b) => a.StartLine.CompareTo(b.StartLine));

        List<InactiveLineRange> merged = [];

        foreach (InactiveLineRange range in ranges)
        {
            if (merged.Count > 0 && range.StartLine <= merged[^1].EndLine)
            {
                merged[^1] = merged[^1] with { EndLine = Math.Max(merged[^1].EndLine, range.EndLine) };
            }
            else
            {
                merged.Add(range);
            }
        }

        return [.. merged];
    }
}
