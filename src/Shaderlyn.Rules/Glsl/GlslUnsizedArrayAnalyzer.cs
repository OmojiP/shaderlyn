using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Glsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Glsl;

// 大きさの決まっていない配列の使い方を検査する (GL0308 / GL0001)。
// glslang 16.6.0 の ParseHelper.cpp の checkRuntimeSizable と .length() の検査 (handleLengthMethod) を移したもの。
// 大きさを書かずに宣言した配列 (float a[];) は、定数の添字で引くと大きさが暗に決まるが、定数でない添字では引けず、length() も使えない。
// buffer のブロックの最後のメンバーは、実行時に大きさが決まる配列なので、どちらも使える。
// サンプラーなどの配列と、uniform と buffer のブロックの配列は、GL_EXT_nonuniform_qualifier を有効にすれば定数でない添字で引ける (GL0001)。
// uniform のブロックの最後のメンバーは、GL_EXT_uniform_buffer_unsized_array を有効にすれば定数でない添字で引ける。
// 関数の外の変数、名前の無いブロックのメンバー、名前のあるブロック (とその配列) のメンバーとインスタンスを見る。
// 入力と出力の配列 (ジオメトリシェーダーの in の配列など) は、glslang が別に大きさを決めるので見ない。同じ名前を大きさを付けて宣言し直していれば見ない。
// ジオメトリシェーダーの入力の配列 (gl_in と、大きさを書かない in の配列) は layout(triangles) in; などで、テッセレーションの制御シェーダーの出力の配列 (gl_out と、大きさを書かない out の配列) は layout(vertices = N) out; で大きさが決まる。
// それより前 (書いていなければどこでも) では、length() を使えず、定数でない添字で引けない(glslang の「array must first be sized by a redeclaration or layout qualifier」)。
internal sealed partial class GlslUnsizedArrayAnalyzer : SemanticRuleAnalyzer
{
    protected override bool AnalyzesGlsl => true;

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [GlslRuleDescriptors.UnsizedArrayUse, GlslRuleDescriptors.NotAvailable];

    // 大きさの決まっていない配列。
    // RuntimeLength はbuffer のブロックの最後のメンバーか (実行時に大きさが決まる)。
    // UniformLast はuniform のブロックの最後のメンバーか。
    // NonuniformIndexable はGL_EXT_nonuniform_qualifier で定数でない添字で引けるか (サンプラーなどの配列とブロックの配列)。
    private readonly record struct UnsizedArray(string Name, bool RuntimeLength, bool UniformLast, bool NonuniformIndexable);

    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsGlsl)
        {
            return;
        }

        HashSet<(string? File, int Start, string Message)> reported = [];
        Dictionary<AnalyzedProgram, GlslRequirements?> requirements = [];
        Dictionary<AnalyzedProgram, IoArrays?> ioArrays = [];

        // ステージの layout で大きさが決まる入出力の配列。配列の大きさに書いた length() は式の木に無いので、木ごとに先に見る。
        foreach (AnalyzedProgram program in compilation.Programs)
        {
            GlslRequirements? requirement = requirements[program] = GlslRequirements.Create(context, compilation, program, reported);

            if (requirement is not null && IoArrays.Read(program, requirement.Stage) is { } io)
            {
                ioArrays[program] = io;
                CheckIoArrayInSizes(requirement, io, program);
            }
        }

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not (ElementAccessExpressionSyntax or InvocationExpressionSyntax))
            {
                continue;
            }

            if (!requirements.TryGetValue(program, out GlslRequirements? requirement))
            {
                requirement = requirements[program] = GlslRequirements.Create(context, compilation, program, reported);
            }

            if (requirement is null)
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            if (ioArrays.GetValueOrDefault(program) is { } io && CheckIoArray(requirement, new GlslConstantEvaluator(binder), io, node))
            {
                continue;
            }

            switch (node)
            {
                case ElementAccessExpressionSyntax element
                    when Describe(binder, program, element.Target) is { RuntimeLength: false } array
                         && new GlslConstantEvaluator(binder).IsCertainlyNotConstant(element.Index):
                    if (array.UniformLast && requirement.IsOn("GL_EXT_uniform_buffer_unsized_array", element.OpenBracket))
                    {
                        break;
                    }

                    if (array.NonuniformIndexable)
                    {
                        requirement.RequireExtensions(element.OpenBracket, ["GL_EXT_nonuniform_qualifier"], "大きさの決まっていない配列を定数でない添字で参照すること");
                    }
                    else
                    {
                        requirement.Report(GlslRuleDescriptors.UnsizedArrayUse, element.OpenBracket, array.Name, "定数でない添字で参照できません");
                    }

                    break;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { NameToken.Text: "length" } method } invocation
                    when !invocation.ArgumentExpressions.Any()
                         && Describe(binder, program, method.Target) is { RuntimeLength: false } array:
                    requirement.Report(GlslRuleDescriptors.UnsizedArrayUse, method.NameToken, array.Name, "length() で長さを求められません");
                    break;

                default:
                    break;
            }
        }
    }

    // 式が大きさの決まっていない配列なら、それを表す。分からなければ null。
    private static UnsizedArray? Describe(ExpressionTypeBinder binder, AnalyzedProgram program, ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        switch (expression)
        {
            case IdentifierExpressionSyntax identifier when !identifier.Name.StartsWith("gl_", StringComparison.Ordinal):
            {
                NameResolution resolution = binder.ResolveName(identifier);

                if (resolution.Kind == DeclaredNameKind.NotFound)
                {
                    // 名前のあるブロックの配列 (uniform U { … } u[];)。
                    return FindBlockInstance(program, identifier.Name) is { } instance
                           && IsUnsized(instance.Declarator, null)
                           && IsUniformOrBuffer(instance.Block.Keyword.Text)
                        ? new UnsizedArray(identifier.Name, RuntimeLength: false, UniformLast: false, NonuniformIndexable: true)
                        : null;
                }

                // 大きさを付けて再宣言できる。使う位置より前の、最後の宣言を見る。
                if (resolution.Kind is not (DeclaredNameKind.Local or DeclaredNameKind.Global)
                    || resolution.Candidates.Any(c => c.Declarator is not VariableDeclaratorSyntax)
                    || resolution.Candidates
                        .Select(c => (VariableDeclaratorSyntax)c.Declarator)
                        .Where(d => d.Span.Start < identifier.Span.Start)
                        .OrderBy(d => d.Span.Start)
                        .LastOrDefault() is not { Parent: VariableDeclarationSyntax declaration } declarator
                    || !IsUnsized(declarator, declaration))
                {
                    return null;
                }

                switch (declaration.Parent)
                {
                    case CompilationUnitSyntax or LocalDeclarationStatementSyntax
                        when !HasStorage(declaration.ModifierTokens, "in", "out", "varying", "attribute", "buffer", "shared"):
                        return new UnsizedArray(identifier.Name, RuntimeLength: false, UniformLast: false, NonuniformIndexable: Opaque().IsMatch(declaration.Type.Name));

                    // 名前の無いブロックのメンバー。
                    case InterfaceBlockDeclarationSyntax block when IsUniformOrBuffer(block.Modifiers):
                        return Member(identifier.Name, IsLast(block.Members, declarator), HasStorage(block.Modifiers, "buffer"));

                    default:
                        return null;
                }
            }

            // 名前のあるブロックのメンバー (b.a、b[1].a)。
            case MemberAccessExpressionSyntax member:
            {
                ExpressionSyntax target = member.Target is ElementAccessExpressionSyntax element ? element.Target : member.Target;

                if (target is not IdentifierExpressionSyntax blockName
                    || binder.ResolveName(blockName).Kind != DeclaredNameKind.NotFound
                    || FindBlockInstance(program, blockName.Name) is not { } instance
                    || !IsUniformOrBuffer(instance.Block.Keyword.Text))
                {
                    return null;
                }

                VariableDeclaratorSyntax? field = instance.Block.Fields
                    .SelectMany(f => f.Variables.Select(v => (Declaration: f, Declarator: v)))
                    .Where(f => f.Declarator.Name == member.NameToken.Text && IsUnsized(f.Declarator, f.Declaration))
                    .Select(f => f.Declarator)
                    .FirstOrDefault();

                return field is null
                    ? null
                    : Member($"{blockName.Name}.{field.Name}", IsLast(instance.Block.Members, field), instance.Block.Keyword.Text == "buffer");
            }

            default:
                return null;
        }
    }

    // ブロックのメンバーの配列。
    private static UnsizedArray Member(string name, bool last, bool buffer)
        => new(name, RuntimeLength: last && buffer, UniformLast: last && !buffer, NonuniformIndexable: false);

    // 名前のあるブロックのうち、そのインスタンスの名前を持つもの。
    private static (StructDeclarationSyntax Block, VariableDeclaratorSyntax Declarator)? FindBlockInstance(AnalyzedProgram program, string name)
    {
        foreach (StructDeclarationSyntax block in program.Tree.Root.Declarations.OfType<StructDeclarationSyntax>())
        {
            if (block.Keyword.Text != "struct"
                && block.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>().FirstOrDefault(d => d.Name == name) is { } declarator)
            {
                return (block, declarator);
            }
        }

        return null;
    }

    // ステージの layout で大きさが決まる入出力の配列を、大きさが決まる前に使っているかを検査する。
    // その配列の使い方だったら true (ほかの検査をしない)。
    private static bool CheckIoArray(GlslRequirements requirement, GlslConstantEvaluator evaluator, IoArrays io, ShaderSyntaxNode node)
    {
        switch (node)
        {
            case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { NameToken.Text: "length", Target: IdentifierExpressionSyntax target } method } invocation
                when !invocation.ArgumentExpressions.Any() && io.Names.Contains(target.Name):
                if (!io.IsSizedAt(target.Identifier))
                {
                    requirement.Report(GlslRuleDescriptors.UnsizedArrayUse, method.NameToken, target.Name, $"length() で長さを求められません。{io.Sizing} で大きさを決めてから使用してください");
                }

                return true;

            case ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax target } element when io.Names.Contains(target.Name):
                if (!io.IsSizedAt(target.Identifier) && evaluator.IsCertainlyNotConstant(element.Index))
                {
                    requirement.Report(GlslRuleDescriptors.UnsizedArrayUse, element.OpenBracket, target.Name, $"定数でない添字で参照できません。{io.Sizing} で大きさを決めてから参照してください");
                }

                return true;

            default:
                return false;
        }
    }

    // 配列の大きさに書いた gl_out.length() (int a[gl_out.length()];) を見る。配列の大きさは構文木の式にならず、トークンのまま残る。
    private static void CheckIoArrayInSizes(GlslRequirements requirement, IoArrays io, AnalyzedProgram program)
    {
        foreach (VariableDeclaratorSyntax declarator in program.Tree.Root.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>())
        {
            ImmutableArray<ShaderSyntaxToken> ranks = declarator.ArrayRankTokens;

            for (int i = 0; i + 3 < ranks.Length; i++)
            {
                if (ranks[i].Kind == ShaderSyntaxKind.IdentifierToken
                    && io.Names.Contains(ranks[i].Text)
                    && ranks[i + 1].Kind == ShaderSyntaxKind.DotToken
                    && ranks[i + 2].Text == "length"
                    && ranks[i + 3].Kind == ShaderSyntaxKind.OpenParenToken
                    && !io.IsSizedAt(ranks[i]))
                {
                    requirement.Report(GlslRuleDescriptors.UnsizedArrayUse, ranks[i + 2], ranks[i].Text, $"length() で長さを求められません。{io.Sizing} で大きさを決めてから使用してください");
                }
            }
        }
    }

    // ステージの layout で大きさが決まる入出力の配列と、大きさを決める宣言の位置。
    // Names は配列の名前 (gl_in / gl_out と、大きさを書かない入出力の配列)。
    // SizedFrom は大きさを決める宣言のトークン。無ければ null。
    // Sizing は大きさを決める宣言の例 (文に入れる)。
    private sealed record IoArrays(HashSet<string> Names, ShaderSyntaxToken? SizedFrom, string Sizing)
    {
        // その位置で、大きさが決まっているか。同じファイルで、大きさを決める宣言より後ろにあれば決まっている。
        public bool IsSizedAt(ShaderSyntaxToken use)
            => SizedFrom is { } sized && (!ReferenceEquals(sized.Source, use.Source) || sized.Span.Start < use.Span.Start);

        // 木から読む。ジオメトリシェーダーとテッセレーションの制御シェーダーでなければ null。
        public static IoArrays? Read(AnalyzedProgram program, Shaderlyn.Glsl.GlslShaderStage? stage)
        {
            (string builtIn, string storage, string sizing, Func<string, bool> sizes) = stage switch
            {
                Shaderlyn.Glsl.GlslShaderStage.Geometry => ("gl_in", "in", "layout(triangles) in; など",
                    (Func<string, bool>)(id => id is "points" or "lines" or "lines_adjacency" or "triangles" or "triangles_adjacency")),
                Shaderlyn.Glsl.GlslShaderStage.TessellationControl => ("gl_out", "out", "layout(vertices = N) out;", id => id == "vertices"),
                _ => (string.Empty, string.Empty, string.Empty, _ => false),
            };

            if (builtIn.Length == 0)
            {
                return null;
            }

            HashSet<string> names = new(StringComparer.Ordinal) { builtIn };
            ShaderSyntaxToken? sizedFrom = null;

            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
            {
                switch (declaration)
                {
                    // layout(triangles) in; / layout(vertices = 3) out;
                    case IncompleteDeclarationSyntax { Tokens: [_, ..] tokens }
                        when sizedFrom is null && tokens.Any(t => t.Text == storage) && GlslLayoutQualifier.Read(tokens).Any(e => sizes(e.Name.Text.ToLowerInvariant())):
                        sizedFrom = tokens[0];
                        break;

                    // 大きさを書かない入出力の配列 (in vec4 color[];)。patch の出力は見ない。
                    case VariableDeclarationSyntax variable
                        when variable.ModifierTokens.Any(t => t.Text == storage) && !variable.ModifierTokens.Any(t => t.Text == "patch"):
                        foreach (VariableDeclaratorSyntax declarator in variable.Variables)
                        {
                            if (IsUnsized(declarator, variable))
                            {
                                names.Add(declarator.Name);
                            }
                        }

                        break;

                    // 大きさを書いて宣言し直した gl_in / gl_out。
                    case StructDeclarationSyntax block
                        when block.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>().FirstOrDefault(d => d.Name == builtIn) is { } instance
                             && !IsUnsized(instance, null):
                        names.Remove(builtIn);
                        break;

                    default:
                        break;
                }
            }

            return new IoArrays(names, sizedFrom, sizing);
        }
    }

    // 外側の次元の大きさを書いておらず、初期化子も無いか。
    private static bool IsUnsized(VariableDeclaratorSyntax declarator, VariableDeclarationSyntax? declaration)
    {
        ImmutableArray<ShaderSyntaxToken> ranks = [.. declarator.ArrayRankTokens, .. declaration?.Type.ArrayRanks ?? []];
        return declarator.Initializer is null
               && ranks.Length >= 2
               && ranks[0].Kind == ShaderSyntaxKind.OpenBracketToken
               && ranks[1].Kind == ShaderSyntaxKind.CloseBracketToken;
    }

    // ブロックの最後のメンバーか。
    private static bool IsLast(ImmutableArray<DeclarationSyntax> members, VariableDeclaratorSyntax declarator)
        => members.OfType<VariableDeclarationSyntax>().LastOrDefault() is { } last && last.Variables.LastOrDefault() == declarator;

    // uniform か buffer のブロックか。
    private static bool IsUniformOrBuffer(string keyword) => keyword is "uniform" or "buffer";

    // 修飾子に uniform か buffer があるか。
    private static bool IsUniformOrBuffer(ImmutableArray<ShaderSyntaxToken> modifiers) => HasStorage(modifiers, "uniform", "buffer");

    // 修飾子 (layout(…) の外) に、どれかの記憶域があるか。
    private static bool HasStorage(ImmutableArray<ShaderSyntaxToken> modifiers, params string[] storages)
    {
        int depth = 0;

        foreach (ShaderSyntaxToken modifier in modifiers)
        {
            depth += modifier.Kind switch
            {
                ShaderSyntaxKind.OpenParenToken => 1,
                ShaderSyntaxKind.CloseParenToken => -1,
                _ => 0,
            };

            if (depth == 0 && storages.Contains(modifier.Text))
            {
                return true;
            }
        }

        return false;
    }

    // GL_EXT_nonuniform_qualifier で定数でない添字で引ける型 (glslang の EbtSampler・EbtAccStruct・EbtRayQuery・EbtHitObjectNV)。
    [GeneratedRegex(@"^([iu]?(sampler|image|texture|subpassInput)[0-9A-Za-z_]*|accelerationStructure(EXT|NV)|rayQueryEXT|hitObjectNV)$")]
    private static partial Regex Opaque();
}
