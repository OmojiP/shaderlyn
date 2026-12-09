using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.LanguageServer;

// 利用者が選べる、条件のシンボル。
// Name はシンボルの名前。値を持つシンボルでは、値の条件 (QUALITY==2)。
// Declared は構成の軸として宣言されたシンボルかどうか。Unity なら #pragma multi_compile など、ほかの環境なら設定ファイルの symbols: で宣言したもの。
// Groups は属している、同時には有効にならないシンボルの組 (Unity なら同じ #pragma の行)。組に入っていなければ空。
// 1 つのシンボルが複数の組に入ることがある (at-most-one: [A, B] と at-most-one: [B, C] の B)。
// Variable は値を持つシンボルの名前 (QUALITY)。値を持たなければ null。
// Value は値を持つシンボルの値。値を持たなければ null。
// 同じ組のシンボルは同時に有効にならない。選ばせる画面は、組ごとに「組では 1 つだけ」「外せない組がある」を守る。守らないと、実在しない構成を選べてしまう。値を持つシンボルは、値を 1 つ選ぶ組になる。
internal readonly record struct ConditionSymbol(
    string Name,
    bool Declared,
    ImmutableArray<ConditionGroup> Groups = default,
    string? Variable = null,
    int? Value = null)
{
    // 最初の組の番号。組に入っていなければ -1。
    // 組を 1 つしか知らない古い拡張のために返す。
    public int Group => Groups.IsDefaultOrEmpty ? -1 : Groups[0].Id;

    // 最初の組のどれか 1 つが必ず有効かどうか。
    public bool RequiresOne => !Groups.IsDefaultOrEmpty && Groups[0].RequiresOne;
}

// 同時には有効にならないシンボルの組。
// Id は組の番号。
// RequiresOne は組のどれか 1 つが必ず有効かどうか。_ の無い multi_compile、設定ファイルの one-of、値を持つシンボルが該当する。
internal readonly record struct ConditionGroup(int Id, bool RequiresOne);

// 条件で参照されているシンボルのうち、利用者が選んで切り替えられるものを集める。
// 候補は 2 種類ある。
// どこでも定義されていないシンボル。断片の #ifdef _FOO の _FOO は取り込む側の .shader が定義するので、単体で解析するとその分岐の中は一度も検査されない。
// 選ぶと #define 名前 1 として解析し直す。
// 構成の軸として宣言されたシンボル。解析はすべてのバリアントを合わせて見るので、シンボルで分かれる分岐はどれも効いているように見える。選ぶと、そのシンボルを有効にした構成で「効いていない範囲」を表示する。
// 宣言は環境が読んだ構成の空間 (AnalyzedProgram.Variants) から引く。Unity の #pragma も、設定ファイルの symbols: も同じ形になる。
// 定義を足していないセマンティックモデルから集めること。利用者が選んだシンボルを定義済みにしたモデルでは、そのシンボルが「定義されている」側に入り、候補から消えてしまう。
internal static class ConditionSymbols
{
    // 候補を集める。
    // compilation は定義を足していないセマンティックモデル。
    // 名前順に並べたシンボル。
    public static ImmutableArray<ConditionSymbol> Collect(ShaderCompilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);

        ImmutableArray<AnalyzedProgram> programs = [.. compilation.Programs, .. compilation.SymbolVariants];
        HashSet<string> declared = new(StringComparer.Ordinal);
        Dictionary<string, ImmutableArray<int>> valueSymbols = new(StringComparer.Ordinal);

        // 同時には有効にならない組を集める。画面はこの単位で「1 つだけ」「外せない」を守る。
        // 同じ組 (同じ #pragma の行) はブロックごとに何度も現れるので、並びと RequiresOne が同じなら 1 つに寄せる。
        // 重なる別の組 ([A, B] と [B, C]) は寄せない。寄せると、どちらの組にも入っていない A と C まで同時に選べなくなる。
        List<VariantGroup> distinctGroups = [];
        Dictionary<string, List<ConditionGroup>> groups = new(StringComparer.Ordinal);

        foreach (AnalyzedProgram program in programs)
        {
            declared.UnionWith(program.Variants.Symbols);

            foreach ((string name, ImmutableArray<int> values) in program.Variants.ValueSymbols)
            {
                valueSymbols.TryAdd(name, values);
            }

            foreach (VariantGroup group in program.Variants.Groups)
            {
                if (distinctGroups.Contains(group))
                {
                    continue;
                }

                ConditionGroup entry = new(distinctGroups.Count, group.RequiresOne);
                distinctGroups.Add(group);

                foreach (string symbol in group.Symbols)
                {
                    if (!groups.TryGetValue(symbol, out List<ConditionGroup>? memberships))
                    {
                        memberships = [];
                        groups[symbol] = memberships;
                    }

                    memberships.Add(entry);
                }
            }
        }

        SortedSet<string> symbols = new(StringComparer.Ordinal);

        foreach (AnalyzedProgram program in programs)
        {
            PreprocessResult result = program.Tree.PreprocessResult;

            foreach (ShaderSyntaxToken token in result.ConditionalIdentifiers)
            {
                // このファイルに書かれた条件だけを見る。
                // 取り込んだヘッダの条件を並べても、利用者のファイルのコードは変わらない。
                if (token.IsFromMacroExpansion || !compilation.IsWrittenHere(token))
                {
                    continue;
                }

                // 値を持つシンボルは、値の条件を並べる。画面は値を 1 つ選ばせる。
                if (valueSymbols.TryGetValue(token.Text, out ImmutableArray<int> values))
                {
                    symbols.UnionWith(values.Select(value => VariantValues.Atom(token.Text, value)));
                    continue;
                }

                // シンボルのバリアントでは、そのシンボルがマクロとして定義されている。
                // シンボルは定義の有無にかかわらず、切り替えられるものとして候補に残す。
                if (declared.Contains(token.Text) || !result.Macros.ContainsKey(token.Text))
                {
                    symbols.Add(token.Text);
                }
            }
        }

        return [.. symbols.Select(name => Create(name, declared, groups))];
    }

    // 選んだシンボルから、構成の軸として宣言されたシンボルを除く。
    // symbols は利用者が選んだシンボル。
    // environment は宣言を読む環境。null なら何も除かない。
    // 指摘を出す解析で定義済みにするシンボル。
    // シンボルは指摘を出す解析では定義しない。シンボルの分岐はバリアントとして展開済みで、定義を足しても検査される範囲は増えない。
    // 足すと、バリアントごとに別のシンボルも有効になり、multi_compile _ A B の A と B が同時に定義された、ありえない構成を検査することになる。
    // 宣言は展開前のトークンから拾う (環境の IShaderEnvironment.ReadDeclaredVariants)。ここでセマンティックモデルを組むと、保存のたびに解析が 1 回増える。
    public static ImmutableArray<string> ExcludeDeclaredSymbols(
        SourceText text,
        ImmutableArray<string> symbols,
        IShaderEnvironment? environment)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (symbols.IsDefaultOrEmpty)
        {
            return [];
        }

        if (environment is null)
        {
            return symbols;
        }

        VariantSpace declared = environment.ReadDeclaredVariants(
            HlslEnvironment.WholeFile(text), new ShaderLexer(text).Lex(out _));

        return [.. symbols.Where(symbol => !declared.IsDeclared(symbol))];
    }

    // 候補を 1 つ作る。
    // declared は宣言されたシンボル。
    // groups はシンボルごとの、属している組。
    private static ConditionSymbol Create(
        string name,
        HashSet<string> declared,
        Dictionary<string, List<ConditionGroup>> groups)
    {
        ImmutableArray<ConditionGroup> memberships = groups.TryGetValue(name, out List<ConditionGroup>? found) ? [.. found] : [];

        return VariantValues.TryParseAtom(name, out string? variable, out int value)
            ? new ConditionSymbol(name, declared.Contains(name), memberships, variable, value)
            : new ConditionSymbol(name, declared.Contains(name), memberships);
    }
}
