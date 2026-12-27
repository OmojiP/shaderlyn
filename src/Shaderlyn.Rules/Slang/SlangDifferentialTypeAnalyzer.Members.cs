using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>コンパイラが作成する <c>Differential</c> の型の、存在しないフィールド (E30027) と、作成する値の引数の数 (E39999)。</summary>
internal sealed partial class SlangDifferentialTypeAnalyzer
{
    private static void CheckSynthesizedMembers(ShaderCompilation compilation, AnalyzedProgram program, IReadOnlyDictionary<string, StructDeclarationSyntax> synthesized,
        Action<ShaderSyntaxToken, string> report)
    {
        if (synthesized.Count == 0)
        {
            return;
        }

        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

        foreach (SyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
        {
            switch (node)
            {
                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Differential", Target: IdentifierExpressionSyntax { Name: var name } } construction } call
                    when synthesized.TryGetValue(name, out StructDeclarationSyntax? constructed):
                    bool?[] kept = [.. constructed.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables.Select(_ => IsKept(f)))];

                    if (kept.All(k => k is not null) && call.ArgumentExpressions.Count() > kept.Count(k => k == true))
                    {
                        report(construction.NameToken, $"{name}.Differential のフィールドは {kept.Count(k => k == true)} 個ですが、引数が {call.ArgumentExpressions.Count()} 個あります。微分しないフィールドは含まれません。");
                    }

                    break;

                case MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax value } member when StructureOf(value) is { } structure:
                    VariableDeclarationSyntax? field = structure.Fields.FirstOrDefault(f => f.Variables.Any(v => v.Name == member.Name));

                    if (field is null
                            ? !compilation.AllDeclaredNames.Contains(member.Name) && member.Name is not ("dzero" or "dadd" or "dmul")
                            : !field.HasModifier("static") && IsKept(field) == false)
                    {
                        report(member.NameToken, field is null
                            ? $"{structure.Name}.Differential に、フィールド '{member.Name}' は存在しません。"
                            : $"フィールド '{member.Name}' は微分しないため、{structure.Name}.Differential に存在しません。");
                    }

                    break;
            }
        }

        StructDeclarationSyntax? StructureOf(IdentifierExpressionSyntax value)
        {
            if (binder.ResolveName(value) is not { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: { } declarator }] })
            {
                return null;
            }

            TypeSyntax? type = declarator switch
            {
                ParameterSyntax { IsArray: false } parameter => parameter.Type,
                VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } => declaration.Type,
                _ => null,
            };

            return type?.DescendantTokens().Where(t => t.Text is not ("in" or "out" or "inout" or "const" or "no_diff")).ToArray() is [var owner, { Kind: ShaderSyntaxKind.DotToken }, { Text: "Differential" }]
                ? synthesized.GetValueOrDefault(owner.Text)
                : null;
        }

        // Differential の型に含まれるフィールドか。特定できない型の場合は null。
        static bool? IsKept(VariableDeclarationSyntax field)
            => field.HasModifier("no_diff") || field.Type.ModifierTokens.Any(t => t.Text == "no_diff") || PlainFieldType().IsMatch(field.Type.Name) ? false
                : DifferentiableFieldType().IsMatch(field.Type.Name) ? true
                : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(u?int|bool|u?int(8|16|32|64)_t)([1-4](x[1-4])?)?$")]
    private static partial System.Text.RegularExpressions.Regex PlainFieldType();

    [System.Text.RegularExpressions.GeneratedRegex(@"^(float|half|double)([1-4](x[1-4])?)?$")]
    private static partial System.Text.RegularExpressions.Regex DifferentiableFieldType();
}
