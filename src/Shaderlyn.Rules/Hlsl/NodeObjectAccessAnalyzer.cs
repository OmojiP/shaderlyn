using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>ワークグラフのノードのレコードと出力 (<c>DispatchNodeInputRecord</c>・<c>NodeOutput</c> など) に存在しない、メソッド・メンバー・添字の使用を報告する (HL0404)。</summary>
/// <remarks>規則は DXC 1.10 の実測に基づく。読み取り専用のレコードへの書き込みは HL0365 が報告する。</remarks>
internal sealed class NodeObjectAccessAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidNodeObjectAccess;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case ElementAccessExpressionSyntax element when Find(element.Target, scope) is ({ HasSubscript: false } found, { } name, _):
                scope.Report(element, element.OpenBracket, HlslCompilerSet.Dxc, $"{name} は添字で参照できません" + (found.HasRecord ? "。レコードは Get() で取得してください" : string.Empty));
                break;

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member when Find(member.Target, scope) is ({ } found, { } name, var record):
                CheckMember(member, found, name, record, scope);
                break;
        }
    }

    private static void CheckMember(MemberAccessExpressionSyntax member, HlslNodeObjects.NodeObject found, string name, string? record, Scope scope)
    {
        if (!found.Methods.TryGetValue(member.Name, out (int Minimum, int Maximum) range))
        {
            string hint = found.HasRecord ? $"。レコードのメンバーは Get().{member.Name} で取得してください"
                : found.Element is not null ? $"。添字で {found.Element} を取得してから使用してください"
                : string.Empty;
            bool isRecordField = record is not null && scope.Binder.TryGetStructField(record, member.Name, out _, out _);
            scope.Report(member, member.NameToken, HlslCompilerSet.Dxc, $"{name} に '{member.Name}' は存在しません" + (isRecordField || found.Element is not null ? hint : string.Empty));
            return;
        }

        if (member.Parent is not InvocationExpressionSyntax invocation || !ReferenceEquals(invocation.Target, member))
        {
            return;
        }

        int count = invocation.ArgumentExpressions.Count();

        if (count < range.Minimum || count > range.Maximum)
        {
            string expected = range.Minimum == range.Maximum ? $"{range.Minimum}" : $"{range.Minimum} 個か {range.Maximum}";
            scope.Report(member, member.NameToken, HlslCompilerSet.Dxc, $"{name}.{member.Name} の引数は {expected} 個です ({count} 個を渡しています)");
        }
        else if (member.Name == "FinishedCrossGroupSharing" && record is not null
                 && scope.Program.Structs.Where(s => s.Name == record).ToArray() is [{ } structure]
                 && !structure.Attributes.Any(a => a.Name.Equals("NodeTrackRWInputSharing", StringComparison.OrdinalIgnoreCase)))
        {
            scope.Report(member, member.NameToken, HlslCompilerSet.Dxc, $"FinishedCrossGroupSharing を呼び出すには、レコードの構造体 {record} に [NodeTrackRWInputSharing] を付けてください");
        }
    }

    /// <summary>式の値の、レコードか出力の型を求める。</summary>
    /// <returns>型と、その名前と、レコードの型の名前。該当しない場合は <see langword="null"/>。</returns>
    internal static (HlslNodeObjects.NodeObject Object, string Name, string? Record)? Find(ExpressionSyntax expression, Scope scope)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Find(parenthesized.Expression, scope);

            case IdentifierExpressionSyntax identifier:
                return scope.Binder.ResolveName(identifier).Candidates is [{ Type: { IsArray: false } type }]
                    && HlslNodeObjects.Find(type.TypeName) is { } found
                    && !scope.Binder.IsStructType(type.TypeName)
                        ? (found, type.TypeName, type.TemplateArgument)
                        : null;

            case ElementAccessExpressionSyntax element:
                return Find(element.Target, scope) is ({ Element: { } name }, _, var record) ? (HlslNodeObjects.Find(name)!, name, record) : null;

            case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "GetThreadNodeOutputRecords" or "GetGroupNodeOutputRecords" } method }:
                return Find(method.Target, scope) is ({ } output, _, var element2) && output.Methods.ContainsKey(method.Name)
                    ? (HlslNodeObjects.Find(method.Name[3..])!, method.Name[3..], element2)
                    : null;

            default:
                return null;
        }
    }
}
