using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>エントリポイントの入力か出力の要素 1 つ。</summary>
/// <param name="Name">末尾の番号を除き、大文字にしたセマンティクスの名前。</param>
/// <param name="Index">セマンティクスの番号。</param>
/// <param name="Rows">続けて使用する番号の数。</param>
/// <param name="Semantic">セマンティクスを書いた位置。</param>
/// <param name="Origin">要素を持つ仮引数か関数の名前。</param>
/// <param name="Condition">要素の存在する条件。</param>
/// <param name="Shape">スカラーかベクトルの型。行列か、特定できない型の場合は <see langword="null"/>。</param>
/// <param name="Variable">値を持つフィールド・仮引数・関数の名前。</param>
/// <param name="Interpolation">値か、値を含む構造体に付けた補間の修飾子。</param>
/// <param name="IsInteger">整数か真偽値の、スカラー・ベクトル・行列か。</param>
/// <param name="IsSizeKnown">配列の大きさをすべて特定できるか。配列でない場合は <see langword="true"/>。</param>
/// <param name="IsMatrix">行列か、行列の配列か。</param>
/// <param name="Columns">番号 1 つで使用する成分の数。型を特定できない場合は 1。</param>
internal sealed record EntryElement(
    string Name,
    int Index,
    int Rows,
    SemanticSyntax Semantic,
    ShaderSyntaxToken Origin,
    SymbolCondition Condition,
    ShaderNumericShape? Shape,
    ShaderSyntaxToken Variable,
    ImmutableArray<ShaderSyntaxToken> Interpolation,
    bool IsInteger,
    bool IsSizeKnown,
    bool IsMatrix,
    int Columns)
{
    /// <summary>使用する番号の範囲が重なるか。</summary>
    public bool Overlaps(EntryElement other)
        => Name == other.Name && Index < other.Index + other.Rows && other.Index < Index + Rows;

    /// <summary>SPIR-V に変換する場合に、重複として誤りになる 2 つの要素か。</summary>
    /// <remarks>
    /// セマンティクスは、番号を省略したものと 0 を指定したもの、大文字と小文字の違うものを区別する。配列に続く番号は、別の位置に割り当てる。
    /// <c>SV_Target</c> のほかのシステム値は、重複を受け付ける。
    /// </remarks>
    public bool ConflictsInSpirv(EntryElement other)
    {
        if (Name.StartsWith("SV_", StringComparison.Ordinal))
        {
            return Name == "SV_TARGET" && Overlaps(other);
        }

        // 構造体のフィールドに順に割り当てる番号は、番号を指定したものとして扱われる。
        return Index == other.Index && Split(Semantic.Name) is var own && Split(other.Semantic.Name) is var others
            && own.Name == others.Name && (Index > 0 || own.HasIndex == others.HasIndex);

        static (string Name, bool HasIndex) Split(string semantic)
        {
            string name = semantic.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
            return (name, name.Length < semantic.Length);
        }
    }

    /// <summary>番号の重なる 2 つの要素を、FXC が誤りにするか。型を特定できない場合は <see langword="false"/>。</summary>
    /// <remarks>
    /// 入力は、成分の数と基底の型が同じ場合に重複を受け付ける (X3536)。
    /// 出力は、同じ書き方のセマンティクスを 1 つのレジスターに詰められる場合に受け付ける (X4503)。システム値は受け付けない (X4574)。
    /// </remarks>
    public bool ConflictsInFxc(EntryElement other, bool isOutput)
    {
        if (isOutput && (Name.StartsWith("SV_", StringComparison.Ordinal) || Rows > 1 || other.Rows > 1 || Semantic.Name != other.Semantic.Name))
        {
            return true;
        }

        if (Shape is not { } shape || other.Shape is not { } otherShape)
        {
            return false;
        }

        return (isOutput ? shape.Columns + otherShape.Columns > 4 : shape.Columns != otherShape.Columns)
            || (ClassOf(shape.BaseName) is { } own && ClassOf(otherShape.BaseName) is { } others
                && (own.IsFloat != others.IsFloat || (!isOutput && own.IsMinimum != others.IsMinimum)));

        static (bool IsFloat, bool IsMinimum)? ClassOf(string name) => name switch
        {
            "float" or "half" => (true, false),
            "int" or "uint" or "bool" => (false, false),
            "min16float" or "min10float" => (true, true),
            "min16int" or "min12int" or "min16uint" => (false, true),
            _ => null,
        };
    }
}

/// <summary>エントリポイントの入出力を、フィールドの構造体をたどってセマンティクスの並びにする。</summary>
internal sealed class EntrySemantics(ShaderCompilation compilation, AnalyzedProgram program)
{
    private const int MaxDepth = 8;
    private const int MaxStructureElements = 64;

    /// <summary>構造体の値に付けたセマンティクス。フィールドに、番号を宣言した順に割り当てる。</summary>
    /// <param name="Semantic">構造体の値に付けたセマンティクス。</param>
    private sealed record Numbering(SemanticSyntax Semantic)
    {
        /// <summary>次のフィールドに割り当てる番号の、先頭からの差。</summary>
        public int Used { get; set; }

        /// <summary>直前のビットフィールドの型のビット数。</summary>
        public int UnitSize { get; set; }

        /// <summary>直前のビットフィールドの型の、使用していないビット数。</summary>
        public long FreeBits { get; set; }

        /// <summary>配列の大きさか型が不明で、以降の番号を特定できないか。</summary>
        public bool IsUnknown { get; set; }
    }

    private readonly ConditionMap _conditions = compilation.GetConditionMap();
    private readonly HlslAggregateTypes _types = new(compilation, program);

    /// <summary>入力と出力の並びを返す。頂点の配列と出力ストリームは、仮引数ごとに 1 つの並びにする。</summary>
    /// <param name="function">エントリポイント。</param>
    /// <param name="stage">ステージ。</param>
    public IEnumerable<(bool IsOutput, ImmutableArray<EntryElement> Elements)> SignaturesOf(FunctionDeclarationSyntax function, HlslShaderStage stage)
    {
        List<EntryElement> inputs = [];
        List<EntryElement> outputs = [];
        Add(outputs, function.ReturnType, function.ReturnType.Name, [], function.Semantics, function.NameToken, _conditions.GetCondition(function), 0, function.NameToken, ModifiersOf(function.ReturnType, function.ModifierTokens));

        foreach (ParameterSyntax parameter in function.ParameterList)
        {
            string[] modifiers = [.. parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Select(t => t.Text)];
            SymbolCondition condition = _conditions.GetCondition(parameter);
            ImmutableArray<ShaderSyntaxToken> interpolation = ModifiersOf(parameter.Type, parameter.ModifierTokens);

            if (parameter.Type.Name is "InputPatch" or "OutputPatch" or "PointStream" or "LineStream" or "TriangleStream")
            {
                if (parameter.Type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } element, ..])
                {
                    List<EntryElement> own = [];

                    if (HlslTemplates.For(compilation, program)?.FieldsOf(parameter.Type, ofElement: true) is { } fields)
                    {
                        Add(own, fields, parameter.NameToken, condition, interpolation);
                    }
                    else
                    {
                        Add(own, null, element.Text, [], [], parameter.NameToken, condition, 0, parameter.NameToken, interpolation);
                    }

                    yield return (parameter.Type.Name.EndsWith("Stream", StringComparison.Ordinal), [.. own]);
                }

                continue;
            }

            // 頂点の出力とプリミティブの出力には、同じセマンティクスを使用できる。
            if (stage == HlslShaderStage.Mesh && parameter.IsArray)
            {
                if (modifiers.Any(m => m is "vertices" or "primitives"))
                {
                    List<EntryElement> own = [];
                    Add(own, parameter.Type, parameter.Type.Name, [], parameter.Semantics, parameter.NameToken, condition, 0, parameter.NameToken, interpolation);
                    yield return (true, [.. own]);
                }

                continue;
            }

            bool perVertex = stage == HlslShaderStage.Geometry && parameter.IsArray;

            if (!perVertex && parameter.IsArray && parameter.Semantics.IsEmpty)
            {
                continue;
            }

            ImmutableArray<ShaderSyntaxToken> ranks = perVertex ? [] : parameter.AllArrayRanks;

            // in out と書いた仮引数は、inout と同じく入力でもある。
            if (!modifiers.Contains("out") || modifiers.Contains("in"))
            {
                Add(inputs, parameter.Type, parameter.Type.Name, ranks, parameter.Semantics, parameter.NameToken, condition, 0, parameter.NameToken, interpolation);
            }

            if (modifiers.Contains("out") || modifiers.Contains("inout"))
            {
                Add(outputs, parameter.Type, parameter.Type.Name, ranks, parameter.Semantics, parameter.NameToken, condition, 0, parameter.NameToken, interpolation);
            }
        }

        yield return (false, [.. inputs]);
        yield return (true, [.. outputs]);
    }

    /// <summary>構造体のフィールドのセマンティクスの並びを返す。</summary>
    public ImmutableArray<EntryElement> ElementsOf(string structure, ShaderSyntaxToken origin)
    {
        List<EntryElement> elements = [];
        Add(elements, null, structure, [], [], origin, SymbolCondition.Always, 0, origin, []);
        return [.. elements];
    }

    private static ImmutableArray<ShaderSyntaxToken> ModifiersOf(TypeSyntax type, ImmutableArray<ShaderSyntaxToken> modifiers)
        => [.. modifiers.Concat(type.ModifierTokens).Where(t => t.Text is "linear" or "centroid" or "sample" or "noperspective" or "nointerpolation").Distinct()];

    /// <summary>テンプレートの引数を当てはめたフィールドを追加する。</summary>
    private void Add(List<EntryElement> elements, ImmutableArray<HlslTemplates.ResolvedField> fields, ShaderSyntaxToken origin, SymbolCondition condition, ImmutableArray<ShaderSyntaxToken> interpolation, Numbering? numbering = null)
    {
        foreach (HlslTemplates.ResolvedField field in fields.Where(f => f.Type.Declaration is null))
        {
            ImmutableArray<ShaderSyntaxToken> own = field.Declarations.Select(d => ModifiersOf(d.Type, d.ModifierTokens)).LastOrDefault(m => !m.IsEmpty, interpolation);
            AddValue(elements, field.Declarations[^1].Type, (field.Type with { Dimensions = [] }).ToString(), field.Type.Dimensions, field.Variable.Semantics, origin, condition.And(_conditions.GetCondition(field.Variable)), field.Variable.NameToken, own, numbering);
        }
    }

    private void Add(
        List<EntryElement> elements,
        TypeSyntax? type,
        string name,
        ImmutableArray<ShaderSyntaxToken> ranks,
        ImmutableArray<SemanticSyntax> semantics,
        ShaderSyntaxToken origin,
        SymbolCondition condition,
        int depth,
        ShaderSyntaxToken variable,
        ImmutableArray<ShaderSyntaxToken> interpolation,
        Numbering? numbering = null)
    {
        StructDeclarationSyntax[] structures = [.. program.Structs.Where(s => s.Name == name)];

        if (structures is not [{ Parent: not TemplateDeclarationSyntax }] && semantics.IsEmpty && type is not null
            && HlslTemplates.For(compilation, program)?.FieldsOf(type) is { } fields)
        {
            Add(elements, fields, origin, condition, interpolation, numbering);
            return;
        }

        if (structures.Length > 0)
        {
            if (depth > MaxDepth || structures is not [{ Parent: not TemplateDeclarationSyntax } structure])
            {
                numbering?.IsUnknown = true;
                return;
            }

            // 構造体の値に付けたセマンティクスは、フィールドのセマンティクスを上書きする。
            if (numbering is null && !semantics.IsEmpty)
            {
                if (semantics.FirstOrDefault(s => !s.HasArguments && !s.NameToken.IsMissing) is not { } semantic)
                {
                    return;
                }

                numbering = new Numbering(semantic);
            }

            if (numbering is not null && !ranks.IsEmpty)
            {
                long count = 1;

                foreach (int? length in _types.Declared(name, ranks).Dimensions)
                {
                    count = length is > 0 && count <= MaxStructureElements ? count * length.Value : MaxStructureElements + 1;
                }

                for (int i = 0; i < count && count <= MaxStructureElements; i++)
                {
                    Add(elements, type, name, [], [], origin, condition, depth + 1, variable, interpolation, numbering);
                }

                numbering.IsUnknown |= count > MaxStructureElements;
                return;
            }

            if (structure.BaseTypeName is { } parent)
            {
                Add(elements, structure.BaseType, parent, [], [], origin, condition, depth + 1, variable, interpolation, numbering);
            }

            foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static")))
            {
                ImmutableArray<ShaderSyntaxToken> own = ModifiersOf(field.Type, field.ModifierTokens);

                foreach (VariableDeclaratorSyntax declarator in field.Variables)
                {
                    if (numbering is not null && !StartsRow(numbering, field, declarator))
                    {
                        continue;
                    }

                    Add(elements, field.Type, field.Type.Name, declarator.AllArrayRanks, declarator.Semantics, origin, condition.And(_conditions.GetCondition(field)), depth + 1, declarator.NameToken, own.IsEmpty ? interpolation : own, numbering);
                }
            }

            return;
        }

        AddValue(elements, type, name, ranks.IsEmpty ? [] : [.. _types.Declared(name, ranks).Dimensions], semantics, origin, condition, variable, interpolation, numbering);
    }

    /// <summary>フィールドに新しい番号を割り当てるか。直前と同じ大きさの型のビットフィールドは、残りのビットに収まる場合に番号を共有する。</summary>
    private bool StartsRow(Numbering numbering, VariableDeclarationSyntax field, VariableDeclaratorSyntax declarator)
    {
        if (declarator.BitfieldWidth is not { } token)
        {
            numbering.FreeBits = 0;
            return true;
        }

        int size = BitfieldAnalyzer.SizeOf(compilation, field.Type.Name) ?? 0;

        if (size == 0 || compilation.GetExpressionTypeBinder(program).GetLiteralValues(token, declarator) is not [{ Value: var width }])
        {
            numbering.IsUnknown = true;
            return false;
        }

        bool isShared = numbering.UnitSize == size && width <= numbering.FreeBits;
        numbering.UnitSize = size;
        numbering.FreeBits = (isShared ? numbering.FreeBits : size) - width;
        return !isShared;
    }

    /// <summary>構造体でない値 1 つを追加する。</summary>
    private void AddValue(
        List<EntryElement> elements,
        TypeSyntax? type,
        string name,
        ImmutableArray<int?> dimensions,
        ImmutableArray<SemanticSyntax> semantics,
        ShaderSyntaxToken origin,
        SymbolCondition condition,
        ShaderSyntaxToken variable,
        ImmutableArray<ShaderSyntaxToken> interpolation,
        Numbering? numbering)
    {
        if ((numbering?.Semantic ?? semantics.FirstOrDefault(s => !s.HasArguments && !s.NameToken.IsMissing)) is not { } semantic || numbering is { IsUnknown: true })
        {
            return;
        }

        string text = semantic.Name.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        int rows = 1;
        bool isSizeKnown = true;
        bool described = compilation.TypeSystem.TryDescribeNumeric(name, out ShaderNumericShape shape);

        if (described && shape.Kind == ShaderNumericKind.Matrix)
        {
            // 行列の並びの既定は、コンパイラの指定で変わる。特定できない場合は、どちらの並びでも使用する番号だけを数える。
            rows = type?.ModifierTokens.Any(t => t.Text == "row_major") == true ? shape.Rows : Math.Min(shape.Rows, shape.Columns);
        }

        int matrixRows = rows;

        foreach (int? length in dimensions)
        {
            rows *= Math.Clamp(length ?? 1, 1, 1024);
            isSizeKnown &= length is not null;
        }

        int offset = numbering?.Used ?? 0;

        if (numbering is not null)
        {
            numbering.Used += rows;
            numbering.IsUnknown |= !isSizeKnown || !described || !condition.IsAlways || (shape.Kind == ShaderNumericKind.Matrix && shape.Rows != shape.Columns);
        }

        if (text.Length > 0 && (text.Length == semantic.Name.Length || int.TryParse(semantic.Name[text.Length..], out _)))
        {
            int index = text.Length == semantic.Name.Length ? 0 : int.Parse(semantic.Name[text.Length..], System.Globalization.CultureInfo.InvariantCulture);
            elements.Add(new EntryElement(text.ToUpperInvariant(), index + offset, rows, semantic, origin, condition, described && shape.Kind != ShaderNumericKind.Matrix ? shape : null, variable, interpolation,
                described && shape.BaseName is "int" or "uint" or "dword" or "bool" or "min16int" or "min12int" or "min16uint" or "int16_t" or "uint16_t" or "int32_t" or "uint32_t", isSizeKnown,
                described && shape.Kind == ShaderNumericKind.Matrix,
                !described ? 1 : shape.Kind != ShaderNumericKind.Matrix ? shape.Columns : matrixRows == shape.Rows ? shape.Columns : shape.Rows));
        }
    }
}
