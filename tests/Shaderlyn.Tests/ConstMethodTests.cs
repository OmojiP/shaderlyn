using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;

namespace Shaderlyn.Tests;

/// <summary>HLSL 202x の const のメソッド (HL0402) と、202x で追加または削除された構文 (HL0003) の検証。</summary>
/// <remarks>期待値は、DXC 1.10.2611 の <c>-HV 202x</c> の結果。</remarks>
public sealed class ConstMethodTests
{
    private const string Main = " float4 main() : SV_Target { return 0; }";
    private const string Members = "struct S { int a; mutable int c; int n() { return a; } int g() const { return a; } static int st() { return 1; } ";
    private const string Plain = "struct S { int a; int n() { return a; } }; ";

    private static bool IsRejected(string code, string? id = null)
        => HlslFileAnalysis.Analyze(code + Main, "ps_6_6", fxc: false, version: HlslLanguageVersion.Hlsl202x).Any(d => d.Severity == DiagnosticSeverity.Error && (id is null || d.Id == id));

    [Theory]
    [InlineData(Members + "int h() const { return g() + st(); } };", false)]
    [InlineData(Members + "int h() const { return n(); } };", true)]
    [InlineData(Members + "int h() const { return this.n(); } };", true)]
    [InlineData(Members + "void h() const { a = 1; } };", true)]
    [InlineData(Members + "void h() const { this.a = 1; } };", true)]
    [InlineData(Members + "void h() const { a++; } };", true)]
    [InlineData(Members + "void h() const { c = 1; } };", false)]
    [InlineData(Members + "void h() const { int a = 1; a = 2; } };", false)]
    [InlineData(Members + "}; void f(const S s) { s.n(); }", true)]
    [InlineData(Members + "}; void f(const S s) { s.g(); }", false)]
    [InlineData(Members + "}; void f() { const S s = { 1, 2 }; s.c = 1; }", false)]
    [InlineData(Members + "}; static const S s = { 1, 2 }; void f() { s.n(); }", true)]
    [InlineData(Plain + "S s; void f() { s.n(); }", true)]
    [InlineData(Plain + "cbuffer C { S s; }; void f() { s.n(); }", true)]
    [InlineData(Plain + "StructuredBuffer<S> s; void f() { s[0].n(); }", true)]
    [InlineData(Plain + "StructuredBuffer<S> s; void f() { s.Load(0).n(); }", false)]
    [InlineData(Plain + "StructuredBuffer<S> s; void f() { S x = s[0]; x.n(); }", false)]
    [InlineData(Plain + "RWStructuredBuffer<S> s; void f() { s[0].n(); }", false)]
    [InlineData("struct T { int a; int n() { return a; } }; struct S { T t; int g() const { return t.n(); } };", true)]
    [InlineData("struct S { int a; int h() const; int n() { return a; } }; int S::h() const { return n(); }", true)]
    [InlineData("struct S { static int g() const { return 1; } };", true)]
    [InlineData("int g() const { return 1; }", true)]
    public void constの値とメソッド(string code, bool rejected)
    {
        Assert.Equal(rejected, IsRejected(code, "HL0402"));
        Assert.Equal(rejected, IsRejected(code));
    }

    [Theory]
    [InlineData("shared float a;", true)]
    [InlineData("uniform float a;", true)]
    [InlineData("float f(uniform float a) { return a; }", true)]
    [InlineData("interface I { };", true)]
    [InlineData("technique T { pass P { } }", true)]
    [InlineData("cbuffer C { namespace N { float a; } };", true)]
    [InlineData("cbuffer C { cbuffer D { float a; }; };", true)]
    [InlineData("cbuffer C { float a = 1; };", true)]
    [InlineData("float a = 1;", true)]
    [InlineData("struct S { float a; }; S s = { 1 };", true)]
    [InlineData("static float a = 1;", false)]
    [InlineData("string s = \"a\";", false)]
    [InlineData("export float f() { return 1; }", false)]
    public void 取り除かれた構文(string code, bool rejected)
    {
        Assert.Equal(rejected, IsRejected(code));
        Assert.Equal(0, HlslFileAnalysis.Analyze(code + Main, "ps", fxc: false).Count(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Theory]
    [InlineData("mutable int a;", true)]
    [InlineData("void f() { mutable int a; }", true)]
    [InlineData("struct S { static mutable int a; };", true)]
    [InlineData("struct S { mutable int a; }; S s;", true)]
    [InlineData("struct S { mutable int a; }; StructuredBuffer<S> s;", true)]
    [InlineData("struct T { mutable int a; }; struct S { T t; }; ConstantBuffer<S> s;", true)]
    [InlineData("struct S { mutable int a; }; RWStructuredBuffer<S> s;", false)]
    [InlineData("struct S { mutable int a; }; groupshared S s;", false)]
    public void mutableを使用できる場所(string code, bool rejected) => Assert.Equal(rejected, IsRejected(code));
}
