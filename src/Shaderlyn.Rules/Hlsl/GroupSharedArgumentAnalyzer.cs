using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary><c>groupshared</c> の仮引数に渡した、<c>groupshared</c> の変数でない値と、型の異なる値を報告する (CF0401)。</summary>
/// <remarks>規則は DXC 1.10 の実測に基づく。DXC は型を変換せず、配列と行列の要素も受け付けない。多重定義が存在する場合は報告しない。</remarks>
internal sealed class GroupSharedArgumentAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>行列を <c>groupshared</c> の配列へ読み書きする組み込み関数 (シェーダーモデル 6.10)。</summary>
    private static readonly FrozenSet<string> MatrixMemoryFunctions = new[]
    {
        "__builtin_LinAlg_MatrixLoadFromMemory", "__builtin_LinAlg_MatrixStoreToMemory", "__builtin_LinAlg_MatrixAccumulateToMemory",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.ArgumentNotConvertible];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Name: var builtIn }, ArgumentExpressions: var given }
                && MatrixMemoryFunctions.Contains(builtIn)
                && compilation.IsReportable(node)
                && given.Skip(1).FirstOrDefault() is { } memory
                && DescribeMemory(memory, compilation, program) is { } rejected
                && memory.GetLocation() is { } at)
            {
                reported.AddConditional(program, node, SymbolCondition.Always, HlslRuleDescriptors.ArgumentNotConvertible, at, rejected,
                    when => [builtIn, 2, rejected, "groupshared の配列", ConditionalReports.Describe(when) + "要素の型がスカラーかベクトルの、groupshared の配列を指定してください"]);
                continue;
            }

            if (node is not InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } call
                || program.Tree.Language is not HlslLanguageOptions language
                || !HlslCompilerSets.Of(language).HasFlag(HlslCompilerSet.Dxc)
                || !compilation.IsReportable(call)
                || compilation.GetFunctionDeclarations(name, program).Where(f => f.ParameterList.Count() == call.ArgumentExpressions.Count()).ToArray() is not [{ } function, ..] functions
                || functions.Any(f => !HasSameShape(f, function)))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            HlslAggregateTypes types = new(compilation, program);

            if (binder.TryGetTemplateFunctions(name, out _))
            {
                continue;
            }

            foreach (((ParameterSyntax parameter, ExpressionSyntax argument), int index) in function.ParameterList.Zip(call.ArgumentExpressions).Select((p, i) => (p, i)))
            {
                if (!IsGroupShared(parameter)
                    || types.TypeOf(argument) is not { } type
                    || Describe(argument, type, types.Declared(parameter.Type.Name, parameter.AllArrayRanks), binder, types) is not { } problem
                    || argument.GetLocation() is not { } location)
                {
                    continue;
                }

                string suffix = HlslCompilerSet.Dxc.Suffix(HlslCompilerSets.Of(language));

                reported.AddConditional(
                    program,
                    call,
                    conditions.GetCondition(function),
                    HlslRuleDescriptors.ArgumentNotConvertible,
                    location,
                    problem,
                    when => [name, index + 1, problem, $"groupshared {parameter.Type.Name}", ConditionalReports.Describe(when) + "同じ型の groupshared の変数を指定してください" + suffix]);
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }

        static bool HasSameShape(FunctionDeclarationSyntax left, FunctionDeclarationSyntax right)
            => left.ParameterList.Zip(right.ParameterList).All(p => p.First.Type.Name == p.Second.Type.Name && IsGroupShared(p.First) == IsGroupShared(p.Second));
    }

    private static bool IsGroupShared(ParameterSyntax parameter) => parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(m => m.Text == "groupshared");

    /// <summary>行列をメモリへ読み書きする組み込み関数に渡せない値の説明。渡せるか、特定できない場合は <see langword="null"/>。</summary>
    private static string? DescribeMemory(ExpressionSyntax argument, ShaderCompilation compilation, AnalyzedProgram program)
    {
        while (argument is ParenthesizedExpressionSyntax parenthesized)
        {
            argument = parenthesized.Expression;
        }

        HlslAggregateTypes types = new(compilation, program);

        if (argument is not IdentifierExpressionSyntax identifier)
        {
            return types.TypeOf(argument) is { IsArray: false } value ? value.ToString() : null;
        }

        if (compilation.GetExpressionTypeBinder(program).ResolveName(identifier) is not { Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable }] }
            || !declaration.Type.TemplateArguments.IsEmpty)
        {
            return null;
        }

        HlslValueType type = types.Declared(declaration.Type.Name, variable.AllArrayRanks);

        if (!declaration.HasModifier("groupshared") && declaration.Type.ModifierTokens.All(m => m.Text != "groupshared"))
        {
            return "groupshared でない値";
        }

        bool isScalarOrVector = compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) && shape.Kind != ShaderNumericKind.Matrix && shape.BaseName != "bool";

        return type.IsArray && isScalarOrVector ? null
            : isScalarOrVector || shape.BaseName is not null || types.IsAggregate(type) || program.Tree.Root.Declarations.OfType<EnumDeclarationSyntax>().Any(e => e.NameToken?.Text == type.Name) ? $"groupshared {type}"
            : null;
    }

    /// <summary>渡せない値の説明。渡せるか、特定できない場合は <see langword="null"/>。</summary>
    private static string? Describe(ExpressionSyntax argument, HlslValueType type, HlslValueType expected, ExpressionTypeBinder binder, HlslAggregateTypes types)
    {
        ExpressionSyntax root = argument;
        bool isElement = false;

        while (root is ParenthesizedExpressionSyntax or MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } or ElementAccessExpressionSyntax)
        {
            isElement |= root is ElementAccessExpressionSyntax;
            root = root switch
            {
                ParenthesizedExpressionSyntax parenthesized => parenthesized.Expression,
                MemberAccessExpressionSyntax member => member.Target,
                _ => ((ElementAccessExpressionSyntax)root).Target,
            };
        }

        if (root is not IdentifierExpressionSyntax identifier)
        {
            return "groupshared でない値";
        }

        if (binder.ResolveName(identifier) is not { Candidates: [{ Declarator: { } declarator }] })
        {
            return null;
        }

        bool isShared = declarator switch
        {
            ParameterSyntax parameter => IsGroupShared(parameter),
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => declaration.HasModifier("groupshared") || declaration.Type.ModifierTokens.Any(m => m.Text == "groupshared"),
            _ => true,
        };

        if (!isShared)
        {
            return "groupshared でない値";
        }

        if (isElement)
        {
            return "groupshared の配列か行列の要素";
        }

        return types.Describe(type) is { } actual && types.Describe(expected) is { } required && !type.IsArray && !expected.IsArray
            && (actual.Kind != required.Kind || actual.Rows != required.Rows || actual.Columns != required.Columns || BaseOf(actual) != BaseOf(required))
            ? $"groupshared {type}"
            : null;

        static string BaseOf(ShaderNumericShape shape) => shape.BaseName switch { "dword" or "uint32_t" => "uint", "int32_t" => "int", "float32_t" => "float", { } other => other };
    }
}
