using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;
using Shaderlyn.ShaderLab.Syntax;

namespace Shaderlyn.LanguageServer;

// カーソルの下の要素についての説明。
// Markdown は表示する内容。
// Span は対応するソース上の範囲。
internal readonly record struct HoverResult(string Markdown, TextSpan Span);

// カーソルの下の要素について答える。
// 「型を判定できません」と答えてよいのは、値を表す式だけである。型名や宣言の上でそう答えると、解析が壊れているという印象だけを与えて何の役にも立たない。何であるかが分かる要素は、分かる形で答える。
// 値を表す式については、判定できなかったことも答える。
// 型を根拠にするルールが何も報告しないとき、原因のほとんどはその式の型を判定できなかったことであり、指摘が出ないという結果だけからは「問題が無い」のか「判断できていない」のか区別が付かない。
internal static partial class HoverBuilder
{
    // 指定した位置の説明を組み立てる。
    // offset はカーソルのオフセット。
    // 説明。答えるものが無い場合は null。
    public static HoverResult? Build(ShaderCompilation compilation, int offset)
    {
        ArgumentNullException.ThrowIfNull(compilation);

        HoverResult? result = BuildForHlsl(compilation, offset)
                              ?? BuildForPragma(compilation, offset)
                              ?? BuildForMacro(compilation, offset)
                              ?? BuildForProperty(compilation, offset);

        // 説明の中のコードは、言語に合わせて色を付けてもらう。説明を組み立てる側は HLSL として書いている。
        // Godot のシェーダー言語は GLSL に近く、VS Code には Godot の色付けが無いので、GLSL として色を付けてもらう。
        return (compilation.IsGlsl || compilation.IsGodot) && result is { } glsl
            ? glsl with { Markdown = glsl.Markdown.Replace("```hlsl\n", "```glsl\n", StringComparison.Ordinal) }
            : result;
    }

    // 埋め込み HLSL の要素について答える。
    // offset はカーソルのオフセット。
    // 説明。答えるものが無い場合は null。
    // 最も内側のノードから外へ辿り、説明できるものが見つかった時点で止める。内側ほど利用者が指したものに近い。
    private static HoverResult? BuildForHlsl(ShaderCompilation compilation, int offset)
    {
        foreach (AnalyzedProgram program in compilation.Programs)
        {
            List<ShaderSyntaxNode> nodes = FindInnermost(compilation, program, offset);

            if (nodes.Count == 0)
            {
                continue;
            }

            ExpressionTypeBinder binder = new(compilation, program);
            List<(SyntaxNode Node, HoverResult Described)> found = [];

            foreach (ShaderSyntaxNode node in nodes)
            {
                for (SyntaxNode? current = node; current is not null; current = current.Parent)
                {
                    if (Describe(compilation, program, binder, current, offset) is { } described)
                    {
                        found.Add((current, described));
                        break;
                    }
                }
            }

            if (found.Count == 1)
            {
                return WithCondition(compilation, found[0].Node, found[0].Described);
            }

            if (found.Count > 1)
            {
                return CombineCopies(compilation, found);
            }
        }

        return null;
    }

    // カーソルの下にある最も内側のノードを探す。
    // program は対象のコードブロック。
    // offset はカーソルのオフセット。
    // 見つかったノード。同じ位置に複製された文があれば、複製ごとに 1 つずつ。無い場合は空。
    // 範囲の内側にあることを、端に触れていることより優先する。uv.x の . は uv の終端でもある。短いほうを選ぶ規則だけで決めると、. の上で uv を答えることになり、利用者が見ている語と食い違う。
    // 同じ位置に、親子でないノードが並ぶことがある。条件で中身が変わるマクロを使う文は、定義ごとに複製されて同じ位置に並ぶ (条件の巻き上げ)。
    // 1 つだけ選ぶと、どの構成の話なのかが分からないまま、片方の構成の型だけを答えることになる。複製ごとに最も内側のものを残す。
    private static List<ShaderSyntaxNode> FindInnermost(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        int offset)
    {
        List<ShaderSyntaxNode> inside = [];
        List<ShaderSyntaxNode> touching = [];

        foreach (SyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
        {
            if (node is not ShaderSyntaxNode hlsl
                || hlsl.Span.Length == 0
                || offset < hlsl.Span.Start
                || offset > hlsl.Span.End
                || !compilation.IsWrittenHere(hlsl))
            {
                continue;
            }

            KeepInnermost(offset < hlsl.Span.End ? inside : touching, hlsl);
        }

        return inside.Count > 0 ? inside : touching;
    }

    // 候補に、より内側のノードを残す。
    // candidates はこれまでの候補。どれも同じ長さを持つ。
    // node は新しく見つかったノード。木は親から子の順に辿るので、親より後に来る。
    // 短いものが見つかれば入れ替える。同じ長さなら、直前の候補の子孫であれば置き換え(内側のほうが利用者が指したものに近い)、そうでなければ別の複製として並べる。
    private static void KeepInnermost(List<ShaderSyntaxNode> candidates, ShaderSyntaxNode node)
    {
        if (candidates.Count > 0 && node.Span.Length > candidates[0].Span.Length)
        {
            return;
        }

        if (candidates.Count > 0 && node.Span.Length < candidates[0].Span.Length)
        {
            candidates.Clear();
        }

        if (candidates.Count > 0 && IsAncestorOf(candidates[^1], node))
        {
            candidates[^1] = node;
            return;
        }

        candidates.Add(node);
    }

    // 一方が他方の祖先であるかを判定する。
    // ancestor は祖先かどうかを調べるノード。
    // 祖先であれば true。
    private static bool IsAncestorOf(SyntaxNode ancestor, SyntaxNode node)
    {
        for (SyntaxNode? current = node.Parent; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    // 同じ位置に複製された要素の説明を、構成ごとにまとめる。
    // found は複製ごとの要素と説明。
    // まとめた説明。
    // 説明が同じなら 1 つにまとめる。CTYPE d = 1.0; の 1.0 は、どの複製でも同じ float である。構成を並べても読み手に伝わることは増えない。
    // 違うなら、どの条件のときにどうなるかを並べる。
    private static HoverResult CombineCopies(
        ShaderCompilation compilation,
        List<(SyntaxNode Node, HoverResult Described)> found)
    {
        ConditionMap conditions = compilation.GetConditionMap();

        List<(SymbolCondition Condition, HoverResult Described)> groups = [];

        foreach ((SyntaxNode node, HoverResult described) in found)
        {
            SymbolCondition condition = node is ShaderSyntaxNode hlsl
                ? conditions.GetCondition(hlsl)
                : SymbolCondition.Always;

            int index = groups.FindIndex(g => string.Equals(g.Described.Markdown, described.Markdown, StringComparison.Ordinal));

            if (index < 0)
            {
                groups.Add((condition, described));
            }
            else
            {
                groups[index] = (conditions.Simplify(groups[index].Condition.Or(condition)), groups[index].Described);
            }
        }

        if (groups.Count == 1)
        {
            return WithCondition(groups[0].Condition, groups[0].Described);
        }

        string sections = string.Join(
            "\n\n---\n\n",
            groups.Select(g => $"{DescribeCondition(g.Condition)}\n\n{g.Described.Markdown}"));

        return new HoverResult(
            "**この位置のコードは構成によって変わります。**\n\n---\n\n" + sections,
            groups[0].Described.Span);
    }

    // 条件を見出しとして表す。
    // 組み立てた文字列。
    private static string DescribeCondition(SymbolCondition condition)
        => condition.IsAlways
            ? "**既定**"
            : condition.IsUnknown
                ? "**条件を追えていない構成**"
                : $"**`#if {condition}`** のとき";

    // ノード 1 つを説明する。
    // program は対象のコードブロック。
    // binder は型の評価器を用意する束縛器。
    // node は説明するノード。
    // offset はカーソルのオフセット。
    // 説明。このノードでは答えられない場合は null。
    // 宣言のほうを式より先に見る。half4 _BaseColor; の half4 は型であって、型が不明な式ではない。
    private static HoverResult? Describe(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        ExpressionTypeBinder binder,
        SyntaxNode node,
        int offset) => node switch
    {
        TypeSyntax type => DescribeType(compilation.TypeSystem, type.Name, type.Span),

        // セマンティクスは「何が入ってくるか」「どこへ出るか」を決める。
        // 名前を覚えていないと読めない部分であり、説明する価値が最も高い。
        SemanticSyntax semantic when Touches(semantic.NameToken, offset)
            => DescribeSemantic(semantic),

        VariableDeclarationSyntax declaration when TouchesDeclarator(declaration, offset) is { } declarator
            => DescribeVariable(compilation, declaration, declarator),

        ParameterSyntax parameter when Touches(parameter.NameToken, offset)
            => DescribeParameter(parameter),

        FunctionDeclarationSyntax function when Touches(function.NameToken, offset)
            => DescribeFunction(function),

        StructDeclarationSyntax { NameToken: { } structName } structure when Touches(structName, offset)
            => DescribeStruct(structure, structName),

        ConstantBufferDeclarationSyntax { NameToken: { } bufferName } buffer when Touches(bufferName, offset)
            => DescribeConstantBuffer(compilation, buffer, bufferName),

        IdentifierExpressionSyntax identifier when IsCallee(identifier)
            => DescribeCallee(binder, program, identifier),

        // 代入と、構文エラーから作られた式は値として評価しない。
        // ここで「型を判定できません」と答えると、
        // 評価しようとして失敗したかのように読めてしまう。
        AssignmentExpressionSyntax or IncompleteExpressionSyntax => null,

        ExpressionSyntax expression => DescribeExpression(compilation, binder, expression),

        _ => null,
    };

    // 説明に、その要素が存在する条件を添える。
    // node は説明した要素。
    // described は組み立てた説明。
    // 条件を添えた説明。
    // 条件付きの要素は、そう見えなければならない。#ifdef で囲まれた宣言は 1 本の木の中にあり、何も断らなければ無条件の宣言と区別が付かない。
    // 「ここにあるのだから使える」と読まれると、別の構成で壊れるコードがそのまま書かれる。
    // 条件を追えなかった箇所も、そう答える。何も伝えないと、無条件だと受け取られる。
    private static HoverResult WithCondition(
        ShaderCompilation compilation,
        SyntaxNode node,
        HoverResult described)
    {
        if (node is not ShaderSyntaxNode hlsl)
        {
            return described;
        }

        return WithCondition(compilation.GetConditionMap().GetCondition(hlsl), described);
    }

    // 説明に、その要素が存在する条件を添える。
    // condition は存在する条件。
    // described は組み立てた説明。
    // 条件を添えた説明。
    private static HoverResult WithCondition(SymbolCondition condition, HoverResult described)
    {
        if (condition.IsAlways)
        {
            return described;
        }

        string note = condition.IsUnknown
            ? "この箇所の `#ifdef` の条件は追えていません。"
            : $"この構成でだけ存在します: `#if {condition}`";

        return described with { Markdown = $"{described.Markdown}\n\n---\n\n{note}" };
    }

    // トークンがカーソルの下にあるかを判定する。
    // offset はカーソルのオフセット。
    // 下にある場合は true。
    private static bool Touches(ShaderSyntaxToken token, int offset)
        => CursorTarget.Touches(token.Span, offset);

    // 宣言の中で、カーソルの下にある宣言子を探す。
    // offset はカーソルのオフセット。
    // 見つかった宣言子。無い場合は null。
    private static VariableDeclaratorSyntax? TouchesDeclarator(VariableDeclarationSyntax declaration, int offset)
        => declaration.Variables.FirstOrDefault(v => Touches(v.NameToken, offset));

    // 識別子が呼び出しの対象かどうかを判定する。
    // identifier は対象の識別子。
    // 呼び出しの対象であれば true。
    private static bool IsCallee(IdentifierExpressionSyntax identifier)
        => identifier.Parent is InvocationExpressionSyntax invocation
           && ReferenceEquals(invocation.Target, identifier);
}

