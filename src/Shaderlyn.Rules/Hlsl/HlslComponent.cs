using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>値の成分の木。葉はスカラー。</summary>
/// <param name="kind">数値の型の種類。配列と構造体では <see langword="null"/>。</param>
/// <param name="children">配列の要素、構造体のフィールド、行列の行、ベクトルの成分。</param>
internal sealed class HlslComponent(ShaderNumericKind? kind, ImmutableArray<(string Name, HlslComponent Value)> children)
{
    private const int MaxElements = 256;
    private const int MaxDepth = 8;

    private ImmutableArray<HlslComponent> _leaves;

    /// <summary>含まれるすべてのスカラー。</summary>
    public ImmutableArray<HlslComponent> Leaves
        => !_leaves.IsDefault ? _leaves : _leaves = kind == ShaderNumericKind.Scalar ? [this] : [.. children.SelectMany(c => c.Value.Leaves)];

    /// <summary>型の成分を並べる。型の中身を特定できない場合は <see langword="null"/>。</summary>
    public static HlslComponent? Create(HlslValueType type, HlslNodeAnalyzer.Scope scope) => Create(type, scope, 0);

    /// <summary>値を代入していない最初の成分の名前。値全体の場合は空文字列、すべて代入している場合は <see langword="null"/>。</summary>
    public string? FindUnwritten(IReadOnlySet<HlslComponent> written) => FindUnwrittenPath(written)?.TrimStart('.');

    private string? FindUnwrittenPath(IReadOnlySet<HlslComponent> written)
    {
        if (Leaves.All(written.Contains))
        {
            return null;
        }

        if (!Leaves.Any(written.Contains))
        {
            return string.Empty;
        }

        (string name, HlslComponent value) = children.First(c => !c.Value.Leaves.All(written.Contains));
        return name + value.FindUnwrittenPath(written);
    }

    /// <summary>この値を根とする式が指す成分。</summary>
    /// <returns>指す成分を特定できない場合は、可能性のあるすべての成分と、<c>IsExact</c> に <see langword="false"/>。</returns>
    public (ImmutableArray<HlslComponent> Leaves, bool IsExact) Select(ExpressionSyntax target, HlslNodeAnalyzer.Scope scope)
    {
        (IReadOnlyList<HlslComponent> found, bool isExact) = Find(target, scope);
        return ([.. found.SelectMany(c => c.Leaves)], isExact);
    }

    /// <summary>この値を根とする式が指す、1 つの成分。特定できない場合は <see langword="null"/>。</summary>
    public HlslComponent? Single(ExpressionSyntax target, HlslNodeAnalyzer.Scope scope)
        => Find(target, scope) is { IsExact: true, Found: [{ } only] } ? only : null;

    private (IReadOnlyList<HlslComponent> Found, bool IsExact) Find(ExpressionSyntax target, HlslNodeAnalyzer.Scope scope)
    {
        switch (target)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Find(parenthesized.Expression, scope);

            case CastExpressionSyntax cast:
                return Find(cast.Operand, scope) with { IsExact = false };

            case MemberAccessExpressionSyntax member:
                (IReadOnlyList<HlslComponent> Found, bool IsExact) owner = Find(member.Target, scope);

                // v.xy.yx は、選んだ成分の並びから、さらに成分を選ぶ。
                return owner is { IsExact: true, Found.Count: > 1 and <= 4 } && owner.Found.All(c => c.IsScalar)
                    ? new HlslComponent(ShaderNumericKind.Vector, [.. owner.Found.Select(c => (string.Empty, c))]).Member(member.Name) is { } chosen ? (chosen, true) : owner with { IsExact = false }
                    : Narrow(owner, c => c.Member(member.Name));

            case ElementAccessExpressionSyntax element:
                double? index = scope.Constants.Evaluate(element.Index)?.Value;
                return Narrow(Find(element.Target, scope), c => c.Element(index));

            default:
                return ([this], true);
        }

        static (IReadOnlyList<HlslComponent>, bool) Narrow((IReadOnlyList<HlslComponent> Found, bool IsExact) value, Func<HlslComponent, IReadOnlyList<HlslComponent>?> select)
        {
            List<HlslComponent> narrowed = [];
            bool isExact = value.IsExact;

            foreach (HlslComponent component in value.Found)
            {
                IReadOnlyList<HlslComponent>? selected = select(component);
                isExact &= selected is not null;
                narrowed.AddRange(selected ?? [component]);
            }

            return (narrowed, isExact);
        }
    }

    /// <summary>構造体のフィールド。同じ名前のフィールドが複数ある場合は <see langword="null"/>。</summary>
    public HlslComponent? Field(string name) => kind is null && Member(name) is [{ } only] ? only : null;

    private HlslComponent[]? Member(string name)
    {
        switch (kind)
        {
            case ShaderNumericKind.Scalar:
                return name.All(c => c is 'x' or 'r') ? [this] : null;

            case ShaderNumericKind.Vector:
                string names = "xyzw".Contains(name[0], StringComparison.Ordinal) ? "xyzw" : "rgba";
                return name.All(c => names.IndexOf(c, StringComparison.Ordinal) is var i && i >= 0 && i < children.Length)
                    ? [.. name.Select(c => children[names.IndexOf(c, StringComparison.Ordinal)].Value)]
                    : null;

            case ShaderNumericKind.Matrix:
                return Cells(name);

            default:
                return children.Where(c => c.Name == "." + name).Select(c => c.Value).ToArray() is [{ } only] ? [only] : null;
        }
    }

    private HlslComponent[]? Element(double? index)
        => index is { } known && known >= 0 && known < children.Length ? [children[(int)known].Value] : null;

    /// <summary><c>_m00</c>・<c>_11</c> の形の成分。</summary>
    private HlslComponent[]? Cells(string name)
    {
        bool isZeroBased = name.StartsWith("_m", StringComparison.Ordinal);
        int width = isZeroBased ? 4 : 3;
        int origin = isZeroBased ? '0' : '1';

        if (name.Length % width != 0)
        {
            return null;
        }

        List<HlslComponent> cells = [];

        for (int i = 0; i < name.Length; i += width)
        {
            int row = name[i + width - 2] - origin;
            int column = name[i + width - 1] - origin;

            if (row < 0 || row >= children.Length || column < 0 || column >= children[row].Value.Leaves.Length)
            {
                return null;
            }

            cells.Add(children[row].Value.Leaves[column]);
        }

        return [.. cells];
    }

    private static HlslComponent? Create(HlslValueType type, HlslNodeAnalyzer.Scope scope, int depth)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        if (type.IsArray)
        {
            return type.Dimensions[0] is { } length and > 0 and <= MaxElements
                ? Repeat(length, static i => $"[{i}]", () => Create(type with { Dimensions = type.Dimensions.RemoveAt(0) }, scope, depth + 1), kind: null)
                : null;
        }

        if (scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape))
        {
            return shape.Kind switch
            {
                ShaderNumericKind.Scalar => Scalar(),
                ShaderNumericKind.Vector => Vector(shape.Columns, static i => "." + "xyzw"[i]),
                ShaderNumericKind.Matrix => Repeat(shape.Rows, static i => $"[{i}]", () => Vector(shape.Columns, static i => $"[{i}]"), ShaderNumericKind.Matrix),
                _ => null,
            };
        }

        if (scope.Program.Structs.Where(s => s.Name == type.Name).ToArray() is not [{ Parent: not TemplateDeclarationSyntax, BaseTypes.Length: <= 1 } structure])
        {
            return null;
        }

        ImmutableArray<(string, HlslComponent)>.Builder fields = ImmutableArray.CreateBuilder<(string, HlslComponent)>();

        if (structure.BaseTypeName is { } inherited)
        {
            if (Create(new HlslValueType(inherited, []), scope, depth + 1) is not { } basis)
            {
                return null;
            }

            fields.AddRange(basis.Children);
        }

        foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static")))
        {
            foreach (VariableDeclaratorSyntax variable in field.Variables)
            {
                if (Create(scope.Types.Declared(field.Type.Name, variable.AllArrayRanks), scope, depth + 1) is not { } value)
                {
                    return null;
                }

                fields.Add(("." + variable.Name, value));
            }
        }

        return new HlslComponent(null, fields.ToImmutable());

        static HlslComponent Scalar() => new(ShaderNumericKind.Scalar, []);

        static HlslComponent? Vector(int count, Func<int, string> name) => count <= 4 ? Repeat(count, name, Scalar, ShaderNumericKind.Vector) : null;

        static HlslComponent? Repeat(int count, Func<int, string> name, Func<HlslComponent?> create, ShaderNumericKind? kind)
        {
            ImmutableArray<(string, HlslComponent)>.Builder elements = ImmutableArray.CreateBuilder<(string, HlslComponent)>(count);

            for (int i = 0; i < count; i++)
            {
                if (create() is not { } element)
                {
                    return null;
                }

                elements.Add((name(i), element));
            }

            return new HlslComponent(kind, elements.ToImmutable());
        }
    }

    public ImmutableArray<(string Name, HlslComponent Value)> Children => children;

    private bool IsScalar => kind == ShaderNumericKind.Scalar;
}
