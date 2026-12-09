using System.Collections.Immutable;
using Shaderlyn.CFamily;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Text;

namespace Shaderlyn.Wgsl.Parsing;

// WGSL のトークン列を、C 系の言語と共通の構文木 (CompilationUnitSyntax) に読む。
// 木の形は C 系の言語にそろえる。意味解析とルールを、HLSL・GLSL・Slang と同じものにするためである。WGSL の書き方は、次のように C 系のノードにする。
// var / let / const / override は変数の宣言。キーワード (と var<storage, read> の山括弧の中) と属性のトークンは修飾子にする。
// 型を書かなければ、型の名前をキーワードのトークンにする (Slang の let と同じ。型は意味解析が初期値から求める)。
// fn は関数の宣言。-> が無ければ void を返す。戻り値の属性 (-> @location(0)) は、関数の後ろの修飾 (セマンティクス) にする。
// 構造体のメンバーは、1 つずつ変数の宣言にする (区切りの , を終端のトークンにする)。
// if / while / switch の条件は、括弧を書かないので、欠けた括弧を補う。
// loop { … continuing { … } } は、条件が true の while にする。continuing の中身は、本体の最後のブロックにする。
// break if c; は、if (c) break; にする。
// case 1, 2: は、選ぶ値ごとの case の札にして、後ろにブロックを置く。
// テンプレートの山括弧は、WGSL の仕様の手順で見つける (template list discovery)。a < b と vec3<f32> は、名前を知らなくても、後ろのトークンから見分けられる。
// array<vec3<f32>> の >> は、2 つの > に分ける。
internal sealed class WgslParser
{
    private const int MaxReportedErrors = 100;

    private readonly ImmutableArray<ShaderSyntaxToken> _tokens;
    private readonly Dictionary<int, int> _templateEnds;
    private readonly Dictionary<string, string> _aliases;
    private readonly ImmutableArray<Diagnostic>.Builder _diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
    private readonly List<ShaderSyntaxToken> _unanalyzed = [];
    private int _index;
    private int _reportedErrors;
    private ShaderSyntaxToken? _lastErrorToken;

    // 解析ツールを作る。
    // tokens はプリプロセス後のトークン列。
    public WgslParser(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        List<ShaderSyntaxToken> list = MergeIntegerSuffixes(tokens.IsDefault ? [] : tokens);

        if (list.Count == 0 || list[^1].Kind != ShaderSyntaxKind.EndOfFileToken)
        {
            ShaderSyntaxToken? last = list.Count > 0 ? list[^1] : null;
            list.Add(last is not null
                ? new ShaderSyntaxToken(ShaderSyntaxKind.EndOfFileToken, last.Source, new TextSpan(last.Span.End, 0), string.Empty)
                : new ShaderSyntaxToken(ShaderSyntaxKind.EndOfFileToken, SourceText.From(string.Empty, "<空>"), new TextSpan(0, 0), string.Empty));
        }

        _templateEnds = DiscoverTemplates(list);
        _tokens = [.. list];
        _aliases = ScanAliases();
    }

    // 構文木にせずに読み飛ばした所に現れた識別子。
    public ImmutableArray<ShaderSyntaxToken> UnanalyzedIdentifiers => [.. _unanalyzed];

    // --------------------------------------------------------------------
    // トークンの下ごしらえ
    // --------------------------------------------------------------------

    // 整数の接尾辞 i (1i) を数のトークンに含める。C 系の字句解析は i を接尾辞として読まない。
    private static List<ShaderSyntaxToken> MergeIntegerSuffixes(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        List<ShaderSyntaxToken> list = new(tokens.Length + 1);

        for (int i = 0; i < tokens.Length; i++)
        {
            ShaderSyntaxToken token = tokens[i];

            if (token.Kind == ShaderSyntaxKind.NumericLiteralToken
                && i + 1 < tokens.Length
                && tokens[i + 1] is { Kind: ShaderSyntaxKind.IdentifierToken, Text: "i", FollowsWithoutSpace: true } suffix
                && ReferenceEquals(suffix.Source, token.Source)
                && suffix.Span.Start == token.Span.End)
            {
                list.Add(new ShaderSyntaxToken(
                    ShaderSyntaxKind.NumericLiteralToken, token.Source, new TextSpan(token.Span.Start, suffix.Span.End - token.Span.Start),
                    token.Text + "i", token.IsAtLineStart, token.LeadingTrivia, suffix.TrailingTrivia)
                {
                    FollowsWithoutSpace = token.FollowsWithoutSpace,
                });
                i++;
                continue;
            }

            list.Add(token);
        }

        return list;
    }

    // テンプレートの山括弧を見つける (WGSL の仕様の template list discovery)。
    // 開きの < の位置から、閉じの > の位置への対応。
    // 名前の後ろの < を候補にし、同じ括弧の深さで > が来れば山括弧とする。; ・ { ・ : ・代入の = は候補をすべて捨て、&& と || は今の深さの候補を捨てる。
    // 閉じの > が >> ・ >= ・ >>= の頭なら、トークンを分ける。
    private static Dictionary<int, int> DiscoverTemplates(List<ShaderSyntaxToken> tokens)
    {
        Dictionary<int, int> ends = [];
        List<(int Open, int Depth)> pending = [];
        int depth = 0;

        for (int i = 0; i < tokens.Count; i++)
        {
            ShaderSyntaxToken token = tokens[i];

            if (token.Kind == ShaderSyntaxKind.IdentifierToken
                && i + 1 < tokens.Count
                && tokens[i + 1].Kind == ShaderSyntaxKind.LessThanToken)
            {
                pending.Add((i + 1, depth));
                i++;
                continue;
            }

            switch (token.Kind)
            {
                case ShaderSyntaxKind.GreaterThanToken:
                    // -> の > は山括弧を閉じない。
                    if (i > 0 && tokens[i - 1].Kind == ShaderSyntaxKind.MinusToken && token.FollowsWithoutSpace)
                    {
                        break;
                    }

                    if (pending.Count > 0 && pending[^1].Depth == depth)
                    {
                        ends[pending[^1].Open] = i;
                        pending.RemoveAt(pending.Count - 1);
                    }

                    break;

                case ShaderSyntaxKind.GreaterThanGreaterThanToken
                    or ShaderSyntaxKind.GreaterThanEqualsToken
                    or ShaderSyntaxKind.GreaterThanGreaterThanEqualsToken:
                    if (pending.Count > 0 && pending[^1].Depth == depth)
                    {
                        // 頭の > を分けて、もう一度見る。
                        (ShaderSyntaxToken head, ShaderSyntaxToken rest) = Split(token);
                        tokens[i] = head;
                        tokens.Insert(i + 1, rest);
                        i--;
                        continue;
                    }

                    if (token.Kind == ShaderSyntaxKind.GreaterThanGreaterThanEqualsToken)
                    {
                        pending.Clear();
                        depth = 0;
                    }

                    break;

                case ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken:
                    depth++;
                    break;

                case ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBracketToken:
                    while (pending.Count > 0 && pending[^1].Depth >= depth)
                    {
                        pending.RemoveAt(pending.Count - 1);
                    }

                    depth = Math.Max(0, depth - 1);
                    break;

                case ShaderSyntaxKind.EqualsToken
                    or ShaderSyntaxKind.PlusEqualsToken or ShaderSyntaxKind.MinusEqualsToken
                    or ShaderSyntaxKind.AsteriskEqualsToken or ShaderSyntaxKind.SlashEqualsToken
                    or ShaderSyntaxKind.PercentEqualsToken or ShaderSyntaxKind.AmpersandEqualsToken
                    or ShaderSyntaxKind.BarEqualsToken or ShaderSyntaxKind.CaretEqualsToken
                    or ShaderSyntaxKind.LessThanLessThanEqualsToken
                    or ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken
                    or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.ColonToken:
                    pending.Clear();
                    depth = 0;
                    break;

                case ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken:
                    while (pending.Count > 0 && pending[^1].Depth == depth)
                    {
                        pending.RemoveAt(pending.Count - 1);
                    }

                    break;
            }
        }

        return ends;
    }

    // >> ・ >= ・ >>= を、頭の > と残りに分ける。
    private static (ShaderSyntaxToken First, ShaderSyntaxToken Remainder) Split(ShaderSyntaxToken token)
    {
        string restText = token.Text[1..];
        ShaderSyntaxKind restKind = restText switch
        {
            ">" => ShaderSyntaxKind.GreaterThanToken,
            "=" => ShaderSyntaxKind.EqualsToken,
            _ => ShaderSyntaxKind.GreaterThanEqualsToken,
        };

        ShaderSyntaxToken head = new(
            ShaderSyntaxKind.GreaterThanToken, token.Source, new TextSpan(token.Span.Start, 1), ">", token.IsAtLineStart, token.LeadingTrivia, [])
        {
            FollowsWithoutSpace = token.FollowsWithoutSpace,
        };
        ShaderSyntaxToken rest = new(
            restKind, token.Source, new TextSpan(token.Span.Start + 1, token.Span.Length - 1), restText, false, [], token.TrailingTrivia)
        {
            FollowsWithoutSpace = true,
        };

        return (head, rest);
    }

    // ファイルの直下の alias A = T; を先に読む。WGSL の宣言は順序に依らず使えるので、使う所より後ろにあってもよい。
    private Dictionary<string, string> ScanAliases()
    {
        Dictionary<string, (ShaderSyntaxToken Name, ImmutableArray<ShaderSyntaxToken> Arguments)> raw = new(StringComparer.Ordinal);
        int depth = 0;

        for (int i = 0; i < _tokens.Length; i++)
        {
            switch (_tokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenBraceToken:
                    depth++;
                    continue;
                case ShaderSyntaxKind.CloseBraceToken:
                    depth = Math.Max(0, depth - 1);
                    continue;
            }

            if (depth == 0
                && _tokens[i] is { Kind: ShaderSyntaxKind.IdentifierToken, Text: "alias" }
                && i + 3 < _tokens.Length
                && _tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                && _tokens[i + 2].Kind == ShaderSyntaxKind.EqualsToken
                && _tokens[i + 3].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                ImmutableArray<ShaderSyntaxToken> arguments = [];

                if (_templateEnds.TryGetValue(i + 4, out int end))
                {
                    arguments = [.. _tokens.Skip(i + 5).Take(end - i - 5)];
                }

                raw[_tokens[i + 1].Text] = (_tokens[i + 3], arguments);
            }
        }

        Dictionary<string, string> aliases = new(StringComparer.Ordinal);

        foreach ((string alias, (ShaderSyntaxToken name, ImmutableArray<ShaderSyntaxToken> arguments)) in raw)
        {
            string target = Canonicalize(name.Text, arguments) ?? name.Text;
            HashSet<string> seen = [alias];

            while (raw.TryGetValue(target, out (ShaderSyntaxToken Name, ImmutableArray<ShaderSyntaxToken> Arguments) next) && seen.Add(target))
            {
                target = Canonicalize(next.Name.Text, next.Arguments) ?? next.Name.Text;
            }

            aliases[alias] = target;
        }

        return aliases;
    }

    // 型引数を書いたベクトルと行列 (vec3<f32>、mat4x4<f16>) を、短い名前 (vec3f、mat4x4h) にする。短い名前の無いもの (vec3<bool>) は、型引数を付けた名前にする。
    // 短い名前。そう書けない型なら null。
    internal static string? Canonicalize(string name, ImmutableArray<ShaderSyntaxToken> arguments)
    {
        if (arguments is not [{ Kind: ShaderSyntaxKind.IdentifierToken } element])
        {
            return null;
        }

        bool vector = name is "vec2" or "vec3" or "vec4";
        bool matrix = name.Length == 6 && name.StartsWith("mat", StringComparison.Ordinal)
                      && name[3] is >= '2' and <= '4' && name[4] == 'x' && name[5] is >= '2' and <= '4';

        if (!vector && !matrix)
        {
            return null;
        }

        // 短い名前の無い要素の型は、型引数を付けたまま 1 つの名前にする (vec3<bool>)。
        string? suffix = element.Text switch
        {
            "f32" => "f",
            "f16" => "h",
            "i32" when vector => "i",
            "u32" when vector => "u",
            "bool" or "i64" or "u64" or "i16" or "u16" when vector => $"<{element.Text}>",
            "f64" => "<f64>",
            _ => null,
        };

        return suffix is null ? null : name + suffix;
    }

    // --------------------------------------------------------------------
    // ファイル
    // --------------------------------------------------------------------

    // ファイル全体を読む。
    // diagnostics は構文エラー。
    // 木の根。
    public CompilationUnitSyntax ParseCompilationUnit(out ImmutableArray<Diagnostic> diagnostics)
    {
        ImmutableArray<DeclarationSyntax>.Builder declarations = ImmutableArray.CreateBuilder<DeclarationSyntax>();

        while (Current.Kind != ShaderSyntaxKind.EndOfFileToken)
        {
            int start = _index;

            if (Current.Kind == ShaderSyntaxKind.SemicolonToken)
            {
                Advance();
                continue;
            }

            if (ParseGlobalDeclaration() is { } declaration)
            {
                declarations.Add(declaration);
            }

            if (_index == start)
            {
                declarations.Add(Recover(DescribeExpected("宣言")));
            }
        }

        diagnostics = _diagnostics.ToImmutable();
        return new CompilationUnitSyntax(declarations.ToImmutable(), Current)
        {
            TypeAliases = System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(_aliases, StringComparer.Ordinal),
        };
    }

    // ファイルの直下の宣言を 1 つ読む。
    private DeclarationSyntax? ParseGlobalDeclaration()
    {
        if (Current.Kind == ShaderSyntaxKind.IdentifierToken)
        {
            switch (Current.Text)
            {
                case "enable" or "requires" or "diagnostic" when Peek(1).Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.OpenParenToken:
                    return SkipToSemicolon(markNames: false);

                case "const_assert":
                    return SkipToSemicolon(markNames: true);

                case "alias":
                    return ParseAlias();

                case "struct":
                    return ParseStruct();
            }
        }

        ImmutableArray<AttributeSyntax> attributes = ParseAttributes();

        if (Current.Kind == ShaderSyntaxKind.IdentifierToken)
        {
            switch (Current.Text)
            {
                case "fn":
                    return ParseFunction(attributes);

                case "var" or "let" or "const" or "override":
                    return ParseVariable(AttributeTokens(attributes));
            }
        }

        return attributes.IsEmpty ? null : Recover(DescribeExpected("宣言"), [.. AttributeTokens(attributes)]);
    }

    // alias A = T; を読む。
    private DeclarationSyntax ParseAlias()
    {
        ShaderSyntaxToken keyword = Advance();
        ImmutableArray<ShaderSyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        tokens.Add(ExpectName("別名"));
        tokens.Add(Expect(ShaderSyntaxKind.EqualsToken, "'='"));
        tokens.AddRange(ParseType().DescendantTokens());
        return new TypedefDeclarationSyntax(keyword, tokens.ToImmutable(), Expect(ShaderSyntaxKind.SemicolonToken, "';'"));
    }

    // struct S { a: f32, @location(0) b: vec4f, } を読む。
    private DeclarationSyntax ParseStruct()
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken name = ExpectName("構造体の名前");
        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");
        ImmutableArray<DeclarationSyntax>.Builder members = ImmutableArray.CreateBuilder<DeclarationSyntax>();

        while (Current.Kind is not (ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.EndOfFileToken))
        {
            int start = _index;
            ImmutableArray<ShaderSyntaxToken> modifiers = AttributeTokens(ParseAttributes());
            ShaderSyntaxToken member = ExpectName("メンバーの名前");
            _ = Expect(ShaderSyntaxKind.ColonToken, "':'");
            TypeSyntax type = ParseType();
            ShaderSyntaxToken separator = Current.Kind == ShaderSyntaxKind.CommaToken
                ? Advance()
                : Current.Kind == ShaderSyntaxKind.CloseBraceToken
                    ? CreateMissingToken(ShaderSyntaxKind.CommaToken)
                    : Expect(ShaderSyntaxKind.CommaToken, "','");

            members.Add(new VariableDeclarationSyntax(
                modifiers, type, [ShaderNodeOrTokenEntry.FromNode(new VariableDeclaratorSyntax(member, [], [], null, null))], separator));

            if (_index == start)
            {
                Advance();
            }
            else if (separator.IsMissing && Current.Kind != ShaderSyntaxKind.CloseBraceToken)
            {
                SkipUntil(ShaderSyntaxKind.CommaToken, ShaderSyntaxKind.CloseBraceToken);
                if (Current.Kind == ShaderSyntaxKind.CommaToken)
                {
                    Advance();
                }
            }
        }

        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");
        ShaderSyntaxToken semicolon = Current.Kind == ShaderSyntaxKind.SemicolonToken ? Advance() : CreateMissingToken(ShaderSyntaxKind.SemicolonToken);
        return new StructDeclarationSyntax(keyword, name, openBrace, members.ToImmutable(), closeBrace, [], semicolon);
    }

    // @vertex fn main(@location(0) p: vec3f) -> @builtin(position) vec4f { … } を読む。
    private DeclarationSyntax ParseFunction(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken name = ExpectName("関数の名前");
        ShaderSyntaxToken openParen = Expect(ShaderSyntaxKind.OpenParenToken, "'('");
        ImmutableArray<ShaderNodeOrTokenEntry>.Builder parameters = ImmutableArray.CreateBuilder<ShaderNodeOrTokenEntry>();

        while (!openParen.IsMissing && Current.Kind is not (ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.EndOfFileToken))
        {
            int start = _index;
            ImmutableArray<ShaderSyntaxToken> modifiers = AttributeTokens(ParseAttributes());
            ShaderSyntaxToken parameter = ExpectName("引数の名前");
            _ = Expect(ShaderSyntaxKind.ColonToken, "':'");
            TypeSyntax type = ParseType();
            parameters.Add(ShaderNodeOrTokenEntry.FromNode(new ParameterSyntax(modifiers, type, parameter, [], [], null, null)));

            if (Current.Kind == ShaderSyntaxKind.CommaToken)
            {
                parameters.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));
                continue;
            }

            if (Current.Kind != ShaderSyntaxKind.CloseParenToken)
            {
                ReportError(DescribeExpected("',' か ')'"));
                SkipUntil(ShaderSyntaxKind.CloseParenToken, ShaderSyntaxKind.OpenBraceToken);
            }

            if (_index == start)
            {
                Advance();
            }
        }

        ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
        TypeSyntax returnType = MakeType(new ShaderSyntaxToken(ShaderSyntaxKind.IdentifierToken, keyword.Source, new TextSpan(keyword.Span.Start, 0), "void"));
        ImmutableArray<SemanticSyntax> semantics = [];

        if (IsArrow())
        {
            Advance();
            Advance();
            semantics = [.. ParseAttributes().Select(a => new SemanticSyntax(a.OpenBracket, a.NameToken, a.OpenParen, a.ArgumentTokens, a.CloseParen))];
            returnType = ParseType();
        }

        BlockStatementSyntax? body = null;

        if (Current.Kind == ShaderSyntaxKind.OpenBraceToken)
        {
            body = ParseBlock();
        }
        else
        {
            ReportError(DescribeExpected("'{'"));
        }

        return new FunctionDeclarationSyntax(
            attributes, [keyword], returnType, name, openParen, parameters.ToImmutable(), closeParen, semantics, body,
            body is null ? CreateMissingToken(ShaderSyntaxKind.SemicolonToken) : null);
    }

    // var<private> x: f32 = 1.0; ・ let y = 2; ・ const N = 4u; ・ override k: f32; を読む。
    // prefix は前に書いた属性のトークン。
    // requireSemicolon は; を読むか (for の初期化の宣言も ; で終わる)。
    private VariableDeclarationSyntax ParseVariable(ImmutableArray<ShaderSyntaxToken> prefix, bool requireSemicolon = true)
    {
        ShaderSyntaxToken keyword = Advance();
        ImmutableArray<ShaderSyntaxToken>.Builder modifiers = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();
        modifiers.AddRange(prefix);
        modifiers.Add(keyword);

        if (Current.Kind == ShaderSyntaxKind.LessThanToken && _templateEnds.TryGetValue(_index, out int end))
        {
            while (_index <= end)
            {
                // アドレス空間とアクセスの指定 (var<storage, read>) は名前だけで、型引数を書けない (var<private<x>> は誤り)。
                if (_index > 0 && _index < end && Current.Kind == ShaderSyntaxKind.IdentifierToken && _templateEnds.ContainsKey(_index + 1))
                {
                    ReportErrorAt(Current, $"'{Current.Text}' に型引数は書けません。");
                }

                modifiers.Add(Advance());
            }
        }

        ShaderSyntaxToken name = ExpectName("変数の名前");
        TypeSyntax type = MakeType(keyword);
        bool typed = false;

        if (Current.Kind == ShaderSyntaxKind.ColonToken)
        {
            Advance();
            type = ParseType();
            typed = true;
        }

        ShaderSyntaxToken? equals = null;
        ExpressionSyntax? initializer = null;

        if (Current.Kind == ShaderSyntaxKind.EqualsToken)
        {
            equals = Advance();
            initializer = ParseExpression();
        }

        // var x; (型も初期値も無い) は型が決まらない。let と const は初期値が要る。
        if (!name.IsMissing && initializer is null)
        {
            if (!typed && keyword.Text is "var" or "override")
            {
                ReportErrorAt(name, $"'{name.Text}' の宣言には、型か初期値が必要です。");
            }
            else if (keyword.Text is "let" or "const")
            {
                ReportErrorAt(name, $"{keyword.Text} の '{name.Text}' には初期値が必要です。");
            }
        }

        ShaderSyntaxToken semicolon = requireSemicolon ? ExpectSemicolon() : CreateMissingToken(ShaderSyntaxKind.SemicolonToken);
        VariableDeclaratorSyntax declarator = new(name, [], [], equals, initializer);
        return new VariableDeclarationSyntax(modifiers.ToImmutable(), type, [ShaderNodeOrTokenEntry.FromNode(declarator)], semicolon);
    }

    // --------------------------------------------------------------------
    // 型と属性
    // --------------------------------------------------------------------

    // 型 (f32、vec3<f32>、array<f32, 4>、ptr<function, i32>) を読む。
    private TypeSyntax ParseType()
    {
        if (Current.Kind != ShaderSyntaxKind.IdentifierToken)
        {
            ReportError(DescribeExpected("型"));
            return MakeType(CreateMissingToken(ShaderSyntaxKind.IdentifierToken));
        }

        ShaderSyntaxToken name = Advance();
        ShaderSyntaxToken? openAngle = null;
        ShaderSyntaxToken? closeAngle = null;
        ImmutableArray<ShaderSyntaxToken> arguments = [];

        if (Current.Kind == ShaderSyntaxKind.LessThanToken && _templateEnds.TryGetValue(_index, out int end))
        {
            openAngle = Advance();
            ImmutableArray<ShaderSyntaxToken>.Builder builder = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

            while (_index < end)
            {
                builder.Add(Advance());
            }

            arguments = builder.ToImmutable();
            closeAngle = Advance();
        }

        string? canonical = Canonicalize(name.Text, arguments);
        string? aliasOf = arguments.IsEmpty && _aliases.TryGetValue(name.Text, out string? target) ? target : null;
        return new TypeSyntax([], name, [], openAngle, arguments, closeAngle, aliasOf, canonical);
    }

    // 名前のトークンだけの型を作る。
    private static TypeSyntax MakeType(ShaderSyntaxToken name) => new([], name, [], null, [], null, null, null);

    // 属性 (@group(0)、@vertex、@workgroup_size(8, 8)) を並びの終わりまで読む。
    // C 系の属性のノードにする。@ を開きの角括弧の位置に置き、閉じの角括弧は欠けたものにする。
    private ImmutableArray<AttributeSyntax> ParseAttributes()
    {
        ImmutableArray<AttributeSyntax>.Builder attributes = ImmutableArray.CreateBuilder<AttributeSyntax>();

        while (IsAt())
        {
            ShaderSyntaxToken at = Advance();
            ShaderSyntaxToken name = Expect(ShaderSyntaxKind.IdentifierToken, "属性の名前");
            ShaderSyntaxToken? openParen = null;
            ShaderSyntaxToken? closeParen = null;
            ImmutableArray<ShaderSyntaxToken>.Builder arguments = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

            if (Current.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                openParen = Advance();
                int depth = 0;

                while (Current.Kind != ShaderSyntaxKind.EndOfFileToken && !(depth == 0 && Current.Kind == ShaderSyntaxKind.CloseParenToken))
                {
                    depth += Current.Kind switch
                    {
                        ShaderSyntaxKind.OpenParenToken => 1,
                        ShaderSyntaxKind.CloseParenToken => -1,
                        _ => 0,
                    };
                    arguments.Add(Advance());
                }

                closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
            }

            attributes.Add(new AttributeSyntax(at, name, openParen, arguments.ToImmutable(), closeParen, CreateMissingToken(ShaderSyntaxKind.CloseBracketToken)));
        }

        return attributes.ToImmutable();
    }

    // 属性のトークンを並べる (変数・引数・メンバーの修飾子にする)。
    private static ImmutableArray<ShaderSyntaxToken> AttributeTokens(ImmutableArray<AttributeSyntax> attributes)
        => [.. attributes.SelectMany(a => a.DescendantTokens()).Where(t => !t.IsMissing)];

    // --------------------------------------------------------------------
    // 文
    // --------------------------------------------------------------------

    // { … } を読む。
    private BlockStatementSyntax ParseBlock()
    {
        ShaderSyntaxToken openBrace = ExpectOpenBrace();
        ImmutableArray<StatementSyntax> statements = ParseStatements();
        _braceDepth--;
        return new BlockStatementSyntax(openBrace, statements, Expect(ShaderSyntaxKind.CloseBraceToken, "'}'"));
    }

    // 波括弧の入れ子の深さ (関数の本体が 1)。naga は 127 までしか読まない。
    private int _braceDepth;

    // 今読んでいる continuing のブロックの深さ。continuing の外なら 0。break if はこの深さでだけ書ける。
    private int _continuingDepth;

    // 文の並びを開く { を読み、入れ子の深さを 1 つ増やす (閉じるときに呼び手が減らす)。
    private ShaderSyntaxToken ExpectOpenBrace()
    {
        ShaderSyntaxToken openBrace = Expect(ShaderSyntaxKind.OpenBraceToken, "'{'");

        if (++_braceDepth == MaxBraceDepth + 1 && !openBrace.IsMissing)
        {
            ReportErrorAt(openBrace, $"波括弧の入れ子が深すぎます ({MaxBraceDepth} まで)。");
        }

        return openBrace;
    }

    private const int MaxBraceDepth = 127;

    // } の手前までの文を読む。
    private ImmutableArray<StatementSyntax> ParseStatements(bool inLoop = false)
    {
        ImmutableArray<StatementSyntax>.Builder statements = ImmutableArray.CreateBuilder<StatementSyntax>();

        while (Current.Kind is not (ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.EndOfFileToken))
        {
            int start = _index;

            // loop の最後の continuing { … }。本体の最後のブロックにする。
            if (inLoop && CurrentText("continuing") && (Peek(1).Kind == ShaderSyntaxKind.OpenBraceToken || IsAt(1)))
            {
                Advance();
                _ = ParseAttributes();
                int outer = _continuingDepth;
                _continuingDepth = _braceDepth + 1;
                statements.Add(ParseBlock());
                _continuingDepth = outer;
                continue;
            }

            statements.Add(ParseStatement());

            if (_index == start)
            {
                ReportError(DescribeExpected("文"));
                statements.Add(new IncompleteStatementSyntax([Advance()]));
            }
        }

        return statements.ToImmutable();
    }

    // 文を 1 つ読む。
    private StatementSyntax ParseStatement()
    {
        ImmutableArray<AttributeSyntax> attributes = ParseAttributes();

        switch (Current.Kind)
        {
            case ShaderSyntaxKind.OpenBraceToken:
                return ParseBlock();

            case ShaderSyntaxKind.SemicolonToken:
                return new EmptyStatementSyntax(Advance());

            case ShaderSyntaxKind.IdentifierToken:
                switch (Current.Text)
                {
                    case "var" or "let" or "const":
                        return new LocalDeclarationStatementSyntax(ParseVariable(AttributeTokens(attributes)));

                    case "return":
                    {
                        ShaderSyntaxToken keyword = Advance();
                        ExpressionSyntax? value = Current.Kind == ShaderSyntaxKind.SemicolonToken ? null : ParseExpression();
                        return new ReturnStatementSyntax(keyword, value, ExpectSemicolon());
                    }

                    case "if":
                        return ParseIf(attributes);

                    case "switch":
                        return ParseSwitch(attributes);

                    case "loop":
                        return ParseLoop(attributes);

                    case "for":
                        return ParseFor(attributes);

                    case "while":
                    {
                        ShaderSyntaxToken keyword = Advance();
                        ShaderSyntaxToken openParen = CreateMissingToken(ShaderSyntaxKind.OpenParenToken);
                        ExpressionSyntax condition = ParseExpression();
                        ShaderSyntaxToken closeParen = CreateMissingToken(ShaderSyntaxKind.CloseParenToken);
                        return new WhileStatementSyntax(attributes, keyword, openParen, condition, closeParen, ParseBlock());
                    }

                    case "break" when Peek(1) is { Kind: ShaderSyntaxKind.IdentifierToken, Text: "if" }:
                    {
                        // break if c; → if (c) break;。continuing のブロックの直下にだけ書ける。
                        if (_continuingDepth != _braceDepth)
                        {
                            ReportErrorAt(Current, "break if は loop の continuing のブロックの中にだけ書けます。");
                        }

                        ShaderSyntaxToken keyword = Advance();
                        Advance();
                        ShaderSyntaxToken openParen = CreateMissingToken(ShaderSyntaxKind.OpenParenToken);
                        ExpressionSyntax condition = ParseExpression();
                        ShaderSyntaxToken closeParen = CreateMissingToken(ShaderSyntaxKind.CloseParenToken);
                        ShaderSyntaxToken semicolon = ExpectSemicolon();
                        ShaderSyntaxToken jump = new(ShaderSyntaxKind.IdentifierToken, keyword.Source, new TextSpan(semicolon.Span.Start, 0), "break", isMissing: true);
                        return new IfStatementSyntax([], keyword, openParen, condition, closeParen, new JumpStatementSyntax(jump, semicolon), null, null);
                    }

                    case "break" or "continue" or "discard":
                        return new JumpStatementSyntax(Advance(), ExpectSemicolon());

                    // const_assert c; は、組み込みの const_assert を呼ぶ形にする (括弧は補う)。
                    case "const_assert":
                    {
                        ShaderSyntaxToken keyword = Advance();
                        ShaderSyntaxToken openParen = CreateMissingToken(ShaderSyntaxKind.OpenParenToken);
                        ExpressionSyntax condition = ParseExpression();
                        ShaderSyntaxToken closeParen = CreateMissingToken(ShaderSyntaxKind.CloseParenToken);
                        InvocationExpressionSyntax assertion = new(
                            new IdentifierExpressionSyntax(keyword), openParen, [ShaderNodeOrTokenEntry.FromNode(condition)], closeParen);
                        return new ExpressionStatementSyntax(assertion, ExpectSemicolon());
                    }
                }

                break;
        }

        int start = _index;
        ShaderSyntaxToken first = Current;
        ExpressionSyntax? simple = ParseSimpleStatement();

        if (simple is null || _index == start)
        {
            return new IncompleteStatementSyntax([]);
        }

        // 式だけの文は、関数の呼び出しに限る (3 + 5; や (f()); は書けない)。
        if (simple is not (AssignmentExpressionSyntax or PostfixUnaryExpressionSyntax or InvocationExpressionSyntax))
        {
            ReportErrorAt(first, "文として書けるのは、代入・増減・関数の呼び出しだけです。");
        }

        return new ExpressionStatementSyntax(simple, ExpectSemicolon());
    }

    // 代入・増減・呼び出しの文 (; を除く) を読む。for の初期化と更新にも使う。
    private ExpressionSyntax? ParseSimpleStatement()
    {
        if (!StartsExpression())
        {
            return null;
        }

        // _ = e; (値を捨てる)。_ は名前ではないので、名前の参照にしない。
        ExpressionSyntax left = CurrentText("_") && Peek(1).Kind == ShaderSyntaxKind.EqualsToken
            ? new IncompleteExpressionSyntax([Advance()])
            : ParseExpression();

        switch (Current.Kind)
        {
            case ShaderSyntaxKind.EqualsToken
                or ShaderSyntaxKind.PlusEqualsToken or ShaderSyntaxKind.MinusEqualsToken
                or ShaderSyntaxKind.AsteriskEqualsToken or ShaderSyntaxKind.SlashEqualsToken
                or ShaderSyntaxKind.PercentEqualsToken or ShaderSyntaxKind.AmpersandEqualsToken
                or ShaderSyntaxKind.BarEqualsToken or ShaderSyntaxKind.CaretEqualsToken
                or ShaderSyntaxKind.LessThanLessThanEqualsToken or ShaderSyntaxKind.GreaterThanGreaterThanEqualsToken:
            {
                ShaderSyntaxToken op = Advance();
                return new AssignmentExpressionSyntax(left, op, ParseExpression());
            }

            case ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken:
                return new PostfixUnaryExpressionSyntax(left, Advance());
        }

        return left;
    }

    // if c { … } else if d { … } else { … } を読む。
    private IfStatementSyntax ParseIf(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken openParen = CreateMissingToken(ShaderSyntaxKind.OpenParenToken);
        ExpressionSyntax condition = ParseExpression();
        ShaderSyntaxToken closeParen = CreateMissingToken(ShaderSyntaxKind.CloseParenToken);
        BlockStatementSyntax then = ParseBlock();
        ShaderSyntaxToken? elseKeyword = null;
        StatementSyntax? otherwise = null;

        if (CurrentText("else"))
        {
            elseKeyword = Advance();
            otherwise = CurrentText("if") ? ParseIf([]) : ParseBlock();
        }

        return new IfStatementSyntax(attributes, keyword, openParen, condition, closeParen, then, elseKeyword, otherwise);
    }

    // switch e { case 1, 2: { … } default { … } } を読む。
    private SwitchStatementSyntax ParseSwitch(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken openParen = CreateMissingToken(ShaderSyntaxKind.OpenParenToken);
        ExpressionSyntax value = ParseExpression();
        ShaderSyntaxToken closeParen = CreateMissingToken(ShaderSyntaxKind.CloseParenToken);
        _ = ParseAttributes();
        ShaderSyntaxToken openBrace = ExpectOpenBrace();
        ImmutableArray<StatementSyntax>.Builder statements = ImmutableArray.CreateBuilder<StatementSyntax>();

        while (Current.Kind is not (ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.EndOfFileToken))
        {
            int start = _index;

            if (CurrentText("case"))
            {
                ShaderSyntaxToken label = Advance();
                List<(ShaderSyntaxToken Keyword, ExpressionSyntax? Value)> selectors = [];

                while (true)
                {
                    if (CurrentText("default"))
                    {
                        selectors.Add((Advance(), null));
                    }
                    else
                    {
                        selectors.Add((label, ParseExpression()));
                    }

                    if (Current.Kind != ShaderSyntaxKind.CommaToken)
                    {
                        break;
                    }

                    label = Advance();

                    if (Current.Kind is ShaderSyntaxKind.ColonToken or ShaderSyntaxKind.OpenBraceToken)
                    {
                        break;
                    }
                }

                ShaderSyntaxToken colon = Current.Kind == ShaderSyntaxKind.ColonToken ? Advance() : CreateMissingToken(ShaderSyntaxKind.ColonToken);

                for (int i = 0; i < selectors.Count; i++)
                {
                    statements.Add(new SwitchLabelStatementSyntax(
                        selectors[i].Keyword, selectors[i].Value, i == selectors.Count - 1 ? colon : CreateMissingToken(ShaderSyntaxKind.ColonToken)));
                }

                _ = ParseAttributes();
                statements.Add(ParseBlock());
            }
            else if (CurrentText("default"))
            {
                ShaderSyntaxToken label = Advance();
                ShaderSyntaxToken colon = Current.Kind == ShaderSyntaxKind.ColonToken ? Advance() : CreateMissingToken(ShaderSyntaxKind.ColonToken);
                statements.Add(new SwitchLabelStatementSyntax(label, null, colon));
                _ = ParseAttributes();
                statements.Add(ParseBlock());
            }
            else
            {
                ReportError(DescribeExpected("'case' か 'default'"));
            }

            if (_index == start)
            {
                statements.Add(new IncompleteStatementSyntax([Advance()]));
            }
        }

        _braceDepth--;
        ShaderSyntaxToken closeBrace = Expect(ShaderSyntaxKind.CloseBraceToken, "'}'");
        return new SwitchStatementSyntax(attributes, keyword, openParen, value, closeParen, openBrace, statements.ToImmutable(), closeBrace);
    }

    // loop { … continuing { … break if c; } } を読む。条件が true の while にする。
    private WhileStatementSyntax ParseLoop(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        _ = ParseAttributes();
        ShaderSyntaxToken openParen = CreateMissingToken(ShaderSyntaxKind.OpenParenToken);
        ShaderSyntaxToken alwaysTrue = new(ShaderSyntaxKind.IdentifierToken, keyword.Source, new TextSpan(keyword.Span.End, 0), "true", isMissing: true);
        ShaderSyntaxToken closeParen = CreateMissingToken(ShaderSyntaxKind.CloseParenToken);

        ShaderSyntaxToken openBrace = ExpectOpenBrace();
        ImmutableArray<StatementSyntax> statements = ParseStatements(inLoop: true);
        _braceDepth--;
        BlockStatementSyntax body = new(openBrace, statements, Expect(ShaderSyntaxKind.CloseBraceToken, "'}'"));

        return new WhileStatementSyntax(attributes, keyword, openParen, new IdentifierExpressionSyntax(alwaysTrue), closeParen, body);
    }

    // for (var i = 0; i < n; i++) { … } を読む。
    private ForStatementSyntax ParseFor(ImmutableArray<AttributeSyntax> attributes)
    {
        ShaderSyntaxToken keyword = Advance();
        ShaderSyntaxToken openParen = Expect(ShaderSyntaxKind.OpenParenToken, "'('");
        ShaderSyntaxNode? initializer = null;
        ShaderSyntaxToken? firstSemicolon = null;

        if (Current.Kind == ShaderSyntaxKind.IdentifierToken && Current.Text is "var" or "let" or "const")
        {
            initializer = ParseVariable([]);
        }
        else
        {
            initializer = ParseSimpleStatement();
            firstSemicolon = ExpectSemicolon();
        }

        ExpressionSyntax? condition = Current.Kind == ShaderSyntaxKind.SemicolonToken ? null : ParseExpression();
        ShaderSyntaxToken secondSemicolon = ExpectSemicolon();
        ImmutableArray<ShaderNodeOrTokenEntry> incrementors = [];

        if (Current.Kind != ShaderSyntaxKind.CloseParenToken && ParseSimpleStatement() is { } update)
        {
            incrementors = [ShaderNodeOrTokenEntry.FromNode(update)];
        }

        ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
        return new ForStatementSyntax(attributes, keyword, openParen, initializer, firstSemicolon, condition, secondSemicolon, incrementors, closeParen, ParseBlock());
    }

    // --------------------------------------------------------------------
    // 式
    // --------------------------------------------------------------------

    // 式を読む。
    private ExpressionSyntax ParseExpression() => ParseBinary(1);

    // 二項演算子の優先順位。演算子でなければ 0。
    private static int Precedence(ShaderSyntaxKind kind) => kind switch
    {
        ShaderSyntaxKind.BarBarToken => 1,
        ShaderSyntaxKind.AmpersandAmpersandToken => 2,
        ShaderSyntaxKind.BarToken => 3,
        ShaderSyntaxKind.CaretToken => 4,
        ShaderSyntaxKind.AmpersandToken => 5,
        ShaderSyntaxKind.EqualsEqualsToken or ShaderSyntaxKind.ExclamationEqualsToken => 6,
        ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken
            or ShaderSyntaxKind.LessThanEqualsToken or ShaderSyntaxKind.GreaterThanEqualsToken => 7,
        ShaderSyntaxKind.LessThanLessThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken => 8,
        ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken => 9,
        ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.SlashToken or ShaderSyntaxKind.PercentToken => 10,
        _ => 0,
    };

    private ExpressionSyntax ParseBinary(int minimum)
    {
        ExpressionSyntax left = ParseUnary();

        while (Precedence(Current.Kind) is var precedence && precedence >= minimum && !IsArrow())
        {
            ShaderSyntaxToken op = Advance();
            ExpressionSyntax right = ParseBinary(precedence + 1);
            left = new BinaryExpressionSyntax(left, op, right);
        }

        return left;
    }

    private ExpressionSyntax ParseUnary()
    {
        if (Current.Kind is ShaderSyntaxKind.MinusToken or ShaderSyntaxKind.ExclamationToken or ShaderSyntaxKind.TildeToken
            or ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.AmpersandToken)
        {
            ShaderSyntaxToken op = Advance();
            return new PrefixUnaryExpressionSyntax(op, ParseUnary());
        }

        // && は & を 2 つ並べたもの (&&x は &(&x))。C 系の字句解析は 1 つのトークンにする。
        if (Current.Kind == ShaderSyntaxKind.AmpersandAmpersandToken)
        {
            ShaderSyntaxToken op = Advance();
            return new PrefixUnaryExpressionSyntax(op, ParseUnary());
        }

        return ParsePostfix(ParsePrimary());
    }

    private ExpressionSyntax ParsePostfix(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (Current.Kind)
            {
                case ShaderSyntaxKind.OpenBracketToken:
                {
                    ShaderSyntaxToken open = Advance();
                    ExpressionSyntax index = ParseExpression();
                    expression = new ElementAccessExpressionSyntax(expression, open, index, Expect(ShaderSyntaxKind.CloseBracketToken, "']'"));
                    continue;
                }

                case ShaderSyntaxKind.DotToken:
                {
                    ShaderSyntaxToken dot = Advance();
                    expression = new MemberAccessExpressionSyntax(expression, dot, Expect(ShaderSyntaxKind.IdentifierToken, "メンバーの名前"));
                    continue;
                }
            }

            return expression;
        }
    }

    private ExpressionSyntax ParsePrimary()
    {
        switch (Current.Kind)
        {
            case ShaderSyntaxKind.NumericLiteralToken:
                return new LiteralExpressionSyntax(Advance());

            case ShaderSyntaxKind.OpenParenToken:
            {
                ShaderSyntaxToken open = Advance();
                ExpressionSyntax inner = ParseExpression();
                return new ParenthesizedExpressionSyntax(open, inner, Expect(ShaderSyntaxKind.CloseParenToken, "')'"));
            }

            case ShaderSyntaxKind.IdentifierToken:
            {
                ShaderSyntaxToken name = Advance();
                ShaderSyntaxToken? openAngle = null;
                ShaderSyntaxToken? closeAngle = null;
                ImmutableArray<ShaderSyntaxToken> arguments = [];

                if (Current.Kind == ShaderSyntaxKind.LessThanToken && _templateEnds.TryGetValue(_index, out int end))
                {
                    openAngle = Advance();
                    ImmutableArray<ShaderSyntaxToken>.Builder builder = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

                    while (_index < end)
                    {
                        builder.Add(Advance());
                    }

                    arguments = builder.ToImmutable();
                    closeAngle = Advance();
                }

                if (Current.Kind == ShaderSyntaxKind.OpenParenToken)
                {
                    ShaderSyntaxToken openParen = Advance();
                    ImmutableArray<ShaderNodeOrTokenEntry> callArguments = ParseArguments();
                    ShaderSyntaxToken closeParen = Expect(ShaderSyntaxKind.CloseParenToken, "')'");
                    ShaderSyntaxToken target = name;

                    // vec3<f32>(…) は vec3f(…) と同じ。呼び出す名前を短い名前にして、型引数を書かない呼び出しにする
                    // (型引数を書いた呼び出しの型は、意味解析が主張しない)。
                    if (Canonicalize(name.Text, arguments) is { } canonical)
                    {
                        target = new ShaderSyntaxToken(name.Kind, name.Source, name.Span, canonical, name.IsAtLineStart, name.LeadingTrivia, name.TrailingTrivia)
                        {
                            FollowsWithoutSpace = name.FollowsWithoutSpace,
                        };
                        openAngle = null;
                        closeAngle = null;
                        arguments = [];
                    }

                    return new InvocationExpressionSyntax(new IdentifierExpressionSyntax(target), openParen, callArguments, closeParen, openAngle, arguments, closeAngle);
                }

                return openAngle is not null
                    ? new GenericNameExpressionSyntax(name, openAngle, arguments, closeAngle!)
                    : new IdentifierExpressionSyntax(name);
            }
        }

        ReportError(DescribeExpected("式"));
        return new IncompleteExpressionSyntax([CreateMissingToken(ShaderSyntaxKind.IdentifierToken)]);
    }

    // 呼び出しの引数を、) の手前まで読む (最後の , は書いてよい)。
    private ImmutableArray<ShaderNodeOrTokenEntry> ParseArguments()
    {
        ImmutableArray<ShaderNodeOrTokenEntry>.Builder arguments = ImmutableArray.CreateBuilder<ShaderNodeOrTokenEntry>();

        while (Current.Kind is not (ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.EndOfFileToken))
        {
            int start = _index;
            arguments.Add(ShaderNodeOrTokenEntry.FromNode(ParseExpression()));

            if (Current.Kind != ShaderSyntaxKind.CommaToken)
            {
                break;
            }

            arguments.Add(ShaderNodeOrTokenEntry.FromToken(Advance()));

            if (_index == start)
            {
                break;
            }
        }

        return arguments.ToImmutable();
    }

    // 今の位置から式が始まるか。
    private bool StartsExpression()
        => Current.Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.NumericLiteralToken or ShaderSyntaxKind.OpenParenToken
            or ShaderSyntaxKind.MinusToken or ShaderSyntaxKind.ExclamationToken or ShaderSyntaxKind.TildeToken
            or ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.AmpersandToken or ShaderSyntaxKind.AmpersandAmpersandToken;

    // --------------------------------------------------------------------
    // 立て直しとトークンの操作
    // --------------------------------------------------------------------

    // ; までを読み飛ばして、1 つの宣言にする。
    private IncompleteDeclarationSyntax SkipToSemicolon(bool markNames)
    {
        ImmutableArray<ShaderSyntaxToken>.Builder tokens = ImmutableArray.CreateBuilder<ShaderSyntaxToken>();

        while (Current.Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EndOfFileToken))
        {
            tokens.Add(Advance());
        }

        tokens.Add(ExpectSemicolon());

        if (markNames)
        {
            _unanalyzed.AddRange(tokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken));
        }

        return new IncompleteDeclarationSyntax(tokens.ToImmutable());
    }

    // 構文エラーを報告し、次の宣言の始まりまで読み飛ばす。
    private IncompleteDeclarationSyntax Recover(string message, IEnumerable<ShaderSyntaxToken>? prefix = null)
    {
        ReportError(message);
        List<ShaderSyntaxToken> tokens = [.. prefix ?? []];
        int depth = 0;

        do
        {
            ShaderSyntaxToken token = Advance();
            tokens.Add(token);

            depth += token.Kind switch
            {
                ShaderSyntaxKind.OpenBraceToken => 1,
                ShaderSyntaxKind.CloseBraceToken => -1,
                _ => 0,
            };

            if (depth <= 0 && token.Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CloseBraceToken)
            {
                break;
            }
        }
        while (Current.Kind != ShaderSyntaxKind.EndOfFileToken
               && !(depth == 0 && (IsAt() || Current is { Kind: ShaderSyntaxKind.IdentifierToken, IsAtLineStart: true, Text: "fn" or "struct" or "var" or "const" or "override" or "alias" })));

        _unanalyzed.AddRange(tokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken));
        return new IncompleteDeclarationSyntax([.. tokens]);
    }

    // 指定の種類のトークンの手前まで (括弧の中は飛ばして) 読み飛ばす。
    private void SkipUntil(params ShaderSyntaxKind[] kinds)
    {
        int depth = 0;

        while (Current.Kind != ShaderSyntaxKind.EndOfFileToken && !(depth == 0 && kinds.Contains(Current.Kind)))
        {
            depth += Current.Kind switch
            {
                ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.OpenBracketToken => 1,
                ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBraceToken or ShaderSyntaxKind.CloseBracketToken => -1,
                _ => 0,
            };

            if (depth < 0)
            {
                return;
            }

            _unanalyzed.Add(Advance());
        }
    }

    private ShaderSyntaxToken Current => _tokens[Math.Min(_index, _tokens.Length - 1)];

    private ShaderSyntaxToken Peek(int offset) => _tokens[Math.Clamp(_index + offset, 0, _tokens.Length - 1)];

    private ShaderSyntaxToken Advance()
    {
        ShaderSyntaxToken token = Current;

        if (_index < _tokens.Length - 1)
        {
            _index++;
        }

        return token;
    }

    private bool CurrentText(string text) => Current.Kind == ShaderSyntaxKind.IdentifierToken && Current.Text == text;

    // 今の位置 (から offset 先) が属性の @ か。
    private bool IsAt(int offset = 0) => Peek(offset) is { Kind: ShaderSyntaxKind.BadToken, Text: "@" };

    // 今の位置が -> か。
    private bool IsArrow()
        => Current.Kind == ShaderSyntaxKind.MinusToken && Peek(1) is { Kind: ShaderSyntaxKind.GreaterThanToken, FollowsWithoutSpace: true };

    private ShaderSyntaxToken Expect(ShaderSyntaxKind kind, string expectation)
    {
        if (Current.Kind == kind)
        {
            return Advance();
        }

        ReportError(DescribeExpected(expectation));
        return CreateMissingToken(kind);
    }

    private ShaderSyntaxToken ExpectSemicolon() => Expect(ShaderSyntaxKind.SemicolonToken, "';'");

    // 宣言する名前を読む。キーワード・予約語・__ で始まる語は、名前にできないと報告する (読み進める)。
    private ShaderSyntaxToken ExpectName(string expectation)
    {
        if (Current is { Kind: ShaderSyntaxKind.IdentifierToken } name && WgslKeywords.IsReserved(name.Text))
        {
            ReportErrorAt(name, name.Text.StartsWith("__", StringComparison.Ordinal)
                ? $"'{name.Text}' は名前にできません (__ で始まる名前は予約されています)。"
                : WgslKeywords.Keywords.Contains(name.Text)
                    ? $"'{name.Text}' は WGSL のキーワードなので、名前にできません。"
                    : $"'{name.Text}' は WGSL の予約語なので、名前にできません。");
            return Advance();
        }

        return Expect(ShaderSyntaxKind.IdentifierToken, expectation);
    }

    private ShaderSyntaxToken CreateMissingToken(ShaderSyntaxKind kind)
        => new(kind, Current.Source, new TextSpan(Current.Span.Start, 0), string.Empty, isMissing: true);

    private string DescribeExpected(string expectation)
        => Current.Kind == ShaderSyntaxKind.EndOfFileToken
            ? $"ファイルの末尾には {expectation} が必要です。"
            : $"{expectation} が必要ですが '{Current.Text}' がありました。";

    // 指定のトークンの位置で構文エラーを記録する。
    private void ReportErrorAt(ShaderSyntaxToken token, string message)
    {
        if (_reportedErrors >= MaxReportedErrors)
        {
            return;
        }

        _reportedErrors++;
        _diagnostics.Add(Diagnostic.Create(ShaderDescriptors.SyntaxError, token.GetLocation(), message));
    }

    private void ReportError(string message)
    {
        if (_reportedErrors >= MaxReportedErrors)
        {
            return;
        }

        if (_lastErrorToken is not null
            && ReferenceEquals(_lastErrorToken.Source, Current.Source)
            && _lastErrorToken.Span.Start == Current.Span.Start)
        {
            return;
        }

        _lastErrorToken = Current;
        _reportedErrors++;
        _diagnostics.Add(Diagnostic.Create(ShaderDescriptors.SyntaxError, Current.GetLocation(), message));
    }
}
