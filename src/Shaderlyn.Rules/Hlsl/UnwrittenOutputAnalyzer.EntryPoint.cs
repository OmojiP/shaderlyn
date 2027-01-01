using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules;

internal sealed partial class UnwrittenOutputAnalyzer
{
    private const int MaxDepth = 8;

    /// <summary>システム値を持つ出力の成分 1 つ。</summary>
    private readonly record struct SystemOutput(SemanticSyntax Semantic, string Path, HlslComponent Value, bool IsArray, SymbolCondition Condition);

    /// <summary>エントリポイントかパッチ定数関数の、システム値の出力を検査する。</summary>
    private static void CheckEntryPoint(ShaderSyntaxNode node, Scope scope)
    {
        if (node is not FunctionDeclarationSyntax { Body: { } body } function
            || scope.Compilation.EmitsSpirv()
            || StageOf(function, scope) is not { } stage
            || body.DescendantNodesAndSelf().Any(n => n is IncompleteStatementSyntax or IncompleteExpressionSyntax))
        {
            return;
        }

        foreach (ParameterSyntax parameter in function.ParameterList.Where(IsOutput))
        {
            CheckOutputs(parameter.NameToken, scope.Types.Declared(parameter.Type.Name, parameter.AllArrayRanks), parameter.Semantics, [parameter.Name]);
        }

        if (stage == HlslShaderStage.Geometry)
        {
            foreach (ParameterSyntax stream in function.ParameterList.Where(p => p.Type.Name.EndsWith("Stream", StringComparison.Ordinal)))
            {
                ExpressionSyntax[] appended = [.. body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                    .Where(c => c.Target is MemberAccessExpressionSyntax { Name: "Append", Target: IdentifierExpressionSyntax target } && target.Name == stream.Name)
                    .Select(c => c.ArgumentExpressions.FirstOrDefault()).OfType<ExpressionSyntax>()];

                if (stream.Type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } element] && LocalsOf(appended) is { } vertices)
                {
                    CheckOutputs(function.NameToken, new HlslValueType(element.Text, []), [], vertices);
                }
            }
        }
        else if (function.ReturnType.Name != "void"
            && LocalsOf([.. body.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Select(r => r.Expression).OfType<ExpressionSyntax>()]) is { } returned)
        {
            CheckOutputs(function.NameToken, new HlslValueType(function.ReturnType.Name, []), function.Semantics, returned);
        }

        else if (function.ReturnType.Name != "void"
            && body.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().ToArray() is [{ Expression: { } result }]
            && HlslComponent.Create(new HlslValueType(function.ReturnType.Name, []), scope) is { } created
            && new HlslUnwrittenCopy(scope) is var returnedCopies
            && returnedCopies.Find(result, function, created.Leaves.Length) is { } unwrittenResult)
        {
            ReportUnwritten(function.NameToken, new HlslValueType(function.ReturnType.Name, []), function.Semantics, created, [.. created.Leaves.Where((_, i) => !unwrittenResult[i])],
                !returnedCopies.KeepsScalar(new HlslValueType(function.ReturnType.Name, [])));
        }

        // 初期値のない局所変数だけを出力している場合に、変数の名前を返す。
        string[]? LocalsOf(ExpressionSyntax[] values)
        {
            HashSet<string> names = [];

            foreach (ExpressionSyntax value in values)
            {
                ExpressionSyntax inner = value;

                while (inner is ParenthesizedExpressionSyntax parenthesized)
                {
                    inner = parenthesized.Expression;
                }

                if (inner is not IdentifierExpressionSyntax identifier
                    || body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Where(v => v.Name == identifier.Name).ToArray()
                        is not [{ Initializer: null, IsArray: false, Parent: VariableDeclarationSyntax declaration }]
                    || declaration.HasModifier("static"))
                {
                    return null;
                }

                names.Add(identifier.Name);
            }

            return names.Count == 0 ? null : [.. names];
        }

        void CheckOutputs(ShaderSyntaxToken at, HlslValueType type, ImmutableArray<SemanticSyntax> semantics, string[] variables)
        {
            if (HlslComponent.Create(type, scope) is not { } value)
            {
                return;
            }

            if (!OutputsOf(type, semantics, value).Any())
            {
                return;
            }

            HashSet<HlslComponent> written = [];
            bool isConverted = false;

            foreach (HlslWrite write in HlslWrite.Enumerate(body, scope).Where(w => HlslWrite.RootOf(w.Target) is { } root && variables.Contains(root.Name)))
            {
                // ストリームへの出力は、値を書き換えない。
                if (write.Node is InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Append" } })
                {
                    continue;
                }

                if (!IndexRangeAnalyzer.IsDead(write.Node, scope.Constants, HlslConstantForm.Propagated))
                {
                    ImmutableArray<HlslComponent> target = value.Select(write.Target, scope).Leaves;

                    // 値を代入していない変数をコピーしても、代入したことにならない。
                    HlslUnwrittenCopy copies = new(scope);
                    bool[]? unwritten = write.Node is AssignmentExpressionSyntax { OperatorToken.Text: "=" } copy && copy.Left == write.Target ? copies.Find(copy.Right, function, target.Length) : null;
                    written.UnionWith(target.Where((_, i) => unwritten?[i] != true));
                    isConverted |= unwritten is not null && scope.Types.TypeOf(write.Target) is { } stored && !copies.KeepsScalar(stored);
                }
            }

            ReportUnwritten(at, type, semantics, value, written, isConverted);
        }

        IEnumerable<SystemOutput> OutputsOf(HlslValueType type, ImmutableArray<SemanticSyntax> semantics, HlslComponent value)
            => Enumerate(type, semantics, value, string.Empty, SymbolCondition.Always, scope, 0).Where(o => RejectingOf(stage, o.Semantic.Name) != HlslCompilerSet.None);

        void ReportUnwritten(ShaderSyntaxToken at, HlslValueType type, ImmutableArray<SemanticSyntax> semantics, HlslComponent value, HashSet<HlslComponent> written, bool isConverted)
        {
            foreach (SystemOutput output in OutputsOf(type, semantics, value))
            {
                if (output.Value.FindUnwritten(written) is not { } missing)
                {
                    continue;
                }

                HlslCompilerSet rejecting = RejectingOf(stage, output.Semantic.Name);

                // DXC は、配列の一部の要素だけに代入している場合と、型を変換した不定の値を誤りにしない。
                if (isConverted || (output.IsArray && missing.Length > 0))
                {
                    rejecting &= ~HlslCompilerSet.Dxc;
                }

                string path = $"{output.Path}{(missing.Length == 0 ? string.Empty : missing[0] == '[' ? missing : "." + missing)}".TrimStart('.');
                string subject = path.Length == 0 ? output.Semantic.Name : $"'{path}' ({output.Semantic.Name})";
                scope.Report(function, at, rejecting, $"エントリポイント '{function.Name}' の出力 {subject} に、値を一度も代入していません", output.Condition);
            }
        }
    }

    /// <summary>関数がエントリポイントかパッチ定数関数の場合に、ステージを返す。</summary>
    private static HlslShaderStage? StageOf(FunctionDeclarationSyntax function, Scope scope)
    {
        if (!scope.Program.EntryPoints.Any(e => e.Name == function.Name)
            && function.Attributes.All(a => a.Name != "shader")
            && scope.Program.EntryPoints.All(e => e.Stage != HlslShaderStage.Hull))
        {
            return null;
        }

        ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(scope.Program.Tree.Root.Declarations).Where(f => f.IsDefinition)];

        foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(scope.Program, functions))
        {
            if (ReferenceEquals(entry, function))
            {
                return stage is HlslShaderStage.Hull ? null : stage;
            }

            if (stage == HlslShaderStage.Hull
                && entry.Attributes.Any(a => a.Is("patchconstantfunc") && a.ArgumentTokens is [{ } name] && name.Text.Trim('"') == function.Name))
            {
                return stage;
            }
        }

        return null;
    }

    /// <summary>値を代入していない場合に、誤りにするコンパイラ。</summary>
    private static HlslCompilerSet RejectingOf(HlslShaderStage stage, string semantic)
    {
        string name = semantic.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').ToUpperInvariant();

        return (stage, name) switch
        {
            (HlslShaderStage.Vertex or HlslShaderStage.Domain, "SV_POSITION" or "SV_CLIPDISTANCE" or "SV_CULLDISTANCE" or "SV_RENDERTARGETARRAYINDEX" or "SV_VIEWPORTARRAYINDEX") => HlslCompilerSet.Both,
            (HlslShaderStage.Geometry, "SV_POSITION" or "SV_RENDERTARGETARRAYINDEX" or "SV_VIEWPORTARRAYINDEX" or "SV_PRIMITIVEID" or "SV_ISFRONTFACE") => HlslCompilerSet.Dxc,
            (HlslShaderStage.Pixel, "SV_DEPTH" or "SV_COVERAGE") => HlslCompilerSet.Both,
            (HlslShaderStage.Pixel, "SV_DEPTHGREATEREQUAL" or "SV_DEPTHLESSEQUAL" or "SV_STENCILREF") => HlslCompilerSet.Dxc,
            (HlslShaderStage.Hull, "SV_TESSFACTOR" or "SV_INSIDETESSFACTOR") => HlslCompilerSet.Fxc,
            _ => HlslCompilerSet.None,
        };
    }

    private static IEnumerable<SystemOutput> Enumerate(HlslValueType type, ImmutableArray<SemanticSyntax> semantics, HlslComponent value, string path, SymbolCondition condition, Scope scope, int depth)
    {
        if (semantics.FirstOrDefault(s => !s.HasArguments && s.Name.StartsWith("SV_", StringComparison.OrdinalIgnoreCase)) is { } semantic)
        {
            yield return new SystemOutput(semantic, path, value, type.IsArray, condition);
            yield break;
        }

        if (depth > MaxDepth || type.IsArray || scope.Program.Structs.Where(s => s.Name == type.Name).ToArray() is not [{ } structure])
        {
            yield break;
        }

        if (structure.BaseTypeName is { } inherited)
        {
            foreach (SystemOutput output in Enumerate(new HlslValueType(inherited, []), [], value, path, condition, scope, depth + 1))
            {
                yield return output;
            }
        }

        foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static")))
        {
            foreach (VariableDeclaratorSyntax variable in field.Variables)
            {
                if (value.Field(variable.Name) is not { } component)
                {
                    continue;
                }

                foreach (SystemOutput output in Enumerate(scope.Types.Declared(field.Type.Name, variable.AllArrayRanks), variable.Semantics, component, $"{path}.{variable.Name}",
                    condition.And(scope.Compilation.GetConditionMap().GetCondition(field)), scope, depth + 1))
                {
                    yield return output;
                }
            }
        }
    }
}
