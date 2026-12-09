using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Semantics.Programs;

// 関数の中の宣言 1 つ。
// Type は宣言した型。
// Declarator は宣言子 (VariableDeclaratorSyntax) か、仮引数 (ParameterSyntax)。
// Condition は使っている位置からこの宣言が見える条件。宣言そのものの出現条件に、内側の同じ名前の宣言が存在しないことを掛け合わせたもの(LocalScopes.Lookup)。
// 範囲に載せる時点では宣言の出現条件だけを持つ。
internal readonly record struct LocalDeclaration(ResolvedTypeName Type, ShaderSyntaxNode Declarator, SymbolCondition Condition);

// 関数 1 つの中で、名前がどの宣言を指すかを決める。
// 名前の範囲は波括弧ごとに追う。使っている位置から外側へたどり、最初に見つかった範囲の宣言を採る。範囲を作るのは次の 4 つである。
// 波括弧 (BlockStatementSyntax)。使っている文より前の文の宣言が見える
// switch の本体 (SwitchStatementSyntax)。波括弧と同じ扱い
// for の初期化 (ForStatementSyntax)。その for 文の中で見え、囲む波括弧の中ではその for 文より後でも見える (下記)
// 関数の仮引数。関数の中のどこからでも見える
// 前後は文の順番で比べる。文字位置では比べない。マクロ展開で生まれたトークンはすべて呼び出し位置の範囲を持つので、マクロが宣言と使用の両方を生むと、位置では前後が決まらない。
// 条件付きの宣言は、外側の宣言を確実には隠さない。#ifdef _A の中の float4 a は、_A が無い構成では存在しないので、そこでは外側の float3 a が見える。
// 使う位置で確実に存在する宣言が見つかるまで、外側の範囲の宣言も候補に加える。
// 候補の型が割れていれば型を決めず、構成ごとに決める仕組みに任せる(ExpressionTypeBinder.EnumerateAssumptions(ShaderSyntaxNode, ExpressionSyntax, ConditionMap))。
// 範囲の規則に載らない場所の宣言は、その名前を判断しない。波括弧を書かない if (x) float a; のような宣言は、どの範囲にも属さない。
// 位置を決められない宣言があるのに外側の宣言で型を決めると、別の変数の型で判定することになる。
// GLSL では、波括弧を書かない if / else / while / do / for の本体は、それだけで 1 つの範囲になる(glslang.y の statement_scoped)。
// そこに書いた宣言は、ほかのどの文からも見えないので、名前の解決に加えない。
// 同じ範囲に同じ名前の宣言が複数あれば、使う位置に近い (後に書いた) 宣言を採る。条件付きの宣言なら、それが無い構成ではその前の宣言も候補に残す。
// for の初期化の変数は、囲む波括弧の範囲へ漏れる。Unity (fxc) が通すのはこの読み方である。
// ループの後でも見え、同じ波括弧の前の同じ名前の宣言より優先する (警告 X3078 "most recent declaration will be used")。漏れるのは囲む波括弧までで、その外では見えない。
// DXC の -HV 2021 は C++ と同じく for 文の中に閉じ込める。
// コードをコンパイルするコンパイラがどれも DXC の HLSL 2021 なら、閉じ込める(HlslLanguageFeatures.LoopVariableOutsideLoop)。
// 波括弧を書かない for / if / while の本体にある for の変数は、外の文の後で使うと fxc が内部エラーになる。その位置では名前を判断しない。
internal sealed class LocalScopes
{
    // 範囲の中の宣言 1 つ。
    // Statement は範囲の中での文の順番。for 文そのものの範囲での初期化は -1、仮引数は int.MinValue。
    // Declarator は同じ文の中での宣言子の順番 (float a, b; の b は 1)。
    private readonly record struct Entry(int Statement, int Declarator, LocalDeclaration Declaration);

    // 範囲を作るノードごとの、名前から宣言への対応。
    private readonly Dictionary<SyntaxNode, Dictionary<string, List<Entry>>> _scopes = [];

    // 範囲の中での、文の順番。
    private readonly Dictionary<SyntaxNode, int> _statementIndex = [];

    // 範囲の直下の文の中で、波括弧を挟まずに入れ子になった for 文の初期化で宣言された名前と、その文の順番。文の後で使うと fxc が内部エラーになるので、判断しない。
    private readonly Dictionary<SyntaxNode, Dictionary<string, List<int>>> _loopNames = [];

    // 範囲の規則に載らない場所で宣言された名前。
    private readonly HashSet<string> _untracked = new(StringComparer.Ordinal);

    // 引いた結果。同じ識別子を何度も引く。
    private readonly Dictionary<IdentifierExpressionSyntax, ImmutableArray<LocalDeclaration>?> _cache = [];

    private readonly ConditionMap _conditions;

    // for の初期化の変数を、囲む波括弧の範囲へ漏らすか。
    private readonly bool _loopVariablesLeak;

    // 宣言の初期値の中で、宣言している名前がもう見えるか。
    private readonly bool _ownNameInInitializer;

    // 波括弧を書かない制御文の本体が、それだけで範囲になるか (GLSL)。
    private readonly bool _unbracedBodyIsScope;

    // 関数の中の宣言を集める。
    // conditions は出現条件の索引。条件付きの宣言が外側を隠すかどうかを決めるのに使う。
    // loopVariablesLeak はfor の初期化の変数を、ループの後でも見えるようにするか (FXC と DXC 2021 より前)。
    // ownNameInInitializer は宣言の初期値の中で、宣言している名前がもう見えるか。HLSL (C と同じ) は見え、GLSL は初期値の後から見える(GLSL 4.60 の 4.2.2 節。
    // vec4 p = vec4(p, 1.0); の右の p は外側の p)。
    // unbracedBodyIsScope は波括弧を書かない制御文の本体が、それだけで範囲になるか。GLSL はなる (if (c) int j = 1; の j は後ろで見えない)。
    // conditionDeclarationsInThenOnly はif の条件に書いた宣言 (Slang の if (let a = x)) を、then の側だけに載せるか。
    // 載せなければ、範囲の規則に載らない宣言として扱う。
    public LocalScopes(
        FunctionDeclarationSyntax function,
        ConditionMap conditions,
        bool loopVariablesLeak = true,
        bool ownNameInInitializer = true,
        bool unbracedBodyIsScope = false,
        bool conditionDeclarationsInThenOnly = false)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(conditions);

        _conditions = conditions;
        _loopVariablesLeak = loopVariablesLeak;
        _ownNameInInitializer = ownNameInInitializer;
        _unbracedBodyIsScope = unbracedBodyIsScope;

        foreach (ParameterSyntax parameter in function.ParameterList)
        {
            Add(
                function,
                parameter.Name,
                new Entry(
                    int.MinValue,
                    0,
                    new LocalDeclaration(
                        new ResolvedTypeName(
                            parameter.Type.Name,
                            parameter.IsArray,
                            ExpressionTypeBinder.GetTemplateArgument(parameter.Type),
                            parameter.ArrayDimensions),
                        parameter,
                        conditions.GetCondition(parameter))));
        }

        HashSet<VariableDeclarationSyntax> tracked = [];

        foreach (SyntaxNode node in function.DescendantNodesAndSelf())
        {
            switch (node)
            {
                case BlockStatementSyntax block:
                    AddStatements(block, block.Statements, tracked);
                    break;

                case SwitchStatementSyntax body:
                    AddStatements(body, body.Statements, tracked);
                    break;

                case ForStatementSyntax loop when loop.Initializer is VariableDeclarationSyntax initializer:
                    AddDeclaration(loop, -1, initializer, tracked);

                    if (loop.Condition is ConditionDeclarationExpressionSyntax forCondition)
                    {
                        AddDeclaration(loop, -1, forCondition.Declaration, tracked);
                    }

                    break;

                // 条件に書いた宣言 (GLSL の while (bool b = x < 45)) は、ループの中で見える。
                case ForStatementSyntax { Condition: ConditionDeclarationExpressionSyntax condition } loop:
                    AddDeclaration(loop, -1, condition.Declaration, tracked);
                    break;

                case WhileStatementSyntax { Condition: ConditionDeclarationExpressionSyntax condition } loop:
                    AddDeclaration(loop, -1, condition.Declaration, tracked);
                    break;

                case IfStatementSyntax { Condition: ConditionDeclarationExpressionSyntax condition } branch when conditionDeclarationsInThenOnly:
                    AddDeclaration(branch.ThenStatement, -1, condition.Declaration, tracked);
                    break;

                default:
                    break;
            }
        }

        // 範囲に載せられなかった宣言。構造体のフィールドは変数ではないので除く。
        foreach (VariableDeclarationSyntax declaration in function.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>())
        {
            if (tracked.Contains(declaration)
                || declaration.Ancestors().TakeWhile(a => a is not FunctionDeclarationSyntax).Any(a => a is StructDeclarationSyntax))
            {
                continue;
            }

            // 波括弧を書かない本体の宣言は、それ自身の範囲にしか無い。
            if (_unbracedBodyIsScope
                && declaration.Parent is LocalDeclarationStatementSyntax { Parent: not (BlockStatementSyntax or SwitchStatementSyntax) })
            {
                continue;
            }

            foreach (VariableDeclaratorSyntax declarator in declaration.Variables)
            {
                _untracked.Add(declarator.Name);
            }
        }

        HasVaryingTypes = _scopes.Values
            .SelectMany(byName => byName)
            .GroupBy(pair => pair.Key, StringComparer.Ordinal)
            .Any(group => group.SelectMany(pair => pair.Value).Select(e => e.Declaration.Type).Distinct().Count() > 1);
    }

    // 同じ名前を違う型で宣言している箇所があるかどうか。
    // 無ければ、構成ごとに型を決める仕組みを動かす必要がない。範囲が違えば別の変数なので、実際に型が割れるとは限らない。早抜けのための目安である。
    public bool HasVaryingTypes { get; }

    // 識別子から見える宣言を返す。
    // identifier は使っている識別子。
    // 見える宣言。関数の中に宣言が無ければ空 (関数の外を引けばよい)。範囲の規則に載らない宣言があって判断できない場合は null。
    public ImmutableArray<LocalDeclaration>? Lookup(IdentifierExpressionSyntax identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);

        if (!_cache.TryGetValue(identifier, out ImmutableArray<LocalDeclaration>? found))
        {
            found = _cache[identifier] = Find(identifier);
        }

        return found;
    }

    private ImmutableArray<LocalDeclaration>? Find(IdentifierExpressionSyntax identifier)
    {
        string name = identifier.Name;

        if (_untracked.Contains(name))
        {
            return null;
        }

        SymbolCondition use = _conditions.GetCondition(identifier);

        // どの構成にも存在しない使用 (定義ごとに複製した文のうち、この木の構成では通らない複製) は判断しない。
        // 「決して成り立たない」はどの条件にも含まれるので、最も近い宣言を確実に存在するものとして選び、別の複製の宣言の型で判定していた。
        // Unreal の TSRResolveHistory.usf で、DIM_16BIT_VALU を既定の値で展開した木に残った 16 ビットの場合の複製の Color を float3 の複製と取り違え、CF0410 と報告していた。
        if (use.IsNever)
        {
            return null;
        }

        ImmutableArray<LocalDeclaration>.Builder found = ImmutableArray.CreateBuilder<LocalDeclaration>();
        SyntaxNode child = identifier;

        // 内側の範囲で同じ名前の宣言が存在する構成。そこでは外側の宣言は隠れている。
        SymbolCondition hidden = SymbolCondition.Never;

        foreach (SyntaxNode ancestor in identifier.Ancestors())
        {
            // 前の文の、波括弧を挟まずに入れ子になった for の変数。fxc でも正しく扱えない。
            if (_loopNames.TryGetValue(ancestor, out Dictionary<string, List<int>>? loops)
                && loops.TryGetValue(name, out List<int>? starts)
                && _statementIndex.TryGetValue(child, out int current)
                && starts.Exists(start => start < current))
            {
                return null;
            }

            if (_scopes.TryGetValue(ancestor, out Dictionary<string, List<Entry>>? byName)
                && byName.TryGetValue(name, out List<Entry>? entries))
            {
                (int position, int declarator) = PositionOf(ancestor, child, identifier);

                // 使う位置に近い宣言から見る。確実に存在する宣言があれば、それより前と外側の同じ名前は隠れている。
                IEnumerable<Entry> visible = entries
                    .Where(entry => entry.Statement < position
                                    || (entry.Statement == position
                                        && (entry.Declarator < declarator || (entry.Declarator == declarator && _ownNameInInitializer))))
                    .OrderByDescending(entry => entry.Statement)
                    .ThenByDescending(entry => entry.Declarator);

                foreach (Entry entry in visible)
                {
                    SymbolCondition declared = entry.Declaration.Condition;

                    found.Add(entry.Declaration with
                    {
                        Condition = hidden.IsNever ? declared : declared.And(hidden.Negate()),
                    });

                    if (IsCertainlyPresent(declared, use))
                    {
                        return found.ToImmutable();
                    }

                    hidden = hidden.Or(declared);
                }
            }

            if (ancestor is FunctionDeclarationSyntax)
            {
                break;
            }

            child = ancestor;
        }

        return found.ToImmutable();
    }

    // 範囲の中で、使っている位置がどこにあたるかを求める。
    // scope は範囲を作るノード。
    // child は範囲の直下にある、使っている位置を含むノード。
    // identifier は使っている識別子。
    // 文の順番と、同じ文の中での宣言子の順番。この位置より前の宣言が見える。同じ文なら、その宣言子までが見える。
    // 同じ宣言子を含むのは、C と同じく宣言した名前がその初期化子の中で既に見えるためである(float a = a; の右の a は、いま宣言した a)。
    private (int Statement, int Declarator) PositionOf(SyntaxNode scope, SyntaxNode child, IdentifierExpressionSyntax identifier)
    {
        int statement = scope switch
        {
            FunctionDeclarationSyntax => int.MaxValue,
            ForStatementSyntax loop => ReferenceEquals(loop.Initializer, child) ? -1 : int.MaxValue,

            // 本体の文でなければ (switch の対象の式など)、この範囲の宣言はまだ見えない。
            _ => _statementIndex.TryGetValue(child, out int index) ? index : -1,
        };

        return (statement, statement is int.MaxValue ? int.MaxValue : DeclaratorOf(identifier, child));
    }

    // 識別子を含む宣言子が、その文の中で何番目かを求める。
    // identifier は使っている識別子。
    // statement は識別子を含む文。
    // 宣言子の順番。宣言子の中に無ければ int.MaxValue。
    private static int DeclaratorOf(IdentifierExpressionSyntax identifier, SyntaxNode statement)
    {
        foreach (SyntaxNode ancestor in identifier.Ancestors())
        {
            if (ReferenceEquals(ancestor, statement))
            {
                break;
            }

            if (ancestor is VariableDeclaratorSyntax declarator
                && declarator.Parent is VariableDeclarationSyntax declaration)
            {
                int index = 0;

                foreach (VariableDeclaratorSyntax candidate in declaration.Variables)
                {
                    if (ReferenceEquals(candidate, declarator))
                    {
                        return index;
                    }

                    index++;
                }
            }
        }

        return int.MaxValue;
    }

    // その宣言が、使う位置で確実に存在するかを判定する。
    // declared は宣言の出現条件。
    // use は使う位置の出現条件。
    // 確実に存在するなら true。分からなければ false。
    private bool IsCertainlyPresent(SymbolCondition declared, SymbolCondition use)
    {
        if (declared.IsAlways)
        {
            return true;
        }

        return !declared.IsUnknown
               && !use.IsUnknown
               && !_conditions.IsPossible(use.And(declared.Negate()));
    }

    private void AddStatements(SyntaxNode scope, ImmutableArray<StatementSyntax> statements, HashSet<VariableDeclarationSyntax> tracked)
    {
        for (int i = 0; i < statements.Length; i++)
        {
            _statementIndex[statements[i]] = i;

            if (statements[i] is LocalDeclarationStatementSyntax { Declaration: VariableDeclarationSyntax declaration })
            {
                AddDeclaration(scope, i, declaration, tracked);
            }
            else if (statements[i] is LocalDeclarationStatementSyntax { Declaration: StructDeclarationSyntax structure })
            {
                // 構造体の宣言と同時に宣言した変数 (struct S { float y[5]; } str;)。
                AddStructInstances(scope, i, structure);
            }
            else if (_loopVariablesLeak && statements[i] is ForStatementSyntax { Initializer: VariableDeclarationSyntax initializer })
            {
                // 初期化の変数は囲む範囲へ漏れる。その for 文より後の文から見える。
                AddDeclaration(scope, i, initializer, tracked);
            }

            // 波括弧を挟まずに入れ子になった for の変数は、この文の後では判断しない。
            IEnumerable<ForStatementSyntax> nestedLoops = UnbracedNestedLoops(statements[i]);

            foreach (ForStatementSyntax nested in _loopVariablesLeak ? nestedLoops : [])
            {
                if (nested.Initializer is VariableDeclarationSyntax nestedInitializer
                    && !nested.Ancestors()
                        .TakeWhile(ancestor => !ReferenceEquals(ancestor, statements[i]))
                        .Append(statements[i])
                        .Any(ancestor => ancestor is BlockStatementSyntax or SwitchStatementSyntax))
                {
                    AddLoopNames(scope, i, nestedInitializer);
                }
            }
        }
    }

    // 文の中で、波括弧のブロックと switch を挟まずに入れ子になった for を返す (文そのものは除く)。
    // statement は文。
    // 入れ子の for。順番は決まっていない。
    // ブロックと switch の中には入らない。その中の for は、その範囲の文として別に調べる。子孫をすべて列挙してから除くと、深く入れ子になった文で、同じ子孫を外側の文の数だけ繰り返したどっていた。
    private static IEnumerable<ForStatementSyntax> UnbracedNestedLoops(StatementSyntax statement)
    {
        if (statement is BlockStatementSyntax or SwitchStatementSyntax)
        {
            yield break;
        }

        Stack<SyntaxNode> pending = new();
        pending.Push(statement);

        while (pending.TryPop(out SyntaxNode? node))
        {
            if (node is BlockStatementSyntax or SwitchStatementSyntax)
            {
                continue;
            }

            if (node is ForStatementSyntax loop && !ReferenceEquals(loop, statement))
            {
                yield return loop;
            }

            foreach (SyntaxNode child in node.ChildNodes())
            {
                pending.Push(child);
            }
        }
    }

    // 関数の中で構造体の宣言と同時に宣言した変数を、その文より後から見えるものとして載せる。
    // scope は範囲の節。
    // statement は文の番号。
    // structure は構造体の宣言。
    private void AddStructInstances(SyntaxNode scope, int statement, StructDeclarationSyntax structure)
    {
        int index = 0;

        foreach (VariableDeclaratorSyntax variable in structure.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>())
        {
            Add(
                scope,
                variable.Name,
                new Entry(
                    statement,
                    index++,
                    new LocalDeclaration(
                        new ResolvedTypeName(structure.Name, variable.IsArray, null, variable.ArrayDimensions),
                        variable,
                        _conditions.GetCondition(structure))));
        }
    }

    private void AddDeclaration(SyntaxNode scope, int statement, VariableDeclarationSyntax declaration, HashSet<VariableDeclarationSyntax> tracked)
    {
        tracked.Add(declaration);

        int index = 0;

        foreach (VariableDeclaratorSyntax variable in declaration.Variables)
        {
            Add(
                scope,
                variable.Name,
                new Entry(
                    statement,
                    index++,
                    new LocalDeclaration(
                        new ResolvedTypeName(
                            declaration.Type.Name,
                            variable.IsArray,
                            ExpressionTypeBinder.GetTemplateArgument(declaration.Type),
                            variable.ArrayDimensions),
                        variable,
                        _conditions.GetCondition(declaration))));
        }
    }

    private void AddLoopNames(SyntaxNode scope, int statement, VariableDeclarationSyntax initializer)
    {
        if (!_loopNames.TryGetValue(scope, out Dictionary<string, List<int>>? byName))
        {
            byName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            _loopNames[scope] = byName;
        }

        foreach (VariableDeclaratorSyntax variable in initializer.Variables)
        {
            if (!byName.TryGetValue(variable.Name, out List<int>? starts))
            {
                starts = [];
                byName[variable.Name] = starts;
            }

            starts.Add(statement);
        }
    }

    private void Add(SyntaxNode scope, string name, Entry entry)
    {
        if (!_scopes.TryGetValue(scope, out Dictionary<string, List<Entry>>? byName))
        {
            byName = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
            _scopes[scope] = byName;
        }

        if (!byName.TryGetValue(name, out List<Entry>? entries))
        {
            entries = [];
            byName[name] = entries;
        }

        entries.Add(entry);
    }
}
