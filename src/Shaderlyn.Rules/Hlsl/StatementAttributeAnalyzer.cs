using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics.Conditional;

namespace Shaderlyn.Rules;

/// <summary>ループと分岐の属性 (<c>[loop]</c>・<c>[unroll]</c>・<c>[branch]</c>・<c>[flatten]</c> など) の、誤った組み合わせと引数を報告する (HL0603)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 で、属性のすべての組をコンパイルした結果に基づく。DXC だけが、属性の名前の大文字と小文字を区別しない。</remarks>
internal sealed class StatementAttributeAnalyzer : HlslNodeAnalyzer
{
    private static readonly ImmutableArray<string> SwitchForms = ["branch", "flatten", "call", "forcecase"];

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidStatementAttribute;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        ImmutableArray<AttributeSyntax> attributes = node switch
        {
            ForStatementSyntax statement => statement.Attributes,
            WhileStatementSyntax statement => statement.Attributes,
            DoWhileStatementSyntax statement => statement.Attributes,
            IfStatementSyntax statement => statement.Attributes,
            SwitchStatementSyntax statement => statement.Attributes,
            _ => [],
        };

        // DXC は、ループでない文の [unroll] の引数も検査する。
        if (node is StatementSyntax { LeadingAttributes.IsEmpty: false } other and not LocalDeclarationStatementSyntax)
        {
            foreach (AttributeSyntax attribute in other.LeadingAttributes)
            {
                if (attribute.Is("unroll") && attribute.ArgumentTokens is [{ Kind: ShaderSyntaxKind.StringLiteralToken }])
                {
                    scope.Report(node, attribute.NameToken, HlslCompilerSet.Dxc, "[unroll] の回数は整数の定数にしてください");
                }
            }
        }

        ConditionMap? conditions = attributes.Length > 1 ? scope.Compilation.GetConditionMap() : null;

        for (int i = 0; i < attributes.Length; i++)
        {
            AttributeSyntax attribute = attributes[i];

            bool isUnroll = attribute.Is("unroll");
            // FXC は、大文字を含む名前の属性を無視する。
            HlslCompilerSet known = attribute.Name == "unroll" ? HlslCompilerSet.Both : HlslCompilerSet.Dxc;

            if (isUnroll && attribute.ArgumentTokens is [{ Kind: ShaderSyntaxKind.MinusToken }, { Kind: ShaderSyntaxKind.NumericLiteralToken }])
            {
                if (scope.Compilation.EmitsSpirv())
                {
                    continue;
                }

                // DXC は、1 回も繰り返さないループを、属性を調べる前に取り除く。
                bool isRemoved = node is ForStatementSyntax loop && IndexRangeAnalyzer.ValuesOf(loop, scope.Constants) is { Count: 0 };
                scope.Report(attribute, attribute.NameToken, known & (isRemoved ? HlslCompilerSet.Fxc : HlslCompilerSet.Both), "[unroll] の回数を負の値にはできません");
            }
            else if (isUnroll && !attribute.ArgumentTokens.IsEmpty
                     && HlslTokenExpression.Create(attribute.ArgumentTokens, attribute, scope.IsNumeric) is { } count)
            {
                if (ArraySizeAnalyzer.DependsOnVariable(count, attribute, scope))
                {
                    scope.Report(attribute, attribute.NameToken, known & HlslCompilerSet.Fxc, "[unroll] の回数は定数にしてください");
                }
                // DXC は、名前で始まる引数を、名前 1 つとして解析する。
                else if (attribute.ArgumentTokens is [{ Kind: ShaderSyntaxKind.IdentifierToken } first, { Kind: not ShaderSyntaxKind.CommaToken }, ..]
                         && IsDeclared(first, count, scope))
                {
                    scope.Report(attribute, attribute.NameToken, HlslCompilerSet.Dxc, "[unroll] の回数の式は、名前で始められません。式を括弧で囲んでください");
                }
            }
            else if (attribute is { OpenParen: not null, ArgumentTokens.IsEmpty: true })
            {
                scope.Report(attribute, attribute.NameToken, HlslCompilerSet.Fxc, $"[{attribute.Name}()] には引数が必要です。引数を省略する場合は、括弧も省略してください");
            }

            for (int j = 0; j < i; j++)
            {
                (HlslCompilerSet rejecting, string message) = Compare(attributes[j].Name, attribute.Name, node is SwitchStatementSyntax);

                if (rejecting == HlslCompilerSet.None)
                {
                    continue;
                }

                // 構成によって片方だけが存在する場合は、一緒に使用していない。
                SymbolCondition both = conditions!.GetCondition(attribute).And(conditions.GetCondition(attributes[j]));

                if (!both.IsUnknown && conditions.IsPossible(both))
                {
                    scope.Report(attribute, attribute.NameToken, rejecting, message, both);
                    break;
                }
            }
        }
    }

    /// <summary>名前が、変数か組み込み関数を指すか。ほかの名前は、コンパイル時に定義されるマクロの可能性がある。</summary>
    private static bool IsDeclared(ShaderSyntaxToken name, ExpressionSyntax expression, Scope scope)
        => scope.Compilation.TypeSystem.TryGetIntrinsicArity(name.Text, out _)
           || (expression.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().FirstOrDefault(i => ReferenceEquals(i.Identifier, name)) is { } identifier
               && !scope.Binder.ResolveName(identifier).Candidates.IsDefaultOrEmpty);

    private static (HlslCompilerSet Rejecting, string Message) Compare(string first, string second, bool isSwitch)
    {
        if (first == second)
        {
            return (HlslCompilerSet.Fxc, $"属性 [{second}] が重複しています");
        }

        HlslCompilerSet rejecting = HlslCompilerSet.None;

        if (Conflicts(first.ToLowerInvariant(), second.ToLowerInvariant()))
        {
            rejecting |= HlslCompilerSet.Dxc;
        }

        if (Conflicts(first, second) || (isSwitch && SwitchForms.Contains(first) && SwitchForms.Contains(second)))
        {
            rejecting |= HlslCompilerSet.Fxc;
        }

        return (rejecting, $"属性 [{first}] と [{second}] は一緒に使用できません");
    }

    private static bool Conflicts(string first, string second)
        => (first, second) is ("unroll", "loop" or "fastopt") or ("loop" or "fastopt", "unroll") or ("branch", "flatten") or ("flatten", "branch");
}
