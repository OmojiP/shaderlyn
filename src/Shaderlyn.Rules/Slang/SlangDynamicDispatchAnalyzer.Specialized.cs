using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary><c>[Specialize]</c> のインターフェイスの動的ディスパッチ (E52008) と、<c>String</c> の <c>reinterpret</c> (E41014)。</summary>
internal sealed partial class SlangDynamicDispatchAnalyzer
{
    private const int MaximumDepth = 8;

    private static void CheckStringReinterpretations(ShaderCompilation compilation, AnalyzedProgram program, Action<ShaderSyntaxToken, string> report)
    {
        SlangExecutedCode? executed = null;
        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
        SlangTypeContents types = new(program);

        foreach (InvocationExpressionSyntax call in program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (SlangExecutedCode.CalleeName(call) == "reinterpret" && !compilation.AllDeclaredNames.Contains("reinterpret") && call.ArgumentExpressions.ToArray() is [var value]
                && (value is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken } || binder.GetEvaluatorFor(value).Evaluate(value) == "String" || HoldsString(value))
                && (executed ??= new(compilation, program)).IsExecuted(call))
            {
                report(call.Target.FirstToken!, "String の値と String を含む構造体の値は、reinterpret で別の型に変換できません。");
            }
        }

        bool HoldsString(ExpressionSyntax value)
            => value is IdentifierExpressionSyntax identifier
               && binder.ResolveName(identifier).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Type: { } type } } }]
               && types.Contains(type.DescendantTokens(), n => n == "String");
    }

    /// <summary>具体的な型が 2 つ以上になる値での、<c>[Specialize]</c> のインターフェイスのメソッドの呼び出し (E52008)。</summary>
    private static void CheckSpecializedCalls(ShaderCompilation compilation, AnalyzedProgram program, SlangTypeContents types, SlangExecutedCode executed, Action<ShaderSyntaxToken, string> report)
    {
        CompilationUnitSyntax root = program.Tree.Root;

        if (!root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(IsSpecialized))
        {
            return;
        }

        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
        FunctionDeclarationSyntax[] functions = [.. root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()];

        foreach (InvocationExpressionSyntax call in root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (call.Target is MemberAccessExpressionSyntax { Target: var receiver } method && binder.GetEvaluatorFor(receiver).Evaluate(receiver) is { } name
                && types.Find(name) is { } face && IsSpecialized(face) && executed.IsExecuted(call)
                && (ConcreteTypes(receiver, call, 0) ?? PassedTypes(receiver)) is { Count: > 1 } found)
            {
                report(method.NameToken, $"[Specialize] のインターフェイス '{name}' の値が、実行時に {string.Join("・", found.Order(StringComparer.Ordinal))} のどれかになります。"
                    + "[Specialize] のインターフェイスでは、動的ディスパッチを使用できません。");
            }
        }

        // 仮引数の値の具体的な型。型が 1 つに決まる呼び出しでは、関数が特殊化される。
        HashSet<string>? PassedTypes(ExpressionSyntax receiver)
        {
            if (receiver is not IdentifierExpressionSyntax identifier
                || binder.ResolveName(identifier) is not { Candidates: [{ Declarator: ParameterSyntax { Parent: FunctionDeclarationSyntax { Parent: CompilationUnitSyntax } function } parameter }] }
                || parameter.ModifierTokens.Any(t => t.Text is "out" or "inout")
                || functions.Count(f => f.Name == function.Name) != 1
                || function.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(a => a.Left is IdentifierExpressionSyntax left && left.Name == parameter.Name))
            {
                return null;
            }

            int index = function.ParameterList.ToList().IndexOf(parameter);
            return root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                .Where(c => SlangExecutedCode.CalleeName(c) == function.Name && executed.IsExecuted(c))
                .Select(c => c.ArgumentExpressions.ElementAtOrDefault(index) is { } argument ? ConcreteTypes(argument, c, 0) : null)
                .FirstOrDefault(t => t is { Count: > 1 });
        }

        // 値の具体的な型。特定できない場合は null。
        HashSet<string>? ConcreteTypes(ExpressionSyntax value, InvocationExpressionSyntax use, int depth)
        {
            if (depth > MaximumDepth)
            {
                return null;
            }

            switch (value)
            {
                case InvocationExpressionSyntax call when SlangExecutedCode.CalleeName(call) is { } callee:
                    if (types.Find(callee) is { Keyword.Text: "struct" })
                    {
                        return [callee];
                    }

                    return functions.Where(f => f.Name == callee).ToArray() is [{ Body: { } body, Parent: CompilationUnitSyntax, GenericParameterTokens.IsDefaultOrEmpty: true }]
                        ? Union(body.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Select(r => r.Expression), use, depth) : null;

                case IdentifierExpressionSyntax identifier when binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false } variable }] }
                                                                && HlslConstantEvaluator.FunctionOf(use) is { } function:
                    AssignmentExpressionSyntax[] assignments = [.. function.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()
                        .Where(a => a.Left is IdentifierExpressionSyntax left && left.Name == identifier.Name)];

                    // 分岐の中の代入と、引数で受け渡す変数の値は、分岐の外の呼び出しだけで特定できる。
                    if (use.Ancestors().Any(a => a is IfStatementSyntax or SwitchStatementSyntax)
                        || assignments.Any(a => a.Span.Start > use.Span.Start || a.Ancestors().OfType<IfStatementSyntax>().Any(b => b.Condition is LiteralExpressionSyntax))
                        || function.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Where(c => c != use).SelectMany(c => c.ArgumentExpressions).Any(a => a is IdentifierExpressionSyntax passed && passed.Name == identifier.Name))
                    {
                        return null;
                    }

                    int last = Array.FindLastIndex(assignments, a => !a.Ancestors().Any(b => b is IfStatementSyntax));
                    return Union([.. last < 0 && variable.Initializer is { } initializer ? [initializer] : Array.Empty<ExpressionSyntax>(), .. assignments.Skip(Math.Max(last, 0)).Select(a => a.Right)], use, depth);

                default:
                    return null;
            }
        }

        HashSet<string>? Union(IEnumerable<ExpressionSyntax?> values, InvocationExpressionSyntax use, int depth)
        {
            HashSet<string> all = new(StringComparer.Ordinal);

            foreach (ExpressionSyntax? value in values)
            {
                if (value is null || ConcreteTypes(value, use, depth + 1) is not { } found)
                {
                    return null;
                }

                all.UnionWith(found);
            }

            return all;
        }

        static bool IsSpecialized(StructDeclarationSyntax type) => type.Keyword.Text == "interface" && type.LeadingAttributes.Any(a => a.Name == "Specialize");
    }
}
