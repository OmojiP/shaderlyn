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

/// <summary>演算子を、その演算子を使用できない型の値に使用している式を報告する (HL0501)。</summary>
/// <remarks>
/// 規則は DXC 1.10 と FXC 10.1 の実測に基づく。被演算子の型が不明な場合は報告しない。
/// FXC は、double の <c>%</c> と最小精度の符号付き整数の <c>/</c>・<c>%</c> を、エントリポイントから到達する関数の中の、値を使用する式でだけ誤りにする。
/// サンプラー・テクスチャ・バッファの値は、条件演算子で選ぶことはできるが、演算子の被演算子にも条件にもできない。構造体の被演算子は CF0406 が報告する。
/// </remarks>
internal sealed class OperandTypeAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>浮動小数の型の基底名。</summary>
    private static readonly FrozenSet<string> FloatingNames = new[]
    {
        "half", "float", "double", "min16float", "min10float", "float16_t", "float32_t", "float64_t", "fixed", "real",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>整数だけに使用できる演算子 (複合代入を含む)。</summary>
    private static readonly FrozenSet<string> IntegerOperators = new[]
    {
        "&", "|", "^", "<<", ">>", "&=", "|=", "^=", "<<=", ">>=",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>演算子を使用できないオブジェクトの型の基底名。</summary>
    /// <remarks>Cg のサンプラー (<c>sampler2D</c> など) は FXC の古いターゲットでの扱いを確認していないため含めない。</remarks>
    private static readonly FrozenSet<string> ObjectNames = new[]
    {
        "SamplerState", "SamplerComparisonState",
        "Texture1D", "Texture1DArray", "Texture2D", "Texture2DArray", "Texture2DMS", "Texture2DMSArray", "Texture3D", "TextureCube", "TextureCubeArray",
        "RWTexture1D", "RWTexture1DArray", "RWTexture2D", "RWTexture2DArray", "RWTexture3D",
        "Buffer", "RWBuffer", "ByteAddressBuffer", "RWByteAddressBuffer", "StructuredBuffer", "RWStructuredBuffer",
        "AppendStructuredBuffer", "ConsumeStructuredBuffer", "RaytracingAccelerationStructure",
        "ConstantBuffer", "TextureBuffer", "string", "__builtin_LinAlgMatrix",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>被演算子の型の分類。</summary>
    private enum OperandKind
    {
        /// <summary>型が不明。</summary>
        Unknown,

        /// <summary>接尾辞のない整数のリテラル (相手の型に合わせる)。</summary>
        LiteralInteger,

        /// <summary>接尾辞のない小数のリテラル。</summary>
        LiteralFloating,

        /// <summary>bool。</summary>
        Bool,

        /// <summary>最小精度の符号付き整数 (min16int・min12int)。</summary>
        MinPrecisionSigned,

        /// <summary>double。</summary>
        Double,

        /// <summary>double 以外の浮動小数。</summary>
        Floating,

        /// <summary>そのほかの整数。</summary>
        Integer,
    }

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.OperandTypeNotAvailable];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();
        FxcReachability fxc = new(compilation);

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not (BinaryExpressionSyntax or AssignmentExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or ConditionalExpressionSyntax)
                || program.Tree.Language is not HlslLanguageOptions language
                || !compilation.IsReportable(node))
            {
                continue;
            }

            ExpressionSyntax expression = (ExpressionSyntax)node;
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(expression);
            bool anyFxc = language.Dialects.Any(d => d.Compiler == HlslCompiler.Fxc);
            bool onlyFxc = !language.Dialects.IsDefaultOrEmpty && language.Dialects.All(d => d.Compiler == HlslCompiler.Fxc);

            OperandKind KindOf(ExpressionSyntax operand) => Classify(compilation, evaluator, operand, doubleLiterals: !anyFxc);

            (ShaderSyntaxToken Token, string Message)? found = null;

            if (DescribeObject(binder, evaluator, expression) is { } use)
            {
                // FXC は増減を受け付け、同じ型どうしの ==・!= はコンパイルする関数の中でだけ誤りにする。
                HlslCompilerSet compilers = HlslCompilerSets.Of(language);
                HlslCompilerSet rejecting = HlslCompilerSet.Dxc;

                if (!use.FxcAccepts && (!use.FxcCompiledOnly || fxc.IsCompiled(program, expression)))
                {
                    rejecting |= HlslCompilerSet.Fxc;
                }

                if ((rejecting & compilers) != HlslCompilerSet.None)
                {
                    found = (use.Token, use.Message + rejecting.Suffix(compilers));
                }
            }
            else if (Describe(expression, KindOf, anyFxc) is { } numeric
                     && !(numeric.CompiledOnly && onlyFxc && (!fxc.IsCompiled(program, expression) || IsDiscarded(expression))))
            {
                found = (numeric.Token, numeric.Message);
            }

            if (found is null
                || found.Value.Token.GetLocation() is not { } location
                || reported.Contains(location))
            {
                continue;
            }

            // 定義ごとに複製した文・関数の中なら、その複製の構成のときの誤りである。構成を添えて、複製をまたいで条件の和をとる。
            if (conditions.GetCopyCondition(expression) is not null)
            {
                string message = found.Value.Message;
                reported.AddConditional(
                    program,
                    expression,
                    SymbolCondition.Always,
                    HlslRuleDescriptors.OperandTypeNotAvailable,
                    location,
                    message,
                    when => [ConditionalReports.Describe(when) + message]);
                continue;
            }

            reported.Add(location);
            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.OperandTypeNotAvailable, location, found.Value.Message));
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>式 1 つについて、使用できない型の組であればその中身を返す。</summary>
    /// <param name="expression">演算子の式。</param>
    /// <param name="kindOf">被演算子の分類を求める関数。</param>
    /// <param name="anyFxc">FXC でもコンパイルするか。</param>
    /// <returns>報告する位置と文と、FXC がコンパイルされる式でだけ誤りにするものか。問題が無ければ <see langword="null"/>。</returns>
    private static (ShaderSyntaxToken Token, string Message, bool CompiledOnly)? Describe(
        ExpressionSyntax expression,
        Func<ExpressionSyntax, OperandKind> kindOf,
        bool anyFxc)
    {
        switch (expression)
        {
            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "~" } unary when IsFloating(kindOf(unary.Operand)):
                return (unary.OperatorToken, IntegerRequired("~"), false);
            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } unary when kindOf(unary.Operand) == OperandKind.Bool:
                return (unary.OperatorToken, BoolVariable(unary.OperatorToken.Text), false);
            case PostfixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } postfix when kindOf(postfix.Operand) == OperandKind.Bool:
                return (postfix.OperatorToken, BoolVariable(postfix.OperatorToken.Text), false);
            case BinaryExpressionSyntax binary:
                return DescribeBinary(binary.OperatorToken, kindOf(binary.Left), kindOf(binary.Right), assignment: false, anyFxc);
            case AssignmentExpressionSyntax assignment when assignment.OperatorToken.Text != "=":
                return DescribeBinary(assignment.OperatorToken, kindOf(assignment.Left), kindOf(assignment.Right), assignment: true, anyFxc);
            default:
                return null;
        }
    }

    /// <summary>2 項の演算子と複合代入を判定する。</summary>
    /// <param name="token">演算子。</param>
    /// <param name="left">左の被演算子の分類。</param>
    /// <param name="right">右の被演算子の分類。</param>
    /// <param name="assignment">複合代入か。</param>
    /// <param name="anyFxc">FXC でもコンパイルするか。</param>
    /// <returns>報告する位置と文と、FXC がコンパイルされる式でだけ誤りにするものか。問題が無ければ <see langword="null"/>。</returns>
    /// <remarks>
    /// bool の変数への <c>&amp;=</c>・<c>|=</c>・<c>^=</c> は、DXC は受け付けるが FXC は誤り (X3020) にする。
    /// 被演算子が浮動小数の場合は、bool の変数への複合代入でも「整数が必要」の誤りを優先する (DXC・FXC とも)。
    /// </remarks>
    private static (ShaderSyntaxToken Token, string Message, bool CompiledOnly)? DescribeBinary(
        ShaderSyntaxToken token,
        OperandKind left,
        OperandKind right,
        bool assignment,
        bool anyFxc)
    {
        string symbol = token.Text;
        string arithmetic = assignment ? symbol[..^1] : symbol;

        if (left == OperandKind.Unknown || right == OperandKind.Unknown)
        {
            return null;
        }

        if (IntegerOperators.Contains(symbol) && (IsFloating(left) || IsFloating(right)))
        {
            return (token, IntegerRequired(symbol), false);
        }

        if (assignment && left == OperandKind.Bool
            && (symbol is "+=" or "-=" or "*=" or "/=" or "%=" or "<<=" or ">>=" || (anyFxc && symbol is "&=" or "|=" or "^=")))
        {
            return (token, BoolVariable(symbol), false);
        }

        if (arithmetic == "%" && (left == OperandKind.Double || right == OperandKind.Double))
        {
            return (token, $"double の値に '{symbol}' は使用できません。float に変換してから計算してください。", true);
        }

        if (arithmetic is "/" or "%" && IsMinPrecisionSignedResult(left, right, assignment))
        {
            return (token, $"最小精度の符号付き整数 (min16int・min12int) の '{symbol}' は使用できません。int に変換してから計算してください。", true);
        }

        return null;
    }

    /// <summary>式 1 つについて、オブジェクトの値を演算子の被演算子か条件にしていればその中身を返す。</summary>
    /// <param name="binder">式の型を取得する仕組み。</param>
    /// <param name="evaluator">式の型の評価器。</param>
    /// <param name="expression">演算子の式。</param>
    /// <returns>報告する位置と文と、FXC が受け付けるか・コンパイルする関数の中でだけ誤りにするか。問題が無ければ <see langword="null"/>。</returns>
    /// <remarks>
    /// 右辺だけがオブジェクトの場合は、左辺の型が判明していて構造体でないときだけ報告する。左辺の構造体の演算子 (HLSL 2021) が使用されるかもしれない。
    /// ふつうの代入 (<c>=</c>) とカンマは、型が一致すれば使用できるため対象にしない。
    /// </remarks>
    private static (ShaderSyntaxToken Token, string Message, bool FxcAccepts, bool FxcCompiledOnly)? DescribeObject(
        ExpressionTypeBinder binder,
        ExpressionTypeEvaluator evaluator,
        ExpressionSyntax expression)
    {
        // 被演算子がオブジェクトの演算の式なら、その式の側で報告する。
        string? ObjectOf(ExpressionSyntax operand)
            => !IsOperation(operand) && evaluator.Evaluate(operand) is { } type && !binder.IsStructType(type) && ObjectNames.Contains(type.Split('<')[0].Trim()) ? type : null;

        bool KnownNonStruct(ExpressionSyntax operand)
            => evaluator.Evaluate(operand) is { } type && !binder.IsStructType(type);

        string Message(string type, ShaderSyntaxToken token)
            => $"{type} の値に演算子 '{token.Text}' は使用できません。演算子を使用できるのは数値型 (スカラー・ベクトル・行列) の値だけです。";

        (ShaderSyntaxToken Token, string Message, bool FxcAccepts, bool FxcCompiledOnly)? Binary(ShaderSyntaxToken token, ExpressionSyntax left, ExpressionSyntax right)
        {
            string? leftObject = ObjectOf(left);
            string? rightObject = leftObject is null && KnownNonStruct(left) ? ObjectOf(right) : null;

            if ((leftObject ?? rightObject) is not { } type)
            {
                return null;
            }

            // 文字列は、文字列どうしの比較にだけ使用できる。
            if (type == "string" && token.Text is "==" or "!=" && leftObject == ObjectOf(right))
            {
                return null;
            }

            // DXC は、線形代数の行列どうしの比較を受け付ける。
            if (type == "__builtin_LinAlgMatrix" && token.Text is "==" or "!=" && leftObject == ObjectOf(right))
            {
                return null;
            }

            bool sameTypeEquality = token.Text is "==" or "!=" && leftObject is not null && ObjectOf(right) == leftObject;
            return (token, Message(type, token), false, sameTypeEquality);
        }

        switch (expression)
        {
            case BinaryExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.CommaToken } binary:
                return Binary(binary.OperatorToken, binary.Left, binary.Right);
            case AssignmentExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.EqualsToken } assignment:
                return Binary(assignment.OperatorToken, assignment.Left, assignment.Right);
            case PrefixUnaryExpressionSyntax unary when ObjectOf(unary.Operand) is { } type:
                return (unary.OperatorToken, Message(type, unary.OperatorToken), unary.OperatorToken.Text is "++" or "--", false);
            case PostfixUnaryExpressionSyntax postfix when ObjectOf(postfix.Operand) is { } type:
                return (postfix.OperatorToken, Message(type, postfix.OperatorToken), true, false);
            case ConditionalExpressionSyntax conditional when ObjectOf(conditional.Condition) is { } type:
                return (conditional.QuestionToken, $"条件演算子 (?:) の条件に {type} の値は使用できません。条件には数値型の値を使用してください。", false, false);
            default:
                return null;
        }
    }

    /// <summary>括弧を除いた式が、代入 (<c>=</c>) とカンマ以外の演算子の式か。</summary>
    /// <param name="expression">式。</param>
    /// <returns>演算子の式なら <see langword="true"/>。</returns>
    private static bool IsOperation(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax { Expression: { } inner } => IsOperation(inner),
        BinaryExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.CommaToken } => true,
        AssignmentExpressionSyntax { OperatorToken.Kind: not ShaderSyntaxKind.EqualsToken } => true,
        PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax => true,
        _ => false,
    };

    /// <summary>計算の型が最小精度の符号付き整数になるか。</summary>
    /// <param name="left">左の被演算子の分類。</param>
    /// <param name="right">右の被演算子の分類。</param>
    /// <param name="assignment">複合代入か (計算の型は左の型)。</param>
    /// <returns>最小精度の符号付き整数で割るなら <see langword="true"/>。</returns>
    /// <remarks>bool と接尾辞のない整数のリテラルは相手の型に合わせ、int や min16uint と組むと計算の型はそちらになる。</remarks>
    private static bool IsMinPrecisionSignedResult(OperandKind left, OperandKind right, bool assignment)
    {
        static bool Follows(OperandKind kind) => kind is OperandKind.Bool or OperandKind.LiteralInteger or OperandKind.MinPrecisionSigned;

        return assignment
            ? left == OperandKind.MinPrecisionSigned && Follows(right)
            : Follows(left) && Follows(right) && (left == OperandKind.MinPrecisionSigned || right == OperandKind.MinPrecisionSigned);
    }

    /// <summary>被演算子の型を分類する。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="evaluator">式の型の評価器。</param>
    /// <param name="operand">被演算子。</param>
    /// <param name="doubleLiterals">接尾辞 <c>L</c> の小数のリテラルを double とするか (DXC。FXC は double にしない)。</param>
    /// <returns>分類。</returns>
    private static OperandKind Classify(ShaderCompilation compilation, ExpressionTypeEvaluator evaluator, ExpressionSyntax operand, bool doubleLiterals)
    {
        if (LiteralOf(operand) is { } literal)
        {
            bool floating = ShaderLiteral.GetKind(literal) == ShaderLiteralKind.Floating;

            switch (ShaderLiteral.GetSuffix(literal))
            {
                case "":
                    return floating ? OperandKind.LiteralFloating : OperandKind.LiteralInteger;
                case "l" or "L" when floating:
                    return doubleLiterals ? OperandKind.Double : OperandKind.Unknown;
            }
        }

        if (!compilation.TypeSystem.TryDescribeNumeric(evaluator.Evaluate(operand), out ShaderNumericShape shape))
        {
            return OperandKind.Unknown;
        }

        return shape.BaseName switch
        {
            "bool" => OperandKind.Bool,
            "min16int" or "min12int" => OperandKind.MinPrecisionSigned,
            "double" or "float64_t" => OperandKind.Double,
            { } name when FloatingNames.Contains(name) => OperandKind.Floating,
            _ => OperandKind.Integer,
        };
    }

    /// <summary>被演算子が数値のリテラルだけの式なら、そのトークンを返す。</summary>
    /// <param name="operand">被演算子。</param>
    /// <returns>リテラルのトークン。リテラルでない場合は <see langword="null"/>。</returns>
    private static ShaderSyntaxToken? LiteralOf(ExpressionSyntax operand) => operand switch
    {
        LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.NumericLiteralToken } literal => literal.Token,
        ParenthesizedExpressionSyntax { Expression: { } inner } => LiteralOf(inner),
        PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken } unary => LiteralOf(unary.Operand),
        _ => null,
    };

    /// <summary>2 項の演算の値を使用せずに捨てているか (式だけの文)。複合代入は値を書き込むので捨てない。</summary>
    /// <param name="expression">式。</param>
    /// <returns>捨てているなら <see langword="true"/>。</returns>
    private static bool IsDiscarded(ExpressionSyntax expression)
    {
        if (expression is not BinaryExpressionSyntax)
        {
            return false;
        }

        ShaderSyntaxNode current = expression;

        while (current.Parent is ParenthesizedExpressionSyntax parent)
        {
            current = parent;
        }

        return current.Parent is ExpressionStatementSyntax;
    }

    private static bool IsFloating(OperandKind kind) => kind is OperandKind.Floating or OperandKind.Double or OperandKind.LiteralFloating;

    private static string IntegerRequired(string symbol)
        => $"'{symbol}' は整数と bool の値にだけ使用できます。浮動小数の値には使用できません。";

    private static string BoolVariable(string symbol)
        => $"bool の変数に '{symbol}' は使用できません。";
}
