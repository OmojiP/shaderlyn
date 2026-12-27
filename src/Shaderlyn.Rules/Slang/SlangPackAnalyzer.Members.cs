using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <content>構造体の型の並びを受け取るメソッド (<c>void f(expand each T v)</c>) の呼び出しの検査。</content>
internal sealed partial class SlangPackAnalyzer
{
    /// <summary>構造体の型引数と個数が一致しない実引数を報告する。</summary>
    private static void CheckMemberPacks(ShaderCompilation compilation, AnalyzedProgram program, Action<ShaderSyntaxToken, string> report)
    {
        CompilationUnitSyntax root = program.Tree.Root;

        if (!root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(s => s.GenericParameterTokens is [_, { Text: "each" }, _, _]))
        {
            return;
        }

        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

        foreach (InvocationExpressionSyntax call in root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            TypeSyntax? type = null;
            StructDeclarationSyntax? structure = null;

            switch (call.Target)
            {
                case IdentifierExpressionSyntax inner when binder.ResolveName(inner).Kind == DeclaredNameKind.NotFound && compilation.GetFunctionDeclarations(inner.Name, program).IsDefaultOrEmpty
                                                           && !compilation.TypeSystem.IsKnownFunction(inner.Name, program.Tree):
                    structure = inner.Ancestors().OfType<StructDeclarationSyntax>().FirstOrDefault();
                    break;

                case MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax value }
                    when binder.ResolveName(value).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Type: { IsPointer: false, NestedTypeTokens.IsDefaultOrEmpty: true } declared } } }]:
                    type = declared;
                    structure = root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.Name == declared.Name).ToArray() is [var only] ? only : null;
                    break;
            }

            string? name = call.Target is MemberAccessExpressionSyntax named ? named.Name : (call.Target as IdentifierExpressionSyntax)?.Name;

            if (structure is not { GenericParameterTokens: [_, { Text: "each" }, var pack, _], BaseType: null }
                || structure.Members.OfType<FunctionDeclarationSyntax>().Where(f => f.Name == name).ToArray() is not [{ GenericParameterTokens.IsDefaultOrEmpty: true } method]
                || root.Declarations.OfType<IncompleteDeclarationSyntax>().Any(d => d.Tokens is [{ Text: "extension" or "__extension" }, ..] && d.Tokens.Any(t => t.Text == name))
                || method.ParameterList.ToArray() is not [{ DefaultValue: null } parameter]
                || !parameter.DescendantTokens().Select(t => t.Text).Take(3).SequenceEqual(["expand", "each", pack.Text])
                || call.ArgumentExpressions.Any(a => a.DescendantTokens().Any(t => t.Text is "expand" or "each" || IsPack(call, t.Text))))
            {
                continue;
            }

            int count = call.ArgumentExpressions.Count();

            // 構造体の中の f(5)。並びの長さは、構造体を特殊化するまで決まらない。
            if (call.Target is IdentifierExpressionSyntax own)
            {
                report(own.Identifier, $"'{method.Name}' には、'{pack.Text}' の並びを渡してください (expand each …)。{count} 個の値は、'{pack.Text}' の並びと一致しません。");
            }
            else if (call.Target is MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax receiver } member
                     && type is { TemplateArguments: { IsDefaultOrEmpty: false } arguments }
                     && arguments.Select((t, i) => t.Kind == (i % 2 == 0 ? ShaderSyntaxKind.IdentifierToken : ShaderSyntaxKind.CommaToken)).All(m => m)
                     && !receiver.Ancestors().OfType<FunctionDeclarationSyntax>().Any(f => !f.GenericParameterTokens.IsDefaultOrEmpty)
                     && !receiver.Ancestors().OfType<StructDeclarationSyntax>().Any()
                     && (arguments.Length + 1) / 2 is var required && required != count)
            {
                report(member.NameToken, $"'{method.Name}' には {required} 個の値が必要ですが、{count} 個の値を渡しています。");
            }
        }

        // 並びの仮引数 (expand each T e) は、名前だけでも並びとして渡せる。
        static bool IsPack(InvocationExpressionSyntax call, string name)
            => call.Ancestors().OfType<FunctionDeclarationSyntax>().SelectMany(f => f.ParameterList).Any(p => p.Name == name && p.DescendantTokens().Any(t => t.Text is "expand" or "each"));
    }
}
