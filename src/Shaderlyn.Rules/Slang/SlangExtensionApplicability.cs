using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>ジェネリックの型の <c>extension</c> が、変数の型の型引数に適用されるかを判定する。</summary>
/// <remarks>型引数の一致と、名前 1 つの型どうしの <c>:</c>・<c>==</c>・変換 (<c>where int(T)</c>) の制約だけを判定する。ほかの制約は、満たしうるものとする。</remarks>
internal static class SlangExtensionApplicability
{
    /// <summary>木ごとの、型の適合の表。</summary>
    private static readonly ConditionalWeakTable<CompilationUnitSyntax, SlangConformanceModel> _conformances = new();

    /// <summary>メンバーを追加する extension のどれもが、変数の型に適用されないか。</summary>
    /// <param name="compilation">対象のモデル。</param>
    /// <param name="binder">参照のある木の、式の型を取得する仕組み。</param>
    /// <param name="access">メンバーの参照。</param>
    public static bool CannotApply(ShaderCompilation compilation, ExpressionTypeBinder binder, MemberAccessExpressionSyntax access)
    {
        if (access.Target is not IdentifierExpressionSyntax identifier
            || binder.ResolveName(identifier) is not { Candidates: [{ Condition.IsAlways: true, Declarator: var declarator }] }
            || (declarator switch
            {
                VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } => declaration.Type,
                ParameterSyntax { IsArray: false } parameter => parameter.Type,
                _ => null,
            }) is not { IsPointer: false, NestedTypeTokens.IsEmpty: true, QualifierTokens.IsEmpty: true, TemplateArguments.IsDefaultOrEmpty: false } type
            || Arguments(type.TemplateArguments) is not { } actual)
        {
            return false;
        }

        // 変数を宣言した関数の型の仮引数 (F<T>) は、どの型にもなりうる。
        if (identifier.Ancestors().OfType<FunctionDeclarationSyntax>().Any(f => !f.GenericParameterTokens.IsDefaultOrEmpty)
            || identifier.Ancestors().OfType<StructDeclarationSyntax>().Any())
        {
            return false;
        }

        CompilationUnitSyntax root = binder.Program.Tree.Root;

        // 型の別名は、型引数の名前が違っても同じ型になりうる。
        if (actual.Any(root.TypeAliases.ContainsKey) || root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(s => s.Keyword.Text == "interface" && s.DescendantTokens().Any(t => t.Text == access.Name)))
        {
            return false;
        }

        IncompleteDeclarationSyntax[] providers = [.. root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>().Where(d => d.Tokens.Any(t => t.Text == access.Name))];
        return providers.Length > 0 && providers.All(p => !MayApply(p.Tokens, type.Name, actual, root, () => _conformances.GetValue(root, _ => SlangConformanceModel.Build(binder.Program.Tree.PreprocessResult.Tokens, compilation.TypeSystem.ForTree(binder.Program.Tree)))));
    }

    private static bool MayApply(ImmutableArray<ShaderSyntaxToken> tokens, string type, string[] actual, CompilationUnitSyntax root, Func<SlangConformanceModel> model)
    {
        if (tokens[0].Text is not ("extension" or "__extension"))
        {
            return true;
        }

        int i = 1;
        HashSet<string> parameters = [];
        List<(string Left, string Kind, string Right)> constraints = [];
        string? pack = null;

        // <T, U : I>・<each T>。値の仮引数と、2 つ以上の制約があれば判定しない。
        if (tokens[i].Text == "<")
        {
            for (i++; i + 1 < tokens.Length; i += 2)
            {
                if (tokens[i].Text == "each" && parameters.Count == 0 && tokens[i + 2].Text == ">")
                {
                    i++;
                    pack = tokens[i].Text;
                }

                parameters.Add(tokens[i].Text);

                if (tokens[i + 1].Text == ":" && i + 3 < tokens.Length)
                {
                    constraints.Add((tokens[i].Text, ":", tokens[i + 2].Text));
                    i += 2;
                }

                if (tokens[i].Kind != ShaderSyntaxKind.IdentifierToken || tokens[i + 1].Text is not ("," or ">"))
                {
                    return true;
                }

                if (tokens[i + 1].Text == ">")
                {
                    i += 2;
                    break;
                }
            }
        }

        if (i + 1 >= tokens.Length || tokens[i].Text != type || tokens[i + 1].Text != "<")
        {
            return true;
        }

        int start = i + 2;
        int end = start;

        while (end < tokens.Length && tokens[end].Text != ">")
        {
            end++;
        }

        if (end >= tokens.Length || Arguments([.. tokens[start..end]]) is not { } expected)
        {
            return true;
        }

        for (int k = end + 1; k + 4 < tokens.Length && tokens[k].Text == "where";)
        {
            // where T == int、where T : I、where int(T)
            bool conversion = tokens[k + 2].Text == "(" && tokens[k + 4].Text == ")";
            int next = k + (conversion ? 5 : 4);

            if (next < tokens.Length && (conversion || tokens[k + 2].Text is "==" or ":") && tokens[next].Text is "where" or "{")
            {
                constraints.Add(conversion ? (tokens[k + 3].Text, "()", tokens[k + 1].Text) : (tokens[k + 1].Text, tokens[k + 2].Text, tokens[k + 3].Text));
            }

            for (k++; k < tokens.Length && tokens[k].Text is not ("where" or "{"); k++)
            {
            }
        }

        // 可変長の並びの制約は、すべての型引数が満たす必要がある。
        if (pack is not null)
        {
            return expected is not [var only] || only != pack || !actual.Any(a => constraints.Any(c => Violates(c, name => name == pack ? a : name)));
        }

        if (expected.Length != actual.Length)
        {
            return true;
        }

        Dictionary<string, string> bound = [];

        for (int k = 0; k < expected.Length; k++)
        {
            if (!parameters.Contains(expected[k]))
            {
                if (AreDistinct(expected[k], actual[k]))
                {
                    return false;
                }
            }
            else if (!bound.TryAdd(expected[k], actual[k]) && AreDistinct(bound[expected[k]], actual[k]))
            {
                return false;
            }
        }

        return !constraints.Any(c => Violates(c, name => bound.GetValueOrDefault(name, name)));

        // 制約を満たさないと判定できるか。
        bool Violates((string Left, string Kind, string Right) constraint, Func<string, string> resolve)
        {
            string left = resolve(constraint.Left);
            string right = resolve(constraint.Right);

            return IsDecided(left) && constraint.Kind switch
            {
                "==" => AreDistinct(left, right),
                ":" => model().Conforms(left, right) == false,
                _ => IsDecided(right) && !IsExtended(right) && (IsNumeric(right) ? StructureOf(left) is not null : HasOtherField(right, left)),
            };
        }

        // フィールドが 1 つだけで、その型が source と異なる数の構造体。
        bool HasOtherField(string name, string source)
            => IsNumeric(source) && StructureOf(name) is { } structure
               && structure.DescendantTokens().TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBraceToken).All(t => t.Kind != ShaderSyntaxKind.ColonToken)
               && !structure.DescendantTokens().Any(t => t.Text == "__init")
               && structure.Fields.ToArray() is [var field] && field.Variables.All(v => !v.IsArray) && field.Variables.Count() == 1 && IsNumeric(field.Type.Name)
               && SlangConformanceModel.Canonical(field.Type.Name) != SlangConformanceModel.Canonical(source);

        StructDeclarationSyntax? StructureOf(string name)
            => root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.Name == name).ToArray() is [{ Keyword.Text: "struct" } structure] ? structure : null;

        // 初期化を追加しうる extension があるか。
        bool IsExtended(string name)
            => root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>().Any(d => d.Tokens is [{ Text: "extension" or "__extension" }, var target, ..]
                && (target.Text == name || (target.Text == "<" && d.Tokens.Any(t => t.Text == "__init"))));

        static bool IsNumeric(string name) => SlangConformanceModel.IsNumeric(name);

        // uint32_t と uint のような別名と、定数の名前は、同じものを指しうるので区別しない。
        bool AreDistinct(string left, string right) => left != right && IsDecided(left) && IsDecided(right);

        bool IsDecided(string name)
            => name.All(char.IsAsciiDigit)
               || (!root.TypeAliases.ContainsKey(name)
                   && (System.Text.RegularExpressions.Regex.IsMatch(name, "^(bool|int|uint|half|float|double)([1-4](x[1-4])?)?$")
                       || root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(s => s.Name == name)));
    }

    /// <summary>コンマで区切った、1 語ずつの型引数。1 語でないものがあれば <see langword="null"/>。</summary>
    private static string[]? Arguments(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        List<string> names = [];

        for (int i = 0; i < tokens.Length; i++)
        {
            if (i % 2 == 0 ? tokens[i].Kind != ShaderSyntaxKind.IdentifierToken && !SyntaxText(tokens[i]) : tokens[i].Kind != ShaderSyntaxKind.CommaToken)
            {
                return null;
            }

            if (i % 2 == 0)
            {
                names.Add(tokens[i].Text);
            }
        }

        return names.Count > 0 && tokens.Length % 2 == 1 ? [.. names] : null;

        static bool SyntaxText(ShaderSyntaxToken token) => token.Text.Length > 0 && (char.IsAsciiLetter(token.Text[0]) || char.IsAsciiDigit(token.Text[0]));
    }
}
