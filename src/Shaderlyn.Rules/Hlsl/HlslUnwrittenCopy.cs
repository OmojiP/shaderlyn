using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>値を代入していない変数を、演算をせずにコピーする式の、値が決まっていない成分を求める。</summary>
/// <remarks>変数の初期値・関数の戻り値・仮引数・メソッドが返すフィールドを経由するコピーも対象にする。</remarks>
internal sealed class HlslUnwrittenCopy(HlslNodeAnalyzer.Scope scope)
{
    private const int MaxDepth = 6;

    private readonly Dictionary<(ShaderSyntaxNode Variable, Frame Frame), bool[]?> _variables = [];
    private readonly HashSet<string> _scalars = new(StringComparer.Ordinal);

    /// <summary>関数の呼び出し 1 回分の、仮引数と構造体のフィールドの値。</summary>
    private sealed record Frame(FunctionDeclarationSyntax Function, IReadOnlyDictionary<string, bool[]> Parameters, HlslComponent? Receiver, bool[]? ReceiverUnwritten);

    /// <summary>コピー元の値を、成分の型を変換せずに入れられる型か。DXC は、変換した不定の値を定数にする。</summary>
    public bool KeepsScalar(HlslValueType type)
        => !scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) || _scalars.All(s => s == shape.BaseName);

    /// <summary>式の成分ごとに、値が決まっていないか。特定できない場合は <see langword="null"/>。</summary>
    /// <param name="value">式。</param>
    /// <param name="function">式を含む関数。</param>
    /// <param name="length">値を入れる変数の成分の数。</param>
    public bool[]? Find(ExpressionSyntax value, FunctionDeclarationSyntax function, int length)
        => Fit(Find(value, new Frame(function, ImmutableDictionary<string, bool[]>.Empty, null, null), 0), length);

    /// <summary>スカラーの複製と、ベクトルの切り詰めを反映する。</summary>
    private static bool[]? Fit(bool[]? unwritten, int length) => unwritten switch
    {
        null => null,
        [{ } only] => [.. Enumerable.Repeat(only, length)],
        _ => unwritten.Length >= length ? unwritten[..length] : null,
    };

    private bool[]? Find(ExpressionSyntax value, Frame frame, int depth)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        return value switch
        {
            ParenthesizedExpressionSyntax parenthesized => Find(parenthesized.Expression, frame, depth),
            CastExpressionSyntax cast when scope.IsNumeric(cast.Type.Name) => Fit(Find(cast.Operand, frame, depth), CountOf(cast) ?? 0),
            InvocationExpressionSyntax { TargetName: { } name } constructor when scope.IsNumeric(name) => FindInConstructor(constructor, frame, depth),
            InvocationExpressionSyntax call => FindInResult(call, frame, depth),
            IdentifierExpressionSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax when HlslWrite.RootOf(value) is { } root => FindInVariable(value, root, frame, depth),
            _ => null,
        };
    }

    private int? CountOf(ExpressionSyntax value)
        => scope.Types.TypeOf(value) is { IsArray: false } type && scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) ? shape.Rows * shape.Columns : null;

    private bool[]? FindInConstructor(InvocationExpressionSyntax constructor, Frame frame, int depth)
    {
        List<bool> unwritten = [];

        foreach (ExpressionSyntax argument in constructor.ArgumentExpressions)
        {
            if (CountOf(argument) is not { } count)
            {
                return null;
            }

            unwritten.AddRange(Fit(Find(argument, frame, depth), count) ?? new bool[count]);
        }

        return CountOf(constructor) is { } length ? Fit([.. unwritten], length) : null;
    }

    private bool[]? FindInVariable(ExpressionSyntax value, IdentifierExpressionSyntax root, Frame frame, int depth)
    {
        if (frame.Function.Body is not { } body)
        {
            return null;
        }

        if (frame.Parameters.TryGetValue(root.Name, out bool[]? argument))
        {
            ParameterSyntax parameter = frame.Function.ParameterList.First(p => p.Name == root.Name);
            return Select(parameter, HlslComponent.Create(scope.Types.Declared(parameter.Type.Name, parameter.AllArrayRanks), scope), () => argument);
        }

        VariableDeclaratorSyntax[] declared = [.. body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Where(v => v.Name == root.Name)];

        if (declared.Length == 0)
        {
            return frame is { Receiver: { } receiver, ReceiverUnwritten: { } fields } && frame.Function.ParameterList.All(p => p.Name != root.Name) && receiver.Field(root.Name) is { } field
                ? Select(root, field, () => [.. field.Leaves.Select(c => fields[receiver.Leaves.IndexOf(c)])])
                : null;
        }

        if (declared is not [{ Parent: VariableDeclarationSyntax declaration } variable] || declaration.HasModifier("static") || declaration.HasModifier("const")
            || HlslComponent.Create(scope.Types.Declared(declaration.Type.Name, variable.AllArrayRanks), scope) is not { } whole)
        {
            return null;
        }

        return Select(variable, whole, () => variable.Initializer is { } initializer ? Fit(Find(initializer, frame, depth + 1), whole.Leaves.Length) : [.. whole.Leaves.Select(_ => true)]);

        // 値を書き込む可能性のある成分を除き、式が指す成分を取り出す。
        bool[]? Select(ShaderSyntaxNode key, HlslComponent? component, Func<bool[]?> initial)
        {
            if (component is null || component.Select(value, scope) is not ({ } selected, true))
            {
                return null;
            }

            if (!_variables.TryGetValue((key, frame), out bool[]? unwritten))
            {
                // 互いにコピーし合う変数の途中では、特定できないものとする。
                _variables[(key, frame)] = null;
                unwritten = _variables[(key, frame)] = initial() is { } before && before.Length == component.Leaves.Length ? ExceptWritten(component, before) : null;
            }

            if (unwritten is null)
            {
                return null;
            }

            if (scope.Types.TypeOf(value) is { } type && scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape))
            {
                _scalars.Add(shape.BaseName);
            }

            return [.. selected.Select(c => unwritten[component.Leaves.IndexOf(c)])];
        }

        bool[] ExceptWritten(HlslComponent component, bool[] unwritten)
        {
            HashSet<HlslComponent> written = [];

            foreach (HlslWrite write in HlslWrite.Enumerate(body, scope).Where(w => HlslWrite.RootOf(w.Target)?.Name == root.Name))
            {
                if (write.Node is InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax } call && KeepsFields(call))
                {
                    continue;
                }

                ImmutableArray<HlslComponent> target = component.Select(write.Target, scope).Leaves;
                bool[]? copied = write.Node is AssignmentExpressionSyntax { OperatorToken.Text: "=" } copy && copy.Left == write.Target ? Fit(Find(copy.Right, frame, depth + 1), target.Length) : null;
                written.UnionWith(target.Where((_, i) => copied?[i] != true));
            }

            return [.. component.Leaves.Select((c, i) => unwritten[i] && !written.Contains(c))];
        }
    }

    private bool[]? FindInResult(InvocationExpressionSyntax call, Frame frame, int depth)
    {
        if (scope.Compilation.ResolveCallee(call, scope.Program) is not { Body: { } body } callee
            || callee == frame.Function
            || body.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().ToArray() is not [{ Expression: { } returned }])
        {
            return null;
        }

        Dictionary<string, bool[]> parameters = new(StringComparer.Ordinal);

        foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in callee.ParameterList.Zip(call.ArgumentExpressions))
        {
            if (!parameter.ModifierTokens.Any(m => m.Text is "out" or "inout")
                && HlslComponent.Create(scope.Types.Declared(parameter.Type.Name, parameter.AllArrayRanks), scope) is { } component
                && Fit(Find(argument, frame, depth + 1), component.Leaves.Length) is { } unwritten)
            {
                parameters[parameter.Name] = unwritten;
            }
        }

        if (callee.Parent is not StructDeclarationSyntax)
        {
            return Find(returned, new Frame(callee, parameters, null, null), depth + 1);
        }

        if (!KeepsFields(call))
        {
            return null;
        }

        // 同じ構造体のメソッドの呼び出しは、受け手を省略している。
        (HlslComponent? receiver, bool[]? fields) = call.Target is MemberAccessExpressionSyntax method
            ? (scope.Types.TypeOf(method.Target) is { } type ? HlslComponent.Create(type, scope) : null, Find(method.Target, frame, depth + 1))
            : (frame.Receiver, frame.ReceiverUnwritten);

        return receiver?.Leaves.Length == fields?.Length && receiver is not null ? Find(returned, new Frame(callee, parameters, receiver, fields), depth + 1) : null;
    }

    /// <summary>メソッドが、呼び出した構造体のフィールドを書き換えないことが明らかか。</summary>
    private bool KeepsFields(InvocationExpressionSyntax call, int depth = 0)
        => depth < MaxDepth && scope.Compilation.ResolveCallee(call, scope.Program) is { Body: { } body } callee
           && HlslWrite.Enumerate(body, scope).All(w => HlslWrite.RootOf(w.Target) is { } root
               && (callee.ParameterList.Any(p => p.Name == root.Name) || body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Any(v => v.Name == root.Name)))
           && body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Where(c => c.Target is IdentifierExpressionSyntax)
               .All(c => scope.Compilation.ResolveCallee(c, scope.Program) is not { Parent: StructDeclarationSyntax } || KeepsFields(c, depth + 1));
}
