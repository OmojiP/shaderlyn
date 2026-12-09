using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Rules;

// トークンの位置から修正 (DiagnosticFix) を作り、指摘に添える。
// 書き手が書いたトークンにだけ修正を作る。マクロの展開から来たトークンは、位置がマクロの使用箇所か定義を指すので、そこを書き換えると別のコードが壊れる。
// 足りないトークン (ShaderSyntaxToken.IsMissing) は、位置が決まらない。
// 修正は指摘と同じファイルの中だけを書き換える。指摘がヘッダの中にあり、書き換える位置が別のファイルにある場合は、修正を添えない。
internal static class TokenFixes
{
    // 書き換えてよいトークンか。
    // token は調べるトークン。
    // 書き手が書いた、位置の決まるトークンなら true。
    public static bool CanEdit(ShaderSyntaxToken? token) => token is { IsMissing: false, IsFromMacroExpansion: false };

    // トークンの前に文字列を差し込む修正を作る。
    // token は差し込む位置のトークン。
    // text は差し込む文字列。
    // title は操作の名前。
    // 作った修正。トークンを書き換えられなければ null。
    public static TokenFix? InsertBefore(ShaderSyntaxToken? token, string text, string title)
        => CanEdit(token) ? new TokenFix(token!.Source, DiagnosticFix.Insert(title, token.Span.Start, text)) : null;

    // トークンの後ろに文字列を差し込む修正を作る。
    // token は差し込む位置のトークン。
    // text は差し込む文字列。
    // title は操作の名前。
    // 作った修正。トークンを書き換えられなければ null。
    public static TokenFix? InsertAfter(ShaderSyntaxToken? token, string text, string title)
        => CanEdit(token) ? new TokenFix(token!.Source, DiagnosticFix.Insert(title, token.Span.End, text)) : null;

    // トークンを文字列で置き換える修正を作る。
    // token は置き換えるトークン。
    // text は置き換える文字列。
    // title は操作の名前。
    // 作った修正。トークンを書き換えられなければ null。
    public static TokenFix? Replace(ShaderSyntaxToken? token, string text, string title)
        => CanEdit(token) ? new TokenFix(token!.Source, DiagnosticFix.Replace(title, token.Span, text)) : null;

    // 修正を指摘に添える。書き換える位置が指摘と別のファイルなら添えない。
    // diagnostic は指摘。
    // fix は修正。null なら何もしない。
    // 修正を添えた指摘。
    public static Diagnostic WithFix(this Diagnostic diagnostic, TokenFix? fix)
        => fix is { } f && ReferenceEquals(f.Source, diagnostic.Location.Source) ? diagnostic.WithFix(f.Fix) : diagnostic;
}

// トークンの位置から作った修正と、その位置のファイル。
// Source は書き換える位置のファイル。
// Fix は修正。
internal sealed record TokenFix(SourceText Source, DiagnosticFix Fix);
