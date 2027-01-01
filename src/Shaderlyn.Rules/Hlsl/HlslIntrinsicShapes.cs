using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>数値を受け取る組み込み関数が、引数に受け付ける形 (スカラー・ベクトル・行列と成分の数)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 で、関数と引数の形の組をすべてコンパイルした結果に基づく。</remarks>
internal static class HlslIntrinsicShapes
{
    private enum Form
    {
        /// <summary>どの形の数値も受け付ける。</summary>
        Any,

        /// <summary>成分ごとに計算する。ベクトルと行列を混在させることはできない。</summary>
        Componentwise,

        /// <summary>スカラーとベクトル。</summary>
        Vector,

        /// <summary>スカラーと、3 つ以上の成分を持つベクトル。</summary>
        Vector3,

        /// <summary>スカラーと、4 つの成分を持つベクトル。</summary>
        Vector4,

        /// <summary>スカラーと行列。</summary>
        Matrix,

        /// <summary>スカラー。</summary>
        Scalar,

        /// <summary>第 1・第 2 引数はスカラーとベクトル、第 3 引数はスカラー。FXC は、第 3 引数のベクトルも受け付ける。</summary>
        Refract,
    }

    private static readonly FrozenDictionary<(string Name, int Count), Form> Forms = Create();

    /// <summary>どの多重定義も受け付けない引数を返す。</summary>
    /// <returns>引数の位置、型、受け付ける形の説明、誤りにするコンパイラ。存在しない場合は <see langword="null"/>。</returns>
    public static (int Index, string Type, string Advice, HlslCompilerSet Rejecting)? Find(string name, ImmutableArray<ExpressionSyntax> arguments, HlslAggregateTypes types, ShaderCompilation compilation, AnalyzedProgram program)
    {
        if (!Forms.TryGetValue((name, arguments.Length), out Form form))
        {
            return null;
        }

        ShaderNumericKind? first = null;

        for (int i = 0; i < arguments.Length; i++)
        {
            if (types.TypeOf(arguments[i]) is not { } type)
            {
                continue;
            }

            // select は、サンプラーを選ぶ場合だけリソースも受け付ける。
            if (name == "select" && type is { IsArray: false, Name: "SamplerState" or "SamplerComparisonState" })
            {
                continue;
            }

            if (type.IsArray || ResourceElementTypeAnalyzer.IsResource(type.Name) || type.Name is "RaytracingAccelerationStructure" or "ConstantBuffer" or "TextureBuffer" || program.Structs.Any(s => s.Name == type.Name))
            {
                return (i, type.ToString(), "スカラー・ベクトル・行列の値を渡してください。", HlslCompilerSet.Both);
            }

            if (!compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape) || shape.Kind == ShaderNumericKind.Scalar)
            {
                continue;
            }

            bool isMatrix = shape.Kind == ShaderNumericKind.Matrix;
            string? advice = form switch
            {
                Form.Componentwise when first is { } kind && kind != shape.Kind => "ベクトルと行列を混在させることはできません。",
                Form.Vector or Form.Refract when isMatrix => "スカラーかベクトルの値を渡してください。",
                Form.Vector3 when isMatrix || shape.Columns < 3 => "3 つの成分を持つベクトルを渡してください。",
                Form.Vector4 when isMatrix || shape.Columns != 4 => "4 つの成分を持つベクトルを渡してください。",
                Form.Matrix when !isMatrix => "行列を渡してください。",
                Form.Scalar => "スカラーの値を渡してください。",
                Form.Refract when i == 2 => "スカラーの値を渡してください。",
                _ => null,
            };

            if (advice is not null)
            {
                return (i, type.Name, advice, form == Form.Refract && !isMatrix ? HlslCompilerSet.Dxc : HlslCompilerSet.Both);
            }

            first ??= shape.Kind;
        }

        return null;
    }

    private static FrozenDictionary<(string Name, int Count), Form> Create()
    {
        Dictionary<(string, int), Form> forms = [];

        Add(Form.Any, 1, "abs", "acos", "all", "any", "asfloat", "asin", "asint", "asuint", "atan", "ceil", "clip", "cos", "cosh", "countbits",
            "ddx", "ddx_coarse", "ddx_fine", "ddy", "ddy_coarse", "ddy_fine", "degrees", "exp", "exp2", "f16tof32", "f32tof16", "firstbithigh", "firstbitlow",
            "floor", "frac", "fwidth", "isfinite", "isinf", "isnan", "log", "log10", "log2", "radians", "rcp", "reversebits", "round", "rsqrt", "saturate",
            "sign", "sin", "sinh", "sqrt", "tan", "tanh", "trunc");
        Add(Form.Any, 2, "mul", "and", "or");
        Add(Form.Any, 3, "select");
        Add(Form.Componentwise, 2, "atan2", "fmod", "frexp", "ldexp", "max", "min", "modf", "pow", "step");
        Add(Form.Componentwise, 3, "clamp", "lerp", "mad", "sincos", "smoothstep");
        Add(Form.Vector, 1, "length", "normalize");
        Add(Form.Vector, 2, "distance", "dot", "reflect");
        Add(Form.Vector, 3, "faceforward");
        Add(Form.Refract, 3, "refract");
        Add(Form.Vector3, 2, "cross");
        Add(Form.Vector4, 1, "D3DCOLORtoUBYTE4");
        Add(Form.Vector4, 2, "dst");
        Add(Form.Matrix, 1, "determinant", "transpose");
        Add(Form.Scalar, 3, "lit");
        return forms.ToFrozenDictionary();

        void Add(Form form, int count, params string[] names)
        {
            foreach (string name in names)
            {
                forms.Add((name, count), form);
            }
        }
    }
}
