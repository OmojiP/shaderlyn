using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>ワークグラフのノードのレコードと出力を、型の異なる変数に代入しているコードを報告する (HL0381)。</summary>
/// <remarks>規則は DXC 1.10 の実測に基づく。DXC は、レコードの構造体が同じでも、グループの出力とスレッドの出力を変換しない。</remarks>
internal sealed class NodeRecordConversionAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.ObjectNotConvertible;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case VariableDeclaratorSyntax { IsArray: false, Initializer: { } value, Parent: VariableDeclarationSyntax { Type: { } type } }
                when HlslNodeObjects.Find(type.Name) is not null && !scope.Binder.IsStructType(type.Name):
                Compare(value, type.Name, ExpressionTypeBinder.GetTemplateArgument(type), scope);
                break;

            case AssignmentExpressionSyntax { OperatorToken.Text: "=" } assignment when NodeObjectAccessAnalyzer.Find(assignment.Left, scope) is { } target:
                Compare(assignment.Right, target.Name, target.Record, scope);
                break;
        }
    }

    private static void Compare(ExpressionSyntax value, string name, string? record, Scope scope)
    {
        if (NodeObjectAccessAnalyzer.Find(value, scope) is { } source
            && (source.Name != name || (source.Record is not null && record is not null && source.Record != record && IsPlain(source.Record, scope) && IsPlain(record, scope)))
            && value.DescendantTokens().FirstOrDefault() is { } at)
        {
            scope.Report(value, at, HlslCompilerSet.Dxc, $"{Describe(source.Name, source.Record)} の値を {Describe(name, record)} に変換できません。同じ型の変数を使用してください。");
        }
    }

    /// <summary>別名でなく、宣言した構造体の名前か。</summary>
    private static bool IsPlain(string record, Scope scope) => scope.Binder.IsStructType(record) && !scope.Program.Tree.Root.TypeAliases.ContainsKey(record);

    private static string Describe(string name, string? record) => record is null ? name : $"{name}<{record}>";
}
