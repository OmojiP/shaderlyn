using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;

namespace Shaderlyn.Rules;

/// <summary>Slang で、メンバーを書いた構造体の宣言だけからは決められない型 (メンバーの検査をしない型) を集める。</summary>
/// <remarks>
/// <c>extension</c> や構文木に含まれない <c>property</c>・<c>__subscript</c> などからメンバーが追加されうる型を集める。
/// 拡張対象が型パラメーターなら全型を含める。
/// 基底の列を完全には保持しないため、基底の拡張から影響を受けうる派生型も含める。
/// </remarks>
internal sealed class SlangOpenTypes : IReadOnlySet<string>
{
    private static readonly ConditionalWeakTable<ShaderCompilation, SlangOpenTypes> Cache = [];

    private readonly bool _all;
    private readonly FrozenSet<string> _names;
    private readonly FrozenSet<string>? _mentioned;
    private FrozenSet<string> _extensionMethods = FrozenSet<string>.Empty;

    private SlangOpenTypes(bool all, IEnumerable<string> names, HashSet<string>? mentioned)
    {
        _all = all;
        _mentioned = mentioned?.ToFrozenSet(StringComparer.Ordinal);
        _names = names.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>モデルの、メンバーを決められない型。</summary>
    /// <param name="compilation">対象のモデル。</param>
    /// <returns>型の集まり。</returns>
    public static SlangOpenTypes Of(ShaderCompilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        return Cache.GetValue(compilation, Collect);
    }

    /// <summary>型が、構造体の宣言に存在しないメンバーを持ちうるか。</summary>
    /// <param name="type">型の名前。</param>
    /// <param name="member">メンバーの名前。</param>
    /// <remarks><c>extension</c> と <c>property</c> などのどこにも現れない名前のメンバーは、追加されない。</remarks>
    public bool MayHaveMember(string type, string member) => Contains(type) && _mentioned?.Contains(member) != false;

    /// <summary>構文木に含まれない宣言のトークンのうち、解析済みの関数の本体を除いたもの。本体で使用しただけの名前は、宣言ではないため。</summary>
    internal static IEnumerable<ShaderSyntaxToken> OutsideFunctionBodies(IncompleteDeclarationSyntax declaration)
    {
        HashSet<ShaderSyntaxToken> bodies = [.. declaration.BodyMembers.OfType<FunctionDeclarationSyntax>().Concat(declaration.AccessorFunctions)
            .SelectMany(f => f.Body?.DescendantTokens() ?? [])];
        return declaration.Tokens.Where(t => !bodies.Contains(t));
    }

    /// <summary>構造体のメンバーに追加していない <c>extension</c> の関数の名前か。</summary>
    /// <remarks>拡張する構造体に追加した関数は、通常のメソッドとして検査できる。</remarks>
    public bool MayAddMethod(string name) => _extensionMethods.Contains(name);

    private static SlangOpenTypes Collect(ShaderCompilation compilation)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        bool all = false;
        List<StructDeclarationSyntax> structs = [];
        HashSet<string> extended = new(StringComparer.Ordinal);
        HashSet<string> mentioned = new(StringComparer.Ordinal);
        HashSet<string> extensionMethods = new(StringComparer.Ordinal);
        HashSet<string> conformed = new(StringComparer.Ordinal);

        foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            foreach (SyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                if (node is IncompleteDeclarationSyntax skipped)
                {
                    mentioned.UnionWith(OutsideFunctionBodies(skipped).Select(t => t.Text));

                    // extension S : IFoo の IFoo。標準ライブラリのインターフェイスは、コンパイラがメンバーを追加しうる。
                    if (skipped.Tokens[0].Text is "extension" or "__extension")
                    {
                        conformed.UnionWith(skipped.Tokens.TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBraceToken)
                            .Where(t => t.Text.StartsWith("__", StringComparison.Ordinal) || (t.Text.Length > 1 && t.Text[0] == 'I' && char.IsAsciiLetterUpper(t.Text[1])))
                            .Select(t => t.Text));
                    }
                }

                switch (node)
                {
                    case IncompleteDeclarationSyntax { Tokens: [{ Text: "extension" or "__extension" }, ..] } extension:
                        HashSet<ShaderSyntaxToken> merged = [.. extension.BodyMembers.OfType<FunctionDeclarationSyntax>().Where(f => f.Parent is StructDeclarationSyntax).SelectMany(f => f.DescendantTokens())];
                        extensionMethods.UnionWith(OutsideFunctionBodies(extension).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken && !merged.Contains(t)).Select(t => t.Text));

                        if (ExtendedType(extension) is { } target)
                        {
                            extended.Add(target);
                            names.Add(target);
                        }
                        else
                        {
                            all = true;
                        }

                        break;

                    case StructDeclarationSyntax structure:
                        structs.Add(structure);

                        if (structure.Members.Any(m => m is IncompleteDeclarationSyntax { Tokens: [{ Kind: ShaderSyntaxKind.IdentifierToken }, ..] }))
                        {
                            names.Add(structure.Name);
                        }

                        break;
                }
            }
        }

        // インターフェイスか、構造体として見つからない型への extension は、それを基底に持つどの構造体にもメンバーを足しうる。
        HashSet<string> concrete = new(structs.Where(s => s.Keyword.Text is "struct" or "class").Select(s => s.Name), StringComparer.Ordinal);
        bool extendsInterfaces = extended.Any(n => !concrete.Contains(n));

        // 基底がメンバーを決められない型なら、その構造体も決められない (継承をたどる)。
        bool changed = true;

        while (changed)
        {
            changed = false;

            foreach (StructDeclarationSyntax structure in structs)
            {
                if (structure.BaseTypeName is { } baseName
                    && (extendsInterfaces || names.Contains(baseName))
                    && names.Add(structure.Name))
                {
                    changed = true;
                }
            }
        }

        conformed.Remove("__extension");

        foreach (StructDeclarationSyntax type in structs.Where(s => s.Keyword.Text == "interface"))
        {
            conformed.Remove(type.Name);
            mentioned.UnionWith(type.DescendantTokens().Select(t => t.Text));
        }

        return new SlangOpenTypes(all, names, conformed.Count > 0 ? null : mentioned) { _extensionMethods = extensionMethods.ToFrozenSet(StringComparer.Ordinal) };
    }

    /// <summary><c>extension</c> の対象の型の名前。ジェネリックの仮引数なら <see langword="null"/> (どの型でもありうる)。</summary>
    internal static string? ExtendedType(IncompleteDeclarationSyntax extension)
    {
        int i = 1;
        HashSet<string> parameters = new(StringComparer.Ordinal);

        // extension<T : IFoo> T : IBar { … } の <…> を読み飛ばし、仮引数の名前を覚える。
        if (i < extension.Tokens.Length && extension.Tokens[i].Kind == ShaderSyntaxKind.LessThanToken)
        {
            int depth = 0;

            for (; i < extension.Tokens.Length; i++)
            {
                ShaderSyntaxToken token = extension.Tokens[i];
                depth += token.Kind switch
                {
                    ShaderSyntaxKind.LessThanToken => 1,
                    ShaderSyntaxKind.GreaterThanToken => -1,
                    ShaderSyntaxKind.GreaterThanGreaterThanToken => -2,
                    _ => 0,
                };

                if (token.Kind == ShaderSyntaxKind.IdentifierToken && extension.Tokens[i - 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken)
                {
                    parameters.Add(token.Text is "let" or "each" && i + 1 < extension.Tokens.Length ? extension.Tokens[i + 1].Text : token.Text);
                }

                if (depth <= 0)
                {
                    i++;
                    break;
                }
            }
        }

        if (i >= extension.Tokens.Length
            || extension.Tokens[i].Kind != ShaderSyntaxKind.IdentifierToken
            || parameters.Contains(extension.Tokens[i].Text))
        {
            return null;
        }

        // 修飾した名前 (extension Container.Nested、extension GenericType<float>.InnerType) は、最後の名前の型を拡張する。
        string name = extension.Tokens[i].Text;

        for (int j = i + 1; j < extension.Tokens.Length; j++)
        {
            ShaderSyntaxToken token = extension.Tokens[j];

            if (token.Kind == ShaderSyntaxKind.LessThanToken)
            {
                int depth = 0;

                for (; j < extension.Tokens.Length; j++)
                {
                    depth += extension.Tokens[j].Kind switch
                    {
                        ShaderSyntaxKind.LessThanToken => 1,
                        ShaderSyntaxKind.GreaterThanToken => -1,
                        ShaderSyntaxKind.GreaterThanGreaterThanToken => -2,
                        _ => 0,
                    };

                    if (depth <= 0)
                    {
                        break;
                    }
                }

                continue;
            }

            if (token.Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken
                && j + 1 < extension.Tokens.Length
                && extension.Tokens[j + 1].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                name = extension.Tokens[++j].Text;
                continue;
            }

            break;
        }

        return name;
    }

    /// <inheritdoc/>
    public bool Contains(string item) => _all || _names.Contains(item);

    /// <inheritdoc/>
    public int Count => _names.Count;

    /// <inheritdoc/>
    public IEnumerator<string> GetEnumerator() => _names.GetEnumerator();

    /// <inheritdoc/>
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    /// <inheritdoc/>
    public bool IsProperSubsetOf(IEnumerable<string> other) => _names.IsProperSubsetOf(other);

    /// <inheritdoc/>
    public bool IsProperSupersetOf(IEnumerable<string> other) => _names.IsProperSupersetOf(other);

    /// <inheritdoc/>
    public bool IsSubsetOf(IEnumerable<string> other) => _names.IsSubsetOf(other);

    /// <inheritdoc/>
    public bool IsSupersetOf(IEnumerable<string> other) => _names.IsSupersetOf(other);

    /// <inheritdoc/>
    public bool Overlaps(IEnumerable<string> other) => _names.Overlaps(other);

    /// <inheritdoc/>
    public bool SetEquals(IEnumerable<string> other) => _names.SetEquals(other);
}
