using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>書き込めない先への書き込み 1 つ。</summary>
/// <param name="Message">報告する文。</param>
/// <param name="Rejecting">誤りにするコンパイラ。</param>
/// <param name="IsValue">変数でない値 (演算や呼び出しの結果) への書き込みか。</param>
internal readonly record struct HlslWriteProblem(string Message, HlslCompilerSet Rejecting, bool IsValue = false);

/// <summary>HLSL の式が、書き込める先かを判定する。</summary>
/// <remarks>規則は DXC 1.10 と FXC 10.1 の実測に基づく。指すものや型を特定できない式は、書き込めるものとして扱う。</remarks>
internal sealed class HlslWriteTarget(ShaderCompilation compilation, AnalyzedProgram program)
{
    /// <summary>添字で要素を読み取ることだけができる資源の型。</summary>
    private static readonly FrozenSet<string> ReadOnlyIndexables = new[]
    {
        "Buffer", "StructuredBuffer", "Texture1D", "Texture1DArray", "Texture2D", "Texture2DArray", "Texture2DMS", "Texture2DMSArray", "Texture3D",
        "InputPatch", "OutputPatch",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>関数の外の変数そのものへの代入を、FXC が X3025 にすることを確認したオブジェクトの型。DXC は、使用した場合にだけ別の誤りにする。</summary>
    private static readonly FrozenSet<string> AssignableObjects = new[]
    {
        "SamplerState", "SamplerComparisonState", "Texture1D", "Texture1DArray", "Texture2D", "Texture2DArray", "Texture3D", "TextureCube", "TextureCubeArray",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>関数の外の変数への書き込みを誤りにするコンパイラ。</summary>
    /// <remarks>互換モード (<c>/Gec</c>、<c>D3DCOMPILE_ENABLE_BACKWARDS_COMPATIBILITY</c>) では、DXC と FXC のどちらも受け付ける。Unity は FXC だけを互換モードで使用する。</remarks>
    private readonly HlslCompilerSet _rejectingGlobals = compilation.Environment is HlslEnvironment environment
        ? environment.Options.BackwardsCompatibility ? HlslCompilerSet.None : HlslCompilerSet.Both
        : HlslCompilerSet.Dxc;

    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);

    /// <summary>書き込む先を判定する。</summary>
    /// <param name="target">書き込む先の式。</param>
    /// <param name="operand">複合代入の右辺。複合代入でない場合は <see langword="null"/>。</param>
    /// <returns>書き込めない場合はその内容。書き込めるか判定できない場合は <see langword="null"/>。</returns>
    public HlslWriteProblem? Describe(ExpressionSyntax target, ExpressionSyntax? operand)
    {
        ExpressionTypeEvaluator evaluator = _binder.GetEvaluatorFor(target);
        ExpressionSyntax expression = Strip(target);
        bool hasMember = false;
        bool hasElement = false;
        bool swizzlesRow = false;
        bool swizzlesScalar = false;
        ExpressionSyntax? outer = null;

        while (true)
        {
            switch (expression)
            {
                case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member:
                {
                    ExpressionSyntax inner = Strip(member.Target);

                    if (Numeric(evaluator, inner) is { } shape)
                    {
                        swizzlesScalar |= shape.Kind == ShaderNumericKind.Scalar;

                        if (HasDuplicateComponents(member.Name, shape))
                        {
                            return new HlslWriteProblem($"スウィズル '.{member.Name}' は同じ成分を 2 回以上含むため、書き込めません。成分を重複せずに指定してください。", HlslCompilerSet.Both);
                        }

                        swizzlesRow |= inner is ElementAccessExpressionSyntax row && Numeric(evaluator, Strip(row.Target)) is { Kind: ShaderNumericKind.Matrix };
                    }

                    // HLSL 202x の mutable のフィールドには、const の値を通しても書き込める。
                    if (StructTypeOf(evaluator, inner) is { } owner && _binder.TryGetStructField(owner, member.Name, out VariableDeclaratorSyntax? field, out _)
                        && field.Parent is VariableDeclarationSyntax fields && fields.HasModifier("mutable"))
                    {
                        return null;
                    }

                    hasMember = true;
                    outer = expression;
                    expression = inner;
                    continue;
                }

                case ElementAccessExpressionSyntax element:
                {
                    ExpressionSyntax inner = Strip(element.Target);

                    if (DescribeConstantRecord(inner) is { } constant)
                    {
                        return swizzlesScalar ? null : constant;
                    }

                    if (IsReadOnlyRecord(inner))
                    {
                        return DescribeRecord();
                    }

                    if (evaluator.Evaluate(inner) is { } type)
                    {
                        string name = type.Split('<')[0].Trim();

                        if (ReadOnlyIndexables.Contains(name))
                        {
                            // DXC は、取り出したベクトルや行列をさらに添字で参照した書き込みを、使用された場合にだけ別の誤りにする。
                            bool nested = swizzlesRow || (outer is ElementAccessExpressionSyntax && Numeric(evaluator, expression) is not null);
                            return new HlslWriteProblem(
                                $"{name} の要素は読み取り専用のため、書き込めません。",
                                nested ? HlslCompilerSet.Fxc : HlslCompilerSet.Both);
                        }

                        // 数値の型のほかは、書き込みのできる資源か、operator[] を持つ構造体である。
                        if (Numeric(evaluator, inner) is null)
                        {
                            return null;
                        }
                    }
                    else if (inner is ElementAccessExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "mips" or "sample" } view }
                             && evaluator.Evaluate(Strip(view.Target)) is { } viewed
                             && ReadOnlyIndexables.Contains(viewed.Split('<')[0].Trim()))
                    {
                        return new HlslWriteProblem($"{viewed.Split('<')[0].Trim()} の要素は読み取り専用のため、書き込めません。", HlslCompilerSet.Both);
                    }
                    else if (!IsArray(evaluator, inner))
                    {
                        return null;
                    }

                    hasElement = true;
                    outer = expression;
                    expression = inner;
                    continue;
                }

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Get" } record } when DescribeConstantRecord(Strip(record.Target)) is { } constant:
                    return swizzlesScalar ? null : constant;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Get" } record } when IsReadOnlyRecord(Strip(record.Target)):
                    return DescribeRecord();

                case IdentifierExpressionSyntax identifier:
                    return DescribeVariable(identifier, operand, swizzlesRow);

                default:
                    return DescribeValue(evaluator, expression, hasMember, hasElement, outer);
            }
        }

        // DXC は、スカラーのスウィズルを通した書き込みを受け付ける。
        HlslWriteProblem? DescribeRecord()
            => swizzlesScalar ? null : new HlslWriteProblem("ノードの入力のレコードは読み取り専用のため、書き込めません。RW で始まる型の入力 (RWDispatchNodeInputRecord など) を使用してください。", HlslCompilerSet.Dxc);
    }

    /// <summary><c>const</c> を付けた、書き込みのできるノードのレコードを経由する書き込みの内容。DXC は、<c>const</c> の変数から読み取り専用のレコードを取得する。</summary>
    private HlslWriteProblem? DescribeConstantRecord(ExpressionSyntax expression)
        => expression is IdentifierExpressionSyntax identifier
           && _binder.ResolveName(identifier).Candidates is [{ Type: { IsArray: false } type, Declarator: { } declarator }]
           && IsConst(declarator)
           && HlslNodeObjects.Find(type.TypeName) is { IsReadOnly: false }
           && !expression.Ancestors().OfType<TemplateDeclarationSyntax>().Any()
            ? new HlslWriteProblem($"'{identifier.Name}' は const で宣言しているため、レコードに書き込めません。const を付けずに宣言してください。", HlslCompilerSet.Dxc)
            : null;

    /// <summary>ワークグラフのノードの、読み取り専用のレコードの型か。</summary>
    private bool IsReadOnlyRecord(ExpressionSyntax expression)
        => expression is IdentifierExpressionSyntax identifier
           && _binder.ResolveName(identifier).Candidates is [{ Type: { IsArray: false } type }]
           && HlslNodeObjects.Find(type.TypeName) is { IsReadOnly: true }
           && !expression.Ancestors().OfType<TemplateDeclarationSyntax>().Any();

    /// <summary>変数を元にする書き込みを判定する。</summary>
    /// <param name="identifier">元の変数の名前。</param>
    /// <param name="operand">複合代入の右辺。</param>
    /// <param name="swizzlesRow">行列の行のスウィズルを経由するか。DXC は、この形の const の変数への書き込みを受け付ける。</param>
    /// <returns>書き込めない場合はその内容。</returns>
    private HlslWriteProblem? DescribeVariable(IdentifierExpressionSyntax identifier, ExpressionSyntax? operand, bool swizzlesRow)
    {
        NameResolution resolution = _binder.ResolveName(identifier);

        if (resolution.Kind is not (DeclaredNameKind.Local or DeclaredNameKind.Global)
            || resolution.Candidates.IsDefaultOrEmpty
            || (resolution.Kind == DeclaredNameKind.Global && MayBeField(identifier)))
        {
            return null;
        }

        HlslWriteProblem? found = null;

        foreach (DeclaredName candidate in resolution.Candidates)
        {
            // 条件ごとに違う宣言があれば、どの宣言でも書き込めない場合だけ報告する。
            if (DescribeDeclaration(identifier.Name, candidate, resolution.Kind, operand) is not { } problem
                || (found is { } previous && previous != problem))
            {
                return null;
            }

            found = problem;
        }

        return found is { } result && swizzlesRow ? result with { Rejecting = result.Rejecting & HlslCompilerSet.Fxc } : found;
    }

    /// <summary>宣言 1 つについて、その変数に書き込めない理由を返す。</summary>
    /// <param name="name">変数の名前。</param>
    /// <param name="candidate">宣言。</param>
    /// <param name="kind">関数の中の変数か、外の変数か。</param>
    /// <param name="operand">複合代入の右辺。</param>
    /// <returns>書き込めない場合はその内容。</returns>
    private HlslWriteProblem? DescribeDeclaration(string name, DeclaredName candidate, DeclaredNameKind kind, ExpressionSyntax? operand)
    {
        if (IsConst(candidate.Declarator))
        {
            // template の関数の、型引数に依存する変数は、実体化するまで検査されない。
            if (candidate.Declarator.Ancestors().OfType<TemplateDeclarationSyntax>().Any())
            {
                return null;
            }

            // FXC は、値が定数になる const の変数への複合代入を、右辺も定数なら受け付ける。
            bool folded = operand is not null
                && InitializerOf(candidate.Declarator) is { } initializer
                && !DependsOnVariable(initializer, depth: 0)
                && !DependsOnVariable(operand, depth: 0);

            return new HlslWriteProblem(
                $"'{name}' は const で宣言しているため、書き込めません。const でない変数を使用してください。",
                folded ? HlslCompilerSet.Dxc : HlslCompilerSet.Both);
        }

        if (kind != DeclaredNameKind.Global
            || candidate.Declarator is not VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration }
            || declaration.HasModifier("static") || declaration.HasModifier("groupshared"))
        {
            return null;
        }

        string message = $"'{name}' は定数バッファの変数 (関数の外で static を付けずに宣言した変数) のため、書き込めません。局所変数にコピーしてから変更してください。";
        string type = candidate.Type.TypeName;

        if (compilation.TypeSystem.TryDescribeNumeric(type, out _) || _binder.IsStructType(type) || type is "ConstantBuffer" or "TextureBuffer")
        {
            return new HlslWriteProblem(message, _rejectingGlobals);
        }

        return !candidate.Type.IsArray && AssignableObjects.Contains(type)
            ? new HlslWriteProblem($"'{name}' は関数の外で static を付けずに宣言した変数のため、書き込めません。", _rejectingGlobals & HlslCompilerSet.Fxc)
            : null;
    }

    /// <summary>変数でない値への書き込みを判定する。</summary>
    /// <param name="evaluator">式の型の評価器。</param>
    /// <param name="value">元の式。</param>
    /// <param name="hasMember">メンバーを経由するか。</param>
    /// <param name="hasElement">添字を経由するか。</param>
    /// <param name="outer">元の式を直接参照する式。</param>
    /// <returns>書き込めない場合はその内容。</returns>
    /// <remarks>関数が返した書き込みのできる資源の要素 (<c>GetTexture()[uv] = 1</c>) には書き込めるため、添字は数値の型の値に直接付けたものだけを対象にする。</remarks>
    private HlslWriteProblem? DescribeValue(ExpressionTypeEvaluator evaluator, ExpressionSyntax value, bool hasMember, bool hasElement, ExpressionSyntax? outer)
    {
        if (evaluator.Evaluate(value) is not { } type)
        {
            return null;
        }

        bool numeric = compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape);

        if (hasElement && !(numeric && outer is ElementAccessExpressionSyntax))
        {
            return null;
        }

        HlslCompilerSet rejecting = HlslCompilerSet.None;

        switch (value)
        {
            case LiteralExpressionSyntax:
            case BinaryExpressionSyntax when numeric:
            case ConditionalExpressionSyntax when numeric:
            case PostfixUnaryExpressionSyntax when numeric:
            case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" or "+" or "!" or "~" } when numeric:
                rejecting = HlslCompilerSet.Both;
                break;

            // 基底の型を変えない型変換は、元の変数を指す。DXC では、スカラーの変数と、行列からスカラーかベクトルへの型変換を除く。
            case CastExpressionSyntax cast when numeric && Numeric(evaluator, Strip(cast.Operand)) is { } source:
                if (Strip(cast.Operand) is not (IdentifierExpressionSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)
                    && DescribeValue(evaluator, Strip(cast.Operand), hasMember: false, hasElement: false, outer: null) is { } inner)
                {
                    return inner;
                }

                if (HaveDifferentBases(source.BaseName, shape.BaseName))
                {
                    rejecting = HlslCompilerSet.Both;
                }
                else if (!hasMember && !hasElement && source.BaseName == shape.BaseName
                    && (source.Kind == ShaderNumericKind.Scalar || (source.Kind == ShaderNumericKind.Matrix && shape.Kind != ShaderNumericKind.Matrix)))
                {
                    rejecting = HlslCompilerSet.Dxc;
                }

                break;

            // FXC は、値の作成への書き込みを受け付ける。

            case InvocationExpressionSyntax { TargetName: { } name } when compilation.TypeSystem.TryDescribeNumeric(name, out _):
                rejecting = HlslCompilerSet.Dxc;
                break;

            case InvocationExpressionSyntax { TargetName: not null } when numeric || (_binder.IsStructType(type) && !_binder.IsTemplateStruct(type)):
                rejecting = HlslCompilerSet.Both;
                break;

            case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax } when numeric && !hasMember && !hasElement:
                rejecting = HlslCompilerSet.Both;
                break;
        }

        return rejecting == HlslCompilerSet.None
            ? null
            : new HlslWriteProblem("演算や関数の呼び出しの結果は変数ではないため、書き込めません。", rejecting, IsValue: true);
    }

    /// <summary>基底の型が異なると言い切れるか。Unity の half と fixed は、コンパイル先によって float と同じ型になるため、区別しない。</summary>
    private bool HaveDifferentBases(string left, string right)
        => left != right
           && (compilation.Environment is HlslEnvironment || !(left is "float" or "half" or "fixed" or "min16float" && right is "float" or "half" or "fixed" or "min16float"));

    /// <summary>式の値が、実行時に決まる変数に依存すると言い切れるか。</summary>
    /// <param name="expression">式。</param>
    /// <param name="depth">const の変数の初期値をたどった回数。</param>
    /// <returns>const でない変数か仮引数、または初期値がそれらに依存する const の変数を使用していれば <see langword="true"/>。</returns>
    public bool DependsOnVariable(ExpressionSyntax expression, int depth = 0)
        => depth < 8 && expression.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(identifier =>
            _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Local or DeclaredNameKind.Global, Candidates: { IsDefaultOrEmpty: false } candidates }
            && candidates.All(c => !IsConst(c.Declarator) || InitializerOf(c.Declarator) is not { } initializer || DependsOnVariable(initializer, depth + 1)));

    /// <summary>関数の外の変数に解決した名前が、囲む構造体のフィールドかもしれないか。</summary>
    /// <param name="identifier">名前。</param>
    /// <returns>同じ名前のフィールドがあるか、基底の型を持つ構造体のメソッドの中なら <see langword="true"/>。</returns>
    private static bool MayBeField(IdentifierExpressionSyntax identifier)
        => identifier.FirstAncestorOrDefault<StructDeclarationSyntax>() is { } structure
           && (structure.DescendantTokens().TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBraceToken).Any(t => t.Kind == ShaderSyntaxKind.ColonToken)
               || structure.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Any(v => v.Name == identifier.Name));

    /// <summary>添字の対象が、配列として宣言したものと言い切れるか。</summary>
    /// <param name="evaluator">式の型の評価器。</param>
    /// <param name="target">添字の対象。</param>
    /// <returns>配列なら <see langword="true"/>。</returns>
    private bool IsArray(ExpressionTypeEvaluator evaluator, ExpressionSyntax target) => target switch
    {
        IdentifierExpressionSyntax identifier => _binder.ResolveName(identifier) is { Candidates: { IsDefaultOrEmpty: false } candidates } && candidates.All(c => c.Type.IsArray),
        MemberAccessExpressionSyntax member => StructTypeOf(evaluator, Strip(member.Target)) is { } type
                                               && _binder.TryGetStructField(type, member.Name, out VariableDeclaratorSyntax? field, out _)
                                               && field.IsArray,
        ElementAccessExpressionSyntax element => IsArray(evaluator, Strip(element.Target)),
        _ => false,
    };

    /// <summary>メンバーを参照する対象の構造体の型。<c>ConstantBuffer&lt;T&gt;</c> の変数は <c>T</c> とする。</summary>
    private string? StructTypeOf(ExpressionTypeEvaluator evaluator, ExpressionSyntax target)
        => target is IdentifierExpressionSyntax identifier
           && _binder.ResolveName(identifier) is { Candidates: [{ Type: { TypeName: "ConstantBuffer" or "TextureBuffer", IsArray: false } wrapper }] }
            ? wrapper.TemplateArgument
            : evaluator.Evaluate(target);

    /// <summary>宣言に const を付けているか。</summary>
    private static bool IsConst(ShaderSyntaxNode declarator) => declarator switch
    {
        ParameterSyntax parameter => parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(t => t.TextIs("const")),
        VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => declaration.HasModifier("const"),
        _ => false,
    };

    /// <summary>変数の初期値。仮引数か、初期値が存在しない場合は <see langword="null"/>。</summary>
    private static ExpressionSyntax? InitializerOf(ShaderSyntaxNode declarator) => (declarator as VariableDeclaratorSyntax)?.Initializer;

    private ShaderNumericShape? Numeric(ExpressionTypeEvaluator evaluator, ExpressionSyntax expression)
        => compilation.TypeSystem.TryDescribeNumeric(evaluator.Evaluate(expression), out ShaderNumericShape shape) ? shape : null;

    /// <summary>成分の指定に、同じ成分が 2 回以上あるか。</summary>
    /// <param name="name">スウィズル。</param>
    /// <param name="shape">対象の形。</param>
    /// <returns>重複していれば <see langword="true"/>。成分の指定でない場合は <see langword="false"/>。</returns>
    internal static bool HasDuplicateComponents(string name, ShaderNumericShape shape)
    {
        string[] components;

        if (shape.Kind == ShaderNumericKind.Matrix)
        {
            components = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        }
        else if (name.All(c => "xyzw".Contains(c, StringComparison.Ordinal)) || name.All(c => "rgba".Contains(c, StringComparison.Ordinal)))
        {
            components = [.. name.Select(c => c.ToString())];
        }
        else
        {
            return false;
        }

        return components.Distinct(StringComparer.Ordinal).Count() != components.Length;
    }

    /// <summary>括弧を除く。</summary>
    internal static ExpressionSyntax Strip(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax { Expression: { } inner })
        {
            expression = inner;
        }

        return expression;
    }
}
