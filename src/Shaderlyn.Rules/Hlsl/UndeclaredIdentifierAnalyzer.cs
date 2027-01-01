using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Glsl.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>宣言されていない識別子の使用を報告する (CF0310)。</summary>
/// <remarks>
/// 未解決の取り込みがある場合は、依存先の宣言を確認できないため検査を省く。
/// 同じ使用位置が現れる全構文木で <see cref="ExpressionTypeBinder.ResolveName"/> が <see cref="DeclaredNameKind.NotFound"/> のときだけ報告する。
/// グローバル宣言とマクロは位置によらず宣言済みとして扱う。
/// </remarks>
internal sealed class UndeclaredIdentifierAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesGlsl => true;

    /// <inheritdoc/>
    protected override bool AnalyzesGodot => true;


    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    protected override bool AnalyzesWgsl => true;

    /// <summary>宣言なしで使える名前。</summary>
    /// <remarks>真偽値のリテラルは構文の上では識別子と同じ形をしている。</remarks>
    private static readonly string[] AlwaysAvailable = ["true", "false"];

    /// <summary>DXC が引数の式を評価する属性。ほかの属性の引数は、宣言のない名前でも誤りにしない。</summary>
    private static readonly HashSet<string> EvaluatedAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "numthreads", "wavesize", "domain", "maxvertexcount", "maxtessfactor", "rootsignature", "outputcontrolpoints", "instance", "patchconstantfunc", "partitioning", "outputtopology",
        "nodemaxrecursiondepth", "nodemaxdispatchgrid", "nodedispatchgrid", "nodelocalrootargumentstableindex", "nodeid", "nodeshareinputof", "maxrecords", "nodearraysize",
        "branch", "flatten", "call", "forcecase", "fastopt", "allow_uav_condition",
    };

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [HlslRuleDescriptors.UndeclaredIdentifier];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 取り込めなかったヘッダがあるなら、宣言を把握できていない。
        // GLSL の構文の誤りより前の位置は、そこまでの宣言で判断できる (ShaderCompilation.FirstBreakOffset)。
        // Slang の、構文の誤りを含む関数の外も同じ (ShaderCompilation.BrokenFunctionSpans)。
        if (!compilation.HasCompleteDependencies && !compilation.HasAnalyzableRegions)
        {
            return;
        }

        DeclaredNames declared = new(compilation);

        // 名前空間の修飾 (UnifiedRT::TraceRay の UnifiedRT) の位置。
        // 構文の形はメンバーアクセスと同じなので、左側は識別子の式として現れる。
        // 変数でも関数でもないため、宣言を探しても見つからない。
        HashSet<(string File, int Start)> qualifiers = [];

        // 同じ位置の使用を、木をまたいで集める (Uses)。位置はファイルごとに数えるので、ファイルの名前も鍵に入れる。
        // 入れずにいると、ヘッダの識別子と、解析しているファイルの同じ文字位置の別の識別子を 1 つの使用にまとめ、
        // 見えている名前を「宣言されていない」と報告していた (HDRP の SubpixelMorphologicalAntialiasing.hlsl)。
        Dictionary<(string File, int Start), Uses> uses = [];

        // GLSL の、使う位置より後ろにしか宣言の無い関数の外の名前。位置ごとに 1 度だけ報告する。
        Dictionary<(string File, int Start), (Location Location, string Name)> declaredLater = [];

        // GLSL の、どこにも宣言の無い型の名前。
        Dictionary<(string File, int Start), (Location Location, string Name, string Where)> undeclaredTypes = [];
        Dictionary<AnalyzedProgram, HashSet<string>> typeNames = [];
        Dictionary<AnalyzedProgram, Glsl.GlslExtensionTimeline> timelines = [];
        HashSet<string>? slangTypeNames = null;
        HashSet<string>? slangTokenNames = null;
        HlslDeclaredTypes hlslTypes = new(compilation);
        Dictionary<AnalyzedProgram, Dictionary<ShaderSyntaxToken, int>>? slangPositions = null;

        // 取り込んだヘッダのどれも定義していないマクロ。構文木は、代替の定義で展開して作っている。
        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (compilation.Environment is IHlslEnvironment environment && environment.KnowsAllMacros(program))
            {
                foreach (ShaderSyntaxToken token in program.Tree.PreprocessResult.FallbackMacroUses)
                {
                    if (compilation.IsReportable(token) && token.GetLocation() is { } macroLocation)
                    {
                        undeclaredTypes.TryAdd((macroLocation.FilePath, macroLocation.Span.Start), (macroLocation, token.Text, "どこにも"));
                    }
                }
            }
        }

        // 報告できるのは利用者が書いたコードだけである。
        // 展開後の木の大半はヘッダで、そこを歩いても 1 件も見つからない。
        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            // 行きがけ順なので、修飾は左側の識別子より先に現れる。
            if (node is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } access
                && access.Target.GetLocation() is { } qualifier)
            {
                qualifiers.Add((qualifier.FilePath, qualifier.Span.Start));

                if (program.Tree.Language is HlslLanguageOptions
                    && !compilation.IsSlang
                    && compilation.IsReportable(access.NameToken)
                    && compilation.HasCompleteDependenciesAt(access)
                    && hlslTypes.NamespacesOf(program).LacksMember(access)
                    && access.NameToken.GetLocation() is { } memberLocation)
                {
                    undeclaredTypes.TryAdd((memberLocation.FilePath, memberLocation.Span.Start), (memberLocation, access.Name, "この名前空間に"));
                }
                else if (program.Tree.Language is HlslLanguageOptions
                         && !compilation.IsSlang
                         && access.Target is IdentifierExpressionSyntax value
                         && compilation.IsReportable(value.Identifier)
                         && compilation.HasCompleteDependenciesAt(access)
                         && (hlslTypes.NamespacesOf(program).IsValueOnly(value) || hlslTypes.IsNestedElsewhere(program, value.Identifier, value)))
                {
                    undeclaredTypes.TryAdd((qualifier.FilePath, qualifier.Span.Start), (qualifier, value.Name, ":: の左に使用できる型か名前空間として"));
                }

                continue;
            }

            // GLSL の宣言の型 (vec5 color;)。組み込みの型でも、どこかで宣言した構造体とブロックの名前でもないものは、glslang が「undeclared identifier」にする。
            if (compilation.IsGlsl
                && node is TypeSyntax { Parent: VariableDeclarationSyntax or ParameterSyntax or FunctionDeclarationSyntax } type
                && (compilation.HasCompleteDependencies || compilation.IsBeforeFirstBreak(type))
                && compilation.IsReportable(type.NameToken)
                && (!Shaderlyn.Glsl.Parsing.GlslKeywords.IsBuiltInType(type.Name) || !IsTypeKeywordHere(timelines, program, type.NameToken))
                && type.Name is not ("void" or "struct" or "spirv_type")
                && !type.Name.StartsWith("gl_", StringComparison.Ordinal)
                && !TypeNamesOf(typeNames, program).Contains(type.Name)
                && type.NameToken.GetLocation() is { } typeLocation)
            {
                undeclaredTypes.TryAdd(
                    (typeLocation.FilePath, typeLocation.Span.Start),
                    (typeLocation, type.Name, Shaderlyn.Glsl.Parsing.GlslKeywords.IsBuiltInType(type.Name) ? "このバージョンと拡張では型として" : "どこにも"));
                continue;
            }

            // WGSL の宣言の型 (const a: Vec = 10;)。あらかじめ宣言された型でも、構造体と別名でもないものは、naga が「no definition in scope」にする。
            if (compilation.IsWgsl
                && node is TypeSyntax { Parent: VariableDeclarationSyntax or ParameterSyntax or FunctionDeclarationSyntax, NameToken.IsMissing: false } wgslType
                && compilation.IsReportable(wgslType.NameToken)
                && !compilation.TypeSystem.IsBuiltInTypeName(wgslType.Name)
                && !WgslTypeSystem.IsDeclarationKeyword(wgslType.Name)
                && wgslType.Name != "void"
                && !TypeNamesOf(typeNames, program).Contains(wgslType.NameToken.Text)
                && wgslType.NameToken.GetLocation() is { } wgslLocation)
            {
                undeclaredTypes.TryAdd((wgslLocation.FilePath, wgslLocation.Span.Start), (wgslLocation, wgslType.NameToken.Text, "どこにも"));
                continue;
            }

            if (node is TypeSyntax { QualifierTokens.IsDefaultOrEmpty: false } qualified && program.Tree.Language is HlslLanguageOptions)
            {
                if (hlslTypes.FindMissingQualified(program, qualified) is { } absent
                    && compilation.IsReportable(absent)
                    && compilation.HasCompleteDependenciesAt(node)
                    && absent.GetLocation() is { } absentLocation)
                {
                    undeclaredTypes.TryAdd((absentLocation.FilePath, absentLocation.Span.Start), (absentLocation, absent.Text, "どこにも"));
                }

                continue;
            }

            if (program.Tree.Language is HlslLanguageOptions && HlslTypeName(node) is { } hlslType)
            {
                if (compilation.IsReportable(hlslType)
                    && compilation.HasCompleteDependenciesAt(node)
                    && hlslTypes.DescribeMissing(program, hlslType, node) is { } missingType
                    && hlslType.GetLocation() is { } hlslLocation)
                {
                    undeclaredTypes.TryAdd((hlslLocation.FilePath, hlslLocation.Span.Start), (hlslLocation, hlslType.Text, missingType));
                }

                foreach (ShaderSyntaxToken used in HlslTemplateArgumentNames(node))
                {
                    if (compilation.IsReportable(used)
                        && (!compilation.AllDeclaredNames.Contains(used.Text) || hlslTypes.IsNestedElsewhere(program, used, node))
                        && !compilation.TypeSystem.IsKnownConstant(used.Text)
                        && compilation.HasCompleteDependenciesAt(node)
                        && hlslTypes.DescribeMissing(program, used, node) is { } missingArgument
                        && used.GetLocation() is { } usedLocation)
                    {
                        undeclaredTypes.TryAdd((usedLocation.FilePath, usedLocation.Span.Start), (usedLocation, used.Text, missingArgument));
                    }
                }

                continue;
            }

            // Slang の型の名前 (NotAType x;、struct S : INotExist)。組み込みの型でも、どこかで宣言した型 (取り込んだモジュールを含む) でも、
            // 読み飛ばした宣言の名前 (ジェネリックの仮引数・typealias・associatedtype) でもないものは、slangc が「undefined identifier」(E30015) にする。
            if (compilation.IsSlang
                && node is TypeSyntax { Parent: VariableDeclarationSyntax or ParameterSyntax or FunctionDeclarationSyntax or StructDeclarationSyntax, NameToken.IsMissing: false, QualifierTokens.IsEmpty: true, NestedTypeTokens.IsEmpty: true } slangType
                && compilation.IsReportable(slangType.NameToken)
                && compilation.HasCompleteDependenciesAt(slangType)
                && IsUndeclaredSlangType(compilation, program, slangType.NameToken.Text, ref slangTypeNames)
                && slangType.NameToken.GetLocation() is { } slangLocation)
            {
                undeclaredTypes.TryAdd((slangLocation.FilePath, slangLocation.Span.Start), (slangLocation, slangType.NameToken.Text, "どこにも"));
                continue;
            }

            // Slang の型引数 (StructuredBuffer<Foo>・f<Foo>(…)) と、typedef の元の型。
            if (compilation.IsSlang && compilation.HasCompleteDependenciesAt(node))
            {
                foreach (ShaderSyntaxToken used in SlangTypeArguments(node))
                {
                    if (compilation.IsReportable(used)
                        && !compilation.AllDeclaredNames.Contains(used.Text)
                        && !compilation.TypeSystem.IsKnownConstant(used.Text)
                        && IsUndeclaredSlangType(compilation, program, used.Text, ref slangTypeNames, ignoreUnanalyzed: node is GenericNameExpressionSyntax)
                        && (node is not GenericNameExpressionSyntax || !(slangTokenNames ??= SlangTokenDeclaredNames(compilation)).Contains(used.Text))
                        && used.GetLocation() is { } usedLocation)
                    {
                        undeclaredTypes.TryAdd((usedLocation.FilePath, usedLocation.Span.Start), (usedLocation, used.Text, "どこにも"));
                    }
                }
            }

            // Slang の関数の throws の型と、ジェネリックの制約 (<T : IFoo>・where T : IFoo) の型。構文木に残らないので、トークンの並びから読む。
            if (compilation.IsSlang
                && node is FunctionDeclarationSyntax slangFunction
                && compilation.HasCompleteDependenciesAt(slangFunction))
            {
                foreach (ShaderSyntaxToken constraint in SlangSignatureTypes(program, slangFunction, ref slangPositions))
                {
                    if (compilation.IsReportable(constraint)
                        && IsUndeclaredSlangType(compilation, program, constraint.Text, ref slangTypeNames, ignoreUnanalyzed: true)
                        && constraint.GetLocation() is { } constraintLocation)
                    {
                        undeclaredTypes.TryAdd((constraintLocation.FilePath, constraintLocation.Span.Start), (constraintLocation, constraint.Text, "どこにも"));
                    }
                }
            }

            if (node is AttributeSyntax attribute && !compilation.IsSlang && program.Tree.Language is HlslLanguageOptions attributed)
            {
                // 式の部分の名前だけを調べる (名前空間の修飾と、成分の名前を除く)。
                foreach (ShaderSyntaxToken used in attribute.ArgumentTokens.Where((t, i) => t.Kind == ShaderSyntaxKind.IdentifierToken
                    && (i == 0 || attribute.ArgumentTokens[i - 1].Kind is not (ShaderSyntaxKind.ColonColonToken or ShaderSyntaxKind.DotToken))
                    && (i == attribute.ArgumentTokens.Length - 1 || attribute.ArgumentTokens[i + 1].Kind != ShaderSyntaxKind.ColonColonToken)))
                {
                    if ((HlslCompilerSets.Of(attributed).HasFlag(HlslCompilerSet.Fxc) || EvaluatedAttributes.Contains(attribute.Name))
                        && !AlwaysAvailable.Contains(used.Text)
                        && compilation.IsReportable(used)
                        && compilation.HasCompleteDependenciesAt(attribute)
                        && !compilation.AllDeclaredNames.Contains(used.Text)
                        && !compilation.TypeSystem.IsKnownConstant(used.Text)
                        && !compilation.TypeSystem.IsKnownFunction(used.Text, program.Tree)
                        && !compilation.TypeSystem.IsBuiltInTypeName(used.Text)
                        && !compilation.UnanalyzedIdentifiers.Contains(used.Text)
                        && !compilation.Environment.IsDefinedByEngine(used.Text)
                        && used.GetLocation() is { } usedLocation)
                    {
                        undeclaredTypes.TryAdd((usedLocation.FilePath, usedLocation.Span.Start), (usedLocation, used.Text, "どこにも"));
                    }
                }

                continue;
            }

            if (node is VariableDeclaratorSyntax { IsArray: true } array && program.Tree.Language is HlslLanguageOptions && !compilation.IsSlang)
            {
                foreach (ShaderSyntaxToken length in array.AllArrayRanks.Where((t, i) => i == 0 || array.AllArrayRanks[i - 1].Kind != ShaderSyntaxKind.ColonColonToken))
                {
                    if (compilation.IsReportable(length)
                        && compilation.HasCompleteDependenciesAt(array)
                        && (hlslTypes.NamespacesOf(program).HidesLength(length, array) || hlslTypes.IsMemberElsewhere(program, length, array))
                        && length.GetLocation() is { } lengthLocation)
                    {
                        undeclaredTypes.TryAdd((lengthLocation.FilePath, lengthLocation.Span.Start), (lengthLocation, length.Text, "この位置から参照できる範囲に"));
                    }
                }

                continue;
            }

            if (node is IdentifierExpressionSyntax identifier)
            {
                if (program.Tree.Language is HlslLanguageOptions
                    && !compilation.IsSlang
                    && compilation.IsReportable(identifier)
                    && compilation.HasCompleteDependenciesAt(identifier)
                    && (hlslTypes.NamespacesOf(program).Hides(identifier) || hlslTypes.IsMemberElsewhere(program, identifier.Identifier, identifier))
                    && identifier.GetLocation() is { } hiddenLocation)
                {
                    undeclaredTypes.TryAdd((hiddenLocation.FilePath, hiddenLocation.Span.Start), (hiddenLocation, identifier.Name, "この位置から参照できる範囲に"));
                    continue;
                }

                AnalyzeIdentifier(compilation, program, declared, hlslTypes, identifier, qualifiers, uses);

                if ((compilation.IsGlsl || compilation.IsGodot) && FindDeclaredLater(compilation, program, identifier) is { } later)
                {
                    declaredLater.TryAdd((later.FilePath, later.Span.Start), (later, identifier.Name));
                }
            }
        }

        // using X; と using namespace X; の X が、ほかの場所に現れない名前の場合は、名前空間も宣言されていない。
        if (compilation.IsSlang && compilation.HasCompleteDependencies)
        {
            foreach (AnalyzedProgram program in compilation.Programs)
            {
                ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

                for (int i = 0; i + 2 < tokens.Length; i++)
                {
                    if ((tokens[i].Text == "using" || (tokens[i].Text == "namespace" && i > 0 && tokens[i - 1].Text == "using"))
                        && (i == 0 || tokens[i - 1].Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CloseBraceToken || tokens[i - 1].Text == "using")
                        && tokens[i + 1] is { Kind: ShaderSyntaxKind.IdentifierToken } space && tokens[i + 2].Kind == ShaderSyntaxKind.SemicolonToken
                        && compilation.IsReportable(space)
                        && !tokens.Where((t, k) => t.Text == space.Text && (k == 0 || !(tokens[k - 1].Text == "using" || (k > 1 && tokens[k - 2].Text == "using")))).Any()
                        && !compilation.TypeSystem.IsKnownConstant(space.Text) && !compilation.TypeSystem.IsKnownFunction(space.Text, program.Tree)
                        // 標準ライブラリの名前空間。
                        && space.Text is not ("vk" or "linalg")
                        && space.GetLocation() is { } spaceLocation)
                    {
                        undeclaredTypes.TryAdd((spaceLocation.FilePath, spaceLocation.Span.Start), (spaceLocation, space.Text, "どこにも"));
                    }
                }
            }
        }

        // typealias X = Foo; は構文木に残らないため、宣言の外側のトークンの並びから解析する。
        if (compilation.IsSlang && compilation.HasCompleteDependencies)
        {
            foreach (AnalyzedProgram program in compilation.Programs)
            {
                foreach (ShaderSyntaxToken aliased in SlangAliasedTypes(program.Tree.PreprocessResult.Tokens))
                {
                    if (compilation.IsReportable(aliased)
                        && IsUndeclaredSlangType(compilation, program, aliased.Text, ref slangTypeNames, ignoreUnanalyzed: true)
                        && !(slangTokenNames ??= SlangTokenDeclaredNames(compilation)).Contains(aliased.Text)
                        && aliased.GetLocation() is { } aliasedLocation)
                    {
                        undeclaredTypes.TryAdd((aliasedLocation.FilePath, aliasedLocation.Span.Start), (aliasedLocation, aliased.Text, "どこにも"));
                    }
                }
            }
        }

        foreach ((Location location, string name, string where) in undeclaredTypes.Values)
        {
            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.UndeclaredIdentifier, location, name, where));
        }

        foreach ((Location location, string name) in declaredLater.Values)
        {
            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.UndeclaredIdentifier, location, name, "この位置より前に"));
        }

        foreach (Uses use in uses.Values)
        {
            if (use.Missing(compilation) is { } missing)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    HlslRuleDescriptors.UndeclaredIdentifier,
                    use.Location,
                    use.Name,
                    missing.IsAlways ? "どこにも" : $" 構成：{missing} のとき"));
            }
        }
    }

    /// <summary>利用者が宣言したテンプレートの引数に、名前だけを書いたトークン。</summary>
    private static IEnumerable<ShaderSyntaxToken> HlslTemplateArgumentNames(ShaderSyntaxNode node)
        => node is TypeSyntax { QualifierTokens.IsDefaultOrEmpty: true, OpenAngle: not null } type && !HlslKeywords.IsKnownTypeName(type.NameToken.Text) && type.NameToken.Text is not ("vector" or "matrix" or "TextureBuffer")
            ? type.TemplateArguments.Where((t, i) => t.Kind == ShaderSyntaxKind.IdentifierToken && t.Text is not ("true" or "false")
                && (i == 0 || type.TemplateArguments[i - 1].Kind == ShaderSyntaxKind.CommaToken)
                && (i == type.TemplateArguments.Length - 1 || type.TemplateArguments[i + 1].Kind == ShaderSyntaxKind.CommaToken))
            : [];

    /// <summary>HLSL の型の構文か <c>typedef</c> から、宣言を確認する型の名前を取り出す。</summary>
    /// <returns><c>Buffer&lt;T&gt;</c> や <c>vector&lt;T, N&gt;</c> では、要素の型の名前。名前空間を指定した型の場合は <see langword="null"/>。</returns>
    private static ShaderSyntaxToken? HlslTypeName(ShaderSyntaxNode node)
    {
        switch (node)
        {
            // RayQuery<RAY_FLAG_NONE> の実引数は定数である。
            case TypeSyntax { QualifierTokens.IsDefaultOrEmpty: true, NameToken.Text: "RayQuery" } query:
                return query.NameToken;

            case TypeSyntax { QualifierTokens.IsDefaultOrEmpty: true } type:
                return HlslKeywords.IsKnownTypeName(type.NameToken.Text) || type.NameToken.Text is "vector" or "matrix" or "TextureBuffer"
                    ? type.TemplateArguments switch
                    {
                        { IsDefaultOrEmpty: true } => type.NameToken,
                        [{ } only] => only,
                        [{ } first, { Kind: ShaderSyntaxKind.CommaToken }, ..] => first,
                        _ => null,
                    }
                    : type.NameToken;

            case TypedefDeclarationSyntax typedef:
                return typedef.Tokens.SkipWhile(t => t.Text is "struct" or "class" || HlslKeywords.TypePrefixModifiers.Contains(t.Text)).Take(2).ToArray()
                    is [{ Kind: ShaderSyntaxKind.IdentifierToken } name, { Kind: ShaderSyntaxKind.IdentifierToken }] ? name : null;

            default:
                return null;
        }
    }

    /// <summary>
    /// 組み込みの型の名前が、その位置のバージョンと拡張で型のキーワードになるか (glslang の Scan.cpp)。
    /// <c>sampler2DMS</c> は 1.40 では名前で、型として書けば glslang は構文の誤りにする。予約語の誤りは構文の検査 (CF0001) が伝えるので、ここではキーワードとみなす。
    /// </summary>
    /// <param name="cache">木ごとの拡張の振る舞い。</param>
    /// <param name="program">型を使う木。</param>
    /// <param name="token">型の名前のトークン。</param>
    /// <returns>キーワードになるか、バージョンが分からなければ <see langword="true"/>。</returns>
    private static bool IsTypeKeywordHere(Dictionary<AnalyzedProgram, Glsl.GlslExtensionTimeline> cache, AnalyzedProgram program, ShaderSyntaxToken token)
    {
        if (program.Tree.Language is not Shaderlyn.Glsl.GlslLanguageOptions { Version: { } version } language)
        {
            return true;
        }

        if (!cache.TryGetValue(program, out Glsl.GlslExtensionTimeline? timeline))
        {
            timeline = cache[program] = new Glsl.GlslExtensionTimeline(program.Tree);
        }

        Shaderlyn.Glsl.Parsing.GlslWord word = new Shaderlyn.Glsl.Parsing.GlslWordRules(
            version, language.Profile == Shaderlyn.Glsl.GlslProfile.Es, language.Stage, language.Vulkan, extension => timeline.IsOn(extension, token)).Classify(token.Text);

        return word.Kind == Shaderlyn.Glsl.Parsing.GlslWordKind.Keyword || word.IsReservedError;
    }

    /// <summary>
    /// Slang の関数の、throws の型と、ジェネリックの制約の型の名前のトークン (<c>throws E</c> の E、<c>&lt;T : IFoo&gt;</c> と <c>where T : IFoo</c> の IFoo)。
    /// </summary>
    /// <remarks>
    /// 構文解析はこれらを解析を省略した宣言の名前に入れる (<see cref="ShaderCompilation.UnanalyzedIdentifiers"/>) ので、宣言されているかは読み飛ばした名前を除いて確かめる。
    /// 関数と、囲む型のジェネリックの仮引数の名前は除く。
    /// </remarks>
    private static IEnumerable<ShaderSyntaxToken> SlangSignatureTypes(AnalyzedProgram program, FunctionDeclarationSyntax function, ref Dictionary<AnalyzedProgram, Dictionary<ShaderSyntaxToken, int>>? positions)
    {
        positions ??= [];

        if (!positions.TryGetValue(program, out Dictionary<ShaderSyntaxToken, int>? index))
        {
            index = positions[program] = new Dictionary<ShaderSyntaxToken, int>(ReferenceEqualityComparer.Instance);
            ImmutableArray<ShaderSyntaxToken> all = program.Tree.PreprocessResult.Tokens;

            for (int i = 0; i < all.Length; i++)
            {
                index[all[i]] = i;
            }
        }

        ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
        HashSet<string> generic = [.. ParameterNames(function.GenericParameterTokens)];

        foreach (StructDeclarationSyntax owner in function.Ancestors().OfType<StructDeclarationSyntax>())
        {
            generic.UnionWith(ParameterNames(owner.GenericParameterTokens));
        }

        List<ShaderSyntaxToken> found = [];

        // <T : IFoo, let N : int> の : の後ろ (入れ子の < > の中は見ない)。関数の名前と ( の間のトークンを読む (__generic<…> は仮引数のトークンに残る)。
        ImmutableArray<ShaderSyntaxToken> parameters = function.GenericParameterTokens;

        if (parameters.IsDefaultOrEmpty && index.TryGetValue(function.NameToken, out int named) && index.TryGetValue(function.OpenParen, out int open) && named < open)
        {
            parameters = [.. parameters, .. tokens.Skip(named + 1).Take(open - named - 1)];
            generic.UnionWith(ParameterNames(parameters));
        }
        int depth = 0;

        for (int i = 0; i + 1 < parameters.Length; i++)
        {
            depth += parameters[i].Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, _ => 0 };

            if (depth <= 1 && parameters[i].Kind == ShaderSyntaxKind.ColonToken && parameters[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                && !(i + 2 < parameters.Length && parameters[i + 2].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken))
            {
                found.Add(parameters[i + 1]);
            }
        }

        // 仮引数の ) から本体の { (か ;) までの throws と where。
        if (index.TryGetValue(function.CloseParen, out int start))
        {
            bool constraint = false;

            for (int i = start + 1; i + 1 < tokens.Length && tokens[i].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken); i++)
            {
                bool next = tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                            && !(i + 2 < tokens.Length && tokens[i + 2].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken);

                if (tokens[i].Text == "where")
                {
                    constraint = true;

                    // where U : IFoo の U。
                    if (next && i + 2 < tokens.Length && tokens[i + 2].Kind == ShaderSyntaxKind.ColonToken)
                    {
                        found.Add(tokens[i + 1]);
                    }
                }
                else if (next && (tokens[i].Text == "throws" || (constraint && tokens[i].Kind == ShaderSyntaxKind.ColonToken)))
                {
                    found.Add(tokens[i + 1]);
                }
            }
        }

        return found.Where(t => !generic.Contains(t.Text));
    }

    /// <summary>ジェネリックの仮引数の並び (<c>&lt;T : IFoo, let N : int&gt;</c>) の、仮引数の名前 (T・N)。: の後ろの型の名前は含まない。</summary>
    private static IEnumerable<string> ParameterNames(ImmutableArray<ShaderSyntaxToken> parameters)
        => parameters.IsDefaultOrEmpty ? [] : parameters.Where((t, i) => t.Kind == ShaderSyntaxKind.IdentifierToken && t.Text is not ("let" or "each" or "typename")
                                                && (i == 0 || parameters[i - 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken || parameters[i - 1].Text is "let" or "each" or "typename")).Select(t => t.Text);

    /// <summary>Slang の型引数に、名前だけを書いたトークンと、typedef の元の型の名前のトークン。</summary>
    private static IEnumerable<ShaderSyntaxToken> SlangTypeArguments(ShaderSyntaxNode node)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = node switch
        {
            TypeSyntax type => type.TemplateArguments,
            InvocationExpressionSyntax { HasTypeArguments: true } call => call.TypeArgumentTokens,
            GenericNameExpressionSyntax generic => generic.TypeArguments,
            TypedefDeclarationSyntax typedef => typedef.Tokens,
            _ => [],
        };

        if (tokens.IsDefaultOrEmpty)
        {
            return [];
        }

        bool isTypedef = node is TypedefDeclarationSyntax;
        return tokens.Where((_, i) => isTypedef
            ? IsTypeArgument(tokens, i) || (i == 0 && tokens is [{ Kind: ShaderSyntaxKind.IdentifierToken, Text: not ("const" or "row_major" or "column_major" or "unsigned" or "signed" or "precise" or "volatile") }, { Kind: ShaderSyntaxKind.IdentifierToken }, ..])
            : IsTypeArgument(tokens, i));
    }

    /// <summary>構文木に残らない Slang の宣言の名前 (typealias・associatedtype など) と、ジェネリックの仮引数の名前。</summary>
    /// <remarks>宣言と使用を区別できない <c>&lt;</c> の並びの名前は、宣言したものとして扱う。</remarks>
    internal static HashSet<string> SlangTokenDeclaredNames(ShaderCompilation compilation)
    {
        HashSet<string> names = new(StringComparer.Ordinal);

        foreach (AnalyzedProgram tree in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            ImmutableArray<ShaderSyntaxToken> tokens = tree.Tree.PreprocessResult.Tokens;

            for (int i = 1; i < tokens.Length; i++)
            {
                if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken
                    && tokens[i - 1].Text is "typealias" or "associatedtype" or "type_param" or "typename" or "struct" or "class" or "interface" or "enum" or "let" or "each")
                {
                    names.Add(tokens[i].Text);
                }

                if (tokens[i].Kind != ShaderSyntaxKind.LessThanToken
                    || !(tokens[i - 1].Text is "extension" or "__extension" or "__generic" or "__init" or "__subscript"
                         || (i >= 2 && tokens[i - 2].Text is not ("return" or "else" or "case")
                             && tokens[i - 2].Kind is not (ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.SemicolonToken
                                 or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.ColonToken or ShaderSyntaxKind.PlusToken))))
                {
                    continue;
                }

                int depth = 0;

                for (int k = i; k < tokens.Length && k < i + 64; k++)
                {
                    depth += tokens[k].Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, ShaderSyntaxKind.GreaterThanGreaterThanToken => -2, _ => 0 };

                    if (tokens[k].Kind == ShaderSyntaxKind.IdentifierToken)
                    {
                        names.Add(tokens[k].Text);
                    }

                    if (depth <= 0)
                    {
                        break;
                    }
                }
            }
        }

        return names;
    }

    /// <summary>宣言の外側の <c>typealias X = Foo;</c> の、元の型の名前のトークン。</summary>
    private static IEnumerable<ShaderSyntaxToken> SlangAliasedTypes(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int depth = 0;

        for (int i = 0; i + 4 < tokens.Length; i++)
        {
            depth += tokens[i].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

            if (depth == 0 && tokens[i].Text == "typealias" && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken && tokens[i + 2].Kind == ShaderSyntaxKind.EqualsToken
                && tokens[i + 3].Kind == ShaderSyntaxKind.IdentifierToken && tokens[i + 4].Kind == ShaderSyntaxKind.SemicolonToken)
            {
                yield return tokens[i + 3];
            }
        }
    }

    /// <summary>型引数の全体が 1 つの名前か、型引数を持つ型の名前か。</summary>
    private static bool IsTypeArgument(ImmutableArray<ShaderSyntaxToken> tokens, int index)
        => tokens[index].Kind == ShaderSyntaxKind.IdentifierToken
           && tokens[index].Text is not ("true" or "false" or "none" or "nullptr")
           && (index == 0 ? tokens.Length == 1 || tokens[1].Kind is ShaderSyntaxKind.CommaToken : tokens[index - 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken)
           && (index + 1 == tokens.Length || tokens[index + 1].Kind is ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken);

    /// <summary>Slang の型の名前が、どこにも宣言されていないか。</summary>
    /// <param name="compilation">対象のモデル。</param>
    /// <param name="program">型を使う木。</param>
    /// <param name="name">型の名前。</param>
    /// <param name="cache">モデルの中で宣言した名前 (初めて使うときに集める)。</param>
    /// <param name="ignoreUnanalyzed">解析を省略した宣言の名前を、宣言として数えないか (読み飛ばした位置そのものの型を確かめるとき)。</param>
    /// <returns>宣言されていなければ <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 名前は範囲を見ずに、モデルのどの木 (構成の木と、取り込んだモジュール) のどこかで宣言されていればよいとする。
    /// 名前空間の中の型、構造体の中の型、ジェネリックの仮引数も、名前が同じならどこからでも見えるとみなす (見落としの側に倒す)。
    /// </para>
    /// <para>
    /// 構文木に残らない宣言 (ジェネリックの仮引数・typealias・associatedtype・extension・GLSL の書き方のブロック) の名前は、
    /// 解析を省略した宣言の名前 (<see cref="ShaderCompilation.UnanalyzedIdentifiers"/>) から足す。マクロの名前も足す。
    /// </para>
    /// </remarks>
    private static bool IsUndeclaredSlangType(ShaderCompilation compilation, AnalyzedProgram program, string name, ref HashSet<string>? cache, bool ignoreUnanalyzed = false)
    {
        // 型を書かない let / var と functype は、キーワードを型の名前にしている (SlangParser)。This は型の中の自分の型。
        // __ で始まる名前は、コンパイラの組み込み (__first(T) など)。
        if (name is "let" or "var" or "functype" or "void" or "This"
            || name.StartsWith("__", StringComparison.Ordinal)
            || compilation.TypeSystem.ForTree(program.Tree).IsBuiltInTypeName(name)
            || program.Tree.Root.TypeAliases.ContainsKey(name)
            || (!ignoreUnanalyzed && compilation.UnanalyzedIdentifiers.Contains(name))
            || compilation.Environment.IsDefinedByEngine(name))
        {
            return false;
        }

        if (cache is null)
        {
            cache = new HashSet<string>(StringComparer.Ordinal);

            foreach (AnalyzedProgram tree in compilation.Programs.Concat(compilation.SymbolVariants))
            {
                cache.UnionWith(tree.Tree.PreprocessResult.Macros.Keys);

                foreach (ShaderSyntaxNode node in tree.Tree.Root.DescendantNodesAndSelf())
                {
                    switch (node)
                    {
                        case StructDeclarationSyntax { NameToken: { } structName }:
                            cache.Add(structName.Text);
                            break;

                        case EnumDeclarationSyntax enumeration:
                            cache.UnionWith(ShaderCompilation.DeclaredNamesOf(enumeration));
                            break;

                        case TypedefDeclarationSyntax typedef:
                            // typedef Foo X; の Foo は宣言ではない。
                            cache.UnionWith(typedef.Tokens.Skip(typedef.Tokens is [{ Kind: ShaderSyntaxKind.IdentifierToken }, { Kind: ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.LessThanToken }, ..] ? 1 : 0)
                                .Where((t, i) => t.Kind == ShaderSyntaxKind.IdentifierToken && !IsTypeArgument(typedef.Tokens, typedef.Tokens.IndexOf(t))).Select(t => t.Text));
                            break;

                        case TemplateDeclarationSyntax template:
                            cache.UnionWith(template.ParameterNames);
                            break;

                        case NamespaceDeclarationSyntax { NameToken: { } namespaceName }:
                            cache.Add(namespaceName.Text);
                            break;

                        case ConstantBufferDeclarationSyntax { NameToken: { } bufferName }:
                            cache.Add(bufferName.Text);
                            break;

                        // typealias X = Foo; の Foo は宣言ではない。
                        case IncompleteDeclarationSyntax { Tokens: [{ Text: "typealias" }, { } aliasName, { Kind: ShaderSyntaxKind.EqualsToken }, ..] }:
                            cache.Add(aliasName.Text);
                            break;

                        case IncompleteDeclarationSyntax incomplete:
                            cache.UnionWith(SlangOpenTypes.OutsideFunctionBodies(incomplete).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text));
                            break;

                        default:
                            break;
                    }
                }
            }
        }

        return !cache.Contains(name);
    }

    /// <summary>GLSL の木で宣言した型の名前 (構造体、ブロック、buffer_reference の前方宣言の名前)。取り込んだヘッダも含む。</summary>
    /// <param name="cache">木ごとに求めた結果。</param>
    /// <param name="program">型を使う木。</param>
    /// <returns>名前の集まり。</returns>
    private static HashSet<string> TypeNamesOf(Dictionary<AnalyzedProgram, HashSet<string>> cache, AnalyzedProgram program)
    {
        if (!cache.TryGetValue(program, out HashSet<string>? names))
        {
            names = cache[program] = new HashSet<string>(StringComparer.Ordinal);

            foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case StructDeclarationSyntax { NameToken: { } name }:
                        names.Add(name.Text);
                        break;

                    case InterfaceBlockDeclarationSyntax block:
                        names.Add(block.Name);
                        break;

                    // WGSL の別名 (alias A = T;)。
                    case TypedefDeclarationSyntax { Keyword.Text: "alias", Tokens: [{ } alias, ..] }:
                        names.Add(alias.Text);
                        break;

                    case IncompleteDeclarationSyntax incomplete:
                        names.UnionWith(incomplete.Tokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text));
                        break;

                    default:
                        break;
                }
            }
        }

        return names;
    }

    /// <summary>GLSL で、関数の外の名前を、その宣言より前で使っているかを調べる。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">識別子がある木。</param>
    /// <param name="identifier">検査する識別子。</param>
    /// <returns>そうなら識別子の位置。そうでなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// GLSL では、関数の外の変数も、使う位置より前に宣言しなければならない (glslang は前から順に読み、まだ宣言していない名前を
    /// 「undeclared identifier」にする)。名前の解決は位置を見ずに関数の外の宣言を引くので、ここで位置を比べる。
    /// </para>
    /// <para>
    /// 名前が関数の外の宣言 (変数、ブロックのメンバー、ブロックのインスタンス) を指し、その候補がどれも、同じファイルの使う位置より後ろにあるときだけ報告する。
    /// 別のファイル (取り込んだヘッダ) にある宣言は、前後を比べられないので見ない。
    /// </para>
    /// </remarks>
    private static Location? FindDeclaredLater(ShaderCompilation compilation, AnalyzedProgram program, IdentifierExpressionSyntax identifier)
    {
        bool isCall = identifier.Parent is InvocationExpressionSyntax call && ReferenceEquals(call.Target, identifier);

        // Godot には関数の前方宣言が無いので、後ろで定義した関数は呼べない (「No matching function found」)。GLSL は前方宣言で呼べる。
        if (isCall && compilation.IsGodot)
        {
            ImmutableArray<FunctionDeclarationSyntax> declarations = compilation.GetFunctionDeclarations(identifier.Name, program);

            return !declarations.IsEmpty
                   && compilation.IsReportable(identifier)
                   && declarations.All(d => d.NameToken is { } name
                                            && ReferenceEquals(name.Source, identifier.Identifier.Source)
                                            && name.Span.Start > identifier.Identifier.Span.Start)
                ? identifier.GetLocation()
                : null;
        }

        // 組み込みの変数 (gl_ClipDistance など) は、後ろで宣言し直していても、その前から使える。
        if (isCall
            || identifier.Name.StartsWith("gl_", StringComparison.Ordinal)
            || !compilation.IsReportable(identifier)
            || !compilation.HasCompleteDependenciesAt(identifier)
            || identifier.GetLocation() is not { } location)
        {
            return null;
        }

        NameResolution resolution = compilation.GetExpressionTypeBinder(program).ResolveName(identifier);

        if (resolution.Kind != DeclaredNameKind.Global || resolution.Candidates.IsEmpty)
        {
            return null;
        }

        foreach (DeclaredName candidate in resolution.Candidates)
        {
            if (candidate.Declarator.FirstToken is not { } first
                || !ReferenceEquals(first.Source, identifier.Identifier.Source)
                || first.Span.Start < identifier.Identifier.Span.Start)
            {
                return null;
            }
        }

        return location;
    }

    /// <summary>型引数を書いた組み込みの型の値の作成 (<c>vector&lt;float, 2&gt;(x, y)</c>、<c>matrix&lt;T, 2, 2&gt;(…)</c>、<c>RayQuery&lt;RAY_FLAG_FORCE_OPAQUE&gt;()</c>) の型の名前か。</summary>
    /// <param name="identifier">識別子。</param>
    /// <returns>そうなら <see langword="true"/>。</returns>
    private static bool IsBuiltInTemplateConstruction(IdentifierExpressionSyntax identifier)
        => identifier.Name is "vector" or "matrix" or "RayQuery"
           && identifier.Parent is InvocationExpressionSyntax { OpenAngle: not null } invocation
           && ReferenceEquals(invocation.Target, identifier);

    /// <summary>識別子を囲んでいる関数の名前。関数の外なら <see langword="null"/>。</summary>
    /// <param name="node">識別子。</param>
    /// <returns>関数の名前。</returns>
    /// <remarks>Godot の組み込みの変数は、囲んでいる関数 (ステージ関数か、利用者の関数か) で使えるものが変わる。</remarks>
    private static string? EnclosingFunctionName(ShaderSyntaxNode node)
    {
        for (Core.Syntax.SyntaxNode? current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is FunctionDeclarationSyntax function)
            {
                return function.Name;
            }
        }

        return null;
    }

    /// <summary>識別子 1 つを、それがある木で見えるかどうかとともに覚える。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">識別子がある木。</param>
    /// <param name="declared">宣言されている名前。</param>
    /// <param name="hlslTypes">HLSL の型と名前空間の宣言。</param>
    /// <param name="identifier">検査する識別子。</param>
    /// <param name="qualifiers">名前空間の修飾として現れた識別子の位置。</param>
    /// <param name="uses">位置ごとの、木ごとの使用。</param>
    private static void AnalyzeIdentifier(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        DeclaredNames declared,
        HlslDeclaredTypes hlslTypes,
        IdentifierExpressionSyntax identifier,
        HashSet<(string File, int Start)> qualifiers,
        Dictionary<(string File, int Start), Uses> uses)
    {
        // 括弧を付けて呼んだ関数形式マクロの名前が木に残っていれば、その構成ではそのマクロは定義されていない。
        // 定義されていれば展開されて消えている。括弧を付けずに名前だけを書いたものは、今までどおり見ない。
        bool invoked = identifier.Parent is InvocationExpressionSyntax invocation
                       && ReferenceEquals(invocation.Target, identifier);

        // 組み込みは、その木の言語のバージョンとステージで使えるものだけを見る (GLSL の gl_FragCoord は頂点シェーダーに無い)。
        ShaderTypeSystem types = compilation.TypeSystem.ForTree(program.Tree);

        // DXC の dx 名前空間の名前は、dx:: か、その位置で有効な using namespace dx がなければ参照できない。
        bool lacksNamespace = program.Tree.Language is HlslLanguageOptions
                              && identifier.Name is "HitObject" or "MaybeReorderThread"
                              && !hlslTypes.NamespacesOf(program).Imports("dx", identifier.Identifier);

        // GLSL の、この構成に無い組み込みの関数の呼び出しと変数は、GL0001 / GL0002 が伝える (GlslBuiltinCallAnalyzer、GlslBuiltinRequirementAnalyzer)。
        if ((!lacksNamespace && types.IsKnownFunction(identifier.Name, program.Tree))
            || (invoked && types is GlslTypeSystem glsl && glsl.IsUnavailableBuiltinFunction(identifier.Name))
            || (!invoked && types is GlslTypeSystem glslVariables && glslVariables.IsUnavailableBuiltinVariable(identifier.Name))
            || (types.IsKnownConstant(identifier.Name)
                && (types is not GodotTypeSystem godot || godot.IsBuiltinVariableAvailable(identifier.Name, EnclosingFunctionName(identifier))))
            // GLSL (glslang) は、括弧を付けずに残った関数形式マクロの名前も宣言されていない名前にする。
            || (!invoked && compilation.IsFunctionLikeMacro(identifier.Name) && !compilation.IsGlsl)
            || types.IsBuiltInTypeName(identifier.Name)
            || IsBuiltInTemplateConstruction(identifier)
            || program.Tree.Root.TypeAliases.ContainsKey(identifier.Name)
            || compilation.Environment.IsDefinedByEngine(identifier.Name)
            || (identifier.Name == "this" && IsInsideMethod(identifier))
            // Slang の __requireCapability(shadermemorycontrol) の実引数は能力の名前で、宣言ではない。
            || (compilation.IsSlang && identifier.Parent is InvocationExpressionSyntax { TargetName: "__requireCapability" } requires && !ReferenceEquals(requires.Target, identifier))
            // 列挙型の中では、その列挙子を修飾せずに書ける (Slang の enum E { A, B = A })。
            || identifier.Ancestors().OfType<EnumDeclarationSyntax>().Any(e => e.Members.Any(m => m.Name == identifier.Name))
            || !compilation.IsReportable(identifier)
            || !compilation.HasCompleteDependenciesAt(identifier)
            || identifier.GetLocation() is not { } location
            || (!lacksNamespace && qualifiers.Contains((location.FilePath, location.Span.Start))))
        {
            return;
        }

        bool visible = true;
        SymbolCondition? declaredWhen = null;

        // 読み飛ばした宣言の名前 (Slang のジェネリックの仮引数 <int v> など) は、局所変数として別の所で宣言されていても、ここで見えうる。
        if (compilation.LocalOnlyDeclaredNames.Contains(identifier.Name) && !(compilation.IsSlang && compilation.UnanalyzedIdentifiers.Contains(identifier.Name)))
        {
            // 関数の中の変数としてしか宣言されていない名前は、その位置で見えるかを確かめる。
            // 見えるか決められないなら、見えるものとする。
            NameResolution resolution = compilation.GetExpressionTypeBinder(program).ResolveName(identifier);

            if (resolution.Kind == DeclaredNameKind.NotFound)
            {
                visible = false;
            }
            else if (resolution.Kind != DeclaredNameKind.Undecidable && program.EnabledSymbols.IsDefaultOrEmpty)
            {
                // 見えた宣言が #ifdef の中にしか無ければ、その条件のときだけ見える。
                // 両方の分岐を 1 本の木に並べると、_B の中の宣言が、並べた木のどこからも見えてしまう。
                // 宣言の条件は既定の木を基準にしたものなので、既定の木でだけ使う。
                // バリアントの木 (キーワードをまとめて有効にした木を含む) では、見えたか見えなかったかだけを見る。
                declaredWhen = CandidatesCondition(resolution);
            }
        }
        else
        {
            visible = declared.Contains(identifier.Name, program, invoked);

            // 別の単位では関数の外の変数として、この単位では仮引数や関数の中の変数として宣言されている名前がある
            // (Unreal の CapsuleShadowShaders.usf の LightDirection は、構成によって uniform か仮引数になる)。
            // コードブロックの名前に無くても、その位置で関数の中の宣言が見えれば宣言されている。
            if (!visible && compilation.GetExpressionTypeBinder(program).ResolveName(identifier).Kind != DeclaredNameKind.NotFound)
            {
                visible = true;
            }

            // 別の構造体のメンバーとしてだけ宣言された名前は、修飾せずに参照できない。
            if (visible && IsOnlyMemberOfOtherStruct(compilation, program, identifier))
            {
                visible = false;
            }
        }

        // シンボルの名前は、有効な構成では値に置き換わる。有効でない構成で宣言されるかは環境で決まる。
        if (!visible && program.Variants.IsDeclared(identifier.Name))
        {
            visible = true;
            declaredWhen = compilation.Environment.DeclaresDisabledSymbols && !program.Variants.IsEnvironmentSymbol(identifier.Name)
                ? null
                : SymbolCondition.Symbol(identifier.Name);
        }

        if (!uses.TryGetValue((location.FilePath, location.Span.Start), out Uses? use))
        {
            // 見える木しか無い位置は、覚えておいても報告にならない。条件を求める費用もかけない。
            if (visible && declaredWhen is null && !declared.MayBeHidden)
            {
                return;
            }

            use = new Uses(location, identifier.Name);
            uses[(location.FilePath, location.Span.Start)] = use;
        }

        use.Occurrences.Add(new Occurrence(identifier, program, visible, declaredWhen));
    }

    /// <summary>見えた宣言のどれかがある条件を求める。</summary>
    /// <param name="resolution">名前の解決の結果。</param>
    /// <returns>条件。どの構成にもあるか、条件が分からなければ <see langword="null"/> (どの構成でも見えるとみなす)。</returns>
    private static SymbolCondition? CandidatesCondition(NameResolution resolution)
    {
        SymbolCondition present = SymbolCondition.Never;

        foreach (DeclaredName candidate in resolution.Candidates)
        {
            if (candidate.Condition.IsUnknown || candidate.Condition.IsAlways)
            {
                return null;
            }

            present = present.Or(candidate.Condition);
        }

        return resolution.Candidates.IsEmpty ? null : present;
    }

    /// <summary>名前が、参照の位置を囲む構造体とその基底に含まれないメンバーとしてだけ宣言されているか。</summary>
    private static bool IsOnlyMemberOfOtherStruct(ShaderCompilation compilation, AnalyzedProgram program, IdentifierExpressionSyntax identifier)
    {
        if (!compilation.MemberOnlyOwners.TryGetValue(identifier.Name, out FrozenSet<string>? owners)
            || compilation.UnanalyzedIdentifiers.Contains(identifier.Name)
            || compilation.GetExpressionTypeBinder(program).ResolveName(identifier).Kind != DeclaredNameKind.NotFound)
        {
            return false;
        }

        Stack<string> pending = new(identifier.Ancestors().Select(a => a switch
        {
            FunctionDeclarationSyntax { OwnerName: { } owner } => owner,
            StructDeclarationSyntax structure => structure.Name,
            _ => null,
        }).OfType<string>());
        HashSet<string> visited = new(StringComparer.Ordinal);

        while (pending.TryPop(out string? name))
        {
            if (!visited.Add(name))
            {
                continue;
            }

            StructDeclarationSyntax[] structures = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.Name == name)];

            // 宣言が見つからない基底は、どのメンバーを持つかを特定できない。
            if (owners.Contains(name) || structures.Length == 0)
            {
                return false;
            }

            foreach (TypeSyntax inherited in structures.SelectMany(s => s.BaseTypes))
            {
                pending.Push(inherited.NameToken.Text);
            }
        }

        return true;
    }

    /// <summary>1 つの木での、1 つの位置の使用。</summary>
    /// <param name="Node">識別子。</param>
    /// <param name="Program">その木。</param>
    /// <param name="Visible">宣言が見えたかどうか。</param>
    /// <param name="DeclaredWhen">見えた宣言が一部の構成にしか無いなら、その条件。</param>
    private readonly record struct Occurrence(
        IdentifierExpressionSyntax Node,
        AnalyzedProgram Program,
        bool Visible,
        SymbolCondition? DeclaredWhen);

    /// <summary>同じ位置の識別子参照を、既定の構成とバリアントから集める。</summary>
    /// <remarks>
    /// 使用時に宣言を解決できなかった条件から、解決できた条件を除いて診断対象を求める。
    /// 既定の木では参照だけが残り、同じ構成のバリアントに宣言がある場合を区別するため。
    /// 参照の条件を特定できない場合は判定を見送る。
    /// </remarks>
    private sealed class Uses(Location location, string name)
    {
        /// <summary>報告する位置。</summary>
        public Location Location { get; } = location;

        /// <summary>名前。</summary>
        public string Name { get; } = name;

        /// <summary>木ごとの使用。</summary>
        public List<Occurrence> Occurrences { get; } = [];

        /// <summary>宣言が見えない構成を求める。</summary>
        /// <returns>そういう構成があればその条件。無いか判断できなければ <see langword="null"/>。</returns>
        public SymbolCondition? Missing(ShaderCompilation compilation)
        {
            if (Occurrences.TrueForAll(o => o.Visible && o.DeclaredWhen is null))
            {
                return null;
            }

            // 見えなかった部分を、木ごとに足し合わせる。
            // 木が表す構成は木どうしで重ならない (バリアントになったシンボルの値がどこかで違う)。
            // だから別の木で見えたことを差し引く必要は無い。和を否定すると、長い論理積の和の否定になって式が膨れ上がる。
            // 同じ木の中で見える部分と見えない部分は、宣言の条件 (DeclaredWhen) で分けてある。
            ConditionMap map = compilation.GetConditionMap();
            SymbolCondition missing = SymbolCondition.Never;

            // 同じ木の同じ位置の使用 (取り込みを繰り返したヘッダの写し) は、見えた宣言の条件を足し合わせてから差し引く。
            // 使用の条件は位置で引くので写しの和になるが、定義ごとに複製した宣言の条件は写しごとに違う。
            // 写しごとに差し引くと、ほかの写しの構成が「宣言されていない」として残る (Unreal の LocalVertexFactory.ush は
            // 頂点ファクトリ 5・10・15 の分岐でそれぞれ取り込まれ、VF_VertexOffset を使用する局所変数の宣言を複製する)。
            foreach (IGrouping<AnalyzedProgram, Occurrence> copies in Occurrences.GroupBy(o => o.Program))
            {
                if (copies.Any(o => o.Visible && o.DeclaredWhen is null))
                {
                    continue;
                }

                // その木が表す構成を掛ける。どの木も解析していない組み合わせについては言わない。
                // 使用そのものを定義ごとに複製していれば、写しごとに条件が違うので足し合わせる。
                AnalyzedProgram program = copies.Key;
                SymbolCondition use = SymbolCondition.Never;
                SymbolCondition declared = SymbolCondition.Never;

                foreach (Occurrence copy in copies)
                {
                    use = use.Or(compilation.GetEffectiveCondition(copy.Node, program));

                    if (copy.Visible)
                    {
                        declared = declared.Or(copy.DeclaredWhen!.Value);
                    }
                }

                use = use.And(compilation.GetTreeConfiguration(program));

                if (use.IsUnknown)
                {
                    return null;
                }

                SymbolCondition hidden = use.And(declared.Negate());

                if (!hidden.IsUnknown && compilation.IsPossibleIn(program, hidden))
                {
                    missing = missing.Or(hidden);
                }
            }

            return missing.IsNever ? null : map.Simplify(missing);
        }
    }

    /// <summary>識別子が参照できる宣言を、構文木とコードブロックの文脈で検索する。</summary>
    /// <remarks>
    /// 局所変数とマクロは木ごとに解決する。uniform、大域宣言、取り込んだヘッダの宣言はコードブロック単位で扱う。
    /// 未解析領域に現れた名前は宣言が存在しうるものとする。構成によるグローバル変数・関数の宣言不足は CF0315・CF0311 が扱う。
    /// </remarks>
    private sealed class DeclaredNames
    {
        private readonly ShaderCompilation _compilation;
        private readonly HashSet<string> _common = new(StringComparer.Ordinal);
        private readonly Dictionary<(int Start, string? Kernel), HashSet<string>> _own = [];

        /// <summary>組み立てる。</summary>
        public DeclaredNames(ShaderCompilation compilation)
        {
            _compilation = compilation;
            _common.UnionWith(AlwaysAvailable);
            _common.UnionWith(compilation.UnanalyzedIdentifiers);

            // バリアントがあるか、コードブロックが複数あれば、木によって見え方が違いうる。
            MayBeHidden = !compilation.SymbolVariants.IsEmpty || compilation.Programs.Length > 1;
        }

        /// <summary>木によって見え方が違いうるか。違わないなら、見える位置を覚えておく必要がない。</summary>
        public bool MayBeHidden { get; }

        /// <summary>その木で名前が宣言されているかを判定する。</summary>
        /// <param name="name">木に残っている識別子の名前。</param>
        /// <param name="program">木。</param>
        /// <param name="invoked">括弧を付けて呼んでいるかどうか。</param>
        /// <returns>宣言されていれば <see langword="true"/>。</returns>
        /// <remarks>
        /// <para>
        /// マクロの名前が識別子のまま木に残っているなら、その位置ではそのマクロは定義されていない。
        /// 定義されていれば展開されて消えている。マクロの表は展開を終えたときのもので、
        /// <c>#ifdef _B</c> の中の <c>#define</c> も条件付きで載っている。
        /// 表に名前があることだけで「宣言されている」とすると、<c>!_B</c> の構成で使っている箇所を見落とす。
        /// </para>
        /// <para>
        /// 関数形式マクロは、括弧を付けずに名前だけを書けば展開されない。それは定義されていても残る (GLSL では glslang と同じく宣言されていない名前にする)。
        /// </para>
        /// </remarks>
        public bool Contains(string name, AnalyzedProgram program, bool invoked)
            => _common.Contains(name)
               || (_compilation.GetHeaderDeclaredNames(program.BlockKey).Contains(name)
                   && !_compilation.LocalOnlyDeclaredNames.Contains(name))
               || (program.Tree.PreprocessResult.Macros.TryGetValue(name, out MacroDefinition? macro)
                   && macro.IsFunctionLike
                   && !invoked
                   && !_compilation.IsGlsl)
               || Own(program).Contains(name);

        /// <summary>そのコードブロックの名前 (uniform・このファイルに書いた関数の外の宣言) を返す。</summary>
        /// <param name="program">木。</param>
        /// <returns>同じコードブロックのどの木かで宣言された名前。</returns>
        /// <remarks>
        /// これらはコードブロックごとにまとめる。
        /// 一部の構成でだけある変数や関数は、CF0315 / CF0311 が構成を添えて報告する。
        /// ここで木ごとに見ると、同じ誤りを 2 つのルールが報告し、並べ方によって報告が変わる。
        /// </remarks>
        private HashSet<string> Own(AnalyzedProgram program)
        {
            if (!_own.TryGetValue(program.BlockKey, out HashSet<string>? names))
            {
                names = new HashSet<string>(StringComparer.Ordinal);

                foreach (AnalyzedProgram tree in _compilation.Programs.Concat(_compilation.SymbolVariants))
                {
                    if (tree.BlockKey != program.BlockKey)
                    {
                        continue;
                    }

                    names.UnionWith(tree.Uniforms.Select(uniform => uniform.Name));
                    AddWrittenDeclarations(_compilation, tree, names);
                }

                _own[program.BlockKey] = names;
            }

            return names;
        }
    }

    /// <summary>このファイルに書かれた宣言の名前を足す。関数の中の変数と仮引数は除く。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">対象の木。</param>
    /// <param name="declared">足す先。</param>
    private static void AddWrittenDeclarations(ShaderCompilation compilation, AnalyzedProgram program, HashSet<string> declared)
    {
        foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
        {
            if (declaration.FirstToken is not { } first
                || !string.Equals(first.Source.FilePath, compilation.Text.FilePath, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (SyntaxNode node in declaration.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case FunctionDeclarationSyntax function:
                        declared.Add(function.Name);
                        break;

                    case StructDeclarationSyntax structure:
                        declared.Add(structure.Name);

                        // 構造体の宣言に続けて宣言した変数 (struct Light { ... } g_light;)。関数の中のものは除く。
                        if (!structure.Ancestors().Any(a => a is FunctionDeclarationSyntax))
                        {
                            declared.UnionWith(structure.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>().Select(v => v.Name));
                        }

                        break;

                    case ConstantBufferDeclarationSyntax { NameToken: { } bufferName }:
                        declared.Add(bufferName.Text);
                        break;

                    // GLSL のインスタンスの名前が無いブロックの名前は、型でも変数でもないので式には書けない。メンバーは中の変数の宣言として足す。
                    case InterfaceBlockDeclarationSyntax:
                        break;

                    case EnumDeclarationSyntax enumeration:
                        declared.UnionWith(ShaderCompilation.DeclaredNamesOf(enumeration));
                        break;

                    case TemplateDeclarationSyntax template:
                        declared.UnionWith(template.ParameterNames);
                        break;

                    case VariableDeclarationSyntax variable when !IsInsideFunction(variable):
                        foreach (VariableDeclaratorSyntax declarator in variable.Variables)
                        {
                            declared.Add(declarator.Name);
                        }

                        break;

                    default:
                        break;
                }
            }
        }
    }

    /// <summary>構造体のメソッドの中かを判定する。メソッドの中では <c>this</c> が使える (DXC で確かめた)。</summary>
    /// <returns>構造体の中のメソッドか、構造体の外で定義したメソッド (<c>uint Wave::GetIndex()</c>) の中なら <see langword="true"/>。</returns>
    private static bool IsInsideMethod(SyntaxNode node)
        => node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function
           && (function.IsMethodDefinition || function.Ancestors().Any(a => a is StructDeclarationSyntax));

    /// <summary>変数の宣言が関数の中の変数かを判定する。構造体のフィールドは変数ではない。</summary>
    /// <returns>関数の中の変数なら <see langword="true"/>。</returns>
    private static bool IsInsideFunction(VariableDeclarationSyntax declaration)
    {
        foreach (SyntaxNode ancestor in declaration.Ancestors())
        {
            if (ancestor is FunctionDeclarationSyntax)
            {
                return true;
            }

            if (ancestor is StructDeclarationSyntax)
            {
                return false;
            }
        }

        return false;
    }
}
