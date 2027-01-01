using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Unreal;

/// <summary>C++ のシェーダーのクラス 1 つが、シェーダーに定義するマクロとパーミュテーション。</summary>
/// <param name="Name">クラスの名前。</param>
/// <param name="Defines">
/// <c>ModifyCompilationEnvironment</c> の <c>SetDefine</c> で定義するマクロ。
/// 定義するかが決まらないもの (条件付き) は <see langword="null"/>。
///  必ず定義するが値が決まらないもの (式) は <see cref="UnrealShaderClasses.DefinedWithUnknownValue"/>。
/// </param>
/// <param name="Permutations">パーミュテーションの次元のマクロと、とりうる値。値が決まらないものは <see langword="null"/>。</param>
/// <param name="CompilerFlags">
/// 立てるコンパイラのフラグ (<c>CFLAG_InlineRayTracing</c> など)。条件付きのものは <see langword="null"/>。
/// </param>
public sealed record UnrealShaderClass(
    string Name,
    ImmutableSortedDictionary<string, string?> Defines,
    ImmutableSortedDictionary<string, ImmutableArray<int>?> Permutations,
    ImmutableSortedDictionary<string, string?> CompilerFlags)
{
    /// <summary>
    /// パーミュテーションの値の組によって整数の値が変わる定義とフラグ (<c>SetDefine(TEXT("LIGHT_SOURCE_MODE"), Mode)</c>) と、とりうる値。
    /// 組で値が変わらないものは <see cref="Defines"/> と <see cref="CompilerFlags"/> にある。
    /// </summary>
    public ImmutableSortedDictionary<string, ImmutableArray<int>> Varying { get; init; } =
        ImmutableSortedDictionary<string, ImmutableArray<int>>.Empty.WithComparers(StringComparer.Ordinal);

    /// <summary>
    /// コンパイルされる組では同時に現れない値の組 (<c>SHAPE_SHADOW==0</c> と <c>LIGHT_SOURCE_MODE==2</c> など)。
    /// <c>ShouldCompilePermutation</c> で除かれた組と、組から決まる定義の値の組み合わせから求める。
    /// </summary>
    public ImmutableArray<KeyValuePair<string, string>> Exclusions { get; init; } = [];

    /// <summary>
    /// どの値の組も <c>ShouldCompilePermutation</c> で除かれ、解析するプラットフォーム (PC の Direct3D 12、SM6) ではコンパイルされないか。
    /// 組ごとに読めて、どの組でも <c>false</c> と決まったときだけ <see langword="true"/> にする。
    /// </summary>
    public bool NeverCompiled { get; init; }
}

/// <summary>Unreal の C++ シェーダークラスから、クラスごとのマクロとパーミュテーションを収集する。</summary>
/// <remarks>
/// 継承と他クラスの <c>ModifyCompilationEnvironment</c> 呼び出しを追い、別ファイルのクラス生成マクロも展開する。
/// 条件式は定数と値が判明した引数・局所変数だけで決まる場合に評価し、不明な分岐の <c>SetDefine</c> は条件付きの定義とする。
/// </remarks>
public static partial class UnrealShaderClasses
{
    /// <summary>生成のフォルダーに書き出す一覧のファイルの名前。</summary>
    public const string FileName = "ShaderlynShaderClasses.tsv";

    /// <summary>値が決まらないことを表す欄。</summary>
    private const string UnknownValue = "?";

    /// <summary>定義済みだが値が不明な場合の印。未定義と扱うと #ifndef の既定値が誤って解析される。</summary>
    /// <remarks># で始め、EvaluateGlobalDefines の対象から外す。</remarks>
    internal const string DefinedWithUnknownValue = "#?";

    /// <summary>呼び出しを追う深さの上限。</summary>
    private const int MaxCallDepth = 16;

    /// <summary>評価する式のトークンの数の上限。ローカル変数を置き換えて膨らんだ式を読まない。</summary>
    private const int MaxExpressionTokens = 4096;

    /// <summary>クラスを作るマクロや、評価に要る定義を集める。</summary>
    internal sealed class Collector
    {
        /// <summary>クラスを作るかもしれないマクロ (本体に <c>class</c> があるか、名前が <c>IMPLEMENT_</c> で始まる) の名前から、<c>#define</c> の行。</summary>
        private readonly ConcurrentDictionary<string, string> _macroCandidates = new(StringComparer.Ordinal);

        /// <summary>クラスを作るマクロの名前から、<c>#define</c> の行と、本体が使うほかのクラスを作るマクロ。</summary>
        private Dictionary<string, (string Line, ImmutableArray<string> Uses)>? _classMacros;

        /// <summary>クラスを読むファイル (パスと、テスト用に渡された中身)。</summary>
        private readonly ConcurrentBag<(string Path, string? Text)> _files = [];

        /// <summary>
        /// 解析するシェーダープラットフォームの設定 (<c>DataDrivenPlatformInfo.ini</c> の節)。
        /// <c>FDataDrivenShaderPlatformInfo::GetSupportsPrimitiveShaders</c> などに答えるのに使う。
        /// <see langword="null"/> なら答えない。
        /// </summary>
        public ImmutableDictionary<string, string>? PlatformSettings { get; set; }

        /// <summary>解析するシェーダープラットフォームの名前 (<c>PCD3D_SM6</c>)。</summary>
        public string ShaderPlatform { get; set; } = UnrealShaderLanguageVersions.DefaultShaderPlatform;

        /// <summary>マテリアルと使う頂点ファクトリ (<see cref="UnrealVertexFactories.Order"/>)。メッシュに描くマテリアルのシェーダーで、頂点ファクトリを、構成を切り替えるシンボルにする。</summary>
        public ImmutableArray<UnrealVertexFactory> VertexFactories { get; set; } = [];

        /// <summary>
        /// 頂点ファクトリの名前から、その <c>ModifyCompilationEnvironment</c> が定義するマクロ (値の決まったもの)。<see cref="Resolve"/> で求める。
        /// </summary>
        public ImmutableDictionary<string, ImmutableSortedDictionary<string, string>> VertexFactoryDefines { get; private set; } =
            ImmutableDictionary<string, ImmutableSortedDictionary<string, string>>.Empty;

        /// <summary>クラスの名前から、登録したステージ (<c>Vertex</c>、<c>Pixel</c> など)。頂点ファクトリの側の <c>ShouldCompilePermutation</c> に答える。</summary>
        public ImmutableDictionary<string, ImmutableHashSet<string>> ClassFrequencies { get; set; } =
            ImmutableDictionary<string, ImmutableHashSet<string>>.Empty;

        /// <summary>列挙 (<c>enum class</c>) の名前から、メンバーの数 (値を書いたメンバーがあれば <see langword="null"/>)。</summary>
        private readonly ConcurrentDictionary<string, int?> _enums = new(StringComparer.Ordinal);

        /// <summary>整数の定数の名前から値 (同じ名前で値が違えば <see langword="null"/>)。</summary>
        private readonly ConcurrentDictionary<string, int?> _constants = new(StringComparer.Ordinal);

        /// <summary>列挙のメンバー (<c>E::Member</c>) から値 (同じ名前で値が違うか、読めなければ <see langword="null"/>)。</summary>
        private readonly ConcurrentDictionary<string, int?> _enumMembers = new(StringComparer.Ordinal);

        /// <summary>
        /// シェーダープラットフォームを問う小さな関数 (<c>inline bool RHISupportsRenderTargetWriteMask(const FStaticShaderPlatform Platform)</c>) の
        /// 名前から、<c>return</c> の式 (同じ名前で式が違えば <see langword="null"/>)。
        /// </summary>
        private readonly ConcurrentDictionary<string, string?> _platformHelpers = new(StringComparer.Ordinal);

        /// <summary>
        /// コンソール変数を返すだけの、引数の無い小さな関数 (<c>bool IsSubstrateEnabled() { return CVarSubstrate.GetValueOnAnyThread() &gt; 0; }</c>) の
        /// 名前から、<c>return</c> の式 (同じ名前で式が違えば <see langword="null"/>)。
        /// </summary>
        private readonly ConcurrentDictionary<string, string?> _consoleHelpers = new(StringComparer.Ordinal);

        /// <summary>コンソール変数を指す C++ の変数 (<c>CVarSubstrate</c>) から、コンソール変数の名前 (<c>r.Substrate</c>)。同じ名前で違えば <see langword="null"/>。</summary>
        private readonly ConcurrentDictionary<string, string?> _consoleVariableNames = new(StringComparer.Ordinal);

        /// <summary>コンソール変数が参照する C++ の変数 (<c>FAutoConsoleVariableRef</c> の <c>GSShaderCheckLevel</c>) から、コンソール変数の名前。同じ名前で違えば <see langword="null"/>。</summary>
        private readonly ConcurrentDictionary<string, string?> _consoleReferences = new(StringComparer.Ordinal);

        /// <summary>コンソール変数の名前から、C++ に書いた既定値。同じ名前で違えば <see langword="null"/>。</summary>
        private readonly ConcurrentDictionary<string, string?> _consoleVariableDefaults = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// ini で上書きしたコンソール変数の値 (<see cref="UnrealConsoleVariables.ReadOverrides"/>)。
        /// C++ に書いた既定値より優先する。<see langword="null"/> なら既定値だけを使う。
        /// </summary>
        public ImmutableDictionary<string, string>? ConsoleVariableOverrides { get; set; }

        /// <summary>
        /// エンジンがどのシェーダーにも定義するマクロ (<c>GlobalBeginCompileShader</c> を実行して、値が決まったもの)。
        /// <see cref="Resolve"/> のあとに引ける。
        /// </summary>
        public ImmutableSortedDictionary<string, string> GlobalDefines { get; private set; } =
            ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);

        /// <summary>ファイルを 1 つ見る。並行して呼んでよい。</summary>
        /// <param name="path">ファイルのパス。</param>
        /// <param name="text">中身。</param>
        /// <param name="keepText">中身を覚えておくか (テスト用。ふつうは後で読み直す)。</param>
        public void Add(string path, string text, bool keepText)
        {
            foreach (string line in LogicalLines(text))
            {
                if (MacroDefinition().Match(line) is { Success: true } macro
                    && (macro.Groups["name"].Value.StartsWith("IMPLEMENT_", StringComparison.Ordinal) || ClassMacro().IsMatch(line)))
                {
                    _macroCandidates.TryAdd(macro.Groups["name"].Value, line);
                }
            }

            foreach (Match match in EnumClass().Matches(text))
            {
                string body = Comment().Replace(match.Groups["body"].Value, " ");

                // 名前空間で包んだ列挙 (namespace ERHIFeatureLevel { enum Type { SM5, SM6 }; }) は、名前空間の名前で引く (ERHIFeatureLevel::SM6)。
                string enumName = match.Groups["name"].Value == "Type"
                                  && NamespaceBeforeEnum().Match(text[Math.Max(0, match.Index - 200)..match.Index]) is { Success: true } wrapper
                    ? wrapper.Groups["name"].Value
                    : match.Groups["name"].Value;
                string[] members = [.. body.Split(',').Select(m => m.Trim()).Where(m => m.Length > 0)];

                // SHADER_PERMUTATION_ENUM_CLASS は 0 から MAX の手前までを使う。最後のメンバーが数を表すなら除く。
                int? count = members.Any(m => m.Contains('=', StringComparison.Ordinal))
                    ? null
                    : members.Length > 0 && members[^1] is "MAX" or "Max" or "Num" or "NUM" or "Count" ? members.Length - 1 : members.Length;
                if (match.Groups["scoped"].Success)
                {
                    _enums.AddOrUpdate(match.Groups["name"].Value, count, (_, old) => old == count ? old : null);
                    _enums.AddOrUpdate(InFile(path, match.Groups["name"].Value), count, (_, old) => old == count ? old : null);
                }

                // メンバーの値 (E::Member)。パーミュテーションの値と比べる式 (Get<FDim>() == E::Member) を評価するのに使う。
                // 値を書いたメンバー (= 3) は、整数か、前のメンバーの名前のときだけ読む。読めなければ、そこから先は決めない。
                long? next = 0;
                Dictionary<string, long> known = new(StringComparer.Ordinal);

                foreach (string member in members)
                {
                    string[] parts = member.Split('=', 2, StringSplitOptions.TrimEntries);
                    string memberName = parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? parts[0];

                    if (parts.Length == 2)
                    {
                        next = TryParseInteger(parts[1], out long written) ? written : known.TryGetValue(parts[1], out long alias) ? alias : null;
                    }

                    // 修飾の無い列挙 (enum EMode { PCM_None, … }) のメンバーは、名前だけでも書かれる (CollisionMode == PCM_DepthBuffer)。
                    IEnumerable<string> keys = match.Groups["scoped"].Success
                        ? [enumName + "::" + memberName]
                        : [enumName + "::" + memberName, memberName];

                    // クラスの中の列挙 (FTSRUpdateHistoryCS::EQuality) は、ほかのクラスに同じ名前の別の列挙がある。同じファイルのものを先に探す。
                    keys = [.. keys, .. keys.Select(k => InFile(path, k))];

                    if (next is not { } value)
                    {
                        foreach (string unknownKey in keys)
                        {
                            _enumMembers.AddOrUpdate(unknownKey, (int?)null, (_, _) => null);
                        }

                        continue;
                    }

                    known[memberName] = value;
                    int? stored = (int)value;

                    foreach (string memberKey in keys)
                    {
                        _enumMembers.AddOrUpdate(memberKey, stored, (_, old) => old == stored ? old : null);
                    }

                    next = value + 1;
                }
            }

            // 名前の無い列挙 (enum { MaxSimultaneousRenderTargets = 8, … };) のメンバーは、整数の定数と同じく名前で引く。
            // RHIDefinitions.h の MaxSimultaneousRenderTargets は、NaniteShading.cpp の SHADER_PERMUTATION_RANGE_INT("NUM_EXPORTS", 1, MaxSimultaneousRenderTargets) が使う。
            // 読めないと次元の値が決まらず、組ごとに ShouldCompilePermutation を実行しなかった (PC ではコンパイルされない OPTIMIZE_WRITE_MASK の組まで解析していた)。
            foreach (Match match in AnonymousEnum().Matches(text))
            {
                long? next = 0;

                foreach (string member in Comment().Replace(match.Groups["body"].Value, " ").Split(',').Select(m => m.Trim()).Where(m => m.Length > 0))
                {
                    string[] parts = member.Split('=', 2, StringSplitOptions.TrimEntries);

                    if (parts.Length == 2)
                    {
                        next = TryParseInteger(parts[1], out long written) ? written : null;
                    }

                    int? value = next is { } known and >= int.MinValue and <= int.MaxValue ? (int)known : null;

                    if (IsIdentifier(parts[0]))
                    {
                        _constants.AddOrUpdate(parts[0], value, (_, old) => old == value ? old : null);
                    }

                    next = next + 1;
                }
            }

            // 整数の定数 (constexpr int32 X = 3;) と、整数に定義したマクロ (#define NANITE_RASTER_BIN_INIT 0)。
            // マクロは、C++ とシェーダーが共有するヘッダ (Shaders/Shared/NaniteDefinitions.h) に多い。
            // 読めないと、SetDefine(TEXT("RASTER_BIN_PASS"), NANITE_RASTER_BIN_INIT) の値が分からない。
            // 同じ名前に違う値があれば、どれとも決めない。
            foreach (Match match in IntegerConstant().Matches(text).Concat(IntegerDefine().Matches(text)))
            {
                int? value = int.TryParse(match.Groups["value"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : null;
                _constants.AddOrUpdate(match.Groups["name"].Value, value, (_, old) => old == value ? old : null);
            }

            // RHI のヘッダ (DataDrivenShaderPlatformInfo.h) の、プラットフォームの設定を返すだけの関数。
            // ShouldCompilePermutation が RHISupportsRenderTargetWriteMask(Parameters.Platform) のように呼ぶ。
            // 式を読めば FDataDrivenShaderPlatformInfo の設定に行き着くので、名前ごとに答えを書かずに済む。
            if (text.Contains("FStaticShaderPlatform", StringComparison.Ordinal))
            {
                foreach (Match match in PlatformHelper().Matches(text))
                {
                    if (PlatformHelperReturn().Match(Comment().Replace(match.Groups["body"].Value, " ")) is { Success: true } body)
                    {
                        string expression = body.Groups["expression"].Value.Trim();
                        _platformHelpers.AddOrUpdate(match.Groups["name"].Value, expression, (_, old) => old == expression ? old : null);
                    }
                }
            }

            // コンソール変数の宣言と既定値。ShouldCompilePermutation と GlobalBeginCompileShader が値を読む。
            if (text.Contains("ConsoleVariable", StringComparison.Ordinal))
            {
                foreach (Match match in AutoConsoleVariable().Matches(text))
                {
                    AddConsoleVariable(match.Groups["variable"].Value, match.Groups["name"].Value, match.Groups["default"].Value.Trim());
                }

                foreach (Match match in ConsoleVariableRef().Matches(text))
                {
                    // 値は、参照する変数の初期値 (static int32 GFoo = 1;)。
                    Match target = Regex.Match(text, $@"\b{Regex.Escape(match.Groups["target"].Value)}\s*=\s*(?<value>[^;,)]+);", RegexOptions.CultureInvariant);
                    string name = match.Groups["name"].Value;
                    AddConsoleVariable(match.Groups["variable"].Value, name, target.Success ? target.Groups["value"].Value.Trim() : null);
                    _consoleReferences.AddOrUpdate(match.Groups["target"].Value, name, (_, old) => old == name ? old : null);
                }
            }

            if (text.Contains("GetValueOn", StringComparison.Ordinal))
            {
                foreach (Match match in ConsoleHelper().Matches(text))
                {
                    if (PlatformHelperReturn().Match(Comment().Replace(match.Groups["body"].Value, " ")) is { Success: true } body)
                    {
                        string expression = body.Groups["expression"].Value.Trim();
                        _consoleHelpers.AddOrUpdate(match.Groups["name"].Value, expression, (_, old) => old == expression ? old : null);
                    }
                }
            }

            if (text.Contains("GlobalBeginCompileShader", StringComparison.Ordinal)
                || text.Contains("ModifyCompilationEnvironment", StringComparison.Ordinal)
                || text.Contains("SHADER_PERMUTATION_", StringComparison.Ordinal)
                || text.Contains("PermutationDomain", StringComparison.Ordinal)
                || text.Contains("IMPLEMENT_", StringComparison.Ordinal)

                // プラットフォームを問う関数 (RenderUtils.cpp の ForwardShadingForcesSkyLightCubemapBlending など)。
                // 本体が 1 行でなく、PlatformHelper では読めないものを、実行するために読む。GlobalBeginCompileShader が呼ぶ。
                || text.Contains("FStaticShaderPlatform", StringComparison.Ordinal)
                || text.Contains("FShaderPlatformCachedIniValue", StringComparison.Ordinal)

                // マクロを定義しない基底のクラス。派生したクラスが、関数と定数を使用する。
                || DeclaresShaderClass(text)

                // エンジンの設定を返す関数 (TargetPlatformSettingsBase.cpp)。
                || text.Contains("FTargetPlatformSettingsBase::", StringComparison.Ordinal)
                || text.Contains("FTargetPlatformBase::", StringComparison.Ordinal))
            {
                _files.Add((path, keepText ? text : null));
            }
        }

        /// <summary>コンソール変数の宣言を 1 つ覚える。</summary>
        /// <param name="variable">C++ の変数の名前。</param>
        /// <param name="name">コンソール変数の名前。</param>
        /// <param name="defaultValue">既定値の式。読めなければ <see langword="null"/>。</param>
        private void AddConsoleVariable(string variable, string name, string? defaultValue)
        {
            _consoleVariableNames.AddOrUpdate(variable, name, (_, old) => old == name ? old : null);
            _consoleVariableDefaults.AddOrUpdate(name, defaultValue, (_, old) => old == defaultValue ? old : null);
        }

        /// <summary>コンソール変数の値 (ini の値か、C++ の既定値)。</summary>
        /// <returns>名前から値の式。</returns>
        private Dictionary<string, string> ConsoleValues()
        {
            Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);

            foreach ((string name, string? value) in _consoleVariableDefaults)
            {
                if (value is not null)
                {
                    values[name] = value;
                }
            }

            foreach ((string name, string value) in ConsoleVariableOverrides ?? ImmutableDictionary<string, string>.Empty)
            {
                values[name] = value;
            }

            return values;
        }

        /// <summary>集めたファイルからクラスを読み、登録されたクラスのマクロとパーミュテーションを求める。</summary>
        /// <param name="classNames">求めるクラスの名前 (登録に書かれたもの)。</param>
        /// <param name="missing">見つからなかったクラスの数。</param>
        /// <returns>見つかったクラス。</returns>
        public ImmutableArray<UnrealShaderClass> Resolve(IEnumerable<string> classNames, out int missing)
        {
            Model model = new(_enums, _constants, _enumMembers, PlatformSettings, _platformHelpers)
            {
                ShaderPlatform = ShaderPlatform,
                ConsoleHelpers = _consoleHelpers,
                ConsoleVariableNames = _consoleVariableNames,
                ConsoleReferences = _consoleReferences,
                ConsoleValues = ConsoleValues(),
                VertexFactories = VertexFactories,
                ClassFrequencies = ClassFrequencies,
            };
            _classMacros = FindClassMacros();

            Parallel.ForEach(_files, file =>
            {
                string? text = file.Text;

                if (text is null)
                {
                    try
                    {
                        text = File.ReadAllText(file.Path);
                    }
                    catch (IOException)
                    {
                        return;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        return;
                    }
                }

                model.ParseFile(file.Path, WithClassMacros(text));
            });

            List<UnrealShaderClass> found = [];
            missing = 0;

            // テンプレートのクラスは、登録に書かれた引数ごとに読む (TParticleSimulationPS<PCM_DepthBuffer>)。
            foreach (string name in classNames.Select(ClassKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                if (model.Evaluate(name) is { } evaluated)
                {
                    found.Add(evaluated);
                }
                else
                {
                    missing++;
                }
            }

            GlobalDefines = model.EvaluateGlobalDefines();
            VertexFactoryDefines = VertexFactories.ToImmutableDictionary(f => f.Name, model.EvaluateVertexFactoryDefines, StringComparer.Ordinal);
            return [.. found];
        }

        /// <summary>
        /// クラスを作るマクロを決める。本体でクラスを作るものと、それを使うもの
        /// (<c>IMPLEMENT_LUMEN_RAYGEN_AND_COMPUTE_RAYTRACING_SHADERS</c> は 2 つのマクロを呼ぶだけ) である。
        /// </summary>
        private Dictionary<string, (string Line, ImmutableArray<string> Uses)> FindClassMacros()
        {
            HashSet<string> names = [.. _macroCandidates.Where(p => ClassMacro().IsMatch(p.Value)).Select(p => p.Key)];
            bool added = true;

            while (added)
            {
                added = false;

                foreach ((string name, string line) in _macroCandidates)
                {
                    if (!names.Contains(name) && names.Any(used => Body(line).Contains(used + "(", StringComparison.Ordinal)))
                    {
                        names.Add(name);
                        added = true;
                    }
                }
            }

            return names.ToDictionary(
                name => name,
                name =>
                {
                    string line = _macroCandidates[name];
                    return (line, names.Where(used => used != name && Body(line).Contains(used + "(", StringComparison.Ordinal)).ToImmutableArray());
                },
                StringComparer.Ordinal);

            static string Body(string line)
            {
                int close = line.IndexOf(')', StringComparison.Ordinal);
                return close >= 0 ? line[(close + 1)..] : line;
            }
        }

        /// <summary>ファイルが使う、ほかのファイルで定義されたクラスを作るマクロの定義を、先頭に足す。マクロが使うマクロも足す。</summary>
        private string WithClassMacros(string text)
        {
            Dictionary<string, (string Line, ImmutableArray<string> Uses)> macros = _classMacros!;
            Stack<string> pending = new(macros.Keys.Where(name => text.Contains(name + "(", StringComparison.Ordinal)));
            HashSet<string> included = new(StringComparer.Ordinal);
            List<string> lines = [];

            while (pending.TryPop(out string? name))
            {
                if (!included.Add(name))
                {
                    continue;
                }

                // ファイルの中で定義していれば、そちらを使う。
                if (!text.Contains("#define " + name, StringComparison.Ordinal))
                {
                    lines.Add(macros[name].Line);
                }

                foreach (string used in macros[name].Uses)
                {
                    pending.Push(used);
                }
            }

            return lines.Count == 0 ? text : string.Join('\n', lines.Order(StringComparer.Ordinal)) + "\n" + text;
        }
    }

    /// <summary>
    /// 登録のクラスの名前から、一覧の鍵を作る。
    /// 名前空間を除き、テンプレートの引数は空白を詰めて残す(<c>::TFoo&lt; A, B &gt;</c> → <c>TFoo&lt;A,B&gt;</c>)。
    /// </summary>
    /// <param name="name">クラスの名前。</param>
    /// <returns>鍵。</returns>
    public static string ClassKey(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        int angle = name.IndexOf('<', StringComparison.Ordinal);

        if (angle < 0)
        {
            return BareClassName(name);
        }

        string arguments = string.Concat(name[angle..].Where(c => !char.IsWhiteSpace(c)));
        return BareClassName(name[..angle]) + arguments;
    }

    /// <summary>ファイルの中で宣言した名前の鍵 (列挙を、同じファイルのものから探すのに使う)。</summary>
    private static string InFile(string file, string name) => file + "\u0001" + name;

    /// <summary>登録のクラスの名前から、テンプレートの引数を除く (<c>TFoo&lt;A&gt;</c> → <c>TFoo</c>)。</summary>
    /// <param name="name">クラスの名前。</param>
    /// <returns>除いた名前。</returns>
    internal static string BareClassName(string name)
    {
        int angle = name.IndexOf('<', StringComparison.Ordinal);
        string bare = (angle >= 0 ? name[..angle] : name).Trim();
        int scope = bare.LastIndexOf("::", StringComparison.Ordinal);
        return scope >= 0 ? bare[(scope + 2)..] : bare;
    }

    // ------------------------------------------------------------------
    // 読み取ったクラス
    // ------------------------------------------------------------------

    /// <summary>C++ のクラスの宣言。</summary>
    /// <param name="Name">名前。</param>
    /// <param name="File">宣言したファイル。</param>
    /// <param name="Bases">基底のクラス。</param>
    private sealed record ClassDeclaration(string Name, string File, ImmutableArray<string> Bases)
    {
        /// <summary>テンプレートの仮引数の名前 (<c>template&lt;EMode Mode&gt; class T</c> の <c>Mode</c>)。テンプレートでなければ空。</summary>
        public ImmutableArray<string> TemplateParameters { get; init; } = [];
    }

    /// <summary>パーミュテーションの次元 (<c>class FDim : SHADER_PERMUTATION_BOOL("X");</c>)。</summary>
    private sealed record Dimension(string Name, string? Owner, string File, string Macro, ImmutableArray<string> Arguments);

    /// <summary>パーミュテーションの組 (<c>using FPermutationDomain = TShaderPermutationDomain&lt;…&gt;;</c>)。</summary>
    private sealed record DomainAlias(string Name, string? Owner, string File, ImmutableArray<(string? Qualifier, string Name)> Members);

    /// <summary>
    /// 読む関数の定義 1 つ (<c>ModifyCompilationEnvironment</c>、<c>ShouldCompilePermutation</c>、<c>RemapPermutation</c>)。
    /// </summary>
    private sealed record ModifyFunction(string Owner, string File, ImmutableArray<string> Parameters, ShaderSyntaxToken[] Body)
    {
        /// <summary>クラスの外で <c>static</c> を付けた関数か。書いたファイルの中からしか呼べない。</summary>
        public bool IsFileLocal { get; init; }
    }

    /// <summary>シェーダーのクラス (<c>class FBaseCS : public FGlobalShader</c>) を宣言するファイルかを判定する。</summary>
    internal static bool DeclaresShaderClass(string text)
        => text.Contains("public FGlobalShader", StringComparison.Ordinal)
           || text.Contains("public FMaterialShader", StringComparison.Ordinal)
           || text.Contains("public FMeshMaterialShader", StringComparison.Ordinal);

    /// <summary>整数の定数の宣言。</summary>
    /// <param name="Owner">宣言を持つクラスの名前。</param>
    /// <param name="File">宣言のファイル。</param>
    /// <param name="Initializer">初期化子の式。</param>
    private sealed record ScopedConstant(string Owner, string File, ShaderSyntaxToken[] Initializer);

    /// <summary>値。決まらなければ <see cref="Unknown"/>。</summary>
    private readonly record struct Value(ValueKind Kind, long Number, string? Text)
    {
        public static Value Unknown => new(ValueKind.Unknown, 0, null);

        public static Value FromBool(bool value) => new(ValueKind.Number, value ? 1 : 0, null);

        /// <summary>真偽。決まらなければ <see langword="null"/>。</summary>
        public bool? AsBool => Kind switch
        {
            ValueKind.Number => Number != 0,
            ValueKind.ConsoleVariable => true,

            // 見つかったターゲットプラットフォーム (if (TargetPlatform))。
            ValueKind.Symbol when Text == TargetPlatformSymbol => true,
            _ => null,
        };

        /// <summary>マクロの値として書く文字列。決まらなければ <see langword="null"/>。</summary>
        public string? AsDefine => Kind switch
        {
            ValueKind.Number => Number.ToString(CultureInfo.InvariantCulture),
            ValueKind.String => Text,
            _ => null,
        };
    }

    private enum ValueKind
    {
        Unknown,
        Number,
        String,

        /// <summary>列挙の値などの名前 (<c>Lumen::ERayTracingShaderDispatchType::Inline</c>)。同じ名前どうしだけを比べる。</summary>
        Symbol,

        /// <summary>パーミュテーションの値の組 (<c>FPermutationDomain</c>)。<see cref="Value.Text"/> に値を並べた文字列を持ち、それで比べる。</summary>
        Vector,

        /// <summary>
        /// コンソール変数 (<c>CVarSubstrate</c>、<c>FindTConsoleVariableDataInt(TEXT("r.Substrate"))</c> の結果)。
        /// <see cref="Value.Text"/> に変数の名前 (<c>r.Substrate</c>) を持つ。真偽としては真 (見つかった) である。
        /// </summary>
        ConsoleVariable,
    }

    /// <summary>コンパイルするプラットフォーム (<c>ITargetPlatform*</c>) を表す値の <see cref="Value.Text"/>。</summary>
    private const string TargetPlatformSymbol = "ITargetPlatform";

    /// <summary>作業用の色空間 (<c>FColorSpace::GetWorking()</c>) を表す値の <see cref="Value.Text"/>。</summary>
    private const string WorkingColorSpaceSymbol = "FColorSpace::GetWorking";

    /// <summary>集めた宣言と、クラスの評価。</summary>
    private sealed partial class Model(
        ConcurrentDictionary<string, int?> enums,
        ConcurrentDictionary<string, int?> constants,
        ConcurrentDictionary<string, int?> enumMembers,
        ImmutableDictionary<string, string>? platformSettings,
        ConcurrentDictionary<string, string?> platformHelpers)
    {
        /// <summary>解析するシェーダープラットフォームの名前 (<c>PCD3D_SM6</c>)。</summary>
        public required string ShaderPlatform { get; init; }

        private readonly ConcurrentDictionary<string, ConcurrentBag<ClassDeclaration>> _classes = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentBag<Dimension>> _dimensions = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentBag<DomainAlias>> _aliases = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentBag<ModifyFunction>> _functions = new(StringComparer.Ordinal);

        /// <summary>クラスの名前から、<c>ShouldCompilePermutation</c> の定義。</summary>
        private readonly ConcurrentDictionary<string, ConcurrentBag<ModifyFunction>> _shouldCompile = new(StringComparer.Ordinal);

        /// <summary>クラスの名前から、<c>RemapPermutation</c> の定義。</summary>
        private readonly ConcurrentDictionary<string, ConcurrentBag<ModifyFunction>> _remap = new(StringComparer.Ordinal);

        /// <summary><c>GlobalBeginCompileShader</c> の定義 (エンジンがどのシェーダーにも定義するマクロを決める)。</summary>
        private readonly ConcurrentDictionary<string, ConcurrentBag<ModifyFunction>> _global = new(StringComparer.Ordinal);

        /// <summary><c>GlobalBeginCompileShader</c> を入れておく所有者の名前。</summary>
        private const string GlobalOwner = "$Global";

        /// <summary><c>ShouldCompilePermutation</c> から評価する真偽値・整数の関数。キーは <c>所有者::名前</c>、自由関数は <c>$Free::名前</c>。</summary>
        private readonly ConcurrentDictionary<string, ConcurrentBag<ModifyFunction>> _boolFunctions = new(StringComparer.Ordinal);

        /// <summary>クラスの外の関数の所有者の名前。</summary>
        private const string FreeOwner = "$Free";

        /// <summary>整数の定数の初期化子。キーは <c>クラス::名前</c>、クラスの外の定数は <c>$Free::名前</c>。</summary>
        private readonly ConcurrentDictionary<string, ConcurrentBag<ScopedConstant>> _scopedConstants = new(StringComparer.Ordinal);

        /// <summary>コンソール変数を返すだけの、引数の無い関数の名前から、<c>return</c> の式。</summary>
        public IReadOnlyDictionary<string, string?> ConsoleHelpers { get; init; } = new Dictionary<string, string?>();

        /// <summary>コンソール変数を指す C++ の変数から、コンソール変数の名前。</summary>
        public IReadOnlyDictionary<string, string?> ConsoleVariableNames { get; init; } = new Dictionary<string, string?>();

        /// <summary>コンソール変数が参照する C++ の変数 (<c>FAutoConsoleVariableRef</c>) から、コンソール変数の名前。</summary>
        public IReadOnlyDictionary<string, string?> ConsoleReferences { get; init; } = new Dictionary<string, string?>();

        /// <summary>コンソール変数の名前から、値の式 (ini の値か、C++ の既定値)。</summary>
        public IReadOnlyDictionary<string, string> ConsoleValues { get; init; } = new Dictionary<string, string>();

        /// <summary>
        /// マテリアルと使う頂点ファクトリ。この順の番号が <see cref="UnrealVertexFactories.Macro"/> の値である。
        /// メッシュに描くマテリアルのシェーダーでは、頂点ファクトリをパーミュテーションと同じく、構成を切り替えるシンボルにする (<see cref="IsMeshMaterialShader"/>)。
        /// </summary>
        public ImmutableArray<UnrealVertexFactory> VertexFactories
        {
            get => _vertexFactories;
            init
            {
                _vertexFactories = value;
                _vertexFactoryFlags = [.. value.SelectMany(f => f.Flags)];
            }
        }

        private readonly ImmutableArray<UnrealVertexFactory> _vertexFactories = [];

        /// <summary>クラスの名前から、登録したステージ。</summary>
        public ImmutableDictionary<string, ImmutableHashSet<string>> ClassFrequencies { get; init; } =
            ImmutableDictionary<string, ImmutableHashSet<string>>.Empty;

        /// <summary>ステージごとの、使える頂点ファクトリの番号 (<see cref="CompatibleVertexFactories(string)"/>)。</summary>
        private readonly ConcurrentDictionary<string, ImmutableArray<int>> _compatibleVertexFactories = new(StringComparer.Ordinal);

        /// <summary><c>Parameters.ShaderType</c> を置き換える名前。</summary>
        private const string ShaderTypeIdentifier = "__ShaderlynShaderType";

        /// <summary>シェーダーのステージの次元の名前 (値の組の鍵)。値は <see cref="Frequencies"/> の番号。</summary>
        private const string FrequencyDimension = "$ShaderFrequency";

        /// <summary>ステージの名前 (<see cref="FrequencyDimension"/> の値の順)。</summary>
        private static readonly ImmutableArray<string> Frequencies =
            ["Vertex", "Pixel", "Compute", "Geometry", "Mesh", "Amplification", "RayGen", "RayMiss", "RayHitGroup", "RayCallable", "WorkGraphRoot", "WorkGraphComputeNode"];

        /// <summary>
        /// クラスとコンパイルされうる頂点ファクトリの番号。頂点ファクトリの側の <c>ShouldCompilePermutation</c> を、クラスのステージで実行する
        /// (<c>FNaniteVertexFactory</c> はコンピュートとレイトレーシングのシェーダーとだけ)。決まらなければ、使えるものとする。
        /// </summary>
        private ImmutableArray<int> CompatibleVertexFactories(ClassDeclaration declaration)
        {
            if (!ClassFrequencies.TryGetValue(declaration.Name, out ImmutableHashSet<string>? frequencies) || frequencies.IsEmpty)
            {
                return [.. Enumerable.Range(0, _vertexFactories.Length)];
            }

            HashSet<int> compatible = [];

            foreach (string frequency in frequencies)
            {
                compatible.UnionWith(_compatibleVertexFactories.GetOrAdd(frequency, CompatibleVertexFactories));
            }

            return [.. compatible.Order()];
        }

        /// <summary>頂点ファクトリの C++ のクラスの名前。スキンメッシュの頂点ファクトリは、骨の影響数ごとの型 (…Default / …Unlimited) が同じクラスの関数を使う。</summary>
        private static string VertexFactoryOwner(string name)
            => name.EndsWith("Default", StringComparison.Ordinal) ? name[..^"Default".Length]
                : name.EndsWith("Unlimited", StringComparison.Ordinal) ? name[..^"Unlimited".Length]
                : name;

        /// <summary>
        /// 頂点ファクトリの <c>ModifyCompilationEnvironment</c> を実行し、値の決まったマクロを返す
        /// (<c>FParticleSpriteVertexFactory</c> の <c>PARTICLE_SPRITE_FACTORY=1</c> など)。
        /// </summary>
        /// <param name="factory">頂点ファクトリ。</param>
        /// <returns>マクロの名前から値。</returns>
        /// <remarks>エンジンは、頂点ファクトリごとにこれを実行してからシェーダーをコンパイルする。シェーダーはこのマクロで頂点ファクトリごとのコードを書き分ける。</remarks>
        public ImmutableSortedDictionary<string, string> EvaluateVertexFactoryDefines(UnrealVertexFactory factory)
        {
            string owner = VertexFactoryOwner(factory.Name);
            Environment environment = new();

            // Parameters.VertexFactoryType は、その頂点ファクトリにする。決めないと、LocalVertexFactory.cpp の
            // VF_SUPPORTS_PRIMITIVE_SCENE_DATA (VertexFactoryType->SupportsPrimitiveIdStream() && UseGPUScene(...)) の値が決まらず、
            // シェーダーが 0 として読み、レイトレーシングのヒットシェーダーの #error "HGS requires GPU Scene support" に到達していた。
            int index = _vertexFactories.IndexOf(factory);
            Dictionary<string, long>? vector = index >= 0 ? new(StringComparer.Ordinal) { [VertexFactoryDimension] = index } : null;

            // スキンメッシュの頂点ファクトリは、骨の影響数をテンプレートの実引数で受け取る (TGPUSkinVertexFactory<UnlimitedBoneInfluence>)。
            // 登録 (IMPLEMENT_GPUSKINNING_VERTEX_FACTORY_TYPE) は、その型の名前を クラス名 + Default / Unlimited にする。
            // 実引数を決めないと、GPUSKIN_UNLIMITED_BONE_INFLUENCE (BoneInfluenceType == UnlimitedBoneInfluence ? 1 : 0) の値が決まらず、生成物に書かなかった。
            Dictionary<string, ShaderSyntaxToken[]> bindings = owner != factory.Name && FindClass(owner, preferredFile: null) is { TemplateParameters.IsEmpty: false } template
                ? TemplateBindings(template, $"{owner}<{factory.Name[owner.Length..]}BoneInfluence>")
                : new(StringComparer.Ordinal);

            if ((_functions.TryGetValue(owner, out ConcurrentBag<ModifyFunction>? found) || _functions.TryGetValue(factory.Name, out found))
                && found.FirstOrDefault(f => f.Parameters.Length == 2) is { } modify)
            {
                Execute(modify, new ClassDeclaration(owner, modify.File, ["FVertexFactory"]), bindings, environment, certain: true, depth: 0, vector);
            }

            // 値の決まらないもの (必ず定義するものも) は書かない。ヘッダに書く値が無い。
            return environment.Defines
                .Where(p => p.Value is not null and not DefinedWithUnknownValue)
                .ToImmutableSortedDictionary(p => p.Key, p => p.Value!, StringComparer.Ordinal);
        }

        /// <summary>そのステージのシェーダーとコンパイルされうる頂点ファクトリの番号。</summary>
        private ImmutableArray<int> CompatibleVertexFactories(string frequency)
        {
            int index = Frequencies.IndexOf(frequency);
            List<int> compatible = [];

            for (int i = 0; i < _vertexFactories.Length; i++)
            {
                string name = _vertexFactories[i].Name;
                string owner = VertexFactoryOwner(name);

                bool compiles = true;

                if (index >= 0
                    && (_shouldCompile.TryGetValue(owner, out ConcurrentBag<ModifyFunction>? found) || _shouldCompile.TryGetValue(name, out found))
                    && found.FirstOrDefault(f => f.Parameters.Length == 1) is { } should)
                {
                    Dictionary<string, long> vector = new(StringComparer.Ordinal) { [FrequencyDimension] = index };
                    ClassDeclaration owned = new(owner, should.File, []);
                    compiles = Execute(should, owned, new(StringComparer.Ordinal), new Environment(), certain: true, depth: 0, vector).State.Result?.AsBool != false;
                }

                if (compiles)
                {
                    compatible.Add(i);
                }
            }

            return [.. compatible];
        }

        /// <summary>どれかの頂点ファクトリの登録に書かれたフラグ。これに無い <c>Supports…</c> は、フラグでは答えない。</summary>
        private readonly ImmutableHashSet<string> _vertexFactoryFlags = [];

        /// <summary>頂点ファクトリの次元の名前 (値の組の鍵)。C++ のクラスの名前と重ならない。</summary>
        private const string VertexFactoryDimension = "$VertexFactory";

        /// <summary><c>Parameters.VertexFactoryType</c> を置き換える名前。</summary>
        private const string VertexFactoryIdentifier = "__ShaderlynVertexFactoryType";

        /// <summary>頂点ファクトリを表す値の印 (<see cref="Value.Text"/> の頭)。</summary>
        private const string VertexFactoryPrefix = "VertexFactory:";

        /// <summary>
        /// <c>ShouldCompilePermutation</c> が頂点ファクトリを見るかもしれないかを判定する。
        /// 本体に <c>VertexFactoryType</c> を書いているか、引数をほかの関数へ渡している (渡した先で見るかもしれない) ときである。
        /// </summary>
        private bool ChecksVertexFactory(ClassDeclaration declaration)
        {
            if (FindEntryFunction(declaration, _shouldCompile, 1, 0) is not { } entry)
            {
                return false;
            }

            ShaderSyntaxToken[] body = entry.Function.Body;
            string parameter = entry.Function.Parameters.IsDefaultOrEmpty ? "Parameters" : entry.Function.Parameters[0];

            for (int i = 0; i < body.Length; i++)
            {
                if (body[i].Text == "VertexFactoryType"
                    || (body[i].Text == parameter && i > 0
                        && body[i - 1].Kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.CommaToken
                        && i + 1 < body.Length && body[i + 1].Kind is ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CommaToken))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>メッシュに描くマテリアルのシェーダー (<c>FMeshMaterialShader</c> の派生) かを判定する。頂点ファクトリごとにコンパイルされる。</summary>
        private bool IsMeshMaterialShader(ClassDeclaration declaration, int depth = 0)
        {
            if (depth > MaxCallDepth)
            {
                return false;
            }

            foreach (string baseName in declaration.Bases)
            {
                string bare = BareClassName(baseName);

                if (bare == "FMeshMaterialShader")
                {
                    return true;
                }

                if (_classes.TryGetValue(bare, out ConcurrentBag<ClassDeclaration>? bases)
                    && bases.Any(b => IsMeshMaterialShader(b, depth + 1)))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>マクロを展開したファイルから、クラス・次元・組・<c>ModifyCompilationEnvironment</c> を読む。</summary>
        public void ParseFile(string path, string text)
        {
            ShaderSyntaxToken[] tokens;

            try
            {
                tokens = [.. UnrealUniformBufferGenerator.Expand(path, text).Where(t => t.Kind != ShaderSyntaxKind.EndOfFileToken)];
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // C++ をシェーダーの前処理で読むので、読めない書き方がありうる。そのファイルは読まない。
                return;
            }

            int[] match = MatchBraces(tokens);
            List<(string Name, int End)> enclosing = [];

            // 名前空間 (namespace DecalRendering { … })。クラスの外の ModifyCompilationEnvironment を、名前空間の名前で引けるようにする。
            List<(string Name, int End)> namespaces = [];

            // 直前の template<…> の仮引数と、その終わりの位置。すぐ後の class にだけ付ける。
            (ImmutableArray<string> Names, int End) template = ([], -1);

            // 関数の本体などの波括弧の終わり。クラスと名前空間の波括弧は含めない。
            int blockEnd = -1;

            for (int i = 0; i < tokens.Length; i++)
            {
                while (enclosing.Count > 0 && i > enclosing[^1].End)
                {
                    enclosing.RemoveAt(enclosing.Count - 1);
                }

                while (namespaces.Count > 0 && i > namespaces[^1].End)
                {
                    namespaces.RemoveAt(namespaces.Count - 1);
                }

                string? owner = enclosing.Count > 0 ? enclosing[^1].Name : null;
                string word = tokens[i].Text;

                if (word == "template" && i + 1 < tokens.Length && tokens[i + 1].Text == "<")
                {
                    int end = SkipAngles(tokens, i + 1);
                    template = ([.. SplitStrings(tokens, i + 2, end - 1).Select(ParameterName).Where(n => n.Length > 0)], end);
                    i = end - 1;
                }
                else if ((word == "class" || word == "struct") && i + 1 < tokens.Length && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    ImmutableArray<string> parameters = template.End == i ? template.Names : [];

                    if (ReadClass(path, tokens, match, i, owner, parameters, out int bodyOpen, out string? name) && name is not null)
                    {
                        enclosing.Add((name, match[bodyOpen]));
                        i = bodyOpen;
                    }
                }
                else if (word == "using" && i + 3 < tokens.Length && tokens[i + 2].Kind == ShaderSyntaxKind.EqualsToken
                         && tokens[i + 3].Text == "TShaderPermutationDomain")
                {
                    AddAlias(path, tokens, tokens[i + 1].Text, owner, i + 4);
                }
                else if (word == "typedef" && i + 1 < tokens.Length && tokens[i + 1].Text == "TShaderPermutationDomain")
                {
                    int end = SkipAngles(tokens, i + 2);

                    if (end < tokens.Length && tokens[end].Kind == ShaderSyntaxKind.IdentifierToken)
                    {
                        AddAlias(path, tokens, tokens[end].Text, owner, i + 2);
                    }
                }
                else if (word == "namespace" && i + 2 < tokens.Length && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                         && tokens[i + 2].Kind == ShaderSyntaxKind.OpenBraceToken && match[i + 2] > i + 2)
                {
                    namespaces.Add((tokens[i + 1].Text, match[i + 2]));
                    i += 2;
                }
                else if (word == "namespace" && i + 1 < tokens.Length && tokens[i + 1].Kind == ShaderSyntaxKind.OpenBraceToken)
                {
                    i++;
                }
                else if (tokens[i].Kind == ShaderSyntaxKind.OpenBraceToken && i > blockEnd && match[i] > i)
                {
                    blockEnd = match[i];
                }
                else if (word is "const" or "constexpr" && i > blockEnd)
                {
                    ReadConstant(path, tokens, i, owner ?? FreeOwner);
                }
                else if (word == "ModifyCompilationEnvironment" && i + 1 < tokens.Length && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    // クラスの外の関数は、名前空間の名前で引く (DecalRendering::ModifyCompilationEnvironment(…)。デカールのクラスが呼び、IS_DECAL を定義する)。
                    ReadFunction(path, tokens, match, i, owner ?? (namespaces.Count > 0 ? namespaces[^1].Name : null), _functions);
                }
                else if (word == "ShouldCompilePermutation" && i + 1 < tokens.Length && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    ReadFunction(path, tokens, match, i, owner, _shouldCompile);
                }
                else if (word == "RemapPermutation" && i + 1 < tokens.Length && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    ReadFunction(path, tokens, match, i, owner, _remap);
                }
                else if (word == "GlobalBeginCompileShader" && owner is null && i + 1 < tokens.Length && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    ReadFunction(path, tokens, match, i, GlobalOwner, _global);
                }
                else if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && i >= 1

                         // クラスの外に書いた定義 (bool FTargetPlatformSettingsBase::UsesDBuffer() const) も読む。
                         && (IsValueReturnType(tokens[i - 1].Text)
                             || (i >= 3 && tokens[i - 1].Kind == ShaderSyntaxKind.ColonColonToken && IsValueReturnType(tokens[i - 3].Text)))
                         && i + 1 < tokens.Length && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    // 名前ごとに引けるよう、所有者と名前を鍵にする。
                    ConcurrentDictionary<string, ConcurrentBag<ModifyFunction>> byOwner = new(StringComparer.Ordinal);
                    ReadFunction(path, tokens, match, i, owner ?? FreeOwner, byOwner);
                    bool fileLocal = owner is null && IsStaticDeclaration(tokens, i - 1);

                    foreach ((string functionOwner, ConcurrentBag<ModifyFunction> functions) in byOwner)
                    {
                        foreach (ModifyFunction function in functions)
                        {
                            _boolFunctions.GetOrAdd(functionOwner + "::" + word, _ => []).Add(function with { IsFileLocal = fileLocal });
                        }
                    }
                }
            }
        }

        /// <summary>整数の定数の宣言 (<c>static const uint32 Size = 8;</c>) を記録する。</summary>
        /// <param name="path">ファイルのパス。</param>
        /// <param name="tokens">ファイルのトークン。</param>
        /// <param name="start"><c>const</c> か <c>constexpr</c> の位置。</param>
        /// <param name="owner">宣言を持つクラスの名前。クラスの外は <see cref="FreeOwner"/>。</param>
        private void ReadConstant(string path, ShaderSyntaxToken[] tokens, int start, string owner)
        {
            int type = start + 1;

            while (type < tokens.Length && tokens[type].Text is "static" or "const" or "constexpr" or "inline")
            {
                type++;
            }

            if (type + 3 >= tokens.Length
                || !IsValueReturnType(tokens[type].Text)
                || tokens[type + 1].Kind != ShaderSyntaxKind.IdentifierToken
                || tokens[type + 2].Kind != ShaderSyntaxKind.EqualsToken)
            {
                return;
            }

            int end = Array.FindIndex(tokens, type + 3, t => t.Kind == ShaderSyntaxKind.SemicolonToken);

            if (end > type + 3)
            {
                _scopedConstants.GetOrAdd(owner + "::" + tokens[type + 1].Text, _ => []).Add(new ScopedConstant(owner, path, tokens[(type + 3)..end]));
            }
        }

        /// <summary>式を書いた場所から参照できる、整数の定数の値を求める。</summary>
        /// <param name="name">定数の名前 (<c>Size</c>、<c>FSortedIndexBuffer::SliceCount</c>)。</param>
        /// <param name="context">実行の文脈。</param>
        /// <returns>値。宣言を特定できない場合は <see langword="null"/>。</returns>
        private Value? ScopedConstantValue(string name, Context context)
        {
            int scope = name.LastIndexOf("::", StringComparison.Ordinal);
            string simple = scope < 0 ? name : name[(scope + 2)..];
            string[] owners = scope < 0 ? [context.Function.Owner, context.Owner.Name, FreeOwner] : [LastSegment(name[..scope])];

            foreach (string owner in owners)
            {
                if (FindConstant(owner, simple, context.Function.File, 0) is { } found)
                {
                    Context declared = new(
                        new ModifyFunction(found.Owner, found.File, [], []),
                        new ClassDeclaration(found.Owner, found.File, []),
                        context.Bindings,
                        new Environment(),
                        context.Depth + 1)
                    {
                        Vector = context.Vector,
                    };

                    return Evaluate(found.Initializer, declared, declared.Depth);
                }
            }

            return null;
        }

        /// <summary>クラスと、その基底のクラスから定数を探す。</summary>
        /// <returns>定数。宣言が存在しないか、1 つに決まらない場合は <see langword="null"/>。</returns>
        private ScopedConstant? FindConstant(string owner, string name, string file, int depth)
        {
            if (_scopedConstants.TryGetValue(owner + "::" + name, out ConcurrentBag<ScopedConstant>? found))
            {
                // クラスの外の定数は、同じファイルのものだけを参照する。ほかのファイルの同じ名前のクラスの定数は、1 つに決まる場合だけ使用する。
                ScopedConstant[] candidates = [.. found.Where(c => c.File == file)];

                if (candidates.Length == 0 && owner != FreeOwner)
                {
                    candidates = [.. found];
                }

                return candidates.Length == 1 ? candidates[0] : null;
            }

            return owner != FreeOwner && depth < MaxCallDepth && FindClass(owner, file) is { } declaration
                ? declaration.Bases.Select(b => FindConstant(b, name, declaration.File, depth + 1)).FirstOrDefault(c => c is not null)
                : null;
        }

        /// <summary>実行して値を使用する関数の、戻り値の型かを判定する (<see cref="_boolFunctions"/>)。</summary>
        /// <param name="type">戻り値の型の名前。</param>
        /// <returns><c>bool</c> か整数の型の場合は <see langword="true"/>。</returns>
        private static bool IsValueReturnType(string type)
            => type is "bool" or "int" or "int8" or "int16" or "int32" or "int64" or "uint8" or "uint16" or "uint32" or "uint64";

        /// <summary>戻り値の型 (<paramref name="type"/> の位置) の前に、同じ宣言の <c>static</c> があるかを判定する。</summary>
        /// <param name="tokens">ファイルのトークン。</param>
        /// <param name="type">戻り値の型のトークンの位置。</param>
        /// <returns>あれば <see langword="true"/>。</returns>
        private static bool IsStaticDeclaration(ShaderSyntaxToken[] tokens, int type)
        {
            for (int k = type - 1; k >= 0 && k >= type - 3; k--)
            {
                if (tokens[k].Kind is not ShaderSyntaxKind.IdentifierToken)
                {
                    return false;
                }

                if (tokens[k].Text == "static")
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary><c>class</c> の宣言を読む。次元なら次元として覚える。</summary>
        /// <returns>本体のあるクラスなら <see langword="true"/>。</returns>
        private bool ReadClass(
            string path,
            ShaderSyntaxToken[] tokens,
            int[] match,
            int start,
            string? owner,
            ImmutableArray<string> templateParameters,
            out int bodyOpen,
            out string? name)
        {
            bodyOpen = -1;
            name = null;
            int i = start + 1;

            // class RENDERER_API FName final : public FBase
            while (i < tokens.Length && tokens[i].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                if (tokens[i].Text != "final")
                {
                    name = tokens[i].Text;
                }

                i++;
            }

            if (name is null || i >= tokens.Length)
            {
                return false;
            }

            List<string> bases = [];

            if (tokens[i].Kind == ShaderSyntaxKind.ColonToken)
            {
                if (i + 2 < tokens.Length && tokens[i + 1].Text.StartsWith("SHADER_PERMUTATION_", StringComparison.Ordinal)
                    && tokens[i + 2].Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    int close = SkipParens(tokens, i + 2);
                    List<string> arguments = SplitStrings(tokens, i + 3, close - 1);
                    _dimensions.GetOrAdd(name, _ => []).Add(new Dimension(name, owner, path, tokens[i + 1].Text, [.. arguments]));
                    return false;
                }

                i++;
                StringBuilder current = new();
                int angles = 0;

                for (; i < tokens.Length && tokens[i].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken); i++)
                {
                    string text = tokens[i].Text;

                    if (text is "<")
                    {
                        angles++;
                    }
                    else if (text is ">")
                    {
                        angles--;
                    }
                    else if (text is ">>")
                    {
                        angles -= 2;
                    }
                    else if (angles == 0 && tokens[i].Kind == ShaderSyntaxKind.CommaToken)
                    {
                        AddBase(bases, current);
                    }
                    else if (angles == 0 && tokens[i].Kind == ShaderSyntaxKind.IdentifierToken
                             && text is not ("public" or "protected" or "private" or "virtual"))
                    {
                        current.Clear().Append(text);
                    }
                }

                AddBase(bases, current);
            }

            if (i >= tokens.Length || tokens[i].Kind != ShaderSyntaxKind.OpenBraceToken || match[i] < 0)
            {
                return false;
            }

            _classes.GetOrAdd(name, _ => []).Add(new ClassDeclaration(name, path, [.. bases]) { TemplateParameters = templateParameters });
            bodyOpen = i;
            return true;

            static void AddBase(List<string> bases, StringBuilder current)
            {
                if (current.Length > 0)
                {
                    bases.Add(current.ToString());
                    current.Clear();
                }
            }
        }

        /// <summary><c>TShaderPermutationDomain&lt;…&gt;</c> の引数を読んで、組として覚える。</summary>
        private void AddAlias(string path, ShaderSyntaxToken[] tokens, string name, string? owner, int open)
        {
            if (open >= tokens.Length || tokens[open].Text != "<")
            {
                return;
            }

            int end = SkipAngles(tokens, open);
            List<(string? Qualifier, string Name)> members = [];
            List<string> parts = [];
            int depth = 0;

            for (int i = open + 1; i < end - 1; i++)
            {
                string text = tokens[i].Text;

                if (text is "<")
                {
                    depth++;
                }
                else if (text is ">")
                {
                    depth--;
                }
                else if (depth == 0 && tokens[i].Kind == ShaderSyntaxKind.CommaToken)
                {
                    Add();
                }
                else if (depth == 0 && tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && text != "typename")
                {
                    parts.Add(text);
                }
            }

            Add();
            _aliases.GetOrAdd(name, _ => []).Add(new DomainAlias(name, owner, path, [.. members]));

            void Add()
            {
                if (parts.Count > 0)
                {
                    members.Add((parts.Count > 1 ? parts[^2] : null, parts[^1]));
                    parts.Clear();
                }
            }
        }

        /// <summary>関数の定義を読む。呼び出しや宣言だけなら何もしない。</summary>
        private static void ReadFunction(
            string path,
            ShaderSyntaxToken[] tokens,
            int[] match,
            int at,
            string? enclosing,
            ConcurrentDictionary<string, ConcurrentBag<ModifyFunction>> into)
        {
            int close = SkipParens(tokens, at + 1);
            int body = close;

            while (body < tokens.Length && tokens[body].Text is "const" or "override" or "final")
            {
                body++;
            }

            if (body >= tokens.Length || tokens[body].Kind != ShaderSyntaxKind.OpenBraceToken || match[body] < 0)
            {
                return;
            }

            // 引数の並びに型が無ければ、関数の定義ではない (マクロの中の呼び出し { … } など)。
            List<string> parameters = SplitStrings(tokens, at + 2, close - 1);

            // 引数のない並びは、空の文字列 1 つになる。
            if (parameters is [""] or ["void"])
            {
                parameters.Clear();
            }

            if (parameters.Any(p => !p.Contains(' ', StringComparison.Ordinal) && !p.Contains('&', StringComparison.Ordinal)))
            {
                return;
            }

            string? owner = at >= 2 && tokens[at - 1].Kind == ShaderSyntaxKind.ColonColonToken ? QualifierName(tokens, at - 2) : enclosing;

            if (owner is null)
            {
                return;
            }

            ImmutableArray<string> names = [.. parameters.Select(ParameterName)];
            into.GetOrAdd(owner, _ => []).Add(new ModifyFunction(owner, path, names, tokens[(body + 1)..match[body]]));
        }

        /// <summary>
        /// <c>X::F</c> の <c>X</c> の名前を取る。テンプレートのクラスの関数 (<c>TGPUSkinVertexFactory&lt;BoneInfluenceType&gt;::F</c>) は、
        /// テンプレートの引数を除いたクラスの名前にする。
        /// </summary>
        /// <param name="tokens">トークン。</param>
        /// <param name="last"><c>::</c> の直前のトークンの位置。</param>
        /// <returns>名前。取れなければ <see langword="null"/>。</returns>
        /// <remarks>
        /// 以前は <c>&gt;</c> を名前として覚え、スキンメッシュの頂点ファクトリの <c>ModifyCompilationEnvironment</c> を実行していなかった
        /// (<c>GPU_SKINNED_MESH_FACTORY</c> などを生成物に書いていなかった)。
        /// </remarks>
        private static string? QualifierName(ShaderSyntaxToken[] tokens, int last)
        {
            if (tokens[last].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                return tokens[last].Text;
            }

            if (tokens[last].Kind != ShaderSyntaxKind.GreaterThanToken)
            {
                return null;
            }

            int depth = 0;

            for (int i = last; i >= 1; i--)
            {
                depth += tokens[i].Kind switch
                {
                    ShaderSyntaxKind.GreaterThanToken => 1,
                    ShaderSyntaxKind.LessThanToken => -1,
                    _ => 0,
                };

                if (depth == 0)
                {
                    return tokens[i - 1].Kind == ShaderSyntaxKind.IdentifierToken ? tokens[i - 1].Text : null;
                }
            }

            return null;
        }

        /// <summary>引数の宣言から名前を取る (<c>const FFoo&amp; Parameters = X</c> → <c>Parameters</c>)。</summary>
        private static string ParameterName(string declaration)
        {
            int equals = declaration.IndexOf('=', StringComparison.Ordinal);
            string head = (equals >= 0 ? declaration[..equals] : declaration).Trim();
            int last = head.Length;

            while (last > 0 && (char.IsLetterOrDigit(head[last - 1]) || head[last - 1] == '_'))
            {
                last--;
            }

            return head[last..];
        }

        // --------------------------------------------------------------
        // 評価
        // --------------------------------------------------------------

        /// <summary>パーミュテーションの値の組を並べて評価する上限。超えるクラスは、組ごとには評価しない。</summary>
        /// <remarks>
        /// 組ごとに <c>ShouldCompilePermutation</c> と <c>ModifyCompilationEnvironment</c> を実行する。
        /// Lumen の大きいクラスでも 1,000 前後に収まる。
        /// </remarks>
        private const int MaxEnumeratedPermutations = 4096;

        /// <summary>クラスのマクロとパーミュテーションを求める。</summary>
        /// <param name="key">クラスの鍵 (<see cref="ClassKey"/>)。テンプレートなら引数を含む。</param>
        /// <returns>求めたもの。クラスが見つからなければ <see langword="null"/>。</returns>
        /// <remarks>
        /// <para>
        /// パーミュテーションの値の組ごとに、エンジンと同じ関数を実行する。
        /// <c>ShouldCompilePermutation</c> が <see langword="false"/> を返す組 (<c>RemapPermutation</c> で書き換わる組を含む) はコンパイルされない。
        /// 残った組ごとに <c>ModifyCompilationEnvironment</c> を実行して、定義とフラグを求める。
        /// 組ごとに値の変わる定義は構成を切り替えるシンボルにし、同時には現れない値の組は、同時には有効にならない組として書き出す
        /// (<see cref="UnrealShaderClass.Exclusions"/>)。
        /// </para>
        /// <para>
        /// 組が多すぎるか、値の分からない次元があれば、組ごとには評価せず、パーミュテーションの値によらない部分だけを読む (以前のとおり)。
        /// </para>
        /// </remarks>
        public UnrealShaderClass? Evaluate(string key)
        {
            UnrealShaderClass? evaluated = EvaluateWithoutVertexFactories(key, out bool vertexFactoryAxis, out ImmutableArray<int> vertexFactoryValues);

            if (evaluated is not null && vertexFactoryAxis)
            {
                evaluated = evaluated with
                {
                    Permutations = evaluated.Permutations.SetItem(UnrealVertexFactories.Macro, vertexFactoryValues),
                };
            }

            // パーミュテーションを、構成を切り替えるシンボルにしない解析では、頂点ファクトリを 1 つに決めて読む。
            // そのクラスが LocalVertexFactory とコンパイルされないなら、コンパイルされるものの最初を使う
            // (髪の頂点ファクトリとだけコンパイルされる HairStrandsMaterialVS.usf を、静的メッシュの頂点ファクトリで読まない)。
            if (evaluated is not null
                && evaluated.Permutations.TryGetValue(UnrealVertexFactories.Macro, out ImmutableArray<int>? allowed)
                && allowed is { IsEmpty: false } values)
            {
                int local = _vertexFactories.IndexOf(_vertexFactories.FirstOrDefault(f => f.Name == UnrealVertexFactories.DefaultName)!);
                int fallback = values.Contains(local) ? local : values[0];
                evaluated = evaluated with
                {
                    Defines = evaluated.Defines.SetItem(UnrealVertexFactories.DefaultMacro, fallback.ToString(CultureInfo.InvariantCulture)),
                };
            }

            return evaluated;
        }

        /// <summary>クラスのマクロとパーミュテーションを求める (<see cref="Evaluate(string)"/>)。</summary>
        /// <param name="key">クラスの鍵。</param>
        /// <param name="vertexFactoryAxis">
        /// 頂点ファクトリを切り替えるシンボルを、組ごとには評価せず、すべての値で足すか。
        /// メッシュに描くマテリアルのシェーダーで、<c>ShouldCompilePermutation</c> が頂点ファクトリを見ないときである。
        /// 組ごとに評価すると、頂点ファクトリの数だけ実行することになる。
        /// </param>
        /// <param name="vertexFactoryValues">頂点ファクトリを切り替えるシンボルをすべての値で足すときの、使える頂点ファクトリの番号。</param>
        /// <returns>求めたもの。クラスが見つからなければ <see langword="null"/>。</returns>
        private UnrealShaderClass? EvaluateWithoutVertexFactories(string key, out bool vertexFactoryAxis, out ImmutableArray<int> vertexFactoryValues)
        {
            vertexFactoryAxis = false;
            vertexFactoryValues = [];

            if (!_classes.TryGetValue(BareClassName(key), out ConcurrentBag<ClassDeclaration>? declarations))
            {
                return null;
            }

            ClassDeclaration declaration = declarations.OrderBy(d => d.File, StringComparer.Ordinal).First();
            Dictionary<string, ShaderSyntaxToken[]> templateBindings = TemplateBindings(declaration, key);

            List<(string Dimension, string Macro, ImmutableArray<int>? Values)> axes = [];

            if (FindDomain(declaration, "FPermutationDomain", 0) is { } domain)
            {
                CollectDimensions(domain, axes, 0);
            }

            SortedDictionary<string, ImmutableArray<int>?> permutations = new(StringComparer.Ordinal);

            // 頂点ファクトリも、構成を切り替えるシンボルにする。ShouldCompilePermutation が頂点ファクトリを見るなら、組ごとに、使える頂点ファクトリを決める。
            // 見ないなら、どの頂点ファクトリともコンパイルされるので、組ごとには評価せずに足す。
            if (!_vertexFactories.IsEmpty && IsMeshMaterialShader(declaration))
            {
                ImmutableArray<int> compatible = CompatibleVertexFactories(declaration);

                if (ChecksVertexFactory(declaration))
                {
                    axes.Add((VertexFactoryDimension, UnrealVertexFactories.Macro, compatible));
                }
                else
                {
                    vertexFactoryAxis = true;
                    vertexFactoryValues = compatible;
                }
            }

            foreach ((_, string macro, ImmutableArray<int>? values) in axes)
            {
                permutations[macro] = values;
            }

            (ModifyFunction Function, ClassDeclaration Class)? modify = FindEntryFunction(declaration, _functions, 2, 0);

            if (axes.All(a => a.Values is { IsEmpty: false })
                && axes.Aggregate(1L, (product, a) => Math.Min(product * a.Values!.Value.Length, MaxEnumeratedPermutations + 1L)) <= MaxEnumeratedPermutations)
            {
                List<(Dictionary<string, long> Vector, Environment Environment)> results = Enumerate(declaration, modify, axes, templateBindings);

                if (results.Count > 0)
                {
                    return Summarize(key, axes, results);
                }

                // どの組も ShouldCompilePermutation が false と決めた。このプラットフォームではコンパイルされない
                // (RTWriteMaskDecode.usf。RHISupportsRenderTargetWriteMask は PC で false)。
                return new UnrealShaderClass(
                    key,
                    ImmutableSortedDictionary<string, string?>.Empty.WithComparers(StringComparer.Ordinal),
                    permutations.ToImmutableSortedDictionary(StringComparer.Ordinal),
                    ImmutableSortedDictionary<string, string?>.Empty.WithComparers(StringComparer.Ordinal))
                {
                    NeverCompiled = true,
                };
            }

            Environment environment = new();

            if (modify is { } entry)
            {
                Execute(entry.Function, entry.Class, new(templateBindings, StringComparer.Ordinal), environment, certain: true, depth: 0, vector: null);
            }

            return new UnrealShaderClass(
                key,
                environment.Defines.ToImmutableSortedDictionary(StringComparer.Ordinal),
                permutations.ToImmutableSortedDictionary(StringComparer.Ordinal),
                environment.Flags.ToImmutableSortedDictionary(StringComparer.Ordinal))
            {
                Exclusions = [.. ComparisonExclusions([environment])],
            };
        }

        /// <summary>テンプレートのクラスの仮引数に、鍵に書かれた実引数を結び付ける。</summary>
        /// <param name="declaration">クラスの宣言。</param>
        /// <param name="key">クラスの鍵 (<c>TFoo&lt;A,B&gt;</c>)。</param>
        /// <returns>仮引数の名前から、実引数のトークン。テンプレートでないか、引数が無ければ空。</returns>
        private static Dictionary<string, ShaderSyntaxToken[]> TemplateBindings(ClassDeclaration declaration, string key)
        {
            Dictionary<string, ShaderSyntaxToken[]> bindings = new(StringComparer.Ordinal);
            int angle = key.IndexOf('<', StringComparison.Ordinal);

            if (declaration.TemplateParameters.IsEmpty || angle < 0 || !key.EndsWith('>'))
            {
                return bindings;
            }

            ShaderSyntaxToken[] tokens = Lex(key[(angle + 1)..^1]);
            List<ShaderSyntaxToken[]> arguments = SplitTokens(tokens, 0, tokens.Length);

            for (int i = 0; i < arguments.Count && i < declaration.TemplateParameters.Length; i++)
            {
                bindings[declaration.TemplateParameters[i]] = arguments[i];
            }

            return bindings;
        }

        /// <summary>パーミュテーションの値の組ごとに、コンパイルされるかと、定義とフラグを求める。</summary>
        /// <returns>コンパイルされる組と、その組の定義とフラグ。</returns>
        private List<(Dictionary<string, long> Vector, Environment Environment)> Enumerate(
            ClassDeclaration declaration,
            (ModifyFunction Function, ClassDeclaration Class)? modify,
            List<(string Dimension, string Macro, ImmutableArray<int>? Values)> axes,
            Dictionary<string, ShaderSyntaxToken[]> templateBindings)
        {
            List<(Dictionary<string, long> Vector, Environment Environment)> results = [];
            (ModifyFunction Function, ClassDeclaration Class)? shouldCompile = FindEntryFunction(declaration, _shouldCompile, 1, 0);
            int[] indices = new int[axes.Count];

            while (true)
            {
                Dictionary<string, long> vector = new(StringComparer.Ordinal);

                for (int k = 0; k < axes.Count; k++)
                {
                    vector[axes[k].Dimension] = axes[k].Values!.Value[indices[k]];
                }

                bool compiles = true;

                if (shouldCompile is { } should)
                {
                    Context checkContext = Execute(should.Function, should.Class, new(templateBindings, StringComparer.Ordinal), new Environment(), certain: true, depth: 0, vector);
                    compiles = checkContext.State.Result?.AsBool != false;
                }

                if (compiles)
                {
                    Environment environment = new();

                    if (modify is { } entry)
                    {
                        Execute(entry.Function, entry.Class, new(templateBindings, StringComparer.Ordinal), environment, certain: true, depth: 0, vector);
                    }

                    results.Add((vector, environment));
                }

                // 次の組へ。
                int position = axes.Count - 1;

                while (position >= 0 && ++indices[position] >= axes[position].Values!.Value.Length)
                {
                    indices[position] = 0;
                    position--;
                }

                if (position < 0)
                {
                    break;
                }
            }

            return results;
        }

        /// <summary>組ごとの結果を、クラスの一覧の形にまとめる。</summary>
        /// <param name="key">クラスの鍵。</param>
        /// <param name="axes">パーミュテーションの次元。</param>
        /// <param name="results">コンパイルされる組と、その組の定義とフラグ。</param>
        /// <returns>まとめたクラス。</returns>
        private static UnrealShaderClass Summarize(
            string key,
            List<(string Dimension, string Macro, ImmutableArray<int>? Values)> axes,
            List<(Dictionary<string, long> Vector, Environment Environment)> results)
        {
            SortedDictionary<string, ImmutableArray<int>?> permutations = new(StringComparer.Ordinal);
            SortedDictionary<string, ImmutableArray<int>> varying = new(StringComparer.Ordinal);

            // 組ごとの値。構成を切り替えるシンボルになるもの (パーミュテーションと、組で値の変わる定義とフラグ) を、同時に現れるかを見るのに使う。
            List<Dictionary<string, long>> rows = [.. results.Select(_ => new Dictionary<string, long>(StringComparer.Ordinal))];

            foreach ((string dimension, string macro, _) in axes)
            {
                permutations[macro] = [.. results.Select(r => (int)r.Vector[dimension]).Distinct().Order()];

                for (int i = 0; i < results.Count; i++)
                {
                    rows[i][macro] = results[i].Vector[dimension];
                }
            }

            SortedDictionary<string, string?> defines = Collapse(results.Select(r => r.Environment.Defines).ToList(), "0", varying, rows);
            SortedDictionary<string, string?> flags = Collapse(results.Select(r => r.Environment.Flags).ToList(), "0", varying, rows);

            // 2 つ以上の値をとる名前の、同時には現れない値の組。
            List<string> names = [.. rows[0].Keys.Where(n => rows.Select(r => r[n]).Distinct().Skip(1).Any()).Order(StringComparer.Ordinal)];
            List<KeyValuePair<string, string>> exclusions = [];

            for (int a = 0; a < names.Count; a++)
            {
                for (int b = a + 1; b < names.Count; b++)
                {
                    HashSet<(long, long)> together = [.. rows.Select(r => (r[names[a]], r[names[b]]))];

                    foreach (long left in rows.Select(r => r[names[a]]).Distinct().Order())
                    {
                        foreach (long right in rows.Select(r => r[names[b]]).Distinct().Order())
                        {
                            if (!together.Contains((left, right)))
                            {
                                exclusions.Add(new(Atom(names[a], left), Atom(names[b], right)));
                            }
                        }
                    }
                }
            }

            return new UnrealShaderClass(
                key,
                defines.ToImmutableSortedDictionary(StringComparer.Ordinal),
                permutations.ToImmutableSortedDictionary(StringComparer.Ordinal),
                flags.ToImmutableSortedDictionary(StringComparer.Ordinal))
            {
                Varying = varying.ToImmutableSortedDictionary(StringComparer.Ordinal),
                Exclusions = [.. exclusions, .. ComparisonExclusions([.. results.Select(r => r.Environment)])],
            };

            static string Atom(string name, long value) => name + "==" + value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>組ごとの定義 (またはフラグ) を、どの組でも同じ値のもの、組で整数の値が変わるもの、決まらないものに分ける。</summary>
        /// <param name="perVector">組ごとの定義。</param>
        /// <param name="absent">その組で定義しなかったときの値 (条件式では 0 と読まれる)。</param>
        /// <param name="varying">組で整数の値が変わる名前と値を足す先。</param>
        /// <param name="rows">組ごとの、構成を切り替えるシンボルの値を足す先。</param>
        /// <returns>どの組でも同じ値のものと、決まらないもの (<see langword="null"/>)。</returns>
        private static SortedDictionary<string, string?> Collapse(
            List<SortedDictionary<string, string?>> perVector,
            string absent,
            SortedDictionary<string, ImmutableArray<int>> varying,
            List<Dictionary<string, long>> rows)
        {
            SortedDictionary<string, string?> collapsed = new(StringComparer.Ordinal);

            foreach (string name in perVector.SelectMany(d => d.Keys).Distinct(StringComparer.Ordinal))
            {
                List<string?> values = [.. perVector.Select(d => d.TryGetValue(name, out string? v) ? v : absent)];

                if (values.Any(v => v is null))
                {
                    collapsed[name] = null;
                }
                else if (values.Distinct(StringComparer.Ordinal).Count() == 1)
                {
                    collapsed[name] = values[0];
                }
                else if (values.All(v => TryParseInteger(v!, out _)))
                {
                    long[] numbers = [.. values.Select(v => TryParseInteger(v!, out long n) ? n : 0)];
                    varying[name] = [.. numbers.Select(n => (int)n).Distinct().Order()];

                    for (int i = 0; i < rows.Count; i++)
                    {
                        rows[i][name] = numbers[i];
                    }
                }
                else
                {
                    collapsed[name] = null;
                }
            }

            return collapsed;
        }

        /// <summary>クラスの宣言を探す。同じ名前が複数あれば、指定したファイルのものを選ぶ。</summary>
        private ClassDeclaration? FindClass(string name, string? preferredFile)
            => _classes.TryGetValue(name, out ConcurrentBag<ClassDeclaration>? found)
                ? found.OrderBy(d => d.File == preferredFile ? 0 : 1).ThenBy(d => d.File, StringComparer.Ordinal).First()
                : null;

        /// <summary>エンジンが呼ぶ関数を探す。クラスに無ければ、基底のクラスのものを使う (C++ の名前の探し方)。</summary>
        /// <param name="declaration">クラス。</param>
        /// <param name="functions">探す関数の種類。</param>
        /// <param name="parameterCount">エンジンが渡す引数の数 (<c>ModifyCompilationEnvironment</c> は 2、<c>ShouldCompilePermutation</c> は 1)。</param>
        /// <param name="depth">基底をたどった深さ。</param>
        private (ModifyFunction Function, ClassDeclaration Class)? FindEntryFunction(
            ClassDeclaration declaration,
            ConcurrentDictionary<string, ConcurrentBag<ModifyFunction>> functions,
            int parameterCount,
            int depth)
        {
            if (depth > MaxCallDepth)
            {
                return null;
            }

            if (functions.TryGetValue(declaration.Name, out ConcurrentBag<ModifyFunction>? own))
            {
                ModifyFunction? entry = own
                    .Where(f => f.Parameters.Length == parameterCount)
                    .OrderBy(f => f.File == declaration.File ? 0 : 1)
                    .ThenBy(f => f.File, StringComparer.Ordinal)
                    .FirstOrDefault();

                if (entry is not null)
                {
                    return (entry, declaration);
                }
            }

            foreach (string baseName in declaration.Bases)
            {
                if (FindClass(baseName, declaration.File) is { } baseClass
                    && FindEntryFunction(baseClass, functions, parameterCount, depth + 1) is { } found)
                {
                    return found;
                }
            }

            return null;
        }

        /// <summary>関数を探す。クラスに無ければ基底のクラスから探す。</summary>
        private (ModifyFunction Function, ClassDeclaration Class)? FindFunction(
            ConcurrentDictionary<string, ConcurrentBag<ModifyFunction>> functions,
            string className,
            string? preferredFile,
            int argumentCount,
            ModifyFunction? exclude,
            int depth)
        {
            if (depth > MaxCallDepth || FindClass(className, preferredFile) is not { } declaration)
            {
                // クラスとして宣言していない名前空間の関数 (FForwardLightingParameters::ModifyCompilationEnvironment など) も探す。
                return functions.TryGetValue(className, out ConcurrentBag<ModifyFunction>? loose)
                       && loose.FirstOrDefault(f => f != exclude && f.Parameters.Length == argumentCount) is { } function
                    ? (function, new ClassDeclaration(className, function.File, []))
                    : null;
            }

            if (functions.TryGetValue(declaration.Name, out ConcurrentBag<ModifyFunction>? own)
                && own
                    .Where(f => f != exclude && f.Parameters.Length == argumentCount)
                    .OrderBy(f => f.File == declaration.File ? 0 : 1)
                    .FirstOrDefault() is { } found)
            {
                return (found, declaration);
            }

            foreach (string baseName in declaration.Bases)
            {
                if (FindFunction(functions, baseName, declaration.File, argumentCount, exclude, depth + 1) is { } inherited)
                {
                    return inherited;
                }
            }

            return null;
        }

        /// <summary>関数の本体を実行する。</summary>
        /// <param name="function">関数。</param>
        /// <param name="owner">関数を持つクラス (<c>Super</c> と修飾の無い呼び出しを解決する)。</param>
        /// <param name="bindings">引数の名前から、渡した値の式。</param>
        /// <param name="environment">定義を足す先。</param>
        /// <param name="certain">必ず通るか。</param>
        /// <param name="depth">呼び出しの深さ。</param>
        /// <param name="vector">パーミュテーションの値の組 (次元のクラスの名前から値)。組ごとに評価しないなら <see langword="null"/>。</param>
        /// <param name="vectorNames">値の組を指す名前 (<c>RemapPermutation</c> の引数など)。</param>
        /// <returns>実行の文脈。戻り値と、値の組を決められなかったかを持つ。</returns>
        private Context Execute(
            ModifyFunction function,
            ClassDeclaration owner,
            Dictionary<string, ShaderSyntaxToken[]> bindings,
            Environment environment,
            bool certain,
            int depth,
            Dictionary<string, long>? vector,
            IEnumerable<string>? vectorNames = null)
        {
            Context context = new(function, owner, new(bindings, StringComparer.Ordinal), environment, depth)
            {
                Vector = vector,
            };

            context.VectorNames.UnionWith(vectorNames ?? []);

            if (depth > MaxCallDepth)
            {
                return context;
            }

            ShaderSyntaxToken[] body = function.Body;
            int[] match = MatchBraces(body);
            bool returned = false;
            ExecuteRange(body, match, 0, body.Length, context, certain, ref returned);
            return context;
        }

        /// <summary>実行の文脈。</summary>
        private sealed record Context(
            ModifyFunction Function,
            ClassDeclaration Owner,
            Dictionary<string, ShaderSyntaxToken[]> Bindings,
            Environment Environment,
            int Depth)
        {
            /// <summary>パーミュテーションの値の組。組ごとに評価しないなら <see langword="null"/>。<c>Set&lt;FDim&gt;()</c> で書き換わる。</summary>
            public Dictionary<string, long>? Vector { get; init; }

            /// <summary>値の組を指す名前 (<c>FPermutationDomain PermutationVector(…)</c> の <c>PermutationVector</c>)。</summary>
            public HashSet<string> VectorNames { get; } = new(StringComparer.Ordinal);

            /// <summary>いま実行している、通るかどうか決まらない分岐 (条件の決まらない if の分岐、ループの本体) の入れ子の深さ。</summary>
            /// <remarks>
            /// 0 なら、ここに届いた道ではどの文も実行されている。<c>if (決まらない) { return false; }</c> のあとは「必ずは通らない」が、
            /// 届いた道では、そのあとのローカル変数への代入は必ず行われているので、値を使える
            /// (PathTracing.cpp の TPathTracingMaterial の bUseProceduralPrimitive)。
            /// </remarks>
            public int UndecidedBranches { get; set; }

            /// <summary>戻り値と、値の組を決められなかったか。</summary>
            public ExecutionState State { get; } = new();
        }

        /// <summary>実行の結果のうち、文脈の外へ返すもの。</summary>
        private sealed class ExecutionState
        {
            /// <summary>必ず通る <c>return</c> の値。届かなければ <see langword="null"/>。</summary>
            public Value? Return { get; set; }

            /// <summary>決まらない分岐の中の <c>return</c> の値 (通るかもしれない <c>return</c>)。</summary>
            public List<Value> PossibleReturns { get; } = [];

            /// <summary>関数の戻り値。必ず通る <c>return</c> と、通るかもしれない <c>return</c> の値がどれも同じならその値、違えば決まらない値。</summary>
            /// <remarks>
            /// <c>if (決まらない) { return false; } return false;</c> は false である (Substrate.cpp の FSubstrateClosureTilePassCS)。
            /// <c>if (決まらない) { return true; } return false;</c> は決まらない (PostProcessMaterial.cpp の FPostProcessMaterialPS)。
            /// 通るかもしれない <c>return</c> を見ずに後ろの <c>return false;</c> だけを見ると、コンパイルされるクラスを、されないと読む。
            /// </remarks>
            public Value? Result
            {
                get
                {
                    if (PossibleReturns.Count == 0)
                    {
                        return Return;
                    }

                    Value[] all = Return is { } certain ? [.. PossibleReturns, certain] : [.. PossibleReturns];
                    return all.Distinct().Count() == 1 ? all[0] : Value.Unknown;
                }
            }

            /// <summary>値の組を、決まらない値で書き換えたか (<c>RemapPermutation</c> の結果が決まらない)。</summary>
            public bool VectorUnknown { get; set; }
        }

        /// <summary>文の並びを実行する。</summary>
        /// <param name="body">関数の本体のトークン。</param>
        /// <param name="match">波括弧の対応。</param>
        /// <param name="start">並びの先頭。</param>
        /// <param name="end">並びの終わり (含まない)。</param>
        /// <param name="context">実行の文脈。</param>
        /// <param name="certain">必ず通るか。</param>
        /// <param name="returned">必ず通る <c>return</c> に達したら立てる。決まらない <c>return</c> のあとは、必ず通るとは言えない。</param>
        private void ExecuteRange(ShaderSyntaxToken[] body, int[] match, int start, int end, Context context, bool certain, ref bool returned)
        {
            int i = start;

            while (i < end && !returned)
            {
                ShaderSyntaxToken token = body[i];

                if (token.Kind == ShaderSyntaxKind.OpenBraceToken)
                {
                    int close = match[i] < 0 ? end : match[i];
                    ExecuteRange(body, match, i + 1, close, context, certain, ref returned);
                    i = close + 1;
                    continue;
                }

                if (token.Text == "if" && i + 1 < end && body[i + 1].Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    int conditionEnd = SkipParens(body, i + 1);
                    bool? condition = Evaluate(body[(i + 2)..(conditionEnd - 1)], context, 0).AsBool;
                    int thenEnd = StatementEnd(body, match, conditionEnd, end);
                    int elseStart = thenEnd;
                    int elseEnd = thenEnd;

                    if (thenEnd < end && body[thenEnd].Text == "else")
                    {
                        elseStart = thenEnd + 1;
                        elseEnd = StatementEnd(body, match, elseStart, end);
                    }

                    bool thenReturned = false;
                    bool elseReturned = false;

                    if (condition is null)
                    {
                        context.UndecidedBranches++;
                    }

                    if (condition != false)
                    {
                        ExecuteRange(body, match, conditionEnd, thenEnd, context, certain && condition == true, ref thenReturned);
                    }

                    if (condition != true && elseEnd > elseStart)
                    {
                        ExecuteRange(body, match, elseStart, elseEnd, context, certain && condition == false, ref elseReturned);
                    }

                    if (condition is null)
                    {
                        context.UndecidedBranches--;
                    }

                    // 通る分岐が戻るなら、そのあとの文には届かない (決まらない文脈の中でも同じ)。片方の分岐だけが戻るなら、そのあとの文は必ずは通らない。
                    if (thenReturned || elseReturned)
                    {
                        if (condition == true ? thenReturned : condition == false ? elseReturned : thenReturned && elseReturned)
                        {
                            returned = true;
                        }
                        else
                        {
                            certain = false;
                        }
                    }

                    // 決まらない分岐 (か、その中の決まらない分岐) の return は、戻ったと決められない (returned は立たない)。
                    // それでも、そのあとの文は必ずは通らない。通るものとすると、後ろの return false; を必ず返すと読む
                    // (RenderUtils.cpp の UseSplineMeshSceneResources が、GPU Scene を使えるかの分岐の後ろで false を返していた)。
                    else if ((condition != false && ContainsReturn(body, conditionEnd, thenEnd))
                             || (condition != true && ContainsReturn(body, elseStart, elseEnd)))
                    {
                        certain = false;
                    }

                    i = elseEnd;
                    continue;
                }

                if (token.Text is "for" or "while" or "switch" or "do")
                {
                    int bodyStart = token.Text == "do" ? i + 1 : (i + 1 < end && body[i + 1].Kind == ShaderSyntaxKind.OpenParenToken ? SkipParens(body, i + 1) : i + 1);
                    int bodyEnd = StatementEnd(body, match, bodyStart, end);
                    context.UndecidedBranches++;

                    // switch は case ごとに、通るかどうか決まらない並びとして実行する。
                    // 1 つの並びとして実行すると、最初の case の return で抜け、ほかの case の return を戻り値の候補に入れない。
                    // PathTracing.cpp の NeedsAnyHitShader(EBlendMode) を、最初の case の false と決め、
                    // AnyHit の TPathTracingMaterial がどの頂点ファクトリともコンパイルされないことにしていた。
                    List<(int Start, int End, string? Label)> sections = token.Text == "switch" ? SwitchSections(body, match, bodyStart, bodyEnd) : [(bodyStart, bodyEnd, null)];

                    // シェーダープラットフォームで分ける switch (case SP_METAL: …) で、解析するプラットフォームの case が無ければ、default だけを実行する
                    // (RuntimeVirtualTextureRender.cpp の UseEtcProfile)。
                    if (token.Text == "switch"
                        && sections.Any(section => section.Label is not null)
                        && sections.All(section => section.Label is null || (section.Label.StartsWith("SP_", StringComparison.Ordinal) && section.Label != "SP_" + ShaderPlatform)))
                    {
                        context.UndecidedBranches--;

                        foreach ((int sectionStart, int sectionEnd, _) in sections.Where(section => section.Label is null))
                        {
                            ExecuteRange(body, match, sectionStart, sectionEnd, context, certain, ref returned);
                        }

                        i = bodyEnd;
                        continue;
                    }

                    foreach ((int sectionStart, int sectionEnd, _) in sections)
                    {
                        bool ignored = false;
                        ExecuteRange(body, match, sectionStart, sectionEnd, context, certain: false, ref ignored);
                    }

                    context.UndecidedBranches--;

                    // 中の return で戻るかもしれないので、そのあとの文は必ずは通らない (if と同じ)。
                    if (ContainsReturn(body, bodyStart, bodyEnd))
                    {
                        certain = false;
                    }

                    // do { } while (…); の while の部分を飛ばす。
                    i = token.Text == "do" ? StatementEnd(body, match, bodyEnd, end) : bodyEnd;
                    continue;
                }

                int statementEnd = StatementEnd(body, match, i, end);

                if (token.Text == "return")
                {
                    if (certain)
                    {
                        // return の式 (ShouldCompilePermutation の真偽、RemapPermutation の組)。
                        int expressionEnd = statementEnd > i + 1 && body[statementEnd - 1].Kind == ShaderSyntaxKind.SemicolonToken ? statementEnd - 1 : statementEnd;

                        if (expressionEnd > i + 1)
                        {
                            context.State.Return = Evaluate(body[(i + 1)..expressionEnd], context, 0);
                        }

                        returned = true;
                        return;
                    }

                    // 通るかもしれない return。値を覚えておき、関数の戻り値を決めるときに合わせて見る (ExecutionState.Result)。
                    // この道はここで戻るので、同じ並びの後ろの文には届かない。
                    int possibleEnd = statementEnd > i + 1 && body[statementEnd - 1].Kind == ShaderSyntaxKind.SemicolonToken ? statementEnd - 1 : statementEnd;
                    context.State.PossibleReturns.Add(possibleEnd > i + 1 ? Evaluate(body[(i + 1)..possibleEnd], context, 0) : Value.Unknown);
                    returned = true;
                    return;
                }

                ExecuteStatement(body[i..statementEnd], context, certain);
                i = statementEnd;
            }
        }

        /// <summary><c>switch</c> の本体を、<c>case</c> と <c>default</c> のラベルごとの並びに分ける。</summary>
        /// <param name="body">関数の本体のトークン。</param>
        /// <param name="match">対応する括弧の位置。</param>
        /// <param name="start">本体 (波括弧) の始まり。</param>
        /// <param name="end">本体の終わり (含まない)。</param>
        /// <returns>
        /// ラベルの後ろから次のラベルまでの並びと、そのラベル (<c>case</c> の値のテキスト。<c>default</c> は <see langword="null"/>)。
        /// 分けられなければ本体全体 (ラベルは <see langword="null"/>)。
        /// </returns>
        private static List<(int Start, int End, string? Label)> SwitchSections(ShaderSyntaxToken[] body, int[] match, int start, int end)
        {
            // 本体の波括弧の中の、case と default のラベルの後ろから、次のラベルまで。
            if (start >= end || body[start].Kind != ShaderSyntaxKind.OpenBraceToken || match[start] < 0)
            {
                return [(start, end, null)];
            }

            int close = match[start];
            List<(int Start, int End, string? Label)> sections = [];
            int? sectionStart = null;
            string? sectionLabel = null;
            int depth = 0;

            for (int k = start + 1; k < close; k++)
            {
                depth += body[k].Kind switch
                {
                    ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.OpenParenToken => 1,
                    ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.CloseParenToken => -1,
                    _ => 0,
                };

                if (depth != 0 || body[k].Text is not ("case" or "default"))
                {
                    continue;
                }

                int colon = k + 1;

                while (colon < close && body[colon].Kind != ShaderSyntaxKind.ColonToken)
                {
                    colon++;
                }

                if (sectionStart is { } previous)
                {
                    sections.Add((previous, k, sectionLabel));
                }

                sectionLabel = body[k].Text == "default" ? null : string.Concat(body[(k + 1)..colon].Select(t => t.Text));
                sectionStart = colon + 1;
                k = colon;
            }

            if (sectionStart is { } last)
            {
                sections.Add((last, close, sectionLabel));
            }

            return sections.Count > 0 ? sections : [(start, end, null)];
        }

        /// <summary>範囲の中に、この関数から戻る <c>return</c> があるか (入れ子の分岐の中も含む)。</summary>
        /// <param name="body">関数の本体。</param>
        /// <param name="start">範囲の始まり。</param>
        /// <param name="end">範囲の終わり (含まない)。</param>
        /// <returns>あれば <see langword="true"/>。</returns>
        /// <remarks>
        /// ラムダの本体 (<c>[](…) { return …; }</c>) の <c>return</c> は、ラムダから戻るだけなので数えない
        /// (<c>GlobalBeginCompileShader</c> の <c>GetBindlessString</c>)。
        /// </remarks>
        private static bool ContainsReturn(ShaderSyntaxToken[] body, int start, int end)
        {
            int[] match = MatchBraces(body);

            for (int i = start; i < end; i++)
            {
                if (body[i].Kind == ShaderSyntaxKind.OpenBraceToken && IsLambdaBody(body, i) && match[i] > i)
                {
                    i = match[i];
                    continue;
                }

                if (body[i].Text == "return")
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary><c>{</c> がラムダの本体の始まりか (<c>[…](…) {</c>、<c>[…] {</c>、<c>[…](…) -&gt; T {</c>、<c>mutable</c> 付き)。</summary>
        /// <param name="body">関数の本体。</param>
        /// <param name="open"><c>{</c> の位置。</param>
        /// <returns>ラムダの本体なら <see langword="true"/>。</returns>
        private static bool IsLambdaBody(ShaderSyntaxToken[] body, int open)
        {
            int i = open - 1;

            // -> T と mutable / constexpr を飛ばす。
            while (i >= 0 && body[i].Kind == ShaderSyntaxKind.IdentifierToken && body[i].Text is not "else" and not "do")
            {
                i--;
            }

            // -> は - と > の 2 つのトークンになる。
            if (i >= 1 && body[i].Kind == ShaderSyntaxKind.GreaterThanToken && body[i - 1].Kind == ShaderSyntaxKind.MinusToken)
            {
                i -= 2;

                while (i >= 0 && body[i].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.ColonColonToken)
                {
                    i--;
                }
            }

            if (i >= 0 && body[i].Kind == ShaderSyntaxKind.CloseParenToken)
            {
                int depth = 0;

                for (; i >= 0; i--)
                {
                    depth += body[i].Kind switch
                    {
                        ShaderSyntaxKind.CloseParenToken => 1,
                        ShaderSyntaxKind.OpenParenToken => -1,
                        _ => 0,
                    };

                    if (depth == 0)
                    {
                        break;
                    }
                }

                i--;
            }

            return i >= 0 && body[i].Kind == ShaderSyntaxKind.CloseBracketToken;
        }

        /// <summary>値が決まらない定義の値が、式と定数を比べた結果なら、比べた式と定数を覚える (<see cref="Environment.Comparisons"/>)。</summary>
        /// <param name="name">定義の名前。</param>
        /// <param name="value">評価した値。</param>
        /// <param name="expression">値の式。</param>
        /// <param name="context">実行の文脈。</param>
        /// <param name="certain">必ず実行される文か。</param>
        private void NoteComparison(string name, Value value, ShaderSyntaxToken[] expression, Context context, bool certain)
        {
            context.Environment.Comparisons.Remove(name);

            if (certain && value.AsDefine is null && FindComparison(Substitute(expression, context.Bindings, 0), context) is { } comparison)
            {
                context.Environment.Comparisons[name] = comparison;
            }
        }

        /// <summary>
        /// 式が「式と定数を比べ、等しければ 0 でない数、違えば 0」(<c>Mode == EMode::A ? 1u : 0u</c>、<c>Mode == EMode::A</c>) なら、比べた式と定数を返す。
        /// </summary>
        /// <param name="tokens">式 (ローカル変数を置き換えたもの)。</param>
        /// <param name="context">実行の文脈。</param>
        /// <returns>比べた式と定数のテキスト。その形でなければ <see langword="null"/>。</returns>
        /// <remarks>定数は、数か、<c>::</c> で修飾した名前 (列挙の値) に限る。違う名前の列挙の値は、違う値とみなす。</remarks>
        private (string Subject, string Constant)? FindComparison(ShaderSyntaxToken[] tokens, Context context)
        {
            tokens = StripParens(tokens);

            if (TopLevelIndex(tokens, ShaderSyntaxKind.QuestionToken) is int question and > 0)
            {
                int colon = TopLevelIndex(tokens[(question + 1)..], ShaderSyntaxKind.ColonToken) is int c and >= 0 ? question + 1 + c : -1;

                if (colon < 0
                    || Evaluate(tokens[(question + 1)..colon], context, 0) is not { Kind: ValueKind.Number, Number: not 0 }
                    || Evaluate(tokens[(colon + 1)..], context, 0) is not { Kind: ValueKind.Number, Number: 0 })
                {
                    return null;
                }

                tokens = StripParens(tokens[..question]);
            }

            if (TopLevelIndex(tokens, ShaderSyntaxKind.EqualsEqualsToken) is not int equals || equals <= 0 || equals >= tokens.Length - 1)
            {
                return null;
            }

            ShaderSyntaxToken[] left = StripParens(tokens[..equals]);
            ShaderSyntaxToken[] right = StripParens(tokens[(equals + 1)..]);

            return IsConstant(right) && !IsConstant(left) ? (Text(left), Text(right))
                : IsConstant(left) && !IsConstant(right) ? (Text(right), Text(left))
                : null;

            static bool IsConstant(ShaderSyntaxToken[] side)
                => side is [{ Kind: ShaderSyntaxKind.NumericLiteralToken }]
                   || (side.Length >= 3 && side.Any(t => t.Kind == ShaderSyntaxKind.ColonColonToken)
                       && side.All(t => t.Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.ColonColonToken));

            static string Text(ShaderSyntaxToken[] side) => string.Join(" ", side.Select(t => t.Text));
        }

        /// <summary>式を囲む括弧を外す。</summary>
        private static ShaderSyntaxToken[] StripParens(ShaderSyntaxToken[] tokens)
        {
            while (tokens.Length >= 2 && tokens[0].Kind == ShaderSyntaxKind.OpenParenToken && SkipParens(tokens, 0) == tokens.Length)
            {
                tokens = tokens[1..^1];
            }

            return tokens;
        }

        /// <summary>括弧の外にある最初のトークンの位置。無ければ <see langword="null"/>。</summary>
        private static int? TopLevelIndex(ShaderSyntaxToken[] tokens, ShaderSyntaxKind kind)
        {
            int depth = 0;

            for (int i = 0; i < tokens.Length; i++)
            {
                depth += tokens[i].Kind switch
                {
                    ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken => 1,
                    ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBracketToken => -1,
                    _ => 0,
                };

                if (depth == 0 && tokens[i].Kind == kind)
                {
                    return i;
                }
            }

            return null;
        }

        /// <summary>同じ式を別の定数と比べた、値の決まらない定義どうしを、同時には有効にならない組として求める (<see cref="Environment.Comparisons"/>)。</summary>
        /// <param name="environments">組ごとの定義 (組ごとに評価しなければ 1 つ)。</param>
        /// <returns>どの組でも同時に 0 でない値にならない、定義の名前の組。</returns>
        /// <remarks>
        /// 同じ式の異なる比較結果を独立のマクロとすると、実在しない構成を作る。
        /// 各組で排他が記録されているか、どちらかの定義が 0 の場合だけ、その制約を残す。
        /// </remarks>
        private static List<KeyValuePair<string, string>> ComparisonExclusions(IReadOnlyList<Environment> environments)
        {
            SortedSet<(string, string)> candidates = [];

            foreach (Environment environment in environments)
            {
                foreach ((string left, (string leftSubject, string leftConstant)) in environment.Comparisons)
                {
                    foreach ((string right, (string rightSubject, string rightConstant)) in environment.Comparisons)
                    {
                        if (string.CompareOrdinal(left, right) < 0 && leftSubject == rightSubject && leftConstant != rightConstant)
                        {
                            candidates.Add((left, right));
                        }
                    }
                }
            }

            return
            [
                .. candidates
                    .Where(pair => environments.All(environment => Excludes(environment, pair.Item1, pair.Item2)))
                    .Select(pair => new KeyValuePair<string, string>(pair.Item1, pair.Item2)),
            ];

            static bool Excludes(Environment environment, string left, string right)
                => (environment.Comparisons.TryGetValue(left, out (string Subject, string Constant) a)
                    && environment.Comparisons.TryGetValue(right, out (string Subject, string Constant) b)
                    && a.Subject == b.Subject && a.Constant != b.Constant)
                   || IsZero(environment, left)
                   || IsZero(environment, right);

            static bool IsZero(Environment environment, string name)
                => !environment.Defines.TryGetValue(name, out string? value) || value == "0";
        }

        /// <summary>式の文を実行する (定義、フラグ、呼び出し、ローカル変数、値の組の書き換え)。</summary>
        private void ExecuteStatement(ShaderSyntaxToken[] statement, Context context, bool certain)
        {
            for (int i = 0; i < statement.Length; i++)
            {
                string text = statement[i].Text;

                // 値の組の書き換え: PermutationVector.Set<FDim>(Value)。
                if (text == "Set" && i >= 2 && statement[i - 1].Kind == ShaderSyntaxKind.DotToken
                    && context.VectorNames.Contains(statement[i - 2].Text)
                    && i + 1 < statement.Length && statement[i + 1].Text == "<")
                {
                    int angleEnd = SkipAngles(statement, i + 1);

                    if (angleEnd < statement.Length && statement[angleEnd].Kind == ShaderSyntaxKind.OpenParenToken)
                    {
                        string dimension = LastIdentifier(statement, i + 2, angleEnd - 1);
                        int setClose = SkipParens(statement, angleEnd);
                        Value assigned = Evaluate(statement[(angleEnd + 1)..(setClose - 1)], context, 0);

                        if (context.Vector is { } vector && vector.ContainsKey(dimension))
                        {
                            if (certain && assigned.Kind == ValueKind.Number)
                            {
                                vector[dimension] = assigned.Number;
                            }
                            else
                            {
                                context.State.VectorUnknown = true;
                            }
                        }

                        // 基底クラスの RemapPermutation が返す各次元の値を反映し、変更前の組をコンパイル対象に含めない。
                        else if (context.Vector is { } whole && IsPermutationDomain(dimension))
                        {
                            if (certain && assigned is { Kind: ValueKind.Vector, Text: { } remapped })
                            {
                                foreach (string pair in remapped.Split(',', StringSplitOptions.RemoveEmptyEntries))
                                {
                                    int separator = pair.LastIndexOf('=');
                                    whole[pair[..separator]] = long.Parse(pair[(separator + 1)..], CultureInfo.InvariantCulture);
                                }
                            }
                            else
                            {
                                context.State.VectorUnknown = true;
                            }
                        }

                        i = setClose - 1;
                        continue;
                    }
                }

                if (i + 1 >= statement.Length || statement[i + 1].Kind != ShaderSyntaxKind.OpenParenToken)
                {
                    continue;
                }

                int close = SkipParens(statement, i + 1);
                List<ShaderSyntaxToken[]> arguments = SplitTokens(statement, i + 2, close - 1);

                if (text == "SetDefine" && arguments.Count == 2 && DefineName(arguments[0]) is { } name)
                {
                    Value value = Evaluate(arguments[1], context, 0);
                    context.Environment.Set(context.Environment.Defines, name, certain ? value.AsDefine ?? DefinedWithUnknownValue : null);
                    NoteComparison(name, value, arguments[1], context, certain);
                    i = close - 1;
                }

                // まだ定義していなければ定義する (FGeometryCollectionVertexFactory の MANUAL_VERTEX_FETCH)。
                else if (text == "SetDefineIfUnset" && arguments.Count == 2 && DefineName(arguments[0]) is { } unsetName)
                {
                    if (!context.Environment.Defines.ContainsKey(unsetName))
                    {
                        Value value = Evaluate(arguments[1], context, 0);
                        context.Environment.Set(context.Environment.Defines, unsetName, certain ? value.AsDefine ?? DefinedWithUnknownValue : null);
                        NoteComparison(unsetName, value, arguments[1], context, certain);
                    }

                    i = close - 1;
                }
                else if (text is "SET_SHADER_DEFINE" or "SET_SHADER_DEFINE_AND_COMPILE_ARGUMENT" && arguments.Count == 3 && arguments[1] is [{ Kind: ShaderSyntaxKind.IdentifierToken } macro])
                {
                    Value value = Evaluate(arguments[2], context, 0);
                    context.Environment.Set(context.Environment.Defines, macro.Text, certain ? value.AsDefine ?? DefinedWithUnknownValue : null);
                    NoteComparison(macro.Text, value, arguments[2], context, certain);
                    i = close - 1;
                }
                else if (text == "Add" && i >= 2 && statement[i - 2].Text == "CompilerFlags"
                         && arguments.Count == 1 && arguments[0] is [{ Kind: ShaderSyntaxKind.IdentifierToken } flag])
                {
                    context.Environment.Set(context.Environment.Flags, flag.Text, certain ? "1" : null);
                    i = close - 1;
                }
                else if (text == "ModifyCompilationEnvironment")
                {
                    Call(statement, i, arguments, context, certain);
                    i = close - 1;
                }
            }

            // 値の組の宣言: FPermutationDomain PermutationVector(Parameters.PermutationId);
            // 組ごとに評価するときは、どの宣言も今の組を指す (RemapPermutation で書き換えた組は、コンパイルされる組と同じである)。
            if (statement.Length >= 3
                && statement[0].Text.EndsWith("PermutationDomain", StringComparison.Ordinal)
                && statement[1].Kind == ShaderSyntaxKind.IdentifierToken
                && statement[2].Kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.SemicolonToken)
            {
                context.VectorNames.Add(statement[1].Text);
                return;
            }

            // プラットフォームごとの ini の値: static FShaderPlatformCachedIniValue<int32> CVar(TEXT("r.X")); のあとの CVar.Get(Platform)。
            // コンソール変数を探す呼び出し (IConsoleManager::Get().FindConsoleVariable(TEXT("r.X"))) と同じに読む。
            // 知らないコンソール変数なら置き換えない。CVar.Get(…) の部分だけが決まらない値になり、式の残りは読める。
            if (ReadCachedIniValue(statement) is ({ } cachedName, { } cachedArgument)
                && Evaluate(cachedArgument, context, context.Depth + 1) is { Kind: ValueKind.String, Text: { } cachedVariable }
                && ConsoleValues.ContainsKey(cachedVariable))
            {
                if (certain || context.UndecidedBranches == 0)
                {
                    context.Bindings[cachedName] = [.. Lex("IConsoleManager::Get().FindConsoleVariable("), .. cachedArgument, .. Lex(")")];
                }
                else
                {
                    context.Bindings.Remove(cachedName);
                }

                return;
            }

            int equals = Array.FindIndex(statement, t => t.Kind == ShaderSyntaxKind.EqualsToken);
            int end = statement.Length > 0 && statement[^1].Kind == ShaderSyntaxKind.SemicolonToken ? statement.Length - 1 : statement.Length;

            // ローカル変数: const bool bInline = DispatchType == E::Inline; と、その後の代入: Mode = E::Punctual;
            // ポインタと参照の宣言 (static IConsoleVariable* CVar = …;) も宣言である。読まないと、前のブロックで宣言した同じ名前
            // (static const auto CVar = …、別のコンソール変数) の値を使い、GlobalBeginCompileShader のマクロを別の変数の値で決めていた。
            bool declares = equals >= 2 && statement[equals - 1].Kind == ShaderSyntaxKind.IdentifierToken
                            && (statement[equals - 2].Kind == ShaderSyntaxKind.IdentifierToken
                                || (equals >= 3
                                    && statement[equals - 2].Kind is ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.AmpersandToken
                                    && statement[equals - 3].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.GreaterThanToken))
                            && !statement[..equals].Any(t => t.Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken);
            bool assigns = equals == 1 && statement[0].Kind == ShaderSyntaxKind.IdentifierToken && context.Bindings.ContainsKey(statement[0].Text);

            if (declares || assigns)
            {
                ShaderSyntaxToken[] initializer = ResolvePermutationGets(Substitute(statement[(equals + 1)..end], context.Bindings, 0), context);

                // 決まらない分岐の中で決めた値は、そのあとでは決まらない。
                // 前の決まらない分岐が戻った (return) だけなら、ここに届いた道では代入しているので、値を使う。
                if (certain || context.UndecidedBranches == 0)
                {
                    context.Bindings[statement[equals - 1].Text] = initializer;
                }
                else
                {
                    context.Bindings.Remove(statement[equals - 1].Text);
                }
            }
        }

        /// <summary><c>FShaderPlatformCachedIniValue&lt;T&gt; Name(TEXT("r.X"))</c> の宣言を読む。</summary>
        /// <param name="statement">文。</param>
        /// <returns>変数の名前と、コンソール変数の名前の引数 (<c>TEXT("r.X")</c>)。宣言でなければ <see langword="null"/>。</returns>
        private static (string Name, ShaderSyntaxToken[] Argument)? ReadCachedIniValue(ShaderSyntaxToken[] statement)
        {
            int type = Array.FindIndex(statement, t => t.Text == "FShaderPlatformCachedIniValue");

            if (type < 0)
            {
                return null;
            }

            int close = Array.FindIndex(statement, type, t => t.Kind == ShaderSyntaxKind.GreaterThanToken);

            if (close < 0
                || close + 2 >= statement.Length
                || statement[close + 1].Kind != ShaderSyntaxKind.IdentifierToken
                || statement[close + 2].Kind != ShaderSyntaxKind.OpenParenToken)
            {
                return null;
            }

            int argumentEnd = SkipParens(statement, close + 2);
            return argumentEnd - 1 > close + 3
                ? (statement[close + 1].Text, statement[(close + 3)..(argumentEnd - 1)])
                : null;
        }

        /// <summary>ほかの <c>ModifyCompilationEnvironment</c> の呼び出しを追う。</summary>
        private void Call(ShaderSyntaxToken[] statement, int at, List<ShaderSyntaxToken[]> arguments, Context context, bool certain)
        {
            if (ResolveCall(_functions, statement, at, arguments, context) is not { } found)
            {
                return;
            }

            Execute(found.Function, found.Class, found.Bindings, context.Environment, certain, context.Depth + 1, context.Vector, found.VectorNames);
        }

        /// <summary>呼び出しの相手を探し、引数を結び付ける。</summary>
        /// <remarks>
        /// 基底クラスの組を渡した仮引数も現在の組を参照する。次元をクラス名で解決するため、基底クラスのフィールドも同じ組から取得できる。
        /// </remarks>
        private (ModifyFunction Function, ClassDeclaration Class, Dictionary<string, ShaderSyntaxToken[]> Bindings, List<string> VectorNames)? ResolveCall(
            ConcurrentDictionary<string, ConcurrentBag<ModifyFunction>> functions,
            ShaderSyntaxToken[] statement,
            int at,
            List<ShaderSyntaxToken[]> arguments,
            Context context)
        {
            (ModifyFunction Function, ClassDeclaration Class)? target;
            int count = arguments.Count == 1 && arguments[0].Length == 0 ? 0 : arguments.Count;

            if (at >= 2 && statement[at - 1].Kind == ShaderSyntaxKind.ColonColonToken)
            {
                string qualifier = statement[at - 2].Text;

                target = qualifier == "Super"
                    ? context.Owner.Bases.Select(b => FindFunction(functions, b, context.Owner.File, count, null, context.Depth + 1)).FirstOrDefault(f => f is not null)
                    : FindFunction(functions, qualifier, context.Owner.File, count, context.Function, context.Depth + 1);
            }
            else if (at >= 1 && statement[at - 1].Kind is ShaderSyntaxKind.DotToken)
            {
                return null;
            }
            else
            {
                target = FindFunction(functions, context.Owner.Name, context.Owner.File, count, context.Function, context.Depth + 1);
            }

            if (target is not { } found)
            {
                return null;
            }

            Dictionary<string, ShaderSyntaxToken[]> bindings = new(StringComparer.Ordinal);
            List<string> vectorNames = [];

            for (int k = 0; k < count && k < found.Function.Parameters.Length; k++)
            {
                if (IsPermutationVector(arguments[k], context))
                {
                    vectorNames.Add(found.Function.Parameters[k]);
                    continue;
                }

                bindings[found.Function.Parameters[k]] = ResolvePermutationGets(Substitute(arguments[k], context.Bindings, 0), context);
            }

            return (found.Function, found.Class, bindings, vectorNames);
        }

        /// <summary>値の組の型の名前 (<c>FPermutationDomain</c>) かを判定する。</summary>
        private static bool IsPermutationDomain(string name) => name.EndsWith("PermutationDomain", StringComparison.Ordinal);

        /// <summary>式が、今の値の組か、その中の基底クラスの組 (<c>PermutationVector.Get&lt;FBase::FPermutationDomain&gt;()</c>) かを判定する。</summary>
        private static bool IsPermutationVector(ShaderSyntaxToken[] tokens, Context context)
            => context.Vector is not null
               && tokens.Length > 0
               && tokens[0].Kind == ShaderSyntaxKind.IdentifierToken
               && context.VectorNames.Contains(tokens[0].Text)
               && (tokens.Length == 1
                   || (TryReadGetChain(tokens, 0, out int end, out string? dimension) && end == tokens.Length && IsPermutationDomain(dimension)));

        /// <summary>
        /// 式の中で呼ぶ関数を評価する。<c>ShouldCompilePermutation</c> と <c>RemapPermutation</c> は実行し、
        /// シェーダープラットフォームを問う関数は、解析するプラットフォーム (PC の SM6) として答える。
        /// </summary>
        /// <param name="tokens">式のトークン。</param>
        /// <param name="at">呼ぶ関数の名前の位置。</param>
        /// <param name="arguments">引数。</param>
        /// <param name="context">実行の文脈。</param>
        /// <returns>値。評価しない関数なら <see langword="null"/>。</returns>
        private Value? EvaluateCall(ShaderSyntaxToken[] tokens, int at, List<ShaderSyntaxToken[]> arguments, Context context)
        {
            string name = tokens[at].Text;

            // Direct3D と Vulkan のどちらかを問う関数。
            if (name is "IsD3DPlatform" or "IsVulkanPlatform")
            {
                return Value.FromBool((name == "IsVulkanPlatform") == (ShaderPlatform == UnrealShaderLanguageVersions.VulkanShaderPlatform));
            }

            if (PlatformFunctions.TryGetValue(name, out bool answer))
            {
                return Value.FromBool(answer);
            }

            // 描画の方式 (FSceneInterface::GetShadingPath(GetMaxSupportedFeatureLevel(Platform)))。PC の SM6 は遅延シェーディングである。
            // GlobalBeginCompileShader は、これで SHADING_PATH_DEFERRED を定義する。
            // 解析するプラットフォームの最大の機能レベルは SM6 である。列挙を読めていれば数で返す (SM5 以上かを比べる)。
            if (name == "GetMaxSupportedFeatureLevel")
            {
                return enumMembers.TryGetValue("ERHIFeatureLevel::SM6", out int? sm6) && sm6 is { } level
                    ? new Value(ValueKind.Number, level, null)
                    : Value.Unknown;
            }

            // FDataDrivenShaderPlatformInfo::IsValid(Platform)。解析するプラットフォームの設定は読んでいる (DataDrivenPlatformInfo.ini)。
            if (name == "IsValid" && at >= 2 && tokens[at - 1].Kind == ShaderSyntaxKind.ColonColonToken && tokens[at - 2].Text == "FDataDrivenShaderPlatformInfo")
            {
                return Value.FromBool(true);
            }

            // エンジンの C++ に enum EShadingPath があれば、比べる相手 (EShadingPath::Deferred) は数になるので、数で返す。
            if (name == "GetShadingPath")
            {
                return enumMembers.TryGetValue("EShadingPath::Deferred", out int? deferred) && deferred is { } number
                    ? new Value(ValueKind.Number, number, null)
                    : new Value(ValueKind.Symbol, 0, "EShadingPath::Deferred");
            }

            // IConsoleManager::Get()。続く FindConsoleVariable(…) の相手になる。
            if (name == "Get" && at >= 2 && tokens[at - 1].Kind == ShaderSyntaxKind.ColonColonToken && tokens[at - 2].Text == "IConsoleManager")
            {
                return new Value(ValueKind.Symbol, 0, "IConsoleManager");
            }

            // GetTargetPlatformManager()。続く FindTargetPlatformWithSupport(…) の相手になる。
            if (name is "GetTargetPlatformManager" or "GetTargetPlatformManagerRef")
            {
                return new Value(ValueKind.Symbol, 0, "ITargetPlatformManager");
            }

            // FColorSpace::GetWorking()。続く IsSRGB() の相手になる。
            if (name == "GetWorking" && at >= 2 && tokens[at - 1].Kind == ShaderSyntaxKind.ColonColonToken && tokens[at - 2].Text == "FColorSpace")
            {
                return new Value(ValueKind.Symbol, 0, WorkingColorSpaceSymbol);
            }

            // プラットフォームごとの設定の表 (GDBufferPlatformMask) を返す関数。エンジンは表の値を、ターゲットプラットフォームに問い合わせて決める。
            if (TargetPlatformFunctions.TryGetValue(name, out string? platformMethod)
                && EvaluateTargetPlatform(platformMethod, context) is { } platformAnswer)
            {
                return platformAnswer;
            }

            // 読み取り専用のコンソール変数の値を保持するクラス。
            if (at >= 2 && tokens[at - 1].Kind == ShaderSyntaxKind.ColonColonToken && tokens[at - 2].Text == "FReadOnlyCVARCache"
                && ReadOnlyConsoleVariables.TryGetValue(name, out string? readOnly))
            {
                return ConsoleValue(readOnly);
            }

            if (at >= 2 && tokens[at - 1].Kind == ShaderSyntaxKind.ColonColonToken && tokens[at - 2].Text == "FMath"
                && EvaluateMath(name, [.. arguments.Select(a => Evaluate(a, context, context.Depth + 1))]) is { } math)
            {
                return math;
            }

            // FName(TEXT("FLocalVertexFactory")) は名前の文字列、FindVertexFactoryType(…) はその頂点ファクトリにする。
            if (name is "FName" or "FindVertexFactoryType" && arguments.Count >= 1
                && Evaluate(arguments[0], context, context.Depth + 1) is { Kind: ValueKind.String, Text: { } text })
            {
                return name == "FName" ? new Value(ValueKind.String, 0, text) : new Value(ValueKind.Symbol, 0, VertexFactoryPrefix + text);
            }

            if (at >= 2
                && tokens[at - 1].Kind == ShaderSyntaxKind.ColonColonToken
                && tokens[at - 2].Text == "FDataDrivenShaderPlatformInfo"
                && PlatformSetting(name) is { } setting)
            {
                return setting;
            }

            // RHISupportsRenderTargetWriteMask(Platform) など。式を評価する (中で FDataDrivenShaderPlatformInfo の設定を引く)。
            if (arguments.Count == 1
                && platformHelpers.TryGetValue(name, out string? helper) && helper is not null
                && context.Depth < MaxCallDepth)
            {
                return Evaluate(Lex(helper), context with { Depth = context.Depth + 1 }, context.Depth + 1);
            }

            // Substrate::IsSubstrateEnabled() など、コンソール変数を返すだけの関数。
            if (arguments is [[]] or []
                && ConsoleHelpers.TryGetValue(name, out string? consoleHelper) && consoleHelper is not null
                && context.Depth < MaxCallDepth)
            {
                return Evaluate(Lex(consoleHelper), context with { Depth = context.Depth + 1 }, context.Depth + 1);
            }

            // ほかの bool を返す関数 (IsSupported(Parameters.Platform) など)。同じクラス、修飾に書いた名前、クラスの外の順に探して実行する。
            if (context.Depth < MaxCallDepth
                && name is not ("ShouldCompilePermutation" or "RemapPermutation" or "ModifyCompilationEnvironment")
                && FindBoolFunction(tokens, at, name, arguments, context) is { } boolFunction)
            {
                int count = arguments is [[]] ? 0 : arguments.Count;
                Dictionary<string, ShaderSyntaxToken[]> bindings = new(StringComparer.Ordinal);

                for (int k = 0; k < count && k < boolFunction.Parameters.Length; k++)
                {
                    bindings[boolFunction.Parameters[k]] = ResolvePermutationGets(Substitute(arguments[k], context.Bindings, 0), context);
                }

                ClassDeclaration functionOwner = new(boolFunction.Owner, boolFunction.File, []);
                Context called = Execute(boolFunction, functionOwner, bindings, new Environment(), certain: true, context.Depth + 1, context.Vector);
                return called.State.Result ?? Value.Unknown;
            }

            // 16 ビットの型は、PC の Direct3D 12 では実行時に決まり、Vulkan では使用できない (DataDrivenPlatformInfo の bSupportsRealTypes)。
            if (name is "Supports16BitVALU" or "GetSupportsRealTypes"
                && enumMembers.TryGetValue(ShaderPlatform == UnrealShaderLanguageVersions.VulkanShaderPlatform ? "ERHIFeatureSupport::Unsupported" : "ERHIFeatureSupport::RuntimeDependent", out int? dependent) && dependent is { } support)
            {
                return new Value(ValueKind.Number, support, null);
            }

            if (name == "ShouldCompilePermutation" && context.Vector is not null)
            {
                if (ResolveCall(_shouldCompile, tokens, at, arguments, context) is not { } found)
                {
                    return null;
                }

                Context called = Execute(found.Function, found.Class, found.Bindings, new Environment(), certain: true, context.Depth + 1, context.Vector, found.VectorNames);
                return called.State.Result ?? Value.Unknown;
            }

            if (name == "RemapPermutation" && context.Vector is { } vector && arguments.Count == 1)
            {
                if (ResolveCall(_remap, tokens, at, arguments, context) is not { } found)
                {
                    return null;
                }

                // 書き換えた組を返す。引数の組 (今の組) は書き換えない。
                Dictionary<string, long> copy = new(vector, StringComparer.Ordinal);
                Context called = Execute(found.Function, found.Class, [], new Environment(), certain: true, context.Depth + 1, copy, found.Function.Parameters);
                return called.State.VectorUnknown ? Value.Unknown : VectorValue(copy);
            }

            return null;
        }

        /// <summary>シェーダープラットフォームを問う関数と、解析するプラットフォーム (PC の SM6) での答え。</summary>
        private static readonly Dictionary<string, bool> PlatformFunctions = new(StringComparer.Ordinal)
        {
            ["IsMobilePlatform"] = false,
            ["IsPCPlatform"] = true,
            ["IsMetalPlatform"] = false,
            ["IsMetalMobilePlatform"] = false,
            ["IsMetalMobileSM5Platform"] = false,
            ["IsMetalSM5Platform"] = false,
            ["IsMetalSM6Platform"] = false,
            ["IsVulkanMobilePlatform"] = false,
            ["IsOpenGLPlatform"] = false,
            ["IsAndroidPlatform"] = false,
            ["IsConsolePlatform"] = false,
            ["IsSimulatedPlatform"] = false,
            ["IsMobileDeferredShadingEnabled"] = false,
            ["IsFeatureLevelSupported"] = true,
            ["DoesPlatformSupportVirtualShadowMaps"] = true,
            ["DoesPlatformSupportNanite"] = true,
            ["DoesPlatformSupportLumenGI"] = true,

            // GPU Scene は SM5 以上の PC で使用する (RenderUtils.cpp)。LocalVertexFactory.cpp などが VF_SUPPORTS_PRIMITIVE_SCENE_DATA を決める。
            ["UseGPUScene"] = true,
        };

        /// <summary>設定の表を返す関数の名前から、表の値を決めるターゲットプラットフォームの関数 (RenderUtils.cpp の <c>RenderUtilsInit</c>)。</summary>
        private static readonly Dictionary<string, string> TargetPlatformFunctions = new(StringComparer.Ordinal)
        {
            ["IsForwardShadingEnabled"] = "UsesForwardShading",
            ["IsUsingDBuffers"] = "UsesDBuffer",
            ["IsUsingSelectiveBasePassOutputs"] = "UsesSelectiveBasePassOutputs",
            ["VelocityEncodeDepth"] = "VelocityEncodeDepth",
        };

        /// <summary><c>FReadOnlyCVARCache</c> の関数の名前から、値を返すコンソール変数 (ReadOnlyCVARCache.cpp の <c>Initialize</c>)。</summary>
        private static readonly Dictionary<string, string> ReadOnlyConsoleVariables = new(StringComparer.Ordinal)
        {
            ["AllowStaticLighting"] = "r.AllowStaticLighting",
        };

        /// <summary>ターゲットプラットフォームの関数を、エンジンの基底のクラスの定義で評価する。</summary>
        /// <param name="method">関数の名前 (<c>UsesDBuffer</c>)。</param>
        /// <param name="context">実行の文脈。</param>
        /// <returns>値。定義が存在しない場合は <see langword="null"/>。</returns>
        private Value? EvaluateTargetPlatform(string method, Context context)
        {
            // UE 5.4 までは、設定も FTargetPlatformBase が返す。
            foreach (string owner in new[] { "FTargetPlatformSettingsBase", "FTargetPlatformBase" })
            {
                if (context.Depth < MaxCallDepth
                    && _boolFunctions.TryGetValue(owner + "::" + method, out ConcurrentBag<ModifyFunction>? found)
                    && found.Where(f => f.Parameters.Length == 0).OrderBy(f => f.File, StringComparer.Ordinal).FirstOrDefault() is { } function)
                {
                    Context called = Execute(function, new ClassDeclaration(owner, function.File, []), [], new Environment(), certain: true, context.Depth + 1, vector: null);
                    return called.State.Result ?? Value.Unknown;
                }
            }

            return null;
        }

        /// <summary><c>FMath</c> の整数の関数を評価する。</summary>
        /// <param name="name">関数の名前。</param>
        /// <param name="arguments">引数の値。</param>
        /// <returns>値。評価しない関数か、引数の値が決まらない場合は <see langword="null"/>。</returns>
        private static Value? EvaluateMath(string name, Value[] arguments)
        {
            if (arguments.Any(a => a.Kind != ValueKind.Number))
            {
                return null;
            }

            long[] numbers = [.. arguments.Select(a => a.Number)];

            return (name, numbers) switch
            {
                ("Min", [long a, long b]) => new Value(ValueKind.Number, Math.Min(a, b), null),
                ("Max", [long a, long b]) => new Value(ValueKind.Number, Math.Max(a, b), null),
                ("Square", [long a]) when Math.Abs(a) <= int.MaxValue => new Value(ValueKind.Number, a * a, null),
                ("DivideAndRoundUp", [long a, long b]) when a >= 0 && b > 0 => new Value(ValueKind.Number, (a + b - 1) / b, null),
                ("FloorLog2", [long a]) when a > 0 => new Value(ValueKind.Number, BitOperations.Log2((ulong)a), null),
                ("CeilLogTwo", [long a]) when a > 0 => new Value(ValueKind.Number, a == 1 ? 0 : BitOperations.Log2((ulong)a - 1) + 1, null),
                _ => null,
            };
        }

        /// <summary>
        /// <c>FDataDrivenShaderPlatformInfo</c> の問い合わせ (<c>GetSupportsPrimitiveShaders</c>) に、プラットフォームの設定で答える。
        /// </summary>
        /// <param name="name">関数の名前。</param>
        /// <returns>値。設定が無いか、読めない値なら <see langword="null"/>。</returns>
        /// <remarks>
        /// <c>GetX</c> は設定の <c>bX</c> か <c>X</c> を返す。<c>true</c> / <c>false</c>、整数、
        /// <c>ERHIFeatureSupport</c> のメンバー (<c>RuntimeDependent</c>) を読む。
        /// 節に無い真偽の設定は、エンジンの既定値 (<c>SetDefaultValues</c>) とする。ほとんどは <c>false</c> である。
        /// </remarks>
        private Value? PlatformSetting(string name)
        {
            if (platformSettings is null || !name.StartsWith("Get", StringComparison.Ordinal) || name.Length <= 3)
            {
                return null;
            }

            string key = name[3..];

            // GetIsLanguageD3D() は、設定の Language=D3D と比較する。
            if (key.StartsWith("IsLanguage", StringComparison.Ordinal))
            {
                return platformSettings.TryGetValue("Language", out string? language)
                    ? Value.FromBool(string.Equals(language, key["IsLanguage".Length..], StringComparison.OrdinalIgnoreCase))
                    : null;
            }

            // レイトレーシングの個別の機能は、bSupportsRayTracing も真の場合だけ有効になる。
            if (key != "SupportsRayTracing" && (key.Contains("RayTracing", StringComparison.Ordinal) || key == "SupportsPathTracing")
                && PlatformSetting("GetSupportsRayTracing") is { AsBool: false } disabled)
            {
                return disabled;
            }

            // 設定のキーと違う名前の関数。
            key = key switch
            {
                "SupportSceneDataCompressedTransforms" => "SupportsSceneDataCompressedTransforms",
                "SupportsPipelineShaders" => "SupportsShaderPipelines",
                _ => key,
            };

            if (platformSettings.TryGetValue("b" + key, out string? text) || platformSettings.TryGetValue(key, out text))
            {
                if (bool.TryParse(text, out bool flag))
                {
                    return Value.FromBool(flag);
                }

                if (TryParseInteger(text, out long number))
                {
                    return new Value(ValueKind.Number, number, null);
                }

                return enumMembers.TryGetValue("ERHIFeatureSupport::" + text, out int? support) && support is { } value
                    ? new Value(ValueKind.Number, value, null)
                    : null;
            }

            if (key.StartsWith("Supports", StringComparison.Ordinal) || key.StartsWith("Is", StringComparison.Ordinal)
                || key.StartsWith("Requires", StringComparison.Ordinal))
            {
                return Value.FromBool(UnrealShaderLanguageVersions.DefaultTrueSettings.Contains("b" + key));
            }

            return null;
        }

        /// <summary>実引数が名前 1 つで、その位置の仮引数と同じ名前であるものの数。</summary>
        private static int MatchingParameterNames(ModifyFunction function, List<ShaderSyntaxToken[]> arguments)
        {
            int matching = 0;

            for (int k = 0; k < arguments.Count && k < function.Parameters.Length; k++)
            {
                if (arguments[k] is [{ Kind: ShaderSyntaxKind.IdentifierToken } name] && name.Text == function.Parameters[k])
                {
                    matching++;
                }
            }

            return matching;
        }

        /// <summary>エンジンの命名規則 (<c>FName</c>・<c>TName</c>) に従う、クラスの名前かを判定する。</summary>
        private static bool IsClassName(string name) => name.Length > 2 && name[0] is ('F' or 'T') && char.IsUpper(name[1]);

        /// <summary>クラスと、その基底のクラスの名前。</summary>
        private List<string> WithBases(string name, string file)
        {
            List<string> names = [name];

            for (int k = 0; k < names.Count && k < MaxCallDepth; k++)
            {
                names.AddRange((FindClass(names[k], file)?.Bases ?? []).Where(b => !names.Contains(b)));
            }

            return names;
        }

        /// <summary>値を返す関数を、呼び出しから探す。</summary>
        /// <returns>見つかった関数。見つからないか、引数の数の合う定義が 1 つに決まらなければ <see langword="null"/>。</returns>
        private ModifyFunction? FindBoolFunction(ShaderSyntaxToken[] tokens, int at, string name, List<ShaderSyntaxToken[]> arguments, Context context)
        {
            int count = arguments is [[]] ? 0 : arguments.Count;
            string? qualifier = at >= 2 && tokens[at - 1].Kind == ShaderSyntaxKind.ColonColonToken ? tokens[at - 2].Text : null;

            // クラスで修飾した呼び出し (FBuffer::GetStride()) は、名前が同じでも、クラスの外やほかのクラスの関数ではない。
            // 修飾が名前空間の場合は、クラスの外の関数として登録されている。
            IEnumerable<string> owners = qualifier is not null && (IsClassName(qualifier) || FindClass(qualifier, context.Function.File) is not null)
                ? WithBases(qualifier, context.Function.File)
                : [.. qualifier is null ? [] : new[] { qualifier }, .. WithBases(context.Owner.Name, context.Owner.File), FreeOwner];

            foreach (string owner in owners)
            {
                if (!_boolFunctions.TryGetValue(owner + "::" + name, out ConcurrentBag<ModifyFunction>? found))
                {
                    continue;
                }

                // 既定値のある引数は省略されることがあるので、引数の数以上の仮引数を持つものを選ぶ。同じファイルの定義を先にする。
                // ほかのファイルの static の関数は呼べない。RayTracingMaterialHitShaders.cpp の static な IsSupportedVertexFactoryType と、
                // GPULightmass の IsSupportedVertexFactoryType の両方があり、以前はどちらを選ぶかが実行ごとに変わり、
                // FVLMVoxelization* の頂点ファクトリが生成のたびに違った。
                // 同じ数の仮引数の多重定義 (PathTracing.cpp の ShouldCompileGPULightmassShadersForProject(Platform) と (Parameters)) は、
                // 実引数の名前と同じ名前の仮引数が多いものを先にする。残りの並びは、ファイルの名前と書いた位置で決める。
                ModifyFunction[] candidates =
                [
                    .. found.Where(f => f.Parameters.Length >= count && (!f.IsFileLocal || f.File == context.Function.File || f.File == context.Owner.File))
                        .OrderBy(f => f.File == context.Function.File || f.File == context.Owner.File ? 0 : 1)
                        .ThenBy(f => f.Parameters.Length)
                        .ThenByDescending(f => MatchingParameterNames(f, arguments))
                        .ThenBy(f => f.File, StringComparer.Ordinal)
                        .ThenBy(f => f.Body.Length > 0 ? f.Body[0].Span.Start : 0),
                ];

                if (candidates.Length > 0)
                {
                    return candidates[0];
                }
            }

            return null;
        }

        /// <summary>
        /// メンバーの呼び出しを評価する。コンソール変数を探す呼び出し (<c>FindTConsoleVariableDataInt(TEXT("r.X"))</c>) と、
        /// その値を読む呼び出し (<c>GetValueOnAnyThread()</c> など) だけに答える。
        /// </summary>
        /// <param name="receiver">呼ぶ相手の値。</param>
        /// <param name="method">関数の名前。</param>
        /// <param name="arguments">引数。</param>
        /// <param name="context">実行の文脈。</param>
        /// <returns>値。評価しない呼び出しなら <see langword="null"/>。</returns>
        private Value? EvaluateMemberCall(Value receiver, string method, List<ShaderSyntaxToken[]> arguments, Context context)
        {
            if (receiver is { Kind: ValueKind.Symbol, Text: "IConsoleManager" }
                && (method.StartsWith("FindTConsoleVariableData", StringComparison.Ordinal) || method == "FindConsoleVariable")
                && arguments.Count >= 1
                && Evaluate(arguments[0], context, context.Depth + 1) is { Kind: ValueKind.String, Text: { } name })
            {
                return ConsoleValues.ContainsKey(name) ? new Value(ValueKind.ConsoleVariable, 0, name) : Value.Unknown;
            }

            // 作業用の色空間は、プロジェクトの設定に存在しない場合は sRGB である。
            if (receiver is { Kind: ValueKind.Symbol, Text: WorkingColorSpaceSymbol })
            {
                return method == "IsSRGB"
                    ? Value.FromBool(!ConsoleValues.TryGetValue(UnrealConsoleVariables.WorkingColorSpaceKey, out string? space) || space.Equals("sRGB", StringComparison.OrdinalIgnoreCase))
                    : Value.Unknown;
            }

            if (receiver is { Kind: ValueKind.Symbol, Text: "ITargetPlatformManager" } && method.StartsWith("FindTargetPlatform", StringComparison.Ordinal))
            {
                return new Value(ValueKind.Symbol, 0, TargetPlatformSymbol);
            }

            if (receiver is { Kind: ValueKind.Symbol, Text: TargetPlatformSymbol })
            {
                return (arguments is [[]] or [] ? EvaluateTargetPlatform(method, context) : null) ?? Value.Unknown;
            }

            // シェーダーの型のステージ (Parameters.ShaderType->GetFrequency())。SF_Compute などと比べる。
            if (receiver is { Kind: ValueKind.Symbol, Text: { } shaderType } && shaderType.StartsWith(ShaderTypePrefix, StringComparison.Ordinal))
            {
                if (method != "GetFrequency")
                {
                    return Value.Unknown;
                }

                // 列挙 (EShaderFrequency) を読めていれば、SF_Compute は数になる。比べられるよう、同じく数で返す。
                string frequency = "SF_" + shaderType[ShaderTypePrefix.Length..];
                return enumMembers.TryGetValue(frequency, out int? number) && number is { } value
                    ? new Value(ValueKind.Number, value, null)
                    : new Value(ValueKind.Symbol, 0, frequency);
            }

            // 頂点ファクトリの型のメソッド (Parameters.VertexFactoryType->GetFName()、->SupportsLumenMeshCards())。
            if (receiver is { Kind: ValueKind.Symbol, Text: { } symbol } && symbol.StartsWith(VertexFactoryPrefix, StringComparison.Ordinal))
            {
                string factoryName = symbol[VertexFactoryPrefix.Length..];

                if (method is "GetFName" or "GetName")
                {
                    return new Value(ValueKind.String, 0, factoryName);
                }

                return _vertexFactoryFlags.Contains(method == "IsUsedWithMaterials" ? "UsedWithMaterials" : method)
                       && _vertexFactories.FirstOrDefault(f => f.Name == factoryName)?.Answer(method) is { } answered
                    ? Value.FromBool(answered)
                    : Value.Unknown;
            }

            if (receiver is { Kind: ValueKind.ConsoleVariable, Text: { } variable }
                && method is "GetValueOnAnyThread" or "GetValueOnGameThread" or "GetValueOnRenderThread" or "GetInt" or "GetBool" or "GetFloat" or "Get")
            {
                return ConsoleValue(variable);
            }

            return null;
        }

        /// <summary>コンソール変数の値。</summary>
        /// <param name="name">コンソール変数の名前。</param>
        /// <returns>整数と真偽は数、小数は文字列 (エンジンの %f の形)。読めなければ決まらないもの。</returns>
        private Value ConsoleValue(string name)
        {
            if (!ConsoleValues.TryGetValue(name, out string? text))
            {
                return Value.Unknown;
            }

            string trimmed = text.Trim().Trim('"');

            if (bool.TryParse(trimmed, out bool flag))
            {
                return Value.FromBool(flag);
            }

            if (TryParseInteger(trimmed, out long number))
            {
                return new Value(ValueKind.Number, number, null);
            }

            if (double.TryParse(trimmed.TrimEnd('f', 'F'), NumberStyles.Float, CultureInfo.InvariantCulture, out double real))
            {
                return real == Math.Floor(real) && Math.Abs(real) < int.MaxValue
                    ? new Value(ValueKind.Number, (long)real, null)
                    : new Value(ValueKind.String, 0, real.ToString("F6", CultureInfo.InvariantCulture));
            }

            return Value.Unknown;
        }

        /// <summary>エンジンがどのシェーダーにも定義するマクロを求める。<c>GlobalBeginCompileShader</c> を実行し、値が決まったものだけを返す。</summary>
        /// <returns>マクロの名前から値。</returns>
        /// <remarks>
        /// プロジェクトとプラットフォームの設定から <c>GlobalBeginCompileShader</c> を評価する。
        /// ステージやシェーダーの種類に依存して値が決まらない定義と、マクロとして展開できない <c>#</c> 始まりの値は除外する。
        /// </remarks>
        public ImmutableSortedDictionary<string, string> EvaluateGlobalDefines()
        {
            ImmutableSortedDictionary<string, string>.Builder defines = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);

            if (!_global.TryGetValue(GlobalOwner, out ConcurrentBag<ModifyFunction>? functions)
                || functions.OrderByDescending(f => f.Body.Length).FirstOrDefault() is not { } function)
            {
                return defines.ToImmutable();
            }

            ClassDeclaration owner = new(GlobalOwner, function.File, []);
            Environment environment = new();


            // PC では、開発用のシェーダーのコンパイルを許可する (ITargetPlatform::AllowsDevelopmentShaderCompilation)。
            Dictionary<string, ShaderSyntaxToken[]> bindings = new(StringComparer.Ordinal) { ["bAllowDevelopmentShaderCompile"] = Lex("true") };
            Execute(function, owner, bindings, environment, certain: true, depth: 0, vector: null);

            foreach ((string name, string? value) in environment.Defines)
            {
                if (value is not null && !value.StartsWith('#'))
                {
                    defines[name] = value;
                }
            }

            return defines.ToImmutable();
        }

        /// <summary>値の組を、比べられる値にする。</summary>
        private static Value VectorValue(Dictionary<string, long> vector)
            => new(ValueKind.Vector, 0, string.Join(",", vector.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value.ToString(CultureInfo.InvariantCulture))));

        /// <summary>式の中の、値の分かっている名前を置き換える。</summary>
        private static ShaderSyntaxToken[] Substitute(ShaderSyntaxToken[] tokens, Dictionary<string, ShaderSyntaxToken[]> bindings, int depth)
        {
            if (bindings.Count == 0 || depth > MaxCallDepth)
            {
                return tokens;
            }

            List<ShaderSyntaxToken> result = new(tokens.Length);

            for (int i = 0; i < tokens.Length; i++)
            {
                bool qualified = (i > 0 && tokens[i - 1].Kind is ShaderSyntaxKind.ColonColonToken or ShaderSyntaxKind.DotToken)
                                 || (i + 1 < tokens.Length && tokens[i + 1].Kind == ShaderSyntaxKind.ColonColonToken);

                if (!qualified && tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && bindings.TryGetValue(tokens[i].Text, out ShaderSyntaxToken[]? bound))
                {
                    result.Add(Synthetic(ShaderSyntaxKind.OpenParenToken, "("));
                    result.AddRange(bound);
                    result.Add(Synthetic(ShaderSyntaxKind.CloseParenToken, ")"));
                }
                else
                {
                    result.Add(tokens[i]);
                }
            }

            return [.. result];
        }

        /// <summary>
        /// 値の組の次元を読む式 (<c>PermutationVector.Get&lt;FDim&gt;()</c>、入れ子の組の <c>.Get&lt;FBase&gt;().Get&lt;FDim&gt;()</c>) を、今の組の値に置き換える。
        /// </summary>
        private static ShaderSyntaxToken[] ResolvePermutationGets(ShaderSyntaxToken[] tokens, Context context)
        {
            if (context.Vector is not { } vector)
            {
                return tokens;
            }

            List<ShaderSyntaxToken> result = new(tokens.Length);

            for (int i = 0; i < tokens.Length; i++)
            {
                if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && TryReadGetChain(tokens, i, out int chainEnd, out string? dimension)
                    && vector.TryGetValue(dimension, out long value))
                {
                    result.Add(Synthetic(ShaderSyntaxKind.NumericLiteralToken, value.ToString(CultureInfo.InvariantCulture)));
                    i = chainEnd - 1;
                    continue;
                }

                result.Add(tokens[i]);
            }

            return [.. result];
        }

        /// <summary><c>X.Get&lt;A&gt;().Get&lt;B&gt;()</c> を読む。</summary>
        /// <param name="tokens">トークン。</param>
        /// <param name="start">先頭 (X) の位置。</param>
        /// <param name="end">読み終えた次の位置。</param>
        /// <param name="dimension">最後に読む次元のクラスの名前 (修飾を除く)。</param>
        /// <returns>この形なら <see langword="true"/>。</returns>
        private static bool TryReadGetChain(ShaderSyntaxToken[] tokens, int start, out int end, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? dimension)
        {
            end = start + 1;
            dimension = null;

            while (end + 2 < tokens.Length
                   && tokens[end].Kind == ShaderSyntaxKind.DotToken
                   && tokens[end + 1].Text == "Get"
                   && tokens[end + 2].Text == "<")
            {
                int angleEnd = SkipAngles(tokens, end + 2);

                if (angleEnd + 1 >= tokens.Length
                    || tokens[angleEnd].Kind != ShaderSyntaxKind.OpenParenToken
                    || tokens[angleEnd + 1].Kind != ShaderSyntaxKind.CloseParenToken)
                {
                    return false;
                }

                dimension = LastIdentifier(tokens, end + 3, angleEnd - 1);
                end = angleEnd + 2;
            }

            return dimension is not null;
        }

        /// <summary>範囲の中の最後の識別子 (修飾された名前の最後の部分)。</summary>
        private static string LastIdentifier(ShaderSyntaxToken[] tokens, int start, int end)
        {
            for (int i = Math.Min(end, tokens.Length) - 1; i >= start; i--)
            {
                if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    return tokens[i].Text;
                }
            }

            return string.Empty;
        }

        /// <summary>式を評価する。</summary>
        private Value Evaluate(ShaderSyntaxToken[] tokens, Context context, int depth)
        {
            if (depth > MaxCallDepth)
            {
                return Value.Unknown;
            }

            ShaderSyntaxToken[] substituted = ReplaceVertexFactoryType(ResolvePermutationGets(Substitute(tokens, context.Bindings, 0), context));

            // ローカル変数を式に置き換えると、代入が重なった式は入れ子になって膨らむ。大きすぎる式は読まない。
            if (substituted.Length > MaxExpressionTokens)
            {
                return Value.Unknown;
            }

            ExpressionReader reader = new(substituted, constants, enumMembers)
            {
                PreferredFile = context.Function.File,
                CallHook = (callTokens, at, arguments) => EvaluateCall(callTokens, at, arguments, context),
                IdentifierHook = name => name == VertexFactoryIdentifier ? VertexFactoryValue(context)
                    : name == ShaderTypeIdentifier ? ShaderTypeValue(context)

                    // シェーダーのステージ (EShaderFrequency の SF_Compute など) は、GetFrequency() の値と名前で比べる。
                    // 列挙を宣言したヘッダ (RHIDefinitions.h) は読まないので、値では比べられない。
                    : name.StartsWith("SF_", StringComparison.Ordinal) ? new Value(ValueKind.Symbol, 0, name)
                    : context.Vector is { } vector && context.VectorNames.Contains(name) ? VectorValue(vector)
                    : ConsoleVariableNames.TryGetValue(name, out string? console) && console is not null ? new Value(ValueKind.ConsoleVariable, 0, console)
                    : ConsoleReferences.TryGetValue(name, out string? referring) && referring is not null ? ConsoleValue(referring)
                    : null,
                ConstantHook = name => ScopedConstantValue(name, context),
                MemberCallHook = (receiver, method, arguments) => EvaluateMemberCall(receiver, method, arguments, context),
            };

            Value value = reader.ReadConditional();
            return reader.AtEnd ? value : Value.Unknown;
        }

        /// <summary>今のシェーダーの型 (<c>Parameters.ShaderType</c>)。ステージを決めて実行しているときだけ決まる。</summary>
        private static Value ShaderTypeValue(Context context)
            => context.Vector is { } vector
               && vector.TryGetValue(FrequencyDimension, out long index)
               && index >= 0 && index < Frequencies.Length
                ? new Value(ValueKind.Symbol, 0, ShaderTypePrefix + Frequencies[(int)index])
                : Value.Unknown;

        /// <summary>シェーダーの型を表す値の印 (<see cref="Value.Text"/> の頭)。</summary>
        private const string ShaderTypePrefix = "ShaderType:";

        /// <summary>今の組の頂点ファクトリ。頂点ファクトリを、構成を切り替えるシンボルにしていなければ決まらない。</summary>
        private Value VertexFactoryValue(Context context)
            => context.Vector is { } vector
               && vector.TryGetValue(VertexFactoryDimension, out long index)
               && index >= 0 && index < _vertexFactories.Length
                ? new Value(ValueKind.Symbol, 0, VertexFactoryPrefix + _vertexFactories[(int)index].Name)
                : Value.Unknown;

        /// <summary><c>Parameters.VertexFactoryType</c> (<c>.</c> でも <c>-&gt;</c> でも) を、1 つの名前に置き換える (<see cref="VertexFactoryIdentifier"/>)。</summary>
        /// <remarks>
        /// 仮引数を実引数で置き換えると <c>(Parameters).VertexFactoryType</c> になる (<see cref="Substitute"/>)。
        /// 括弧付きも認識し、呼び出し先の C++ で設定される頂点ファクトリ別のマクロを取得できるようにする。
        /// </remarks>
        private static ShaderSyntaxToken[] ReplaceVertexFactoryType(ShaderSyntaxToken[] tokens)
        {
            if (!tokens.Any(t => t.Text is "VertexFactoryType" or "ShaderType"))
            {
                return tokens;
            }

            List<ShaderSyntaxToken> result = new(tokens.Length);

            for (int i = 0; i < tokens.Length; i++)
            {
                if (tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && i + 2 < tokens.Length)
                {
                    int name = tokens[i + 1].Kind == ShaderSyntaxKind.DotToken ? i + 2
                        : tokens[i + 1].Kind == ShaderSyntaxKind.MinusToken && i + 3 < tokens.Length && tokens[i + 2].Kind == ShaderSyntaxKind.GreaterThanToken ? i + 3
                        : -1;

                    if (name > 0 && tokens[name].Text is "VertexFactoryType" or "ShaderType")
                    {
                        result.Add(Lex(tokens[name].Text == "ShaderType" ? ShaderTypeIdentifier : VertexFactoryIdentifier)[0]);
                        i = name;
                        continue;
                    }
                }

                // 括弧で囲んだ受け手: (Parameters).VertexFactoryType。括弧の中身 (名前 1 つ) ごと置き換える。
                if (tokens[i].Kind == ShaderSyntaxKind.CloseParenToken
                    && result.Count >= 2
                    && result[^1].Kind == ShaderSyntaxKind.IdentifierToken
                    && result[^2].Kind == ShaderSyntaxKind.OpenParenToken
                    && i + 2 < tokens.Length)
                {
                    int member = tokens[i + 1].Kind == ShaderSyntaxKind.DotToken ? i + 2
                        : tokens[i + 1].Kind == ShaderSyntaxKind.MinusToken && i + 3 < tokens.Length && tokens[i + 2].Kind == ShaderSyntaxKind.GreaterThanToken ? i + 3
                        : -1;

                    if (member > 0 && tokens[member].Text is "VertexFactoryType" or "ShaderType")
                    {
                        result.RemoveRange(result.Count - 2, 2);
                        result.Add(Lex(tokens[member].Text == "ShaderType" ? ShaderTypeIdentifier : VertexFactoryIdentifier)[0]);
                        i = member;
                        continue;
                    }
                }

                result.Add(tokens[i]);
            }

            return [.. result];
        }

        /// <summary>組の次元を集める。入れ子の組もたどる。</summary>
        /// <param name="domain">組。</param>
        /// <param name="axes">次元のクラスの名前と、マクロの名前と、とりうる値を足す先。同じマクロは 1 度だけ足す。</param>
        /// <param name="depth">入れ子の深さ。</param>
        private void CollectDimensions(DomainAlias domain, List<(string Dimension, string Macro, ImmutableArray<int>? Values)> axes, int depth)
        {
            if (depth > MaxCallDepth)
            {
                return;
            }

            foreach ((string? qualifier, string name) in domain.Members)
            {
                if (FindDimension(qualifier, name, domain) is { } dimension)
                {
                    (string macro, ImmutableArray<int>? values) = DimensionValues(dimension);

                    if (macro.Length > 0 && !axes.Exists(a => a.Macro == macro))
                    {
                        axes.Add((dimension.Name, macro, values));
                    }
                }
                else if (FindAliasByName(qualifier, name, domain) is { } nested)
                {
                    CollectDimensions(nested, axes, depth + 1);
                }
            }
        }

        private Dimension? FindDimension(string? qualifier, string name, DomainAlias domain)
        {
            if (!_dimensions.TryGetValue(name, out ConcurrentBag<Dimension>? found))
            {
                return null;
            }

            return found
                .OrderBy(d => qualifier is not null && d.Owner == qualifier ? 0 : 1)
                .ThenBy(d => d.Owner == domain.Owner ? 0 : 1)
                .ThenBy(d => d.File == domain.File ? 0 : 1)
                .ThenBy(d => d.File, StringComparer.Ordinal)
                .First();
        }

        private DomainAlias? FindAliasByName(string? qualifier, string name, DomainAlias from)
        {
            if (!_aliases.TryGetValue(name, out ConcurrentBag<DomainAlias>? found))
            {
                return null;
            }

            return found
                .Where(a => a != from)
                .OrderBy(a => qualifier is not null && a.Owner == qualifier ? 0 : 1)
                .ThenBy(a => a.File == from.File ? 0 : 1)
                .ThenBy(a => a.File, StringComparer.Ordinal)
                .FirstOrDefault();
        }

        /// <summary>クラスの組を探す。クラスに無ければ基底のクラスから探す。</summary>
        private DomainAlias? FindDomain(ClassDeclaration declaration, string name, int depth)
        {
            if (depth > MaxCallDepth)
            {
                return null;
            }

            if (_aliases.TryGetValue(name, out ConcurrentBag<DomainAlias>? found)
                && found.Where(a => a.Owner == declaration.Name).OrderBy(a => a.File == declaration.File ? 0 : 1).FirstOrDefault() is { } own)
            {
                return own;
            }

            foreach (string baseName in declaration.Bases)
            {
                if (FindClass(baseName, declaration.File) is { } baseClass && FindDomain(baseClass, name, depth + 1) is { } inherited)
                {
                    return inherited;
                }
            }

            return null;
        }

        /// <summary>次元のマクロの名前と、とりうる値。</summary>
        private (string Macro, ImmutableArray<int>? Values) DimensionValues(Dimension dimension)
        {
            ImmutableArray<string> arguments = dimension.Arguments;

            if (arguments.IsEmpty || DefineName(arguments[0]) is not { } macro)
            {
                return (string.Empty, null);
            }

            int? Integer(int index)
            {
                if (index >= arguments.Length)
                {
                    return null;
                }

                string text = arguments[index].Trim();

                // 整数の型へのキャスト ((int32)MegaLights::ETileType::SHADING_MAX) は除く。
                if (IntegerCast().Match(text) is { Success: true } cast)
                {
                    text = text[cast.Length..].Trim();
                }

                if (TryParseInteger(text, out long value))
                {
                    return (int)value;
                }

                // 修飾した名前 (LumenRadianceCache::MaxBatchSize) は、定数を名前だけで覚えているので最後の部分で引く。
                if (constants.TryGetValue(text, out int? constant) || constants.TryGetValue(LastSegment(text), out constant))
                {
                    return constant;
                }

                // 列挙のメンバー (E::Member。名前空間で修飾したものは最後の 2 つ)。MegaLights.cpp の SHADER_PERMUTATION_INT("TILE_TYPE", (int32)MegaLights::ETileType::SHADING_MAX)。
                int last = text.LastIndexOf("::", StringComparison.Ordinal);
                int previous = last > 0 ? text.LastIndexOf("::", last - 1, StringComparison.Ordinal) : -1;
                string member = previous < 0 ? text : text[(previous + 2)..];

                return last > 0
                       && (enumMembers.TryGetValue(InFile(dimension.File, member), out int? memberValue) || enumMembers.TryGetValue(member, out memberValue))
                    ? memberValue
                    : null;
            }

            ImmutableArray<int>? values = dimension.Macro switch
            {
                "SHADER_PERMUTATION_BOOL" => [0, 1],
                "SHADER_PERMUTATION_INT" when Integer(1) is { } count and > 0 and <= 256 => [.. Enumerable.Range(0, count)],
                "SHADER_PERMUTATION_RANGE_INT" when Integer(1) is { } first && Integer(2) is { } count and > 0 and <= 256 => [.. Enumerable.Range(first, count)],
                "SHADER_PERMUTATION_SPARSE_INT" when arguments.Length > 1 && Enumerable.Range(1, arguments.Length - 1).All(i => Integer(i) is not null)
                    => [.. Enumerable.Range(1, arguments.Length - 1).Select(i => Integer(i)!.Value)],
                "SHADER_PERMUTATION_ENUM_CLASS" when arguments.Length > 1
                                                    && (enums.TryGetValue(InFile(dimension.File, BareClassName(arguments[1])), out int? members)
                                                        || enums.TryGetValue(BareClassName(arguments[1]), out members))
                                                    && members is { } n and > 0
                    => [.. Enumerable.Range(0, n)],
                _ => null,
            };

            return (macro, values);
        }
    }

    /// <summary>定義と、フラグの集まり。</summary>
    private sealed class Environment
    {
        public SortedDictionary<string, string?> Defines { get; } = new(StringComparer.Ordinal);

        public SortedDictionary<string, string?> Flags { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// 値が決まらない定義のうち、値が「式と定数を比べた結果」(<c>Mode == EMode::A ? 1u : 0u</c>) のものの、比べた式と定数。
        /// 同じ式を別の定数と比べた定義どうしは、同時には 0 でない値にならない (<c>ComparisonExclusions</c>)。
        /// </summary>
        public Dictionary<string, (string Subject, string Constant)> Comparisons { get; } = new(StringComparer.Ordinal);

        /// <summary>値を決める。決まらない値 (<see langword="null"/>) は、それまでの値を上書きして決まらないものにする。</summary>
        public void Set(SortedDictionary<string, string?> target, string name, string? value) => target[name] = value;
    }

    /// <summary>式を読みながら評価する。</summary>
    private sealed class ExpressionReader(
        ShaderSyntaxToken[] tokens,
        ConcurrentDictionary<string, int?> constants,
        ConcurrentDictionary<string, int?> enumMembers)
    {
        private int _position;

        /// <summary>今読んでいる括弧の深さ。</summary>
        private int _nesting;

        /// <summary>読む括弧の深さの上限。</summary>
        private const int MaxNesting = 64;

        /// <summary>関数の呼び出しを評価するもの (式のトークン、名前の位置、引数)。評価しないなら <see langword="null"/> を返す。</summary>
        public Func<ShaderSyntaxToken[], int, List<ShaderSyntaxToken[]>, Value?>? CallHook { get; init; }

        /// <summary>修飾の無い名前を評価するもの (値の組を指す名前)。評価しないなら <see langword="null"/> を返す。</summary>
        public Func<string, Value?>? IdentifierHook { get; init; }

        /// <summary>
        /// メンバーの呼び出し (<c>CVar.GetValueOnAnyThread()</c>、<c>Manager.FindConsoleVariable(…)</c>) を評価するもの
        /// (呼ぶ相手の値、関数の名前、引数)。評価しないなら <see langword="null"/> を返す。
        /// </summary>
        public Func<Value, string, List<ShaderSyntaxToken[]>, Value?>? MemberCallHook { get; init; }

        /// <summary>式を書いた場所から参照できる定数を評価するもの。見つからない場合は <see langword="null"/> を返す。</summary>
        public Func<string, Value?>? ConstantHook { get; init; }

        /// <summary>列挙を先に探すファイル (式を書いた関数のファイル)。</summary>
        public string? PreferredFile { get; init; }

        public bool AtEnd => _position >= tokens.Length;

        private ShaderSyntaxToken? Peek => _position < tokens.Length ? tokens[_position] : null;

        public Value ReadConditional()
        {
            Value condition = ReadOr();

            if (Peek?.Kind != ShaderSyntaxKind.QuestionToken)
            {
                return condition;
            }

            _position++;
            Value whenTrue = ReadConditional();

            if (Peek?.Kind != ShaderSyntaxKind.ColonToken)
            {
                _position = tokens.Length + 1;
                return Value.Unknown;
            }

            _position++;
            Value whenFalse = ReadConditional();

            return condition.AsBool switch
            {
                true => whenTrue,
                false => whenFalse,
                _ => whenTrue == whenFalse ? whenTrue : Value.Unknown,
            };
        }

        private Value ReadOr()
        {
            Value left = ReadAnd();

            while (Peek?.Kind == ShaderSyntaxKind.BarBarToken)
            {
                _position++;
                Value right = ReadAnd();
                left = left.AsBool == true || right.AsBool == true ? Value.FromBool(true)
                    : left.AsBool == false && right.AsBool == false ? Value.FromBool(false)
                    : Value.Unknown;
            }

            return left;
        }

        private Value ReadAnd()
        {
            Value left = ReadBinary(0);

            while (Peek?.Kind == ShaderSyntaxKind.AmpersandAmpersandToken)
            {
                _position++;
                Value right = ReadBinary(0);
                left = left.AsBool == false || right.AsBool == false ? Value.FromBool(false)
                    : left.AsBool == true && right.AsBool == true ? Value.FromBool(true)
                    : Value.Unknown;
            }

            return left;
        }

        /// <summary>整数の演算子。先頭の並びほど結合が弱い。先頭の 3 つの並びは比較より弱く、残りは強い。</summary>
        private static readonly ShaderSyntaxKind[][] BinaryOperators =
        [
            [ShaderSyntaxKind.BarToken],
            [ShaderSyntaxKind.CaretToken],
            [ShaderSyntaxKind.AmpersandToken],
            [ShaderSyntaxKind.LessThanLessThanToken, ShaderSyntaxKind.GreaterThanGreaterThanToken],
            [ShaderSyntaxKind.PlusToken, ShaderSyntaxKind.MinusToken],
            [ShaderSyntaxKind.AsteriskToken, ShaderSyntaxKind.SlashToken, ShaderSyntaxKind.PercentToken],
        ];

        /// <summary>比較より弱い演算子の並びの数 (<see cref="BinaryOperators"/>)。</summary>
        private const int BitwiseLevels = 3;

        /// <summary>整数の演算子の式を読む。</summary>
        /// <param name="level">読む演算子の並び (<see cref="BinaryOperators"/>)。</param>
        private Value ReadBinary(int level)
        {
            Value left = ReadOperand();

            while (Peek is { } token && BinaryOperators[level].Contains(token.Kind))
            {
                _position++;
                Value right = ReadOperand();
                left = left.Kind == ValueKind.Number && right.Kind == ValueKind.Number ? Apply(token.Kind, left.Number, right.Number) : Value.Unknown;
            }

            return left;

            Value ReadOperand() => level + 1 == BitwiseLevels ? ReadEquality()
                : level + 1 < BinaryOperators.Length ? ReadBinary(level + 1)
                : ReadUnary();
        }

        /// <summary>整数の演算の値。32 ビットの整数に収まらない結果は、C++ の型で値が変わるため決めない。</summary>
        private static Value Apply(ShaderSyntaxKind kind, long left, long right)
        {
            long? result = kind switch
            {
                ShaderSyntaxKind.BarToken => left | right,
                ShaderSyntaxKind.CaretToken => left ^ right,
                ShaderSyntaxKind.AmpersandToken => left & right,
                ShaderSyntaxKind.LessThanLessThanToken when right is >= 0 and < 32 => left << (int)right,
                ShaderSyntaxKind.GreaterThanGreaterThanToken when right is >= 0 and < 32 => left >> (int)right,
                ShaderSyntaxKind.PlusToken => left + right,
                ShaderSyntaxKind.MinusToken => left - right,
                ShaderSyntaxKind.AsteriskToken => left * right,
                ShaderSyntaxKind.SlashToken when right != 0 => left / right,
                ShaderSyntaxKind.PercentToken when right != 0 => left % right,
                _ => null,
            };

            return result is { } value and >= int.MinValue and <= int.MaxValue ? new Value(ValueKind.Number, value, null) : Value.Unknown;
        }

        private Value ReadEquality()
        {
            Value left = ReadRelational();

            while (Peek?.Kind is ShaderSyntaxKind.EqualsEqualsToken or ShaderSyntaxKind.ExclamationEqualsToken)
            {
                bool equals = Peek!.Kind == ShaderSyntaxKind.EqualsEqualsToken;
                _position++;
                Value right = ReadRelational();

                bool? same = (left.Kind, right.Kind) switch
                {
                    (ValueKind.Number, ValueKind.Number) => left.Number == right.Number,
                    (ValueKind.Vector, ValueKind.Vector) => left.Text == right.Text,
                    // 修飾の書き方は違いうる (Lumen::E::Inline と E::Inline)。最後の名前で比べる。
                    (ValueKind.Symbol, ValueKind.Symbol) => LastSegment(left.Text!) == LastSegment(right.Text!),
                    (ValueKind.String, ValueKind.String) => left.Text == right.Text,
                    _ => null,
                };

                left = same is { } s ? Value.FromBool(s == equals) : Value.Unknown;
            }

            return left;
        }

        /// <summary>大小の比較 (<c>CVarSubstrate.GetValueOnAnyThread() &gt; 0</c>)。整数どうしだけを比べる。</summary>
        private Value ReadRelational()
        {
            Value left = ReadBinary(BitwiseLevels);

            while (Peek?.Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken
                   or ShaderSyntaxKind.LessThanEqualsToken or ShaderSyntaxKind.GreaterThanEqualsToken)
            {
                ShaderSyntaxKind comparison = Peek!.Kind;
                _position++;
                Value right = ReadBinary(BitwiseLevels);

                left = left.Kind == ValueKind.Number && right.Kind == ValueKind.Number
                    ? Value.FromBool(comparison switch
                    {
                        ShaderSyntaxKind.LessThanToken => left.Number < right.Number,
                        ShaderSyntaxKind.GreaterThanToken => left.Number > right.Number,
                        ShaderSyntaxKind.LessThanEqualsToken => left.Number <= right.Number,
                        _ => left.Number >= right.Number,
                    })
                    : Value.Unknown;
            }

            return left;
        }

        private Value ReadUnary()
        {
            if (Peek?.Kind == ShaderSyntaxKind.ExclamationToken)
            {
                _position++;
                Value operand = ReadUnary();
                return operand.AsBool is { } b ? Value.FromBool(!b) : Value.Unknown;
            }

            if (Peek?.Kind == ShaderSyntaxKind.MinusToken)
            {
                _position++;
                return ReadUnary() is { Kind: ValueKind.Number, Number: long number } ? new Value(ValueKind.Number, -number, null) : Value.Unknown;
            }

            return ReadPrimary();
        }

        private Value ReadPrimary()
        {
            if (Peek is not { } token)
            {
                return Value.Unknown;
            }

            // 型の変換: (uint32)Mode、(ELightSourceMode)0。括弧の中が型の名前だけで、後ろに値が続く形。
            if (token.Kind == ShaderSyntaxKind.OpenParenToken && TrySkipCast())
            {
                return ReadUnary();
            }

            if (token.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                // 深すぎる入れ子は読まない (再帰が深くなりすぎる)。
                if (++_nesting > MaxNesting)
                {
                    return Abandon();
                }

                _position++;
                Value inner = ReadConditional();
                _nesting--;

                if (Peek?.Kind == ShaderSyntaxKind.CloseParenToken)
                {
                    _position++;
                    return ReadMemberCalls(inner);
                }

                _position = tokens.Length + 1;
                return Value.Unknown;
            }

            if (token.Kind == ShaderSyntaxKind.NumericLiteralToken)
            {
                _position++;

                if (TryParseInteger(token.Text, out long number))
                {
                    return new Value(ValueKind.Number, number, null);
                }

                // 小数 (SetDefine(TEXT("TILE_VERTEX_SHADER"), 1.0f))。エンジンは %f で書く (1.000000)。
                return double.TryParse(token.Text.TrimEnd('f', 'F', 'h', 'H'), NumberStyles.Float, CultureInfo.InvariantCulture, out double real)
                    ? new Value(ValueKind.String, 0, real.ToString("F6", CultureInfo.InvariantCulture))
                    : Value.Unknown;
            }

            if (token.Kind == ShaderSyntaxKind.StringLiteralToken)
            {
                _position++;
                return new Value(ValueKind.String, 0, Unquote(token.Text));
            }

            if (token.Kind != ShaderSyntaxKind.IdentifierToken)
            {
                // 読めない式。残りを読まずに、決まらないものにする。
                _position = tokens.Length + 1;
                return Value.Unknown;
            }

            if (token.Text is "true" or "false")
            {
                _position++;
                return Value.FromBool(token.Text == "true");
            }

            // TEXT("1")
            if (token.Text == "TEXT" && _position + 3 < tokens.Length + 1
                && _position + 2 < tokens.Length
                && tokens[_position + 1].Kind == ShaderSyntaxKind.OpenParenToken
                && tokens[_position + 2].Kind == ShaderSyntaxKind.StringLiteralToken
                && _position + 3 < tokens.Length && tokens[_position + 3].Kind == ShaderSyntaxKind.CloseParenToken)
            {
                string text = Unquote(tokens[_position + 2].Text);
                _position += 4;
                return new Value(ValueKind.String, 0, text);
            }

            // static_cast<int32>(EMode::A)
            if (token.Text == "static_cast" && _position + 1 < tokens.Length && tokens[_position + 1].Kind == ShaderSyntaxKind.LessThanToken
                && SkipAngles(tokens, _position + 1) is int castEnd && castEnd < tokens.Length && tokens[castEnd].Kind == ShaderSyntaxKind.OpenParenToken)
            {
                _position = castEnd;
                return ReadPrimary();
            }

            // 修飾された名前 (A::B::C)。
            StringBuilder name = new(token.Text);
            _position++;

            while (_position + 1 < tokens.Length
                   && tokens[_position].Kind == ShaderSyntaxKind.ColonColonToken
                   && tokens[_position + 1].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                name.Append("::").Append(tokens[_position + 1].Text);
                _position += 2;
            }

            // 呼び出しは、評価できるもの (ShouldCompilePermutation、プラットフォームを問う関数など) だけを評価する。
            if (Peek?.Kind == ShaderSyntaxKind.OpenParenToken && CallHook is { } call)
            {
                int nameAt = _position - 1;
                int close = SkipParens(tokens, _position);
                List<ShaderSyntaxToken[]> arguments = SplitTokens(tokens, _position + 1, close - 1);

                if (call(tokens, nameAt, arguments) is { } called)
                {
                    _position = close;
                    return ReadMemberCalls(called);
                }
            }

            // メンバーの呼び出し (CVarSubstrate.GetValueOnAnyThread())。呼ぶ相手が評価できる名前のときだけ読む。
            if (IsMemberAccess() && MemberCallHook is not null
                && !name.ToString().Contains("::", StringComparison.Ordinal)
                && IdentifierHook?.Invoke(name.ToString()) is { } receiver)
            {
                return ReadMemberCalls(receiver);
            }

            // ほかの呼び出しは評価しない。呼び出しだけを決まらない値として読み飛ばし、式の残りは読む。
            // 残りまで捨てると、bSubstrate = IsSubstrateEnabled() && IsSupported(Input) の前半が false でも、
            // (…) ? 1 : 0 の括弧が閉じずに全体が決まらなくなる (GlobalBeginCompileShader の SUBSTRATE_ENABLED)。
            if (Peek?.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                _position = SkipParens(tokens, _position);
                return SkipMemberCalls() ? Value.Unknown : Abandon();
            }

            // 評価できないメンバー (シェーダーに渡される引数の Parameters.MaterialParameters.MaterialDomain、
            // 関数の中の static な変数の CVarCompileMaterialAHS.Get(Parameters.Platform) など) は、その部分だけを決まらない値にして、式の残りは読む。
            // 残りまで捨てると、Domain == MD_Surface && VertexFactoryType->SupportsLumenMeshCards() の後半が false でも全体が決まらなくなる
            // (UE 5.5 の TMaterialCHS。交差シェーダーを使うクラスを、プロシージャルなプリミティブを扱わない頂点ファクトリで読んでいた)。
            if (IsMemberAccess())
            {
                return SkipMemberCalls() ? Value.Unknown : Abandon();
            }

            if (Peek?.Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenBracketToken
                || (Peek?.Kind == ShaderSyntaxKind.MinusToken && _position + 1 < tokens.Length && tokens[_position + 1].Kind == ShaderSyntaxKind.GreaterThanToken))
            {
                _position = tokens.Length + 1;
                return Value.Unknown;
            }

            string full = name.ToString();

            // 同じ名前の定数がクラスごとにあるので、式を書いた場所から参照できるものを先に探す。
            if (ConstantHook?.Invoke(full) is { } declared)
            {
                return declared;
            }

            if (constants.TryGetValue(full, out int? constant) && constant is { } c)
            {
                return new Value(ValueKind.Number, c, null);
            }

            // 列挙のメンバー (E::Member、名前空間で修飾したものは最後の 2 つ。修飾の無い列挙は名前だけ)。
            // パーミュテーションの値と比べられるよう、整数にする。
            string memberKey = LastTwoSegments(full) ?? full;

            if ((PreferredFile is { } file && enumMembers.TryGetValue(InFile(file, memberKey), out int? memberValue)
                 || enumMembers.TryGetValue(memberKey, out memberValue))
                && memberValue is { } m)
            {
                return new Value(ValueKind.Number, m, null);
            }

            if (!full.Contains("::", StringComparison.Ordinal) && IdentifierHook?.Invoke(full) is { } identified)
            {
                return identified;
            }

            // クラスの中の定数 (IScreenSpaceDenoiser::kMaxBatchSize) は、修飾の無い名前で記録している (IntegerConstant)。
            // 同じ名前で違う値の定数は記録が決まらない値になるので、取り違えない。
            if (full.LastIndexOf("::", StringComparison.Ordinal) is int scope and >= 0
                && constants.TryGetValue(full[(scope + 2)..], out int? scoped)
                && scoped is { } s)
            {
                return new Value(ValueKind.Number, s, null);
            }

            // 列挙の値 (E::A、または列挙の型の名前を含むもの) は、名前どうしで比べる。
            // 修飾の無い名前は変数かもしれないので、決まらないものにする。
            return full.Contains("::", StringComparison.Ordinal)
                ? new Value(ValueKind.Symbol, 0, full)
                : Value.Unknown;
        }

        /// <summary>決まらない値に続くメンバーの呼び出し (<c>Get().Value()</c>) を読み飛ばす。</summary>
        /// <returns>形どおりに読み飛ばせたら <see langword="true"/>。</returns>
        private bool SkipMemberCalls()
        {
            while (IsMemberAccess())
            {
                int nameAt = _position + (Peek!.Kind == ShaderSyntaxKind.DotToken ? 1 : 2);

                if (nameAt >= tokens.Length || tokens[nameAt].Kind != ShaderSyntaxKind.IdentifierToken)
                {
                    return false;
                }

                _position = nameAt + 1;

                if (Peek?.Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    _position = SkipParens(tokens, _position);
                }
            }

            return true;
        }

        /// <summary>残りを読まずに、決まらない値にする。</summary>
        private Value Abandon()
        {
            _position = tokens.Length + 1;
            return Value.Unknown;
        }

        /// <summary>今の位置が <c>.</c> か <c>-&gt;</c> か。</summary>
        private bool IsMemberAccess()
            => Peek?.Kind == ShaderSyntaxKind.DotToken
               || (Peek?.Kind == ShaderSyntaxKind.MinusToken && _position + 1 < tokens.Length && tokens[_position + 1].Kind == ShaderSyntaxKind.GreaterThanToken);

        /// <summary>値に続くメンバーの呼び出しを、続く限り評価する (<c>IConsoleManager::Get().FindConsoleVariable(…)-&gt;GetInt()</c>)。</summary>
        /// <param name="value">呼ぶ相手の値。</param>
        /// <returns>評価した値。評価できない呼び出しがあれば、残りを読まずに決まらないものにする。</returns>
        private Value ReadMemberCalls(Value value)
        {
            while (IsMemberAccess())
            {
                int nameAt = _position + (Peek!.Kind == ShaderSyntaxKind.DotToken ? 1 : 2);

                if (MemberCallHook is not { } member
                    || nameAt + 1 >= tokens.Length
                    || tokens[nameAt].Kind != ShaderSyntaxKind.IdentifierToken
                    || tokens[nameAt + 1].Kind != ShaderSyntaxKind.OpenParenToken)
                {
                    _position = tokens.Length + 1;
                    return Value.Unknown;
                }

                int close = SkipParens(tokens, nameAt + 1);

                if (member(value, tokens[nameAt].Text, SplitTokens(tokens, nameAt + 2, close - 1)) is not { } result)
                {
                    _position = tokens.Length + 1;
                    return Value.Unknown;
                }

                _position = close;
                value = result;
            }

            return value;
        }

        /// <summary>型の変換の括弧 (<c>(uint32)</c>、<c>(Lumen::EMode)</c>) なら読み飛ばす。</summary>
        /// <returns>読み飛ばしたら <see langword="true"/>。</returns>
        private bool TrySkipCast()
        {
            int i = _position + 1;

            if (i >= tokens.Length || tokens[i].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                return false;
            }

            i++;

            while (i + 1 < tokens.Length && tokens[i].Kind == ShaderSyntaxKind.ColonColonToken && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                i += 2;
            }

            // 後ろに値 (名前、数、括弧、否定) が続くときだけ、型の変換と読む。(A) || B の (A) は変換ではない。
            if (i + 1 >= tokens.Length
                || tokens[i].Kind != ShaderSyntaxKind.CloseParenToken
                || tokens[i + 1].Kind is not (ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.ExclamationToken))
            {
                return false;
            }

            _position = i + 1;
            return true;
        }

        /// <summary>修飾された名前の最後の 2 つ (<c>A::E::M</c> → <c>E::M</c>)。修飾が無ければ <see langword="null"/>。</summary>
        private static string? LastTwoSegments(string qualified)
        {
            int last = qualified.LastIndexOf("::", StringComparison.Ordinal);

            if (last < 0)
            {
                return null;
            }

            int previous = qualified.LastIndexOf("::", last - 1, StringComparison.Ordinal);
            return previous < 0 ? qualified : qualified[(previous + 2)..];
        }
    }

    // ------------------------------------------------------------------
    // 書き出しと読み込み
    // ------------------------------------------------------------------

    /// <summary>クラスの一覧を書き出す。</summary>
    /// <param name="outputDirectory">書き出す先 (生成のフォルダー)。</param>
    /// <param name="classes">クラス。</param>
    /// <param name="globalDefines">エンジンがどのシェーダーにも定義するマクロ。</param>
    /// <returns>書き出したファイル。</returns>
    internal static string Write(
        string outputDirectory,
        IEnumerable<UnrealShaderClass> classes,
        IReadOnlyDictionary<string, string>? globalDefines = null)
    {
        StringBuilder text = new();
        text.Append("# Shaderlyn が C++ のシェーダーのクラスから作った。クラス\t種類 (define / permutation / flag / varies / exclude / never / global)\t名前\t値 (? は決まらない。#? は必ず定義するが値が決まらない)\n");
        text.Append("# varies はパーミュテーションの組で値の変わる定義とフラグ。exclude は、コンパイルされる組では同時に現れない 2 つの値。\n");
        text.Append("# global (クラスは *) は、エンジンがどのシェーダーにも定義するマクロ (GlobalBeginCompileShader)。\n");

        foreach ((string name, string value) in (globalDefines ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            text.Append(CultureInfo.InvariantCulture, $"{GlobalClassName}\tglobal\t{name}\t{value}\n");
        }

        foreach (UnrealShaderClass shaderClass in classes.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            // 定義もパーミュテーションも無いクラスも書く (見つかったことを残す)。
            text.Append(CultureInfo.InvariantCulture, $"{shaderClass.Name}\tclass\t\t\n");

            if (shaderClass.NeverCompiled)
            {
                text.Append(CultureInfo.InvariantCulture, $"{shaderClass.Name}\tnever\t\t\n");
            }

            foreach ((string name, string? value) in shaderClass.Defines)
            {
                text.Append(CultureInfo.InvariantCulture, $"{shaderClass.Name}\tdefine\t{name}\t{value ?? UnknownValue}\n");
            }

            foreach ((string name, ImmutableArray<int>? values) in shaderClass.Permutations)
            {
                string written = values is { } v ? string.Join(' ', v.Select(i => i.ToString(CultureInfo.InvariantCulture))) : UnknownValue;
                text.Append(CultureInfo.InvariantCulture, $"{shaderClass.Name}\tpermutation\t{name}\t{written}\n");
            }

            foreach ((string name, string? value) in shaderClass.CompilerFlags)
            {
                text.Append(CultureInfo.InvariantCulture, $"{shaderClass.Name}\tflag\t{name}\t{value ?? UnknownValue}\n");
            }

            foreach ((string name, ImmutableArray<int> values) in shaderClass.Varying)
            {
                text.Append(CultureInfo.InvariantCulture, $"{shaderClass.Name}\tvaries\t{name}\t{string.Join(' ', values.Select(i => i.ToString(CultureInfo.InvariantCulture)))}\n");
            }

            foreach ((string left, string right) in shaderClass.Exclusions)
            {
                text.Append(CultureInfo.InvariantCulture, $"{shaderClass.Name}\texclude\t{left}\t{right}\n");
            }
        }

        string file = Path.Combine(outputDirectory, FileName);
        File.WriteAllText(file, text.ToString());
        return file;
    }

    /// <summary>エンジンがどのシェーダーにも定義するマクロを書く行の、クラスの欄。</summary>
    private const string GlobalClassName = "*";

    /// <summary>書き出した、エンジンがどのシェーダーにも定義するマクロ (<c>GlobalBeginCompileShader</c> で値が決まったもの) を読む。</summary>
    /// <param name="generatedDirectory">生成のフォルダー。</param>
    /// <returns>マクロの名前から値。一覧が無ければ空。</returns>
    public static ImmutableDictionary<string, string> ReadGlobalDefines(string generatedDirectory)
    {
        ArgumentNullException.ThrowIfNull(generatedDirectory);

        try
        {
            return File.ReadLines(Path.Combine(generatedDirectory, FileName))
                .Select(line => line.Split('\t'))
                .Where(parts => parts.Length >= 4 && parts[0] == GlobalClassName && parts[1] == "global")
                .GroupBy(parts => parts[2], StringComparer.Ordinal)
                .ToImmutableDictionary(group => group.Key, group => group.Last()[3], StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ImmutableDictionary<string, string>.Empty;
        }
    }

    /// <summary>書き出したクラスの一覧を読む。</summary>
    /// <param name="generatedDirectory">生成のフォルダー。</param>
    /// <returns>クラスの名前からクラス。一覧が無ければ空。</returns>
    public static ImmutableDictionary<string, UnrealShaderClass> Read(string generatedDirectory)
    {
        ArgumentNullException.ThrowIfNull(generatedDirectory);
        string file = Path.Combine(generatedDirectory, FileName);
        string[] lines;

        try
        {
            lines = File.ReadAllLines(file);
        }
        catch (IOException)
        {
            return ImmutableDictionary<string, UnrealShaderClass>.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return ImmutableDictionary<string, UnrealShaderClass>.Empty;
        }

        Dictionary<string, (SortedDictionary<string, string?> Defines, SortedDictionary<string, ImmutableArray<int>?> Permutations, SortedDictionary<string, string?> Flags,
            SortedDictionary<string, ImmutableArray<int>> Varying, List<KeyValuePair<string, string>> Exclusions)> classes =
            new(StringComparer.Ordinal);
        HashSet<string> never = new(StringComparer.Ordinal);

        foreach (string[] parts in lines.Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split('\t')).Where(p => p.Length >= 4 && p[0] != GlobalClassName))
        {
            if (!classes.TryGetValue(parts[0], out var entry))
            {
                entry = (new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal), []);
                classes.Add(parts[0], entry);
            }

            string? value = parts[3] == UnknownValue ? null : parts[3];

            switch (parts[1])
            {
                case "define":
                    entry.Defines[parts[2]] = value;
                    break;
                case "flag":
                    entry.Flags[parts[2]] = value;
                    break;
                case "permutation":
                    entry.Permutations[parts[2]] = value is null
                        ? null
                        : [.. value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(v => int.Parse(v, CultureInfo.InvariantCulture))];
                    break;
                case "varies" when value is not null:
                    entry.Varying[parts[2]] = [.. value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(v => int.Parse(v, CultureInfo.InvariantCulture))];
                    break;
                case "exclude":
                    entry.Exclusions.Add(new(parts[2], parts[3]));
                    break;
                case "never":
                    never.Add(parts[0]);
                    break;
            }
        }

        return classes.ToImmutableDictionary(
            p => p.Key,
            p => new UnrealShaderClass(
                p.Key,
                p.Value.Defines.ToImmutableSortedDictionary(StringComparer.Ordinal),
                p.Value.Permutations.ToImmutableSortedDictionary(StringComparer.Ordinal),
                p.Value.Flags.ToImmutableSortedDictionary(StringComparer.Ordinal))
            {
                Varying = p.Value.Varying.ToImmutableSortedDictionary(StringComparer.Ordinal),
                Exclusions = [.. p.Value.Exclusions],
                NeverCompiled = never.Contains(p.Key),
            },
            StringComparer.Ordinal);
    }

    // ------------------------------------------------------------------
    // トークンの補助
    // ------------------------------------------------------------------

    /// <summary>波括弧の対応 (開きの位置に閉じの位置、ほかは -1)。</summary>
    private static int[] MatchBraces(ShaderSyntaxToken[] tokens)
    {
        int[] match = new int[tokens.Length];
        Array.Fill(match, -1);
        Stack<int> open = new();

        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                open.Push(i);
            }
            else if (tokens[i].Kind == ShaderSyntaxKind.CloseBraceToken && open.Count > 0)
            {
                match[open.Pop()] = i;
            }
        }

        return match;
    }

    /// <summary>開き括弧の位置から、対応する閉じ括弧の次の位置を返す。</summary>
    private static int SkipParens(ShaderSyntaxToken[] tokens, int open)
    {
        int depth = 0;

        for (int i = open; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.OpenParenToken)
            {
                depth++;
            }
            else if (tokens[i].Kind == ShaderSyntaxKind.CloseParenToken && --depth == 0)
            {
                return i + 1;
            }
        }

        return tokens.Length;
    }

    /// <summary><c>&lt;</c> の位置から、対応する <c>&gt;</c> の次の位置を返す。</summary>
    private static int SkipAngles(ShaderSyntaxToken[] tokens, int open)
    {
        int depth = 0;

        for (int i = open; i < tokens.Length; i++)
        {
            depth += tokens[i].Text switch
            {
                "<" => 1,
                ">" => -1,
                ">>" => -2,
                _ => 0,
            };

            if (depth <= 0 && i > open)
            {
                return i + 1;
            }

            if (tokens[i].Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken)
            {
                return i;
            }
        }

        return tokens.Length;
    }

    /// <summary>文の終わり (次の文の先頭) を返す。</summary>
    private static int StatementEnd(ShaderSyntaxToken[] body, int[] match, int start, int end)
    {
        if (start >= end)
        {
            return end;
        }

        if (body[start].Kind == ShaderSyntaxKind.OpenBraceToken)
        {
            return match[start] < 0 ? end : Math.Min(end, match[start] + 1);
        }

        if (body[start].Text is "if" or "for" or "while" or "switch")
        {
            int after = start + 1 < end && body[start + 1].Kind == ShaderSyntaxKind.OpenParenToken ? SkipParens(body, start + 1) : start + 1;
            int inner = StatementEnd(body, match, after, end);

            return body[start].Text == "if" && inner < end && body[inner].Text == "else"
                ? StatementEnd(body, match, inner + 1, end)
                : inner;
        }

        int parens = 0;

        for (int i = start; i < end; i++)
        {
            switch (body[i].Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    parens++;
                    break;
                case ShaderSyntaxKind.CloseParenToken:
                    parens--;
                    break;
                case ShaderSyntaxKind.OpenBraceToken when match[i] >= 0:
                    // ラムダや初期化子の { } は文の中にある。
                    i = match[i];
                    break;
                case ShaderSyntaxKind.SemicolonToken when parens <= 0:
                    return i + 1;
            }
        }

        return end;
    }

    /// <summary>括弧の中を、最上位のカンマで分ける。</summary>
    private static List<ShaderSyntaxToken[]> SplitTokens(ShaderSyntaxToken[] tokens, int start, int end)
    {
        List<ShaderSyntaxToken[]> parts = [];
        int depth = 0;
        int partStart = start;

        for (int i = start; i < end; i++)
        {
            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.OpenBracketToken:
                    depth++;
                    break;
                case ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.CloseBracketToken:
                    depth--;
                    break;
                case ShaderSyntaxKind.CommaToken when depth == 0:
                    parts.Add(tokens[partStart..i]);
                    partStart = i + 1;
                    break;
            }
        }

        parts.Add(tokens[partStart..Math.Max(partStart, end)]);
        return parts;
    }

    /// <summary>括弧の中を最上位のカンマで分け、それぞれを文字列にする (識別子と数の間だけ空白を入れる)。</summary>
    private static List<string> SplitStrings(ShaderSyntaxToken[] tokens, int start, int end)
        => [.. SplitTokens(tokens, start, end).Select(part =>
        {
            StringBuilder text = new();

            for (int i = 0; i < part.Length; i++)
            {
                if (i > 0 && IsWord(part[i - 1]) && IsWord(part[i]))
                {
                    text.Append(' ');
                }

                text.Append(part[i].Text);
            }

            return text.ToString();
        })];

    private static bool IsWord(ShaderSyntaxToken token)
        => token.Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken;

    /// <summary>マクロの名前の引数 (<c>TEXT("X")</c> か <c>"X"</c>) から名前を取る。</summary>
    private static string? DefineName(ShaderSyntaxToken[] argument)
        => argument.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.StringLiteralToken) is { } literal ? Unquote(literal.Text) : null;

    /// <summary>マクロの名前の引数 (<c>TEXT("X")</c> か <c>"X"</c>) から名前を取る。</summary>
    private static string? DefineName(string argument)
    {
        int open = argument.IndexOf('"', StringComparison.Ordinal);
        int close = open >= 0 ? argument.IndexOf('"', open + 1) : -1;
        return close > open + 1 ? argument[(open + 1)..close] : null;
    }

    private static string LastSegment(string qualified)
    {
        int scope = qualified.LastIndexOf("::", StringComparison.Ordinal);
        return scope >= 0 ? qualified[(scope + 2)..] : qualified;
    }

    private static string Unquote(string literal)
    {
        int open = literal.IndexOf('"', StringComparison.Ordinal);
        int close = literal.LastIndexOf('"');
        return close > open ? literal[(open + 1)..close] : literal;
    }

    private static bool TryParseInteger(string text, out long value)
    {
        string trimmed = text.TrimEnd('u', 'U', 'l', 'L');

        return trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
            : long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static readonly SourceText SyntheticSource = SourceText.From(string.Empty);

    /// <summary>短い C++ の断片 (テンプレートの実引数) をトークンに分ける。</summary>
    private static ShaderSyntaxToken[] Lex(string text)
        => [.. new ShaderLexer(SourceText.From(text)).Lex(out _).Where(t => t.Kind != ShaderSyntaxKind.EndOfFileToken)];

    private static ShaderSyntaxToken Synthetic(ShaderSyntaxKind kind, string text)
        => new(kind, SyntheticSource, default, text);

    /// <summary>行の継続 (<c>\</c> と改行) をつなげた行を返す。</summary>
    private static IEnumerable<string> LogicalLines(string text)
    {
        StringBuilder current = new();

        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');

            if (line.EndsWith('\\'))
            {
                current.Append(line, 0, line.Length - 1).Append(' ');
                continue;
            }

            current.Append(line);
            yield return current.ToString();
            current.Clear();
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    /// <summary>クラスを作るマクロの定義 (本体に <c>class</c> と <c>ModifyCompilationEnvironment</c> か次元がある)。</summary>
    [GeneratedRegex("""^\s*#\s*define\s+(?<name>[A-Za-z_]\w*)\((?=.*\bclass\b)(?=.*(?:ModifyCompilationEnvironment|SHADER_PERMUTATION_|PermutationDomain))""", RegexOptions.CultureInvariant)]
    private static partial Regex ClassMacro();

    [GeneratedRegex("""^\s*#\s*define\s+(?<name>[A-Za-z_]\w*)\(""", RegexOptions.CultureInvariant)]
    private static partial Regex MacroDefinition();

    /// <summary>列挙の宣言 (<c>enum class E : uint8 { … }</c> と、修飾の無い <c>enum E { … }</c>)。<c>scoped</c> は <c>class</c> があること。</summary>
    [GeneratedRegex("""\benum\s+(?<scoped>(?:class|struct)\s+)?(?<name>\w+)\s*(?::\s*[\w:]+\s*)?\{(?<body>[^{}]*)\}""", RegexOptions.CultureInvariant)]
    private static partial Regex EnumClass();

    /// <summary>列挙の直前の名前空間の始まり (<c>namespace ERHIFeatureLevel {</c>)。コメントを挟んでもよい。</summary>
    [GeneratedRegex("""namespace\s+(?<name>\w+)\s*\{(?:\s|//[^\n]*\n|/\*.*?\*/)*$""", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex NamespaceBeforeEnum();

    /// <summary>
    /// シェーダープラットフォームだけを受け取る、本体が 1 段の <c>bool</c> 関数
    /// (<c>inline</c>、<c>FORCEINLINE</c>、<c>static</c>、<c>RENDERCORE_API</c> などが付いてもよい。RenderUtils.cpp の <c>IsMobileAmbientOcclusionEnabled</c>)。
    /// 行頭から書いた定義だけを読む (呼び出しや宣言の中の一部を拾わない)。
    /// </summary>
    [GeneratedRegex("""^[ \t]*(?:(?:inline|FORCEINLINE|static|[A-Z][A-Z0-9]*_API)\s+)*bool\s+(?<name>[A-Za-z_]\w*)\s*\(\s*(?:const\s+)?(?:FStaticShaderPlatform|EShaderPlatform)\s+\w+\s*\)\s*\{(?<body>[^{}]*)\}""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PlatformHelper();

    /// <summary>引数の無い、本体が 1 段の <c>bool</c> 関数 (<c>bool IsSubstrateEnabled() { return …; }</c>)。行頭から書いた定義だけを読む。</summary>
    [GeneratedRegex("""^[ \t]*(?:(?:inline|FORCEINLINE|static|[A-Z][A-Z0-9]*_API)\s+)*bool\s+(?<name>[A-Za-z_]\w*)\s*\(\s*(?:void)?\s*\)\s*\{(?<body>[^{}]*)\}""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ConsoleHelper();

    /// <summary>コンソール変数の宣言 (<c>TAutoConsoleVariable&lt;int32&gt; CVarSubstrate(TEXT("r.Substrate"), 0, …)</c>)。</summary>
    [GeneratedRegex("""\bTAutoConsoleVariable\s*<\s*[\w:]+\s*>\s+(?<variable>[A-Za-z_]\w*)\s*\(\s*TEXT\s*\(\s*"(?<name>[^"]+)"\s*\)\s*,\s*(?<default>[^,()]+?)\s*,""", RegexOptions.CultureInvariant)]
    private static partial Regex AutoConsoleVariable();

    /// <summary>変数を参照するコンソール変数の宣言 (<c>FAutoConsoleVariableRef CVarFoo(TEXT("r.Foo"), GFoo, …)</c>)。</summary>
    [GeneratedRegex("""\bFAutoConsoleVariableRef\s+(?<variable>[A-Za-z_]\w*)\s*\(\s*TEXT\s*\(\s*"(?<name>[^"]+)"\s*\)\s*,\s*(?<target>[A-Za-z_]\w*)\s*,""", RegexOptions.CultureInvariant)]
    private static partial Regex ConsoleVariableRef();

    /// <summary><see cref="PlatformHelper"/> の本体が、<c>return 式;</c> だけであること。</summary>
    [GeneratedRegex("""^\s*return\s+(?<expression>[^;]+);\s*$""", RegexOptions.CultureInvariant)]
    private static partial Regex PlatformHelperReturn();

    /// <summary>C++ のコメント (<c>// …</c> と <c>/* … */</c>)。</summary>
    [GeneratedRegex("""//[^\n]*|/\*.*?\*/""", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Comment();

    /// <summary>式の先頭にある整数型へのキャスト (<c>(int32)</c> など)。</summary>
    [GeneratedRegex("""^\(\s*(?:u?int(?:8|16|32|64)?|unsigned)\s*\)""", RegexOptions.CultureInvariant)]
    private static partial Regex IntegerCast();

    /// <summary>名前のない C++ の列挙を取得する。</summary>
    [GeneratedRegex("""\benum\s*\{(?<body>[^{}]*)\}""", RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousEnum();

    /// <summary>文字列が C++ の識別子かを判定する。</summary>
    /// <param name="text">文字列。</param>
    /// <returns>識別子であれば <see langword="true"/>。</returns>
    private static bool IsIdentifier(string text)
        => text.Length > 0 && (char.IsAsciiLetter(text[0]) || text[0] == '_') && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>整数の定数 (<c>constexpr int32 X = 3;</c>、<c>static constexpr int32 X = 3;</c>、<c>const static uint32 X = 3;</c>)。</summary>
    [GeneratedRegex("""\b(?:static\s+)?(?:constexpr|const)\s+(?:static\s+)?(?:u?int(?:8|16|32|64)?|unsigned|int)\s+(?<name>[A-Za-z_]\w*)\s*=\s*(?<value>\d+)[uU]?\s*;""", RegexOptions.CultureInvariant)]
    private static partial Regex IntegerConstant();

    /// <summary>整数に定義したマクロ (<c>#define NAME 0</c>、<c>#define NAME (0)</c>、<c>#define NAME 0u</c>)。</summary>
    [GeneratedRegex("""^[ \t]*#[ \t]*define[ \t]+(?<name>[A-Za-z_]\w*)[ \t]+\(?[ \t]*(?<value>\d+)[uU]?[ \t]*\)?[ \t]*(?://.*)?\r?$""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex IntegerDefine();
}
