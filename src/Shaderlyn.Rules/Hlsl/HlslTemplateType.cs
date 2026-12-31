using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Rules;

/// <summary>テンプレートの引数を当てはめた型。</summary>
/// <param name="Name">型の名前。宣言した型は、名前空間と外側の型で修飾した名前。</param>
/// <param name="Arguments">テンプレートの引数。</param>
/// <param name="Dimensions">配列の次元ごとの長さ。長さを特定できない次元は <see langword="null"/>。配列でなければ空。</param>
internal sealed record HlslTemplateType(string Name, ImmutableArray<HlslTemplateArgument> Arguments, ImmutableArray<int?> Dimensions)
{
    private string? _key;

    // with で作る型に、元の型の比較用の文字列を引き継がない。
    private HlslTemplateType(HlslTemplateType original)
    {
        (Name, Arguments, Dimensions) = (original.Name, original.Arguments, original.Dimensions);
        (Declaration, Outer, Placeholder) = (original.Declaration, original.Outer, original.Placeholder);
    }

    /// <summary>構造体か列挙型の宣言。テンプレートの場合は、特殊化でない宣言。組み込みの型では <see langword="null"/>。</summary>
    public SyntaxNode? Declaration { get; init; }

    /// <summary>宣言を囲む型とテンプレートの引数。</summary>
    public HlslTemplateBindings Outer { get; init; } = HlslTemplateBindings.Empty;

    /// <summary>まだ決まっていないテンプレートの仮引数を表す場合、その名前。</summary>
    public string? Placeholder { get; init; }

    /// <summary>引数と配列の長さがすべて決まっているか。</summary>
    public bool IsKnown => Placeholder is null && Dimensions.All(d => d is not null) && Arguments.All(a => a.IsKnown);

    public bool IsArray => !Dimensions.IsEmpty;

    /// <summary>同じ型かを比較するための文字列。</summary>
    public string Key => _key ??= (Placeholder is null ? Name : "$" + Placeholder)
        + (Arguments.IsEmpty ? string.Empty : $"<{string.Join(",", Arguments.Select(a => a.Key))}>")
        + string.Concat(Dimensions.Select(d => $"[{d?.ToString(CultureInfo.InvariantCulture) ?? "?"}]"));

    public static HlslTemplateType Of(string name, params ImmutableArray<HlslTemplateArgument> arguments) => new(name, arguments, []);

    public bool Equals(HlslTemplateType? other) => other is not null && Key == other.Key;

    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);

    /// <summary>メッセージに書く名前。</summary>
    public override string ToString()
    {
        string name = this switch
        {
            { Placeholder: { } placeholder } => placeholder,
            { Name: "vector", Arguments: [{ Type: { Placeholder: null } element }, { Value: { } count }] } when count.Number <= 4 => $"{element}{count}",
            { Name: "matrix", Arguments: [{ Type: { Placeholder: null } element }, { Value: { } rows }, { Value: { } columns }] } => $"{element}{rows}x{columns}",
            _ => Name[(Name.LastIndexOf(':') + 1)..] + (Arguments.IsEmpty ? string.Empty : $"<{string.Join(", ", Arguments)}>"),
        };

        return name + string.Concat(Dimensions.Select(d => $"[{d?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}]"));
    }
}

/// <summary>定数式の値。</summary>
/// <param name="Number">値。<c>bool</c> は 0 か 1、列挙子は対応する整数。</param>
/// <param name="Type">値の型。</param>
internal readonly record struct HlslTemplateValue(double Number, HlslTemplateType Type)
{
    /// <summary>接尾辞の無い整数の型。</summary>
    public static readonly HlslTemplateType LiteralInteger = HlslTemplateType.Of("literal int");

    /// <summary>接尾辞の無い浮動小数の型。</summary>
    public static readonly HlslTemplateType LiteralFloat = HlslTemplateType.Of("literal float");

    public static readonly HlslTemplateType Boolean = HlslTemplateType.Of("bool");

    public static readonly HlslTemplateType Integer = HlslTemplateType.Of("int");

    public static readonly HlslTemplateType Unsigned = HlslTemplateType.Of("uint");

    /// <summary>列挙子を書いた値の場合、その名前。</summary>
    public string? EnumeratorName { get; init; }

    public bool IsFloating => Type.Name is "literal float" or "float" or "half" or "double" or "min16float" or "min10float" or "float16_t";

    public static HlslTemplateValue Of(bool value) => new(value ? 1 : 0, Boolean);

    /// <summary>整数の型に変換した値。</summary>
    public HlslTemplateValue ConvertTo(HlslTemplateType type) => new(
        type.Name switch
        {
            "bool" => Number != 0 ? 1 : 0,
            "uint" => (uint)(long)Number,
            "int" => (int)(long)Number,
            _ => Number,
        },
        type)
    {
        EnumeratorName = type.Declaration is null ? null : EnumeratorName,
    };

    /// <inheritdoc/>
    public override string ToString() => EnumeratorName ?? (Type.Name == "bool" ? (Number != 0 ? "true" : "false") : Number.ToString(CultureInfo.InvariantCulture));
}

/// <summary>テンプレートの引数 1 つ。型か値のどちらか。どちらもない場合は、特定できない引数。</summary>
internal readonly record struct HlslTemplateArgument(HlslTemplateType? Type, HlslTemplateValue? Value = null)
{
    /// <summary>まだ決まっていない値の仮引数の名前。</summary>
    public string? Placeholder { get; init; }

    /// <summary>可変個の仮引数に当てはめた引数の並び。可変個の仮引数でない場合は既定値。</summary>
    public ImmutableArray<HlslTemplateArgument> Pack { get; init; }

    public bool IsKnown => !Pack.IsDefault ? Pack.All(a => a.IsKnown) : Value is not null || Type is { IsKnown: true };

    /// <summary>仮引数を表す値か、仮引数を含む型か。</summary>
    public string Key => !Pack.IsDefault ? $"({string.Join(",", Pack.Select(a => a.Key))})" : Type?.Key ?? Value?.Number.ToString(CultureInfo.InvariantCulture) ?? (Placeholder is { } name ? "$" + name : "?");

    public static implicit operator HlslTemplateArgument(HlslTemplateType type) => new(type);

    public static implicit operator HlslTemplateArgument(HlslTemplateValue value) => new(null, value);

    /// <inheritdoc/>
    public bool Equals(HlslTemplateArgument other) => Key == other.Key;

    /// <inheritdoc/>
    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);

    public override string ToString() => !Pack.IsDefault ? string.Join(", ", Pack) : Type?.ToString() ?? Value?.ToString() ?? Placeholder ?? "?";
}

/// <summary>名前を解決する位置を囲む、テンプレートの引数と型。</summary>
/// <param name="Values">テンプレートの仮引数の名前から、引数への対応。</param>
/// <param name="This">位置を囲む構造体。構造体の外では <see langword="null"/>。</param>
internal sealed record HlslTemplateBindings(ImmutableDictionary<string, HlslTemplateArgument> Values, HlslTemplateType? This)
{
    public static readonly HlslTemplateBindings Empty = new(ImmutableDictionary.Create<string, HlslTemplateArgument>(StringComparer.Ordinal), null);

    /// <summary>同じ引数かを比較するための文字列。</summary>
    public string Key => string.Join(";", Values.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={v.Value.Key}")) + "@" + This?.Key;

    public HlslTemplateBindings With(string name, HlslTemplateArgument argument) => this with { Values = Values.SetItem(name, argument) };
}

/// <summary>テンプレートの仮引数 1 つ。</summary>
/// <param name="Name">名前。省略した場合は、<c>#</c> と位置。</param>
/// <param name="ValueType">値の仮引数の型のトークン。型の仮引数では空。</param>
/// <param name="Default">既定の引数のトークン。無ければ空。</param>
/// <param name="IsPack">可変長の仮引数か。</param>
internal sealed record HlslTemplateParameter(string Name, ImmutableArray<ShaderSyntaxToken> ValueType, ImmutableArray<ShaderSyntaxToken> Default, bool IsPack)
{
    private static readonly ConditionalWeakTable<TemplateDeclarationSyntax, StrongBox<ImmutableArray<HlslTemplateParameter>>> Cache = [];

    public bool IsType => ValueType.IsEmpty;

    public bool IsNamed => !Name.StartsWith('#');

    /// <summary><c>template&lt;…&gt;</c> の仮引数を、宣言の順に返す。</summary>
    public static ImmutableArray<HlslTemplateParameter> Read(TemplateDeclarationSyntax template)
        => Cache.GetValue(template, t => new(ReadTokens(t.ParameterTokens))).Value;

    private static ImmutableArray<HlslTemplateParameter> ReadTokens(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        ImmutableArray<HlslTemplateParameter>.Builder parameters = ImmutableArray.CreateBuilder<HlslTemplateParameter>();
        int depth = 0;
        int start = 0;

        for (int i = 0; i <= tokens.Length; i++)
        {
            if (i < tokens.Length)
            {
                depth += tokens[i].Text switch { "<" or "(" => 1, ">" or ")" => -1, ">>" => -2, _ => 0 };
            }

            if (i == tokens.Length ? i > start : tokens[i].Kind == ShaderSyntaxKind.CommaToken && depth == 0)
            {
                HlslTemplateParameter parameter = ReadOne(tokens[start..i]);
                parameters.Add(parameter.Name.Length > 0 ? parameter : parameter with { Name = $"#{parameters.Count}" });
                start = i + 1;
            }
        }

        return parameters.ToImmutable();
    }

    private static HlslTemplateParameter ReadOne(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int equals = tokens.ToList().FindIndex(t => t.Kind == ShaderSyntaxKind.EqualsToken);
        ImmutableArray<ShaderSyntaxToken> declared = equals < 0 ? tokens : tokens[..equals];
        ImmutableArray<ShaderSyntaxToken> initial = equals < 0 ? [] : tokens[(equals + 1)..];
        bool pack = declared.Any(t => t.Kind == ShaderSyntaxKind.DotToken);

        if (declared is [{ Text: "typename" or "class" }, ..])
        {
            return new(declared.Length > 1 && declared[^1].Kind == ShaderSyntaxKind.IdentifierToken ? declared[^1].Text : string.Empty, [], initial, pack);
        }

        // 名前を省略した値の仮引数 (template <ComponentEnum>)。
        bool named = declared.Length > 1 && declared[^1].Kind == ShaderSyntaxKind.IdentifierToken && declared[^2].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.DotToken && declared[^2].Text != "unsigned";
        return new(named ? declared[^1].Text : string.Empty, [.. (named ? declared[..^1] : declared).Where(t => t.Kind != ShaderSyntaxKind.DotToken)], initial, pack);
    }
}
