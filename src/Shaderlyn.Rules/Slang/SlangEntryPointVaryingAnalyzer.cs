using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang のエントリポイントの入力と出力 (仮引数と戻り値) に、受け渡せない型を使用していないかを検査する (SG0407)。</summary>
/// <remarks>
/// slangc 2026.19 の E38050 のうち、宣言から判断できるものを対象とする。
/// 違反した型が構造体メンバーでも、受け渡す仮引数や関数に報告する。
/// <c>uniform</c> 引数は除き、ステージは <see cref="SystemValueSemanticAnalyzer.EntryFunctions"/> で特定する。
/// </remarks>
internal sealed class SlangEntryPointVaryingAnalyzer : SemanticRuleAnalyzer
{
    private static readonly ImmutableHashSet<string> NeverVarying = ["DifferentialPair", "DifferentialPtrPair", "Atomic"];

    private static readonly ImmutableHashSet<string> Cooperative = ["CoopVec", "CoopMat"];

    private static readonly ImmutableHashSet<string> MeshOutputs = ["OutputVertices", "OutputIndices", "OutputPrimitives"];

    private static readonly ImmutableHashSet<string> Streams = ["PointStream", "LineStream", "TriangleStream"];

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.InvalidDeclarationType, SlangRuleDescriptors.GeometryDeclarationMissing];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program.Tree.Root.Declarations).Where(f => f.IsDefinition)];

            foreach ((FunctionDeclarationSyntax function, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
            {
                if (stage is HlslShaderStage.Vertex or HlslShaderStage.Pixel)
                {
                    CheckInterfaces(context, compilation, program, function, reported);
                }

                foreach (ParameterSyntax parameter in function.ParameterList)
                {
                    if (parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(t => t.Text == "uniform"))
                    {
                        continue;
                    }

                    if (Problem(program, parameter.Type, stage, 0) is { } problem)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InvalidDeclarationType, parameter.NameToken.GetLocation(),
                            $"仮引数 '{parameter.Name}' の{problem}"));
                    }
                }

                if (Problem(program, function.ReturnType, stage, 0) is { } returned)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InvalidDeclarationType, function.NameToken.GetLocation(),
                        $"エントリポイント '{function.Name}' の戻り値の{returned}"));
                }
                else if (ReturnProblem(program, function.ReturnType) is { } value)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InvalidDeclarationType, function.NameToken.GetLocation(),
                        $"エントリポイント '{function.Name}' の戻り値に、{value}は使用できません。"));
                }

                if (stage == HlslShaderStage.Geometry && function.Attributes.Any(a => a.Name == "shader"))
                {
                    CheckGeometry(context, compilation, program, function);
                }
            }
        }
    }

    /// <summary>入力と出力に使用したインターフェイスを、仮引数かフィールドの位置に報告する (E39028)。</summary>
    private static void CheckInterfaces(SyntaxTreeAnalysisContext context, ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax function, HashSet<Location> reported)
    {
        HashSet<string> interfaces = [.. program.Tree.Root.Declarations.OfType<StructDeclarationSyntax>().Where(s => s.Keyword.Text == "interface" && s.NameToken is not null).Select(s => s.NameToken!.Text)];

        foreach (ParameterSyntax parameter in function.ParameterList.Where(p => !p.ModifierTokens.Concat(p.Type.ModifierTokens).Any(t => t.Text == "uniform")))
        {
            Check(parameter.Type, parameter.NameToken, 0);
        }

        Check(function.ReturnType, function.NameToken, 0);

        void Check(TypeSyntax type, ShaderSyntaxToken at, int depth)
        {
            if (interfaces.Contains(type.Name))
            {
                if (compilation.IsReportable(at) && at.GetLocation() is { } location && reported.Add(location))
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InvalidDeclarationType, location,
                        $"'{at.Text}' の型 {type.Name} はインターフェイスなので、エントリポイント '{function.Name}' の入力と出力には使用できません。"));
                }
            }
            else if (depth <= 8 && program.Structs.FirstOrDefault(s => s.Keyword.Text == "struct" && s.Name == type.Name) is { } structure)
            {
                foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static") && f.Variables.Any()))
                {
                    Check(field.Type, field.Variables.First().NameToken, depth + 1);
                }
            }
        }
    }

    /// <summary>戻り値に使用できない配列か、資源を含む型の説明。</summary>
    private static string? ReturnProblem(AnalyzedProgram program, TypeSyntax type)
        => type.Name == "Array" || !type.ArrayRanks.IsDefaultOrEmpty ? "配列"
            : ResourceElementTypeAnalyzer.IsResource(type.Name) ? $"資源の型 {type.Name} "
            : program.Structs.FirstOrDefault(s => s.Keyword.Text == "struct" && s.Name == type.Name) is { } structure
              && structure.Fields.Any(f => !f.HasModifier("static") && ResourceElementTypeAnalyzer.IsResource(f.Type.Name)) ? $"資源を含む構造体 {type.Name} "
            : null;

    /// <summary>ジオメトリシェーダーの出力のストリームと <c>[maxvertexcount]</c> があるかを確認する (E38045・E38046)。</summary>
    private static void CheckGeometry(SyntaxTreeAnalysisContext context, ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax function)
    {
        if (!compilation.IsReportable(function.NameToken) || function.NameToken.GetLocation() is not { } location)
        {
            return;
        }

        if (!function.Attributes.Any(a => a.Name.Equals("maxvertexcount", StringComparison.OrdinalIgnoreCase)))
        {
            context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.GeometryDeclarationMissing, location,
                $"ジオメトリシェーダー '{function.Name}' に [maxvertexcount(N)] が必要です。"));
        }

        // 型の別名は、ストリームを指す場合がある。
        if (function.ParameterList.All(p => compilation.TypeSystem.TryDescribeNumeric(p.Type.Name, out _) || program.Structs.Any(s => s.Name == p.Type.Name)))
        {
            context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.GeometryDeclarationMissing, location,
                $"ジオメトリシェーダー '{function.Name}' に、出力のストリーム (PointStream・LineStream・TriangleStream) の仮引数が必要です。"));
        }
    }

    /// <summary>入力と出力に受け渡せない型なら、その説明を返す。</summary>
    /// <param name="program">コードブロック。</param>
    /// <param name="type">型。</param>
    /// <param name="stage">ステージ。</param>
    /// <param name="depth">構造体の入れ子の深さ。</param>
    /// <returns>「型 X は…」で始まる説明。受け渡せれば <see langword="null"/>。</returns>
    private static string? Problem(AnalyzedProgram program, TypeSyntax type, HlslShaderStage stage, int depth)
    {
        string name = type.NameToken.Text;

        if (NeverVarying.Contains(name))
        {
            return $"型 {name} は、エントリポイントの入力と出力には使用できません。";
        }

        if (Cooperative.Contains(name) && stage is HlslShaderStage.Vertex or HlslShaderStage.Pixel)
        {
            return $"型 {name} は、頂点シェーダーとピクセルシェーダーの入力と出力には使用できません。";
        }

        if (MeshOutputs.Contains(name) && stage != HlslShaderStage.Mesh)
        {
            return $"型 {name} は、メッシュシェーダーの出力にだけ使用できます。";
        }

        if (Streams.Contains(name) && stage != HlslShaderStage.Geometry)
        {
            return $"型 {name} は、ジオメトリシェーダーの出力にだけ使用できます。";
        }

        if (name == "OutputIndices"
            && type.TemplateArguments.FirstOrDefault() is { Kind: ShaderSyntaxKind.IdentifierToken } element
            && type.TemplateArguments.Length > 1 && type.TemplateArguments[1].Text == ","
            && element.Text is not ("uint" or "uint2" or "uint3"))
        {
            return $"型 OutputIndices の要素は uint・uint2・uint3 にしてください ({element.Text} は使用できません)。";
        }

        if (name == "matrix"
            && type.TemplateArguments is [_, { Text: "," }, { Kind: ShaderSyntaxKind.NumericLiteralToken } rows, { Text: "," }, { Kind: ShaderSyntaxKind.NumericLiteralToken } columns]
            && (OutOfRange(rows.Text) || OutOfRange(columns.Text)))
        {
            return $"行列の行と列は 1 から 4 にしてください (matrix<…, {rows.Text}, {columns.Text}> は入力と出力に使用できません)。";
        }

        if (depth > 8 || program.Structs.FirstOrDefault(s => s.Keyword.Text == "struct" && s.Name == name) is not { } declaration)
        {
            return null;
        }

        foreach (VariableDeclarationSyntax field in declaration.Fields)
        {
            if (field.HasModifier("static") || Problem(program, field.Type, stage, depth + 1) is not { } inner)
            {
                continue;
            }

            string fieldName = field.Variables.FirstOrDefault()?.Name ?? "?";
            return $"構造体 {name} のフィールド '{fieldName}' の{inner}";
        }

        return null;
    }

    private static bool OutOfRange(string text) => !int.TryParse(text, out int value) || value is < 1 or > 4;
}
