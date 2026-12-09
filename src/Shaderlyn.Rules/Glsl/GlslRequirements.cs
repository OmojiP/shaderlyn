using System.Globalization;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Glsl;
using Shaderlyn.Semantics;

namespace Shaderlyn.Rules.Glsl;

// GLSL のプロファイルの組み合わせ (glslang の EProfile のマスク)。
[Flags]
internal enum GlslProfileMask
{
    // プロファイルの無いデスクトップ (1.50 より前)。glslang の ENoProfile。
    None = 1,

    // デスクトップのコアプロファイル (1.50 以降)。
    Core = 2,

    // デスクトップの互換プロファイル。
    Compatibility = 4,

    // ES。
    Es = 8,

    // ES 以外 (glslang の ~EEsProfile)。
    NotEs = None | Core | Compatibility,

    // すべて。
    All = NotEs | Es,
}

// 1 つの GLSL の木について、glslang の TParseVersions の検査 (バージョン・プロファイル・拡張・ステージ・SPIR-V) を行う道具。
// glslang 16.6.0 の Versions.cpp を移したもの。
// glslang の検査は profileRequires(loc, EEsProfile, 310, ext, "feature") のように書かれている。
// 同じ形の呼び出しにしておけば、glslang の検査をそのまま移せる。
// 拡張の振る舞いが warn のときに glslang が出す警告は出さない (使えるものとして扱う)。
internal sealed partial class GlslRequirements
{
    private readonly SyntaxTreeAnalysisContext _context;
    private readonly ShaderCompilation _compilation;
    private readonly HashSet<(string? File, int Start, string Message)> _reported;

    private GlslRequirements(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        ShaderSyntaxTree tree,
        GlslLanguageOptions language,
        int version,
        HashSet<(string? File, int Start, string Message)> reported)
    {
        _context = context;
        _compilation = compilation;
        _reported = reported;
        Version = version;
        IsEs = language.Profile == GlslProfile.Es;
        Profile = IsEs ? GlslProfileMask.Es
            : version < 150 ? GlslProfileMask.None
            : language.Profile == GlslProfile.Compatibility ? GlslProfileMask.Compatibility
            : GlslProfileMask.Core;
        Stage = language.Stage;
        Vulkan = language.Vulkan;
        SpirvVersion = language.SpirvVersion;
        AutoMapLocations = language.AutoMapLocations;
        AutoMapBindings = language.AutoMapBindings;
        IncludeRequiresExtension = language.IncludeRequiresExtension;
        Extensions = new GlslExtensionTimeline(tree);
    }

    // 言語のバージョン。
    public int Version { get; }

    // ES か。
    public bool IsEs { get; }

    // プロファイル。
    public GlslProfileMask Profile { get; }

    // ステージ。
    public GlslShaderStage? Stage { get; }

    // Vulkan 向けか。分からなければ null。
    public bool? Vulkan { get; }

    // 作る SPIR-V のバージョン (1.3 なら 103)。作らなければ 0、分からなければ null。
    public int? SpirvVersion { get; }

    // 入力と出力の location をコンパイラが決めるか (glslang の --auto-map-locations)。
    public bool AutoMapLocations { get; }

    // uniform と buffer の binding をコンパイラが決めるか (glslang の --auto-map-bindings)。
    public bool AutoMapBindings { get; }

    // 拡張を有効にしていない #include を誤りにするか (設定ファイルの glsl: compiler: glslang)。
    public bool IncludeRequiresExtension { get; }

    // 位置ごとの拡張の振る舞い。
    public GlslExtensionTimeline Extensions { get; }

    // 木から作る。言語のバージョンが分からない木 (取り込まれる断片) なら作らない。
    // program は木。
    // reported は報告済みの位置と文。木をまたいで重ねて報告しないために、呼ぶ側で 1 つ持つ。
    // 道具。作れなければ null。
    public static GlslRequirements? Create(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        HashSet<(string? File, int Start, string Message)> reported)
        => program.Tree.Language is GlslLanguageOptions { Version: { } version } language
            ? new GlslRequirements(context, compilation, program.Tree, language, version, reported)
            : null;

    // トークンの時点で拡張を有効にしているか (glslang の extensionTurnedOn)。
    // extension は拡張の名前。
    // at は位置のトークン。
    // 有効なら true。
    public bool IsOn(string extension, ShaderSyntaxToken at) => Extensions.IsOn(extension, at);

    // そのプロファイルなら、バージョンが minVersion 以上か、拡張のどれかを有効にしていなければならない (glslang の profileRequires)。
    // at は位置のトークン。
    // profiles は検査するプロファイル。
    // minVersion は使えるバージョン。0 ならバージョンでは使えない (拡張が要る)。
    // extensions は使えるようにする拡張。
    // feature は機能の名前。文に入れる。
    public void ProfileRequires(ShaderSyntaxToken at, GlslProfileMask profiles, int minVersion, IReadOnlyList<string> extensions, string feature)
    {
        if ((Profile & profiles) == 0
            || (minVersion > 0 && Version >= minVersion)
            || extensions.Any(e => IsOn(e, at)))
        {
            return;
        }

        List<string> ways = [];

        if (minVersion > 0)
        {
            ways.Add($"#version {minVersion}{(IsEs ? " es" : string.Empty)} 以降にする");
        }

        if (extensions.Count > 0)
        {
            ways.Add($"拡張 {string.Join("・", extensions)} {(extensions.Count > 1 ? "のどれかを" : "を")}有効にする");
        }

        string hint = ways.Count > 0 ? $"{string.Join("か、", ways)}と使用できます。" : string.Empty;
        Report(GlslRuleDescriptors.NotAvailable, at, $"{feature} は {DescribeVersion()} では使用できません。{hint}");
    }

    // そのプロファイルでなければならない (glslang の requireProfile)。
    // at は位置のトークン。
    // profiles は使えるプロファイル。
    // feature は機能の名前。
    public void RequireProfile(ShaderSyntaxToken at, GlslProfileMask profiles, string feature)
    {
        if ((Profile & profiles) == 0)
        {
            Report(GlslRuleDescriptors.NotAvailable, at, $"{feature} は {DescribeProfile()} では使用できません。");
        }
    }

    // 拡張のどれかを有効にしていなければならない (glslang の requireExtensions)。
    // at は位置のトークン。
    // extensions は拡張。
    // feature は機能の名前。
    // 有効にしていれば true。
    public bool RequireExtensions(ShaderSyntaxToken at, IReadOnlyList<string> extensions, string feature)
    {
        if (extensions.Count == 0 || extensions.Any(e => IsOn(e, at)))
        {
            return true;
        }

        string message = extensions.Count == 1
            ? $"{feature} を使用するには、拡張 {extensions[0]} を有効にしてください (#extension {extensions[0]} : enable)。"
            : $"{feature} を使用するには、拡張 {string.Join("・", extensions)} のどれかを有効にしてください。";
        ReportWithFix(GlslRuleDescriptors.NotAvailable, at, extensions.Count == 1 ? EnableExtensionFix(at, extensions[0]) : null, message);
        return false;
    }

    // そのステージでなければならない (glslang の requireStage)。
    // at は位置のトークン。
    // stages は使えるステージ。
    // feature は機能の名前。
    public void RequireStage(ShaderSyntaxToken at, IReadOnlyCollection<GlslShaderStage> stages, string feature)
    {
        if (Stage is { } stage && !stages.Contains(stage))
        {
            Report(GlslRuleDescriptors.NotAvailableInStage, at, feature, DescribeStage(stage));
        }
    }

    // SPIR-V のバージョンが minimum 以上でなければならない (glslang の「requires SPIR-V 1.3」)。
    // at は位置のトークン。
    // minimum は要る SPIR-V のバージョン (1.3 なら 103)。
    // feature は機能の名前。
    // SPIR-V を作らない (0) か、バージョンが分からなければ何もしない。
    public void RequireSpirv(ShaderSyntaxToken at, int minimum, string feature)
    {
        if (SpirvVersion is { } current && current > 0 && current < minimum)
        {
            Report(
                GlslRuleDescriptors.NotAvailable,
                at,
                $"{feature} は SPIR-V {DescribeSpirv(minimum)} 以降が必要です (今は {DescribeSpirv(current)})。設定ファイルの glsl: target か glsl: spirv で SPIR-V のバージョンを上げてください。");
        }
    }

    // 拡張を有効にする行 (#extension X : enable) を加える修正を作る。
    // at は報告する位置のトークン。
    // extension は有効にする拡張。
    // 修正。作れない場合は null。
    // 同じファイルの #version の行の次に加える。#version が無ければファイルの先頭に加える。
    // ファイルにその拡張の #extension がすでにある場合は作らない (後ろの行の disable などで打ち消され、指摘が消えないことがある)。
    private static DiagnosticFix? EnableExtensionFix(ShaderSyntaxToken at, string extension)
    {
        if (!TokenFixes.CanEdit(at) || at.Source is not { } source)
        {
            return null;
        }

        string text = source.Content;

        if (Regex.IsMatch(text, $@"^[ \t]*#[ \t]*extension[ \t]+{Regex.Escape(extension)}\b", RegexOptions.Multiline))
        {
            return null;
        }

        string newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string directive = $"#extension {extension} : enable";
        Match version = Regex.Match(text, @"^[ \t]*#[ \t]*version\b[^\r\n]*(\r\n|\n)?", RegexOptions.Multiline);

        (int position, string line) = !version.Success
            ? (0, directive + newLine)
            : version.Groups[1].Success
                ? (version.Index + version.Length, directive + newLine)
                : (version.Index + version.Length, newLine + directive);

        return DiagnosticFix.Insert($"'{directive}' を追加する", position, line);
    }

    // 報告する。同じ位置の同じ文は 1 度だけ。報告できない位置 (利用者のファイルでない) なら報告しない。
    public void Report(DiagnosticDescriptor descriptor, ShaderSyntaxToken at, params object?[] arguments)
        => ReportWithFix(descriptor, at, null, arguments);

    // 修正を添えて報告する。同じ位置の同じ文は 1 度だけ。
    // descriptor はルール。
    // at は位置のトークン。
    // fix は修正。書き換える位置のファイルが報告の位置と違う場合は添えない。
    // arguments は文の引数。
    private void ReportWithFix(DiagnosticDescriptor descriptor, ShaderSyntaxToken at, DiagnosticFix? fix, params object?[] arguments)
    {
        if (!_compilation.IsReportable(at) || at.GetLocation() is not { } location)
        {
            return;
        }

        Diagnostic diagnostic = Diagnostic.Create(descriptor, location, arguments);

        if (fix is not null && ReferenceEquals(at.Source, location.Source))
        {
            diagnostic = diagnostic.WithFix(fix);
        }

        if (_reported.Add((location.FilePath, location.Span.Start, diagnostic.GetMessage())))
        {
            _context.ReportDiagnostic(diagnostic);
        }
    }

    // 文に入れる、言語のバージョンとプロファイル。
    private string DescribeVersion() => IsEs
        ? $"#version {Version} es"
        : Profile switch
        {
            GlslProfileMask.Core => $"#version {Version} core",
            GlslProfileMask.Compatibility => $"#version {Version} compatibility",
            _ => $"#version {Version}",
        };

    // 文に入れる、プロファイル。
    private string DescribeProfile() => Profile switch
    {
        GlslProfileMask.Es => "ES",
        GlslProfileMask.Core => "コアプロファイル",
        GlslProfileMask.Compatibility => "互換プロファイル",
        _ => $"プロファイルが存在しない #version {Version}",
    };

    // SPIR-V のバージョンを 1.3 の形にする。
    private static string DescribeSpirv(int version)
        => string.Create(CultureInfo.InvariantCulture, $"{version / 100}.{version % 100}");

    // 文に入れる、ステージの名前。
    public static string DescribeStage(GlslShaderStage stage) => stage switch
    {
        GlslShaderStage.Vertex => "頂点シェーダー",
        GlslShaderStage.TessellationControl => "テッセレーションの制御シェーダー",
        GlslShaderStage.TessellationEvaluation => "テッセレーションの評価シェーダー",
        GlslShaderStage.Geometry => "ジオメトリシェーダー",
        GlslShaderStage.Fragment => "フラグメントシェーダー",
        GlslShaderStage.Compute => "コンピュートシェーダー",
        GlslShaderStage.Task => "タスクシェーダー",
        GlslShaderStage.Mesh => "メッシュシェーダー",
        GlslShaderStage.RayGeneration => "レイの生成のシェーダー",
        GlslShaderStage.Intersection => "交差のシェーダー",
        GlslShaderStage.AnyHit => "任意のヒットのシェーダー",
        GlslShaderStage.ClosestHit => "最も近いヒットのシェーダー",
        GlslShaderStage.Miss => "ミスのシェーダー",
        _ => "呼び出し可能シェーダー",
    };
}
