using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

internal sealed partial class SlangConversionAnalyzer
{
    private sealed partial class Checker
    {
        /// <summary><c>Optional</c>・<c>Tuple</c>・列挙型の値に使用できない演算子。利用者が演算子を定義している場合は対象から除く。</summary>
        /// <remarks>slangc 2026.19 で、演算子と被演算子の組を確認した。</remarks>
        private void CheckOperands(ExpressionSyntax expression)
        {
            if (_declaresOperators || _declaresConversions)
            {
                return;
            }

            switch (expression)
            {
                case PrefixUnaryExpressionSyntax { OperatorToken: { Text: "!" or "-" or "+" or "~" or "++" or "--" } symbol } unary
                    when TypeOf(unary.Operand) is { } operand && (operand.Kind is Kind.Optional or Kind.Tuple || (operand.Kind == Kind.Array && symbol.Text == "!")):
                    ReportOperator(symbol, operand.Display);
                    break;

                case PostfixUnaryExpressionSyntax postfix when TypeOf(postfix.Operand) is { Kind: Kind.Optional or Kind.Tuple } changed:
                    ReportOperator(postfix.OperatorToken, changed.Display);
                    break;

                case BinaryExpressionSyntax { OperatorToken.Text: not "," } binary:
                    CheckBinaryOperands(binary, TypeOf(binary.Left), TypeOf(binary.Right));
                    break;

                case AssignmentExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.EqualsToken } compound:
                    CheckCompoundOperands(compound, TypeOf(compound.Left), TypeOf(compound.Right));
                    break;

                case ConditionalExpressionSyntax conditional
                    when TypeOf(conditional.WhenTrue) is { } whenTrue && TypeOf(conditional.WhenFalse) is { } whenFalse
                         && (whenTrue.Kind is Kind.Optional or Kind.Tuple ? whenFalse : whenFalse.Kind is Kind.Optional or Kind.Tuple ? whenTrue : default) is { Kind: Kind.Numeric or Kind.Enumeration, Name: not null }:
                    Report(SlangRuleDescriptors.WrongOperandTypes, conditional, $"?: の 2 つの値の型が一致しません ({whenTrue.Display} と {whenFalse.Display})。");
                    break;
            }
        }

        private void CheckBinaryOperands(BinaryExpressionSyntax binary, Value? left, Value? right)
        {
            string symbol = binary.OperatorToken.Text;

            // Optional と none の == と、Tuple どうしの比較は使用できる。
            if (left is { Kind: Kind.Optional } || right is { Kind: Kind.Optional })
            {
                bool isTest = symbol is "==" or "!=" && (left is { Kind: Kind.None } || right is { Kind: Kind.None });

                if (!isTest)
                {
                    ReportOperator(binary.OperatorToken, (left is { Kind: Kind.Optional } ? left : right)!.Value.Display);
                }
            }
            else if (left is { Kind: Kind.Tuple } || right is { Kind: Kind.Tuple })
            {
                if (left is not null && right is not null && !(symbol is "==" or "!=" or "<" or ">" or "<=" or ">=" && left.Value.Kind == right.Value.Kind))
                {
                    ReportOperator(binary.OperatorToken, (left is { Kind: Kind.Tuple } ? left : right)!.Value.Display);
                }
            }
            else if (symbol is "<<" or ">>" && (left is { Kind: Kind.Enumeration } || right is { Kind: Kind.Enumeration }))
            {
                Value enumeration = (left is { Kind: Kind.Enumeration } ? left : right)!.Value;
                Report(SlangRuleDescriptors.WrongOperandTypes, binary, $"演算子 '{symbol}' は、列挙型 {enumeration.Name} の値に使用できません。int(…) などで型変換してください。");
            }
            else if (symbol is "+" or "-" or "*" or "/" or "%" && left is { Kind: Kind.Enumeration } first && right is { Kind: Kind.Enumeration } second && first.Name != second.Name)
            {
                Report(SlangRuleDescriptors.WrongOperandTypes, binary, $"異なる列挙型 {first.Name} と {second.Name} の値を計算できません。int(…) などで型変換してください。");
            }
        }

        private void CheckCompoundOperands(AssignmentExpressionSyntax compound, Value? left, Value? right)
        {
            string symbol = compound.OperatorToken.Text;

            if (left is { Kind: Kind.Optional or Kind.Tuple } changed)
            {
                ReportOperator(compound.OperatorToken, changed.Display);
                return;
            }

            if (right is not { Kind: Kind.Enumeration } value)
            {
                return;
            }

            // int の列挙型は int の変数だけに、uint の列挙型は uint の変数だけに計算できる。シフトは使用できない。
            bool isInvalid = left switch
            {
                { Kind: Kind.Numeric, Name: var name } => ShapeOf(name) is { BaseName: not "bool" } && (symbol is "<<=" or ">>=" || !AcceptsEnum(name, value.Name) || ShapeOf(name) is not { Kind: ShaderNumericKind.Scalar }),
                { Kind: Kind.Enumeration, Name: var name } => name != value.Name && symbol is ("|=" or "&=" or "^="),
                _ => false,
            };

            if (isInvalid)
            {
                Report(SlangRuleDescriptors.WrongOperandTypes, compound,
                    $"演算子 '{symbol}' で、{left!.Value.Name} の変数に列挙型 {value.Name} の値を計算できません。{left.Value.Name}(…) で型変換してください。");
            }
        }

        private void ReportOperator(ShaderSyntaxToken symbol, string operand)
        {
            if (compilation.IsReportable(symbol) && symbol.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Core.Diagnostics.Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, location,
                    $"演算子 '{symbol.Text}' は {operand} の値に使用できません。{(operand.StartsWith("Optional", StringComparison.Ordinal) ? ".value で値を取り出してください。" : "要素を指定してください。")}"));
            }
        }
    }
}
