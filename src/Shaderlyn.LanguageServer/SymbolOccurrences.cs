using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;

namespace Shaderlyn.LanguageServer;

// 名前が現れる場所をまとめて探す。
// 参照の一覧と名前の変更は、同じ探索の上に立つ。「この名前を指している場所はどこか」を 1 か所で決めておかないと、一覧に出た場所と書き換わる場所が食い違う。
// 探すのは展開前のトークン列である。展開後の構文木では、マクロから生まれた名前が呼び出し位置に重なっており、カーソルの下にある語と一致しない。
internal static class SymbolOccurrences
{
    // カーソルの下の名前が現れる場所をすべて返す。
    // offset はカーソルのオフセット。
    // 現れる場所。名前の上に無い場合は空。
    public static ImmutableArray<TextSpan> Find(ShaderCompilation compilation, int offset)
    {
        ArgumentNullException.ThrowIfNull(compilation);

        if (CursorTarget.FindIdentifier(compilation, offset) is not { } name)
        {
            return [];
        }

        // 局所的な名前なら、その関数の中だけを見る。
        // 別の関数の同名の変数まで書き換えると、関係のないコードを壊す。
        TextSpan scope = FindScope(compilation, name);

        return
        [
            .. compilation.CodeTokens
                .Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken
                            && string.Equals(t.Text, name.Text, StringComparison.Ordinal)
                            && t.Span.Start >= scope.Start
                            && t.Span.End <= scope.End)
                .Select(t => t.Span),
        ];
    }

    // カーソルの下の名前を返す。
    // offset はカーソルのオフセット。
    // 名前。名前の上に無い場合は null。
    public static string? FindName(ShaderCompilation compilation, int offset)
    {
        ArgumentNullException.ThrowIfNull(compilation);

        return CursorTarget.FindIdentifier(compilation, offset)?.Text;
    }

    // その名前を探す範囲を決める。
    // 探す範囲。
    // 関数の中で宣言された名前は、その関数の中だけを見る。名前の範囲を追わずにファイル全体を書き換えると、別の関数の同名の変数まで巻き込む。
    // uniform や関数のようにファイル全体から見える名前は、ファイル全体を見る。
    private static TextSpan FindScope(ShaderCompilation compilation, ShaderSyntaxToken name)
    {
        TextSpan whole = new(0, compilation.Text.Content.Length);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            foreach (SyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                if (node is not FunctionDeclarationSyntax function
                    || !compilation.IsWrittenHere(function)
                    || name.Span.Start < function.Span.Start
                    || name.Span.End > function.Span.End)
                {
                    continue;
                }

                return DeclaresLocally(function, name.Text) ? function.Span : whole;
            }
        }

        return whole;
    }

    // その関数がその名前を自分で宣言しているかを判定する。
    // name は探す名前。
    // 宣言していれば true。
    private static bool DeclaresLocally(FunctionDeclarationSyntax function, string name)
    {
        foreach (SyntaxNode node in function.DescendantNodesAndSelf())
        {
            switch (node)
            {
                case ParameterSyntax parameter when parameter.Name == name:
                    return true;

                case VariableDeclarationSyntax declaration
                    when declaration.Variables.Any(v => v.Name == name):
                    return true;

                default:
                    break;
            }
        }

        return false;
    }
}
