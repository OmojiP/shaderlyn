using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の型と <c>extension</c> の宣言と、その本体のメンバーをトークンから解析する。</summary>
/// <remarks><c>extension</c>・<c>property</c>・<c>associatedtype</c> は構文木に含まれないため、トークンの並びを使用する。</remarks>
internal static class SlangTypeMembers
{
    /// <summary>メンバーの種類。</summary>
    internal enum MemberKind
    {
        /// <summary>フィールドと <c>static</c> の変数。</summary>
        Field,

        /// <summary>メソッドと演算子。</summary>
        Method,

        /// <summary><c>property</c>。</summary>
        Property,

        /// <summary><c>__subscript</c>。</summary>
        Subscript,

        /// <summary><c>__init</c>。</summary>
        Constructor,

        /// <summary>型の宣言と型の別名。</summary>
        Type,

        /// <summary><c>associatedtype</c>。</summary>
        AssociatedType,

        /// <summary>種類を特定できない宣言。</summary>
        Unknown,
    }

    /// <summary>仮引数 1 つ。</summary>
    /// <param name="Type">名前 1 つで書いた型。それ以外は <see langword="null"/>。</param>
    /// <param name="Tokens">仮引数のトークン。</param>
    /// <param name="Direction"><c>in</c>・<c>out</c>・<c>inout</c>。参照で渡すものは <see langword="null"/>。</param>
    /// <param name="HasDefault">既定の値があるか。</param>
    internal sealed record Parameter(string? Type, ImmutableArray<ShaderSyntaxToken> Tokens, string? Direction, bool HasDefault);

    /// <summary>メンバー 1 つ。</summary>
    internal sealed class Member
    {
        /// <summary>メンバーの種類。</summary>
        public required MemberKind Kind { get; init; }

        /// <summary>報告する位置 (名前か、名前の代わりのキーワード)。</summary>
        public required ShaderSyntaxToken NameToken { get; init; }

        /// <summary>名前。演算子は <c>operator+</c> の形。</summary>
        public required string Name { get; init; }

        /// <summary>名前 1 つで書いた、値か戻り値か別名の対象の型。それ以外は <see langword="null"/>。</summary>
        public string? Type { get; init; }

        /// <summary>仮引数。解析できない場合は <see langword="null"/>。</summary>
        public ImmutableArray<Parameter>? Parameters { get; init; }

        /// <summary>この宣言が、型そのものの宣言か (別名は含まない)。</summary>
        public bool DeclaresType { get; init; }

        /// <summary>ジェネリックの仮引数の名前と、既定の値の有無。解析できない場合は <see langword="null"/>。</summary>
        public ImmutableArray<(string Name, bool HasDefault)>? Generics { get; init; } = [];

        /// <summary>修飾子。</summary>
        public ImmutableHashSet<string> Modifiers { get; init; } = [];

        /// <summary><c>get</c>・<c>set</c>・<c>ref</c> のうち、宣言したもの。</summary>
        public ImmutableHashSet<string> Accessors { get; init; } = [];

        /// <summary><c>associatedtype</c> の制約。名前だけの並びで書いていない場合は空。</summary>
        public ImmutableArray<string> Constraints { get; init; } = [];

        /// <summary>関数か accessor の本体があるか。</summary>
        public bool HasBody { get; init; }
    }

    /// <summary>型か <c>extension</c> の宣言。</summary>
    /// <param name="Keyword"><c>struct</c>・<c>class</c>・<c>enum</c>・<c>interface</c>・<c>extension</c> のキーワード。</param>
    /// <param name="Target">宣言する型の名前か、<c>extension</c> の対象の最初の名前。</param>
    /// <param name="GenericParameters">型の仮引数の名前。</param>
    /// <param name="IsPlainTarget">型引数と修飾を付けない名前だけの宣言か。</param>
    /// <param name="Bases">継承の並びの、名前だけで書いたもの。</param>
    /// <param name="Body">本体の <c>{</c> と <c>}</c> の間のトークン。</param>
    /// <param name="Members">本体のメンバー。解析できない宣言があれば <see langword="null"/>。</param>
    internal sealed record Declaration(
        ShaderSyntaxToken Keyword,
        ShaderSyntaxToken Target,
        ImmutableHashSet<string> GenericParameters,
        bool IsPlainTarget,
        ImmutableArray<ShaderSyntaxToken> Bases,
        ImmutableArray<ShaderSyntaxToken> Body,
        ImmutableArray<Member>? Members)
    {
        /// <summary><c>extension</c> の宣言か。</summary>
        public bool IsExtension => Keyword.Text is "extension" or "__extension";
    }

    /// <summary>値の宣言の前に書ける修飾子。</summary>
    private static readonly ImmutableHashSet<string> Modifiers = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "public", "internal", "private", "static", "const", "override", "mutating", "inline", "extern", "export", "uniform", "no_diff", "row_major", "column_major",
        "precise", "nointerpolation", "linear", "centroid", "sample", "noperspective", "groupshared", "globallycoherent", "unorm", "snorm", "__extern_cpp", "dyn", "differentiable");

    /// <summary>トークンの並びから、本体のある型と <c>extension</c> の宣言をすべて集める。</summary>
    /// <param name="tokens">トークンの並び。</param>
    public static List<Declaration> Collect(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        List<Declaration> declarations = [];

        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Text is not ("struct" or "class" or "enum" or "interface" or "extension" or "__extension") || (i > 0 && tokens[i].Text == "class" && tokens[i - 1].Text == "enum"))
            {
                continue;
            }

            int at = tokens[i].Text == "enum" && tokens[i + 1].Text == "class" ? i + 2 : i + 1;
            HashSet<string> generic = new(StringComparer.Ordinal);
            bool plain = true;

            if (tokens[i].Text is "extension" or "__extension")
            {
                // __generic<T> extension Box<T> の仮引数は、対象の型を特定できないものとして扱う。
                plain = i == 0 || tokens[i - 1].Kind != ShaderSyntaxKind.GreaterThanToken;

                if (tokens[at].Kind == ShaderSyntaxKind.LessThanToken)
                {
                    int end = SkipAngles(tokens, at);
                    AddGenerics(tokens, at, end, generic);
                    at = end;
                }
            }

            if (at >= tokens.Length || tokens[at].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                continue;
            }

            ShaderSyntaxToken target = tokens[at++];

            if (at < tokens.Length && tokens[at].Kind == ShaderSyntaxKind.LessThanToken)
            {
                int end = SkipAngles(tokens, at);

                if (tokens[i].Text is not ("extension" or "__extension"))
                {
                    AddGenerics(tokens, at, end, generic);
                }

                plain = false;
                at = end;
            }

            while (at < tokens.Length && tokens[at].Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken)
            {
                plain = false;
                at += 2;
            }

            ImmutableArray<ShaderSyntaxToken> bases = [];

            if (at < tokens.Length && tokens[at].Kind == ShaderSyntaxKind.ColonToken)
            {
                bases = ReadBases(tokens, ref at);
            }

            // where 節。
            while (at < tokens.Length && tokens[at].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.CloseBraceToken))
            {
                at++;
            }

            if (at >= tokens.Length || tokens[at].Kind != ShaderSyntaxKind.OpenBraceToken || Close(tokens, at) is not { } close)
            {
                continue;
            }

            ImmutableArray<ShaderSyntaxToken> body = [.. tokens.Skip(at + 1).Take(close - at - 1)];
            declarations.Add(new(tokens[i], target, [.. generic], plain, bases, body, tokens[i].Text == "enum" ? [] : ReadMembers(body)));
        }

        return declarations;
    }

    /// <summary>継承の並びの、修飾と型引数を付けない名前。</summary>
    private static ImmutableArray<ShaderSyntaxToken> ReadBases(ImmutableArray<ShaderSyntaxToken> tokens, ref int at)
    {
        ImmutableArray<ShaderSyntaxToken>.Builder bases = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        for (at++; at < tokens.Length && tokens[at].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EqualsToken) && tokens[at].Text != "where"; at++)
        {
            if (tokens[at].Kind == ShaderSyntaxKind.LessThanToken)
            {
                at = SkipAngles(tokens, at) - 1;
            }
            else if (tokens[at].Kind == ShaderSyntaxKind.IdentifierToken
                     && tokens[at - 1].Kind is ShaderSyntaxKind.ColonToken or ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.AmpersandToken
                     && at + 1 < tokens.Length
                     && (tokens[at + 1].Kind is ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.AmpersandToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken || tokens[at + 1].Text == "where"))
            {
                bases.Add(tokens[at]);
            }
        }

        return bases.ToImmutable();
    }

    /// <summary>型の本体のメンバーを解析する。解析できない宣言があれば <see langword="null"/>。</summary>
    private static ImmutableArray<Member>? ReadMembers(ImmutableArray<ShaderSyntaxToken> body)
    {
        ImmutableArray<Member>.Builder members = ImmutableArray.CreateBuilder<Member>();
        int i = 0;

        while (i < body.Length)
        {
            if (body[i].Kind == ShaderSyntaxKind.SemicolonToken)
            {
                i++;
                continue;
            }

            HashSet<string> modifiers = new(StringComparer.Ordinal);

            while (i < body.Length)
            {
                if (body[i].Kind == ShaderSyntaxKind.OpenBracketToken)
                {
                    if (Close(body, i) is not { } bracket)
                    {
                        return null;
                    }

                    modifiers.UnionWith(body.Skip(i).Take(bracket - i).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text));
                    i = bracket + 1;
                }
                else if (Modifiers.Contains(body[i].Text) || (body[i].Text == "__implicit_conversion" && i + 1 < body.Length))
                {
                    modifiers.Add(body[i].Text);
                    i++;

                    if (i < body.Length && body[i - 1].Text == "__implicit_conversion" && body[i].Kind == ShaderSyntaxKind.OpenParenToken)
                    {
                        i = (Close(body, i) ?? body.Length) + 1;
                    }
                }
                else
                {
                    break;
                }
            }

            if (i >= body.Length || !ReadMember(body, ref i, [.. modifiers], members))
            {
                return null;
            }
        }

        return members.ToImmutable();
    }

    private static bool ReadMember(ImmutableArray<ShaderSyntaxToken> body, ref int i, ImmutableHashSet<string> modifiers, ImmutableArray<Member>.Builder members)
    {
        ShaderSyntaxToken first = body[i];

        switch (first.Text)
        {
            case "struct" or "class" or "enum" or "interface":
            {
                int at = first.Text == "enum" && i + 1 < body.Length && body[i + 1].Text == "class" ? i + 2 : i + 1;

                if (at >= body.Length || body[at].Kind != ShaderSyntaxKind.IdentifierToken)
                {
                    return false;
                }

                members.Add(new() { Kind = MemberKind.Type, NameToken = body[at], Name = body[at].Text, Type = body[at].Text, DeclaresType = true });
                i = SkipToEnd(body, at);

                // struct E { … } の後ろに変数を書いた宣言は扱わない。
                return i >= body.Length || body[i - 1].Kind == ShaderSyntaxKind.SemicolonToken || body[i].Kind != ShaderSyntaxKind.IdentifierToken || i + 1 >= body.Length
                       || body[i + 1].Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.CommaToken);
            }

            case "typealias" or "associatedtype" when i + 1 < body.Length && body[i + 1].Kind == ShaderSyntaxKind.IdentifierToken:
            {
                int end = SkipToEnd(body, i);
                ShaderSyntaxToken[] rest = [.. body.Skip(i + 2).Take(end - i - 3)];
                bool associated = first.Text == "associatedtype";
                members.Add(new()
                {
                    Kind = associated ? MemberKind.AssociatedType : MemberKind.Type,
                    NameToken = body[i + 1],
                    Name = body[i + 1].Text,
                    Type = !associated && rest is [{ Kind: ShaderSyntaxKind.EqualsToken }, { Kind: ShaderSyntaxKind.IdentifierToken } alias] ? alias.Text : null,
                    Constraints = associated ? ReadConstraints(rest) : [],
                });
                i = end;
                return true;
            }

            // slangc は、typedef の後ろの ; の省略を受け付ける。
            case "typedef" when i + 3 < body.Length && body[i + 1].Kind == ShaderSyntaxKind.IdentifierToken && body[i + 2].Kind == ShaderSyntaxKind.IdentifierToken
                                && body[i + 3].Kind == ShaderSyntaxKind.IdentifierToken:
                members.Add(new() { Kind = MemberKind.Type, NameToken = body[i + 2], Name = body[i + 2].Text, Type = body[i + 1].Text });
                i += 3;
                return true;

            case "typedef":
            {
                int end = SkipToEnd(body, i);
                ShaderSyntaxToken[] rest = [.. body.Skip(i + 1).Take(end - i - 2)];

                if (rest is not [.., { Kind: ShaderSyntaxKind.IdentifierToken } name])
                {
                    return false;
                }

                members.Add(new() { Kind = MemberKind.Type, NameToken = name, Name = name.Text, Type = rest is [{ Kind: ShaderSyntaxKind.IdentifierToken } alias, _] ? alias.Text : null });
                i = end;
                return true;
            }

            case "property":
            {
                int open = i + 1;

                while (open < body.Length && body[open].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken))
                {
                    open++;
                }

                ShaderSyntaxToken[] head = [.. body.Skip(i + 1).Take(open - i - 1)];
                int colon = Array.FindIndex(head, t => t.Kind == ShaderSyntaxKind.ColonToken);
                ShaderSyntaxToken? name = colon == 1 ? head[0] : colon < 0 && head.Length > 1 ? head[^1] : null;

                if (name is not { Kind: ShaderSyntaxKind.IdentifierToken } || open >= body.Length)
                {
                    return false;
                }

                members.Add(new()
                {
                    Kind = MemberKind.Property,
                    NameToken = name,
                    Name = name.Text,
                    Type = Single(colon == 1 ? head[2..] : head[..^1]),
                    Modifiers = modifiers,
                    Accessors = ReadAccessors(body, open),
                });
                i = SkipToEnd(body, open);
                return true;
            }

            case "__init" or "__subscript":
            {
                int open = i + 1;
                ImmutableArray<(string, bool)>? generics = [];

                if (open < body.Length && body[open].Kind == ShaderSyntaxKind.LessThanToken)
                {
                    int after = SkipAngles(body, open);
                    generics = ReadGenerics(body, open, after);
                    open = after;
                }

                if (open >= body.Length || body[open].Kind != ShaderSyntaxKind.OpenParenToken || Close(body, open) is not { } close)
                {
                    return false;
                }

                int brace = close + 1;

                while (brace < body.Length && body[brace].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken))
                {
                    brace++;
                }

                members.Add(new()
                {
                    Kind = first.Text == "__init" ? MemberKind.Constructor : MemberKind.Subscript,
                    NameToken = first,
                    Name = first.Text,
                    Parameters = ReadParameters(body, open, close),
                    Generics = generics,
                    Modifiers = modifiers,
                    Accessors = first.Text == "__subscript" ? ReadAccessors(body, brace) : [],
                    HasBody = brace < body.Length && body[brace].Kind == ShaderSyntaxKind.OpenBraceToken && (first.Text == "__init" || HasAccessorBody(body, brace)),
                });
                i = SkipToEnd(body, brace);
                return true;
            }

            case "func" when i + 1 < body.Length && body[i + 1].Kind == ShaderSyntaxKind.IdentifierToken && body[i + 1].Text != "operator":
            {
                int open = i + 2;
                ImmutableArray<(string, bool)>? generics = [];

                if (open < body.Length && body[open].Kind == ShaderSyntaxKind.LessThanToken)
                {
                    int after = SkipAngles(body, open);
                    generics = ReadGenerics(body, open, after);
                    open = after;
                }

                return open < body.Length && body[open].Kind == ShaderSyntaxKind.OpenParenToken && ReadMethod(body, ref i, body[i + 1], body[i + 1].Text, null, true, generics, open, modifiers, members);
            }

            case "var" or "let" when i + 1 < body.Length && body[i + 1].Kind == ShaderSyntaxKind.IdentifierToken:
                members.Add(new() { Kind = MemberKind.Field, NameToken = body[i + 1], Name = body[i + 1].Text, Modifiers = first.Text == "let" ? modifiers.Add("const") : modifiers });
                i = SkipToEnd(body, i);
                return true;

            case "static_assert":
                i = SkipToEnd(body, i);
                return true;
        }

        return first.Kind == ShaderSyntaxKind.IdentifierToken && !first.Text.StartsWith("__generic", StringComparison.Ordinal) && ReadValue(body, ref i, modifiers, members);
    }

    /// <summary>型を先に書いた宣言 (メソッドとフィールド) を解析する。</summary>
    private static bool ReadValue(ImmutableArray<ShaderSyntaxToken> body, ref int i, ImmutableHashSet<string> modifiers, ImmutableArray<Member>.Builder members)
    {
        // 型の名前と、型引数・修飾・配列・ポインター。
        int at = i + 1;

        while (at < body.Length)
        {
            if (body[at].Kind == ShaderSyntaxKind.LessThanToken)
            {
                at = SkipAngles(body, at);
            }
            else if (body[at].Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken)
            {
                at += 2;
            }
            else if (body[at].Kind == ShaderSyntaxKind.AsteriskToken)
            {
                at++;
            }
            else if (body[at].Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                at = (Close(body, at) ?? body.Length) + 1;
            }
            else
            {
                break;
            }
        }

        if (at >= body.Length || body[at].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return false;
        }

        string? type = Single([.. body.Skip(i).Take(at - i)]);
        ShaderSyntaxToken nameToken = body[at++];
        string name = nameToken.Text;

        if (name == "operator")
        {
            // operator() と operator[] の括弧は名前の一部。
            int open = at < body.Length && body[at].Kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken ? at + 2 : at;

            while (open < body.Length && body[open].Kind != ShaderSyntaxKind.OpenParenToken)
            {
                open++;
            }

            name += string.Concat(body.Skip(at).Take(open - at).Select(t => t.Text));
            return open < body.Length && ReadMethod(body, ref i, nameToken, name, type, false, [], open, modifiers, members);
        }

        if (at < body.Length && body[at].Kind == ShaderSyntaxKind.LessThanToken)
        {
            int after = SkipAngles(body, at);
            return after < body.Length && body[after].Kind == ShaderSyntaxKind.OpenParenToken
                   && ReadMethod(body, ref i, nameToken, name, type, false, ReadGenerics(body, at, after), after, modifiers, members);
        }

        if (at < body.Length && body[at].Kind == ShaderSyntaxKind.OpenParenToken)
        {
            return ReadMethod(body, ref i, nameToken, name, type, false, [], at, modifiers, members);
        }

        if (at < body.Length && body[at].Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.ColonToken or ShaderSyntaxKind.OpenBracketToken))
        {
            return false;
        }

        int last = SkipToEnd(body, at, stopAtBrace: false);
        members.Add(new()
        {
            Kind = MemberKind.Field,
            NameToken = nameToken,
            Name = name,
            Type = at < body.Length && body[at].Kind == ShaderSyntaxKind.OpenBracketToken ? null : type,
            Modifiers = modifiers,
        });

        // int a, b; の 2 つ目からの名前。初期化子の , と区別しないため、種類を特定できない宣言にする。
        for (int k = at; k + 1 < last; k++)
        {
            if (body[k].Kind == ShaderSyntaxKind.CommaToken && body[k + 1].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                members.Add(new() { Kind = MemberKind.Unknown, NameToken = body[k + 1], Name = body[k + 1].Text });
            }
        }

        i = last;
        return true;
    }

    private static bool ReadMethod(ImmutableArray<ShaderSyntaxToken> body, ref int i, ShaderSyntaxToken nameToken, string name, string? type, bool trailingType, ImmutableArray<(string, bool)>? generics, int open, ImmutableHashSet<string> modifiers, ImmutableArray<Member>.Builder members)
    {
        if (Close(body, open) is not { } close)
        {
            return false;
        }

        int brace = close + 1;

        while (brace < body.Length && body[brace].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken))
        {
            // -> は、- と > の 2 つのトークンになる場合がある。
            if (trailingType && (body[brace].Text == "->" || (body[brace].Text == ">" && body[brace - 1].Text == "-")) && brace + 2 < body.Length && body[brace + 1].Kind == ShaderSyntaxKind.IdentifierToken
                && body[brace + 2].Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken)
            {
                type = body[brace + 1].Text;
            }

            brace++;
        }

        members.Add(new()
        {
            Kind = MemberKind.Method,
            NameToken = nameToken,
            Name = name,
            Type = type,
            Parameters = ReadParameters(body, open, close),
            Generics = generics,
            Modifiers = modifiers,
            HasBody = brace < body.Length && body[brace].Kind == ShaderSyntaxKind.OpenBraceToken,
        });
        i = SkipToEnd(body, brace);
        return true;
    }

    /// <summary>1 つの名前で書いた型。</summary>
    private static string? Single(ShaderSyntaxToken[] tokens) => tokens is [{ Kind: ShaderSyntaxKind.IdentifierToken } only] ? only.Text : null;

    private static ImmutableArray<string> ReadConstraints(ShaderSyntaxToken[] tokens)
    {
        if (tokens is not [{ Kind: ShaderSyntaxKind.ColonToken }, ..])
        {
            return [];
        }

        ImmutableArray<string>.Builder names = ImmutableArray.CreateBuilder<string>();

        for (int i = 1; i < tokens.Length; i++)
        {
            bool isName = i % 2 == 1;

            if (isName ? tokens[i].Kind != ShaderSyntaxKind.IdentifierToken : tokens[i].Kind is not (ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.AmpersandToken))
            {
                return [];
            }

            if (isName)
            {
                names.Add(tokens[i].Text);
            }
        }

        return names.ToImmutable();
    }

    private static ImmutableHashSet<string> ReadAccessors(ImmutableArray<ShaderSyntaxToken> tokens, int open)
    {
        if (open >= tokens.Length || tokens[open].Kind != ShaderSyntaxKind.OpenBraceToken || Close(tokens, open) is not { } close)
        {
            return [];
        }

        HashSet<string> accessors = new(StringComparer.Ordinal);

        for (int i = open + 1; i < close; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.OpenBraceToken)
            {
                i = Close(tokens, i) ?? close;
            }
            else if (tokens[i].Text is "get" or "set" or "ref")
            {
                accessors.Add(tokens[i].Text);
            }
        }

        return [.. accessors];
    }

    /// <summary>accessor のどれかに本体があるか。</summary>
    private static bool HasAccessorBody(ImmutableArray<ShaderSyntaxToken> tokens, int open)
        => Close(tokens, open) is { } close && tokens.Skip(open + 1).Take(close - open - 1).Any(t => t.Kind == ShaderSyntaxKind.OpenBraceToken);

    /// <summary>( と ) の間の仮引数。可変長の並びがあれば <see langword="null"/>。</summary>
    private static ImmutableArray<Parameter>? ReadParameters(ImmutableArray<ShaderSyntaxToken> tokens, int open, int close)
    {
        ImmutableArray<Parameter>.Builder parameters = ImmutableArray.CreateBuilder<Parameter>();

        foreach (ImmutableArray<ShaderSyntaxToken> part in Split(tokens, open + 1, close))
        {
            if (part.Any(t => t.Text is "each" or "expand" or "..."))
            {
                return null;
            }

            string[] modifiers = [.. part.TakeWhile(t => t.Text is "in" or "out" or "inout" or "ref" or "borrow" or "const" or "uniform" or "no_diff" or "precise" || t.Text.StartsWith("__", StringComparison.Ordinal)).Select(t => t.Text)];
            ShaderSyntaxToken[] rest = [.. part.Skip(modifiers.Length)];

            if (rest is [{ Text: "void" }])
            {
                continue;
            }

            string? type = rest switch
            {
                [{ Kind: ShaderSyntaxKind.IdentifierToken } only] => only.Text,
                [{ Kind: ShaderSyntaxKind.IdentifierToken }, { Kind: ShaderSyntaxKind.ColonToken }, { Kind: ShaderSyntaxKind.IdentifierToken } after] => after.Text,
                [{ Kind: ShaderSyntaxKind.IdentifierToken } before, { Kind: ShaderSyntaxKind.IdentifierToken }] => before.Text,
                [{ Kind: ShaderSyntaxKind.IdentifierToken } before, { Kind: ShaderSyntaxKind.IdentifierToken }, { Kind: ShaderSyntaxKind.EqualsToken }, ..] => before.Text,
                _ => null,
            };
            string? direction = modifiers.Any(m => m is "ref" or "borrow" || m.StartsWith("__", StringComparison.Ordinal)) ? null
                : modifiers.Contains("inout") || (modifiers.Contains("in") && modifiers.Contains("out")) ? "inout"
                : modifiers.Contains("out") ? "out"
                : "in";
            parameters.Add(new(type, part, direction, part.Any(t => t.Kind == ShaderSyntaxKind.EqualsToken)));
        }

        return parameters.ToImmutable();
    }

    /// <summary>&lt; と &gt; の間のジェネリックの仮引数。可変長の並びがあれば <see langword="null"/>。</summary>
    private static ImmutableArray<(string Name, bool HasDefault)>? ReadGenerics(ImmutableArray<ShaderSyntaxToken> tokens, int open, int end)
    {
        ImmutableArray<(string, bool)>.Builder generics = ImmutableArray.CreateBuilder<(string, bool)>();

        foreach (ImmutableArray<ShaderSyntaxToken> part in Split(tokens, open + 1, end - 1))
        {
            ShaderSyntaxToken[] rest = [.. part.SkipWhile(t => t.Text is "let" or "typename")];

            if (part.Any(t => t.Text == "each") || rest is not [{ Kind: ShaderSyntaxKind.IdentifierToken } first, ..])
            {
                return null;
            }

            // int N の形の値の仮引数は、2 つ目が名前になる。
            generics.Add((rest is [_, { Kind: ShaderSyntaxKind.IdentifierToken } second, ..] ? second.Text : first.Text, part.Any(t => t.Kind == ShaderSyntaxKind.EqualsToken)));
        }

        return generics.ToImmutable();
    }

    private static void AddGenerics(ImmutableArray<ShaderSyntaxToken> tokens, int open, int end, HashSet<string> names)
        => names.UnionWith(Split(tokens, open + 1, end - 1).Select(p => p.FirstOrDefault(t => t.Text is not ("let" or "each" or "typename"))?.Text).OfType<string>());

    /// <summary>深さ 0 の , で分ける。</summary>
    private static IEnumerable<ImmutableArray<ShaderSyntaxToken>> Split(ImmutableArray<ShaderSyntaxToken> tokens, int start, int end)
    {
        ImmutableArray<ShaderSyntaxToken>.Builder part = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        int depth = 0;

        for (int i = start; i < end; i++)
        {
            depth += tokens[i].Kind switch
            {
                ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.LessThanToken => 1,
                ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.CloseBracketToken or ShaderSyntaxKind.GreaterThanToken => -1,
                ShaderSyntaxKind.GreaterThanGreaterThanToken => -2,
                _ => 0,
            };

            if (depth == 0 && tokens[i].Kind == ShaderSyntaxKind.CommaToken)
            {
                yield return part.ToImmutable();
                part.Clear();
            }
            else
            {
                part.Add(tokens[i]);
            }
        }

        if (part.Count > 0)
        {
            yield return part.ToImmutable();
        }
    }

    /// <summary>宣言の終わり (; か、本体の }) の次の位置。</summary>
    private static int SkipToEnd(ImmutableArray<ShaderSyntaxToken> tokens, int start, bool stopAtBrace = true)
    {
        for (int i = start; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.SemicolonToken)
            {
                return i + 1;
            }

            if (tokens[i].Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken)
            {
                bool brace = tokens[i].Kind == ShaderSyntaxKind.OpenBraceToken;
                i = Close(tokens, i) ?? tokens.Length;

                if (brace && stopAtBrace)
                {
                    return Math.Min(i + 1, tokens.Length);
                }
            }
        }

        return tokens.Length;
    }

    /// <summary>括弧に対応する閉じ括弧の位置。</summary>
    private static int? Close(ImmutableArray<ShaderSyntaxToken> tokens, int open)
    {
        int depth = 0;

        for (int i = open; i < tokens.Length; i++)
        {
            if (tokens[i].Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken)
            {
                depth++;
            }
            else if (tokens[i].Kind is ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBracketToken && --depth == 0)
            {
                return i;
            }
        }

        return null;
    }

    /// <summary>&lt; に対応する &gt; の次の位置。</summary>
    private static int SkipAngles(ImmutableArray<ShaderSyntaxToken> tokens, int open)
    {
        int depth = 0;

        for (int i = open; i < tokens.Length; i++)
        {
            depth += tokens[i].Kind switch
            {
                ShaderSyntaxKind.LessThanToken => 1,
                ShaderSyntaxKind.GreaterThanToken => -1,
                ShaderSyntaxKind.GreaterThanGreaterThanToken => -2,
                _ => 0,
            };

            if (depth <= 0)
            {
                return i + 1;
            }
        }

        return tokens.Length;
    }
}
