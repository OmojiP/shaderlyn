using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>メンバー参照が成り立っているかを検査する (CF0313 / CF0312)。</summary>
/// <remarks>
/// <para>
/// 2 つの検査は同じ場所を歩く。
/// 「そのメンバーがあるか」(CF0312) と
/// 「その構成にあるか」(CF0313) は、順に見なければならない。
/// 無いものを条件で語っても仕方がなく、
/// 条件付きであるものを「無い」と言ってもいけない。
/// </para>
/// <para>
/// そのシェーダー自身が書いた構造体と、成分の数が分かる数値型だけを見る。
/// 取り込んだヘッダの構造体を指摘しても直しようがなく、
/// テクスチャのメソッド呼び出しは形が違う。
/// </para>
/// </remarks>
internal sealed class MemberAccessAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesGlsl => true;

    /// <inheritdoc/>
    protected override bool AnalyzesGodot => true;



    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    protected override bool AnalyzesWgsl => true;

    /// <summary>成分名の組を、利用者に見せるときの呼び名。</summary>
    private static readonly FrozenDictionary<string, string> ComponentSetNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["xyzw"] = "位置",
        ["rgba"] = "色",
        ["stpq"] = "テクスチャ座標",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>スウィズルで取り出せる最大の成分数。</summary>
    private const int MaxSwizzleLength = 4;

    /// <summary>行列の成分の書き方を示す文言。</summary>
    private const string MatrixFormHint =
        "行列の成分は _m00 形式か _11 形式で書きます。混ぜて書くことはできません。";

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        HlslRuleDescriptors.StructMemberNotPresent,
        HlslRuleDescriptors.MemberNotFound,
    ];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ConditionMap condition = compilation.GetConditionMap();
        Dictionary<(int Start, string? Kernel), Dictionary<string, StructInfo>> structs = CollectStructs(compilation, condition);

        // 同じコードが Pass ごと・構成ごとに解析されるため、同じ位置を重ねて報告しない。
        // 構成の条件が付く報告 (CF0313) は、木をまたいで条件の和をとって 1 件にする (ConditionalReports)。
        ReportedLocations reported = new(compilation);
        ConditionalReports reports = new(compilation);

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is MemberAccessExpressionSyntax access)
            {
                ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

                // 名前空間と変数が同じ名前の場合、slangc は名前空間のメンバーも検索する。
                if (access.Target is IdentifierExpressionSyntax target && binder.NamesOfSeveralKinds.Contains(target.Name) && binder.ResolveName(target).Kind != DeclaredNameKind.Local)
                {
                    continue;
                }

                AnalyzeAccess(
                    context,
                    compilation,
                    condition,
                    structs.TryGetValue(program.BlockKey, out Dictionary<string, StructInfo>? own) ? own : [],
                    binder,
                    access,
                    program,
                    reported,
                    reports);
            }
        }

        foreach (Diagnostic diagnostic in reports.Build().Concat(reported.BuildConditional()))
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>HLSL の、構造体の名前を通した参照 (<c>S::x</c>) を検査する。テンプレートの構造体は、TemplateInstanceAnalyzer が検査する。</summary>
    private static void AnalyzeStaticMember(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        Dictionary<string, StructInfo> structs,
        ExpressionTypeBinder binder,
        MemberAccessExpressionSyntax access,
        AnalyzedProgram program,
        ReportedLocations reported)
    {
        if (binder.TypeSystem is not HlslTypeSystem
            || access.Target is not IdentifierExpressionSyntax { Name: { } written }
            || (structs.ContainsKey(written) ? written : program.Tree.Root.TypeAliases.GetValueOrDefault(written)) is not { } name
            || !structs.TryGetValue(name, out StructInfo structure)
            || FindMember(structs, structure, access.Name, depth: 0, includeMethods: true) != MemberLookup.Missing
            // 型と列挙子の宣言は、メンバーの表に含まれない。
            || compilation.Programs.Concat(compilation.SymbolVariants).Append(program).Any(p => p.Tree.Root.DescendantNodesAndSelf().Any(n => n switch
            {
                StructDeclarationSyntax declared => declared.Name == name && declared.Members.Any(m => m is EnumDeclarationSyntax { IsScoped: true } enumeration ? enumeration.Name == access.Name
                    : m is not (VariableDeclarationSyntax or FunctionDeclarationSyntax) && m.DescendantTokens().Any(t => t.Text == access.Name)),
                NamespaceDeclarationSyntax space => space.Name == name,
                _ => false,
            }))
            || access.GetLocation() is not { } location
            || !reported.Add(location))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.MemberNotFound,
            location,
            $"構造体 '{name}'",
            $"メンバー '{access.Name}' ",
            DescribeCandidates(AllMembers(structs, structure, includeMethods: true), "メンバー")));
    }

    /// <summary>メンバー参照 1 か所を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="condition">出現条件の索引。</param>
    /// <param name="structs">このシェーダーが書いた構造体のうち、参照と同じコードブロックのもの。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="access">検査する参照。</param>
    /// <param name="program">
    /// 参照のある木。既定の木なら解析した構成 (<see cref="AnalyzedProgram.AnalyzedCondition"/>) は「常に」で、構成ごとの型もそこでだけ求める。
    /// </param>
    /// <param name="reported">報告済みの位置。</param>
    /// <param name="reports">構成の条件が付く報告を集める先。</param>
    private static void AnalyzeAccess(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ConditionMap condition,
        Dictionary<string, StructInfo> structs,
        ExpressionTypeBinder binder,
        MemberAccessExpressionSyntax access,
        AnalyzedProgram program,
        ReportedLocations reported,
        ConditionalReports reports)
    {
        // メンバー名そのものが書かれたものでなければ見ない。
        // UNITY_SETUP_INSTANCE_ID(v) の v.instanceID は、v は書かれたものだが .instanceID はヘッダのマクロの本体である。
        if (!compilation.IsReportable(access) || !compilation.IsReportable(access.NameToken))
        {
            return;
        }

        // 名前の修飾 (Mode::A、名前空間の UnifiedRT::TraceRay)。enum の列挙子だけを見る (HLSL 2021)。
        if (access.DotToken.Kind == ShaderSyntaxKind.ColonColonToken)
        {
            if (access.Target is IdentifierExpressionSyntax { Name: var enumName }
                && binder.TryGetEnum(enumName, out EnumInfo? enumeration)
                && !enumeration.Members.Contains(access.Name)
                && access.GetLocation() is { } enumLocation
                && reported.Add(enumLocation))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    HlslRuleDescriptors.MemberNotFound,
                    enumLocation,
                    $"enum '{enumName}'",
                    $"列挙子 '{access.Name}' ",
                    DescribeCandidates(enumeration.Members, "列挙子")));
            }

            AnalyzeStaticMember(context, compilation, structs, binder, access, program, reported);

            return;
        }

        // メソッド呼び出しは形が違う。テクスチャの Sample などがこれに当たる。構造体のメソッドだけを見る。
        if (IsMethodCall(access))
        {
            AnalyzeMethodCall(context, compilation, structs, binder, access, reported);
            return;
        }

        // GLSL の配列の length を、括弧を付けずに書いたもの (glslang の「incomplete method syntax」)。
        if (binder.TypeSystem is GlslTypeSystem && access.Name == "length" && IsGlslArrayValue(binder, access.Target)
            && access.NameToken.GetLocation() is { } lengthLocation && reported.Add(lengthLocation))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                HlslRuleDescriptors.MemberNotFound,
                lengthLocation,
                "配列",
                "メンバー 'length' ",
                "length() と括弧を付けて呼んでください。"));
            return;
        }

        // GLSL の配列には、成分もメンバーも無い (glslang の「cannot apply to an array」)。
        if (binder.TypeSystem is GlslTypeSystem && access.Name != "length" && IsGlslArrayValue(binder, access.Target)
            && access.NameToken.GetLocation() is { } arrayLocation && reported.Add(arrayLocation))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                HlslRuleDescriptors.MemberNotFound,
                arrayLocation,
                "配列",
                $"メンバー '{access.Name}' ",
                "配列には成分もメンバーもありません。要素を [ ] で参照してから選んでください。"));
            return;
        }

        // 対象の型が分からないなら報告しない。
        // 分からないものを根拠に「メンバーが無い」と言ってはならない。
        // 構成によって型が変わる名前なら、構成ごとに型を求めて検査する。
        if (binder.GetEvaluatorFor(access).EvaluateReceiver(access.Target) is not { } typeName)
        {
            if (program.AnalyzedCondition.IsAlways)
            {
                AnalyzeSwizzleByAssumption(context, condition, binder, access, reported);
            }

            return;
        }

        if (structs.TryGetValue(typeName, out StructInfo structure))
        {
            // Slang の、メンバーが extension や property から来うる型は見ない (SlangOpenTypes)。
            if (compilation.IsSlang && SlangOpenTypes.Of(compilation).MayHaveMember(typeName, access.Name)
                && !Slang.SlangExtensionApplicability.CannotApply(compilation, binder, access))
            {
                return;
            }

            AnalyzeStructMember(context, structs, typeName, structure, access, program, reported, reports);
            return;
        }

        // レイトレーシングの組み込みの構造体。
        if (binder.TypeSystem is HlslTypeSystem && !binder.IsStructType(typeName) && HlslBuiltInStructs.FieldsOf(typeName) is { } builtIn)
        {
            if (!builtIn.ContainsKey(access.Name) && access.GetLocation() is { } builtInLocation && reported.Add(builtInLocation))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    HlslRuleDescriptors.MemberNotFound, builtInLocation, $"構造体 '{typeName}'", $"メンバー '{access.Name}' ", DescribeCandidates(builtIn.Keys.ToHashSet(StringComparer.Ordinal), "メンバー")));
            }

            return;
        }

        // GLSL のサンプラー・イメージなどにはメンバーも成分も無い (glslang の「does not apply to this type」)。
        // 関数の呼び出し (OpenGL の texture2D(…)) は、型の名前と同じでも値を返すので、変数だけを見る。
        if (binder.TypeSystem is GlslTypeSystem glslTypes
            && access.Target is IdentifierExpressionSyntax or ElementAccessExpressionSyntax or MemberAccessExpressionSyntax
            && Shaderlyn.Glsl.Parsing.GlslKeywords.IsBuiltInType(typeName)
            && typeName != "void"
            && !glslTypes.TryDescribeNumeric(typeName, out _)
            && (typeName.Contains("sampler", StringComparison.Ordinal) || typeName.Contains("image", StringComparison.Ordinal) || typeName.Contains("texture", StringComparison.Ordinal))
            && access.NameToken.GetLocation() is { } opaqueLocation
            && reported.Add(opaqueLocation))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                HlslRuleDescriptors.MemberNotFound,
                opaqueLocation,
                typeName,
                $"メンバー '{access.Name}' ",
                "サンプラーとイメージには、メンバーも成分もありません。"));
            return;
        }

        AnalyzeSwizzle(context, binder.TypeSystem, typeName, access, reported, copy: (program, condition));
    }

    /// <summary>構造体のメンバー参照を検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="structs">同じコードブロックの構造体。継承した基底を引く。</param>
    /// <param name="typeName">構造体の名前。</param>
    /// <param name="structure">構造体の情報。</param>
    /// <param name="access">検査する参照。</param>
    /// <param name="program">参照のある木。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <param name="reports">構成の条件が付く報告を集める先。</param>
    private static void AnalyzeStructMember(
        SyntaxTreeAnalysisContext context,
        Dictionary<string, StructInfo> structs,
        string typeName,
        StructInfo structure,
        MemberAccessExpressionSyntax access,
        AnalyzedProgram program,
        ReportedLocations reported,
        ConditionalReports reports)
    {
        if (access.GetLocation() is not { } location)
        {
            return;
        }

        // まず「そもそもあるか」。無いものを条件で語っても仕方がない。
        // 継承した基底 (struct D : B) のメンバーもある。基底を引けなければ「無い」とは言わない。
        switch (FindMember(structs, structure, access.Name, depth: 0))
        {
            case MemberLookup.Missing:
                if (reported.Add(location))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        HlslRuleDescriptors.MemberNotFound,
                        location,
                        $"構造体 '{typeName}'",
                        $"メンバー '{access.Name}' ",
                        DescribeCandidates(AllMembers(structs, structure), "メンバー")));
                }

                return;

            // 基底のメンバーの条件は見ない。
            case MemberLookup.Inherited or MemberLookup.Unknown:
                return;

            default:
                break;
        }

        // 次に「その構成にあるか」。条件が付いていないメンバーはどの構成にもある。
        if (!structure.Conditions.TryGetValue(access.Name, out SymbolCondition declared))
        {
            return;
        }

        if (declared.IsUnknown)
        {
            return;
        }

        // 参照する構成 (参照の条件 × 木の構成) のうち、メンバーが無い構成を報告する。
        // バリアントの木では、条件が付いていないことは「どの構成でも」を意味しない。その掛け方は ConditionalReports が行う。
        string name = access.Name;

        if (reports.Add(
                program,
                access,
                declared.Negate(),
                HlslRuleDescriptors.StructMemberNotPresent,
                location,
                typeName + "\u0001" + name,
                missing => [typeName, name, missing.IsAlways ? "どの構成でも" : $"構成：{missing} のとき"]))
        {
            // 同じ位置に、ほかの木から「そもそもメンバーが無い」(CF0312) を重ねない。
            reported.Add(location);
        }
    }

    /// <summary>構造体のメソッドの呼び出し (HLSL 2021 の <c>s.Get()</c>) で、そのメソッドがあるかを検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="structs">このシェーダーが書いた構造体のうち、参照と同じコードブロックのもの。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="access">呼び出しの対象の参照。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>フィールドと同じ名前なら報告しない (フィールドを呼ぶ誤りは扱わない)。基底を引けない構造体では「無い」とは言わない。</remarks>
    private static void AnalyzeMethodCall(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        Dictionary<string, StructInfo> structs,
        ExpressionTypeBinder binder,
        MemberAccessExpressionSyntax access,
        ReportedLocations reported)
    {
        if (binder.TypeSystem is GlslTypeSystem glsl && access.Name == "length")
        {
            AnalyzeGlslLength(context, glsl, binder, access, reported);
            return;
        }

        // GLSL のメソッドは length() だけである (glslang の「can't use function syntax on variable」)。変数の名前に付けたものだけを見る。
        if (binder.TypeSystem is GlslTypeSystem
            && access.Target is IdentifierExpressionSyntax target
            && binder.ResolveName(target).Candidates is { IsEmpty: false }
            && access.NameToken.GetLocation() is { } methodLocation
            && reported.Add(methodLocation))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                HlslRuleDescriptors.MemberNotFound,
                methodLocation,
                $"'{target.Name}'",
                $"メソッド '{access.Name}()' ",
                "GLSL の変数のメソッドは length() だけです。"));
            return;
        }

        if (access.DotToken.Kind != ShaderSyntaxKind.DotToken
            || binder.GetEvaluatorFor(access).EvaluateReceiver(access.Target) is not { } typeName
            || !structs.TryGetValue(typeName, out StructInfo structure)
            || (compilation.IsSlang && SlangOpenTypes.Of(compilation).MayHaveMember(typeName, access.Name)
                && !Slang.SlangExtensionApplicability.CannotApply(compilation, binder, access))
            || FindMember(structs, structure, access.Name, depth: 0, includeMethods: true) != MemberLookup.Missing
            || access.GetLocation() is not { } location
            || !reported.Add(location))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.MemberNotFound,
            location,
            $"構造体 '{typeName}'",
            $"メンバー '{access.Name}' ",
            DescribeCandidates(AllMembers(structs, structure, includeMethods: true), "メンバー")));
    }

    /// <summary>GLSL の <c>.length()</c> を、配列でもベクトルでも行列でもない値 (スカラー) に使っているかを検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="types">GLSL の型の仕組み。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="access">呼び出しの対象の参照 (<c>x.length</c>)。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// glslang は「'length' : does not operate on this type」にする (<c>bool b; b.length()</c>、<c>m43[3][1].length()</c>)。
    /// 対象は名前と、名前に添字を付けたものに限る。名前の候補がどれも配列でなく、添字の数が配列の次元以上で、型がスカラーと分かるときだけ報告する。
    /// </remarks>
    private static void AnalyzeGlslLength(
        SyntaxTreeAnalysisContext context,
        GlslTypeSystem types,
        ExpressionTypeBinder binder,
        MemberAccessExpressionSyntax access,
        ReportedLocations reported)
    {
        // length() は実引数を取らない (glslang の「method does not accept any arguments」)。
        if (access.Parent is InvocationExpressionSyntax invocation && invocation.ArgumentExpressions.Any())
        {
            if (access.NameToken.GetLocation() is { } argumentsLocation && reported.Add(argumentsLocation))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    HlslRuleDescriptors.MemberNotFound,
                    argumentsLocation,
                    "配列・ベクトル・行列",
                    "実引数を取る 'length(…)' ",
                    "length() には実引数を書けません。"));
            }

            return;
        }

        int indices = 0;
        ExpressionSyntax root = access.Target;

        while (root is ElementAccessExpressionSyntax element)
        {
            indices++;
            root = element.Target;
        }

        if (root is not IdentifierExpressionSyntax identifier
            || binder.ResolveName(identifier).Candidates is not { IsEmpty: false } candidates
            || candidates.Any(c => Math.Max(c.Type.ArrayDimensions, c.Type.IsArray ? 1 : 0) > indices)
            || binder.GetEvaluatorFor(access).Evaluate(access.Target) is not { } typeName
            || !types.TryDescribeNumeric(typeName, out ShaderNumericShape shape)
            || shape.Kind != ShaderNumericKind.Scalar
            || access.NameToken.GetLocation() is not { } location
            || !reported.Add(location))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.MemberNotFound,
            location,
            typeName,
            "メソッド 'length()' ",
            "length() は配列・ベクトル・行列にだけ使用できます。"));
    }

    /// <summary>型が構成によって変わる名前について、構成ごとに型を求めて成分の取り出しを検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="condition">出現条件の索引。</param>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="access">検査する参照。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <remarks>
    /// <code>
    /// #ifdef _A
    ///     float3 color = 1;
    /// #else
    ///     float4 color = 1;
    /// #endif
    /// #ifdef _B
    ///     color.w = 0.5;    // _A と _B のとき color は float3 なので .w は無い
    /// #endif
    /// </code>
    /// 構成ごとの型は、使う位置の条件と宣言の条件を掛け合わせて求める
    /// (<see cref="ExpressionTypeBinder.EnumerateAssumptions(ShaderSyntaxNode, ExpressionSyntax, ConditionMap)"/>)。
    /// 1 つの構成で誤りなら、その構成を添えて報告する。
    /// </remarks>
    private static void AnalyzeSwizzleByAssumption(
        SyntaxTreeAnalysisContext context,
        ConditionMap condition,
        ExpressionTypeBinder binder,
        MemberAccessExpressionSyntax access,
        ReportedLocations reported)
    {
        foreach (SymbolCondition assumption in binder.EnumerateAssumptions(access, access.Target, condition))
        {
            if (binder.GetEvaluatorFor(access, assumption, condition).Evaluate(access.Target) is not { } typeName)
            {
                continue;
            }

            string note = assumption.IsAlways
                ? string.Empty
                : $"構成：{assumption} のとき、この式は {typeName} です。";

            if (AnalyzeSwizzle(context, binder.TypeSystem, typeName, access, reported, note))
            {
                return;
            }
        }
    }

    /// <summary>数値型のスウィズルを検査する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="types">型の形を尋ねる先。</param>
    /// <param name="typeName">対象の型名。</param>
    /// <param name="access">検査する参照。</param>
    /// <param name="reported">報告済みの位置。</param>
    /// <param name="note">理由の前に添える文。構成ごとに型を求めた場合に、その構成を示す。</param>
    /// <param name="copy">
    /// 参照のある木と出現条件の索引。定義ごとに複製した文・関数の中の参照なら、複製の構成を添え、複製をまたいで条件の和をとる
    /// (複製はどれも同じ位置にある)。構成ごとに型を求めた場合は <see langword="null"/>。
    /// </param>
    /// <returns>報告したら <see langword="true"/>。</returns>
    /// <remarks>
    /// 行列には <c>_m00</c> 形式 (0 始まり) と <c>_11</c> 形式 (1 始まり) があり、
    /// 規則が違う。混ぜて書くこともできない。
    /// 成分名の組は言語の型システムから引く (GLSL は <c>stpq</c> も使える)。行列の書き方 (<c>_m00</c>) は HLSL のもので、GLSL の行列は添字 (<c>m[i]</c>) で参照する。
    /// </remarks>
    private static bool AnalyzeSwizzle(
        SyntaxTreeAnalysisContext context,
        ShaderTypeSystem types,
        string typeName,
        MemberAccessExpressionSyntax access,
        ReportedLocations reported,
        string note = "",
        (AnalyzedProgram Program, ConditionMap Conditions)? copy = null)
    {
        if (DescribeComponentError(types, typeName, access.Name) is not { } reason || access.GetLocation() is not { } location)
        {
            return false;
        }

        if (copy is { } where && where.Conditions.GetCopyCondition(access) is not null)
        {
            string member = $"成分 {access.Name} ";
            return reported.AddConditional(
                where.Program,
                access,
                SymbolCondition.Always,
                HlslRuleDescriptors.MemberNotFound,
                location,
                typeName + "\u0001" + member + "\u0001" + reason,
                when => [typeName, member, (when.IsAlways ? string.Empty : $"構成：{when} のとき、この式は {typeName} です。") + reason]);
        }

        if (!reported.Add(location))
        {
            return false;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            HlslRuleDescriptors.MemberNotFound, location, typeName, $"成分 {access.Name} ", note + reason));
        return true;
    }

    /// <summary>数値の型の成分の取り出しとして成り立たない理由。成り立つ場合と、数値の型でない場合は <see langword="null"/>。</summary>
    internal static string? DescribeComponentError(ShaderTypeSystem types, string typeName, string name)
        => !types.TryDescribeNumeric(typeName, out ShaderNumericShape shape) ? null
            : shape.Kind == ShaderNumericKind.Matrix ? DescribeMatrixSwizzleError(name, shape)
            : DescribeSwizzleError(types is SlangTypeSystem && name.All(c => "xyzwrgba".Contains(c, StringComparison.Ordinal))
                // slangc は、位置と色の名前を混ぜたスウィズルも受け付ける。
                ? string.Concat(name.Select(c => c switch { 'r' => 'x', 'g' => 'y', 'b' => 'z', 'a' => 'w', _ => c }))
                : name, shape.Columns, types.ComponentNameSets);

    /// <summary>行列の成分の取り出しとして成り立たない理由を返す。</summary>
    /// <param name="name">取り出そうとしている成分名。</param>
    /// <param name="shape">元の行列の形。</param>
    /// <returns>成り立たない理由。成り立つなら <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 行列には 2 通りの書き方がある。
    /// <c>_m00</c> 形式は 0 始まり、<c>_11</c> 形式は 1 始まりで、
    /// 混ぜて書くことはできない。
    /// </para>
    /// <para>
    /// 行列にはこれ以外のメンバーが無いので、
    /// どちらの形にも当てはまらない名前も誤りである。
    /// </para>
    /// </remarks>
    private static string? DescribeMatrixSwizzleError(string name, ShaderNumericShape shape)
    {
        bool zeroBased = name.StartsWith("_m", StringComparison.Ordinal);
        int stride = zeroBased ? 4 : 3;

        if (name.Length == 0 || name[0] != '_' || name.Length % stride != 0)
        {
            return MatrixFormHint;
        }

        int taken = name.Length / stride;

        if (taken > MaxSwizzleLength)
        {
            return $"一度に取り出せるのは {MaxSwizzleLength} 成分までです。";
        }

        for (int i = 0; i < taken; i++)
        {
            ReadOnlySpan<char> part = name.AsSpan(i * stride, stride);

            if (part[0] != '_'
                || (zeroBased && part[1] != 'm')
                || !TryReadIndex(part[stride - 2], zeroBased, out int row)
                || !TryReadIndex(part[stride - 1], zeroBased, out int column))
            {
                return MatrixFormHint;
            }

            if (row >= shape.Rows || column >= shape.Columns)
            {
                return $"この行列は {shape.Rows} 行 {shape.Columns} 列です。";
            }
        }

        return null;
    }

    /// <summary>行列の成分の添字を読む。</summary>
    /// <param name="digit">読む文字。</param>
    /// <param name="zeroBased">0 始まりの書き方かどうか。</param>
    /// <param name="index">読み取った添字。0 始まりに揃える。</param>
    /// <returns>読み取れたなら <see langword="true"/>。</returns>
    private static bool TryReadIndex(char digit, bool zeroBased, out int index)
    {
        index = 0;

        if (digit is < '0' or > '9')
        {
            return false;
        }

        int value = digit - '0';

        // 1 始まりの書き方に 0 は無い。それ以外は範囲の判定に任せる。
        // 「形が違う」より「この行列は 3 行 3 列です」のほうが直しやすい。
        if (!zeroBased && value == 0)
        {
            return false;
        }

        index = zeroBased ? value : value - 1;
        return true;
    }

    /// <summary>スウィズルとして成り立たない理由を返す。</summary>
    /// <param name="name">取り出そうとしている成分名。</param>
    /// <param name="components">元の型の成分数。</param>
    /// <param name="sets">言語の成分名の組 (HLSL なら <c>xyzw</c> と <c>rgba</c>、GLSL はそれに <c>stpq</c>)。1 つの参照では 1 つの組の文字だけを使える。</param>
    /// <returns>成り立たない理由。成り立つなら <see langword="null"/>。</returns>
    /// <remarks>スカラーとベクトルに、スウィズル以外のメンバーは無い。だからここでは「成り立たないものはすべて誤り」と言い切れる。規則の違う行列は、呼び出し元で除いてある。</remarks>
    private static string? DescribeSwizzleError(string name, int components, ImmutableArray<string> sets)
    {
        if (name.Length == 0)
        {
            return null;
        }

        if (name.Length > MaxSwizzleLength)
        {
            return $"一度に取り出せるのは {MaxSwizzleLength} 成分までです。";
        }

        string? set = sets.FirstOrDefault(s => name.All(c => s.Contains(c, StringComparison.Ordinal)));

        if (set is null)
        {
            // どれかの組の文字だけでできているなら、組を混ぜたということである。
            return name.All(c => sets.Any(s => s.Contains(c, StringComparison.Ordinal)))
                ? string.Join(" と ", sets.Select(s => $"{ComponentSetNames.GetValueOrDefault(s, s)} ({string.Join(", ", s.Select(c => c.ToString()))})"))
                  + " は混ぜられません。"
                : DescribeComponents(sets[0], components);
        }

        foreach (char component in name)
        {
            if (set.IndexOf(component, StringComparison.Ordinal) >= components)
            {
                return DescribeComponents(set, components);
            }
        }

        return null;
    }

    /// <summary>その型で使える成分名を並べた文字列を返す。</summary>
    /// <param name="set">成分名の並び。</param>
    /// <param name="components">成分数。</param>
    /// <returns>画面に出す文字列。</returns>
    private static string DescribeComponents(string set, int components)
        => $"使用できる成分は {string.Join(", ", set[..components].Select(c => c.ToString()))} です。";

    /// <summary>構造体にあるメンバーを並べた文字列を返す。</summary>
    /// <param name="members">メンバーの名前。</param>
    /// <returns>画面に出す文字列。</returns>
    /// <remarks>スペルミスのほとんどは、正しい名前を並べれば自分で気づける。多すぎる場合は並べない。読み手の助けにならない。</remarks>
    /// <param name="kind">何を並べるか (<c>メンバー</c> / <c>列挙子</c>)。</param>
    private static string DescribeCandidates(IReadOnlySet<string> members, string kind)
        => members.Count is 0 or > 12
            ? string.Empty
            : $"存在する{kind}は {string.Join(", ", members.Order(StringComparer.Ordinal))} です。";

    /// <summary>継承の深さの上限。循環した継承 (誤ったコード) で止まらなくならないようにする。</summary>
    private const int MaxInheritanceDepth = 8;

    /// <summary>メンバーを探した結果。</summary>
    private enum MemberLookup
    {
        /// <summary>その構造体自身にある。</summary>
        Own,

        /// <summary>継承した基底にある。</summary>
        Inherited,

        /// <summary>どこにも無い。基底もすべて引けた。</summary>
        Missing,

        /// <summary>基底を引けないので分からない。</summary>
        Unknown,
    }

    /// <summary>構造体と、その基底からメンバーを探す。</summary>
    /// <param name="structs">同じコードブロックの構造体。</param>
    /// <param name="structure">探し始める構造体。</param>
    /// <param name="name">メンバーの名前。</param>
    /// <param name="depth">継承をたどった深さ。</param>
    /// <param name="includeMethods">メソッドも探すかどうか。</param>
    /// <returns>探した結果。</returns>
    private static MemberLookup FindMember(
        Dictionary<string, StructInfo> structs,
        StructInfo structure,
        string name,
        int depth,
        bool includeMethods = false)
    {
        if (structure.Members.Contains(name) || (includeMethods && structure.Methods.Contains(name)))
        {
            return depth == 0 ? MemberLookup.Own : MemberLookup.Inherited;
        }

        foreach (string baseName in structure.Bases)
        {
            if (depth >= MaxInheritanceDepth || !structs.TryGetValue(baseName, out StructInfo baseInfo))
            {
                return MemberLookup.Unknown;
            }

            MemberLookup found = FindMember(structs, baseInfo, name, depth + 1, includeMethods);

            if (found != MemberLookup.Missing)
            {
                return found == MemberLookup.Unknown ? found : MemberLookup.Inherited;
            }
        }

        return MemberLookup.Missing;
    }

    /// <summary>構造体と、その基底のメンバーをすべて集める。</summary>
    /// <param name="structs">同じコードブロックの構造体。</param>
    /// <param name="structure">集め始める構造体。</param>
    /// <param name="includeMethods">メソッドも集めるかどうか。</param>
    /// <returns>メンバーの名前。</returns>
    private static HashSet<string> AllMembers(Dictionary<string, StructInfo> structs, StructInfo structure, bool includeMethods = false)
    {
        HashSet<string> members = new(structure.Members, StringComparer.Ordinal);

        if (includeMethods)
        {
            members.UnionWith(structure.Methods);
        }

        Queue<(StructInfo Info, int Depth)> pending = new([(structure, 0)]);

        while (pending.TryDequeue(out (StructInfo Info, int Depth) current))
        {
            foreach (string baseName in current.Info.Bases)
            {
                if (current.Depth < MaxInheritanceDepth && structs.TryGetValue(baseName, out StructInfo baseInfo))
                {
                    members.UnionWith(baseInfo.Members);

                    if (includeMethods)
                    {
                        members.UnionWith(baseInfo.Methods);
                    }

                    pending.Enqueue((baseInfo, current.Depth + 1));
                }
            }
        }

        return members;
    }

    /// <summary>GLSL の配列そのものの値 (添字を付けきっていない配列の名前) か。</summary>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="target">対象の式。</param>
    /// <returns>どの候補も配列で、添字の数が次元より少なければ <see langword="true"/>。</returns>
    private static bool IsGlslArrayValue(ExpressionTypeBinder binder, ExpressionSyntax target)
    {
        int indices = 0;

        while (target is ElementAccessExpressionSyntax element)
        {
            indices++;
            target = element.Target;
        }

        return target is IdentifierExpressionSyntax identifier
               && binder.ResolveName(identifier).Candidates is { IsEmpty: false } candidates
               && candidates.All(c => Math.Max(c.Type.ArrayDimensions, c.Type.IsArray ? 1 : 0) > indices);
    }

    /// <summary>メソッド呼び出しの対象かどうかを判定する。</summary>
    /// <param name="access">対象の参照。</param>
    /// <returns>メソッド呼び出しであれば <see langword="true"/>。</returns>
    private static bool IsMethodCall(MemberAccessExpressionSyntax access)
        => access.Parent is InvocationExpressionSyntax invocation
           && ReferenceEquals(invocation.Target, access);

    /// <summary>構造体 1 つ分の情報。</summary>
    /// <param name="Members">すべてのメンバーの名前。</param>
    /// <param name="Conditions">条件が付いたメンバーの、宣言がある条件。</param>
    /// <param name="Bases">継承した基底の名前。</param>
    /// <param name="Methods">メソッドの名前。</param>
    /// <param name="Unconditional">どれかの木で、条件の付かない宣言があったメンバーの名前。</param>
    private readonly record struct StructInfo(
        IReadOnlySet<string> Members,
        Dictionary<string, SymbolCondition> Conditions,
        HashSet<string> Bases,
        HashSet<string> Methods,
        HashSet<string> Unconditional);

    /// <summary>このシェーダーが書いた構造体を集める。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="condition">出現条件の索引。</param>
    /// <returns>コードブロックごとの、構造体の名前と、その情報。</returns>
    /// <remarks>
    /// <para>
    /// コードブロックごとに分けて集める (<see cref="AnalyzedProgram.BlockKey"/>)。
    /// 別の Pass に同じ名前の構造体があるのは普通である。
    /// 名前だけでまとめると、片方ではメンバーが <c>#if</c> の中、もう片方では常にある、という食い違いを
    /// 1 つの構造体の条件として取り違える (URP の Sprite-Lit-Default.shader の <c>Varyings</c>)。
    /// </para>
    /// <para>
    /// 条件が付いたメンバーだけを条件の表に入れる。
    /// 木のほとんどのメンバーは無条件であり、
    /// それを入れると表が膨らむだけで判定は 1 つも増えない。
    /// </para>
    /// </remarks>
    private static Dictionary<(int Start, string? Kernel), Dictionary<string, StructInfo>> CollectStructs(
        ShaderCompilation compilation,
        ConditionMap condition)
    {
        Dictionary<(int Start, string? Kernel), Dictionary<string, StructInfo>> blocks = [];

        foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            if (!blocks.TryGetValue(program.BlockKey, out Dictionary<string, StructInfo>? structs))
            {
                structs = new Dictionary<string, StructInfo>(StringComparer.Ordinal);
                blocks[program.BlockKey] = structs;
            }

            // template の構造体 (HLSL 2021) も、メンバーがあるかどうかは型引数によらない。
            IEnumerable<StructDeclarationSyntax> declared = program.Structs.Concat(
                ExpressionTypeBinder.TemplateStructsOf(program.Tree.Root.Declarations).Select(t => t.Structure));

            foreach (StructDeclarationSyntax structure in declared)
            {
                if (structure.Name.Length == 0 || !compilation.IsReportable(structure))
                {
                    continue;
                }

                if (!structs.TryGetValue(structure.Name, out StructInfo info))
                {
                    info = new StructInfo(
                        new HashSet<string>(StringComparer.Ordinal),
                        new Dictionary<string, SymbolCondition>(StringComparer.Ordinal),
                        new HashSet<string>(StringComparer.Ordinal),
                        new HashSet<string>(StringComparer.Ordinal),
                        new HashSet<string>(StringComparer.Ordinal));

                    structs[structure.Name] = info;
                }

                Absorb(info, structure, condition);
            }
        }

        return blocks;
    }

    /// <summary>構造体 1 つ分のメンバーを表へ足す。</summary>
    /// <param name="info">書き足す先。</param>
    /// <param name="structure">対象の構造体。</param>
    /// <param name="condition">出現条件の索引。</param>
    private static void Absorb(
        StructInfo info,
        StructDeclarationSyntax structure,
        ConditionMap condition)
    {
        if (structure.BaseTypeName is { } baseName)
        {
            info.Bases.Add(baseName);
        }

        // メソッド (template のメソッドを含む)。演算子は名前で呼ばないので含めない。
        foreach (DeclarationSyntax member in structure.Members)
        {
            if (member is FunctionDeclarationSyntax { IsOperator: false } method)
            {
                info.Methods.Add(method.Name);
            }
            else if (member is TemplateDeclarationSyntax { Declaration: FunctionDeclarationSyntax { IsOperator: false } generic })
            {
                info.Methods.Add(generic.Name);
            }

            // 中に宣言した構造体とその変数 (GLSL のディスクリプターヒープの中の名前の無いブロック)。
            else if (member is StructDeclarationSyntax nested)
            {
                foreach (VariableDeclaratorSyntax variable in nested.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>())
                {
                    ((HashSet<string>)info.Members).Add(variable.Name);
                    info.Unconditional.Add(variable.Name);
                }
            }
        }

        foreach (VariableDeclarationSyntax field in structure.Fields)
        {
            SymbolCondition declared = condition.GetCondition(field);

            foreach (VariableDeclaratorSyntax variable in field.Variables)
            {
                ((HashSet<string>)info.Members).Add(variable.Name);

                // 無条件で現れたなら、条件は付いていない。ほかの木で条件付きで現れても付けない。
                // 付けると、後から読んだ木の条件だけが残り、ほかの構成でメンバーが無いと報告していた
                // (Unreal の頂点ファクトリごとの木。LocalVertexFactory.ush の FVertexFactoryInput.Position)。
                // 構成ごとの木の構成を掛けて和をとると正確だが、木が多いと条件が膨らみ、その否定に時間がかかりすぎる。
                if (declared.IsAlways || info.Unconditional.Contains(variable.Name))
                {
                    info.Unconditional.Add(variable.Name);
                    info.Conditions.Remove(variable.Name);
                    continue;
                }

                // 条件が付いた宣言が複数あるなら、その和が宣言のある条件である。
                info.Conditions[variable.Name] =
                    info.Conditions.TryGetValue(variable.Name, out SymbolCondition existing)
                        ? existing.Or(declared)
                        : declared;
            }
        }
    }
}
