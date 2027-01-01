using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>前処理の間に集める、トークンとマクロ以外の記録。</summary>
/// <remarks>どの記録も後ろに加えるだけにする。取り込みの展開で増えた分を、位置の差で取り出せる。</remarks>
internal sealed class PreprocessRecords
{
    /// <summary>診断。</summary>
    public List<Diagnostic> Diagnostics { get; } = [];

    /// <summary><c>#pragma</c>。</summary>
    public List<PragmaDirective> Pragmas { get; } = [];

    /// <summary>取り込みと解決の結果。</summary>
    public List<IncludeReference> Includes { get; } = [];

    /// <summary>解決できた取り込み先。重複を含む。</summary>
    public List<string> ResolvedIncludes { get; } = [];

    /// <summary>解決できなかったパス。重複を含む。</summary>
    public List<string> UnresolvedIncludes { get; } = [];

    /// <summary>条件に書かれた名前。</summary>
    public List<ShaderSyntaxToken> ConditionalIdentifiers { get; } = [];

    /// <summary>どの構成も通らない分岐に現れた名前。</summary>
    public List<ShaderSyntaxToken> SkippedIdentifiers { get; } = [];

    /// <summary>解析しているファイルの、どの構成も通らない分岐。</summary>
    public List<InactiveRegion> InactiveRegions { get; } = [];

    /// <summary>利用者が書いたヘッダの、どの構成も通らない分岐。</summary>
    public List<InactiveRegion> UserHeaderInactiveRegions { get; } = [];

    /// <summary>代替の定義 (<see cref="PreprocessorOptions.FallbackMacros"/>) で展開した名前。</summary>
    public List<ShaderSyntaxToken> FallbackMacroUses { get; } = [];

    /// <summary>一部の構成で起きる、ファイルをまたぐマクロの再定義と、その構成。</summary>
    public List<(string Name, Presence When, Diagnostic Diagnostic)> CrossFileRedefinitions { get; } = [];

    /// <summary>解析しているファイルに書かれた定義と、その条件。</summary>
    public List<(MacroDefinition Definition, SymbolCondition Condition)> WrittenDefinitions { get; } = [];

    /// <summary>どの構成でも成り立たない条件。</summary>
    public List<NeverTrueCondition> NeverTrueConditions { get; } = [];

    /// <summary>条件式で評価した、定義されていない名前。</summary>
    public List<UndefinedConditionIdentifier> UndefinedConditionIdentifiers { get; } = [];

    /// <summary>どの構成でも到達する <c>#error</c>。</summary>
    public List<Location> ReachedErrorDirectives { get; } = [];

    /// <summary>一部の構成で到達する <c>#error</c>。</summary>
    public List<KeyValuePair<Location, SymbolCondition>> ConditionalErrorDirectives { get; } = [];

    /// <summary>値の組を持つリテラルとして残したマクロ。重複を含む。</summary>
    public List<string> ConstantMacros { get; } = [];

    /// <summary>リテラルとして残した、値を持つシンボル。重複を含む。</summary>
    public List<string> ValueSymbols { get; } = [];

    /// <summary>マクロの 1 回の使用を分ける数が上限を超えないように、値を 1 つに固定する必要があるシンボル。重複を含む。</summary>
    public List<string> SymbolsToFix { get; } = [];

    /// <summary><c>#error</c> に到達する構成。</summary>
    public List<Presence> ErrorPaths { get; } = [];

    /// <summary>通る分岐の指令と、その構成。</summary>
    public List<(ShaderSyntaxToken Directive, Presence Path)> Branches { get; } = [];

    /// <summary>ある時点での、記録の数。</summary>
    /// <param name="Counts">記録の種類ごとの数。</param>
    public readonly record struct Mark(ImmutableArray<int> Counts);

    /// <summary>今の記録の数を控える。</summary>
    /// <returns>控え。</returns>
    public Mark CreateMark() => new([.. Lists(this).Select(list => list.Count)]);

    /// <summary>控えた後に加えた記録を取り出す。</summary>
    /// <param name="mark">控え。</param>
    /// <returns>加えた記録。</returns>
    public PreprocessRecords Since(Mark mark)
    {
        PreprocessRecords added = new();

        foreach ((RecordList from, RecordList to, int start) in Lists(this).Zip(Lists(added), mark.Counts))
        {
            from.CopyTo(to, start);
        }

        return added;
    }

    /// <summary>取り出した記録を加える。</summary>
    /// <param name="records">加える記録。</param>
    public void Append(PreprocessRecords records)
    {
        foreach ((RecordList from, RecordList to) in Lists(records).Zip(Lists(this)))
        {
            from.CopyTo(to, 0);
        }
    }

    private static ImmutableArray<RecordList> Lists(PreprocessRecords records) =>
    [
        new RecordList<Diagnostic>(records.Diagnostics),
        new RecordList<PragmaDirective>(records.Pragmas),
        new RecordList<IncludeReference>(records.Includes),
        new RecordList<string>(records.ResolvedIncludes),
        new RecordList<string>(records.UnresolvedIncludes),
        new RecordList<ShaderSyntaxToken>(records.ConditionalIdentifiers),
        new RecordList<ShaderSyntaxToken>(records.SkippedIdentifiers),
        new RecordList<InactiveRegion>(records.InactiveRegions),
        new RecordList<InactiveRegion>(records.UserHeaderInactiveRegions),
        new RecordList<ShaderSyntaxToken>(records.FallbackMacroUses),
        new RecordList<(MacroDefinition, SymbolCondition)>(records.WrittenDefinitions),
        new RecordList<NeverTrueCondition>(records.NeverTrueConditions),
        new RecordList<UndefinedConditionIdentifier>(records.UndefinedConditionIdentifiers),
        new RecordList<Location>(records.ReachedErrorDirectives),
        new RecordList<KeyValuePair<Location, SymbolCondition>>(records.ConditionalErrorDirectives),
        new RecordList<string>(records.ConstantMacros),
        new RecordList<string>(records.ValueSymbols),
        new RecordList<string>(records.SymbolsToFix),
        new RecordList<Presence>(records.ErrorPaths),
        new RecordList<(string, Presence, Diagnostic)>(records.CrossFileRedefinitions),
    ];

    private abstract class RecordList
    {
        public abstract int Count { get; }

        public abstract void CopyTo(RecordList target, int start);
    }

    private sealed class RecordList<T>(List<T> items) : RecordList
    {
        private readonly List<T> _items = items;

        public override int Count => _items.Count;

        public override void CopyTo(RecordList target, int start)
        {
            if (start < _items.Count)
            {
                ((RecordList<T>)target)._items.AddRange(_items.Skip(start));
            }
        }
    }
}

/// <summary>どの構成でも成り立たない <c>#if</c> / <c>#elif</c> の条件。</summary>
/// <param name="Directive">指令名のトークン。</param>
/// <param name="Text">条件式の書かれたとおりの文字列。</param>
internal readonly record struct NeverTrueCondition(ShaderSyntaxToken Directive, string Text);
