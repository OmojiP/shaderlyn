using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>ジェネリックの関数と構造体に渡された型引数の型と値を、エントリポイントからの呼び出しをたどって求める。</summary>
internal sealed class SlangGenericValues
{
    /// <summary>1 つの関数について求める、値の組の上限。</summary>
    private const int MaxInstances = 64;

    private static readonly HlslTemplateArguments None = new(ImmutableDictionary<string, HlslValueType>.Empty, ImmutableDictionary<string, double>.Empty);

    private readonly ShaderCompilation _compilation;
    private readonly AnalyzedProgram _program;
    private readonly SlangExecutedCode _executed;
    private readonly HlslAggregateTypes _types;
    private readonly HlslConstantEvaluator _constants;
    private readonly ExpressionTypeBinder _binder;
    private readonly Dictionary<FunctionDeclarationSyntax, IReadOnlyList<HlslTemplateArguments>> _instances = [];

    public SlangGenericValues(ShaderCompilation compilation, AnalyzedProgram program, SlangExecutedCode executed)
    {
        _compilation = compilation;
        _program = program;
        _executed = executed;
        _types = new HlslAggregateTypes(compilation, program);
        _constants = new HlslConstantEvaluator(compilation, program, _types) { ResolvesComponents = true };
        _binder = compilation.GetExpressionTypeBinder(program);
    }

    /// <summary>ノードを含む関数か構造体が、ジェネリックの仮引数を持つか。</summary>
    public bool IsGeneric(ShaderSyntaxNode node)
        => HlslConstantEvaluator.FunctionOf(node) is { } function && NamesOf(function).Any();

    /// <summary>ノードを含む関数が呼び出される場合の、型引数の組。特定できない型引数は含めない。</summary>
    public IReadOnlyList<HlslTemplateArguments> Of(ShaderSyntaxNode node)
        => HlslConstantEvaluator.FunctionOf(node) is { } function ? OfFunction(function) : [];

    /// <summary>型引数を仮定して、式の値を求める。</summary>
    public HlslConstant? Evaluate(ExpressionSyntax expression, HlslTemplateArguments? arguments = null)
    {
        _constants.AssumedNames = (arguments ?? None).Values;
        _constants.AssumedTypes = (arguments ?? None).Types;
        HlslConstant? result = _constants.Evaluate(expression);
        _constants.AssumedNames = None.Values;
        _constants.AssumedTypes = None.Types;
        return result;
    }

    private IReadOnlyList<HlslTemplateArguments> OfFunction(FunctionDeclarationSyntax function)
    {
        if (!NamesOf(function).Any())
        {
            return [None];
        }

        if (_instances.TryGetValue(function, out IReadOnlyList<HlslTemplateArguments>? known))
        {
            return known;
        }

        // 循環する呼び出しは、循環の外から渡された値だけを使用する。
        _instances[function] = [];
        List<HlslTemplateArguments> found = [];

        foreach (InvocationExpressionSyntax call in _executed.CallsTo(function))
        {
            foreach (HlslTemplateArguments outer in Of(call))
            {
                string[] own = SlangGenericNames.Of(_program, function);
                Builder values = new();
                Add(own, ArgumentsOf(call), call, outer, values);

                // 書いていない型引数は、実引数の型から決まる。
                if (own.Any(n => !values.Contains(n)) && HlslTemplateArguments.Infer(own, function, call, _types, _compilation) is { } inferred)
                {
                    foreach ((string name, HlslValueType type) in inferred.Types.Where(t => !values.Contains(t.Key)))
                    {
                        AddType(name, type, call, outer, values);
                    }

                    foreach ((string name, double value) in inferred.Values.Where(v => !values.Contains(v.Key)))
                    {
                        values.Values[name] = value;
                    }
                }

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
                    // S<4>(…)
                    else if (function.Name == "__init" && call.Target is GenericNameExpressionSyntax created)
                    {
                        Add(names, created.TypeArguments, call, outer, values);
                    }
                    else if (call.FirstAncestorOrDefault<StructDeclarationSyntax>() == function.Parent)
                    {
                        values.Types.AddRange(outer.Types.Where(p => names.Contains(p.Key) && !values.Contains(p.Key)));
                        values.Values.AddRange(outer.Values.Where(p => names.Contains(p.Key) && !values.Contains(p.Key)));
                    }
                }

                HlslTemplateArguments instance = values.ToArguments();

                if (found.Count < MaxInstances && !found.Any(f => Describe(f) == Describe(instance)))
                {
                    found.Add(instance);
                }
            }
        }

        // S<4> s; と S<4> s = { … }; は、__init を呼び出す。
        foreach (VariableDeclarationSyntax created in _executed.CreationsBy(function))
        {
            foreach (HlslTemplateArguments outer in Of(created))
            {
                Builder values = new();
                Add(SlangGenericNames.Of(((StructDeclarationSyntax)function.Parent!).GenericParameterTokens), created.Type.TemplateArguments, created, outer, values);

                if (found.Count < MaxInstances)
                {
                    found.Add(values.ToArguments());
                }
            }
        }

        _instances[function] = found;
        return found;
    }

    private IEnumerable<string> NamesOf(FunctionDeclarationSyntax function)
        => SlangGenericNames.Of(_program, function).Concat(function.Parent is StructDeclarationSyntax structure ? SlangGenericNames.Of(structure.GenericParameterTokens) : []);

    /// <summary>型引数の一覧 (<c>N が 4・T が float</c>)。</summary>
    public static string Describe(HlslTemplateArguments arguments)
        => string.Join("・", arguments.Values.Select(v => (v.Key, Text: v.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .Concat(arguments.Types.Select(t => (t.Key, Text: t.Value.ToString()))).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key} が {p.Text}"));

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

    private void Add(string[] names, ImmutableArray<ShaderSyntaxToken> arguments, ShaderSyntaxNode at, HlslTemplateArguments outer, Builder values)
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

            if (arguments[start..i] is [{ Kind: ShaderSyntaxKind.IdentifierToken, Text: var single }] && !outer.Values.ContainsKey(single)
                && AddType(names[index], new HlslValueType(single, []), at, outer, values))
            {
            }
            else if (HlslTokenExpression.Create(arguments[start..i], at, type => _compilation.TypeSystem.TryDescribeNumeric(type, out _)) is { } argument
                && Evaluate(argument, outer) is { IsInteger: true } value)
            {
                values.Values[names[index]] = value.Value;
            }

            index++;
            start = i + 1;
        }
    }

    /// <summary>型引数の型を追加する。呼び出し元の型引数は、その型に置き換える。</summary>
    /// <returns>型を特定できた場合は <see langword="true"/>。</returns>
    private bool AddType(string name, HlslValueType type, ShaderSyntaxNode at, HlslTemplateArguments outer, Builder values)
    {
        HlslValueType? found = outer.Types.TryGetValue(type.Name, out HlslValueType passed) ? type.IsArray || passed.IsArray ? null : passed
            : HlslConstantEvaluator.FunctionOf(at) is { } caller && NamesOf(caller).Contains(type.Name) ? null
            : _compilation.TypeSystem.TryDescribeNumeric(type.Name, out _) || _binder.IsStructType(type.Name) ? type
            : null;

        if (found is { } known)
        {
            values.Types[name] = known;
        }

        return found is not null;
    }

    private sealed class Builder
    {
        public ImmutableDictionary<string, HlslValueType>.Builder Types { get; } = ImmutableDictionary.CreateBuilder<string, HlslValueType>(StringComparer.Ordinal);

        public ImmutableDictionary<string, double>.Builder Values { get; } = ImmutableDictionary.CreateBuilder<string, double>(StringComparer.Ordinal);

        public bool Contains(string name) => Types.ContainsKey(name) || Values.ContainsKey(name);

        public HlslTemplateArguments ToArguments() => new(Types.ToImmutable(), Values.ToImmutable());
    }
}
