using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Rules.Slang;

/// <summary>テクスチャの形・要素の型・メソッドの引数の数ごとの、使用できるコンパイル先。slangc 2026.19 の結果から作成した。</summary>
internal static partial class SlangTextureSupport
{
    private static readonly int StatusTargets = Bits("spirv hlsl");
    private static readonly int ClampTargets = Bits("spirv glsl hlsl metal cpp");
    private static readonly int LoadOffsetTargets = Bits("spirv glsl hlsl cpp");
    private static readonly int GatherOffsetsTargets = Bits("spirv glsl hlsl");
    private static readonly int GatherTargets = SlangSupport.AllTargets & ~Bits("cpp");
    private static readonly int FeedbackTargets = Bits("hlsl cpp");
    private static readonly int NotCuda = SlangSupport.AllTargets & ~Bits("cuda");

    /// <summary>コンパイル先で使用できない、テクスチャのメソッドと添字。</summary>
    /// <param name="node">メソッドの呼び出しか添字の式。</param>
    /// <param name="typeOf">式の型を求める関数。</param>
    /// <param name="elementOf">テクスチャの式の宣言から、型引数に指定した要素の型を求める関数。</param>
    /// <param name="target">コンパイル先のビット。</param>
    /// <param name="isRayTracing">レイトレーシングのステージか。</param>
    /// <returns>
    /// 機能の説明。<c>OnlyExecuted</c> は、生成するコードに含まれる場合だけ slangc が誤りにすることを表す。使用できる場合と、特定できない場合は <see langword="null"/>。
    /// </returns>
    public static (string Feature, bool OnlyExecuted)? Find(ShaderSyntaxNode node, Func<ExpressionSyntax, string?> typeOf, Func<ExpressionSyntax, string?> elementOf, int target, bool isRayTracing)
    {
        (ExpressionSyntax receiver, string method, int count) = node switch
        {
            InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax member } call when IsMethod(member.Name) => (member.Target, member.Name, call.ArgumentExpressions.Count()),
            ElementAccessExpressionSyntax index => (index.Target, "", 0),
            _ => (null!, "", 0),
        };

        if (receiver is null || target == SlangSupport.AllTargets || typeOf(receiver) is not { } type || TextureName().Match(type) is not { Success: true } match)
        {
            return null;
        }

        string name = type.Split('<')[0];
        string access = match.Groups["access"].Value;
        string shape = match.Groups["shape"].Value;
        bool array = match.Groups["array"].Success;

        // Sampler2D のようにサンプラーを含む型では、メソッドがサンプラーの引数を受け取らない。
        if (access == "Sampler" && method is not ("Load" or "GetDimensions" or ""))
        {
            count++;
        }

        // cuda では、ミップの番号を指定する GetDimensions を、レイトレーシングのステージだけで使用できる。
        if ((Supported(access, shape, array, method, count) & target) == 0 && !(method == "GetDimensions" && isRayTracing))
        {
            return ($"{name} の、引数が {(node as InvocationExpressionSyntax)?.ArgumentExpressions.Count()} 個のメソッド '{method}' ", false);
        }

        if (method == "GetDimensions")
        {
            return null;
        }

        // 宣言を参照できない場合は、読み取った値の型から要素の型を特定する。
        string element = elementOf(receiver) ?? typeOf((ExpressionSyntax)node) ?? "";
        Reason reason = Restriction(access, shape, array, element, method, count, target);

        if (reason == Reason.None)
        {
            return null;
        }

        string use = method.Length == 0 ? "添字" : $"メソッド '{method}' ";
        return (reason == Reason.Element ? $"要素が {ScalarOf(element)} の {name} の{use}" : $"{name} の{use}", true);
    }

    private static bool IsMethod(string name)
        => name is "Load" or "Store" or "GetDimensions" or "GetSamplePosition" || name.StartsWith("Sample", StringComparison.Ordinal) || name.StartsWith("Gather", StringComparison.Ordinal)
           || name.StartsWith("WriteSamplerFeedback", StringComparison.Ordinal);

    /// <summary>引数の数で選ばれる多重定義を使用できるコンパイル先。</summary>
    private static int Supported(string access, string shape, bool array, string method, int count)
    {
        bool multisampled = shape == "2DMS";

        if (access == "Feedback")
        {
            return method.StartsWith("WriteSamplerFeedback", StringComparison.Ordinal) ? FeedbackTargets : SlangSupport.AllTargets;
        }

        if (access is "RW" or "W" or "RasterizerOrdered" && method != "GetSamplePosition")
        {
            return SlangSupport.AllTargets;
        }

        return (method, count) switch
        {
            ("GetSamplePosition", _) => LoadOffsetTargets,
            ("Load", 2) when !multisampled => LoadOffsetTargets,
            ("Load", 3) => multisampled ? LoadOffsetTargets : StatusTargets,
            ("Sample", 3) or ("SampleLevel", 4) => NotCuda,
            ("Sample", 4 or 5) or ("SampleGrad", 6) => ClampTargets,
            ("SampleLevel", 5) or ("SampleBias", 6) or ("SampleGrad", 7) or ("SampleCmp", 6) or ("SampleCmpLevelZero", 5) or ("SampleCmpLevel", 6)
                or ("SampleCmpBias", 4 or 5) or ("SampleCmpGrad", 5 or 6) => StatusTargets,
            ("SampleCmpLevel", 4 or 5) => Bits("spirv glsl hlsl metal"),
            ("GetDimensions", _) when !multisampled => count == Dimensions(shape) + (array ? 1 : 0) + 2 ? NotCuda : SlangSupport.AllTargets,
            _ when method.StartsWith("Gather", StringComparison.Ordinal) => count >= (method.Contains("Cmp", StringComparison.Ordinal) ? 7 : 6) ? GatherOffsetsTargets : GatherTargets,
            _ => SlangSupport.AllTargets,
        };
    }

    /// <summary>テクスチャの大きさを表す値の数。</summary>
    private static int Dimensions(string shape) => shape switch { "1D" => 1, "3D" => 3, _ => 2 };

    private enum Reason
    {
        None,
        Element,
        Shape,
    }

    /// <summary>組み込みのヘッダの <c>static_assert</c> とコードの生成で誤りになる、形と要素の型の組。</summary>
    private static Reason Restriction(string access, string shape, bool array, string element, string method, int count, int target)
    {
        string scalar = ScalarOf(element);
        bool samples = method is "Sample" or "SampleLevel" or "SampleBias" or "SampleGrad";
        bool compares = method.StartsWith("SampleCmp", StringComparison.Ordinal);
        bool gathers = method.StartsWith("Gather", StringComparison.Ordinal);
        bool loads = method is "Load" or "";
        bool readOnly = access is "" or "Sampler" or "Depth";

        // キューブマップの配列の SampleCmpGrad は、使用できるコンパイル先がない。
        if (method == "SampleCmpGrad" && shape == "Cube" && array)
        {
            return Reason.Shape;
        }

        if (target == SlangSupport.TargetBit("glsl"))
        {
            return shape == "3D" && ((method == "SampleCmpLevelZero" && count == 4) || (method == "SampleCmpLevel" && count == 5)) ? Reason.Shape : Reason.None;
        }

        if (target == SlangSupport.TargetBit("hlsl"))
        {
            return samples && IsKnown(scalar) && scalar is not ("float" or "half" or "float16_t") ? Reason.Element : Reason.None;
        }

        if (target == SlangSupport.TargetBit("wgsl"))
        {
            return access == "RasterizerOrdered" || (shape == "1D" && array) || (shape == "2DMS" && (array || access == "RW")) || (access == "Depth" && shape is "1D" or "3D") ? Reason.Shape
                : IsKnown(scalar) && scalar is not ("float" or "int" or "uint") ? Reason.Element
                : Reason.None;
        }

        if (target == SlangSupport.TargetBit("metal"))
        {
            return (loads && access == "Depth" && shape == "3D")
                   || (readOnly && shape == "1D" && (compares || method is "SampleBias" or "SampleGrad" || (method == "Sample" && count > 2) || (method == "SampleLevel" && count > 3)))
                   || (readOnly && shape == "3D" && compares)
                ? Reason.Shape
                : scalar == "double" ? Reason.Element
                : Reason.None;
        }

        if (target == SlangSupport.TargetBit("cuda"))
        {
            return gathers && (array || shape == "Cube") ? Reason.Shape
                : readOnly && (loads || method == "SampleLevel") && scalar is "half" or "float16_t" ? Reason.Element
                : Reason.None;
        }

        return Reason.None;
    }

    private static bool IsKnown(string scalar) => scalar is "float" or "half" or "float16_t" or "double" or "int" or "uint" || FixedInteger().IsMatch(scalar);

    /// <summary>スカラーかベクトルの型の、成分の型。ほかの型の場合は空の文字列。</summary>
    public static string ScalarOf(string element)
        => ElementName().Match(element) is { Success: true } match ? match.Groups["scalar"].Value : "";

    private static int Bits(string targets) => targets.Split(' ').Sum(SlangSupport.TargetBit);

    [GeneratedRegex(@"^(?<access>RW|W|RasterizerOrdered|Depth|Feedback)?(?:Texture)(?<shape>1D|2DMS|2D|3D|Cube)(?<array>Array)?(?:<.*>)?$|^(?<access>Sampler)(?<shape>1D|2DMS|2D|3D|Cube)(?<array>Array)?(?:<.*>)?$")]
    private static partial Regex TextureName();

    [GeneratedRegex(@"^(?:vector\s*<\s*)?(?<scalar>float16_t|u?int(?:8|16|32|64)_t|float|half|double|u?int)(?:[1-4]|\s*,\s*\d\s*>)?$")]
    private static partial Regex ElementName();

    [GeneratedRegex(@"^u?int(?:8|16|64)_t$")]
    private static partial Regex FixedInteger();
}
