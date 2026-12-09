using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.ShaderLab.Syntax;

namespace Shaderlyn.Tests;

// ルール API リファレンスと実装の照合。
// ノード型の一覧が欠けていると、ルールを書く人はその型に辿り着けない。RegisterNodeAction<TNode> の TNode に何を書けるかは、この一覧だけが答える。
// 載っていない型は、利用者から見れば存在しないのと同じである。
// 人のレビューでは、型が 1 つ増えたことに気づけない。RuleDocumentationTests がルールに対してしているのと同じ照合を、ノード型に対して行う。
public sealed partial class ApiReferenceTests
{
    // リファレンスの場所。
    private static string ReferencePath
        => Path.Combine(AppContext.BaseDirectory, "docs", "custom-rules", "api-reference.md");

    // ドキュメントに書かれている型名を拾う正規表現。
    // 照合に使う正規表現。
    // バッククォートで囲まれたものだけを見る。地の文に現れた語まで拾うと、説明のために書いた名前で落ちる。
    [GeneratedRegex("`([A-Za-z]+Syntax(?:Node)?)`")]
    private static partial Regex TypeNameInDocument();

    // 構文木の型を持つアセンブリ。共通の節 (CFamily) と、言語にだけある節 (HLSL の cbuffer など)。
    private static readonly System.Reflection.Assembly[] SyntaxAssemblies =
    [
        typeof(ShaderLabSyntaxNode).Assembly,
        typeof(ShaderSyntaxNode).Assembly,
        typeof(Hlsl.Syntax.ConstantBufferDeclarationSyntax).Assembly,
    ];

    // 一覧に載っていなければならないノード型。
    // ShaderLab と HLSL の公開ノード型。
    // 抽象型も含める。登録先として使うのはむしろ抽象型のほうである。基底型を指定すると派生型すべてで発火するため、「式すべて」を見たい人は ExpressionSyntax を書く。
    private static IReadOnlyList<Type> RequiredNodeTypes()
    {
        Type[] roots = [typeof(ShaderLabSyntaxNode), typeof(ShaderSyntaxNode)];

        return
        [
            .. SyntaxAssemblies
                .SelectMany(assembly => assembly.GetExportedTypes())
                .Where(type => roots.Any(root => root.IsAssignableFrom(type)))
                .Distinct()
                .OrderBy(type => type.Name, StringComparer.Ordinal),
        ];
    }

    // 実在する型の名前をすべて集める。
    // 公開されている型の名前。
    // ノード型に限らない。TypeSyntax のようにノードではない型の名前もドキュメントには現れる。
    private static HashSet<string> AllPublicTypeNames()
    {
        HashSet<string> names = new(StringComparer.Ordinal);

        foreach (System.Reflection.Assembly assembly in SyntaxAssemblies)
        {
            foreach (Type type in assembly.GetExportedTypes())
            {
                names.Add(type.Name);
            }
        }

        foreach (Type type in typeof(Core.Syntax.SyntaxNode).Assembly.GetExportedTypes())
        {
            names.Add(type.Name);
        }

        return names;
    }

    [Fact]
    public void すべてのノード型がリファレンスに載っている()
    {
        string document = File.ReadAllText(ReferencePath);

        List<string> missing =
        [
            .. RequiredNodeTypes()
                .Select(type => type.Name)
                .Where(name => !document.Contains($"`{name}`", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal),
        ];

        Assert.True(
            missing.Count == 0,
            $"次のノード型が docs/custom-rules/api-reference.md にありません "
            + $"({missing.Count} 件):{Environment.NewLine}"
            + string.Join(Environment.NewLine, missing));
    }

    [Fact]
    public void リファレンスに実在しない型が書かれていない()
    {
        string document = File.ReadAllText(ReferencePath);
        HashSet<string> existing = AllPublicTypeNames();

        List<string> unknown =
        [
            .. TypeNameInDocument().Matches(document)
                .Select(match => match.Groups[1].Value)
                .Distinct(StringComparer.Ordinal)
                .Where(name => !existing.Contains(name))
                .Order(StringComparer.Ordinal),
        ];

        Assert.True(
            unknown.Count == 0,
            $"次の型は実装に存在しません。消えたか、綴りが違います:{Environment.NewLine}"
            + string.Join(Environment.NewLine, unknown));
    }
}
