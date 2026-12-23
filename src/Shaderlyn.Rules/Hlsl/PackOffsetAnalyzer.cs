using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>誤った packoffset の指定を報告する (HL0360)。</summary>
/// <remarks>
/// 決まりは DXC 1.10 と FXC 10.1 の実測に基づく。木をコンパイルするコンパイラのどれかが誤りにするものを報告し、片方だけが誤りにするものはそのコンパイラを添える。
/// 重なりは、配列でないスカラーとベクトルの変数どうしだけを比較する。
/// </remarks>
internal sealed partial class PackOffsetAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.InvalidPackOffset];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        void Report(Location? location, string message)
        {
            if (location is not null && reported.Add(location))
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.InvalidPackOffset, location, message));
            }
        }

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (program.Tree.Language is not HlslLanguageOptions language || !compilation.IsReportable(node))
            {
                continue;
            }

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);

            switch (node)
            {
                case VariableDeclarationSyntax variable when variable.Parent is not ConstantBufferDeclarationSyntax:
                    foreach (SemanticSyntax annotation in variable.Variables.SelectMany(v => v.Semantics).Where(IsPackOffset))
                    {
                        Report(annotation.GetLocation(), "packoffset は、cbuffer と tbuffer の中の変数にだけ指定できます。");
                    }

                    break;
                case ConstantBufferDeclarationSyntax buffer:
                    CheckBuffer(compilation, program, buffer, compilers, Report);
                    break;
            }
        }
    }

    /// <summary>packoffset の注釈か。</summary>
    private static bool IsPackOffset(SemanticSyntax annotation)
        => annotation.HasArguments && annotation.Name == "packoffset";

    /// <summary>cbuffer・tbuffer の変数の packoffset を検査する。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">木。</param>
    /// <param name="buffer">cbuffer・tbuffer。</param>
    /// <param name="compilers">木をコンパイルするコンパイラ。</param>
    /// <param name="report">報告する関数。</param>
    private static void CheckBuffer(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        ConstantBufferDeclarationSyntax buffer,
        HlslCompilerSet compilers,
        Action<Location?, string> report)
    {
        List<(VariableDeclaratorSyntax Variable, bool Packed)> members = [];
        List<(string Name, int Start, int End)> ranges = [];

        foreach (VariableDeclarationSyntax field in buffer.Fields.Where(f => !f.HasModifier("static")))
        {
            foreach (VariableDeclaratorSyntax variable in field.Variables)
            {
                SemanticSyntax? last = null;

                foreach (SemanticSyntax annotation in variable.Semantics.Where(IsPackOffset))
                {
                    last = annotation;

                    if (Problem(compilation, program, field, variable, annotation) is { } message)
                    {
                        report(annotation.GetLocation(), message);
                        last = null;
                    }
                }

                members.Add((variable, variable.Semantics.Any(IsPackOffset)));

                // DXC は最後の packoffset を使用する。
                if ((compilers & HlslCompilerSet.Dxc) != 0 && last is not null && RangeOf(compilation, field, variable, last) is { } range)
                {
                    if (ranges.FirstOrDefault(r => r.Start < range.End && range.Start < r.End) is { Name: { } other })
                    {
                        report(last.GetLocation(), $"'{variable.Name}' の packoffset が '{other}' と重なっています。{HlslCompilerSet.Dxc.Suffix(compilers)}");
                    }

                    ranges.Add((variable.Name, range.Start, range.End));
                }
            }
        }

        // FXC は packoffset を指定していない変数のそれぞれで報告する (DXC は cbuffer に警告を出す)。
        if ((compilers & HlslCompilerSet.Fxc) != 0 && members.Any(m => m.Packed) && members.Any(m => !m.Packed))
        {
            foreach ((VariableDeclaratorSyntax mixed, _) in members.Where(m => !m.Packed))
            {
                report(mixed.NameToken.GetLocation(),
                    $"この cbuffer には、packoffset を指定した変数と指定していない変数が混ざっています。{HlslCompilerSet.Fxc.Suffix(compilers)}");
            }
        }
    }

    /// <summary>1 つの packoffset の誤りを求める。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">木。</param>
    /// <param name="field">変数の宣言。</param>
    /// <param name="variable">変数。</param>
    /// <param name="annotation">packoffset の注釈。</param>
    /// <returns>文。誤りが存在しない場合は <see langword="null"/>。</returns>
    private static string? Problem(ShaderCompilation compilation, AnalyzedProgram program, VariableDeclarationSyntax field, VariableDeclaratorSyntax variable, SemanticSyntax annotation)
    {
        Match match = OffsetPattern().Match(string.Concat(annotation.ArgumentTokens.Select(t => t.Text)));

        if (!match.Success)
        {
            return "packoffset の引数の書き方が誤っています。packoffset(c0) や packoffset(c1.y) のように指定してください。";
        }

        string register = match.Groups["register"].Value;

        if (register[0] is not ('c' or 'C'))
        {
            return $"'{register}' は packoffset に使用できません。packoffset には c のレジスタを指定してください (c0 など)。";
        }

        if (!match.Groups["component"].Success)
        {
            return null;
        }

        string component = match.Groups["component"].Value;
        int offset = component.Length == 1 ? "xyzw".IndexOf(component[0]) is >= 0 and var xyzw ? xyzw : "rgba".IndexOf(component[0]) : -1;

        if (offset < 0)
        {
            return $"'{component}' は packoffset の成分として使用できません。成分は x・y・z・w (r・g・b・a) のどれか 1 つで指定してください。";
        }

        if (offset == 0)
        {
            return null;
        }

        string typeName = field.Type.Name;
        bool numeric = compilation.TypeSystem.TryDescribeNumeric(typeName, out ShaderNumericShape shape);

        if (variable.IsArray || (numeric && shape.Kind == ShaderNumericKind.Matrix) || (!numeric && IsStruct(program, typeName)))
        {
            return $"配列・行列・構造体は、レジスタの先頭 (.x) からしか置けません。'{register}.{component}' は使用できません。";
        }

        return numeric && offset + shape.Columns > 4
            ? $"'{typeName}' を '{register}.{component}' から置くと、レジスタの 4 成分の境界をまたぎます。"
            : null;
    }

    /// <summary>packoffset が占める成分の範囲 (c1.y → 5 から)。</summary>
    /// <returns>範囲。配列でないスカラーとベクトルでないか、読み取れない場合は <see langword="null"/>。</returns>
    private static (int Start, int End)? RangeOf(ShaderCompilation compilation, VariableDeclarationSyntax field, VariableDeclaratorSyntax variable, SemanticSyntax annotation)
    {
        Match match = OffsetPattern().Match(string.Concat(annotation.ArgumentTokens.Select(t => t.Text)));

        if (!match.Success || variable.IsArray
            || !compilation.TypeSystem.TryDescribeNumeric(field.Type.Name, out ShaderNumericShape shape) || shape.Kind == ShaderNumericKind.Matrix
            || !int.TryParse(match.Groups["register"].ValueSpan[1..], out int index))
        {
            return null;
        }

        int offset = match.Groups["component"].Success ? Math.Max("xyzw".IndexOf(match.Groups["component"].Value[0]), "rgba".IndexOf(match.Groups["component"].Value[0])) : 0;
        int start = (index * 4) + offset;
        return (start, start + shape.Columns);
    }

    /// <summary>木の中で宣言された構造体の名前か。</summary>
    private static bool IsStruct(AnalyzedProgram program, string typeName)
        => program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(s => s.Name == typeName);

    /// <summary>packoffset の引数 (<c>c0</c>・<c>c1.y</c>)。</summary>
    [GeneratedRegex(@"^(?<register>[A-Za-z]\d+)(\.(?<component>[A-Za-z]+))?$")]
    private static partial Regex OffsetPattern();
}
