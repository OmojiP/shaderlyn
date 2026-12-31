using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>
/// Slang の、配列・<c>Optional</c>・ポインターなどの変換 (SG0510)、型変換の形 (HL0503)、初期値が存在しない <c>var</c> と <c>let</c> (SG0414)、
/// 型の作成に渡す引数の数 (SG0511) と型、構造体・配列・行列の初期化子の要素の型 (SG0510)、添字と呼び出しの対象とジェネリックの型の値の演算 (SG0301) を検査する。
/// </summary>
/// <remarks>規則は、slangc 2026.19 の結果に基づく。値か変換先の種類を特定できない場合は報告しない。</remarks>
internal sealed partial class SlangConversionAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>値の種類。</summary>
    private enum Kind
    {
        Numeric,
        Enumeration,
        Structure,
        Array,
        Optional,
        Pointer,
        Text,

        /// <summary><c>Tuple</c>。名前は、要素の型を並べたもの。特定できない要素は <c>?</c>。</summary>
        Tuple,

        /// <summary>ジェネリックの仮引数の型。</summary>
        Generic,

        /// <summary>型引数を書いたジェネリックのインターフェイス (<c>IProcessor&lt;float&gt;</c>)。</summary>
        Interface,

        /// <summary><c>none</c>。</summary>
        None,

        /// <summary><c>nullptr</c>。</summary>
        Null,

        /// <summary>リソースの配列の要素と、型を推論する変数に代入するリソース。</summary>
        Opaque,

        /// <summary>数値と暗黙に変換されない、小さい浮動小数点数の型 (<c>BFloat16</c> など)。</summary>
        Packed,
    }

    /// <summary>値の型。</summary>
    /// <param name="Kind">種類。</param>
    /// <param name="Name">型の名前。配列は要素の型、<c>Optional</c> は中の型。</param>
    /// <param name="Dimensions">配列の次元の数。</param>
    /// <param name="Length">1 次元の配列の長さ。</param>
    private readonly record struct Value(Kind Kind, string Name, int Dimensions = 0, int? Length = null)
    {
        /// <summary>配列の次元ごとの長さ (<c>2,3</c>)。特定できない長さは <c>?</c>。</summary>
        public string? Lengths { get; init; }

        /// <summary>ジェネリックの構造体の、仮引数の名前と型引数。</summary>
        public ImmutableDictionary<string, string>? Arguments { get; init; }

        /// <summary>ジェネリックのインターフェイスの型引数。</summary>
        public string? TypeArguments { get; init; }

        public string Display => Kind switch
        {
            Kind.Structure when Arguments is { } arguments => $"{Name}<{string.Join(", ", arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Value))}>",
            Kind.Array => Name + (Lengths is { } lengths ? string.Concat(lengths.Split(',').Select(l => l == "?" ? "[]" : $"[{l}]")) : string.Concat(Enumerable.Repeat("[]", Dimensions))) + " の配列",
            Kind.Optional => $"Optional<{Name}>",
            Kind.Pointer => $"{Name}*",
            Kind.Tuple => $"Tuple<{Name}>",
            Kind.Interface => $"{Name}<{TypeArguments}>",
            _ => Name,
        };
    }

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        SlangRuleDescriptors.ValueNotConvertible,
        SlangRuleDescriptors.InferredVariableWithoutInitializer,
        SlangRuleDescriptors.ConstructionArgumentCount,
        SlangRuleDescriptors.GenericArgumentNotInferred,
        SlangRuleDescriptors.WrongOperandTypes,
        HlslRuleDescriptors.InvalidCastShape,
        HlslRuleDescriptors.EnumValueMismatch,
        HlslRuleDescriptors.InitializerCountMismatch,
        HlslRuleDescriptors.MemberNotFound,
        HlslRuleDescriptors.ArgumentCountMismatch,
        HlslRuleDescriptors.ArrayIndexOutOfBounds,
        SlangRuleDescriptors.NotWritable,
        HlslRuleDescriptors.AmbiguousCall,
    ];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            Checker checker = new(context, compilation, program);

            foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                checker.Check(node);
            }
        }
    }

    private sealed partial class Checker(SyntaxTreeAnalysisContext context, ShaderCompilation compilation, AnalyzedProgram program)
    {
        private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
        private readonly SlangConstants _constants = SlangConstants.Of(program.Tree.Root);
        private readonly ILookup<string, StructDeclarationSyntax> _structures = program.Structs.ToLookup(s => s.Name, StringComparer.Ordinal);
        private readonly SlangOpenTypes _openTypes = SlangOpenTypes.Of(compilation);

        /// <summary>構造体への暗黙の変換を宣言しているか。</summary>
        private readonly bool _declaresConversions = program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "__implicit_conversion");

        private readonly bool _declaresOperators = program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "operator");
        private readonly bool _usesWhere = program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "where");

        /// <summary><c>where T == int</c> のように、型を固定する制約を使用しているか。</summary>
        private readonly bool _equalityConstraints = program.Tree.PreprocessResult.Tokens is var tokens && tokens.Select((t, i) => (t, i))
            .Any(p => p.t.Text == "where" && tokens.Skip(p.i).TakeWhile(t => t.Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken)).Any(t => t.Text == "=="));

        public void Check(ShaderSyntaxNode node)
        {
            switch (node)
            {
                case ParameterSyntax { DefaultValue: { } defaultValue and not InitializerListExpressionSyntax } parameter:
                    CheckConversion(Declared(parameter.Type, parameter.AllArrayRanks, parameter), defaultValue);
                    break;

                case ParameterSyntax { DefaultValue: InitializerListExpressionSyntax defaultList } listed when Declared(listed.Type, listed.AllArrayRanks, listed) is { Kind: Kind.Numeric or Kind.Array } target:
                    CheckListArgument(target, defaultList);
                    break;

                case AssignmentExpressionSyntax written:
                    CheckResultWrite(written);

                    if (written.OperatorToken.Kind != ShaderSyntaxKind.EqualsToken)
                    {
                        CheckUserOperator(written, written.OperatorToken, written.Left, written.Right);
                    }

                    break;

                case BinaryExpressionSyntax operation:
                    CheckUserOperator(operation, operation.OperatorToken, operation.Left, operation.Right);
                    break;

                case InvocationExpressionSyntax invocation:
                    CheckAppended(invocation);
                    CheckLambdaCall(invocation);
                    CheckListOverloads(invocation);
                    CheckDerivativeCall(invocation);
                    break;
            }

            CheckValueParameters(node);

            if (node is ExpressionSyntax calculated)
            {
                CheckOperands(calculated);
                CheckConstrained(calculated);
            }

            switch (node)
            {
                case VariableDeclarationSyntax declaration:
                    foreach (VariableDeclaratorSyntax variable in declaration.Variables)
                    {
                        if (variable.Initializer is InitializerListExpressionSyntax list)
                        {
                            CheckEmptyPair(declaration.Type, variable.AllArrayRanks, list);

                            if (Declared(declaration.Type, variable.AllArrayRanks, variable) is { } listed)
                            {
                                CheckList(listed, list);
                            }
                        }
                        else if (variable.Initializer is { } initializer)
                        {
                            CheckConversion(Declared(declaration.Type, variable.AllArrayRanks, variable), initializer);
                        }
                    }

                    CheckInferred(declaration);
                    break;

                case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assignment when assignment.Right is not InitializerListExpressionSyntax:
                    CheckConversion(TypeOf(assignment.Left), assignment.Right);
                    CheckInferredResource(assignment);
                    break;

                case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken, Right: InitializerListExpressionSyntax assigned } listAssignment when TypeOf(listAssignment.Left) is { } assignedTo:
                    CheckList(assignedTo, assigned);
                    break;

                case AssignmentExpressionSyntax compound when compound.OperatorToken.Kind != ShaderSyntaxKind.EqualsToken:
                    CheckGenericOperands(compound, compound.OperatorToken.Text, compound.Left, compound.Right);
                    break;

                case ReturnStatementSyntax { Expression: { } returned and not InitializerListExpressionSyntax } when node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function:
                    CheckConversion(Declared(function.ReturnType, function.ReturnType.ArrayRanks, function), returned);
                    break;

                case ReturnStatementSyntax { Expression: InitializerListExpressionSyntax returnedList } when node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } owner
                                                                                                      && Declared(owner.ReturnType, owner.ReturnType.ArrayRanks, owner) is { } returnType:
                    CheckList(returnType, returnedList);
                    break;

                case ReturnStatementSyntax { Expression: InitializerListExpressionSyntax emptyList } when node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } pairOwner:
                    CheckEmptyPair(pairOwner.ReturnType, pairOwner.ReturnType.ArrayRanks, emptyList);
                    break;

                case IfStatementSyntax { Condition: { } condition }:
                    CheckCondition(condition);
                    break;

                case WhileStatementSyntax { Condition: { } condition }:
                    CheckCondition(condition);
                    break;

                case DoWhileStatementSyntax { Condition: { } condition }:
                    CheckCondition(condition);
                    break;

                case ForStatementSyntax { Condition: { } condition }:
                    CheckCondition(condition);
                    break;

                case ConditionalExpressionSyntax { Condition: { } condition }:
                    CheckCondition(condition);
                    break;

                case CastExpressionSyntax cast when cast.Type.ArrayRanks.IsDefaultOrEmpty && !cast.Type.IsPointer:
                    CheckCast(cast);
                    break;

                case ElementAccessExpressionSyntax element:
                    CheckIndexed(element);
                    break;

                case MemberAccessExpressionSyntax member:
                    CheckNumericMember(member);
                    CheckGenericMember(member);
                    CheckInterfaceMember(member);
                    CheckMember(member);
                    CheckBuiltInMember(member);
                    break;

                case BinaryExpressionSyntax binary:
                    CheckGenericOperands(binary, binary.OperatorToken.Text, binary.Left, binary.Right);
                    break;

                case InvocationExpressionSyntax { Target: GenericNameExpressionSyntax generic } call:
                    if (Instantiate(generic.Name, generic.TypeArguments, call) is { } instance)
                    {
                        CheckConstructed(call, instance);
                        break;
                    }

                    CheckGenericCall(call, generic);
                    break;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax or IdentifierExpressionSyntax } called when CheckCalled(called):
                    break;

                case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var name } } call:
                    CheckConstruction(call, name);
                    CheckArguments(call, name);
                    break;

                case InvocationExpressionSyntax call when HlslMemberCall.Find(compilation, program, call) is { Declarations: [var method] }:
                    CheckArguments(call, method, ReceiverArguments(call, method));
                    break;
            }
        }

        private void Report(DiagnosticDescriptor descriptor, ShaderSyntaxNode node, string message)
        {
            if (compilation.IsReportable(node) && node.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(descriptor, location, message));
            }
        }

        /// <summary>添字を使用できない構造体・スカラー・ジェネリックの型の値。</summary>
        private void CheckIndexed(ElementAccessExpressionSyntax element)
        {
            if (TypeOf(element.Target) is not { } value)
            {
                return;
            }

            CheckIndexType(element, value);
            CheckIndexRange(element, value);

            if (value.Kind == Kind.Structure)
            {
                CheckUserSubscript(element, value);
            }

            bool isInvalid = value.Kind switch
            {
                // float1x1 と float1 と、1 列の行列の行は添字を使用できる。
                Kind.Numeric => ShapeOf(value.Name) is { Kind: ShaderNumericKind.Scalar } && !value.Name.EndsWith('1')
                                && !(element.Target is ElementAccessExpressionSyntax row && TypeOf(row.Target) is { Kind: Kind.Numeric } source && ShapeOf(source.Name) is not { Kind: ShaderNumericKind.Vector, Columns: > 1 }),
                Kind.Structure => IsClosed(value.Name) && Structure(value.Name) is { BaseType: null } structure && structure.Members.All(m => m is not IncompleteDeclarationSyntax),
                Kind.Generic => LacksSubscript(element, value.Name),
                _ => false,
            };

            if (isInvalid && !element.OpenBracket.IsMissing && compilation.IsReportable(element.OpenBracket) && element.OpenBracket.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, location,
                    value.Kind == Kind.Numeric ? $"スカラーの値 ({value.Name}) に添字は使用できません。" : $"{value.Name} の値に添字は使用できません。"));
            }
        }

        /// <summary>関数でない値の呼び出し (<c>count()</c>)。</summary>
        private bool CheckCalled(InvocationExpressionSyntax call)
        {
            // 同じ名前の関数かメソッドがある場合は、値ではなく関数を指す。
            string name = call.Target is MemberAccessExpressionSyntax member ? member.Name : ((IdentifierExpressionSyntax)call.Target).Name;

            if (program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Any(f => f.Name == name) || compilation.TypeSystem.IsKnownFunction(name, program.Tree)
                || compilation.TypeSystem.IsBuiltInTypeName(name) || _structures.Contains(name)
                || TypeOf(call.Target) is not { } value
                // 数値の変数の名前だけの呼び出しは、HL0420 が報告する。
                || !((value.Kind == Kind.Numeric && call.Target is MemberAccessExpressionSyntax) || (value.Kind == Kind.Structure && IsClosed(value.Name) && Structure(value.Name) is { BaseType: null } structure
                    && !structure.DescendantTokens().Any(t => t.Text == "operator"))))
            {
                return false;
            }

            Report(SlangRuleDescriptors.WrongOperandTypes, call.Target, $"'{name}' は関数ではなく {value.Name} の値なので、呼び出せません。");
            return true;
        }

        /// <summary>制約が存在しないジェネリックの型の値の、どこにも宣言が存在しないスウィズル。</summary>
        private void CheckGenericMember(MemberAccessExpressionSyntax member)
        {
            if (member.Name.Length is > 0 and <= 4 && member.Name.All(c => "xyzwrgba".Contains(c, StringComparison.Ordinal))
                && TypeOf(member.Target) is { Kind: Kind.Generic } value
                && (compilation.LocalOnlyDeclaredNames.Contains(member.Name) || !compilation.AllDeclaredNames.Contains(member.Name)) && !compilation.UnanalyzedIdentifiers.Contains(member.Name)
                && compilation.IsReportable(member) && member.NameToken.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, location, value.Name, $"メンバー '{member.Name}' ", "ジェネリックの型の値には、制約のインターフェイスが宣言したメンバーだけを使用できます。"));
            }
        }

        /// <summary>ジェネリックの型の値と、数値のリテラルの演算。</summary>
        private void CheckGenericOperands(ExpressionSyntax expression, string symbol, ExpressionSyntax leftOperand, ExpressionSyntax rightOperand)
        {
            if (symbol is "&&" or "||" or "," || _declaresOperators || _declaresConversions
                || (TypeOf(leftOperand), TypeOf(rightOperand)) is not (({ } left, { } right))
                || !((left.Kind == Kind.Generic && right.Kind == Kind.Numeric) || (left.Kind == Kind.Numeric && right.Kind == Kind.Generic)))
            {
                return;
            }

            string generic = left.Kind == Kind.Generic ? left.Name : right.Name;
            Report(SlangRuleDescriptors.WrongOperandTypes, expression, $"演算子 '{symbol}' は、ジェネリックの型 {generic} の値と数値に使用できません。{generic}(…) で同じ型の値を作成してください。");
        }

        /// <summary>型引数を書いたジェネリックの関数の呼び出し (<c>f&lt;int&gt;(x)</c>) の実引数。</summary>
        private void CheckGenericCall(InvocationExpressionSyntax call, GenericNameExpressionSyntax target)
        {
            string name = target.Name;

            if (compilation.MayLackOverloadsOf(name, call) || _binder.CallsNonGlobalFunction(call, name) || compilation.TypeSystem.IsKnownFunction(name, program.Tree)
                || compilation.GetFunctionDeclarations(name, program) is not [var function] || function.Parent is not CompilationUnitSyntax
                || function.GenericParameterTokens.Any(t => t.Text is "each" or "expand"))
            {
                return;
            }

            CheckArguments(call, function, TypeArguments(function.GenericParameterTokens, target.TypeArguments));
        }

        /// <summary>型の仮引数の名前と、対応する型引数。1 つのトークンで書いた型引数だけを返す。</summary>
        private Dictionary<string, string> TypeArguments(ImmutableArray<ShaderSyntaxToken> parameters, ImmutableArray<ShaderSyntaxToken> arguments)
        {
            Dictionary<string, string> result = new(StringComparer.Ordinal);
            ShaderSyntaxToken[][] names = SplitParameters(parameters);
            ShaderSyntaxToken[][] values = SplitArguments(arguments);

            for (int i = 0; i < names.Length && i < values.Length; i++)
            {
                if (names[i] is [{ Kind: ShaderSyntaxKind.IdentifierToken } parameter, .. var rest] && rest is [] or [{ Kind: ShaderSyntaxKind.ColonToken or ShaderSyntaxKind.EqualsToken }, ..] && values[i] is [var value])
                {
                    result[parameter.Text] = value.Text;
                }
                else if (_findsMembers && names[i] is [{ Kind: ShaderSyntaxKind.IdentifierToken } nested, ..] && values[i] is [{ Kind: ShaderSyntaxKind.IdentifierToken }, { Kind: ShaderSyntaxKind.LessThanToken }, ..])
                {
                    // 末尾の >> は、外側の型引数の > を含む。
                    string text = string.Concat(values[i].Select(t => t.Text)).TrimEnd('>');
                    result[nested.Text] = text + new string('>', text.Count(c => c == '<') - text.Count(c => c == '>'));
                }
            }

            foreach (ShaderSyntaxToken[] parameter in _findsMembers ? names : [])
            {
                if (parameter is [{ Kind: ShaderSyntaxKind.IdentifierToken } omitted, .., { Kind: ShaderSyntaxKind.EqualsToken }, { Kind: ShaderSyntaxKind.IdentifierToken } value])
                {
                    result.TryAdd(omitted.Text, value.Text);
                }
            }

            return result;
        }

        private static ShaderSyntaxToken[][] SplitArguments(ImmutableArray<ShaderSyntaxToken> tokens)
        {
            List<List<ShaderSyntaxToken>> parts = [[]];
            int depth = 0;

            foreach (ShaderSyntaxToken token in tokens)
            {
                depth += token.Kind switch
                {
                    ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken => 1,
                    ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBracketToken => -1,
                    ShaderSyntaxKind.GreaterThanGreaterThanToken => -2,
                    _ => 0,
                };

                if (depth == 0 && token.Kind == ShaderSyntaxKind.CommaToken)
                {
                    parts.Add([]);
                }
                else
                {
                    parts[^1].Add(token);
                }
            }

            return [.. parts.Select(p => p.ToArray())];
        }

        private void CheckConversion(Value? target, ExpressionSyntax expression)
        {
            if (target is not { } to)
            {
                return;
            }

            if (to.Kind == Kind.Enumeration)
            {
                CheckEnumArithmetic(to, expression);
            }

            if (to.Kind == Kind.Pointer && expression is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "__getAddress" } } address && address.ArgumentExpressions.ToArray() is [var place] && IsGroupShared(place))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, expression, $"groupshared の変数のアドレスは {to.Display} に変換できません。Ptr<{to.Name}, Access::ReadWrite, AddressSpace::GroupShared> を使用してください。");
                return;
            }

            if (to.Kind == Kind.Interface)
            {
                if (TypeOf(expression) is { } implementation && LacksInterface(implementation, to))
                {
                    Report(SlangRuleDescriptors.ValueNotConvertible, expression, $"{implementation.Display} は {to.Display} に適合しないため、変換できません。");
                }

                return;
            }

            if (to.Kind == Kind.Numeric && EnumResultOf(expression) is { } enumeration && !AcceptsEnum(to.Name, enumeration))
            {
                Report(HlslRuleDescriptors.EnumValueMismatch, expression, $"列挙型 {enumeration} の値は {to.Name} に暗黙に変換されません。({to.Name})(…) で型変換してください。");
                return;
            }

            // ジェネリックの型の変数による数値の変数の初期化は、CF0410 (SlangGenericConversionAnalyzer) が報告する。
            if (to.Kind == Kind.Numeric && expression is IdentifierExpressionSyntax { Parent: VariableDeclaratorSyntax } && TypeOf(expression) is { Kind: Kind.Generic } parameter
                && GenericParameterOf(parameter.Name, expression) is not [_, _, { Text: ['_', '_', ..] }, ..])
            {
                return;
            }

            if (TypeOf(expression) is { } from && Mismatch(to, from, expression) is { } advice)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, expression, $"{from.Display} は {to.Display} に変換できません。{advice}");
            }
            else if (TypeOf(expression) is { } value && IsNotConvertible(value, to) && !(value.Kind == Kind.Array && to.Kind == Kind.Array)
                     // そのほかの数値と構造体の変換は、CF0410 が報告する。
                     && (IsUnseen(expression) || (value.Kind == Kind.Structure && DeclarationOf(value) is { } source && Initializers(source).Length > 0) || (value.Arguments is not null && expression is InvocationExpressionSyntax) || (expression.Parent is AssignmentExpressionSyntax assignment && IsUnseen(assignment.Left))
                         || (expression.Parent is VariableDeclaratorSyntax or AssignmentExpressionSyntax or ReturnStatementSyntax && DeclarationOf(to) is { } declaration && Initializers(declaration).Length > 0)))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, expression, $"{value.Display} は {to.Display} に変換できません。");
            }
        }

        /// <summary>型を推論した数値の変数への、リソースの代入 (<c>var q = 1; q = _Texture;</c>)。型を書いた変数は HL0512 が報告する。</summary>
        private void CheckInferredResource(AssignmentExpressionSyntax assignment)
        {
            if (assignment is { Left: IdentifierExpressionSyntax variable, Right: IdentifierExpressionSyntax resource }
                && _binder.ResolveName(variable).Candidates is [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type.Name: "var" } } }]
                && TypeOf(variable) is { Kind: Kind.Numeric } target
                && (_binder.ResolveName(resource).Candidates is [{ Declarator: VariableDeclaratorSyntax declared }] ? declared : FindOutside(resource)) is { IsArray: false, Parent: VariableDeclarationSyntax { Type: var type } }
                && SlangDeclarationFormAnalyzer.IsResourceName(type.Name))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, resource, $"{type.Name} は {target.Name} に変換できません。リソースの値は、Sample や Load などで読み取ってください。");
            }
        }

        /// <summary>変換できない場合の、修正方法の説明。変換できるか、特定できない場合は <see langword="null"/>。</summary>
        private string? Mismatch(Value to, Value from, ExpressionSyntax expression)
        {
            bool isClosed = to.Kind is Kind.Numeric or Kind.Enumeration || (to.Kind == Kind.Structure && IsClosed(to.Name));

            return from.Kind switch
            {
                Kind.None => isClosed || to.Kind is Kind.Array or Kind.Pointer ? "none は Optional の値だけに使用できます。" : null,
                Kind.Null => isClosed || to.Kind == Kind.Array ? "nullptr はポインターだけに使用できます。" : null,
                Kind.Optional when to.Kind == Kind.Optional => MismatchOptionals(to.Name, from.Name),
                Kind.Optional => isClosed || to.Kind == Kind.Array ? "hasValue を確認してから、.value で値を取り出してください。" : null,
                Kind.Numeric or Kind.Array when to.Kind == Kind.Generic && !_declaresConversions => $"ジェネリックの型には、同じ型の値だけを代入できます。{to.Name}(…) で作成してください。",
                Kind.Structure when to.Kind == Kind.Generic && !_declaresConversions && IsClosed(from.Name) => "ジェネリックの型には、同じ型の値だけを代入できます。",
                Kind.Numeric or Kind.Generic or Kind.Packed when to.Kind == Kind.Packed => from != to && !_declaresConversions ? $"{to.Name}(…) で型変換してください。" : null,
                Kind.Packed => to.Kind == Kind.Numeric && !_declaresConversions ? $"{to.Name}(…) で型変換してください。" : null,
                Kind.Tuple when to.Kind == Kind.Tuple => from.Name != to.Name && !_declaresConversions && !from.Name.Contains('?', StringComparison.Ordinal) && !to.Name.Contains('?', StringComparison.Ordinal) ? "要素の型が同じ Tuple だけを代入できます。" : null,
                Kind.Tuple => (isClosed || to.Kind == Kind.Array) && !_declaresConversions ? "_0 などで要素を指定してください。" : null,
                Kind.Generic => to.Kind == Kind.Numeric && !_declaresConversions ? "ジェネリックの型の値は、数値に暗黙に変換されません。" : null,
                Kind.Array when to.Kind == Kind.Array => from.Dimensions != to.Dimensions || HasOtherLengths(from, to) || (from.Name != to.Name && IsNumeric(from.Name) && IsNumeric(to.Name))
                    ? "長さと要素の型が同じ配列だけを代入できます。"
                    : null,
                Kind.Array => isClosed ? "要素を 1 つずつ指定してください。" : null,
                Kind.Numeric when to.Kind == Kind.Array => "{ } で要素を指定してください。",
                Kind.Structure when to.Kind == Kind.Array => IsClosed(from.Name) ? "{ } で要素を指定してください。" : null,
                Kind.Numeric or Kind.Enumeration or Kind.Structure when to.Kind == Kind.Optional => MismatchOptional(to.Name, from),
                Kind.Numeric when to.Kind == Kind.Pointer => expression is LiteralExpressionSyntax or IdentifierExpressionSyntax ? "空のポインターは nullptr と書いてください。" : null,
                Kind.Text when to.Kind == Kind.Optional => to.Name is "String" or "NativeString" ? null : "Optional には、同じ型の値だけを代入できます。",
                Kind.Opaque => isClosed ? "リソースの値は、Sample や Load などで読み取ってください。" : null,
                Kind.Numeric when to.Kind == Kind.Text => "文字列のリテラルを指定してください。",
                _ => null,
            };
        }

        /// <summary><c>Optional&lt;T&gt;</c> には、T と同じ型の値だけを代入できる。数値も暗黙に変換されない。</summary>
        private string? MismatchOptional(string element, Value from)
        {
            // 構造体の値は、インターフェイスの Optional に暗黙に変換されない。
            if (from.Kind == Kind.Structure && IsInterface(element) && IsClosed(from.Name) && !_declaresConversions)
            {
                return $"{element} の変数に代入してから渡してください。";
            }

            bool isKnown = IsNumeric(element) || _binder.TryGetEnum(element, out _) || IsClosed(element);

            if (!isKnown || from.Name == element || (from.Kind == Kind.Structure && !IsClosed(from.Name)))
            {
                return null;
            }

            return ShapeOf(element) is { } to && ShapeOf(from.Name) is { } value && to == value ? null : $"Optional には、同じ型の値だけを代入できます。{element} に型変換してください。";
        }

        /// <summary>型引数の並びを、別名を取り除いた名前で表したもの。名前だけでない型引数と、ジェネリックの仮引数がある場合は <see langword="null"/>。</summary>
        private string? ArgumentsOf(ImmutableArray<ShaderSyntaxToken> arguments, ShaderSyntaxNode context)
            => arguments.All(t => t.Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.CommaToken && !IsGenericParameter(t.Text, context))
               && arguments.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).All(t => IsNumeric(Unaliased(t.Text)) || Structure(t.Text) is not null)
                ? string.Join(", ", arguments.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => Unaliased(t.Text)))
                : null;

        private string Unaliased(string name)
            => SlangConformanceModel.Canonical(program.Tree.Root.TypeAliases.GetValueOrDefault(name, name));

        /// <summary>値の型が、型引数を書いたジェネリックのインターフェイスに適合しないか。基底をすべて特定できる場合だけ判定する。</summary>
        private bool LacksInterface(Value from, Value to)
        {
            if (_extends || _declaresConversions)
            {
                return false;
            }

            if (from.Kind == Kind.Interface)
            {
                return from.Name == to.Name && from.TypeArguments != to.TypeArguments;
            }

            if (from is not { Kind: Kind.Structure, Arguments: null } || Structure(from.Name) is not { NameToken: { } name } structure)
            {
                return from.Kind is Kind.Numeric or Kind.Array;
            }

            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
            ShaderSyntaxToken[] header = [.. tokens.Skip(tokens.IndexOf(name) + 1).TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBraceToken && t.Text != "where")];

            if (header is [])
            {
                return true;
            }

            foreach (ShaderSyntaxToken[] parent in SplitArguments([.. header.Skip(1)]))
            {
                bool isTarget = parent is [var first, ..] && first.Text == to.Name;

                // ほかのインターフェイスは、基底を持たない場合だけ、対象のインターフェイスと関係しないとわかる。
                if (!isTarget && (parent is not [var other, ..] || _structures[other.Text].ToArray() is not [{ Keyword.Text: "interface", BaseTypes.IsEmpty: true }]))
                {
                    return false;
                }

                if (isTarget && (parent is not [_, { Kind: ShaderSyntaxKind.LessThanToken }, .. var arguments, { Kind: ShaderSyntaxKind.GreaterThanToken }]
                                 || ArgumentsOf([.. arguments], structure) is not { } written || written == to.TypeArguments))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary><c>groupshared</c> の変数か、その要素か。</summary>
        private bool IsGroupShared(ExpressionSyntax place)
            => (place is ElementAccessExpressionSyntax element ? element.Target : place) is IdentifierExpressionSyntax identifier
               && _binder.ResolveName(identifier).Candidates is [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax } declaration } variable }]
               && (place == identifier || variable.IsArray) && declaration.HasModifier("groupshared");

        private bool IsInterface(string name) => _structures[name].ToArray() is [{ Keyword.Text: "interface", GenericParameterTokens.IsDefaultOrEmpty: true }];

        private SlangConformanceModel? _conformance;

        /// <summary><c>Optional&lt;A&gt;</c> から <c>Optional&lt;B&gt;</c> への変換。数値は成分の数が同じ場合、構造体はインターフェイスに適合する場合に変換できる。</summary>
        private string? MismatchOptionals(string to, string from)
        {
            if (to == from || _declaresConversions)
            {
                return null;
            }

            if (ShapeOf(to) is { } target && ShapeOf(from) is { } source)
            {
                return target.Rows == source.Rows && target.Columns == source.Columns ? null : "成分の数を揃えてください。";
            }

            bool isMismatch = IsClosed(from) && !_extends
                && (IsInterface(to) ? Conformance.Conforms(from, to) == false
                    : IsClosed(to) && Structure(from)?.BaseType is null);
            return isMismatch ? $"{from} は {to} に変換できません。" : null;
        }

        /// <summary>列挙型の値の計算の結果は整数になる。ビット演算は、両辺が列挙型の値の場合だけ列挙型になる。</summary>
        private void CheckEnumArithmetic(Value target, ExpressionSyntax expression)
        {
            while (expression is ParenthesizedExpressionSyntax parenthesized)
            {
                expression = parenthesized.Expression;
            }

            bool isInteger = expression switch
            {
                BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" or "%" } binary => IsEnum(binary.Left) || IsEnum(binary.Right),
                BinaryExpressionSyntax { OperatorToken.Text: "&" or "|" or "^" } binary when TypeOf(binary.Left) is { } left && TypeOf(binary.Right) is { } right
                    => (left.Kind, right.Kind) is (Kind.Enumeration, Kind.Numeric) or (Kind.Numeric, Kind.Enumeration) || (left.Kind == Kind.Enumeration && right.Kind == Kind.Enumeration && left.Name != right.Name),
                BinaryExpressionSyntax { OperatorToken.Text: "==" or "!=" or "<" or ">" or "<=" or ">=" or "&&" or "||" } compared => IsEnum(compared.Left) || IsEnum(compared.Right),
                ConditionalExpressionSyntax { WhenTrue: var whenTrue, WhenFalse: var whenFalse } => TypeOf(whenTrue) is { Kind: Kind.Enumeration } ? TypeOf(whenFalse) is { Kind: Kind.Numeric } : IsEnum(whenFalse) && TypeOf(whenTrue) is { Kind: Kind.Numeric },
                PrefixUnaryExpressionSyntax { OperatorToken.Text: "+" or "-" } unary => IsEnum(unary.Operand),
                _ => false,
            };

            if (isInteger)
            {
                Report(HlslRuleDescriptors.EnumValueMismatch, expression, $"列挙型の値の計算と比較の結果は、列挙型ではないため、{target.Name} に代入できません。({target.Name})(…) で型変換してください。");
            }

            bool IsEnum(ExpressionSyntax operand) => TypeOf(operand) is { Kind: Kind.Enumeration };
        }

        private void CheckCondition(ExpressionSyntax condition)
        {
            Value? tested = TypeOf(condition);

            // 1 成分のベクトルは、要素の型が同じスカラーだけに変換できる。
            if (tested is { Kind: Kind.Numeric } single && ShapeOf(single.Name) is { Kind: not ShaderNumericKind.Scalar, Rows: 1, Columns: 1 } shape && (shape.Kind == ShaderNumericKind.Matrix || shape.BaseName != "bool"))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, condition, $"{single.Name} は bool に変換できません。.x で成分を指定するか、比較してください。");
                return;
            }

            if (tested is { Kind: Kind.Generic } generic && !_declaresConversions && !_extends && ConstraintsOf(generic.Name, condition) is not null)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, condition, $"ジェネリックの型 {generic.Name} の値は bool に変換できません。比較した結果を指定してください。");
                return;
            }

            if (tested is { Kind: Kind.Array or Kind.Optional or Kind.Tuple or Kind.None or Kind.Null or Kind.Text } value)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, condition,
                    $"{value.Display} は bool に変換できません。{(value.Kind == Kind.Optional ? "hasValue を使用するか、if (let x = …) と書いてください。" : "条件には bool の値を書いてください。")}");
            }
        }

        private void CheckCast(CastExpressionSyntax cast)
        {
            // インターフェイスの値から、適合する構造体への型変換。
            if (IsClosed(cast.Type.Name) && cast.Operand is IdentifierExpressionSyntax operand && _binder.ResolveName(operand).Candidates is [{ Type: { IsArray: false, TypeName: var held } }]
                && IsInterface(held))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, cast.Operand, $"インターフェイス {held} の値は {cast.Type.Name} に型変換できません。{operand.Name} as {cast.Type.Name} で Optional<{cast.Type.Name}> の値を取得してください。");
                return;
            }

            if (IsClosed(cast.Type.Name) && TypeOf(cast.Operand) is { Kind: Kind.Structure } structure && structure.Name != cast.Type.Name && IsClosed(structure.Name) && _binder.IsDerivedFrom(structure.Name, cast.Type.Name) is false)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, cast.Operand, $"{structure.Name} は {cast.Type.Name} に型変換できません。フィールドを 1 つずつ代入してください。");
                return;
            }

            if (ShapeOf(cast.Type.Name) is not { } target || TypeOf(cast.Operand) is not { } value)
            {
                return;
            }

            if (value.Kind == Kind.Generic && !_declaresConversions)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, cast.Operand, $"ジェネリックの型 {value.Name} の値は {cast.Type.Name} に型変換できません。");
                return;
            }

            if (value.Kind == Kind.Structure && IsClosed(value.Name))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, cast.Operand, $"{value.Name} は {cast.Type.Name} に型変換できません。フィールドを指定してください。");
                return;
            }

            if (value.Kind is Kind.Array or Kind.Optional or Kind.Tuple)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, cast.Operand, $"{value.Display} は {cast.Type.Name} に型変換できません。{(value.Kind == Kind.Optional ? ".value で値を取り出してください。" : "要素を指定してください。")}");
            }
            else if (value.Kind == Kind.Numeric && ShapeOf(value.Name) is { } source && SlangShapeConversion.IsConvertible(source, target) is false)
            {
                string advice = source.Kind == ShaderNumericKind.Vector && target.Kind != ShaderNumericKind.Matrix && source.Columns * source.Rows > target.Columns * target.Rows
                    ? "Slang では、型変換でベクトルの成分を減らせません。.xyz などで成分を選択してください。"
                    : $"{cast.Type.Name}(…) に成分を指定して作成してください。";
                Report(HlslRuleDescriptors.InvalidCastShape, cast.Type, $"{value.Name} の値は {cast.Type.Name} に型変換できません。{advice}");
            }
        }

        /// <summary>初期値が存在しない <c>var x;</c>。型を書いた <c>var x : int;</c> は対象外。</summary>
        private void CheckInferred(VariableDeclarationSyntax declaration)
        {
            if (declaration.Type.Name is not ("var" or "let") || declaration.Variables.ToArray() is not [{ Initializer: null, EqualsToken: null } variable]
                || declaration.Parent is not (LocalDeclarationStatementSyntax or ForStatementSyntax) || variable.IsArray)
            {
                return;
            }

            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
            int position = 0;

            while (position < tokens.Length && !ReferenceEquals(tokens[position], variable.NameToken))
            {
                position++;
            }

            if (position + 1 < tokens.Length && tokens[position + 1].Kind == ShaderSyntaxKind.SemicolonToken)
            {
                Report(SlangRuleDescriptors.InferredVariableWithoutInitializer, variable,
                    $"{declaration.Type.Name} の変数 '{variable.Name}' に初期値が存在しないため、型が決まりません。初期値か型 ({declaration.Type.Name} {variable.Name} : int) を書いてください。");
            }
        }

        private void CheckConstruction(InvocationExpressionSyntax call, string name)
        {
            if (call.HasTypeArguments || !_binder.ResolveName((IdentifierExpressionSyntax)call.Target).Candidates.IsDefaultOrEmpty)
            {
                return;
            }

            int count = call.ArgumentExpressions.Count();

            if (program.Tree.Root.TypeAliases.ContainsKey(name) && ShapeOf(Unaliased(name)) is { } alias)
            {
                CheckAliasConstruction(call, name, alias);
                return;
            }

            if (count == 0 && IsNumeric(name))
            {
                Report(SlangRuleDescriptors.ConstructionArgumentCount, call, $"{name}() に引数が存在しません。{name}(0) のように値を指定してください。");
                return;
            }

            // 1 つの値からの作成は、型変換と同じ規則になる。数値の値は CF0404 が報告する。
            if (count == 1 && IsNumeric(name) && call.ArgumentExpressions.First() is var only && TypeOf(only) is { Kind: Kind.Array or Kind.Optional or Kind.Tuple or Kind.None or Kind.Null or Kind.Generic } value && !(value.Kind == Kind.Generic && _declaresConversions))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, only, $"{value.Display} は {name} に変換できません。");
                return;
            }

            if (IsNumeric(name) && call.ArgumentExpressions.FirstOrDefault(a => TypeOf(a) is { Kind: Kind.Structure } s && IsClosed(s.Name) && !SlangImplicitConversionAnalyzer.Converts(program.Tree.Root, s.Name, name)) is { } aggregate)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, aggregate, $"{TypeOf(aggregate)?.Display} は {name} に変換できません。フィールドを指定してください。");
                return;
            }

            if (Structure(name) is { BaseType: null } structure && IsClosed(name) && compilation.GetFunctionDeclarations(name, program).IsDefaultOrEmpty
                && structure.Members.All(m => m is not IncompleteDeclarationSyntax))
            {
                int fields = structure.Fields.Where(f => !f.HasModifier("static")).Sum(f => f.Variables.Count());

                if (count > fields)
                {
                    Report(SlangRuleDescriptors.ConstructionArgumentCount, call, $"{name}(…) に引数を {count} 個渡していますが、フィールドは {fields} 個です。");
                    return;
                }
            }

            if (Structure(name) is not null)
            {
                CheckConstructed(call, new Value(Kind.Structure, name));
            }
        }

        /// <summary>数値の型の別名による作成 (<c>typealias Color = float3; Color(v)</c>) の、成分の数。別名でない型は CF0404 が報告する。</summary>
        private void CheckAliasConstruction(InvocationExpressionSyntax call, string name, ShaderNumericShape target)
        {
            ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];
            ShaderNumericShape?[] shapes = [.. arguments.Select(a => TypeOf(a) is { Kind: Kind.Numeric } value ? ShapeOf(value.Name) : null)];

            if (arguments.Length == 0 || shapes.Any(s => s is null))
            {
                return;
            }

            if (arguments.Length == 1)
            {
                if (SlangShapeConversion.IsConvertible(shapes[0]!.Value, target) is false)
                {
                    Report(HlslRuleDescriptors.InvalidCastShape, call, $"{TypeOf(arguments[0])!.Value.Name} の値から {name} ({Unaliased(name)}) を作成できません。成分の数を揃えてください。");
                }

                return;
            }

            int written = shapes.Sum(s => s!.Value.Rows * s.Value.Columns);
            int required = target.Rows * target.Columns;

            if (written != required && target.Kind != ShaderNumericKind.Matrix)
            {
                Report(SlangRuleDescriptors.ConstructionArgumentCount, call, $"{name}(…) に成分を {written} 個渡していますが、{Unaliased(name)} の成分は {required} 個です。");
            }
        }

        private void CheckArguments(InvocationExpressionSyntax call, string name)
        {
            if (HlslMemberCall.Find(compilation, program, call) is { Declarations: [var method] })
            {
                CheckArguments(call, method, ReceiverArguments(call, method));
                return;
            }

            if (call.HasTypeArguments || compilation.MayLackOverloadsOf(name, call) || _binder.CallsNonGlobalFunction(call, name) || compilation.TypeSystem.IsKnownFunction(name, program.Tree)
                || compilation.GetFunctionDeclarations(name, program) is not [var function] || function.Parent is not CompilationUnitSyntax)
            {
                return;
            }

            if (!function.GenericParameterTokens.IsDefaultOrEmpty)
            {
                CheckInference(call, function);
                return;
            }

            CheckArguments(call, function);
        }

        /// <summary>初期化子の並びを渡す、多重定義した関数の呼び出し (E39999)。</summary>
        /// <remarks>slangc は、並びの要素の数と型で多重定義を区別しない。</remarks>
        private void CheckListOverloads(InvocationExpressionSyntax call)
        {
            ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

            if (call.Target is not IdentifierExpressionSyntax { Name: var name } target || !arguments.Any(a => a is InitializerListExpressionSyntax)
                || compilation.MayLackOverloadsOf(name, call) || _binder.CallsNonGlobalFunction(call, name) || compilation.TypeSystem.IsKnownFunction(name, program.Tree)
                || compilation.GetFunctionDeclarations(name, program) is not { Length: > 1 } declarations
                || declarations.Any(d => d.Parent is not CompilationUnitSyntax || !d.GenericParameterTokens.IsDefaultOrEmpty || d.Attributes.Any(a => a.Name is "OverloadRank" or "require")
                    || !compilation.GetConditionMap().IsAlwaysPresent(d)))
            {
                return;
            }

            string[][] candidates = [.. declarations.Where(d => d.ParameterList.Count() >= arguments.Length && d.ParameterList.Skip(arguments.Length).All(p => p.DefaultValue is not null))
                .Select(d => d.ParameterList.Select(p => p.Type.Name + string.Concat(p.Type.TemplateArguments.Select(t => t.Text)) + string.Concat(p.AllArrayRanks.Select(t => t.Text))).ToArray())
                .DistinctBy(p => string.Join(",", p), StringComparer.Ordinal)];

            // 並びでない実引数の仮引数の型が異なる場合は、その型で決まる可能性がある。
            if (candidates.Length > 1 && arguments.Index().All(a => a.Item is InitializerListExpressionSyntax || candidates.All(c => c[a.Index] == candidates[0][a.Index]))
                && compilation.IsReportable(target) && target.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.AmbiguousCall, location, name, $"初期化子の並びを受け取る {candidates.Length} 個の多重定義", "。型を指定して作成した値を渡してください"));
            }
        }

        /// <summary>ジェネリックの構造体のメソッドの呼び出し (<c>pair.Set(x)</c>) の、受け取る変数の型に書いた型引数。</summary>
        private Dictionary<string, string>? ReceiverArguments(InvocationExpressionSyntax call, FunctionDeclarationSyntax method)
            => call.Target is MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax receiver }
               && method.Parent is StructDeclarationSyntax { GenericParameterTokens: { IsDefaultOrEmpty: false } parameters } structure
               && _binder.ResolveName(receiver).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Type: { TemplateArguments.IsDefaultOrEmpty: false } type } } }]
               && type.Name == structure.Name
                ? TypeArguments(parameters, type.TemplateArguments)
                : null;

        /// <summary>型引数を当てはめた仮引数の型に、実引数を変換できない理由。</summary>
        private void CheckSubstituted(ParameterSyntax parameter, string type, ExpressionSyntax argument)
        {
            if (parameter.IsArray || !parameter.Type.ArrayRanks.IsDefaultOrEmpty || parameter.Type.IsPointer || Classify(type) is not { } to || TypeOf(argument) is not { } from || from.Name == to.Name)
            {
                return;
            }

            bool isMismatch = (from.Kind, to.Kind) switch
            {
                (Kind.Numeric, Kind.Numeric) => !_binder.TypeSystem.IsConvertible(from.Name, to.Name, false),
                (Kind.Numeric, Kind.Structure) => IsClosed(to.Name),
                (Kind.Structure, Kind.Numeric) => IsClosed(from.Name),
                (Kind.Structure, Kind.Structure) => IsClosed(from.Name) && IsClosed(to.Name) && _binder.IsDerivedFrom(from.Name, to.Name) is false,
                (Kind.Numeric, Kind.Enumeration) or (Kind.Enumeration, Kind.Enumeration) => true,
                _ => false,
            };

            if (isMismatch)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, argument, $"{from.Display} は、仮引数 '{parameter.Name}' の型 {to.Display} に変換できません。");
            }
            else
            {
                CheckConversion(to, argument);
            }
        }

        /// <summary>仮引数に渡した、値の並びの数と型。</summary>
        private void CheckListArgument(Value target, InitializerListExpressionSyntax list)
        {
            if (CountOf(target) is { } required && CountOf(list) is { } written && written > required && compilation.IsReportable(list) && list.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.InitializerCountMismatch, location, target.Display, written, required, string.Empty));
            }
            else
            {
                CheckList(target, list);
            }
        }

        private void CheckArguments(InvocationExpressionSyntax call, FunctionDeclarationSyntax function, Dictionary<string, string>? substitutions = null)
        {
            CheckLambdaArguments(call, function);

            foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in function.ParameterList.Zip(call.ArgumentExpressions))
            {
                if (argument is InitializerListExpressionSyntax list && substitutions is null && !parameter.ModifierTokens.Any(t => t.Text is "out" or "inout" or "expand" or "each")
                    && Declared(parameter.Type, parameter.AllArrayRanks, parameter) is { Kind: Kind.Numeric or Kind.Array } listed)
                {
                    CheckListArgument(listed, list);
                    continue;
                }

                if (argument is InitializerListExpressionSyntax || parameter.ModifierTokens.Any(t => t.Text is "out" or "inout" or "expand" or "each"))
                {
                    continue;
                }

                if (substitutions is not null && substitutions.TryGetValue(parameter.Type.Name, out string? substituted))
                {
                    CheckSubstituted(parameter, substituted, argument);
                    continue;
                }

                // 変数の名前だけの配列どうしは CF0405 が報告する。
                if (Declared(parameter.Type, parameter.AllArrayRanks, parameter) is { Kind: not Kind.Generic } target
                    && !(target.Kind == Kind.Array && argument is not ElementAccessExpressionSyntax && TypeOf(argument) is { Kind: Kind.Array }))
                {
                    CheckConversion(target, argument);
                }
            }
        }

        /// <summary>空の <c>{}</c> による <c>DifferentialPair</c> と、それをフィールドに持つ構造体の初期化。</summary>
        private void CheckEmptyPair(TypeSyntax type, ImmutableArray<ShaderSyntaxToken> ranks, InitializerListExpressionSyntax list)
        {
            if (!list.ChildNodes().Any() && ranks.IsDefaultOrEmpty && !_structures.Contains("DifferentialPair") && HasPair(type, 0))
            {
                Report(SlangRuleDescriptors.ConstructionArgumentCount, list, "DifferentialPair は空の {} で初期化できません。diffPair(値, 微分の値) で作成してください。");
            }

            bool HasPair(TypeSyntax type, int depth)
                => depth < 8 && !type.IsPointer && type.ArrayRanks.IsDefaultOrEmpty && type.QualifierTokens.IsDefaultOrEmpty && type.NestedTypeTokens.IsDefaultOrEmpty
                   && (type.Name == "DifferentialPair"
                       || (IsClosed(type.Name) && Structure(type.Name)!.Fields
                           .Where(f => !f.ModifierTokens.Any(t => t.Text is "static" or "const"))
                           .Any(f => f.Variables.Any(v => !v.IsArray && v.Initializer is null) && HasPair(f.Type, depth + 1))));
        }

        private Value? TypeOf(ExpressionSyntax expression)
        {
            switch (expression)
            {
                case LiteralExpressionSyntax { Token.Text: "true" or "false" } or IdentifierExpressionSyntax { Name: "true" or "false" }:
                    return new Value(Kind.Numeric, "bool");

                case ParenthesizedExpressionSyntax parenthesized:
                    return TypeOf(parenthesized.Expression);

                case IdentifierExpressionSyntax identifier:
                    ImmutableArray<DeclaredName> candidates = _binder.ResolveName(identifier).Candidates;

                    if (candidates.IsDefaultOrEmpty)
                    {
                        return identifier.Name switch
                        {
                            "none" => new Value(Kind.None, "none"),
                            "nullptr" => new Value(Kind.Null, "nullptr"),
                            _ => FindOutside(identifier) is { } outside ? DeclaredBy(outside) : null,
                        };
                    }

                    return candidates is [{ Declarator: { } declarator }] ? DeclaredBy(declarator) : null;

                case ElementAccessExpressionSyntax element when TypeOf(element.Target) is { Kind: Kind.Array } array:
                    return array.Dimensions > 1 ? RowOf(array) : Classify(array.Name) ?? new Value(Kind.Opaque, array.Name);

                case ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax pointer } when PointeeOf(pointer) is { } pointee:
                    return pointee;

                case PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AsteriskToken, Operand: IdentifierExpressionSyntax dereferenced }:
                    return PointeeOf(dereferenced);

                case ElementAccessExpressionSyntax subscript when TypeOf(subscript.Target) is { Kind: Kind.Structure } container:
                    return SubscriptOf(container)?.Element;

                case BinaryExpressionSyntax operation when TypeOfOperation(operation) is { } result:
                    return result;

                case InvocationExpressionSyntax { HasTypeArguments: false, Target: IdentifierExpressionSyntax { Name: "makeTuple" } } tuple when !compilation.AllDeclaredNames.Contains("makeTuple"):
                    return tuple.DescendantTokens().Any(t => t.Text is "expand" or "each") ? null
                        : new Value(Kind.Tuple, string.Join(", ", tuple.ArgumentExpressions.Select(a => TypeOf(a) is { Kind: Kind.Numeric, Name: var element } ? Unaliased(element) : "?")));

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Consume" } consume } when BufferOf(consume.Target) is ("ConsumeStructuredBuffer", var consumed):
                    return Classify(consumed);

                case MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var owner } } qualified when _binder.TryGetEnum(owner, out _) && _binder.ResolveName((IdentifierExpressionSyntax)qualified.Target).Candidates.IsDefaultOrEmpty:
                    return new Value(Kind.Enumeration, owner);

                case MemberAccessExpressionSyntax member when TypeOf(member.Target) is { Kind: Kind.Structure, Arguments: null } structure && !_binder.IsTemplateStruct(structure.Name)
                                                              && _binder.TryGetStructField(structure.Name, member.Name, out VariableDeclaratorSyntax? field, out _):
                    return DeclaredBy(field) is { Kind: not Kind.Generic } declared ? declared : null;

                case MemberAccessExpressionSyntax generic when TypeOf(generic.Target) is { Kind: Kind.Structure, Arguments: { } substitutions } owner && IsKnown(owner):
                    return DeclarationOf(owner)?.Fields.SelectMany(f => f.Variables.Select(v => (Declaration: f, Variable: v))).FirstOrDefault(f => f.Variable.Name == generic.Name) is ({ } fieldDeclaration, { } fieldVariable)
                        ? TypeOfField(fieldDeclaration, fieldVariable, substitutions)
                        : null;

                case MemberAccessExpressionSyntax swizzle when swizzle.Name.Length is 1 && "xyzwrgba".Contains(swizzle.Name, StringComparison.Ordinal) && TypeOf(swizzle.Target) is { Kind: Kind.Numeric } vector
                                                              && IsUnseen(swizzle) && ShapeOf(vector.Name) is { Kind: ShaderNumericKind.Vector } components:
                    return new Value(Kind.Numeric, components.BaseName);

                case MemberAccessExpressionSyntax accessed when TypeOf(accessed.Target) is { Kind: Kind.Structure, Arguments: null } holder && TypeOfProperty(holder, accessed.Name) is { } property:
                    return property;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax } } method
                    when HlslMemberCall.Find(compilation, program, method) is { IsInstance: false, IsMethod: true, Declarations: [{ GenericParameterTokens.IsDefaultOrEmpty: true } resolved] }
                         && !resolved.Ancestors().OfType<StructDeclarationSyntax>().Any(s => !s.GenericParameterTokens.IsDefaultOrEmpty):
                    return Declared(resolved.ReturnType, resolved.ReturnType.ArrayRanks, resolved);

                case InvocationExpressionSyntax { HasTypeArguments: false, Target: MemberAccessExpressionSyntax accessor } when _findsMembers && TypeOf(accessor.Target) is { Kind: Kind.Structure } receiver && IsKnown(receiver):
                    return DeclarationOf(receiver)!.Members.OfType<FunctionDeclarationSyntax>().Where(f => f.Name == accessor.Name).ToArray() is [{ GenericParameterTokens.IsDefaultOrEmpty: true } called]
                        ? receiver.Arguments is { } passed ? TypeOfMember(called.ReturnType, called.ReturnType.ArrayRanks, called, passed) : Declared(called.ReturnType, called.ReturnType.ArrayRanks, called)
                        : null;

                case InvocationExpressionSyntax { Target: GenericNameExpressionSyntax created }:
                    return Instantiate(created.Name, created.TypeArguments, expression);

                case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var name }, HasTypeArguments: false } call
                    when !_binder.CallsNonGlobalFunction(call, name) && !compilation.TypeSystem.IsKnownFunction(name, program.Tree)
                         && compilation.GetFunctionDeclarations(name, program) is [var function] && function.GenericParameterTokens.IsDefaultOrEmpty:
                    return Declared(function.ReturnType, function.ReturnType.ArrayRanks, function);
            }

            return _binder.GetEvaluatorFor(expression).Evaluate(expression) is { } evaluated ? Classify(evaluated) : null;
        }

        /// <summary>ポインターの変数 (<c>S* p</c>・<c>int[4]* p</c>・<c>Ptr&lt;S&gt; p</c> と、その別名) の指す先の型。</summary>
        private Value? PointeeOf(IdentifierExpressionSyntax pointer)
        {
            Shaderlyn.Core.Syntax.SyntaxNode? declarator = _binder.ResolveName(pointer).Candidates is [{ Declarator: { } found }] ? found : FindOutside(pointer);

            if (declarator switch
            {
                VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } => declaration.Type,
                ParameterSyntax { IsArray: false } parameter => parameter.Type,
                _ => null,
            } is not { NestedTypeTokens.IsDefaultOrEmpty: true, QualifierTokens.IsDefaultOrEmpty: true } type || IsGenericParameter(type.NameToken.Text, pointer))
            {
                return null;
            }

            if (type.IsPointer)
            {
                return type.PointerTokens.Length > 1 || type.OpenAngle is not null ? null : Pointee(type.NameToken.Text, type.PointeeRanks);
            }

            ShaderSyntaxToken[][] arguments = type.TemplateArguments.IsDefaultOrEmpty ? [] : SplitArguments(type.TemplateArguments);

            // typealias Q<T> = Ptr<T, …>;
            if (type.NameToken.Text != "Ptr" && !(arguments.Length == 1 && IsPointerAlias(type.NameToken.Text)))
            {
                return null;
            }

            return arguments is [[{ Kind: ShaderSyntaxKind.IdentifierToken } element, .. var ranks], ..] && !IsGenericParameter(element.Text, pointer) ? Pointee(element.Text, [.. ranks]) : null;

            Value? Pointee(string name, ImmutableArray<ShaderSyntaxToken> ranks)
                => ranks.IsEmpty ? Classify(name) is { Kind: Kind.Numeric or Kind.Structure } value ? value : null
                    : ranks[0].Kind == ShaderSyntaxKind.OpenBracketToken && Classify(name) is { Kind: Kind.Numeric or Kind.Structure }
                        ? ArrayOf(name, [.. ArraySizeAnalyzer.Split(ranks).Select(d => LengthOf(d, pointer) is { } length ? length.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?")])
                        : null;
        }

        /// <summary>1 つの型の仮引数を指す、ポインターの型の別名か。</summary>
        private bool IsPointerAlias(string name)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
            int at = Enumerable.Range(1, Math.Max(0, tokens.Length - 9)).FirstOrDefault(i => tokens[i].Text == name && tokens[i - 1].Text == "typealias");
            return at > 0 && tokens[at + 1].Kind == ShaderSyntaxKind.LessThanToken && tokens[at + 3].Kind == ShaderSyntaxKind.GreaterThanToken && tokens[at + 4].Kind == ShaderSyntaxKind.EqualsToken
                && tokens[at + 5].Text == "Ptr" && tokens[at + 7].Text == tokens[at + 2].Text && tokens[at + 8].Kind is ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.GreaterThanToken;
        }

        /// <summary>関数の外で宣言した変数か、囲む構造体のフィールド。1 つに特定できない場合は <see langword="null"/>。</summary>
        private VariableDeclaratorSyntax? FindOutside(IdentifierExpressionSyntax identifier)
        {
            string name = identifier.Name;

            if (compilation.UnanalyzedIdentifiers.Contains(name) || !program.EnabledSymbols.IsDefaultOrEmpty)
            {
                return null;
            }

            StructDeclarationSyntax? enclosing = identifier.FirstAncestorOrDefault<StructDeclarationSyntax>();

            if (enclosing?.Fields.SelectMany(f => f.Variables).FirstOrDefault(v => v.Name == name) is { } field)
            {
                return field;
            }

            VariableDeclaratorSyntax[] found = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>()
                .Where(v => v.Name == name && !v.Ancestors().Any(a => a is FunctionDeclarationSyntax or NamespaceDeclarationSyntax or StructDeclarationSyntax))];

            // 基底と外側の構造体のフィールドは、同じ名前の関数の外の変数より優先される。
            return found is [var only] && (enclosing is null || (enclosing.BaseType is null && !enclosing.Ancestors().OfType<StructDeclarationSyntax>().Any())) ? only : null;
        }

        private Value? DeclaredBy(Shaderlyn.Core.Syntax.SyntaxNode declarator) => declarator switch
        {
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable => Declared(declaration.Type, variable.AllArrayRanks, variable),
            ParameterSyntax parameter => Declared(parameter.Type, parameter.AllArrayRanks, parameter),
            _ => null,
        };

        /// <summary>宣言に書いた型。</summary>
        private Value? Declared(TypeSyntax type, ImmutableArray<ShaderSyntaxToken> ranks, ShaderSyntaxNode context)
        {
            if (!type.NestedTypeTokens.IsDefaultOrEmpty || !type.QualifierTokens.IsDefaultOrEmpty)
            {
                return null;
            }

            // 戻り値の型は、同じ名前の別名があると別名の型として解析されるため、書いた名前で判定する。
            if (IsGenericParameter(type.NameToken.Text, context))
            {
                string parameter = type.NameToken.Text;
                return ranks.IsDefaultOrEmpty && type.TemplateArguments.IsDefaultOrEmpty && !type.IsPointer && IsTypeParameter(parameter, context) ? new Value(Kind.Generic, parameter) : null;
            }

            if (type.IsPointer)
            {
                return ranks.IsDefaultOrEmpty ? new Value(Kind.Pointer, type.Name) : null;
            }

            if (!ranks.IsDefaultOrEmpty)
            {
                ImmutableArray<ImmutableArray<ShaderSyntaxToken>> dimensions = ArraySizeAnalyzer.Split(ranks);

                if (Classify(type.Name) is not { Kind: Kind.Numeric or Kind.Enumeration or Kind.Structure } && !SlangDeclarationFormAnalyzer.IsResourceName(type.Name))
                {
                    return null;
                }

                long?[] lengths = [.. dimensions.Select(d => LengthOf(d, context))];

                if (dimensions is [{ Length: 2 }] && context is VariableDeclaratorSyntax { Initializer: InitializerListExpressionSyntax list })
                {
                    lengths[0] = CountElements(type.Name, list);
                }

                return ArrayOf(type.Name, [.. lengths.Select(l => l is { } known ? known.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?")]);
            }

            // 定数バッファの値は、中の構造体の値として使用できる。
            if (type.Name is "ConstantBuffer" or "ParameterBlock")
            {
                return type.TemplateArguments is [var content] && !IsGenericParameter(content.Text, context) && Structure(content.Text) is not null ? new Value(Kind.Structure, content.Text) : null;
            }

            if (!type.TemplateArguments.IsDefaultOrEmpty && _structures[type.Name].ToArray() is [{ Keyword.Text: "interface", GenericParameterTokens: { IsDefaultOrEmpty: false } parameters }])
            {
                // 省略できる型引数がある場合は、書いた型引数だけでは比較できない。
                return !parameters.Any(t => t.Kind == ShaderSyntaxKind.EqualsToken) && ArgumentsOf(type.TemplateArguments, context) is { } arguments ? new Value(Kind.Interface, type.Name) { TypeArguments = arguments } : null;
            }

            if ((!type.TemplateArguments.IsDefaultOrEmpty || (_findsMembers && _structures[type.Name].Any(s => !s.GenericParameterTokens.IsDefaultOrEmpty))) && _structures.Contains(type.Name))
            {
                return Instantiate(type.Name, type.TemplateArguments, context);
            }

            if (type.Name == "Tuple" && !_structures.Contains("Tuple"))
            {
                return type.TemplateArguments.IsDefaultOrEmpty || type.TemplateArguments.Any(t => t.Text is "expand" or "each") ? null
                    : new Value(Kind.Tuple, ArgumentsOf(type.TemplateArguments, context) ?? "?");
            }

            return type.Name == "Optional"
                ? type.TemplateArguments is [var element] && !IsGenericParameter(element.Text, context) ? new Value(Kind.Optional, element.Text) : null
                // 配列の別名 (typedef int A[2];) は、次元を取得できないため対象から除く。
                : type.AliasOf is not null && ShapeOf(type.Name) is { Kind: ShaderNumericKind.Scalar } ? null
                : Classify(type.Name);
        }

        private Value? Classify(string name)
            => name.IndexOf('<', StringComparison.Ordinal) is > 0 and var open ? ClassifyGeneric(name[..open], name[(open + 1)..^1])
                : IsNumeric(name) ? new Value(Kind.Numeric, name)
                : _binder.TryGetEnum(name, out _) ? new Value(Kind.Enumeration, name)
                : Structure(name) is not null ? new Value(Kind.Structure, name)
                : name is "String" or "string" ? new Value(Kind.Text, "String")
                : name is "BFloat16" or "FloatE4M3" or "FloatE5M2" && !_structures.Contains(name) ? new Value(Kind.Packed, name)
                : null;

        /// <summary>型引数の文字列 (<c>G&lt;A&gt;</c> の <c>A</c>) を当てはめた、ジェネリックの構造体。</summary>
        private Value? ClassifyGeneric(string name, string arguments)
        {
            if (_structures[name].ToArray() is not [{ Keyword.Text: "struct", GenericParameterTokens: { IsDefaultOrEmpty: false } parameters }])
            {
                return null;
            }

            ShaderSyntaxToken[][] names = SplitParameters(parameters);
            List<string> values = [string.Empty];
            int depth = 0;

            foreach (char c in arguments)
            {
                depth += c switch { '<' => 1, '>' => -1, _ => 0 };

                if (c == ',' && depth == 0)
                {
                    values.Add(string.Empty);
                }
                else
                {
                    values[^1] += c;
                }
            }

            return names.Length == values.Count && names.All(n => n[0].Text != "let") && values.All(v => Classify(v) is not null)
                ? new Value(Kind.Structure, name) { Arguments = names.Zip(values).ToImmutableDictionary(n => n.First[0].Text, n => n.Second) }
                : null;
        }

        private bool IsNumeric(string name) => compilation.TypeSystem.TryDescribeNumeric(name, out _);

        private ShaderNumericShape? ShapeOf(string name) => compilation.TypeSystem.TryDescribeNumeric(name, out ShaderNumericShape shape) ? shape : null;

        private StructDeclarationSyntax? Structure(string name)
            => _structures[name].ToArray() is [{ Keyword.Text: "struct" } structure] && structure.GenericParameterTokens.IsDefaultOrEmpty ? structure : null;

        /// <summary>宣言だけから変換を決められる構造体か (初期化関数・extension・暗黙の変換を持たない)。</summary>
        private bool IsClosed(string name)
            => !_declaresConversions && !_openTypes.Contains(name) && Structure(name) is { } structure && !structure.Members.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == "__init");

        /// <summary>値ではなく型を受け取る、型を固定する制約 (<c>where T == int</c>) が存在しないジェネリックの仮引数か。</summary>
        /// <remarks><c>__EnumType</c> などの制約がある型は、変換できる場合があるため対象から除く。</remarks>
        private bool IsTypeParameter(string name, ShaderSyntaxNode context)
            => !_equalityConstraints && GenericParameterOf(name, context) is [{ Kind: ShaderSyntaxKind.IdentifierToken }, .. var rest]
               && rest is [] or [{ Kind: ShaderSyntaxKind.ColonToken or ShaderSyntaxKind.EqualsToken }, ..]
               && !(rest is [{ Kind: ShaderSyntaxKind.ColonToken }, { Text: ['_', '_', ..] constraint }, ..] && !constraint.StartsWith("__Builtin", StringComparison.Ordinal));

        /// <summary>制約が存在しないか、添字を宣言しない組み込みのインターフェイスだけの型の仮引数か。</summary>
        private bool LacksSubscript(ShaderSyntaxNode context, string name)
            => !_usesWhere && GenericParameterOf(name, context) is [_]
                or [_, { Kind: ShaderSyntaxKind.ColonToken }, { Text: "IArithmetic" or "IInteger" or "IFloat" or "IComparable" or "IDefaultInitializable" or "__BuiltinArithmeticType" or "__BuiltinIntegerType" or "__BuiltinFloatingPointType" }];

        /// <summary>位置を囲む宣言のうち最も内側の、その名前のジェネリックの仮引数のトークン。名前から始まる。存在しない場合は <see langword="null"/>。</summary>
        private static ShaderSyntaxToken[]? GenericParameterOf(string name, ShaderSyntaxNode context)
        {
            foreach (Shaderlyn.Core.Syntax.SyntaxNode node in context.Ancestors().Prepend(context))
            {
                ImmutableArray<ShaderSyntaxToken> tokens = node switch
                {
                    FunctionDeclarationSyntax function => function.GenericParameterTokens,
                    StructDeclarationSyntax structure => structure.GenericParameterTokens,
                    _ => [],
                };

                if (!tokens.IsDefaultOrEmpty && SplitParameters(tokens).FirstOrDefault(p => p is [var first, ..] && first.Text == name && !(p.Length > 1 && p[1].Kind == ShaderSyntaxKind.IdentifierToken)) is { } found)
                {
                    return found;
                }
            }

            return null;
        }

        /// <summary><c>&lt;…&gt;</c> の中を、入れ子の外側のカンマで区切る。先頭の <c>let</c>・<c>typename</c>・<c>each</c> は除く。</summary>
        private static ShaderSyntaxToken[][] SplitParameters(ImmutableArray<ShaderSyntaxToken> tokens)
        {
            ImmutableArray<ShaderSyntaxToken> inner = tokens is [{ Kind: ShaderSyntaxKind.LessThanToken }, .., { Kind: ShaderSyntaxKind.GreaterThanToken }] ? tokens[1..^1] : tokens;
            return [.. SplitArguments(inner).Select(p => p is [{ Text: "typename" or "each" }, ..] ? p[1..] : p)];
        }

        private static bool IsGenericParameter(string name, ShaderSyntaxNode context)
            => context.Ancestors().Prepend(context).Any(a => (a switch
            {
                FunctionDeclarationSyntax function => function.GenericParameterTokens,
                StructDeclarationSyntax structure => structure.GenericParameterTokens,
                _ => [],
            }) is { IsDefaultOrEmpty: false } tokens && SplitParameters(tokens).Any(p => p.TakeWhile(t => t.Kind is not (ShaderSyntaxKind.ColonToken or ShaderSyntaxKind.EqualsToken)).LastOrDefault()?.Text == name));
    }
}
