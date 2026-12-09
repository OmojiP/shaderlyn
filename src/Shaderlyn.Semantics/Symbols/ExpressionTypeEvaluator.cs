using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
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

/// <summary>式の型を、確実に分かる場合にだけ求める。</summary>
/// <remarks>
/// <para>
/// これは型検査器ではない。
/// 分からないときは <see langword="null"/> を返す。
/// 呼び出し側は「型が違う」ことを根拠に診断を出すため、
/// 推測で型を返すと、正しく書かれたコードを誤りとして指摘することになる。
/// </para>
/// <para>
/// 扱わないのは、規則そのものが決まらないものだけである。
/// 実引数の型による多重定義の選択は、暗黙の型変換の優先順位が要る。
/// 踏み込むのは「完全に一致する候補」と「成分を切り捨てる候補は、どの引数でも劣らない候補に負ける」の 2 つだけである。
/// <c>half</c> と <c>float</c> と <c>real</c> の間の順位は決まらないので扱わない。
/// </para>
/// <para>
/// 多重定義は引数の個数で絞り、残った候補がすべて同じ型を返すときに答える。
/// 行列の添字は行を表すベクトル、<c>asfloat</c> は形を変えず基底型だけを差し替える。
/// どちらも規則が書けるので扱う。
/// </para>
/// <para>
/// 扱わないことによる損失は「指摘が出ない」だけであり、方向として安全な側である。
/// ただし報告しない範囲は測って狭める。表に無い組み込み関数は 0 件まで減らした
/// (<see cref="HlslIntrinsics"/>)。
/// </para>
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

    // 構造体の名前から、そのメソッドと多重定義した演算子 (Get / operator+) の宣言への対応 (HLSL 2021)。継承した基底のものを含む。
    internal FrozenDictionary<string, FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>> StructFunctions { get; init; }
        = FrozenDictionary<string, FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>>.Empty;

    // template の構造体の名前から、型引数の名前への対応 (HLSL 2021)。
    // フィールドやメソッドの型が型引数そのもの (T v;) なら、受け手の型引数 (Box<float4> b の float4) で置き換える。置き換えられなければ分からない型にする。
    internal FrozenDictionary<string, ImmutableArray<string>> TemplateStructs { get; init; }
        = FrozenDictionary<string, ImmutableArray<string>>.Empty;

    // enum の名前から、その型への対応 (HLSL 2021)。
    // Mode::A は Mode、スコープの無い enum の列挙子 (P0) はその enum の型になる。
    internal FrozenDictionary<string, EnumInfo> Enums { get; init; } = FrozenDictionary<string, EnumInfo>.Empty;

    // スコープの無い enum の列挙子の名前から、enum の名前への対応。2 つの enum にある名前は載せない。
    private FrozenDictionary<string, string> UnscopedEnumerators
        => _unscopedEnumerators ??= Enums.Values
            .Where(e => !e.MembersNeedQualification)
            .SelectMany(e => e.Members.Select(m => (Member: m, Enum: e.Name)))
            .GroupBy(p => p.Member, StringComparer.Ordinal)
            .Where(g => g.Count() == 1)
            .ToFrozenDictionary(g => g.Key, g => g.First().Enum, StringComparer.Ordinal);

    private FrozenDictionary<string, string>? _unscopedEnumerators;

    // 式を囲むメソッドを持つ構造体の名前 (this の型)。メソッドの中でなければ null。
    internal string? ThisType { get; init; }

    // 分からない型として扱う型名。式を囲む template の型引数 (T) である (HLSL 2021)。
    // 型引数が何に置き換わるかは使う側で決まるので、その型だと答えると別の型の値について判断することになる。
    internal FrozenSet<string> UnknownTypeNames { get; init; } = FrozenSet<string>.Empty;

    // template の関数の名前から、その名前を持つ関数 (template でないものを含む) の戻り値の決まり方への対応 (HLSL 2021)。
    internal FrozenDictionary<string, ImmutableArray<TemplateFunctionCandidate>> TemplateFunctions { get; init; }
        = FrozenDictionary<string, ImmutableArray<TemplateFunctionCandidate>>.Empty;

    /// <summary>式の型名を求める。</summary>
    /// <returns>型名。判定できない場合は <see langword="null"/>。</returns>
    public string? Evaluate(ExpressionSyntax? expression)
    {
        string? type = EvaluateCore(expression);
        return type is not null && UnknownTypeNames.Contains(type) ? null : type;
    }

    // 式の型名を求める。型引数による絞り込みの前の値。
    // 型名。判定できない場合は null。
    private string? EvaluateCore(ExpressionSyntax? expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => Evaluate(parenthesized.Expression),

        // 変換先が書かれている。パーサーが優先順位を解決済みなので、
        // (half)x * y の型を half と誤って主張することはない。
        CastExpressionSyntax cast => cast.Type.Name,

        LiteralExpressionSyntax literal => TypeSystem.GetLiteralTypeName(literal.Token),
        InvocationExpressionSyntax invocation => EvaluateInvocation(invocation),
        IdentifierExpressionSyntax identifier => EvaluateIdentifier(identifier),
        MemberAccessExpressionSyntax member => EvaluateSwizzle(member),
        ElementAccessExpressionSyntax element => EvaluateElementAccess(element),
        BinaryExpressionSyntax binary => EvaluateBinary(binary),
        ConditionalExpressionSyntax conditional => Combine(conditional.WhenTrue, conditional.WhenFalse),

        // 代入の値は、代入した後の代入先である。a = b = 0 の b = 0 は b の型になる。
        AssignmentExpressionSyntax assignment => Evaluate(assignment.Left),

        // 符号の反転は型を変えない。
        PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken }
            unary => Evaluate(unary.Operand),

        // 論理否定は成分ごとに bool を返す。
        PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.ExclamationToken }
            negation => ToBool(Evaluate(negation.Operand)),

        _ => null,
    };

    // 呼び出しの形をした式の型を求める。
    // invocation は対象の呼び出し。
    // 型名。判定できない場合は null。
    // 見る順序は、コンストラクタ、利用者が宣言した関数、組み込み関数である。
    // 宣言が組み込み関数より先でなければならない。利用者が saturate のような名前で自分の関数を定義することはありえる。表を先に見ると、書かれている宣言を無視して誤った型を主張することになる。
    private string? EvaluateInvocation(InvocationExpressionSyntax invocation)
    {
        if (invocation.TargetName is { } templateName
            && TemplateFunctions.TryGetValue(templateName, out ImmutableArray<TemplateFunctionCandidate> candidates))
        {
            return EvaluateTemplateCall(candidates, invocation);
        }

        // ほかの型引数を書いた呼び出し (buffer.Load<float4>(i)) の型は主張しない。
        if (invocation.HasTypeArguments)
        {
            return null;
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
                && AsStruct(Evaluate(access.Target)) is { } receiver)
            {
                return EvaluateStructCall(receiver, access.Name, count, access.Target);
            }

            // 配列とベクトルの長さ (a.length()、GLSL)。
            if (TypeSystem.HasLengthMethod && access.Name == "length" && count == 0)
            {
                return "int";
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

        ImmutableArray<ExpressionSyntax> arguments = [.. invocation.ArgumentExpressions];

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

    // template の関数の呼び出しの型を求める。
    // candidates は同じ名前の関数すべての、戻り値の決まり方。
    // invocation は呼び出し。
    // 当てはまりうる候補のどれでも同じ型になるならその型。それ以外は null。
    // 戻り値が型引数そのもの (T Twice(T x)) なら、書いた型引数 (Twice<float4> の float4) か、実引数から推論した型 (Twice(p) の p の型) に置き換える (TemplateDeduction)。
    // 引数の個数が合わない候補と、推論で型が食い違う候補は外す。型引数を書いた呼び出しでは template でない関数も外す。残りは実引数の型の変換で選ぶことになるので、残ったすべての候補が同じ型になるときだけ答える。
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

    // オーバーロードの中から戻り値の型を決める。
    // signatures は同じ名前で宣言されている形。
    // 型名。決まらない場合は null。
    // まず個数で絞り、残った候補がすべて同じ型を返す場合に答える。どれが選ばれるかを決めなくても、戻り値の型は確定しているためである。
    // 候補が割れていれば、実引数の型が仮引数の型とすべて一致する候補がちょうど 1 つのときに答える。完全に一致する候補は、どんな暗黙の型変換の優先順位のもとでも選ばれる。
    // Unity のヘッダは Max3 や LinearToSRGB を型ごとに多重定義している。
    // 完全に一致する候補が無ければ、成分を切り捨てる候補を除いて答える (ResolveWithoutTruncation)。それ以外の変換どうしの順位には踏み込まない。
    private string? ResolveReturnType(ImmutableArray<FunctionSignature> signatures, ImmutableArray<ExpressionSyntax> arguments)
    {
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

    // 実引数の型が仮引数の型とすべて一致する候補の戻り値の型を求める。
    // signatures は同じ名前で宣言されている形。
    // 一致する候補がちょうど 1 つならその戻り値の型。それ以外は null。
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
        List<(string ReturnType, int[] Ranks)> viable = [];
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

            ImmutableArray<ParameterSyntax> parameters = [.. declaration.ParameterList];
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
                    switch (RankConversions(parameters, argumentTypes))
                    {
                        case null:
                            rankable = false;
                            break;
                        case { Length: 0 }:
                            break;
                        case int[] ranks:
                            viable.Add((signature.ReturnType, ranks));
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

        return match ?? (rankable ? ResolveWithoutTruncation(viable) : null);
    }

    // 変換の順位。小さいほど良い。
    private const int RankIdentical = 0;

    // 形は同じで基底型だけが変わる (half4 から float4)。
    private const int RankBaseConversion = 1;

    // スカラーを全成分へ複製する。
    private const int RankSplat = 2;

    // 成分を切り捨てる。
    private const int RankTruncation = 3;

    // 候補の仮引数へ実引数を渡すときの、引数ごとの変換の順位を求める。
    // parameters は候補の仮引数。
    // argumentTypes は実引数の型。
    // 引数ごとの順位。渡せない候補は空の配列。数値型でない引数や配列の仮引数があって順位を決められなければ null。
    private int[]? RankConversions(ImmutableArray<ParameterSyntax> parameters, string?[] argumentTypes)
    {
        int[] ranks = new int[argumentTypes.Length];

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

            ranks[i] = sameShape
                ? (string.Equals(argument.BaseName, target.BaseName, StringComparison.Ordinal) ? RankIdentical : RankBaseConversion)
                : argument.Kind == ShaderNumericKind.Scalar ? RankSplat : RankTruncation;
        }

        return ranks;
    }

    // 完全に一致する候補が無いとき、成分を切り捨てる候補を除いて戻り値の型を決める。
    // viable は渡せる候補の戻り値の型と、引数ごとの変換の順位。
    // 残った候補がすべて同じ型を返すならその型。それ以外は null。
    // 切り捨ては最も悪い変換である。 コンパイラは警告 (fxc の X3206) を出してまで通す。
    // SRP の LinearToSRGB は real から real4 まで多重定義してあり、D3D11 では real は float になる。
    // half4 を渡すと完全に一致する候補は無いが、float4 の候補は基底型を変えるだけで済み、ほかの候補は成分を切り捨てる。
    // 除くのは、どの引数でも劣らない候補がほかにある場合だけにする。ある引数では切り捨てるが別の引数では良い候補は、順位の付け方によって選ばれうる。
    // 変換の間の細かな順位 (基底型の変換と複製のどちらが良いか) には踏み込まない。
    private static string? ResolveWithoutTruncation(List<(string ReturnType, int[] Ranks)> viable)
    {
        if (viable.Count == 0)
        {
            return null;
        }

        string? resolved = null;

        foreach ((string returnType, int[] ranks) in viable)
        {
            bool dominated = ranks.Contains(RankTruncation)
                             && viable.Any(other => !other.Ranks.Contains(RankTruncation)
                                                    && other.Ranks.Zip(ranks).All(pair => pair.First <= pair.Second));

            if (dominated)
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

    // テクスチャのメソッドの結果の型を求める。
    // access は呼び出しの対象となっているメンバーアクセス。
    // 型名。判定できない場合は null。
    // Texture2D<float4> のようにテンプレート引数が書かれていればその型、書かれていなければ float4 を返す。これは HLSL の既定である。
    // 比較つきのサンプリング (SampleCmp 系) は、比較の結果を返すのでスカラーになる。
    private string? EvaluateTextureMethod(MemberAccessExpressionSyntax access)
    {
        if (access.Target is not IdentifierExpressionSyntax identifier
            || _resolve(identifier) is not { } texture
            || !TypeSystem.Classify(texture.TypeName).IsTexture())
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

    // 組み込み関数の結果の型を求める。
    // name は関数の名前。
    // 型名。判定できない場合は null。
    // 引数を揃えた型を先に求める。lerp(half3, half3, half) はスカラーが各成分へ配られるため half3 になる。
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

    // 名前の型を求める。
    // identifier は調べる識別子。
    // 型名。判定できない場合は null。
    // 配列そのものは型を持たないものとして扱う。values は float4 ではなく float4 の配列である。
    // true と false は予約語であり、名前として宣言されることはない。構文の上では識別子として現れるため、ここで bool と答えないとbool のリテラルだけが型の分からない式になる。
    // 宣言を先に見るのは、万一同じ名前の宣言があってもそちらを優先するためである。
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

    // 添字アクセスの結果の型を求める。
    // element は対象の添字アクセス。
    // 型名。判定できない場合は null。
    // 配列なら要素の型、行列なら行を表すベクトル、ベクトルならスカラーになる。m[0][1] のように重ねた場合も、内側から順に解けば同じ規則で辿れる。
    // バッファの添字はテンプレート引数の型を返すが、別の規則が要るため主張しない。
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
        if (element.Target is IdentifierExpressionSyntax identifier
            && _resolve(identifier) is { IsArray: false } resolved)
        {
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
            ShaderNumericKind.Matrix => TypeSystem.ComposeNumeric(shape.BaseName, shape.Columns),
            ShaderNumericKind.Vector => shape.BaseName,
            _ => null,
        };
    }

    // 名前の宣言の型を引く。宣言が見つからなければ、組み込み変数 (GLSL の gl_FragCoord など) を引く。
    // identifier は名前。
    // 型。分からなければ null。
    private ResolvedTypeName? Resolve(IdentifierExpressionSyntax identifier)
        => _resolve(identifier) ?? TypeSystem.GetBuiltinVariable(identifier.Name);

    // 添字の起点が配列なら、その宣言の型を求める。
    // root は添字を重ねた式の、いちばん内側の対象。
    // 配列の宣言の型。配列でないか分からなければ null。
    // 名前 (a[i]) と、構造体の配列のフィールド (data.v[i]) を扱う。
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

    // スウィズルの結果の型を求める。
    // member は対象のメンバーアクセス。
    // 型名。判定できない場合は null。
    // 構文上は構造体のメンバー参照と区別が付かない。対象が数値型で、かつ名前が成分名だけでできている場合にのみスウィズルとみなす。数値型でなければ、構造体のフィールドとして型を引く。
    private string? EvaluateSwizzle(MemberAccessExpressionSyntax member)
    {
        // enum の列挙子 (Mode::A) は、その enum の型である (HLSL 2021)。Slang は Mode.A とも書ける (Mode が変数の名前でなければ)。
        if (member.DotToken.Kind == ShaderSyntaxKind.ColonColonToken
            || (TypeSystem is SlangTypeSystem
                && member.Target is IdentifierExpressionSyntax enumTarget
                && Enums.ContainsKey(enumTarget.Name)
                && _resolve(enumTarget) is null))
        {
            return member.Target is IdentifierExpressionSyntax { Name: var enumName }
                   && Enums.TryGetValue(enumName, out EnumInfo? enumeration)
                   && enumeration.Members.Contains(member.Name)
                ? enumName
                : null;
        }

        string? targetType = Evaluate(member.Target);

        if (!TypeSystem.TryDescribeNumeric(targetType, out ShaderNumericShape shape))
        {
            // 数値型でなければ、構造体のフィールドとして引く。配列のフィールドそのものは型を持たない。
            // template の構造体のフィールドは、受け手の型引数で置き換える。
            return targetType is not null
                   && _structFields.TryGetValue(targetType, out FrozenDictionary<string, ResolvedTypeName>? fields)
                   && fields.TryGetValue(member.Name, out ResolvedTypeName field)
                   && !field.IsArray
                ? Specialize(targetType, field.TypeName, member.Target)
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

    // 行列のスウィズルの結果の型を求める。
    // shape は対象の行列の形。
    // name はメンバー名。
    // 型名。判定できない場合は null。
    // 行列には 2 通りの成分の書き方がある。_m00 形式は 0 始まり、_11 形式は 1 始まりで、混ぜて書くことはできない。どちらも取り出した個数がそのまま結果の成分数になる。
    // 範囲を超える添字は成立しない。構造体のフィールドか、誤ったコードである。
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

    // 成分名が何番目の成分を指すかを返す。
    // component は成分名の文字。
    // 0 始まりの位置。成分名でなければ -1。
    // 成分名の組 (ShaderTypeSystem.ComponentNameSets) のどれかの中での位置である。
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

    // 二項演算の結果の型を求める。
    // binary は対象の演算。
    // 型名。判定できない場合は null。
    // 代入は左辺の型になるが、実引数の位置に代入を書くコードは検査の対象として想定していない。
    // 左辺が演算子を多重定義した構造体なら、その演算子の戻り値の型になる (HLSL 2021)。演算子は構造体の中でしか定義できないので、多重定義が効くのは左辺が構造体のときだけである。
    // 両辺は 1 回ずつ評価し、型を組み込みの演算に渡す。
    // 構造体の演算子を調べたあとに組み込みの演算で左辺をもう一度評価すると、二項演算の連なり ((1 << 0) | (1 << 1) | ...) で、評価の回数が連なりの深さに対して指数的に増える。
    private string? EvaluateBinary(BinaryExpressionSyntax binary)
    {
        string? left = Evaluate(binary.Left);

        if (StructFunctions.Count > 0 && AsStruct(left) is { } structName)
        {
            return EvaluateStructCall(structName, "operator" + binary.OperatorToken.Text, argumentCount: 1, binary.Left);
        }

        return EvaluateBuiltInBinary(binary.OperatorToken.Kind, left, Evaluate(binary.Right));
    }

    // 型名が、メソッドか演算子を持つ構造体ならその名前を返す。
    // 構造体の名前 (typedef の別名は元の名前)。当てはまらなければ null。
    private string? AsStruct(string? typeName)
        => typeName is not null
           && TypeAliases.GetValueOrDefault(typeName, typeName) is { } name
           && StructFunctions.ContainsKey(name)
            ? name
            : null;

    // 構造体のメソッドか演算子を呼んだ結果の型を求める (HLSL 2021)。
    // structName は構造体の名前。
    // functionName は関数の名前 (Get / operator+)。
    // argumentCount は渡している引数の個数。
    // receiver は呼び出しの受け手の式。template の構造体なら、その型引数で戻り値を置き換える。
    // 個数の合う宣言がすべて同じ型を返すならその型。それ以外は null。
    // 実引数の型による多重定義の選択はしない。template のメソッドは、型引数で戻り値が変わりうるので答えない。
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
                || (result is not null && result != overload.ReturnType.Name))
            {
                return null;
            }

            result = overload.ReturnType.Name;
        }

        return result is null ? null : Specialize(structName, TypeAliases.GetValueOrDefault(result, result), receiver);
    }

    // template の構造体のメンバーの型を、受け手の型引数で置き換える (HLSL 2021)。
    // structName は構造体の名前。
    // type は宣言に書かれたメンバーの型。
    // receiver は受け手の式。
    // template の構造体でなければ type。型引数そのものなら置き換えた型。置き換えられなければ null。
    // 受け手が名前 (b) で、その宣言の型引数が 1 つの名前 (Box<float4>) のときだけ置き換える。
    // 型引数を含む別の形 (vector<T, 3>) は、書かれた名前 (vector) のままで、数値型とは見なされない。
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

    // 組み込みの二項演算の結果の型を求める。
    // kind は演算子の種類。
    // left は左辺の型名。
    // right は右辺の型名。
    // 型名。判定できない場合は null。
    private string? EvaluateBuiltInBinary(ShaderSyntaxKind kind, string? left, string? right) => kind switch
    {
        ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken
            or ShaderSyntaxKind.SlashToken or ShaderSyntaxKind.PercentToken => Combine(left, right),

        ShaderSyntaxKind.AsteriskToken => EvaluateMultiplication(left, right),

        ShaderSyntaxKind.EqualsEqualsToken or ShaderSyntaxKind.ExclamationEqualsToken
            => TypeSystem.EqualityComparesWholeValues ? "bool" : ToBool(Combine(left, right)),

        ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken
            or ShaderSyntaxKind.LessThanEqualsToken or ShaderSyntaxKind.GreaterThanEqualsToken
            or ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken or ShaderSyntaxKind.CaretCaretToken
            => TypeSystem.ComparesWholeValues ? "bool" : ToBool(Combine(left, right)),

        // ビット演算は整数どうしに限る。型の揃え方は算術と同じである。
        ShaderSyntaxKind.AmpersandToken or ShaderSyntaxKind.BarToken or ShaderSyntaxKind.CaretToken
            => IsInteger(left) && IsInteger(right) ? Combine(left, right) : null,

        // シフトの結果は左辺の基本型になる。成分数は揃える (1 << uint3(...) は int3)。
        ShaderSyntaxKind.LessThanLessThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken
            => EvaluateShift(left, right),

        _ => null,
    };

    // シフトの結果の型を求める。
    // left は左辺の型名。
    // right は右辺の型名。
    // 両辺が整数型なら、左辺の基本型で成分数を揃えた型。それ以外は null。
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

    // 整数の基本型を持つ数値型かを判定する。
    // 整数型なら true。
    private bool IsInteger(string? typeName)
        => TypeSystem.TryDescribeNumeric(typeName, out ShaderNumericShape shape)
           && shape.BaseName is "int" or "uint" or "dword" or "int16_t" or "uint16_t" or "int32_t" or "uint32_t"
               or "int64_t" or "uint64_t" or "min16int" or "min16uint" or "min12int";

    // 比較の結果の型を、成分数を保ったまま bool にする。
    // operandType は揃えた被演算子の型。
    // 型名。判定できない場合は null。
    // HLSL の比較は成分ごとに行われる。float4 > float4 は bool4 である。スカラーどうしの比較だけが bool になる。
    private string? ToBool(string? operandType)
        => TypeSystem.TryDecomposeNumeric(operandType, out _, out int components)
            ? TypeSystem.ComposeNumeric("bool", components)
            : null;

    // 2 つの式の型を突き合わせ、揃えた結果の型を求める。
    // left は一方の式。
    // right はもう一方の式。
    // 型名。判定できない場合は null。
    private string? Combine(ExpressionSyntax left, ExpressionSyntax right)
        => Combine(Evaluate(left), Evaluate(right));

    // 2 つの型を突き合わせ、揃えた結果の型を求める。
    // left は一方の型名。
    // right はもう一方の型名。
    // 型名。判定できない場合は null。
    // 基底型は順位の高いほうへ揃う。half * float は float である。順位の決まらない基底型 (real / fixed / min16float 系) が相手と違う型で混ざった場合は何も主張しない。
    // 成分数は、片方がスカラーならもう片方に揃う。スカラーが各成分へ配られるためである。成分数が食い違う組み合わせは成立しないので、その場合も主張しない。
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

    // * の結果の型を求める。
    // left は左辺の型名。
    // right は右辺の型名。
    // 型名。判定できない場合は null。
    // HLSL は成分ごとの積である。GLSL は、行列とベクトルか行列どうしなら行列の積になる。
    // 行列の形の持ち方 (ShaderTypeSystem.MultipliesMatricesAlgebraically) から、GLSL の a * b は mul(b, a) と同じ形になる。
    private string? EvaluateMultiplication(string? left, string? right)
    {
        if (!TypeSystem.MultipliesMatricesAlgebraically)
        {
            return Combine(left, right);
        }

        return TypeSystem.TryDescribeNumeric(left, out ShaderNumericShape a)
               && TypeSystem.TryDescribeNumeric(right, out ShaderNumericShape b)
               && (a.Kind, b.Kind) is (ShaderNumericKind.Matrix, ShaderNumericKind.Matrix or ShaderNumericKind.Vector)
                   or (ShaderNumericKind.Vector, ShaderNumericKind.Matrix)
            ? MultiplyMatrices(right, left)
            : Combine(left, right);
    }

    // 行列の積 (HLSL の mul) の結果の型を求める。
    // left は左の型名。
    // right は右の型名。
    // 型名。判定できない場合は null。
    // mul は成分ごとの演算ではなく行列の積である。左の列数と右の行数が一致していなければ成立しない。ベクトルは文脈によって行ベクトルにも列ベクトルにもなるため、一致する向きがあればそちらで解釈する。
    // スカラーが混ざる場合は成分ごとの積になり、相手の形がそのまま結果になる。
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

    // 引数と同じ形で、基底型だけが決まっている関数の型を求める。
    // baseName は結果の基底型。
    // 型名。判定できない場合は null。
    // asfloat はビットの並びをそのまま別の型として読み直す。sign や f32tof16 は値も変わるが、形が変わらない点は同じである。どちらも基底型だけを差し替えればよい。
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

    // 行列を転置した型を求める。
    // 型名。判定できない場合は null。
    private string? EvaluateTranspose(ImmutableArray<ExpressionSyntax> arguments)
        => arguments.Length == 1
           && TypeSystem.TryDescribeNumeric(Evaluate(arguments[0]), out ShaderNumericShape shape)
           && shape.Kind == ShaderNumericKind.Matrix
            ? TypeSystem.Compose(shape with { Rows = shape.Columns, Columns = shape.Rows })
            : null;

    // 行列式の型を求める。
    // 型名。判定できない場合は null。
    // 行列式はスカラーである。基底型は元の行列と同じ。
    private string? EvaluateDeterminant(ImmutableArray<ExpressionSyntax> arguments)
        => arguments.Length == 1
           && TypeSystem.TryDescribeNumeric(Evaluate(arguments[0]), out ShaderNumericShape shape)
           && shape.Kind == ShaderNumericKind.Matrix
            ? shape.BaseName
            : null;
}
