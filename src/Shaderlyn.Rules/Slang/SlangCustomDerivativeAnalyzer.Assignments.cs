using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>微分する値を、微分を保持しない場所に書き込む代入 (E41031) と実引数 (E41025)。</summary>
internal sealed partial class SlangCustomDerivativeAnalyzer
{
    /// <summary>実引数の微分を結果に伝える、組み込みの関数。</summary>
    private static readonly HashSet<string> DifferentiableBuiltins = new(StringComparer.Ordinal)
    {
        "abs", "acos", "asin", "atan", "atan2", "cos", "cosh", "exp", "exp2", "frac", "log", "log2", "log10", "rcp", "rsqrt", "saturate", "sin", "sinh", "sqrt", "tan", "tanh",
        "pow", "min", "max", "clamp", "lerp", "mad", "fma", "fmod", "length", "distance", "dot", "cross", "normalize", "reflect", "refract", "mul", "degrees", "radians", "float", "float2", "float3", "float4", "half", "half2", "half3", "half4",
    };

    private static void CheckLostDerivatives(ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax[] all, ImmutableArray<ShaderSyntaxToken> tokens, SyntaxTreeAnalysisContext context)
    {
        FunctionDeclarationSyntax[] callers = [.. all.Where(f => f.Body is not null && DifferentiabilityLevel(f) is 1 or 2)];

        if (callers.Length == 0)
        {
            return;
        }

        SlangTypeContents types = new(program);
        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
        Dictionary<ShaderSyntaxToken, int> positions = new(ReferenceEqualityComparer.Instance);

        for (int i = 0; i < tokens.Length; i++)
        {
            positions[tokens[i]] = i;
        }

        // extension で IDifferentiable に適合させた型は、微分を保持するかを特定できない。
        HashSet<string> extended = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.Keyword.Text == "extension").Select(s => s.Name)];

        foreach (FunctionDeclarationSyntax caller in callers)
        {
            VariableDeclaratorSyntax[] locals = [.. caller.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>()];
            AssignmentExpressionSyntax[] assignments = [.. caller.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()];

            foreach (AssignmentExpressionSyntax assignment in assignments)
            {
                if (assignment.OperatorToken.Text is "=" or "+=" or "-=" or "*=" or "/=" && LosesDerivative(assignment.Left) && Carries(assignment.Right, []) && !IsNeverExecuted(assignment))
                {
                    Report(assignment.Left.LastToken, "微分する値を、微分を保持しない場所に書き込んでいます。微分しない場合は detach(…) を使用してください。");
                }
            }

            foreach (InvocationExpressionSyntax call in caller.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (compilation.ResolveCall(call, program).Declaration is not { } callee || DifferentiabilityLevel(callee) is not (1 or 2) || !callee.GenericParameterTokens.IsDefaultOrEmpty || IsNoDiff(call, tokens, positions))
                {
                    continue;
                }

                foreach ((ExpressionSyntax argument, ParameterSyntax parameter) in call.ArgumentExpressions.Zip(callee.ParameterList))
                {
                    if (parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).ToArray() is var modifiers && modifiers.Any(t => t.Text is "out" or "inout") && !modifiers.Any(t => t.Text == "no_diff")
                        && DifferentiableType().IsMatch(parameter.Type.Name) && LosesDerivative(argument))
                    {
                        Report(argument.LastToken, $"微分する関数 '{callee.Name}' の {string.Join(" ", modifiers.Where(t => t.Text is "out" or "inout").Select(t => t.Text))} の仮引数に、微分を保持しない場所を渡しています。局所変数に受け取ってください。");
                    }
                }
            }

            // 微分を保持しない場所か。IDifferentiable でない構造体のフィールド、no_diff のフィールドと out の仮引数、関数の外の変数、構造化バッファの要素が当てはまる。
            bool LosesDerivative(ExpressionSyntax target)
            {
                bool hasLost = false;
                bool hasIndex = false;

                for (ExpressionSyntax current = target; ;)
                {
                    switch (current)
                    {
                        // ParameterBlock などのフィールドのバッファの要素。
                        case ElementAccessExpressionSyntax { Target: MemberAccessExpressionSyntax buffer } when BufferElementOf(FieldOf(buffer)) is { } content:
                            return IsDifferentiable(content);

                        case ElementAccessExpressionSyntax element:
                            hasIndex = true;
                            current = element.Target;
                            continue;

                        case MemberAccessExpressionSyntax access when binder.GetEvaluatorFor(access.Target).Evaluate(access.Target) is { } type:
                            if (types.Find(type) is { Keyword.Text: "struct" } structure)
                            {
                                if (extended.Contains(type) || structure.Fields.FirstOrDefault(f => f.Variables.Any(v => v.Name == access.Name)) is not { } field || !IsDifferentiableField(field))
                                {
                                    return false;
                                }

                                hasLost |= structure.BaseTypes.IsEmpty || field.ModifierTokens.Concat(field.Type.ModifierTokens).Any(t => t.Text == "no_diff");
                            }
                            else if (!DifferentiableType().IsMatch(type))
                            {
                                return false;
                            }

                            current = access.Target;
                            continue;

                        case IdentifierExpressionSyntax root:
                            return (hasLost && binder.ResolveName(root) is { Kind: DeclaredNameKind.Local })
                                   || ((IsOutside(root, hasIndex) || IsUndifferentiatedOutput(root)) && WrittenType(target, root) is { } written && IsDifferentiable(written));

                        default:
                            return false;
                    }
                }
            }

            bool IsDifferentiable(string type)
                => DifferentiableType().IsMatch(type) || (!extended.Contains(type) && types.Find(type) is { Keyword.Text: "struct" } structure && structure.BaseTypes.Any(b => b.Name == "IDifferentiable"));

            string? WrittenType(ExpressionSyntax target, IdentifierExpressionSyntax root)
                => binder.GetEvaluatorFor(target).Evaluate(target)
                   ?? (binder.ResolveName(root).Candidates is [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable }]
                       && target.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>().Count() == 1 + ArraySizeAnalyzer.Split(variable.AllArrayRanks).Length
                       && !target.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>().Any() ? BufferElementOf(declaration.Type) : null);

            static string? BufferElementOf(TypeSyntax? type)
                => type is { NameToken.Text: "RWStructuredBuffer" or "RasterizerOrderedStructuredBuffer", TemplateArguments: [var element] } ? element.Text : null;

            // リソースをフィールドに持つ構造体の変数か ConstantBuffer・ParameterBlock の、フィールドの型。
            TypeSyntax? FieldOf(MemberAccessExpressionSyntax access)
                => access.Target is IdentifierExpressionSyntax owner
                   && binder.ResolveName(owner).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Type: var type } } }]
                   && types.Find(type is { NameToken.Text: "ConstantBuffer" or "ParameterBlock", TemplateArguments: [var content] } ? content.Text : type.Name) is { Keyword.Text: "struct" } structure
                   && structure.Fields.FirstOrDefault(f => f.Variables.Any(v => v.Name == access.Name && !v.IsArray)) is { } field ? field.Type : null;

            // no_diff を付けた out・inout の仮引数か。
            bool IsUndifferentiatedOutput(IdentifierExpressionSyntax root)
                => binder.ResolveName(root) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: ParameterSyntax parameter }] }
                   && parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Select(t => t.Text).ToArray() is var modifiers && modifiers.Contains("no_diff") && modifiers.Any(m => m is "out" or "inout");

            // 結果の微分が、実引数の微分だけで決まるか。ほかの微分する関数の結果は、no_diff の値を渡す場合も微分を持つ。
            bool DependsOnlyOnArguments(FunctionDeclarationSyntax function, FunctionDeclarationSyntax? backward, FunctionDeclarationSyntax? forward)
                => IsReadNone(function) && (backward is null || IsReadNone(backward)) && (forward is null || IsReadNone(forward))
                   && (!function.GenericParameterTokens.IsDefaultOrEmpty || DifferentiabilityLevel(function) == 0);

            // 属性は、前方宣言にだけ書いたものも有効になる。
            bool IsReadNone(FunctionDeclarationSyntax function)
                => all.Any(f => f.Name == function.Name && ReferenceEquals(f.Parent, function.Parent) && (f == function || f.Body is null) && f.Attributes.Any(a => a.Name == "__readNone"));

            static bool IsNeverExecuted(ShaderSyntaxNode node) => node.Ancestors().OfType<IfStatementSyntax>().Any(b => b.Condition is LiteralExpressionSyntax { Token.Text: "0" or "false" } or IdentifierExpressionSyntax { Name: "false" } && node.Ancestors().Contains(b.ThenStatement));

            // groupshared・static の変数か、構造化バッファか。
            bool IsOutside(IdentifierExpressionSyntax root, bool hasIndex)
            {
                if (binder.ResolveName(root) is not { Kind: DeclaredNameKind.Local or DeclaredNameKind.Global, Candidates: [{ Declarator: { } declarator }] })
                {
                    return false;
                }

                (TypeSyntax? type, ImmutableArray<ShaderSyntaxToken> modifiers) = declarator switch
                {
                    ParameterSyntax parameter => (parameter.Type, []),
                    { Parent: VariableDeclarationSyntax declaration } => (declaration.Type, declaration.ModifierTokens.AddRange(declaration.Type.ModifierTokens)),
                    _ => (null, []),
                };

                return modifiers.Any(m => m.Text is "groupshared" or "static")
                       || (hasIndex && type?.NameToken.Text is "RWStructuredBuffer" or "RasterizerOrderedStructuredBuffer");
            }

            // use の時点の変数の値が、微分を運ぶか。宣言の値 (initial) か、use の前の代入のうち、後ろの代入で必ず上書きされないもので判定する。
            bool CarriesAt(ExpressionSyntax use, string name, Func<bool> initial, HashSet<string> visited)
            {
                foreach (AssignmentExpressionSyntax written in assignments.Reverse())
                {
                    if (written.Left is not IdentifierExpressionSyntax left || left.Name != name || written.OperatorToken.Text != "=" || positions[written.OperatorToken] >= positions[use.FirstToken!] || use.Ancestors().Contains(written))
                    {
                        continue;
                    }

                    if (Carries(written.Right, visited))
                    {
                        return true;
                    }

                    // 使用する位置を囲むブロックの直下の代入は、必ず実行される。
                    if (written.Parent is ExpressionStatementSyntax { Parent: BlockStatementSyntax block } && use.Ancestors().Contains(block))
                    {
                        return false;
                    }
                }

                return initial();
            }

            bool IsDifferentiableField(VariableDeclarationSyntax field)
                => DifferentiableType().IsMatch(field.Type.Name) || types.Find(field.Type.Name) is { Keyword.Text: "struct" };

            // 式の値が、微分する仮引数の微分を運ぶか。
            bool Carries(ExpressionSyntax expression, HashSet<string> visited)
            {
                switch (expression)
                {
                    case ParenthesizedExpressionSyntax inner:
                        return Carries(inner.Expression, visited);

                    case PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.MinusToken or ShaderSyntaxKind.PlusToken } unary:
                        return Carries(unary.Operand, visited);

                    case BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken or ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.SlashToken } binary:
                        return Carries(binary.Left, visited) || Carries(binary.Right, visited);

                    case ConditionalExpressionSyntax conditional:
                        return Carries(conditional.WhenTrue, visited) || Carries(conditional.WhenFalse, visited);

                    case MemberAccessExpressionSyntax { Target: var target } when binder.GetEvaluatorFor(target).Evaluate(target) is { } type && DifferentiableType().IsMatch(type):
                        return Carries(target, visited);

                    case MemberAccessExpressionSyntax { Target: var target } field when binder.GetEvaluatorFor(target).Evaluate(target) is { } type && IsDifferentiable(type)
                                                                                       && types.Find(type)!.Fields.FirstOrDefault(f => f.Variables.Any(v => v.Name == field.Name)) is { } declared:
                        return IsDifferentiable(declared.Type.Name) && !declared.ModifierTokens.Concat(declared.Type.ModifierTokens).Any(t => t.Text is "no_diff" or "static") && Carries(target, visited);

                    case InvocationExpressionSyntax call when !IsNoDiff(call, tokens, positions):
                        if ((compilation.ResolveCall(call, program).Declaration ?? (HlslMemberCall.Find(compilation, program, call) is { Declarations: [var method] } ? method : null)) is { } differentiated
                            && DifferentiableType().IsMatch(differentiated.ReturnType.Name)
                            && !differentiated.ReturnType.ModifierTokens.Concat(differentiated.ModifierTokens).Any(t => t.Text == "no_diff")
                            && !differentiated.Attributes.Any(a => a.Name == "TreatAsDifferentiable"))
                        {
                            FunctionDeclarationSyntax? backward = DerivativeOf(differentiated, backward: true, all);
                            FunctionDeclarationSyntax? forward = DerivativeOf(differentiated, backward: false, all);
                            int level = Math.Max(DifferentiabilityLevel(differentiated), backward is not null ? 2 : forward is not null ? 1 : 0);

                            return level >= DifferentiabilityLevel(caller)
                                   && (!DependsOnlyOnArguments(differentiated, backward, forward)
                                       || call.ArgumentExpressions.Zip(differentiated.ParameterList).Any(p => !p.Second.ModifierTokens.Concat(p.Second.Type.ModifierTokens).Any(t => t.Text == "no_diff") && Carries(p.First, visited)));
                        }

                        return (compilation.ResolveCall(call, program).Declaration is { } callee
                                   ? DifferentiableType().IsMatch(callee.ReturnType.Name) && DifferentiabilityLevel(callee) == 3
                                   : call.Target is IdentifierExpressionSyntax { Name: var name } && DifferentiableBuiltins.Contains(name))
                               && call.ArgumentExpressions.Any(a => Carries(a, visited));

                    case IdentifierExpressionSyntax identifier:
                        if (binder.ResolveName(identifier) is not { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: var declarator }] })
                        {
                            return false;
                        }

                        return declarator switch
                        {
                            // out の仮引数の値は、定数を代入したあとも微分を運ぶ。
                            ParameterSyntax parameter => IsDifferentiable(parameter.Type.Name) && !parameter.IsArray
                                                         && parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).ToArray() is var modifiers && !modifiers.Any(t => t.Text == "no_diff")
                                                         && (modifiers.Any(t => t.Text is "out" or "inout") || CarriesAt(identifier, parameter.Name, () => true, visited)),
                            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable => IsDifferentiable(declaration.Type.Name)
                                                         && !declaration.ModifierTokens.Concat(declaration.Type.ModifierTokens).Any(t => t.Text == "no_diff")
                                                         && visited.Add(variable.Name) && locals.Count(l => l.Name == variable.Name) == 1
                                                         && CarriesAt(identifier, variable.Name, () => variable.Initializer is { } initializer && Carries(initializer, visited), visited),
                            _ => false,
                        };

                    default:
                        return false;
                }
            }

            void Report(ShaderSyntaxToken? token, string message)
            {
                if (token is not null && compilation.IsReportable(token) && token.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.CustomDerivative, location, message));
                }
            }
        }
    }
}
