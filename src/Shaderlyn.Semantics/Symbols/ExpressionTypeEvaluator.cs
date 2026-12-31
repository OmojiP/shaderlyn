using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Semantics.Symbols;

/// <summary>宣言から分かった名前の型。</summary>
/// <param name="TypeName">宣言に書かれた型名。</param>
/// <param name="IsArray">配列として宣言されているかどうか。</param>
/// <param name="TemplateArgument">
/// <c>StructuredBuffer&lt;float4&gt;</c> のようなテンプレート引数。無い場合は <see langword="null"/>。
/// </param>
/// <param name="ArrayDimensions">配列の次元の数。<c>float3 a[4][8]</c> なら 2。配列でないか、数えていなければ 0 (配列なら 1 とみなす)。</param>
/// <remarks>
/// 「それ自体の型」と「添字で取り出したものの型」を分けて持つ必要がある。
/// <c>float4 values[8];</c> の <c>values</c> 自体は配列であって <c>float4</c> ではない。
/// 一方 <c>values[i]</c> は <c>float4</c> である。
/// <c>StructuredBuffer&lt;float4&gt;</c> も同じで、添字で取り出して初めて <c>float4</c> になる。型名だけを持つと、この 2 つを取り違える。
/// </remarks>
public readonly record struct ResolvedTypeName(string TypeName, bool IsArray, string? TemplateArgument = null, int ArrayDimensions = 0);

/// <summary>式の型を、利用可能な宣言と変換規則から確定できる場合に返す。</summary>
/// <remarks>
/// 多重定義では完全一致を優先し、成分を切り捨てる候補より全引数で劣らない候補を採る。
/// 候補を一つに絞れなくても戻り値の型がすべて一致すれば、その型を返す。型が不明なら <see langword="null"/>。
/// </remarks>
public sealed class ExpressionTypeEvaluator
{
    /// <summary>型の名前・変換・組み込み関数を尋ねる先。既定は HLSL。</summary>
    /// <remarks>
    /// 束縛 (<see cref="Programs.ExpressionTypeBinder"/>) が、解析した言語の型システム (<c>compilation.TypeSystem</c>) を渡す。
    /// スウィズルの成分名 (位置 xyzw と色 rgba など) もここから読む。組を混ぜられないが、混ざっていても型は変わらない。
    /// </remarks>
    public ShaderTypeSystem TypeSystem { get; init; } = HlslTypeSystem.Instance;

    private readonly Func<IdentifierExpressionSyntax, ResolvedTypeName?> _resolve;
    private readonly FrozenDictionary<string, ImmutableArray<FunctionSignature>> _functionSignatures;
    private readonly FrozenDictionary<string, FrozenDictionary<string, ResolvedTypeName>> _structFields;
    private readonly FrozenDictionary<string, ImmutableArray<FunctionSignature>>? _functionOverrides;

    /// <summary>評価器を生成する。</summary>
    /// <param name="resolve">識別子が指す宣言の型を引く関数。見つからない、または型が定まらない場合は <see langword="null"/> を返す。</param>
    /// <param name="functionSignatures">利用者が宣言した関数の、宣言されている形。</param>
    /// <param name="structFields">構造体の名前から、フィールド名と型への対応。</param>
    /// <param name="functionOverrides">
    /// その構成で見える宣言だけに絞った形。<see cref="FunctionSignature"/> より先に引く。絞らない場合は <see langword="null"/>。
    /// </param>
    /// <remarks>
    /// <para>
    /// 名前ではなく識別子のノードで引く。
    /// 同じ名前でも、使っている位置によって指す宣言が違う。
    /// 内側の波括弧で宣言し直した名前は、その波括弧の中と外で別の変数である
    /// (<c>LocalScopes</c>)。
    /// </para>
    /// <para>
    /// <paramref name="functionOverrides"/> は、条件ごとに違う型を返す関数のためにある。
    /// 全体を作り直すと関数の数だけ費用がかかるので、変わる名前だけを上から重ねる。
    /// </para>
    /// </remarks>
    public ExpressionTypeEvaluator(
        Func<IdentifierExpressionSyntax, ResolvedTypeName?> resolve,
        FrozenDictionary<string, ImmutableArray<FunctionSignature>> functionSignatures,
        FrozenDictionary<string, FrozenDictionary<string, ResolvedTypeName>> structFields,
        FrozenDictionary<string, ImmutableArray<FunctionSignature>>? functionOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(resolve);

        _resolve = resolve;
        _functionSignatures = functionSignatures;
        _structFields = structFields;
        _functionOverrides = functionOverrides;
    }

    /// <summary>typedef の別名から、元の型の名前への対応。</summary>
    public FrozenDictionary<string, string> TypeAliases { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>HLSL の多重定義を選ぶコンパイラ。どれでも戻り値の型が同じ場合だけ、呼び出しの型を決める。</summary>
    internal ImmutableArray<HlslDialect> Dialects { get; init; } = [HlslDialect.Fxc];

    /// <summary>構造体の名前から、そのメソッドと多重定義した演算子 (<c>Get</c> / <c>operator+</c>) の宣言への対応 (HLSL 2021)。継承した基底のものを含む。</summary>
    internal FrozenDictionary<string, FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>> StructFunctions { get; init; }
        = FrozenDictionary<string, FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>>.Empty;

    /// <summary>template の構造体の名前から、型引数の名前への対応 (HLSL 2021)。</summary>
    /// <remarks>
    /// フィールドやメソッドの型が型引数そのもの (<c>T v;</c>) なら、受け手の型引数 (<c>Box&lt;float4&gt; b</c> の <c>float4</c>) で置き換える。
    /// 置き換えられなければ分からない型にする。
    /// </remarks>
    internal FrozenDictionary<string, ImmutableArray<string>> TemplateStructs { get; init; }
        = FrozenDictionary<string, ImmutableArray<string>>.Empty;

    /// <summary>enum の名前から、その型への対応 (HLSL 2021)。</summary>
    /// <remarks> <c>Mode::A</c> は <c>Mode</c>、スコープの無い enum の列挙子 (<c>P0</c>) はその enum の型になる。</remarks>
    internal FrozenDictionary<string, EnumInfo> Enums { get; init; } = FrozenDictionary<string, EnumInfo>.Empty;

    /// <summary>スコープの無い enum の列挙子の名前から、enum の名前への対応。2 つの enum にある名前は載せない。</summary>
    private FrozenDictionary<string, string> UnscopedEnumerators
        => _unscopedEnumerators ??= Enums.Values
            .Where(e => !e.MembersNeedQualification)
            .SelectMany(e => e.Members.Select(m => (Member: m, Enum: e.Name)))
            .GroupBy(p => p.Member, StringComparer.Ordinal)
            .Where(g => g.Count() == 1)
            .ToFrozenDictionary(g => g.Key, g => g.First().Enum, StringComparer.Ordinal);

    private FrozenDictionary<string, string>? _unscopedEnumerators;

    /// <summary>式を囲むメソッドを持つ構造体の名前 (<c>this</c> の型)。メソッドの中でなければ <see langword="null"/>。</summary>
    internal string? ThisType { get; init; }

    /// <summary>分からない型として扱う型名。式を囲む <c>template</c> の型引数 (<c>T</c>) である (HLSL 2021)。</summary>
    /// <remarks>型引数が何に置き換わるかは使う側で決まるので、その型だと答えると別の型の値について判断することになる。</remarks>
    internal FrozenSet<string> UnknownTypeNames { get; init; } = FrozenSet<string>.Empty;

    /// <summary>template の関数の名前から、その名前を持つ関数 (template でないものを含む) の戻り値の決まり方への対応 (HLSL 2021)。</summary>
    internal FrozenDictionary<string, ImmutableArray<TemplateFunctionCandidate>> TemplateFunctions { get; init; }
        = FrozenDictionary<string, ImmutableArray<TemplateFunctionCandidate>>.Empty;

    /// <summary>式が配列の変数か、配列のフィールドであるか。</summary>
    internal bool IsArray(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsArray(parenthesized.Expression),
        _ => ResolveArray(expression) is not null,
    };

    /// <summary>式の型名を求める。</summary>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    public string? Evaluate(ExpressionSyntax? expression)
    {
        if (expression is null)
        {
            return null;
        }

        if (!_evaluated.TryGetValue(expression, out string? type))
        {
            type = EvaluateCore(expression);
            type = type is not null && UnknownTypeNames.Contains(type) ? null : type;
            _evaluated[expression] = type;
        }

        return type;
    }

    /// <summary><see cref="Evaluate"/> の結果。多くのルールが同じ式の型を求め、大きな式は部分式ごとにも求める。</summary>
    private readonly Dictionary<ExpressionSyntax, string?> _evaluated = new(ReferenceEqualityComparer.Instance);

    /// <summary>式の型名を求める。型引数による絞り込みの前の値。</summary>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    private string? EvaluateCore(ExpressionSyntax? expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => Evaluate(parenthesized.Expression),

        // 変換先が書かれている。パーサーが優先順位を解決済みなので、
        // (half)x * y の型を half と誤って主張することはない。
        CastExpressionSyntax cast => cast.Type.ArrayRanks.IsEmpty ? cast.Type.Name : null,

        LiteralExpressionSyntax literal => TypeSystem.GetLiteralTypeName(literal.Token),
        InvocationExpressionSyntax invocation => EvaluateInvocation(invocation),
        IdentifierExpressionSyntax identifier => EvaluateIdentifier(identifier),
        MemberAccessExpressionSyntax member => EvaluateSwizzle(member),
        ElementAccessExpressionSyntax element => EvaluateElementAccess(element),
        BinaryExpressionSyntax binary => EvaluateBinary(binary),
        ConditionalExpressionSyntax conditional => EvaluateSelection(conditional),

        // 代入の値は、代入した後の代入先である。a = b = 0 の b = 0 は b の型になる。
        AssignmentExpressionSyntax assignment => Evaluate(assignment.Left),

        // 符号の反転は、数値の型を変えない。構造体では、多重定義した演算子が別の型を返す場合がある。
        PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken } unary
            => EvaluateStep(unary.Operand),

        // 論理否定は成分ごとに bool を返す。
        PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.ExclamationToken }
            negation => ToBool(Evaluate(negation.Operand)),

        // ビットの反転は、整数の型を変えない。
        PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.TildeToken } complement
            => Evaluate(complement.Operand) is { } type && IsInteger(type) ? type : null,

        PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken } step
            => EvaluateStep(step.Operand),
        PostfixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusPlusToken or ShaderSyntaxKind.MinusMinusToken } step
            => EvaluateStep(step.Operand),

        _ => null,
    };

    /// <summary><c>++</c> と <c>--</c> の結果の型を求める。</summary>
    /// <returns>数値型なら被演算子の型。演算子を多重定義できる構造体などは <see langword="null"/>。</returns>
    private string? EvaluateStep(ExpressionSyntax operand)
        => Evaluate(operand) is { } type && TypeSystem.TryDescribeNumeric(type, out _) ? type : null;

    /// <summary>呼び出しの形をした式の型を求める。</summary>
    /// <param name="invocation">対象の呼び出し。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 見る順序は、コンストラクタ、利用者が宣言した関数、組み込み関数である。
    /// </para>
    /// <para>
    /// 宣言が組み込み関数より先でなければならない。
    /// 利用者が <c>saturate</c> のような名前で自分の関数を定義することはありえる。
    /// 表を先に見ると、書かれている宣言を無視して誤った型を主張することになる。
    /// </para>
    /// </remarks>
    private string? EvaluateInvocation(InvocationExpressionSyntax invocation)
    {
        if (invocation.TargetName is { } templateName
            && TemplateFunctions.TryGetValue(templateName, out ImmutableArray<TemplateFunctionCandidate> candidates))
        {
            return EvaluateTemplateCall(candidates, invocation);
        }

        // ほかの型引数を書いた呼び出しの型は、ByteAddressBuffer の Load<float4>(i) と Load<S>(i) だけを主張する。
        if (invocation.HasTypeArguments)
        {
            return TypeSystem is HlslTypeSystem
                && invocation is { Target: MemberAccessExpressionSyntax { Name: "Load", Target: IdentifierExpressionSyntax buffer }, TypeArgumentTokens: [{ Kind: ShaderSyntaxKind.IdentifierToken, Text: var loaded }] }
                && _resolve(buffer) is { IsArray: false, TypeName: "ByteAddressBuffer" or "RWByteAddressBuffer" }
                && (TypeSystem.TryDescribeNumeric(loaded, out _) || (_structFields.ContainsKey(loaded) && !TemplateStructs.ContainsKey(loaded) && !UnknownTypeNames.Contains(loaded)))
                    ? loaded
                    : null;
        }

        int count = invocation.ArgumentExpressions.Count();

        if (invocation.TargetName is not { } name)
        {
            if (invocation.Target is not MemberAccessExpressionSyntax access)
            {
                return null;
            }

            // 構造体のメソッド (s.Get()、HLSL 2021)。
            if (StructFunctions.Count > 0
                && access.DotToken.Kind == ShaderSyntaxKind.DotToken
                && AsStruct(EvaluateReceiver(access.Target)) is { } receiver)
            {
                return EvaluateStructCall(receiver, access.Name, count, access.Target);
            }

            // 配列とベクトルの長さ (a.length()、GLSL)。
            if (TypeSystem.HasLengthMethod && access.Name == "length" && count == 0)
            {
                return "int";
            }

            // ワークグラフのノードのレコード (input.Get())。
            if (TypeSystem is HlslTypeSystem && access is { Name: "Get" or "Count", Target: IdentifierExpressionSyntax receiverName }
                && _resolve(receiverName) is { IsArray: false } record
                && HlslNodeObjects.Find(record.TypeName) is { } node && node.Methods.ContainsKey(access.Name))
            {
                return access.Name == "Count" ? "uint" : record.TemplateArgument;
            }

            // レイトレーシングの型 (query.CommittedRayT()・hit.IsMiss()・dx::HitObject::MakeNop())。
            if (TypeSystem is HlslTypeSystem && EvaluateRayObjectMethod(access) is { } returned)
            {
                return returned == "void" ? null : returned;
            }

            // ByteAddressBuffer の Load・Load2・Load3・Load4。
            if (TypeSystem is HlslTypeSystem or SlangTypeSystem && access is { Name: "Load" or "Load2" or "Load3" or "Load4", Target: IdentifierExpressionSyntax bytes }
                && _resolve(bytes) is { IsArray: false, TypeName: "ByteAddressBuffer" or "RWByteAddressBuffer" })
            {
                return "uint" + access.Name["Load".Length..];
            }

            // tex.Sample(...) のように、呼び出しの対象がメンバーの場合。
            return EvaluateTextureMethod(access);
        }

        // WGSL の型を作る名前 (vec3(…)・mat2x2(…)) は、要素の型を引数から決める (組み込み関数の表で答える)。
        if (TypeSystem.IsBuiltInTypeName(name) && !(TypeSystem is WgslTypeSystem && WgslTypeSystem.IsTypeGenerator(name)))
        {
            return name;
        }

        // WGSL と Slang の構造体の値の作成 (S(1, 2)・S()) は、その構造体の値になる。Slang の型と関数は同じ名前を持てない。
        if (TypeSystem is WgslTypeSystem or SlangTypeSystem && _structFields.ContainsKey(name))
        {
            return name;
        }

        // typedef の別名で値を作る式 (V3(1, 2, 3)) は、元の型の値になる。
        if (TypeAliases.TryGetValue(name, out string? aliasOf))
        {
            return aliasOf;
        }

        // 構造体の変数を関数のように呼ぶ式 (s(0.5)) は、operator() の呼び出しである (HLSL 2021)。
        if (StructFunctions.Count > 0
            && invocation.Target is IdentifierExpressionSyntax callee
            && _resolve(callee) is { IsArray: false } variable
            && AsStruct(variable.TypeName) is { } callable)
        {
            return EvaluateStructCall(callable, "operator()", count, callee);
        }

        ImmutableArray<ExpressionSyntax> arguments = invocation.ArgumentArray;

        if (_functionOverrides?.TryGetValue(name, out ImmutableArray<FunctionSignature> visible) == true)
        {
            return ResolveReturnType(visible, arguments);
        }

        if (_functionSignatures.TryGetValue(name, out ImmutableArray<FunctionSignature> signatures))
        {
            return ResolveReturnType(signatures, arguments);
        }

        return EvaluateIntrinsic(name, arguments);
    }

    /// <summary>template の関数の呼び出しの型を求める。</summary>
    /// <param name="candidates">同じ名前の関数すべての、戻り値の決まり方。</param>
    /// <param name="invocation">呼び出し。</param>
    /// <returns>当てはまりうる候補のどれでも同じ型になるならその型。それ以外は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 戻り値が型引数そのもの (<c>T Twice(T x)</c>) なら、書いた型引数 (<c>Twice&lt;float4&gt;</c> の <c>float4</c>) か、
    /// 実引数から推論した型 (<c>Twice(p)</c> の <c>p</c> の型) に置き換える (<see cref="TemplateDeduction"/>)。
    /// </para>
    /// <para>
    /// 引数の個数が合わない候補と、推論で型が食い違う候補は外す。型引数を書いた呼び出しでは template でない関数も外す。
    /// 残りは実引数の型の変換で選ぶことになるので、残ったすべての候補が同じ型になるときだけ答える。
    /// </para>
    /// </remarks>
    private string? EvaluateTemplateCall(
        ImmutableArray<TemplateFunctionCandidate> candidates,
        InvocationExpressionSyntax invocation)
    {
        int count = invocation.ArgumentExpressions.Count();
        string? result = null;

        foreach (TemplateFunctionCandidate candidate in candidates)
        {
            if ((invocation.HasTypeArguments && !candidate.IsTemplate)
                || !CallCompatibility.AcceptsArgumentCount(candidate.Declaration.ParameterList, count))
            {
                continue;
            }

            string? type = candidate.ReturnType;

            if (candidate.IsTemplate)
            {
                TemplateDeductionResult deduced = TemplateDeduction.Deduce(
                    candidate, invocation, argument => TemplateDeduction.ArgumentType(this, argument));

                if (deduced.Fails)
                {
                    continue;
                }

                type = TemplateDeduction.ReturnTypeOf(candidate, deduced);
            }

            if (type is null || (result is not null && result != type))
            {
                return null;
            }

            result = type;
        }

        // 型引数に書いた typedef の別名 (Twice<V3>) は元の型にする。
        return result is null ? null : TypeAliases.GetValueOrDefault(result, result);
    }

    /// <summary>オーバーロードの中から戻り値の型を決める。</summary>
    /// <param name="signatures">同じ名前で宣言されている形。</param>
    /// <param name="arguments">実引数。</param>
    /// <returns>型名。決まらない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// まず個数で絞り、残った候補がすべて同じ型を返す場合に答える。
    /// どれが選ばれるかを決めなくても、戻り値の型は確定しているためである。
    /// </para>
    /// <para>
    /// 候補が割れていれば、実引数の型が仮引数の型とすべて一致する候補がちょうど 1 つのときに答える。
    /// 完全に一致する候補は、どんな暗黙の型変換の優先順位のもとでも選ばれる。
    /// Unity のヘッダは <c>Max3</c> や <c>LinearToSRGB</c> を型ごとに多重定義している。
    /// </para>
    /// <para>
    /// 完全に一致する候補が存在しない場合は、引数ごとの変換を比較して決める (<see cref="ResolveByConversions"/>)。
    /// </para>
    /// </remarks>
    private string? ResolveReturnType(ImmutableArray<FunctionSignature> signatures, ImmutableArray<ExpressionSyntax> arguments)
    {
        // HLSL の配列を返す関数 (float f()[2])。配列の型は表せない。
        if (TypeSystem is HlslTypeSystem && signatures.Any(s => s.Declaration is { ReturnType.ArrayRanks.IsEmpty: false }))
        {
            return null;
        }

        int argumentCount = arguments.Length;
        string? resolved = null;
        bool divided = false;

        foreach (FunctionSignature signature in signatures)
        {
            if (argumentCount < signature.MinimumArguments || argumentCount > signature.MaximumArguments)
            {
                continue;
            }

            if (resolved is null)
            {
                resolved = signature.ReturnType;
                continue;
            }

            if (!string.Equals(resolved, signature.ReturnType, StringComparison.Ordinal))
            {
                divided = true;
            }
        }

        return divided ? ResolveByExactArguments(signatures, arguments) : resolved;
    }

    /// <summary>実引数の型が仮引数の型とすべて一致する候補の戻り値の型を求める。</summary>
    /// <param name="signatures">同じ名前で宣言されている形。</param>
    /// <param name="arguments">実引数。</param>
    /// <returns>一致する候補がちょうど 1 つならその戻り値の型。それ以外は <see langword="null"/>。</returns>
    private string? ResolveByExactArguments(ImmutableArray<FunctionSignature> signatures, ImmutableArray<ExpressionSyntax> arguments)
    {
        string?[] argumentTypes = new string?[arguments.Length];

        for (int i = 0; i < arguments.Length; i++)
        {
            if ((argumentTypes[i] = Evaluate(arguments[i])) is null)
            {
                return null;
            }
        }

        string? match = null;
        HashSet<FunctionDeclarationSyntax> seen = [];
        List<(string ReturnType, ArgumentConversion[] Conversions)> viable = [];
        bool rankable = true;

        foreach (FunctionSignature signature in signatures)
        {
            if (signature.Declaration is not { } declaration)
            {
                // 形しか分からない候補があると、一致するかを確かめられない。
                return null;
            }

            if (!seen.Add(declaration)
                || arguments.Length < signature.MinimumArguments
                || arguments.Length > signature.MaximumArguments)
            {
                continue;
            }

            ImmutableArray<ParameterSyntax> parameters = declaration.ParameterArray;
            bool exact = true;

            for (int i = 0; i < arguments.Length && exact; i++)
            {
                exact = !parameters[i].IsArray
                        && string.Equals(parameters[i].Type.Name, argumentTypes[i], StringComparison.Ordinal);
            }

            if (!exact)
            {
                // 完全に一致しない候補は、変換の順位で比べるために取っておく。
                if (rankable)
                {
                    switch (DescribeConversions(parameters, arguments, argumentTypes))
                    {
                        case null:
                            rankable = false;
                            break;
                        case { Length: 0 }:
                            break;
                        case { } conversions:
                            viable.Add((signature.ReturnType, conversions));
                            break;
                    }
                }

                continue;
            }

            if (match is not null && !string.Equals(match, signature.ReturnType, StringComparison.Ordinal))
            {
                return null;
            }

            match = signature.ReturnType;
        }

        return match ?? (rankable ? ResolveByConversions(viable) : null);
    }

    /// <summary>成分の形の変換。値が小さいほど優先される。</summary>
    private enum ShapeConversion
    {
        /// <summary>形が同じ。</summary>
        Same,

        /// <summary>スカラーを全成分へ複製する。</summary>
        Splat,

        /// <summary>成分を切り捨てる。</summary>
        Truncation,
    }

    /// <summary>実引数 1 つを仮引数へ渡すときの変換。</summary>
    /// <param name="Shape">成分の形の変換。</param>
    /// <param name="Source">実引数の基底型。</param>
    /// <param name="Target">仮引数の基底型。</param>
    /// <param name="Costs">HLSL の、コンパイラごとの変換の費用。ほかの言語では空。</param>
    private readonly record struct ArgumentConversion(ShapeConversion Shape, string Source, string Target, ulong?[] Costs)
    {
        /// <summary>基底型どうしの優先順位を使用せずに比較するときの順位。小さいほど優先される。</summary>
        public int Rank => Shape == ShapeConversion.Same && Source != Target ? 1 : (int)Shape * 2;
    }

    /// <summary>候補の仮引数へ実引数を渡すときの、引数ごとの変換を求める。</summary>
    /// <param name="parameters">候補の仮引数。</param>
    /// <param name="arguments">実引数。</param>
    /// <param name="argumentTypes">実引数の型。</param>
    /// <returns>引数ごとの変換。渡せない候補は空の配列。数値型でない引数や配列の仮引数があって比較できなければ <see langword="null"/>。</returns>
    private ArgumentConversion[]? DescribeConversions(
        ImmutableArray<ParameterSyntax> parameters,
        ImmutableArray<ExpressionSyntax> arguments,
        string?[] argumentTypes)
    {
        ArgumentConversion[] conversions = new ArgumentConversion[argumentTypes.Length];

        for (int i = 0; i < argumentTypes.Length; i++)
        {
            ParameterSyntax parameter = parameters[i];

            if (parameter.IsArray
                || !TypeSystem.TryDescribeNumeric(argumentTypes[i], out ShaderNumericShape argument)
                || !TypeSystem.TryDescribeNumeric(parameter.Type.Name, out ShaderNumericShape target))
            {
                return null;
            }

            bool writesBack = parameter.ModifierTokens.Any(t => t.TextIs("out") || t.TextIs("inout"));

            if (!TypeSystem.IsConvertible(argument, target, exact: writesBack))
            {
                return [];
            }

            bool sameShape = argument.Kind == target.Kind
                             && argument.Rows == target.Rows
                             && argument.Columns == target.Columns;

            conversions[i] = new ArgumentConversion(
                sameShape ? ShapeConversion.Same : argument.Kind == ShaderNumericKind.Scalar ? ShapeConversion.Splat : ShapeConversion.Truncation,
                argument.BaseName,
                target.BaseName,
                TypeSystem is HlslTypeSystem ? DescribeCosts(argument, IsUntypedLiteral(arguments[i]), target, CallCompatibility.DirectionOf(parameter)) : []);
        }

        return conversions;
    }

    private ulong?[] DescribeCosts(ShaderNumericShape argument, bool isLiteral, ShaderNumericShape target, string direction)
        => [.. Dialects.Select(d =>
            (direction == "out" ? 0 : HlslOverloadCost.Of(argument, isLiteral, target, d))
            + (direction.Length == 0 ? 0 : HlslOverloadCost.Of(target, isLiteral: false, argument, d)))];

    /// <summary>接尾辞のない数値だけで書いた式か (<c>2.2</c>・<c>-1</c>・<c>1.0 / 2.2</c>)。</summary>
    /// <remarks>FXC と DXC は、こうした式の型を、渡す先に合わせて決める。</remarks>
    private static bool IsUntypedLiteral(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal => literal.Token.Kind == ShaderSyntaxKind.NumericLiteralToken && ShaderLiteral.GetSuffix(literal.Token).Length == 0,
        ParenthesizedExpressionSyntax { Expression: { } inner } => IsUntypedLiteral(inner),
        PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken } unary => IsUntypedLiteral(unary.Operand),
        BinaryExpressionSyntax binary => IsUntypedLiteral(binary.Left) && IsUntypedLiteral(binary.Right),
        _ => false,
    };

    /// <summary>ほかの候補より優先されない候補を除いて、戻り値の型を決める。</summary>
    /// <param name="viable">渡せる候補の戻り値の型と、引数ごとの変換。</param>
    /// <returns>残った候補がすべて同じ型を返すならその型。それ以外は <see langword="null"/>。</returns>
    private string? ResolveByConversions(List<(string ReturnType, ArgumentConversion[] Conversions)> viable)
    {
        if (TypeSystem is HlslTypeSystem)
        {
            return ResolveByCosts(viable);
        }

        string? resolved = null;

        foreach ((string returnType, ArgumentConversion[] conversions) in viable)
        {
            if (viable.Any(other => IsPreferred(other.Conversions, conversions)))
            {
                continue;
            }

            if (resolved is not null && !string.Equals(resolved, returnType, StringComparison.Ordinal))
            {
                return null;
            }

            resolved = returnType;
        }

        return resolved;
    }

    /// <summary>HLSL の変換の費用で候補を選び、戻り値の型を決める。</summary>
    private string? ResolveByCosts(List<(string ReturnType, ArgumentConversion[] Conversions)> viable)
    {
        HashSet<string> selected = new(StringComparer.Ordinal);

        for (int d = 0; d < Dialects.Length; d++)
        {
            ulong?[] costs = [.. viable.Select(v => v.Conversions.Aggregate((ulong?)0, (sum, c) => sum + c.Costs[d]))];

            // 費用の不明な型があっても、候補の戻り値がすべて同じ型なら決められる。
            ulong? least = costs.Contains(null) ? null : costs.Min();
            selected.UnionWith(viable.Where((_, i) => least is null || costs[i] == least).Select(v => v.ReturnType));
        }

        return selected.Count == 1 ? selected.First() : null;
    }

    /// <summary>候補が、別の候補より必ず優先されるかを判定する。</summary>
    /// <param name="better">優先されうる候補の変換。</param>
    /// <param name="worse">比較する候補の変換。</param>
    /// <returns>
    /// すべての引数で同等以上で、どれかの引数で上回れば <see langword="true"/>。
    /// 引数の間で優劣が分かれる場合と、基底型の優先順位が決まらない場合は <see langword="false"/>。
    /// </returns>
    private bool IsPreferred(ArgumentConversion[] better, ArgumentConversion[] worse)
    {
        if (worse.Any(c => c.Shape == ShapeConversion.Truncation)
            && !better.Any(c => c.Shape == ShapeConversion.Truncation)
            && better.Zip(worse).All(pair => pair.First.Rank <= pair.Second.Rank))
        {
            return true;
        }

        bool wins = false;

        foreach ((ArgumentConversion first, ArgumentConversion second) in better.Zip(worse))
        {
            if (first.Shape > second.Shape
                || !string.Equals(first.Target, second.Target, StringComparison.Ordinal))
            {
                return false;
            }

            wins |= first.Shape < second.Shape;
        }

        return wins;
    }

    /// <summary>テクスチャのメソッドと、バッファーの要素を読み込むメソッドの結果の型を求める。</summary>
    /// <param name="access">呼び出しの対象となっているメンバーアクセス。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <c>Texture2D&lt;float4&gt;</c> のようにテンプレート引数が書かれていればその型、
    /// 書かれていなければ <c>float4</c> を返す。これは HLSL の既定である。
    /// </para>
    /// <para>
    /// 比較つきのサンプリング (<c>SampleCmp</c> 系) は、
    /// 比較の結果を返すのでスカラーになる。
    /// </para>
    /// </remarks>
    private string? EvaluateTextureMethod(MemberAccessExpressionSyntax access)
    {
        if (ResolveContainer(access.Target) is not { } texture)
        {
            return null;
        }

        if (TypeSystem is HlslTypeSystem && (access.Name, texture.TypeName) is ("Load", "StructuredBuffer" or "RWStructuredBuffer" or "Buffer" or "RWBuffer") or ("Load", "RasterizerOrderedStructuredBuffer" or "RasterizerOrderedBuffer")
            or ("Consume", "ConsumeStructuredBuffer"))
        {
            return texture.TemplateArgument;
        }

        if (!TypeSystem.Classify(texture.TypeName).IsTexture() && !(TypeSystem is HlslTypeSystem && texture.TypeName is "Texture1D" or "Texture1DArray"))
        {
            return null;
        }

        return TypeSystem.GetTextureMethodReturnType(access.Name) switch
        {
            TextureMethodReturnType.Element => texture.TemplateArgument ?? "float4",
            TextureMethodReturnType.Scalar => "float",
            TextureMethodReturnType.Gathered => TypeSystem.TryDescribeNumeric(texture.TemplateArgument ?? "float4", out ShaderNumericShape element)
                ? element.BaseName + "4"
                : "float4",
            _ => null,
        };
    }

    /// <summary>組み込み関数の結果の型を求める。</summary>
    /// <param name="name">関数の名前。</param>
    /// <param name="arguments">実引数。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>引数を揃えた型を先に求める。<c>lerp(half3, half3, half)</c> はスカラーが各成分へ配られるため <c>half3</c> になる。</remarks>
    private string? EvaluateIntrinsic(string name, ImmutableArray<ExpressionSyntax> arguments)
    {
        // 実引数の型を求めるのは、多重定義の表で答える言語 (GLSL) だけにする。HLSL は下の規則で必要な実引数だけを見る。
        if (TypeSystem.ResolvesIntrinsicsByOverloads
            && TypeSystem.TryResolveIntrinsic(name, [.. arguments.Select(Evaluate)], out string? resolved))
        {
            return resolved;
        }

        IntrinsicResultRule shape = TypeSystem.GetResultShape(name);

        switch (shape)
        {
            case IntrinsicResultRule.Bool:
                return "bool";

            case IntrinsicResultRule.MatrixProduct:
                return arguments.Length == 2 ? MultiplyMatrices(Evaluate(arguments[0]), Evaluate(arguments[1])) : null;

            case IntrinsicResultRule.Transpose:
                return EvaluateTranspose(arguments);

            case IntrinsicResultRule.Determinant:
                return EvaluateDeterminant(arguments);

            case IntrinsicResultRule.FixedBaseType:
                return EvaluateFixedBaseType(TypeSystem.GetFixedBaseType(name), arguments);

            case IntrinsicResultRule.SameAsFirstArgument:
                return arguments.IsEmpty ? null : Evaluate(arguments[0]);

            case IntrinsicResultRule.Void:
                return "void";

            case IntrinsicResultRule.FixedType:
                return TypeSystem.GetFixedType(name);

            case IntrinsicResultRule.BoolPerComponent:
                return arguments.Length == 1 ? ToBool(Evaluate(arguments[0])) : null;

            default:
                break;
        }

        if (shape == IntrinsicResultRule.Unknown || arguments.IsEmpty)
        {
            return null;
        }

        string? combined = Evaluate(arguments[0]);

        for (int i = 1; i < arguments.Length && combined is not null; i++)
        {
            combined = Combine(combined, Evaluate(arguments[i]));
        }

        if (shape == IntrinsicResultRule.SameAsArguments)
        {
            return combined;
        }

        return TypeSystem.TryDecomposeNumeric(combined, out string baseName, out _)
            ? TypeSystem.ComposeNumeric(baseName, 1)
            : null;
    }

    /// <summary>名前の型を求める。</summary>
    /// <param name="identifier">調べる識別子。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 配列そのものは型を持たないものとして扱う。
    /// <c>values</c> は <c>float4</c> ではなく <c>float4</c> の配列である。
    /// </para>
    /// <para>
    /// <c>true</c> と <c>false</c> は予約語であり、名前として宣言されることはない。
    /// 構文の上では識別子として現れるため、ここで <c>bool</c> と答えないと
    /// <c>bool</c> のリテラルだけが型の分からない式になる。
    /// 宣言を先に見るのは、万一同じ名前の宣言があってもそちらを優先するためである。
    /// </para>
    /// </remarks>
    private string? EvaluateIdentifier(IdentifierExpressionSyntax identifier)
    {
        // 構造体のメソッドの中の this は、その構造体である (HLSL 2021)。
        if (identifier.Name == "this" && ThisType is { } self)
        {
            return self;
        }

        if (Resolve(identifier) is { } resolved)
        {
            // ConstantBuffer<float4x4> の値は、中の float4x4 として振る舞う (数の型のときだけ。構造体のメンバーは別の規則で引く)。
            if (!resolved.IsArray
                && resolved.TypeName is "ConstantBuffer" or "ParameterBlock" or "TextureBuffer"
                && TypeSystem.TryDescribeNumeric(resolved.TemplateArgument, out _))
            {
                return resolved.TemplateArgument;
            }

            return resolved.IsArray ? null : resolved.TypeName;
        }

        if (identifier.Name is "true" or "false")
        {
            return "bool";
        }

        // スコープの無い enum の列挙子 (enum Plain { P0 } の P0) は、その enum の型である (HLSL 2021)。
        return Enums.Count > 0 ? UnscopedEnumerators.GetValueOrDefault(identifier.Name) : null;
    }

    /// <summary>添字アクセスの結果の型を求める。</summary>
    /// <param name="element">対象の添字アクセス。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 配列なら要素の型、行列なら行を表すベクトル、ベクトルならスカラーになる。
    /// <c>m[0][1]</c> のように重ねた場合も、内側から順に解けば同じ規則で辿れる。
    /// </para>
    /// <para>
    /// バッファの添字はテンプレート引数の型を返すが、別の規則が要るため主張しない。
    /// </para>
    /// </remarks>
    private string? EvaluateElementAccess(ElementAccessExpressionSyntax element)
    {
        // 配列は、添字を次元の数だけ重ねて初めて要素になる。
        // float3 a[4][8] の a[0] はまだ配列で、a[0][1] が float3 である。
        int depth = 1;
        ExpressionSyntax root = element.Target;

        while (root is ElementAccessExpressionSyntax inner)
        {
            depth++;
            root = inner.Target;
        }

        if (ResolveArray(root) is { } array)
        {
            int dimensions = Math.Max(1, array.ArrayDimensions);

            if (depth < dimensions)
            {
                return null;
            }

            if (depth == dimensions)
            {
                return array.TypeName;
            }

            // 次元より多い添字は、要素 (ベクトルや行列) の添字である。下の規則で内側から解く。
        }

        // operator[] を持つ構造体の添字 (HLSL 2021)。
        if (StructFunctions.Count > 0 && AsStruct(Evaluate(element.Target)) is { } indexed)
        {
            return EvaluateStructCall(indexed, "operator[]", argumentCount: 1, element.Target);
        }

        // バッファとテクスチャは、それ自体の型と取り出したものの型が別物である。名前の宣言を先に見る。
        if (ResolveContainer(element.Target) is { } resolved)
        {
            if (resolved.TypeName is "InputPatch" or "OutputPatch")
            {
                return resolved.TemplateArgument;
            }

            if (TypeSystem is HlslTypeSystem && HlslNodeObjects.Find(resolved.TypeName) is { HasSubscript: true, HasRecord: true })
            {
                return resolved.TemplateArgument;
            }

            // 分類を持たない 1 次元のテクスチャと、順序付きのリソース。
            if (TypeSystem is HlslTypeSystem
                && (resolved.TypeName is "Texture1D" or "Texture1DArray" or "RWTexture1D" or "RWTexture1DArray"
                    || resolved.TypeName.StartsWith("RasterizerOrdered", StringComparison.Ordinal)))
            {
                return resolved.TemplateArgument ?? (resolved.TypeName.StartsWith("Texture", StringComparison.Ordinal) ? "float4" : null);
            }

            switch (TypeSystem.Classify(resolved.TypeName))
            {
                // ConstantBuffer<T> / ParameterBlock<T> / TextureBuffer<T> は、それ自体が T の値として振る舞う。添字は T の添字である
                // (ConstantBuffer<float4x4> m の m[3] は float4)。
                case ShaderTypeClass.Buffer when resolved.TypeName is "ConstantBuffer" or "ParameterBlock" or "TextureBuffer":
                    return TypeSystem.TryDescribeNumeric(resolved.TemplateArgument, out ShaderNumericShape wrapped)
                        ? wrapped.Kind switch
                        {
                            ShaderNumericKind.Matrix => TypeSystem.ComposeNumeric(wrapped.BaseName, wrapped.Columns),
                            ShaderNumericKind.Vector => wrapped.BaseName,
                            _ => null,
                        }
                        : null;

                case ShaderTypeClass.Buffer:
                    return resolved.TemplateArgument;

                // tex[coord] は要素の型を返す。テンプレート引数を書かない Texture2D の要素は float4 である。
                // Cg の sampler2D も同じ分類だが、添字では読めないので除く。
                case ShaderTypeClass.Texture2D or ShaderTypeClass.Texture3D or ShaderTypeClass.Texture2DArray
                    when resolved.TypeName.StartsWith("Texture", StringComparison.Ordinal)
                         || resolved.TypeName.StartsWith("RWTexture", StringComparison.Ordinal):
                    return resolved.TemplateArgument
                           ?? (resolved.TypeName.StartsWith("Texture", StringComparison.Ordinal) ? "float4" : null);

                default:
                    break;
            }
        }

        if (!TypeSystem.TryDescribeNumeric(Evaluate(element.Target), out ShaderNumericShape shape))
        {
            return null;
        }

        return shape.Kind switch
        {
            // 列が 1 つの行列 (float2x1) の行は、スカラーではなく 1 成分のベクトルである。
            ShaderNumericKind.Matrix when shape.Columns == 1 && TypeSystem is HlslTypeSystem => shape.BaseName + "1",
            ShaderNumericKind.Matrix => TypeSystem.ComposeNumeric(shape.BaseName, shape.Columns),
            ShaderNumericKind.Vector => shape.BaseName,
            _ => null,
        };
    }

    /// <summary>添字の対象がリソースの変数・リソースの配列の要素・構造体のメンバーの場合に、その宣言の型を求める。</summary>
    private ResolvedTypeName? ResolveContainer(ExpressionSyntax target)
    {
        if (target is IdentifierExpressionSyntax identifier)
        {
            return _resolve(identifier) is { IsArray: false } resolved ? resolved : null;
        }

        if (TypeSystem is not HlslTypeSystem)
        {
            return null;
        }

        if (target is MemberAccessExpressionSyntax member)
        {
            return Evaluate(member.Target) is { } structure
                && _structFields.TryGetValue(structure, out FrozenDictionary<string, ResolvedTypeName>? fields)
                && fields.TryGetValue(member.Name, out ResolvedTypeName field)
                && !field.IsArray
                    ? field
                    : null;
        }

        int depth = 0;
        ExpressionSyntax root = target;

        while (root is ElementAccessExpressionSyntax inner)
        {
            depth++;
            root = inner.Target;
        }

        return depth > 0 && ResolveArray(root) is { } array && Math.Max(1, array.ArrayDimensions) == depth ? array : null;
    }

    /// <summary>名前の宣言の型を引く。宣言が見つからなければ、組み込み変数 (GLSL の <c>gl_FragCoord</c> など) を引く。</summary>
    /// <param name="identifier">名前。</param>
    /// <returns>型。分からなければ <see langword="null"/>。</returns>
    private ResolvedTypeName? Resolve(IdentifierExpressionSyntax identifier)
        => _resolve(identifier) ?? TypeSystem.GetBuiltinVariable(identifier.Name);

    /// <summary>添字の起点が配列なら、その宣言の型を求める。</summary>
    /// <param name="root">添字を重ねた式の、いちばん内側の対象。</param>
    /// <returns>配列の宣言の型。配列でないか分からなければ <see langword="null"/>。</returns>
    /// <remarks>名前 (<c>a[i]</c>) と、構造体の配列のフィールド (<c>data.v[i]</c>) を扱う。</remarks>
    private ResolvedTypeName? ResolveArray(ExpressionSyntax root)
    {
        switch (root)
        {
            case IdentifierExpressionSyntax identifier when Resolve(identifier) is { IsArray: true } resolved:
                return resolved;

            case MemberAccessExpressionSyntax member
                when Evaluate(member.Target) is { } structType
                     && _structFields.TryGetValue(structType, out FrozenDictionary<string, ResolvedTypeName>? fields)
                     && fields.TryGetValue(member.Name, out ResolvedTypeName field)
                     && field.IsArray:
                return field;

            default:
                return null;
        }
    }

    /// <summary>メンバーを参照する値の型を求める。<c>ConstantBuffer&lt;S&gt;</c> の値は、中の構造体として扱う。</summary>
    internal string? EvaluateReceiver(ExpressionSyntax target)
    {
        string? type = Evaluate(target);

        if (!(TypeSystem is HlslTypeSystem && type is "ConstantBuffer" or "TextureBuffer") && !(TypeSystem is SlangTypeSystem && type is "ConstantBuffer" or "ParameterBlock"))
        {
            return type;
        }

        ExpressionSyntax root = target;

        while (root is ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax)
        {
            root = root is ElementAccessExpressionSyntax element ? element.Target : ((ParenthesizedExpressionSyntax)root).Expression;
        }

        return root is IdentifierExpressionSyntax identifier && Resolve(identifier) is { TemplateArgument: { } structure } && _structFields.ContainsKey(structure) ? structure : type;
    }

    /// <summary>スウィズルの結果の型を求める。</summary>
    /// <param name="member">対象のメンバーアクセス。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>構文上は構造体のメンバー参照と区別が付かない。対象が数値型で、かつ名前が成分名だけでできている場合にのみスウィズルとみなす。数値型でなければ、構造体のフィールドとして型を引く。</remarks>
    private string? EvaluateSwizzle(MemberAccessExpressionSyntax member)
    {
        // enum の列挙子 (Mode::A) は、その enum の型である (HLSL 2021)。Slang は Mode.A とも書ける (Mode が変数の名前でなければ)。
        if (member.DotToken.Kind == ShaderSyntaxKind.ColonColonToken
            || (TypeSystem is SlangTypeSystem
                && member.Target is IdentifierExpressionSyntax enumTarget
                && Enums.ContainsKey(enumTarget.Name)
                && _resolve(enumTarget) is null))
        {
            string? qualifier = member.Target switch
            {
                IdentifierExpressionSyntax identifier => identifier.Name,
                MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } nested when Enums.TryGetValue(nested.Name, out EnumInfo? inner) && inner.Owner is not null => nested.Name,
                _ => null,
            };

            if (qualifier is null)
            {
                return null;
            }

            // 構造体の中の列挙型の列挙子は、構造体の名前だけでも修飾できる (S::A)。
            string[] types =
            [
                .. Enums.TryGetValue(qualifier, out EnumInfo? enumeration) && enumeration.Members.Contains(member.Name) ? [qualifier] : Array.Empty<string>(),
                .. Enums.Values.Where(e => e.Owner == qualifier && !e.MembersNeedQualification && e.Members.Contains(member.Name)).Select(e => e.Name),
            ];
            return types is [{ } only] ? only : null;
        }

        string? targetType = EvaluateReceiver(member.Target);

        if (!TypeSystem.TryDescribeNumeric(targetType, out ShaderNumericShape shape))
        {
            // 数値型でなければ、構造体のフィールドとして引く。配列のフィールドそのものは型を持たない。
            // template の構造体のフィールドは、受け手の型引数で置き換える。
            return targetType is not null
                   && _structFields.TryGetValue(targetType, out FrozenDictionary<string, ResolvedTypeName>? fields)
                   && fields.TryGetValue(member.Name, out ResolvedTypeName field)
                   && !field.IsArray
                ? Specialize(targetType, field.TypeName, member.Target)
                : TypeSystem is HlslTypeSystem && targetType is not null && !_structFields.ContainsKey(targetType)
                    ? HlslBuiltInStructs.FieldsOf(targetType)?.GetValueOrDefault(member.Name)
                    : null;
        }

        if (shape.Kind == ShaderNumericKind.Matrix)
        {
            return EvaluateMatrixSwizzle(shape, member.Name);
        }

        string name = member.Name;

        if (name.Length is 0 or > 4 || name.Any(c => ComponentIndex(c) < 0))
        {
            return null;
        }

        // 元の成分数を超える取り出しは成立しない。構造体のフィールドか、誤ったコードである。
        return name.Any(c => ComponentIndex(c) >= shape.Columns)
            ? null
            : TypeSystem.ComposeNumeric(shape.BaseName, name.Length);
    }

    /// <summary>行列のスウィズルの結果の型を求める。</summary>
    /// <param name="shape">対象の行列の形。</param>
    /// <param name="name">メンバー名。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 行列には 2 通りの成分の書き方がある。
    /// <c>_m00</c> 形式は 0 始まり、<c>_11</c> 形式は 1 始まりで、混ぜて書くことはできない。
    /// どちらも取り出した個数がそのまま結果の成分数になる。
    /// </para>
    /// <para>
    /// 範囲を超える添字は成立しない。構造体のフィールドか、誤ったコードである。
    /// </para>
    /// </remarks>
    private string? EvaluateMatrixSwizzle(ShaderNumericShape shape, string name)
    {
        bool zeroBased = name.StartsWith("_m", StringComparison.Ordinal);
        int stride = zeroBased ? 4 : 3;
        int offset = zeroBased ? 1 : 0;

        if (name.Length == 0 || name.Length % stride != 0)
        {
            return null;
        }

        int count = name.Length / stride;

        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<char> part = name.AsSpan(i * stride, stride);

            if (part[0] != '_'
                || (zeroBased && part[1] != 'm')
                || !char.IsAsciiDigit(part[offset + 1])
                || !char.IsAsciiDigit(part[offset + 2]))
            {
                return null;
            }

            int row = part[offset + 1] - '0' - (zeroBased ? 0 : 1);
            int column = part[offset + 2] - '0' - (zeroBased ? 0 : 1);

            if (row < 0 || row >= shape.Rows || column < 0 || column >= shape.Columns)
            {
                return null;
            }
        }

        return TypeSystem.ComposeNumeric(shape.BaseName, count);
    }

    /// <summary>成分名が何番目の成分を指すかを返す。</summary>
    /// <param name="component">成分名の文字。</param>
    /// <returns>0 始まりの位置。成分名でなければ -1。</returns>
    /// <remarks>成分名の組 (<see cref="ShaderTypeSystem.ComponentNameSets"/>) のどれかの中での位置である。</remarks>
    private int ComponentIndex(char component)
    {
        foreach (string set in TypeSystem.ComponentNameSets)
        {
            int index = set.IndexOf(component, StringComparison.Ordinal);

            if (index >= 0)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>二項演算の結果の型を求める。</summary>
    /// <param name="binary">対象の演算。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 代入は左辺の型になるが、実引数の位置に代入を書くコードは検査の対象として想定していない。
    /// </para>
    /// <para>
    /// 左辺が演算子を多重定義した構造体なら、その演算子の戻り値の型になる (HLSL 2021)。
    /// 演算子は構造体の中でしか定義できないので、多重定義が効くのは左辺が構造体のときだけである。
    /// </para>
    /// <para>
    /// 両辺は 1 回ずつ評価し、型を組み込みの演算に渡す。構造体の演算子を調べたあとに組み込みの演算で左辺をもう一度評価すると、
    /// 二項演算の連なり (<c>(1 &lt;&lt; 0) | (1 &lt;&lt; 1) | ...</c>) で、評価の回数が連なりの深さに対して指数的に増える。
    /// </para>
    /// </remarks>
    private string? EvaluateBinary(BinaryExpressionSyntax binary)
    {
        string? left = Evaluate(binary.Left);

        if (StructFunctions.Count > 0 && AsStruct(left) is { } structName)
        {
            return EvaluateStructCall(structName, "operator" + binary.OperatorToken.Text, argumentCount: 1, binary.Left);
        }

        return EvaluateBuiltInBinary(binary.OperatorToken.Kind, left, Evaluate(binary.Right));
    }

    /// <summary>型名が、メソッドか演算子を持つ構造体ならその名前を返す。</summary>
    /// <returns>構造体の名前 (typedef の別名は元の名前)。当てはまらなければ <see langword="null"/>。</returns>
    private string? AsStruct(string? typeName)
        => typeName is not null
           && TypeAliases.GetValueOrDefault(typeName, typeName) is { } name
           && StructFunctions.ContainsKey(name)
            ? name
            : null;

    /// <summary>構造体のメソッドか演算子を呼んだ結果の型を求める (HLSL 2021)。</summary>
    /// <param name="structName">構造体の名前。</param>
    /// <param name="functionName">関数の名前 (<c>Get</c> / <c>operator+</c>)。</param>
    /// <param name="argumentCount">渡している引数の個数。</param>
    /// <param name="receiver">呼び出しの受け手の式。template の構造体なら、その型引数で戻り値を置き換える。</param>
    /// <returns>個数の合う宣言がすべて同じ型を返すならその型。それ以外は <see langword="null"/>。</returns>
    /// <remarks>実引数の型による多重定義の選択はしない。template のメソッドは、型引数で戻り値が変わりうるので答えない。</remarks>
    private string? EvaluateStructCall(string structName, string functionName, int argumentCount, ExpressionSyntax receiver)
    {
        if (!StructFunctions.TryGetValue(structName, out FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>? functions)
            || !functions.TryGetValue(functionName, out ImmutableArray<FunctionDeclarationSyntax> overloads))
        {
            return null;
        }

        string? result = null;

        foreach (FunctionDeclarationSyntax overload in overloads)
        {
            if (!CallCompatibility.AcceptsArgumentCount(overload.ParameterList, argumentCount))
            {
                continue;
            }

            if (overload.Parent is TemplateDeclarationSyntax
                || !overload.ReturnType.ArrayRanks.IsEmpty
                || (result is not null && result != overload.ReturnType.Name))
            {
                return null;
            }

            result = overload.ReturnType.Name;
        }

        return result is null ? null : Specialize(structName, TypeAliases.GetValueOrDefault(result, result), receiver);
    }

    /// <summary>template の構造体のメンバーの型を、受け手の型引数で置き換える (HLSL 2021)。</summary>
    /// <param name="structName">構造体の名前。</param>
    /// <param name="type">宣言に書かれたメンバーの型。</param>
    /// <param name="receiver">受け手の式。</param>
    /// <returns>template の構造体でなければ <paramref name="type"/>。型引数そのものなら置き換えた型。置き換えられなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// 受け手が名前 (<c>b</c>) で、その宣言の型引数が 1 つの名前 (<c>Box&lt;float4&gt;</c>) のときだけ置き換える。
    /// 型引数を含む別の形 (<c>vector&lt;T, 3&gt;</c>) は、書かれた名前 (<c>vector</c>) のままで、数値型とは見なされない。
    /// </remarks>
    private string? Specialize(string structName, string type, ExpressionSyntax receiver)
    {
        if (!TemplateStructs.TryGetValue(structName, out ImmutableArray<string> parameters))
        {
            return type;
        }

        int index = parameters.IndexOf(type);

        if (index < 0)
        {
            return type;
        }

        return index == 0
               && parameters.Length == 1
               && receiver is IdentifierExpressionSyntax identifier
               && _resolve(identifier) is { IsArray: false, TemplateArgument: { } argument }
            ? TypeAliases.GetValueOrDefault(argument, argument)
            : null;
    }

    /// <summary>組み込みの二項演算の結果の型を求める。</summary>
    /// <param name="kind">演算子の種類。</param>
    /// <param name="left">左辺の型名。</param>
    /// <param name="right">右辺の型名。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    private string? EvaluateBuiltInBinary(ShaderSyntaxKind kind, string? left, string? right) => kind switch
    {
        ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken
            or ShaderSyntaxKind.SlashToken or ShaderSyntaxKind.PercentToken => CombineOperands(left, right),

        ShaderSyntaxKind.AsteriskToken => EvaluateMultiplication(left, right),

        ShaderSyntaxKind.EqualsEqualsToken or ShaderSyntaxKind.ExclamationEqualsToken
            => TypeSystem.EqualityComparesWholeValues ? "bool" : ToBool(CombineOperands(left, right)),

        ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken
            or ShaderSyntaxKind.LessThanEqualsToken or ShaderSyntaxKind.GreaterThanEqualsToken
            or ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken or ShaderSyntaxKind.CaretCaretToken
            => TypeSystem.ComparesWholeValues ? "bool" : ToBool(CombineOperands(left, right)),

        // ビット演算は整数どうしに限る。型の揃え方は算術と同じである。
        ShaderSyntaxKind.AmpersandToken or ShaderSyntaxKind.BarToken or ShaderSyntaxKind.CaretToken
            => IsInteger(left) && IsInteger(right) ? CombineOperands(left, right) : null,

        // シフトの結果は左辺の基本型になる。成分数は揃える (1 << uint3(...) は int3)。
        ShaderSyntaxKind.LessThanLessThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken
            => EvaluateShift(left, right),

        // カンマ演算子の値は、右の式の値である。Slang の言語のバージョン 2026 では、タプルを作る。
        ShaderSyntaxKind.CommaToken => TypeSystem is SlangTypeSystem ? null : right,

        _ => null,
    };

    /// <summary>シフトの結果の型を求める。</summary>
    /// <param name="left">左辺の型名。</param>
    /// <param name="right">右辺の型名。</param>
    /// <returns>両辺が整数型なら、左辺の基本型で成分数を揃えた型。それ以外は <see langword="null"/>。</returns>
    private string? EvaluateShift(string? left, string? right)
    {
        if (!IsInteger(left) || !IsInteger(right)
            || !TypeSystem.TryDescribeNumeric(left, out ShaderNumericShape leftShape)
            || !TypeSystem.TryDescribeNumeric(right, out ShaderNumericShape rightShape)
            || leftShape.Kind == ShaderNumericKind.Matrix
            || rightShape.Kind == ShaderNumericKind.Matrix)
        {
            return null;
        }

        // 成分数の違うベクトルどうしは揃わない。スカラーは相手に合わせて広がる。
        if (leftShape.Columns > 1 && rightShape.Columns > 1 && leftShape.Columns != rightShape.Columns)
        {
            return null;
        }

        return TypeSystem.ComposeNumeric(leftShape.BaseName, Math.Max(leftShape.Columns, rightShape.Columns));
    }

    /// <summary>整数の基本型を持つ数値型かを判定する。</summary>
    /// <returns>整数型なら <see langword="true"/>。</returns>
    private bool IsInteger(string? typeName)
        => TypeSystem.TryDescribeNumeric(typeName, out ShaderNumericShape shape)
           && shape.BaseName is "int" or "uint" or "dword" or "int16_t" or "uint16_t" or "int32_t" or "uint32_t"
               or "int64_t" or "uint64_t" or "min16int" or "min16uint" or "min12int";

    /// <summary>比較の結果の型を、成分数を保ったまま <c>bool</c> にする。</summary>
    /// <param name="operandType">揃えた被演算子の型。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks> HLSL の比較は成分ごとに行われる。<c>float4 &gt; float4</c> は <c>bool4</c> である。スカラーどうしの比較だけが <c>bool</c> になる。</remarks>
    private string? ToBool(string? operandType)
        => TypeSystem.TryDecomposeNumeric(operandType, out _, out int components)
            ? TypeSystem.ComposeNumeric("bool", components)
            : TypeSystem is HlslTypeSystem && TypeSystem.TryDescribeNumeric(operandType, out ShaderNumericShape matrix) && matrix.Kind == ShaderNumericKind.Matrix
                ? $"bool{matrix.Rows}x{matrix.Columns}"
                : null;

    /// <summary>2 つの式の型を突き合わせ、揃えた結果の型を求める。</summary>
    /// <param name="left">一方の式。</param>
    /// <param name="right">もう一方の式。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    private string? Combine(ExpressionSyntax left, ExpressionSyntax right)
        => Combine(Evaluate(left), Evaluate(right));

    /// <summary>条件演算子の結果の型を求める。HLSL (FXC) と Slang では、条件がベクトルの場合に、スカラーの値の成分を条件に揃える。</summary>
    private string? EvaluateSelection(ConditionalExpressionSyntax conditional)
    {
        // HLSL は、成分の数が違う 2 つの値を、少ない方に揃える。
        string? selected = TypeSystem is HlslTypeSystem ? CombineOperands(Evaluate(conditional.WhenTrue), Evaluate(conditional.WhenFalse)) : Combine(conditional.WhenTrue, conditional.WhenFalse);

        return TypeSystem is SlangTypeSystem or HlslTypeSystem
               && TypeSystem.TryDescribeNumeric(selected, out ShaderNumericShape value) && value.Kind == ShaderNumericKind.Scalar
               && TypeSystem.TryDescribeNumeric(Evaluate(conditional.Condition), out ShaderNumericShape condition)
               && (condition.Kind == ShaderNumericKind.Vector || (condition.Kind == ShaderNumericKind.Matrix && TypeSystem is HlslTypeSystem)) && condition.Rows * condition.Columns > 1
            ? TypeSystem.Compose(condition with { BaseName = value.BaseName })
            : selected;
    }

    /// <summary>2 つの型を突き合わせ、揃えた結果の型を求める。</summary>
    /// <param name="left">一方の型名。</param>
    /// <param name="right">もう一方の型名。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// 基底型は順位の高いほうへ揃う。<c>half * float</c> は <c>float</c> である。
    /// 順位の決まらない基底型 (<c>real</c> / <c>fixed</c> / <c>min16float</c> 系) が
    /// 相手と違う型で混ざった場合は何も主張しない。
    /// </para>
    /// <para>
    /// 成分数は、片方がスカラーならもう片方に揃う。スカラーが各成分へ配られるためである。
    /// 成分数が食い違う組み合わせは成立しないので、その場合も主張しない。
    /// </para>
    /// </remarks>
    private string? Combine(string? left, string? right)
    {
        if (!TypeSystem.TryDescribeNumeric(left, out ShaderNumericShape a)
            || !TypeSystem.TryDescribeNumeric(right, out ShaderNumericShape b)
            || TypeSystem.GetWiderBaseName(a.BaseName, b.BaseName) is not { } baseName)
        {
            return null;
        }

        // スカラーは相手の形へ配られる。
        if (a.Kind == ShaderNumericKind.Scalar)
        {
            return TypeSystem.Compose(b with { BaseName = baseName });
        }

        if (b.Kind == ShaderNumericKind.Scalar)
        {
            return TypeSystem.Compose(a with { BaseName = baseName });
        }

        // 形が違うものどうしは成立しない。
        // 行列とベクトルの * は成分ごとの演算にならず、mul を使う場面である。
        return a.Kind == b.Kind && a.Rows == b.Rows && a.Columns == b.Columns
            ? TypeSystem.Compose(a with { BaseName = baseName })
            : null;
    }

    /// <summary>二項演算子の両辺の型から、演算の型を求める。</summary>
    /// <param name="left">左辺の型名。</param>
    /// <param name="right">右辺の型名。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>形の違う値どうしは、言語の決まり (<see cref="ShaderTypeSystem.CombineMismatchedShapes"/>) で揃える。</remarks>
    private string? CombineOperands(string? left, string? right)
    {
        if (Combine(left, right) is { } combined)
        {
            return combined;
        }

        return TypeSystem.TryDescribeNumeric(left, out ShaderNumericShape a)
               && TypeSystem.TryDescribeNumeric(right, out ShaderNumericShape b)
               && TypeSystem.GetWiderBaseName(a.BaseName, b.BaseName) is { } baseName
               && TypeSystem.CombineMismatchedShapes(a, b) is { } shape
            ? TypeSystem.Compose(shape with { BaseName = baseName })
            : null;
    }

    /// <summary><c>*</c> の結果の型を求める。</summary>
    /// <param name="left">左辺の型名。</param>
    /// <param name="right">右辺の型名。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// HLSL は成分ごとの積である。GLSL は、行列とベクトルか行列どうしなら行列の積になる。
    /// 行列の形の持ち方 (<see cref="ShaderTypeSystem.MultipliesMatricesAlgebraically"/>) から、GLSL の <c>a * b</c> は <c>mul(b, a)</c> と同じ形になる。
    /// </remarks>
    private string? EvaluateMultiplication(string? left, string? right)
    {
        if (!TypeSystem.MultipliesMatricesAlgebraically)
        {
            return CombineOperands(left, right);
        }

        return TypeSystem.TryDescribeNumeric(left, out ShaderNumericShape a)
               && TypeSystem.TryDescribeNumeric(right, out ShaderNumericShape b)
               && (a.Kind, b.Kind) is (ShaderNumericKind.Matrix, ShaderNumericKind.Matrix or ShaderNumericKind.Vector)
                   or (ShaderNumericKind.Vector, ShaderNumericKind.Matrix)
            ? MultiplyMatrices(right, left)
            : Combine(left, right);
    }

    /// <summary>行列の積 (HLSL の <c>mul</c>) の結果の型を求める。</summary>
    /// <param name="left">左の型名。</param>
    /// <param name="right">右の型名。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// <c>mul</c> は成分ごとの演算ではなく行列の積である。
    /// 左の列数と右の行数が一致していなければ成立しない。
    /// ベクトルは文脈によって行ベクトルにも列ベクトルにもなるため、
    /// 一致する向きがあればそちらで解釈する。
    /// </para>
    /// <para>
    /// スカラーが混ざる場合は成分ごとの積になり、相手の形がそのまま結果になる。
    /// </para>
    /// </remarks>
    private string? MultiplyMatrices(string? left, string? right)
    {
        if (!TypeSystem.TryDescribeNumeric(left, out ShaderNumericShape a)
            || !TypeSystem.TryDescribeNumeric(right, out ShaderNumericShape b)
            || TypeSystem.GetWiderBaseName(a.BaseName, b.BaseName) is not { } baseName)
        {
            return null;
        }

        if (a.Kind == ShaderNumericKind.Scalar)
        {
            return TypeSystem.Compose(b with { BaseName = baseName });
        }

        if (b.Kind == ShaderNumericKind.Scalar)
        {
            return TypeSystem.Compose(a with { BaseName = baseName });
        }

        // ベクトルどうしは内積になり、結果はスカラーである。
        if (a.Kind == ShaderNumericKind.Vector && b.Kind == ShaderNumericKind.Vector)
        {
            return a.Columns == b.Columns ? baseName : null;
        }

        // ベクトルは左なら行ベクトル、右なら列ベクトルとして扱えば行列と同じ規則で解ける。
        int leftRows = a.Rows;
        int leftColumns = a.Columns;
        (int rightRows, int rightColumns) = b.Kind == ShaderNumericKind.Vector
            ? (b.Columns, 1)
            : (b.Rows, b.Columns);

        if (leftColumns != rightRows)
        {
            return null;
        }

        ShaderNumericKind kind = leftRows == 1 || rightColumns == 1
            ? ShaderNumericKind.Vector
            : ShaderNumericKind.Matrix;

        return kind == ShaderNumericKind.Vector
            ? TypeSystem.ComposeNumeric(baseName, Math.Max(leftRows, rightColumns))
            : TypeSystem.Compose(new ShaderNumericShape(kind, baseName, leftRows, rightColumns));
    }

    /// <summary>引数と同じ形で、基底型だけが決まっている関数の型を求める。</summary>
    /// <param name="baseName">結果の基底型。</param>
    /// <param name="arguments">実引数。</param>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <c>asfloat</c> はビットの並びをそのまま別の型として読み直す。
    /// <c>sign</c> や <c>f32tof16</c> は値も変わるが、形が変わらない点は同じである。
    /// どちらも基底型だけを差し替えればよい。
    /// </remarks>
    private string? EvaluateFixedBaseType(string? baseName, ImmutableArray<ExpressionSyntax> arguments)
    {
        if (baseName is null
            || arguments.IsEmpty
            || !TypeSystem.TryDescribeNumeric(Evaluate(arguments[0]), out ShaderNumericShape shape))
        {
            return null;
        }

        return TypeSystem.Compose(shape with { BaseName = baseName });
    }

    /// <summary>行列を転置した型を求める。</summary>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    private string? EvaluateTranspose(ImmutableArray<ExpressionSyntax> arguments)
        => arguments.Length == 1
           && TypeSystem.TryDescribeNumeric(Evaluate(arguments[0]), out ShaderNumericShape shape)
           && shape.Kind == ShaderNumericKind.Matrix
            ? TypeSystem.Compose(shape with { Rows = shape.Columns, Columns = shape.Rows })
            : null;

    /// <summary>行列式の型を求める。</summary>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    /// <remarks>行列式はスカラーである。基底型は元の行列と同じ。</remarks>
    private string? EvaluateDeterminant(ImmutableArray<ExpressionSyntax> arguments)
        => arguments.Length == 1
           && TypeSystem.TryDescribeNumeric(Evaluate(arguments[0]), out ShaderNumericShape shape)
           && shape.Kind == ShaderNumericKind.Matrix
            ? shape.BaseName
            : null;

    /// <summary><c>RayQuery</c> と <c>dx::HitObject</c> のメソッドの戻り値の型。該当しない場合は <see langword="null"/>。</summary>
    private string? EvaluateRayObjectMethod(MemberAccessExpressionSyntax access)
    {
        string? type = access.DotToken.Kind == ShaderSyntaxKind.DotToken
            ? Evaluate(access.Target)?.Split('<')[0]
            : access.Target is MemberAccessExpressionSyntax { Name: "HitObject", Target: IdentifierExpressionSyntax { Name: "dx" } } ? "HitObject" : null;

        return type is not null && AsStruct(type) is null
            && HlslMethodSignatures.ReturnTypes.GetValueOrDefault(type) is { } methods
            ? methods.GetValueOrDefault(access.Name)
            : null;
    }
}
