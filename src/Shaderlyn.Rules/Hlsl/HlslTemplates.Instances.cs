using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Conditional;

namespace Shaderlyn.Rules;

internal sealed partial class HlslTemplates
{
    /// <summary>検査するテンプレートの実体の数の上限。</summary>
    private const int MaxInstances = 4096;

    /// <summary>誤りの種類。</summary>
    internal enum FindingKind
    {
        /// <summary>型の引数によって、存在しない成分になる参照。</summary>
        Component,

        /// <summary>テンプレートの引数の数か種類。</summary>
        Argument,

        /// <summary>どの関数にも当てはまらない呼び出し。</summary>
        Call,

        /// <summary>テクスチャとバッファの要素の型。</summary>
        ResourceElement,

        /// <summary><c>vector</c> と <c>matrix</c> の要素の型。</summary>
        VectorElement,

        /// <summary>型に付けられない修飾子。</summary>
        Modifier,

        /// <summary>配列の大きさ。</summary>
        ArraySize,

        /// <summary>前方宣言だけで、中身の宣言が存在しない型。</summary>
        Incomplete,

        /// <summary>演算子を使用できない型の値。</summary>
        Operand,

        /// <summary>行と列が 2 つ以上の行列に使用する演算子。SPIR-V を出力する場合だけ、一部の演算子が誤りになる。</summary>
        MatrixOperand,

        /// <summary>ディスクリプターヒープの使用。SPIR-V を出力する場合だけ誤りになる。</summary>
        Heap,

        /// <summary>構造体に定義していない演算子。</summary>
        StructOperand,

        /// <summary>構造体に存在しないメンバー。</summary>
        Member,

        /// <summary><c>Load&lt;T&gt;</c> の型引数。</summary>
        LoadType,

        /// <summary>成り立たない <c>_Static_assert</c>。</summary>
        StaticAssert,

        /// <summary>初期化リストの、成分の数。</summary>
        InitializerCount,

        /// <summary>代入と初期化の、変換できない値。</summary>
        Conversion,

        /// <summary>戻り値の型に変換できない <c>return</c> の値。</summary>
        Return,
    }

    /// <summary>テンプレートの引数を当てはめて見つけた誤り。</summary>
    /// <param name="Kind">種類。</param>
    /// <param name="Node">誤りのあるノード。</param>
    /// <param name="At">報告する位置。</param>
    /// <param name="Message">誤りの説明。</param>
    /// <param name="Use">使用した型か関数の説明。テンプレートの外では空。</param>
    /// <param name="Function">戻り値を検査した関数の名前。</param>
    /// <param name="Expected">変換先の型。</param>
    internal sealed record Finding(FindingKind Kind, ShaderSyntaxNode Node, ShaderSyntaxToken At, string Message, string Use, string Function = "", string Expected = "")
    {
        /// <summary>誤りのあるテンプレートを使用する構成。</summary>
        public SymbolCondition When { get; init; } = SymbolCondition.Always;
    }

    /// <summary>テンプレートの実体を使用する位置と、その位置を含む実体。</summary>
    private sealed class Origin
    {
        private readonly List<(ShaderSyntaxNode Site, Origin Outer)> _sites = [];
        private SymbolCondition? _condition;

        /// <summary>使用する位置を加える。</summary>
        public void Add(ShaderSyntaxNode site, Origin outer)
        {
            if (outer != this && !_sites.Contains((site, outer)))
            {
                _sites.Add((site, outer));
            }
        }

        /// <summary>条件に当てはまる、最も内側の使用する位置を返す。</summary>
        public ShaderSyntaxNode? FirstSite(Func<ShaderSyntaxNode, bool> matches)
        {
            HashSet<Origin> visited = [this];
            Queue<Origin> pending = new([this]);

            while (pending.TryDequeue(out Origin? origin))
            {
                foreach ((ShaderSyntaxNode site, Origin outer) in origin._sites)
                {
                    if (matches(site))
                    {
                        return site;
                    }

                    if (visited.Add(outer))
                    {
                        pending.Enqueue(outer);
                    }
                }
            }

            return null;
        }

        /// <summary>テンプレートの外の、使用する位置を返す。</summary>
        public IEnumerable<ShaderSyntaxNode> OutermostSites()
        {
            HashSet<Origin> visited = [this];
            Queue<Origin> pending = new([this]);

            while (pending.TryDequeue(out Origin? origin))
            {
                foreach ((ShaderSyntaxNode site, Origin outer) in origin._sites)
                {
                    if (outer._sites.Count == 0)
                    {
                        yield return site;
                    }
                    else if (visited.Add(outer))
                    {
                        pending.Enqueue(outer);
                    }
                }
            }
        }

        /// <summary>実体を使用する構成を求める。</summary>
        public SymbolCondition ConditionOf(ConditionMap conditions)
        {
            if (_condition is { } known)
            {
                return known;
            }

            if (_sites.Count == 0)
            {
                return SymbolCondition.Always;
            }

            // 循環する使用は、外から使用する位置の構成だけで決まる。
            _condition = SymbolCondition.Never;
            SymbolCondition result = SymbolCondition.Never;

            foreach ((ShaderSyntaxNode site, Origin outer) in _sites)
            {
                result = result.Or(outer.ConditionOf(conditions).And(conditions.GetCondition(site)));

                if (result.IsAlways)
                {
                    break;
                }
            }

            _condition = result;
            return result;
        }
    }

    /// <summary>テンプレートの引数を当てはめたコード。</summary>
    /// <param name="Region">構造体か関数の宣言。テンプレートの外のコード全体では、木の根。</param>
    /// <param name="Bindings">中の名前に対応する引数。</param>
    /// <param name="Use">メッセージに書く、使用した型か関数。テンプレートの外では <see langword="null"/>。</param>
    /// <param name="Origin">使用する位置。</param>
    private readonly record struct Instance(ShaderSyntaxNode Region, HlslTemplateBindings Bindings, string? Use, Origin Origin);

    private ImmutableArray<Finding>? _findings;

    /// <summary>テンプレートを使用するコードと、使用した引数を当てはめたテンプレートの中の誤り。</summary>
    /// <remarks>構造体のメソッドの本体は、呼び出したものだけを検査する。DXC も、使用しないメソッドの本体には引数を当てはめない。</remarks>
    public ImmutableArray<Finding> Findings
    {
        get
        {
            lock (_values)
            {
                return _findings ??= Inspect();
            }
        }
    }

    private ImmutableArray<Finding> Inspect()
    {
        List<Finding> findings = [];
        Dictionary<(ShaderSyntaxToken, FindingKind), HashSet<Origin>> reported = [];
        List<(FindingKind Kind, ShaderSyntaxNode Site, ShaderSyntaxToken At, string Message, Instance Instance)> validated = [];
        Dictionary<(SyntaxNode, string), Origin> visited = [];
        HashSet<string> elements = new(StringComparer.Ordinal);
        Queue<Instance> pending = new();
        HashSet<string> names = NamesUsingTemplates();
        pending.Enqueue(new Instance(_program.Tree.Root, HlslTemplateBindings.Empty, null, new Origin()));

        while (pending.TryDequeue(out Instance instance) && visited.Count < MaxInstances)
        {
            foreach (ShaderSyntaxNode node in NodesOf(instance.Region))
            {
                Visit(node, instance);
            }
        }

        // 使用する位置がすべて集まってから、到達する実体だけを報告する。
        FrozenSet<FunctionDeclarationSyntax>? reachable = validated.Count > 0 ? _compilation.GetReachableFunctions(_program) : null;

        foreach ((FindingKind kind, ShaderSyntaxNode site, ShaderSyntaxToken at, string message, Instance instance) in validated)
        {
            if (reachable is null || instance.Origin.OutermostSites().DefaultIfEmpty(site).Any(IsReached))
            {
                Report(kind, site, at, message, instance);
            }
        }

        return [.. findings.Select(f => f with { When = reported[(f.At, f.Kind)].Aggregate(SymbolCondition.Never, (when, origin) => when.Or(origin.ConditionOf(_conditions))) })];

        bool IsReached(ShaderSyntaxNode node) => node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is not { } function || reachable.Contains(function);

        void Report(FindingKind kind, ShaderSyntaxNode node, ShaderSyntaxToken at, string message, Instance instance, string function = "", string expected = "")
        {
            if (reported.TryGetValue((at, kind), out HashSet<Origin>? origins))
            {
                origins.Add(instance.Origin);
            }
            else
            {
                reported.Add((at, kind), [instance.Origin]);
                findings.Add(new Finding(kind, node, at, message, instance.Use is null ? string.Empty : $"{instance.Use} を使用しています。", function, expected));
            }
        }

        void Visit(ShaderSyntaxNode node, Instance instance)
        {
            bool inTemplate = instance.Use is not null;
            HlslTemplateBindings bindings = instance.Bindings;

            switch (node)
            {
                case TypeSyntax type when inTemplate || names.Contains(type.NameToken.Text) || (!type.TemplateArguments.IsDefaultOrEmpty && type.TemplateArguments.Any(t => names.Contains(t.Text))):
                    CheckType(TokensOf(type), type, instance);
                    break;

                case VariableDeclaratorSyntax { ArrayRankTokens.IsEmpty: false } array when inTemplate:
                    ReportElements(array.ArrayRankTokens, array, instance, r => r.ReadWholeDimensions());
                    break;

                case GenericNameExpressionSyntax generic when inTemplate || names.Contains(generic.Name):
                    CheckType(TokensOf(generic), generic, instance);
                    break;

                case TypedefDeclarationSyntax or IncompleteDeclarationSyntax when AliasTokens(node) is { } aliased && (inTemplate || aliased.Any(t => names.Contains(t.Text))):
                    CheckType(aliased, node, instance, instantiates: false);
                    break;

                case IncompleteDeclarationSyntax { Tokens: [{ Text: "_Static_assert" or "static_assert" } keyword, { Kind: ShaderSyntaxKind.OpenParenToken }, ..] tokens }
                    when StaticAssertAnalyzer.Split(tokens) is { } parts && (inTemplate || parts.Condition.Any(t => names.Contains(t.Text))):
                    if (Evaluate(parts.Condition, node, bindings) is { Number: 0 } && (!inTemplate || Evaluate(parts.Condition, node, HlslTemplateBindings.Empty) is null))
                    {
                        Report(FindingKind.StaticAssert, node, keyword, $"{keyword.Text} の条件が成り立ちません", instance);
                    }

                    break;

                case InvocationExpressionSyntax { HasTypeArguments: true, Target: MemberAccessExpressionSyntax { Name: "Load" or "Store" } method } load
                    when TypeOf(method.Target, bindings) is { Name: "ByteAddressBuffer" or "RWByteAddressBuffer" or "RasterizerOrderedByteAddressBuffer" }:
                    CheckLoad(load, method.NameToken, instance);
                    break;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } function } operation when function.Name.StartsWith(MatrixFunctionPrefix, StringComparison.Ordinal):
                    if (DescribeMatrixOperation(operation, function.Name, bindings) is { } mistake)
                    {
                        // 誤りの原因は、ヘッダの関数を呼び出した側にある。
                        ShaderSyntaxNode site = IsInMainFile(operation) ? operation : instance.Origin.FirstSite(IsInMainFile) ?? operation;
                        ShaderSyntaxToken at = site == operation ? function.NameToken : site is InvocationExpressionSyntax outer && NameOf(outer.Target) is { } called ? called : site.DescendantTokens().First();
                        validated.Add((mistake.Kind, site, at, mistake.Message, instance));
                    }

                    break;

                case InvocationExpressionSyntax call when NameOf(call.Target) is { } name && (inTemplate || names.Contains(name.Text) || call.ArgumentExpressions.Any(MayUseTemplate)):
                    CheckCall(call, name, instance);
                    break;

                case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member when inTemplate:
                    if (TypeOf(member.Target, bindings) is { Declaration: not null } target && TypeOf(member.Target, HlslTemplateBindings.Empty) is null
                        && InstanceOf(target) is { } structure && MemberOf(structure.Structure, structure.Bindings, member.Name, 0).IsMissing)
                    {
                        Report(FindingKind.Member, node, member.NameToken, member.Name, instance, expected: target.ToString());
                    }
                    else if (TypeOf(member.Target, bindings) is { } value && ShapeOf(value) is { } shape && TypeOf(member.Target, HlslTemplateBindings.Empty) is not { IsKnown: true }
                        && DescribeMissingComponent(value, shape, member.Name) is { } reason)
                    {
                        Report(FindingKind.Component, node, member.NameToken, reason, instance, member.Name, value.ToString());
                    }

                    break;

                case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } qualified
                    when new Reader(this, TokensOf(qualified.Target), qualified, bindings, 0).ReadWholeType() is { Declaration: TemplateDeclarationSyntax } owner
                        && InstanceOf(owner) is { } selected && MemberOf(selected.Structure, selected.Bindings, qualified.Name, 0).IsMissing:
                    Report(FindingKind.Member, node, qualified.NameToken, qualified.Name, instance, expected: owner.ToString());
                    break;

                case CastExpressionSyntax cast when inTemplate && Resolve(cast.Type, bindings) is { Declaration: null } wanted && ResourceElementTypeAnalyzer.IsContainedObject(wanted.Name):
                    CheckConversion(cast.Operand, b => Resolve(cast.Type, b), instance);
                    break;

                case IdentifierExpressionSyntax { Name: "ResourceDescriptorHeap" or "SamplerDescriptorHeap" } heap when inTemplate:
                    Report(FindingKind.Heap, node, heap.Identifier, heap.Name, instance);
                    break;

                case BinaryExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.CommaToken } binary when inTemplate:
                    CheckOperand(binary, binary.OperatorToken, instance, binary.Left, binary.Right);
                    break;

                case AssignmentExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.EqualsToken } compound when inTemplate:
                    CheckOperand(compound, compound.OperatorToken, instance, compound.Left, compound.Right);
                    break;

                case PrefixUnaryExpressionSyntax unary when inTemplate:
                    CheckOperand(unary, unary.OperatorToken, instance, unary.Operand);
                    break;

                case PostfixUnaryExpressionSyntax postfix when inTemplate:
                    CheckOperand(postfix, postfix.OperatorToken, instance, postfix.Operand);
                    break;

                case VariableDeclarationSyntax declaration:
                    CheckModifier(declaration, instance);

                    foreach (VariableDeclaratorSyntax variable in declaration.Variables)
                    {
                        if (inTemplate && variable.Initializer is InitializerListExpressionSyntax list)
                        {
                            CheckInitializerList(variable, list, instance);
                        }

                        if (variable.Initializer is { } initializer and not InitializerListExpressionSyntax && declaration.Type.NameToken.Text is not ("auto" or "var")
                            && (inTemplate || names.Contains(declaration.Type.NameToken.Text) || MayUseTemplate(initializer)))
                        {
                            CheckConversion(initializer, b => DeclaredType(variable, b, 0), instance);
                        }
                    }

                    break;

                case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assignment when inTemplate || MayUseTemplate(assignment.Left) || MayUseTemplate(assignment.Right):
                    CheckConversion(assignment.Right, b => TypeOf(assignment.Left, b), instance);
                    break;

                case ReturnStatementSyntax { Expression: { } value } statement when statement.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function && (inTemplate || names.Contains(function.ReturnType.NameToken.Text) || MayUseTemplate(value)):
                    if (TypeOf(value, bindings) is { } returned && Resolve(function.ReturnType, bindings) is { } expected && IsConvertible(returned, expected) == false
                        && ConcernsTemplate(returned, expected, instance, () => TypeOf(value, HlslTemplateBindings.Empty) is { IsKnown: true } && Resolve(function.ReturnType, HlslTemplateBindings.Empty) is { IsKnown: true }))
                    {
                        Report(FindingKind.Return, node, value.DescendantTokens().First(), $"{returned} の値を返しています", instance, function.Name, expected.ToString());
                    }

                    break;
            }
        }

        // DXC は、型の引数がスカラーになる場合に、.x も含めて成分の参照を受け付けない。
        string? DescribeMissingComponent(HlslTemplateType type, (int Rows, int Columns) shape, string name)
            => type.Name == "vector" ? MemberAccessAnalyzer.DescribeComponentError(_compilation.TypeSystem, $"float{shape.Columns}", name)
                : type.Name == "matrix" ? MemberAccessAnalyzer.DescribeComponentError(_compilation.TypeSystem, $"float{shape.Rows}x{shape.Columns}", name)
                : type.Name.StartsWith("literal", StringComparison.Ordinal) ? null
                : "テンプレートの引数がスカラーの場合は、成分を参照できません。";

        // テンプレートの引数によって決まる、初期化リストの成分の数。
        void CheckInitializerList(VariableDeclaratorSyntax variable, InitializerListExpressionSyntax list, Instance instance)
        {
            ExpressionSyntax[] elements = [.. Flatten(list)];

            if (DeclaredType(variable, instance.Bindings, 0) is { } type && CountOf(type) is { } expected && Expand(elements, instance.Bindings, 0) is { } expanded
                && expanded.Aggregate((int?)0, (sum, e) => sum + (e.Type is { } element ? CountOf(element) : null)) is { } actual && actual != expected
                && !(DeclaredType(variable, HlslTemplateBindings.Empty, 0) is { IsKnown: true } && elements.All(e => TypeOf(e, HlslTemplateBindings.Empty) is { IsKnown: true })))
            {
                Report(FindingKind.InitializerCount, variable, variable.NameToken, $"{actual},{expected}", instance, expected: $"{type} の '{variable.Name}'");
            }
        }

        static IEnumerable<ExpressionSyntax> Flatten(InitializerListExpressionSyntax list)
            => list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>().SelectMany(e => e is InitializerListExpressionSyntax inner ? Flatten(inner) : [e]);

        // 数値の型と、数値のフィールドだけを持つ構造体の成分の数。
        int? CountOf(HlslTemplateType type, int level = 0)
        {
            if (type.Declaration is null)
            {
                return Components(type);
            }

            if (level > 8 || type.Dimensions.Any(d => d is null) || InstanceOf(type with { Dimensions = [] }) is not { Structure: { BaseType: null } structure } owner
                || structure.Members.OfType<StructDeclarationSyntax>().Any() || structure.Fields.Any(f => !_conditions.GetCondition(f).Equals(_conditions.GetCondition(structure))))
            {
                return null;
            }

            int? each = structure.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables)
                .Aggregate((int?)0, (sum, v) => sum + (!v.IsBitfield && DeclaredType(v, owner.Bindings, 0) is { } field ? CountOf(field, level + 1) : null));
            return type.Dimensions.Aggregate(each, (total, d) => total * d);
        }

        bool IsInMainFile(ShaderSyntaxNode node) => node.FirstToken is { } token && ReferenceEquals(token.Source, _program.Tree.Text);

        // テンプレートの引数によって、演算子を使用できない型になった値。
        void CheckOperand(ShaderSyntaxNode node, ShaderSyntaxToken symbol, Instance instance, params ReadOnlySpan<ExpressionSyntax> operands)
        {
            foreach (ExpressionSyntax operand in operands)
            {
                if (TypeOf(operand, instance.Bindings) is { IsArray: false } type
                    && (type.Name == "__builtin_LinAlgMatrix" ? symbol.Text is not ("==" or "!=") : type.Declaration is null && ResourceElementTypeAnalyzer.IsContainedObject(type.Name))
                    && TypeOf(operand, HlslTemplateBindings.Empty) is not { IsKnown: true })
                {
                    Report(FindingKind.Operand, node, symbol, $"{type} の値に演算子 '{symbol.Text}' は使用できません", instance);
                    return;
                }
            }

            foreach (ExpressionSyntax operand in operands)
            {
                if (TypeOf(operand, instance.Bindings) is { IsArray: false } type && ShapeOf(type) is { Rows: > 1, Columns: > 1 } && TypeOf(operand, HlslTemplateBindings.Empty) is not { IsKnown: true })
                {
                    Report(FindingKind.MatrixOperand, node, symbol, $"{type} の値に演算子 '{symbol.Text}' は使用できません", instance);
                    return;
                }
            }

            // 構造体の値は、演算子を定義した構造体を左辺にする場合だけ使用できる。
            if (TypeOf(operands[0], instance.Bindings) is { IsArray: false, Declaration: StructDeclarationSyntax or TemplateDeclarationSyntax } left && TypeOf(operands[0], HlslTemplateBindings.Empty) is not { IsKnown: true }
                && InstanceOf(left) is { Structure: { BaseType: null } structure }
                && !structure.DescendantTokens().Any(t => t.Text == "operator"))
            {
                Report(FindingKind.StructOperand, node, symbol, $"構造体 {left} の値に演算子 '{symbol.Text}' は使用できません", instance);
            }
        }

        // テンプレートの引数によらない型どうしの変換は、ほかのルールが検査する。
        static bool ConcernsTemplate(HlslTemplateType source, HlslTemplateType target, Instance instance, Func<bool> isIndependent)
            => source.Declaration is TemplateDeclarationSyntax || target.Declaration is TemplateDeclarationSyntax || target.Name == "__builtin_LinAlgMatrix"
               || (instance.Use is not null && !isIndependent());

        // テンプレートに関わる値を使用する可能性があるか。変数の型を調べる手間を省く。
        bool MayUseTemplate(ExpressionSyntax expression) => expression.DescendantNodesAndSelf().Any(n => n switch
        {
            IdentifierExpressionSyntax identifier => names.Contains(identifier.Name) || (Lookup(identifier.Name, identifier, HlslTemplateBindings.Empty) is { Nodes: [{ } declaration] } && (declaration switch
            {
                ParameterSyntax parameter => parameter.Type,
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variables } => variables.Type,
                _ => null,
            }) is { } type && names.Contains(type.NameToken.Text)),
            GenericNameExpressionSyntax => true,
            CastExpressionSyntax cast => names.Contains(cast.Type.NameToken.Text),
            _ => false,
        });

        void CheckType(ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxNode node, Instance instance, bool instantiates = true)
        {
            Reader reader = new(this, tokens, node, instance.Bindings, 0);
            HlslTemplateType? type = reader.ReadWholeType();

            foreach (Problem problem in reader.Problems)
            {
                Report(FindingKind.Argument, node, problem.At, problem.Message, instance);
            }

            ReportElements(tokens, node, instance, r => r.ReadWholeType() is { IsKnown: true });

            if (instantiates && type is { IsKnown: true })
            {
                Enqueue(type with { Dimensions = [] }, node, instance);
                CheckDefinition(type, tokens[0], node, instance);
            }
        }

        // 要素の型と大きさのうち、テンプレートの引数によって決まるものを報告する。それ以外は、ほかのルールが検査する。
        void ReportElements(ImmutableArray<ShaderSyntaxToken> tokens, ShaderSyntaxNode node, Instance instance, Func<Reader, object?> read)
        {
            Reader reader = new(this, tokens, node, instance.Bindings, 0);
            _ = read(reader);

            if (reader.Elements.Count == 0)
            {
                return;
            }

            Reader independent = new(this, tokens, node, HlslTemplateBindings.Empty, 0);
            _ = read(independent);

            // 同じ型の誤りは、その型を渡した先のテンプレートの中では繰り返さない。
            foreach (ElementProblem problem in reader.Elements.Where(e => (elements.Add(e.Message) || instance.Use is null || e.Kind != FindingKind.ResourceElement)
                && (e.IsTemplate || (instance.Use is not null && !independent.Elements.Any(i => i.At == e.At) && !(e.Kind == FindingKind.ResourceElement && ResourceElementTypeAnalyzer.IsContainedObject(e.At.Text))))))
            {
                Report(problem.Kind, node, problem.At, problem.Message, instance);
            }
        }

        // 中身の必要な位置に書いた型が、前方宣言だけの場合。
        void CheckDefinition(HlslTemplateType type, ShaderSyntaxToken at, ShaderSyntaxNode node, Instance instance)
        {
            if (!HlslDeclaredTypes.RequiresCompleteType(node))
            {
                return;
            }

            if (type is { Declaration: null, Arguments: [{ Type: { } element }, ..] } && node is TypeSyntax { TemplateArguments: [{ } argument, ..] } && (ResourceElementTypeAnalyzer.IsContainedObject(type.Name) || ResourceElementTypeAnalyzer.IsNodeRecord(type.Name)))
            {
                if (IsUndefined(element))
                {
                    Report(FindingKind.Incomplete, node, argument, element.ToString(), instance, expected: "前方宣言だけで、構造体の中身がどこにも");
                }
                else if (IsDefinedAfter(element, argument, node, instance))
                {
                    Report(FindingKind.Incomplete, node, argument, element.ToString(), instance, expected: "前方宣言だけで、構造体の中身がこの位置より前に");
                }

                return;
            }

            // テンプレートの外の、定義が 1 つも存在しない型は、宣言されていない型として報告される。
            if (IsUndefined(type) && (instance.Use is not null || SiblingsOf(type.Declaration!, NameOf((DeclarationSyntax)(type.Declaration as TemplateDeclarationSyntax)?.Declaration! ?? (DeclarationSyntax)type.Declaration!)!).Any(s => !IsForward(s))))
            {
                Report(FindingKind.Incomplete, node, at, type.ToString(), instance, expected: "前方宣言だけで、この引数に当てはまる構造体の中身がどこにも");
            }
            else if (IsDefinedAfter(type, at, node, instance))
            {
                Report(FindingKind.Incomplete, node, at, type.ToString(), instance, expected: "前方宣言だけで、構造体の中身がこの位置より前に");
            }
        }

        // 前方宣言したテンプレートの中身を、使用する位置より後ろで宣言しているか。
        bool IsDefinedAfter(HlslTemplateType type, ShaderSyntaxToken at, ShaderSyntaxNode node, Instance instance)
            => instance.Use is null && type.Declaration is TemplateDeclarationSyntax { Declaration: StructDeclarationSyntax { NameToken: { IsFromMacroExpansion: false } defined } } && !at.IsFromMacroExpansion
               && ReferenceEquals(defined.Source, at.Source) && defined.Span.Start > at.Span.Start && !node.Ancestors().Contains(type.Declaration)
               && SiblingsOf(type.Declaration, defined.Text).Any(IsForward);

        void CheckLoad(InvocationExpressionSyntax call, ShaderSyntaxToken name, Instance instance)
        {
            if (new Reader(this, call.TypeArgumentTokens, call, instance.Bindings, 0).ReadWholeType() is not { } type
                || (type.Declaration is not (TemplateDeclarationSyntax or IncompleteDeclarationSyntax) && (instance.Use is null || new Reader(this, call.TypeArgumentTokens, call, HlslTemplateBindings.Empty, 0).ReadWholeType() is { IsKnown: true })))
            {
                return;
            }

            if (IsUndefined(type))
            {
                Report(FindingKind.Incomplete, call, call.TypeArgumentTokens[0], type.ToString(), instance, expected: "前方宣言だけで、構造体の中身がどこにも");
            }
            else if (FindObject(type) is { } resource)
            {
                Report(FindingKind.LoadType, call, name, $"{name.Text} の型引数に {type} は使用できません。{(resource.Key == type.Key ? string.Empty : $"リソース ({resource}) を含んでいます。")}数値の型か、リソースを含まない構造体を指定してください", instance);
            }
        }

        void Enqueue(HlslTemplateType type, ShaderSyntaxNode site, Instance outer)
        {
            if ((type.Declaration is TemplateDeclarationSyntax || type.Outer.Values.Count > 0) && InstanceOf(type) is { } instance)
            {
                Use((instance.Structure, type.Key), instance.Structure, instance.Bindings, type.ToString(), site, outer);
            }
        }

        // 初めて使用する実体だけを検査の対象に加える。2 回目からは、使用する位置だけを記録する。
        void Use((SyntaxNode, string) key, ShaderSyntaxNode region, HlslTemplateBindings bindings, string use, ShaderSyntaxNode site, Instance outer)
        {
            if (!visited.TryGetValue(key, out Origin? origin))
            {
                visited.Add(key, origin = new Origin());
                pending.Enqueue(new Instance(region, bindings, use, origin));
            }

            origin.Add(site, outer.Origin);
        }

        void CheckCall(InvocationExpressionSyntax call, ShaderSyntaxToken name, Instance instance)
        {
            if (call.HasTypeArguments)
            {
                Reader reader = new(this, call.TypeArgumentTokens, call, instance.Bindings, 0);
                _ = reader.ReadList();

                foreach (Problem problem in reader.Problems)
                {
                    Report(FindingKind.Argument, call, problem.At, problem.Message, instance);
                }

                if (reader.Problems.Count > 0)
                {
                    return;
                }
            }

            CallResult result = ResolveCall(call, instance.Bindings);

            if (result.IsAmbiguous)
            {
                Report(FindingKind.Call, call, call.DescendantTokens().First(), $"'{name.Text}' の呼び出しは、可変個の仮引数を持つ関数と別の関数のどちらにも当てはまり、1 つに決まりません", instance);
                return;
            }

            if (result.Rejection is { } rejection)
            {
                // グローバル関数の引数の数は、CallSignatureAnalyzer が検査する。
                if (result.IsCountMismatch && call.Target is IdentifierExpressionSyntax && _binder.TryGetTemplateFunctions(name.Text, out _))
                {
                    return;
                }

                // テンプレートでないメソッドの引数の数も、CallSignatureAnalyzer が検査する。
                if (result.IsCountMismatch && call.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access
                    && _binder.GetEvaluatorFor(call).EvaluateReceiver(access.Target) is { } receiver
                    && _binder.TryGetStructFunctions(receiver, access.Name, out ImmutableArray<FunctionDeclarationSyntax> methods) && !methods.Any(m => m.Parent is TemplateDeclarationSyntax))
                {
                    return;
                }

                // テンプレートに関わらない関数の、引数によらない呼び出しは、ほかのルールが検査する。
                if (!result.UsesTemplate && !call.ArgumentExpressions.Any(a => TypeOf(a, instance.Bindings) is { Declaration: TemplateDeclarationSyntax })
                    && (instance.Use is null || ResolveCall(call, HlslTemplateBindings.Empty).Rejection is not null))
                {
                    return;
                }

                ShaderSyntaxToken first = call.DescendantTokens().First();
                Report(FindingKind.Call, call, first, $"'{name.Text}' の呼び出しに当てはまる関数がありません。{rejection}", instance);
                return;
            }

            if (result.Function is { Function: { Body: not null } function, Bindings: var bindings, IsSpecialized: false }
                && (function.Parent is TemplateDeclarationSyntax || bindings.This is { Declaration: TemplateDeclarationSyntax } || bindings.Values.Count > 0))
            {
                string use = function.Parent is TemplateDeclarationSyntax template
                    ? $"{function.Name}<{string.Join(", ", template.ParameterNames.Select(n => bindings.Values.TryGetValue(n, out HlslTemplateArgument argument) ? argument.ToString() : n))}>"
                    : $"{bindings.This}::{function.Name}";
                Use((function, bindings.Key), function, bindings, use, call, instance);
            }
        }

        void CheckModifier(VariableDeclarationSyntax declaration, Instance instance)
        {
            // フィールドの globallycoherent は、テンプレートの引数を当てはめた後では検査されない。
            if (instance.Use is not null && declaration.Parent is not StructDeclarationSyntax
                && declaration.ModifierTokens.Concat(declaration.Type.ModifierTokens).FirstOrDefault(m => m.Text is "globallycoherent" or "reordercoherent") is { } modifier
                && Resolve(declaration.Type, instance.Bindings) is { } type && (ShapeOf(type) is not null || ModifierPlacementAnalyzer.IsReadOnlyResource(type.Name)))
            {
                Report(FindingKind.Modifier, declaration, modifier, $"{modifier.Text} は {type} に付けられません。書き込みのできるバッファとテクスチャに付けてください", instance);
            }
        }

        void CheckConversion(ExpressionSyntax value, Func<HlslTemplateBindings, HlslTemplateType?> declared, Instance instance)
        {
            if (declared(instance.Bindings) is { } target && TypeOf(value, instance.Bindings) is { } source && IsConvertible(source, target) == false
                && ConcernsTemplate(source, target, instance, () => TypeOf(value, HlslTemplateBindings.Empty) is { IsKnown: true } && declared(HlslTemplateBindings.Empty) is { IsKnown: true }))
            {
                Report(FindingKind.Conversion, value, value.DescendantTokens().First(), source.ToString(), instance, expected: target.ToString());
            }
        }
    }

    /// <summary>テンプレートの名前と、その型の別名。</summary>
    private HashSet<string> NamesUsingTemplates()
    {
        HashSet<string> names = new(StringComparer.Ordinal) { "__builtin_LinAlgMatrix" };

        foreach (SyntaxNode node in _program.Tree.Root.DescendantNodesAndSelf())
        {
            switch (node)
            {
                case TemplateDeclarationSyntax template when NameOf(template.Declaration) is { } name:
                    names.Add(name);

                    // テンプレートの構造体のメソッドは、テンプレートでなくても引数に依存する。
                    if (template.Declaration is StructDeclarationSyntax structure)
                    {
                        names.UnionWith(structure.Members.OfType<FunctionDeclarationSyntax>().Select(f => f.Name));
                    }

                    break;

                case TypedefDeclarationSyntax or IncompleteDeclarationSyntax when AliasTokens(node) is { } aliased && NameOf((DeclarationSyntax)node) is { } alias && aliased.Any(t => names.Contains(t.Text)):
                    names.Add(alias);
                    break;
            }
        }

        return names;
    }

    /// <summary>引数を当てはめるノード。中の別のテンプレートと、構造体のメソッドの本体は含まない。</summary>
    private static IEnumerable<ShaderSyntaxNode> NodesOf(ShaderSyntaxNode region)
    {
        Stack<ShaderSyntaxNode> stack = new([region]);

        while (stack.TryPop(out ShaderSyntaxNode? node))
        {
            if (!ReferenceEquals(node, region))
            {
                yield return node;
            }

            foreach (ShaderNodeOrToken child in node.ChildNodesAndTokens().Reverse())
            {
                if (child.Node is { } inner and not TemplateDeclarationSyntax
                    && !(region is StructDeclarationSyntax && inner is BlockStatementSyntax && node is FunctionDeclarationSyntax)
                    && !(region is StructDeclarationSyntax && inner is StructDeclarationSyntax))
                {
                    stack.Push(inner);
                }
            }
        }
    }
}
