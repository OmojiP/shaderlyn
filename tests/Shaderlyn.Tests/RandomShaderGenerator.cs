using System.Text;

namespace Shaderlyn.Tests;

/// <summary>プリプロセッサの指令とマクロを組み合わせた小さなシェーダーを、乱数の種から作る。</summary>
/// <param name="seed">乱数の種。同じ種からは同じシェーダーを作る。</param>
/// <remarks>構文として正しくない構成も作る。比較するのは前処理のトークンだけなので、型や宣言の正しさは問わない。</remarks>
internal sealed class RandomShaderGenerator(int seed)
{
    private static readonly string[] s_headers = ["h0.hlsl", "h1.hlsl", "h2.hlsl"];
    private static readonly string[] s_numbers = ["N0", "N1", "N2"];
    private static readonly string[] s_expressions = ["E0", "E1"];
    private static readonly string[] s_types = ["T0", "T1"];
    private static readonly string[] s_flags = ["F0", "F1"];
    private static readonly string[] s_functions = ["C0", "C1"];
    private static readonly string[] s_blocks = ["B0", "B1"];

    private readonly Random _random = new(seed);
    private int _names;

    /// <summary>シェーダーとヘッダを作る。</summary>
    /// <returns>シェーダーのコードと、取り込むヘッダ。</returns>
    public (string Code, Dictionary<string, string> Headers) Generate()
    {
        Dictionary<string, string> headers = new(StringComparer.Ordinal);

        for (int i = 0; i < s_headers.Length; i++)
        {
            StringBuilder header = new();
            int guard = _random.Next(3);

            if (guard == 1)
            {
                header.Append("#pragma once\n");
            }
            else if (guard == 2)
            {
                header.Append($"#ifndef GUARD{i}\n#define GUARD{i}\n");
            }

            // 循環しないように、番号が大きいヘッダだけを取り込む。
            Declarations(header, 2 + _random.Next(3), depth: 1, firstHeader: i + 1);

            if (guard == 2)
            {
                header.Append("#endif\n");
            }

            headers[s_headers[i]] = header.ToString();
        }

        // 文の途中で取り込む、式だけのヘッダ。
        headers["expression.hlsl"] = $"{Expression()}\n";

        StringBuilder code = new();
        Declarations(code, 4 + _random.Next(5), depth: 0, firstHeader: 0);
        Function(code);

        return (code.ToString(), headers);
    }

    /// <summary>関数の外に書く行を作る。</summary>
    private void Declarations(StringBuilder code, int count, int depth, int firstHeader)
    {
        for (int i = 0; i < count; i++)
        {
            switch (_random.Next(12))
            {
                case 10:
                    Structure(code);
                    break;
                case 0 or 1 or 2:
                    Define(code);
                    break;
                case 3 or 4 or 5 when depth < 3:
                    Conditional(code, () => Declarations(code, _random.Next(3), depth + 1, firstHeader));
                    break;
                case 6 or 7 when firstHeader < s_headers.Length:
                    code.Append($"#include \"{s_headers[_random.Next(firstHeader, s_headers.Length)]}\"\n");
                    break;
                case 8:
                    Function(code);
                    break;
                default:
                    code.Append($"static {Type()} g{_names++} = {Expression()};\n");
                    break;
            }
        }
    }

    private void Function(StringBuilder code)
    {
        code.Append($"{Type()} f{_names++}({Type()} p");

        // 仮引数を書き分ける形。本体の前で改行し、次の指令を行の頭に置く。
        if (_random.Next(4) == 0)
        {
            code.Append('\n');
            Conditional(code, () => code.Append($", {Type()} q{_names++}\n"));
        }

        code.Append(")\n{\n");
        Statements(code, 1 + _random.Next(4), depth: 0);
        code.Append($"return {Expression()};\n}}\n");
    }

    /// <summary>構造体を作る。宣言の頭だけを書き分けることもある。</summary>
    private void Structure(StringBuilder code)
    {
        int name = _names++;

        if (_random.Next(2) == 0)
        {
            code.Append($"struct S{name}\n{{\n");
        }
        else
        {
            code.Append($"#ifdef {Name()}\nstruct S{name} {{ float a;\n#else\nstruct S{name} {{ float2 b;\n#endif\n");
        }

        code.Append($"{Type()} m{_names++};\n");
        Conditional(code, () => code.Append($"{Type()} m{_names++};\n"));
        code.Append("};\n");
    }

    private void Statements(StringBuilder code, int count, int depth)
    {
        for (int i = 0; i < count; i++)
        {
            switch (_random.Next(18))
            {
                case 10:
                    code.Append($"if ({Expression()}) p = {Expression()};\n");
                    Conditional(code, () => code.Append(_random.Next(2) == 0 ? $"else if ({Expression()}) {{ p = {Expression()}; }}\n" : string.Empty), hasElse: false);
                    break;
                case 11:
                    // 波括弧を開くマクロと閉じるマクロの間に指令を置く形。
                    code.Append($"{Pick(s_blocks)} {{\n");
                    Conditional(code, () => Statements(code, 1, depth + 1));
                    code.Append("}\n");
                    break;
                case 12:
                    code.Append($"#ifdef {Name()}\nfor (int i{_names} = 0; i{_names} < 2; i{_names}++)\n#else\nif ({Expression()})\n#endif\n{{\n");
                    _names++;
                    Statements(code, 1, depth + 1);
                    code.Append("}\n");
                    break;
                case 13:
                    code.Append($"p = {Expression()} +\n#include \"expression.hlsl\"\n;\n");
                    break;
                case 14:
                    code.Append("p = C1(p,\n");
                    Conditional(code, () => code.Append($"{Expression()} +\n"));
                    code.Append("1);\n");
                    break;
                case 15:
                    code.Append($"float a{_names++}[] = {{ 0,\n");
                    Conditional(code, () => code.Append($"{Expression()},\n"));
                    code.Append("1 };\n");
                    break;
                case 16:
                    code.Append($"switch (p.x)\n{{\ncase 0:\np = {Expression()};\n");
                    Conditional(code, () => code.Append($"break;\ncase {_names++}:\n"));
                    code.Append($"p += {Expression()};\nbreak;\n}}\n");
                    break;
                case 0:
                    Define(code);
                    break;
                case 1 or 2 or 3 when depth < 3:
                    Conditional(code, () => Statements(code, _random.Next(3), depth + 1));
                    break;
                case 4 when depth < 3:
                    code.Append($"if ({Expression()})\n{{\n");
                    Statements(code, 1 + _random.Next(2), depth + 1);
                    code.Append("}\n");
                    break;
                case 5:
                    code.Append($"p = {Expression()}\n");
                    Conditional(code, () => code.Append($"+ {Expression()}\n"));
                    code.Append(";\n");
                    break;
                case 6:
                    code.Append($"{Type()} v{_names++} = {Expression()};\n");
                    break;
                default:
                    code.Append($"p += {Expression()};\n");
                    break;
            }
        }
    }

    /// <summary><c>#if</c> から <c>#endif</c> までを作る。</summary>
    private void Conditional(StringBuilder code, Action body, bool hasElse = true)
    {
        code.Append(_random.Next(3) switch
        {
            0 => $"#ifdef {Name()}\n",
            1 => $"#ifndef {Name()}\n",
            _ => $"#if {Condition()}\n",
        });
        body();

        for (int i = hasElse ? _random.Next(3) : 0; i > 1; i--)
        {
            code.Append($"#elif {Condition()}\n");
            body();
        }

        if (hasElse && _random.Next(2) == 0)
        {
            code.Append("#else\n");

            if (_random.Next(12) == 0)
            {
                code.Append("#error\n");
            }

            body();
        }

        code.Append("#endif\n");
    }

    private void Define(StringBuilder code)
    {
        switch (_random.Next(9))
        {
            case 6:
                string function = Pick(s_functions);
                Redefine(code, function + (function == "C0" ? "(x)" : "(x, y)"), function == "C0" ? Pick(["(x + N0)", "x##0", "E0", "C1(x, 1)"]) : Pick(["(x * y)", "x", "C0(y)"]));
                break;
            case 7:
                Redefine(code, Pick(s_blocks), Pick(["", "if (p.x > 0)", "for (int i = 0; i < 2; i++)"]));
                break;
            case 0:
                code.Append($"#undef {Macro()}\n");
                break;
            case 1:
                code.Append($"#define {Pick(s_flags)}\n");
                break;
            case 2:
                Redefine(code, Pick(s_types), Pick(["float", "float2", "half"]));
                break;
            case 3:
                Redefine(code, Pick(s_expressions), Pick(["p.x", "(p.y + 1)", "p.x * N0", "E1", "N1"]));
                break;
            default:
                Redefine(code, Pick(s_numbers), Pick(["0", "1", "2", "N2", "(N1 + 1)", ValueOrKeyword()]));
                break;
        }
    }

    private void Redefine(StringBuilder code, string name, string body)
    {
        string plain = name.Split('(')[0];

        // 定義済みなら置き換える形と、未定義の場合だけ定義する形の両方を作る。
        code.Append(_random.Next(2) == 0
            ? $"#undef {plain}\n#define {name} {body}\n"
            : $"#ifndef {plain}\n#define {name} {body}\n#endif\n");
    }

    private string Condition() => _random.Next(8) switch
    {
        0 => $"defined({Name()}) && {Condition()}",
        1 => $"defined({Name()}) || {Condition()}",
        2 => $"!defined({Name()})",
        3 => $"{MergedTreeOracle.ValueName} == {_random.Next(3)}",
        4 => $"{MergedTreeOracle.ValueName} > {_random.Next(2)}",
        5 => Pick(s_numbers),
        6 => $"{Pick(s_numbers)} == {_random.Next(3)}",
        _ => $"defined({Name()})",
    };

    private string Expression() => _random.Next(7) switch
    {
        5 => $"C0({Pick(s_numbers)})",
        6 => $"C1({Pick(s_expressions)}, {_random.Next(1, 9)})",
        0 => Pick(s_numbers),
        1 => Pick(s_expressions),
        2 => $"{Pick(s_expressions)} * {Pick(s_numbers)}",
        _ => _random.Next(1, 9).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private string Type() => _random.Next(3) == 0 ? Pick(s_types) : "float";

    private string Keyword() => Pick(["_A", "_B", "_C"]);

    private string ValueOrKeyword() => _random.Next(2) == 0 ? MergedTreeOracle.ValueName : Keyword();

    private string Macro() => Pick([.. s_flags, .. s_numbers, .. s_types, .. s_expressions, .. s_functions, .. s_blocks]);

    private string Name() => _random.Next(3) == 0 ? Macro() : Keyword();

    private string Pick(string[] choices) => choices[_random.Next(choices.Length)];
}
