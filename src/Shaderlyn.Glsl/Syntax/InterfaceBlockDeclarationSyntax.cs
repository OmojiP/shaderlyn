using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Glsl.Syntax;

// GLSL のインスタンスの名前を持たないインターフェースブロック (layout(std140) uniform UBO { mat4 m; };)。
// modifiers は修飾子 (layout(...) と記憶域の修飾子)。
// nameToken はブロックの名前。
// members はメンバーの宣言。
// メンバーは、そのまま外側の名前になる (m と書いて使う)。HLSL の cbuffer と同じである。
// インスタンスの名前を持つブロック (uniform UBO { mat4 m; } ubo;) は、構造体の宣言 (StructDeclarationSyntax) として読む。
internal sealed class InterfaceBlockDeclarationSyntax(
    ImmutableArray<ShaderSyntaxToken> modifiers,
    ShaderSyntaxToken nameToken,
    ShaderSyntaxToken openBrace,
    ImmutableArray<DeclarationSyntax> members,
    ShaderSyntaxToken closeBrace,
    ShaderSyntaxToken semicolonToken) : DeclarationSyntax
{
    // 修飾子 (layout(...) と記憶域の修飾子)。
    public ImmutableArray<ShaderSyntaxToken> Modifiers { get; } = modifiers;

    // ブロックの名前のトークン。
    public ShaderSyntaxToken NameToken { get; } = nameToken;

    // ブロックの名前。
    public string Name => NameToken.Text;

    public ShaderSyntaxToken OpenBrace { get; } = openBrace;

    // メンバーの宣言。
    public ImmutableArray<DeclarationSyntax> Members { get; } = members;

    public ShaderSyntaxToken CloseBrace { get; } = closeBrace;

    public ShaderSyntaxToken SemicolonToken { get; } = semicolonToken;

    public override IEnumerable<ShaderNodeOrToken> ChildNodesAndTokens()
    {
        foreach (ShaderSyntaxToken modifier in Modifiers)
        {
            yield return modifier;
        }

        yield return NameToken;
        yield return OpenBrace;

        foreach (DeclarationSyntax member in Members)
        {
            yield return member;
        }

        yield return CloseBrace;
        yield return SemicolonToken;
    }
}
