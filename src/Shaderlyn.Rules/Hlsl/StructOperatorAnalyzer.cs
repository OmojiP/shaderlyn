using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Glsl;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>構造体の被演算子と演算子の多重定義を検査する (CF0406)。</summary>
/// <remarks>
/// HLSL 2021 の演算子は構造体を左辺にして使用する。<c>==</c> を定義しても <c>!=</c> は使用できない。
/// 単項演算子は DXC のバージョン間で挙動を確認できていないため、定義があれば報告しない。
/// 被演算子の型が構成で変わる場合は、その構成の型を判定して条件を添える。
/// </remarks>
internal sealed class StructOperatorAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesGlsl => true;

    // Godot では働かせない。Godot は構造体の ==・!=・?: を通し、通さない演算子は GD0301 (GodotOperatorAnalyzer) が Godot と同じ規則で報告する。

    /// <summary>多重定義できない演算子。</summary>
    private static readonly FrozenSet<string> NotOverloadable = new[]
    {
        "=", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "<<=", ">>=", "++", "--", "<<", ">>", "->",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [HlslRuleDescriptors.StructOperatorNotAvailable, HlslRuleDescriptors.StructIncrementIgnored];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 同じコードが Pass ごと・構成ごとに解析されるため、同じ位置を重ねて報告しない。
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (!compilation.IsReportable(node))
            {
                continue;
            }

            if (node is FunctionDeclarationSyntax { IsOperator: true } declaration)
            {
                AnalyzeDeclaration(context, compilation, declaration, reported);
                continue;
            }

            if (node is not ExpressionSyntax expression)
            {
                continue;
            }

            if (OperandsOf(expression) is not { IsEmpty: false } operands)
            {
                continue;
            }

            if (UsesNonMemberOperator(compilation, program, expression))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(expression);
            bool glsl = program.Tree.Language is GlslLanguageOptions;

            // 増減の FXC での扱いは HLSL だけの話である。GLSL の増減は DescribeGlsl が見る。
            bool increment = !glsl && IsIncrement(expression, out _, out _);

            (ShaderSyntaxToken Token, string Message, DiagnosticDescriptor Descriptor)? DescribeWith(ExpressionTypeEvaluator under)
            {
                if (increment)
                {
                    _ = IsIncrement(expression, out ShaderSyntaxToken? incrementToken, out ExpressionSyntax? operand);
                    return DescribeIncrement(compilation, binder, under, expression, operand!, incrementToken!);
                }

                return (glsl ? DescribeGlsl(binder, under, program, expression) : Describe(binder, under, expression)) is { } found
                    ? (found.Token, found.Message, HlslRuleDescriptors.StructOperatorNotAvailable)
                    : null;
            }

            if (DescribeWith(evaluator) is { } problem)
            {
                Report(context, conditions, program, expression, problem.Token, problem.Message, reported, problem.Descriptor);
                continue;
            }

            // 型が構成によって変わる値は、構成ごとに型を求めて判定する。仮定は型の分からない被演算子から立てる。
            if (!binder.ContainsVaryingName(expression, operands)
                || operands.Where(o => evaluator.Evaluate(o) is null).ToImmutableArray() is not { IsEmpty: false } unknown)
            {
                continue;
            }

            foreach (SymbolCondition assumption in binder.EnumerateAssumptions(expression, unknown, conditions))
            {
                if (DescribeWith(binder.GetEvaluatorFor(expression, assumption, conditions)) is not { } found
                    || found.Token.GetLocation() is not { } location)
                {
                    continue;
                }

                string message = found.Message;
                reported.AddConditional(
                    program,
                    expression,
                    assumption,
                    found.Descriptor,
                    location,
                    message,
                    when => [ConditionalReports.Describe(when) + message],
                    withTreeConfiguration: false);
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>演算子の被演算子のうち、型を判定に使用するものを返す。</summary>
    /// <param name="expression">式。</param>
    /// <returns>被演算子。演算子の式でない場合は空。</returns>
    private static ImmutableArray<ExpressionSyntax> OperandsOf(ExpressionSyntax expression)
        => expression switch
        {
            BinaryExpressionSyntax binary => [binary.Left, binary.Right],
            AssignmentExpressionSyntax assignment => [assignment.Left, assignment.Right],
            PrefixUnaryExpressionSyntax unary => [unary.Operand],
            PostfixUnaryExpressionSyntax postfix => [postfix.Operand],
            ConditionalExpressionSyntax conditional => [conditional.WhenTrue, conditional.WhenFalse],
            _ => [],
        };

    /// <summary>構造体の外の演算子に対応する環境で、同じ記号の演算子が構造体の外で定義されているか。多重定義の解決は省略する。</summary>
    private static bool UsesNonMemberOperator(ShaderCompilation compilation, AnalyzedProgram program, ExpressionSyntax expression)
        => compilation.Environment is IHlslEnvironment { SupportsNonMemberOperators: true }
           && expression switch
           {
               BinaryExpressionSyntax binary => binary.OperatorToken.Text,
               AssignmentExpressionSyntax assignment => assignment.OperatorToken.Text,
               PrefixUnaryExpressionSyntax prefix => prefix.OperatorToken.Text,
               PostfixUnaryExpressionSyntax postfix => postfix.OperatorToken.Text,
               _ => null,
           } is { } symbol
           && NonMemberOperators.GetValue(program, FindNonMemberOperators).Contains(symbol);

    /// <summary>木ごとの、構造体の外で定義した演算子の記号。</summary>
    private static readonly ConditionalWeakTable<AnalyzedProgram, HashSet<string>> NonMemberOperators = [];

    /// <summary>構造体の外で定義した演算子の記号を集める。</summary>
    private static HashSet<string> FindNonMemberOperators(AnalyzedProgram program)
        =>
        [
            .. program.Tree.Root.Declarations.Select(d => d is TemplateDeclarationSyntax template ? template.Declaration : d)
                .OfType<FunctionDeclarationSyntax>().Where(f => f.IsOperator).Select(f => string.Concat(f.OperatorTokens.Select(t => t.Text))),
        ];

    /// <summary>多重定義できない演算子の定義と、構造体の外の演算子の定義を報告する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="declaration">演算子の定義。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// 構造体の外の演算子 (<c>S operator*(float k, S s)</c>) は、DXC 1.8 では定義そのものがエラー
    /// (<c>overloading non-member 'operator*' is not allowed</c>)。DXC 1.6 は定義だけ通すが、式には使わない。
    /// </remarks>
    private static void AnalyzeDeclaration(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        FunctionDeclarationSyntax declaration,
        ReportedLocations reported)
    {
        string symbol = string.Concat(declaration.OperatorTokens.Select(t => t.Text));
        bool isMember = declaration.Ancestors().Any(a => a is StructDeclarationSyntax);

        // Unreal Engine に付属する DXC は、構造体の外では ++ と += なども定義できる。
        if (!isMember && compilation.Environment is IHlslEnvironment { SupportsNonMemberOperators: true })
        {
            return;
        }

        if (NotOverloadable.Contains(symbol))
        {
            Report(context, declaration.NameToken, $"operator{symbol} は多重定義できません。", reported);
            return;
        }

        if (!isMember)
        {
            Report(context, declaration.NameToken, $"operator{symbol} は構造体の中でだけ定義できます。構造体の外の演算子は使用できません。", reported);
        }
    }

    /// <summary>式 1 つについて、構造体に使えない演算子を使っていればその中身を返す。</summary>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="evaluator">被演算子の型を求める評価器 (仮定の下の評価器を含む)。</param>
    /// <param name="expression">対象の式。</param>
    /// <returns>報告する位置と文。問題が無ければ <see langword="null"/>。</returns>
    private static (ShaderSyntaxToken Token, string Message)? Describe(
        ExpressionTypeBinder binder,
        ExpressionTypeEvaluator evaluator,
        ExpressionSyntax expression)
    {
        string? StructOf(ExpressionSyntax operand)
            => evaluator.Evaluate(operand) is { } type && binder.IsStructType(type) ? type : null;

        switch (expression)
        {
            case BinaryExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.CommaToken } binary:
            {
                string symbol = binary.OperatorToken.Text;

                if (StructOf(binary.Left) is { } left)
                {
                    if (RejectsOperand(binder, left, symbol, binary.Right is LiteralExpressionSyntax ? "float" : evaluator.Evaluate(binary.Right)) is { } operand)
                    {
                        return (binary.OperatorToken, $"構造体 '{left}' の演算子 '{symbol}' の右辺に、{operand} の値は使用できません。仮引数の型に変換できる値を指定してください。");
                    }

                    return HasOperator(binder, left, symbol, parameters: 1)
                        ? null
                        : (binary.OperatorToken, $"構造体 '{left}' の値に演算子 '{symbol}' は使用できません。{HintFor(left, symbol)}");
                }

                // 左辺の型が分からなければ、左辺の構造体の演算子が使われるかもしれない。
                // TLaneVector2D<float, 2>::Const(1.0) - a の左辺は、型を求めていない式である (HLSL 2021)。
                if (evaluator.Evaluate(binary.Left) is null)
                {
                    return null;
                }

                return StructOf(binary.Right) is { } right
                    ? (binary.OperatorToken, $"構造体 '{right}' の値に演算子 '{symbol}' は使用できません。構造体の中で定義した演算子は、左辺が構造体のときだけ使用されます ({right} を左に書いてください)。")
                    : null;
            }

            case PrefixUnaryExpressionSyntax unary:
            {
                string symbol = unary.OperatorToken.Text;

                return StructOf(unary.Operand) is { } operand
                       && !HasOperator(binder, operand, symbol, parameters: 0)
                    ? (unary.OperatorToken, $"構造体 '{operand}' の値に演算子 '{symbol}' は使用できません。{HintFor(operand, symbol)}")
                    : null;
            }

            case PostfixUnaryExpressionSyntax postfix:
            {
                string symbol = postfix.OperatorToken.Text;

                return StructOf(postfix.Operand) is { } operand
                    ? (postfix.OperatorToken, $"構造体 '{operand}' の値に演算子 '{symbol}' は使用できません。{HintFor(operand, symbol)}")
                    : null;
            }

            // 複合代入 (+= など) は多重定義できない。ふつうの代入 (=) は構造体どうしでも使える。
            case AssignmentExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.EqualsToken } assignment:
            {
                string symbol = assignment.OperatorToken.Text;

                return (StructOf(assignment.Left) ?? StructOf(assignment.Right)) is { } operand
                    ? (assignment.OperatorToken, $"構造体 '{operand}' の値に演算子 '{symbol}' は使用できません。{HintFor(operand, symbol)}")
                    : null;
            }

            case ConditionalExpressionSyntax conditional when StructOf(conditional.Condition) is { } condition:
                return (conditional.QuestionToken, $"条件演算子 (?:) の条件に構造体 '{condition}' の値は使用できません。メンバーを指定してください。");

            case ConditionalExpressionSyntax conditional:
                return (StructOf(conditional.WhenTrue) ?? StructOf(conditional.WhenFalse)) is { } chosen
                    ? (conditional.QuestionToken, $"条件演算子 (?:) で構造体 '{chosen}' の値は選べません。数値型の値しか選べないので、if 文で書いてください。")
                    : null;

            default:
                return null;
        }
    }

    /// <summary>GLSL の式 1 つについて、構造体に使えない演算子を使っていればその中身を返す。</summary>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="evaluator">被演算子の型を求める評価器 (仮定の下の評価器を含む)。</param>
    /// <param name="program">式がある木。</param>
    /// <param name="expression">対象の式。</param>
    /// <returns>報告する位置と文。問題が無ければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// GLSL の構造体に使える演算子は、代入 (<c>=</c>)、比較 (<c>==</c> / <c>!=</c>)、条件演算子 (<c>?:</c>)、カンマ、メンバーの選択だけである
    /// (GLSL 4.60 の 5.7 節)。演算子の多重定義は無い。増減も GLSL のどのコンパイラも受け付けない (HLSL の FXC と違う)。
    /// </para>
    /// <para>
    /// <c>layout(buffer_reference)</c> のブロックの型はアドレスである (GL_EXT_buffer_reference2)。
    /// 整数との <c>+</c> / <c>-</c>、<c>+=</c> / <c>-=</c>、アドレスどうしの <c>-</c> を使える (glslang の Intermediate.cpp の addBinaryMath)。
    /// </para>
    /// </remarks>
    private static (ShaderSyntaxToken Token, string Message)? DescribeGlsl(
        ExpressionTypeBinder binder,
        ExpressionTypeEvaluator evaluator,
        AnalyzedProgram program,
        ExpressionSyntax expression)
    {
        string? StructOf(ExpressionSyntax operand)
            => evaluator.Evaluate(operand) is { } type && binder.IsStructType(type) ? type : null;

        bool IsReference(string structName)
            => program.Structs.Any(s => s.Name == structName && s.Modifiers.Any(m => m.Text == "buffer_reference"));

        const string Allowed = "GLSL の構造体に使用できる演算子は =、==、!=、?: とメンバーの選択 (.) だけです。";

        (ExpressionSyntax[] Operands, ShaderSyntaxToken Token, bool AddressArithmetic)? use = expression switch
        {
            BinaryExpressionSyntax { OperatorToken.Kind: not (ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.EqualsEqualsToken or ShaderSyntaxKind.ExclamationEqualsToken) } binary
                => ([binary.Left, binary.Right], binary.OperatorToken, binary.OperatorToken.Kind is ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken),
            AssignmentExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.EqualsToken } assignment
                => ([assignment.Left], assignment.OperatorToken, assignment.OperatorToken.Kind is ShaderSyntaxKind.PlusEqualsToken or ShaderSyntaxKind.MinusEqualsToken),
            PrefixUnaryExpressionSyntax unary => ([unary.Operand], unary.OperatorToken, false),
            PostfixUnaryExpressionSyntax postfix => ([postfix.Operand], postfix.OperatorToken, false),
            _ => null,
        };

        if (use is not { } found)
        {
            return null;
        }

        foreach (ExpressionSyntax operand in found.Operands)
        {
            if (StructOf(operand) is { } structName && !(found.AddressArithmetic && IsReference(structName)))
            {
                return (found.Token, $"構造体 '{structName}' の値に演算子 '{found.Token.Text}' は使用できません。{Allowed}");
            }
        }

        return null;
    }

    /// <summary>増減 (<c>++a</c> / <c>a++</c> / <c>--a</c> / <c>a--</c>) かを判定する。</summary>
    /// <param name="expression">式。</param>
    /// <param name="token">演算子のトークン。</param>
    /// <param name="operand">増減する値。</param>
    /// <returns>増減なら <see langword="true"/>。</returns>
    private static bool IsIncrement(
        ExpressionSyntax expression,
        [NotNullWhen(true)] out ShaderSyntaxToken? token,
        [NotNullWhen(true)] out ExpressionSyntax? operand)
    {
        (token, operand) = expression switch
        {
            PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken } prefix
                => (prefix.OperatorToken, prefix.Operand),
            PostfixUnaryExpressionSyntax postfix => (postfix.OperatorToken, postfix.Operand),
            _ => ((ShaderSyntaxToken?)null, (ExpressionSyntax?)null),
        };

        return token is not null && operand is not null;
    }

    /// <summary>構造体の増減を、届くコンパイル先ごとに判定する。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="evaluator">増減する値の型を求める評価器 (仮定の下の評価器を含む)。</param>
    /// <param name="expression">増減の式。</param>
    /// <param name="operand">増減する値。</param>
    /// <param name="token">演算子のトークン。</param>
    /// <returns>報告する中身。構造体でないか、報告しなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 構造体の増減は、FXC だけが受け付けて何もしない。 DXC はどの版でも拒む (CF0406)。
    /// FXC だけでコンパイルされるなら、何も起きないことを HL0348 で警告する。
    /// </para>
    /// <para>
    /// コンパイル先が分かれば (Unity)、届くコンパイル先に DXC があるかで決め、その API を文に添える。
    /// 分からなければ、どれかのコンパイラと HLSL のバージョンが受け付けるか (<see cref="HlslLanguageFeatures.StructIncrement"/>) で決める。
    /// </para>
    /// </remarks>
    private static (ShaderSyntaxToken Token, string Message, DiagnosticDescriptor Descriptor)? DescribeIncrement(
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        ExpressionTypeEvaluator evaluator,
        ExpressionSyntax expression,
        ExpressionSyntax operand,
        ShaderSyntaxToken token)
    {
        if (evaluator.Evaluate(operand) is not { } type || !binder.IsStructType(type))
        {
            return null;
        }

        string symbol = token.Text;
        AnalyzedProgram program = binder.Program;

        if (program.Tree.Hlsl().CompileTargets.IsDefaultOrEmpty)
        {
            return program.Tree.Hlsl().Features.StructIncrement
                ? (token, IgnoredMessage(type, symbol), HlslRuleDescriptors.StructIncrementIgnored)
                : (token, $"構造体 '{type}' の値に演算子 '{symbol}' は使用できません。{HintFor(type, symbol)}", HlslRuleDescriptors.StructOperatorNotAvailable);
        }

        HlslCompileTarget[] reaching = [.. CompileTargets.Reaching(compilation, expression, program)];
        string[] rejecting = [.. reaching.Where(t => !t.Dialect.Features.StructIncrement).Select(t => t.Subject).Distinct(StringComparer.Ordinal)];

        if (rejecting.Length > 0)
        {
            return (token, $"構造体 '{type}' の値に演算子 '{symbol}' は {string.Join("・", rejecting)} では使用できません。{HintFor(type, symbol)}", HlslRuleDescriptors.StructOperatorNotAvailable);
        }

        return reaching.Length > 0 ? (token, IgnoredMessage(type, symbol), HlslRuleDescriptors.StructIncrementIgnored) : null;
    }

    /// <summary>FXC で何もしないことを伝える文。</summary>
    /// <param name="type">構造体の名前。</param>
    /// <param name="symbol">演算子の記号。</param>
    /// <returns>文。</returns>
    private static string IgnoredMessage(string type, string symbol)
        => $"構造体 '{type}' の値への '{symbol}' は、FXC ではエラーになりませんが無視されます。";

    /// <summary>構造体がその演算子を定義しているかを調べる。</summary>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="structName">構造体の名前。</param>
    /// <param name="symbol">演算子の記号。</param>
    /// <param name="parameters">仮引数の個数 (二項なら 1、単項なら 0)。</param>
    /// <returns>定義していれば <see langword="true"/>。</returns>
    private static bool HasOperator(ExpressionTypeBinder binder, string structName, string symbol, int parameters)
        => binder.TryGetStructFunctions(structName, "operator" + symbol, out ImmutableArray<FunctionDeclarationSyntax> overloads)
           && overloads.Any(o => CallCompatibility.AcceptsArgumentCount(o.ParameterList, parameters));

    /// <summary>二項の演算子のどの多重定義も右辺の値を受け取れない場合に、右辺の型を返す。</summary>
    /// <remarks>構造体と数値、異なる構造体の間では変換できない。数値の間の変換は対象にしない。</remarks>
    private static string? RejectsOperand(ExpressionTypeBinder binder, string structName, string symbol, string? operand)
    {
        return operand is not null
               && Classify(operand) is { } isStruct
               && binder.TryGetStructFunctions(structName, "operator" + symbol, out ImmutableArray<FunctionDeclarationSyntax> overloads)
               && overloads.Where(o => CallCompatibility.AcceptsArgumentCount(o.ParameterList, 1)).ToArray() is { Length: > 0 } binary
               && binary.All(o => o.Parent is not TemplateDeclarationSyntax
                   && o.ParameterList.First() is { IsArray: false, Type.Name: var expected }
                   && expected != operand
                   && Classify(expected) is { } expectsStruct
                   && (isStruct || expectsStruct))
            ? isStruct ? $"構造体 '{operand}'" : "数値"
            : null;

        // 継承した構造体は、基底の構造体に変換できる。
        bool? Classify(string type)
            => binder.TypeSystem.TryDescribeNumeric(type, out _) ? false
                : binder.Program.Structs.Where(s => s.Name == type).ToArray() is [{ BaseTypeName: null, Parent: not TemplateDeclarationSyntax }] ? true
                : null;
    }

    /// <summary>直し方を添える。</summary>
    /// <param name="structName">構造体の名前。</param>
    /// <param name="symbol">演算子の記号。</param>
    /// <returns>添える文。</returns>
    private static string HintFor(string structName, string symbol)
        => NotOverloadable.Contains(symbol)
            ? $"'{symbol}' はオーバーロードできないので、メンバーごとに計算してください。"
            : "HLSL 2021 以降の場合は演算子オーバーロードを行ってください。";

    /// <summary>報告する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="token">報告する位置のトークン。</param>
    /// <param name="message">文。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <param name="descriptor">ルール。省略すると CF0406。</param>
    private static void Report(
        SyntaxTreeAnalysisContext context,
        ShaderSyntaxToken token,
        string message,
        ReportedLocations reported,
        DiagnosticDescriptor? descriptor = null)
    {
        if (token.GetLocation() is not { } location || !reported.Add(location))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(descriptor ?? HlslRuleDescriptors.StructOperatorNotAvailable, location, message));
    }

    /// <summary>式の問題を報告する。定義ごとに複製した文・関数の中なら、その複製の構成を添える。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="program">式がある木。</param>
    /// <param name="expression">問題のある式。</param>
    /// <param name="token">報告する位置のトークン。</param>
    /// <param name="message">文。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <param name="descriptor">ルール。</param>
    /// <remarks>複製はどれも同じ位置にあるので、構成を添え、複製をまたいで条件の和をとる。</remarks>
    private static void Report(
        SyntaxTreeAnalysisContext context,
        ConditionMap conditions,
        AnalyzedProgram program,
        ExpressionSyntax expression,
        ShaderSyntaxToken token,
        string message,
        ReportedLocations reported,
        DiagnosticDescriptor descriptor)
    {
        if (conditions.GetCopyCondition(expression) is null)
        {
            Report(context, token, message, reported, descriptor);
            return;
        }

        if (token.GetLocation() is { } location)
        {
            reported.AddConditional(
                program,
                expression,
                SymbolCondition.Always,
                descriptor,
                location,
                message,
                when => [ConditionalReports.Describe(when) + message]);
        }
    }
}
