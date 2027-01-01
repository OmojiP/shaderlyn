using System.Collections.Frozen;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <content>バッファーの変数のコピー、行列の要素の読み込み、システム値の型を扱う検査。</content>
internal sealed partial class SpirvLimits
{
    /// <summary>構造化バッファーとバイトアドレスバッファー。変数の間でコピーする場合に、テクスチャと異なる制限がある。</summary>
    private static readonly FrozenSet<string> StorageBuffers = new[]
    {
        "StructuredBuffer", "RWStructuredBuffer", "AppendStructuredBuffer", "ConsumeStructuredBuffer", "ByteAddressBuffer", "RWByteAddressBuffer",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>構造化バッファーの行列を <c>Load</c> で読み込んだ値を、そのまま渡せる組み込み関数。</summary>
    private static readonly FrozenSet<string> LoadedMatrixFunctions = new[] { "asuint", "asint", "sincos" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>テクスチャかバッファーの要素に使用できない型と、使用しない変数と使用する変数を誤りにするバージョン。</summary>
    private (string Reason, SpirvVersions Unused, SpirvVersions Used)? InElement(TypeSyntax type)
    {
        bool isTexture = type.Name.StartsWith("Texture", StringComparison.Ordinal);

        if ((!isTexture && type.Name is not ("Buffer" or "RWBuffer") && !type.Name.StartsWith("RWTexture", StringComparison.Ordinal))
            || type.TemplateArguments is not [{ } component, ..] || !compilation.TypeSystem.TryDescribeNumeric(component.Text, out ShaderNumericShape shape))
        {
            return null;
        }

        if (IsNative16Bit(shape.BaseName))
        {
            return ($"16 ビットの型 {component.Text} は使用できません。32 ビットの型で宣言してください。", Unused16BitVersions(type), SpirvVersions.AllUnity);
        }

        return shape.BaseName switch
        {
            "bool" => ("bool は使用できません。uint で宣言してください。", isTexture ? SpirvVersions.Oldest : SpirvVersions.All, isTexture ? SpirvVersions.Oldest : SpirvVersions.All),
            "double" => ("double は使用できません。uint2 で宣言し、asdouble で変換してください。", isTexture ? 0 : SpirvVersions.Oldest, SpirvVersions.All),
            "int64_t" or "uint64_t" when shape.Kind == ShaderNumericKind.Vector && !isTexture
                => ($"{component.Text} は使用できません。成分ごとに分けて宣言してください。", SpirvVersions.Oldest, SpirvVersions.Oldest),
            _ => null,
        };
    }

    /// <summary>バッファーを、配列の要素か関数の外の変数に代入しているか、配列の全体をコピーしているか。</summary>
    private Limit? InBufferCopy(AssignmentExpressionSyntax assignment)
    {
        ExpressionSyntax target = WithoutParentheses(assignment.Left);

        if (types.TypeOf(target) is not { } type || HlslWrite.RootOf(target) is not { } root)
        {
            return null;
        }

        bool isView = type.Name is "ConstantBuffer" or "TextureBuffer";

        if (!isView && !IsResource(type.Name))
        {
            return null;
        }

        if (target is IdentifierExpressionSyntax && _binder.ResolveName(root) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } }] }
            && !declaration.HasModifier("static"))
        {
            return At(assignment, target, $"関数の外で宣言したリソース '{root.Name}' には代入できません。関数の中で宣言した変数に代入してください。");
        }

        if (isView)
        {
            return type.IsArray || type.Name == "ConstantBuffer" || target is ElementAccessExpressionSyntax
                ? At(assignment, target, $"{type.Name} の変数には、宣言した後で代入できません。宣言と同時に初期化してください。", SpirvVersions.Old)
                : null;
        }

        if (!StorageBuffers.Contains(type.Name))
        {
            return null;
        }

        return type.IsArray ? CopiedArray(assignment, target, type.Name)
            : IsElement(target) ? At(assignment, target, $"{type.Name} の配列の要素には代入できません。要素ごとに変数を使用してください。", IsInMember(target) ? SpirvVersions.New : SpirvVersions.All)
            : null;
    }

    private static bool IsElement(ExpressionSyntax target) => target is ElementAccessExpressionSyntax;

    /// <summary>構造体のメンバーの配列の要素か。</summary>
    private static bool IsInMember(ExpressionSyntax target)
        => target.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>().Any(e => e.Target is MemberAccessExpressionSyntax);

    private static Limit CopiedArray(ShaderSyntaxNode node, ShaderSyntaxNode at, string type)
        => At(node, at, $"{type} の配列の全体はコピーできません。元の配列の要素を直接使用してください。", SpirvVersions.OldUnity);

    /// <summary>ほかの配列で初期化した、バッファーの配列か。</summary>
    private Limit? InBufferArray(VariableDeclaratorSyntax variable, ExpressionSyntax value)
        => variable.Parent is VariableDeclarationSyntax declaration && StorageBuffers.Contains(declaration.Type.Name) && types.TypeOf(value) is { IsArray: true }
            ? CopiedArray(variable, value, declaration.Type.Name)
            : null;

    /// <summary>バッファーの配列の全体か、配列の要素を <c>out</c>・<c>inout</c> の仮引数に渡しているか。</summary>
    private Limit? InPassedBuffers(InvocationExpressionSyntax call, FunctionDeclarationSyntax callee, ExpressionSyntax[] arguments)
    {
        foreach ((ParameterSyntax parameter, ExpressionSyntax passed) in callee.ParameterList.Zip(arguments))
        {
            ExpressionSyntax argument = WithoutParentheses(passed);

            if (!StorageBuffers.Contains(parameter.Type.Name))
            {
                continue;
            }

            if (parameter.IsArray)
            {
                return CopiedArray(call, argument, parameter.Type.Name);
            }

            if (IsElement(argument) && parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).FirstOrDefault(t => t.Text is "out" or "inout") is { } modifier)
            {
                bool isKept = !IsInMember(argument) && (modifier.Text == "out" || (HlslWrite.RootOf(argument) is { } root && _binder.ResolveName(root).Kind == DeclaredNameKind.Global));

                return At(call, argument, $"{parameter.Type.Name} の配列の要素は、{modifier.Text} の仮引数 '{parameter.Name}' に渡せません。{modifier.Text} を削除するか、要素を変数に代入してから渡してください。",
                    isKept ? SpirvVersions.All : SpirvVersions.New);
            }
        }

        return null;
    }

    /// <summary>エントリポイントでない関数の、<c>ConstantBuffer</c> か <c>TextureBuffer</c> の仮引数。</summary>
    private IEnumerable<Limit> InViewParameters(FunctionDeclarationSyntax function)
        => function.ParameterList.Where(p => p.Type.Name is "ConstantBuffer" or "TextureBuffer")
            .Select(p => At(p, p.NameToken, $"{p.Type.Name} を仮引数 '{p.Name}' で受け取れません。構造体 '{(p.Type.TemplateArguments is [{ } content, ..] ? content.Text : string.Empty)}' で受け取るか、関数の外の変数を直接使用してください。", p.Type.Name == "TextureBuffer" ? SpirvVersions.Old : SpirvVersions.OldUnity));

    /// <summary>関数が返した <c>ConstantBuffer</c> のメンバーを、変数に代入せずに参照しているか。</summary>
    private Limit? InReturnedView(MemberAccessExpressionSyntax member)
        => WithoutParentheses(member.Target) is InvocationExpressionSyntax { TargetName: { } name } call && compilation.GetFunctionDeclarations(name, program) is [{ ReturnType.Name: "ConstantBuffer" or "TextureBuffer" }]
            ? At(member, call, $"'{name}' が返した値のメンバーは、直接参照できません。変数に代入してから参照してください。", SpirvVersions.Old)
            : null;

    /// <summary>構造化バッファーから <c>Load</c> か <c>Consume</c> で読み込んだ行列を、変数に代入せずに計算に使用しているか。</summary>
    private Limit? InLoadedMatrix(InvocationExpressionSyntax load, FunctionDeclarationSyntax function, HlslConstantEvaluator constants)
    {
        if (load.Target is not MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Name: "Load" or "Consume" } method
            || types.TypeOf(method.Target) is not { IsArray: false, Name: "StructuredBuffer" or "RWStructuredBuffer" or "ConsumeStructuredBuffer" } || MatrixIn(method.Target) is not { } matrix)
        {
            return null;
        }

        ExpressionSyntax value = load;

        // 括弧と、同じ型への型変換は、読み込んだ値のまま扱われる。
        while (value.Parent is ParenthesizedExpressionSyntax || (value.Parent is CastExpressionSyntax cast && cast.Type.Name == matrix && cast.Type.ArrayRanks.IsDefaultOrEmpty))
        {
            value = (ExpressionSyntax)value.Parent;
        }

        SpirvVersions versions = value.Parent switch
        {
            BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "/" or "%" } => SpirvVersions.All,
            BinaryExpressionSyntax { OperatorToken.Text: "*" } product => IsMatrixValue(product.Left == value ? product.Right : product.Left) ? SpirvVersions.All : 0,
            PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" } => SpirvVersions.All,
            AssignmentExpressionSyntax { OperatorToken.Text: "+=" or "-=" or "*=" or "/=" or "%=" } assignment when assignment.Right == value => SpirvVersions.All,
            InvocationExpressionSyntax { TargetName: { } name } call when call.Target != value => InFunction(name),
            _ => 0,
        };

        return versions == 0 || (function.Body is { } body && new HlslUnusedValue(constants, program).IsUnused(load, body)) ? null : At(load, method.NameToken, $"{method.Name} で読み込んだ行列は、計算に直接使用できません。変数に代入してから使用してください。", versions);

        SpirvVersions InFunction(string name)
            => !compilation.GetFunctionDeclarations(name, program).IsEmpty || LoadedMatrixFunctions.Contains(name) || compilation.TypeSystem.TryDescribeNumeric(name, out _) ? 0
                : name == "mul" ? SpirvVersions.Old
                : name.StartsWith("Wave", StringComparison.Ordinal) || name.StartsWith("Quad", StringComparison.Ordinal) ? SpirvVersions.Middle | SpirvVersions.New
                : SpirvVersions.All;
    }

    /// <summary>行列か、構造化バッファーから読み込んだ行列か。</summary>
    private bool IsMatrixValue(ExpressionSyntax value)
        => IsFullMatrix(value) || (WithoutParentheses(value) is InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Load" or "Consume" } method } && MatrixIn(method.Target) is not null);

    /// <summary>バッファーの要素の、行と列がどちらも 2 つ以上の行列の型。</summary>
    private string? MatrixIn(ExpressionSyntax buffer)
    {
        TypeSyntax? type = HlslWrite.RootOf(buffer) is { } root && _binder.ResolveName(root) is { Candidates: [{ } candidate] }
            ? candidate.Declarator switch
            {
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => declaration.Type,
                ParameterSyntax parameter => parameter.Type,
                _ => null,
            }
            : null;

        string? name = type?.TemplateArguments switch
        {
            [{ Text: "row_major" or "column_major" }, { } element] => element.Text,
            [{ } element] => element.Text,
            _ => null,
        };

        return name is not null && compilation.TypeSystem.TryDescribeNumeric(name, out ShaderNumericShape shape) && shape is { Kind: ShaderNumericKind.Matrix, Rows: > 1, Columns: > 1 } ? name : null;
    }

    /// <summary>コンピュートシェーダーの番号を表すシステム値の、32 ビットの整数でない宣言。</summary>
    private Limit? InThreadId(FunctionDeclarationSyntax entry, EntryElement element)
    {
        if (element.Name is not ("SV_DISPATCHTHREADID" or "SV_GROUPID" or "SV_GROUPTHREADID" or "SV_GROUPINDEX") || element.Shape is not { BaseName: { } type }
            || (type == "bool" ? element.Name == "SV_GROUPINDEX" : element.IsInteger && WidthOf(type) == 32))
        {
            return null;
        }

        bool isUsed = IsReadIn(entry, element.Semantic);

        // 使用する浮動小数点数は、CF0302 が報告する。
        if (isUsed && type is not ("bool" or "int64_t" or "uint64_t") && !element.IsInteger)
        {
            return null;
        }

        SpirvVersions versions = element.Name == "SV_GROUPINDEX" ? isUsed ? SpirvVersions.New : 0 : !isUsed ? SpirvVersions.Oldest : element.IsInteger && WidthOf(type) == 16 ? SpirvVersions.AllUnity : SpirvVersions.All;

        return versions == 0 ? null
            : At(element.Semantic, element.Semantic.NameToken, $"{element.Semantic.Name} の型に {type} は使用できません。32 ビットの整数で宣言してください。", versions);
    }

    /// <summary>セマンティクスを付けた仮引数かフィールドを、エントリポイントが読み取るか。構造体の全体を使用する場合も含む。</summary>
    private static bool IsReadIn(FunctionDeclarationSyntax entry, SemanticSyntax semantic)
    {
        IdentifierExpressionSyntax[] used = [.. entry.Body?.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>() ?? []];

        if (semantic.FirstAncestorOrDefault<ParameterSyntax>() is { } parameter)
        {
            return used.Any(i => i.Name == parameter.Name);
        }

        string?[] names = [.. semantic.FirstAncestorOrDefault<VariableDeclarationSyntax>()?.Variables.Select(v => v.Name) ?? []];

        return used.Any(i => entry.ParameterList.Any(p => p.Name == i.Name)
            && (i.Parent is not MemberAccessExpressionSyntax member || member.Target != i || member.Ancestors().Prepend(member).OfType<MemberAccessExpressionSyntax>().Any(m => names.Contains(m.Name))));
    }
}
