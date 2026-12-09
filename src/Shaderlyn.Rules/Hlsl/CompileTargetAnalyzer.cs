using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;

namespace Shaderlyn.Rules;

// コードが届くコンパイル先 (API と、コンパイラと HLSL のバージョン) のうち、その構文や型を使えないものがあれば報告する (HL0003)。
// 1 つのパスは、API ごとに別のコンパイラや HLSL のバージョンでコンパイルされることがある。
// Unity で #pragma use_dxc を書いたパスは、DX12 は DXC、DX11 は FXC でコンパイルされうる(HlslCompileTarget)。
// パーサーはどれかのコンパイラと HLSL のバージョンで使える構文を読むので、片方でしか使えない構文 (enum など) は、ここで API を添えて報告する。
// どのコンパイラと HLSL のバージョンでも使えない構文は、パーサーが HL0003 として報告済みである。
// 構成ごとに、そのノードに届くコンパイル先だけを見る。
// #ifdef UNITY_DEVICE_SUPPORTS_NATIVE_16BIT の中の float16_t は、キーワードが有効な構成 (DXC) でしかコンパイルされない。
// 使えないコンパイル先 (HlslCompileTarget.IsUsable が偽) は見ない。そこでのエラーは利用者に見えない。
internal sealed class CompileTargetAnalyzer : SemanticRuleAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [ShaderDescriptors.UnsupportedDeclaration];

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 位置ごとに、使えないコンパイル先を集めてから 1 度だけ報告する。同じコードが構成ごとに何度も渡る。
        Dictionary<(string File, int Start), (ShaderSyntaxToken Token, string Construct, SortedSet<string> Subjects)> found = [];

        // エントリ関数の uniform 引数は、そのコードブロックのエントリポイントで決まる。
        // 同じステージの単位でもエントリポイントは違うので、前のコードブロックの繰り返しも歩く。
        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes(includeRepeated: true))
        {
            if (Describe(node, program) is not { } construct || !compilation.IsReportable(node))
            {
                continue;
            }

            // 型 (int64_t など) はパーサーが見ないので、コンパイラと HLSL のバージョンが 1 つだけでも見る。
            // コンパイル先が分からなければ (汎用の HLSL)、コンパイラと HLSL のバージョンを 1 つのコンパイル先として見る。ただし見るのは interface の変数だけ
            // (型は、コンパイルの設定 (-enable-16bit-types など) が分からないと決められない)。
            IEnumerable<HlslCompileTarget> targets = !program.Tree.Hlsl().CompileTargets.IsDefaultOrEmpty
                ? CompileTargets.Reaching(compilation, node, program)
                : construct.CheckWithoutTargets
                    ? program.Tree.Hlsl().Dialects.Select(d => new HlslCompileTarget(string.Empty, d))
                    : [];

            foreach (HlslCompileTarget target in targets)
            {
                if (construct.IsAvailable(target.Dialect))
                {
                    continue;
                }

                (string File, int Start) position = (construct.Token.Source.FilePath, construct.Token.Span.Start);

                if (!found.TryGetValue(position, out var entry))
                {
                    entry = (construct.Token, construct.Name, new SortedSet<string>(StringComparer.Ordinal));
                    found[position] = entry;
                }

                entry.Subjects.Add(target.Subject);
            }
        }

        foreach ((ShaderSyntaxToken token, string name, SortedSet<string> subjects) in found.Values)
        {
            if (token.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ShaderDescriptors.UnsupportedDeclaration, location, name, string.Join("・", subjects)));
            }
        }
    }

    // コンパイラと HLSL のバージョンで使えるかが変わる構文と型を見分ける。
    // program はノードが属する木。
    // 見分けた構文。当てはまらなければ null。
    private static Construct? Describe(ShaderSyntaxNode node, AnalyzedProgram program) => node switch
    {
        EnumDeclarationSyntax enumeration => new Construct(enumeration.NameToken ?? enumeration.Keyword, "enum", static d => d.Features.Enums),
        TypeSyntax type => DescribeType(type),
        VariableDeclarationSyntax variable => DescribeInterfaceVariable(variable, program),
        InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var name } target } when LegacyTextureIntrinsics.Contains(name)
            => new Construct(target.Identifier, $"DX9 の組み込み関数 {name}", static d => d.AcceptsLegacySamplerSyntax) { CheckWithoutTargets = true },
        ParameterSyntax parameter => DescribeUniformParameter(parameter, program),
        _ => null,
    };

    // DX9 の書き方のテクスチャの組み込み関数。単体の DXC は知らない (Unsupported intrinsic)。
    private static readonly FrozenSet<string> LegacyTextureIntrinsics = new[]
    {
        "tex1D", "tex1Dbias", "tex1Dgrad", "tex1Dlod", "tex1Dproj",
        "tex2D", "tex2Dbias", "tex2Dgrad", "tex2Dlod", "tex2Dproj",
        "tex3D", "tex3Dbias", "tex3Dgrad", "tex3Dlod", "tex3Dproj",
        "texCUBE", "texCUBEbias", "texCUBEgrad", "texCUBElod", "texCUBEproj",
    }.ToFrozenSet(StringComparer.Ordinal);

    // エントリ関数の uniform 引数を見分ける。DXC はどの版でも拒む(Semantic must be defined for all parameters of an entry function)。
    // FXC は通す。手元の DXC 1.8 と Unity で確かめた。
    // parameter は仮引数。
    // program は仮引数が属する木。
    // 見分けた構文。当てはまらなければ null。
    private static Construct? DescribeUniformParameter(ParameterSyntax parameter, AnalyzedProgram program)
    {
        if (!parameter.ModifierTokens.Any(t => t.Text == "uniform")
            || parameter.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is not { } function
            || !program.EntryPoints.Any(e => e.Name == function.Name))
        {
            return null;
        }

        return new Construct(
            parameter.ModifierTokens.First(t => t.Text == "uniform"),
            $"エントリ関数 {function.Name} の uniform 引数 {parameter.Name}",
            static d => d.Compiler == HlslCompiler.Fxc)
        {
            CheckWithoutTargets = true,
        };
    }

    // グローバルな interface 型の変数を見分ける。
    // variable は変数の宣言。
    // program は宣言が属する木。
    // 見分けた構文。当てはまらなければ null。
    // interface の変数は、FXC のシェーダーモデル 5 の動的リンクのためのもので、実体はコンパイルの外から結び付ける。
    // DXC はどの版でも拒み (variable type 'ILight' is an abstract class)、FXC もシェーダーモデル 5.0 より前では拒む (abstract interfaces not supported on ps_4_0)。
    // 手元の FXC / DXC 1.8 と Unity で確かめた。
    // シェーダーモデルは #pragma target から読む (Unity。無ければ Unity の既定の 3.5)。単位にターゲットがあれば (units: の target) それを使う。
    // どちらも無ければ FXC では報告しない。
    private static Construct? DescribeInterfaceVariable(VariableDeclarationSyntax variable, AnalyzedProgram program)
    {
        if (variable.Parent is not (CompilationUnitSyntax or NamespaceDeclarationSyntax or ConstantBufferDeclarationSyntax)
            || variable.HasModifier("static")
            || !InterfaceNames(program).Contains(variable.Type.NameToken.Text))
        {
            return null;
        }

        int? shaderModel = program.Unit.Target is { } target
            ? (target.Major * 10) + target.Minor
            : !program.Tree.Hlsl().CompileTargets.IsDefaultOrEmpty
                ? ReadPragmaTarget(program) ?? 35
                : null;

        return new Construct(
            variable.Type.NameToken,
            $"interface 型 {variable.Type.NameToken.Text} のグローバル変数",
            d => d.Compiler == HlslCompiler.Fxc && (shaderModel is null || shaderModel >= 50))
        {
            CheckWithoutTargets = true,
        };
    }

    // 木の中で宣言された interface の名前。
    // program は木。
    private static HashSet<string> InterfaceNames(AnalyzedProgram program)
        => InterfaceCache.GetValue(program.Tree, static tree => [
            .. tree.Root.DescendantNodesAndSelf()
                .OfType<StructDeclarationSyntax>()
                .Where(s => s.Keyword.Text == "interface" && s.Name.Length > 0)
                .Select(s => s.Name),
        ]);

    // 木ごとの interface の名前。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderSyntaxTree, HashSet<string>> InterfaceCache = [];

    // #pragma target のシェーダーモデルを読む (4.5 → 45)。複数あれば最も高いもの。
    // program は木。
    // シェーダーモデル。無ければ null。
    private static int? ReadPragmaTarget(AnalyzedProgram program)
    {
        int? best = null;

        foreach (CFamily.Preprocessing.PragmaDirective pragma in program.Tree.Pragmas)
        {
            if (pragma.Name == "target"
                && pragma.Arguments.FirstOrDefault()?.Text is { } text
                && text.Split('.') is [var major, var minor, ..]
                && int.TryParse(major, out int a)
                && int.TryParse(minor.AsSpan(0, Math.Min(1, minor.Length)), out int b))
            {
                best = Math.Max(best ?? 0, (a * 10) + b);
            }
        }

        return best;
    }

    // 型名を見分ける (int64_t、float32_t、float16_t3 など)。
    // 見分けた型。当てはまらなければ null。
    private static Construct? DescribeType(TypeSyntax type)
    {
        // vector<uint32_t, 2> は要素の型を見る。
        ShaderSyntaxToken token = type.NameToken.Text is "vector" or "matrix" && !type.TemplateArguments.IsDefaultOrEmpty
            ? type.TemplateArguments[0]
            : type.NameToken;
        string written = token.Text;
        string scalar = StripShape(written);

        // sampler1D / sampler2D / sampler3D / samplerCUBE は DX9 の書き方。単体の DXC は知らない (unknown type name)。
        if (written is "sampler1D" or "sampler2D" or "sampler3D" or "samplerCUBE")
        {
            return new Construct(token, $"DX9 の型 {written}", static d => d.AcceptsLegacySamplerSyntax) { CheckWithoutTargets = true };
        }

        return scalar switch
        {
            "int64_t" or "uint64_t" => new Construct(token, $"型 {written}", static d => d.Features.Int64Types),
            "float64_t" or "float32_t" or "int32_t" or "uint32_t" => new Construct(token, $"型 {written}", static d => d.Features.ExplicitWidthTypes),
            "float16_t" or "int16_t" or "uint16_t" => new Construct(token, $"型 {written}", static d => d.Features.SixteenBitTypes),
            _ => null,
        };
    }

    // ベクトルと行列の形 (3 / 4x4) を外す。
    // name は型名。
    // スカラーの型名。
    private static string StripShape(string name)
    {
        int end = name.Length;

        if (end >= 3 && name[end - 2] == 'x' && name[end - 1] is >= '1' and <= '4' && name[end - 3] is >= '1' and <= '4')
        {
            end -= 3;
        }
        else if (end >= 1 && name[end - 1] is >= '1' and <= '4' && end >= 2 && name[end - 2] == 't')
        {
            end -= 1;
        }

        return name[..end];
    }

    // 見分けた構文。
    // Token は報告する位置。
    // Name は文に入れる名前。
    // IsAvailable はコンパイラと HLSL のバージョンで使えるか。
    private sealed record Construct(ShaderSyntaxToken Token, string Name, Func<HlslDialect, bool> IsAvailable)
    {
        // コンパイル先が分からないとき (汎用の HLSL) にも、コンパイラと HLSL のバージョンで見るか。
        public bool CheckWithoutTargets { get; init; }
    }
}

// ノードに届くコンパイル先を求める。
internal static class CompileTargets
{
    // そのノードが、どの構成でどのコンパイル先に届くかを求める。
    // program はノードが属する木。
    // 届く、使えるコンパイル先。コンパイル先が分からなければ空。
    // ノードの出現条件と、コンパイル先の構成の条件が両立するなら届く。出現条件が分からなければ、木を解析した構成で決める。
    public static IEnumerable<HlslCompileTarget> Reaching(ShaderCompilation compilation, ShaderSyntaxNode node, AnalyzedProgram program)
    {
        ImmutableArray<HlslCompileTarget> targets = program.Tree.Hlsl().CompileTargets;

        if (targets.IsDefaultOrEmpty)
        {
            yield break;
        }

        SymbolCondition condition = compilation.GetEffectiveCondition(node, program);
        Semantics.Conditional.ConditionMap? map = null;

        foreach (HlslCompileTarget target in targets)
        {
            if (!target.IsUsable)
            {
                continue;
            }

            if (condition.IsUnknown)
            {
                if (target.AppliesTo([.. program.EnabledSymbols]))
                {
                    yield return target;
                }

                continue;
            }

            map ??= compilation.GetConditionMap();

            if (map.IsPossible(condition.And(target.Condition)))
            {
                yield return target;
            }
        }
    }
}
