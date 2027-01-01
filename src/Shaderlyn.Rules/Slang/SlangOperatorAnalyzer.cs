using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の、形の合わない値どうしの組み込みの演算子、浮動小数のビット演算・シフト、構造体・リソース・配列・文字列・関数の名前への組み込みの演算子を検査する (SG0301)。条件の値 (SG0311) も見る。</summary>
/// <remarks>
/// 非スカラー同士では同じ形が必要。
/// 単一成分とスカラーは他の形と組み合わせられる。
/// 利用者定義演算子、構成依存・不明の型、GLSL 形式、および <c>import glsl;</c> により行列積になる <c>*</c> は対象外。
/// </remarks>
internal sealed class SlangOperatorAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.WrongOperandTypes, SlangRuleDescriptors.ScalarConditionExpected];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(program.Tree.Text.ToString(), @"^\s*#\s*version\b", System.Text.RegularExpressions.RegexOptions.Multiline))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            ShaderTypeSystem types = binder.TypeSystem;

            // 利用者が定義した演算子 (operator+ など)。その演算子の組み込みの決まりは見ない。
            HashSet<string> userOperators = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()
                .Where(f => f.Name.StartsWith("operator", StringComparison.Ordinal))
                .Select(f => f.Name["operator".Length..].Trim())];

            HashSet<string> structs = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>()
                .Where(s => s.Keyword.Text is "struct" or "class" && s.NameToken is not null)
                .Select(s => s.NameToken!.Text)];

            // 演算子を持たないと言える構造体 (基底を書かないもの)。IArithmetic・IComparable などに適合すると、標準ライブラリの演算子 (T operator+<T : IArithmetic>) が働く。
            HashSet<string> plainStructs = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>()
                .Where(s => s.Keyword.Text is "struct" or "class" && s.NameToken is not null && s.ColonToken is null)
                .Select(s => s.NameToken!.Text)];
            plainStructs.ExceptWith(program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>()
                .Where(s => s.ColonToken is not null && s.NameToken is not null)
                .Select(s => s.NameToken!.Text));

            SlangOpenTypes open = SlangOpenTypes.Of(compilation);
            HlslAggregateTypes aggregates = new(compilation, program);

            // 列挙型と、その基になる型 (書かなければ int)。同じ名前が 2 つあれば決められないので外す。
            Dictionary<string, string?> enums = new(StringComparer.Ordinal);

            foreach (EnumDeclarationSyntax enumeration in program.Tree.Root.DescendantNodesAndSelf().OfType<EnumDeclarationSyntax>())
            {
                if (enumeration.NameToken is { } enumName)
                {
                    string baseType = enumeration.BaseTypeTokens.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken)?.Text ?? "int";
                    enums[enumName.Text] = enums.ContainsKey(enumName.Text) ? null : baseType;
                }
            }
            bool extendsOperators = program.Tree.Root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>()
                .Any(d => d.Tokens.Any(t => t.Text == "operator" || t.Text.StartsWith("operator", StringComparison.Ordinal)));

            // リソース・文字列などと、数値の枝。
            string? DescribeObjectBranch(ConditionalExpressionSyntax branches)
            {
                (string? whenTrue, string? whenFalse) = (DescribeObject(compilation, binder, aggregates, branches.WhenTrue), DescribeObject(compilation, binder, aggregates, branches.WhenFalse));
                return whenTrue is not null && ShapeOf(binder, types, branches.WhenFalse) is { } falseShape ? $"{whenTrue.Trim()} と {Describe(falseShape)}"
                    : whenFalse is not null && ShapeOf(binder, types, branches.WhenTrue) is { } trueShape ? $"{Describe(trueShape)} と {whenFalse.Trim()}"
                    : null;
            }

            foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                // 条件 (if・while・for・do の条件) は、スカラーでなければならない (E30019)。?: の条件と ! の値は、ベクトルと行列なら成分ごとに働くが、構造体と資源の型は誤り (E39999)。
                (ShaderSyntaxToken at, ExpressionSyntax value)? condition = node switch
                {
                    IfStatementSyntax statement => (statement.IfKeyword, statement.Condition),
                    WhileStatementSyntax statement => (statement.WhileKeyword, statement.Condition),
                    DoWhileStatementSyntax statement => (statement.WhileKeyword, statement.Condition),
                    ForStatementSyntax { Condition: { } forCondition } statement => (statement.ForKeyword, forCondition),
                    ConditionalExpressionSyntax conditional => (conditional.QuestionToken, conditional.Condition),
                    PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.ExclamationToken } not => (not.OperatorToken, not.Operand),
                    _ => null,
                };

                if (condition is var (conditionAt, conditionValue)
                    && !userOperators.Contains("!")
                    && DescribeNonScalar(binder, types, structs, conditionValue, numericAllowed: conditionAt.Text is "!" or "?") is { } what
                    && compilation.IsReportable(conditionAt)
                    && conditionAt.GetLocation() is { } conditionLocation)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        SlangRuleDescriptors.ScalarConditionExpected,
                        conditionLocation,
                        $"{(conditionAt.Text == "!" ? "演算子 '!' の値" : conditionAt.Text == "?" ? "?: の条件" : $"{conditionAt.Text} の条件")}はスカラーでなければなりません (今は{what})。"));
                }

                (ShaderSyntaxToken op, ExpressionSyntax left, ExpressionSyntax right)? operation = node switch
                {
                    BinaryExpressionSyntax binary when IsChecked(binary.OperatorToken.Kind) => (binary.OperatorToken, binary.Left, binary.Right),
                    AssignmentExpressionSyntax assignment when IsCheckedAssignment(assignment.OperatorToken.Kind) => (assignment.OperatorToken, assignment.Left, assignment.Right),
                    _ => null,
                };

                // ?: の 2 つの枝の型が合わない (E39999・E30019)。
                if (node is ConditionalExpressionSyntax branches
                    && (DescribeBranchMismatch(binder, types, plainStructs, open, enums, branches.WhenTrue, branches.WhenFalse) ?? DescribeObjectBranch(branches)) is { } mismatch
                    && compilation.IsReportable(branches.QuestionToken)
                    && branches.QuestionToken.GetLocation() is { } branchLocation)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, branchLocation,
                        $"?: の 2 つの枝の型 ({mismatch}) が合いません。片方をもう片方の型へ変換してください。"));
                }

                // select(c, a, b) の列挙型の値は、?: の枝と同じ型だけを受け付ける。
                if (node is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "select" } selectName, HasTypeArguments: false } select
                    && select.ArgumentExpressions.ToArray() is [_, var whenTrue, var whenFalse]
                    && compilation.GetFunctionDeclarations("select").IsEmpty
                    && (IsEnumeration(whenTrue) || IsEnumeration(whenFalse))
                    && DescribeBranchMismatch(binder, types, plainStructs, open, enums, whenTrue, whenFalse) is { } choices
                    && compilation.IsReportable(selectName.Identifier)
                    && selectName.GetLocation() is { } selectLocation)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, selectLocation,
                        $"select の 2 つの値の型 ({choices}) が合いません。片方をもう片方の型へ変換してください。"));
                }

                bool IsEnumeration(ExpressionSyntax value) => binder.GetTypesByConfiguration(value) is [{ Type: { } type }] && enums.ContainsKey(type);

                // ?: の条件と枝の成分の数が合わない (E30019・E39999)。
                if (node is ConditionalExpressionSyntax selection
                    && DescribeSelectionMismatch(binder, types, selection) is { } selected
                    && compilation.IsReportable(selection.QuestionToken)
                    && selection.QuestionToken.GetLocation() is { } selectionLocation)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, selectionLocation, $"?: の{selected}"));
                }

                // 構造体の値への組み込みの演算子 (int += S、S * 2、S == S、-S)。利用者が演算子を定義していなければ誤り (E39999・E30019)。
                // extension の本体は読んでいないので、そこで演算子を定義しうるファイル (operator を含む extension) と、メンバーを決められない型は見ない。
                ShaderSyntaxToken? structOperator = operation is var (structToken, _, _) ? structToken
                    : node is PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.MinusToken or ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.TildeToken or ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken } unary ? unary.OperatorToken
                    : node is PostfixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken } postfix ? postfix.OperatorToken
                    : null;
                ExpressionSyntax? onlyOperand = (node as PrefixUnaryExpressionSyntax)?.Operand ?? (node as PostfixUnaryExpressionSyntax)?.Operand;

                // テクスチャ・サンプラー・配列・文字列・関数の名前には、どの組み込みの演算子も使用できない (E39999)。
                if (structOperator is not null
                    && !extendsOperators
                    && !userOperators.Contains(structOperator.Text.TrimEnd('='))
                    && !userOperators.Contains(structOperator.Text)
                    && (operation is var (_, objectLeft, objectRight)
                        ? DescribeObject(compilation, binder, aggregates, objectLeft) ?? DescribeObject(compilation, binder, aggregates, objectRight)
                        : DescribeObject(compilation, binder, aggregates, onlyOperand!)) is { } operand
                    && compilation.IsReportable(structOperator)
                    && structOperator.GetLocation() is { } operandLocation)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, operandLocation,
                        $"演算子 '{structOperator.Text}' は{operand}に使用できません。"));
                    continue;
                }

                if (structOperator is not null
                    && !extendsOperators
                    && !userOperators.Contains(structOperator.Text.TrimEnd('='))
                    && !userOperators.Contains(structOperator.Text)
                    && (operation is var (_, structLeft, structRight)
                        ? StructOperand(binder, plainStructs, open, structLeft) ?? StructOperand(binder, plainStructs, open, structRight)
                        : StructOperand(binder, plainStructs, open, onlyOperand!)) is { } structName
                    && compilation.IsReportable(structOperator)
                    && structOperator.GetLocation() is { } structLocation)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, structLocation,
                        $"演算子 '{structOperator.Text}' は構造体 {structName} の値に使用できません。使用する場合は、operator{structOperator.Text.TrimEnd('=')} を定義してください。"));
                    continue;
                }

                // bool と列挙型の変数の算術の複合代入と、bool の増減 (E30019・E39999)。列挙型の増減は HL0347 が報告する。
                if (((node as AssignmentExpressionSyntax)?.Left ?? onlyOperand) is { } modified
                    && (node is AssignmentExpressionSyntax { OperatorToken.Text: "+=" or "-=" or "*=" or "/=" or "%=" or "<<=" or ">>=" } || structOperator?.Text is "++" or "--")
                    && !extendsOperators
                    && !userOperators.Contains(structOperator!.Text)
                    && !userOperators.Contains(structOperator.Text.TrimEnd('='))
                    && binder.GetTypesByConfiguration(modified) is [{ Type: { } modifiedType }]
                    && (types.TryDescribeNumeric(modifiedType, out ShaderNumericShape modifiedShape) ? modifiedShape.BaseName == "bool" : enums.ContainsKey(modifiedType) && node is AssignmentExpressionSyntax)
                    && !IsArrayValue(binder, modified)
                    && compilation.IsReportable(structOperator)
                    && structOperator.GetLocation() is { } modifiedLocation)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, modifiedLocation,
                        $"演算子 '{structOperator.Text}' は {modifiedType} の変数に使用できません。計算の結果を {modifiedType} に型変換して代入してください。"));
                    continue;
                }

                // ビット演算とシフトは整数 (と bool) に限る。二項の演算はどちらかが浮動小数なら、複合代入は左が浮動小数なら誤り (右は左の型へ変換される)。
                if (operation is var (bitToken, bitLeft, bitRight)
                    && IsBitwise(bitToken.Kind)
                    && !userOperators.Contains(bitToken.Text.TrimEnd('='))
                    && (FloatingOperand(binder, types, bitLeft)
                        ?? (node is BinaryExpressionSyntax ? FloatingOperand(binder, types, bitRight) : null)) is { } floating
                    && compilation.IsReportable(bitToken)
                    && bitToken.GetLocation() is { } bitLocation)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, bitLocation,
                        $"演算子 '{bitToken.Text}' (ビット演算とシフト) には整数の値が必要ですが、{floating} の値を使用しています。"));
                    continue;
                }

                if (node is PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.TildeToken } complement
                    && !userOperators.Contains("~")
                    // 定数の ~1.5 は、畳み込みで整数にしてから計算する。
                    && !complement.Operand.DescendantNodesAndSelf().All(n => n is LiteralExpressionSyntax or ParenthesizedExpressionSyntax)
                    && FloatingOperand(binder, types, complement.Operand) is { } complemented
                    && compilation.IsReportable(complement.OperatorToken)
                    && complement.OperatorToken.GetLocation() is { } complementLocation)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, complementLocation,
                        $"演算子 '~' には整数の値が必要ですが、{complemented} の値を使用しています。"));
                    continue;
                }

                if (operation is not var (token, leftExpression, rightExpression)
                    || userOperators.Contains(token.Text)
                    || userOperators.Contains(token.Text.TrimEnd('='))
                    || ShapeOf(binder, types, leftExpression) is not { } left
                    || ShapeOf(binder, types, rightExpression) is not { } right
                    || IsScalarLike(left)
                    || IsScalarLike(right)
                    || (left.Kind == right.Kind && left.Rows == right.Rows && left.Columns == right.Columns)
                    || (types.MultipliesMatricesAlgebraically && token.Kind is ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.AsteriskEqualsToken
                        && (left.Kind == ShaderNumericKind.Matrix || right.Kind == ShaderNumericKind.Matrix))
                    || !compilation.IsReportable(token)
                    || token.GetLocation() is not { } location)
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(
                    SlangRuleDescriptors.WrongOperandTypes,
                    location,
                    $"演算子 '{token.Text}' は {Describe(left)} と {Describe(right)} に使用できません。形 (成分の数) をそろえてください{(left.Kind != right.Kind ? " (行列の積は mul で書きます)" : "")}。"));
            }
        }
    }

    /// <summary>条件の成分の数が、枝の値と一致しない条件演算子の説明。</summary>
    private static string? DescribeSelectionMismatch(ExpressionTypeBinder binder, ShaderTypeSystem types, ConditionalExpressionSyntax conditional)
    {
        if (Shape(conditional.Condition) is not { } condition || IsScalarLike(condition) || Shape(conditional.WhenTrue) is not { } whenTrue || Shape(conditional.WhenFalse) is not { } whenFalse)
        {
            return null;
        }

        if (condition.Kind == ShaderNumericKind.Matrix)
        {
            return IsScalarLike(whenTrue) && IsScalarLike(whenFalse) ? "条件が行列の場合は、同じ形の行列の値を指定してください。" : null;
        }

        int size = condition.Rows * condition.Columns;
        ShaderNumericShape? other = Differs(whenTrue) ? whenTrue : Differs(whenFalse) ? whenFalse : null;
        return other is { } branch ? $"条件は {size} 成分ですが、枝の値は {branch.Rows * branch.Columns} 成分です。成分の数を揃えるか、all・any で条件をスカラーにしてください。" : null;

        bool Differs(ShaderNumericShape shape) => shape.Kind == ShaderNumericKind.Vector && !IsScalarLike(shape) && shape.Rows * shape.Columns != size;

        ShaderNumericShape? Shape(ExpressionSyntax value)
            => !IsArrayValue(binder, value) && binder.GetTypesByConfiguration(value) is [{ Type: { } type }] && types.TryDescribeNumeric(type, out ShaderNumericShape shape) ? shape : null;
    }

    /// <summary>?: の 2 つの枝の型が合わなければ、その 2 つの型。合うか分からなければ <see langword="null"/>。</summary>
    /// <remarks>
    /// slangc 2026.19 で確かめた: 形の違うベクトル・行列 (float3 と float4)、違う構造体どうし、構造体と数、
    /// 列挙型と、その基になる型でも int でも bool でもない値 (int の列挙型なら uint・float、別の列挙型) は合わない (int と bool は基になる型へ変換される)。
    /// </remarks>
    private static string? DescribeBranchMismatch(
        ExpressionTypeBinder binder,
        ShaderTypeSystem types,
        HashSet<string> plainStructs,
        SlangOpenTypes open,
        Dictionary<string, string?> enums,
        ExpressionSyntax first,
        ExpressionSyntax second)
    {
        if (binder.GetTypesByConfiguration(first) is not [{ Type: { } whenTrue }]
            || binder.GetTypesByConfiguration(second) is not [{ Type: { } whenFalse }]
            || whenTrue == whenFalse
            || IsArrayValue(binder, first)
            || IsArrayValue(binder, second))
        {
            return null;
        }

        bool trueNumeric = types.TryDescribeNumeric(whenTrue, out ShaderNumericShape trueShape);
        bool falseNumeric = types.TryDescribeNumeric(whenFalse, out ShaderNumericShape falseShape);

        if (trueNumeric && falseNumeric)
        {
            return !IsScalarLike(trueShape) && !IsScalarLike(falseShape)
                   && (trueShape.Kind != falseShape.Kind || trueShape.Rows != falseShape.Rows || trueShape.Columns != falseShape.Columns)
                ? $"{whenTrue} と {whenFalse}"
                : null;
        }

        bool IsPlainStruct(string name) => plainStructs.Contains(name) && !open.Contains(name);

        // 構造体どうし (違う名前)、構造体と数・列挙型。
        if (IsPlainStruct(whenTrue) || IsPlainStruct(whenFalse))
        {
            return (IsPlainStruct(whenTrue) || trueNumeric || enums.ContainsKey(whenTrue))
                   && (IsPlainStruct(whenFalse) || falseNumeric || enums.ContainsKey(whenFalse))
                ? $"{whenTrue} と {whenFalse}"
                : null;
        }

        // 列挙型と、基になる型でない値。
        bool Mismatch(string enumName, string other, bool otherNumeric, ShaderNumericShape otherShape)
            => enums.TryGetValue(enumName, out string? baseType) && baseType is not null
               && ((otherNumeric && (otherShape.Kind != ShaderNumericKind.Scalar || (otherShape.BaseName != baseType && otherShape.BaseName is not ("int" or "bool"))))
                   || (enums.ContainsKey(other) && other != enumName));

        return Mismatch(whenTrue, whenFalse, falseNumeric, falseShape) || Mismatch(whenFalse, whenTrue, trueNumeric, trueShape)
            ? $"{whenTrue} と {whenFalse}"
            : null;
    }

    internal static bool IsArrayValue(ExpressionTypeBinder binder, ExpressionSyntax expression)
        => expression is IdentifierExpressionSyntax identifier
           && binder.ResolveName(identifier).Candidates is { IsEmpty: false } candidates
           && candidates.Any(c => c.Type.IsArray);

    /// <summary>演算子を使用できない値 (リソース・配列・文字列・関数の名前) の説明。それ以外か、特定できない場合は <see langword="null"/>。</summary>
    private static string? DescribeObject(ShaderCompilation compilation, ExpressionTypeBinder binder, HlslAggregateTypes aggregates, ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        if (expression is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken })
        {
            return "文字列";
        }

        if (expression is IdentifierExpressionSyntax name && binder.ResolveName(name).Candidates.IsDefaultOrEmpty)
        {
            return compilation.GetFunctionDeclarations(name.Name, binder.Program) is { IsDefaultOrEmpty: false } functions
                   && functions.All(f => f.Parent is CompilationUnitSyntax) && !compilation.UnanalyzedIdentifiers.Contains(name.Name)
                ? $"関数 '{name.Name}' "
                : null;
        }

        return IsPointer(expression) || aggregates.TypeOf(expression) is not { } type ? null
            : type.IsArray ? $"配列 ({type}) "
            : SlangTypeContents.IsShaderResource(type.Name) || type.Name is "SamplerState" or "SamplerComparisonState" ? $" {type.Name} の値"
            : null;

        bool IsPointer(ExpressionSyntax value) => value switch
        {
            IdentifierExpressionSyntax identifier => binder.ResolveName(identifier).Candidates.Any(c => c.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type.IsPointer: true } } or ParameterSyntax { Type.IsPointer: true }),
            ElementAccessExpressionSyntax element => IsPointer(element.Target),

            // フィールドの宣言がポインターかは調べない。
            MemberAccessExpressionSyntax => true,
            _ => false,
        };
    }

    /// <summary>このファイルの構造体の値なら、その型の名前。</summary>
    private static string? StructOperand(ExpressionTypeBinder binder, HashSet<string> structs, SlangOpenTypes open, ExpressionSyntax expression)
    {
        if (expression is IdentifierExpressionSyntax identifier
            && binder.ResolveName(identifier).Candidates is { IsEmpty: false } candidates
            && candidates.Any(c => c.Type.IsArray))
        {
            return null;
        }

        return binder.GetTypesByConfiguration(expression) is [{ Type: { } name }] && structs.Contains(name) && !open.Contains(name) ? name : null;
    }

    private static bool IsBitwise(ShaderSyntaxKind kind) => kind is ShaderSyntaxKind.AmpersandToken or ShaderSyntaxKind.BarToken or ShaderSyntaxKind.CaretToken
        or ShaderSyntaxKind.LessThanLessThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken
        or ShaderSyntaxKind.AmpersandEqualsToken or ShaderSyntaxKind.BarEqualsToken or ShaderSyntaxKind.CaretEqualsToken
        or ShaderSyntaxKind.LessThanLessThanEqualsToken or ShaderSyntaxKind.GreaterThanGreaterThanEqualsToken;

    /// <summary>浮動小数の値なら、その型の名前。そうでないか分からなければ <see langword="null"/>。</summary>
    private static string? FloatingOperand(ExpressionTypeBinder binder, ShaderTypeSystem types, ExpressionSyntax expression)
        => ShapeOf(binder, types, expression) is { } shape
           && shape.BaseName is "float" or "half" or "double" or "min16float" or "min10float" or "float16_t" or "float32_t" or "float64_t"
            ? Describe(shape)
            : null;

    private static bool IsChecked(ShaderSyntaxKind kind) => kind is ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken or ShaderSyntaxKind.AsteriskToken
        or ShaderSyntaxKind.SlashToken or ShaderSyntaxKind.PercentToken or ShaderSyntaxKind.AmpersandToken or ShaderSyntaxKind.BarToken or ShaderSyntaxKind.CaretToken
        or ShaderSyntaxKind.LessThanLessThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken
        or ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.LessThanEqualsToken or ShaderSyntaxKind.GreaterThanEqualsToken
        or ShaderSyntaxKind.EqualsEqualsToken or ShaderSyntaxKind.ExclamationEqualsToken
        or ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken;

    private static bool IsCheckedAssignment(ShaderSyntaxKind kind) => kind is ShaderSyntaxKind.PlusEqualsToken or ShaderSyntaxKind.MinusEqualsToken
        or ShaderSyntaxKind.AsteriskEqualsToken or ShaderSyntaxKind.SlashEqualsToken or ShaderSyntaxKind.PercentEqualsToken
        or ShaderSyntaxKind.AmpersandEqualsToken or ShaderSyntaxKind.BarEqualsToken or ShaderSyntaxKind.CaretEqualsToken
        or ShaderSyntaxKind.LessThanLessThanEqualsToken or ShaderSyntaxKind.GreaterThanGreaterThanEqualsToken;

    /// <summary>スカラーか 1 成分の値か。どの形とも組める。</summary>
    private static bool IsScalarLike(ShaderNumericShape shape) => shape.Kind == ShaderNumericKind.Scalar || shape.Rows * shape.Columns == 1;

    /// <summary>式の数の形。型が分からないか、構成で変わるか、配列なら <see langword="null"/>。</summary>
    private static ShaderNumericShape? ShapeOf(ExpressionTypeBinder binder, ShaderTypeSystem types, ExpressionSyntax expression)
    {
        if (expression is IdentifierExpressionSyntax identifier
            && binder.ResolveName(identifier).Candidates is { IsEmpty: false } candidates
            && candidates.Any(c => c.Type.IsArray))
        {
            return null;
        }

        return binder.GetTypesByConfiguration(expression) is [{ Type: { } name }] && types.TryDescribeNumeric(name, out ShaderNumericShape shape)
            ? shape
            : null;
    }

    /// <summary>条件にできない値なら、その説明。スカラーか、分からなければ <see langword="null"/>。</summary>
    private static string? DescribeNonScalar(ExpressionTypeBinder binder, ShaderTypeSystem types, HashSet<string> structs, ExpressionSyntax expression, bool numericAllowed)
    {
        if (ShapeOf(binder, types, expression) is { } shape)
        {
            return IsScalarLike(shape) || numericAllowed ? null : $" {Describe(shape)}";
        }

        if (expression is IdentifierExpressionSyntax identifier
            && binder.ResolveName(identifier).Candidates is { IsEmpty: false } candidates
            && candidates.Any(c => c.Type.IsArray))
        {
            return null;
        }

        if (binder.GetTypesByConfiguration(expression) is not [{ Type: { } name }])
        {
            return null;
        }

        if (structs.Contains(name))
        {
            return $"構造体 {name}";
        }

        return types.Classify(name) is ShaderTypeClass.Texture2D or ShaderTypeClass.Texture3D or ShaderTypeClass.TextureCube or ShaderTypeClass.Texture2DArray or ShaderTypeClass.TextureCubeArray or ShaderTypeClass.Buffer or ShaderTypeClass.Sampler
            ? $"資源の型 {name}"
            : null;
    }

    private static string Describe(ShaderNumericShape shape) => shape.Kind switch
    {
        ShaderNumericKind.Scalar => shape.BaseName,
        ShaderNumericKind.Matrix => $"{shape.BaseName}{shape.Rows}x{shape.Columns}",
        _ => $"{shape.BaseName}{shape.Columns}",
    };
}
