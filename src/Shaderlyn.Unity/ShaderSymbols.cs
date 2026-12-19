using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Unity;

/// <summary>1 行の <c>#pragma</c> が宣言したシンボルの並び。</summary>
/// <param name="Symbols">並んでいるシンボル。<c>_</c> は含まない。</param>
/// <param name="RequiresOne">どれか 1 つが必ず有効かどうか。<c>_</c> の無い <c>multi_compile</c> の行が該当する。</param>
/// <remarks>
/// 同じ行のシンボルは、同時には有効にならない。<c>#pragma multi_compile _ _X _Y</c> の <c>_X</c> と <c>_Y</c> を両方有効にした構成は無い。
/// <paramref name="RequiresOne"/> が立っていれば、さらに「どれも無効」も無い。
/// </remarks>
public readonly record struct SymbolGroup(ImmutableArray<string> Symbols, bool RequiresOne);

/// <summary><c>#pragma</c> によるシェーダーのシンボルの宣言を読み取る。</summary>
/// <remarks>
/// <para>
/// 「どれが宣言か」の判断は 1 か所に置く。
/// この判断は 2 か所で必要になる。
/// 宣言と使用が噛み合っているかを検査するルール (CF0201 / CF0202) と、
/// シンボルを 1 つずつ有効にして展開する解析である。
/// </para>
/// <para>
/// 書き写すと、Unity が宣言の書き方を増やしたときに片方だけが追従する。
/// そうなると「ルールは宣言されていないと言うのに、解析は展開する」
/// という食い違いが起き、どちらが正しいのか読み手には分からない。
/// </para>
/// </remarks>
public static class ShaderSymbols
{
    /// <summary>シンボルを宣言する <c>#pragma</c> の名前の先頭。</summary>
    /// <remarks> <c>_local</c> はマテリアル単位、<c>_fragment</c> などは段階を限るバリアントで、いずれもシンボルを宣言する点は同じである。</remarks>
    private static readonly string[] DeclaringPragmaPrefixes =
        ["shader_feature", "multi_compile", "dynamic_branch"];

    /// <summary>「シンボル無しの構成」を表す名前かどうかを判定する。</summary>
    /// <returns>シンボルではなく、プレースホルダーであれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <para>
    /// 下線だけの名前はすべてプレースホルダーである。
    /// Unity 同梱のシェーダーは <c>_</c> を 1,323 回、<c>__</c> を 28 回使っている。
    /// <c>_</c> だけを除いていたため、<c>__</c> が
    /// 「宣言されているのに条件のどこにも現れないシンボル」として報告されていた。
    /// </para>
    /// <para>
    /// 下線だけの名前をシンボルとして使うことはない。
    /// 数を決め打ちせず、下線しか含まないことを条件にする。
    /// </para>
    /// </remarks>
    public static bool IsNoSymbol(string name)
        => !string.IsNullOrEmpty(name) && name.All(c => c == '_');

    /// <summary>その <c>#pragma</c> がシンボルを宣言するものかを判定する。</summary>
    /// <param name="pragma">判定する <c>#pragma</c>。</param>
    /// <returns>シンボルを宣言するものであれば <see langword="true"/>。</returns>
    public static bool IsDeclaringPragma(PragmaDirective pragma)
        => IsDeclaringPragmaName(pragma.Name);

    /// <summary>その名前の <c>#pragma</c> がシンボルを宣言するものかを判定する。</summary>
    /// <param name="name"><c>#pragma</c> の直後に書かれた名前。</param>
    /// <returns>シンボルを宣言するものであれば <see langword="true"/>。</returns>
    /// <remarks>展開前のトークンしか持たない呼び出し元 (エディタのホバーなど) のためにある。</remarks>
    public static bool IsDeclaringPragmaName(string name)
        => DeclaringPragmaPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal));

    /// <summary><c>#pragma</c> の宣言から、構成の空間を作る。</summary>
    /// <param name="pragmas">現れた <c>#pragma</c>。取り込んだヘッダの分も含めてよい。</param>
    /// <returns>宣言と組。</returns>
    /// <remarks>
    /// <para>
    /// <see cref="CollectDeclared"/> (名前)・<see cref="EnumerateDeclared"/> と <see cref="EnumerateBuiltInDeclared"/> (位置)・
    /// <see cref="CollectGroups"/> (行)・<see cref="CollectConstraints"/> (制約) を 1 つにまとめたものである。
    /// 解析と規則が Unity の <c>#pragma</c> を知らずに済むよう、この形で渡す。
    /// </para>
    /// <para>
    /// <c>dynamic_branch</c> の宣言は <see cref="VariantSymbolKind.Runtime"/> にする。
    /// 組み込みの宣言 (<c>multi_compile_fog</c> など) が作るシンボルは、名前が書かれていないので宣言の名前の位置を持たせる。
    /// </para>
    /// </remarks>
    public static VariantSpace ReadVariantSpace(ImmutableArray<PragmaDirective> pragmas)
        => ReadVariantSpace(pragmas, DefaultApiMacros);

    /// <summary><c>#pragma</c> の宣言と、コンパイルする API から、構成の空間を作る。</summary>
    /// <param name="pragmas">現れた <c>#pragma</c>。</param>
    /// <param name="apiMacros">コンパイルする API の <c>SHADER_API_*</c>。2 つ以上なら構成の軸にする。</param>
    /// <param name="dxcExclusions"><c>UNITY_COMPILER_DXC</c> を構成の軸にする場合は、DXC でコンパイルされない API のマクロ。軸にしない場合は <see langword="null"/>。</param>
    /// <returns>宣言と組。</returns>
    internal static VariantSpace ReadVariantSpace(ImmutableArray<PragmaDirective> pragmas, ImmutableArray<string> apiMacros, ImmutableArray<string>? dxcExclusions = null)
        => BuildVariantSpace(pragmas.Select(p => (p.NameToken, (IEnumerable<ShaderSyntaxToken>)p.Arguments)), apiMacros, dxcExclusions);

    /// <summary>展開する前のトークン列から、構成の空間を作る。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <returns>宣言と組。</returns>
    /// <remarks>展開の前に要る (<see cref="CollectDeclaredFromTokens"/>)。このファイル自身に書かれた <c>#pragma</c> だけを見る。</remarks>
    public static VariantSpace ReadVariantSpaceFromTokens(ImmutableArray<ShaderSyntaxToken> tokens)
        => ReadVariantSpaceFromTokens(tokens, DefaultApiMacros);

    /// <summary>展開する前のトークン列と、コンパイルする API から、構成の空間を作る。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <param name="apiMacros">コンパイルする API の <c>SHADER_API_*</c>。2 つ以上なら構成の軸にする。</param>
    /// <param name="dxcExclusions"><c>UNITY_COMPILER_DXC</c> を構成の軸にする場合は、DXC でコンパイルされない API のマクロ。軸にしない場合は <see langword="null"/>。</param>
    /// <returns>宣言と組。</returns>
    internal static VariantSpace ReadVariantSpaceFromTokens(ImmutableArray<ShaderSyntaxToken> tokens, ImmutableArray<string> apiMacros, ImmutableArray<string>? dxcExclusions = null)
        => BuildVariantSpace(EnumeratePragmaLines(tokens), apiMacros, dxcExclusions);

    /// <summary>API の指定が無いときの、コンパイルする API のマクロ (DX11 と DX12)。</summary>
    internal static ImmutableArray<string> DefaultApiMacros { get; } = [UnityGraphicsApis.D3D11Macro];

    /// <summary>エントリポイントの指定 (<c>#pragma vertex</c>・<c>kernel</c> など) があるかを判定する。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <returns>あれば <see langword="true"/>。</returns>
    internal static bool HasEntryPoint(ImmutableArray<ShaderSyntaxToken> tokens)
        => EnumeratePragmaLines(tokens).Any(line => EntryStages.ContainsKey(line.Name.Text) || line.Name.Text == "kernel");

    /// <summary><c>#pragma</c> の名前と引数から、構成の空間を作る。</summary>
    /// <param name="pragmas">名前のトークンと、引数のトークン。</param>
    /// <param name="apiMacros">コンパイルする API の <c>SHADER_API_*</c>。</param>
    /// <param name="dxcExclusions"><c>UNITY_COMPILER_DXC</c> を構成の軸にする場合は、DXC でコンパイルされない API のマクロ。</param>
    /// <returns>宣言と組。</returns>
    private static VariantSpace BuildVariantSpace(
        IEnumerable<(ShaderSyntaxToken Name, IEnumerable<ShaderSyntaxToken> Arguments)> pragmas,
        ImmutableArray<string> apiMacros,
        ImmutableArray<string>? dxcExclusions)
    {
        List<VariantDeclaration> declarations = [];
        List<VariantGroup> groups = [];
        Dictionary<string, ShaderSyntaxToken> stages = new(StringComparer.Ordinal);
        List<(int Group, string Stage)> stageLines = [];
        ShaderSyntaxToken? entry = null;

        foreach ((ShaderSyntaxToken name, IEnumerable<ShaderSyntaxToken> arguments) in pragmas)
        {
            if (EntryStages.TryGetValue(name.Text, out string[]? entryStages))
            {
                entry ??= name;

                foreach (string stage in entryStages)
                {
                    stages.TryAdd(stage, name);
                }

                continue;
            }

            if (name.Text == "kernel")
            {
                entry ??= name;
                continue;
            }

            if (!IsDeclaringPragmaName(name.Text))
            {
                continue;
            }

            VariantSymbolKind kind = name.Text.StartsWith("dynamic_branch", StringComparison.Ordinal)
                ? VariantSymbolKind.Runtime
                : VariantSymbolKind.Compiled;

            ShaderSyntaxToken[] identifiers = [.. arguments.Where(a => a.Kind == ShaderSyntaxKind.IdentifierToken)];
            List<DeclaringLine> lines = [.. LinesOf(name.Text, identifiers.Select(a => a.Text))];

            if (BuiltInSets.ContainsKey(name.Text))
            {
                // 組み込みの宣言の引数はシンボルではなく、除くものの指定である (nolightmap など)。
                declarations.AddRange(lines
                    .SelectMany(l => l.Symbols)
                    .Select(symbol => new VariantDeclaration(symbol, kind, name.GetLocation(), IsImplicit: true)));
            }
            else
            {
                declarations.AddRange(identifiers
                    .Where(a => !IsNoSymbol(a.Text))
                    .Select(a => new VariantDeclaration(a.Text, kind, a.GetLocation())));
            }

            foreach (DeclaringLine line in lines.Where(l => l.Symbols.Count > 0))
            {
                if (kind == VariantSymbolKind.Compiled && StageOfKeywords(name.Text) is { } stage)
                {
                    stageLines.Add((groups.Count, stage));
                }

                groups.Add(new VariantGroup([.. line.Symbols], IsRequiredSet(line.PragmaName, line.HasPlaceholder)));
            }
        }

        // ステージが 1 つなら構成の軸にはならない。そのシンボルは環境が常に定義する (ReadSingleStage)。
        if (stages.Count > 1)
        {
            // Unity はステージごとにコンパイルし、そのステージの SHADER_STAGE_* だけを定義する。
            string[] ordered = [.. StageOrder.Where(stages.ContainsKey)];

            declarations.AddRange(ordered.Select(stage =>
                new VariantDeclaration(stage, VariantSymbolKind.Compiled, stages[stage].GetLocation(), IsImplicit: true) { IsEnvironment = true }));
            groups.Add(new VariantGroup([.. ordered], RequiresOne: true));

            // ステージを限る宣言 (multi_compile_fragment など) のシンボルは、ほかのステージでは定義されない。
            // 同じ行に、ほかのステージのシンボルを並べて表す (ほかのステージでは行のどれも有効にならない)。
            foreach ((int index, string stage) in stageLines)
            {
                if (stages.ContainsKey(stage))
                {
                    groups[index] = groups[index] with { Symbols = [.. groups[index].Symbols, .. ordered.Where(s => s != stage)] };
                }
            }
        }

        // 色空間・XR・API は、プロジェクトの設定で決まる。どの設定のプロジェクトでも使用されうるので、構成の軸にする。
        if (entry is not null)
        {
            AddEnvironmentSymbol(ColorSpaceSymbol, entry);

            if (apiMacros.Length > 1)
            {
                declarations.AddRange(apiMacros.Select(api =>
                    new VariantDeclaration(api, VariantSymbolKind.Compiled, entry.GetLocation(), IsImplicit: true) { IsEnvironment = true }));
                groups.Add(new VariantGroup([.. apiMacros], RequiresOne: true));
            }

            if (stages.ContainsKey("SHADER_STAGE_VERTEX") || stages.ContainsKey("SHADER_STAGE_FRAGMENT"))
            {
                bool instancing = apiMacros.Any(StereoInstancingApis.Contains);
                bool multiview = apiMacros.Any(StereoMultiviewApis.Contains);

                if (instancing)
                {
                    AddEnvironmentSymbol(StereoInstancingSymbol, entry);
                }

                if (multiview)
                {
                    AddEnvironmentSymbol(StereoMultiviewSymbol, entry);
                }

                // XR の方式は 1 つだけが有効になり、その方式に対応しない API の構成では有効にならない。
                AddExclusive(StereoInstancingSymbol, [StereoMultiviewSymbol]);
                AddExclusive(StereoInstancingSymbol, apiMacros.Where(api => !StereoInstancingApis.Contains(api)));
                AddExclusive(StereoMultiviewSymbol, apiMacros.Where(api => !StereoMultiviewApis.Contains(api)));
            }

            // 同じ構成が DXC と FXC の両方でコンパイルされる (6.6 の DX12 だけが DXC など)。DXC でコンパイルされない API の構成では有効にならない。
            if (dxcExclusions is { } fxcOnly)
            {
                AddEnvironmentSymbol(UnitEnvironment.DxcMacro, entry);
                AddExclusive(UnitEnvironment.DxcMacro, fxcOnly);
            }
        }

        return new VariantSpace(declarations, groups);

        // 両方が宣言されている場合だけ、同時に有効にならないことを組で表す。
        void AddExclusive(string symbol, IEnumerable<string> others)
        {
            foreach (string other in others)
            {
                if (declarations.Any(d => d.Name == symbol) && declarations.Any(d => d.Name == other))
                {
                    groups.Add(new VariantGroup([symbol, other], RequiresOne: false));
                }
            }
        }

        // 利用者が自分で宣言していれば、その宣言に従う。
        void AddEnvironmentSymbol(string symbol, ShaderSyntaxToken at)
        {
            if (declarations.All(d => d.Name != symbol))
            {
                declarations.Add(new VariantDeclaration(symbol, VariantSymbolKind.Compiled, at.GetLocation(), IsImplicit: true) { IsEnvironment = true });
                groups.Add(new VariantGroup([symbol], RequiresOne: false));
            }
        }
    }

    /// <summary>プロジェクトの色空間がガンマのときに Unity が定義するマクロ。</summary>
    /// <remarks>ラスタライズ・レイトレーシング・コンピュートのどのシェーダーでも定義される (6.3・6.6 で確認)。</remarks>
    private const string ColorSpaceSymbol = "UNITY_COLORSPACE_GAMMA";

    /// <summary>XR のシングルパスインスタンシングで Unity が有効にするキーワード。</summary>
    /// <remarks>
    /// 頂点・フラグメントのシェーダーにだけ加わる。
    /// ダブルワイド (<c>UNITY_SINGLE_PASS_STEREO</c>) は SRP のヘッダが <c>#error</c> にするので、軸にしない。
    /// </remarks>
    private const string StereoInstancingSymbol = "STEREO_INSTANCING_ON";

    /// <summary>XR のマルチビューで Unity が有効にするキーワード。</summary>
    private const string StereoMultiviewSymbol = "STEREO_MULTIVIEW_ON";

    /// <summary>シングルパスインスタンシングに対応する API のマクロ。</summary>
    /// <remarks>SRP の <c>TextureXR.hlsl</c> は、これ以外の API の <c>STEREO_INSTANCING_ON</c> を <c>#error</c> にする。</remarks>
    private static readonly ImmutableHashSet<string> StereoInstancingApis = ["SHADER_API_D3D11", "SHADER_API_VULKAN", "SHADER_API_METAL"];

    /// <summary>マルチビューに対応する API のマクロ。</summary>
    /// <remarks><c>HLSLSupport.cginc</c> は、この API でだけ <c>STEREO_MULTIVIEW_ON</c> からマルチビューを有効にする。</remarks>
    private static readonly ImmutableHashSet<string> StereoMultiviewApis = ["SHADER_API_GLCORE", "SHADER_API_GLES3", "SHADER_API_VULKAN"];

    /// <summary>コンパイルするステージが 1 つだけのコードの、そのステージのシンボルを返す。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <returns>ステージのシンボル。ステージが無いか、2 つ以上あれば <see langword="null"/> (2 つ以上なら構成の軸にする)。</returns>
    internal static string? ReadSingleStage(ImmutableArray<ShaderSyntaxToken> tokens)
        => EnumeratePragmaLines(tokens)
            .SelectMany(line => EntryStages.TryGetValue(line.Name.Text, out string[]? stages) ? stages : [])
            .Distinct(StringComparer.Ordinal)
            .ToArray() is [var single]
            ? single
            : null;

    /// <summary>エントリポイントを指定する <c>#pragma</c> と、Unity がそのコードをコンパイルするステージのシンボル。</summary>
    /// <remarks><c>surface</c> は、Unity が頂点シェーダーとフラグメントシェーダーを作る。<c>raytracing</c> は、パス全体をレイトレーシングのシェーダーとしてコンパイルする。</remarks>
    private static readonly Dictionary<string, string[]> EntryStages = new(StringComparer.Ordinal)
    {
        ["vertex"] = ["SHADER_STAGE_VERTEX"],
        ["fragment"] = ["SHADER_STAGE_FRAGMENT"],
        ["geometry"] = ["SHADER_STAGE_GEOMETRY"],
        ["hull"] = ["SHADER_STAGE_HULL"],
        ["domain"] = ["SHADER_STAGE_DOMAIN"],
        ["surface"] = ["SHADER_STAGE_VERTEX", "SHADER_STAGE_FRAGMENT"],
        ["raytracing"] = ["SHADER_STAGE_RAY_TRACING"],
    };

    /// <summary>ステージのシンボルを並べる順。</summary>
    /// <remarks>
    /// 既定の構成では、先頭のステージを有効にする (どれか 1 つが必ず有効な組の先頭)。
    /// ステージを限る宣言はほとんどが <c>_fragment</c> なので、フラグメントを先頭にして、既定の構成でその宣言の先頭のシンボルと両立させる。
    /// </remarks>
    private static readonly string[] StageOrder =
        ["SHADER_STAGE_FRAGMENT", "SHADER_STAGE_VERTEX", "SHADER_STAGE_HULL", "SHADER_STAGE_DOMAIN", "SHADER_STAGE_GEOMETRY", "SHADER_STAGE_RAY_TRACING"];

    /// <summary>ステージを限る宣言 (<c>multi_compile_fragment</c>・<c>shader_feature_local_vertex</c> など) が対象にするステージのシンボルを返す。</summary>
    /// <param name="pragmaName"><c>#pragma</c> の名前。</param>
    /// <returns>ステージのシンボル。ステージを限らない宣言は <see langword="null"/>。</returns>
    private static string? StageOfKeywords(string pragmaName)
    {
        int underscore = pragmaName.LastIndexOf('_');

        return underscore < 0 ? null : pragmaName[(underscore + 1)..] switch
        {
            "vertex" => "SHADER_STAGE_VERTEX",
            "fragment" => "SHADER_STAGE_FRAGMENT",
            "geometry" => "SHADER_STAGE_GEOMETRY",
            "hull" => "SHADER_STAGE_HULL",
            "domain" => "SHADER_STAGE_DOMAIN",
            "raytracing" => "SHADER_STAGE_RAY_TRACING",
            _ => null,
        };
    }

    /// <summary>展開する前のトークン列から、<c>#pragma</c> の名前と引数を読む。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <returns>名前のトークンと、行の終わりまでの引数のトークン。</returns>
    private static IEnumerable<(ShaderSyntaxToken Name, IEnumerable<ShaderSyntaxToken> Arguments)> EnumeratePragmaLines(
        ImmutableArray<ShaderSyntaxToken> tokens)
    {
        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.HashToken
                || !tokens[i].IsAtLineStart
                || tokens[i + 1].Kind != ShaderSyntaxKind.IdentifierToken
                || tokens[i + 1].Text != "pragma"
                || tokens[i + 2].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                continue;
            }

            int end = i + 3;

            while (end < tokens.Length && !tokens[end].IsAtLineStart && tokens[end].Kind != ShaderSyntaxKind.EndOfFileToken)
            {
                end++;
            }

            yield return (tokens[i + 2], tokens[(i + 3)..end]);
            i = end - 1;
        }
    }

    /// <summary>宣言されているシンボルのトークンを列挙する。</summary>
    /// <param name="pragmas">現れた <c>#pragma</c>。</param>
    /// <returns>シンボルの名前を表すトークン。</returns>
    /// <remarks>位置が要る呼び出し元のためにトークンのまま返す。名前だけでよければ <see cref="CollectDeclared"/> を使う。</remarks>
    public static IEnumerable<ShaderSyntaxToken> EnumerateDeclared(ImmutableArray<PragmaDirective> pragmas)
    {
        foreach (PragmaDirective pragma in pragmas)
        {
            // 組み込みの宣言の引数はシンボルではなく、除くものの指定である (nolightmap など)。
            if (!IsDeclaringPragma(pragma) || BuiltInSets.ContainsKey(pragma.Name))
            {
                continue;
            }

            foreach (ShaderSyntaxToken argument in pragma.Arguments)
            {
                if (argument.Kind == ShaderSyntaxKind.IdentifierToken && !IsNoSymbol(argument.Text))
                {
                    yield return argument;
                }
            }
        }
    }

    /// <summary>宣言されているシンボルの名前を集める。</summary>
    /// <param name="pragmas">現れた <c>#pragma</c>。</param>
    /// <returns>宣言されたシンボルの名前。</returns>
    /// <remarks>
    /// <para>取り込んだヘッダの宣言も含める。そこで宣言されていれば使ってよい。</para>
    /// <para>
    /// <c>#pragma multi_compile_fog</c> のような組み込みの宣言が作るシンボル (<c>FOG_LINEAR</c> など) も含める。
    /// 書かれた場所が無いので、位置を返す <see cref="EnumerateDeclared"/> には現れない。
    /// </para>
    /// </remarks>
    public static HashSet<string> CollectDeclared(ImmutableArray<PragmaDirective> pragmas)
        => [.. pragmas.SelectMany(LinesOf).SelectMany(l => l.Symbols)];

    /// <summary>組み込みの宣言が作るシンボルを、その宣言の名前のトークンと組にして列挙する。</summary>
    /// <param name="pragmas">現れた <c>#pragma</c>。</param>
    /// <returns>宣言の名前 (<c>multi_compile_fog</c>) のトークンと、それが作るシンボルの名前。</returns>
    /// <remarks>シンボルの名前は書かれていないので、指摘はその宣言の行に出すしかない。</remarks>
    public static IEnumerable<(ShaderSyntaxToken Declaration, string Symbol)> EnumerateBuiltInDeclared(
        ImmutableArray<PragmaDirective> pragmas)
        => pragmas
            .Where(p => BuiltInSets.ContainsKey(p.Name))
            .SelectMany(p => LinesOf(p).SelectMany(l => l.Symbols).Select(s => (p.NameToken, s)));

    /// <summary>展開する前のトークン列から、宣言されているシンボルを集める。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <returns>宣言されたシンボルの名前。</returns>
    /// <remarks>
    /// <para>
    /// 展開の前に知る必要がある場面がある。
    /// <c>#ifdef</c> の両方の分岐を残すかどうかは展開しながら決めるため、
    /// 「どれがシンボルか」は展開が始まる前に分かっていなければならない。
    /// </para>
    /// <para>
    /// このファイル自身に書かれた <c>#pragma</c> だけを見る。
    /// 取り込んだヘッダの宣言は、この時点では読めていない。
    /// </para>
    /// </remarks>
    public static HashSet<string> CollectDeclaredFromTokens(ImmutableArray<ShaderSyntaxToken> tokens)
        => [.. EnumerateDeclaringLines(tokens).SelectMany(line => line.Symbols)];

    /// <summary>宣言から分かる構成の制約を集める。</summary>
    /// <param name="pragmas">現れた <c>#pragma</c>。</param>
    /// <returns>集めた制約。</returns>
    /// <remarks>
    /// <para>
    /// 同じ行に並べたシンボルは、どれか 1 つしか有効にならない。
    /// <c>#pragma multi_compile _ _X _Y</c> の <c>_X</c> と <c>_Y</c> を両方有効にした構成は無い。
    /// </para>
    /// <para>
    /// <c>_</c> の無い <c>multi_compile</c> の行は、どれか 1 つが必ず有効になる (<see cref="IsRequiredSet"/>)。
    /// </para>
    /// </remarks>
    public static SymbolConstraints CollectConstraints(ImmutableArray<PragmaDirective> pragmas)
        => ToConstraints(pragmas.SelectMany(LinesOf));

    /// <summary>1 つの <c>#pragma</c> が宣言する行を返す。</summary>
    /// <param name="pragma">対象の <c>#pragma</c>。</param>
    /// <returns>宣言の行。組み込みの宣言は複数の行になる。宣言でなければ空。</returns>
    private static IEnumerable<DeclaringLine> LinesOf(PragmaDirective pragma)
        => IsDeclaringPragma(pragma)
            ? LinesOf(pragma.Name, pragma.Arguments.Where(a => a.Kind == ShaderSyntaxKind.IdentifierToken).Select(a => a.Text))
            : [];

    /// <summary>宣言の名前と引数から、宣言の行を作る。</summary>
    /// <param name="pragmaName"><c>#pragma</c> の直後に書かれた名前。</param>
    /// <param name="arguments">引数のうち、識別子のもの。</param>
    /// <returns>宣言の行。</returns>
    private static IEnumerable<DeclaringLine> LinesOf(string pragmaName, IEnumerable<string> arguments)
    {
        if (!BuiltInSets.TryGetValue(pragmaName, out ImmutableArray<DeclaringLine> builtIn))
        {
            List<string> symbols = [];
            bool hasPlaceholder = false;

            foreach (string argument in arguments)
            {
                if (IsNoSymbol(argument))
                {
                    hasPlaceholder = true;
                }
                else
                {
                    symbols.Add(argument);
                }
            }

            return [new DeclaringLine(pragmaName, symbols, hasPlaceholder)];
        }

        // nolightmap のような指定は、そのシンボルを作らない。
        HashSet<string> removed = [.. arguments.SelectMany(a => BuiltInOptions.TryGetValue(a, out string[]? names) ? names : [])];

        return removed.Count == 0
            ? builtIn
            : builtIn
                .Select(line => line with { Symbols = [.. line.Symbols.Where(s => !removed.Contains(s))] })
                .Where(line => line.Symbols.Count > 0);
    }

    /// <summary>組み込みの宣言 (<c>#pragma multi_compile_fog</c> など) が作るシンボル。</summary>
    /// <remarks>
    /// 指令に名前が明記されないキーワードを宣言済みとして展開する。
    /// Unity の組み込み指令の一覧に基づき、排他と分かるものだけを一行にまとめる。
    /// <c>_</c> が存在しない行は、いずれか一つが常に有効になる。
    /// </remarks>
    private static readonly Dictionary<string, ImmutableArray<DeclaringLine>> BuiltInSets = CreateBuiltInSets();

    /// <summary>組み込みの宣言に付けて、シンボルを作らせない指定。</summary>
    private static readonly Dictionary<string, string[]> BuiltInOptions = new(StringComparer.Ordinal)
    {
        ["nolightmap"] = ["LIGHTMAP_ON"],
        ["nodirlightmap"] = ["DIRLIGHTMAP_COMBINED"],
        ["nodynlightmap"] = ["DYNAMICLIGHTMAP_ON"],
        ["novertexlight"] = ["VERTEXLIGHT_ON"],
        ["noshadowmask"] = ["SHADOWS_SHADOWMASK"],
        ["noshadow"] = ["SHADOWS_SCREEN", "SHADOWS_DEPTH", "SHADOWS_CUBE", "SHADOWS_SOFT"],
    };

    /// <summary><see cref="BuiltInSets"/> を作る。</summary>
    /// <returns>作った表。</returns>
    private static Dictionary<string, ImmutableArray<DeclaringLine>> CreateBuiltInSets()
    {
        static DeclaringLine OneOf(params string[] symbols) => new("multi_compile", symbols, HasPlaceholder: false);
        static DeclaringLine NoneOrOneOf(params string[] symbols) => new("multi_compile", symbols, HasPlaceholder: true);
        static IEnumerable<DeclaringLine> Each(params string[] symbols) => symbols.Select(s => NoneOrOneOf(s));

        DeclaringLine[] lights = [OneOf("DIRECTIONAL", "DIRECTIONAL_COOKIE", "POINT", "POINT_COOKIE", "SPOT")];
        DeclaringLine[] fullShadows =
        [
            .. lights,
            NoneOrOneOf("SHADOWS_DEPTH", "SHADOWS_SCREEN", "SHADOWS_CUBE"),
            .. Each("SHADOWS_SOFT", "SHADOWS_SHADOWMASK", "LIGHTMAP_SHADOW_MIXING"),
        ];

        return new Dictionary<string, ImmutableArray<DeclaringLine>>(StringComparer.Ordinal)
        {
            ["multi_compile_fog"] = [NoneOrOneOf("FOG_LINEAR", "FOG_EXP", "FOG_EXP2")],
            ["multi_compile_instancing"] = [NoneOrOneOf("INSTANCING_ON")],
            ["multi_compile_particles"] = [NoneOrOneOf("SOFTPARTICLES_ON")],
            ["multi_compile_shadowcaster"] = [OneOf("SHADOWS_DEPTH", "SHADOWS_CUBE")],
            ["multi_compile_shadowcollector"] = [.. Each("SHADOWS_SPLIT_SPHERES", "SHADOWS_SINGLE_CASCADE")],
            ["multi_compile_fwdbase"] =
            [
                OneOf("DIRECTIONAL"),
                .. Each(
                    "LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "DYNAMICLIGHTMAP_ON", "SHADOWS_SCREEN",
                    "SHADOWS_SHADOWMASK", "LIGHTMAP_SHADOW_MIXING", "LIGHTPROBE_SH", "VERTEXLIGHT_ON"),
            ],
            ["multi_compile_fwdadd"] = [.. lights],
            ["multi_compile_fwdadd_fullshadows"] = [.. fullShadows],
            ["multi_compile_lightpass"] = [.. fullShadows],
            ["multi_compile_prepassfinal"] =
            [
                .. Each(
                    "DIRECTIONAL", "LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "DYNAMICLIGHTMAP_ON",
                    "SHADOWS_SHADOWMASK", "LIGHTPROBE_SH", "UNITY_HDR_ON"),
            ],
        };
    }

    /// <summary>宣言の行を、そのままの並びで集める。</summary>
    /// <param name="pragmas">展開後の <c>#pragma</c>。</param>
    /// <returns>行ごとのシンボルと、その行がどれか 1 つを必ず有効にするか。</returns>
    /// <remarks>
    /// 利用者に構成を選ばせる画面のためにある。
    /// <see cref="CollectConstraints"/> が返す制約は「同時に有効にならない組」を答えられるが、「この行のどれか 1 つ」という単位は取り出せない。
    /// 画面はその単位で、選べるもの・外せないものを決める。
    /// </remarks>
    public static ImmutableArray<SymbolGroup> CollectGroups(ImmutableArray<PragmaDirective> pragmas)
        => [.. pragmas
            .SelectMany(LinesOf)
            .Where(line => line.Symbols.Count > 0)
            .Select(line => new SymbolGroup(
                [.. line.Symbols],
                IsRequiredSet(line.PragmaName, line.HasPlaceholder)))];

    /// <summary>展開する前のトークン列から、宣言から分かる構成の制約を集める。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <returns>集めた制約。</returns>
    /// <remarks>展開の前に要る。決して成り立たない分岐は並べず、どれか 1 つが必ず有効になる行は、既定の構成でも先頭のシンボルを定義する。</remarks>
    public static SymbolConstraints CollectConstraintsFromTokens(ImmutableArray<ShaderSyntaxToken> tokens)
        => ToConstraints(EnumerateDeclaringLines(tokens));

    /// <summary>その宣言の行が、どれか 1 つを必ず有効にするものかを判定する。</summary>
    /// <param name="pragmaName"><c>#pragma</c> の直後に書かれた名前。</param>
    /// <param name="hasPlaceholder">行に <c>_</c> (シンボル無しの構成) があるかどうか。</param>
    /// <returns>必ず有効にするものなら <see langword="true"/>。</returns>
    /// <remarks>
    /// <c>multi_compile</c> は <c>_</c> がある場合だけキーワードなしの構成を作る。
    /// <c>shader_feature</c> はキーワードなしの構成も存在するとみなす。
    /// <c>dynamic_branch</c> は構成を作らない。
    /// </remarks>
    public static bool IsRequiredSet(string pragmaName, bool hasPlaceholder)
        => !hasPlaceholder && pragmaName.StartsWith("multi_compile", StringComparison.Ordinal);

    /// <summary>宣言の行から制約を作る。</summary>
    /// <param name="lines">宣言の行。</param>
    /// <returns>作った制約。</returns>
    private static SymbolConstraints ToConstraints(IEnumerable<DeclaringLine> lines)
    {
        List<DeclaringLine> all = [.. lines];

        return SymbolConstraints.FromSets(
            all.Select(line => line.Symbols),
            all.Where(line => IsRequiredSet(line.PragmaName, line.HasPlaceholder)).Select(line => line.Symbols));
    }

    /// <summary>シンボルを宣言する <c>#pragma</c> の行 1 つ。</summary>
    /// <param name="PragmaName"><c>#pragma</c> の直後に書かれた名前。</param>
    /// <param name="Symbols">並んでいるシンボル。<c>_</c> は除く。</param>
    /// <param name="HasPlaceholder"><c>_</c> (シンボル無しの構成) があるかどうか。</param>
    private readonly record struct DeclaringLine(string PragmaName, IReadOnlyList<string> Symbols, bool HasPlaceholder);

    /// <summary>展開する前のトークン列から、シンボルを宣言する <c>#pragma</c> の行を読む。</summary>
    /// <param name="tokens">字句解析しただけのトークン列。</param>
    /// <returns>宣言の行。</returns>
    private static IEnumerable<DeclaringLine> EnumerateDeclaringLines(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Kind != ShaderSyntaxKind.HashToken
                || !tokens[i].IsAtLineStart
                || i + 2 >= tokens.Length
                || tokens[i + 1].Kind != ShaderSyntaxKind.IdentifierToken
                || tokens[i + 1].Text != "pragma"
                || tokens[i + 2].Kind != ShaderSyntaxKind.IdentifierToken
                || !IsDeclaringPragmaName(tokens[i + 2].Text))
            {
                continue;
            }

            // 行の終わりまでが引数である。
            List<string> arguments = [];

            for (int j = i + 3; j < tokens.Length && !tokens[j].IsAtLineStart; j++)
            {
                if (tokens[j].Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    arguments.Add(tokens[j].Text);
                }
            }

            foreach (DeclaringLine line in LinesOf(tokens[i + 2].Text, arguments))
            {
                yield return line;
            }
        }
    }
}
