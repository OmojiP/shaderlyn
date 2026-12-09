using System.Collections.Immutable;
using Shaderlyn.CFamily;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

// トークンソースのスタック。取り込んだファイルと展開中のマクロを積み、読み終えたら外側へ戻る。
internal sealed partial class ShaderPreprocessor
{
    // --------------------------------------------------------------------
    // トークンソースのスタック
    // --------------------------------------------------------------------

    // トークンの供給元。ファイルの内容かマクロの展開結果を表す。
    // Tokens は供給するトークン。
    // IsFile はファイル由来かどうか。指令を解釈してよいのはファイル由来のみ。
    // MacroName はマクロ展開の場合、その名前。再帰展開の抑止に使う。
    // IncludePath はファイル由来の場合、そのパス。循環 include の検出に使う。
    private sealed record TokenSource(
        ImmutableArray<ShaderSyntaxToken> Tokens,
        bool IsFile,
        string? MacroName,
        string? IncludePath)
    {
        // 次に読むトークンの位置。
        public int Index { get; set; }

        // 条件を単位の外へ巻き上げて並べ替えたトークンか (TryRewriteEnclosingUnit)。読み終えたら、元のファイルの位置へ文の始まりの目印を戻す。
        public bool IsRewrittenUnit { get; init; }

        // すべて読み終えたかどうか。
        public bool IsExhausted => Index >= Tokens.Length;
    }

    private TokenSource CurrentSource => _sources[^1];

    // ファイルをトークン列に分解してスタックへ積む。
    // includePath は循環検出に使うパス。最上位ファイルでは null。
    private void PushFileSource(SourceText text, string? includePath = null)
    {
        ImmutableArray<ShaderSyntaxToken> tokens;
        ImmutableArray<ShaderLexer.LexerDiagnostic> lexerDiagnostics;

        if (_options.TokenCache is { } cache && _options.CommentLineContinuation && _options.ReportsUnterminatedComment && !_options.NestedBlockComments)
        {
            tokens = cache.GetOrLex(text, out lexerDiagnostics);
        }
        else
        {
            ShaderLexer lexer = new(text)
            {
                CommentLineContinuation = _options.CommentLineContinuation,
                ReportsUnterminatedComment = _options.ReportsUnterminatedComment,
                NestedBlockComments = _options.NestedBlockComments,
            };
            tokens = lexer.Lex(out lexerDiagnostics);
        }

        foreach (ShaderLexer.LexerDiagnostic diagnostic in lexerDiagnostics)
        {
            Report(ShaderDescriptors.SyntaxError, Location.Create(text, diagnostic.Span), diagnostic.Message);
        }

        // 終端トークンは取り除く。取り込んだファイルの終端で全体が終わってはならない。
        ImmutableArray<ShaderSyntaxToken> body = tokens.Length > 0 && tokens[^1].Kind == ShaderSyntaxKind.EndOfFileToken
            ? tokens.RemoveAt(tokens.Length - 1)
            : tokens;

        TokenSource source = new(body, IsFile: true, MacroName: null, IncludePath: includePath);
        _sources.Add(source);

        // ファイルは文の切れ目から始まる。目印を置かないと、ファイルの最初の文 (先頭の関数) を複製できない。
        if (IsHoistingEnabled && _unitParenDepth == 0 && _unitBracketDepth == 0 && _unitInitializerDepth == 0)
        {
            _unitAnchor = (source, 0, _output.Count);
            PlaceRewriteAnchor(_unitAnchor);
        }

        if (includePath is not null)
        {
            _activeIncludePaths.Add(includePath);
        }
    }

    // マクロの展開結果をスタックへ積む。
    // tokens は展開結果のトークン。
    // macroName は展開したマクロの名前。
    private void PushExpansionSource(ImmutableArray<ShaderSyntaxToken> tokens, string macroName)
        => _sources.Add(new TokenSource(tokens, IsFile: false, MacroName: macroName, IncludePath: null));

    // 次のトークンを取り出さずに見る。読み終えたソースは取り除く。
    // 次のトークン。すべて読み終えた場合は null。
    private ShaderSyntaxToken? PeekToken()
    {
        while (_sources.Count > 0)
        {
            TokenSource source = CurrentSource;
            if (!source.IsExhausted)
            {
                return source.Tokens[source.Index];
            }

            PopSource();
        }

        return null;
    }

    // 現在のソース内に限って次のトークンを見る。ソースの取り除きは行わない。
    // 次のトークン。現在のソースを読み終えている場合は null。
    // 指令の処理では PeekToken ではなくこちらを使わなければならない。指令の行がファイルをまたぐことは無いので、境界で止まるのが正しい。
    // さらに重要な理由がある。PeekToken は読み終えたソースを取り除くため、#include の行を読み終えた時点で include 元のファイルがスタックから消えてしまう。
    // すると取り込み先を積む前に include 元が「処理中」でなくなり、循環 include の検出が働かず無限ループになる。
    private ShaderSyntaxToken? PeekInCurrentSource()
    {
        if (_sources.Count == 0)
        {
            return null;
        }

        TokenSource source = CurrentSource;
        return source.IsExhausted ? null : source.Tokens[source.Index];
    }

    // 次のトークンを取り出す。
    // 取り出したトークン。すべて読み終えた場合は終端トークン。
    private ShaderSyntaxToken TakeToken()
    {
        ShaderSyntaxToken? token = PeekToken();
        if (token is null)
        {
            return CreateSyntheticToken(ShaderSyntaxKind.EndOfFileToken, string.Empty);
        }

        CurrentSource.Index++;
        return token;
    }

    // 読み終えたソースをスタックから取り除く。
    private void PopSource()
    {
        TokenSource source = CurrentSource;
        _sources.RemoveAt(_sources.Count - 1);

        if (source.IncludePath is not null)
        {
            _activeIncludePaths.Remove(source.IncludePath);
            EndRecording(source.IncludePath);
            MoveUnitAnchorPastInclude();
        }
        else if (source.IsRewrittenUnit)
        {
            MoveUnitAnchorPastInclude();
        }
    }

    // 指定したマクロが現在展開中かどうかを判定する。
    // name はマクロ名。
    // 展開中の場合は true。
    // 展開中のマクロを再度展開しないことで、直接・間接の再帰を止める。C 標準の hide set ほど厳密ではないが、無限展開を確実に防げる。
    private bool IsMacroBeingExpanded(string name)
        => _sources.Any(source => source.MacroName is not null && string.Equals(source.MacroName, name, StringComparison.Ordinal));
}
