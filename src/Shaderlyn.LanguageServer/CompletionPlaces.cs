using System.Collections.Immutable;
using Shaderlyn.CFamily.Preprocessing;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Semantics;
using Shaderlyn.ShaderLab.Syntax;
using Shaderlyn.Unity;

namespace Shaderlyn.LanguageServer;

// 補完するカーソルの位置が、何を書く場所か。
internal enum CompletionPlace
{
    // 何も出さない (コメント・文字列・ShaderLab の部分・新しく付ける名前など)。
    None,

    // HLSL のコード。
    Code,

    // # に続く指令の名前。
    DirectiveName,

    // #pragma に続く名前。
    PragmaName,

    // #pragma vertex などに続く関数の名前。
    EntryPoint,

    // #if / #elif の条件。defined も書ける。
    Condition,

    // #ifdef / #ifndef の名前。
    DefinedName,

    // #undef の名前。
    MacroName,

    // Godot の shader_type に続く、シェーダーの種類。
    GodotShaderType,

    // Godot の render_mode に続く、描画のモード。
    GodotRenderMode,

    // Godot の stencil_mode に続く、ステンシルのモード。
    GodotStencilMode,

    // Godot の uniform の : に続く、ヒント・フィルター・繰り返し。
    GodotUniformHint,
}

// カーソルの位置が何を書く場所かを決める。
// 指令の行は構文木に残らないので、展開前のトークン列から決める。木だけを見ていると、# の後ろでも HLSL のコードの候補 (組み込み関数や型) を出してしまう。
// 分からない場所では何も出さない。書けない名前を並べると、選んだ利用者がコンパイルの失敗で初めて気づくことになる。
internal static class CompletionPlaces
{
    // 関数の名前を続けて書く #pragma。
    private static readonly HashSet<string> EntryPointPragmas = new(StringComparer.Ordinal)
    {
        "vertex", "fragment", "geometry", "hull", "domain", "kernel", "surface",
    };

    // カーソルの位置が何を書く場所かを決める。
    // offset はカーソルのオフセット。
    // 場所。
    public static CompletionPlace Find(ShaderCompilation compilation, int offset)
    {
        ArgumentNullException.ThrowIfNull(compilation);

        if (!IsInHlsl(compilation, offset))
        {
            return CompletionPlace.None;
        }

        ImmutableArray<ShaderSyntaxToken> tokens = compilation.CodeTokens;

        if (IsInCommentOrString(compilation.CodeText, tokens, offset))
        {
            return CompletionPlace.None;
        }

        // カーソルのある行で、カーソルより前から始まるトークン。
        SourceText text = compilation.CodeText;
        int lineStart = offset - text.GetLinePosition(Math.Min(offset, text.Length)).Character;
        List<ShaderSyntaxToken> line = [];

        foreach (ShaderSyntaxToken token in tokens)
        {
            if (token.Kind == ShaderSyntaxKind.EndOfFileToken || token.Span.Start >= offset)
            {
                break;
            }

            if (token.Span.Start >= lineStart)
            {
                line.Add(token);
            }
        }

        if (line.Count == 0 || line[0].Kind != ShaderSyntaxKind.HashToken)
        {
            return compilation.IsGodot ? FindInGodotDeclaration(tokens, offset) : CompletionPlace.Code;
        }

        return FindInDirective(line, offset);
    }

    // Godot の、関数の外の宣言の中で何を書く場所かを決める (render_mode のモード、uniform のヒントなど)。
    // tokens は展開前のトークン列。
    // offset はカーソルのオフセット。
    // 場所。宣言の中でなければ CompletionPlace.Code。
    // 宣言は複数の行にまたがることがあるので、カーソルの前の ;・{・} の後ろから、書きかけの文を読む。
    private static CompletionPlace FindInGodotDeclaration(ImmutableArray<ShaderSyntaxToken> tokens, int offset)
    {
        List<ShaderSyntaxToken> statement = [];

        foreach (ShaderSyntaxToken token in tokens)
        {
            if (token.Kind == ShaderSyntaxKind.EndOfFileToken || token.Span.Start >= offset)
            {
                break;
            }

            if (token.Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken)
            {
                statement.Clear();
            }
            else if (token.Kind != ShaderSyntaxKind.HashToken)
            {
                statement.Add(token);
            }
        }

        if (statement.Count == 0)
        {
            return CompletionPlace.Code;
        }

        // 書きかけの語 (カーソルの直前で終わる語) は、これから書く名前の一部である。
        bool typing = statement[^1].Span.End == offset && IsWord(statement[^1]);
        ShaderSyntaxToken? previous = statement.Count - (typing ? 2 : 1) is var last and >= 0 ? statement[last] : null;

        switch (statement[0].Text)
        {
            case "shader_type":
                return statement.Count - (typing ? 1 : 0) == 1 ? CompletionPlace.GodotShaderType : CompletionPlace.None;

            // モードは , で区切って並べる。ステンシルの参照値 (数) の位置でも名前を出してよい。
            case "render_mode" when previous is { Kind: ShaderSyntaxKind.CommaToken } || previous == statement[0]:
                return CompletionPlace.GodotRenderMode;

            case "stencil_mode" when previous is { Kind: ShaderSyntaxKind.CommaToken } || previous == statement[0]:
                return CompletionPlace.GodotStencilMode;

            case "render_mode" or "stencil_mode":
                return CompletionPlace.None;
        }

        // uniform の : の後ろで、既定値の = より前。ヒントの ( ) の中 (hint_range(0.0, 1.0)) は値を書く。
        if (!statement.Any(t => t.Text == "uniform"))
        {
            return CompletionPlace.Code;
        }

        int colon = statement.FindIndex(t => t.Kind == ShaderSyntaxKind.ColonToken);

        if (colon < 0 || statement.Skip(colon).Any(t => t.Kind == ShaderSyntaxKind.EqualsToken))
        {
            return CompletionPlace.Code;
        }

        int depth = statement.Skip(colon).Sum(t => t.Kind switch
        {
            ShaderSyntaxKind.OpenParenToken => 1,
            ShaderSyntaxKind.CloseParenToken => -1,
            _ => 0,
        });

        return depth > 0
            ? CompletionPlace.Code
            : previous is { Kind: ShaderSyntaxKind.ColonToken or ShaderSyntaxKind.CommaToken }
                ? CompletionPlace.GodotUniformHint
                : CompletionPlace.None;
    }

    // 指令の行の中で、何を書く場所かを決める。
    // line は# から、カーソルより前から始まるトークンまで。
    // offset はカーソルのオフセット。
    // 場所。
    private static CompletionPlace FindInDirective(List<ShaderSyntaxToken> line, int offset)
    {
        // 書きかけの語はカーソルの直前で終わっている。空白を挟めば、次の語を書き始める位置である。
        bool typing = line[^1].Span.End == offset && IsWord(line[^1]);
        int written = line.Count - 1 - (typing ? 1 : 0);

        // # の直後か、指令の名前を書きかけている。
        if (written == 0)
        {
            return CompletionPlace.DirectiveName;
        }

        // 指令の名前と、カーソルまでに書き終えた引数。
        string directive = line[1].Text;
        int arguments = written - 1;

        return directive switch
        {
            "pragma" when arguments == 0 => CompletionPlace.PragmaName,
            "pragma" when arguments == 1 && EntryPointPragmas.Contains(line[2].Text) => CompletionPlace.EntryPoint,
            "if" or "elif" => CompletionPlace.Condition,
            "ifdef" or "ifndef" when arguments == 0 => CompletionPlace.DefinedName,
            "undef" when arguments == 0 => CompletionPlace.MacroName,

            // 本体は HLSL のコードである。名前と仮引数は新しく付けるものなので出さない。
            "define" when arguments > 0 && !IsInParameters(line) => CompletionPlace.Code,
            _ => CompletionPlace.None,
        };
    }

    // 関数形式マクロの仮引数を書いているかを判定する。
    // line は# から、カーソルより前から始まるトークンまで。
    // 名前の直後の ( がまだ閉じていなければ true。
    private static bool IsInParameters(List<ShaderSyntaxToken> line)
    {
        // #define NAME( は、名前と ( の間に空白が無いときだけ仮引数になる。
        if (line.Count < 4
            || line[3].Kind != ShaderSyntaxKind.OpenParenToken
            || line[3].Span.Start != line[2].Span.End)
        {
            return false;
        }

        return !line.Skip(4).Any(t => t.Kind == ShaderSyntaxKind.CloseParenToken);
    }

    // 名前として書きかけうるトークンかを判定する。
    // 識別子かキーワードなら true。
    // #if の if は、識別子ではなくキーワードとして字句解析される。
    private static bool IsWord(ShaderSyntaxToken token)
        => token.Text.Length > 0 && (char.IsLetter(token.Text[0]) || token.Text[0] == '_');

    // カーソルが HLSL のコードの中にあるかを判定する。
    // offset はカーソルのオフセット。
    // HLSL 単体のファイルか、.shader の HLSL のブロックの中なら true。
    // .shader の ShaderLab の部分 (Properties や Tags) で HLSL の候補を出しても、書ける場所ではない。
    private static bool IsInHlsl(ShaderCompilation compilation, int offset)
    {
        if (compilation.GetUnity() is not { IsStandaloneHlsl: false })
        {
            return true;
        }

        foreach (SyntaxNode node in (compilation.Source.Root?.DescendantNodesAndSelf() ?? []))
        {
            if (node is ProgramBlockSyntax { Language: ProgramBlockLanguage.Hlsl } block
                && block.BodySpan.Start <= offset
                && offset <= block.BodySpan.End)
            {
                return true;
            }
        }

        return false;
    }

    // カーソルがコメントか文字列の中にあるかを判定する。
    // text はトークンを切り出したテキスト。
    // tokens は展開前のトークン。
    // offset はカーソルのオフセット。
    // 中にあれば true。
    private static bool IsInCommentOrString(SourceText text, ImmutableArray<ShaderSyntaxToken> tokens, int offset)
    {
        foreach (ShaderSyntaxToken token in tokens)
        {
            if (token.FullSpan.Start > offset)
            {
                break;
            }

            if (token.FullSpan.End < offset)
            {
                continue;
            }

            if (token.Kind == ShaderSyntaxKind.StringLiteralToken
                && token.Span.Start < offset
                && (offset < token.Span.End || !IsClosedString(token)))
            {
                return true;
            }

            foreach (ShaderSyntaxTrivia trivia in token.LeadingTrivia.Concat(token.TrailingTrivia))
            {
                // 行コメントは行の終わりまで続く。閉じたブロックコメントの直後は外である。
                bool inside = trivia.Kind switch
                {
                    ShaderSyntaxKind.SingleLineCommentTrivia => trivia.Span.Start < offset && offset <= trivia.Span.End,
                    ShaderSyntaxKind.MultiLineCommentTrivia => trivia.Span.Start < offset
                        && (offset < trivia.Span.End || !text.ToString(trivia.Span).EndsWith("*/", StringComparison.Ordinal)),
                    _ => false,
                };

                if (inside)
                {
                    return true;
                }
            }
        }

        return false;
    }

    // 文字列のトークンが閉じているかを判定する。
    // token は文字列のトークン。
    // 閉じていれば true。
    private static bool IsClosedString(ShaderSyntaxToken token)
        => token.Text.Length >= 2 && token.Text[^1] == '"';
}
