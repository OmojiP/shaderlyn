using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary><c>GetAttributeAtVertex</c> の実引数が補間しない入力でないものと、<c>EvaluateAttribute*</c> の実引数が補間する入力でないものを報告する (HLSL は HL0355、Slang は SG0364)。</summary>
/// <remarks>
/// DXC 1.8 (ps_6_1) と slangc 2026.19 (-target spirv) の実測に基づく。
/// DXC は補間ありの入力を型によらず拒否し、slangc はスカラーだけを拒否する。
/// 局所変数経由の入力は DXC が受理し、slangc は拒否する。
/// どちらもグローバル変数は拒否し、ベクトル成分は slangc だけが報告する。
/// 検査はピクセルシェーダーのエントリポイントに直接書いた呼び出しに限る。
/// Slang の <c>pervertex</c> は <c>nointerpolation</c> と同様に扱う。
/// </remarks>
internal sealed class AttributeAtVertexAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>スカラーの型。</summary>
    private static readonly ImmutableHashSet<string> Scalars =
        ["float", "half", "double", "int", "uint", "bool", "int16_t", "uint16_t", "int64_t", "uint64_t", "float16_t", "float64_t", "min16float", "min16int", "min16uint"];

    /// <summary>位置を指定して入力を補間する組み込み関数。</summary>
    internal static readonly ImmutableHashSet<string> Evaluations = ["EvaluateAttributeCentroid", "EvaluateAttributeAtSample", "EvaluateAttributeSnapped"];

    /// <summary>入力の値を計算し直す組み込み関数。結果は入力ではなくなる。</summary>
    private static readonly ImmutableHashSet<string> Computations = ["normalize", "saturate", "abs"];

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.AttributeAtVertexInput, Slang.SlangRuleDescriptors.AttributeAtVertexInput];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program.Tree.Root.Declarations).Where(f => f.IsDefinition)];

            if (functions.Any(f => f.Name == "GetAttributeAtVertex"))
            {
                continue;
            }

            ExpressionTypeBinder? binder = null;
            HlslConstantEvaluator? constants = null;

            foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
            {
                if (stage == HlslShaderStage.Pixel && entry.Body is { } body && !compilation.IsSlang)
                {
                    foreach (InvocationExpressionSyntax call in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                    {
                        if (call.TargetName is not { } name
                            || !Evaluations.Contains(name)
                            || functions.Any(f => f.Name == name)
                            || call.ArgumentExpressions.FirstOrDefault() is not { } value
                            || !compilation.IsReportable(value)
                            || value.GetLocation() is not { } location
                            || IsUnused(call)
                            || StageRestrictedFeatureAnalyzer.MayBeRemoved(call, body, constants ??= new HlslConstantEvaluator(compilation, program, new HlslAggregateTypes(compilation, program)))
                            || EvaluationProblem(compilation, binder ??= compilation.GetExpressionTypeBinder(program), constants, program, entry, value, [], 0) is not { } problem
                            || !reported.Add(location))
                        {
                            continue;
                        }

                        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.AttributeAtVertexInput, location,
                            $"{name} には、補間するエントリポイントの入力を直接渡してください ({problem})。"));
                    }
                }

                if (stage != HlslShaderStage.Pixel
                    || entry.Body is null
                    || (!compilation.IsSlang && !SystemValueSemanticAnalyzer.CompilersOf(compilation, entry, program).Contains(SystemValueCompiler.Dxc)))
                {
                    continue;
                }

                foreach (InvocationExpressionSyntax call in entry.Body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (call.TargetName != "GetAttributeAtVertex"
                        || call.ArgumentExpressions.FirstOrDefault() is not { } value
                        || !compilation.IsReportable(value)
                        || value.GetLocation() is not { } location
                        || Problem(binder ??= compilation.GetExpressionTypeBinder(program), program, entry, value, compilation.IsSlang) is not { } problem
                        || !reported.Add(location))
                    {
                        continue;
                    }

                    context.ReportDiagnostic(compilation.IsSlang
                        ? Diagnostic.Create(Slang.SlangRuleDescriptors.AttributeAtVertexInput, location,
                            $"GetAttributeAtVertex には、nointerpolation か pervertex を付けたエントリポイントの入力を直接渡してください ({problem})。")
                        : Diagnostic.Create(HlslRuleDescriptors.AttributeAtVertexInput, location,
                            $"GetAttributeAtVertex には、nointerpolation を付けたエントリポイントの入力を直接渡してください ({problem}。DXC がコンパイルの誤りにします)。"));
                }
            }
        }
    }

    /// <summary>呼び出しの結果を使用していないか。DXC は、結果を使用しない呼び出しを検査の前に取り除く。</summary>
    internal static bool IsUnused(InvocationExpressionSyntax call)
    {
        SyntaxNode node = call;

        while (node.Parent is ExpressionSyntax and not AssignmentExpressionSyntax)
        {
            node = node.Parent;
        }

        string? target = node.Parent switch
        {
            VariableDeclaratorSyntax declarator => declarator.Name,
            AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax identifier } => identifier.Name,
            ExpressionStatementSyntax => string.Empty,
            _ => null,
        };

        return target is not null
               && (target.Length == 0
                   || call.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is not { Body: { } body }
                   || !body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == target && i.Parent is not AssignmentExpressionSyntax { OperatorToken.Text: "=" }));
    }

    /// <summary>入力を補間する関数に渡した値の問題。DXC と FXC の両方が誤りにすることを確認したものだけを返す。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="constants">変数を書き換えるかを判定する仕組み。</param>
    /// <param name="program">対象の木。</param>
    /// <param name="entry">エントリポイント。</param>
    /// <param name="value">渡した式。</param>
    /// <param name="members">式の値から参照するメンバー。</param>
    /// <param name="depth">局所変数の初期値をたどった回数。</param>
    private static string? EvaluationProblem(
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        HlslConstantEvaluator constants,
        AnalyzedProgram program,
        FunctionDeclarationSyntax entry,
        ExpressionSyntax value,
        ImmutableArray<string> members,
        int depth)
    {
        string? Next(ExpressionSyntax inner, ImmutableArray<string> path) => EvaluationProblem(compilation, binder, constants, program, entry, inner, path, depth + 1);

        if (depth > 16)
        {
            return null;
        }

        switch (value)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Next(parenthesized.Expression, members);

            case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member:
                return Next(member.Target, members.Insert(0, member.Name));

            case LiteralExpressionSyntax:
                return "定数を渡しています";

            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" }:
                return "計算した値を渡しています";

            // 1 倍や 0 の加減算は、DXC が取り除く場合がある。
            case BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" } binary when !IsNeutral(binary.Left) && !IsNeutral(binary.Right):
                return "計算した値を渡しています";

            case InvocationExpressionSyntax { TargetName: { } name } call when members.IsEmpty:
                if (Computations.Contains(name) && compilation.GetFunctionDeclarations(name).IsEmpty)
                {
                    return "計算した値を渡しています";
                }

                return compilation.TypeSystem.TryDescribeNumeric(name, out _)
                    ? call.ArgumentExpressions.Select(a => Next(a, [])).FirstOrDefault(p => p is not null)
                    : null;

            case IdentifierExpressionSyntax identifier when binder.ResolveName(identifier).Candidates is [var candidate]:
                switch (candidate.Declarator)
                {
                    case ParameterSyntax parameter when entry.ParameterList.Contains(parameter):
                        return InterpolationProblem(compilation, program, parameter, members);

                    case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax }, IsArray: false, Initializer: { } initializer } variable
                        when !constants.IsWritten(variable, entry.Body):
                        return Next(initializer, members);

                    case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax or ConstantBufferDeclarationSyntax } global } variable
                        when !global.HasModifier("static") && !global.HasModifier("groupshared")
                             && compilation.TypeSystem.TryDescribeNumeric(global.Type.Name, out _):
                        return $"定数バッファの変数 '{variable.Name}' を渡しています";

                    default:
                        return null;
                }

            default:
                return null;
        }

        bool IsNeutral(ExpressionSyntax operand) => constants.Evaluate(operand) is { Value: 0 or 1 or -1 };
    }

    /// <summary>補間しない入力の問題。</summary>
    private static string? InterpolationProblem(ShaderCompilation compilation, AnalyzedProgram program, ParameterSyntax parameter, ImmutableArray<string> members)
    {
        IEnumerable<ShaderSyntaxToken> modifiers = parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens);

        if (modifiers.Any(t => t.Text is "out" or "inout" or "uniform"))
        {
            return null;
        }

        bool notInterpolated = IsNotInterpolated(modifiers);
        string type = parameter.Type.Name;
        ImmutableArray<SemanticSyntax> semantics = parameter.Semantics;

        foreach (string member in members)
        {
            if (program.Structs.Where(s => s.Name == type).ToArray() is not [{ } structure])
            {
                break;
            }

            if (structure.Fields.Where(f => f.Variables.Any(v => v.Name == member)).ToArray() is not [{ } field])
            {
                return null;
            }

            notInterpolated |= IsNotInterpolated(field.ModifierTokens.Concat(field.Type.ModifierTokens));
            type = field.Type.Name;
            semantics = semantics.IsEmpty ? field.Variables.First(v => v.Name == member).Semantics : semantics;
        }

        if (!compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
        {
            return null;
        }

        return notInterpolated ? "nointerpolation を付けた入力を渡しています"
            : shape.BaseName is "int" or "uint" or "bool" ? $"補間できない {type} の入力を渡しています"
            : semantics.Any(s => s.Name.Equals("SV_Position", StringComparison.OrdinalIgnoreCase)) ? "SV_Position の入力を渡しています"
            : null;
    }

    /// <summary>渡した値の問題。問題がなければ (か判断できなければ) <see langword="null"/>。</summary>
    private static string? Problem(ExpressionTypeBinder binder, AnalyzedProgram program, FunctionDeclarationSyntax entry, ExpressionSyntax value, bool slang)
    {
        // s.a.b のメンバーの並びを、根の名前から順に集める。
        List<string> members = [];
        ExpressionSyntax root = value;

        while (root is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access)
        {
            members.Insert(0, access.Name);
            root = access.Target;
        }

        if (root is not IdentifierExpressionSyntax identifier || binder.ResolveName(identifier).Candidates is not [var candidate])
        {
            return null;
        }

        switch (candidate.Declarator)
        {
            case ParameterSyntax parameter when entry.ParameterList.Contains(parameter):
                return InputProblem(program, parameter, members, slang);

            case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable:
                return declaration.Parent switch
                {
                    LocalDeclarationStatementSyntax when slang => $"局所変数 '{variable.Name}' を渡しています",
                    CompilationUnitSyntax or NamespaceDeclarationSyntax or ConstantBufferDeclarationSyntax => $"グローバル変数 '{variable.Name}' を渡しています",
                    _ => null,
                };

            default:
                return null;
        }
    }

    /// <summary>エントリポイントの仮引数 (とそのフィールド) の問題。</summary>
    private static string? InputProblem(AnalyzedProgram program, ParameterSyntax parameter, List<string> members, bool slang)
    {
        bool interpolationFree = IsNotInterpolated(parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens));
        string type = parameter.Type.Name;
        string name = parameter.Name;

        foreach (string member in members)
        {
            if (program.Structs.FirstOrDefault(s => s.Keyword.Text is "struct" && s.Name == type) is not { } structure)
            {
                // ベクトルの成分 (c.x)。slangc は誤りにする。
                return slang ? $"入力 '{name}' の成分 '{member}' を渡しています" : null;
            }

            if (structure.Fields.FirstOrDefault(f => f.Variables.Any(v => v.Name == member)) is not { } field)
            {
                return null;
            }

            interpolationFree |= IsNotInterpolated(field.ModifierTokens.Concat(field.Type.ModifierTokens));
            type = field.Type.Name;
            name = $"{name}.{member}";
        }

        if (interpolationFree || (slang && !Scalars.Contains(type)) || program.Structs.Any(s => s.Name == type))
        {
            return null;
        }

        return $"入力 '{name}' に nointerpolation がありません";
    }

    private static bool IsNotInterpolated(IEnumerable<ShaderSyntaxToken> modifiers) => modifiers.Any(t => t.Text is "nointerpolation" or "pervertex");
}
