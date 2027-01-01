using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>配列の次元を含む、値の型。</summary>
/// <param name="Name">型の名前。配列の場合は要素の型の名前。</param>
/// <param name="Dimensions">配列の次元ごとの長さ。長さを特定できない次元は <see langword="null"/>。配列でなければ空。</param>
internal readonly record struct HlslValueType(string Name, ImmutableArray<int?> Dimensions)
{
    public bool IsArray => !Dimensions.IsEmpty;

    public override string ToString()
        => Name + string.Concat(Dimensions.Select(d => $"[{d?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}]"));
}

/// <summary>配列と構造体の値について、配列の次元を含む型と、暗黙に変換できるかを求める。</summary>
internal sealed class HlslAggregateTypes(ShaderCompilation compilation, AnalyzedProgram program)
{
    private const int MaxDepth = 8;

    /// <summary>木ごとの、ファイルの有効範囲で宣言した列挙型の名前。</summary>
    private static readonly ConditionalWeakTable<AnalyzedProgram, HashSet<string>> EnumNames = [];

    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);

    /// <summary>判定に使用した、構成によって異なる配列の長さ。</summary>
    private readonly List<ImmutableArray<ConstantChoice>> _lengths = [];

    /// <summary>判定しているノード。<see cref="Find"/> の外では <see langword="null"/>。</summary>
    private ShaderSyntaxNode? _node;

    /// <summary>配列の長さを決めるための仮定。</summary>
    private SymbolCondition? _assumption;

    /// <summary>構成によって異なる配列の長さがあれば、値の構成ごとに判定する。</summary>
    /// <param name="node">判定するノード。</param>
    /// <param name="find">判定する処理。</param>
    /// <returns>見つかったものと、その構成。構成によらない場合は「常に」。</returns>
    public IReadOnlyList<(SymbolCondition When, T Found)> Find<T>(ShaderSyntaxNode node, Func<IEnumerable<T>> find)
    {
        _node = node;
        _assumption = null;
        _lengths.Clear();

        try
        {
            T[] always = [.. find()];

            if (always.Length > 0 || _lengths.Count == 0)
            {
                return [.. always.Select(f => (SymbolCondition.Always, f))];
            }

            List<(SymbolCondition, T)> found = [];

            foreach (SymbolCondition assumption in _binder.EnumerateValueAssumptions(_binder.GetConditionAt(node), [.. _lengths]))
            {
                _assumption = assumption;
                found.AddRange(find().Select(f => (assumption, f)));
            }

            return found;
        }
        finally
        {
            _node = null;
            _assumption = null;
        }
    }

    /// <summary>構成の仮定を指定して判定する。</summary>
    /// <param name="node">判定するノード。</param>
    /// <param name="assumption">配列の長さを決めるための仮定。</param>
    /// <param name="find">判定する処理。</param>
    /// <returns>判定の結果。</returns>
    public T Under<T>(ShaderSyntaxNode node, SymbolCondition? assumption, Func<T> find)
    {
        (_node, _assumption) = (node, assumption);

        try
        {
            return find();
        }
        finally
        {
            (_node, _assumption) = (null, null);
        }
    }

    /// <summary>式の値の型を求める。</summary>
    /// <returns>型。特定できない場合は <see langword="null"/>。</returns>
    public HlslValueType? TypeOf(ExpressionSyntax expression)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return TypeOf(parenthesized.Expression);

            case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assignment:
                return TypeOf(assignment.Left);

            case BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.CommaToken } comma:
                return TypeOf(comma.Right);

            case IdentifierExpressionSyntax identifier when OwnField(identifier) is { } own:
                return own.Declarator is { } field ? Declared(own.Type, field.AllArrayRanks) : null;

            case IdentifierExpressionSyntax identifier when _binder.ResolveName(identifier) is { Candidates: { IsDefaultOrEmpty: false } candidates }:
                return candidates is not [{ } candidate]
                    ? null
                    : candidate.Declarator switch
                    {
                        VariableDeclaratorSyntax variable => Declared(candidate.Type.TypeName, variable.AllArrayRanks, identifier, variable),
                        ParameterSyntax parameter => Declared(candidate.Type.TypeName, parameter.AllArrayRanks, identifier, parameter),
                        _ => null,
                    };

            case MemberAccessExpressionSyntax member when TypeOf(member.Target) is { } target:
                if (target.IsArray)
                {
                    return null;
                }

                return _binder.IsStructType(target.Name)
                    ? _binder.TryGetStructField(target.Name, member.Name, out VariableDeclaratorSyntax? declarator, out string? type)
                        ? Declared(type, declarator.AllArrayRanks)
                        : null
                    : Scalar(expression);

            case ElementAccessExpressionSyntax element when TypeOf(element.Target) is { IsArray: true } array:
                return array with { Dimensions = array.Dimensions.RemoveAt(0) };

            // 配列への型変換は、評価器が要素の型だけを返す。
            case CastExpressionSyntax cast when !cast.Type.ArrayRanks.IsDefaultOrEmpty:
                return Declared(cast.Type.Name, cast.Type.ArrayRanks);

            // 構造体か配列を指定した Load<S>(offset)。
            case InvocationExpressionSyntax { HasTypeArguments: true, Target: MemberAccessExpressionSyntax { Name: "Load", Target: IdentifierExpressionSyntax buffer }, TypeArgumentTokens: [{ Kind: ShaderSyntaxKind.IdentifierToken, Text: var loaded }, ..] } load
                when TypeOf(buffer) is { IsArray: false, Name: "ByteAddressBuffer" or "RWByteAddressBuffer" }:
                return load.TypeArgumentTokens switch
                {
                    [_] when IsPlainStruct(loaded) => new HlslValueType(loaded, []),
                    [_, { Kind: ShaderSyntaxKind.OpenBracketToken }, var length, { Kind: ShaderSyntaxKind.CloseBracketToken }] when IsKnown(loaded) && LiteralOf(length) is > 0 and < 65536 and { } count
                        => new HlslValueType(loaded, [(int)count]),
                    _ => Scalar(expression),
                };

            case InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } invocation
                when !_binder.CallsNonGlobalFunction(invocation, name)
                    && compilation.GetFunctionDeclarations(name, program) is { IsDefaultOrEmpty: false } functions
                    && functions.Any(f => !f.ReturnType.ArrayRanks.IsEmpty):
                return functions.Any(f => f.Parent is TemplateDeclarationSyntax)
                    || functions.Select(f => Declared(f.ReturnType.Name, f.ReturnType.ArrayRanks)).ToArray() is not [{ } returned, .. var others]
                    || others.Any(o => o.ToString() != returned.ToString())
                    ? null
                    : returned;

            default:
                return Scalar(expression);
        }
    }

    /// <summary>宣言に書いた型から、値の型を作る。</summary>
    /// <param name="type">要素の型。</param>
    /// <param name="ranks">配列の次元のトークン。</param>
    /// <param name="at">宣言。大きさに使用した、関数内の定数を探す場合に指定する。</param>
    public HlslValueType Declared(string type, ImmutableArray<ShaderSyntaxToken> ranks, ShaderSyntaxNode? at = null)
    {
        if (ranks.IsDefaultOrEmpty)
        {
            return new HlslValueType(type, []);
        }

        ImmutableArray<int?>.Builder dimensions = ImmutableArray.CreateBuilder<int?>();
        int depth = 0;

        for (int i = 0; i < ranks.Length; i++)
        {
            if (ranks[i].Kind == ShaderSyntaxKind.OpenBracketToken && depth++ == 0)
            {
                bool literal = i + 2 < ranks.Length && ranks[i + 2].Kind == ShaderSyntaxKind.CloseBracketToken && ranks[i + 1].Kind == ShaderSyntaxKind.NumericLiteralToken;
                dimensions.Add(literal ? LengthOf(ranks[i + 1]) : _binder.GetNamedLength(ranks, i, at));
            }
            else if (ranks[i].Kind == ShaderSyntaxKind.CloseBracketToken)
            {
                depth--;
            }
        }

        return new HlslValueType(type, dimensions.ToImmutable());
    }

    /// <summary>配列の長さを書いたリテラルの値。仮定の下で 1 つに決まらない場合は <see langword="null"/>。</summary>
    private int? LengthOf(ShaderSyntaxToken token) => LiteralOf(token) is >= 0 and <= int.MaxValue and { } length ? (int)length : null;

    /// <summary>整数のリテラルの値。仮定の下で 1 つに決まらない場合は <see langword="null"/>。</summary>
    public long? LiteralOf(ShaderSyntaxToken token)
    {
        ImmutableArray<ConstantChoice> values = _binder.GetLiteralValues(token, _node ?? program.Tree.Root);

        if (values.Length > 1 && _assumption is null)
        {
            _lengths.Add(values);
        }

        return _binder.ValueUnder(values, _assumption);
    }

    /// <summary>値の型を、暗黙に変換できるか。</summary>
    /// <returns>変換できなければ <see langword="false"/>。特定できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// 配列と構造体は、中身を順に並べたスカラーの型と数がすべて一致する場合だけ、暗黙に変換できる。数値との間では変換できない。
    /// HLSL 2021 の DXC は、中身が一致しても、配列と構造体の間と、異なる構造体の間では変換しない。
    /// </remarks>
    public bool? IsConvertible(HlslValueType from, HlslValueType to)
    {
        bool fromNumeric = IsNumeric(from);
        bool toNumeric = IsNumeric(to);

        if (fromNumeric && toNumeric)
        {
            return null;
        }

        if ((fromNumeric && IsAggregate(to)) || (toNumeric && IsAggregate(from)))
        {
            return false;
        }

        if (!IsAggregate(from) || !IsAggregate(to))
        {
            // オブジェクトの配列とオブジェクトの間は変換できない。
            return from.Name == to.Name && from.IsArray != to.IsArray && ResourceElementTypeAnalyzer.IsResource(from.Name) ? false : null;
        }

        if (from.IsArray != to.IsArray && !program.Tree.Hlsl().Features.ImplicitUserTypeConversion)
        {
            return false;
        }

        // DXC でのオブジェクトを含む構造体の変換は、ObjectConversionAnalyzer が検査する。
        bool objects = HlslCompilerSets.Of(program.Tree.Hlsl()) == HlslCompilerSet.Fxc;

        return Flatten(from, objects) is { } source && Flatten(to, objects) is { } target ? source.SequenceEqual(target) : null;
    }

    /// <summary>配列か構造体が関わる明示の型変換で、値の成分の数が不足しているか。</summary>
    /// <remarks>スカラーの値は、すべての成分へ複製される。型の違いは問わない。</remarks>
    public bool LacksComponents(HlslValueType from, HlslValueType to)
    {
        if ((!IsAggregate(from) && !IsAggregate(to)) || (!IsAggregate(from) && !IsNumeric(from)) || (!IsAggregate(to) && !IsNumeric(to)))
        {
            return false;
        }

        return Flatten(from) is { } source
            && Flatten(to) is { } target
            && source.Sum(p => p.Count) is var count
            && count < target.Sum(p => p.Count)
            && !(count == 1 && !IsAggregate(from));
    }

    /// <summary>行と列が 2 つ以上ある行列から、成分の少ない配列か構造体への明示の型変換か。FXC だけが誤りにする。</summary>
    public bool TruncatesMatrix(HlslValueType from, HlslValueType to)
        => !from.IsArray
            && IsAggregate(to)
            && compilation.TypeSystem.TryDescribeNumeric(from.Name, out ShaderNumericShape matrix)
            && matrix is { Kind: ShaderNumericKind.Matrix, Rows: > 1, Columns: > 1 }
            && Flatten(to) is { } target
            && target.Sum(p => p.Count) < matrix.Rows * matrix.Columns;

    /// <summary>配列か構造体から、それより成分の少ない、行が 2 つ以上ある行列への明示の型変換か。FXC だけが誤りにする。</summary>
    public bool ExceedsMatrix(HlslValueType from, HlslValueType to)
        => !to.IsArray
            && IsAggregate(from)
            && compilation.TypeSystem.TryDescribeNumeric(to.Name, out ShaderNumericShape matrix)
            && matrix is { Kind: ShaderNumericKind.Matrix, Rows: > 1 }
            && Flatten(from) is { } source
            && source.Sum(p => p.Count) > matrix.Rows * matrix.Columns;

    /// <summary>値をスカラーに分解した成分の数。特定できない場合は <see langword="null"/>。</summary>
    public int? CountComponents(ExpressionSyntax expression)
        => TypeOf(expression) is { } type ? CountComponents(type) : null;

    /// <summary>型をスカラーに分解した成分の数。特定できない場合は <see langword="null"/>。</summary>
    public int? CountComponents(HlslValueType type)
        => (IsNumeric(type) || IsAggregate(type)) && Flatten(type) is { } parts ? parts.Sum(p => p.Count) : null;

    /// <summary>構造体の宣言が持つ成分の数。名前のない構造体にも使用できる。</summary>
    public int? CountComponents(StructDeclarationSyntax structure)
    {
        List<(string Name, int Count)> parts = [];
        return AppendMembers(structure, parts, depth: 0, objects: false) ? parts.Sum(p => p.Count) : null;
    }

    /// <summary>構造体が持つ成分の型の名前と、同じ型が続く数。特定できない場合は <see langword="null"/>。</summary>
    public IReadOnlyList<(string Name, int Count)>? ComponentsOf(StructDeclarationSyntax structure)
    {
        List<(string Name, int Count)> parts = [];
        return AppendMembers(structure, parts, depth: 0, objects: false) ? parts : null;
    }

    /// <summary><c>sizeof</c> の値。特定できない場合と、成分の大きさがコンパイラの設定で変わる場合は <see langword="null"/>。</summary>
    public int? SizeOf(ExpressionSyntax operand)
    {
        HlslValueType? type = operand is IdentifierExpressionSyntax { Name: var name } && IsKnown(name) ? new HlslValueType(name, []) : TypeOf(operand);

        return SizeOf(type is { Dimensions: [null, ..] } omitted && LengthOfInitializer(operand, omitted) is { } length ? omitted with { Dimensions = omitted.Dimensions.SetItem(0, length) } : type);
    }

    /// <summary>最初の次元の大きさを省略した配列の変数の、初期化子の成分の数から決まる長さ。</summary>
    internal int? LengthOfInitializer(ExpressionSyntax operand, HlslValueType array)
    {
        if (operand is not IdentifierExpressionSyntax identifier
            || _binder.ResolveName(identifier) is not { Candidates: [{ Declarator: VariableDeclaratorSyntax { Initializer: InitializerListExpressionSyntax list } }] })
        {
            return null;
        }

        if (ResourceElementTypeAnalyzer.IsResource(array.Name))
        {
            return array.Dimensions.Length == 1 && list.Elements.All(e => e.Node is null or ExpressionSyntax and not InitializerListExpressionSyntax && (e.Node is not ExpressionSyntax value || TypeOf(value) is { IsArray: false }))
                ? list.Elements.Count(e => e.Node is not null)
                : null;
        }

        if (Flatten(array with { Dimensions = array.Dimensions.RemoveAt(0) }) is not { } element
            || element.Sum(p => p.Count) is not (> 0 and var size)
            || ComponentsOf(list) is not (> 0 and var written))
        {
            return null;
        }

        return written % size == 0 ? written / size : null;
    }

    /// <summary>初期化子に書いた値の成分の数。特定できない値を含む場合は <see langword="null"/>。</summary>
    private int? ComponentsOf(ExpressionSyntax value)
    {
        if (value is not InitializerListExpressionSyntax list)
        {
            // テンプレートの引数の名前は、値を表すスカラーである。
            return value is IdentifierExpressionSyntax identifier && _binder.ResolveName(identifier).Candidates.IsDefaultOrEmpty ? 1
                : TypeOf(value) is { } type ? Flatten(type)?.Sum(p => p.Count)
                : null;
        }

        int total = 0;

        foreach (ExpressionSyntax element in list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>())
        {
            if (ComponentsOf(element) is not { } count)
            {
                return null;
            }

            total += count;
        }

        return total;
    }

    /// <summary>型の、<c>sizeof</c> の値。</summary>
    public int? SizeOf(HlslValueType? type)
    {
        if (type is not { } known || !(IsNumeric(known) || IsAggregate(known)) || HasBitfield(known.Name, 0) || Flatten(known) is not { } parts)
        {
            return null;
        }

        return parts.All(p => p.Name is "float" or "int" or "uint" or "bool") ? parts.Sum(p => p.Count) * 4
            : parts.All(p => p.Name is "double" or "int64_t" or "uint64_t") ? parts.Sum(p => p.Count) * 8
            : null;
    }

    private bool HasBitfield(string type, int depth)
        => depth < 8 && program.Structs.Where(s => s.Name == type).Any(s =>
            s.Fields.Any(f => f.Variables.Any(v => v.IsBitfield) || HasBitfield(f.Type.Name, depth + 1)) || (s.BaseTypeName is { } parent && HasBitfield(parent, depth + 1)));

    /// <summary>配列か構造体と判明している型か。</summary>
    public bool IsAggregate(HlslValueType type)
        => type.IsArray ? IsKnown(type.Name) : IsPlainStruct(type.Name);

    /// <summary>数値の型の形。配列と、数値でない型の場合は <see langword="null"/>。</summary>
    public ShaderNumericShape? Describe(HlslValueType type)
        => !type.IsArray && compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) ? shape : null;

    private bool IsNumeric(HlslValueType type) => !type.IsArray && compilation.TypeSystem.TryDescribeNumeric(type.Name, out _);

    private bool IsKnown(string name)
        => compilation.TypeSystem.TryDescribeNumeric(name, out _) || IsPlainStruct(name) || ResourceElementTypeAnalyzer.IsResource(name);

    private static HashSet<string> FindEnumNames(AnalyzedProgram program)
        => [.. program.Tree.Root.Declarations.OfType<EnumDeclarationSyntax>().Select(e => e.Name).OfType<string>()];

    private bool IsPlainStruct(string name) => _binder.IsStructType(name) && !_binder.IsTemplateStruct(name);

    /// <summary>型の中身を、スカラーの型の名前と続く数の並びにする。</summary>
    /// <param name="type">型。</param>
    /// <param name="objects">テクスチャとサンプラーなどのオブジェクトも、1 つの成分とするか。</param>
    private List<(string Name, int Count)>? Flatten(HlslValueType type, bool objects = false)
    {
        List<(string Name, int Count)> parts = [];
        return Append(type, parts, depth: 0, objects) ? parts : null;
    }

    private bool Append(HlslValueType type, List<(string Name, int Count)> parts, int depth, bool objects, string? argument = null)
    {
        int repeat = 1;

        foreach (int? dimension in type.Dimensions)
        {
            if (dimension is not { } length || length <= 0 || (long)repeat * length > 65536)
            {
                return false;
            }

            repeat *= length;
        }

        if (compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape))
        {
            Add(parts, Normalize(shape.BaseName), repeat * shape.Rows * shape.Columns);
            return true;
        }

        if (objects && ResourceElementTypeAnalyzer.IsResource(type.Name))
        {
            argument ??= type.Name.Contains("Texture", StringComparison.Ordinal) ? "float4" : string.Empty;

            for (int i = 0; i < repeat; i++)
            {
                Add(parts, $"{type.Name}<{argument}>", 1);
            }

            return true;
        }

        if (type.Name.Length > 0 && EnumNames.GetValue(program, FindEnumNames).Contains(type.Name))
        {
            Add(parts, type.Name, repeat);
            return true;
        }

        // 条件ごとに異なる宣言が複数ある構造体は、中身を特定できない。
        if (depth >= MaxDepth || !IsPlainStruct(type.Name) || program.Structs.Where(s => s.Name == type.Name).ToArray() is not [{ } structure])
        {
            return false;
        }

        List<(string Name, int Count)> one = [];

        if (!AppendMembers(structure, one, depth, objects))
        {
            return false;
        }

        if (one.Count == 1)
        {
            Add(parts, one[0].Name, one[0].Count * repeat);
            return true;
        }

        if ((long)repeat * one.Count > 65536)
        {
            return false;
        }

        for (int i = 0; i < repeat; i++)
        {
            foreach ((string name, int count) in one)
            {
                Add(parts, name, count);
            }
        }

        return true;
    }

    /// <summary>構造体の基底とフィールドを、スカラーに分解する。</summary>
    private bool AppendMembers(StructDeclarationSyntax structure, List<(string Name, int Count)> parts, int depth, bool objects)
    {
        // 構造体の中で定義した無名の構造体のメンバーは、フィールドとして取り出せない。
        if (structure.Members.Any(m => m is StructDeclarationSyntax)
            || (structure.BaseTypeName is { } parent && !Append(new HlslValueType(parent, []), parts, depth + 1, objects)))
        {
            return false;
        }

        foreach (DeclarationSyntax member in structure.Members)
        {
            switch (member)
            {
                case VariableDeclarationSyntax field when !field.HasModifier("static"):
                    if (!AlwaysExists(field, structure) || !field.Variables.All(v => Append(Declared(field.Type.Name, v.AllArrayRanks), parts, depth + 1, objects, ArgumentOf(field.Type))))
                    {
                        return false;
                    }

                    break;

                // 名前のないビットフィールド (int : 4;) にも、初期化子の値が 1 つ必要になる。
                case IncompleteDeclarationSyntax { Tokens: [.., { Kind: ShaderSyntaxKind.IdentifierToken } type, { Kind: ShaderSyntaxKind.ColonToken }, { Kind: ShaderSyntaxKind.NumericLiteralToken }, { Kind: ShaderSyntaxKind.SemicolonToken }] }:
                    Add(parts, Normalize(type.Text), 1);
                    break;

                default:
                    break;
            }
        }

        return true;
    }

    private static string? ArgumentOf(TypeSyntax type)
        => type.TemplateArguments.IsDefaultOrEmpty ? null : string.Concat(type.TemplateArguments.Select(t => t.Text));

    /// <summary>フィールドが、この木の構成では、構造体が存在すれば必ず存在するか。</summary>
    private bool AlwaysExists(VariableDeclarationSyntax field, StructDeclarationSyntax structure)
    {
        ConditionMap conditions = compilation.GetConditionMap();
        SymbolCondition present = conditions.GetCondition(field);
        SymbolCondition owner = conditions.GetCondition(structure);

        return present.Equals(owner)
            || (!present.IsUnknown
                && compilation.GetTreeConfiguration(program).And(owner).And(present.Negate()) is { IsUnknown: false } absent
                && !conditions.IsPossible(absent));
    }

    private static void Add(List<(string Name, int Count)> parts, string name, int count)
    {
        if (parts.Count > 0 && parts[^1].Name == name)
        {
            parts[^1] = (name, parts[^1].Count + count);
        }
        else
        {
            parts.Add((name, count));
        }
    }

    private static string Normalize(string name) => name switch
    {
        "float32_t" => "float",
        "float64_t" => "double",
        "int32_t" => "int",
        "uint32_t" or "dword" => "uint",
        _ => name,
    };

    /// <summary>名前が、メソッドを持つ構造体のフィールドか。関数の中の変数を優先する。</summary>
    private (VariableDeclaratorSyntax? Declarator, string Type)? OwnField(IdentifierExpressionSyntax identifier)
    {
        if (_binder.ResolveName(identifier).Kind is DeclaredNameKind.Local or DeclaredNameKind.Undecidable
            || _binder.GetEvaluatorFor(identifier).ThisType is not { } owner)
        {
            return null;
        }

        if (_binder.TryGetStructField(owner, identifier.Name, out VariableDeclaratorSyntax? declarator, out string? type))
        {
            return (declarator, type);
        }

        // 基底の構造体か、template の構造体のフィールドかもしれない。
        return _binder.IsTemplateStruct(owner) || program.Structs.Any(s => s.Name == owner && s.BaseTypeName is not null) ? (null, string.Empty) : null;
    }

    private HlslValueType? Declared(string type, ImmutableArray<ShaderSyntaxToken> ranks, IdentifierExpressionSyntax identifier, ShaderSyntaxNode at)
        => ranks.IsDefaultOrEmpty ? Scalar(identifier) : Declared(type, ranks, at);

    /// <summary>配列でない値の型を求める。</summary>
    private HlslValueType? Scalar(ExpressionSyntax expression)
        => _binder.GetEvaluatorFor(expression).Evaluate(expression) is { } type ? new HlslValueType(WithoutAlias(type), []) : null;

    /// <summary>バッファーの型引数に書いた <c>typedef</c> の名前を、元の型にする。変数の型は、構文解析のときに置き換えている。</summary>
    private string WithoutAlias(string type)
    {
        for (int i = 0; i < MaxDepth && program.Tree.Root.TypeAliases.TryGetValue(type, out string? target); i++)
        {
            type = target;
        }

        return type;
    }
}
