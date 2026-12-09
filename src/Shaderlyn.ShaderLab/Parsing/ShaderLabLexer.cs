using System.Collections.Immutable;
using Shaderlyn.Core.Text;
using Shaderlyn.ShaderLab.Syntax;

namespace Shaderlyn.ShaderLab.Parsing;

// ShaderLab のソーステキストをトークン列へ分解する。
// 字句解析は決して例外を投げない。未知の文字は SyntaxKind.BadToken として 1 文字ずつ返し、閉じられていない文字列やコメントはファイル末尾までを 1 つのトークンとして返す。
// 壊れた入力に対しても必ずトークン列が最後まで生成されることを保証しており、これがパーサの「例外を投げない」という性質の土台になっている。
// 生成されるトークンの SyntaxToken.FullSpan は隙間なく連結し、全体でファイル全体を覆う。この性質はラウンドトリップテストで検証している。
internal sealed class ShaderLabLexer
{
    private readonly SourceText _text;
    private readonly List<LexerDiagnostic> _diagnostics = [];

    // trivia を集める作業用の Builder。トークンごとに作らず使い回す (LexTrivia は入れ子に呼ばれない)。
    private readonly ImmutableArray<SyntaxTrivia>.Builder _trivia = ImmutableArray.CreateBuilder<SyntaxTrivia>();

    private int _position;

    // まだ最初のトークンを読んでいないか (ファイルの先頭の trivia を読んでいるか)。
    private bool _beforeFirstToken = true;

    // 字句解析ツールを生成する。
    // text は解析対象のソーステキスト。
    public ShaderLabLexer(SourceText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _text = text;
    }

    // 字句解析の過程で検出した問題。
    // Span は問題のある範囲。
    // Message は問題の内容。
    public readonly record struct LexerDiagnostic(TextSpan Span, string Message);

    // ソーステキスト全体をトークン列へ分解する。
    // diagnostics は字句解析の過程で検出した問題。
    // トークンの列。末尾には必ず SyntaxKind.EndOfFileToken が 1 つ含まれる。
    public ImmutableArray<SyntaxToken> Lex(out ImmutableArray<LexerDiagnostic> diagnostics)
    {
        ImmutableArray<SyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<SyntaxToken>();

        while (true)
        {
            SyntaxToken token = LexToken();
            tokens.Add(token);

            if (token.Kind == SyntaxKind.EndOfFileToken)
            {
                break;
            }
        }

        diagnostics = [.. _diagnostics];
        return tokens.ToImmutable();
    }

    // 空白として読み飛ばす文字か。
    // c は文字。
    // 空白なら true。
    // ファイルの先頭 (最初のトークンより前) だけ、Unity に合わせて読み方を変える (Unity 6.6 で確かめた)。
    // 重なった BOM (U+FEFF) は空白として読む。Unity は BOM が 2 つ重なっていても読める(1 つ目は読み込みで取り除いている。重なっていることは UN0002 で伝える)。
    // ノーブレークスペース (U+00A0) は空白として読まない。.NET では空白だが、Unity は「expecting TOK_SHADER」の構文エラーにする。
    private bool IsWhiteSpaceTrivia(char c)
        => _beforeFirstToken
            ? c == '﻿' || (char.IsWhiteSpace(c) && c != ' ')
            : char.IsWhiteSpace(c);

    // 先行 trivia、トークン本体、後続 trivia をこの順に読んで 1 つのトークンを組み立てる。
    // 読み取ったトークン。
    private SyntaxToken LexToken()
    {
        ImmutableArray<SyntaxTrivia> leading = LexTrivia(isTrailing: false);
        _beforeFirstToken = false;

        int start = _position;
        (SyntaxKind kind, string? valueText) = LexTokenCore();
        TextSpan span = TextSpan.FromBounds(start, _position);
        string text = _text.ToString(span);

        ImmutableArray<SyntaxTrivia> trailing = kind == SyntaxKind.EndOfFileToken
            ? []
            : LexTrivia(isTrailing: true);

        return new SyntaxToken(kind, span, text, leading, trailing, valueText);
    }

    // 空白・改行・コメントを読み進める。
    // isTrailing は後続 trivia として読んでいるかどうか。後続の場合は改行を 1 つ読んだ時点で打ち切る。
    // 読み取った trivia の列。
    // 後続 trivia を改行までで打ち切るのは Roslyn と同じ帰属規則である。これにより行末コメントは直前のトークンに付き、次の行の先頭にあるコメントは次のトークンに付く。
    // 抑制コメントを「どの行に対する指示か」で解釈するために必要な区別である。
    private ImmutableArray<SyntaxTrivia> LexTrivia(bool isTrailing)
    {
        ImmutableArray<SyntaxTrivia>.Builder trivia = _trivia;
        trivia.Clear();

        while (_position < _text.Length)
        {
            char current = _text[_position];

            if (current is '\r' or '\n')
            {
                int start = _position;
                if (current == '\r' && Peek(1) == '\n')
                {
                    _position++;
                }

                _position++;
                trivia.Add(new SyntaxTrivia(SyntaxKind.EndOfLineTrivia, TextSpan.FromBounds(start, _position)));

                if (isTrailing)
                {
                    break;
                }
            }
            else if (IsWhiteSpaceTrivia(current))
            {
                int start = _position;
                while (_position < _text.Length && IsWhiteSpaceTrivia(_text[_position]) && _text[_position] is not ('\r' or '\n'))
                {
                    _position++;
                }

                trivia.Add(new SyntaxTrivia(SyntaxKind.WhitespaceTrivia, TextSpan.FromBounds(start, _position)));
            }
            else if (current == '/' && Peek(1) == '/')
            {
                int start = _position;
                while (_position < _text.Length && _text[_position] is not ('\r' or '\n'))
                {
                    _position++;
                }

                trivia.Add(new SyntaxTrivia(SyntaxKind.SingleLineCommentTrivia, TextSpan.FromBounds(start, _position)));
            }
            else if (current == '/' && Peek(1) == '*')
            {
                trivia.Add(LexMultiLineComment());
            }
            else
            {
                break;
            }
        }

        return trivia.ToImmutable();
    }

    // 複数行コメントを読み進める。
    // 読み取った trivia。
    // 閉じられていない場合はファイル末尾までをコメントとみなし、診断を 1 件出す。例外にせず読み進めるのは、閉じ忘れの 1 か所で解析が止まるとファイル内の他の問題が一切報告されなくなるためである。
    private SyntaxTrivia LexMultiLineComment()
    {
        int start = _position;
        _position += 2;

        while (_position < _text.Length)
        {
            if (_text[_position] == '*' && Peek(1) == '/')
            {
                _position += 2;
                return new SyntaxTrivia(SyntaxKind.MultiLineCommentTrivia, TextSpan.FromBounds(start, _position));
            }

            _position++;
        }

        _diagnostics.Add(new LexerDiagnostic(
            TextSpan.FromBounds(start, Math.Min(start + 2, _text.Length)),
            "複数行コメントが '*/' で閉じられていません。"));

        return new SyntaxTrivia(SyntaxKind.MultiLineCommentTrivia, TextSpan.FromBounds(start, _position));
    }

    // トークン本体を 1 つ読み進める。
    // 読み取ったトークンの種別と、文字列リテラルの場合はその値。
    private (SyntaxKind Kind, string? ValueText) LexTokenCore()
    {
        if (_position >= _text.Length)
        {
            return (SyntaxKind.EndOfFileToken, null);
        }

        char current = _text[_position];

        switch (current)
        {
            case '{': _position++; return (SyntaxKind.OpenBraceToken, null);
            case '}': _position++; return (SyntaxKind.CloseBraceToken, null);
            case '(': _position++; return (SyntaxKind.OpenParenToken, null);
            case ')': _position++; return (SyntaxKind.CloseParenToken, null);
            case '[': _position++; return (SyntaxKind.OpenBracketToken, null);
            case ']': _position++; return (SyntaxKind.CloseBracketToken, null);
            case ',': _position++; return (SyntaxKind.CommaToken, null);
            case '=': _position++; return (SyntaxKind.EqualsToken, null);
            case '"': return LexStringLiteral();
        }

        if (char.IsDigit(current) || (current is '-' or '+' or '.' && char.IsDigit(Peek(1))))
        {
            return LexNumericLiteral();
        }

        if (IsIdentifierStart(current))
        {
            return LexIdentifierOrProgramBlock();
        }

        // ドットは属性の引数に現れる修飾名で使う (例: [Enum(UnityEngine.Rendering.CullMode)])。
        // 数値の判定より後に置くこと。先に判定すると .5 のような小数が
        // ドットと数値に分割されてしまう。
        if (current == '.')
        {
            _position++;
            return (SyntaxKind.DotToken, null);
        }

        // どの規則にも当てはまらない文字は 1 文字ずつ不正トークンとして返す。
        // まとめて読み飛ばさないのは、後続に正しい構文が続いている場合に
        // そこから解析を再開できるようにするためである。
        _position++;
        return (SyntaxKind.BadToken, null);
    }

    // 二重引用符で囲まれた文字列を読み進める。
    // トークンの種別と、引用符を外した値。
    // ShaderLab の文字列にエスケープシーケンスは無い。シェーダー名・表示名・タグの値のいずれも、引用符で囲んだ生の文字列である。改行をまたぐこともできないため、改行に達した時点で閉じ忘れとみなす。
    private (SyntaxKind Kind, string? ValueText) LexStringLiteral()
    {
        int start = _position;
        _position++;

        while (_position < _text.Length && _text[_position] != '"' && _text[_position] is not ('\r' or '\n'))
        {
            _position++;
        }

        if (_position >= _text.Length || _text[_position] is '\r' or '\n')
        {
            _diagnostics.Add(new LexerDiagnostic(
                TextSpan.FromBounds(start, _position),
                "文字列が '\"' で閉じられていません。"));

            return (SyntaxKind.StringLiteralToken, _text.ToString(TextSpan.FromBounds(start + 1, _position)));
        }

        _position++;
        return (SyntaxKind.StringLiteralToken, _text.ToString(TextSpan.FromBounds(start + 1, _position - 1)));
    }

    // 数値、または数字で始まる識別子を読み進める。
    // トークンの種別。
    // 符号・小数点・指数表記を受け付ける。値の妥当性 (範囲や桁数) は検査しない。数値として解釈できるかどうかは、その値が何を表すかを知っている構文解析側で判断する。
    // ShaderLab には数字で始まる識別子がある。
    // プロパティの型名 2D / 3D / 2DArray がそれで、これらを数値と識別子に分割してしまうと、テクスチャプロパティを持つほぼすべてのシェーダーが構文エラーになる。
    // そのため数字の並びの直後に英字が続く場合は、全体を識別子として読み直す。
    // 指数表記との区別は「e の後ろに (符号付きの) 数字が続くか」で行う。1e-5 は数値、2D は識別子になる。符号が付いている場合 (-1 など) は識別子になりえないため、この読み直しは行わない。
    private (SyntaxKind Kind, string? ValueText) LexNumericLiteral()
    {
        bool hasSign = _text[_position] is '-' or '+';
        if (hasSign)
        {
            _position++;
        }

        while (_position < _text.Length && (char.IsDigit(_text[_position]) || _text[_position] == '.'))
        {
            _position++;
        }

        // 指数表記 (1e-5 など)。Range の既定値などで現れうる。
        if (_position < _text.Length && (_text[_position] is 'e' or 'E'))
        {
            int savedPosition = _position;
            _position++;

            if (_position < _text.Length && _text[_position] is '-' or '+')
            {
                _position++;
            }

            if (_position < _text.Length && char.IsDigit(_text[_position]))
            {
                while (_position < _text.Length && char.IsDigit(_text[_position]))
                {
                    _position++;
                }

                return (SyntaxKind.NumericLiteralToken, null);
            }

            // 'e' の後ろが数字でなければ指数表記ではない。位置を戻して識別子として読み直す。
            _position = savedPosition;
        }

        if (!hasSign && _position < _text.Length && IsIdentifierStart(_text[_position]))
        {
            while (_position < _text.Length && IsIdentifierPart(_text[_position]))
            {
                _position++;
            }

            return (SyntaxKind.IdentifierToken, null);
        }

        return (SyntaxKind.NumericLiteralToken, null);
    }

    // 識別子を読み進める。埋め込みコードブロックの開始キーワードだった場合はブロック全体を読む。
    // トークンの種別。
    private (SyntaxKind Kind, string? ValueText) LexIdentifierOrProgramBlock()
    {
        int start = _position;

        while (_position < _text.Length && IsIdentifierPart(_text[_position]))
        {
            _position++;
        }

        ReadOnlySpan<char> identifier = _text.AsSpan(TextSpan.FromBounds(start, _position));

        if (ProgramBlockDelimiters.TryGetByStartKeyword(identifier, out ProgramBlockDelimiter delimiter))
        {
            ConsumeProgramBlockBody(start, delimiter.StartKeyword, delimiter.EndKeyword);
            return (SyntaxKind.ProgramBlockToken, null);
        }

        return (SyntaxKind.IdentifierToken, null);
    }

    // 埋め込みコードブロックの中身を、対応する終了キーワードまで読み飛ばす。
    // blockStart はブロック開始位置 (開始キーワードの先頭)。
    // startKeyword は開始キーワード。診断メッセージに使う。
    // endKeyword は対応する終了キーワード。
    // 中身は HLSL / Cg / GLSL であり ShaderLab の字句規則が通用しないため、終了キーワードの探索だけを行う。
    // 終了キーワードは識別子として独立している場合のみ一致とみなす。単純な部分文字列検索にすると MY_ENDCG のような識別子の一部に反応してブロックが途中で切れてしまう。
    // コメントと文字列の中は探索対象から外す。
    // // ENDCG と書かれたコメントで終端したと誤判定すると、そこから先の HLSL コードが ShaderLab として解釈され、実際には正しいファイルに対して大量の誤ったエラーが出る。
    // リンタとして、正しいコードを誤りと報告することは最も避けるべき失敗である。
    private void ConsumeProgramBlockBody(int blockStart, string startKeyword, string endKeyword)
    {
        while (_position < _text.Length)
        {
            char current = _text[_position];

            if (current == '/' && Peek(1) == '/')
            {
                while (_position < _text.Length && _text[_position] is not ('\r' or '\n'))
                {
                    _position++;
                }

                continue;
            }

            if (current == '/' && Peek(1) == '*')
            {
                _position += 2;
                while (_position < _text.Length && !(_text[_position] == '*' && Peek(1) == '/'))
                {
                    _position++;
                }

                _position = Math.Min(_position + 2, _text.Length);
                continue;
            }

            if (current is '"' or '\'')
            {
                SkipProgramBlockStringLiteral(current);
                continue;
            }

            if (!IsIdentifierStart(current))
            {
                _position++;
                continue;
            }

            int wordStart = _position;
            while (_position < _text.Length && IsIdentifierPart(_text[_position]))
            {
                _position++;
            }

            if (_text.AsSpan(TextSpan.FromBounds(wordStart, _position)).Equals(endKeyword, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        _diagnostics.Add(new LexerDiagnostic(
            TextSpan.FromBounds(blockStart, Math.Min(blockStart + startKeyword.Length, _text.Length)),
            $"'{startKeyword}' に対応する '{endKeyword}' が見つかりません。"));
    }

    // 埋め込みコードブロック内の文字列リテラルを読み飛ばす。
    // quote は文字列を囲む引用符。
    // HLSL の #include "..." や文字列を、終了キーワードの探索対象から外すために使う。バックスラッシュによるエスケープを解釈する点が ShaderLab の文字列と異なる。
    // 行をまたいだ時点で打ち切るのは、閉じ忘れがあった場合にファイル末尾まで読み飛ばしてブロック全体を失うのを避けるためである。
    private void SkipProgramBlockStringLiteral(char quote)
    {
        _position++;

        while (_position < _text.Length && _text[_position] is not ('\r' or '\n'))
        {
            if (_text[_position] == '\\')
            {
                _position = Math.Min(_position + 2, _text.Length);
                continue;
            }

            if (_text[_position] == quote)
            {
                _position++;
                return;
            }

            _position++;
        }
    }

    // 指定した相対位置の文字を取得する。範囲外の場合は終端文字を返す。
    // offset は現在位置からの相対オフセット。
    // その位置の文字。範囲外の場合は '\0'。
    private char Peek(int offset)
    {
        int index = _position + offset;
        return index < _text.Length ? _text[index] : '\0';
    }

    // 識別子の先頭に使える文字かを判定する。
    // c は判定する文字。
    // 使える場合は true。
    private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_';

    // 識別子の 2 文字目以降に使える文字かを判定する。
    // c は判定する文字。
    // 使える場合は true。
    private static bool IsIdentifierPart(char c) => char.IsLetterOrDigit(c) || c == '_';
}
