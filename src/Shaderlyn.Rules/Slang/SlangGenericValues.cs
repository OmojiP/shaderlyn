using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>ジェネリックの関数と構造体に渡された型引数の値を、エントリポイントからの呼び出しをたどって求める。</summary>
internal sealed class SlangGenericValues(ShaderCompilation compilation, AnalyzedProgram program, SlangExecutedCode executed)
{
    /// <summary>1 つの関数について求める、値の組の上限。</summary>
    private const int MaxInstances = 64;

    private readonly HlslConstantEvaluator _constants = new(compilation, program, new HlslAggregateTypes(compilation, program));
    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
    private readonly Dictionary<FunctionDeclarationSyntax, IReadOnlyList<ImmutableDictionary<string, double>>> _instances = [];

    /// <summary>ノードを含む関数か構造体が、ジェネリックの仮引数を持つか。</summary>
    public bool IsGeneric(ShaderSyntaxNode node)
        => HlslConstantEvaluator.FunctionOf(node) is { } function && NamesOf(function).Any();

    /// <summary>ノードを含む関数が呼び出される場合の、型引数の値の組。値を特定できない型引数は含めない。</summary>
    public IReadOnlyList<ImmutableDictionary<string, double>> Of(ShaderSyntaxNode node)
        => HlslConstantEvaluator.FunctionOf(node) is { } function ? OfFunction(function) : [];

    /// <summary>型引数の値を仮定して、式の値を求める。</summary>
    public HlslConstant? Evaluate(ExpressionSyntax expression, ImmutableDictionary<string, double> values)
    {
        _constants.AssumedNames = values;
        HlslConstant? result = _constants.Evaluate(expression);
        _constants.AssumedNames = ImmutableDictionary<string, double>.Empty;
        return result;
    }

    private IReadOnlyList<ImmutableDictionary<string, double>> OfFunction(FunctionDeclarationSyntax function)
    {
        if (!NamesOf(function).Any())
        {
            return [ImmutableDictionary<string, double>.Empty];
        }

        if (_instances.TryGetValue(function, out IReadOnlyList<ImmutableDictionary<string, double>>? known))
        {
            return known;
        }

        // 循環する呼び出しは、循環の外から渡された値だけを使用する。
        _instances[function] = [];
        List<ImmutableDictionary<string, double>> found = [];

        foreach (InvocationExpressionSyntax call in executed.CallsTo(function))
        {
            foreach (ImmutableDictionary<string, double> outer in Of(call))
            {
                ImmutableDictionary<string, double>.Builder values = ImmutableDictionary.CreateBuilder<string, double>(StringComparer.Ordinal);
                Add(SlangGenericNames.Of(program, function), ArgumentsOf(call), call, outer, values);

                // 実引数の型から決まる仮引数には、既定値を使用しない。
                if (ArgumentsOf(call).IsDefaultOrEmpty && !function.GenericParameterTokens.IsDefaultOrEmpty)
                {
                    HashSet<string> mentioned = [.. function.ParameterList.SelectMany(p => p.DescendantTokens()).Select(t => t.Text)];

                    foreach (string name in SlangGenericNames.Of(function.GenericParameterTokens).Where(n => !mentioned.Contains(n)))
                    {
                        Add([name], SlangGenericNames.DefaultOf(function.GenericParameterTokens, name), call, outer, values);
                    }
                }

                if (function.Parent is StructDeclarationSyntax { GenericParameterTokens: { IsDefaultOrEmpty: false } parameters })
                {
                    string[] names = SlangGenericNames.Of(parameters);

                    if (ReceiverType(call) is { } type)
                    {
                        Add(names, type, call, outer, values);
                    }
                    else if (call.FirstAncestorOrDefault<StructDeclarationSyntax>() == function.Parent)
                    {
                        values.AddRange(outer.Where(p => names.Contains(p.Key) && !values.ContainsKey(p.Key)));
                    }
                }

                ImmutableDictionary<string, double> instance = values.ToImmutable();

                if (found.Count < MaxInstances && !found.Any(f => f.Count == instance.Count && f.All(p => instance.TryGetValue(p.Key, out double value) && value == p.Value)))
                {
                    found.Add(instance);
                }
            }
        }

        // S<4> s; は、引数のない __init を呼び出す。
        foreach (VariableDeclarationSyntax created in executed.CreationsBy(function))
        {
            foreach (ImmutableDictionary<string, double> outer in Of(created))
            {
                ImmutableDictionary<string, double>.Builder values = ImmutableDictionary.CreateBuilder<string, double>(StringComparer.Ordinal);
                Add(SlangGenericNames.Of(((StructDeclarationSyntax)function.Parent!).GenericParameterTokens), created.Type.TemplateArguments, created, outer, values);

                if (found.Count < MaxInstances)
                {
                    found.Add(values.ToImmutable());
                }
            }
        }

        _instances[function] = found;
        return found;
    }

    private IEnumerable<string> NamesOf(FunctionDeclarationSyntax function)
        => SlangGenericNames.Of(program, function).Concat(function.Parent is StructDeclarationSyntax structure ? SlangGenericNames.Of(structure.GenericParameterTokens) : []);

    private static ImmutableArray<ShaderSyntaxToken> ArgumentsOf(InvocationExpressionSyntax call)
        => call.Target is GenericNameExpressionSyntax generic ? generic.TypeArguments : call.TypeArgumentTokens;

    /// <summary>メソッドを呼び出す変数の、型引数。変数でない場合は <see langword="null"/>。</summary>
    public ImmutableArray<ShaderSyntaxToken>? ReceiverType(InvocationExpressionSyntax call)
        => call.Target is MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax receiver }
           && _binder.ResolveName(receiver) is { Candidates: [{ Declarator: { } declarator }] }
            ? declarator switch
            {
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => declaration.Type.TemplateArguments,
                ParameterSyntax parameter => parameter.Type.TemplateArguments,
                _ => null,
            }
            : null;

    private void Add(string[] names, ImmutableArray<ShaderSyntaxToken> arguments, ShaderSyntaxNode at, ImmutableDictionary<string, double> outer, ImmutableDictionary<string, double>.Builder values)
    {
        if (arguments.IsDefaultOrEmpty)
        {
            return;
        }

        int start = 0;
        int depth = 0;
        int index = 0;

        for (int i = 0; i <= arguments.Length && index < names.Length; i++)
        {
            if (i < arguments.Length)
            {
                depth += arguments[i].Kind switch
                {
                    ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenParenToken => 1,
                    ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.CloseParenToken => -1,
                    _ => 0,
                };

                if (depth > 0 || arguments[i].Kind != ShaderSyntaxKind.CommaToken)
                {
                    continue;
                }
            }

            if (HlslTokenExpression.Create(arguments[start..i], at, type => compilation.TypeSystem.TryDescribeNumeric(type, out _)) is { } argument
                && Evaluate(argument, outer) is { IsInteger: true } value)
            {
                values[names[index]] = value.Value;
            }

            index++;
            start = i + 1;
        }
    }
}
