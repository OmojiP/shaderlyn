using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>ライブラリの外部から呼び出せる関数を判定する。</summary>
internal static class HlslExports
{
    /// <summary>ライブラリに含めて、外部へ公開する関数か。</summary>
    /// <param name="program">解析する単位。</param>
    /// <param name="function">関数。</param>
    /// <returns><c>export</c> を付けた関数と、既定のリンケージが <c>external</c> の場合の、修飾子のない関数の場合は <see langword="true"/>。</returns>
    /// <remarks><c>inline</c> の関数と構造体の中で定義したメソッドは、呼び出されない限り DXC が出力しない。</remarks>
    public static bool IsExported(AnalyzedProgram program, FunctionDeclarationSyntax function)
        => program.Unit.Target is { Stage: HlslShaderStage.Library }
           && function is { IsDefinition: true, Parent: CompilationUnitSyntax or NamespaceDeclarationSyntax }
           && !Has(function, "static")
           && !Has(function, "inline")
           && (Has(function, "export") || (HasExternalLinkage(program) && !HasShaderAttribute(function)));

    /// <summary>呼び出し元がなくても、DXC が再帰を検査する関数。</summary>
    /// <param name="program">解析する単位。</param>
    /// <returns><c>export</c> か <c>[shader]</c> を付けた関数。既定のリンケージが <c>external</c> の場合は、メソッドと <c>inline</c> の関数も含む。</returns>
    public static IEnumerable<FunctionDeclarationSyntax> RecursionRoots(AnalyzedProgram program)
    {
        bool isExternal = HasExternalLinkage(program);

        return program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()
            .Where(f => f.Body is not null
                && (HasShaderAttribute(f)
                    || (Has(f, "export") && !Has(f, "static"))
                    || (isExternal
                        && (!Has(f, "static") || f.Parent is not (CompilationUnitSyntax or NamespaceDeclarationSyntax))
                        && !f.Ancestors().Any(a => a is TemplateDeclarationSyntax))));
    }

    /// <summary>修飾子のない関数を外部へ公開するか。<c>lib_6_x</c> は、指定しなくても公開する。</summary>
    private static bool HasExternalLinkage(AnalyzedProgram program)
        => program.Unit.Target is { IsOfflineLibrary: true }
           || (program.Tree.Language is HlslLanguageOptions language && language.Dialects.Any(d => d.ExternalLinkage));

    private static bool Has(FunctionDeclarationSyntax function, string modifier) => function.ModifierTokens.Any(m => m.TextIs(modifier));

    private static bool HasShaderAttribute(FunctionDeclarationSyntax function)
        => function.Attributes.Any(a => a.Name.Equals("shader", StringComparison.OrdinalIgnoreCase));
}
