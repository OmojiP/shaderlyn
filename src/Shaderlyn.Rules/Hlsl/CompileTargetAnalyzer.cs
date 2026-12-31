using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary>コードが届くコンパイル先 (API と、コンパイラと HLSL のバージョン) のうち、その構文や型を使えないものがあれば報告する (HL0003)。</summary>
/// <remarks>
/// パーサーは少なくとも一つのターゲットが受理する構文を解析する。
/// ここでは、条件からそのノードに到達する利用可能なターゲットだけを検査し、未対応の API を報告する。
/// 全ターゲットで未対応の構文はパーサーが報告済み。
/// </remarks>
internal sealed class CompileTargetAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [ShaderDescriptors.UnsupportedDeclaration];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 位置ごとに、使えないコンパイル先を集めてから 1 度だけ報告する。同じコードが構成ごとに何度も渡る。
        Dictionary<(string File, int Start), (ShaderSyntaxToken Token, string Construct, SortedSet<string> Subjects)> found = [];
        HashSet<AnalyzedProgram> programs = new(ReferenceEqualityComparer.Instance);

        // エントリ関数の uniform 引数は、そのコードブロックのエントリポイントで決まる。
        // 同じステージの単位でもエントリポイントは違うので、前のコードブロックの繰り返しも歩く。
        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes(includeRepeated: true))
        {
            programs.Add(program);

            // 1 つのノードに複数の構文が当てはまることがあるので (エントリ関数の uniform 引数と、uniform 修飾子)、コンパイル先ごとに使用できないものを選ぶ。
            Construct[] constructs =
            [
                .. new[] { DescribeVersionedSyntax(node, compilation.GetExpressionTypeBinder(program)), Describe(node, program), DescribeNestedAngles(node) }.OfType<Construct>(),
            ];

            if (constructs.Length == 0 || !compilation.IsReportable(node))
            {
                continue;
            }

            // 利用者が同じ名前の関数を定義していれば (float4 tex2D(LegacyTex tx, float2 uv))、DX9 の組み込み関数ではない。
            if (node is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var called } }
                && !compilation.GetFunctionDeclarations(called, program).IsEmpty)
            {
                continue;
            }

            // 型 (int64_t など) はパーサーが見ないので、コンパイラと HLSL のバージョンが 1 つだけでも見る。
            // コンパイル先が分からなければ (汎用の HLSL)、コンパイラと HLSL のバージョンを 1 つのコンパイル先として見る。
            IEnumerable<HlslCompileTarget> targets = !program.Tree.Hlsl().CompileTargets.IsDefaultOrEmpty
                ? CompileTargets.Reaching(compilation, node, program)
                : constructs.Any(c => c.CheckWithoutTargets)
                    ? program.Tree.Hlsl().Dialects.Select(d => new HlslCompileTarget(string.Empty, d))
                    : [];

            bool withoutTargets = program.Tree.Hlsl().CompileTargets.IsDefaultOrEmpty;

            foreach (HlslCompileTarget target in targets)
            {
                if (constructs.FirstOrDefault(c => (c.CheckWithoutTargets || !withoutTargets) && !c.IsAvailable(target.Dialect)) is not { } construct)
                {
                    continue;
                }

                Add(construct.Token, construct.Name, target);
            }
        }

        foreach (AnalyzedProgram program in programs)
        {
            foreach ((ShaderSyntaxToken token, HlslCompileTarget target) in FindAnnotations(compilation, program))
            {
                Add(token, "二重角括弧の属性 ([[…]])", target);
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

        void Add(ShaderSyntaxToken token, string name, HlslCompileTarget target)
        {
            (string File, int Start) position = (token.Source.FilePath, token.Span.Start);

            if (!found.TryGetValue(position, out var entry))
            {
                entry = (token, name, new SortedSet<string>(StringComparer.Ordinal));
                found[position] = entry;
            }

            entry.Subjects.Add(target.Subject);
        }
    }

    /// <summary>FXC が構文の誤りにする <c>[[vk::binding(1, 0)]]</c> などの属性と、そこに到達する FXC のコンパイル先を列挙する。</summary>
    /// <remarks>
    /// パーサーは属性を構文木に残さないため、トークンの並びから見つける。
    /// 属性だけを <c>#ifdef</c> で囲むことが多いので、条件は続く宣言ではなく、属性のトークンの範囲から求める。
    /// </remarks>
    private static IEnumerable<(ShaderSyntaxToken Token, HlslCompileTarget Target)> FindAnnotations(ShaderCompilation compilation, AnalyzedProgram program)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
        HlslLanguageOptions options = program.Tree.Hlsl();
        bool withoutTargets = options.CompileTargets.IsDefaultOrEmpty;

        if (!(withoutTargets ? options.Dialects : options.CompileTargets.Select(t => t.Dialect)).Any(d => d.Compiler == HlslCompiler.Fxc))
        {
            yield break;
        }

        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.OpenBracketToken || tokens[i + 1].Kind != ShaderSyntaxKind.OpenBracketToken || !compilation.IsReportable(tokens[i]))
            {
                continue;
            }

            SymbolCondition condition = program.AnalyzedCondition;

            foreach (ConditionalTokenRange range in program.Tree.PreprocessResult.ConditionalRegions)
            {
                if (range.Start <= i && i < range.Start + range.Length)
                {
                    condition = condition.And(range.Condition);
                }
            }

            // コンパイル先が不明な場合は、どの構成にも存在する属性だけを報告する。
            IEnumerable<HlslCompileTarget> targets = !withoutTargets ? CompileTargets.Reaching(compilation, condition, program)
                : condition.IsAlways ? options.Dialects.Select(d => new HlslCompileTarget(string.Empty, d))
                : [];

            foreach (HlslCompileTarget target in targets.Where(t => t.Dialect.Compiler == HlslCompiler.Fxc))
            {
                yield return (tokens[i], target);
            }
        }
    }

    /// <summary>コンパイラと HLSL のバージョンで使えるかが変わる構文と型を見分ける。</summary>
    /// <param name="node">ノード。</param>
    /// <param name="program">ノードが属する木。</param>
    /// <returns>見分けた構文。当てはまらなければ <see langword="null"/>。</returns>
    private static Construct? Describe(ShaderSyntaxNode node, AnalyzedProgram program) => node switch
    {
        StructDeclarationSyntax { NameToken: { } nested, Keyword: var keyword } structure when EnclosingDeclaration(structure) is StructDeclarationSyntax
            => new Construct(nested, $"構造体の中の、名前を付けた {keyword.Text}", static d => d.Compiler != HlslCompiler.Fxc) { CheckWithoutTargets = true },
        StructDeclarationSyntax { NameToken: null, Keyword: var keyword, Declarators.IsEmpty: true, AliasTokens.IsEmpty: true, Parent: not StructDeclarationSyntax } anonymous
            when !anonymous.Modifiers.Any(m => m.Text == "typedef")
            => new Construct(keyword, "構造体の外の、変数を宣言しない名前のない構造体", static d => d.Compiler is not (HlslCompiler.Fxc or HlslCompiler.Dxc)) { CheckWithoutTargets = true },
        StructDeclarationSyntax { NameToken: null, Keyword: var keyword, Declarators.IsEmpty: true, Parent: StructDeclarationSyntax }
            => new Construct(keyword, "構造体の中の、変数を宣言しない名前のない構造体", static d => d.Compiler != HlslCompiler.Fxc) { CheckWithoutTargets = true },
        ConstantBufferDeclarationSyntax buffer when EnclosingDeclaration(buffer) is StructDeclarationSyntax
            => new Construct(buffer.Keyword, "構造体の中の定数バッファ", static d => d.Compiler is not (HlslCompiler.Fxc or HlslCompiler.Dxc)) { CheckWithoutTargets = true },
        EnumDeclarationSyntax enumeration => new Construct(enumeration.NameToken ?? enumeration.Keyword, "enum", static d => d.Features.Enums),
        // HLSL 2017 以前では、固定幅の型の名前を typedef で定義できる。
        TypeSyntax type when program.Tree.Root.TypeAliases.ContainsKey(type.NameToken.Text) => null,
        TypeSyntax type => DescribeType(type, program.Tree.Hlsl().CompileTargets.IsDefaultOrEmpty) ?? DescribeDxcType(type, program),
        InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "noise" } target }
            => new Construct(target.Identifier, "組み込み関数 noise", static d => d.Compiler != HlslCompiler.Dxc) { CheckWithoutTargets = true },
        VariableDeclarationSyntax variable => DescribeInterfaceVariable(variable, program),
        InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var name } target } when LegacyTextureIntrinsics.Contains(name)
            => new Construct(target.Identifier, $"DX9 の組み込み関数 {name}", static d => d.AcceptsLegacySamplerSyntax) { CheckWithoutTargets = true },
        InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var name } target } when DxcIntrinsics.Contains(name) || name.StartsWith("__builtin_LinAlg_", StringComparison.Ordinal)
            => new Construct(target.Identifier, $"組み込み関数 {name}", static d => d.Compiler != HlslCompiler.Fxc) { CheckWithoutTargets = true },
        ParameterSyntax parameter when DescribeUniformParameter(parameter, program) is { } uniform => uniform,
        ParameterSyntax { IsAbsenceMarker: false, IsPack: false, NameToken: { } name } parameter when name.IsMissing || name.Text.Length == 0
            => new Construct(parameter.Type.NameToken, "名前を省略した仮引数", static d => d.Compiler != HlslCompiler.Fxc) { CheckWithoutTargets = true },
        ParameterSyntax { IsAbsenceMarker: true, Type.NameToken: { Text: not "void" } alias }
            => new Construct(alias, "void の別名を使用した、仮引数のない関数の宣言", static d => d.Compiler != HlslCompiler.Fxc) { CheckWithoutTargets = true },
        TypedefDeclarationSyntax typedef => DescribeFunctionAlias(typedef),
        IncompleteDeclarationSyntax { Tokens: [{ Text: "using" } keyword, ..] }
            => new Construct(keyword, "using", static d => d.Compiler != HlslCompiler.Fxc) { CheckWithoutTargets = true },
        IncompleteDeclarationSyntax { Tokens: [{ Text: "struct" or "class" or "interface" } keyword, { Kind: ShaderSyntaxKind.IdentifierToken }, { Kind: ShaderSyntaxKind.SemicolonToken }] }
            => new Construct(keyword, $"{keyword.Text} の前方宣言", static d => d.Compiler != HlslCompiler.Fxc) { CheckWithoutTargets = true },
        IncompleteDeclarationSyntax { Tokens: [{ Text: "_Static_assert" } keyword, ..] }
            => new Construct(keyword, "_Static_assert", static d => d.Compiler != HlslCompiler.Fxc) { CheckWithoutTargets = true },
        IncompleteDeclarationSyntax { Tokens: [{ Text: "static_assert" } keyword, ..] }
            => new Construct(keyword, "static_assert", static d => d.Compiler == HlslCompiler.Dxc && d.LanguageVersion >= HlslLanguageVersion.Hlsl202x) { CheckWithoutTargets = true },
        _ => null,
    };

    /// <summary>宣言を直接囲む宣言。変数と一緒に宣言した構造体では、その変数を囲む宣言。</summary>
    private static SyntaxNode? EnclosingDeclaration(ShaderSyntaxNode declaration)
        => declaration.Ancestors().FirstOrDefault(a => a is not (VariableDeclarationSyntax or TypeSyntax));

    /// <summary>関数の型と、関数ポインターの型の <c>typedef</c> を見分ける。</summary>
    private static Construct? DescribeFunctionAlias(TypedefDeclarationSyntax typedef)
    {
        int depth = 0;

        for (int i = 1; i < typedef.Tokens.Length; i++)
        {
            switch (typedef.Tokens[i].Kind)
            {
                case ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.OpenBraceToken:
                    depth++;
                    break;

                case ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.CloseBracketToken or ShaderSyntaxKind.CloseBraceToken:
                    depth--;
                    break;

                case ShaderSyntaxKind.OpenParenToken when depth == 0 && !typedef.Tokens[i - 1].Text.StartsWith("__", StringComparison.Ordinal):
                    return i + 1 < typedef.Tokens.Length && typedef.Tokens[i + 1].Kind == ShaderSyntaxKind.AsteriskToken
                        ? new Construct(typedef.Tokens[i], "関数ポインターの typedef", static _ => false) { CheckWithoutTargets = true }
                        : new Construct(typedef.Tokens[i], "関数の型の typedef", static d => d.Compiler != HlslCompiler.Fxc) { CheckWithoutTargets = true };
            }
        }

        return null;
    }

    private static bool Is202x(HlslDialect dialect) => dialect.Compiler == HlslCompiler.Dxc && dialect.LanguageVersion >= HlslLanguageVersion.Hlsl202x;

    /// <summary>HLSL 202x で追加された構文と取り除かれた構文、cbuffer の中の使用できない宣言、アクセス指定を見分ける。</summary>
    private static Construct? DescribeVersionedSyntax(ShaderSyntaxNode node, ExpressionTypeBinder binder)
    {
        return node switch
        {
            NamespaceDeclarationSyntax { Keyword.Kind: ShaderSyntaxKind.ColonColonToken } nested => new Construct(nested.Keyword, "入れ子の名前空間をまとめた宣言 (namespace A::B)", static d => d.Compiler == HlslCompiler.Fxc) { CheckWithoutTargets = true },
            DeclarationSyntax { Parent: ConstantBufferDeclarationSyntax } member when DescribeMember(member) is { } described => described,
            FunctionDeclarationSyntax { IsConstMethod: true } method => Added(method.NameToken, "const のメソッド"),
            FunctionDeclarationSyntax function => Modifier(function.ModifierTokens),
            VariableDeclarationSyntax variable => Modifier(variable.ModifierTokens.Concat(variable.Type.ModifierTokens)) ?? DescribeInitializer(variable, binder),
            ParameterSyntax parameter => Modifier(parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens)),
            TemplateDeclarationSyntax template when template.ParameterTokens.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.DotToken) is { } dots => Added(dots, "可変個の型引数 (typename... T)"),
            StructDeclarationSyntax { Keyword: { Text: "interface" } keyword } => Removed(keyword, "interface"),
            IncompleteDeclarationSyntax { Tokens: [{ Text: "technique" or "technique10" or "technique11" } keyword, ..] } => Removed(keyword, keyword.Text),
            IncompleteDeclarationSyntax { Tokens: [{ Text: "public" or "private" or "protected" } access, { Kind: ShaderSyntaxKind.ColonToken }, ..], Parent: StructDeclarationSyntax }
                => new Construct(access, $"アクセス指定 ({access.Text}:)", static _ => false) { CheckWithoutTargets = true },
            _ => null,
        };

        static Construct Added(ShaderSyntaxToken token, string name) => new(token, name, Is202x) { CheckWithoutTargets = true };

        static Construct Removed(ShaderSyntaxToken token, string name) => new(token, name, static d => !Is202x(d)) { CheckWithoutTargets = true };

        static Construct? Modifier(IEnumerable<ShaderSyntaxToken> modifiers)
            => modifiers.FirstOrDefault(m => m.Text is "mutable" or "shared" or "uniform") is not { } modifier ? null
                : modifier.Text == "mutable" ? Added(modifier, "mutable")
                : Removed(modifier, modifier.Text);

        static Construct? DescribeMember(DeclarationSyntax member) => member switch
        {
            TypedefDeclarationSyntax typedef => Unsupported(typedef.Tokens[0], "typedef"),
            EnumDeclarationSyntax enumeration => Unsupported(enumeration.Keyword, "enum"),
            TemplateDeclarationSyntax template => Unsupported(template.Keyword, "template"),
            IncompleteDeclarationSyntax { Tokens: [{ Text: "using" or "_Static_assert" or "static_assert" } keyword, ..] } => Unsupported(keyword, keyword.Text),
            NamespaceDeclarationSyntax space => Removed(space.Keyword, "cbuffer の中の namespace"),
            ConstantBufferDeclarationSyntax buffer => Removed(buffer.Keyword, $"cbuffer の中の {buffer.Keyword.Text}"),
            _ => null,
        };

        static Construct Unsupported(ShaderSyntaxToken token, string name) => new(token, $"cbuffer の中の {name}", static d => d.Compiler == HlslCompiler.Fxc) { CheckWithoutTargets = true };
    }

    /// <summary>HLSL 202x が誤りにする、定数バッファの変数 (static を付けていないグローバル変数を含む) の初期値を見分ける。</summary>
    private static Construct? DescribeInitializer(VariableDeclarationSyntax variable, ExpressionTypeBinder binder)
        => variable.Parent is CompilationUnitSyntax or NamespaceDeclarationSyntax or ConstantBufferDeclarationSyntax
           && !variable.HasModifier("static") && !variable.HasModifier("groupshared")
           && variable.Variables.FirstOrDefault(v => v.Initializer is not null) is { } initialized
           && (binder.TypeSystem.TryDescribeNumeric(variable.Type.Name, out _) || binder.IsStructType(variable.Type.Name))
            ? new Construct(initialized.NameToken, "定数バッファの変数の初期値", static d => !Is202x(d)) { CheckWithoutTargets = true }
            : null;

    /// <summary>入れ子の型引数を閉じる <c>&gt;&gt;</c> を見分ける。HLSL 202x より前の DXC と FXC では、<c>&gt; &gt;</c> と書く必要がある。</summary>
    private static Construct? DescribeNestedAngles(ShaderSyntaxNode node)
    {
        ShaderSyntaxToken? joined = node switch
        {
            TypeSyntax type => type.TemplateArguments.Append(type.CloseAngle).FirstOrDefault(IsJoined),
            InvocationExpressionSyntax { HasTypeArguments: true } call => call.TypeArgumentTokens.Append(call.CloseAngle).FirstOrDefault(IsJoined),
            _ => null,
        };

        return joined is null
            ? null
            : new Construct(joined, "型引数を閉じる '>>' ('> >' のように空白が必要)", static d => d.Compiler == HlslCompiler.Dxc && d.LanguageVersion >= HlslLanguageVersion.Hlsl202x) { CheckWithoutTargets = true };

        static bool IsJoined(ShaderSyntaxToken? token) => token?.Kind == ShaderSyntaxKind.GreaterThanGreaterThanToken;
    }

    /// <summary>FXC が宣言しない組み込み関数。FXC は、呼び出さない関数の中でも誤りにする (X3004)。</summary>
    private static readonly FrozenSet<string> DxcIntrinsics = new[]
    {
        "AcceptHitAndEndSearch", "AllocateRayQuery", "Barrier", "CallShader", "ClusterID", "CreateResourceFromHeap", "DebugBreak", "DispatchMesh",
        "DispatchRaysDimensions", "DispatchRaysIndex", "GeometryIndex", "GetAttributeAtVertex", "GetGroupWaveCount", "GetGroupWaveIndex",
        "GetRemainingRecursionLevels", "HitKind", "IgnoreHit", "InstanceID", "InstanceIndex", "InterlockedCompareExchangeFloatBitwise",
        "InterlockedCompareStoreFloatBitwise", "IsDebuggingEnabled", "IsHelperLane", "MaybeReorderThread", "ObjectRayDirection", "ObjectRayOrigin",
        "ObjectToWorld", "ObjectToWorld3x4", "ObjectToWorld4x3", "PrimitiveIndex", "QuadAll", "QuadAny", "QuadReadAcrossDiagonal", "QuadReadAcrossX",
        "QuadReadAcrossY", "QuadReadLaneAt", "RayFlags", "RayTCurrent", "RayTMin", "ReportHit", "SetMeshOutputCounts", "TraceRay",
        "TriangleObjectPositions", "WaveActiveAllEqual", "WaveActiveAllTrue", "WaveActiveAnyTrue", "WaveActiveBallot", "WaveActiveBitAnd",
        "WaveActiveBitOr", "WaveActiveBitXor", "WaveActiveCountBits", "WaveActiveMax", "WaveActiveMin", "WaveActiveProduct", "WaveActiveSum",
        "WaveGetLaneCount", "WaveGetLaneIndex", "WaveIsFirstLane", "WaveMatch", "WaveMultiPrefixBitAnd", "WaveMultiPrefixBitOr",
        "WaveMultiPrefixBitXor", "WaveMultiPrefixCountBits", "WaveMultiPrefixProduct", "WaveMultiPrefixSum", "WavePrefixCountBits",
        "WavePrefixProduct", "WavePrefixSum", "WaveReadLaneAt", "WaveReadLaneFirst", "WorldRayDirection", "WorldRayOrigin", "WorldToObject",
        "WorldToObject3x4", "WorldToObject4x3", "and", "asfloat16", "asint16", "asuint16", "dot2add", "dot4add_i8packed", "dot4add_u8packed",
        "isnormal", "or", "pack_clamp_s8", "pack_clamp_u8", "pack_s8", "pack_u8", "select", "unpack_s8s16", "unpack_s8s32", "unpack_u8u16",
        "unpack_u8u32",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>DX9 の書き方のテクスチャの組み込み関数。単体の DXC は知らない (<c>Unsupported intrinsic</c>)。</summary>
    private static readonly FrozenSet<string> LegacyTextureIntrinsics = new[]
    {
        "tex1D", "tex1Dbias", "tex1Dgrad", "tex1Dlod", "tex1Dproj",
        "tex2D", "tex2Dbias", "tex2Dgrad", "tex2Dlod", "tex2Dproj",
        "tex3D", "tex3Dbias", "tex3Dgrad", "tex3Dlod", "tex3Dproj",
        "texCUBE", "texCUBEbias", "texCUBEgrad", "texCUBElod", "texCUBEproj",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// エントリ関数の <c>uniform</c> 引数を見分ける。DXC はどの版でも拒む
    /// (<c>Semantic must be defined for all parameters of an entry function</c>)。FXC は通す。手元の DXC 1.8 と Unity で確かめた。
    /// </summary>
    /// <param name="parameter">仮引数。</param>
    /// <param name="program">仮引数が属する木。</param>
    /// <returns>見分けた構文。当てはまらなければ <see langword="null"/>。</returns>
    private static Construct? DescribeUniformParameter(ParameterSyntax parameter, AnalyzedProgram program)
    {
        if (!parameter.ModifierTokens.Any(t => t.Text == "uniform")
            || parameter.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is not { } function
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

    /// <summary>グローバルな interface 型の変数を見分ける。</summary>
    /// <param name="variable">変数の宣言。</param>
    /// <param name="program">宣言が属する木。</param>
    /// <returns>見分けた構文。当てはまらなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// FXC のシェーダーモデル 5 で動的リンクに使用できる構文。
    /// DXC は拒否する。
    /// シェーダーモデルはコンパイル単位のターゲットを優先し、Unity では <c>#pragma target</c> または既定の 3.5 を使用する。
    /// 特定できない場合は FXC での違反を報告しない。
    /// </remarks>
    private static Construct? DescribeInterfaceVariable(VariableDeclarationSyntax variable, AnalyzedProgram program)
    {
        if (variable.Parent is not (CompilationUnitSyntax or NamespaceDeclarationSyntax or ConstantBufferDeclarationSyntax)
            || variable.HasModifier("static")
            || !InterfaceNames(program).Contains(variable.Type.NameToken.Text))
        {
            return null;
        }

        int? shaderModel = HlslShaderModels.Of(program);

        return new Construct(
            variable.Type.NameToken,
            $"interface 型 {variable.Type.NameToken.Text} のグローバル変数",
            d => d.Compiler == HlslCompiler.Fxc && (shaderModel is null || shaderModel >= 50))
        {
            CheckWithoutTargets = true,
        };
    }

    /// <summary>木の中で宣言された interface の名前。</summary>
    /// <param name="program">木。</param>
    /// <returns>名前。</returns>
    private static HashSet<string> InterfaceNames(AnalyzedProgram program)
        => InterfaceCache.GetValue(program.Tree, static tree => [
            .. tree.Root.DescendantNodesAndSelf()
                .OfType<StructDeclarationSyntax>()
                .Where(s => s.Keyword.Text == "interface" && s.Name.Length > 0)
                .Select(s => s.Name),
        ]);

    /// <summary>木ごとの interface の名前。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderSyntaxTree, HashSet<string>> InterfaceCache = [];

    /// <summary>型名を見分ける (<c>int64_t</c>、<c>float32_t</c>、<c>float16_t3</c> など)。</summary>
    /// <param name="type">型。</param>
    /// <param name="mentionsOption">16 ビットの型を有効にするコンパイラの引数を添えるか。Unity では <c>#pragma</c> で有効にするので添えない。</param>
    /// <returns>見分けた型。当てはまらなければ <see langword="null"/>。</returns>
    private static Construct? DescribeType(TypeSyntax type, bool mentionsOption)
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
            "int64_t" or "uint64_t" => new Construct(token, $"型 {written}", static d => d.Features.Int64Types) { CheckWithoutTargets = true },
            "float64_t" or "float32_t" or "int32_t" or "uint32_t" => new Construct(token, $"型 {written}", static d => d.Features.ExplicitWidthTypes) { CheckWithoutTargets = true },
            "float16_t" or "int16_t" or "uint16_t" => new Construct(token, mentionsOption ? $"型 {written} (-enable-16bit-types が必要)" : $"型 {written}", static d => d.Features.SixteenBitTypes) { CheckWithoutTargets = true },
            _ => null,
        };
    }

    /// <summary>FXC が宣言しない型を見分ける。</summary>
    private static Construct? DescribeDxcType(TypeSyntax type, AnalyzedProgram program)
    {
        string name = type.QualifiedName;

        if (program.Structs.Any(s => s.Name == name))
        {
            return null;
        }

        // ConstantBuffer<T> と TextureBuffer<T> は、FXC のシェーダーモデル 5.1 で使用できる。
        bool isBufferView = name is "ConstantBuffer" or "TextureBuffer" && !type.TemplateArguments.IsDefaultOrEmpty && program.Unit.Target is { Major: < 6 } target && (target.Major < 5 || target.Minor < 1);

        return isBufferView || DxcTypes.Contains(name)
            ? new Construct(type.NameToken, isBufferView ? $"型 {name} (FXC ではシェーダーモデル 5.1 が必要)" : $"型 {name}", static d => d.Compiler != HlslCompiler.Fxc) { CheckWithoutTargets = true }
            : null;
    }

    private static readonly FrozenSet<string> DxcTypes = new[]
    {
        "FeedbackTexture2D", "FeedbackTexture2DArray", "dx::HitObject",
        "DispatchNodeInputRecord", "RWDispatchNodeInputRecord", "GroupNodeInputRecords", "RWGroupNodeInputRecords", "ThreadNodeInputRecord", "RWThreadNodeInputRecord",
        "NodeOutput", "NodeOutputArray", "ThreadNodeOutputRecords", "GroupNodeOutputRecords",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>ベクトルと行列の形 (<c>3</c> / <c>4x4</c>) を外す。</summary>
    /// <param name="name">型名。</param>
    /// <returns>スカラーの型名。</returns>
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

    /// <summary>見分けた構文。</summary>
    /// <param name="Token">報告する位置。</param>
    /// <param name="Name">文に入れる名前。</param>
    /// <param name="IsAvailable">コンパイラと HLSL のバージョンで使えるか。</param>
    private sealed record Construct(ShaderSyntaxToken Token, string Name, Func<HlslDialect, bool> IsAvailable)
    {
        /// <summary>コンパイル先が分からないとき (汎用の HLSL) にも、コンパイラと HLSL のバージョンで見るか。</summary>
        public bool CheckWithoutTargets { get; init; }
    }
}

/// <summary>ノードに届くコンパイル先を求める。</summary>
internal static class CompileTargets
{
    /// <summary>そのノードが、どの構成でどのコンパイル先に届くかを求める。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="node">ノード。</param>
    /// <param name="program">ノードが属する木。</param>
    /// <returns>届く、使えるコンパイル先。コンパイル先が分からなければ空。</returns>
    /// <remarks>ノードの出現条件と、コンパイル先の構成の条件が両立するなら届く。出現条件が分からなければ、木を解析した構成で決める。</remarks>
    public static IEnumerable<HlslCompileTarget> Reaching(ShaderCompilation compilation, ShaderSyntaxNode node, AnalyzedProgram program)
        => program.Tree.Hlsl().CompileTargets.IsDefaultOrEmpty ? [] : Reaching(compilation, compilation.GetEffectiveCondition(node, program), program);

    /// <summary>条件が成り立つ構成で到達するコンパイル先を求める。</summary>
    public static IEnumerable<HlslCompileTarget> Reaching(ShaderCompilation compilation, SymbolCondition condition, AnalyzedProgram program)
    {
        ImmutableArray<HlslCompileTarget> targets = program.Tree.Hlsl().CompileTargets;

        if (targets.IsDefaultOrEmpty)
        {
            yield break;
        }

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
