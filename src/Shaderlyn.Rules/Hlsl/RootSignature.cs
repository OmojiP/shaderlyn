using System.Collections.Frozen;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Shaderlyn.Rules;

/// <summary>ルート署名の、1 つの範囲。</summary>
/// <param name="Letter">レジスタの種類 (<c>b</c>・<c>t</c>・<c>u</c>・<c>s</c>)。</param>
/// <param name="Start">先頭の番号。</param>
/// <param name="Count">番号の数。上限を指定しない場合は <see cref="uint.MaxValue"/>。</param>
/// <param name="Space">レジスタの空間。</param>
/// <param name="Visibility">参照できるステージ (<c>ALL</c>・<c>PIXEL</c> など)。</param>
/// <param name="IsRootDescriptor">テーブルを使用しない <c>CBV</c>・<c>SRV</c>・<c>UAV</c> か。</param>
internal sealed record RootSignatureRange(char Letter, uint Start, uint Count, uint Space, string Visibility, bool IsRootDescriptor)
{
    /// <summary>末尾の番号。</summary>
    public ulong End => Count == uint.MaxValue ? uint.MaxValue : (ulong)Start + Count - 1;
}

/// <summary>ルート署名の誤り。</summary>
/// <param name="Rejecting">誤りにするコンパイラ。</param>
/// <param name="Message">報告する文。</param>
internal sealed record RootSignatureProblem(HlslCompilerSet Rejecting, string Message);

/// <summary><c>[RootSignature("…")]</c> の文字列の内容。</summary>
/// <remarks>文法と制限は、DXC 1.10 と FXC 10.1 の結果に基づく。</remarks>
internal sealed partial class RootSignature
{
    /// <summary>予約された空間の先頭。</summary>
    private const uint ReservedSpace = 0xFFFFFFF0;

    private static readonly FrozenSet<string> RootFlagNames = Words(
        "ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT DENY_VERTEX_SHADER_ROOT_ACCESS DENY_HULL_SHADER_ROOT_ACCESS DENY_DOMAIN_SHADER_ROOT_ACCESS DENY_GEOMETRY_SHADER_ROOT_ACCESS DENY_PIXEL_SHADER_ROOT_ACCESS ALLOW_STREAM_OUTPUT LOCAL_ROOT_SIGNATURE");

    /// <summary>DXC だけが受け付けるルート署名のフラグ。</summary>
    private static readonly FrozenSet<string> DxcRootFlagNames = Words(
        "DENY_AMPLIFICATION_SHADER_ROOT_ACCESS DENY_MESH_SHADER_ROOT_ACCESS CBV_SRV_UAV_HEAP_DIRECTLY_INDEXED SAMPLER_HEAP_DIRECTLY_INDEXED");

    private static readonly FrozenSet<string> DataFlagNames = Words("DATA_VOLATILE DATA_STATIC DATA_STATIC_WHILE_SET_AT_EXECUTE");
    private static readonly FrozenSet<string> RangeFlagNames = Words(
        "DESCRIPTORS_VOLATILE DATA_VOLATILE DATA_STATIC DATA_STATIC_WHILE_SET_AT_EXECUTE DESCRIPTORS_STATIC_KEEPING_BUFFER_BOUNDS_CHECKS");

    private static readonly FrozenSet<string> Visibilities = Words("ALL VERTEX HULL DOMAIN GEOMETRY PIXEL");
    private static readonly FrozenSet<string> DxcVisibilities = Words("AMPLIFICATION MESH");

    /// <summary>静的サンプラーの、名前を値とする引数。</summary>
    private static readonly FrozenDictionary<string, FrozenSet<string>> SamplerValues = new Dictionary<string, FrozenSet<string>>(StringComparer.OrdinalIgnoreCase)
    {
        ["filter"] = new[] { string.Empty, "COMPARISON_", "MINIMUM_", "MAXIMUM_" }.SelectMany(p => new[]
        {
            "MIN_MAG_MIP_POINT", "MIN_MAG_POINT_MIP_LINEAR", "MIN_POINT_MAG_LINEAR_MIP_POINT", "MIN_POINT_MAG_MIP_LINEAR", "MIN_LINEAR_MAG_MIP_POINT",
            "MIN_LINEAR_MAG_POINT_MIP_LINEAR", "MIN_MAG_LINEAR_MIP_POINT", "MIN_MAG_MIP_LINEAR", "ANISOTROPIC",
        }.Select(n => "FILTER_" + p + n)).ToFrozenSet(StringComparer.OrdinalIgnoreCase),
        ["addressU"] = AddressModes(),
        ["addressV"] = AddressModes(),
        ["addressW"] = AddressModes(),
        ["comparisonFunc"] = Words("COMPARISON_NEVER COMPARISON_LESS COMPARISON_EQUAL COMPARISON_LESS_EQUAL COMPARISON_GREATER COMPARISON_NOT_EQUAL COMPARISON_GREATER_EQUAL COMPARISON_ALWAYS"),
        ["borderColor"] = Words("STATIC_BORDER_COLOR_TRANSPARENT_BLACK STATIC_BORDER_COLOR_OPAQUE_BLACK STATIC_BORDER_COLOR_OPAQUE_WHITE"),
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> DxcBorderColors = Words("STATIC_BORDER_COLOR_OPAQUE_BLACK_UINT STATIC_BORDER_COLOR_OPAQUE_WHITE_UINT");

    private readonly List<string> _tokens;
    private readonly bool _isLocal;
    private readonly List<RootSignatureRange> _ranges = [];
    private readonly HashSet<string> _flags = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RootSignatureProblem> _problems = [];
    private int _position;

    private RootSignature(string text, bool isLocal)
    {
        _tokens = [.. TokenPattern().Matches(text).Select(m => m.Value)];
        _isLocal = isLocal;

        try
        {
            ParseElements();
            CheckOverlaps();
            IsComplete = true;
        }
        catch (InvalidSignatureException problem)
        {
            // それぞれのコンパイラは、最初の誤りだけを報告する。
            HlslCompilerSet remaining = _problems.Aggregate(HlslCompilerSet.Both, (set, p) => set & ~p.Rejecting);

            if (remaining != HlslCompilerSet.None)
            {
                _problems.Add(new RootSignatureProblem(remaining, problem.Message));
            }
        }
    }

    /// <summary>レジスタの範囲。文法の誤りがある場合は、誤りより前のものだけ。</summary>
    public IReadOnlyList<RootSignatureRange> Ranges => _ranges;

    /// <summary><c>RootFlags</c> に指定したフラグ。</summary>
    public IReadOnlySet<string> Flags => _flags;

    /// <summary>末尾まで解析できたか。</summary>
    public bool IsComplete { get; }

    /// <summary>コンパイラごとの最初の誤り。</summary>
    public IReadOnlyList<RootSignatureProblem> Problems => _problems;

    /// <summary>文字列を解析する。</summary>
    /// <param name="text">連結した後の文字列。</param>
    /// <param name="isLocal"><c>LocalRootSignature</c> のサブオブジェクトか。</param>
    public static RootSignature Parse(string text, bool isLocal) => new(text, isLocal);

    private static FrozenSet<string> Words(string text) => text.Split(' ').ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static FrozenSet<string> AddressModes()
        => Words("TEXTURE_ADDRESS_WRAP TEXTURE_ADDRESS_MIRROR TEXTURE_ADDRESS_CLAMP TEXTURE_ADDRESS_BORDER TEXTURE_ADDRESS_MIRROR_ONCE");

    private string Current => _position < _tokens.Count ? _tokens[_position] : string.Empty;

    private void ParseElements()
    {
        bool hasFlags = false;

        while (Current.Length > 0)
        {
            string name = Current;

            switch (name.ToUpperInvariant())
            {
                case "ROOTFLAGS":
                    if (hasFlags)
                    {
                        throw new InvalidSignatureException("RootFlags は 1 回だけ指定できます。");
                    }

                    hasFlags = true;
                    ParseRootFlags();
                    break;

                case "ROOTCONSTANTS":
                    ParseConstants();
                    break;

                case "CBV" or "SRV" or "UAV":
                    ParseDescriptor(name.ToUpperInvariant(), null);
                    break;

                case "DESCRIPTORTABLE":
                    ParseTable();
                    break;

                case "STATICSAMPLER":
                    ParseStaticSampler();
                    break;

                default:
                    throw new InvalidSignatureException(
                        $"'{name}' は、ルート署名の要素ではありません。RootFlags・RootConstants・CBV・SRV・UAV・DescriptorTable・StaticSampler のどれかを指定してください。");
            }

            if (Current.Length == 0)
            {
                break;
            }

            if (Current != ",")
            {
                throw new InvalidSignatureException($"要素の間に ',' が必要です ('{Current}' の前)。");
            }

            _position++;
        }
    }

    private void ParseRootFlags()
    {
        _position++;
        Expect("(");

        foreach (string flag in ParseFlags("RootFlags"))
        {
            if (DxcRootFlagNames.Contains(flag))
            {
                RejectIn(HlslCompilerSet.Fxc, $"FXC は、RootFlags の '{flag}' に対応していません。");
            }
            else if (!RootFlagNames.Contains(flag))
            {
                throw new InvalidSignatureException($"'{flag}' は、RootFlags に指定できません。");
            }

            _flags.Add(flag);
        }

        if (!_isLocal && _flags.Contains("LOCAL_ROOT_SIGNATURE"))
        {
            throw new InvalidSignatureException("LOCAL_ROOT_SIGNATURE は、LocalRootSignature のサブオブジェクトだけに指定できます。");
        }

        Expect(")");
    }

    /// <summary><c>0</c> か、<c>|</c> で区切ったフラグの名前を解析する。</summary>
    private List<string> ParseFlags(string owner)
    {
        List<string> flags = [];

        if (Current.Length > 0 && Current.All(char.IsAsciiDigit))
        {
            if (Current.Any(c => c != '0'))
            {
                throw new InvalidSignatureException($"{owner} の値に、0 以外の数値は指定できません。フラグの名前を指定してください。");
            }

            _position++;
            return flags;
        }

        while (true)
        {
            if (!IsWord(Current))
            {
                throw new InvalidSignatureException($"{owner} の値には、フラグの名前が必要です{Found()}。");
            }

            flags.Add(Current);
            _position++;

            if (Current != "|")
            {
                return flags;
            }

            _position++;
        }
    }

    private void ParseConstants()
    {
        (uint Start, uint Space, string Visibility) register = (0, 0, "ALL");
        uint? count = null;
        HashSet<string> seen = ParseArguments("RootConstants", 'b', (name, _) =>
        {
            switch (name)
            {
                case "NUM32BITCONSTANTS":
                    count = ParseInteger("num32BitConstants");
                    return true;
                case "SPACE":
                    register.Space = ParseSpace();
                    return true;
                case "VISIBILITY":
                    register.Visibility = ParseVisibility();
                    return true;
                default:
                    return false;
            }
        }, start => register.Start = start);

        if (count is null)
        {
            throw new InvalidSignatureException("RootConstants には num32BitConstants の指定が必要です。");
        }

        RequireRegister(seen, "RootConstants", 'b');

        if (count == 0)
        {
            RejectIn(HlslCompilerSet.Fxc, "RootConstants の num32BitConstants に 0 は指定できません。");
        }

        _ranges.Add(new RootSignatureRange('b', register.Start, 1, register.Space, register.Visibility, IsRootDescriptor: false));
    }

    /// <summary><c>CBV</c>・<c>SRV</c>・<c>UAV</c>・<c>Sampler</c> を解析する。</summary>
    /// <param name="kind">種類。</param>
    /// <param name="table">テーブルの範囲を追加する先。テーブルの外の場合は <see langword="null"/>。</param>
    private void ParseDescriptor(string kind, List<(RootSignatureRange Range, bool HasOffset)>? table)
    {
        char letter = kind switch { "CBV" => 'b', "SRV" => 't', "UAV" => 'u', _ => 's' };
        uint start = 0;
        uint space = 0;
        uint count = 1;
        bool hasOffset = false;
        string visibility = "ALL";
        List<string> flags = [];
        HashSet<string> seen = ParseArguments(kind, letter, (name, _) =>
        {
            switch (name)
            {
                case "SPACE":
                    space = ParseSpace();
                    return true;
                case "VISIBILITY" when table is null:
                    visibility = ParseVisibility();
                    return true;
                case "FLAGS":
                    flags = ParseFlags("flags");
                    return true;
                case "NUMDESCRIPTORS" when table is not null:
                    if (Current.Equals("unbounded", StringComparison.OrdinalIgnoreCase))
                    {
                        _position++;
                        count = uint.MaxValue;
                    }
                    else
                    {
                        count = ParseInteger("numDescriptors");
                    }

                    return true;
                case "OFFSET" when table is not null:
                    if (Current.Equals("DESCRIPTOR_RANGE_OFFSET_APPEND", StringComparison.OrdinalIgnoreCase))
                    {
                        _position++;
                    }
                    else
                    {
                        hasOffset = ParseInteger("offset") != uint.MaxValue;
                    }

                    return true;
                default:
                    return false;
            }
        }, register => start = register);

        RequireRegister(seen, kind, letter);
        CheckFlags(kind, flags, isRange: table is not null);

        if (count == 0)
        {
            throw new InvalidSignatureException("numDescriptors に 0 は指定できません。");
        }

        if (count != uint.MaxValue && (ulong)start + count - 1 > uint.MaxValue)
        {
            throw new InvalidSignatureException($"{letter}{start} から {count} 個の範囲が、レジスタの番号の上限を超えています。");
        }

        RootSignatureRange range = new(letter, start, count, space, visibility, IsRootDescriptor: table is null);

        if (table is null)
        {
            _ranges.Add(range);
        }
        else
        {
            table.Add((range, hasOffset));
        }
    }

    private void CheckFlags(string kind, List<string> flags, bool isRange)
    {
        FrozenSet<string> names = isRange ? RangeFlagNames : DataFlagNames;

        if (flags.FirstOrDefault(f => !names.Contains(f)) is { } unknown)
        {
            throw new InvalidSignatureException($"'{unknown}' は、{(isRange ? "DescriptorTable の中の" : "DescriptorTable の外の")} {kind} の flags に指定できません。");
        }

        string[] data = [.. flags.Where(DataFlagNames.Contains).Select(f => f.ToUpperInvariant()).Distinct()];
        bool isVolatile = flags.Contains("DESCRIPTORS_VOLATILE", StringComparer.OrdinalIgnoreCase);
        bool keepsChecks = flags.Contains("DESCRIPTORS_STATIC_KEEPING_BUFFER_BOUNDS_CHECKS", StringComparer.OrdinalIgnoreCase);

        if (kind == "SAMPLER" && data.Length > 0)
        {
            throw new InvalidSignatureException($"Sampler の flags に、'{data[0]}' は指定できません。");
        }

        if (data.Length > 1)
        {
            throw new InvalidSignatureException($"flags の '{data[0]}' と '{data[1]}' は、一緒に指定できません。");
        }

        if (isVolatile && data.Contains("DATA_STATIC"))
        {
            throw new InvalidSignatureException("flags の 'DESCRIPTORS_VOLATILE' と 'DATA_STATIC' は、一緒に指定できません。");
        }

        if (keepsChecks && (isVolatile || kind == "SAMPLER"))
        {
            RejectIn(HlslCompilerSet.Fxc, "flags の 'DESCRIPTORS_STATIC_KEEPING_BUFFER_BOUNDS_CHECKS' は、Sampler と、'DESCRIPTORS_VOLATILE' を指定した範囲には指定できません。");
        }
    }

    private void ParseTable()
    {
        List<(RootSignatureRange Range, bool HasOffset)> table = [];
        string? visibility = null;
        _position++;
        Expect("(");

        while (true)
        {
            string name = Current;

            switch (name.ToUpperInvariant())
            {
                case "CBV" or "SRV" or "UAV" or "SAMPLER":
                    ParseDescriptor(name.ToUpperInvariant(), table);
                    break;

                case "VISIBILITY" when visibility is null:
                    _position++;
                    Expect("=");
                    visibility = ParseVisibility();
                    break;

                case "VISIBILITY":
                    throw new InvalidSignatureException("DescriptorTable の 'visibility' は 1 回だけ指定できます。");

                default:
                    throw new InvalidSignatureException($"DescriptorTable の中には、CBV・SRV・UAV・Sampler・visibility のどれかが必要です{Found()}。");
            }

            if (Current != ",")
            {
                break;
            }

            _position++;
        }

        Expect(")");

        if (table.Any(r => r.Range.Letter == 's') && table.Any(r => r.Range.Letter != 's'))
        {
            throw new InvalidSignatureException("同じ DescriptorTable に、Sampler と CBV・SRV・UAV は一緒に指定できません。Sampler は別の DescriptorTable に分けてください。");
        }

        if (table.Count == 0)
        {
            RejectIn(HlslCompilerSet.Dxc, "DescriptorTable の中に、CBV・SRV・UAV・Sampler のどれかが必要です。");
        }

        // オフセットを省略した範囲は、前の範囲の直後に続く。
        for (int i = 1; i < table.Count; i++)
        {
            if (!table[i].HasOffset && table[i - 1].Range.Count == uint.MaxValue)
            {
                throw new InvalidSignatureException("numDescriptors を unbounded にした範囲の後ろの範囲には、offset の指定が必要です。");
            }
        }

        _ranges.AddRange(table.Select(r => r.Range with { Visibility = visibility ?? "ALL" }));
    }

    private void ParseStaticSampler()
    {
        uint start = 0;
        uint space = 0;
        string visibility = "ALL";
        HashSet<string> seen = ParseArguments("StaticSampler", 's', (name, written) =>
        {
            switch (name)
            {
                case "SPACE":
                    space = ParseSpace();
                    return true;
                case "VISIBILITY":
                    visibility = ParseVisibility();
                    return true;
                case "MAXANISOTROPY":
                    if (ParseInteger(written) is > 16 and var anisotropy)
                    {
                        throw new InvalidSignatureException($"maxAnisotropy は 0 から 16 までです ({anisotropy} を指定しています)。");
                    }

                    return true;
                case "MIPLODBIAS":
                    if (ParseFloat(written) is < -16 or > 15.99)
                    {
                        throw new InvalidSignatureException("mipLODBias は -16 から 15.99 までです。");
                    }

                    return true;
                case "MINLOD" or "MAXLOD":
                    _ = ParseFloat(written);
                    return true;
                default:
                    if (!SamplerValues.TryGetValue(written, out FrozenSet<string>? values))
                    {
                        return false;
                    }

                    string value = Current;

                    if (name == "BORDERCOLOR" && DxcBorderColors.Contains(value))
                    {
                        RejectIn(HlslCompilerSet.Fxc, $"FXC は、borderColor の '{value}' に対応していません。");
                    }
                    else if (!values.Contains(value))
                    {
                        throw new InvalidSignatureException($"{written} に '{value}' は指定できません。");
                    }

                    _position++;
                    return true;
            }
        }, register => start = register);

        RequireRegister(seen, "StaticSampler", 's');
        _ranges.Add(new RootSignatureRange('s', start, 1, space, visibility, IsRootDescriptor: false));
    }

    /// <summary>括弧の中の、レジスタと <c>名前 = 値</c> の並びを解析する。</summary>
    /// <param name="owner">要素の名前。</param>
    /// <param name="letter">レジスタの種類。</param>
    /// <param name="parse">大文字の名前と、書いたとおりの名前を受け取り、値を解析する処理。その要素に指定できない名前の場合は <see langword="false"/> を返す。</param>
    /// <param name="setRegister">レジスタの番号を受け取る処理。</param>
    /// <returns>指定した引数の名前。レジスタは空文字列。</returns>
    private HashSet<string> ParseArguments(string owner, char letter, Func<string, string, bool> parse, Action<uint> setRegister)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        _position++;
        Expect("(");

        while (true)
        {
            string name = Current;

            if (RegisterPattern().Match(name) is { Success: true } register)
            {
                if (register.Groups["letter"].Value[0] != letter)
                {
                    throw new InvalidSignatureException($"{owner} のレジスタは {letter} で始まる必要があります ('{name}' を指定しています)。");
                }

                if (!uint.TryParse(register.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out uint number))
                {
                    throw new InvalidSignatureException($"レジスタの番号 '{name}' が、上限を超えています。");
                }

                if (!seen.Add(string.Empty))
                {
                    throw new InvalidSignatureException($"{owner} のレジスタは 1 つだけ指定できます。");
                }

                _position++;
                setRegister(number);
            }
            else
            {
                string key = name.ToUpperInvariant();

                if (!IsWord(name))
                {
                    throw new InvalidSignatureException($"{owner} の引数には、レジスタ ({letter}0 など) か、名前と値の指定が必要です{Found()}。");
                }

                if (seen.Contains(key))
                {
                    throw new InvalidSignatureException($"{owner} の '{name}' は 1 回だけ指定できます。");
                }

                int at = _position++;
                bool isAssigned = Current == "=";
                _position += isAssigned ? 1 : 0;

                // 値を解析する前に、指定できる名前かを確認する。
                if (!isAssigned || !parse(key, name))
                {
                    _position = at;
                    throw new InvalidSignatureException(isAssigned ? $"{owner} に '{name}' は指定できません。" : $"{owner} の引数 '{name}' は、レジスタでも、値の指定でもありません。");
                }

                seen.Add(key);
            }

            if (Current != ",")
            {
                break;
            }

            _position++;
        }

        Expect(")");
        return seen;
    }

    private static void RequireRegister(HashSet<string> seen, string owner, char letter)
    {
        if (!seen.Contains(string.Empty))
        {
            throw new InvalidSignatureException($"{owner} には、レジスタ ({letter}0 など) の指定が必要です。");
        }
    }

    private uint ParseSpace()
        => ParseInteger("space") is var space && space >= ReservedSpace ? throw new InvalidSignatureException($"space に {space} は指定できません。システムが予約した番号です。") : space;

    private string ParseVisibility()
    {
        const string Prefix = "SHADER_VISIBILITY_";
        string value = Current;
        string stage = value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ? value[Prefix.Length..].ToUpperInvariant() : string.Empty;

        if (DxcVisibilities.Contains(stage))
        {
            RejectIn(HlslCompilerSet.Fxc, $"FXC は、visibility の '{value}' に対応していません。");
        }
        else if (!Visibilities.Contains(stage))
        {
            throw new InvalidSignatureException($"visibility に '{value}' は指定できません。{(stage == "COMPUTE" ? "コンピュートシェーダーでは SHADER_VISIBILITY_ALL を使用してください。" : string.Empty)}");
        }

        _position++;
        return stage;
    }

    private uint ParseInteger(string name)
    {
        if (!IntegerPattern().IsMatch(Current) || !uint.TryParse(Current.TrimStart('+'), NumberStyles.None, CultureInfo.InvariantCulture, out uint value))
        {
            throw new InvalidSignatureException($"{name} の値には、0 以上の 10 進数の整数が必要です{Found()}。");
        }

        _position++;
        return value;
    }

    private double ParseFloat(string name)
    {
        if (!FloatPattern().IsMatch(Current)
            || !float.TryParse(Current.TrimEnd('f', 'F'), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) || float.IsInfinity(value))
        {
            throw new InvalidSignatureException($"{name} の値には、小数が必要です{Found()}。");
        }

        _position++;
        return value;
    }

    private void Expect(string token)
    {
        if (Current != token)
        {
            throw new InvalidSignatureException($"'{token}' が必要です{Found()}。");
        }

        _position++;
    }

    private string Found() => Current.Length == 0 ? " (文字列の末尾に達しました)" : $" ('{Current}' が見つかりました)";

    /// <summary>片方のコンパイラだけが誤りにする内容を記録し、解析を続ける。</summary>
    private void RejectIn(HlslCompilerSet compiler, string message)
    {
        if (!_problems.Any(p => p.Rejecting == compiler))
        {
            _problems.Add(new RootSignatureProblem(compiler, message));
        }
    }

    /// <summary>同じステージから参照できる範囲の重なりを検査する。</summary>
    private void CheckOverlaps()
    {
        for (int i = 1; i < _ranges.Count; i++)
        {
            for (int k = 0; k < i; k++)
            {
                (RootSignatureRange one, RootSignatureRange two) = (_ranges[k], _ranges[i]);

                if (one.Letter == two.Letter && one.Space == two.Space && one.Start <= two.End && two.Start <= one.End
                    && (one.Visibility == two.Visibility || one.Visibility == "ALL" || two.Visibility == "ALL"))
                {
                    string space = one.Space == 0 ? string.Empty : $", space{one.Space}";
                    throw new InvalidSignatureException($"レジスタ '{one.Letter}{Math.Max(one.Start, two.Start)}{space}' を、2 か所で指定しています。");
                }
            }
        }
    }

    private static bool IsWord(string token) => token.Length > 0 && (char.IsAsciiLetter(token[0]) || token[0] == '_');

    /// <summary>空白だけを区切りとし、タブと改行は 1 つのトークンにする。</summary>
    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*|[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?[fF]?|[^ ]")]
    private static partial Regex TokenPattern();

    [GeneratedRegex("^(?<letter>[btus])(?<number>[0-9]+)")]
    private static partial Regex RegisterPattern();

    [GeneratedRegex(@"^\+?[0-9]+$")]
    private static partial Regex IntegerPattern();

    [GeneratedRegex(@"^[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?[fF]?$")]
    private static partial Regex FloatPattern();

    /// <summary>両方のコンパイラが誤りにする、ルート署名の文字列。</summary>
    private sealed class InvalidSignatureException(string message) : Exception(message);
}
