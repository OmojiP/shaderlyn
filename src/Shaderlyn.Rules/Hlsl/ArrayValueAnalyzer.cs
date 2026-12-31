using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>配列の値の誤った使用と、添字を使用できない値への添字を報告する (HL0507)。</summary>
/// <remarks>規則は DXC 1.10 と FXC 10.1 の実測に基づく。型か要素の数を特定できない場合は報告しない。</remarks>
internal sealed class ArrayValueAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.InvalidArrayValue];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();
        Dictionary<AnalyzedProgram, HlslAggregateTypes> typesOf = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (program.Tree.Language is not HlslLanguageOptions language || !compilation.IsReportable(node))
            {
                continue;
            }

            if (!typesOf.TryGetValue(program, out HlslAggregateTypes? types))
            {
                typesOf.Add(program, types = new HlslAggregateTypes(compilation, program));
            }

            foreach ((SymbolCondition assumed, (ShaderSyntaxNode place, string message)) in types.Find(node, () => Find(compilation, program, types, HlslCompilerSets.Of(language), node)))
            {
                if (place.FirstToken?.GetLocation() is not { } location || (assumed.IsAlways && reported.Contains(location)))
                {
                    continue;
                }

                if (!assumed.IsAlways || conditions.GetCopyCondition(place) is not null)
                {
                    reported.AddConditional(
                        program, place, assumed, HlslRuleDescriptors.InvalidArrayValue, location, message, when => [ConditionalReports.Describe(when) + message]);
                    continue;
                }

                reported.Add(location);
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.InvalidArrayValue, location, message));
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    private static IEnumerable<(ShaderSyntaxNode Place, string Message)> Find(
        ShaderCompilation compilation, AnalyzedProgram program, HlslAggregateTypes types, HlslCompilerSet compilers, ShaderSyntaxNode node)
    {
        switch (node)
        {
            case VariableDeclarationSyntax declaration:
                return declaration.Variables
                    .Where(v => v.Initializer is not null)
                    .Select(v => Conversion(types, v.Initializer!, types.Declared(declaration.Type.Name, v.AllArrayRanks)))
                    .OfType<(ShaderSyntaxNode, string)>();

            case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assignment:
                return types.TypeOf(assignment.Left) is { } target ? One(Conversion(types, assignment.Right, target)) : [];

            case AssignmentExpressionSyntax compound:
                return One(Operator(types, compound.OperatorToken, [compound.Left, compound.Right], string.Empty));

            case ReturnStatementSyntax { Expression: { } value } when node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function:
                return One(Conversion(types, value, types.Declared(function.ReturnType.Name, function.ReturnType.ArrayRanks)));

            case BinaryExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.CommaToken } binary:
                return One(Operator(types, binary.OperatorToken, [binary.Left, binary.Right], string.Empty));

            case PrefixUnaryExpressionSyntax unary:
                return One(Unary(types, unary.OperatorToken, unary.Operand, compilers));

            case PostfixUnaryExpressionSyntax postfix:
                return One(Unary(types, postfix.OperatorToken, postfix.Operand, compilers));

            case ConditionalExpressionSyntax conditional:
                return new[] { conditional.Condition, conditional.WhenTrue, conditional.WhenFalse }
                    .Where(e => types.TypeOf(e) is { IsArray: true } type && types.IsAggregate(type))
                    .Take(1)
                    .Select(e => ((ShaderSyntaxNode)e, $"条件演算子 (?:) に配列 ({types.TypeOf(e)}) は使用できません。要素を指定してください。"));

            // .Length は、FXC と HLSL 2016 以前の DXC が受け付ける。
            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Name: "Length" } count when types.TypeOf(count.Target) is { IsArray: true }:
                return compilers.HasFlag(HlslCompilerSet.Dxc)
                       && !((HlslLanguageOptions)program.Tree.Language).Dialects.Any(d => d.Compiler == HlslCompiler.Dxc && d.LanguageVersion == HlslLanguageVersion.Hlsl2016)
                    ? [(count.Target, $"配列の .Length は、HLSL 2017 以降では使用できません。要素の数を定数で書いてください。{HlslCompilerSet.Dxc.Suffix(compilers)}")]
                    : [];

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member
                when types.TypeOf(member.Target) is { IsArray: true } array && types.IsAggregate(array):
                return [(member.Target, $"配列 ({array}) にメンバー '{member.Name}' は存在しません。[ ] で要素を指定してください。")];

            case ElementAccessExpressionSyntax element
                when types.TypeOf(element.Target) is { IsArray: false } type
                    && compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape)
                    && shape.Kind == ShaderNumericKind.Scalar:
                return [(element.Target, $"{type} の値に [ ] は使用できません。使用できるのは、配列・ベクトル・行列・バッファーなどの値です。")];

            case ElementAccessExpressionSyntax element
                when types.TypeOf(element.Target) is { IsArray: false } type
                    && types.IsAggregate(type)
                    && program.Structs.Where(s => s.Name == type.Name).ToArray() is [{ BaseType: null } structure]
                    && !structure.Members.OfType<FunctionDeclarationSyntax>().Any(f => !f.OperatorTokens.IsDefaultOrEmpty):
                return [(element.Target, $"構造体 ({type}) の値に [ ] は使用できません。メンバーを指定してください。")];

            case InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } invocation:
                return Arguments(compilation, program, types, invocation, name);

            default:
                return [];
        }
    }

    private static IEnumerable<(ShaderSyntaxNode Place, string Message)> One((ShaderSyntaxNode Place, string Message)? found)
        => found is { } value ? [value] : [];

    /// <summary>配列が関わる暗黙の変換ができなければ、報告する内容を返す。</summary>
    private static (ShaderSyntaxNode Place, string Message)? Conversion(HlslAggregateTypes types, ExpressionSyntax value, HlslValueType target)
    {
        if (value is InitializerListExpressionSyntax
            || types.TypeOf(value) is not { } source
            || !(source.IsArray || target.IsArray)
            || types.IsConvertible(source, target) is not false)
        {
            return null;
        }

        return (value, $"{source} の値を {target} へ変換できません。{Reason(source, target)}");
    }

    private static string Reason(HlslValueType source, HlslValueType target)
        => source.IsArray && target.IsArray
            ? "配列どうしで代入できるのは、要素の型と要素の総数が一致する場合だけです。"
            : source.IsArray
                ? "配列の要素を指定してください。"
                : "配列の要素ごとに代入してください。";

    private static (ShaderSyntaxNode Place, string Message)? Unary(
        HlslAggregateTypes types, ShaderSyntaxToken operatorToken, ExpressionSyntax operand, HlslCompilerSet compilers)
    {
        // 配列の増減は、FXC が受け付ける。
        if (operatorToken.Text is not ("++" or "--"))
        {
            return Operator(types, operatorToken, [operand], string.Empty);
        }

        return compilers.HasFlag(HlslCompilerSet.Dxc)
            ? Operator(types, operatorToken, [operand], HlslCompilerSet.Dxc.Suffix(compilers))
            : null;
    }

    private static (ShaderSyntaxNode Place, string Message)? Operator(
        HlslAggregateTypes types, ShaderSyntaxToken operatorToken, ExpressionSyntax[] operands, string suffix)
    {
        HlslValueType?[] found = [.. operands.Select(types.TypeOf)];

        // 構造体の演算子は多重定義できる。型を特定できない被演算子も、構造体の可能性がある。
        if (found.Any(t => t is not { } type || (!type.IsArray && types.IsAggregate(type))))
        {
            return null;
        }

        int index = Array.FindIndex(found, t => t is { IsArray: true } type && types.IsAggregate(type));

        return index < 0
            ? null
            : (operands[index], $"配列 ({found[index]}) に演算子 '{operatorToken.Text}' は使用できません。要素ごとに計算してください。{suffix}");
    }

    /// <summary>関数の実引数のうち、配列が関わる変換ができないものを返す。</summary>
    private static IEnumerable<(ShaderSyntaxNode Place, string Message)> Arguments(
        ShaderCompilation compilation, AnalyzedProgram program, HlslAggregateTypes types, InvocationExpressionSyntax invocation, string name)
    {
        if (compilation.MayLackOverloadsOf(name, invocation)
            || compilation.GetExpressionTypeBinder(program).CallsNonGlobalFunction(invocation, name))
        {
            yield break;
        }

        ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];
        ImmutableArray<FunctionDeclarationSyntax> declarations = compilation.GetFunctionDeclarations(name, program);
        bool intrinsic = compilation.TypeSystem.IsKnownFunction(name, program.Tree);

        if (declarations.IsEmpty)
        {
            // __builtin で始まる関数には、配列を受け取るものがある。
            if (!intrinsic || name == "sizeof" || name.StartsWith("__", StringComparison.Ordinal))
            {
                yield break;
            }

            for (int i = 0; i < arguments.Length; i++)
            {
                if (types.TypeOf(arguments[i]) is { IsArray: true } array && types.IsAggregate(array))
                {
                    yield return (arguments[i], $"組み込み関数 '{name}' の第 {i + 1} 引数に、配列 ({array}) は指定できません。配列の要素を指定してください。");
                    yield break;
                }
            }

            yield break;
        }

        if (intrinsic)
        {
            yield break;
        }

        ParameterSyntax[][] candidates =
        [
            .. declarations.Select(d => d.ParameterList.ToArray())
                .Where(p => p.Length >= arguments.Length && p.Skip(arguments.Length).All(x => x.DefaultValue is not null)),
        ];

        if (candidates.Length == 0)
        {
            yield break;
        }

        // どの多重定義も受け取れない実引数だけを報告する。
        for (int i = 0; i < arguments.Length; i++)
        {
            int index = i;
            HlslValueType[] targets = [.. candidates.Select(p => types.Declared(p[index].Type.Name, p[index].AllArrayRanks))];

            if (types.TypeOf(arguments[i]) is { } source
                && source.IsArray

                // 配列の仮引数の不一致は CF0405 が報告する。
                && !targets.All(t => t.IsArray)
                && targets.All(t => types.IsConvertible(source, t) is false))
            {
                yield return (arguments[i], $"関数 '{name}' の第 {i + 1} 引数に、{source} の値は指定できません (仮引数は {targets[0]})。{Reason(source, targets[0])}");
                yield break;
            }
        }
    }
}
