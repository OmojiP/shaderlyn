using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Glsl;
using Shaderlyn.Godot;

namespace Shaderlyn.Semantics.Symbols;

// Godot シェーダー言語の型システム。
// Godot シェーダー言語の型と演算は GLSL ES 3.0 と同じで、暗黙の変換も無い (float a = 1; は誤り)。
// 型の名前・形・変換は GLSL の型システム (ES の 3.20 のフラグメントシェーダー) に任せる。
// 組み込みの変数と定数 (ALBEDO、TIME、PI) と組み込み関数は Godot の表 (GodotBuiltins) から引く。GLSL の gl_ の変数は無い。
// どの関数で使えるかは関数ごとに違うが、ここでは、そのシェーダーの種類のどの関数のものも使えるとする (使う位置の検査は GD のルールが行う)。
internal sealed class GodotTypeSystem : ShaderTypeSystem
{
    private static readonly ConcurrentDictionary<string, GodotTypeSystem> ByShaderType = new(StringComparer.Ordinal);

    // 型・演算・組み込み関数を任せる GLSL の型システム。
    private readonly GlslTypeSystem _glsl = GlslTypeSystem.For(320, GlslProfile.Es, GlslShaderStage.Fragment);

    // 組み込みの変数と定数。同じ名前が関数ごとにあれば、最初のものの型を使う。
    private readonly FrozenDictionary<string, GodotBuiltinVariable> _variables;

    // 組み込みの変数と定数の名前ごとの、使える関数 (global と constants を含む)。
    private readonly FrozenDictionary<string, FrozenSet<string>> _functionsByVariable;

    // このシェーダーの種類のステージ関数 (vertex / fragment など)。
    private readonly FrozenSet<string> _stageFunctions;

    // 組み込み関数 (値の作成を含む) と、このシェーダーの種類のステージ関数の中でだけ使える組み込み関数 (texture_sdf など)。
    // ステージ関数のものは、どのステージ関数のものも使えるとする (使う位置の検査は GD のルールが行う)。
    internal FrozenDictionary<string, ImmutableArray<GodotBuiltinFunction>> Functions { get; }

    private GodotTypeSystem(string? shaderType)
    {
        ShaderType = shaderType;
        IEnumerable<GodotBuiltinVariable> variables = shaderType is null
            ? GodotBuiltins.Instance.ShaderTypes.SelectMany(t => GodotBuiltins.Instance.GetVariables(t))
            : GodotBuiltins.Instance.GetVariables(shaderType);
        GodotBuiltinVariable[] all = [.. variables];
        _variables = all
            .GroupBy(v => v.Name, StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        _functionsByVariable = all
            .GroupBy(v => v.Name, StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.Select(v => v.Function).ToFrozenSet(StringComparer.Ordinal), StringComparer.Ordinal);
        _stageFunctions = all
            .Select(v => v.Function)
            .Where(f => f is not ("global" or "constants"))
            .ToFrozenSet(StringComparer.Ordinal);

        Dictionary<string, ImmutableArray<GodotBuiltinFunction>> functions = new(GodotBuiltins.Instance.Functions, StringComparer.Ordinal);

        foreach (IGrouping<string, GodotStageFunction> group in GodotBuiltins.Instance.StageFunctions
                     .Where(f => shaderType is null || f.ShaderType == shaderType)
                     .GroupBy(f => f.Function.Name, StringComparer.Ordinal))
        {
            functions[group.Key] = [.. functions.GetValueOrDefault(group.Key, []), .. group.Select(f => f.Function).Distinct()];
        }

        Functions = functions.ToFrozenDictionary(StringComparer.Ordinal);
        FunctionNames = [.. Functions.Keys.Order(StringComparer.Ordinal)];
    }

    // 組み込みの変数か定数を、その位置で使えるか。
    // function は囲んでいる関数の名前。関数の外なら null。
    // 使えるなら true。組み込みでない名前は false。
    // ステージ関数 (fragment など) の中では、その関数の組み込みと、どの関数でも使える組み込み (TIME)・定数 (PI) が使える。
    // 利用者の関数の中では、どこから呼ばれていても、どの関数でも使える組み込みと定数だけが使える (FRAGCOORD は「Unknown identifier」)。
    // 関数の外 (uniform の既定値など) では定数だけが使える。Godot 4.7.2 で確かめた。シェーダーの種類が分からないときは、どこでも使えるとする。
    internal bool IsBuiltinVariableAvailable(string name, string? function)
    {
        if (!_functionsByVariable.TryGetValue(name, out FrozenSet<string>? functions))
        {
            return false;
        }

        if (ShaderType is null || functions.Contains("constants"))
        {
            return true;
        }

        return function is not null
               && (functions.Contains("global") || (_stageFunctions.Contains(function) && functions.Contains(function)));
    }

    // 組み込みの変数か定数が、その関数の中で書き込めないものか。
    // function は囲んでいる関数の名前。
    // 書き込めないと分かれば true。シェーダーの種類が分からないとき、その関数で使えないときは false。
    // 同じ名前が関数ごとに書き込めたり書き込めなかったりする (spatial の VERTEX は vertex では書き込めて、fragment では書き込めない)。
    // その関数のもの、どの関数でも使えるもの (TIME)、定数 (PI) の順に引く。
    internal bool IsBuiltinVariableReadOnly(string name, string function)
    {
        if (ShaderType is null)
        {
            return false;
        }

        ImmutableArray<GodotBuiltinVariable> variables = GodotBuiltins.Instance.GetVariables(ShaderType);
        GodotBuiltinVariable? found =
            (_stageFunctions.Contains(function) ? variables.FirstOrDefault(v => v.Name == name && v.Function == function) : null)
            ?? variables.FirstOrDefault(v => v.Name == name && v.Function == "global")
            ?? variables.FirstOrDefault(v => v.Name == name && v.Function == "constants");

        return found is { IsConstant: true };
    }

    // 組み込みの変数か定数を、その位置で使えるものから引く (説明と補完のため)。
    // function は囲んでいる関数の名前。関数の外なら null。
    // その関数のもの、どの関数でも使えるもの、定数の順に見つけたもの。その位置で使えなければ null。
    internal GodotBuiltinVariable? FindBuiltinVariable(string name, string? function)
    {
        if (!IsBuiltinVariableAvailable(name, function))
        {
            return null;
        }

        IEnumerable<GodotBuiltinVariable> variables = ShaderType is null
            ? GodotBuiltins.Instance.ShaderTypes.SelectMany(t => GodotBuiltins.Instance.GetVariables(t))
            : GodotBuiltins.Instance.GetVariables(ShaderType);
        GodotBuiltinVariable[] named = [.. variables.Where(v => v.Name == name)];

        return named.FirstOrDefault(v => v.Function == function)
               ?? named.FirstOrDefault(v => v.Function == "global")
               ?? named.FirstOrDefault(v => v.Function == "constants")
               ?? named.FirstOrDefault();
    }

    // その位置で使える組み込みの変数と定数を挙げる (補完のため)。
    // function は囲んでいる関数の名前。関数の外なら null。
    // 名前ごとに 1 つ。
    internal IEnumerable<GodotBuiltinVariable> GetAvailableBuiltinVariables(string? function)
        => _functionsByVariable.Keys
            .Select(name => FindBuiltinVariable(name, function))
            .OfType<GodotBuiltinVariable>();

    // このシェーダーの種類のステージ関数か (vertex / fragment / light / start / process / sky / fog など)。
    // name は関数の名前。
    // ステージ関数なら true。
    internal bool IsStageFunction(string name) => _stageFunctions.Contains(name);

    // シェーダーの種類が分からないときの型システム (どの種類の組み込みも使えるとする)。
    public static GodotTypeSystem Instance { get; } = new(null);

    // シェーダーの種類。分からなければ null。
    public string? ShaderType { get; }

    // シェーダーの種類の型システムを返す。
    // shaderType はシェーダーの種類 (spatial など)。分からなければ null。
    // 型システム。
    public static GodotTypeSystem For(string? shaderType)
        => shaderType is null ? Instance : ByShaderType.GetOrAdd(shaderType, static t => new GodotTypeSystem(t));

    internal override ShaderTypeSystem ForTree(ShaderSyntaxTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        return tree.Language is GodotLanguageOptions language ? For(language.ShaderType) : this;
    }

    public override ShaderTypeClass Classify(string? typeName) => _glsl.Classify(typeName);

    public override bool IsBuiltInTypeName(string? name) => name is not null && Godot.Parsing.GodotKeywords.BuiltInTypes.Contains(name);

    public override bool TryDescribeNumeric(string? typeName, out ShaderNumericShape shape) => _glsl.TryDescribeNumeric(typeName, out shape);

    public override string? Compose(ShaderNumericShape shape) => _glsl.Compose(shape);

    public override string? ComposeNumeric(string baseName, int components) => _glsl.ComposeNumeric(baseName, components);

    public override bool TryDecomposeNumeric(string? typeName, out string baseName, out int components)
        => _glsl.TryDecomposeNumeric(typeName, out baseName, out components);

    public override string? GetWiderBaseName(string left, string right) => _glsl.GetWiderBaseName(left, right);

    public override ImmutableArray<string> ComponentNameSets => _glsl.ComponentNameSets;

    internal override string? GetLiteralTypeName(ShaderSyntaxToken token) => _glsl.GetLiteralTypeName(token);

    internal override bool MultipliesMatricesAlgebraically => true;

    internal override bool ComparesWholeValues => true;

    // Godot は暗黙の変換をしないが、関数の呼び出し (利用者の関数・組み込み関数・値の作成) の実引数に書いた整数のリテラルは、仮引数のスカラーの型 (float / uint) へ変換して渡す (f(0)、f(-1)、vec2(1, 2)。
    // ShaderLanguage の convert_constant)。定数の名前 (const int K)・式 (1 + 2)・変数・初期化・代入・演算は変換しない。Godot 4.7.2 で確かめた。
    internal override bool ConvertsLiteralArgument(ExpressionSyntax argument, string? parameterType)
    {
        ExpressionSyntax value = argument is PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.MinusToken } negated
            ? negated.Operand
            : argument;

        return value is LiteralExpressionSyntax literal
               && _glsl.GetLiteralTypeName(literal.Token) is "int"
               && parameterType is "float" or "uint" or "int";
    }

    internal override bool ConstructorsDropExtraComponents => true;

    internal override bool HasLengthMethod => true;

    internal override bool ResolvesIntrinsicsByOverloads => true;

    internal override ResolvedTypeName? GetBuiltinVariable(string name)
        => _variables.TryGetValue(name, out GodotBuiltinVariable? variable) ? new ResolvedTypeName(variable.Type, IsArray: false) : null;

    // 実引数の数が合う多重定義のうち、型がちょうど合うもの (型の分からない実引数はどれにも合う)、無ければ int の実引数をfloat / uint の仮引数にも合わせたもの (実引数が整数のリテラルなら Godot は変換する) を選ぶ。
    // 戻り値の型が 1 つに決まるときだけ答える。
    internal override bool TryResolveIntrinsic(string name, ImmutableArray<string?> argumentTypes, out string? resultType)
    {
        resultType = null;

        if (!Functions.TryGetValue(name, out ImmutableArray<GodotBuiltinFunction> overloads))
        {
            return false;
        }

        foreach (bool literal in (bool[])[false, true])
        {
            string[] results = [.. overloads
                .Where(f => Matches(f, argumentTypes, literal))
                .Select(f => f.ReturnType)
                .Distinct(StringComparer.Ordinal)];

            if (results.Length > 0)
            {
                resultType = results.Length == 1 ? results[0] : null;
                return true;
            }
        }

        return true;
    }

    // 多重定義が実引数の型に合うか。
    // function は多重定義。
    // argumentTypes は実引数の型。分からないものは null。
    // literal はint の実引数を float / uint の仮引数にも合わせるか (整数のリテラルの変換)。
    // 合えば true。
    internal static bool Matches(GodotBuiltinFunction function, ImmutableArray<string?> argumentTypes, bool literal)
    {
        if (function.Parameters.Length != argumentTypes.Length)
        {
            return false;
        }

        for (int i = 0; i < argumentTypes.Length; i++)
        {
            string? argument = argumentTypes[i];
            string parameter = function.Parameters[i];

            if (argument is not null && argument != parameter && !(literal && argument == "int" && parameter is "float" or "uint"))
            {
                return false;
            }
        }

        return true;
    }

    public override bool IsConvertible(string? valueType, string? targetType, bool exact = false) => _glsl.IsConvertible(valueType, targetType, exact);

    public override bool IsConvertible(ShaderNumericShape value, ShaderNumericShape target, bool exact) => _glsl.IsConvertible(value, target, exact);

    public override bool IsTruncating(string? valueType, string? targetType) => _glsl.IsTruncating(valueType, targetType);

    public override bool IsKnownConstant(string? name) => name is not null && _variables.ContainsKey(name);

    public override bool IsKnownFunction(string? name, ShaderSyntaxTree tree) => name is not null && Functions.ContainsKey(name);

    public override IReadOnlyCollection<string> FunctionNames { get; }

    internal override bool TryGetIntrinsicArity(string name, out IntrinsicArity arity)
    {
        if (!Functions.TryGetValue(name, out ImmutableArray<GodotBuiltinFunction> overloads))
        {
            arity = default;
            return false;
        }

        arity = new IntrinsicArity([.. overloads.Select(f => f.Parameters.Length).Distinct().Order()], -1);
        return true;
    }

    public override TextureMethodReturnType GetTextureMethodReturnType(string? name) => _glsl.GetTextureMethodReturnType(name);

    public override bool IsTextureSamplingFunction(string? name) => _glsl.IsTextureSamplingFunction(name);

    public override IntrinsicResultRule GetResultShape(string? name) => _glsl.GetResultShape(name);

    public override string? GetFixedBaseType(string? name) => _glsl.GetFixedBaseType(name);

    public override string? GetFixedType(string? name) => _glsl.GetFixedType(name);
}
