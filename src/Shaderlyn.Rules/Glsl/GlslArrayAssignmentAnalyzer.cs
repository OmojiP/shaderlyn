using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Glsl;

/// <summary>GLSL の配列と構造体を、同じ型の変数と戻り値だけに渡していることを検査する (CF0410・CF0411)。</summary>
/// <remarks>
/// glslang 16.6.0 の <c>addConversion</c> に基づく。配列と構造体には、暗黙の変換が存在しない。
/// 代入は同じサイズを要求し、サイズ未指定の配列も拒否する。
/// 初期化では省略した外側のサイズを値から得られる。
/// スカラー・ベクトル・行列どうしの変換は <see cref="ValueConversionAnalyzer"/> が検査する。
/// </remarks>
internal sealed class GlslArrayAssignmentAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>大きさを書かない次元。</summary>
    private const int Unsized = -1;

    /// <summary>名前から宣言の初期化子をたどる深さの上限。</summary>
    private const int MaxDepth = 4;

    /// <inheritdoc/>
    protected override bool AnalyzesGlsl => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.ValueNotConvertible, HlslRuleDescriptors.ReturnNotConvertible, GlslRuleDescriptors.WrongOperandTypes];

    /// <summary>式の型。配列でない場合は、<c>Dimensions</c> が空になる。</summary>
    /// <param name="Element">要素の型の名前。分からなければ <see langword="null"/>。</param>
    /// <param name="Dimensions">外側からの各次元の大きさ。<see cref="Unsized"/> は大きさを書かない次元、<see langword="null"/> は分からない次元。</param>
    /// <param name="IsList">波括弧の初期化子か。外側の次元だけが分かる。</param>
    private sealed record ArrayShape(string? Element, int?[] Dimensions, bool IsList = false)
    {
        public override string ToString()
            => IsList
                ? $"要素が {Dimensions[0]} 個の初期化子"
                : Element + string.Concat(Dimensions.Select(d => d switch { Unsized => "[]", null => "[…]", _ => $"[{d}]" }));
    }

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsGlsl)
        {
            return;
        }

        HashSet<(string? File, int Start, string Message)> reported = [];
        Dictionary<AnalyzedProgram, GlslRequirements?> requirements = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not (AssignmentExpressionSyntax { OperatorToken.Text: "=" } or VariableDeclaratorSyntax { Initializer: not null } or ReturnStatementSyntax { Expression: not null }
                or ConditionalExpressionSyntax or BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsEqualsToken or ShaderSyntaxKind.ExclamationEqualsToken } or InvocationExpressionSyntax))
            {
                continue;
            }

            if (!requirements.TryGetValue(program, out GlslRequirements? requirement))
            {
                requirement = requirements[program] = GlslRequirements.Create(context, compilation, program, reported);
            }

            if (requirement is null)
            {
                continue;
            }

            Scope scope = new(compilation, program, compilation.GetExpressionTypeBinder(program));

            switch (node)
            {
                case AssignmentExpressionSyntax assignment
                    when ShapeOf(scope, assignment.Left, 0) is { IsList: false } target
                         && ShapeOf(scope, assignment.Right, 0) is { } value
                         && Mismatches(scope, target, value, initializing: false):
                    Report(requirement, assignment.OperatorToken, target, value);
                    break;

                case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration, Initializer: { } initializer } variable
                    when DeclaredShape(scope, declaration, variable) is { } target
                         && ShapeOf(scope, initializer, 0) is { } value
                         && Mismatches(scope, target, value, initializing: true):
                    Report(requirement, variable.EqualsToken ?? variable.NameToken, target, value);
                    break;

                case ReturnStatementSyntax { Expression: { } returned } statement
                    when statement.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function
                         && Shape(scope, function.ReturnType.Name, function.ReturnType.ArrayRanks) is { } target && !target.Dimensions.Contains(Unsized)
                         && ShapeOf(scope, returned, 0) is { IsList: false } value
                         && Mismatches(scope, target, value, initializing: false):
                    requirement.Report(HlslRuleDescriptors.ReturnNotConvertible, statement.Keyword, function.Name, target.ToString(), $"{value} を返しています", string.Empty);
                    break;

                // 大きさや要素の型が違う配列の比較は、GlslArrayValueAnalyzer が検査する。
                case BinaryExpressionSyntax compared
                    when ShapeOf(scope, compared.Left, 0) is { IsList: false } left && ShapeOf(scope, compared.Right, 0) is { IsList: false } right
                         && left.Dimensions.Length * right.Dimensions.Length == 0 && Mismatches(scope, left, right, initializing: false):
                    requirement.Report(GlslRuleDescriptors.WrongOperandTypes, compared.OperatorToken, $"演算子 '{compared.OperatorToken.Text}' は、{left} と {right} の組に使用できません。");
                    break;

                case ConditionalExpressionSyntax conditional
                    when ShapeOf(scope, conditional.WhenTrue, 0) is { IsList: false } whenTrue && ShapeOf(scope, conditional.WhenFalse, 0) is { IsList: false } whenFalse
                         && Mismatches(scope, whenTrue, whenFalse, initializing: false):
                    requirement.Report(GlslRuleDescriptors.WrongOperandTypes, conditional.ColonToken, $"?: の 2 つの値の型が一致しません ({whenTrue} と {whenFalse})。");
                    break;

                case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax type } constructor when scope.StructureOf(type.Name) is { } structure:
                    CheckConstructor(requirement, scope, type, structure, [.. constructor.ArgumentExpressions]);
                    break;

                default:
                    break;
            }
        }
    }

    /// <summary>構造体のコンストラクターの引数が、メンバーと 1 つずつ対応し、メンバーの型に変換できることを検査する。</summary>
    private static void CheckConstructor(GlslRequirements requirement, Scope scope, IdentifierExpressionSyntax type, StructDeclarationSyntax structure, ExpressionSyntax[] arguments)
    {
        (VariableDeclarationSyntax Declaration, VariableDeclaratorSyntax Member)[] members = [.. structure.Fields.SelectMany(f => f.Variables.Select(v => (f, v)))];

        if (members.Length != arguments.Length)
        {
            requirement.Report(HlslRuleDescriptors.ValueNotConvertible, type.Identifier, $"{type.Name} ({members.Length} 個のメンバー)", $"{arguments.Length} 個の引数", string.Empty);
            return;
        }

        foreach (((VariableDeclarationSyntax declaration, VariableDeclaratorSyntax member), ExpressionSyntax argument) in members.Zip(arguments))
        {
            if (DeclaredShape(scope, declaration, member) is { } target && !target.Dimensions.Contains(Unsized) && ShapeOf(scope, argument, 0) is { IsList: false } value
                && (Mismatches(scope, target, value, initializing: false)
                    || (target.Dimensions.Length + value.Dimensions.Length == 0 && !scope.IsStruct(target.Element!) && !ValueConversionAnalyzer.IsConvertibleAt(scope.Binder, value.Element, target.Element, argument))))
            {
                requirement.Report(HlslRuleDescriptors.ValueNotConvertible, argument.DescendantTokens().First(), target.ToString(), value.ToString(), $"{type.Name} のメンバー '{member.Name}' に渡す値です。");
            }
        }
    }

    private static void Report(GlslRequirements requirement, ShaderSyntaxToken at, ArrayShape target, ArrayShape value)
        => requirement.Report(HlslRuleDescriptors.ValueNotConvertible, at, target.ToString(), value.ToString(), target.Dimensions.Length > 0 && value.Dimensions.Length > 0 ? "配列は、要素の型と大きさが同じでなければ代入できません。" : string.Empty);

    /// <summary>値の型が、代入先の型と一致しないか。不明の次元は比較しない。</summary>
    private static bool Mismatches(Scope scope, ArrayShape target, ArrayShape value, bool initializing)
    {
        if (value.IsList)
        {
            return target.Dimensions is [> 0 and int size, ..] && size != value.Dimensions[0];
        }

        bool isSameElement = target.Element == value.Element || GlslBuiltinCallAnalyzer.SameType(scope.Types, target.Element!, value.Element!);

        // 配列でも構造体でもない値の変換は、ここでは扱わない。
        if (target.Dimensions.Length + value.Dimensions.Length == 0)
        {
            return !isSameElement && (scope.IsStruct(target.Element!) || scope.IsStruct(value.Element!));
        }

        if (target.Dimensions.Length != value.Dimensions.Length || !isSameElement)
        {
            return true;
        }

        for (int i = 0; i < target.Dimensions.Length; i++)
        {
            // 初期化では、外側の大きさを省けば値の大きさになる。
            if (initializing && i == 0 && target.Dimensions[0] == Unsized)
            {
                continue;
            }

            if (target.Dimensions[i] is { } expected && value.Dimensions[i] is { } actual && expected != actual)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>式の型。不明の場合は <see langword="null"/>。</summary>
    private static ArrayShape? ShapeOf(Scope scope, ExpressionSyntax expression, int depth)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return ShapeOf(scope, parenthesized.Expression, depth);

            case IdentifierExpressionSyntax identifier:
                NameResolution resolution = scope.Binder.ResolveName(identifier);

                if (resolution.Kind is not (DeclaredNameKind.Local or DeclaredNameKind.Global) || resolution.Candidates.IsEmpty)
                {
                    return null;
                }

                ArrayShape?[] shapes = [.. resolution.Candidates.Select(c => c.Declarator switch
                {
                    VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable => ResolvedShape(scope, declaration, variable, depth),
                    ParameterSyntax parameter => Shape(scope, parameter.Type.Name, [.. parameter.ArrayRankTokens, .. parameter.Type.ArrayRanks]),
                    _ => null,
                })];

                return shapes.All(s => s is not null && s.Element == shapes[0]!.Element && s.Dimensions.SequenceEqual(shapes[0]!.Dimensions))
                    ? shapes[0]
                    : null;

            case InvocationExpressionSyntax { Target: ArrayTypeExpressionSyntax type } invocation
                when Shape(scope, type.ElementType.Name, type.ArrayRanks) is { } constructed:
                int count = invocation.ArgumentExpressions.Count();

                if (constructed.Dimensions[0] == Unsized)
                {
                    constructed.Dimensions[0] = count;
                }

                return constructed.Dimensions.Skip(1).Any(d => d == Unsized) ? null : constructed;

            case InitializerListExpressionSyntax list:
                return new ArrayShape(null, [list.Elements.Count(e => e.Node is not null)], IsList: true);

            case ConditionalExpressionSyntax conditional:
                return ShapeOf(scope, conditional.WhenTrue, depth) is { IsList: false } first && ShapeOf(scope, conditional.WhenFalse, depth) is { IsList: false } second
                       && !Mismatches(scope, first, second, initializing: false) ? first : null;

            case AssignmentExpressionSyntax assignment:
                return ShapeOf(scope, assignment.Left, depth);

            case ElementAccessExpressionSyntax element when ShapeOf(scope, element.Target, depth) is { Dimensions.Length: > 0 } array:
                return array with { Dimensions = array.Dimensions[1..] };

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member
                when ShapeOf(scope, member.Target, depth) is { Dimensions.Length: 0, Element: { } owner } && scope.StructureOf(owner) is { } structure:
                return structure.Fields.SelectMany(f => f.Variables).FirstOrDefault(v => v.Name == member.Name) is { Parent: VariableDeclarationSyntax holder } field
                    ? DeclaredShape(scope, holder, field) : null;

            case InvocationExpressionSyntax { TargetName: { } name } when scope.IsStruct(name):
                return new ArrayShape(name, []);

            case InvocationExpressionSyntax { TargetName: { } name } when scope.Compilation.GetFunctionDeclarations(name, scope.Program) is { IsEmpty: false } functions:
                ArrayShape?[] results = [.. functions.Select(f => Shape(scope, f.ReturnType.Name, f.ReturnType.ArrayRanks))];

                return results.All(r => r is not null && r.Element == results[0]!.Element && r.Dimensions.SequenceEqual(results[0]!.Dimensions)) ? results[0] : null;

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member when scope.BlockOf(member.Target) is { } block:
                return block.Fields.SelectMany(f => f.Variables).FirstOrDefault(v => v.Name == member.Name) is { Parent: VariableDeclarationSyntax owned } held
                    ? DeclaredShape(scope, owned, held) : null;

            // 組み込みのブロックのメンバーなど、型が不明の場合。
            case MemberAccessExpressionSyntax { Target: var target } when ShapeOf(scope, target, depth) is not { Dimensions.Length: 0 } || scope.IsStruct(ShapeOf(scope, target, depth)!.Element!):
            case ElementAccessExpressionSyntax { Target: var indexed } when ShapeOf(scope, indexed, depth) is not { Dimensions.Length: 0 }:
                return null;

            // 演算と組み込み関数の結果は、配列にならない。
            default:
                return scope.Binder.GetEvaluatorFor(expression).Evaluate(expression) is { } result ? Shape(scope, result, []) : null;
        }
    }

    /// <summary>名前の宣言の配列の型。外側の大きさを省いた宣言は、初期化子の大きさにする。</summary>
    /// <remarks>ジオメトリシェーダーなどの入出力の配列は、大きさを <c>layout</c> の指定で決めるため、不明として扱う。</remarks>
    private static ArrayShape? ResolvedShape(Scope scope, VariableDeclarationSyntax declaration, VariableDeclaratorSyntax variable, int depth)
    {
        if (DeclaredShape(scope, declaration, variable) is not { } shape)
        {
            return null;
        }

        if (shape.Dimensions is [Unsized, ..] && variable.Initializer is { } initializer)
        {
            if (depth >= MaxDepth || ShapeOf(scope, initializer, depth + 1) is not { Dimensions: [{ } size, ..] })
            {
                return null;
            }

            shape.Dimensions[0] = size;
        }
        else if (shape.Dimensions is [Unsized, ..] && (declaration.HasModifier("in") || declaration.HasModifier("out")))
        {
            shape.Dimensions[0] = null;
        }

        return shape;
    }

    /// <summary>宣言の配列の型。変数の名前の後ろの次元が外側、型の側 (<c>float[3] a</c>) の次元が内側になる。</summary>
    private static ArrayShape? DeclaredShape(Scope scope, VariableDeclarationSyntax declaration, VariableDeclaratorSyntax variable)
        => Shape(scope, declaration.Type.Name, [.. variable.ArrayRankTokens, .. declaration.Type.ArrayRanks]);

    /// <summary>要素の型と角括弧の並びから型を作る。型引数を持つ型 (<c>coopmat</c>) の場合は <see langword="null"/>。</summary>
    private static ArrayShape? Shape(Scope scope, string element, ImmutableArray<ShaderSyntaxToken> ranks)
    {
        List<int?> dimensions = [];

        for (int i = 0; i < ranks.Length; i++)
        {
            if (ranks[i].Kind != ShaderSyntaxKind.OpenBracketToken)
            {
                continue;
            }

            int close = i + 1;
            int depth = 0;

            while (close < ranks.Length && (ranks[close].Kind != ShaderSyntaxKind.CloseBracketToken || depth > 0))
            {
                depth += ranks[close].Kind switch
                {
                    ShaderSyntaxKind.OpenBracketToken => 1,
                    ShaderSyntaxKind.CloseBracketToken => -1,
                    _ => 0,
                };
                close++;
            }

            dimensions.Add(
                close == i + 1 ? Unsized
                : scope.Evaluate(ranks[(i + 1)..close]) is > 0 and <= int.MaxValue and { } size ? (int)size
                : null);
            i = close;
        }

        return element.Contains('<', StringComparison.Ordinal) || element.StartsWith("coop", StringComparison.Ordinal) ? null : new ArrayShape(element, [.. dimensions]);
    }

    /// <summary>1 つの構成の、宣言と定数。</summary>
    private sealed class Scope(ShaderCompilation compilation, AnalyzedProgram program, ExpressionTypeBinder binder)
    {
        private readonly GlslConstantEvaluator _constants = new(binder);

        public ShaderCompilation Compilation => compilation;

        public AnalyzedProgram Program => program;

        public ExpressionTypeBinder Binder => binder;

        public GlslTypeSystem Types { get; } = (GlslTypeSystem)compilation.TypeSystem.ForTree(program.Tree);

        public StructDeclarationSyntax? StructureOf(string name)
            => program.Structs.Where(s => s.Name == name && s.Keyword.Text == "struct").ToArray() is [{ } only] ? only : null;

        /// <summary>インスタンスの名前を持つブロック (<c>buffer B { … } b;</c>) の、値を参照する式か。</summary>
        public StructDeclarationSyntax? BlockOf(ExpressionSyntax instance)
        {
            int indices = 0;

            for (; instance is ElementAccessExpressionSyntax element; indices++)
            {
                instance = element.Target;
            }

            return instance is IdentifierExpressionSyntax name && binder.ResolveName(name).Kind is not DeclaredNameKind.Local
                   && program.Tree.Root.Declarations.OfType<StructDeclarationSyntax>().Where(b => b.Keyword.Text != "struct")
                       .SelectMany(b => b.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>().Where(v => v.Name == name.Name).Select(v => (Block: b, Variable: v))).ToArray() is [{ } only]
                   && only.Variable.ArrayRankTokens.Count(t => t.Kind == ShaderSyntaxKind.OpenBracketToken) == indices ? only.Block : null;
        }

        public bool IsStruct(string name) => StructureOf(name) is not null;

        /// <summary>配列の大きさ。特殊化定数の場合は <see langword="null"/>。</summary>
        public long? Evaluate(ImmutableArray<ShaderSyntaxToken> size) => GlslLayoutQualifier.Evaluate(size, Resolve)?.Integer;

        private GlslConstant? Resolve(ShaderSyntaxToken token)
            => program.Tree.Root.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Where(v => v.Name == token.Text).ToArray()
                   is [{ Initializer: { } value, Parent: VariableDeclarationSyntax declaration }] && declaration.HasModifier("const") && !declaration.HasModifier("layout")
                ? _constants.Evaluate(value) : null;
    }
}
