using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;

namespace Shaderlyn.Rules;

// Slang で、メンバーを書いた構造体の宣言だけからは決められない型 (メンバーの検査をしない型) を集める。
// Slang の型のメンバーは、構造体の宣言のほかに、extension T { … } と property / __subscript からも来る。
// 構文解析はそれらを読み飛ばしているので、それに当たる型のメンバーを「無い」とは言えない。
// extension の対象の型。対象がジェネリックの仮引数 (extension<T : IFoo> T) なら、どの型にもメンバーが足されうるので、すべての型
// 読み飛ばしたメンバー (property・__subscript・associatedtype など) を持つ構造体とインターフェイス
// 基底がメンバーを決められない型である構造体。
// インターフェイス (か、構造体として見つからない型) の extension があれば、基底を持つ構造体すべて(2 つ目からの基底 struct S : IA, IB は構文木に残していないので、どの基底から足されるかを決められない)
// 取り込んだモジュールの宣言も見る (モジュールのトークンは木に入っている)。
internal sealed class SlangOpenTypes : IReadOnlySet<string>
{
    private static readonly ConditionalWeakTable<ShaderCompilation, SlangOpenTypes> Cache = [];

    private readonly bool _all;
    private readonly FrozenSet<string> _names;

    private SlangOpenTypes(bool all, IEnumerable<string> names)
    {
        _all = all;
        _names = names.ToFrozenSet(StringComparer.Ordinal);
    }

    // モデルの、メンバーを決められない型。
    // compilation は対象のモデル。
    // 型の集まり。
    public static SlangOpenTypes Of(ShaderCompilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        return Cache.GetValue(compilation, Collect);
    }

    private static SlangOpenTypes Collect(ShaderCompilation compilation)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        bool all = false;
        List<StructDeclarationSyntax> structs = [];
        HashSet<string> extended = new(StringComparer.Ordinal);

        foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            foreach (SyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case IncompleteDeclarationSyntax { Tokens: [{ Text: "extension" or "__extension" }, ..] } extension:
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

        return new SlangOpenTypes(all, names);
    }

    // extension の対象の型の名前。ジェネリックの仮引数なら null (どの型でもありうる)。
    private static string? ExtendedType(IncompleteDeclarationSyntax extension)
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

    public bool Contains(string item) => _all || _names.Contains(item);

    public int Count => _names.Count;

    public IEnumerator<string> GetEnumerator() => _names.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    public bool IsProperSubsetOf(IEnumerable<string> other) => _names.IsProperSubsetOf(other);

    public bool IsProperSupersetOf(IEnumerable<string> other) => _names.IsProperSupersetOf(other);

    public bool IsSubsetOf(IEnumerable<string> other) => _names.IsSubsetOf(other);

    public bool IsSupersetOf(IEnumerable<string> other) => _names.IsSupersetOf(other);

    public bool Overlaps(IEnumerable<string> other) => _names.Overlaps(other);

    public bool SetEquals(IEnumerable<string> other) => _names.SetEquals(other);
}
