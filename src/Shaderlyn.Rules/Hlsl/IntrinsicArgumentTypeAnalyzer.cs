using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>組み込み関数に、変換を許さない仮引数が受け付けない型の値を渡している呼び出しを報告する (HL0502)。</summary>
/// <remarks>
/// DXC の組み込み関数の表 (<see cref="HlslIntrinsicSignatures"/>) のうち、成分の型の分類が <c>_only</c> の仮引数 (DXC の NOCAST) と、
/// スカラーだけを受け付ける <c>ref</c> の仮引数の型を検査する。ほかの仮引数は、文字列と、受け付けない形 (<see cref="HlslIntrinsicShapes"/>) を検査する。
/// 引数の数が同じすべての多重定義が、同じ引数で受け付けない場合に報告する。
/// FXC の規則は実測に基づく。FXC は Interlocked の対象の型の誤り (X3681) を、エントリポイントから到達する関数の中でだけ報告する。
/// </remarks>
internal sealed class IntrinsicArgumentTypeAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>変換を許さない分類と、その分類が受け付ける成分の型。リテラルはどの分類も受け付ける。</summary>
    /// <remarks><c>half</c> は 16 ビットの型を使用しない場合の half (DXC の部分精度の float) を表す。</remarks>
    private static readonly FrozenDictionary<string, FrozenSet<string>> StrictClasses = new Dictionary<string, FrozenSet<string>>(StringComparer.Ordinal)
    {
        ["uint_only"] = Set("uint", "uint64_t"),
        ["double_only"] = Set("double"),
        ["numeric32_only"] = Set("float", "half", "int", "uint"),
        ["numeric16_only"] = Set("float16_t", "int16_t", "uint16_t"),
        ["int32_only"] = Set("int", "uint"),
        ["float32_only"] = Set("float"),
        ["int64_only"] = Set("int64_t", "uint64_t"),
        ["sint16or32_only"] = Set("int", "int16_t"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>メッセージで受け付ける型を並べる順。</summary>
    private static readonly ImmutableArray<string> DisplayOrder =
        ["int", "uint", "int64_t", "uint64_t", "int16_t", "uint16_t", "float16_t", "float", "double"];

    /// <summary>FXC にも存在し、FXC が対象の型を誤りにする Interlocked の関数。</summary>
    private static readonly FrozenSet<string> FxcInterlocked = Set(
        "InterlockedAdd", "InterlockedMin", "InterlockedMax", "InterlockedAnd", "InterlockedOr", "InterlockedXor",
        "InterlockedCompareStore", "InterlockedCompareExchange", "InterlockedExchange");

    /// <summary>FXC が、受け付けない型の引数を呼び出しの解決の段階で誤りにする関数。</summary>
    private static readonly FrozenSet<string> FxcResolved = Set("asuint", "asint", "asfloat", "CheckAccessFullyMapped");

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.IntrinsicArgumentTypeMismatch];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();
        FxcReachability fxc = new(compilation);
        Dictionary<AnalyzedProgram, HlslAggregateTypes> types = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: { } name } } invocation
                || program.Tree.Language is not HlslLanguageOptions language
                || !HlslIntrinsicSignatures.Functions.TryGetValue(name, out IntrinsicOverload[]? overloads)
                || !compilation.IsReportable(invocation))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            if (compilation.MayLackOverloadsOf(name, invocation)
                || !compilation.GetFunctionDeclarations(name).IsEmpty
                || compilation.IsFunctionLikeMacro(name)
                || binder.CallsNonGlobalFunction(invocation, name))
            {
                continue;
            }

            ImmutableArray<ExpressionSyntax> arguments = invocation.ArgumentArray;
            IntrinsicOverload[] candidates = [.. overloads.Where(o => o.Parameters.Length == arguments.Length)];

            if (candidates.Length == 0)
            {
                continue;
            }

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);
            ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(invocation);

            if (!types.TryGetValue(program, out HlslAggregateTypes? aggregates))
            {
                types.Add(program, aggregates = new HlslAggregateTypes(compilation, program));
            }

            if ((Find(compilation, program, evaluator, language, name, candidates, arguments) ?? FindShape()) is not { } found
                || arguments[found.Index].GetLocation() is not { } location
                || reported.Contains(location))
            {
                continue;
            }

            HlslCompilerSet rejecting = HlslCompilerSet.Dxc;

            if (compilers.HasFlag(HlslCompilerSet.Fxc) && RejectedByFxc(name, found) is { } compiledOnly
                && (!compiledOnly || fxc.IsCompiled(program, invocation)))
            {
                rejecting |= HlslCompilerSet.Fxc;
            }

            if ((rejecting & compilers) == HlslCompilerSet.None)
            {
                continue;
            }

            string message = found.Advice is { } advice
                ? $"組み込み関数 '{name}' の第 {found.Index + 1} 引数に {found.Type} を渡すことはできません。{advice}"
                : found is { Shape: false, Allowed.IsEmpty: true }
                ? $"組み込み関数 '{name}' の第 {found.Index + 1} 引数に{found.Type}を渡すことはできません。"
                : found.Shape && name == "AddUint64"
                ? $"組み込み関数 'AddUint64' の第 {found.Index + 1} 引数に {found.Type} を渡すことはできません。uint2 か uint4 の値を渡してください。"
                : found.Shape
                ? $"組み込み関数 '{name}' の第 {found.Index + 1} 引数に {found.Type} を渡すことはできません。スカラーの変数を渡してください。"
                : $"組み込み関数 '{name}' の第 {found.Index + 1} 引数に {found.Type} の値を渡すことはできません。この引数に渡せる型は {Describe(found.Allowed, compilers)} です。";
            message += rejecting.Suffix(compilers);

            // 定義ごとに複製した文・関数の中なら、その複製の構成のときの誤りである。構成を添えて、複製をまたいで条件の和をとる。
            if (conditions.GetCopyCondition(invocation) is not null)
            {
                reported.AddConditional(
                    program,
                    invocation,
                    SymbolCondition.Always,
                    HlslRuleDescriptors.IntrinsicArgumentTypeMismatch,
                    location,
                    message,
                    when => [ConditionalReports.Describe(when) + message]);
                continue;
            }

            reported.Add(location);
            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.IntrinsicArgumentTypeMismatch, location, message));

            Mismatch? FindShape() => HlslIntrinsicShapes.Find(name, arguments, aggregates, compilation, program) is { } shape
                ? new Mismatch(shape.Index, shape.Type, Shape: true, ComponentKind: null, Allowed: [], shape.Advice, shape.Rejecting)
                : null;
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>すべての候補が受け付けない引数を、先頭から探す。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">呼び出しが属する木。</param>
    /// <param name="evaluator">式の型の評価器。</param>
    /// <param name="language">木の言語の設定。</param>
    /// <param name="name">関数の名前。</param>
    /// <param name="candidates">引数の数が同じ多重定義。</param>
    /// <param name="arguments">実引数。</param>
    /// <returns>見つかった引数。存在しない場合は <see langword="null"/>。</returns>
    private static Mismatch? Find(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        ExpressionTypeEvaluator evaluator,
        HlslLanguageOptions language,
        string name,
        IntrinsicOverload[] candidates,
        ImmutableArray<ExpressionSyntax> arguments)
    {
        for (int i = 0; i < arguments.Length; i++)
        {
            if (arguments[i] is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken })
            {
                return new Mismatch(i, "文字列", Shape: false, ComponentKind: null, Allowed: []);
            }

            if (IsBitfield(arguments[i]) && candidates.All(c => c.Parameters[i].Usage == IntrinsicParameterUsage.Ref))
            {
                return new Mismatch(i, "ビットフィールド", Shape: false, ComponentKind: null, Allowed: []);
            }

            // HLSL 202x のリテラルの型は、渡す先によらず int か float である。
            if (language.Dialects.All(d => d is { Compiler: HlslCompiler.Dxc, LanguageVersion: >= HlslLanguageVersion.Hlsl202x })
                && IsLiteralOnly(arguments[i])
                && candidates.All(c => c.Parameters[i].ComponentClass == "numeric16_only"))
            {
                bool isFloat = arguments[i].DescendantTokens().Any(t => t.Kind == ShaderSyntaxKind.NumericLiteralToken && !t.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && t.Text.AsSpan().ContainsAny('.', 'e', 'E'));
                return new Mismatch(i, isFloat ? "float" : "int", Shape: false, isFloat ? "float" : "int", [.. DisplayOrder.Where(StrictClasses["numeric16_only"].Contains)]);
            }

            if (IsLiteralOnly(arguments[i])
                || evaluator.Evaluate(arguments[i]) is not { } type
                || !compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
            {
                continue;
            }

            // 64 ビットの整数を、下位と上位の 2 つの成分の組で受け取る。
            if (name == "AddUint64" && shape is { Kind: not ShaderNumericKind.Matrix, Columns: 1 or 3 })
            {
                return new Mismatch(i, type, Shape: true, ComponentKind: null, Allowed: []);
            }

            IntrinsicParameter[] parameters = [.. candidates.Select(c => c.Parameters[i])];

            if (shape.Kind != ShaderNumericKind.Scalar && parameters.All(p => p.Usage == IntrinsicParameterUsage.Ref && p.Scalar))
            {
                return new Mismatch(i, type, Shape: true, ComponentKind: null, Allowed: []);
            }

            if (ComponentKindOf(shape.BaseName, language) is not { } kind)
            {
                continue;
            }

            List<FrozenSet<string>> accepted = [];

            foreach (IntrinsicParameter parameter in parameters)
            {
                if (!StrictClasses.TryGetValue(parameter.ComponentClass, out FrozenSet<string>? kinds) || kinds.Contains(kind))
                {
                    accepted.Clear();
                    break;
                }

                accepted.Add(kinds);
            }

            if (accepted.Count == 0)
            {
                continue;
            }

            return new Mismatch(i, type, Shape: false, kind, [.. DisplayOrder.Where(k => accepted.Any(set => set.Contains(k)))]);
        }

        return null;

        bool IsBitfield(ExpressionSyntax argument)
            => argument is MemberAccessExpressionSyntax member
               && evaluator.Evaluate(member.Target) is { } owner
               && program.Structs.Where(s => s.Name == owner).ToArray() is [{ } structure]
               && structure.Fields.SelectMany(f => f.Variables).Any(v => v.Name == member.Name && v.IsBitfield);
    }

    /// <summary>受け付ける型を並べた文を作る。</summary>
    /// <param name="allowed">受け付ける型。</param>
    /// <param name="compilers">木をコンパイルするコンパイラ。</param>
    /// <returns>型を「・」で区切った文。FXC だけでコンパイルする場合は、FXC に存在しない 64 ビットと 16 ビットの型を除く。</returns>
    private static string Describe(ImmutableArray<string> allowed, HlslCompilerSet compilers)
        => string.Join("・", compilers.HasFlag(HlslCompilerSet.Dxc) ? allowed : allowed.Where(k => k is not ("int64_t" or "uint64_t" or "int16_t" or "uint16_t" or "float16_t")));

    /// <summary>FXC も誤りにするかを返す。</summary>
    /// <param name="name">関数の名前。</param>
    /// <param name="found">受け付けない引数。</param>
    /// <returns>
    /// FXC が誤りにしない、または FXC での結果を確認していない場合は <see langword="null"/>。
    /// 誤りにする場合は、エントリポイントから到達する関数の中でだけ誤りにするか。
    /// </returns>
    private static bool? RejectedByFxc(string name, Mismatch found)
    {
        if (found.Type == "文字列" || (found.Advice is not null && found.Rejecting.HasFlag(HlslCompilerSet.Fxc)))
        {
            return false;
        }

        // FXC の half は float と同じに扱われるため、DXC と結果が異なりうる。
        if (found.ComponentKind == "half")
        {
            return null;
        }

        if (FxcResolved.Contains(name))
        {
            return false;
        }

        if (FxcInterlocked.Contains(name) && found.Index == 0)
        {
            return !found.Shape;
        }

        return null;
    }

    /// <summary>型の基底名を、DXC が組み込み関数の照合に使用する成分の型の名前にする。</summary>
    /// <param name="baseName">型の基底名。</param>
    /// <param name="language">木の言語の設定。</param>
    /// <returns>成分の型の名前。不明な場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// half は、16 ビットの型を使用する場合は float16_t、使用しない場合は部分精度の float (<c>half</c>) である。
    /// DXC の方言によって 16 ビットの型の指定が異なる場合は不明とする。最小精度の型は 16 ビットの型を使用する場合も最小精度の型のままである。
    /// </remarks>
    private static string? ComponentKindOf(string baseName, HlslLanguageOptions language) => baseName switch
    {
        "bool" => "bool",
        "int" or "int32_t" => "int",
        "uint" or "uint32_t" or "dword" => "uint",
        "int64_t" or "uint64_t" or "int16_t" or "uint16_t" or "float16_t" => baseName,
        "float" or "float32_t" => "float",
        "double" or "float64_t" => "double",
        "min16float" or "min10float" or "min16int" or "min12int" or "min16uint" => baseName,
        "half" => SixteenBitTypes(language) switch
        {
            true => "float16_t",
            false => "half",
            null => null,
        },
        _ => null,
    };

    /// <summary>DXC で 16 ビットの型を使用するか。</summary>
    /// <param name="language">木の言語の設定。</param>
    /// <returns>DXC の方言のすべてで同じならその値。DXC の方言が存在しないか、方言によって異なる場合は <see langword="null"/>。</returns>
    internal static bool? SixteenBitTypes(HlslLanguageOptions language)
    {
        if (language.Dialects.IsDefaultOrEmpty)
        {
            return false;
        }

        bool[] values = [.. language.Dialects.Where(d => d.Compiler == HlslCompiler.Dxc).Select(d => d.Enable16BitTypes).Distinct()];
        return values.Length == 1 ? values[0] : null;
    }

    /// <summary>式が、接尾辞のない数値のリテラルと演算子だけでできているか。</summary>
    /// <param name="expression">式。</param>
    /// <returns>リテラルだけなら <see langword="true"/>。DXC はリテラルの型を、渡す先の仮引数に合わせる。</returns>
    private static bool IsLiteralOnly(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.NumericLiteralToken } literal => ShaderLiteral.GetSuffix(literal.Token) == string.Empty,
        ParenthesizedExpressionSyntax { Expression: { } inner } => IsLiteralOnly(inner),
        PrefixUnaryExpressionSyntax unary => IsLiteralOnly(unary.Operand),
        BinaryExpressionSyntax binary => IsLiteralOnly(binary.Left) && IsLiteralOnly(binary.Right),
        ConditionalExpressionSyntax conditional => IsLiteralOnly(conditional.WhenTrue) && IsLiteralOnly(conditional.WhenFalse),
        _ => false,
    };

    private static FrozenSet<string> Set(params string[] items) => items.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>すべての候補が受け付けない引数。</summary>
    /// <param name="Index">引数の位置 (0 から数える)。</param>
    /// <param name="Type">引数の型。</param>
    /// <param name="Shape">スカラーでないことが原因か。</param>
    /// <param name="ComponentKind">成分の型の名前。形が原因の場合は <see langword="null"/>。</param>
    /// <param name="Allowed">受け付ける型。形が原因の場合は空。</param>
    /// <param name="Advice">受け付ける形の説明。<see cref="HlslIntrinsicShapes"/> で見つけた場合だけ存在する。</param>
    /// <param name="Rejecting"><paramref name="Advice"/> が存在する場合に、誤りにするコンパイラ。</param>
    private sealed record Mismatch(
        int Index, string Type, bool Shape, string? ComponentKind, ImmutableArray<string> Allowed, string? Advice = null, HlslCompilerSet Rejecting = HlslCompilerSet.None);
}
