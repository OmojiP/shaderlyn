using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>
/// エントリポイントから、そのステージで使用できない機能 (<c>discard</c>・<c>clip</c>・微分・LOD を指定しないサンプリング) に届くものを報告する
/// (HLSL は HL0356、Slang は SG0365)。
/// </summary>
/// <remarks>
/// <para>
/// 誤りになる条件は、FXC・DXC 1.8・slangc 2026.19 にステージごとにコンパイルさせて決めた (2026-11-24)。コンパイラで条件が違うので、規則を分けている。
/// </para>
/// <list type="bullet">
/// <item><c>discard</c> と <c>clip</c>: ピクセルシェーダー以外のどのステージでも誤り (FXC の X4532、DXC の「Opcode Discard not valid」、slangc の E36107・E36100)</item>
/// <item>微分 (<c>ddx</c>・<c>ddy</c>・<c>fwidth</c> など): 頂点・ジオメトリ・ハル・ドメインのシェーダーで誤り。HLSL はコンピュートシェーダーでも FXC が誤りにする
///   (DXC はシェーダーモデル 6.6 から使用できるので見ない)。slangc はレイトレーシングとメッシュのステージでは通す</item>
/// <item>LOD を指定しないサンプリング (<c>Sample</c>・<c>SampleBias</c>・<c>SampleCmp</c>・<c>CalculateLevelOfDetail</c>、DX9 の <c>tex2D</c> など):
///   HLSL だけ。条件は微分と同じ。slangc はどのステージでも通す (LOD を補う)</item>
/// </list>
/// <para>
/// エントリポイントのステージは、<c>[shader("…")]</c> の属性と環境が読んだエントリポイントで決める (<see cref="SystemValueSemanticAnalyzer.EntryFunctions"/>)。
/// エントリポイントと、そこから呼び出しをたどって届く関数の本体を見る。HLSL は使用した箇所に、Slang は slangc と同じくエントリポイントの名前に報告する。
/// </para>
/// </remarks>
internal sealed class StageRestrictedFeatureAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>微分を使う組み込み関数。</summary>
    private static readonly ImmutableHashSet<string> Derivatives = ["ddx", "ddy", "ddx_coarse", "ddx_fine", "ddy_coarse", "ddy_fine", "fwidth"];

    /// <summary>LOD を指定しないテクスチャのメソッド。</summary>
    private static readonly ImmutableHashSet<string> ImplicitLodMethods = ["Sample", "SampleBias", "SampleCmp", "CalculateLevelOfDetail", "CalculateLevelOfDetailUnclamped"];

    /// <summary>LOD を指定しない DX9 の組み込み関数 (2 つの実引数の形。4 つの形は勾配を渡すので通る)。</summary>
    private static readonly ImmutableHashSet<string> ImplicitLodIntrinsics =
        ["tex1D", "tex2D", "tex3D", "texCUBE", "tex1Dbias", "tex2Dbias", "tex3Dbias", "texCUBEbias", "tex1Dproj", "tex2Dproj", "tex3Dproj", "texCUBEproj"];

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.StageRestrictedFeature, Slang.SlangRuleDescriptors.StageRestrictedFeature];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 同じ関数を複数のエントリポイントやバリアントの木から呼ぶので、同じ位置には 1 度だけ報告する。
        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program.Tree.Root.Declarations).Where(f => f.IsDefinition)];
            HashSet<string> userFunctions = [.. functions.Select(f => f.Name)];
            ExpressionTypeBinder? binder = null;

            foreach ((FunctionDeclarationSyntax entry, string stage) in Entries(program, functions))
            {
                ImmutableArray<SystemValueCompiler> compilers = SystemValueSemanticAnalyzer.CompilersOf(compilation, entry, program);

                if (compilers.IsEmpty)
                {
                    continue;
                }

                (List<FunctionDeclarationSyntax> reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> callSites) =
                    ReachThroughTakenBranches(compilation, program, entry);

                foreach (FunctionDeclarationSyntax function in reached)
                {
                    // Slang の [require(fragment)] (ステージを 1 つだけ書いた要件) の関数に、別のステージから届くもの (E36107)。
                    // [require] を 2 つ書いた関数は、どちらかを満たせばよいので見ない。
                    if (compilation.IsSlang
                        && function.Attributes.Where(a => a.Name == "require").ToArray() is [{ ArgumentTokens: [{ Kind: ShaderSyntaxKind.IdentifierToken } required] }]
                        && RequiredStage(required.Text) is { } requiredStage
                        && requiredStage != stage
                        && entry.NameToken.GetLocation() is { } entryLocation
                        && compilation.IsReportable(entry.NameToken)
                        && reported.Add(entryLocation))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(Slang.SlangRuleDescriptors.StageRestrictedFeature, entryLocation,
                            $"{StageName(stage)}のエントリポイント '{entry.Name}' から、[require({required.Text})] の関数 '{function.Name}' に届きます ({StageName(requiredStage)}でしか使用できません)。"));
                    }

                    if (function.Body is null)
                    {
                        continue;
                    }

                    foreach (ShaderSyntaxNode node in function.Body.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
                    {
                        if (Classify(node, userFunctions, compilation.IsSlang, () => binder ??= compilation.GetExpressionTypeBinder(program), compilation.GetConditionMap()) is not { } feature
                            || !compilation.IsReportable(node)
                            || IsInBranchNotTaken(node, function, callSites, () => binder ??= compilation.GetExpressionTypeBinder(program)))
                        {
                            continue;
                        }

                        if (compilation.IsSlang)
                        {
                            ReportSlang(context, entry, stage, function, node, feature, reported);
                        }
                        else
                        {
                            ReportHlsl(context, entry, stage, node, feature, compilers, reported);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// その箇所が、このエントリポイントからのどの呼び出しでも通らない分岐の中にあるかを判定する。
    /// </summary>
    /// <param name="node">報告しようとしている箇所。</param>
    /// <param name="function">その箇所を含む関数。</param>
    /// <param name="callSites">エントリポイントから届く関数の中の、関数ごとの呼び出し。</param>
    /// <returns>どの呼び出しでも通らなければ <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// <b>仮引数 1 つを条件にした三項演算子と <c>if</c> の片側で、どの呼び出しもその仮引数に定数を渡して通らない側なら、報告しない。</b>
    /// FXC は、定数の実引数で通らない側を最適化で消してから命令にするので、その側の SampleBias などを誤りにしない
    /// (Windows SDK 10.0.22621 の fxc で確認した。<c>useLod ? t.SampleLevel(...) : t.SampleBias(...)</c> を頂点シェーダーで
    /// <c>true</c> を渡して呼ぶと通り、既定の <c>false</c> や実行時に決まる値を渡すと X4532 になる)。
    /// </para>
    /// <para>
    /// HDRP の LayeredLitData.hlsl の <c>GetBlendMask(layerTexCoord, vertexColor, bool useLodSampling = false, float lod = 0)</c> は、
    /// 頂点の変位 (LayeredLitDataDisplacement.hlsl) から <c>true</c> で呼ばれ、<c>useLodSampling ? SAMPLE_UVMAPPING_TEXTURE2D_LOD(...) : SAMPLE_UVMAPPING_TEXTURE2D(...)</c> の
    /// 後ろの側 (HDRP では SampleBias になる) は通らない。
    /// </para>
    /// <para>
    /// 条件は、仮引数そのものか、その否定 (<c>!</c>) に限る。実引数は <c>true</c>・<c>false</c>・整数のリテラル (省略した場合は既定値) に限る。
    /// 関数の中で仮引数に代入していれば、判断しない。呼び出しが 1 つも見つからない関数 (エントリポイント) も判断しない。
    /// </para>
    /// </remarks>
    /// <param name="binder">リテラルの構成ごとの値を求める仕組み (必要になったときに作る)。</param>
    private static bool IsInBranchNotTaken(
        ShaderSyntaxNode node,
        FunctionDeclarationSyntax function,
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> callSites,
        Func<ExpressionTypeBinder> binder)
    {
        if (function.Body is not { } body)
        {
            return false;
        }

        SyntaxNode child = node;

        while (!ReferenceEquals(child, body) && child.Parent is { } parent)
        {
            (ExpressionSyntax Condition, bool WhenTrue)? branch = parent switch
            {
                ConditionalExpressionSyntax conditional when ReferenceEquals(child, conditional.WhenTrue) => (conditional.Condition, true),
                ConditionalExpressionSyntax conditional when ReferenceEquals(child, conditional.WhenFalse) => (conditional.Condition, false),
                IfStatementSyntax statement when ReferenceEquals(child, statement.ThenStatement) => (statement.Condition, true),
                IfStatementSyntax statement when ReferenceEquals(child, statement.ElseStatement) => (statement.Condition, false),
                _ => null,
            };

            if (branch is { } found && IsNeverTaken(function, body, found.Condition, found.WhenTrue, callSites, binder))
            {
                return true;
            }

            child = parent;
        }

        return false;
    }

    /// <summary>仮引数を条件にした分岐の片側が、どの呼び出しでも通らないかを判定する (<see cref="IsInBranchNotTaken"/>)。</summary>
    /// <param name="function">分岐を含む関数。</param>
    /// <param name="body">その本体。</param>
    /// <param name="condition">分岐の条件。</param>
    /// <param name="whenTrue">条件が成り立つ側か。</param>
    /// <param name="callSites">関数ごとの呼び出し。</param>
    /// <param name="binder">リテラルの構成ごとの値を求める仕組み (必要になったときに作る)。</param>
    /// <returns>どの呼び出しでも通らなければ <see langword="true"/>。</returns>
    private static bool IsNeverTaken(
        FunctionDeclarationSyntax function,
        BlockStatementSyntax body,
        ExpressionSyntax condition,
        bool whenTrue,
        Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> callSites,
        Func<ExpressionTypeBinder> binder)
    {
        bool negated = false;
        ExpressionSyntax operand = Unparenthesize(condition);

        while (operand is PrefixUnaryExpressionSyntax { OperatorToken.Text: "!" } not)
        {
            negated = !negated;
            operand = Unparenthesize(not.Operand);
        }

        if (operand is not IdentifierExpressionSyntax { Name: var name })
        {
            return false;
        }

        ParameterSyntax[] parameters = [.. function.ParameterList];
        int index = Array.FindIndex(parameters, p => p.Name == name);

        if (index < 0
            || IsAssigned(body, name)
            || !callSites.TryGetValue(function, out List<InvocationExpressionSyntax>? calls)
            || calls.Count == 0)
        {
            return false;
        }

        foreach (InvocationExpressionSyntax call in calls)
        {
            ExpressionSyntax? argument = call.ArgumentExpressions.ElementAtOrDefault(index) ?? parameters[index].DefaultValue;

            // 条件の値がこの側を選ぶ呼び出しがあれば、通る。値を持つシンボルの値 (条件ごとの定数) は構成ごとに見て、
            // どれかの構成でこの側を選べば通る (値ごとの木では、その値の木で通り、このルールは構成の条件を添えずに報告する)。
            if (ConstantTruths(argument, call, binder) is not { IsEmpty: false } values || values.Any(value => (value != negated) == whenTrue))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>関数の本体で、その名前に代入しているかを判定する。</summary>
    /// <param name="body">関数の本体。</param>
    /// <param name="name">仮引数の名前。</param>
    /// <returns>代入・増減していれば <see langword="true"/>。</returns>
    private static bool IsAssigned(BlockStatementSyntax body, string name)
    {
        ShaderSyntaxToken? previous = null;
        bool previousIsName = false;

        foreach (ShaderSyntaxToken token in body.DescendantTokens())
        {
            if (previousIsName && token.Text is "=" or "+=" or "-=" or "*=" or "/=" or "%=" or "&=" or "|=" or "^=" or "<<=" or ">>=" or "++" or "--")
            {
                return true;
            }

            if (token.Text == name && previous?.Text is "++" or "--")
            {
                return true;
            }

            previousIsName = token.Kind == ShaderSyntaxKind.IdentifierToken && token.Text == name;
            previous = token;
        }

        return false;
    }

    /// <summary>実引数が定数の真偽なら、構成ごとの真偽を返す。</summary>
    /// <param name="argument">実引数 (省略した場合は既定値)。</param>
    /// <param name="call">実引数を書いた呼び出し。整数のリテラルの、構成ごとの値を求める位置。</param>
    /// <param name="binder">リテラルの構成ごとの値を求める仕組み。</param>
    /// <returns><c>true</c>・<c>false</c>・整数のリテラルなら、構成ごとの真偽 (重複を除く)。それ以外は空。</returns>
    /// <remarks>
    /// <c>true</c>・<c>false</c> は識別子の式として解析される。
    /// 整数のリテラルは、値を持つシンボルから展開した値 (条件ごとの定数) なら構成ごとに値が違う (<see cref="ExpressionTypeBinder.GetLiteralValues"/>)。
    /// </remarks>
    private static ImmutableArray<bool> ConstantTruths(ExpressionSyntax? argument, InvocationExpressionSyntax call, Func<ExpressionTypeBinder> binder)
        => (argument is null ? null : Unparenthesize(argument)) switch
        {
            IdentifierExpressionSyntax { Name: "true" } => [true],
            IdentifierExpressionSyntax { Name: "false" } => [false],
            // 書き方は今までどおり、接尾辞の無い 10 進の整数に限る。値は構成ごとに求める。
            LiteralExpressionSyntax literal
                when long.TryParse(literal.Token.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _)
                => [.. binder().GetLiteralValues(literal.Token, call).Select(c => c.Value != 0).Distinct()],
            _ => [],
        };

    /// <summary>括弧を外した式を返す。</summary>
    private static ExpressionSyntax Unparenthesize(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression;
    }

    /// <summary>
    /// エントリポイントから、どれかの呼び出しで通る分岐の中の呼び出しだけをたどって、届く関数とその呼び出しを求める。
    /// </summary>
    /// <param name="compilation">コンパイル。</param>
    /// <param name="program">木。</param>
    /// <param name="entry">エントリポイント。</param>
    /// <returns>
    /// エントリポイントと、そこから届く関数 (たどった順)。呼ばれる関数ごとの、たどった呼び出し (多重定義が 1 つに決まらない呼び出しは、候補のすべてに入れる)。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>報告する箇所と、通らない分岐は、別の関数にあることが多い。</b>
    /// HDRP の <c>GetBlendMask</c> の通らない側が呼ぶ <c>SampleUVMapping</c> の中の SampleBias は、<c>SampleUVMapping</c> の中だけを見ても通らないと分からない。
    /// 通らない分岐の中の呼び出し (<see cref="IsInBranchNotTaken"/>) はたどらない。
    /// </para>
    /// <para>
    /// 呼び出しを外すと、呼ばれる関数の呼び出しが減り、別の分岐も通らなくなることがある。変わらなくなるまで、たどり直す。
    /// 外すのは呼び出しだけなので、繰り返すたびに外す呼び出しは増えるだけで、必ず終わる。
    /// </para>
    /// </remarks>
    private static (List<FunctionDeclarationSyntax> Reached, Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> CallSites) ReachThroughTakenBranches(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        FunctionDeclarationSyntax entry)
    {
        Dictionary<InvocationExpressionSyntax, IEnumerable<FunctionDeclarationSyntax>> resolved = new(ReferenceEqualityComparer.Instance);
        HashSet<InvocationExpressionSyntax> notTaken = new(ReferenceEqualityComparer.Instance);
        ExpressionTypeBinder? binder = null;

        while (true)
        {
            List<FunctionDeclarationSyntax> reached = [entry];
            HashSet<FunctionDeclarationSyntax> visited = new(ReferenceEqualityComparer.Instance) { entry };
            Dictionary<FunctionDeclarationSyntax, List<InvocationExpressionSyntax>> sites = new(ReferenceEqualityComparer.Instance);

            for (int i = 0; i < reached.Count; i++)
            {
                if (reached[i].Body is not { } body)
                {
                    continue;
                }

                foreach (InvocationExpressionSyntax call in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (notTaken.Contains(call))
                    {
                        continue;
                    }

                    if (!resolved.TryGetValue(call, out IEnumerable<FunctionDeclarationSyntax>? callees))
                    {
                        OverloadResolution resolution = compilation.ResolveCall(call, program);
                        callees = resolution.Declaration is { } declaration ? [declaration] : [.. resolution.Candidates];
                        resolved[call] = callees;
                    }

                    foreach (FunctionDeclarationSyntax callee in callees)
                    {
                        if (!sites.TryGetValue(callee, out List<InvocationExpressionSyntax>? list))
                        {
                            list = [];
                            sites[callee] = list;
                        }

                        list.Add(call);

                        if (visited.Add(callee))
                        {
                            reached.Add(callee);
                        }
                    }
                }
            }

            bool changed = false;

            foreach (FunctionDeclarationSyntax function in reached)
            {
                if (function.Body is not { } body)
                {
                    continue;
                }

                foreach (InvocationExpressionSyntax call in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (!notTaken.Contains(call) && resolved.ContainsKey(call) && IsInBranchNotTaken(call, function, sites, () => binder ??= compilation.GetExpressionTypeBinder(program)))
                    {
                        notTaken.Add(call);
                        changed = true;
                    }
                }
            }

            if (!changed)
            {
                return (reached, sites);
            }
        }
    }

    /// <summary><c>[require(…)]</c> に書いたステージの名前を、<see cref="Entries"/> のステージの名前にする。ステージでなければ <see langword="null"/>。</summary>
    private static string? RequiredStage(string atom) => atom switch
    {
        "fragment" or "pixel" => "pixel",
        "raygen" or "raygeneration" => "raygeneration",
        "vertex" or "compute" or "geometry" or "hull" or "domain" or "mesh" or "amplification" or "intersection" or "anyhit" or "closesthit" or "miss" or "callable" => atom,
        _ => null,
    };

    /// <summary>機能の種類。</summary>
    private enum Feature
    {
        /// <summary><c>discard</c> と <c>clip</c>。</summary>
        Discard,

        /// <summary>微分。</summary>
        Derivative,

        /// <summary>LOD を指定しないサンプリング。</summary>
        ImplicitLod,
    }

    /// <summary>ステージで制限される機能か。違えば <see langword="null"/>。</summary>
    private static (Feature Kind, string Name)? Classify(SyntaxNode node, HashSet<string> userFunctions, bool slang, Func<ExpressionTypeBinder> binder, ConditionMap conditions)
    {
        switch (node)
        {
            case JumpStatementSyntax { Keyword.Text: "discard" }:
                return (Feature.Discard, "discard");

            case InvocationExpressionSyntax { TargetName: { } name } call when !userFunctions.Contains(name):
                if (name == "clip")
                {
                    return (Feature.Discard, "clip");
                }

                if (Derivatives.Contains(name))
                {
                    return (Feature.Derivative, name);
                }

                return !slang && ImplicitLodIntrinsics.Contains(name) && call.ArgumentExpressions.Count() == 2 ? (Feature.ImplicitLod, name) : null;

            case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access }
                when !slang && ImplicitLodMethods.Contains(access.Name)
                     && IsTexture(binder(), conditions, access):
                return (Feature.ImplicitLod, access.Name);

            default:
                return null;
        }
    }

    /// <summary>メソッドを呼ぶ値がテクスチャーか。</summary>
    /// <param name="binder">式の型を引く仕組み。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="access">メソッドを選ぶ <c>.</c> の式。</param>
    /// <returns>テクスチャーなら <see langword="true"/>。</returns>
    /// <remarks>
    /// 型が構成によって変わる値 (<c>#ifdef _A</c> で <c>Texture2D</c>、<c>#else</c> で <c>Texture2DArray</c> と宣言した変数) は、
    /// 構成ごとに型を求め、どれかの構成でテクスチャーになれば使用しているものとする。
    /// このルールは、条件の中の機能も構成の条件を添えずに報告するので、それと揃える。
    /// </remarks>
    private static bool IsTexture(ExpressionTypeBinder binder, ConditionMap conditions, MemberAccessExpressionSyntax access)
    {
        if (binder.GetEvaluatorFor(access.Target).Evaluate(access.Target) is { } receiver)
        {
            return receiver.StartsWith("Texture", StringComparison.Ordinal);
        }

        return binder.EnumerateAssumptions(access, access.Target, conditions)
            .Any(assumption => binder.GetEvaluatorFor(access, assumption, conditions).Evaluate(access.Target) is { } type
                               && type.StartsWith("Texture", StringComparison.Ordinal));
    }

    /// <summary>ステージの分かるエントリポイントと、ステージの名前 (<c>[shader("…")]</c> に書く名前。ピクセルシェーダーは pixel)。</summary>
    private static IEnumerable<(FunctionDeclarationSyntax Function, string Stage)> Entries(AnalyzedProgram program, ImmutableArray<FunctionDeclarationSyntax> functions)
    {
        HashSet<FunctionDeclarationSyntax> seen = new(ReferenceEqualityComparer.Instance);

        // レイトレーシングのステージ ([shader("closesthit")] など) は EntryFunctions が返さないので、属性から読む。
        foreach (FunctionDeclarationSyntax function in functions)
        {
            if (function.Attributes.FirstOrDefault(a => a.Name == "shader") is { ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal] }
                && literal.Text.Trim('"') is var name
                && name is "raygeneration" or "intersection" or "anyhit" or "closesthit" or "miss" or "callable"
                && seen.Add(function))
            {
                yield return (function, name);
            }
        }

        foreach ((FunctionDeclarationSyntax function, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
        {
            if (seen.Add(function))
            {
                yield return (function, stage switch
                {
                    HlslShaderStage.Vertex => "vertex",
                    HlslShaderStage.Pixel => "pixel",
                    HlslShaderStage.Compute => "compute",
                    HlslShaderStage.Geometry => "geometry",
                    HlslShaderStage.Hull => "hull",
                    HlslShaderStage.Domain => "domain",
                    HlslShaderStage.Mesh => "mesh",
                    _ => "amplification",
                });
            }
        }
    }

    /// <summary>HLSL: 使用した箇所に報告する。</summary>
    private static void ReportHlsl(
        SyntaxTreeAnalysisContext context,
        FunctionDeclarationSyntax entry,
        string stage,
        SyntaxNode node,
        (Feature Kind, string Name) feature,
        ImmutableArray<SystemValueCompiler> compilers,
        HashSet<Location> reported)
    {
        // 微分と LOD を指定しないサンプリングは、頂点・ジオメトリ・ハル・ドメインのシェーダーではどのコンパイラも誤りにする。
        // コンピュートシェーダーは FXC だけ (DXC はシェーダーモデル 6.6 から使用できる)。
        string[] rejecting = feature.Kind switch
        {
            Feature.Discard when stage != "pixel" => [.. compilers.Select(NameOf)],
            not Feature.Discard when stage is "vertex" or "geometry" or "hull" or "domain" => [.. compilers.Select(NameOf)],
            not Feature.Discard when stage == "compute" => [.. compilers.Where(c => c == SystemValueCompiler.Fxc).Select(NameOf)],
            _ => [],
        };

        if (rejecting.Length == 0 || Location(node) is not { } location || !reported.Add(location))
        {
            return;
        }

        string what = feature.Kind switch
        {
            Feature.Discard => $"{feature.Name} はピクセルシェーダーでしか使用できません",
            Feature.Derivative => $"{feature.Name} (微分) は{StageName(stage)}では使用できません",
            _ => $"{feature.Name} (LOD を指定しないサンプリング) は{StageName(stage)}では使用できません",
        };

        string fix = feature.Kind switch
        {
            Feature.ImplicitLod when feature.Name.StartsWith("tex", StringComparison.Ordinal) => $"LOD を指定する {feature.Name.Replace("bias", string.Empty, StringComparison.Ordinal).Replace("proj", string.Empty, StringComparison.Ordinal)}lod を使用してください。",
            Feature.ImplicitLod when feature.Name.StartsWith("SampleCmp", StringComparison.Ordinal) => "SampleCmpLevelZero を使用してください。",
            Feature.ImplicitLod when feature.Name.StartsWith("Calculate", StringComparison.Ordinal) => string.Empty,
            Feature.ImplicitLod => "LOD を指定する SampleLevel を使用してください。",
            _ => string.Empty,
        };

        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.StageRestrictedFeature, location,
            $"{what}。{StageName(stage)}のエントリポイント '{entry.Name}' から届きます ({string.Join("・", rejecting)} がコンパイルの誤りにします)。{fix}".TrimEnd()));
    }

    /// <summary>Slang: slangc と同じく、エントリポイントの名前に報告する。</summary>
    private static void ReportSlang(
        SyntaxTreeAnalysisContext context,
        FunctionDeclarationSyntax entry,
        string stage,
        FunctionDeclarationSyntax function,
        SyntaxNode node,
        (Feature Kind, string Name) feature,
        HashSet<Location> reported)
    {
        // discard と clip はフラグメントシェーダーだけ。微分は頂点・ジオメトリ・ハル・ドメインのシェーダーで誤り
        // (レイトレーシングとメッシュは slangc が通し、コンピュートは [numthreads] の大きさで決まる)。
        bool rejected = feature.Kind switch
        {
            Feature.Discard => stage != "pixel",
            Feature.Derivative => stage is "vertex" or "geometry" or "hull" or "domain",
            _ => false,
        };

        if (!rejected || entry.NameToken.GetLocation() is not { } location || !reported.Add(location))
        {
            return;
        }

        string where = ReferenceEquals(function, entry)
            ? $"{Line(node)} 行目"
            : $"'{function.Name}' の {Line(node)} 行目";

        string what = feature.Kind == Feature.Discard ? "フラグメントシェーダーでしか使用できない" : $"{StageName(stage)}では使用できない微分の";

        context.ReportDiagnostic(Diagnostic.Create(Slang.SlangRuleDescriptors.StageRestrictedFeature, location,
            $"{StageName(stage)}のエントリポイント '{entry.Name}' から、{what} {feature.Name} ({where}) に届きます。"));
    }

    private static Location? Location(SyntaxNode node) => node switch
    {
        JumpStatementSyntax jump => jump.Keyword.GetLocation(),
        ShaderSyntaxNode shader => shader.GetLocation(),
        _ => null,
    };

    private static int Line(SyntaxNode node) => Location(node) is { } location ? location.LineSpan.Start.Line + 1 : 0;

    private static string NameOf(SystemValueCompiler compiler) => compiler switch
    {
        SystemValueCompiler.Fxc => "FXC",
        SystemValueCompiler.Dxc => "DXC",
        _ => "slangc",
    };

    private static string StageName(string stage) => stage switch
    {
        "vertex" => "頂点シェーダー",
        "pixel" => "ピクセルシェーダー",
        "compute" => "コンピュートシェーダー",
        "geometry" => "ジオメトリシェーダー",
        "hull" => "ハルシェーダー",
        "domain" => "ドメインシェーダー",
        "mesh" => "メッシュシェーダー",
        "amplification" => "増幅シェーダー",
        _ => $"{stage} シェーダー",
    };
}
