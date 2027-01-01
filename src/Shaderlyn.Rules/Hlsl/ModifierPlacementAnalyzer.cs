using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>宣言の場所や型に使用できない修飾子と、一緒に使用できない修飾子の組を報告する (HL0401)。</summary>
/// <remarks>
/// 表は DXC 1.10 と FXC 10.1 の実測に基づく。木をコンパイルするコンパイラのどれかが誤りにするものを報告し、片方だけが誤りにするものはそのコンパイラを添える。
/// 型による判定は、型を数値型か既知のオブジェクト型として特定できる場合だけ行う。
/// </remarks>
internal sealed class ModifierPlacementAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>宣言の場所。</summary>
    private enum Place
    {
        /// <summary>グローバル変数。</summary>
        Global,

        /// <summary>cbuffer の中の変数。</summary>
        ConstantBuffer,

        /// <summary>typedef。</summary>
        Typedef,

        /// <summary>関数。</summary>
        Function,

        /// <summary>構造体の中の関数。</summary>
        Method,

        /// <summary>仮引数。</summary>
        Parameter,

        /// <summary>構造体のフィールド。</summary>
        Field,

        /// <summary>局所変数。</summary>
        Local,

        /// <summary>型変換。</summary>
        Cast,
    }

    private const string Interpolation = "nointerpolation linear centroid noperspective sample center";
    private const string Geometry = "point line triangle lineadj triangleadj";
    private const string Usage = "in out inout";

    /// <summary>場所ごとの、使用できない修飾子と誤りにするコンパイラ。</summary>
    private static readonly FrozenDictionary<(Place, string), HlslCompilerSet> Placement = BuildPlacement();

    /// <summary>一緒に使用できない修飾子の組と、その組を誤りにする場所とコンパイラ。</summary>
    private static readonly ImmutableArray<(string First, string Second, Place[] Places, HlslCompilerSet Compilers)> Conflicts = BuildConflicts();

    /// <summary>UAV でない、globallycoherent を付けられないオブジェクトの型。</summary>
    private static readonly FrozenSet<string> ReadOnlyResources = new[]
    {
        "Buffer", "ByteAddressBuffer", "StructuredBuffer", "Texture1D", "Texture1DArray", "Texture2D", "Texture2DArray",
        "Texture2DMS", "Texture2DMSArray", "Texture3D", "TextureCube", "TextureCubeArray",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.ModifierNotAllowed];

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

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);

            if (node is TypeSyntax type)
            {
                foreach ((ShaderSyntaxToken token, string message) in CheckTypeArguments(compilation, type, compilers).Concat(CheckAlias(program, type, compilers))
                    .Concat(CheckElementModifiers(program, ModifiersOf(type), type.Name, type.TemplateArguments, compilers)))
                {
                    if (token.GetLocation() is { } location && !reported.Contains(location))
                    {
                        reported.Add(location);
                        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ModifierNotAllowed, location, message));
                    }
                }

                continue;
            }

            if (node is StructDeclarationSyntax { Declarators.IsEmpty: false } owner && owner.Ancestors().Any(a => a is FunctionDeclarationSyntax) && owner.Parent is not StructDeclarationSyntax
                && FindSemantic(owner, Place.Local) is { } attached && (attached.Compilers & compilers) != 0
                && attached.Token.GetLocation() is { } attachedAt && !reported.Contains(attachedAt))
            {
                reported.Add(attachedAt);
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ModifierNotAllowed, attachedAt,
                    $"{NameOf(Place.Local)}に ': {attached.Token.Text}' を付けることはできません。{attached.Compilers.Suffix(compilers)}"));
            }

            if (node is StructDeclarationSyntax { Modifiers.IsEmpty: false } structure)
            {
                foreach ((ShaderSyntaxToken token, string message) in CheckStruct(compilation, structure, compilers))
                {
                    if (token.GetLocation() is { } location && !reported.Contains(location))
                    {
                        reported.Add(location);
                        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ModifierNotAllowed, location, message));
                    }
                }

                continue;
            }

            if (Describe(node) is not { } declaration)
            {
                continue;
            }

            if (FindSemantic(node, declaration.Place) is { } semantic
                && (semantic.Compilers & compilers) != 0
                && semantic.Token.GetLocation() is { } where
                && !reported.Contains(where))
            {
                reported.Add(where);
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ModifierNotAllowed, where,
                    $"{NameOf(declaration.Place)}に ': {semantic.Token.Text}' を付けることはできません。{semantic.Compilers.Suffix(compilers)}"));
            }

            foreach ((ShaderSyntaxToken token, string message) in Check(compilation, declaration.Place, declaration.Modifiers, declaration.TypeName, compilers).Concat(CheckUnsigned(node, declaration.Modifiers, compilers)).Concat(CheckTrailing(node, compilers)).Concat(CheckGroupShared(node, compilers))
                .Concat(node is TypedefDeclarationSyntax && declaration.TypeName is { } alias && program.Tree.Root.TypeAliases.ContainsKey(alias) ? CheckAlias(program, alias, declaration.Modifiers, compilers) : [])
                .Concat(node is TypedefDeclarationSyntax typedef && declaration.TypeName is { } aliased
                    ? CheckElementModifiers(program, declaration.Modifiers, aliased, [.. typedef.Tokens.Skip(declaration.Modifiers.Length + 1).SkipWhile(t => t.Kind == ShaderSyntaxKind.LessThanToken)], compilers)
                    : []))
            {
                if (token.GetLocation() is { } location && !reported.Contains(location))
                {
                    reported.Add(location);
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ModifierNotAllowed, location, message));
                }
            }
        }
    }

    /// <summary>構造体の定義の前の修飾子を検査する。修飾子は、続けて宣言する変数に付く。</summary>
    private static IEnumerable<(ShaderSyntaxToken Token, string Message)> CheckStruct(ShaderCompilation compilation, StructDeclarationSyntax structure, HlslCompilerSet compilers)
    {
        if (!structure.Declarators.IsEmpty)
        {
            Place place = structure.Parent switch
            {
                CompilationUnitSyntax => Place.Global,
                StructDeclarationSyntax => Place.Field,
                _ => Place.Local,
            };

            return structure.Parent is CompilationUnitSyntax or StructDeclarationSyntax || structure.Ancestors().Any(a => a is FunctionDeclarationSyntax)
                ? structure.Modifiers.FirstOrDefault(m => m.Text is "row_major" or "column_major") is { } major
                    ? [(major, $"'{major.Text}' は行列の型だけに使用できます。")]
                    : Check(compilation, place, structure.Modifiers, null, compilers)
                : [];
        }

        // FXC は、名前のない class と、構造体と同じ名前の別名だけを受け付けない。
        if (!structure.AliasTokens.IsEmpty)
        {
            string? mistake = structure.Keyword.Text == "class" && structure.AliasTokens.Contains(structure.NameToken!) ? "名前のない class に、typedef で別名を付けることはできません。"
                : structure.AliasTokens.Any(a => a.Text == structure.NameToken?.Text && !ReferenceEquals(a, structure.NameToken)) ? $"構造体と同じ名前の別名 '{structure.NameToken!.Text}' は宣言できません。"
                : null;

            return mistake is not null && compilers.HasFlag(HlslCompilerSet.Fxc) ? [(structure.Modifiers[0], mistake + HlslCompilerSet.Fxc.Suffix(compilers))] : [];
        }

        // DXC は、変数を宣言しない構造体の修飾子の多くを無視する。
        HlslCompilerSet rejecting = HlslCompilerSet.Fxc | (structure.Modifiers.Any(m => m.Text is "inline" or "volatile") ? HlslCompilerSet.Dxc : HlslCompilerSet.None);

        return (rejecting & compilers) != 0
            ? [(structure.Modifiers[0], $"変数を宣言しない構造体の定義に、'{structure.Modifiers[0].Text}' は使用できません。{rejecting.Suffix(compilers)}")]
            : [];
    }

    /// <summary><c>export</c> か <c>[noinline]</c> を付けた関数の、<c>groupshared</c> の仮引数を探す。</summary>
    private static IEnumerable<(ShaderSyntaxToken Token, string Message)> CheckGroupShared(ShaderSyntaxNode node, HlslCompilerSet compilers)
        => compilers.HasFlag(HlslCompilerSet.Dxc)
           && node is ParameterSyntax { Parent: FunctionDeclarationSyntax function } parameter
           && parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).FirstOrDefault(m => m.Text == "groupshared") is { } modifier
           && (function.ModifierTokens.Any(m => m.Text == "export") || function.Attributes.Any(a => a.Name == "noinline"))
               ? [(modifier, $"export か [noinline] を付けた関数の仮引数に、'groupshared' は使用できません。{HlslCompilerSet.Dxc.Suffix(compilers)}")]
               : [];

    /// <summary>局所変数か typedef に付けたセマンティクスを探す。DXC は、局所変数の <c>register</c> を無視する。</summary>
    private static (ShaderSyntaxToken Token, HlslCompilerSet Compilers)? FindSemantic(ShaderSyntaxNode node, Place place)
    {
        switch (node)
        {
            case VariableDeclarationSyntax or StructDeclarationSyntax when place == Place.Local:
                IEnumerable<VariableDeclaratorSyntax> variables = node is StructDeclarationSyntax structure ? structure.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>() : ((VariableDeclarationSyntax)node).Variables;
                return variables.SelectMany(v => v.Semantics).FirstOrDefault(s => !s.NameToken.IsMissing) is { } semantic
                    ? (semantic.NameToken, semantic.HasArguments ? HlslCompilerSet.Fxc : HlslCompilerSet.Both)
                    : null;

            case TypedefDeclarationSyntax typedef when !typedef.Tokens.Any(t => t.Kind == ShaderSyntaxKind.OpenBraceToken):
                return typedef.Tokens.SkipWhile(t => t.Kind != ShaderSyntaxKind.ColonToken).Skip(1).FirstOrDefault() is { Kind: ShaderSyntaxKind.IdentifierToken } name
                    ? (name, HlslCompilerSet.Both)
                    : null;

            default:
                return null;
        }
    }

    /// <summary>宣言の場所・修飾子・型の名前を取り出す。</summary>
    /// <param name="node">ノード。</param>
    /// <returns>宣言の中身。修飾子を持つ宣言でない場合は <see langword="null"/>。</returns>
    private static (Place Place, ImmutableArray<ShaderSyntaxToken> Modifiers, string? TypeName)? Describe(ShaderSyntaxNode node)
    {
        switch (node)
        {
            case VariableDeclarationSyntax variable:
            {
                Place place = variable.Parent switch
                {
                    StructDeclarationSyntax => Place.Field,
                    ConstantBufferDeclarationSyntax => Place.ConstantBuffer,
                    CompilationUnitSyntax => Place.Global,
                    _ when variable.Ancestors().Any(a => a is FunctionDeclarationSyntax) => Place.Local,
                    _ => Place.Global,
                };

                return variable.Parent is CompilationUnitSyntax or StructDeclarationSyntax or ConstantBufferDeclarationSyntax || place == Place.Local
                    ? (place, [.. variable.ModifierTokens.Concat(variable.Type.ModifierTokens).Where(t => !IsStaticConstMember(place, variable, t))], variable.Type.Name)
                    : null;
            }

            case FunctionDeclarationSyntax function:
                return (function.Parent is StructDeclarationSyntax ? Place.Method : Place.Function,
                    [.. function.ModifierTokens, .. function.ReturnType.ModifierTokens], function.ReturnType.Name);
            case ParameterSyntax parameter:
                return (Place.Parameter, [.. parameter.ModifierTokens, .. parameter.Type.ModifierTokens], parameter.Type.Name);
            case CastExpressionSyntax cast:
                return (Place.Cast, cast.Type.ModifierTokens, cast.Type.Name);
            case TypedefDeclarationSyntax typedef:
            {
                ImmutableArray<ShaderSyntaxToken> modifiers = [.. typedef.Tokens.TakeWhile(t => HlslKeywords.DeclarationModifiers.Contains(t.Text))];
                return (Place.Typedef, modifiers, typedef.Tokens.Length > modifiers.Length ? typedef.Tokens[modifiers.Length].Text : null);
            }
            default:
                return null;
        }
    }

    /// <summary>構造体の静的なメンバーの const か。静的なメンバー (static const float k = 1;) には const を付けられる。</summary>
    private static bool IsStaticConstMember(Place place, VariableDeclarationSyntax variable, ShaderSyntaxToken token)
        => place == Place.Field && token.Text == "const" && variable.ModifierTokens.Concat(variable.Type.ModifierTokens).Any(t => t.Text == "static");

    /// <summary>1 つの宣言の修飾子を検査する。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="place">宣言の場所。</param>
    /// <param name="modifiers">修飾子。</param>
    /// <param name="typeName">型の名前。特定できない場合は <see langword="null"/>。</param>
    /// <param name="compilers">木をコンパイルするコンパイラ。</param>
    /// <returns>報告する修飾子と文。</returns>
    private static IEnumerable<(ShaderSyntaxToken Token, string Message)> Check(
        ShaderCompilation compilation,
        Place place,
        ImmutableArray<ShaderSyntaxToken> modifiers,
        string? typeName,
        HlslCompilerSet compilers)
    {
        foreach (ShaderSyntaxToken modifier in modifiers)
        {
            if (Placement.TryGetValue((place, modifier.Text), out HlslCompilerSet rejecting) && (rejecting & compilers) != 0)
            {
                yield return (modifier, $"'{modifier.Text}' は{NameOf(place)}には使用できません。{rejecting.Suffix(compilers)}");
            }
            else if (TypeProblem(compilation, place, modifier.Text, typeName) is { } problem && (problem.Compilers & compilers) != 0)
            {
                yield return (modifier, problem.Message + problem.Compilers.Suffix(compilers));
            }
        }

        foreach (ShaderSyntaxToken repeated in modifiers.GroupBy(m => m.Text).SelectMany(g => g.Skip(1)))
        {
            HlslCompilerSet rejecting = place == Place.Parameter && repeated.Text is "in" or "out" or "inout" ? HlslCompilerSet.Both : HlslCompilerSet.Fxc;

            if ((rejecting & compilers) != 0)
            {
                yield return (repeated, $"'{repeated.Text}' が重複しています。{rejecting.Suffix(compilers)}");
            }
        }

        // FXC の構文では、snorm・unorm・unsigned は型の一部である。
        for (int i = 0; compilers.HasFlag(HlslCompilerSet.Fxc) && i < modifiers.Length - 1; i++)
        {
            if (modifiers[i].Span.End <= modifiers[i + 1].Span.Start && modifiers[i].Text is "snorm" or "unorm" or "unsigned" && modifiers[i + 1].Text is not ("snorm" or "unorm" or "unsigned"))
            {
                yield return (modifiers[i], $"'{modifiers[i].Text}' は型の直前に書く必要があります。{HlslCompilerSet.Fxc.Suffix(compilers)}");
            }
        }

        foreach ((string first, string second, Place[] places, HlslCompilerSet rejecting) in Conflicts)
        {
            if ((rejecting & compilers) != 0 && places.Contains(place)
                && modifiers.FirstOrDefault(m => m.Text == first) is { } one
                && modifiers.FirstOrDefault(m => m.Text == second) is { } other)
            {
                yield return (one.Span.Start > other.Span.Start ? one : other, $"'{first}' と '{second}' は{NameOf(place)}に一緒に使用できません。{rejecting.Suffix(compilers)}");
            }
        }
    }

    /// <summary>書き込みのできない、globallycoherent を付けられないリソースの型の名前か。</summary>
    internal static bool IsReadOnlyResource(string type) => ReadOnlyResources.Contains(type);

    /// <summary>型によって使用できない修飾子を判定する。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="place">宣言の場所。</param>
    /// <param name="modifier">修飾子。</param>
    /// <param name="typeName">型の名前。</param>
    /// <returns>文と誤りにするコンパイラ。問題が無いか、型を特定できない場合は <see langword="null"/>。</returns>
    private static (string Message, HlslCompilerSet Compilers)? TypeProblem(ShaderCompilation compilation, Place place, string modifier, string? typeName)
    {
        if (typeName is null)
        {
            return null;
        }

        bool numeric = compilation.TypeSystem.TryDescribeNumeric(typeName, out ShaderNumericShape shape);

        return modifier switch
        {
            "signed" => ("HLSL では 'signed' を使用できません。符号付きの整数には int を使用してください。", HlslCompilerSet.Both),

            // unsigned int の型の名前は uint になる。DXC は min16int も受け付ける。
            "unsigned" when numeric && shape.BaseName is "min16int" or "min16uint"
                => ("'unsigned' は int とそのベクトル・行列にだけ使用できます。", HlslCompilerSet.Fxc),
            "unsigned" when (numeric && !shape.BaseName.StartsWith("uint", StringComparison.Ordinal) && !shape.BaseName.StartsWith("int", StringComparison.Ordinal) && shape.BaseName != "dword")
                || ResourceElementTypeAnalyzer.IsResource(typeName)
                => ("'unsigned' は int とそのベクトル・行列にだけ使用できます。", HlslCompilerSet.Both),
            "row_major" or "column_major" when (numeric ? shape.Kind != ShaderNumericKind.Matrix : IsNotNumeric(compilation, typeName))
                => ($"'{modifier}' は行列の型にだけ使用できます。", HlslCompilerSet.Both),
            "snorm" or "unorm" when (numeric ? shape.BaseName is not ("half" or "float" or "double" or "min16float" or "min10float" or "float16_t" or "float32_t" or "float64_t") : IsNotNumeric(compilation, typeName))
                => ($"'{modifier}' は浮動小数の型にだけ使用できます。", HlslCompilerSet.Both),
            "globallycoherent" or "reordercoherent" when (numeric || ReadOnlyResources.Contains(typeName) || (modifier == "reordercoherent" && HlslNodeObjects.Find(typeName) is not null)) && place is not (Place.Field or Place.Typedef)
                => ($"'{modifier}' は書き込みのできるバッファーとテクスチャ (RWBuffer など) にだけ使用できます。",
                    modifier == "globallycoherent" && place is Place.Global or Place.ConstantBuffer ? HlslCompilerSet.Both : HlslCompilerSet.Dxc),
            _ => null,
        };
    }

    /// <summary>数値でないと特定できる型か。型引数と、宣言が見つからない型の場合は <see langword="false"/>。</summary>
    private static bool IsNotNumeric(ShaderCompilation compilation, string typeName)
        => typeName is "void" or "SamplerState" or "ConstantBuffer" or "TextureBuffer" || ResourceElementTypeAnalyzer.IsResource(typeName)
           || compilation.Programs.Any(p => p.Structs.Any(s => s.Name == typeName));

    /// <summary>型引数に付けた修飾子 (<c>vector&lt;row_major float, 2&gt;</c>) を検査する。</summary>
    /// <remarks>FXC は、<c>snorm</c>・<c>unorm</c>・<c>unsigned</c> のほかの修飾子を受け付けない。</remarks>
    private static IEnumerable<(ShaderSyntaxToken Token, string Message)> CheckTypeArguments(ShaderCompilation compilation, TypeSyntax type, HlslCompilerSet compilers)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = type.TemplateArguments;

        for (int i = 0; i < tokens.Length; i++)
        {
            if ((i > 0 && tokens[i - 1].Kind is not (ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.LessThanToken)) || !IsTypeModifier(tokens[i].Text))
            {
                continue;
            }

            ImmutableArray<ShaderSyntaxToken> modifiers = [.. tokens.Skip(i).TakeWhile(t => IsTypeModifier(t.Text))];
            string? element = i + modifiers.Length < tokens.Length ? tokens[i + modifiers.Length].Text : null;

            foreach (ShaderSyntaxToken modifier in modifiers)
            {
                if (TypeProblem(compilation, Place.Cast, modifier.Text, element) is { } problem && (problem.Compilers & compilers) != 0)
                {
                    yield return (modifier, problem.Message + problem.Compilers.Suffix(compilers));
                }
                else if ((modifier.Text switch { "static" or "volatile" => HlslCompilerSet.Both, "snorm" or "unorm" or "unsigned" => HlslCompilerSet.None, _ => HlslCompilerSet.Fxc }) is var rejecting && (rejecting & compilers) != 0)
                {
                    yield return (modifier, $"型引数に '{modifier.Text}' は使用できません。{rejecting.Suffix(compilers)}");
                }
            }

            foreach ((string first, string second) in new[] { ("row_major", "column_major"), ("snorm", "unorm") })
            {
                if (modifiers.FirstOrDefault(m => m.Text == first) is { } one && modifiers.FirstOrDefault(m => m.Text == second) is { } other)
                {
                    yield return (one.Span.Start > other.Span.Start ? one : other, $"'{first}' と '{second}' は一緒に使用できません。");
                }
            }
        }

        static bool IsTypeModifier(string text) => text is "row_major" or "column_major" or "snorm" or "unorm" or "unsigned" or "const" or "static" or "volatile" or "precise" or "in" or "out" or "inout" or "uniform"
            or "nointerpolation" or "linear" or "centroid" or "noperspective";
    }

    /// <summary>typedef の別名に付けた、別名の修飾子と一緒に使用できない修飾子を検査する。</summary>
    /// <remarks>FXC では、別名に <c>snorm</c> と <c>unorm</c> を付けられない。</remarks>
    private static IEnumerable<(ShaderSyntaxToken Token, string Message)> CheckAlias(AnalyzedProgram program, TypeSyntax type, HlslCompilerSet compilers)
    {
        return type.AliasOf is null ? [] : CheckAlias(program, type.NameToken.Text, ModifiersOf(type), compilers);
    }

    private static ImmutableArray<ShaderSyntaxToken> ModifiersOf(TypeSyntax type) => type.Parent switch
    {
        VariableDeclarationSyntax variable => [.. variable.ModifierTokens, .. type.ModifierTokens],
        ParameterSyntax parameter => [.. parameter.ModifierTokens, .. type.ModifierTokens],
        FunctionDeclarationSyntax function => [.. function.ModifierTokens, .. type.ModifierTokens],
        _ => type.ModifierTokens,
    };

    /// <summary><c>vector&lt;T, n&gt;</c>・<c>matrix&lt;T, r, c&gt;</c> に付けた <c>snorm</c>・<c>unorm</c> と、要素の型の修飾子の組を検査する。</summary>
    /// <param name="program">検査する木。</param>
    /// <param name="modifiers">型の修飾子。</param>
    /// <param name="typeName">型の名前。</param>
    /// <param name="arguments">山括弧の中のトークン。</param>
    /// <param name="compilers">木をコンパイルするコンパイラ。</param>
    /// <remarks>FXC では、山括弧の付いた型の前に <c>snorm</c> と <c>unorm</c> を書けない。</remarks>
    private static IEnumerable<(ShaderSyntaxToken Token, string Message)> CheckElementModifiers(
        AnalyzedProgram program,
        ImmutableArray<ShaderSyntaxToken> modifiers,
        string typeName,
        ImmutableArray<ShaderSyntaxToken> arguments,
        HlslCompilerSet compilers)
    {
        if (arguments.IsDefaultOrEmpty)
        {
            yield break;
        }

        ImmutableArray<ShaderSyntaxToken> inner = [.. arguments.TakeWhile(t => Opposite(t.Text) is not null)];
        string? element = inner.Length < arguments.Length ? arguments[inner.Length].Text : null;
        bool isAlias = element is not null && program.Tree.Root.TypeAliases.ContainsKey(element);
        HashSet<string> applied = [.. inner.Select(t => t.Text), .. isAlias ? ModifiersOf(program, element!, 0) : []];

        if (isAlias)
        {
            foreach ((ShaderSyntaxToken Token, string Message) found in CheckAlias(program, element!, inner, compilers))
            {
                yield return found;
            }
        }

        foreach (ShaderSyntaxToken modifier in modifiers.Where(m => typeName is "vector" or "matrix" && m.Text is "snorm" or "unorm"))
        {
            if (applied.Contains(Opposite(modifier.Text)!))
            {
                yield return (modifier, $"'{modifier.Text}' は、要素の型の '{Opposite(modifier.Text)}' と一緒に使用できません。");
            }
            else if (compilers.HasFlag(HlslCompilerSet.Fxc))
            {
                yield return (modifier, $"'{modifier.Text}' は、{typeName}<…> の前には書けません。要素の型に付けてください。{HlslCompilerSet.Fxc.Suffix(compilers)}");
            }
        }
    }

    private static IEnumerable<(ShaderSyntaxToken Token, string Message)> CheckAlias(AnalyzedProgram program, string name, ImmutableArray<ShaderSyntaxToken> modifiers, HlslCompilerSet compilers)
    {
        foreach (ShaderSyntaxToken modifier in modifiers)
        {
            if (Opposite(modifier.Text) is not { } opposite)
            {
                continue;
            }

            if (ModifiersOf(program, name, 0).Contains(opposite))
            {
                yield return (modifier, $"'{name}' は {opposite} の付いた型の別名なので、'{modifier.Text}' は使用できません。");
            }
            else if (modifier.Text is "snorm" or "unorm" && compilers.HasFlag(HlslCompilerSet.Fxc))
            {
                yield return (modifier, $"'{modifier.Text}' は、typedef の別名 '{name}' には使用できません。{HlslCompilerSet.Fxc.Suffix(compilers)}");
            }
        }
    }

    private static string? Opposite(string modifier) => modifier switch
    {
        "row_major" => "column_major",
        "column_major" => "row_major",
        "snorm" => "unorm",
        "unorm" => "snorm",
        _ => null,
    };

    /// <summary>typedef の宣言に書いた修飾子。別名の別名もたどる。</summary>
    private static IEnumerable<string> ModifiersOf(AnalyzedProgram program, string alias, int depth)
    {
        foreach (TypedefDeclarationSyntax typedef in program.Tree.Root.DescendantNodesAndSelf().OfType<TypedefDeclarationSyntax>())
        {
            ShaderSyntaxToken[] tokens = [.. typedef.Tokens.TakeWhile(t => t.Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBracketToken))];

            if (tokens.Length < 2 || tokens[^1].Text != alias)
            {
                continue;
            }

            foreach (ShaderSyntaxToken token in tokens[..^1])
            {
                yield return token.Text;
            }

            if (depth < 8 && program.Tree.Root.TypeAliases.ContainsKey(tokens[^2].Text))
            {
                foreach (string inherited in ModifiersOf(program, tokens[^2].Text, depth + 1))
                {
                    yield return inherited;
                }
            }
        }
    }

    /// <summary>型名の後ろに書いた修飾子を返す。FXC はすべて、DXC は <c>const</c>・<c>static</c> などのほかを誤りにする。</summary>
    private static IEnumerable<(ShaderSyntaxToken Token, string Message)> CheckTrailing(ShaderSyntaxNode node, HlslCompilerSet compilers)
    {
        IEnumerable<ShaderSyntaxToken> trailing = node switch
        {
            VariableDeclarationSyntax variable => Trailing(variable.Type),
            ParameterSyntax parameter => Trailing(parameter.Type),
            FunctionDeclarationSyntax function => Trailing(function.ReturnType),
            CastExpressionSyntax cast => Trailing(cast.Type),
            TypedefDeclarationSyntax typedef => TrailingOf(typedef),
            _ => [],
        };

        foreach (ShaderSyntaxToken modifier in trailing)
        {
            HlslCompilerSet rejecting = modifier.Text is "const" or "static" or "extern" or "inline" or "unsigned" ? HlslCompilerSet.Fxc : HlslCompilerSet.Both;

            if ((rejecting & compilers) != 0)
            {
                yield return (modifier, $"'{modifier.Text}' は型の前に書く必要があります。{rejecting.Suffix(compilers)}");
            }
        }

        static IEnumerable<ShaderSyntaxToken> Trailing(TypeSyntax type) => type.ModifierTokens.Skip(type.ModifierTokens.Length - type.TrailingModifierCount);

        static IEnumerable<ShaderSyntaxToken> TrailingOf(TypedefDeclarationSyntax typedef)
            => typedef.Tokens.Any(t => t.Kind is ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.LessThanToken)
                ? []
                : typedef.Tokens.SkipWhile(t => HlslKeywords.DeclarationModifiers.Contains(t.Text)).Skip(1).TakeWhile(t => t.Text is "const" or "row_major" or "column_major" or "snorm" or "unorm");
    }

    /// <summary><c>unsigned uint</c> のように、符号なしの型に付けた <c>unsigned</c> を返す。FXC だけが誤りにする。</summary>
    private static IEnumerable<(ShaderSyntaxToken Token, string Message)> CheckUnsigned(ShaderSyntaxNode node, ImmutableArray<ShaderSyntaxToken> modifiers, HlslCompilerSet compilers)
    {
        TypeSyntax? type = node switch
        {
            VariableDeclarationSyntax variable => variable.Type,
            ParameterSyntax parameter => parameter.Type,
            FunctionDeclarationSyntax function => function.ReturnType,
            _ => null,
        };

        if (compilers.HasFlag(HlslCompilerSet.Fxc)
            && modifiers.FirstOrDefault(m => m.Text == "unsigned") is { } modifier
            && type?.NameToken.Text is { } written
            && (written.StartsWith("uint", StringComparison.Ordinal) || written.StartsWith("dword", StringComparison.Ordinal)))
        {
            yield return (modifier, $"'unsigned' は符号なしの型 {written} には使用できません。{HlslCompilerSet.Fxc.Suffix(compilers)}");
        }
    }

    private static string NameOf(Place place) => place switch
    {
        Place.Global => "グローバル変数",
        Place.ConstantBuffer => "cbuffer の変数",
        Place.Typedef => "typedef",
        Place.Function => "関数",
        Place.Method => "メソッド",
        Place.Parameter => "仮引数",
        Place.Field => "構造体のフィールド",
        Place.Cast => "型変換",
        _ => "局所変数",
    };

    /// <summary>場所ごとの表を作る。</summary>
    private static FrozenDictionary<(Place, string), HlslCompilerSet> BuildPlacement()
    {
        Dictionary<(Place, string), HlslCompilerSet> table = [];

        void Add(HlslCompilerSet compilers, string words, params Place[] places)
        {
            foreach (Place place in places)
            {
                foreach (string word in words.Split(' '))
                {
                    table[(place, word)] = compilers;
                }
            }
        }

        // 仮引数の外の in / out / inout とジオメトリの種類は、どちらのコンパイラも誤りにする (FXC は構文の誤り)。
        Add(HlslCompilerSet.Both, $"{Usage} {Geometry}", Place.Global, Place.ConstantBuffer, Place.Typedef, Place.Function, Place.Method, Place.Field, Place.Local);

        Add(HlslCompilerSet.Both, "volatile export inline", Place.Global, Place.ConstantBuffer);
        Add(HlslCompilerSet.Dxc, Interpolation, Place.Global, Place.ConstantBuffer);

        Add(HlslCompilerSet.Both, "static extern uniform groupshared shared nointerpolation linear centroid noperspective export inline", Place.Typedef);
        Add(HlslCompilerSet.Dxc, "volatile sample center", Place.Typedef);

        // HLSL 202x の mutable は、構造体のメンバーにだけ付けられる。HLSL 2021 以前と FXC では、HL0003 が報告する。
        Add(HlslCompilerSet.Dxc, "mutable", Place.Global, Place.ConstantBuffer, Place.Typedef, Place.Function, Place.Method, Place.Parameter, Place.Local);

        Add(HlslCompilerSet.Both, "extern uniform", Place.Function, Place.Method);
        Add(HlslCompilerSet.Dxc, "volatile groupshared", Place.Function);
        Add(HlslCompilerSet.Dxc, $"volatile groupshared shared export {Interpolation}", Place.Method);

        Add(HlslCompilerSet.Both, "static extern shared export inline", Place.Parameter);
        Add(HlslCompilerSet.Dxc, "volatile", Place.Parameter);
        Add(HlslCompilerSet.Fxc, "groupshared", Place.Parameter);

        Add(HlslCompilerSet.Both, "extern uniform volatile const groupshared shared export inline", Place.Field);

        Add(HlslCompilerSet.Both, "extern uniform groupshared shared export inline", Place.Local);
        Add(HlslCompilerSet.Dxc, $"volatile {Interpolation}", Place.Local);

        return table.ToFrozenDictionary();
    }

    /// <summary>一緒に使用できない修飾子の組を作る。</summary>
    private static ImmutableArray<(string, string, Place[], HlslCompilerSet)> BuildConflicts()
    {
        Place[] interpolated = [Place.Field, Place.Parameter, Place.Function];
        ImmutableArray<(string, string, Place[], HlslCompilerSet)>.Builder conflicts = ImmutableArray.CreateBuilder<(string, string, Place[], HlslCompilerSet)>();

        conflicts.Add(("static", "extern", [Place.Global, Place.ConstantBuffer], HlslCompilerSet.Both));
        conflicts.Add(("snorm", "unorm", [Place.Global, Place.ConstantBuffer, Place.Typedef, Place.Function, Place.Method, Place.Parameter, Place.Field, Place.Local, Place.Cast], HlslCompilerSet.Both));
        conflicts.Add(("row_major", "column_major", [Place.Global, Place.ConstantBuffer, Place.Typedef, Place.Function, Place.Method, Place.Parameter, Place.Field, Place.Local, Place.Cast], HlslCompilerSet.Both));
        conflicts.Add(("static", "export", [Place.Function], HlslCompilerSet.Dxc));
        conflicts.Add(("static", "mutable", [Place.Field], HlslCompilerSet.Dxc));
        conflicts.Add(("precise", "const", [Place.Function, Place.Method], HlslCompilerSet.Fxc));
        conflicts.Add(("groupshared", "uniform", [Place.Global, Place.ConstantBuffer], HlslCompilerSet.Fxc));
        conflicts.Add(("static", "uniform", [Place.Global, Place.ConstantBuffer], HlslCompilerSet.Both));
        conflicts.Add(("extern", "groupshared", [Place.Global, Place.ConstantBuffer], HlslCompilerSet.Both));
        conflicts.Add(("static", "shared", [Place.Global, Place.ConstantBuffer], HlslCompilerSet.Dxc));

        foreach (string other in new[] { "linear", "noperspective", "centroid" })
        {
            conflicts.Add(("nointerpolation", other, interpolated, HlslCompilerSet.Both));
            conflicts.Add(("nointerpolation", other, [Place.Global, Place.ConstantBuffer, Place.Method, Place.Local], HlslCompilerSet.Fxc));
        }

        conflicts.Add(("nointerpolation", "center", interpolated, HlslCompilerSet.Dxc));

        conflicts.Add(("nointerpolation", "sample", interpolated, HlslCompilerSet.Dxc));

        foreach ((string first, string second) in new[] { ("point", "line"), ("point", "triangle"), ("line", "triangle") })
        {
            conflicts.Add((first, second, [Place.Parameter], HlslCompilerSet.Both));
        }

        foreach (string geometry in new[] { "point", "line", "triangle" })
        {
            foreach (string interpolation in new[] { "nointerpolation", "linear", "centroid", "noperspective", "sample" })
            {
                conflicts.Add((interpolation, geometry, [Place.Parameter], HlslCompilerSet.Dxc));
            }

            conflicts.Add(("uniform", geometry, [Place.Parameter], HlslCompilerSet.Dxc));
        }

        conflicts.Add(("uniform", "out", [Place.Parameter], HlslCompilerSet.Both));
        conflicts.Add(("uniform", "inout", [Place.Parameter], HlslCompilerSet.Both));

        foreach (string interpolation in new[] { "nointerpolation", "linear", "centroid", "noperspective", "sample" })
        {
            conflicts.Add(("uniform", interpolation, [Place.Parameter], HlslCompilerSet.Dxc));
        }

        conflicts.Add(("in", "inout", [Place.Parameter], HlslCompilerSet.Both));
        conflicts.Add(("out", "inout", [Place.Parameter], HlslCompilerSet.Both));

        foreach (string usage in new[] { "in", "out", "inout" })
        {
            conflicts.Add(("groupshared", usage, [Place.Parameter], HlslCompilerSet.Dxc));
        }

        return conflicts.ToImmutable();
    }
}
