using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Unreal;

// 単位ごとに、/Engine/Generated/GeneratedUniformBuffers.ush に入れる uniform buffer を、エンジンと同じ規則で選ぶ。
// エンジンは、シェーダーが名前で参照している uniform buffer だけを取り込む。
// エディタの起動のときに、シェーダーのファイルごとに本文を大文字にして、名前. か 名前 . を含む uniform buffer を覚える(UE 5.5 の ShaderCore.cpp の BuildShaderFileToUniformBufferMap。
// 部分一致なので PRIMARYVIEW. も VIEW. に当たる)。
// シェーダーをコンパイルするときは、単位のファイルから取り込みを条件に関わらずすべてたどり、そのどれかが参照するものを集める(GenerateReferencedUniformBuffers)。
// すべての uniform buffer を取り込むと、シェーダーが自分で宣言した同じ名前 (HairStrandsVF_CullingIndexBuffer) と重なり、二重の宣言 (CF0314) と報告していた (Unreal の HairStrandsTangent.usf)。
// シェーダーのクラスの引数の構造体が持つ uniform buffer (SHADER_PARAMETER_STRUCT_REF) もエンジンは取り込むが、ここでは選ばない。
// その uniform buffer をシェーダーが使うなら、名前で参照しているはずである。
internal sealed partial class UnrealUniformBufferSelection
{
    // uniform buffer を取り込む生成ファイルの仮想パス。
    public const string IncludePath = "/Engine/Generated/GeneratedUniformBuffers.ush";

    // マテリアルのシェーダーが取り込む生成ファイル。
    private const string MaterialInclude = "/Engine/Generated/Material.ush";

    // MaterialInclude の元のテンプレート。
    private const string MaterialTemplate = "/Engine/Private/MaterialTemplate.ush";

    // 頂点ファクトリを取り込む生成ファイル。
    private const string VertexFactoryInclude = "/Engine/Generated/VertexFactory.ush";

    // 取り込みをたどる深さの上限。
    private const int MaxIncludeDepth = 64;

    private readonly string _generatedDirectory;
    private readonly ImmutableArray<(string Name, string Key, string KeyWithSpace)> _uniformBuffers;
    private readonly ConcurrentDictionary<string, FileReferences> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SourceText> _contents = new(StringComparer.Ordinal);

    // 生成物のフォルダーから、uniform buffer の名前を読む。
    // generatedDirectory は生成物のフォルダー。
    // names はuniform buffer の名前 (UniformBuffers/<名前>.ush)。
    private UnrealUniformBufferSelection(string generatedDirectory, IEnumerable<string> names)
    {
        _generatedDirectory = generatedDirectory;
        _uniformBuffers =
        [
            .. names.Order(StringComparer.Ordinal)
                .Select(name => (name, name.ToUpperInvariant() + ".", name.ToUpperInvariant() + " .")),
        ];
    }

    // 生成物のフォルダーに uniform buffer の宣言があれば、選ぶ仕組みを作る。
    // generatedDirectory は生成物のフォルダー。
    // 仕組み。宣言が無ければ null。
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

    // 単位の取り込みを、この単位の uniform buffer だけを取り込むものに差し替える。
    // filePath は単位のファイル。
    // resolver は取り込みを解決する手続き。
    // 差し替えた手続き。
    public IIncludeResolver Wrap(string filePath, IIncludeResolver resolver)
        => new UnitResolver(resolver, Content(Select(filePath, resolver)));

    // 単位が参照する uniform buffer の名前を、名前の順に返す。
    // filePath は単位のファイル。
    // resolver は取り込みを解決する手続き。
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

    // 1 つのファイルが参照する uniform buffer と、書いている取り込みを読む。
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

    // 選んだ uniform buffer を取り込む中身。同じ選び方は 1 つの中身を使い回す。
    // 中身ごとに別のパスにする。取り込みの展開結果はパスで覚える (IncludeCache) ので、同じパスで中身を変えると、別の単位の展開結果を使い回してしまう。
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

    // 1 つのファイルが参照する uniform buffer と、書いている取り込み。
    private sealed record FileReferences(ImmutableArray<string> UniformBuffers, ImmutableArray<string> Includes);

    // IncludePath だけを、その単位の中身に差し替える。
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
