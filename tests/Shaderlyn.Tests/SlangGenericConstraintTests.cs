using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;

namespace Shaderlyn.Tests;

/// <summary>ジェネリックの制約 (SG0349)。期待する件数は、slangc 2026.19 が E38029 を報告するかどうかと一致する。</summary>
public sealed class SlangGenericConstraintTests
{
    [Theory]
    // 型引数を検査する呼び出しの形
    [InlineData(1, "struct Q{void g<T:IStrong>(){}\n}\nvoid f(){Q q; q.g<Good>();\n}")]
    [InlineData(1, "struct Q{static void g<T:IStrong>(){}\n}\nvoid f(){Q.g<Good>();\n}")]
    [InlineData(1, "struct Q{static void g<T:IStrong>(){}\n}\nvoid f(){Q::g<Good>();\n}")]
    [InlineData(1, "struct Q{void g<T:IStrong>(){}\nvoid h(){g<Good>();\n}\n}")]
    [InlineData(1, "struct Q{void g<T:IStrong>(){}\nvoid h(){this.g<Good>();\n}\n}")]
    [InlineData(1, "struct Q{void g<T:IStrong>(T t){}\nvoid h(Good t){g(t);\n}\n}")]
    [InlineData(1, "struct Q{}\nextension Q{void g<T:IStrong>(){}\n}\nvoid f(){Q q; q.g<Good>();\n}")]
    [InlineData(1, "struct B{void g<T:IStrong>(){}\n}\nstruct Q:B{}\nvoid f(){Q q; q.g<Good>();\n}")]
    [InlineData(1, "struct Q{void g<T>() where T:IStrong {}\n}\nvoid f(){Q q; q.g<Good>();\n}")]
    [InlineData(0, "struct R{void g<T>(){}\n}\nstruct Q{void g<T:IStrong>(){}\n}\nvoid f(){R r; r.g<Good>();\n}")]
    [InlineData(1, "struct Q<A>{void g<T:IStrong>(){}\n}\nvoid f(){Q<int> q; q.g<Good>();\n}")]
    [InlineData(1, "struct Q{void g<T:IStrong>(){}\n}\nQ mk(){Q q; return q;\n}\nvoid f(){mk().g<Good>();\n}")]
    [InlineData(0, "struct Q{void g<T:IStrong>(){}\n}\nvoid f(){Q q; q.g<Strong>();\n}")]
    [InlineData(1, "interface IG{void g<T:IStrong>();}\nstruct Q:IG{void g<T:IStrong>(){}\n}\nvoid f<X:IG>(X q){q.g<Good>();\n}")]
    [InlineData(1, "struct Q{void g<T:IStrong>(){}\n}\nvoid f<U:IData>(){Q q; q.g<U>();\n}")]
    [InlineData(1, "struct Q{void g<T:IFloat>(T t){}\n}\nvoid f(){Q q; q.g(1); q.g(true);\n}")]
    [InlineData(1, "struct Q{void g<T:IFloat>(T t){}\n}\nvoid f(int3 v){Q q; q.g(v);\n}")]
    [InlineData(1, "struct Q{__generic<T:IStrong> void g(){}\n}\nvoid f(){Q q; q.g<Good>();\n}")]
    [InlineData(2, "namespace N{void g<T:IStrong>(){}\n}\nvoid f(){N::g<Good>(); N.g<Good>();\n}")]
    // 外側の宣言の型の仮引数
    [InlineData(1, "struct G<T:IStrong>{int x;}\nstruct H<U:IData>{G<U> g;}")]
    [InlineData(1, "struct G<T:IStrong>{int x;}\nstruct H<U>{G<U> g;}")]
    [InlineData(0, "struct G<T:IStrong>{int x;}\nstruct H<U:IStrong>{G<U> g;}")]
    [InlineData(0, "struct G<T:IStrong>{int x;}\nstruct H<U> where U:IStrong {G<U> g;}")]
    [InlineData(1, "struct G<T:IStrong>{int x;}\nstruct H<U:IData>{void f(){G<U> g;\n}\n}")]
    [InlineData(0, "struct G<T:IStrong>{int x;}\nstruct H<U:IData>{void f<U:IStrong>(){G<U> g;\n}\n}")]
    [InlineData(1, "void k<T:IStrong>(){}\nstruct H<U:IData>{void f(){k<U>();\n}\n}")]
    [InlineData(1, "struct G<T:IStrong>{int x;}\ninterface IH<U:IData>{G<U> g();}")]
    [InlineData(1, "struct G<T:IStrong>{int x;}\n__generic<U:IData> struct H{G<U> g;}")]
    [InlineData(1, "struct G<T:IStrong>{int x;}\nvoid f<U:IData>(G<U> g){}")]
    [InlineData(1, "struct G<T:IStrong>{int x;}\nG<U> f<U:IData>(){return {};\n}")]
    [InlineData(1, "struct G<T:IStrong>{int x;}\nstruct H<U:IElement>{G<U.DataType> g;}")]
    [InlineData(1, "void k<T:IStrong>(T t){}\nstruct H<U:IData>{U u; void f(){k(u);\n}\n}")]
    [InlineData(1, "void k<T:IStrong>(T t){}\nvoid f<U:IData>(U u){k(u);\n}")]
    // 型の別名と関連型
    [InlineData(1, "typealias Z=Good;\nvoid g<T:IStrong>(){}\nvoid f(){g<Z>();\n}")]
    [InlineData(1, "typedef Good Z;\nvoid g<T:IStrong>(){}\nvoid f(){g<Z>();\n}")]
    [InlineData(1, "typealias Y=Good;\ntypealias Z=Y;\nvoid g<T:IStrong>(){}\nvoid f(){g<Z>();\n}")]
    [InlineData(0, "typealias Z=Strong;\nvoid g<T:IStrong>(){}\nvoid f(){g<Z>();\n}")]
    [InlineData(1, "typealias Z=int;\nvoid g<T:IFloat>(){}\nvoid f(){g<Z>();\n}")]
    [InlineData(1, "typealias Z=Good;\nstruct G<T:IStrong>{int x;}\nvoid f(G<Z> a){}")]
    [InlineData(1, "typealias Z=Good;\nvoid g<T:IStrong>(T t){}\nvoid f(Z t){g(t);\n}")]
    [InlineData(1, "typealias Z=Good;\nvoid g<T:IStrong=Z>(){}\nvoid f(){g();\n}")]
    [InlineData(1, "struct G<T>{int x;}\ntypealias Z=G<int>;\nvoid g<T:IStrong>(){}\nvoid f(){g<Z>();\n}")]
    [InlineData(1, "void g<T:IStrong>(){}\nvoid f(){typealias Z=Good; g<Z>();\n}")]
    [InlineData(0, "typealias Z=float3;\nvoid g<T:IFloat>(){}\nvoid f(){g<Z>();\n}")]
    [InlineData(2, "struct S{typealias Z=Good;}\nvoid g<T:IStrong>(){}\nvoid f(){g<S.Z>(); g<S::Z>();\n}")]
    [InlineData(1, "struct S:IElement{typealias DataType=Good;}\nvoid g<T:IStrong>(){}\nvoid f(){g<S.DataType>();\n}")]
    // 型引数を持つ型・配列・ポインター
    [InlineData(1, "struct G<T>{int x;}\nvoid g<T:IStrong>(){}\nvoid f(){g<G<int>>();\n}")]
    [InlineData(0, "struct G<T>:IStrong{int x;}\nvoid g<T:IStrong>(){}\nvoid f(){g<G<int>>();\n}")]
    [InlineData(1, "struct G<T>{int x;}\nextension<T:IStrong> G<T>:IStrong{}\nvoid g<T:IStrong>(){}\nvoid f(){g<G<Good>>();\n}")]
    [InlineData(0, "struct G<T>{int x;}\nextension<T:IStrong> G<T>:IStrong{}\nvoid g<T:IStrong>(){}\nvoid f(){g<G<Strong>>();\n}")]
    [InlineData(1, "struct G<T>{int x;}\nvoid g<T:IStrong>(T t){}\nvoid f(G<int> a){g(a);\n}")]
    [InlineData(1, "struct G<T>{int x;}\nvoid g<U,T:IStrong=G<U>>(){}\nvoid f(){g<int>();\n}")]
    [InlineData(1, "struct G<T>{int x;}\nstruct K<T:IStrong>{int y;}\nvoid f(K<G<int>> a){}")]
    [InlineData(0, "struct G<T>{int x;}\nextension G<int>:IStrong{}\nvoid g<T:IStrong>(){}\nvoid f(){g<G<int>>();\n}")]
    [InlineData(3, "void g<T:IStrong>(){}\nvoid f(){g<vector<float,3>>(); g<RWStructuredBuffer<int>>(); g<Array<int,3>>(); g<Optional<int>>();\n}")]
    [InlineData(1, "void g<T:IInteger>(){}\nvoid f(){g<vector<float,3>>();\n}")]
    [InlineData(3, "struct G<T>{int x;}\nvoid g<T:IStrong>(){}\nvoid f(){g<int[3]>(); g<Good[2]>(); g<Good*>();\n}")]
    // 制約と宣言の書き方
    [InlineData(0, "struct Q{void g<T:IStrong>(T t){}\n}\nvoid f(){Q q; Strong t; q.g(t);\n}")]
    [InlineData(0, "struct Q{void g<T>(T t){}\n}\nvoid f(){Q q; Good t; q.g(t);\n}")]
    [InlineData(0, "struct Q{void g<T:IFloat>(T t){}\n}\nvoid f(float3 v){Q q; q.g(v); q.g(1.0);\n}")]
    [InlineData(0, "struct Q{void g<T:IFloat>(T t){}\n}\nvoid f(float3 v){Q q; q.g(1);\n}")]
    [InlineData(1, "struct G<T:IFloat>{int x;}\nstruct H<U:IData>{G<U> g;}")]
    [InlineData(1, "struct G<T:IFloat>{int x;}\nstruct H<U:IArithmetic>{G<U> g;}")]
    [InlineData(0, "struct G<T:IArithmetic>{int x;}\nstruct H<U:IFloat>{G<U> g;}")]
    [InlineData(1, "void k<T:IFloat>(){}\nvoid f<U:IData>(){k<U>();\n}")]
    [InlineData(1, "void k<T:IFloat>(){}\nvoid f<U>(){k<U>();\n}")]
    [InlineData(0, "void k<T:IInteger>(){}\nvoid f<U:__BuiltinIntegerType>(){k<U>();\n}")]
    [InlineData(0, "void k<T:IDifferentiable>(){}\nvoid f<U:IFloat>(){k<U>();\n}")]
    [InlineData(1, "void k<T:IDifferentiable>(){}\nvoid f<U:IInteger>(){k<U>();\n}")]
    [InlineData(1, "void k<T:__BuiltinFloatingPointType>(){}\nvoid f<U:IFloat>(){k<U>();\n}")]
    [InlineData(1, "struct G<T>{T t;}\nvoid k<T:IStrong>(G<T> g){}\nvoid f(G<Good> a){k(a);\n}")]
    [InlineData(1, "struct G<T>{T t;}\nvoid k<T:IStrong>(T g[2]){}\nvoid f(){Good a[2]; k(a);\n}")]
    [InlineData(0, "void g<T:IStrong>(int a){}\nvoid g<T:IData>(float a){}\nvoid f(){g<Good>(1);\n}")]
    [InlineData(1, "__generic<T:IStrong> void g(){}\nvoid f(){g<Good>();\n}")]
    [InlineData(1, "__generic<T:IStrong> void g(T t){}\nvoid f(Good t){g(t);\n}")]
    [InlineData(1, "struct R{void g<T:IStrong>(){}\n}\nvoid g<T:IData>(){}\nvoid f(){g<Good>(); R r; r.g<Good>();\n}")]
    [InlineData(2, "namespace N{struct S:IData{}\n}\nvoid g<T:IStrong>(){}\nvoid f(){g<N.S>(); g<N::S>();\n}")]
    [InlineData(0, "interface IP<A>{}\nstruct X:IP<int>{}\nvoid g<T:IP<int>>(){}\nvoid f(){g<X>();\n}")]
    [InlineData(1, "interface IP<A>{}\nvoid g<T:IP<int>>(){}\nvoid f(){g<Good>();\n}")]
    [InlineData(1, "void g<T:IStrong&IData>(){}\nvoid f(){g<Good>();\n}")]
    [InlineData(1, "void g<T>() where T:IData,IStrong {}\nvoid f(){g<Good>();\n}")]
    [InlineData(1, "void g<each T:IStrong>(){}\nvoid f(){g<Strong,Good>();\n}")]
    [InlineData(1, "struct P<each T:IStrong>{}\nvoid f(P<Strong,Good> p){}")]
    [InlineData(1, "func g<T:IStrong>()->int{return 0;\n}\nvoid f(){g<Good>();\n}")]
    // 適合を判定する条件
    [InlineData(0, "typealias Z=Good;\nvoid g<Z:IStrong>(){}\nvoid k<T:IStrong>(){}\nvoid f<Z:IStrong>(){k<Z>(); g<Z>();\n}")]
    [InlineData(0, "struct G<T>:IStrong{T t;}\nvoid k<T:IStrong>(){}\nvoid f<U>(){k<G<U>>();\n}")]
    [InlineData(0, "struct G<T>{T t;}\nextension<T:IData> G<T>:IStrong{}\nvoid k<T:IStrong>(){}\nvoid f<U:IData>(){k<G<U>>();\n}")]
    [InlineData(1, "struct G<T>{T t;}\nextension<T:IStrong> G<T>:IStrong{}\nvoid k<T:IStrong>(){}\nvoid f<U:IData>(){k<G<U>>();\n}")]
    [InlineData(0, "interface ID2:IData,IStrong{}\nvoid k<T:IStrong>(){}\nvoid f<U:ID2>(){k<U>();\n}")]
    [InlineData(0, "extension<T:IData> T:IStrong{}\nvoid k<T:IStrong>(){}\nvoid f<U:IData>(){k<U>(); k<Good>();\n}")]
    [InlineData(0, "void k<T:IStrong>(){}\nvoid f<U:IElement>() where U.DataType:IStrong {k<U.DataType>();\n}")]
    [InlineData(0, "void k<T:IStrong>(){}\nvoid f<U:IElement>() where U.DataType==Strong {k<U.DataType>();\n}")]
    [InlineData(0, "void k<T:IInteger>(){}\nvoid f<U>(U u) where U==int {k<U>();\n}")]
    [InlineData(1, "void k<T:IFloat>(){}\nvoid f<U:__BuiltinFloatingPointType>(){k<U>();\n}\nvoid f2<U:__BuiltinRealType>(){k<U>();\n}")]
    [InlineData(0, "void k<T:__BuiltinType>(){}\nvoid f<U:__BuiltinArithmeticType>(){k<U>();\n}")]
    [InlineData(0, "struct Q{void g<T:IStrong>(){}\n}\nvoid f(Q q[2]){q[0].g<Strong>();\n}")]
    [InlineData(1, "struct Q{void g<T:IStrong>(){}\n}\nstruct R{Q q;}\nvoid f(R r){r.q.g<Good>();\n}")]
    [InlineData(2, "void k<T:IDefaultInitializable>(){}\nvoid f<U:IData>(){k<U>(); k<Good>();\n}")]
    [InlineData(0, "void k<each T:IStrong>(){}\nvoid f<each U:IStrong>(){k<expand each U>(); k<>();\n}")]
    [InlineData(0, "void k<T:IStrong,let N:int>(){}\nstatic const int M=3;\nvoid f(){k<Strong,3>(); k<Strong,M>();\n}")]
    [InlineData(1, "struct V<let N:int>{int x;}\nvoid k<T:IStrong>(){}\nvoid f(){k<V<3>>();\n}")]
    [InlineData(1, "extension int:IStrong{}\nvoid k<T:IStrong>(){}\nvoid f(){k<int>(); k<float>();\n}")]
    [InlineData(0, "extension vector<float,3>:IStrong{}\nvoid k<T:IStrong>(){}\nvoid f(){k<float3>(); k<vector<float,3>>();\n}")]
    [InlineData(0, "extension<T,let N:int> Array<T,N>:IStrong{}\nvoid k<T:IStrong>(){}\nvoid f(){k<int[3]>();\n}")]
    [InlineData(0, "interface IP<A>{}\nstruct X:IP<int>{}\nextension Good:IP<int>{}\nvoid g<T:IP<int>>(){}\nvoid f(){g<X>(); g<Good>();\n}")]
    [InlineData(1, "void k<T:IStrong>(){}\nvoid f(){k<Texture2D>(); k<SamplerState>();\n}")]
    public void 型引数が制約に適合しない場合だけ報告する(int expected, string source)
        => Assert.Equal(expected, Count(Types + source));

    private static int Count(string code)
    {
        SourceText text = SourceText.From(code + "\n", "a.slang");
        ShaderCompilation compilation = ShaderCompilation.Create(text, [SlangEnvironment.WholeFile(text)], text, new SlangEnvironment(), ShaderSourceInfo.None);
        return new AnalyzerDriver(Cli.BuiltInAnalyzers.All).Analyze(compilation.CreateAnalysisTarget()).Count(d => d.Id == "SG0349");
    }

    private const string Types = """
        interface IData{}
        interface IElement{associatedtype DataType:IData;}
        interface IStrong{}
        interface IMid{associatedtype E:IElement;
        }
        struct Good:IData{}
        struct Strong:IData,IStrong{}
        struct El:IElement{typealias DataType=Good;}
        struct ElS:IElement{typealias DataType=Strong;}
        struct ElN:IElement{struct DataType:IData{}
        }
        struct Mid:IMid{typealias E=El;}
        struct MidS:IMid{typealias E=ElS;
        }

        """;
}
