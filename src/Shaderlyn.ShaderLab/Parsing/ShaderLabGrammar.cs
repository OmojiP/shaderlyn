using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.Core.Text;
using Shaderlyn.ShaderLab.Syntax;

namespace Shaderlyn.ShaderLab.Parsing;

/// <summary>Unity と同じ字句と文法で ShaderLab を読み、Unity がエラーにする最初の箇所を探す。</summary>
/// <remarks>
/// <see cref="ShaderLabParser"/> は、壊れたコードも木にするために緩く解析する。Unity が受け付けるかどうかは、この型が判定する。
/// 規則は Unity 2022.3・6.3・6.6 で確認したもの (3 つのバージョンで同じ)。確認していない書き方は受け付ける。
/// </remarks>
internal sealed class ShaderLabGrammar
{
    private static readonly FrozenSet<string> BlendFactors = Words(
        "One Zero SrcColor SrcAlpha DstColor DstAlpha OneMinusSrcColor OneMinusSrcAlpha OneMinusDstColor OneMinusDstAlpha SrcAlphaSaturate "
        + "AppSrcAdd AppDstAdd ConstantColor OneMinusConstantColor ConstantAlpha OneMinusConstantAlpha");

    private static readonly FrozenSet<string> BlendOperations = Words(
        "Add Sub RevSub Min Max LogicalClear LogicalSet LogicalCopy LogicalCopyInverted LogicalNoop LogicalInvert LogicalAnd LogicalNand LogicalOr LogicalNor "
        + "LogicalXor LogicalEquiv LogicalAndReverse LogicalAndInverted LogicalOrReverse LogicalOrInverted Multiply Screen Overlay Darken Lighten ColorDodge "
        + "ColorBurn HardLight SoftLight Difference Exclusion HSLHue HSLSaturation HSLColor HSLLuminosity");

    private static readonly FrozenSet<string> Comparisons = Words("Less Greater LEqual GEqual Equal NotEqual Always Never");
    private static readonly FrozenSet<string> StencilOperations = Words("Keep Zero Replace IncrSat DecrSat Invert IncrWrap DecrWrap");
    private static readonly FrozenSet<string> CullModes = Words("Back Front");
    private static readonly FrozenSet<string> Booleans = Words("On Off True False");
    private static readonly FrozenSet<string> TextureTypes = Words("2D 3D Cube 2DArray CubeArray Any Rect");
    private static readonly FrozenSet<string> ScalarTypes = Words("Float Int Integer Range");
    private static readonly FrozenSet<string> VectorTypes = Words("Color Vector");

    /// <summary>プロパティの名前にできないキーワード。</summary>
    private static readonly FrozenSet<string> ReservedPropertyNames = Words(
        "Float Int Integer Range Color Vector 2D 3D Cube 2DArray CubeArray Any Rect Tags Name Pass SubShader Properties Shader Fallback Stencil Material Matrix "
        + "Specular Emission Offset Blend On Off True False Back Front One Zero Add Min Max");

    /// <summary>値の誤りを SL1021 が報告する命令。</summary>
    private static readonly FrozenSet<string> ValueCheckedCommands = Words(
        "Cull ZWrite ZTest ZClip AlphaToMask Conservative Lighting Blend BlendOp Comp CompBack CompFront Pass PassBack PassFront Fail FailBack FailFront ZFail ZFailBack ZFailFront");

    private readonly SourceText _text;
    private readonly ImmutableArray<SyntaxToken> _programs;
    private int _position;
    private Token _current;

    private ShaderLabGrammar(SourceText text, ImmutableArray<SyntaxToken> tokens)
    {
        _text = text;
        _programs = [.. tokens.Where(t => t.Kind == SyntaxKind.ProgramBlockToken)];
        _current = Next();
    }

    private enum Kind
    {
        End,
        Word,
        Number,
        String,
        Bracket,
        Program,
        Symbol,
        Undefined,
    }

    /// <summary>Unity がエラーにする最初の箇所。すべて受け付ける場合は <see langword="null"/>。</summary>
    /// <param name="text">ソーステキスト。</param>
    /// <param name="tokens">字句解析の結果。埋め込みコードブロックの範囲に使用する。</param>
    public static GrammarError? FindError(SourceText text, ImmutableArray<SyntaxToken> tokens)
    {
        try
        {
            new ShaderLabGrammar(text, tokens).ReadShader();
            return null;
        }
        catch (GrammarException e)
        {
            return e.Error;
        }
    }

    private void ReadShader()
    {
        Keyword("Shader");
        Read(Kind.String, "シェーダーの名前の文字列");
        Symbol("{");
        bool hasSubShader = false;

        while (!IsSymbol("}"))
        {
            if (Is("Properties") && !hasSubShader)
            {
                hasSubShader = true;
                Advance();
                ReadProperties();
            }
            else if (Is("SubShader"))
            {
                hasSubShader = true;
                Advance();
                ReadSubShader();
            }
            else if (Is("Category"))
            {
                hasSubShader = true;
                Advance();
                ReadCategory();
            }
            else if (Is("Fallback"))
            {
                Advance();

                if (!TakeWord("Off", "False"))
                {
                    Read(Kind.String, "Off か、シェーダーの名前の文字列");

                    if (TakeSymbol(","))
                    {
                        Read(Kind.Number, "数値");
                    }
                }
            }
            else if (Is("CustomEditor"))
            {
                Advance();
                Read(Kind.String, "クラスの名前の文字列");
            }
            else if (Is("CustomEditorForRenderPipeline"))
            {
                Advance();
                Read(Kind.String, "クラスの名前の文字列");
                Read(Kind.String, "レンダーパイプラインの名前の文字列");
            }
            else if (Is("Dependency"))
            {
                Advance();
                Read(Kind.String, "文字列");
                Symbol("=");
                Read(Kind.String, "文字列");
            }
            else
            {
                throw Error(Is("Properties") ? "Properties は 1 つだけ、SubShader より前に書いてください" : "Shader の中に書ける命令か '}' が必要です");
            }
        }

        Advance();

        if (_current.Kind != Kind.End)
        {
            throw Error("Shader の '}' の後ろには何も書けません");
        }
    }

    private void ReadProperties()
    {
        Symbol("{");

        while (!IsSymbol("}"))
        {
            while (_current.Kind == Kind.Bracket)
            {
                Advance();
            }

            if (_current.Kind != Kind.Word || ReservedPropertyNames.Contains(_current.Text))
            {
                throw Error(_current.Kind == Kind.Undefined && _current.Text == "["
                    ? "プロパティの属性に使用できるのは、英数字と '_'・','・'.'・'('・')'・空白だけです"
                    : _current.Kind == Kind.Word
                        ? $"'{_current.Text}' は ShaderLab のキーワードなので、プロパティの名前にできません"
                        : "プロパティの名前が必要です");
            }

            Advance();
            Symbol("(");
            Read(Kind.String, "表示名の文字列");
            Symbol(",");
            string type = _current.Text;

            if (_current.Kind != Kind.Word || !(TextureTypes.Contains(type) || ScalarTypes.Contains(type) || VectorTypes.Contains(type)))
            {
                throw Error("プロパティの型が必要です");
            }

            Advance();

            if (Same(type, "Range"))
            {
                Symbol("(");
                Read(Kind.Number, "数値");
                Symbol(",");
                Read(Kind.Number, "数値");
                Symbol(")");
            }

            Symbol(")");
            Symbol("=");

            if (TextureTypes.Contains(type))
            {
                Read(Kind.String, "既定のテクスチャの名前の文字列");

                if (TakeSymbol("{"))
                {
                    ReadTextureOptions();
                }
            }
            else if (ScalarTypes.Contains(type) && _current.Kind == Kind.Number)
            {
                Advance();
            }
            else
            {
                ReadVector(ScalarTypes.Contains(type) ? "数値" : "'('");
            }
        }

        Advance();
    }

    private void ReadTextureOptions()
    {
        while (!TakeSymbol("}"))
        {
            if (TakeWord("TexGen"))
            {
                Read(Kind.Word, "TexGen の種類");
            }
            else if (TakeWord("Matrix"))
            {
                Read(Kind.Bracket, "[プロパティ名]");
            }
            else if (!TakeWord("LightmapMode"))
            {
                throw Error("'}' が必要です");
            }
        }
    }

    /// <summary>(x, y, z) か (x, y, z, w)。</summary>
    private void ReadVector(string expected)
    {
        if (!TakeSymbol("("))
        {
            throw Error($"{expected}が必要です");
        }

        Read(Kind.Number, "数値");

        for (int i = 0; i < 2; i++)
        {
            Symbol(",");
            Read(Kind.Number, "数値");
        }

        if (TakeSymbol(","))
        {
            Read(Kind.Number, "数値");
        }

        Symbol(")");
    }

    private void ReadCategory()
    {
        Symbol("{");

        while (!TakeSymbol("}"))
        {
            if (Is("SubShader"))
            {
                Advance();
                ReadSubShader();
            }
            else if (!TryReadState())
            {
                throw Error("Category の中に書ける命令か '}' が必要です");
            }
        }
    }

    private void ReadSubShader()
    {
        Symbol("{");

        if (Is("PackageRequirements"))
        {
            TryReadState();
        }

        // 命令は後ろの Pass に属するので、Pass のない命令で終えられない。
        bool needsPass = true;

        while (!IsSymbol("}") || needsPass)
        {
            if (Is("Pass"))
            {
                Advance();
                ReadPass();
                needsPass = false;
            }
            else if (Is("UsePass"))
            {
                Advance();
                Read(Kind.String, "パスの名前の文字列");
                needsPass = false;
            }
            else if (Is("GrabPass"))
            {
                Advance();
                ReadGrabPass();
                needsPass = false;
            }
            else if (_current.Kind == Kind.Program)
            {
                Advance();
                needsPass = false;
            }
            else if (Is("PackageRequirements"))
            {
                throw Error("SubShader の PackageRequirements は、ほかの命令より前に書いてください");
            }
            else if (TryReadState())
            {
                needsPass = true;
            }
            else
            {
                throw Error(IsSymbol("}") ? "SubShader の命令の後ろには、Pass が必要です" : "SubShader の中に書ける命令か Pass が必要です");
            }
        }

        Advance();
    }

    private void ReadGrabPass()
    {
        Symbol("{");

        while (!TakeSymbol("}"))
        {
            if (_current.Kind == Kind.String)
            {
                Advance();
            }
            else if (!((Is("Tags") || Is("Name")) && TryReadState()))
            {
                throw Error("テクスチャの名前の文字列か '}' が必要です");
            }
        }
    }

    private void ReadPass()
    {
        Symbol("{");
        bool hasSetTexture = false;

        while (!TakeSymbol("}"))
        {
            if (TakeWord("SetTexture"))
            {
                hasSetTexture = true;
                Read(Kind.Bracket, "[プロパティ名]");
                SkipBraces();
            }
            else if (hasSetTexture)
            {
                throw Error("SetTexture の後ろには、SetTexture か '}' だけを書けます");
            }
            else if (_current.Kind == Kind.Program)
            {
                Advance();
            }
            else if (!TryReadState())
            {
                throw Error("Pass の中に書ける命令か '}' が必要です");
            }
        }
    }

    /// <summary>Pass と SubShader の両方に書ける命令を読む。命令でない場合は <see langword="false"/>。</summary>
    private bool TryReadState()
    {
        if (_current.Kind != Kind.Word)
        {
            return false;
        }

        string command = _current.Text;

        switch (command.ToUpperInvariant())
        {
            case "TAGS":
                Advance();
                ReadTags();
                return true;
            case "NAME":
                Advance();
                Read(Kind.String, "文字列");
                return true;
            case "LOD":
                Advance();
                Read(Kind.Number, "数値");
                return true;
            case "CULL":
                Advance();
                Value(command, CullModes, "Off", "False");
                return true;
            case "ZTEST":
                Advance();
                Value(command, Comparisons, "On", "Off", "True", "False");
                return true;
            case "ZWRITE" or "ZCLIP" or "ALPHATOMASK" or "CONSERVATIVE":
                Advance();
                Value(command, Booleans);
                return true;
            case "LIGHTING" or "SEPARATESPECULAR":
                Advance();

                if (_current.Kind != Kind.Word || !Booleans.Contains(_current.Text))
                {
                    throw ValueError(command, "On か Off が必要です");
                }

                Advance();
                return true;
            case "BLEND":
                Advance();
                ReadBlend(command);
                return true;
            case "BLENDOP":
                Advance();
                TakeNumber();
                Value(command, BlendOperations);

                if (TakeSymbol(","))
                {
                    Value(command, BlendOperations);
                }

                return true;
            case "COLORMASK":
                Advance();
                ReadColorMask();
                return true;
            case "OFFSET":
                Advance();
                NumberOrProperty();
                Symbol(",");
                NumberOrProperty();
                return true;
            case "STENCIL":
                Advance();
                ReadStencil();
                return true;
            case "FOG":
                Advance();
                ReadFog();
                return true;
            case "ALPHATEST":
                Advance();

                if (!TakeWord("On", "Off", "True", "False"))
                {
                    Value(command, Comparisons);

                    if (_current.Kind is Kind.Number or Kind.Bracket)
                    {
                        Advance();
                    }
                }

                return true;
            case "COLOR":
                Advance();
                ColorOrProperty();
                return true;
            case "COLORMATERIAL":
                Advance();

                if (!TakeWord("AmbientAndDiffuse", "Emission"))
                {
                    throw Error("AmbientAndDiffuse か Emission が必要です");
                }

                return true;
            case "MATERIAL":
                Advance();
                ReadMaterial();
                return true;
            case "BINDCHANNELS":
                Advance();
                SkipBraces();
                return true;
            case "PACKAGEREQUIREMENTS":
                Advance();
                Symbol("{");

                while (!TakeSymbol("}"))
                {
                    Read(Kind.String, "パッケージの名前の文字列か '}'");

                    if (TakeSymbol(":"))
                    {
                        Read(Kind.String, "バージョンの文字列");
                    }
                }

                return true;
            default:
                return false;
        }
    }

    private void ReadTags()
    {
        Symbol("{");

        while (!TakeSymbol("}"))
        {
            // 名前と値は、両方を文字列にするか、両方を引用符のない名前にする。
            Kind kind = _current.Kind == Kind.Word ? Kind.Word : Kind.String;
            Read(kind, "タグの名前の文字列か '}'");
            Symbol("=");
            Read(kind, kind == Kind.String ? "タグの値の文字列" : "引用符のないタグの値");
        }
    }

    private void ReadBlend(string command)
    {
        if (TakeWord("Off", "False"))
        {
            return;
        }

        if (TakeNumber() && TakeWord("Off", "False"))
        {
            return;
        }

        Value(command, BlendFactors);
        Value(command, BlendFactors);

        if (TakeSymbol(","))
        {
            Value(command, BlendFactors);
            Value(command, BlendFactors);
        }
    }

    private void ReadColorMask()
    {
        bool isMask = _current.Kind is Kind.Word or Kind.Number && _current.Text.All(c => char.ToUpperInvariant(c) is 'R' or 'G' or 'B' or 'A' or '0');

        if (!isMask && _current.Kind != Kind.Bracket && !Is("Off") && !Is("False"))
        {
            throw Error("ColorMask には、R・G・B・A を並べたものか 0 を指定してください");
        }

        Advance();
        TakeNumber();
    }

    private void ReadStencil()
    {
        Symbol("{");

        while (!TakeSymbol("}"))
        {
            string command = _current.Text;

            if (TakeWord("Ref", "ReadMask", "WriteMask"))
            {
                NumberOrProperty();
            }
            else if (TakeWord("Comp", "CompFront", "CompBack"))
            {
                Value(command, Comparisons);
            }
            else if (TakeWord("Pass", "PassFront", "PassBack", "Fail", "FailFront", "FailBack", "ZFail", "ZFailFront", "ZFailBack"))
            {
                Value(command, StencilOperations);
            }
            else
            {
                throw Error("Stencil の中に書ける命令か '}' が必要です");
            }
        }
    }

    private void ReadFog()
    {
        Symbol("{");

        while (!TakeSymbol("}"))
        {
            if (TakeWord("Mode"))
            {
                if (!TakeWord("Off", "False", "Global", "Linear", "Exp", "Exp2"))
                {
                    throw Error("Off・Global・Linear・Exp・Exp2 のどれかが必要です");
                }
            }
            else if (TakeWord("Color"))
            {
                ColorOrProperty();
            }
            else if (TakeWord("Density"))
            {
                NumberOrProperty();
            }
            else if (TakeWord("Range"))
            {
                NumberOrProperty();
                Symbol(",");
                NumberOrProperty();
            }
            else
            {
                throw Error("Fog の中に書ける命令か '}' が必要です");
            }
        }
    }

    private void ReadMaterial()
    {
        Symbol("{");

        while (!TakeSymbol("}"))
        {
            if (TakeWord("Diffuse", "Ambient", "Specular", "Emission"))
            {
                ColorOrProperty();
            }
            else if (TakeWord("Shininess"))
            {
                NumberOrProperty();
            }
            else
            {
                throw Error("Material の中に書ける命令か '}' が必要です");
            }
        }
    }

    /// <summary>中を検査しない { … } を、対応する '}' まで進める。</summary>
    private void SkipBraces()
    {
        Symbol("{");

        for (int depth = 1; depth > 0; Advance())
        {
            if (_current.Kind == Kind.End)
            {
                throw Error("'}' が必要です");
            }

            depth += IsSymbol("{") ? 1 : IsSymbol("}") ? -1 : 0;
        }
    }

    private void Value(string command, FrozenSet<string> words, params ReadOnlySpan<string> more)
    {
        if (_current.Kind == Kind.Bracket || (_current.Kind == Kind.Word && (words.Contains(_current.Text) || IsAny(more))))
        {
            Advance();
            return;
        }

        throw ValueError(command, $"指定できる値は {string.Join(", ", words.Order(StringComparer.Ordinal))}{(more.IsEmpty ? string.Empty : ", " + string.Join(", ", more.ToArray()))} か [プロパティ名] です");
    }

    private void NumberOrProperty()
    {
        if (_current.Kind is not (Kind.Number or Kind.Bracket))
        {
            throw Error("数値か [プロパティ名] が必要です");
        }

        Advance();
    }

    private void ColorOrProperty()
    {
        if (_current.Kind == Kind.Bracket)
        {
            Advance();
            return;
        }

        ReadVector("'(' か [プロパティ名] ");
    }

    private bool Is(string word) => _current.Kind == Kind.Word && Same(_current.Text, word);

    private bool IsAny(ReadOnlySpan<string> words)
    {
        foreach (string word in words)
        {
            if (Same(_current.Text, word))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsSymbol(string symbol) => _current.Kind == Kind.Symbol && _current.Text == symbol;

    private bool TakeWord(params ReadOnlySpan<string> words)
    {
        bool found = _current.Kind == Kind.Word && IsAny(words);

        if (found)
        {
            Advance();
        }

        return found;
    }

    private bool TakeSymbol(string symbol)
    {
        bool found = IsSymbol(symbol);

        if (found)
        {
            Advance();
        }

        return found;
    }

    private bool TakeNumber()
    {
        bool found = _current.Kind == Kind.Number;

        if (found)
        {
            Advance();
        }

        return found;
    }

    private void Keyword(string word)
    {
        if (!TakeWord(word))
        {
            throw Error($"'{word}' が必要です");
        }
    }

    private void Symbol(string symbol)
    {
        if (!TakeSymbol(symbol))
        {
            throw Error($"'{symbol}' が必要です");
        }
    }

    private void Read(Kind kind, string expected)
    {
        if (_current.Kind != kind)
        {
            throw Error($"{expected}が必要です");
        }

        Advance();
    }

    private GrammarException Error(string message, bool isValue = false)
        => new(new GrammarError(
            _current.Span,
            $"{message}。{(_current.Kind == Kind.End ? "ファイルの終わりに達しました" : $"'{(_current.Kind == Kind.Program ? "コードブロック" : _current.Text)}' は書けません")}。",
            isValue));

    /// <summary>命令の値の誤り。値が名前の場合は SL1021 が報告する。</summary>
    private GrammarException ValueError(string command, string message)
        => Error($"{command} の値が正しくありません。{message}", _current.Kind == Kind.Word && ValueCheckedCommands.Contains(command) && !IsCommandName(_current.Text)
            && !(Same(command, "Blend") && (Is("Off") || Is("False"))));

    /// <summary>値を書き忘れた命令の後ろの命令か。</summary>
    private static bool IsCommandName(string word)
        => ValueCheckedCommands.Contains(word) || Same(word, "Tags") || Same(word, "Name") || Same(word, "Stencil") || Same(word, "ColorMask") || Same(word, "Offset");

    private void Advance() => _current = Next();

    private Token Next()
    {
        while (_position < _text.Length)
        {
            char c = _text[_position];

            if (char.IsWhiteSpace(c) && (c != '\u00A0' || _position > 0) || c is '#' or '\uFEFF')
            {
                _position++;
            }
            else if (c == '/' && Peek(1) == '/')
            {
                while (_position < _text.Length && _text[_position] is not ('\r' or '\n'))
                {
                    _position++;
                }
            }
            else if (c == '/' && Peek(1) == '*')
            {
                int comment = _position;
                _position += 2;

                while (_position < _text.Length && !(_text[_position] == '*' && Peek(1) == '/'))
                {
                    _position++;
                }

                if (_position >= _text.Length)
                {
                    throw new GrammarException(new GrammarError(TextSpan.FromBounds(comment, comment + 2), "複数行コメントが '*/' で閉じられていません。", IsValue: false));
                }

                _position += 2;
            }
            else if (_programs.FirstOrDefault(p => p.Span.Start == _position) is { Text.Length: > 0 } program
                     && ProgramBlockDelimiters.TryGetByBlockText(program.Text, out ProgramBlockDelimiter delimiter)
                     && program.Text.StartsWith(delimiter.StartKeyword, StringComparison.Ordinal))
            {
                if (!program.Text.EndsWith(delimiter.EndKeyword, StringComparison.OrdinalIgnoreCase))
                {
                    throw new GrammarException(new GrammarError(
                        TextSpan.FromBounds(_position, _position + delimiter.StartKeyword.Length), $"'{delimiter.StartKeyword}' に対応する '{delimiter.EndKeyword}' が見つかりません。", IsValue: false));
                }

                _position = program.Span.End;

                // Unity は、共通のコード (HLSLINCLUDE など) を文法の検査より前に取り除く。
                if (!delimiter.IsIncludeBlock)
                {
                    return new Token(Kind.Program, program.Span, delimiter.StartKeyword);
                }
            }
            else
            {
                return Lex(c);
            }
        }

        return new Token(Kind.End, TextSpan.FromBounds(_text.Length, _text.Length), string.Empty);
    }

    private Token Lex(char c)
    {
        int start = _position;

        if (c == '"')
        {
            int end = start + 1;

            while (end < _text.Length && _text[end] != '"')
            {
                end++;
            }

            return end < _text.Length ? Make(Kind.String, end + 1) : Make(Kind.Undefined, start + 1);
        }

        if (c == '[')
        {
            // 属性とプロパティの参照は 1 つの字句で、使用できる文字が決まっている。
            int end = start + 1;

            if (end < _text.Length && IsWordStart(_text[end]))
            {
                while (end < _text.Length && (IsWordPart(_text[end]) || _text[end] is ' ' or ',' or '.' or '(' or ')' or '#'))
                {
                    end++;
                }

                if (end < _text.Length && _text[end] == ']')
                {
                    return Make(Kind.Bracket, end + 1);
                }
            }

            return Make(Kind.Undefined, start + 1);
        }

        if (char.IsAsciiDigit(c) || (c is '-' or '.' && (char.IsAsciiDigit(Peek(1)) || (c == '-' && Peek(1) == '.' && char.IsAsciiDigit(Peek(2))))))
        {
            // 2D・3D・2DArray は 1 つの字句。
            foreach (string type in (ReadOnlySpan<string>)["2DArray", "2D", "3D"])
            {
                if (start + type.Length <= _text.Length && _text.AsSpan(TextSpan.FromBounds(start, start + type.Length)).Equals(type, StringComparison.OrdinalIgnoreCase))
                {
                    return Make(Kind.Word, start + type.Length);
                }
            }

            int end = start + (c == '-' ? 1 : 0);

            while (end < _text.Length && char.IsAsciiDigit(_text[end]))
            {
                end++;
            }

            if (end < _text.Length && _text[end] == '.')
            {
                end++;

                while (end < _text.Length && char.IsAsciiDigit(_text[end]))
                {
                    end++;
                }
            }

            return Make(Kind.Number, end);
        }

        if (IsWordStart(c))
        {
            int end = start + 1;

            while (end < _text.Length && IsWordPart(_text[end]))
            {
                end++;
            }

            return Make(Kind.Word, end);
        }

        return Make(c is '{' or '}' or '(' or ')' or ',' or '=' or ':' or '-' or '+' ? Kind.Symbol : Kind.Undefined, start + 1);
    }

    private Token Make(Kind kind, int end)
    {
        TextSpan span = TextSpan.FromBounds(_position, end);
        _position = end;
        return new Token(kind, span, _text.ToString(span));
    }

    private char Peek(int offset) => _position + offset < _text.Length ? _text[_position + offset] : '\0';

    private static bool IsWordStart(char c) => char.IsAsciiLetter(c) || c == '_';

    private static bool IsWordPart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static FrozenSet<string> Words(string words) => words.Split(' ').ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Unity がエラーにする箇所。</summary>
    /// <param name="Span">受け付けない字句。</param>
    /// <param name="Message">メッセージ。</param>
    /// <param name="IsValue">SL1021 が報告する、命令の値の誤りか。</param>
    internal readonly record struct GrammarError(TextSpan Span, string Message, bool IsValue);

    private readonly record struct Token(Kind Kind, TextSpan Span, string Text);

    /// <summary>最初の誤りで検査を終えるための例外。</summary>
    private sealed class GrammarException(GrammarError error) : Exception
    {
        public GrammarError Error { get; } = error;
    }
}
