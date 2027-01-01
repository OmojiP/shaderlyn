using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Rules;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Unity.Rules;

/// <summary>Unity が Vulkan 向けの出力から読み取れない、定数バッファの構成を調べる。</summary>
/// <remarks>規則は Unity 2022.3・6.3・6.6 の実測による。頂点・フラグメントシェーダーなどとコンピュートシェーダーで、結果は同じ。</remarks>
internal sealed class ConstantBufferLayouts(ShaderCompilation compilation, AnalyzedProgram program, HlslConstantEvaluator constants)
{
    private const int MaxDepth = 8;

    /// <summary>値を持つメンバーが、入れ子の構造体と基底の構造体を含めて存在しない構造体か。</summary>
    public bool IsEmpty(string type, int depth = 0)
        => depth < MaxDepth && StructureOf(type) is { } structure
           && (structure.BaseTypeName is not { } parent || IsEmpty(parent, depth + 1))
           && FieldsOf(structure).All(f => IsEmpty(f.Type.Name, depth + 1));

    /// <summary>DXC でコンパイルする場合にエラーの原因になる、メンバーが存在しない構造体の名前。</summary>
    /// <param name="fields">定数バッファか、<c>ConstantBuffer</c> の型引数の構造体の宣言。</param>
    /// <param name="used">使用する変数。<c>ConstantBuffer</c> の場合は <see langword="null"/>。</param>
    /// <param name="band">Unity のバージョン。</param>
    public string? FindEmpty(VariableDeclarationSyntax[] fields, VariableDeclaratorSyntax? used, UnityVersionBand? band)
    {
        (string Type, VariableDeclaratorSyntax Variable)[] members = [.. fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables.Select(v => (f.Type.Name, v)))];

        // 使用する構造体が、メンバーの存在しない構造体を含む。
        if (used is not null && members.FirstOrDefault(m => m.Variable == used) is { Type: { } own } && EmptyIn(own) is { } contained)
        {
            return contained;
        }

        for (int i = 0; i < members.Length; i++)
        {
            (string type, VariableDeclaratorSyntax variable) = members[i];
            bool isLast = i == members.Length - 1;
            bool isEmpty = IsEmpty(type);

            if (!isEmpty && EmptyIn(type) is null)
            {
                continue;
            }

            bool isRejected = band switch
            {
                null => false,
                UnityVersionBand.Unity2022_3 => isEmpty && variable.IsArray ? true : isLast && (isEmpty || EndsWithEmpty(type)),
                UnityVersionBand.Unity2023_2To6_3 => !variable.IsArray && (isEmpty || i > 0),
                _ => !variable.IsArray && (isEmpty || i > 0 || (!isLast && EndsWithEmpty(type))),
            };

            if (isRejected)
            {
                return isEmpty ? type : EmptyIn(type);
            }
        }

        return null;
    }

    /// <summary>FXC でコンパイルする場合にエラーの原因になる、値を持つ構造体に含まれる、メンバーが存在しない構造体の名前。</summary>
    public string? FindMixed(VariableDeclarationSyntax[] fields)
        => fields.Where(f => !f.HasModifier("static") && !IsEmpty(f.Type.Name))
            .Select(f => EmptyIn(f.Type.Name) ?? (StructureOf(f.Type.Name)?.BaseTypeName is { } parent && IsEmpty(parent) ? parent : null)).FirstOrDefault(e => e is not null);

    /// <summary><c>double</c> の変数の名前。構造体の中のメンバーも含む。</summary>
    public string? FindDouble(VariableDeclarationSyntax[] fields)
        => fields.FirstOrDefault(f => !f.HasModifier("static") && (IsDouble(f.Type.Name) || HasMember(f.Type.Name, IsDouble)))?.Variables.FirstOrDefault()?.Name;

    /// <summary>条件に当てはまる型のメンバーを、入れ子の構造体を含めて持つか。</summary>
    public bool HasMember(string type, Func<string, bool> matches, int depth = 0)
        => depth < MaxDepth && StructureOf(type) is { } structure
           && ((structure.BaseTypeName is { } parent && HasMember(parent, matches, depth + 1)) || FieldsOf(structure).Any(f => matches(f.Type.Name) || HasMember(f.Type.Name, matches, depth + 1)));

    /// <summary><c>ConstantBuffer</c> の変数の、条件に当てはまる型のメンバーを参照するか。関数に渡す場合は、呼び出す関数の中を調べる。</summary>
    public bool UsesMember(IdentifierExpressionSyntax identifier, string type, Func<string, bool> matches, int depth = 0)
    {
        ExpressionSyntax value = ElementOf(identifier);

        while (value.Parent is MemberAccessExpressionSyntax member && member.Target == value)
        {
            if (FieldOf(type, member.Name) is not { } field)
            {
                return false;
            }

            if (matches(field.Type.Name))
            {
                return true;
            }

            value = member;
            type = field.Type.Name;

            while (value.Parent is ElementAccessExpressionSyntax element && element.Target == value)
            {
                value = element;
            }
        }

        // 値を写した変数。
        if ((value.Parent switch
            {
                VariableDeclaratorSyntax initialized when initialized.Initializer == value => initialized.Name,
                AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: IdentifierExpressionSyntax assigned } assignment when assignment.Right == value => assigned.Name,
                _ => null,
            }) is { } copy)
        {
            return depth < MaxDepth && HlslConstantEvaluator.FunctionOf(value)?.Body is { } scope
                && scope.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == copy && i.Span.Start > value.Span.Start && UsesMember(i, type, matches, depth + 1));
        }

        return depth < MaxDepth && value.Parent is InvocationExpressionSyntax { TargetName: not null } call && call.Target != value
            && call.ArgumentExpressions.ToList().IndexOf(value) is >= 0 and var index
            && compilation.ResolveCall(call, program).Declaration is { Body: { } body } callee && callee.ParameterList.ElementAtOrDefault(index) is { } parameter
            && body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == parameter.Name && UsesMember(i, type, matches, depth + 1));
    }

    /// <summary><c>ConstantBuffer</c> の配列の、エラーになる要素の参照か。</summary>
    /// <remarks>
    /// 要素の番号が、構造体のメンバーの番号として扱われる。このため、番号がメンバーの数より小さい定数の場合だけエラーにならない。
    /// 6.6 では、番号が <c>static</c> のメンバーに当たる場合もエラーになる。
    /// </remarks>
    public bool IsBrokenElement(IdentifierExpressionSyntax identifier, VariableDeclaratorSyntax variable, string type, UnityVersionBand? band)
    {
        if (identifier.Parent is not ElementAccessExpressionSyntax { Index: { } index } element || element.Target != identifier || StructureOf(type) is not { } structure)
        {
            return false;
        }

        bool isOld = band is UnityVersionBand.Unity2022_3 or UnityVersionBand.Unity2023_2To6_3;

        // 要素の全体のコピーは、2022.3 では番号によらずエラーになる。
        if (band == UnityVersionBand.Unity2022_3 && element.Parent is not (MemberAccessExpressionSyntax or ElementAccessExpressionSyntax))
        {
            return true;
        }

        if (ShaderSyntaxFacts.CountArrayDimensions(variable.AllArrayRanks) > 1 || structure.BaseTypeName is not null)
        {
            return isOld;
        }

        int count = (isOld ? structure.Fields : FieldsOf(structure)).Sum(f => f.Variables.Count());

        if (constants.Evaluate(index) is { } constant)
        {
            return constant.Value >= count;
        }

        // ループの変数を使用する添字は、ループが展開されると定数になる。
        ForStatementSyntax? loop = index.Ancestors().OfType<ForStatementSyntax>()
            .FirstOrDefault(l => IndexRangeAnalyzer.CounterOf(l) is { } own && index.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == own.Name));

        if (loop is null || loop.Attributes.Any(a => a.Is("loop")) || IndexRangeAnalyzer.CounterOf(loop) is not { } counter)
        {
            return true;
        }

        try
        {
            return IndexRangeAnalyzer.ValuesOf(loop, constants)?.Any(value =>
            {
                constants.Assumed[counter] = value;
                return constants.Evaluate(index) is { } iterated && iterated.Value >= count;
            }) == true;
        }
        finally
        {
            constants.Assumed.Remove(counter);
        }
    }

    /// <summary>構造体のメンバーに含まれる、メンバーが存在しない構造体の名前。</summary>
    private string? EmptyIn(string type, int depth = 0)
        => depth < MaxDepth && StructureOf(type) is { } structure
            ? FieldsOf(structure).Select(f => IsEmpty(f.Type.Name) ? f.Type.Name : EmptyIn(f.Type.Name, depth + 1)).FirstOrDefault(e => e is not null)
            : null;

    private bool EndsWithEmpty(string type, int depth = 0)
        => depth < MaxDepth && StructureOf(type) is { } structure && FieldsOf(structure).LastOrDefault() is { } last && (IsEmpty(last.Type.Name) || EndsWithEmpty(last.Type.Name, depth + 1));

    private VariableDeclarationSyntax? FieldOf(string type, string name, int depth = 0)
        => depth < MaxDepth && StructureOf(type) is { } structure
            ? FieldsOf(structure).FirstOrDefault(f => f.Variables.Any(v => v.Name == name)) ?? (structure.BaseTypeName is { } parent ? FieldOf(parent, name, depth + 1) : null)
            : null;

    private bool IsDouble(string type) => compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.BaseName == "double";

    private StructDeclarationSyntax? StructureOf(string type) => program.Structs.Where(s => s.Name == type).ToArray() is [{ } structure] ? structure : null;

    private static IEnumerable<VariableDeclarationSyntax> FieldsOf(StructDeclarationSyntax structure) => structure.Fields.Where(f => !f.HasModifier("static"));

    private static ExpressionSyntax ElementOf(ExpressionSyntax value)
    {
        while (value.Parent is ElementAccessExpressionSyntax element && element.Target == value)
        {
            value = element;
        }

        return value;
    }
}
