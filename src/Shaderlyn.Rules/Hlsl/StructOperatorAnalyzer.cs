using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;
using Shaderlyn.Glsl;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

// 構造体の値に使えない演算子と、多重定義できない演算子の定義を検査する (CF0406)。
// 規則は DXC (-HV 2021) で確かめた。演算子は数値型の値にしか使えない。HLSL 2021 では、構造体の中で定義した演算子 (S operator+(S o)) を、その構造体を左辺にして使える。
// 右辺だけが構造体の演算 (2 * s) は使えない。!= は == から導かれない。
// 条件演算子 (c ? a : b) は、演算子を定義していても構造体の値を選べない。++ / -- / 複合代入 (+= など) / = / << / >> / -> は多重定義できない。
// 単項の + - ! ~ は、DXC 1.6 / 1.8 では定義していても使えなかった。Unity の DXC 1.10 は確かめていないので、定義があれば報告しない。
// 型が構造体だと分かった値だけを見る。型が分からない値 (template の型引数 T など) は見ない。
internal sealed class StructOperatorAnalyzer : SemanticRuleAnalyzer
{
    protected override bool AnalyzesGlsl => true;

    // Godot では働かせない。Godot は構造体の ==・!=・?: を通し、通さない演算子は GD0301 (GodotOperatorAnalyzer) が Godot と同じ規則で報告する。

    // 多重定義できない演算子。
    private static readonly FrozenSet<string> NotOverloadable = new[]
    {
        "=", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "<<=", ">>=", "++", "--", "<<", ">>", "->",
    }.ToFrozenSet(StringComparer.Ordinal);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [HlslRuleDescriptors.StructOperatorNotAvailable, HlslRuleDescriptors.StructIncrementIgnored];

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 同じコードが Pass ごと・構成ごとに解析されるため、同じ位置を重ねて報告しない。
        ReportedLocations reported = new();

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (!compilation.IsReportable(node))
            {
                continue;
            }

            if (node is FunctionDeclarationSyntax { IsOperator: true } declaration)
            {
                AnalyzeDeclaration(context, declaration, reported);
                continue;
            }

            if (node is not ExpressionSyntax expression)
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            // 増減の FXC での扱いは HLSL だけの話である。GLSL の増減は DescribeGlsl が見る。
            if (program.Tree.Language is not GlslLanguageOptions
                && IsIncrement(expression, out ShaderSyntaxToken? incrementToken, out ExpressionSyntax? operand))
            {
                if (DescribeIncrement(compilation, binder, expression, operand, incrementToken) is { } increment)
                {
                    Report(context, increment.Token, increment.Message, reported, increment.Descriptor);
                }

                continue;
            }

            (ShaderSyntaxToken Token, string Message)? found = program.Tree.Language is GlslLanguageOptions
                ? DescribeGlsl(binder, program, expression)
                : Describe(compilation, binder, expression);

            if (found is { } problem)
            {
                Report(context, problem.Token, problem.Message, reported);
            }
        }
    }

    // 多重定義できない演算子の定義と、構造体の外の演算子の定義を報告する。
    // declaration は演算子の定義。
    // 構造体の外の演算子 (S operator*(float k, S s)) は、DXC 1.8 では定義そのものがエラー(overloading non-member 'operator*' is not allowed)。
    // DXC 1.6 は定義だけ通すが、式には使わない。
    private static void AnalyzeDeclaration(
        SyntaxTreeAnalysisContext context,
        FunctionDeclarationSyntax declaration,
        ReportedLocations reported)
    {
        string symbol = string.Concat(declaration.OperatorTokens.Select(t => t.Text));

        if (NotOverloadable.Contains(symbol))
        {
            Report(context, declaration.NameToken, $"operator{symbol} は多重定義できません。", reported);
            return;
        }

        if (!declaration.Ancestors().Any(a => a is StructDeclarationSyntax))
        {
            Report(context, declaration.NameToken, $"operator{symbol} は構造体の中でだけ定義できます。構造体の外の演算子は使用できません。", reported);
        }
    }

    // 式 1 つについて、構造体に使えない演算子を使っていればその中身を返す。
    // 報告する位置と文。問題が無ければ null。
    private static (ShaderSyntaxToken Token, string Message)? Describe(
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        ExpressionSyntax expression)
    {
        ExpressionTypeEvaluator? evaluator = null;

        string? StructOf(ExpressionSyntax operand)
        {
            evaluator ??= binder.GetEvaluatorFor(expression);
            return evaluator.Evaluate(operand) is { } type && binder.IsStructType(type) ? type : null;
        }

        switch (expression)
        {
            case BinaryExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.CommaToken } binary:
            {
                string symbol = binary.OperatorToken.Text;

                if (StructOf(binary.Left) is { } left)
                {
                    return HasOperator(binder, left, symbol, parameters: 1)
                        ? null
                        : (binary.OperatorToken, $"構造体 '{left}' の値に演算子 '{symbol}' は使用できません。{HintFor(left, symbol)}");
                }

                // 左辺の型が分からなければ、左辺の構造体の演算子が使われるかもしれない。
                // TLaneVector2D<float, 2>::Const(1.0) - a の左辺は、型を求めていない式である (HLSL 2021)。
                if (evaluator!.Evaluate(binary.Left) is null)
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

            case ConditionalExpressionSyntax conditional:
                return (StructOf(conditional.WhenTrue) ?? StructOf(conditional.WhenFalse)) is { } chosen
                    ? (conditional.QuestionToken, $"条件演算子 (?:) で構造体 '{chosen}' の値は選べません。数値型の値しか選べないので、if 文で書いてください。")
                    : null;

            default:
                return null;
        }
    }

    // GLSL の式 1 つについて、構造体に使えない演算子を使っていればその中身を返す。
    // program は式がある木。
    // 報告する位置と文。問題が無ければ null。
    // GLSL の構造体に使える演算子は、代入 (=)、比較 (== / !=)、条件演算子 (?:)、カンマ、メンバーの選択だけである(GLSL 4.60 の 5.7 節)。演算子の多重定義は無い。
    // 増減も GLSL のどのコンパイラも受け付けない (HLSL の FXC と違う)。
    // layout(buffer_reference) のブロックの型はアドレスである (GL_EXT_buffer_reference2)。
    // 整数との + / -、+= / -=、アドレスどうしの - を使える (glslang の Intermediate.cpp の addBinaryMath)。
    private static (ShaderSyntaxToken Token, string Message)? DescribeGlsl(
        ExpressionTypeBinder binder,
        AnalyzedProgram program,
        ExpressionSyntax expression)
    {
        ExpressionTypeEvaluator? evaluator = null;

        string? StructOf(ExpressionSyntax operand)
        {
            evaluator ??= binder.GetEvaluatorFor(expression);
            return evaluator.Evaluate(operand) is { } type && binder.IsStructType(type) ? type : null;
        }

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

    // 増減 (++a / a++ / --a / a--) かを判定する。
    // token は演算子のトークン。
    // operand は増減する値。
    // 増減なら true。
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

    // 構造体の増減を、届くコンパイル先ごとに判定する。
    // expression は増減の式。
    // operand は増減する値。
    // token は演算子のトークン。
    // 報告する中身。構造体でないか、報告しなければ null。
    // 構造体の増減は、FXC だけが受け付けて何もしない。 DXC はどの版でも拒む (CF0406)。FXC だけでコンパイルされるなら、何も起きないことを HL0348 で警告する。
    // コンパイル先が分かれば (Unity)、届くコンパイル先に DXC があるかで決め、その API を文に添える。
    // 分からなければ、どれかのコンパイラと HLSL のバージョンが受け付けるか (HlslLanguageFeatures.StructIncrement) で決める。
    private static (ShaderSyntaxToken Token, string Message, DiagnosticDescriptor Descriptor)? DescribeIncrement(
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        ExpressionSyntax expression,
        ExpressionSyntax operand,
        ShaderSyntaxToken token)
    {
        if (binder.GetEvaluatorFor(expression).Evaluate(operand) is not { } type || !binder.IsStructType(type))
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

    // FXC で何もしないことを伝える文。
    // type は構造体の名前。
    // symbol は演算子の記号。
    // 文。
    private static string IgnoredMessage(string type, string symbol)
        => $"構造体 '{type}' の値への '{symbol}' は、FXC ではエラーになりませんが無視されます。";

    // 構造体がその演算子を定義しているかを調べる。
    // structName は構造体の名前。
    // symbol は演算子の記号。
    // parameters は仮引数の個数 (二項なら 1、単項なら 0)。
    // 定義していれば true。
    private static bool HasOperator(ExpressionTypeBinder binder, string structName, string symbol, int parameters)
        => binder.TryGetStructFunctions(structName, "operator" + symbol, out ImmutableArray<FunctionDeclarationSyntax> overloads)
           && overloads.Any(o => CallCompatibility.AcceptsArgumentCount(o.ParameterList, parameters));

    // 直し方を添える。
    // structName は構造体の名前。
    // symbol は演算子の記号。
    // 添える文。
    private static string HintFor(string structName, string symbol)
        => NotOverloadable.Contains(symbol)
            ? $"'{symbol}' はオーバーロードできないので、メンバーごとに計算してください。"
            : "HLSL 2021 以降の場合は演算子オーバーロードを行ってください。";

    // 報告する。
    // token は報告する位置のトークン。
    // message は文。
    // descriptor はルール。省略すると CF0406。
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
}
