using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>利用者が定義した列挙型や構造体の型変換と、列挙型に対する演算子を検査する。</summary>
/// <remarks>
/// HLSL 2021 の構造体への変換は、同じ型または派生型を許す。テンプレート構造体は名前だけで型引数を区別できないため対象外。
/// 値の型が構成によって変わる場合は、変換できない構成を添えて報告する。
/// </remarks>
internal sealed class UserTypeConversionAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    /// <remarks>Slang も構造体と数の間を暗黙に変換しない。enum の値は基になる型にだけ変換する (slangc 2026.19)。</remarks>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        HlslRuleDescriptors.EnumValueMismatch,
        HlslRuleDescriptors.ValueNotConvertible,
        HlslRuleDescriptors.ArgumentNotConvertible,
        HlslRuleDescriptors.ReturnNotConvertible,
    ];

    /// <summary>値を受け取る側。</summary>
    /// <param name="Kind">受け取り方。</param>
    /// <param name="TypeName">受け取る側の型名。</param>
    /// <param name="Label">受け取る側を表す言葉 (<c>変数 'm'</c> など)。</param>
    /// <param name="FunctionName">関数の名前 (実引数と return のとき)。</param>
    /// <param name="Index">実引数の位置 (1 から)。</param>
    private readonly record struct Receiver(ReceiverKind Kind, string TypeName, string Label, string? FunctionName = null, int Index = 0)
    {
        /// <summary>初期化する変数の名前。初期化でなければ <see langword="null"/>。</summary>
        public string? VariableName { get; init; }
    }

    /// <summary>値の受け取り方。</summary>
    private enum ReceiverKind
    {
        /// <summary>変数の初期化。</summary>
        Initializer,

        /// <summary>代入。</summary>
        Assignment,

        /// <summary>関数の実引数。</summary>
        Argument,

        /// <summary>return の値。</summary>
        Return,
    }

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 同じコードが Pass ごと・構成ごとに解析されるため、同じ位置を重ねて報告しない。
        Reporter reported = new(compilation);

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (!compilation.IsReportable(node))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            reported.Program = program;

            switch (node)
            {
                case VariableDeclarationSyntax declaration:
                    foreach (VariableDeclaratorSyntax variable in declaration.Variables)
                    {
                        if (!variable.IsArray && variable.Initializer is { } initializer and not InitializerListExpressionSyntax)
                        {
                            Receiver receiver = new(ReceiverKind.Initializer, declaration.Type.Name, $"{declaration.Type.Name} の '{variable.Name}'") { VariableName = variable.Name };
                            CheckConversion(context, binder, receiver, initializer, reported);
                        }
                    }

                    break;

                case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assigned
                    when binder.TypeSystem is not SlangTypeSystem && (UnnamedStructOf(binder, assigned.Left) ?? UnnamedStructOf(binder, assigned.Right)) is not null:
                    CheckUnnamed(assigned);
                    break;

                case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assignment
                    when binder.GetEvaluatorFor(assignment).Evaluate(assignment.Left) is { } target:
                    CheckConversion(context, binder, new Receiver(ReceiverKind.Assignment, target, target), assignment.Right, reported);
                    break;

                case AssignmentExpressionSyntax compound:
                    CheckOperands(context, binder, compound, compound.OperatorToken, [compound.Left, compound.Right], reported);
                    break;

                case ReturnStatementSyntax { Expression: { } value } statement
                    when statement.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function:
                    Receiver returned = new(ReceiverKind.Return, function.ReturnType.Name, $"関数 '{function.Name}' の戻り値", function.Name);
                    CheckConversion(context, binder, returned, value, reported);
                    break;

                // Slang で候補をすべて特定できるメソッド (this. を省いた呼び出しと、型の名前を通した呼び出しを含む)。
                case InvocationExpressionSyntax known when binder.TypeSystem is SlangTypeSystem && HlslMemberCall.Find(compilation, program, known) is not null:
                    CheckMemberCall(known);
                    break;

                case InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } invocation:
                    CheckArguments(context, compilation, binder, invocation, name, reported);
                    break;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access, HasTypeArguments: false } method:
                    if (binder.TypeSystem is HlslTypeSystem && HlslCompilerSets.Of(program.Tree.Hlsl()) == HlslCompilerSet.Fxc)
                    {
                        CheckMemberCall(method);
                        break;
                    }

                    CheckMethodArguments(context, compilation, binder, program, method, access, reported);
                    break;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax } qualified:
                    CheckMemberCall(qualified);
                    break;

                case BinaryExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.CommaToken } binary:
                    CheckOperands(context, binder, binary, binary.OperatorToken, [binary.Left, binary.Right], reported);
                    break;

                case PrefixUnaryExpressionSyntax unary:
                    CheckOperands(context, binder, unary, unary.OperatorToken, [unary.Operand], reported);
                    break;

                case PostfixUnaryExpressionSyntax postfix:
                    CheckOperands(context, binder, postfix, postfix.OperatorToken, [postfix.Operand], reported);
                    break;

                default:
                    break;
            }

            void CheckUnnamed(AssignmentExpressionSyntax assignment)
            {
                string? valueType = binder.GetEvaluatorFor(assignment).Evaluate(assignment.Right);

                if (DescribeUnnamedMismatch(binder, reported.TypesOf(program), assignment, valueType) is { } reason)
                {
                    string target = binder.GetEvaluatorFor(assignment).Evaluate(assignment.Left) ?? "名前のない構造体";
                    ReportStruct(context, new Receiver(ReceiverKind.Assignment, target, target), assignment.Right, valueType ?? "名前のない構造体", reason, reported);
                }
            }

            void CheckMemberCall(InvocationExpressionSyntax call)
            {
                if (HlslMemberCall.Find(compilation, program, call) is { } member)
                {
                    CheckDeclaredArguments(context, compilation, binder, call, member.Name, member.Declarations, reported);
                }
            }
        }

        foreach (Diagnostic diagnostic in reported.Locations.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>
    /// 型が構成によって変わる値について、構成ごとに型を求めて判定する。
    /// </summary>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="node">値を含むノード。</param>
    /// <param name="values">型を求める値。</param>
    /// <param name="reported">報告の先。判定の間、報告に仮定の条件を添える。</param>
    /// <param name="check">仮定の下の評価器で判定する手続き。</param>
    /// <remarks>
    /// 仮定の中で判定しているときは、入れ子にしない (同じ値をすでに仮定ごとに判定している)。
    /// </remarks>
    private static void CheckByAssumption(
        ExpressionTypeBinder binder,
        ShaderSyntaxNode node,
        ImmutableArray<ExpressionSyntax> values,
        Reporter reported,
        Action<ExpressionTypeEvaluator> check)
    {
        if (reported.Assumption is not null)
        {
            return;
        }

        foreach (SymbolCondition assumption in binder.EnumerateAssumptions(node, values, reported.Conditions))
        {
            reported.Assumption = assumption;

            try
            {
                check(binder.GetEvaluatorFor(node, assumption, reported.Conditions));
            }
            finally
            {
                reported.Assumption = null;
            }
        }
    }

    /// <summary>値を、受け取る側の型へ暗黙に変換できるかを検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="receiver">受け取る側。</param>
    /// <param name="value">渡す値。</param>
    /// <param name="reported">報告済みの位置。</param>
    private static void CheckConversion(
        SyntaxTreeAnalysisContext context,
        ExpressionTypeBinder binder,
        Receiver receiver,
        ExpressionSyntax value,
        Reporter reported)
    {
        if (binder.GetEvaluatorFor(value).Evaluate(value) is not { } valueType)
        {
            CheckByAssumption(binder, value, [value], reported, evaluator =>
            {
                if (evaluator.Evaluate(value) is { } assumed)
                {
                    CheckConversion(context, binder, receiver, value, assumed, reported);
                }
            });
            return;
        }

        CheckConversion(context, binder, receiver, value, valueType, reported);
    }

    /// <summary>型の分かった値を、受け取る側の型へ暗黙に変換できるかを検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="receiver">受け取る側。</param>
    /// <param name="value">渡す値。</param>
    /// <param name="valueType">値の型。</param>
    /// <param name="reported">報告の先。</param>
    private static void CheckConversion(
        SyntaxTreeAnalysisContext context,
        ExpressionTypeBinder binder,
        Receiver receiver,
        ExpressionSyntax value,
        string valueType,
        Reporter reported)
    {
        string target = receiver.TypeName;

        if (valueType == target)
        {
            return;
        }

        bool valueIsNumeric = binder.TypeSystem.TryDescribeNumeric(valueType, out _);
        bool targetIsNumeric = binder.TypeSystem.TryDescribeNumeric(target, out _);
        bool valueIsEnum = binder.TryGetEnum(valueType, out EnumInfo? valueEnum);

        // enum の受け取る側には、同じ enum の値しか入らない。
        if (binder.TryGetEnum(target, out EnumInfo? targetEnum))
        {
            if (valueIsNumeric || valueIsEnum)
            {
                ReportEnum(context, value, $"{DescribeReceiver(receiver, DescribeEnum(targetEnum))} に {valueType} は{DescribeVerb(receiver)}。型変換 (({target}) x) を書いてください。", reported);
            }

            return;
        }

        // Slang の enum の値は、基になる型 (書かなければ int) にだけ暗黙に変換される (slangc 2026.19 の E30019)。
        if (valueEnum is not null && targetIsNumeric && binder.TypeSystem is SlangTypeSystem && !IsUnderlying(binder, target, valueEnum.BaseType ?? "int"))
        {
            ReportEnum(context, value, $"{DescribeReceiver(receiver, target)} に {DescribeEnum(valueEnum)} の値は{DescribeVerb(receiver)}。Slang の enum の値は、基になる型 ({valueEnum.BaseType ?? "int"}) にだけ暗黙に変換されます。型変換 ({target}(x)) を書いてください。", reported);
            return;
        }

        // enum class の値は、数へ暗黙に変換されない。
        if (valueEnum is { IsScoped: true } && targetIsNumeric && binder.TypeSystem is not SlangTypeSystem)
        {
            ReportEnum(context, value, $"{DescribeReceiver(receiver, target)} に {DescribeEnum(valueEnum)} の値は{DescribeVerb(receiver)}。enum class の値は数へ暗黙に変換されません。型変換 (({target}) x) を書いてください。", reported);
            return;
        }

        // Slang は HLSL 2021 と同じく、構造体と数の間を暗黙に変換しない (木の HLSL のバージョンに依らない)。
        if ((binder.TypeSystem is SlangTypeSystem || !binder.Program.Tree.Hlsl().Features.ImplicitUserTypeConversion)
            && DescribeStructMismatch(binder, target, targetIsNumeric, valueType, valueIsNumeric) is { } reason)
        {
            ReportStruct(context, receiver, value, valueType, reason, reported);
            return;
        }

        if (binder.TypeSystem is not SlangTypeSystem
            && binder.Program.Tree.Language is HlslLanguageOptions language
            && language.Features.ImplicitUserTypeConversion
            && DescribeImplicitMismatch(binder, reported.TypesOf(binder.Program), HlslCompilerSets.Of(language), target, valueType) is { } different)
        {
            ReportStruct(context, receiver, value, valueType, different, reported);
        }
    }

    /// <summary>Slang の列挙型の値を変換できる型か (基になる型と bool の、スカラーとベクトル)。</summary>
    private static bool IsUnderlying(ExpressionTypeBinder binder, string target, string baseType)
        => target == baseType
           || (binder.TypeSystem.TryDescribeNumeric(target, out ShaderNumericShape shape) && shape.Kind != ShaderNumericKind.Matrix && (shape.BaseName == baseType || shape.BaseName == "bool"));

    /// <summary>名前のない構造体の定義に続けて宣言した変数 (<c>struct { … } s;</c>) の、構造体。</summary>
    private static StructDeclarationSyntax? UnnamedStructOf(ExpressionTypeBinder binder, ExpressionSyntax expression)
        => expression is IdentifierExpressionSyntax identifier
           && binder.ResolveName(identifier).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: StructDeclarationSyntax { NameToken: null } structure } }]
            ? structure
            : null;

    /// <summary>名前のない構造体の変数が関わる代入が成り立たない理由。</summary>
    /// <remarks>DXC は、名前のない構造体への代入では、HLSL 2021 以降でもメンバーの並びが同じ構造体の値を受け付ける。</remarks>
    private static string? DescribeUnnamedMismatch(ExpressionTypeBinder binder, HlslAggregateTypes types, AssignmentExpressionSyntax assignment, string? valueType)
    {
        bool isStrict = !binder.Program.Tree.Hlsl().Features.ImplicitUserTypeConversion;
        StructDeclarationSyntax? source = UnnamedStructOf(binder, assignment.Right);

        if (UnnamedStructOf(binder, assignment.Left) is not { } target)
        {
            return isStrict && binder.GetEvaluatorFor(assignment).Evaluate(assignment.Left) is { } named && binder.IsStructType(named) && !binder.IsTemplateStruct(named)
                ? $"名前のない構造体の値は {named} へ暗黙に変換されません。メンバーごとに代入してください。"
                : null;
        }

        if (source is null && (valueType is null || !binder.IsStructType(valueType)))
        {
            return isStrict && binder.TypeSystem.TryDescribeNumeric(valueType, out _) ? "数は構造体へ暗黙に変換されません。メンバーごとに代入してください。" : null;
        }

        return !ReferenceEquals(source, target)
            && types.CountComponents(target) is { } expected
            && (source is null ? types.CountComponents(new HlslValueType(valueType!, [])) : types.CountComponents(source)) is { } actual
            && expected != actual
                ? "異なる構造体の間で変換できるのは、メンバーの型と数が順番どおりに一致する場合だけです。メンバーごとに代入してください。"
                : null;
    }

    /// <summary>構造体が関わる変換が成り立たない理由を返す (HLSL 2021)。</summary>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="target">受け取る側の型。</param>
    /// <param name="targetIsNumeric">受け取る側が数値型か。</param>
    /// <param name="value">値の型。</param>
    /// <param name="valueIsNumeric">値が数値型か。</param>
    /// <returns>成り立たない理由。成り立つか、判断しないなら <see langword="null"/>。</returns>
    private static string? DescribeStructMismatch(
        ExpressionTypeBinder binder,
        string target,
        bool targetIsNumeric,
        string value,
        bool valueIsNumeric)
    {
        bool targetIsStruct = binder.IsStructType(target);
        bool valueIsStruct = binder.IsStructType(value);

        if ((targetIsStruct && binder.IsTemplateStruct(target)) || (valueIsStruct && binder.IsTemplateStruct(value)))
        {
            return null;
        }

        if (binder.TypeSystem is SlangTypeSystem && DescribeInterfaceMismatch(binder, target, value, valueIsNumeric) is { } mismatch)
        {
            return mismatch;
        }

        // Slang の __init を持つ構造体 (__init で変換できる) は見ない。
        if (binder.TypeSystem is SlangTypeSystem && (IsSlangConvertible(binder, target) || IsSlangConvertible(binder, value)))
        {
            return null;
        }

        if (targetIsStruct && valueIsStruct)
        {
            // 派生した構造体の値は、基底の構造体へ入る (基底の部分だけが残る)。
            return binder.IsDerivedFrom(value, target) is false
                ? $"構造体へは同じ構造体か、そこから派生した構造体の値しか入りません。型変換 (({target}) x) を書いてください。"
                : null;
        }

        if (targetIsStruct && valueIsNumeric)
        {
            return $"数は構造体へ暗黙に変換されません。型変換 (({target}) x) を書くか、メンバーごとに入れてください。";
        }

        return valueIsStruct && targetIsNumeric
            ? "構造体は数へ暗黙に変換されません。メンバーを取り出してください。"
            : null;
    }

    /// <summary>構造体が関わる変換が成り立たない理由を返す (FXC と HLSL 2018 以前の DXC)。</summary>
    /// <returns>成り立たない理由。成り立つか、判断しない場合は <see langword="null"/>。</returns>
    private static string? DescribeImplicitMismatch(
        ExpressionTypeBinder binder, HlslAggregateTypes types, HlslCompilerSet compilers, string target, string value)
    {
        if (types.IsConvertible(new HlslValueType(value, []), new HlslValueType(target, [])) is not false)
        {
            return null;
        }

        if (!binder.IsStructType(target))
        {
            return binder.IsStructType(value) ? "構造体は数へ暗黙に変換されません。メンバーを取り出してください。" : null;
        }

        if (!binder.IsStructType(value))
        {
            return $"数は構造体へ暗黙に変換されません。型変換 (({target}) x) を書くか、メンバーごとに代入してください。";
        }

        // 派生した構造体の値は、DXC だけが基底の構造体へ変換する。
        return binder.IsDerivedFrom(value, target) is not false && compilers != HlslCompilerSet.Fxc
            ? null
            : $"異なる構造体の間で変換できるのは、メンバーの型と数が順番どおりに一致する場合だけです。型変換 (({target}) x) を書くか、メンバーごとに代入してください。";
    }

    /// <summary>Slang のインターフェイスが関わる変換が成り立たない理由を返す (E30019)。成り立つか、判断しないなら <see langword="null"/>。</summary>
    private static string? DescribeInterfaceMismatch(ExpressionTypeBinder binder, string target, string value, bool valueIsNumeric)
    {
        CompilationUnitSyntax root = binder.Program.Tree.Root;
        Slang.SlangConformanceModel model = _conformances.GetValue(root, _ => Slang.SlangConformanceModel.Build(binder.Program.Tree.PreprocessResult.Tokens, binder.TypeSystem));

        if (!model.UserInterfaces.Contains(target))
        {
            // インターフェイスの値は、具体的な型へは戻せない。
            return model.UserInterfaces.Contains(value)
                   && (binder.TypeSystem.TryDescribeNumeric(target, out _) || (binder.IsStructType(target) && !IsSlangConvertible(binder, target)))
                ? $"インターフェイス {value} の値は、{target} へ変換できません。"
                : null;
        }

        if (root.TypeAliases.ContainsKey(value))
        {
            return null;
        }

        bool conforms = model.UserInterfaces.Contains(value)
            ? model.ConformsThrough([value], target)
            : !(valueIsNumeric || binder.IsStructType(value)) || model.Conforms(value, target) != false;

        return conforms ? null : $"{value} はインターフェイス {target} に適合しません。{value} の継承の並びか extension {value} : {target} に、{target} を書いてください。";
    }

    /// <summary>ファイルごとの、型の適合の表。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CompilationUnitSyntax, Slang.SlangConformanceModel> _conformances = [];

    /// <summary>Slang で、暗黙の変換を宣言から決められない型か (インターフェイス、__init を持つ構造体、extension で __init を追加される型)。</summary>
    private static bool IsSlangConvertible(ExpressionTypeBinder binder, string name)
        => binder.Program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>()
               .Any(s => s.NameToken?.Text == name
                         && (s.Keyword.Text == "interface"
                             || s.Members.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == "__init")))
           || binder.Program.Tree.Root.Declarations.OfType<IncompleteDeclarationSyntax>()
               .Any(d => d.Tokens is [{ Text: "extension" or "__extension" }, ..] && d.Tokens.Any(t => t.Text == name) && d.Tokens.Any(t => t.Text == "__init"));

    /// <summary>関数の実引数を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="invocation">呼び出し。</param>
    /// <param name="name">関数の名前。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// 多重定義を選ぶ規則は扱わないので、宣言がどれも同じ仮引数の型を持つ (プロトタイプと定義だけの) 関数に限る。
    /// <c>out</c> / <c>inout</c> の仮引数は、構造体が関わり、継承の関係がない場合だけを対象にする。
    /// </remarks>
    private static void CheckArguments(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        string name,
        Reporter reported)
    {
        // 大域の関数の呼び出しでなければ見ない。取り込みを解決できていなければ、見えていない多重定義があるかもしれない
        // (CallSignatureAnalyzer と同じ)。
        // 組み込み関数と同じ名前の関数 (Slang の mul、HLSL の abs(Struct)) は、合わない実引数なら組み込み関数が選ばれる。
        if (compilation.MayLackOverloadsOf(name, invocation) || binder.CallsNonGlobalFunction(invocation, name)
            || compilation.TypeSystem.IsKnownFunction(name, binder.Program.Tree))
        {
            return;
        }

        CheckDeclaredArguments(context, compilation, binder, invocation, name, compilation.GetFunctionDeclarations(name, binder.Program), reported);
    }

    /// <summary>候補の宣言が分かっている呼び出しの実引数を検査する。</summary>
    private static void CheckDeclaredArguments(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        string name,
        ImmutableArray<FunctionDeclarationSyntax> declarations,
        Reporter reported)
    {
        if (declarations.IsEmpty)
        {
            return;
        }

        string[] shape = [.. declarations[0].ParameterList.Select(p => p.Type.Name)];

        // Slang のジェネリックの多重定義 (T h<T : IA>(T x) と T h<T : IB>(T x)) は、仮引数の型の名前が同じでも別の宣言である。
        if (binder.TypeSystem is SlangTypeSystem && declarations.Length > 1 && declarations.Any(d => !d.GenericParameterTokens.IsDefaultOrEmpty))
        {
            CheckOverloadedArguments(context, compilation, binder, invocation, name, declarations, reported);
            return;
        }

        if (declarations.Any(d => !d.ParameterList.Select(p => p.Type.Name).SequenceEqual(shape)))
        {
            // Slang の多重定義: 実引数の数と仮引数の数が同じ宣言のどれもが、同じ位置の構造体の値を受け取れなければ、合う多重定義が無い (E39999)。
            if (binder.TypeSystem is SlangTypeSystem)
            {
                CheckOverloadedArguments(context, compilation, binder, invocation, name, declarations, reported);
            }
            else
            {
                CheckOverloadedStructs(context, binder, invocation, name, declarations, reported);
            }

            return;
        }

        ParameterSyntax[] parameters = [.. declarations[0].ParameterList];
        ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];

        for (int i = 0; i < parameters.Length && i < arguments.Length; i++)
        {
            ParameterSyntax parameter = parameters[i];

            if (parameter.IsArray || !CanCheckWriteBack(binder, parameter, arguments[i]))
            {
                continue;
            }

            Receiver receiver = new(ReceiverKind.Argument, parameter.Type.Name, $"関数 '{name}' の第 {i + 1} 引数", name, i + 1);

            if (CheckElementStruct(context, binder, receiver, parameter.Type, arguments[i], reported))
            {
                continue;
            }

            CheckConversion(context, binder, receiver, arguments[i], reported);
        }
    }

    /// <summary>構造体のメソッドの呼び出し (<c>w.poke(1.0, t)</c>) の実引数を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="program">対象のプログラム。</param>
    /// <param name="invocation">呼び出し。</param>
    /// <param name="access">メソッドを選ぶ <c>.</c> の式。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// <para>
    /// 関数の呼び出し (<see cref="CheckArguments"/>) と同じ規則で、受け取る側の値の型の構造体に書いたメソッドだけを候補にする
    /// (slangc 2026.19 の E30019・E39999「no overload for 'poke' applicable to arguments of type (float, Test)」)。
    /// </para>
    /// <para>
    /// 候補がそろっていると分かる構造体だけを見る。 基底の型を持つもの、ジェネリックのもの、<c>extension</c> でメソッドを足せるもの、
    /// 取り込んだファイルの構造体 (見えていない宣言があるかもしれない) は見ない。
    /// </para>
    /// </remarks>
    private static void CheckMethodArguments(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        AnalyzedProgram program,
        InvocationExpressionSyntax invocation,
        MemberAccessExpressionSyntax access,
        Reporter reported)
    {
        if (binder.TypeSystem is not SlangTypeSystem && binder.Program.Tree.Hlsl().Features.ImplicitUserTypeConversion)
        {
            return;
        }

        if (binder.GetEvaluatorFor(access.Target).Evaluate(access.Target) is not { } ownerType
            || program.Structs.Where(s => s.Name == ownerType).ToArray() is not [{ Keyword.Text: "struct" or "class" } owner]
            || owner.BaseType is not null
            || !owner.GenericParameterTokens.IsDefaultOrEmpty
            || IsSlangConvertible(binder, ownerType)
            || owner.FirstToken?.Source.FilePath != compilation.Text.FilePath)
        {
            return;
        }

        ImmutableArray<FunctionDeclarationSyntax> methods = [.. owner.Members.OfType<FunctionDeclarationSyntax>().Where(m => m.Name == access.Name)];

        if (methods.IsEmpty || methods.Any(m => !m.GenericParameterTokens.IsDefaultOrEmpty))
        {
            return;
        }

        string name = $"{ownerType}.{access.Name}";
        string[] shape = [.. methods[0].ParameterList.Select(p => p.Type.Name)];

        if (methods.Any(m => !m.ParameterList.Select(p => p.Type.Name).SequenceEqual(shape)))
        {
            if (binder.TypeSystem is SlangTypeSystem)
            {
                CheckOverloadedArguments(context, compilation, binder, invocation, name, methods, reported);
            }

            return;
        }

        ParameterSyntax[] parameters = [.. methods[0].ParameterList];
        ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];

        for (int i = 0; i < parameters.Length && i < arguments.Length; i++)
        {
            if (parameters[i].IsArray || !CanCheckWriteBack(binder, parameters[i], arguments[i]))
            {
                continue;
            }

            Receiver receiver = new(ReceiverKind.Argument, parameters[i].Type.Name, $"関数 '{name}' の第 {i + 1} 引数", name, i + 1);
            CheckConversion(context, binder, receiver, arguments[i], reported);
        }
    }

    /// <summary>HLSL の多重定義の呼び出しで、どの宣言も受け取れない構造体の値と、構造体だけを受け取る位置の数値を報告する。</summary>
    private static void CheckOverloadedStructs(
        SyntaxTreeAnalysisContext context,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        string name,
        ImmutableArray<FunctionDeclarationSyntax> declarations,
        Reporter reported)
    {
        ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];
        ParameterSyntax[][] candidates = [.. declarations.Where(d => CallCompatibility.AcceptsArgumentCount(d.ParameterList, arguments.Length)).Select(d => d.ParameterList.ToArray())];
        HlslAggregateTypes types = reported.TypesOf(binder.Program);

        for (int i = 0; candidates.Length > 0 && i < arguments.Length; i++)
        {
            int index = i;

            if (types.TypeOf(arguments[i]) is not { IsArray: false } value
                || !candidates.All(p => index < p.Length && !p[index].IsArray && CanCheckWriteBack(binder, p[index], arguments[index]) && Rejects(p[index].Type.Name)))
            {
                continue;
            }

            string expected = string.Join("・", candidates.Select(p => p[index].Type.Name).Distinct(StringComparer.Ordinal));
            ReportStruct(
                context,
                new Receiver(ReceiverKind.Argument, expected, $"関数 '{name}' の第 {i + 1} 引数", name, i + 1),
                arguments[i],
                value.Name,
                "この値を受け取れる多重定義は存在しません。",
                reported);
            return;

            bool Rejects(string target)
            {
                HlslValueType to = new(target, []);

                // HLSL 2021 の DXC は、派生した構造体のほかは、中身が一致しても変換しない。
                return types.IsConvertible(value, to) is false
                    ? binder.IsStructType(value.Name) != binder.IsStructType(target) || binder.IsDerivedFrom(value.Name, target) is false
                    : !binder.Program.Tree.Hlsl().Features.ImplicitUserTypeConversion
                        && value.Name != target
                        && types.IsAggregate(value)
                        && types.IsAggregate(to)
                        && binder.IsDerivedFrom(value.Name, target) is false;
            }
        }
    }

    /// <summary>書き戻す向きも考えたうえで、実引数の変換を判定できるか。</summary>
    /// <remarks>構造体が関わる変換は、継承の関係がなければ、どちらの向きでも可否が同じになる。</remarks>
    private static bool CanCheckWriteBack(ExpressionTypeBinder binder, ParameterSyntax parameter, ExpressionSyntax argument)
    {
        if (!parameter.ModifierTokens.Any(m => m.Text is "out" or "inout"))
        {
            return true;
        }

        if (binder.TypeSystem is SlangTypeSystem || binder.GetEvaluatorFor(argument).Evaluate(argument) is not { } type)
        {
            return false;
        }

        string target = parameter.Type.Name;
        bool typeIsStruct = binder.IsStructType(type);
        bool targetIsStruct = binder.IsStructType(target);

        return typeIsStruct && targetIsStruct
            ? binder.IsDerivedFrom(target, type) is false && binder.IsDerivedFrom(type, target) is false
            : typeIsStruct || targetIsStruct;
    }

    /// <summary>構造体の要素型が異なるバッファー間の引数変換を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="receiver">受け取る側。</param>
    /// <param name="parameterType">仮引数の型。</param>
    /// <param name="value">渡す値。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <returns>報告したなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <see cref="TypeSyntax.Name"/> は要素型を含まないため個別に検査する。
    /// HLSL 2021 と Slang で、宣言を一意に特定できる変数を対象とする。
    /// 構造体の継承による変換も認めない。
    /// 数値要素は別名や 16 ビット型の扱いが異なるため対象外。
    /// </remarks>
    private static bool CheckElementStruct(
        SyntaxTreeAnalysisContext context,
        ExpressionTypeBinder binder,
        Receiver receiver,
        TypeSyntax parameterType,
        ExpressionSyntax value,
        Reporter reported)
    {
        if ((binder.TypeSystem is not SlangTypeSystem && binder.Program.Tree.Hlsl().Features.ImplicitUserTypeConversion)
            || ExpressionTypeBinder.GetTemplateArgument(parameterType) is not { } expected
            || value is not IdentifierExpressionSyntax identifier
            || binder.ResolveName(identifier) is not { Kind: DeclaredNameKind.Local or DeclaredNameKind.Global, Candidates: [{ Type: var declared }] }
            || declared.IsArray
            || declared.TypeName != parameterType.Name
            || declared.TemplateArgument is not { } actual
            || actual == expected
            || !IsPlainStruct(binder, expected)
            || !IsPlainStruct(binder, actual))
        {
            return false;
        }

        ReportStruct(
            context,
            receiver with { TypeName = $"{parameterType.Name}<{expected}>" },
            value,
            $"{declared.TypeName}<{actual}>",
            $"要素の構造体が違うバッファーは別の型で、暗黙には変換されません。要素を {expected} にした変数を渡してください。",
            reported);
        return true;
    }

    /// <summary>テンプレートでも、Slang で変換を宣言から決められない型でもない構造体か。</summary>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="name">型の名前。</param>
    /// <returns>そうなら <see langword="true"/>。</returns>
    private static bool IsPlainStruct(ExpressionTypeBinder binder, string name)
        => binder.IsStructType(name)
           && !binder.IsTemplateStruct(name)
           && !(binder.TypeSystem is SlangTypeSystem && IsSlangConvertible(binder, name));

    /// <summary>多重定義した関数の呼び出しで、構造体の値の実引数を受け取れる宣言が存在しないものを報告する (Slang)。</summary>
    /// <remarks>
    /// 実引数の数と仮引数の数がちょうど同じ宣言だけを候補にする (既定値と可変長の仮引数のある宣言、ジェネリックの宣言があれば見ない)。
    /// 型の分かる構造体の値の実引数について、どの候補の同じ位置の仮引数も、それを受け取れない (数の型か別の構造体) ときに報告する。
    /// </remarks>
    private static void CheckOverloadedArguments(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        string name,
        ImmutableArray<FunctionDeclarationSyntax> declarations,
        Reporter reported)
    {
        ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];

        if (declarations.Any(d => d.ParameterList.Any(p => p.DefaultValue is not null || p.ModifierTokens.Any(m => m.Text is "expand" or "each"))))
        {
            return;
        }

        // ジェネリックの宣言のある多重定義は、候補ごとに、型の仮引数を実引数から決めて制約を確かめる。
        if (declarations.Any(d => !d.GenericParameterTokens.IsDefaultOrEmpty))
        {
            CheckGenericOverloads(context, compilation, binder, invocation, name, declarations, reported);
            return;
        }

        FunctionDeclarationSyntax[] candidates = [.. declarations.Where(d => d.ParameterList.Count() == arguments.Length)];

        if (candidates.Length == 0)
        {
            return;
        }

        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);

        for (int i = 0; i < arguments.Length; i++)
        {
            if (evaluator.Evaluate(arguments[i]) is not { } valueType || binder.TypeSystem.TryDescribeNumeric(valueType, out _))
            {
                continue;
            }

            ParameterSyntax[] parameters = [.. candidates.Select(c => c.ParameterList.ElementAt(i))];

            if (parameters.Any(p => p.IsArray || p.ModifierTokens.Any(m => m.Text is "out" or "inout")))
            {
                continue;
            }

            string?[] reasons = [.. parameters.Select(p => p.Type.Name == valueType ? null
                : DescribeStructMismatch(binder, p.Type.Name, binder.TypeSystem.TryDescribeNumeric(p.Type.Name, out _), valueType, valueIsNumeric: false))];

            if (reasons.All(r => r is not null))
            {
                string accepted = string.Join(" / ", parameters.Select(p => p.Type.Name).Distinct(StringComparer.Ordinal));
                Receiver receiver = new(ReceiverKind.Argument, accepted, $"関数 '{name}' の第 {i + 1} 引数", name, i + 1);
                ReportStruct(context, receiver, arguments[i], valueType, $"どの多重定義もこの位置で {valueType} を受け取りません ({reasons[0]})", reported);
                return;
            }
        }
    }

    /// <summary>ジェネリックの宣言のある多重定義の呼び出しで、どの候補も実引数を受け取れないものを報告する (Slang の E39999)。</summary>
    /// <remarks>
    /// 候補ごとに、実引数の数、型の仮引数でない仮引数の型 (数の型と構造体の取り違え、別の構造体)、型の仮引数に当たる型の食い違い (片方が構造体)、
    /// 型の仮引数の制約 (<c>&lt;T : IFoo&gt;</c>・<c>where T : IFoo</c>・<c>where T == int</c>) を見る。決められないことが 1 つでもある候補は、受け取るものとする。
    /// </remarks>
    private static void CheckGenericOverloads(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        InvocationExpressionSyntax invocation,
        string name,
        ImmutableArray<FunctionDeclarationSyntax> declarations,
        Reporter reported)
    {
        ExpressionSyntax[] arguments = [.. invocation.ArgumentExpressions];
        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);
        string?[] argumentTypes = [.. arguments.Select(a => evaluator.Evaluate(a))];

        // 実引数の変数の型の型引数 (Shape<T> left の T)。ジェネリックの型の、型引数で決まる適合を確かめるのに使う。
        string?[] elements = [.. arguments.Select(a => a is IdentifierExpressionSyntax identifier && binder.ResolveName(identifier).Candidates is [{ Type.TemplateArgument: { } element }] ? element : null)];
        ImmutableArray<ShaderSyntaxToken> tokens = binder.Program.Tree.PreprocessResult.Tokens;
        StructDeclarationSyntax[] declared = [.. binder.Program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>()
            .Where(t => t.Keyword.Text is "struct" or "class" && t.NameToken is not null)];
        HashSet<string> structs = [.. declared.Select(t => t.Name)];
        Dictionary<string, string?> bases = new(StringComparer.Ordinal);

        foreach (StructDeclarationSyntax t in declared)
        {
            bases[t.Name] = bases.ContainsKey(t.Name) ? "?" : t.BaseTypeName;
        }

        // 構造体 derived が、構造体 ancestor を継承しているか (決められなければ true)。
        bool MayDerive(string derived, string ancestor)
        {
            for (int depth = 0; depth < 16 && bases.TryGetValue(derived, out string? next) && next is not null; depth++)
            {
                if (next == ancestor || next == "?")
                {
                    return true;
                }

                derived = next;
            }

            return false;
        }
        Slang.SlangConformanceModel model = Slang.SlangConformanceModel.Build(tokens, compilation.TypeSystem.ForTree(binder.Program.Tree));

        bool IsStruct(string type) => structs.Contains(type);

        // 呼び出しを書いた関数の型の仮引数と、その制約 (Shape<T> の T が外の関数の型の仮引数なら、その制約から届くインターフェイスにだけ適合する)。
        (List<string> Names, Dictionary<string, List<string>> Constraints, Dictionary<string, string> Equalities)? enclosing =
            invocation.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } outer ? ReadGeneric(outer, tokens) : null;

        bool? ElementConforms(string element, string requirement)
            => enclosing is { } e && e.Names.Contains(element)
                ? model.ConformsThrough(e.Constraints.GetValueOrDefault(element) ?? [], requirement)
                : model.Conforms(element, requirement);
        bool IsNumeric(string type) => binder.TypeSystem.TryDescribeNumeric(type, out _);

        // 候補が実引数を受け取れないと言えるか。
        bool Rejects(FunctionDeclarationSyntax candidate)
        {
            ParameterSyntax[] parameters = [.. candidate.ParameterList];

            if (parameters.Length != arguments.Length)
            {
                return true;
            }

            (List<string> names, Dictionary<string, List<string>> constraints, Dictionary<string, string> equalities) = ReadGeneric(candidate, tokens);
            Dictionary<string, string> inferred = new(StringComparer.Ordinal);
            Dictionary<string, int> inferredAt = new(StringComparer.Ordinal);

            for (int i = 0; i < parameters.Length; i++)
            {
                ParameterSyntax parameter = parameters[i];

                if (argumentTypes[i] is not { } argument || parameter.IsArray || parameter.ModifierTokens.Any(m => m.Text is "out" or "inout")
                    || parameter.Type.OpenAngle is not null || !parameter.Type.NestedTypeTokens.IsDefaultOrEmpty)
                {
                    continue;
                }

                string type = parameter.Type.Name;

                if (names.Contains(type))
                {
                    if (inferred.TryGetValue(type, out string? earlier) && earlier != argument && (IsStruct(earlier) || IsStruct(argument)))
                    {
                        return true;
                    }

                    inferred.TryAdd(type, argument);
                    inferredAt.TryAdd(type, i);
                    continue;
                }

                if (type == argument)
                {
                    continue;
                }

                // 数の型と構造体の取り違えと、別の構造体どうし (実引数が仮引数の構造体を継承していれば受け取りうる)。
                if ((IsStruct(argument) && IsNumeric(type)) || (IsNumeric(argument) && IsStruct(type))
                    || (IsStruct(argument) && IsStruct(type) && !MayDerive(argument, type)))
                {
                    return true;
                }
            }

            foreach ((string parameter, string argument) in inferred)
            {
                if (equalities.TryGetValue(parameter, out string? required) && required != argument && (IsStruct(argument) || IsStruct(required) || (IsNumeric(argument) && IsNumeric(required))))
                {
                    return true;
                }

                if (constraints.TryGetValue(parameter, out List<string>? list)
                    && list.Any(c => model.Conforms(argument, c) == false
                                     || (inferredAt.TryGetValue(parameter, out int at) && elements[at] is { } element && model.ConformsInstance(argument, [i => ElementConforms(element, i)], c) == false)))
                {
                    return true;
                }
            }

            return false;
        }

        if (!declarations.All(Rejects) || Array.FindIndex(argumentTypes, t => t is not null && IsStruct(t)) is not (>= 0 and var position))
        {
            return;
        }

        string accepted = string.Join(" / ", declarations.Where(d => d.ParameterList.Count() == arguments.Length).Select(d => d.ParameterList.ElementAt(position).Type.Name).Distinct(StringComparer.Ordinal));
        Receiver receiver = new(ReceiverKind.Argument, accepted.Length > 0 ? accepted : "?", $"関数 '{name}' の第 {position + 1} 引数", name, position + 1);
        ReportStruct(context, receiver, arguments[position], argumentTypes[position]!,
            "どの多重定義も、この呼び出しの実引数を受け取りません (ジェネリックの多重定義は、型の仮引数の制約を満たしません)", reported);
    }

    /// <summary>関数のジェネリックの仮引数の名前と、制約 (<c>: I</c>・<c>where T : I</c>) と、等しさの制約 (<c>where T == int</c>)。</summary>
    private static (List<string> Names, Dictionary<string, List<string>> Constraints, Dictionary<string, string> Equalities) ReadGeneric(FunctionDeclarationSyntax function, ImmutableArray<ShaderSyntaxToken> tokens)
    {
        List<string> names = [];
        Dictionary<string, List<string>> constraints = new(StringComparer.Ordinal);
        Dictionary<string, string> equalities = new(StringComparer.Ordinal);
        ImmutableArray<ShaderSyntaxToken> generic = function.GenericParameterTokens;

        for (int i = 1; i < generic.Length; i++)
        {
            if (generic[i].Kind == ShaderSyntaxKind.IdentifierToken && generic[i - 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken
                && generic[i].Text is not ("let" or "each"))
            {
                names.Add(generic[i].Text);

                if (i + 2 < generic.Length && generic[i + 1].Kind == ShaderSyntaxKind.ColonToken && generic[i + 2].Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    constraints[generic[i].Text] = [generic[i + 2].Text];
                }
            }
        }

        // ) と { の間の where
        int close = tokens.IndexOf(function.CloseParen);

        for (int i = close + 1; close >= 0 && i + 3 < tokens.Length && tokens[i].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken); i++)
        {
            if (tokens[i].Text != "where" || !names.Contains(tokens[i + 1].Text) || tokens[i + 3].Kind != ShaderSyntaxKind.IdentifierToken
                || (i + 4 < tokens.Length && tokens[i + 4].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.DotToken))
            {
                continue;
            }

            if (tokens[i + 2].Kind == ShaderSyntaxKind.ColonToken)
            {
                if (!constraints.TryGetValue(tokens[i + 1].Text, out List<string>? list))
                {
                    constraints[tokens[i + 1].Text] = list = [];
                }

                list.Add(tokens[i + 3].Text);
            }
            else if (tokens[i + 2].Kind == ShaderSyntaxKind.EqualsEqualsToken)
            {
                equalities[tokens[i + 1].Text] = tokens[i + 3].Text;
            }
        }

        return (names, constraints, equalities);
    }

    /// <summary>演算子の被演算子に enum の値があれば、その演算子が使えるかを検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="expression">演算の式。</param>
    /// <param name="operatorToken">演算子。</param>
    /// <param name="operands">被演算子。</param>
    /// <param name="reported">報告済みの位置。</param>
    private static void CheckOperands(
        SyntaxTreeAnalysisContext context,
        ExpressionTypeBinder binder,
        ExpressionSyntax expression,
        ShaderSyntaxToken operatorToken,
        ExpressionSyntax[] operands,
        Reporter reported)
    {
        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(expression);
        string?[] types = [.. operands.Select(evaluator.Evaluate)];

        if (CheckOperands(context, binder, expression, operatorToken, operands, types, reported) || !types.Any(type => type is null))
        {
            return;
        }

        CheckByAssumption(binder, expression, [.. operands.Where((_, i) => types[i] is null)], reported, under =>
            CheckOperands(context, binder, expression, operatorToken, operands, [.. operands.Select(under.Evaluate)], reported));
    }

    /// <summary>型を求めた被演算子について、enum の値に使えない演算子かを検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="expression">演算の式。</param>
    /// <param name="operatorToken">演算子。</param>
    /// <param name="operands">被演算子。</param>
    /// <param name="types">被演算子の型。不明なものは <see langword="null"/>。</param>
    /// <param name="reported">報告の先。</param>
    /// <returns>enum の値を見つけて判定を終えたら <see langword="true"/>。</returns>
    private static bool CheckOperands(
        SyntaxTreeAnalysisContext context,
        ExpressionTypeBinder binder,
        ExpressionSyntax expression,
        ShaderSyntaxToken operatorToken,
        ExpressionSyntax[] operands,
        string?[] types,
        Reporter reported)
    {
        string symbol = operatorToken.Text;
        bool found = false;

        for (int i = 0; i < operands.Length; i++)
        {
            if (types[i] is not { } type || !binder.TryGetEnum(type, out EnumInfo? enumeration))
            {
                continue;
            }

            found = true;

            // ふつうの enum の値は数として使える。増減だけは使えない。
            if (!enumeration.IsScoped)
            {
                if (symbol is "++" or "--")
                {
                    ReportEnum(context, expression, $"{DescribeEnum(enumeration)} の値に '{symbol}' は使用できません。", reported);
                }

                continue;
            }

            // enum class は、同じ enum どうしの == / != だけが使える。
            if (symbol is "==" or "!=" && operands.Length == 2)
            {
                string? other = types[1 - i];

                if (other is null || other == type || !(binder.TypeSystem.TryDescribeNumeric(other, out _) || binder.TryGetEnum(other, out _)))
                {
                    return true;
                }

                ReportEnum(context, expression, $"{DescribeEnum(enumeration)} の値と {other} の値は比較できません。同じ enum の値どうしでだけ比較できます。", reported);
                return true;
            }

            ReportEnum(context, expression, $"{DescribeEnum(enumeration)} の値に '{symbol}' は使用できません。数として使用する場合は型変換 ((int) x) を書いてください。", reported);
            return true;
        }

        return found;
    }

    /// <summary>enum の型を、画面に出す形にする。</summary>
    /// <param name="enumeration">enum の型。</param>
    /// <returns>画面に出す文字列。</returns>
    private static string DescribeEnum(EnumInfo enumeration)
        => enumeration.IsScoped ? $"enum class '{enumeration.Name}'" : $"enum '{enumeration.Name}'";

    /// <summary>受け取る側を、型を添えて言う (<c>enum class 'Mode' の 'm'</c> / <c>関数 'f' の第 1 引数 (int)</c>)。</summary>
    /// <param name="receiver">受け取る側。</param>
    /// <param name="type">受け取る側の型の言い方。</param>
    /// <returns>文に入れる言葉。</returns>
    private static string DescribeReceiver(Receiver receiver, string type) => receiver.Kind switch
    {
        ReceiverKind.Initializer when receiver.VariableName is { } name => $"{type} の '{name}'",
        ReceiverKind.Argument or ReceiverKind.Return => $"{receiver.Label} ({type})",
        _ => type,
    };

    /// <summary>受け取り方に合う「できない」の言い方。</summary>
    /// <param name="receiver">受け取る側。</param>
    /// <returns>文に入れる言葉。</returns>
    private static string DescribeVerb(Receiver receiver) => receiver.Kind switch
    {
        ReceiverKind.Argument => "指定できません",
        ReceiverKind.Return => "返せません",
        _ => "代入できません",
    };

    /// <summary>enum の食い違いを報告する (HL0347)。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="node">報告する位置のノード。</param>
    /// <param name="message">文。</param>
    /// <param name="reported">報告の先。</param>
    private static void ReportEnum(SyntaxTreeAnalysisContext context, ShaderSyntaxNode node, string message, Reporter reported)
    {
        if (node.GetLocation() is not { } location)
        {
            return;
        }

        reported.Report(context, node, HlslRuleDescriptors.EnumValueMismatch, location, [message], when => [ConditionalReports.Describe(when) + message]);
    }

    /// <summary>構造体の食い違いを、受け取り方に合ったルールで報告する (CF0410 / CF0401 / CF0411)。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="receiver">受け取る側。</param>
    /// <param name="value">渡した値。</param>
    /// <param name="valueType">値の型。</param>
    /// <param name="reason">成り立たない理由。</param>
    /// <param name="reported">報告済みの位置。</param>
    private static void ReportStruct(
        SyntaxTreeAnalysisContext context,
        Receiver receiver,
        ExpressionSyntax value,
        string valueType,
        string reason,
        Reporter reported)
    {
        if (value.GetLocation() is not { } location)
        {
            return;
        }

        (DiagnosticDescriptor descriptor, Func<string, object?[]> arguments) = receiver.Kind switch
        {
            ReceiverKind.Argument => (HlslRuleDescriptors.ArgumentNotConvertible,
                (Func<string, object?[]>)(note => [receiver.FunctionName, receiver.Index, valueType, receiver.TypeName, reason + note])),
            ReceiverKind.Return => (HlslRuleDescriptors.ReturnNotConvertible,
                note => [receiver.FunctionName, receiver.TypeName, $"{valueType} の値を返しています", reason + note]),
            _ => (HlslRuleDescriptors.ValueNotConvertible,
                note => [receiver.Label, valueType, reason + note]),
        };

        reported.Report(
            context,
            value,
            descriptor,
            location,
            arguments(string.Empty),
            when => arguments(when.IsAlways ? string.Empty : $"構成：{when} のとき、この式は {valueType} です。"));
    }

    /// <summary>
    /// 報告の先。同じ位置を重ねて報告せず、構成の条件が付く報告は条件の和をとる (<see cref="ReportedLocations"/>)。
    /// </summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <remarks>
    /// 次の報告には構成の条件を添える。
    /// <list type="bullet">
    ///   <item><description>仮定の下で判定したもの (<see cref="Assumption"/>)。仮定の条件を添える。</description></item>
    ///   <item><description>定義ごとに複製した文・関数の中のもの。複製はどれも同じ位置にあるので、複製の条件を添え、複製をまたいで和をとる。</description></item>
    /// </list>
    /// </remarks>
    private sealed class Reporter(ShaderCompilation compilation)
    {
        /// <summary>報告した位置と、構成の条件が付く報告。</summary>
        public ReportedLocations Locations { get; } = new(compilation);

        /// <summary>出現条件の索引。</summary>
        public ConditionMap Conditions { get; } = compilation.GetConditionMap();

        private readonly Dictionary<AnalyzedProgram, HlslAggregateTypes> _types = [];

        /// <summary>配列と構造体の変換を判定する仕組み。</summary>
        public HlslAggregateTypes TypesOf(AnalyzedProgram program)
        {
            if (!_types.TryGetValue(program, out HlslAggregateTypes? types))
            {
                _types.Add(program, types = new HlslAggregateTypes(compilation, program));
            }

            return types;
        }

        /// <summary>判定しているノードの木。</summary>
        public AnalyzedProgram? Program { get; set; }

        /// <summary>仮定の下で判定している間の仮定。それ以外は <see langword="null"/>。</summary>
        public SymbolCondition? Assumption { get; set; }

        /// <summary>報告する。</summary>
        /// <param name="context">解析コンテキスト。</param>
        /// <param name="node">報告の元になったノード。</param>
        /// <param name="descriptor">ルール。</param>
        /// <param name="location">報告の位置。</param>
        /// <param name="arguments">構成の条件を添えない場合のメッセージの引数。</param>
        /// <param name="withCondition">構成の条件を添えたメッセージの引数を作る手続き。</param>
        public void Report(
            SyntaxTreeAnalysisContext context,
            ShaderSyntaxNode node,
            DiagnosticDescriptor descriptor,
            Location location,
            object?[] arguments,
            Func<SymbolCondition, object?[]> withCondition)
        {
            SymbolCondition? when = Assumption ?? (Conditions.GetCopyCondition(node) is not null ? SymbolCondition.Always : null);

            if (when is { } condition && Program is { } program)
            {
                Locations.AddConditional(
                    program,
                    node,
                    condition,
                    descriptor,
                    location,
                    string.Join('\u0001', arguments.Select(a => a?.ToString() ?? string.Empty)),
                    withCondition,
                    withTreeConfiguration: Assumption is null);
                return;
            }

            if (Locations.Add(location))
            {
                context.ReportDiagnostic(Diagnostic.Create(descriptor, location, arguments));
            }
        }
    }
}
