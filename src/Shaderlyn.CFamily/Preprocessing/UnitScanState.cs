using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

/// <summary>単位 (文や宣言) の始まり方で決まる、単位の終わり方。</summary>
internal enum UnitKind
{
    /// <summary>まだ決まっていない。属性や修飾子だけを読んだところ。</summary>
    Undetermined,

    /// <summary><c>;</c> か、ブロックの閉じ括弧で終わる。</summary>
    Plain,

    /// <summary>閉じ括弧の後ろに <c>;</c> が続く (<c>struct</c>、<c>do … while</c>)。</summary>
    Terminated,

    /// <summary><c>:</c> で終わる (<c>case</c>、<c>default</c>)。</summary>
    Label,
}

/// <summary>コードを前から読んだときの、単位の途中かどうかの状態。</summary>
/// <param name="Brace">波括弧の深さ。</param>
/// <param name="Paren">丸括弧の深さ。</param>
/// <param name="Bracket">角括弧の深さ。</param>
/// <param name="IsInUnit">単位の途中か。</param>
/// <param name="Kind">単位の終わり方。</param>
/// <param name="IsValueBrace">いちばん外側の波括弧が、初期化子などの値の括弧か。</param>
/// <param name="ExpectsValue">直前のトークンの後ろの <c>{</c> が、値の括弧になるか。</param>
internal readonly record struct UnitScanState(
    int Brace,
    int Paren,
    int Bracket,
    bool IsInUnit,
    UnitKind Kind,
    bool IsValueBrace,
    bool ExpectsValue)
{
    /// <summary>単位の境目か。</summary>
    public bool IsAtBoundary => this == default;

    /// <summary>括弧の外か。</summary>
    private bool IsOutermost => Brace == 0 && Paren == 0 && Bracket == 0;

    /// <summary>トークンを 1 つ読む。</summary>
    /// <param name="token">読むトークン。</param>
    /// <returns>読んだ後の状態。</returns>
    public UnitScanState Read(ShaderSyntaxToken token)
    {
        UnitScanState next = this with { IsInUnit = true, ExpectsValue = false };

        switch (token.Kind)
        {
            case ShaderSyntaxKind.OpenParenToken:
                return next with { Paren = Paren + 1 };

            case ShaderSyntaxKind.CloseParenToken:
                return next with { Paren = Paren - 1 };

            case ShaderSyntaxKind.OpenBracketToken:
                return next with { Bracket = Bracket + 1 };

            case ShaderSyntaxKind.CloseBracketToken:
                return next with { Bracket = Bracket - 1 };

            case ShaderSyntaxKind.OpenBraceToken:
                return next with { Brace = Brace + 1, IsValueBrace = Brace == 0 ? ExpectsValue || Paren > 0 || Bracket > 0 : IsValueBrace };

            case ShaderSyntaxKind.CloseBraceToken:
                next = next with { Brace = Brace - 1 };
                return next.IsOutermost && !IsValueBrace && Kind != UnitKind.Terminated ? default : next with { IsValueBrace = next.Brace != 0 && IsValueBrace };

            case ShaderSyntaxKind.SemicolonToken when IsOutermost:
                return default;

            case ShaderSyntaxKind.ColonToken when IsOutermost && Kind == UnitKind.Label:
                return default;

            case ShaderSyntaxKind.EqualsToken when IsOutermost:
                return next with { ExpectsValue = true };

            case ShaderSyntaxKind.IdentifierToken when IsOutermost:
                return next with { Kind = Kind == UnitKind.Undetermined ? KindOf(token.Text) : Kind, ExpectsValue = token.TextIs("return") };

            default:
                return next;
        }
    }

    private static UnitKind KindOf(string keyword) => keyword switch
    {
        "static" or "const" or "inline" or "export" or "extern" or "volatile" or "precise" or "groupshared" or "row_major" or "column_major" => UnitKind.Undetermined,
        "struct" or "class" or "interface" or "enum" or "union" or "typedef" or "do" => UnitKind.Terminated,
        "uniform" or "in" or "out" or "buffer" or "layout" => UnitKind.Terminated,
        "case" or "default" => UnitKind.Label,
        _ => UnitKind.Plain,
    };
}
