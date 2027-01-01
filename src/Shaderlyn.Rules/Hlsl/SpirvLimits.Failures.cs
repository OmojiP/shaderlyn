using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <content>DXC が誤りを出力せずに異常終了する書き方の検査。</content>
internal sealed partial class SpirvLimits
{
    /// <summary>Unreal Engine が DXC に渡すオプションか。</summary>
    private bool IsUnreal => options.HasFlag(Options.PacksRowMajor);

    /// <summary>浮動小数と整数の間の型変換か。代入先に使用すると、出力の形式によらず誤りになる (HL0505)。</summary>
    private bool ChangesNumber(CastExpressionSyntax cast)
        => types.TypeOf(cast) is { } to && types.TypeOf(cast.Operand) is { } from && types.Describe(to) is not null && types.Describe(from) is not null && IsFloat(cast) != IsFloat(cast.Operand);

    /// <summary><c>GetAttributeAtVertex</c> に、エントリポイントの入力をそのまま渡していないか。</summary>
    private Limit? InVertexAttribute(InvocationExpressionSyntax call, ExpressionSyntax value, HlslConstantEvaluator constants)
    {
        FunctionDeclarationSyntax? function = call.FirstAncestorOrDefault<FunctionDeclarationSyntax>();
        SpirvVersions versions = function is null ? 0 : Rejecting(value);

        return versions == 0 ? null
            : At(call, value, "GetAttributeAtVertex の最初の引数には、エントリポイントの入力をそのまま渡してください。成分の選択や計算は、GetAttributeAtVertex の結果に対して行ってください。", versions);

        SpirvVersions Rejecting(ExpressionSyntax expression)
        {
            const SpirvVersions Both = SpirvVersions.Unreal | SpirvVersions.New;

            return WithoutParentheses(expression) switch
            {
                CastExpressionSyntax cast => types.TypeOf(cast) is { } to && types.Describe(to) is not null && IsFloat(cast) == IsFloat(cast.Operand) ? Rejecting(cast.Operand) : Both,
                MemberAccessExpressionSyntax member => types.TypeOf(member.Target) is { } target && types.Describe(target) is not null && !IsScalar(types.TypeOf(member)?.Name ?? string.Empty)
                    ? Both : Rejecting(member.Target),
                ElementAccessExpressionSyntax { Index: { } index } element => Rejecting(element.Target)
                    | (types.TypeOf(element.Target) is { IsArray: true } ? 0 : SpirvVersions.New) | (constants.Evaluate(index) is null ? SpirvVersions.Unreal : 0),
                IdentifierExpressionSyntax identifier => _binder.ResolveName(identifier) is { Candidates: [{ Declarator: ParameterSyntax parameter }] }
                    && (IsEntry(function!) || parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(m => m.Text is "nointerpolation" or "pervertex")) ? 0
                    : _binder.ResolveName(identifier) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax local } }] } && local.HasModifier("nointerpolation") ? 0
                    : Both,
                LiteralExpressionSyntax => 0,
                _ => Both,
            };
        }
    }

    private bool IsEntry(FunctionDeclarationSyntax function) => program.EntryPoints.Any(e => e.Name == function.Name);

    /// <summary><c>GetAttributeAtVertex</c> で取得した値の成分を、実行時に決まる番号で参照しているか。</summary>
    private Limit? InVertexComponent(ElementAccessExpressionSyntax element, FunctionDeclarationSyntax function, HlslConstantEvaluator constants)
    {
        if (element.Index is not { } index || constants.Evaluate(index) is not null || types.TypeOf(element.Target) is { IsArray: true } || !IsUniform(index, 0) || !IsVertexValue(element.Target))
        {
            return null;
        }

        return At(element, index, "GetAttributeAtVertex で取得した値の成分は、定数バッファーの値の番号では参照できません。コンパイル時に決まる番号で参照してください。", SpirvVersions.Unreal);

        // 定数バッファーの値か、その値だけを代入した変数を使用しているか。
        bool IsUniform(ExpressionSyntax value, int depth) => depth < MaxDepth && value.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => _binder.ResolveName(i) is { Candidates: [{ } candidate] } resolved
            && (resolved.Kind == DeclaredNameKind.Global
                ? candidate.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax global } && !global.HasModifier("static") && !global.HasModifier("groupshared")
                    && types.TypeOf(i) is { } type && (type.Name == "ConstantBuffer" || StructureOf(type.Name) is not null || compilation.TypeSystem.TryDescribeNumeric(type.Name, out _))
                : candidate.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } } local
                    && function.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().LastOrDefault(a => HlslWrite.RootOf(a.Left)?.Name == local.Name) is var last
                    && (last?.Right ?? local.Initializer) is { } stored && IsUniform(stored, depth + 1)));

        bool IsVertexValue(ExpressionSyntax value)
        {
            if (Calls(value))
            {
                return true;
            }

            return WithoutParentheses(value) is IdentifierExpressionSyntax identifier && _binder.ResolveName(identifier) is { Candidates: [{ } candidate] } && candidate.Declarator switch
            {
                VariableDeclaratorSyntax variable => (variable.Initializer is { } initializer && Calls(initializer))
                    || function.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(a => HlslWrite.RootOf(a.Left)?.Name == variable.Name && Calls(a.Right)),
                ParameterSyntax parameter => function.ParameterList.ToList().IndexOf(parameter) is >= 0 and var position
                    && HlslConstantEvaluator.CallsTo(program, function.Name).Any(c => c.ArgumentExpressions.ElementAtOrDefault(position) is { } argument && Calls(argument)),
                _ => false,
            };
        }

        static bool Calls(ExpressionSyntax value) => value.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(c => c.TargetName == "GetAttributeAtVertex");
    }

    /// <summary>ラスタライザー順序付きビューの要素の読み書き。</summary>
    private Limit? InOrderedView(ExpressionSyntax access, ShaderSyntaxToken at, string type)
    {
        bool isStructured = type == "RasterizerOrderedStructuredBuffer";

        return access.FirstAncestorOrDefault<InvocationExpressionSyntax>()?.TargetName?.StartsWith("Interlocked", StringComparison.Ordinal) == true ? null
            : IsUnreal ? At(access, at, $"{type} の要素は読み書きできません。Interlocked で始まる関数だけを使用してください。", SpirvVersions.Unreal | (isStructured ? SpirvVersions.New : 0))
            : isStructured && !UsesOrderedViews() ? At(access, at, $"{type} の要素は読み書きできません。RasterizerOrderedByteAddressBuffer か RasterizerOrderedBuffer を使用してください。", SpirvVersions.New)
            : null;
    }

    /// <summary>関数の外の変数に指定した <c>register(c…)</c> の範囲が重複するか。</summary>
    private Limit? InSameRegister(IEnumerable<VariableDeclaratorSyntax> variables)
    {
        List<(VariableDeclaratorSyntax Variable, int Start, int End)> placed = [];

        foreach (VariableDeclaratorSyntax variable in variables)
        {
            if (RegisterOf(variable) is not ['c', .. var number] || !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int start)
                || variable.Parent is not VariableDeclarationSyntax declaration || !compilation.TypeSystem.TryDescribeNumeric(declaration.Type.Name, out ShaderNumericShape shape))
            {
                continue;
            }

            bool isRowMajor = IsUnreal || declaration.HasModifier("row_major");
            int rows = shape.Kind == ShaderNumericKind.Matrix ? isRowMajor ? shape.Rows : shape.Columns : 1;
            int count = variable.IsArray && compilation.GetExpressionTypeBinder(program).GetArrayLengths(variable) is [{ Condition.IsAlways: true, Value: > 0 and <= 4096 and var length }] ? (int)length : 1;
            int end = start + (rows * count);

            if (placed.FirstOrDefault(p => start < p.End && p.Start < end) is { Variable: { } other })
            {
                return At(variable, variable.NameToken, $"'{variable.Name}' の register(c{start}) は、'{other.Name}' が使用するレジスタと重複します。異なる番号にしてください。");
            }

            placed.Add((variable, start, end));
        }

        return null;
    }

    /// <summary>エントリポイントの、本体のない宣言。</summary>
    private IEnumerable<Limit> InForwardDeclarations(FunctionDeclarationSyntax entry)
        => program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>()
            .Where(f => f.Name == entry.Name && !f.IsDefinition && f.ParameterList.Select(p => p.Type.Name).SequenceEqual(entry.ParameterList.Select(p => p.Type.Name)))
            .Select(f => At(f, f.NameToken, $"エントリポイント '{f.Name}' は、本体のない形で宣言できません。この宣言を削除してください。", SpirvVersions.Old));

    /// <summary>要素が構造体の配列の構造化バッファーを、読み書きしているか。</summary>
    private Limit? InStructureArrays(VariableDeclarationSyntax variable, VariableDeclaratorSyntax declarator, IEnumerable<IdentifierExpressionSyntax> uses)
        => IsUnreal && variable.Type.Name.EndsWith("StructuredBuffer", StringComparison.Ordinal) && variable.Type.TemplateArguments is [{ } element, { Text: "[" }, ..] && StructureOf(element.Text) is not null && uses.Any()
            ? At(declarator, declarator.NameToken, $"{variable.Type.Name} の要素に、構造体の配列 '{element.Text}[]' は使用できません。配列をメンバーに持つ構造体を宣言してください。", SpirvVersions.Unreal)
            : null;

    /// <summary>構造体のテンプレートの、型が型引数で決まる <c>static</c> のメンバーを、構造体の外で定義しているか。</summary>
    private Limit? InTemplateMember(TemplateDeclarationSyntax template)
        => template.Declaration is IncompleteDeclarationSyntax { Tokens: [{ } owner, { Text: "::" }, { } name, { } next, ..] }
            && program.Tree.Root.DescendantNodesAndSelf().OfType<TemplateDeclarationSyntax>().Any(t => t.Declaration is StructDeclarationSyntax structure && structure.Name == owner.Text
                && structure.Fields.Any(f => t.ParameterNames.Contains(f.Type.Name) && f.Variables.Any(v => v.Name == name.Text)))
                ? At(template, name, $"テンプレートのメンバー '{name.Text}' を構造体の外で定義できません。{(next.Text == "=" ? "構造体の中で static const として初期化してください" : "テンプレートではない変数を使用してください")}。", next.Text == "=" ? SpirvVersions.Middle : SpirvVersions.Middle | SpirvVersions.New)
                : null;

    /// <summary>HLSL 2018 までの暗黙の型変換で、構造体を、メンバーの型が異なる構造体に変換しているか。</summary>
    private Limit? InImplicitStructure(ShaderSyntaxNode at, HlslValueType? to, ExpressionSyntax value)
        => to is { } wanted && types.TypeOf(value) is { } from && wanted.Name != from.Name && StructureOf(wanted.Name) is not null
            && program.Tree.Hlsl().Dialects.All(d => d.LanguageVersion <= HlslLanguageVersion.Hlsl2018)
                ? InStructureCast(at, wanted, value)
                : null;

    /// <summary>構造体の実引数を、メンバーの型が異なる構造体の仮引数に渡しているか。</summary>
    private Limit? InPassedStructures(InvocationExpressionSyntax call, FunctionDeclarationSyntax callee, ExpressionSyntax[] arguments)
        => callee.ParameterList.Zip(arguments).Where(p => !p.First.IsArray).Select(p => InImplicitStructure(call, new HlslValueType(p.First.Type.Name, []), p.Second)).FirstOrDefault(l => l is not null);

    /// <summary>大きさを省略したバッファーの配列を、0 以外の定数の番号で参照しているか。</summary>
    private Limit? InUnsizedBuffers(ElementAccessExpressionSyntax element, HlslConstantEvaluator constants)
        => IsUnreal && element is { Target: IdentifierExpressionSyntax use, Index: { } index } && constants.Evaluate(index) is { Value: not 0 } && _binder.ResolveName(use) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable }] }
            && (StorageBuffers.Contains(declaration.Type.Name) || declaration.Type.Name is "ConstantBuffer" or "TextureBuffer") && variable.AllArrayRanks is [{ Text: "[" }, { Text: "]" }, ..]
                ? At(element, index, $"大きさを省略した {declaration.Type.Name} の配列 '{use.Name}' を、0 以外の定数の番号で参照できません。配列の大きさを書いてください。", SpirvVersions.Unreal)
                : null;

    /// <summary>構造体を、メンバーの型が異なる構造体か、ベクトルか配列に変換しているか。</summary>
    private Limit? InStructureCast(ShaderSyntaxNode at, HlslValueType? wanted, ExpressionSyntax value)
    {
        if (wanted is not { } to || types.TypeOf(value) is not { } from || StructureOf(from.Name) is not { } source || to == from || (from.IsArray && !to.IsArray)
            || types.ComponentsOf(source) is not { Count: > 0 } read)
        {
            return null;
        }

        StructDeclarationSyntax? target = StructureOf(to.Name);

        if (from.IsArray)
        {
            return target is null || from.Name == to.Name ? null : Converted(SpirvVersions.All);
        }

        if (target is null && types.Describe(to with { Dimensions = [] }) is null)
        {
            return null;
        }

        bool isSame = target is not null ? !to.IsArray && (from.Name == to.Name || IsDerived(from.Name, to.Name) || HasSameFields(source, target, IsStored(value), 0))
            : !to.IsArray && types.Describe(to) is { Kind: not ShaderNumericKind.Scalar } && source is { BaseType: null } && source.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables.Select(v => (f.Type.Name, v.IsArray))).ToArray() is [(var only, false)] && only == to.Name;

        if (isSame)
        {
            return null;
        }

        // エンジンの DXC は、真偽値を含まない構造体から、整数だけの型への変換を受け付ける。
        bool isInteger = !to.IsArray && read.All(p => p.Name != "bool")
            && (target is null ? [to.Name] : types.ComponentsOf(target)?.Select(p => p.Name) ?? []).All(n => types.Describe(new HlslValueType(n, [])) is { BaseName: "int" or "uint" });

        return Converted(isInteger ? SpirvVersions.OldUnity : SpirvVersions.Old);

        Limit Converted(SpirvVersions versions) => At(at, value, $"構造体 '{from}' から {to} への型変換は使用できません。メンバーごとに代入してください。", versions);

        // バッファーの配列は、関数の中の配列とは型が異なる。
        bool IsStored(ExpressionSyntax read) => HlslWrite.RootOf(read) is { } root && _binder.ResolveName(root) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax shared } }] }
            && !shared.HasModifier("static") && !shared.HasModifier("groupshared");
    }

    /// <summary>メンバーの型と順序が同じ構造体か。バッファーの値が配列を含む場合は、型が同じでも変換できない。</summary>
    private bool HasSameFields(StructDeclarationSyntax source, StructDeclarationSyntax target, bool isStored, int depth)
    {
        if (depth >= MaxDepth || source.BaseType is not null || target.BaseType is not null)
        {
            return false;
        }

        return FieldsOf(source) is var own && FieldsOf(target) is var other && own.Length == other.Length
            && own.Zip(other).All(p => p.First.Ranks == p.Second.Ranks && !(isStored && p.First.Ranks.Length > 0)
                && (p.First.Type == p.Second.Type || (StructureOf(p.First.Type) is { } a && StructureOf(p.Second.Type) is { } b && HasSameFields(a, b, isStored, depth + 1))));

        static (string Type, string Ranks)[] FieldsOf(StructDeclarationSyntax structure)
            => [.. structure.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables.Select(v => (f.Type.Name, string.Concat(v.AllArrayRanks.Select(t => t.Text)))))];
    }

    /// <summary>1 つの整数にまとめられるビットフィールドを、コンパイル時に決まる値で初期化しているか。</summary>
    private Limit? InBitfieldConstants(ShaderSyntaxNode node, string type, ExpressionSyntax value, HlslConstantEvaluator constants)
    {
        if (!IsUnreal || StructureOf(type) is not { } structure || !SharesStorage(structure, 0) || !IsRead(node))
        {
            return null;
        }

        while (WithoutParentheses(value) is CastExpressionSyntax cast)
        {
            value = cast.Operand;
        }

        // 0 を変換した値は、ビットフィールドごとに分けずに初期化される。
        bool isConstant = value is InitializerListExpressionSyntax list ? HoldsConstantGroup(structure, [.. Leaves(list)], constants) : constants.Evaluate(value) is { } known ? known.Value != 0 : IsKnownValue(value, 0);

        return isConstant
            ? At(node, value.DescendantTokens().First(), $"構造体 '{type}' のビットフィールドを、コンパイル時に決まる値で初期化できません。宣言した後で、メンバーごとに代入してください。", SpirvVersions.Unreal)
            : null;

        static IEnumerable<ExpressionSyntax> Leaves(InitializerListExpressionSyntax list)
            => list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>().SelectMany(e => e is InitializerListExpressionSyntax nested ? Leaves(nested) : [e]);

        // 使用しない変数の初期化は、変換の前に除かれる。
        bool IsRead(ShaderSyntaxNode at)
        {
            string? name = at is VariableDeclaratorSyntax variable ? variable.Name : at is AssignmentExpressionSyntax assignment ? HlslWrite.RootOf(assignment.Left)?.Name : null;

            return name is null || program.Tree.Root.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
                .Any(i => i.Name == name && !(i.Parent is AssignmentExpressionSyntax written && written.Left == i));
        }
    }

    /// <summary>初期化子の値を構造体のフィールドに順に割り当て、まとめられるビットフィールドを含む構造体の値が、すべてコンパイル時に決まるか。</summary>
    private bool HoldsConstantGroup(StructDeclarationSyntax structure, ExpressionSyntax[] values, HlslConstantEvaluator constants)
    {
        if (types.CountComponents(structure) is not (> 0 and var size) || values.Length % size != 0 || values.Any(v => types.CountComponents(v) is not 1 && constants.Evaluate(v) is null))
        {
            return false;
        }

        bool[] known = [.. values.Select(v => constants.Evaluate(v) is not null || IsKnownValue(v, 0))];

        return Enumerable.Range(0, values.Length / size).Any(i => IsConstant(structure, i * size, 0));

        bool IsConstant(StructDeclarationSyntax current, int start, int depth)
        {
            if (depth >= MaxDepth || types.CountComponents(current) is not { } count)
            {
                return false;
            }

            if (GroupsOf(current).Any(f => f.Group > 0) && known.AsSpan(start, count).IndexOf(false) < 0)
            {
                return true;
            }

            int offset = start;

            foreach ((TypeSyntax? type, VariableDeclaratorSyntax? variable, _) in GroupsOf(current))
            {
                StructDeclarationSyntax? nested = type is null ? null : StructureOf(type.Name);

                if (variable?.IsArray == true)
                {
                    return false;
                }

                if (nested is not null && IsConstant(nested, offset, depth + 1))
                {
                    return true;
                }

                offset += nested is not null ? types.CountComponents(nested) ?? 0
                    : type is not null && compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) ? shape.Rows * shape.Columns : 1;
            }

            return false;
        }
    }

    /// <summary>入れ子の構造体も含めて、2 つ以上のビットフィールドが 1 つの整数にまとめられるか。</summary>
    private bool SharesStorage(StructDeclarationSyntax structure, int depth)
        => depth < MaxDepth && (GroupsOf(structure).Any(f => f.Group > 0)
            || structure.Members.OfType<StructDeclarationSyntax>().Any(n => SharesStorage(n, depth + 1))
            || structure.Fields.Any(f => StructureOf(f.Type.Name) is { } nested && SharesStorage(nested, depth + 1)));

    /// <summary>フィールドと、同じ整数にまとめられる直前までのビットフィールドの数。名前のないビットフィールドの変数は <see langword="null"/>。</summary>
    private IEnumerable<(TypeSyntax? Type, VariableDeclaratorSyntax? Variable, int Group)> GroupsOf(StructDeclarationSyntax structure)
    {
        string? previous = null;
        int bits = 0;
        int count = 0;

        foreach (DeclarationSyntax member in structure.Members)
        {
            switch (member)
            {
                case VariableDeclarationSyntax field when !field.HasModifier("static"):
                    foreach (VariableDeclaratorSyntax variable in field.Variables)
                    {
                        yield return (field.Type, variable, Next(field.Type.Name, variable.BitfieldWidth));
                    }

                    break;

                case IncompleteDeclarationSyntax { Tokens: [.., { Kind: ShaderSyntaxKind.IdentifierToken } type, { Kind: ShaderSyntaxKind.ColonToken }, { Kind: ShaderSyntaxKind.NumericLiteralToken } width, { Kind: ShaderSyntaxKind.SemicolonToken }] }:
                    yield return (null, null, Next(type.Text, width));
                    break;

                default:
                    break;
            }
        }

        int Next(string type, ShaderSyntaxToken? token)
        {
            if (token is null || !int.TryParse(token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int width))
            {
                previous = null;
                return 0;
            }

            int size = compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && WidthOf(shape.BaseName) is { } own ? own : 32;
            bool isShared = previous == type && bits + width <= size;
            previous = type;
            bits = isShared ? bits + width : width;
            count = isShared ? count + 1 : 0;
            return count;
        }
    }
}
