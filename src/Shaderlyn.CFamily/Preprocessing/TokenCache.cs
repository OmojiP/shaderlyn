using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Text;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>同じソーステキストインスタンスの字句解析結果を、複数の Pass や解析間で再利用する。</summary>
/// <remarks>
/// Pass ごとにマスクしたテキストは同じパスと長さでも内容が異なるため、ソーステキストの参照をキーにする。
/// ヘッダのテキストは解決器が保持する。マスクした一時テキストを解放できるよう、キーは弱参照で保持する。
/// </remarks>
public sealed class TokenCache
{
    /// <summary>ソーステキストごとの字句解析の結果。値は <see cref="Lazy{T}"/> で包む。</summary>
    /// <remarks>
    /// <c>ConditionalWeakTable.GetValue</c> は、複数のスレッドが同じキーを同時に初めて引くと、値を作る処理を全員が実行する
    /// (表に残るのは 1 つだけ)。ファイルを並列に解析すると、同じヘッダを取り込む解析が同時に始まり、同じ字句解析を重ねていた。
    /// <c>Lazy</c> で包むと、表に残った 1 つの <c>Lazy</c> だけが評価され、ほかのスレッドはその結果を待つ。
    /// </remarks>
    private readonly ConditionalWeakTable<SourceText, Lazy<Entry>> _entries = [];

    /// <summary>字句解析の結果 1 件分。</summary>
    /// <param name="Tokens">トークン列。</param>
    /// <param name="Diagnostics">字句解析が検出した問題。</param>
    /// <remarks>弱参照の表は参照型しか値にできないため、構造体ではなくクラスにしている。</remarks>
    private sealed record Entry(
        ImmutableArray<ShaderSyntaxToken> Tokens,
        ImmutableArray<ShaderLexer.LexerDiagnostic> Diagnostics);

    /// <summary>ソーステキストのトークン列を取得する。未解析であればここで字句解析する。</summary>
    /// <param name="text">対象のソーステキスト。</param>
    /// <param name="diagnostics">字句解析が検出した問題。</param>
    /// <returns>トークン列。</returns>
    public ImmutableArray<ShaderSyntaxToken> GetOrLex(
        SourceText text,
        out ImmutableArray<ShaderLexer.LexerDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(text);

        Entry entry = _entries.GetValue(text, static source => new Lazy<Entry>(
            () =>
            {
                ShaderLexer lexer = new(source);
                ImmutableArray<ShaderSyntaxToken> tokens = lexer.Lex(out ImmutableArray<ShaderLexer.LexerDiagnostic> lexed);
                return new Entry(tokens, lexed);
            },
            LazyThreadSafetyMode.ExecutionAndPublication)).Value;

        diagnostics = entry.Diagnostics;
        return entry.Tokens;
    }
}
