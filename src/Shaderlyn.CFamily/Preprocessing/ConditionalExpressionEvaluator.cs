using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.CFamily.Preprocessing;

// #if / #elif の条件式を評価する。
// C プリプロセッサの条件式は整数式に限られる。浮動小数も文字列も使えず、値はすべて 64 ビット整数として扱う。
// マクロ展開後に残った識別子は 0 とみなす。これは C の規則であり、#if UNDEFINED_MACRO が偽になる根拠でもある。
// 未定義を誤りとして扱うと、条件付きコンパイルを使う実用的なコードがほとんど解析できなくなる。
internal static class ConditionalExpressionEvaluator
{
    // 条件式を評価する。
    // tokens は評価する式のトークン列。マクロ展開済みであること。
    // error は評価に失敗した場合の説明。
    // 評価結果。失敗した場合は false を返す。
    // 評価に失敗した場合も例外は投げず、条件を偽として扱えるようにする。解釈できない条件式 1 つでファイル全体の解析を諦めるのは避けたい。
    public static bool Evaluate(ImmutableArray<ShaderSyntaxToken> tokens, out string? error)
        => Evaluate(tokens, out error, undefinedIdentifiers: null);

    // 条件式を評価し、評価した側に残った識別子 (定義されていないマクロ) を集める。
    // tokens は評価する式のトークン列。マクロ展開済みであること。
    // error は評価に失敗した場合の説明。
    // undefinedIdentifiers は評価した側に残った識別子を足す先。null なら集めない。
    // && の左が 0、|| の左が 0 でないと、その後ろは評価しないので集めない(glslang の Pp.cpp の eval の shortCircuit。
    // ES の「undefined macro in expression not allowed in es profile」)。
    // int32 は32 ビットの整数で計算するか (GLSL。PreprocessorOptions.GlslRules)。
    // 評価結果。失敗した場合は false を返す。
    public static bool Evaluate(ImmutableArray<ShaderSyntaxToken> tokens, out string? error, List<ShaderSyntaxToken>? undefinedIdentifiers, bool int32 = false)
    {
        Parser parser = new(tokens) { UndefinedIdentifiers = undefinedIdentifiers, Int32 = int32 };
        long value = parser.ParseExpression();

        if (parser.Error is not null)
        {
            error = parser.Error;
            return false;
        }

        if (!parser.AtEnd)
        {
            error = $"条件式の末尾に余分な記述があります: '{parser.CurrentText}'";
            return false;
        }

        error = null;
        return value != 0;
    }

    // 先頭から式を 1 つだけ読んで評価する。後ろに残ったトークンは誤りにしない。
    // tokens は評価する式のトークン列。マクロ展開済みであること。
    // consumed は読んだトークンの数。
    // error は評価に失敗した場合の説明。
    // 評価結果。失敗した場合は 0。
    // #line 行 文字列の番号 のように、式を並べて書く指令に使う (glslang の Pp.cpp の CPPline は、式を 1 つずつ eval で読む)。
    public static long EvaluatePrefix(ImmutableArray<ShaderSyntaxToken> tokens, out int consumed, out string? error)
    {
        Parser parser = new(tokens);
        long value = parser.ParseExpression();
        error = parser.Error;
        consumed = parser.Index;
        return error is null ? value : 0;
    }

    // 条件式を再帰下降で解析しながら評価する。
    // 構文木を作らず、解析しながら値を計算する。条件式は評価結果しか必要なく、木を保持する用途が無いためである。
    private sealed class Parser(ImmutableArray<ShaderSyntaxToken> tokens)
    {
        private readonly ImmutableArray<ShaderSyntaxToken> _tokens = tokens;
        private int _index;

        // 解析中に発生した最初のエラー。
        public string? Error { get; private set; }

        // 評価した側に残った識別子を足す先。null なら集めない。
        public List<ShaderSyntaxToken>? UndefinedIdentifiers { get; init; }

        // 32 ビットの整数で計算するか。値はその範囲に折り返す。
        public bool Int32 { get; init; }

        // 短絡で評価しない部分を読んでいるか。glslang と同じく、いったん入ると、その部分式の残りも評価しないものとして読む。
        private bool _shortCircuit;

        // すべてのトークンを読み終えたかどうか。
        public bool AtEnd => _index >= _tokens.Length;

        // 次に読むトークンの位置。
        public int Index => _index;

        // 現在位置のトークンのテキスト。
        public string CurrentText => AtEnd ? "<式の終わり>" : _tokens[_index].Text;

        private ShaderSyntaxKind CurrentKind => AtEnd ? ShaderSyntaxKind.EndOfFileToken : _tokens[_index].Kind;

        // 条件式全体を評価する。
        public long ParseExpression() => ParseConditional();

        // 三項演算子を評価する。
        private long ParseConditional()
        {
            long condition = ParseBinary(0);

            if (CurrentKind != ShaderSyntaxKind.QuestionToken)
            {
                return condition;
            }

            _index++;
            long whenTrue = ParseConditional();

            if (CurrentKind != ShaderSyntaxKind.ColonToken)
            {
                Fail("三項演算子に ':' が存在しません。");
                return 0;
            }

            _index++;
            long whenFalse = ParseConditional();

            return condition != 0 ? whenTrue : whenFalse;
        }

        // 優先順位つきで二項演算子を評価する。
        // minimumPrecedence はこの優先順位以上の演算子だけを処理する。
        // 優先順位登坂法 (precedence climbing) で実装している。演算子ごとに再帰関数を用意する方式に比べ、優先順位が 11 段階ある C の式を短く正確に書ける。
        private long ParseBinary(int minimumPrecedence)
        {
            bool outerShortCircuit = _shortCircuit;
            long left = ParseUnary();

            while (!AtEnd)
            {
                int precedence = GetPrecedence(CurrentKind);
                if (precedence < 0 || precedence < minimumPrecedence)
                {
                    break;
                }

                ShaderSyntaxKind operatorKind = CurrentKind;
                _index++;

                // 左で結果が決まる && と || の右は評価しない。glslang はこの部分式の残りも評価しないものとして読む。
                if ((operatorKind == ShaderSyntaxKind.AmpersandAmpersandToken && left == 0)
                    || (operatorKind == ShaderSyntaxKind.BarBarToken && left != 0))
                {
                    _shortCircuit = true;
                }

                // && と || は短絡評価する。
                // 右辺に 0 除算があっても左辺で結果が決まるなら評価してはならない。
                if (operatorKind == ShaderSyntaxKind.AmpersandAmpersandToken)
                {
                    long right = ParseBinary(precedence + 1);
                    left = (left != 0 && right != 0) ? 1 : 0;
                    continue;
                }

                if (operatorKind == ShaderSyntaxKind.BarBarToken)
                {
                    long right = ParseBinary(precedence + 1);
                    left = (left != 0 || right != 0) ? 1 : 0;
                    continue;
                }

                left = Wrap(Apply(operatorKind, left, ParseBinary(precedence + 1)));
            }

            _shortCircuit = outerShortCircuit;
            return left;
        }

        // 単項演算子と基本要素を評価する。
        private long ParseUnary()
        {
            if (AtEnd)
            {
                Fail("条件式が空です。");
                return 0;
            }

            switch (CurrentKind)
            {
                case ShaderSyntaxKind.ExclamationToken:
                    _index++;
                    return ParseUnary() == 0 ? 1 : 0;

                case ShaderSyntaxKind.MinusToken:
                    _index++;
                    return Wrap(-ParseUnary());

                case ShaderSyntaxKind.PlusToken:
                    _index++;
                    return ParseUnary();

                case ShaderSyntaxKind.TildeToken:
                    _index++;
                    return Wrap(~ParseUnary());

                case ShaderSyntaxKind.OpenParenToken:
                {
                    _index++;
                    long value = ParseConditional();

                    if (CurrentKind != ShaderSyntaxKind.CloseParenToken)
                    {
                        Fail("条件式の括弧が閉じられていません。");
                        return 0;
                    }

                    _index++;
                    return value;
                }

                case ShaderSyntaxKind.NumericLiteralToken:
                    return ParseNumericLiteral();

                case ShaderSyntaxKind.IdentifierToken:
                    // マクロ展開後に残った識別子は 0 とみなす (C の規則)。
                    if (!_shortCircuit)
                    {
                        UndefinedIdentifiers?.Add(_tokens[_index]);
                    }

                    _index++;
                    return 0;

                default:
                    Fail($"条件式に使用できない記述があります: '{CurrentText}'");
                    return 0;
            }
        }

        // 数値リテラルを評価する。
        // 16 進数と型接尾辞に対応する。条件式に浮動小数は書けないため、小数点を含む値はエラーとする。
        private long ParseNumericLiteral()
        {
            string text = _tokens[_index].Text;
            _index++;

            string digits = text.TrimEnd('u', 'U', 'l', 'L');

            if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(digits[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex))
                {
                    return Wrap(hex);
                }

                Fail($"16 進数として解釈できません: '{text}'");
                return 0;
            }

            if (long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
            {
                return Wrap(value);
            }

            Fail($"条件式には整数しか書けません: '{text}'");
            return 0;
        }

        // 32 ビットの整数で計算するなら、値をその範囲に折り返す。
        // 折り返した値。
        private long Wrap(long value) => Int32 ? (int)value : value;

        // 二項演算を適用する。
        // operatorKind は演算子の種別。
        // left は左辺の値。
        // right は右辺の値。
        // 演算結果。
        private long Apply(ShaderSyntaxKind operatorKind, long left, long right)
        {
            switch (operatorKind)
            {
                case ShaderSyntaxKind.BarToken: return left | right;
                case ShaderSyntaxKind.CaretToken: return left ^ right;
                case ShaderSyntaxKind.AmpersandToken: return left & right;
                case ShaderSyntaxKind.EqualsEqualsToken: return left == right ? 1 : 0;
                case ShaderSyntaxKind.ExclamationEqualsToken: return left != right ? 1 : 0;
                case ShaderSyntaxKind.LessThanToken: return left < right ? 1 : 0;
                case ShaderSyntaxKind.GreaterThanToken: return left > right ? 1 : 0;
                case ShaderSyntaxKind.LessThanEqualsToken: return left <= right ? 1 : 0;
                case ShaderSyntaxKind.GreaterThanEqualsToken: return left >= right ? 1 : 0;
                case ShaderSyntaxKind.LessThanLessThanToken: return left << (int)(right & 63);
                case ShaderSyntaxKind.GreaterThanGreaterThanToken: return left >> (int)(right & 63);
                case ShaderSyntaxKind.PlusToken: return left + right;
                case ShaderSyntaxKind.MinusToken: return left - right;
                case ShaderSyntaxKind.AsteriskToken: return left * right;

                // 0 除算で例外を投げてはならない。条件式の書き損じで解析全体が止まる。
                case ShaderSyntaxKind.SlashToken:
                    if (right == 0)
                    {
                        Fail("条件式で 0 による除算が発生しました。");
                        return 0;
                    }

                    // glslang は int の INT_MIN / -1 を 0 にする (Pp.cpp の op_div)。剰余も同じ。
                    return Int32 && left == int.MinValue && right == -1 ? 0 : left / right;

                case ShaderSyntaxKind.PercentToken:
                    if (right == 0)
                    {
                        Fail("条件式で 0 による剰余算が発生しました。");
                        return 0;
                    }

                    return Int32 && left == int.MinValue && right == -1 ? 0 : left % right;

                default:
                    Fail($"条件式に使用できない演算子です: '{operatorKind}'");
                    return 0;
            }
        }

        // 演算子の優先順位を返す。値が大きいほど強く結合する。
        // kind は演算子の種別。
        // 優先順位。演算子でない場合は負の値。
        private static int GetPrecedence(ShaderSyntaxKind kind) => kind switch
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
            _ => -1,
        };

        // 最初のエラーだけを記録する。
        // message はエラーの内容。
        // 後続のエラーで上書きしないのは、最初の 1 件が原因で以降が連鎖的に壊れているだけの場合が多いためである。
        private void Fail(string message)
        {
            Error ??= message;
            _index = _tokens.Length;
        }
    }
}
