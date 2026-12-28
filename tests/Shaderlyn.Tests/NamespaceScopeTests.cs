namespace Shaderlyn.Tests;

/// <summary>名前空間の中の名前を参照できる範囲 (CF0310) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 の結果。</remarks>
public sealed class NamespaceScopeTests
{
    private const string Space = "namespace M { float X() { return 1; } static const int N = 2; struct S { float a; }; float Y(S s) { return 1; } cbuffer C { float cb; }; namespace K { float Z() { return 1; } } } ";

    [Theory]
    [InlineData("float G() { return X(); }", 1)]
    [InlineData("float G() { return N; }", 1)]
    [InlineData("float G() { return M::X() + M::N + M::K::Z(); }", 0)]
    [InlineData("namespace M { float G() { return X(); } }", 0)]
    [InlineData("namespace L { float G() { return X(); } }", 1)]
    [InlineData("float G() { return cb; }", 0)]
    [InlineData("float G() { M::S s; return Y(s); }", 0)]
    [InlineData("float X() { return 2; } float G() { return X(); }", 0)]
    [InlineData("groupshared float b[N];", 1)]
    [InlineData("groupshared float b[M::N];", 0)]
    public void 修飾しない名前を検査する(string code, int expected) => Check(code, expected);

    [Theory]
    [InlineData("using namespace M; float G() { return X(); }", 0)]
    [InlineData("float G() { return X(); } using namespace M;", 1)]
    [InlineData("float G() { { using namespace M; X(); } return X(); }", 1)]
    [InlineData("float G() { using M::X; return X(); } float H() { return X(); }", 1)]
    [InlineData("namespace L { using namespace M; float G() { return X(); } }", 0)]
    [InlineData("namespace L { using namespace M; } using namespace L; float G() { return X(); }", 0)]
    [InlineData("[shader(\"raygeneration\")] void F() { { using namespace dx; MaybeReorderThread(1, 1); } MaybeReorderThread(1, 1); }", 1)]
    public void usingの有効範囲を検査する(string code, int expected) => Check(code, expected);

    [Theory]
    [InlineData("float G() { return M::Q(); }", 1)]
    [InlineData("float G() { return M::Z(); }", 1)]
    [InlineData("float G() { return M::cb; }", 1)]
    [InlineData("float G() { return M::sin(1); }", 1)]
    public void 名前空間に存在しない名前を報告する(string code, int expected) => Check(code, expected);

    private static void Check(string code, int expected) => Assert.Equal(expected, HlslFileAnalysis.Count(Space + code, "lib", fxc: false, "CF0310"));
}
