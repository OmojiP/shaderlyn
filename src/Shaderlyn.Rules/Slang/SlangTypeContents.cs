using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>型のトークンの並びから、フィールドと型引数に含まれる型を調べる。</summary>
/// <remarks>宣言を特定できない型は、含まない (<see langword="false"/>) とみなす。</remarks>
internal sealed class SlangTypeContents
{
    private const int MaximumDepth = 16;

    private readonly Dictionary<string, StructDeclarationSyntax> _structs;
    private readonly Dictionary<string, ImmutableArray<ShaderSyntaxToken>> _aliases = new(StringComparer.Ordinal);

    public SlangTypeContents(AnalyzedProgram program)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
        _structs = program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.NameToken is not null)
            .GroupBy(s => s.NameToken!.Text, StringComparer.Ordinal).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        for (int i = 0; i + 3 < tokens.Length; i++)
        {
            if (tokens[i].Text == "typealias" && tokens[i + 2].Kind == ShaderSyntaxKind.EqualsToken)
            {
                _aliases[tokens[i + 1].Text] = [.. tokens.Skip(i + 3).TakeWhile(t => t.Kind != ShaderSyntaxKind.SemicolonToken)];
            }
        }
    }

    /// <summary>テクスチャかバッファの型の名前か。</summary>
    public static bool IsShaderResource(string name)
        => name is "Buffer" or "RWBuffer" or "StructuredBuffer" or "RWStructuredBuffer" or "ByteAddressBuffer" or "RWByteAddressBuffer"
            or "Texture1D" or "Texture2D" or "Texture3D" or "TextureCube" or "Texture1DArray" or "Texture2DArray" or "TextureCubeArray" or "Texture2DMS" or "Texture2DMSArray"
            or "RWTexture1D" or "RWTexture2D" or "RWTexture3D" or "RWTexture1DArray" or "RWTexture2DArray";

    /// <summary>名前が 1 つの宣言に決まる構造体・クラス・インターフェイス。</summary>
    public StructDeclarationSyntax? Find(string name) => _structs.GetValueOrDefault(name);

    /// <summary>名前が、動的ディスパッチで値を格納するインターフェイスか。<c>[COM]</c> のインターフェイスは参照で扱うため除く。</summary>
    public bool IsValueInterface(string name)
        => Find(name) is { Keyword.Text: "interface" } type && !type.LeadingAttributes.Any(a => a.Name == "COM");

    /// <summary>型か、そのフィールド・型引数に、条件を満たす型があるか。</summary>
    /// <param name="type">型のトークン。</param>
    /// <param name="matches">型の名前と、その後ろに続くトークンに対する条件。</param>
    public bool Contains(IEnumerable<ShaderSyntaxToken> type, Func<string, bool> matches) => Contains([.. type], matches, null, 0);

    private bool Contains(ShaderSyntaxToken[] type, Func<string, bool> matches, Dictionary<string, ShaderSyntaxToken[]>? arguments, int depth)
    {
        int start = Array.FindIndex(type, t => t.Text is not ("const" or "uniform" or "in" or "out" or "inout" or "__ref" or "__constref" or "no_diff"));

        if (depth > MaximumDepth || start < 0)
        {
            return false;
        }

        ShaderSyntaxToken name = type[start];
        List<ShaderSyntaxToken[]> typeArguments = [];
        int next = start + 1;

        if (next < type.Length && type[next].Kind == ShaderSyntaxKind.LessThanToken)
        {
            int level = 0;
            int from = next + 1;

            for (; next < type.Length; next++)
            {
                level += type[next].Kind switch
                {
                    ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken => 1,
                    ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBracketToken => -1,
                    ShaderSyntaxKind.GreaterThanGreaterThanToken => -2,
                    _ => 0,
                };

                if (level <= 0 || (level == 1 && type[next].Kind == ShaderSyntaxKind.CommaToken))
                {
                    typeArguments.Add(type[from..next]);
                    from = next + 1;
                }

                if (level <= 0)
                {
                    next++;
                    break;
                }
            }
        }

        // ポインターと、Texture2D.Handle のような入れ子の型は、含む型の値を持たない。
        if (type.Skip(next).Any(t => t.Kind is ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken))
        {
            return false;
        }

        if (arguments is not null && arguments.TryGetValue(name.Text, out ShaderSyntaxToken[]? argument))
        {
            return Contains(argument, matches, null, depth + 1);
        }

        if (matches(name.Text))
        {
            return true;
        }

        if (_aliases.TryGetValue(name.Text, out ImmutableArray<ShaderSyntaxToken> alias))
        {
            return Contains([.. alias], matches, null, depth + 1);
        }

        if (name.Text is "Optional" or "Tuple" or "Array")
        {
            return typeArguments.Any(a => Contains(a, matches, arguments, depth + 1));
        }

        if (Find(name.Text) is not { Keyword.Text: "struct" } structure)
        {
            return false;
        }

        // 型引数がほかの型の仮引数を参照する場合は、置き換えずに終える。
        string[] parameters = [.. structure.GenericParameterTokens.Where((t, i) => i > 0 && t.Kind == ShaderSyntaxKind.IdentifierToken
            && structure.GenericParameterTokens[i - 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken).Select(t => t.Text)];
        Dictionary<string, ShaderSyntaxToken[]>? inner = parameters.Length == 0 || parameters.Length != typeArguments.Count || arguments is not null
            ? null
            : parameters.Zip(typeArguments).ToDictionary(p => p.First, p => p.Second, StringComparer.Ordinal);

        return structure.Fields.Where(f => !f.HasModifier("static"))
            .Any(f => Contains([.. f.Type.DescendantTokens()], matches, inner, depth + 1));
    }

    /// <summary>構造体のフィールドか、フィールドの構造体のフィールドに、条件を満たす宣言があるか。</summary>
    public bool HasField(StructDeclarationSyntax structure, Func<VariableDeclarationSyntax, bool> matches) => HasField(structure, matches, 0);

    private bool HasField(StructDeclarationSyntax structure, Func<VariableDeclarationSyntax, bool> matches, int depth)
        => depth <= MaximumDepth && structure.Fields.Where(f => !f.HasModifier("static"))
            .Any(f => matches(f) || (f.Type is { IsPointer: false, NestedTypeTokens.IsEmpty: true } && Find(f.Type.Name) is { Keyword.Text: "struct" } inner && HasField(inner, matches, depth + 1)));
}
