using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>呼び出しの実引数の型から決まる、テンプレートとジェネリックの引数。</summary>
/// <param name="Types">型の引数。</param>
/// <param name="Values">整数の引数。</param>
internal sealed record HlslTemplateArguments(ImmutableDictionary<string, HlslValueType> Types, ImmutableDictionary<string, double> Values)
{
    /// <summary>実引数の型から、仮引数の <c>T</c>・<c>T v[N]</c>・<c>vector&lt;T, N&gt;</c> に当てはまる引数を求める。</summary>
    /// <param name="names">テンプレートの仮引数の名前。</param>
    /// <param name="function">呼び出す関数。</param>
    /// <param name="call">呼び出し。</param>
    /// <param name="types">実引数の型を求める仕組み。</param>
    /// <param name="compilation">対象のモデル。</param>
    /// <remarks>決まらない引数は含めない。1 つの名前に異なる引数が当てはまる場合は、変換の規則に依存するため <see langword="null"/>。</remarks>
    public static HlslTemplateArguments? Infer(IReadOnlyCollection<string> names, FunctionDeclarationSyntax function, InvocationExpressionSyntax call, HlslAggregateTypes types, ShaderCompilation compilation)
    {
        ImmutableDictionary<string, HlslValueType>.Builder found = ImmutableDictionary.CreateBuilder<string, HlslValueType>(StringComparer.Ordinal);
        ImmutableDictionary<string, double>.Builder values = ImmutableDictionary.CreateBuilder<string, double>(StringComparer.Ordinal);

        foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in function.ParameterList.Zip(call.ArgumentExpressions))
        {
            if (types.TypeOf(argument) is not { } type)
            {
                continue;
            }

            string[] lengths = [.. parameter.AllArrayRanks.Where(t => t.Kind is not (ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.CloseBracketToken)).Select(t => t.Text)];

            if (lengths.Length > 0 && lengths.Length == type.Dimensions.Length)
            {
                for (int i = 0; i < lengths.Length; i++)
                {
                    if (names.Contains(lengths[i]) && type.Dimensions[i] is { } length && !AddValue(lengths[i], length))
                    {
                        return null;
                    }
                }

                type = new HlslValueType(type.Name, []);
            }
            else if (lengths.Length > 0)
            {
                continue;
            }

            if (names.Contains(parameter.Type.Name))
            {
                if (!AddType(parameter.Type.Name, type))
                {
                    return null;
                }
            }
            else if (parameter.Type is { Name: "vector", TemplateArguments: [{ } element, { Kind: ShaderSyntaxKind.CommaToken }, { } count] }
                     && !type.IsArray && compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Vector
                     && ((names.Contains(element.Text) && !AddType(element.Text, new HlslValueType(shape.BaseName, []))) || (names.Contains(count.Text) && !AddValue(count.Text, shape.Columns * shape.Rows))))
            {
                return null;
            }
        }

        return new HlslTemplateArguments(found.ToImmutable(), values.ToImmutable());

        bool AddType(string name, HlslValueType type)
        {
            if (found.TryGetValue(name, out HlslValueType known))
            {
                return known.ToString() == type.ToString();
            }

            found.Add(name, type);
            return true;
        }

        bool AddValue(string name, double value)
        {
            if (values.TryGetValue(name, out double known))
            {
                return known == value;
            }

            values.Add(name, value);
            return true;
        }
    }
}
