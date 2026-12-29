using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary><c>spirv_asm</c> の命令の書き方を検査する (SG0383)。</summary>
/// <remarks>命令ごとのオペランドの表は持たないため、オペランドの個数は、一部の命令だけを検査する。</remarks>
internal sealed class SlangSpirvAssemblyAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>オペランドを持たない命令。</summary>
    private static readonly HashSet<string> WithoutOperands = new(StringComparer.Ordinal)
    {
        "OpNop", "OpReturn", "OpKill", "OpUnreachable", "OpEmitVertex", "OpEndPrimitive", "OpFunctionEnd", "OpNoLine", "OpTerminateInvocation",
        "OpDemoteToHelperInvocation", "OpIgnoreIntersectionKHR", "OpTerminateRayKHR", "OpBeginInvocationInterlockEXT", "OpEndInvocationInterlockEXT",
    };

    /// <summary>オペランドを持ち、結果の ID を持たない命令。</summary>
    private static readonly HashSet<string> WithoutResult = new(StringComparer.Ordinal)
    {
        "OpStore", "OpName", "OpMemberName", "OpDecorate", "OpDecorateId", "OpDecorateString", "OpMemberDecorate", "OpMemberDecorateString", "OpGroupDecorate", "OpReturnValue",
        "OpBranch", "OpBranchConditional", "OpSwitch", "OpSelectionMerge", "OpLoopMerge", "OpMemoryBarrier", "OpControlBarrier", "OpCopyMemory", "OpCopyMemorySized",
        "OpImageWrite", "OpAtomicStore", "OpEmitStreamVertex", "OpEndStreamPrimitive", "OpEntryPoint", "OpExecutionMode", "OpExecutionModeId", "OpCapability", "OpExtension",
        "OpMemoryModel", "OpSource", "OpSourceExtension", "OpLine", "OpTraceRayKHR", "OpExecuteCallableKHR", "OpRayQueryInitializeKHR", "OpRayQueryTerminateKHR",
        "OpRayQueryConfirmIntersectionKHR", "OpRayQueryGenerateIntersectionKHR", "OpSetMeshOutputsEXT", "OpEmitMeshTasksEXT",
    };

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.SpirvAssembly];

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

            for (int i = 0; i + 1 < tokens.Length; i++)
            {
                if (tokens[i].Text != "spirv_asm" || tokens[i + 1].Kind != ShaderSyntaxKind.OpenBraceToken)
                {
                    continue;
                }

                int end = i + 2;

                for (int depth = 1; end < tokens.Length; end++)
                {
                    depth += tokens[end].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

                    if (depth == 0)
                    {
                        break;
                    }
                }

                CheckBlock(tokens, i, end, Report);
                i = end;
            }
        }

        void Report(ShaderSyntaxToken token, string message)
        {
            if (compilation.IsReportable(token) && token.GetLocation() is { } location && reported.Add(token))
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.SpirvAssembly, location, message));
            }
        }
    }

    private static void CheckBlock(ShaderSyntaxToken[] tokens, int keyword, int end, Action<ShaderSyntaxToken, string> report)
    {
        List<(int Start, int End)> instructions = [];

        for (int start = keyword + 2; start < end;)
        {
            int next = Array.FindIndex(tokens, start, end - start, t => t.Kind == ShaderSyntaxKind.SemicolonToken);
            next = next < 0 ? end : next;

            if (next > start)
            {
                instructions.Add((start, next));
            }

            start = next + 1;
        }

        HashSet<string> defined = new(StringComparer.Ordinal);
        bool hasResult = false;

        foreach ((int start, int next) in instructions)
        {
            bool last = next == instructions[^1].End;

            for (int i = start; i < next; i++)
            {
                if (tokens[i].Text == "result" && (i == start || tokens[i - 1].Text is not ("$" or "$$" or "%" or "&" or "." or "!" or "(")))
                {
                    hasResult |= last;

                    if (!last)
                    {
                        report(tokens[i], "result は、spirv_asm の最後の命令だけに使用できます。");
                    }
                }
            }

            CheckInstruction(tokens, start, next, defined, report);
        }

        if (!hasResult && keyword >= 3 && tokens[keyword - 1].Kind == ShaderSyntaxKind.EqualsToken && tokens[keyword - 2].Kind == ShaderSyntaxKind.IdentifierToken
            && tokens[keyword - 3].Text is "int" or "uint" or "float" or "half" or "bool" or "double" or "int2" or "int3" or "int4" or "uint2" or "uint3" or "uint4" or "float2" or "float3" or "float4")
        {
            report(tokens[keyword], "この spirv_asm は値を返しません。最後の命令の結果に result を指定してください。");
        }
    }

    /// <summary>1 つの命令。<c>%id = Op …</c>・<c>%id : 型 = Op …</c>・<c>Op …</c> のどれか。</summary>
    private static void CheckInstruction(ShaderSyntaxToken[] tokens, int start, int end, HashSet<string> defined, Action<ShaderSyntaxToken, string> report)
    {
        int opcode = start;
        int afterName = tokens[start].Text == "%" ? start + 2 : tokens[start].Text == "result" ? start + 1 : -1;
        bool assigns = false;
        bool typed = false;

        if (afterName >= 0)
        {
            if (afterName >= end || tokens[afterName].Kind is not (ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.ColonToken))
            {
                return;
            }

            assigns = true;
            typed = tokens[afterName].Kind == ShaderSyntaxKind.ColonToken;
            opcode = afterName + 1;

            if (typed)
            {
                int equals = Array.FindIndex(tokens, opcode, end - opcode, t => t.Kind == ShaderSyntaxKind.EqualsToken);

                if (equals < 0)
                {
                    Unexpected(end, opcode < end ? "'='" : "型");
                    return;
                }

                opcode = equals + 1;
            }

            if (opcode >= end)
            {
                Unexpected(end, "命令");
                return;
            }
        }

        if (tokens[opcode].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return;
        }

        ShaderSyntaxToken op = tokens[opcode];

        // __truncate は、'=' を使用しない形だけで書ける slangc の命令。
        if (!SpirvInstructions.Contains(op.Text) && (assigns || op.Text != "__truncate"))
        {
            report(op, $"'{op.Text}' は SPIR-V の命令ではありません。");
            return;
        }

        bool withoutOperands = WithoutOperands.Contains(op.Text);
        bool typeless = op.Text.StartsWith("OpType", StringComparison.Ordinal) || op.Text is "OpLabel" or "OpString" or "OpExtInstImport" or "OpDecorationGroup";

        if (assigns && (withoutOperands || WithoutResult.Contains(op.Text)))
        {
            report(tokens[start], $"{op.Text} は結果の ID を持たないため、'=' で結果を受け取れません。");
            return;
        }

        if (typed && typeless)
        {
            report(tokens[afterName + 1], $"{op.Text} は結果の型を持たないため、':' で型を指定できません。");
            return;
        }

        if (withoutOperands && opcode + 1 < end)
        {
            report(op, $"{op.Text} はオペランドを持ちません。");
            return;
        }

        if (assigns)
        {
            if (tokens[start].Text == "%")
            {
                defined.Add(tokens[start + 1].Text);
            }

            if (typed)
            {
                CheckOperands(tokens, afterName + 1, opcode - 1, -1, defined, report);
            }
        }

        // '=' を使用しない形では、結果の ID は型の後ろにある。型を持たない命令では先頭にある。
        CheckOperands(tokens, opcode + 1, end, assigns || WithoutResult.Contains(op.Text) ? -1 : typeless ? 0 : 1, defined, report);

        void Unexpected(int at, string expected)
        {
            if (at < tokens.Length)
            {
                report(tokens[at], $"'{tokens[at].Text}' の前に、{expected}が必要です。");
            }
        }
    }

    /// <summary>オペランドの並びの、定義していない ID と区切りの不足。<c>result</c> は結果の ID の位置 (何番目のオペランドか) で、存在しない場合は -1。</summary>
    private static void CheckOperands(ShaderSyntaxToken[] tokens, int start, int end, int result, HashSet<string> defined, Action<ShaderSyntaxToken, string> report)
    {
        int operand = 0;

        for (int i = start; i < end; operand++)
        {
            if (tokens[i].Kind is ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.ColonToken)
            {
                report(tokens[i], $"オペランドに '{tokens[i].Text}' は使用できません。前の命令の末尾の ';' が不足している可能性があります。");
                return;
            }

            if (tokens[i].Text == "%" && i + 1 < end)
            {
                string id = tokens[i + 1].Text;

                if (operand == result)
                {
                    defined.Add(id);
                }
                else if (!defined.Contains(id))
                {
                    report(tokens[i], $"ID '%{id}' は、この spirv_asm の前の命令で定義されていません。");
                }

                i += 2;
                continue;
            }

            i = SkipOperand(tokens, i, end);
        }
    }

    /// <summary>ID 以外のオペランド (<c>$(式)</c>・<c>$$型</c>・列挙子・数値など) の、後ろの位置。</summary>
    private static int SkipOperand(ShaderSyntaxToken[] tokens, int at, int end)
    {
        while (at < end && tokens[at].Text is "$" or "$$" or "&" or "!" or "*" or "-")
        {
            at++;
        }

        bool closes = at < end && tokens[at].Kind == ShaderSyntaxKind.OpenParenToken;
        at = closes ? at : at + 1;

        // 型引数・入れ子の型・配列と、| でつないだ列挙子は、同じオペランドに含まれる。
        while (at < end)
        {
            if (tokens[at].Kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenBracketToken)
            {
                int depth = 0;

                for (; at < end; at++)
                {
                    depth += tokens[at].Kind switch
                    {
                        ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenBracketToken => 1,
                        ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.CloseBracketToken => -1,
                        ShaderSyntaxKind.GreaterThanGreaterThanToken => -2,
                        _ => 0,
                    };

                    if (depth <= 0)
                    {
                        at++;
                        break;
                    }
                }
            }
            else if (tokens[at].Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken or ShaderSyntaxKind.BarToken)
            {
                at += 2;
            }
            else if (tokens[at].Kind == ShaderSyntaxKind.AsteriskToken)
            {
                at++;
            }
            else
            {
                break;
            }
        }

        return at;
    }
}
