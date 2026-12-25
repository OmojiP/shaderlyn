using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Semantics.Programs;

/// <summary>関数の中の宣言 1 つ。</summary>
/// <param name="Type">宣言した型。</param>
/// <param name="Declarator">宣言子 (<see cref="VariableDeclaratorSyntax"/>) か、仮引数 (<see cref="ParameterSyntax"/>)。</param>
/// <param name="Condition">
/// 使っている位置からこの宣言が見える条件。
/// 宣言そのものの出現条件に、内側の同じ名前の宣言が存在しないことを掛け合わせたもの
/// (<see cref="LocalScopes.Lookup"/>)。範囲に載せる時点では宣言の出現条件だけを持つ。
/// </param>
internal readonly record struct LocalDeclaration(ResolvedTypeName Type, ShaderSyntaxNode Declarator, SymbolCondition Condition);

/// <summary>関数内の参照位置から、名前に対応する局所宣言を解決する。</summary>
/// <remarks>
/// マクロ展開でトークンのソース位置が重複するため、宣言と参照の前後関係は文と宣言子の順序で判定する。
/// 条件付き宣言が存在しない構成では、同じスコープの先行宣言や外側の宣言も候補に残す。
/// <c>switch</c> の本体は単一のスコープで、仮引数は関数全体から参照できる。
/// FXC では <c>for</c> の初期化変数が囲むブロックまで有効になる。DXC の HLSL 2021 はループ内に限る。
/// 波括弧が省略された制御文の中の宣言は GLSL では外から参照できない。範囲を特定できない場合は名前解決を見送る。
/// </remarks>
internal sealed class LocalScopes
{
    /// <summary>範囲の中の宣言 1 つ。</summary>
    /// <param name="Statement">範囲の中での文の順番。<c>for</c> 文そのものの範囲での初期化は -1、仮引数は <see cref="int.MinValue"/>。</param>
    /// <param name="Declarator">同じ文の中での宣言子の順番 (<c>float a, b;</c> の <c>b</c> は 1)。</param>
    /// <param name="Declaration">宣言。</param>
    private readonly record struct Entry(int Statement, int Declarator, LocalDeclaration Declaration);

    /// <summary>範囲を作るノードごとの、名前から宣言への対応。</summary>
    private readonly Dictionary<SyntaxNode, Dictionary<string, List<Entry>>> _scopes = [];

    /// <summary>範囲の中での、文の順番。</summary>
    private readonly Dictionary<SyntaxNode, int> _statementIndex = [];

    /// <summary>範囲の直下の文の中で、波括弧を挟まずに入れ子になった <c>for</c> 文の初期化で宣言された名前と、その文の順番。文の後で使うと fxc が内部エラーになるので、判断しない。</summary>
    private readonly Dictionary<SyntaxNode, Dictionary<string, List<int>>> _loopNames = [];

    /// <summary>範囲の規則に載らない場所で宣言された名前。</summary>
    private readonly HashSet<string> _untracked = new(StringComparer.Ordinal);

    /// <summary>引いた結果。同じ識別子を何度も引く。</summary>
    private readonly Dictionary<IdentifierExpressionSyntax, ImmutableArray<LocalDeclaration>?> _cache = [];

    private readonly ConditionMap _conditions;

    /// <summary><c>for</c> の初期化の変数を、囲む波括弧の範囲へ漏らすか。</summary>
    private readonly bool _loopVariablesLeak;

    /// <summary>宣言の初期値の中で、宣言している名前がもう見えるか。</summary>
    private readonly bool _ownNameInInitializer;

    /// <summary>波括弧を書かない制御文の本体が、それだけで範囲になるか (GLSL)。</summary>
    private readonly bool _unbracedBodyIsScope;

    /// <summary>関数の中の宣言を集める。</summary>
    /// <param name="function">対象の関数。</param>
    /// <param name="conditions">出現条件の索引。条件付きの宣言が外側を隠すかどうかを決めるのに使う。</param>
    /// <param name="loopVariablesLeak"><c>for</c> の初期化の変数を、ループの後でも見えるようにするか (FXC と DXC 2021 より前)。</param>
    /// <param name="ownNameInInitializer">
    /// 宣言の初期値の中で、宣言している名前がもう見えるか。HLSL (C と同じ) は見え、GLSL は初期値の後から見える
    /// (GLSL 4.60 の 4.2.2 節。<c>vec4 p = vec4(p, 1.0);</c> の右の <c>p</c> は外側の <c>p</c>)。
    /// </param>
    /// <param name="unbracedBodyIsScope">
    /// 波括弧を書かない制御文の本体が、それだけで範囲になるか。GLSL はなる (<c>if (c) int j = 1;</c> の <c>j</c> は後ろで見えない)。
    /// </param>
    /// <param name="conditionDeclarationsInThenOnly">
    /// <c>if</c> の条件に書いた宣言 (Slang の <c>if (let a = x)</c>) を、then の側だけに載せるか。載せなければ、範囲の規則に載らない宣言として扱う。
    /// </param>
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
                    if (body.Expression is ConditionDeclarationExpressionSyntax switchCondition)
                    {
                        AddDeclaration(body, -1, switchCondition.Declaration, tracked);
                    }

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

                case IfStatementSyntax { Condition: ConditionDeclarationExpressionSyntax condition } branch:
                    AddDeclaration(conditionDeclarationsInThenOnly ? branch.ThenStatement : branch, -1, condition.Declaration, tracked);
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

        VaryingNames = _scopes.Values
            .SelectMany(byName => byName)
            .GroupBy(pair => pair.Key, StringComparer.Ordinal)
            .Where(group => group.SelectMany(pair => pair.Value).Select(e => e.Declaration.Type).Distinct().Count() > 1)
            .Select(group => group.Key)
            .ToFrozenSet(StringComparer.Ordinal);
        HasVaryingTypes = VaryingNames.Count > 0;
    }

    /// <summary>関数の中で違う型で宣言している名前。</summary>
    /// <remarks>範囲が違えば別の変数なので、実際に型が割れるとは限らない。早抜けのための目安である (<see cref="HasVaryingTypes"/>)。</remarks>
    public FrozenSet<string> VaryingNames { get; }

    /// <summary>同じ名前に複数の型が宣言されており、構成別の型評価が必要になりうるかを示す。</summary>
    /// <remarks>別のスコープにある同名変数も数えるため、実際に同じ参照の型が変わるかは参照位置で解決する。</remarks>
    public bool HasVaryingTypes { get; }

    /// <summary>識別子から見える宣言を返す。</summary>
    /// <param name="identifier">使っている識別子。</param>
    /// <returns>見える宣言。関数の中に宣言が無ければ空 (関数の外を引けばよい)。範囲の規則に載らない宣言があって判断できない場合は <see langword="null"/>。</returns>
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

    /// <summary>範囲の中で、使っている位置がどこにあたるかを求める。</summary>
    /// <param name="scope">範囲を作るノード。</param>
    /// <param name="child">範囲の直下にある、使っている位置を含むノード。</param>
    /// <param name="identifier">使っている識別子。</param>
    /// <returns>文の順番と、同じ文の中での宣言子の順番。この位置より前の宣言が見える。同じ文なら、その宣言子までが見える。</returns>
    /// <remarks>同じ宣言子を含むのは、C と同じく宣言した名前がその初期化子の中で既に見えるためである(<c>float a = a;</c> の右の <c>a</c> は、いま宣言した <c>a</c>)。</remarks>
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

    /// <summary>識別子を含む宣言子が、その文の中で何番目かを求める。</summary>
    /// <param name="identifier">使っている識別子。</param>
    /// <param name="statement">識別子を含む文。</param>
    /// <returns>宣言子の順番。宣言子の中に無ければ <see cref="int.MaxValue"/>。</returns>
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

    /// <summary>その宣言が、使う位置で確実に存在するかを判定する。</summary>
    /// <param name="declared">宣言の出現条件。</param>
    /// <param name="use">使う位置の出現条件。</param>
    /// <returns>確実に存在するなら <see langword="true"/>。分からなければ <see langword="false"/>。</returns>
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
                AddTypeInstances(scope, i, structure, structure.Name, structure.Declarators);
            }
            else if (statements[i] is LocalDeclarationStatementSyntax { Declaration: EnumDeclarationSyntax enumeration })
            {
                AddTypeInstances(scope, i, enumeration, enumeration.Name, enumeration.Declarators);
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

    /// <summary>文の中で、波括弧のブロックと switch を挟まずに入れ子になった for を返す (文そのものは除く)。</summary>
    /// <param name="statement">文。</param>
    /// <returns>入れ子の for。順番は決まっていない。</returns>
    /// <remarks>
    /// ブロックと switch の中には入らない。その中の for は、その範囲の文として別に調べる。
    /// 子孫をすべて列挙してから除くと、深く入れ子になった文で、同じ子孫を外側の文の数だけ繰り返したどっていた。
    /// </remarks>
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

    /// <summary>関数の中で構造体か列挙型の宣言と同時に宣言した変数を、その文より後から見えるものとして載せる。</summary>
    /// <param name="scope">範囲の節。</param>
    /// <param name="statement">文の番号。</param>
    /// <param name="type">型の宣言。</param>
    /// <param name="name">型の名前。</param>
    /// <param name="declarators">型の宣言に続けて宣言した変数。</param>
    private void AddTypeInstances(SyntaxNode scope, int statement, DeclarationSyntax type, string name, ImmutableArray<ShaderNodeOrTokenEntry> declarators)
    {
        int index = 0;

        foreach (VariableDeclaratorSyntax variable in declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>())
        {
            Add(
                scope,
                variable.Name,
                new Entry(
                    statement,
                    index++,
                    new LocalDeclaration(
                        new ResolvedTypeName(name, variable.IsArray, null, variable.ArrayDimensions),
                        variable,
                        _conditions.GetCondition(type))));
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
