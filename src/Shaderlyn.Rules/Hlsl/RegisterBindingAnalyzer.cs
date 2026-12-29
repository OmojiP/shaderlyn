using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;

namespace Shaderlyn.Rules;

/// <summary>宣言の型に合わないレジスタの種類と、誤った register の書き方を報告する (HL0212)。</summary>
/// <remarks>
/// 決まりは DXC 1.10 と FXC 10.1 の実測に基づく。木をコンパイルするコンパイラのどれかが誤りにするものを報告し、片方だけが誤りにするものはそのコンパイラを添える。
/// 1 つの register の注釈には、最初に見つけた誤りだけを報告する。
/// </remarks>
internal sealed partial class RegisterBindingAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>レジスタを割り当てる宣言の種類。</summary>
    private enum Kind
    {
        /// <summary>数値の変数 (グローバルの定数)。</summary>
        Numeric,

        /// <summary>サンプラー。</summary>
        Sampler,

        /// <summary>テクスチャ。</summary>
        Texture,

        /// <summary>読み取り専用のバッファー。</summary>
        Buffer,

        /// <summary>書き込みのできる資源 (UAV)。</summary>
        Uav,

        /// <summary>定数バッファー (cbuffer・ConstantBuffer)。</summary>
        ConstantBuffer,

        /// <summary>テクスチャバッファー (tbuffer・TextureBuffer)。</summary>
        TextureBuffer,
    }

    /// <summary>オブジェクトの型の名前と種類。</summary>
    private static readonly FrozenDictionary<string, Kind> ObjectKinds = BuildObjectKinds();

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.InvalidRegister];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (program.Tree.Language is not HlslLanguageOptions language || !compilation.IsReportable(node))
            {
                continue;
            }

            IEnumerable<(Kind? Kind, ImmutableArray<SemanticSyntax> Semantics)> declarations = node switch
            {
                VariableDeclarationSyntax { Parent: CompilationUnitSyntax or NamespaceDeclarationSyntax } variable
                    when !variable.HasModifier("static") && !variable.HasModifier("groupshared")
                    => variable.Variables.Select(v => (KindOf(compilation, variable.Type.Name), v.Semantics)),
                ConstantBufferDeclarationSyntax buffer
                    => [(buffer.Keyword.Text == "tbuffer" ? Kind.TextureBuffer : Kind.ConstantBuffer, buffer.Semantics)],
                _ => [],
            };

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);
            int? shaderModel = null;
            bool shaderModelRead = false;

            foreach ((Kind? kind, ImmutableArray<SemanticSyntax> semantics) in declarations)
            {
                if (!semantics.Any(IsRegister))
                {
                    continue;
                }

                if (!shaderModelRead)
                {
                    shaderModel = HlslShaderModels.Of(program);
                    shaderModelRead = true;
                }

                foreach ((SemanticSyntax annotation, string message) in Check(kind, semantics, compilers, shaderModel))
                {
                    if (annotation.GetLocation() is { } location && reported.Add(location))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.InvalidRegister, location, message));
                    }
                }
            }
        }
    }

    /// <summary>register の注釈か。</summary>
    private static bool IsRegister(SemanticSyntax annotation)
        => annotation.HasArguments && annotation.Name == "register";

    /// <summary>宣言の型の種類を求める。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="typeName">型の名前。</param>
    /// <returns>種類。構造体などで特定できない場合は <see langword="null"/>。</returns>
    private static Kind? KindOf(ShaderCompilation compilation, string typeName)
        => ObjectKinds.TryGetValue(typeName, out Kind kind)
            ? kind
            : compilation.TypeSystem.TryDescribeNumeric(typeName, out _) ? Kind.Numeric : null;

    /// <summary>1 つの宣言の register の注釈を検査する。</summary>
    /// <param name="kind">宣言の種類。特定できない場合は <see langword="null"/>。</param>
    /// <param name="semantics">宣言の注釈。</param>
    /// <param name="compilers">木をコンパイルするコンパイラ。</param>
    /// <param name="shaderModel">シェーダーモデル。特定できない場合は <see langword="null"/>。</param>
    /// <returns>報告する注釈と文。</returns>
    private static IEnumerable<(SemanticSyntax Annotation, string Message)> Check(
        Kind? kind,
        ImmutableArray<SemanticSyntax> semantics,
        HlslCompilerSet compilers,
        int? shaderModel)
    {
        List<Binding> bindings = [];

        foreach (SemanticSyntax annotation in semantics)
        {
            if (!IsRegister(annotation) || Parse(annotation) is not { } binding)
            {
                continue;
            }

            foreach ((HlslCompilerSet rejecting, string message) in Problems(kind, binding, bindings, shaderModel))
            {
                if ((rejecting & compilers) != 0)
                {
                    yield return (annotation, message + rejecting.Suffix(compilers));
                    break;
                }
            }

            bindings.Add(binding);
        }
    }

    /// <summary>1 つの register の注釈の誤りを、報告する順に並べる。</summary>
    /// <param name="kind">宣言の種類。</param>
    /// <param name="binding">注釈の中身。</param>
    /// <param name="previous">同じ宣言の、前の注釈の中身。</param>
    /// <param name="shaderModel">シェーダーモデル。</param>
    /// <returns>誤りにするコンパイラと文。</returns>
    private static IEnumerable<(HlslCompilerSet Rejecting, string Message)> Problems(Kind? kind, Binding binding, List<Binding> previous, int? shaderModel)
    {
        if (binding.Malformed)
        {
            yield return (HlslCompilerSet.Both, "register の引数の書き方が誤っています。register(t0)、register(t0, space1)、register(ps, t0) のように指定してください。");
            yield break;
        }

        if (binding.Profile is { } profile && ProfilePattern().Match(profile) is { Groups: [_, _, { Success: true } version] } && version.Value[1] >= '6')
        {
            yield return (HlslCompilerSet.Fxc, $"FXC は、シェーダーモデル 6 以降のシェーダーの種類 ('{profile}') を受け付けません。");
        }

        if (binding.Profile is not null && kind is Kind.ConstantBuffer or Kind.TextureBuffer)
        {
            yield return (HlslCompilerSet.Both, $"cbuffer と tbuffer のレジスタには、シェーダーの種類 ('{binding.Profile}') を指定できません。");
        }

        if (binding.Space is { } space)
        {
            if (!SpacePattern().IsMatch(space))
            {
                yield return (HlslCompilerSet.Both, $"'{space}' はレジスタの空間として使用できません。空間は 'space' と番号で指定してください (space1 など)。");
            }

            if (binding.Register is null && kind is not (null or Kind.Numeric))
            {
                yield return (HlslCompilerSet.Fxc, "FXC では、レジスタの番号を省略して空間だけを指定することはできません。");
            }

            if (kind == Kind.Numeric)
            {
                yield return (HlslCompilerSet.Dxc, "数値の変数には、レジスタの空間を指定できません。");
            }

            if (shaderModel < 51)
            {
                yield return (HlslCompilerSet.Fxc, $"レジスタの空間 ('{space}') は、FXC ではシェーダーモデル 5.1 以降でだけ指定できます。");
            }
        }

        if (binding.Register is not { } register)
        {
            yield break;
        }

        char letter = char.ToLowerInvariant(register[0]);

        if ("bcistu".IndexOf(letter) < 0)
        {
            yield return (kind is null or Kind.Numeric ? HlslCompilerSet.Dxc : HlslCompilerSet.Both,
                $"'{register}' はレジスタとして使用できません。レジスタの種類は b・c・i・s・t・u のどれかで指定してください。");
            yield break;
        }

        if (kind is { } known)
        {
            (string allowed, string name) = Expected(known);

            if (allowed.IndexOf(letter) < 0)
            {
                yield return (known == Kind.Numeric ? HlslCompilerSet.Dxc : HlslCompilerSet.Both,
                    $"'{register}' は{name}のレジスタには使用できません。{Describe(allowed)} のレジスタを指定してください。");
            }
            else if (shaderModel >= 51 && (known, letter) is (Kind.Sampler, 't') or (Kind.Texture, 's'))
            {
                string only = known == Kind.Sampler ? "s" : "t";
                yield return (HlslCompilerSet.Fxc, $"'{register}' は{name}のレジスタには使用できません。FXC のシェーダーモデル 5.1 以降では、{only} のレジスタを指定してください。");
            }
        }

        if (!RegisterPattern().IsMatch(register))
        {
            yield return (kind is null ? HlslCompilerSet.Dxc : HlslCompilerSet.Both, $"'{register}' はレジスタとして使用できません。種類の文字の後ろには、番号だけを指定してください ({letter}0 など)。");
            yield break;
        }

        if (binding.Number is { } number && !uint.TryParse(number, out _))
        {
            yield return (HlslCompilerSet.Dxc, $"レジスタの番号 '{number}' が大きすぎます。4294967295 以下にしてください。");
        }

        if (binding.Subscript?.StartsWith('-') == true)
        {
            yield return (HlslCompilerSet.Dxc, "レジスタの添字に負の数は指定できません。");
        }

        if (binding.Number is not null && binding.Subscript is null)
        {
            foreach (Binding other in previous)
            {
                if (other.Register is { } first && other.Number is not null && other.Subscript is null
                    && first[0] == register[0] && other.Number != binding.Number)
                {
                    HlslCompilerSet rejecting = other.Profile == binding.Profile
                        ? HlslCompilerSet.Both
                        : other.Profile is null || binding.Profile is null ? HlslCompilerSet.Dxc : HlslCompilerSet.None;

                    if (rejecting != HlslCompilerSet.None)
                    {
                        yield return (rejecting, $"この宣言には、すでに別のレジスタ '{first}' を指定しています。同じ種類のレジスタは 1 つだけ指定できます。");
                    }
                }
            }
        }
    }

    /// <summary>種類ごとの、使用できるレジスタの文字と種類の名前。</summary>
    private static (string Allowed, string Name) Expected(Kind kind) => kind switch
    {
        Kind.Numeric => ("bci", "数値の変数"),
        Kind.Sampler => ("st", "サンプラー"),
        Kind.Texture => ("ts", "テクスチャ"),
        Kind.Buffer => ("t", "読み取り専用のバッファー"),
        Kind.Uav => ("u", "書き込みのできる資源 (UAV)"),
        Kind.ConstantBuffer => ("b", "定数バッファー"),
        _ => ("t", "テクスチャバッファー"),
    };

    /// <summary>使用できるレジスタの文字を文にする (<c>st</c> → <c>s か t</c>)。</summary>
    private static string Describe(string allowed) => allowed.Length switch
    {
        1 => allowed,
        2 => $"{allowed[0]} か {allowed[1]}",
        _ => string.Join("・", allowed.ToCharArray()) + " のどれか",
    };

    /// <summary>register の注釈の引数を解析する。</summary>
    /// <param name="annotation">注釈。</param>
    /// <returns>中身。読み取れない形の場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// 引数が 2 つの場合、1 つ目がシェーダーの種類 (<c>ps</c>・<c>vs_5_0</c> など) なら種類とレジスタ、レジスタの形なら レジスタと空間とする。
    /// DXC も FXC も、シェーダーの種類は小文字でだけ受け付ける。
    /// </remarks>
    private static Binding? Parse(SemanticSyntax annotation)
    {
        string text = string.Concat(annotation.ArgumentTokens.Select(t => t.Text));

        if (text.Length == 0)
        {
            return Binding.Invalid;
        }

        List<string> parts = SplitArguments(text);

        (string? profile, string? register, string? space) = parts switch
        {
            [var only] when only.StartsWith("space", StringComparison.Ordinal) => (null, null, only),
            [var only] => (null, only, null),
            [var first, var second] when ProfilePattern().IsMatch(first) && second.StartsWith("space", StringComparison.Ordinal) => (first, null, second),
            [var first, var second] when ProfilePattern().IsMatch(first) => (first, second, null),
            [var first, var second] when RegisterPattern().IsMatch(first) => ((string?)null, first, second),
            [var first, var second, var third] when ProfilePattern().IsMatch(first) => (first, second, third),
            _ => (null, null, null),
        };

        if (register is null && space is null)
        {
            return null;
        }

        if (register?.Length == 0 || (register is { } r && char.IsAsciiDigit(r[0])))
        {
            return Binding.Invalid;
        }

        if (register is null)
        {
            return new Binding(profile, null, null, null, space);
        }

        Match match = RegisterPattern().Match(register);

        if (match.Success && match.Groups["subscript"] is { Success: true, Length: 0 })
        {
            return Binding.Invalid;
        }

        return match.Success
            ? new Binding(profile, register, match.Groups["number"].Value is { Length: > 0 } number ? number : null,
                match.Groups["subscript"].Success ? match.Groups["subscript"].Value : null, space)
            : register.Length > 0 && !char.IsAsciiLetter(register[0]) && register[0] != '_'
                ? null
                : new Binding(profile, register, null, null, space);
    }

    /// <summary>括弧の外のコンマで引数を分ける。</summary>
    private static List<string> SplitArguments(string text)
    {
        List<string> parts = [];
        int depth = 0;
        int start = 0;

        for (int i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '[' or '(':
                    depth++;
                    break;
                case ']' or ')':
                    depth--;
                    break;
                case ',' when depth == 0:
                    parts.Add(text[start..i]);
                    start = i + 1;
                    break;
            }
        }

        parts.Add(text[start..]);
        return parts;
    }

    /// <summary>オブジェクトの型の表を作る。</summary>
    private static FrozenDictionary<string, Kind> BuildObjectKinds()
    {
        Dictionary<string, Kind> table = new(StringComparer.Ordinal);

        void Add(Kind kind, string names)
        {
            foreach (string name in names.Split(' '))
            {
                table[name] = kind;
            }
        }

        Add(Kind.Sampler, "SamplerState SamplerComparisonState sampler sampler1D sampler2D sampler3D samplerCUBE");
        Add(Kind.Texture, "Texture1D Texture1DArray Texture2D Texture2DArray Texture2DMS Texture2DMSArray Texture3D TextureCube TextureCubeArray texture Texture");
        Add(Kind.Buffer, "Buffer StructuredBuffer ByteAddressBuffer");
        Add(Kind.Uav, "RWBuffer RWByteAddressBuffer RWStructuredBuffer RWTexture1D RWTexture1DArray RWTexture2D RWTexture2DArray RWTexture3D "
            + "RWTexture2DMS RWTexture2DMSArray RasterizerOrderedBuffer RasterizerOrderedByteAddressBuffer RasterizerOrderedStructuredBuffer "
            + "RasterizerOrderedTexture1D RasterizerOrderedTexture1DArray RasterizerOrderedTexture2D RasterizerOrderedTexture2DArray RasterizerOrderedTexture3D "
            + "AppendStructuredBuffer ConsumeStructuredBuffer FeedbackTexture2D FeedbackTexture2DArray");
        Add(Kind.ConstantBuffer, "ConstantBuffer");
        Add(Kind.TextureBuffer, "TextureBuffer");

        return table.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>シェーダーの種類 (<c>ps</c>・<c>vs_5_0</c> など)。</summary>
    [GeneratedRegex(@"^(ps|vs|gs|hs|ds|cs)(_\d+_\d+)?$")]
    private static partial Regex ProfilePattern();

    /// <summary>レジスタ (<c>t0</c>・<c>s</c>・<c>s2[8]</c> など)。</summary>
    [GeneratedRegex(@"^[A-Za-z](?<number>\d*)(\[(?<subscript>[^\]]*)\])?$")]
    private static partial Regex RegisterPattern();

    /// <summary>レジスタの空間 (<c>space1</c>)。</summary>
    [GeneratedRegex(@"^space\d+$")]
    private static partial Regex SpacePattern();

    /// <summary>register の注釈の中身。</summary>
    /// <param name="Profile">シェーダーの種類。無ければ <see langword="null"/>。</param>
    /// <param name="Register">レジスタ。空間だけの場合は <see langword="null"/>。</param>
    /// <param name="Number">レジスタの番号。存在しないか読み取れない場合は <see langword="null"/>。</param>
    /// <param name="Subscript">角括弧の添字。無ければ <see langword="null"/>。</param>
    /// <param name="Space">空間。無ければ <see langword="null"/>。</param>
    private sealed record Binding(string? Profile, string? Register, string? Number, string? Subscript, string? Space)
    {
        /// <summary>引数の書き方が誤っている注釈。</summary>
        public static Binding Invalid { get; } = new(null, null, null, null, null) { Malformed = true };

        /// <summary>引数の書き方が誤っているか。</summary>
        public bool Malformed { get; private init; }
    }
}
