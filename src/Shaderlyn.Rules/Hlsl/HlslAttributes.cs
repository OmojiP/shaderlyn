using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Rules;

/// <summary>属性の名前の比較。</summary>
internal static class HlslAttributes
{
    /// <summary>属性が、指定した名前のものか。大文字と小文字を区別しない。</summary>
    /// <param name="attribute">属性。</param>
    /// <param name="name">名前。</param>
    /// <remarks>DXC と slangc は <c>[Shader]</c> と <c>[NumThreads]</c> も受け付ける。FXC は区別し、一致しない名前の属性を無視する。</remarks>
    public static bool Is(this AttributeSyntax attribute, string name) => attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase);
}
