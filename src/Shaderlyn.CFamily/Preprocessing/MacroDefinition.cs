using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary><c>#define</c> で定義されたマクロ。</summary>
/// <remarks>
/// <para>
/// Unity のシェーダーライブラリは関数形式マクロに強く依存している。
/// <c>TEXTURE2D(_MainTex)</c> や <c>UNITY_SETUP_INSTANCE_ID(input)</c> は
/// 展開しなければ構文として成立せず、マクロ展開なしでは
/// 実用的な URP シェーダーを 1 つも解析できない。
/// </para>
/// </remarks>
public sealed class MacroDefinition
{
    /// <summary>可変長引数マクロの引数を受け取る特別な名前。</summary>
    public const string VariadicArgumentName = "__VA_ARGS__";

    /// <summary>マクロ定義を生成する。</summary>
    /// <param name="name">マクロ名。</param>
    /// <param name="nameToken">マクロ名のトークン。診断の位置に使う。</param>
    /// <param name="isFunctionLike">関数形式マクロかどうか。</param>
    /// <param name="parameters">仮引数名。関数形式でない場合は空。</param>
    /// <param name="isVariadic">可変長引数を取るかどうか。</param>
    /// <param name="body">置換される本体のトークン列。</param>
    public MacroDefinition(
        string name,
        ShaderSyntaxToken nameToken,
        bool isFunctionLike,
        ImmutableArray<string> parameters,
        bool isVariadic,
        ImmutableArray<ShaderSyntaxToken> body)
    {
        Name = name;
        NameToken = nameToken;
        IsFunctionLike = isFunctionLike;
        Parameters = parameters.IsDefault ? [] : parameters;
        IsVariadic = isVariadic;
        Body = body.IsDefault ? [] : body;
    }

    /// <summary>展開したコードを、呼び出し位置に書かれたものとして報告するか (<see cref="PreprocessorOptions.CallSiteMacros"/>)。</summary>
    internal bool IsCallSiteText { get; init; }

    /// <summary>マクロ名。</summary>
    public string Name { get; }

    /// <summary>マクロ名のトークン。</summary>
    public ShaderSyntaxToken NameToken { get; }

    /// <summary>関数形式マクロかどうか。</summary>
    /// <remarks>
    /// <c>#define A(x) ...</c> は関数形式、<c>#define A (x)</c> はオブジェクト形式である。
    /// マクロ名の直後に空白を挟まず開き括弧が来るかどうかで決まり、この区別を誤ると本体がまったく別のものになる。
    /// </remarks>
    public bool IsFunctionLike { get; }

    /// <summary>仮引数名。</summary>
    public ImmutableArray<string> Parameters { get; }

    /// <summary>可変長引数を取るかどうか。</summary>
    public bool IsVariadic { get; }

    /// <summary>置換される本体のトークン列。</summary>
    public ImmutableArray<ShaderSyntaxToken> Body { get; }

    /// <summary><c>#define</c> の行をマクロ定義として読む。</summary>
    /// <param name="line">指令名より後ろのトークン。先頭はマクロ名。</param>
    /// <param name="report">書き方の誤りの報告先。報告しない場合は <see langword="null"/>。</param>
    /// <param name="variadicError">可変長の仮引数を使用できない場合に報告する文。</param>
    /// <returns>読み取った定義。</returns>
    /// <remarks>マクロ名の直後に空白を挟まず開き括弧が続く場合だけ、関数形式になる。<c>#define A (x) x</c> の本体は <c>(x) x</c> である。</remarks>
    internal static MacroDefinition Parse(ImmutableArray<ShaderSyntaxToken> line, Action<ShaderSyntaxToken, string>? report = null, string? variadicError = null)
    {
        ShaderSyntaxToken nameToken = line[0];
        int index = 1;

        bool isFunctionLike = index < line.Length
            && line[index].Kind == ShaderSyntaxKind.OpenParenToken
            && ReferenceEquals(nameToken.Source, line[index].Source)
            && nameToken.Span.End == line[index].Span.Start;

        ImmutableArray<string>.Builder parameters = ImmutableArray.CreateBuilder<string>();
        bool isVariadic = false;

        if (isFunctionLike)
        {
            index++;

            while (index < line.Length && line[index].Kind != ShaderSyntaxKind.CloseParenToken)
            {
                if (line[index].Kind == ShaderSyntaxKind.CommaToken)
                {
                    // 名前と名前の間のカンマだけを許す。
                    if (report is not null
                        && (line[index - 1].Kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.CommaToken
                            || (index + 1 < line.Length && line[index + 1].Kind == ShaderSyntaxKind.CloseParenToken)))
                    {
                        report(line[index], "マクロの仮引数の名前が必要です。");
                    }

                    index++;
                    continue;
                }

                if (line[index].Kind == ShaderSyntaxKind.DotToken)
                {
                    if (variadicError is not null)
                    {
                        report?.Invoke(line[index], variadicError);
                        variadicError = null;
                    }

                    // 可変長引数の "..." は 3 つのドットとして字句解析される。
                    while (index < line.Length && line[index].Kind == ShaderSyntaxKind.DotToken)
                    {
                        index++;
                    }

                    isVariadic = true;
                    continue;
                }

                if (line[index].Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    // 同じ名前の仮引数が 2 つあると、どちらに置き換えるか決まらない。
                    if (report is not null && parameters.Contains(line[index].Text, StringComparer.Ordinal))
                    {
                        report(line[index], $"マクロ '{nameToken.Text}' の仮引数 '{line[index].Text}' が重複しています。");
                    }

                    parameters.Add(line[index].Text);
                    index++;
                    continue;
                }

                if (report is not null)
                {
                    report(line[index], $"マクロの仮引数として解釈できません: '{line[index].Text}'");
                }

                index++;
            }

            if (index < line.Length)
            {
                index++;
            }
            else if (report is not null)
            {
                report(nameToken, "マクロの仮引数の括弧が閉じられていません。");
            }
        }

        return new MacroDefinition(
            nameToken.Text,
            nameToken,
            isFunctionLike,
            parameters.ToImmutable(),
            isVariadic,
            [.. line.Skip(index)]);
    }

    /// <summary>宣言されたシンボルそのもの (有効なキーワードの <c>1</c> や、値を持つシンボルの値) を表す定義か。</summary>
    internal bool IsSymbolValue { get; init; }

    private ulong _contentHash;

    /// <summary>仮引数と本体の文字列のハッシュ。書かれた位置や空白の違いは含まない。</summary>
    internal ulong ContentHash
    {
        get
        {
            if (_contentHash != 0)
            {
                return _contentHash;
            }

            ulong hash = 14695981039346656037;
            Fold(ref hash, IsFunctionLike ? "()" : ".");
            Fold(ref hash, IsVariadic ? "..." : ".");

            foreach (string parameter in Parameters)
            {
                Fold(ref hash, parameter);
            }

            // 仮引数と本体の境目を区別する。
            Fold(ref hash, string.Empty);

            foreach (ShaderSyntaxToken token in Body)
            {
                Fold(ref hash, token.Text);
            }

            // 0 は「まだ求めていない」に使用する。
            return _contentHash = hash | 1UL;
        }
    }

    /// <summary>2 つの定義の仮引数と本体が同じかを判定する。</summary>
    /// <param name="left">一方の定義。定義されていなければ <see langword="null"/>。</param>
    /// <param name="right">もう一方の定義。</param>
    /// <returns>どちらも定義されていないか、同じ内容なら <see langword="true"/>。</returns>
    internal static bool HasSameContent(MacroDefinition? left, MacroDefinition? right)
        => ReferenceEquals(left, right) || (left is not null && right is not null && left.ContentHash == right.ContentHash);

    /// <summary>2 つの定義の中身が同じかを、トークンの文字列で判定する。</summary>
    /// <param name="left">一方の定義。</param>
    /// <param name="right">もう一方の定義。</param>
    /// <param name="spacing">トークンの間の空白の有無も比較するか (GLSL)。</param>
    /// <returns>同じなら <see langword="true"/>。</returns>
    internal static bool HasSameBody(MacroDefinition left, MacroDefinition right, bool spacing)
    {
        return HasSameContent(left, right) && (!spacing || Spaces(left).SequenceEqual(Spaces(right)));

        static IEnumerable<bool> Spaces(MacroDefinition macro)
            => macro.Body.Skip(1).Select((token, i) => token.Span.Start > macro.Body[i].Span.End);
    }

    /// <summary>文字列を FNV-1a で畳み込む。文字列の境目も区別する。</summary>
    internal static void Fold(ref ulong hash, string text)
    {
        const ulong Prime = 1099511628211;

        foreach (char c in text)
        {
            hash = (hash ^ c) * Prime;
        }

        hash = (hash ^ 0xFF) * Prime;
    }

    /// <summary>指定した実引数の個数を受け付けられるかを判定する。</summary>
    /// <param name="argumentCount">実引数の個数。</param>
    /// <returns>受け付けられる場合は <see langword="true"/>。</returns>
    /// <remarks>
    /// 可変長引数マクロは、名前付き引数の個数以上であれば受け付ける。引数を 1 つも取らないマクロに空の実引数 1 つを渡す形(<c>FOO()</c>) も許容する必要がある。
    /// C の規則で空の実引数は妥当なためである。
    /// </remarks>
    public bool AcceptsArgumentCount(int argumentCount)
    {
        if (IsVariadic)
        {
            return argumentCount >= Parameters.Length;
        }

        if (Parameters.Length == 0)
        {
            return argumentCount <= 1;
        }

        return argumentCount == Parameters.Length;
    }
}
