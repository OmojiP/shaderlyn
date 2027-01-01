using System.Collections.Immutable;
using System.Text.Json;
using Shaderlyn.Cli;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Tests;

/// <summary>引数を当てはめたテンプレートと、線形代数の行列の検査 (期待値は DXC 1.10 の結果)。</summary>
public sealed class HlslTemplateInstanceTests
{
    /// <summary>同じ宣言を使用するコードの組。</summary>
    /// <param name="Target">ターゲット。</param>
    /// <param name="Version">HLSL のバージョン。</param>
    /// <param name="Wrap"><c>main</c> の中に書くコードか。</param>
    /// <param name="Prelude">コードの前に書く宣言。</param>
    /// <param name="Cases">コードと、空白で区切ったエラーのルール ID。DXC がコンパイルできるコードでは空。</param>
    private sealed record Group(string Target, string Version, bool Wrap, string[] Prelude, string[][] Cases);

    private static readonly Group[] Groups = JsonSerializer.Deserialize<Group[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "templates", "cases.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    public static TheoryData<int> GroupIndices => [.. Enumerable.Range(0, Groups.Length)];

    [Theory]
    [MemberData(nameof(GroupIndices))]
    public void DXCが誤りにするコードだけを報告する(int index)
    {
        Group group = Groups[index];
        HlslLanguageVersion version = group.Version == "202x" ? HlslLanguageVersion.Hlsl202x : HlslLanguageVersion.Hlsl2021;
        string[] differences = new string[group.Cases.Length];

        // ライブラリには main が存在しないため、CF0301 は比較しない。
        Parallel.For(0, group.Cases.Length, i =>
        {
            string code = group.Cases[i][0];
            string source = string.Join('\n', group.Prelude) + "\n" + (group.Wrap ? $"[numthreads(1,1,1)] void main(){{\n{code}\n}}\n" : code);
            ImmutableArray<Diagnostic> diagnostics = HlslFileAnalysis.Analyze(source, group.Target, fxc: false, version: version);
            string actual = string.Join(' ', diagnostics.Where(d => (d.Severity == DiagnosticSeverity.Error && d.Id != "CF0301") || d.Id == "TOOL0001").Select(d => d.Id).Distinct().Order(StringComparer.Ordinal));
            differences[i] = actual == group.Cases[i][1] ? string.Empty : $"{code}\n  期待 [{group.Cases[i][1]}] 結果 [{actual}]";
        });

        Assert.True(differences.All(d => d.Length == 0), string.Join('\n', differences.Where(d => d.Length > 0)));
    }

    /// <summary>テンプレートの引数で決まる型を、宣言・変換・呼び出しの正しい書き方で使用するコード。</summary>
    [Theory]
    [InlineData("typename Traits<float>::Type x = 1; return x;")]
    [InlineData("return Convert<float>(2);")]
    [InlineData("Outer::Box<float> b = (Outer::Box<float>)0; return b.value;")]
    [InlineData("return Specialized<2, 0>::Get() + Specialized<2, 1>::Get();")]
    public void 正しいコードを報告しない(string body)
    {
        ImmutableArray<Diagnostic> diagnostics = HlslFileAnalysis.Analyze($$"""
            template<typename T> struct Traits { using Type = T; };
            template<typename T> T Convert(int v) { return typename Traits<T>::Type(v); }
            namespace Outer { template<typename T> struct Box { T value; }; }
            template<int N, int M> struct Specialized { static float Get() { return N; } };
            template<int N> struct Specialized<N, 0>
            {
                float values[N];
                static float Get() { Specialized s = (Specialized)0; Specialized<N, 0> t = s; return t.values[N - 1]; }
            };
            float Run() { {{body}} }
            float4 main() : SV_Target { return Run(); }
            """, "ps", fxc: false);

        Assert.True(diagnostics.All(d => d.Severity != DiagnosticSeverity.Error), HlslHarness.Describe(diagnostics));
    }

    [Theory]
    [InlineData("(args + ...)", 0)]
    [InlineData("(... + args)", 0)]
    [InlineData("(1 + ... + args)", 0)]
    [InlineData("args + ...", 1)]
    public void 畳み込みの式を解析する(string expression, int isError)
    {
        string code = $"template<typename... T> uint Sum(T... args) {{ return {expression}; }} [numthreads(1,1,1)] void main() {{ Sum(1u, 2u); }}";
        Assert.Equal(isError, Math.Min(1, HlslFileAnalysis.Analyze(code, "cs_6_6", fxc: false, version: HlslLanguageVersion.Hlsl202x).Count(d => d.Id == "CF0001")));
    }

    /// <summary>線形代数の行列の、DXC が検証の段階で誤りにする使用。</summary>
    [Theory]
    [InlineData("9, 4, 4, 0, 1", "FillMatrix(q, false, 1u)", null)]
    [InlineData("9, 3, 4, 0, 1", "FillMatrix(q, false, 1u)", null)]
    [InlineData("9, 4, 3, 0, 1", "FillMatrix(q, false, 1u)", "HL0422")]
    [InlineData("9, 3, 4, 1, 1", "FillMatrix(q, false, 1u)", "HL0422")]
    [InlineData("9, 128, 4, 1, 1", "FillMatrix(q, false, 1u)", null)]
    [InlineData("9, 129, 4, 1, 1", "FillMatrix(q, false, 1u)", "HL0422")]
    [InlineData("9, 129, 4, 1, 2", "FillMatrix(q, false, 1u)", null)]
    [InlineData("9, 3, 3, 2, 1", "FillMatrix(q, false, 1u)", null)]
    [InlineData("17, 4, 4, 0, 1", "FillMatrix(q, false, 1u)", "HL0422")]
    [InlineData("9, 4, 4, 0, 0", "FillMatrix(q, false, 1u)", "HL0509")]
    [InlineData("9, 4, 4, 0, 1", "MatrixLoadFromMemory(q, floats, 0, 16, 0)", null)]
    [InlineData("4, 4, 4, 0, 1", "MatrixLoadFromMemory(q, floats, 0, 16, 0)", "HL0509")]
    [InlineData("4, 4, 4, 0, 1", "MatrixLoadFromMemory(q, integers, 0, 16, 0)", null)]
    [InlineData("9, 4, 5, 0, 1", "MatrixLoadFromMemory(q, integers, 0, 16, 0)", "HL0509")]
    [InlineData("8, 4, 8, 0, 1", "MatrixLoadFromMemory(q, integers, 0, 16, 0)", null)]
    [InlineData("9, 4, 4, 0, 1", "MatrixLoadFromDescriptor(q, buffer, 0, 16, 0, 12)", null)]
    [InlineData("9, 4, 4, 0, 1", "MatrixLoadFromDescriptor(q, buffer, 0, 16, 0, 6)", "HL0509")]
    [InlineData("9, 4, 4, 0, 0", "MatrixLoadFromDescriptor(q, buffer, 0, 16, 0, 64)", "HL0509")]
    [InlineData("9, 4, 4, 0, 0", "MatrixLoadFromDescriptor(q, buffer, 0, 16, 0, 128)", null)]
    public void 線形代数の行列の使用を検査する(string attributes, string operation, string? expected)
    {
        ImmutableArray<Diagnostic> diagnostics = HlslFileAnalysis.Analyze($$"""
            groupshared float floats[16];
            groupshared uint integers[16];
            ByteAddressBuffer buffer;
            [numthreads(4, 4, 1)]
            void main()
            {
                __builtin_LinAlgMatrix [[__LinAlgMatrix_Attributes({{attributes}})]] q;
                dx::__builtin_LinAlg_{{operation}};
            }
            """, "cs_6_10", fxc: false);

        Assert.Equal(expected is null ? [] : [expected], diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id));
    }

    /// <summary>テンプレートの中の誤りに、使用している引数を示す。</summary>
    [Fact]
    public void 行列の誤りに使用している引数を示す()
    {
        ImmutableArray<Diagnostic> diagnostics = HlslFileAnalysis.Analyze("""
            template<uint M> struct Matrix
            {
                __builtin_LinAlgMatrix [[__LinAlgMatrix_Attributes(9, M, 4, 1, 1)]] handle;
                static Matrix Splat() { Matrix result; dx::__builtin_LinAlg_FillMatrix(result.handle, false, 1u); return result; }
            };
            [numthreads(4, 4, 1)] void main() { Matrix<4>::Splat(); Matrix<3>::Splat(); }
            """, "cs_6_10", fxc: false);

        Assert.Contains("Matrix<3>::Splat を使用しています", Assert.Single(diagnostics, d => d.Id == "HL0422").GetMessage(), StringComparison.Ordinal);
    }

    /// <summary>行列の寸法は、エントリポイントから到達する実体だけを検査する。</summary>
    [Theory]
    [InlineData("", null)]
    [InlineData("Used();", "行の数に 2 は")]
    public void 到達しない関数の行列を報告しない(string body, string? expected)
    {
        ImmutableArray<Diagnostic> diagnostics = HlslFileAnalysis.Analyze($$"""
            template<uint M> struct Matrix
            {
                __builtin_LinAlgMatrix [[__LinAlgMatrix_Attributes(9, M, 4, 1, 1)]] handle;
                void Fill() { dx::__builtin_LinAlg_FillMatrix(handle, false, 1u); }
            };
            template<uint M> void Go() { Matrix<M> m; m.Fill(); }
            void Unused() { Go<1>(); }
            void Used() { Go<2>(); }
            [numthreads(4, 4, 1)] void main() { {{body}} }
            """, "cs_6_10", fxc: false);
        IEnumerable<Diagnostic> errors = diagnostics.Where(d => d.Id == "HL0422");

        if (expected is null)
        {
            Assert.Empty(errors);
        }
        else
        {
            Assert.Contains(expected, Assert.Single(errors).GetMessage(), StringComparison.Ordinal);
        }
    }

    /// <summary>構成によって値が変わる定数は、値ごとに検査し、誤りになる構成を示す。</summary>
    [Fact]
    public void 構成ごとの引数を検査する()
    {
        ImmutableArray<Diagnostic> diagnostics = HlslFileAnalysis.Analyze("""
            #if QUALITY == 2
            #define COUNT 5
            #else
            #define COUNT 2
            #endif
            template<int N> struct Small { float v[N]; _Static_assert(N < 3, "small"); };
            template<typename T> struct Inner { T t; void Go() { t.missing = 1; } };
            template<typename T> void Sink(T t) { Inner<T> i; i.Go(); }
            struct P { float a; };
            float4 main() : SV_Target
            {
                Small<COUNT> s = (Small<COUNT>)0;
                P p = (P)0;
            #if FOG
                Sink(p);
            #endif
                return s.v[0];
            }
            """, "ps", fxc: false, variants: VariantSpace.ForValues("QUALITY", [0, 1, 2]).Union(VariantSpace.ForValues("FOG", [0, 1])));

        Assert.Contains("QUALITY == 2", Assert.Single(diagnostics, d => d.Id == "HL0412").GetMessage(), StringComparison.Ordinal);
        Assert.Contains("FOG", Assert.Single(diagnostics, d => d.Id == "CF0312").GetMessage(), StringComparison.Ordinal);
    }
}
