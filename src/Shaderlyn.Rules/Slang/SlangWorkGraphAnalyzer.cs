using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>ワークグラフのノードシェーダーの属性と、<c>Barrier</c> の引数を検査する (SG0382)。</summary>
internal sealed class SlangWorkGraphAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>属性の引数の個数。</summary>
    private static readonly Dictionary<string, (int Minimum, int Maximum)> ArgumentCounts = new(StringComparer.Ordinal)
    {
        ["NodeLaunch"] = (1, 1),
        ["NodeDispatchGrid"] = (3, 3),
        ["NodeMaxDispatchGrid"] = (3, 3),
        ["NodeIsProgramEntry"] = (0, 0),
        ["MaxRecords"] = (1, 1),
        ["NodeID"] = (1, 2),
        ["NodeArraySize"] = (1, 1),
        ["AllowSparseNodes"] = (0, 0),
    };

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.WorkGraph];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<ShaderSyntaxToken> reported = new(ReferenceEqualityComparer.Instance);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ShaderSyntaxToken[] tokens = [.. program.Tree.PreprocessResult.Tokens.Where(t => !t.IsMissing)];

            if (!Imports(tokens))
            {
                continue;
            }

            CheckArguments(program, tokens, Report);

            foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                if (node is FunctionDeclarationSyntax function)
                {
                    CheckNode(function, Report);
                }
                else if (node is InvocationExpressionSyntax { TargetName: "Barrier" } call && call.ArgumentExpressions.ToArray() is [var memory, var semantics])
                {
                    CheckFlags(program, memory, "BarrierMemoryTypeFlags", 0xF, allowsZero: false, Report);
                    CheckFlags(program, semantics, "BarrierSemanticFlags", 0x7, allowsZero: true, Report);
                }
            }
        }

        void Report(ShaderSyntaxToken? token, string message)
        {
            if (token is not null && compilation.IsReportable(token) && token.GetLocation() is { } location && reported.Add(token))
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WorkGraph, location, message));
            }
        }
    }

    private static bool Imports(ShaderSyntaxToken[] tokens)
        => tokens.Where((t, i) => t.Text == "import" && i + 3 < tokens.Length && tokens[i + 1].Text == "experimental" && tokens[i + 3].Text == "workgraph").Any();

    /// <summary>ノードシェーダーの属性の組み合わせ (E31113・E31115・E31119・E31127・E31128・E31202)。</summary>
    private static void CheckNode(FunctionDeclarationSyntax function, Action<ShaderSyntaxToken?, string> report)
    {
        if (!function.Attributes.Any(a => a is { Name: "shader", ArgumentTokens: [{ Text: "\"node\"" }] }))
        {
            return;
        }

        AttributeSyntax[] grids = [.. function.Attributes.Where(a => a.Name is "NodeDispatchGrid" or "NodeMaxDispatchGrid")];
        AttributeSyntax? threads = function.Attributes.FirstOrDefault(a => a.Name == "numthreads");

        if (grids.Length > 1 && grids[0].Name != grids[1].Name)
        {
            report(grids[1].NameToken, $"[{grids[1].Name}] は、[{grids[0].Name}] と同時に指定できません。");
        }

        if (function.Attributes.FirstOrDefault(a => a.Name == "NodeLaunch") is not { } launch)
        {
            report(function.NameToken, $"ノードシェーダー '{function.Name}' に、[NodeLaunch(\"…\")] が必要です。");
            return;
        }

        if (launch.ArgumentTokens is not [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal])
        {
            return;
        }

        switch (literal.Text.Trim('"').ToLowerInvariant())
        {
            case "broadcasting":
                RequireThreads();
                break;

            case "coalescing":
                RejectGrid();
                RequireThreads();
                break;

            case "thread":
                RejectGrid();

                if (threads is not null)
                {
                    report(threads.NameToken, "[NodeLaunch(\"thread\")] のノードシェーダーに、[numthreads] は指定できません。");
                }

                break;

            default:
                report(launch.NameToken, $"[NodeLaunch] に {literal.Text} は指定できません。\"broadcasting\"・\"coalescing\"・\"thread\" のどれかを指定してください。");
                break;
        }

        void RequireThreads()
        {
            if (threads is null)
            {
                report(function.NameToken, $"[NodeLaunch({literal.Text})] のノードシェーダー '{function.Name}' に、[numthreads] が必要です。");
            }
        }

        void RejectGrid()
        {
            if (grids.Length > 0)
            {
                report(function.NameToken, $"[{grids[0].Name}] は、[NodeLaunch(\"broadcasting\")] のノードシェーダーだけに指定できます。");
            }
        }
    }

    /// <summary>属性の引数の個数と種類 (E31001・E33071・E39999)、<c>[AllowSparseNodes]</c> の対象 (E31118)。</summary>
    private static void CheckArguments(AnalyzedProgram program, ShaderSyntaxToken[] tokens, Action<ShaderSyntaxToken?, string> report)
    {
        HashSet<string> runtime = [.. program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>().Where(d => !d.HasModifier("static") && !d.HasModifier("const") && !d.HasModifier("extern"))
            .SelectMany(d => d.Variables).Select(v => v.Name)];
        HashSet<string> parameters = [.. tokens.Where((t, i) => i > 1 && tokens[i - 1].Text == "let" && tokens[i - 2].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken).Select(t => t.Text)];

        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.OpenBracketToken || !ArgumentCounts.TryGetValue(tokens[i + 1].Text, out (int Minimum, int Maximum) expected))
            {
                continue;
            }

            ShaderSyntaxToken name = tokens[i + 1];
            List<ShaderSyntaxToken> arguments = [];
            int end = i + 2;

            if (tokens[end].Kind == ShaderSyntaxKind.OpenParenToken)
            {
                for (int depth = 0; end < tokens.Length; end++)
                {
                    depth += tokens[end].Kind switch { ShaderSyntaxKind.OpenParenToken => 1, ShaderSyntaxKind.CloseParenToken => -1, _ => 0 };

                    if (depth == 0)
                    {
                        end++;
                        break;
                    }

                    if (depth > 1 || tokens[end].Kind != ShaderSyntaxKind.OpenParenToken)
                    {
                        arguments.Add(tokens[end]);
                    }
                }
            }

            if (end >= tokens.Length || tokens[end].Kind != ShaderSyntaxKind.CloseBracketToken)
            {
                continue;
            }

            int nested = 0;
            int count = arguments.Count == 0 ? 0 : 1 + arguments.Count(t =>
            {
                nested += t.Kind switch { ShaderSyntaxKind.OpenParenToken => 1, ShaderSyntaxKind.CloseParenToken => -1, _ => 0 };
                return nested == 0 && t.Kind == ShaderSyntaxKind.CommaToken;
            });

            if (count < expected.Minimum || count > expected.Maximum)
            {
                string range = expected.Minimum == expected.Maximum ? $"{expected.Minimum}" : $"{expected.Minimum} 個か {expected.Maximum}";
                report(name, $"[{name.Text}] の引数は {range} 個です ({count} 個を指定しています)。");
            }
            else if (name.Text == "NodeLaunch" && arguments is [{ Kind: not ShaderSyntaxKind.StringLiteralToken }])
            {
                report(name, "[NodeLaunch] の引数には、文字列リテラルを指定してください。");
            }
            else if (arguments.FirstOrDefault(t => runtime.Contains(t.Text) || parameters.Contains(t.Text)) is { } variable)
            {
                report(name, $"[{name.Text}] の引数に '{variable.Text}' は使用できません。コンパイル時に値が決まる定数を指定してください。");
            }
            else if (name.Text == "AllowSparseNodes" && SkipAttributes(tokens, end + 1) is { } type
                     && type.Text is "NodeOutput" or "EmptyNodeOutput" or "EmptyNodeInput" or "DispatchNodeInputRecord" or "GroupNodeInputRecords" or "ThreadNodeInputRecord"
                         or "GroupNodeOutputRecords" or "ThreadNodeOutputRecords" or "RWDispatchNodeInputRecord" or "RWGroupNodeInputRecords" or "RWThreadNodeInputRecord")
            {
                report(name, $"[AllowSparseNodes] は、NodeOutputArray か EmptyNodeOutputArray の仮引数だけに指定できます (仮引数の型は {type.Text} です)。");
            }
        }
    }

    /// <summary>位置から続く属性の、後ろの最初のトークン。</summary>
    private static ShaderSyntaxToken? SkipAttributes(ShaderSyntaxToken[] tokens, int at)
    {
        while (at >= 0 && at < tokens.Length && tokens[at].Kind == ShaderSyntaxKind.OpenBracketToken)
        {
            int close = Array.FindIndex(tokens, at, t => t.Kind == ShaderSyntaxKind.CloseBracketToken);

            if (close < 0)
            {
                return null;
            }

            at = close + 1;
        }

        return at < tokens.Length ? tokens[at] : null;
    }

    /// <summary><c>Barrier</c> の引数の値 (E31116・E31117) と、コンパイル時に決まらない値 (E40012)。</summary>
    private static void CheckFlags(AnalyzedProgram program, ExpressionSyntax argument, string type, long mask, bool allowsZero, Action<ShaderSyntaxToken?, string> report)
    {
        ExpressionSyntax value = argument;

        if (value is IdentifierExpressionSyntax variable && HlslConstantEvaluator.FunctionOf(value) is { } function
            && function.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Where(v => v.Name == variable.Name).ToArray() is [{ Initializer: CastExpressionSyntax initializer }])
        {
            value = initializer;
        }

        if (value is not CastExpressionSyntax cast || cast.Type.NameToken.Text != type)
        {
            return;
        }

        ExpressionSyntax operand = cast.Operand;

        while (operand is ParenthesizedExpressionSyntax parenthesized)
        {
            operand = parenthesized.Expression;
        }

        if (operand is ElementAccessExpressionSyntax)
        {
            report(argument.FirstToken, $"Barrier の {type} には、コンパイル時に値が決まる定数を指定してください。");
        }
        else if (Evaluate(operand) is { } flags && ((flags & ~mask) != 0 || (flags == 0 && !allowsZero)))
        {
            report(argument.FirstToken, string.Create(CultureInfo.InvariantCulture, $"0x{flags:x} は {type} の値ではありません。"));
        }
    }

    private static long? Evaluate(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => Evaluate(parenthesized.Expression),
        BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.BarToken } or => Evaluate(or.Left) | Evaluate(or.Right),
        LiteralExpressionSyntax { Token: { Kind: ShaderSyntaxKind.NumericLiteralToken } token } => ParseInteger(token.Text.TrimEnd('u', 'U', 'l', 'L')),
        _ => null,
    };

    private static long? ParseInteger(string text)
        => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hexadecimal) ? hexadecimal : null
            : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : null;
}
