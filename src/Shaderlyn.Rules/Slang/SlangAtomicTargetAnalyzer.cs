using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang のアトミック操作の関数 (<c>InterlockedAdd</c>・<c>atomicAdd</c> など) の対象にできない変数を検査する (SG0505)。</summary>
/// <remarks>仮引数は、共有される変数を渡した場合に対象にできるため検査しない。</remarks>
internal sealed class SlangAtomicTargetAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.InvalidAtomicTarget, SlangRuleDescriptors.NotWritable];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            HashSet<string>? functions = null;
            SlangExecutedCode? executed = null;
            bool isGlsl = SlangBufferBlocks.IsGlslFile(program);

            foreach (InvocationExpressionSyntax call in program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                // Interlocked の関数の対象は、出力の引数として別に検査する。
                if (isGlsl && call.Target is IdentifierExpressionSyntax { Name: var atomic } && IsGlslAtomic(atomic) && call.ArgumentExpressions.FirstOrDefault() is { } written
                    && PrivateRoot(binder, written, isGlsl) is null && SlangWriteTarget.Describe(binder, written) is { } reason && compilation.GetFunctionDeclarations(atomic, program).IsEmpty
                    && compilation.IsReportable(written) && written.GetLocation() is { } writtenAt)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.NotWritable, writtenAt, $"{reason}ため、{atomic} で書き換えられません。"));
                    continue;
                }

                if (call.Target is not IdentifierExpressionSyntax { Name: var name }
                    || !(IsInterlocked(name) || (isGlsl && IsGlslAtomic(name)))
                    || call.ArgumentExpressions.FirstOrDefault() is not { } target
                    || PrivateRoot(binder, target, isGlsl) is not { } root
                    || (functions ??= [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Select(f => f.Name)]).Contains(name)
                    || !(executed ??= new(compilation, program)).IsExecuted(call)
                    || !compilation.IsReportable(target) || target.GetLocation() is not { } location)
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InvalidAtomicTarget, location,
                    $"{name} の対象に、変数 '{root}' は使用できません。{(isGlsl ? "shared の変数か、buffer のメンバー" : "groupshared の変数か、RWStructuredBuffer・RWTexture2D などの要素")}を使用してください。"));
            }
        }
    }

    private static bool IsInterlocked(string name)
        => name is "InterlockedAdd" or "InterlockedAnd" or "InterlockedOr" or "InterlockedXor" or "InterlockedMin" or "InterlockedMax"
            or "InterlockedExchange" or "InterlockedCompareExchange" or "InterlockedCompareStore";

    /// <summary>GLSL のアトミック操作の関数の名前か。</summary>
    internal static bool IsGlslAtomic(string name)
        => name is "atomicAdd" or "atomicAnd" or "atomicOr" or "atomicXor" or "atomicMin" or "atomicMax" or "atomicExchange" or "atomicCompSwap";

    /// <summary>対象が、ほかのスレッドと共有されない変数か、その要素の場合の、変数の名前。</summary>
    private static string? PrivateRoot(ExpressionTypeBinder binder, ExpressionSyntax target, bool isGlsl)
    {
        while (target is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax)
        {
            target = target switch
            {
                MemberAccessExpressionSyntax member => member.Target,
                ElementAccessExpressionSyntax element => element.Target,
                ParenthesizedExpressionSyntax parenthesized => parenthesized.Expression,
                _ => target,
            };
        }

        return target is IdentifierExpressionSyntax identifier
               && binder.ResolveName(identifier) is { Kind: var kind, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration }, Condition.IsAlways: true }] }
               && IsPlain(binder, declaration.Type)
               && (kind == DeclaredNameKind.Local
                   ? !declaration.HasModifier("static") && !declaration.HasModifier("groupshared")
                   : kind == DeclaredNameKind.Global && (isGlsl
                       ? declaration.ModifierTokens.IsDefaultOrEmpty && declaration.Type.ModifierTokens.IsDefaultOrEmpty
                       : declaration.HasModifier("static") && !declaration.HasModifier("groupshared") && !declaration.HasModifier("const")))
            ? identifier.Name
            : null;
    }

    /// <summary>数値の型か、数値の型のフィールドだけを持つ構造体か。リソースとポインターを経由する対象を除く。</summary>
    private static bool IsPlain(ExpressionTypeBinder binder, TypeSyntax type)
        => type is { IsPointer: false, NestedTypeTokens.IsEmpty: true, OpenAngle: null }
           && (binder.TypeSystem.TryDescribeNumeric(type.Name, out _)
               || (type.Ancestors().LastOrDefault() is CompilationUnitSyntax root
                   && root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.Name == type.Name).ToArray() is [{ Keyword.Text: "struct" } structure]
                   && structure.Fields.All(f => !f.Type.IsPointer && binder.TypeSystem.TryDescribeNumeric(f.Type.Name, out _))));
}
