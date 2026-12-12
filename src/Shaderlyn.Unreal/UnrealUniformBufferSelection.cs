using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Unreal;

/// <summary>コンパイル単位ごとに、<c>GeneratedUniformBuffers.ush</c> に含める uniform buffer を選ぶ。</summary>
/// <remarks>
/// UE 5.5 の <c>BuildShaderFileToUniformBufferMap</c> と同じ部分一致で参照を探し、条件にかかわらずすべての取り込み先をたどる。
/// 全 uniform buffer を含めると、シェーダー内の同名宣言を CF0314 と誤って報告する。
/// クラスの引数構造体にある <c>SHADER_PARAMETER_STRUCT_REF</c> は参照元に含めず、シェーダー内の名前参照で選ぶ。
/// </remarks>
internal sealed partial class UnrealUniformBufferSelection
{
    /// <summary>uniform buffer を取り込む生成ファイルの仮想パス。</summary>
    public const string IncludePath = "/Engine/Generated/GeneratedUniformBuffers.ush";

    /// <summary>マテリアルのシェーダーが取り込む生成ファイル。</summary>
    private const string MaterialInclude = "/Engine/Generated/Material.ush";

    /// <summary><see cref="MaterialInclude"/> の元のテンプレート。</summary>
    private const string MaterialTemplate = "/Engine/Private/MaterialTemplate.ush";

    /// <summary>頂点ファクトリを取り込む生成ファイル。</summary>
    private const string VertexFactoryInclude = "/Engine/Generated/VertexFactory.ush";

    /// <summary>取り込みをたどる深さの上限。</summary>
    private const int MaxIncludeDepth = 64;

    private readonly string _generatedDirectory;
    private readonly ImmutableArray<(string Name, string Key, string KeyWithSpace)> _uniformBuffers;
    private readonly ConcurrentDictionary<string, FileReferences> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SourceText> _contents = new(StringComparer.Ordinal);

    /// <summary>生成物のフォルダーから、uniform buffer の名前を読む。</summary>
    /// <param name="generatedDirectory">生成物のフォルダー。</param>
    /// <param name="names">uniform buffer の名前 (<c>UniformBuffers/&lt;名前&gt;.ush</c>)。</param>
    private UnrealUniformBufferSelection(string generatedDirectory, IEnumerable<string> names)
    {
        _generatedDirectory = generatedDirectory;
        _uniformBuffers =
        [
            .. names.Order(StringComparer.Ordinal)
                .Select(name => (name, name.ToUpperInvariant() + ".", name.ToUpperInvariant() + " .")),
        ];
    }

    /// <summary>生成物のフォルダーに uniform buffer の宣言があれば、選ぶ仕組みを作る。</summary>
    /// <param name="generatedDirectory">生成物のフォルダー。</param>
    /// <returns>仕組み。宣言が無ければ <see langword="null"/>。</returns>
    public static UnrealUniformBufferSelection? Create(string? generatedDirectory)
    {
        string? folder = generatedDirectory is null ? null : Path.Combine(generatedDirectory, "UniformBuffers");

        if (folder is null || !Directory.Exists(folder))
        {
            return null;
        }

        return new UnrealUniformBufferSelection(
            generatedDirectory!,
            Directory.EnumerateFiles(folder, "*.ush")
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>()

                // マテリアルの uniform buffer はテンプレートが直接取り込む (UnrealMaterialGenerator)。名前で選ぶものではない。
                .Where(name => name != UnrealMaterialGenerator.UniformBufferName));
    }

    /// <summary>単位の取り込みを、この単位の uniform buffer だけを取り込むものに差し替える。</summary>
    /// <param name="filePath">単位のファイル。</param>
    /// <param name="resolver">取り込みを解決する手続き。</param>
    /// <returns>差し替えた手続き。</returns>
    public IIncludeResolver Wrap(string filePath, IIncludeResolver resolver)
        => new UnitResolver(resolver, Content(Select(filePath, resolver)));

    /// <summary>単位が参照する uniform buffer の名前を、名前の順に返す。</summary>
    /// <param name="filePath">単位のファイル。</param>
    /// <param name="resolver">取り込みを解決する手続き。</param>
    /// <returns>名前。</returns>
    public ImmutableArray<string> Select(string filePath, IIncludeResolver? resolver)
    {
        SortedSet<string> selected = new(StringComparer.Ordinal);

        if (File.Exists(filePath))
        {
            Visit(SourceText.Load(filePath), 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        return [.. selected];

        void Visit(SourceText text, int depth, HashSet<string> visited)
        {
            if (depth > MaxIncludeDepth || !visited.Add(text.FilePath))
            {
                return;
            }

            FileReferences references = _files.GetOrAdd(text.FilePath, _ => Read(text));
            selected.UnionWith(references.UniformBuffers);

            foreach (string written in references.Includes)
            {
                string path = written;

                // マテリアルのシェーダーの Material.ush は、エンジンもテンプレート (MaterialTemplate.ush) を読む (ShaderCore.cpp)。
                // 頂点ファクトリの VertexFactory.ush は、代わりのファイル (UnrealVertexFactories) が取り込むものをたどる。
                // エンジンは頂点ファクトリの参照する uniform buffer を、頂点ファクトリの側で足す。
                if (string.Equals(path, MaterialInclude, StringComparison.OrdinalIgnoreCase))
                {
                    path = MaterialTemplate;
                }
                else if (!string.Equals(path, VertexFactoryInclude, StringComparison.OrdinalIgnoreCase)
                         && path.StartsWith("/Engine/Generated/", StringComparison.OrdinalIgnoreCase))
                {
                    // ほかの生成されるファイルは、エンジンが探すときにはまだ無い。
                    continue;
                }

                if (resolver is not null && resolver.TryResolve(path, text.FilePath, out SourceText? included))
                {
                    Visit(included, depth + 1, visited);
                }
            }
        }
    }

    /// <summary>1 つのファイルが参照する uniform buffer と、書いている取り込みを読む。</summary>
    private FileReferences Read(SourceText text)
    {
        string upper = text.Content.ToUpperInvariant();

        return new FileReferences(
            [
                .. _uniformBuffers
                    .Where(ub => upper.Contains(ub.Key, StringComparison.Ordinal) || upper.Contains(ub.KeyWithSpace, StringComparison.Ordinal))
                    .Select(ub => ub.Name),
            ],
            [.. IncludeLine().Matches(text.Content).Select(m => m.Groups["path"].Value.Replace('\\', '/'))]);
    }

    /// <summary>選んだ uniform buffer を取り込む中身。同じ選び方は 1 つの中身を使い回す。</summary>
    /// <remarks>中身ごとに別のパスにする。取り込みの展開結果はパスで覚える (<see cref="IncludeCache"/>) ので、同じパスで中身を変えると、別の単位の展開結果を使い回してしまう。</remarks>
    private SourceText Content(ImmutableArray<string> names)
    {
        string key = string.Join(',', names);

        return _contents.GetOrAdd(key, _ =>
        {
            StringBuilder builder = new();
            builder.Append("// Shaderlyn が作った。この単位が名前で参照する uniform buffer だけを取り込む (エンジンと同じ)。\n");

            foreach (string name in names)
            {
                builder.Append("#include \"/Engine/Generated/UniformBuffers/").Append(name).Append(".ush\"\n");
            }

            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 8);
            return SourceText.From(builder.ToString(), Path.Combine(_generatedDirectory, "GeneratedUniformBuffers", hash, "GeneratedUniformBuffers.ush"));
        });
    }

    [GeneratedRegex("""^[ \t]*#[ \t]*include[ \t]*["<](?<path>[^">]+)[">]""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex IncludeLine();

    /// <summary>1 つのファイルが参照する uniform buffer と、書いている取り込み。</summary>
    private sealed record FileReferences(ImmutableArray<string> UniformBuffers, ImmutableArray<string> Includes);

    /// <summary><see cref="IncludePath"/> だけを、その単位の中身に差し替える。</summary>
    private sealed class UnitResolver(IIncludeResolver inner, SourceText content) : IIncludeResolver
    {
        public bool TryResolve(string path, string includingFilePath, [NotNullWhen(true)] out SourceText? resolved)
        {
            if (string.Equals(path.Replace('\\', '/'), IncludePath, StringComparison.OrdinalIgnoreCase))
            {
                resolved = content;
                return true;
            }

            return inner.TryResolve(path, includingFilePath, out resolved);
        }

        public string? FindOutsideBoundary(string path, string includingFilePath) => inner.FindOutsideBoundary(path, includingFilePath);

        // 選んだ uniform buffer が同じ単位どうしなら、取り込みの展開結果を使い回せる。
        public string? CacheFingerprint => content.FilePath;
    }
}
