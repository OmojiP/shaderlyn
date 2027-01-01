using System.Collections.Immutable;
using Shaderlyn.Core.IO;
using Shaderlyn.Configuration.Yaml;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;

namespace Shaderlyn.Configuration;

/// <summary><c>.shaderlyn.yaml</c> を読み込む。</summary>
/// <remarks>
/// <para>
/// 知らないキーは誤りとして報告する。
/// 綴りを間違えたキーを、何も伝えずに無視すると、
/// 設定したつもりのルールが効かないまま運用されることになる。
/// これは静的解析の導入で最も避けたい失敗である。
/// </para>
/// <para>
/// 一方で、問題があっても読み込み自体は失敗させない。
/// 読めた範囲を返し、問題は <see cref="ShaderlynConfiguration.Problems"/> で報告する。
/// </para>
/// </remarks>
internal static class ConfigurationLoader
{
    /// <summary>最上位で認識するキー。</summary>
    /// <remarks> <c>profile</c> は v0.1 の書き方である。今は <c>unity:</c> の節に書く。節の外も、警告を出して読む。</remarks>
    private static readonly string[] KnownRootKeys =
    [
        "version", "environment", "unity", "unreal", "hlsl", "glsl", "godot", "slang", "profile", "include-paths", "defines", "symbols", "units", "rules", "report",
    ];

    /// <summary><c>report:</c> の節で認識するキー。</summary>
    private static readonly string[] KnownReportKeys = ["min-severity", "include-trace"];

    /// <summary><c>report: min-severity</c> に形式ごとに書くときの、形式の名前。</summary>
    private static readonly string[] KnownReportFormats = ["text", "json", "sarif", "github"];

    /// <summary><c>unity:</c> の節で認識するキー。</summary>
    private static readonly string[] KnownUnityKeys = ["profile", "project", "editor", "generated", "version", "graphics-apis", "platforms", "shader-compiler-backend"];

    /// <summary><c>unity: platforms</c> で受け付ける名前。</summary>
    private static readonly string[] KnownPlatforms = ["windows", "macos", "android", "ios"];

    /// <summary><c>unity: graphics-apis</c> で受け付ける名前。</summary>
    private static readonly string[] KnownGraphicsApis = ["dx11", "dx12", "vulkan", "metal", "gles3", "glcore"];

    /// <summary><c>unreal:</c> の節で認識するキー。</summary>
    private static readonly string[] KnownUnrealKeys = ["engine", "project", "generated", "virtual-paths", "permutations", "shader-platform"];

    /// <summary><c>unreal: shader-platform</c> に書ける値。</summary>
    private static readonly string[] KnownUnrealShaderPlatforms = ["PCD3D_SM6", "VULKAN_SM6"];

    /// <summary><c>hlsl:</c> の節で認識するキー。</summary>
    private static readonly string[] KnownHlslKeys = ["compiler", "version", "enable-16bit-types", "payload-qualifiers", "default-linkage", "backwards-compatibility", "dxc", "generated"];

    /// <summary><c>glsl:</c> の節で認識するキー。</summary>
    private static readonly string[] KnownGlslKeys = ["compiler", "target", "spirv", "auto-map-locations", "auto-map-bindings"];

    /// <summary><c>glsl: target</c> に書ける値 (glslang の <c>--target-env</c> と同じ名前)。</summary>
    private static readonly string[] KnownGlslTargets = ["vulkan", "vulkan1.0", "vulkan1.1", "vulkan1.2", "vulkan1.3", "vulkan1.4", "opengl"];

    /// <summary><c>slang:</c> の節で認識するキー。</summary>
    private static readonly string[] KnownSlangKeys = ["target", "version", "unscoped-enums", "allow-glsl", "experimental-features", "generic-entry-points", "capabilities"];

    /// <summary><c>slang: target</c> に書ける値 (slangc の <c>-target</c> の名前)。</summary>
    private static readonly string[] KnownSlangTargets = ["spirv", "glsl", "hlsl", "dxil", "metal", "wgsl", "cuda", "ptx", "cpp", "torch"];

    /// <summary><c>slang: version</c> に書ける値 (slangc の <c>-std</c> の名前)。</summary>
    private static readonly string[] KnownSlangVersions = ["2018", "2025", "2026", "202a", "202b", "202c", "legacy", "latest"];

    /// <summary><c>godot:</c> の節で認識するキー。</summary>
    private static readonly string[] KnownGodotKeys = ["project", "renderer"];

    /// <summary><c>godot: renderer</c> に書ける値 (Godot のプロジェクトの設定 <c>rendering/renderer/rendering_method</c> と同じ名前)。</summary>
    private static readonly string[] KnownGodotRenderers = ["forward_plus", "mobile", "gl_compatibility"];

    /// <summary><c>glsl: spirv</c> に書ける値。</summary>
    private static readonly string[] KnownSpirvVersions = ["1.0", "1.1", "1.2", "1.3", "1.4", "1.5", "1.6"];

    /// <summary><c>units:</c> の要素で認識するキー。</summary>
    private static readonly string[] KnownUnitKeys = ["files", "entry", "target", "stage", "defines", "symbols"];

    /// <summary>units の stage に書けるステージ (slangc の -stage)。</summary>
    private static readonly string[] KnownStages =
    [
        "vertex", "fragment", "pixel", "compute", "geometry", "hull", "domain", "mesh", "amplification",
        "raygeneration", "intersection", "anyhit", "closesthit", "miss", "callable", "node",
    ];

    /// <summary><c>symbols:</c> の要素で認識するキー。</summary>
    private static readonly string[] KnownSymbolKeys = ["name", "values", "one-of", "at-most-one"];

    /// <summary>コンパイルのターゲットの形 (<c>ps_6_6</c>。リンクするまでシェーダーモデルを決めないライブラリの <c>lib_6_x</c> も)。</summary>
    private static readonly System.Text.RegularExpressions.Regex TargetPattern =
        new("^((ps|vs|gs|hs|ds|cs|lib|ms|as)_[0-9]+_[0-9]+|lib_[0-9]+_x)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>指定したフォルダーから上へ辿って設定ファイルを探す。</summary>
    /// <param name="startDirectory">探索を開始するフォルダー。</param>
    /// <returns>見つかった設定ファイルのパス。見つからない場合は <see langword="null"/>。</returns>
    /// <remarks>リポジトリのルートに置く運用を想定している。解析対象のパスからルートまでを辿ることで、どのフォルダーから実行しても同じ設定が使われるようにする。</remarks>
    public static string? FindConfigurationFile(string startDirectory)
    {
        ArgumentNullException.ThrowIfNull(startDirectory);

        try
        {
            DirectoryInfo? directory = new(Path.GetFullPath(startDirectory));

            while (directory is not null)
            {
                string candidate = Path.Combine(directory.FullName, ShaderlynConfiguration.FileName);

                if (File.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        return null;
    }

    /// <summary>設定ファイルを読み込む。</summary>
    /// <param name="filePath">設定ファイルのパス。</param>
    /// <returns>読み込んだ設定。</returns>
    /// <remarks>ファイルが読めない場合も例外にはせず、問題として報告した空の設定を返す。</remarks>
    public static ShaderlynConfiguration Load(string filePath)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        string content;
        try
        {
            content = File.ReadAllText(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ShaderlynConfiguration
            {
                FilePath = filePath,
                Problems = [new ConfigurationProblem(0, $"設定ファイルを読み込めません: {FileErrorDescriber.Describe(ex, filePath)}")],
            };
        }

        return Parse(content, filePath);
    }

    /// <summary>設定の内容を読み取る。</summary>
    /// <param name="content">設定ファイルの内容。</param>
    /// <param name="filePath">設定ファイルのパス。相対パスの解決と診断の位置に使う。</param>
    /// <returns>読み込んだ設定。</returns>
    public static ShaderlynConfiguration Parse(string content, string filePath)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(filePath);

        ImmutableArray<ConfigurationProblem>.Builder problems =
            ImmutableArray.CreateBuilder<ConfigurationProblem>();

        YamlNode? root = MinimalYamlParser.Parse(content, out ImmutableArray<YamlError> yamlErrors);

        foreach (YamlError error in yamlErrors)
        {
            problems.Add(new ConfigurationProblem(error.Line, error.Message));
        }

        if (root is null)
        {
            return new ShaderlynConfiguration { FilePath = filePath, Problems = problems.ToImmutable() };
        }

        if (root is not YamlMapping mapping)
        {
            problems.Add(new ConfigurationProblem(root.Line, "設定ファイルの最上位はキーと値の対でなければなりません。"));
            return new ShaderlynConfiguration { FilePath = filePath, Problems = problems.ToImmutable() };
        }

        Reader reader = new(mapping, filePath, problems);
        return reader.Read();
    }

    /// <summary>設定ファイル 1 つ分の読み取り。</summary>
    /// <param name="root">最上位の写像。</param>
    /// <param name="filePath">設定ファイルのパス。</param>
    /// <param name="problems">問題の報告先。</param>
    private sealed class Reader(
        YamlMapping root,
        string filePath,
        ImmutableArray<ConfigurationProblem>.Builder problems)
    {
        public ShaderlynConfiguration Read()
        {
            ReportUnknownKeys(root, KnownRootKeys, "設定");
            CheckVersion();

            YamlMapping? unity = ReadSection("unity");

            if (unity is not null)
            {
                ReportUnknownKeys(unity, KnownUnityKeys, "unity:");
            }

            YamlMapping? unreal = ReadSection("unreal");

            if (unreal is not null)
            {
                ReportUnknownKeys(unreal, KnownUnrealKeys, "unreal:");
            }

            YamlMapping? hlsl = ReadSection("hlsl");

            if (hlsl is not null)
            {
                ReportUnknownKeys(hlsl, KnownHlslKeys, "hlsl:");
            }

            ReportNonScalars(root, string.Empty, "version", "environment", "profile");
            ReportNonScalars(unity, "unity: の ", "profile", "project", "editor", "generated", "version", "shader-compiler-backend");
            ReportNonScalars(unreal, "unreal: の ", "engine", "project");
            ReportNonScalars(hlsl, "hlsl: の ", "compiler", "version", "enable-16bit-types", "payload-qualifiers", "default-linkage", "backwards-compatibility", "dxc", "generated");

            YamlMapping? glsl = ReadSection("glsl");

            if (glsl is not null)
            {
                ReportUnknownKeys(glsl, KnownGlslKeys, "glsl:");
            }

            ReportNonScalars(glsl, "glsl: の ", "compiler", "target", "spirv", "auto-map-locations", "auto-map-bindings");

            YamlMapping? godot = ReadSection("godot");

            if (godot is not null)
            {
                ReportUnknownKeys(godot, KnownGodotKeys, "godot:");
            }

            ReportNonScalars(godot, "godot: の ", "project", "renderer");

            YamlMapping? slang = ReadSection("slang");

            if (slang is not null)
            {
                ReportUnknownKeys(slang, KnownSlangKeys, "slang:");
            }

            ReportNonScalars(slang, "slang: の ", "target", "version", "unscoped-enums", "allow-glsl", "experimental-features", "generic-entry-points");

            (ImmutableArray<ConfiguredSymbol> symbols, ImmutableArray<ConfiguredSymbolGroup> groups) = ReadSymbols();

            return new ShaderlynConfiguration
            {
                FilePath = filePath,
                Environment = ReadOptionalScalar(root, "environment"),
                EnvironmentLine = root.TryGetScalar("environment", out YamlScalar? environment) ? environment.Line : 0,
                Profile = ReadProfile(unity),
                UnityProjectPath = ResolvePath(ReadOptionalScalar(unity, "project")),
                UnityEditorPath = ResolvePath(ReadOptionalScalar(unity, "editor")),
                UnityGeneratedDirectory = ResolvePath(ReadOptionalScalar(unity, "generated")),
                UnityVersion = ReadUnityVersion(unity),
                UnityGraphicsApis = unity?.TryGet("graphics-apis", out YamlNode? apisNode) == true && apisNode is YamlMapping ? [] : ReadUnityGraphicsApis(unity),
                UnityPlatformGraphicsApis = ReadUnityPlatformGraphicsApis(unity),
                UnityPlatforms = ReadUnityPlatforms(unity),
                UnityShaderCompilerBackend = ReadUnityShaderCompilerBackend(unity),
                UnrealEngineDirectory = ResolvePath(ReadOptionalScalar(unreal, "engine")),
                UnrealProjectDirectory = ResolvePath(ReadOptionalScalar(unreal, "project")),
                UnrealGeneratedDirectory = ResolvePath(ReadOptionalScalar(unreal, "generated")),
                UnrealVirtualPaths = ReadVirtualPaths(unreal),
                UnrealPermutations = ReadOptionalBoolean(unreal, "permutations", "unreal:"),
                UnrealShaderPlatforms = ReadUnrealShaderPlatforms(unreal, hlsl),
                HlslCompiler = ReadHlslCompiler(hlsl),
                HlslVersion = ReadHlslVersion(hlsl),
                HlslEnable16BitTypes = ReadHlslEnable16BitTypes(hlsl),
                HlslPayloadQualifiers = ReadHlslPayloadQualifiers(hlsl),
                HlslExternalLinkage = ReadHlslExternalLinkage(hlsl),
                HlslBackwardsCompatibility = ReadOptionalBoolean(hlsl, "backwards-compatibility", "hlsl:"),
                HlslDxcPath = ResolvePath(ReadOptionalScalar(hlsl, "dxc")),
                HlslGeneratedDirectory = ResolvePath(ReadOptionalScalar(hlsl, "generated")),
                GlslCompiler = ReadGlslCompiler(glsl),
                GlslTarget = ReadGlslTarget(glsl),
                GlslSpirv = ReadGlslSpirv(glsl),
                GlslAutoMapLocations = ReadOptionalBoolean(glsl, "auto-map-locations", "glsl:") ?? false,
                GlslAutoMapBindings = ReadOptionalBoolean(glsl, "auto-map-bindings", "glsl:") ?? false,
                GodotProjectPath = ResolvePath(ReadOptionalScalar(godot, "project")),
                GodotRenderer = ReadGodotRenderer(godot),
                SlangTarget = ReadSlangName(slang, "target", KnownSlangTargets),
                SlangVersion = ReadSlangName(slang, "version", KnownSlangVersions),
                SlangUnscopedEnums = ReadOptionalBoolean(slang, "unscoped-enums", "slang:") ?? false,
                SlangAllowGlsl = ReadOptionalBoolean(slang, "allow-glsl", "slang:") ?? false,
                SlangExperimentalFeatures = ReadOptionalBoolean(slang, "experimental-features", "slang:") ?? false,
                SlangGenericEntryPoints = ReadOptionalBoolean(slang, "generic-entry-points", "slang:") ?? false,
                SlangCapabilities = slang is null ? [] : ReadStringSequence(slang, "capabilities"),
                Symbols = symbols,
                SymbolGroups = groups,
                Units = CheckSixteenBitTargets(ReadUnits(symbols, groups), ReadHlslEnable16BitTypesQuietly(hlsl)),
                IncludePaths = ReadIncludePaths(),
                Defines = ReadStringSequence("defines"),
                RuleSeverities = ReadRuleSeverities(
                    out ImmutableDictionary<string, ImmutableDictionary<string, string>> options,
                    out ImmutableArray<RuleSeverityPattern> severityPatterns),
                RuleSeverityPatterns = severityPatterns,
                RuleOptions = options,
                ReportMinSeverities = ReadReportMinSeverities(),
                ReportIncludeTrace = ReadReportIncludeTrace(),
                Problems = problems.ToImmutable(),
            };
        }

        /// <summary>設定ファイルのバージョンを確かめる。</summary>
        /// <remarks>バージョンが無いことは誤りにしない。書き始めの障壁を上げないためである。知らないバージョンは報告する。読み方が変わっている可能性があり、何も伝えずに古い解釈を当てはめると意図と違う設定になる。</remarks>
        private void CheckVersion()
        {
            if (!root.TryGetScalar("version", out YamlScalar? version))
            {
                return;
            }

            if (!version.TryGetInt32(out int value))
            {
                problems.Add(new ConfigurationProblem(version.Line, $"version には整数を指定してください ('{version.Value}')。"));
                return;
            }

            if (value > ShaderlynConfiguration.SupportedVersion)
            {
                problems.Add(new ConfigurationProblem(
                    version.Line,
                    $"設定ファイルのバージョン {value} はこのツールより新しいものです "
                    + $"(対応しているバージョン: {ShaderlynConfiguration.SupportedVersion})。"
                    + "解釈できない設定は無視されます。"));
            }
        }

        /// <summary>値を 1 つだけ書くキーに、並びや写像が書かれていないかを確認する。</summary>
        /// <param name="mapping">確かめる写像。無ければ何もしない。</param>
        /// <param name="context">メッセージに含める文脈 (<c>unity:</c> など)。最上位なら空。</param>
        /// <param name="keys">値を 1 つだけ書くキー。</param>
        /// <remarks>型の違う値を黙って捨てない。 <c>environment: [unreal]</c> を読めないまま捨てると、既定の Unity の環境で解析し、設定が効いていないことに気づけない。</remarks>
        private void ReportNonScalars(YamlMapping? mapping, string context, params string[] keys)
        {
            if (mapping is null)
            {
                return;
            }

            foreach (string key in keys)
            {
                if (mapping.TryGet(key, out YamlNode? node) && node is not YamlScalar)
                {
                    problems.Add(new ConfigurationProblem(
                        node.Line, $"{context}{key} には値を 1 つだけ書いてください。並びやキーと値の対は書けません。"));
                }
            }
        }

        /// <summary>写像からスカラーの値を読む。</summary>
        /// <param name="mapping">読む写像。無ければ値も無い。</param>
        /// <param name="key">キー。</param>
        /// <returns>値。無いか空なら <see langword="null"/>。</returns>
        private static string? ReadOptionalScalar(YamlMapping? mapping, string key)
            => mapping is not null && mapping.TryGetScalar(key, out YamlScalar? scalar) && scalar.Value.Length > 0
                ? scalar.Value
                : null;

        /// <summary>最上位の節 (キーと値の対) を読む。</summary>
        /// <param name="key">節の名前。</param>
        /// <returns>節。無いか空なら <see langword="null"/>。</returns>
        private YamlMapping? ReadSection(string key)
        {
            if (!root.TryGet(key, out YamlNode? node) || node is YamlScalar { Value.Length: 0 })
            {
                return null;
            }

            if (node is YamlMapping mapping)
            {
                return mapping;
            }

            problems.Add(new ConfigurationProblem(node.Line, $"{key}: にはキーと値の対を指定してください。"));
            return null;
        }

        /// <summary>レンダーパイプラインのプロファイルを読む。</summary>
        /// <param name="unity"><c>unity:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns>プロファイルの名前。指定が無ければ <see langword="null"/>。</returns>
        /// <remarks>
        /// <para>
        /// 節の外の <c>profile</c> も読む。 v0.1 の設定ファイルをそのまま使えるようにするためである。
        /// ただし、Unity の環境だけの設定であることが分かるよう、<c>unity:</c> の下へ移すよう伝える。
        /// </para>
        /// <para>
        /// 両方あれば <c>unity:</c> の節が勝つ。食い違っていれば、どちらを使ったかを伝える。
        /// </para>
        /// </remarks>
        private string? ReadProfile(YamlMapping? unity)
        {
            string? inSection = ReadOptionalScalar(unity, "profile");

            if (!root.TryGetScalar("profile", out YamlScalar? legacy) || legacy.Value.Length == 0)
            {
                return inSection;
            }

            if (inSection is null)
            {
                problems.Add(new ConfigurationProblem(
                    legacy.Line,
                    "profile は unity: の節の下に書いてください。Unity の環境だけの設定です。"
                    + "節の外の profile も読み込みます。"));
                return legacy.Value;
            }

            problems.Add(new ConfigurationProblem(
                legacy.Line,
                $"profile が節の外と unity: の節の両方にあります。unity: の節の '{inSection}' を使用します。"
                + "節の外の profile は消してください。"));
            return inSection;
        }

        /// <summary>Unreal の仮想パスの割り当て (<c>unreal: virtual-paths</c>) を読む。</summary>
        /// <param name="unreal"><c>unreal:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns>仮想パスから、設定ファイルからの相対で解決したフォルダーへの対応。</returns>
        /// <remarks>
        /// <code>
        /// unreal:
        ///   virtual-paths:
        ///     /Plugin/MyPlugin: Plugins/MyPlugin/Shaders
        /// </code>
        /// </remarks>
        private ImmutableDictionary<string, string> ReadVirtualPaths(YamlMapping? unreal)
        {
            ImmutableDictionary<string, string>.Builder paths = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);

            if (unreal is null || !unreal.TryGet("virtual-paths", out YamlNode? node) || node is YamlScalar { Value.Length: 0 })
            {
                return paths.ToImmutable();
            }

            if (node is not YamlMapping mapping)
            {
                problems.Add(new ConfigurationProblem(node.Line, "unreal: の virtual-paths には、仮想パスとフォルダーの対を書いてください。"));
                return paths.ToImmutable();
            }

            foreach (string key in mapping.Keys)
            {
                if (!key.StartsWith('/'))
                {
                    problems.Add(new ConfigurationProblem(
                        mapping.Entries[key].Line, $"仮想パス '{key}' は / で始めてください (/Plugin/MyPlugin のように)。"));
                }
                else if (mapping.Entries[key] is YamlScalar { Value.Length: > 0 } directory)
                {
                    paths[key] = ResolvePath(directory.Value)!;
                }
                else
                {
                    problems.Add(new ConfigurationProblem(mapping.Entries[key].Line, $"仮想パス '{key}' にはフォルダーを書いてください。"));
                }
            }

            return paths.ToImmutable();
        }

        /// <summary>16 ビットの型を使うか (<c>hlsl: enable-16bit-types</c>) を、問題を報告せずに読む。</summary>
        /// <param name="hlsl"><c>hlsl:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns>読めた値。</returns>
        private static bool? ReadHlslEnable16BitTypesQuietly(YamlMapping? hlsl)
            => hlsl is not null && hlsl.TryGetScalar("enable-16bit-types", out YamlScalar? value) && value.TryGetBoolean(out bool enabled)
                ? enabled
                : null;

        /// <summary>節の中の真偽の値を読む。</summary>
        /// <param name="section">節。無ければ <see langword="null"/>。</param>
        /// <param name="key">キー。</param>
        /// <param name="sectionName">報告に書く節の名前 (<c>unreal:</c>)。</param>
        /// <returns>値。書いていないか、真偽でなければ <see langword="null"/>。</returns>
        private bool? ReadOptionalBoolean(YamlMapping? section, string key, string sectionName)
        {
            if (section is null || !section.TryGetScalar(key, out YamlScalar? value) || value.Value.Length == 0)
            {
                return null;
            }

            if (!value.TryGetBoolean(out bool result))
            {
                problems.Add(new ConfigurationProblem(
                    value.Line, $"{sectionName} の {key} には true か false を指定してください ('{value.Value}')。"));
                return null;
            }

            return result;
        }

        /// <summary>16 ビットの型を使うか (<c>hlsl: enable-16bit-types</c>) を読む。</summary>
        /// <param name="hlsl"><c>hlsl:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns>指定があればその値。無いか読めなければ <see langword="null"/>。</returns>
        private bool? ReadHlslEnable16BitTypes(YamlMapping? hlsl)
        {
            if (hlsl is null || !hlsl.TryGetScalar("enable-16bit-types", out YamlScalar? value) || value.Value.Length == 0)
            {
                return null;
            }

            if (!value.TryGetBoolean(out bool enabled))
            {
                problems.Add(new ConfigurationProblem(
                    value.Line, $"hlsl: の enable-16bit-types には true か false を指定してください ('{value.Value}')。"));
                return null;
            }

            // 16 ビットの型は DXC の HLSL 2018 から。FXC には無い (手元の FXC / DXC 1.8 で確かめた)。
            if (enabled && ReadOptionalScalar(hlsl, "compiler")?.Trim().ToLowerInvariant() == "fxc")
            {
                problems.Add(new ConfigurationProblem(
                    value.Line, "hlsl: の enable-16bit-types は DXC の設定です。compiler が fxc では使用できません (FXC に 16 ビットの型は存在しません)。"));
            }
            else if (enabled && hlsl.TryGetScalar("version", out YamlScalar? version) && version.TryGetInt32(out int number) && number < 2018)
            {
                problems.Add(new ConfigurationProblem(
                    value.Line, $"hlsl: の enable-16bit-types は HLSL 2018 から使用できます (version が {number})。"));
            }

            return enabled;
        }

        /// <summary>ペイロードのアクセス修飾子を必須にするか (<c>hlsl: payload-qualifiers</c>) を読み込む。</summary>
        private bool? ReadHlslPayloadQualifiers(YamlMapping? hlsl)
        {
            if (hlsl is null || !hlsl.TryGetScalar("payload-qualifiers", out YamlScalar? value) || value.Value.Length == 0)
            {
                return null;
            }

            if (value.TryGetBoolean(out bool enabled))
            {
                return enabled;
            }

            problems.Add(new ConfigurationProblem(
                value.Line, $"hlsl: の payload-qualifiers には true か false を指定してください ('{value.Value}')。"));
            return null;
        }

        private bool? ReadHlslExternalLinkage(YamlMapping? hlsl)
        {
            if (hlsl is null || !hlsl.TryGetScalar("default-linkage", out YamlScalar? linkage) || linkage.Value.Length == 0)
            {
                return null;
            }

            switch (linkage.Value.Trim().ToLowerInvariant())
            {
                case "external":
                    return true;

                case "internal":
                    return false;

                default:
                    problems.Add(new ConfigurationProblem(
                        linkage.Line, $"hlsl: の default-linkage には internal か external を指定してください ('{linkage.Value}')。"));
                    return null;
            }
        }

        /// <summary>16 ビットの型を使う設定で、シェーダーモデル 6.2 より前のターゲットの単位を報告する。</summary>
        /// <param name="units">コンパイル単位。</param>
        /// <param name="enabled">16 ビットの型を使うか。</param>
        /// <returns>コンパイル単位 (そのまま)。</returns>
        /// <remarks>DXC は 6.2 より前のターゲットで <c>-enable-16bit-types</c> を拒む。</remarks>
        private ImmutableArray<ConfiguredUnit> CheckSixteenBitTargets(ImmutableArray<ConfiguredUnit> units, bool? enabled)
        {
            if (enabled != true)
            {
                return units;
            }

            foreach (ConfiguredUnit unit in units)
            {
                string[] parts = unit.Target?.Split('_') ?? [];

                if (parts.Length == 3
                    && int.TryParse(parts[1], out int major)
                    && int.TryParse(parts[2], out int minor)
                    && (major * 10) + minor < 62)
                {
                    problems.Add(new ConfigurationProblem(
                        unit.Line, $"16 ビットの型 (hlsl: の enable-16bit-types) はシェーダーモデル 6.2 から使用できます (target が {unit.Target})。"));
                }
            }

            return units;
        }

        /// <summary>シェーダープラットフォーム (<c>unreal: shader-platform</c>) を読む。</summary>
        /// <param name="unreal"><c>unreal:</c> の節。無ければ <see langword="null"/>。</param>
        /// <param name="hlsl"><c>hlsl:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns>指定した順のシェーダープラットフォーム。指定が無い場合は空。</returns>
        private ImmutableArray<string> ReadUnrealShaderPlatforms(YamlMapping? unreal, YamlMapping? hlsl)
        {
            if (unreal is null || !unreal.TryGet("shader-platform", out YamlNode? node))
            {
                return [];
            }

            ImmutableArray<string>.Builder platforms = ImmutableArray.CreateBuilder<string>();

            foreach (YamlNode item in node is YamlSequence sequence ? [.. sequence.Items] : new[] { node })
            {
                if (item is not YamlScalar scalar)
                {
                    problems.Add(new ConfigurationProblem(item.Line, "unreal: の shader-platform には値か、値の並びを指定してください。"));
                }
                else if (scalar.Value.Length > 0 && ReadUnrealShaderPlatform(scalar) is { } platform && !platforms.Contains(platform))
                {
                    platforms.Add(platform);
                }
            }

            if (platforms.Contains("VULKAN_SM6") && hlsl is not null && hlsl.TryGetScalar("compiler", out YamlScalar? compiler) && string.Equals(compiler.Value.Trim(), "fxc", StringComparison.OrdinalIgnoreCase))
            {
                problems.Add(new ConfigurationProblem(compiler.Line, "unreal: の shader-platform が VULKAN_SM6 の場合は、hlsl: の compiler に fxc を指定できません。VULKAN_SM6 は DXC として解析します。"));
            }

            return platforms.ToImmutable();
        }

        /// <summary>シェーダープラットフォームの名前を読む。</summary>
        /// <param name="platform">書かれた値。</param>
        /// <returns><c>PCD3D_SM6</c> か <c>VULKAN_SM6</c>。対応していない名前の場合は <see langword="null"/>。</returns>
        private string? ReadUnrealShaderPlatform(YamlScalar platform)
        {
            string value = platform.Value.Trim().ToUpperInvariant();

            // ターゲットのシェーダーフォーマットの名前 (SF_VULKAN_SM6) でも指定できる。
            value = value.StartsWith("SF_", StringComparison.Ordinal) ? value[3..] : value;

            if (!KnownUnrealShaderPlatforms.Contains(value))
            {
                problems.Add(new ConfigurationProblem(
                    platform.Line, $"unreal: の shader-platform には {string.Join(" / ", KnownUnrealShaderPlatforms)} のどれかを指定してください ('{platform.Value}')。"));
                return null;
            }

            return value;
        }

        /// <summary>コンパイラ (<c>hlsl: compiler</c>) を読む。</summary>
        /// <param name="hlsl"><c>hlsl:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns><c>dxc</c> か <c>fxc</c>。指定が無いか読めなければ <see langword="null"/>。</returns>
        private string? ReadHlslCompiler(YamlMapping? hlsl)
        {
            if (hlsl is null || !hlsl.TryGetScalar("compiler", out YamlScalar? compiler) || compiler.Value.Length == 0)
            {
                return null;
            }

            string value = compiler.Value.Trim().ToLowerInvariant();

            if (value is "dxc" or "fxc")
            {
                return value;
            }

            problems.Add(new ConfigurationProblem(
                compiler.Line, $"hlsl: の compiler には dxc か fxc を指定してください ('{compiler.Value}')。"));
            return null;
        }

        /// <summary>GLSL のコンパイラ (<c>glsl: compiler</c>) を読む。</summary>
        /// <param name="glsl"><c>glsl:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns><c>glslang</c> か <c>glslc</c>。指定が無いか読めなければ <see langword="null"/>。</returns>
        private string? ReadGlslCompiler(YamlMapping? glsl)
        {
            if (glsl is null || !glsl.TryGetScalar("compiler", out YamlScalar? compiler) || compiler.Value.Length == 0)
            {
                return null;
            }

            string value = compiler.Value.Trim().ToLowerInvariant();

            if (value is "glslang" or "glslc")
            {
                return value;
            }

            problems.Add(new ConfigurationProblem(
                compiler.Line, $"glsl: の compiler には glslang か glslc を指定してください ('{compiler.Value}')。"));
            return null;
        }

        /// <summary>GLSL をどちら向けにコンパイルするか (<c>glsl: target</c>) を読む。</summary>
        /// <param name="glsl"><c>glsl:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns><c>vulkan</c> / <c>vulkan1.0</c> ～ <c>vulkan1.4</c> / <c>opengl</c>。指定が無いか読めなければ <see langword="null"/>。</returns>
        private string? ReadGlslTarget(YamlMapping? glsl)
        {
            if (glsl is null || !glsl.TryGetScalar("target", out YamlScalar? target) || target.Value.Length == 0)
            {
                return null;
            }

            string value = target.Value.Trim().ToLowerInvariant();

            if (KnownGlslTargets.Contains(value))
            {
                return value;
            }

            problems.Add(new ConfigurationProblem(
                target.Line, $"glsl: の target には {string.Join(" / ", KnownGlslTargets)} のどれかを指定してください ('{target.Value}')。"));
            return null;
        }

        /// <summary><c>slang:</c> の節の、決まった名前から選ぶ項目を読み込む。</summary>
        /// <param name="slang"><c>slang:</c> の節。存在しない場合は <see langword="null"/>。</param>
        /// <param name="key">項目の名前。</param>
        /// <param name="known">指定できる名前。</param>
        /// <returns>小文字にした名前。指定が存在しないか、指定できない名前の場合は <see langword="null"/>。</returns>
        private string? ReadSlangName(YamlMapping? slang, string key, string[] known)
        {
            if (slang is null || !slang.TryGetScalar(key, out YamlScalar? name) || name.Value.Length == 0)
            {
                return null;
            }

            string value = name.Value.Trim().ToLowerInvariant();

            if (known.Contains(value))
            {
                return value;
            }

            problems.Add(new ConfigurationProblem(
                name.Line, $"slang: の {key} には {string.Join(" / ", known)} のどれかを指定してください ('{name.Value}')。"));
            return null;
        }

        /// <summary>Godot のレンダラー (<c>godot: renderer</c>) を読む。</summary>
        /// <param name="godot"><c>godot:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns><c>forward_plus</c> / <c>mobile</c> / <c>gl_compatibility</c>。指定が無いか読めなければ <see langword="null"/>。</returns>
        private string? ReadGodotRenderer(YamlMapping? godot)
        {
            if (godot is null || !godot.TryGetScalar("renderer", out YamlScalar? renderer) || renderer.Value.Length == 0)
            {
                return null;
            }

            string value = renderer.Value.Trim().ToLowerInvariant();

            if (KnownGodotRenderers.Contains(value))
            {
                return value;
            }

            problems.Add(new ConfigurationProblem(
                renderer.Line, $"godot: の renderer には {string.Join(" / ", KnownGodotRenderers)} のどれかを指定してください ('{renderer.Value}')。"));
            return null;
        }

        /// <summary>SPIR-V のバージョン (<c>glsl: spirv</c>) を読む。</summary>
        /// <param name="glsl"><c>glsl:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns><c>1.0</c> ～ <c>1.6</c>。指定が無いか読めなければ <see langword="null"/>。</returns>
        private string? ReadGlslSpirv(YamlMapping? glsl)
        {
            if (glsl is null || !glsl.TryGetScalar("spirv", out YamlScalar? spirv) || spirv.Value.Length == 0)
            {
                return null;
            }

            string value = spirv.Value.Trim();

            if (KnownSpirvVersions.Contains(value))
            {
                return value;
            }

            problems.Add(new ConfigurationProblem(
                spirv.Line, $"glsl: の spirv には {string.Join(" / ", KnownSpirvVersions)} のどれかを指定してください ('{spirv.Value}')。"));
            return null;
        }

        /// <summary>Unity のバージョン (<c>unity: version</c>) を読む。</summary>
        /// <param name="unity"><c>unity:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns>バージョン。指定が無いか読めなければ <see langword="null"/>。</returns>
        /// <remarks>
        /// <c>6.3</c> / <c>6000.3.0f1</c> / <c>2022.3</c> のように、主番号と副番号が数字で始まるものを受け付ける。
        /// どのバージョンの範囲に当たるかは Unity の環境が決める。
        /// </remarks>
        private string? ReadUnityVersion(YamlMapping? unity)
        {
            if (unity is null || !unity.TryGetScalar("version", out YamlScalar? version) || version.Value.Length == 0)
            {
                return null;
            }

            string[] parts = version.Value.Trim().Split('.');

            if (parts.Length >= 2
                && parts[0].Length > 0 && parts[0].All(char.IsAsciiDigit)
                && parts[1].Length > 0 && char.IsAsciiDigit(parts[1][0]))
            {
                return version.Value.Trim();
            }

            problems.Add(new ConfigurationProblem(
                version.Line, $"unity: の version には 6.3 や 2022.3 のようなバージョンを指定してください ('{version.Value}')。"));
            return null;
        }

        /// <summary>シェーダーをコンパイルするグラフィックス API (<c>unity: graphics-apis</c>) を読む。</summary>
        /// <param name="unity"><c>unity:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns>API の名前 (小文字)。指定が無ければ空。</returns>
        private ImmutableArray<string> ReadUnityGraphicsApis(YamlMapping? unity)
        {
            if (unity is null)
            {
                return [];
            }

            return ReadGraphicsApiNames(unity, "graphics-apis", "graphics-apis");
        }

        /// <summary>グラフィックス API の名前の並びを読む。</summary>
        /// <param name="mapping">並びを持つ節。</param>
        /// <param name="key">並びのキー。</param>
        /// <param name="label">エラーの文に入れる名前。</param>
        /// <returns>API の名前 (小文字)。</returns>
        private ImmutableArray<string> ReadGraphicsApiNames(YamlMapping mapping, string key, string label)
        {
            ImmutableArray<string>.Builder apis = ImmutableArray.CreateBuilder<string>();
            int line = mapping.TryGet(key, out YamlNode? node) ? node.Line : 0;

            foreach (string value in ReadStringSequence(mapping, key))
            {
                string name = value.Trim().ToLowerInvariant() switch
                {
                    "d3d11" => "dx11",
                    "d3d12" => "dx12",
                    { } other => other,
                };

                if (KnownGraphicsApis.Contains(name))
                {
                    apis.Add(name);
                }
                else
                {
                    problems.Add(new ConfigurationProblem(
                        line, $"unity: の {label} に知らない API '{value}' があります ({string.Join(" / ", KnownGraphicsApis)} のどれか)。"));
                }
            }

            return [.. apis.Distinct(StringComparer.Ordinal)];
        }

        /// <summary>プラットフォームごとのグラフィックス API (<c>unity: graphics-apis</c> の対応付け) を読む。</summary>
        /// <param name="unity"><c>unity:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns>プラットフォームの名前から API の名前 (小文字) への対応。並びで書いた場合は空。</returns>
        private ImmutableDictionary<string, ImmutableArray<string>> ReadUnityPlatformGraphicsApis(YamlMapping? unity)
        {
            if (unity is null || !unity.TryGet("graphics-apis", out YamlNode? node) || node is not YamlMapping mapping)
            {
                return ImmutableDictionary<string, ImmutableArray<string>>.Empty;
            }

            ImmutableDictionary<string, ImmutableArray<string>>.Builder result = ImmutableDictionary.CreateBuilder<string, ImmutableArray<string>>(StringComparer.Ordinal);

            foreach (string key in mapping.Keys)
            {
                string platform = key.Trim().ToLowerInvariant();

                if (!KnownPlatforms.Contains(platform))
                {
                    problems.Add(new ConfigurationProblem(
                        mapping.Entries[key].Line, $"unity: の graphics-apis に知らないプラットフォーム '{key}' があります ({string.Join(" / ", KnownPlatforms)} のどれか)。"));
                    continue;
                }

                result[platform] = ReadGraphicsApiNames(mapping, key, $"graphics-apis の {key}");
            }

            return result.ToImmutable();
        }

        /// <summary>シェーダーをビルドするプラットフォーム (<c>unity: platforms</c>) を読む。</summary>
        /// <param name="unity"><c>unity:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns>プラットフォームの名前 (小文字)。指定が存在しなければ空。</returns>
        private ImmutableArray<string> ReadUnityPlatforms(YamlMapping? unity)
        {
            if (unity is null)
            {
                return [];
            }

            ImmutableArray<string>.Builder platforms = ImmutableArray.CreateBuilder<string>();
            int line = unity.TryGet("platforms", out YamlNode? node) ? node.Line : 0;

            foreach (string value in ReadStringSequence(unity, "platforms"))
            {
                string name = value.Trim().ToLowerInvariant();

                if (KnownPlatforms.Contains(name))
                {
                    platforms.Add(name);
                }
                else
                {
                    problems.Add(new ConfigurationProblem(
                        line, $"unity: の platforms に知らないプラットフォーム '{value}' があります ({string.Join(" / ", KnownPlatforms)} のどれか)。"));
                }
            }

            return [.. platforms.Distinct(StringComparer.Ordinal)];
        }

        /// <summary>Shader Compiler Backend (<c>unity: shader-compiler-backend</c>) を読む。</summary>
        /// <param name="unity"><c>unity:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns><c>fxc</c> か <c>dxc</c>。指定が無いか読めなければ <see langword="null"/>。</returns>
        private string? ReadUnityShaderCompilerBackend(YamlMapping? unity)
        {
            if (unity is null || !unity.TryGetScalar("shader-compiler-backend", out YamlScalar? backend) || backend.Value.Length == 0)
            {
                return null;
            }

            string value = backend.Value.Trim().ToLowerInvariant();

            if (value is "dxc" or "fxc")
            {
                return value;
            }

            problems.Add(new ConfigurationProblem(
                backend.Line, $"unity: の shader-compiler-backend には dxc か fxc を指定してください ('{backend.Value}')。"));
            return null;
        }

        /// <summary>HLSL の言語のバージョン (<c>hlsl: version</c>、DXC の <c>-HV</c>) を読む。</summary>
        /// <param name="hlsl"><c>hlsl:</c> の節。無ければ <see langword="null"/>。</param>
        /// <returns>2016 / 2017 / 2018 / 2021。指定が無いか読めなければ <see langword="null"/>。</returns>
        /// <remarks>DXC 1.8 は 2015 をコンパイルできない (言語サービス専用) ので、受け付けない。</remarks>
        private int? ReadHlslVersion(YamlMapping? hlsl)
        {
            if (hlsl is null || !hlsl.TryGetScalar("version", out YamlScalar? version) || version.Value.Length == 0)
            {
                return null;
            }

            if (version.TryGetInt32(out int value) && value is 2016 or 2017 or 2018 or 2021)
            {
                return value;
            }

            // 確定前の次のバージョン (DXC の -HV 202x)。DXC は __HLSL_VERSION を 2029 にする。
            if (version.Value == "202x")
            {
                return 2029;
            }

            problems.Add(new ConfigurationProblem(
                version.Line, $"hlsl: の version には 2016 / 2017 / 2018 / 2021 / 202x のどれかを指定してください ('{version.Value}')。"));
            return null;
        }

        /// <summary>構成を切り替えるシンボル (<c>symbols:</c>) を読む。</summary>
        /// <returns>シンボルと、同時には有効にならない組。</returns>
        /// <remarks>
        /// <code>
        /// symbols:
        ///   - name: QUALITY
        ///     values: [0, 1, 2]          # 省略すると「定義されているか・いないか」
        ///   - name: USE_FOG
        ///   - one-of: [MODE_A, MODE_B]   # 同時には有効にならず、どれか 1 つは有効
        ///   - at-most-one: [FX_A, FX_B]  # 同時には有効にならない
        /// </code>
        /// 組に書いた名前は、<c>name</c> で宣言していなくても構成を切り替えるシンボルになる。
        /// </remarks>
        private (ImmutableArray<ConfiguredSymbol> Symbols, ImmutableArray<ConfiguredSymbolGroup> Groups) ReadSymbols()
        {
            ImmutableArray<ConfiguredSymbol>.Builder symbols = ImmutableArray.CreateBuilder<ConfiguredSymbol>();
            ImmutableArray<ConfiguredSymbolGroup>.Builder groups = ImmutableArray.CreateBuilder<ConfiguredSymbolGroup>();

            foreach (YamlMapping item in ReadMappingSequence("symbols"))
            {
                ReportUnknownKeys(item, KnownSymbolKeys, "symbols の要素");
                ReportNonScalars(item, "symbols の要素の ", "name");

                string[] kinds = [.. new[] { "name", "one-of", "at-most-one" }.Where(item.Entries.ContainsKey)];

                if (kinds.Length != 1)
                {
                    problems.Add(new ConfigurationProblem(
                        item.Line, "symbols の要素には name / one-of / at-most-one のどれか 1 つを書いてください。"));
                    continue;
                }

                if (kinds[0] == "name")
                {
                    if (ReadSymbol(item) is { } symbol)
                    {
                        if (symbols.Any(s => s.Name == symbol.Name))
                        {
                            problems.Add(new ConfigurationProblem(symbol.Line, $"シンボル '{symbol.Name}' が 2 回宣言されています。"));
                            continue;
                        }

                        symbols.Add(symbol);
                    }

                    continue;
                }

                if (item.Entries[kinds[0]] is not YamlSequence members
                    || members.Items.Length < 2
                    || members.Items.Any(m => m is not YamlScalar { Value.Length: > 0 }))
                {
                    problems.Add(new ConfigurationProblem(item.Line, $"{kinds[0]} にはシンボルの名前を 2 つ以上並べてください。"));
                    continue;
                }

                groups.Add(new ConfiguredSymbolGroup(
                    [.. members.Items.Cast<YamlScalar>().Select(m => m.Value)],
                    RequiresOne: kinds[0] == "one-of",
                    item.Line));
            }

            foreach (ConfiguredSymbolGroup group in groups)
            {
                foreach (string name in group.Symbols.Where(n => symbols.FirstOrDefault(s => s.Name == n) is { Values.IsEmpty: false }))
                {
                    problems.Add(new ConfigurationProblem(
                        group.Line, $"値を持つシンボル '{name}' は組に入れられません。値ごとの構成はもともと同時には有効になりません。"));
                }
            }

            return (symbols.ToImmutable(), groups.ToImmutable());
        }

        /// <summary><c>symbols:</c> の <c>name</c> の要素を読む。</summary>
        /// <param name="item">要素。</param>
        /// <returns>シンボル。読めなければ <see langword="null"/>。</returns>
        private ConfiguredSymbol? ReadSymbol(YamlMapping item)
        {
            if (!item.TryGetScalar("name", out YamlScalar? name) || name.Value.Length == 0)
            {
                // 値が 1 つでないものは ReportNonScalars が報告している。
                if (item.Entries["name"] is YamlScalar)
                {
                    problems.Add(new ConfigurationProblem(item.Line, "symbols の name にはシンボルの名前を書いてください。"));
                }

                return null;
            }

            if (!item.TryGet("values", out YamlNode? valuesNode))
            {
                return new ConfiguredSymbol(name.Value, [], name.Line);
            }

            List<int> values = [];

            if (valuesNode is YamlSequence sequence)
            {
                foreach (YamlNode value in sequence.Items)
                {
                    if (value is YamlScalar scalar && scalar.TryGetInt32(out int number))
                    {
                        if (!values.Contains(number))
                        {
                            values.Add(number);
                        }
                    }
                    else
                    {
                        problems.Add(new ConfigurationProblem(value.Line, $"シンボル '{name.Value}' の values には整数を並べてください。"));
                        return null;
                    }
                }
            }

            if (values.Count < 2)
            {
                problems.Add(new ConfigurationProblem(
                    valuesNode.Line, $"シンボル '{name.Value}' の values には、とりうる値を 2 つ以上並べてください。"));
                return null;
            }

            return new ConfiguredSymbol(name.Value, [.. values], name.Line);
        }

        /// <summary>コンパイル単位 (<c>units:</c>) を読む。</summary>
        /// <param name="symbols">宣言したシンボル。単位が使うシンボルの名前を確かめる。</param>
        /// <param name="groups">宣言した組。</param>
        /// <returns>単位。</returns>
        /// <remarks>
        /// <code>
        /// units:
        ///   - files: Shaders/**/*.hlsl
        ///     entry: MainPS
        ///     target: ps_6_6
        ///     defines: [USE_FOO=1]
        ///     symbols: [QUALITY]
        /// </code>
        /// </remarks>
        private ImmutableArray<ConfiguredUnit> ReadUnits(
            ImmutableArray<ConfiguredSymbol> symbols,
            ImmutableArray<ConfiguredSymbolGroup> groups)
        {
            ImmutableArray<ConfiguredUnit>.Builder units = ImmutableArray.CreateBuilder<ConfiguredUnit>();
            string baseDirectory = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? string.Empty;

            HashSet<string> declared = [.. symbols.Select(s => s.Name), .. groups.SelectMany(g => g.Symbols)];

            foreach (YamlMapping item in ReadMappingSequence("units"))
            {
                ReportUnknownKeys(item, KnownUnitKeys, "units の要素");
                ReportNonScalars(item, "units の要素の ", "files", "entry", "target", "stage");

                if (ReadOptionalScalar(item, "files") is not { } files)
                {
                    // 書いてあるのに値が 1 つでないものは、上で報告している。
                    if (!item.Entries.ContainsKey("files"))
                    {
                        problems.Add(new ConfigurationProblem(item.Line, "units の要素には files (対象のファイルの glob) を書いてください。"));
                    }

                    continue;
                }

                string? target = ReadOptionalScalar(item, "target");

                if (target is not null && !TargetPattern.IsMatch(target))
                {
                    problems.Add(new ConfigurationProblem(
                        item.Entries["target"].Line,
                        $"target '{target}' を解釈できません。ps_6_6 のように、ステージ (ps / vs / gs / hs / ds / cs / lib / ms / as) と"
                        + "シェーダーモデルを書いてください。"));
                    target = null;
                }

                string? stage = ReadOptionalScalar(item, "stage");

                if (stage is not null && !KnownStages.Contains(stage))
                {
                    problems.Add(new ConfigurationProblem(
                        item.Entries["stage"].Line,
                        $"stage '{stage}' を解釈できません。slangc の -stage と同じ名前 ({string.Join(" / ", KnownStages)}) を書いてください。"));
                    stage = null;
                }

                ImmutableArray<string>? unitSymbols = null;

                if (item.TryGet("symbols", out YamlNode? _))
                {
                    unitSymbols = ReadStringSequence(item, "symbols");

                    foreach (string name in unitSymbols.Value.Where(n => !declared.Contains(n)))
                    {
                        problems.Add(new ConfigurationProblem(
                            item.Entries["symbols"].Line, $"シンボル '{name}' は symbols: で宣言されていません。"));
                    }
                }

                units.Add(new ConfiguredUnit(files, baseDirectory, item.Line)
                {
                    Entry = ReadOptionalScalar(item, "entry"),
                    Target = target,
                    Stage = stage,
                    Defines = ReadStringSequence(item, "defines"),
                    Symbols = unitSymbols,
                });
            }

            return units.ToImmutable();
        }

        /// <summary>最上位の、写像の並びを読む。</summary>
        /// <param name="key">キー。</param>
        /// <returns>写像の要素。写像でない要素は報告して飛ばす。</returns>
        private IEnumerable<YamlMapping> ReadMappingSequence(string key)
        {
            if (!root.TryGet(key, out YamlNode? node) || node is YamlScalar { Value.Length: 0 })
            {
                yield break;
            }

            if (node is not YamlSequence sequence)
            {
                problems.Add(new ConfigurationProblem(node.Line, $"{key} には要素の並びを指定してください。"));
                yield break;
            }

            foreach (YamlNode item in sequence.Items)
            {
                if (item is YamlMapping mapping)
                {
                    yield return mapping;
                }
                else
                {
                    problems.Add(new ConfigurationProblem(item.Line, $"{key} の要素にはキーと値の対を書いてください。"));
                }
            }
        }

        /// <summary>設定ファイルからの相対パスを解決する。</summary>
        /// <param name="path">設定に書かれたパス。</param>
        /// <returns>絶対パス。指定が無ければ <see langword="null"/>。</returns>
        private string? ResolvePath(string? path)
        {
            if (path is null)
            {
                return null;
            }

            string? baseDirectory = Path.GetDirectoryName(Path.GetFullPath(filePath));

            return string.IsNullOrEmpty(baseDirectory)
                ? path
                : Path.GetFullPath(Path.Combine(baseDirectory, path));
        }

        /// <summary><c>include-paths</c> を読み、設定ファイルからの相対で解決する。</summary>
        /// <returns>絶対パスに直した探索パス。</returns>
        /// <remarks>相対の基点は設定ファイルの場所である。実行時の作業フォルダーを基点にすると、どこから実行したかによって解決結果が変わり、CI とローカルで挙動が食い違う。</remarks>
        private ImmutableArray<string> ReadIncludePaths()
        {
            string? baseDirectory = Path.GetDirectoryName(Path.GetFullPath(filePath));

            return
            [
                .. ReadStringSequence("include-paths")
                    .Select(path => string.IsNullOrEmpty(baseDirectory)
                        ? path
                        : Path.GetFullPath(Path.Combine(baseDirectory, path)))
            ];
        }

        private ImmutableArray<string> ReadStringSequence(string key) => ReadStringSequence(root, key);

        private ImmutableArray<string> ReadStringSequence(YamlMapping mapping, string key)
        {
            if (!mapping.TryGet(key, out YamlNode? node))
            {
                return [];
            }

            if (node is YamlScalar { Value.Length: 0 })
            {
                return [];
            }

            if (node is not YamlSequence sequence)
            {
                problems.Add(new ConfigurationProblem(node.Line, $"{key} には値の並びを指定してください。"));
                return [];
            }

            ImmutableArray<string>.Builder values = ImmutableArray.CreateBuilder<string>();

            foreach (YamlNode item in sequence.Items)
            {
                if (item is YamlScalar scalar)
                {
                    values.Add(scalar.Value);
                }
                else
                {
                    problems.Add(new ConfigurationProblem(item.Line, $"{key} の要素は文字列でなければなりません。"));
                }
            }

            return values.ToImmutable();
        }

        /// <summary><c>rules</c> の内容を読む。</summary>
        /// <param name="options">読み取ったルール固有のオプション。</param>
        /// <param name="patterns">ルール ID の正規表現と重要度 (書いた順)。</param>
        /// <returns>ルール ID から重要度への対応。</returns>
        /// <remarks>
        /// 2 通りの書き方を受け付ける。キーを <c>/</c> で囲むと、ルール ID の正規表現になる (重要度だけを書ける)。
        /// <code>
        /// rules:
        ///   /SL.*/: error
        ///   SL1003: error
        ///   CF0411:
        ///     severity: warning
        ///     options: { maxSamplers: 8 }
        /// </code>
        /// </remarks>
        private ImmutableDictionary<string, DiagnosticSeverity> ReadRuleSeverities(
            out ImmutableDictionary<string, ImmutableDictionary<string, string>> options,
            out ImmutableArray<RuleSeverityPattern> patterns)
        {
            ImmutableDictionary<string, DiagnosticSeverity>.Builder severities =
                ImmutableDictionary.CreateBuilder<string, DiagnosticSeverity>(StringComparer.OrdinalIgnoreCase);
            ImmutableDictionary<string, ImmutableDictionary<string, string>>.Builder optionBuilder =
                ImmutableDictionary.CreateBuilder<string, ImmutableDictionary<string, string>>(
                    StringComparer.OrdinalIgnoreCase);
            ImmutableArray<RuleSeverityPattern>.Builder patternBuilder = ImmutableArray.CreateBuilder<RuleSeverityPattern>();

            if (root.TryGet("rules", out YamlNode? node) && node is YamlMapping rules)
            {
                foreach (string ruleId in rules.Keys)
                {
                    YamlNode value = rules.Entries[ruleId];

                    if (ruleId.Length >= 2 && ruleId[0] == '/' && ruleId[^1] == '/')
                    {
                        ReadRulePattern(ruleId, value, patternBuilder);
                        continue;
                    }

                    switch (value)
                    {
                        case YamlScalar scalar:
                            AddSeverity(severities, ruleId, scalar);
                            break;

                        case YamlMapping detail:
                            ReadRuleDetail(ruleId, detail, severities, optionBuilder);
                            break;

                        default:
                            problems.Add(new ConfigurationProblem(
                                value.Line, $"ルール {ruleId} の設定を解釈できません。"));
                            break;
                    }
                }
            }
            else if (node is not null and not YamlScalar { Value.Length: 0 })
            {
                problems.Add(new ConfigurationProblem(node.Line, "rules にはルール ID と設定の対を指定してください。"));
            }

            options = optionBuilder.ToImmutable();
            patterns = patternBuilder.ToImmutable();
            return severities.ToImmutable();
        }

        /// <summary><c>rules:</c> の、ルール ID を正規表現で書いた項目 (<c>/SL.*/: error</c>) を読む。</summary>
        /// <param name="key">書かれたキー (<c>/</c> で囲んだもの)。</param>
        /// <param name="value">値。重要度か、<c>severity</c> だけを持つ写像。</param>
        /// <param name="patterns">読んだものを足す先。</param>
        /// <remarks> <c>options</c> は書けない。オプションはルールごとに意味が違うので、まとめて渡すとどのルールにも合わない値を渡すことになる。</remarks>
        private void ReadRulePattern(string key, YamlNode value, ImmutableArray<RuleSeverityPattern>.Builder patterns)
        {
            YamlScalar? scalar = value as YamlScalar;

            if (value is YamlMapping detail)
            {
                ReportUnknownKeys(detail, ["severity", "options"], $"ルール {key}");
                ReportNonScalars(detail, $"ルール {key} の ", "severity");

                if (detail.TryGet("options", out YamlNode? optionsNode))
                {
                    problems.Add(new ConfigurationProblem(
                        optionsNode.Line, $"ルール {key} には options を書けません。正規表現で指定したルールには重要度だけを書けます。"));
                }

                detail.TryGetScalar("severity", out scalar);
            }

            if (scalar is null)
            {
                if (value is not YamlMapping)
                {
                    problems.Add(new ConfigurationProblem(value.Line, $"ルール {key} の設定を解釈できません。"));
                }

                return;
            }

            if (!TryParseSeverity(scalar.Value, out DiagnosticSeverity severity))
            {
                problems.Add(new ConfigurationProblem(
                    scalar.Line,
                    $"ルール {key} の重要度 '{scalar.Value}' を解釈できません。"
                    + "none, info, warning, error のいずれかを指定してください。"));
                return;
            }

            try
            {
                patterns.Add(new RuleSeverityPattern(key[1..^1], severity));
            }
            catch (ArgumentException exception)
            {
                problems.Add(new ConfigurationProblem(
                    value.Line, $"ルール {key} を正規表現として解析できません: {exception.Message}"));
            }
        }

        /// <summary>出力に出す指摘の最低の重要度 (<c>report: min-severity</c>) を読む。</summary>
        /// <returns>出力形式の名前から重要度への対応。すべての形式に同じ値なら空文字のキー。</returns>
        /// <remarks>
        /// <code>
        /// report:
        ///   min-severity: warning      # すべての形式
        /// report:
        ///   min-severity:              # 形式ごと (書かなかった形式はすべての指摘を出す)
        ///     text: error
        ///     sarif: info
        /// </code>
        /// </remarks>
        /// <summary>ヘッダの中の指摘に、取り込んだ経路をどこまで出すか (<c>report: include-trace</c>) を読む。</summary>
        /// <returns><c>none</c> / <c>first</c> / <c>all</c>。書いていなければ <see langword="null"/>。</returns>
        /// <remarks><c>report:</c> の形の誤りは <see cref="ReadReportMinSeverities"/> が伝えるので、ここでは伝えない。</remarks>
        private string? ReadReportIncludeTrace()
        {
            if (!root.TryGet("report", out YamlNode? node)
                || node is not YamlMapping report
                || report.Entries.GetValueOrDefault("include-trace") is not { } value)
            {
                return null;
            }

            if (value is YamlScalar { Value: "none" or "first" or "all" } scalar)
            {
                return scalar.Value;
            }

            problems.Add(new ConfigurationProblem(value.Line, "report: の include-trace には none, first, all のいずれかを指定してください。"));
            return null;
        }

        private ImmutableDictionary<string, DiagnosticSeverity> ReadReportMinSeverities()
        {
            ImmutableDictionary<string, DiagnosticSeverity>.Builder severities =
                ImmutableDictionary.CreateBuilder<string, DiagnosticSeverity>(StringComparer.OrdinalIgnoreCase);
            YamlMapping? report = ReadSection("report");

            if (report is null)
            {
                return severities.ToImmutable();
            }

            ReportUnknownKeys(report, KnownReportKeys, "report:");

            switch (report.Entries.GetValueOrDefault("min-severity"))
            {
                case null:
                case YamlScalar { Value.Length: 0 }:
                    break;

                case YamlScalar scalar:
                    AddReportSeverity(severities, string.Empty, scalar);
                    break;

                case YamlMapping formats:
                    ReportUnknownKeys(formats, KnownReportFormats, "report: の min-severity ");

                    foreach (string format in formats.Keys.Where(k => KnownReportFormats.Contains(k, StringComparer.Ordinal)))
                    {
                        if (formats.Entries[format] is YamlScalar value)
                        {
                            AddReportSeverity(severities, format, value);
                        }
                        else
                        {
                            problems.Add(new ConfigurationProblem(
                                formats.Entries[format].Line, $"report: の min-severity の {format} には重要度を 1 つ指定してください。"));
                        }
                    }

                    break;

                case YamlNode other:
                    problems.Add(new ConfigurationProblem(
                        other.Line,
                        "report: の min-severity には、重要度 (info, warning, error) か、出力形式と重要度の対を指定してください。"));
                    break;
            }

            return severities.ToImmutable();
        }

        private void AddReportSeverity(
            ImmutableDictionary<string, DiagnosticSeverity>.Builder severities,
            string format,
            YamlScalar scalar)
        {
            if (TryParseSeverity(scalar.Value, out DiagnosticSeverity severity) && severity != DiagnosticSeverity.None)
            {
                severities[format] = severity;
                return;
            }

            problems.Add(new ConfigurationProblem(
                scalar.Line,
                $"report: の min-severity{(format.Length == 0 ? string.Empty : " の " + format)} の重要度 '{scalar.Value}' を解釈できません。"
                + "info, warning, error のいずれかを指定してください。"));
        }

        private void ReadRuleDetail(
            string ruleId,
            YamlMapping detail,
            ImmutableDictionary<string, DiagnosticSeverity>.Builder severities,
            ImmutableDictionary<string, ImmutableDictionary<string, string>>.Builder optionBuilder)
        {
            ReportUnknownKeys(detail, ["severity", "options"], $"ルール {ruleId}");
            ReportNonScalars(detail, $"ルール {ruleId} の ", "severity");

            if (detail.TryGetScalar("severity", out YamlScalar? severity))
            {
                AddSeverity(severities, ruleId, severity);
            }

            if (!detail.TryGet("options", out YamlNode? optionsNode))
            {
                return;
            }

            if (optionsNode is not YamlMapping optionsMapping)
            {
                problems.Add(new ConfigurationProblem(
                    optionsNode.Line, $"ルール {ruleId} の options にはキーと値の対を指定してください。"));
                return;
            }

            ImmutableDictionary<string, string>.Builder values =
                ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string optionName in optionsMapping.Keys)
            {
                if (optionsMapping.Entries[optionName] is YamlScalar optionValue)
                {
                    values[optionName] = optionValue.Value;
                }
                else
                {
                    problems.Add(new ConfigurationProblem(
                        optionsMapping.Entries[optionName].Line,
                        $"ルール {ruleId} の options の値は文字列でなければなりません。"));
                }
            }

            optionBuilder[ruleId] = values.ToImmutable();
        }

        private void AddSeverity(
            ImmutableDictionary<string, DiagnosticSeverity>.Builder severities,
            string ruleId,
            YamlScalar scalar)
        {
            if (TryParseSeverity(scalar.Value, out DiagnosticSeverity severity))
            {
                severities[ruleId] = severity;
                return;
            }

            problems.Add(new ConfigurationProblem(
                scalar.Line,
                $"ルール {ruleId} の重要度 '{scalar.Value}' を解釈できません。"
                + "none, info, warning, error のいずれかを指定してください。"));
        }

        /// <summary>認識できないキーを報告する。</summary>
        /// <param name="mapping">検査する写像。</param>
        /// <param name="knownKeys">認識するキー。</param>
        /// <param name="context">メッセージに含める文脈。</param>
        /// <remarks>綴りを間違えたキーを、何も伝えずに無視してはならない。「設定したつもりで効いていない」ことに気づけないまま運用されるのは、設定を書けないことよりも悪い。</remarks>
        private void ReportUnknownKeys(YamlMapping mapping, string[] knownKeys, string context)
        {
            foreach (string key in mapping.Keys)
            {
                if (!knownKeys.Contains(key, StringComparer.Ordinal))
                {
                    problems.Add(new ConfigurationProblem(
                        mapping.Entries[key].Line,
                        $"{context}{(context.EndsWith(':') ? " " : string.Empty)}に指定できないキー '{key}' があります。"
                        + $"指定できるキー: {string.Join(", ", knownKeys)}"));
                }
            }
        }
    }

    /// <summary>重要度の綴りを解釈する。</summary>
    /// <param name="text">設定に書かれた文字列。</param>
    /// <param name="severity">解釈できた重要度。</param>
    /// <returns>解釈できた場合は <see langword="true"/>。</returns>
    private static bool TryParseSeverity(string text, out DiagnosticSeverity severity)
        => Enum.TryParse(text, ignoreCase: true, out severity);
}
