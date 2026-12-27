using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>インターフェイスの値のメソッドが使用する <c>This</c> と関連型の、一致しない型の受け渡し (E30019)。</summary>
/// <remarks>
/// slangc は、インターフェイスの値の具体的な型を変数ごとに区別する。値をインターフェイスの型の別の変数に代入すると、別の型として扱う。
/// 書き換える変数の型は、使用するたびに別の型になる。
/// </remarks>
internal sealed partial class SlangDynamicDispatchAnalyzer
{
    /// <summary>具体的な型の由来。</summary>
    /// <param name="Owner">型を決めるインターフェイスの値の変数。どの値の型とも一致しない場合は <see langword="null"/>。</param>
    /// <param name="Associated">関連型の名前。値自身の型 (<c>This</c>) の場合は <see langword="null"/>。</param>
    private readonly record struct ErasedType(ShaderSyntaxNode? Owner, string? Associated);

    private static void CheckErasedTypes(ShaderCompilation compilation, AnalyzedProgram program, SlangTypeContents types, Action<ShaderSyntaxToken, string> report)
    {
        CompilationUnitSyntax root = program.Tree.Root;

        // extension は、メソッドの多重定義と変換を追加できる。
        if (root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(s => s.Keyword.Text == "extension"))
        {
            return;
        }

        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
        FunctionDeclarationSyntax[] functions = [.. root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()];
        Dictionary<StructDeclarationSyntax, HashSet<string>> associated = new(ReferenceEqualityComparer.Instance);

        foreach (FunctionDeclarationSyntax function in functions.Where(f => f.Body is not null && f.GenericParameterTokens.IsDefaultOrEmpty))
        {
            foreach (ShaderSyntaxNode node in function.Body!.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                switch (node)
                {
                    case InvocationExpressionSyntax call when MethodOf(call) is { } target:
                        foreach ((ExpressionSyntax argument, ParameterSyntax parameter) in call.ArgumentExpressions.Zip(target.Method.ParameterList))
                        {
                            if (ErasedName(parameter.Type, target.Interface) is not { } name || (TypeOf(argument) ?? ConcreteType(argument)) is not { } given)
                            {
                                continue;
                            }

                            ErasedType expected = new(target.Stable ? target.Variable.Node : null, name.Length == 0 ? null : name);

                            if (expected.Owner is null || given != expected)
                            {
                                report(argument.FirstToken!, $"'{target.Method.Name}' の引数の型は、'{target.Variable.Name}' の具体的な型から決まる {Describe(name)} です。"
                                    + "別の変数の値は、具体的な型が一致することを確認できないため渡せません。");
                            }
                        }

                        break;

                    // 関連型の値から、組み込みの数値の型への変換。
                    case VariableDeclaratorSyntax { IsArray: false, Initializer: { } initializer, Parent: VariableDeclarationSyntax { Type: { IsPointer: false } type } } when IsNumeric(type.Name):
                        CheckConversion(initializer, type.Name);
                        break;

                    case ReturnStatementSyntax { Expression: { } returned } when IsNumeric(function.ReturnType.Name):
                        CheckConversion(returned, function.ReturnType.Name);
                        break;

                    case InvocationExpressionSyntax { Target: not MemberAccessExpressionSyntax, TargetName: { } constructed } conversion when IsNumeric(constructed) && conversion.ArgumentExpressions.ToArray() is [var only]:
                        CheckConversion(only, constructed);
                        break;

                    case CastExpressionSyntax cast when IsNumeric(cast.Type.Name):
                        CheckConversion(cast.Operand, cast.Type.Name);
                        break;

                    case AssignmentExpressionSyntax { OperatorToken.Text: "=" } assignment
                        when binder.GetEvaluatorFor(assignment.Left).Evaluate(assignment.Left) is { } written && IsNumeric(written):
                        CheckConversion(assignment.Right, written);
                        break;
                }
            }
        }

        static string? NameOf(ShaderSyntaxNode declarator) => (declarator as ParameterSyntax)?.Name ?? (declarator as VariableDeclaratorSyntax)?.Name;

        bool IsNumeric(string name) => compilation.TypeSystem.TryDescribeNumeric(name, out _);

        static string Describe(string name) => name.Length == 0 ? "This" : $"関連型 {name}";

        void CheckConversion(ExpressionSyntax value, string type)
        {
            if (TypeOf(value) is { } from && (from.Associated is not null || value is InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax }))
            {
                report(value.FirstToken!, $"インターフェイスの値の{(from.Associated is { } name ? $"関連型 {name} " : "具体的な型")}は、実行時まで決まらないため、{type} に変換できません。");
            }
        }

        // インターフェイスの型の変数か仮引数。書き換えない局所変数だけが、同じ型を保つ。
        (StructDeclarationSyntax Interface, bool Stable, string Name)? InterfaceVariable(ShaderSyntaxNode declarator, int depth)
        {
            (TypeSyntax? type, string name) = declarator switch
            {
                ParameterSyntax { IsArray: false } parameter => (parameter.Type, parameter.Name),
                VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } variable => (declaration.Type, variable.Name),
                _ => (null, string.Empty),
            };

            if (type is not { IsPointer: false, ArrayRanks.IsEmpty: true, NestedTypeTokens.IsEmpty: true, OpenAngle: null } || depth > MaximumDepth)
            {
                return null;
            }

            string? interfaceName = type.Name;

            if (type.Name is "let" or "var")
            {
                interfaceName = (declarator as VariableDeclaratorSyntax)?.Initializer switch
                {
                    InvocationExpressionSyntax call when SlangExecutedCode.CalleeName(call) is { } callee
                        => functions.Where(f => f.Name == callee).ToArray() is [{ GenericParameterTokens.IsDefaultOrEmpty: true } only] ? only.ReturnType.Name : null,
                    IdentifierExpressionSyntax copied when Declaration(copied) is { } source && source != declarator && InterfaceVariable(source, depth + 1) is { } original => original.Interface.Name,
                    _ => null,
                };
            }

            return interfaceName is not null && types.IsValueInterface(interfaceName) && types.Find(interfaceName) is { GenericParameterTokens.IsDefaultOrEmpty: true } face
                ? (face, declarator is VariableDeclaratorSyntax && !IsModified(declarator, name), name)
                : null;
        }

        ShaderSyntaxNode? Declaration(IdentifierExpressionSyntax identifier)
            => binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: { } declarator }] } ? declarator : null;

        bool IsModified(ShaderSyntaxNode declarator, string name)
            => declarator.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is not { } owner
               || owner.DescendantNodesAndSelf().Any(n => n switch
               {
                   AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax left } => left.Name == name,
                   InvocationExpressionSyntax call => call.ArgumentExpressions.Any(a => a is IdentifierExpressionSyntax passed && passed.Name == name) && MayWriteArguments(call),
                   _ => false,
               });

        // 同じ名前の関数がどれも、書き込みのできる仮引数を持たないことを確認できない場合。
        bool MayWriteArguments(InvocationExpressionSyntax call)
        {
            string? name = call.Target is MemberAccessExpressionSyntax member ? member.Name : call.TargetName;

            // 値の作成は、引数を書き換えない。
            if (call.Target is not MemberAccessExpressionSyntax && name is not null && IsNumeric(name))
            {
                return false;
            }

            FunctionDeclarationSyntax[] called = [.. functions.Where(f => f.Name == name)];
            return called.Length == 0 || called.SelectMany(f => f.ParameterList).Any(p => p.ModifierTokens.Concat(p.Type.ModifierTokens).Any(t => t.Text is "out" or "inout" or "__ref" or "ref"));
        }

        // インターフェイスに宣言したメソッドの呼び出し。
        (StructDeclarationSyntax Interface, FunctionDeclarationSyntax Method, ShaderSyntaxNode Variable, bool Stable, string Name)? FindMethod(InvocationExpressionSyntax call)
            => call is { Target: MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax receiver } method }
               && Declaration(receiver) is { } declarator && InterfaceVariable(declarator, 0) is { } variable
               && variable.Interface.Members.OfType<FunctionDeclarationSyntax>().Where(m => m.Name == method.Name).ToArray() is [{ GenericParameterTokens.IsDefaultOrEmpty: true } found]
               && found.ParameterList.Count() == call.ArgumentExpressions.Count()
                ? (variable.Interface, found, declarator, variable.Stable, variable.Name)
                : null;

        Call? MethodOf(InvocationExpressionSyntax call)
            => FindMethod(call) is { } found ? new Call(found.Interface, found.Method, new Receiver(found.Variable, found.Name), found.Stable) : null;

        // 値の具体的な型。特定できない場合は null。
        ErasedType? TypeOf(ExpressionSyntax value, int depth = 0)
        {
            switch (value)
            {
                case ParenthesizedExpressionSyntax inner:
                    return TypeOf(inner.Expression, depth);

                case InvocationExpressionSyntax call when MethodOf(call) is { } method:
                    return ErasedName(method.Method.ReturnType, method.Interface) is { } name ? new ErasedType(method.Stable ? method.Variable.Node : null, name.Length == 0 ? null : name) : null;

                case IdentifierExpressionSyntax identifier when depth < MaximumDepth && Declaration(identifier) is { } declarator:
                    // let x = value.make(); は、value の型を引き継ぐ。
                    if (declarator is VariableDeclaratorSyntax { IsArray: false, Initializer: InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax } initializer, Parent: VariableDeclarationSyntax { Type.Name: "let" or "var" } } variable
                        && !IsModified(declarator, variable.Name))
                    {
                        return TypeOf(initializer, depth + 1);
                    }

                    // value.E x の型。
                    if (declarator is VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Type: { } written } }
                        && written.DescendantTokens().ToArray() is [var owner, { Kind: ShaderSyntaxKind.DotToken }, var associatedName]
                        && declarator.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault()?.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>()
                            .Where(n => n is VariableDeclaratorSyntax or ParameterSyntax && NameOf(n) == owner.Text).ToArray() is [var only]
                        && InterfaceVariable(only, 0) is { Stable: true } ownerVariable && AssociatedTypes(program.Tree.PreprocessResult.Tokens, ownerVariable.Interface).Contains(associatedName.Text))
                    {
                        return new ErasedType(only, associatedName.Text);
                    }

                    return InterfaceVariable(declarator, 0) is { } found ? new ErasedType(found.Stable ? declarator : null, null) : null;

                default:
                    return null;
            }
        }

        // リテラルと構造体の作成は、インターフェイスの値の型と一致しない。
        ErasedType? ConcreteType(ExpressionSyntax value)
            => value is LiteralExpressionSyntax || (value is InvocationExpressionSyntax call && SlangExecutedCode.CalleeName(call) is { } created && types.Find(created) is { Keyword.Text: "struct" })
                ? new ErasedType(null, null) : null;

        // This は空の文字列、関連型はその名前。ほかの型は null。
        string? ErasedName(TypeSyntax type, StructDeclarationSyntax face)
        {
            if (type is not { IsPointer: false, ArrayRanks.IsEmpty: true, NestedTypeTokens.IsEmpty: true, OpenAngle: null })
            {
                return null;
            }

            if (type.Name == "This")
            {
                return string.Empty;
            }

            if (!associated.TryGetValue(face, out HashSet<string>? names))
            {
                associated[face] = names = [.. AssociatedTypes(program.Tree.PreprocessResult.Tokens, face)];
            }

            return names.Contains(type.Name) ? type.Name : null;
        }
    }

    /// <summary>制約のない関連型の名前。</summary>
    private static IEnumerable<string> AssociatedTypes(ImmutableArray<ShaderSyntaxToken> tokens, StructDeclarationSyntax face)
    {
        for (int i = tokens.IndexOf(face.OpenBrace); i >= 0 && i + 2 < tokens.Length && tokens[i] != face.CloseBrace; i++)
        {
            if (tokens[i].Text == "associatedtype" && tokens[i + 2].Kind == ShaderSyntaxKind.SemicolonToken)
            {
                yield return tokens[i + 1].Text;
            }
        }
    }

    private readonly record struct Receiver(ShaderSyntaxNode Node, string Name);

    private readonly record struct Call(StructDeclarationSyntax Interface, FunctionDeclarationSyntax Method, Receiver Variable, bool Stable);
}
