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

/// <summary>テクスチャやバッファなどのメソッドについて、存在しないメソッドの呼び出し (CF0312) と、どの多重定義も受け付けない引数 (HL0375) を報告する。</summary>
/// <remarks>
/// 多重定義の表は DXC のもの (<see cref="HlslMethodSignatures"/>)。FXC の多重定義は、存在しないメソッドを除いて同じである。
/// 引数の型を受け付けるかの規則は、DXC 1.10 と FXC 10.1 で仮引数の種類と引数の型の組を確認したもの。型を特定できない引数は、受け付けるものとして扱う。
/// </remarks>
internal sealed class ResourceMethodCallAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>FXC に存在しないメソッド。</summary>
    private static readonly FrozenSet<string> DxcOnlyMethods = Set(
        "SampleCmpBias", "SampleCmpGrad", "SampleCmpLevel", "GatherRaw",
        "InterlockedAdd64", "InterlockedMin64", "InterlockedMax64", "InterlockedAnd64", "InterlockedOr64", "InterlockedXor64",
        "InterlockedCompareStore64", "InterlockedExchange64", "InterlockedCompareExchange64",
        "InterlockedExchangeFloat", "InterlockedCompareStoreFloatBitwise", "InterlockedCompareExchangeFloatBitwise");

    private static readonly FrozenSet<string> Samplers = Set("SamplerState", "SamplerComparisonState", "sampler");

    /// <summary>テクスチャのメソッドには渡せない、Direct3D 9 のサンプラー。</summary>
    private static readonly FrozenSet<string> LegacySamplers = Set("sampler1D", "sampler2D", "sampler3D", "samplerCUBE");

    /// <summary>FXC が、スカラーの仮引数にベクトルを受け付けない型。テクスチャと Buffer では、一部のメソッドを除いて先頭の成分を使用する。</summary>
    private static readonly FrozenSet<string> StrictScalarTypes = Set(
        "ByteAddressBuffer", "RWByteAddressBuffer", "RasterizerOrderedByteAddressBuffer",
        "StructuredBuffer", "RWStructuredBuffer", "RasterizerOrderedStructuredBuffer", "AppendStructuredBuffer", "ConsumeStructuredBuffer",
        "RWBuffer", "RasterizerOrderedBuffer");

    /// <summary><c>dx::HitObject</c> の静的なメソッド。</summary>
    private static readonly FrozenSet<string> StaticMethods = Set("MakeNop", "MakeMiss", "FromRayQuery", "TraceRay", "Invoke");

    /// <summary>説明に並べるメソッドの数の上限。</summary>
    private const int MaxListedMethods = 20;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [HlslRuleDescriptors.InvalidMethodArgument, HlslRuleDescriptors.MemberNotFound];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();
        Dictionary<AnalyzedProgram, HlslAggregateTypes> typesOf = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not MemberAccessExpressionSyntax method
                || (method.DotToken.Kind != ShaderSyntaxKind.DotToken && !IsHitObject(method.Target))
                || program.Tree.Language is not HlslLanguageOptions language
                || !compilation.IsReportable(method)
                || !compilation.IsReportable(method.NameToken))
            {
                continue;
            }

            if (!typesOf.TryGetValue(program, out HlslAggregateTypes? types))
            {
                typesOf.Add(program, types = new HlslAggregateTypes(compilation, program));
            }

            if ((method.DotToken.Kind == ShaderSyntaxKind.DotToken ? types.TypeOf(method.Target) : new HlslValueType("HitObject", [])) is not { } owner)
            {
                continue;
            }

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);
            InvocationExpressionSyntax? invocation = method.Parent is InvocationExpressionSyntax parent && ReferenceEquals(parent.Target, method) ? parent : null;

            if (method.DotToken.Kind != ShaderSyntaxKind.DotToken && !StaticMethods.Contains(method.Name) && HlslMethodSignatures.Types["HitObject"].ContainsKey(method.Name))
            {
                Report(HlslRuleDescriptors.InvalidMethodArgument, method.NameToken.GetLocation(), $"dx::HitObject のメソッド '{method.Name}' は静的なメソッドではないため、値から呼び出してください。{HlslCompilerSet.Dxc.Suffix(compilers)}");
                continue;
            }

            if (FindMissing(compilation, owner, method, called: invocation is not null) is { } missing && (missing.Rejecting & compilers) != HlslCompilerSet.None)
            {
                Report(
                    HlslRuleDescriptors.MemberNotFound,
                    method.NameToken.GetLocation(),
                    owner.Name,
                    $"{(invocation is null ? "メンバー" : "メソッド")} '{method.Name}' ",
                    missing.Hint + missing.Rejecting.Suffix(compilers));
                continue;
            }

            if (invocation is null
                || owner.IsArray
                || !HlslMethodSignatures.Types.TryGetValue(owner.Name, out FrozenDictionary<string, MethodOverload[]>? methods)
                || !methods.TryGetValue(method.Name, out MethodOverload[]? overloads))
            {
                continue;
            }

            Call call = new(compilation, program, types, invocation, method, owner);
            Finding? dxc = compilers.HasFlag(HlslCompilerSet.Dxc) ? call.Find(overloads, HlslCompilerSet.Dxc) : null;
            Finding? fxc = compilers.HasFlag(HlslCompilerSet.Fxc) && !DxcOnlyMethods.Contains(method.Name) ? call.Find(overloads, HlslCompilerSet.Fxc) : null;

            if ((dxc ?? fxc) is not { } found)
            {
                continue;
            }

            HlslCompilerSet rejecting = (dxc is null ? HlslCompilerSet.None : HlslCompilerSet.Dxc) | (fxc is null ? HlslCompilerSet.None : HlslCompilerSet.Fxc);
            Report(HlslRuleDescriptors.InvalidMethodArgument, found.Place, $"{owner} のメソッド '{method.Name}' {found.Message}{rejecting.Suffix(compilers)}");

            void Report(DiagnosticDescriptor descriptor, Location? place, params string[] arguments)
            {
                if (place is not { } location || reported.Contains(location))
                {
                    return;
                }

                if (conditions.GetCopyCondition(method) is not null)
                {
                    reported.AddConditional(
                        program,
                        method,
                        SymbolCondition.Always,
                        descriptor,
                        location,
                        string.Join('\u0001', arguments),
                        when => [ConditionalReports.Describe(when) + arguments[0], .. arguments.Skip(1)]);
                    return;
                }

                reported.Add(location);
                context.ReportDiagnostic(Diagnostic.Create(descriptor, location, [.. arguments]));
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>値の型に存在しないメンバーか、括弧を付けずに書いたメソッドかを判定する。</summary>
    /// <returns>修正の候補と、誤りにするコンパイラ。正しいか、特定できない場合は <see langword="null"/>。</returns>
    /// <remarks>配列のメンバーは HL0371、呼び出しでない <c>.mips</c> と <c>.sample</c> は HL0372、数値の成分は <see cref="MemberAccessAnalyzer"/> が報告する。</remarks>
    private static (string Hint, HlslCompilerSet Rejecting)? FindMissing(ShaderCompilation compilation, HlslValueType owner, MemberAccessExpressionSyntax member, bool called)
    {
        string name = member.Name;

        if (owner.IsArray || (!called && name is "mips" or "sample"))
        {
            return null;
        }

        if (Samplers.Contains(owner.Name) || (called && compilation.TypeSystem.TryDescribeNumeric(owner.Name, out _)))
        {
            return ("この型にはメソッドが存在しません。", HlslCompilerSet.Both);
        }

        if (!HlslMethodSignatures.Types.TryGetValue(owner.Name, out FrozenDictionary<string, MethodOverload[]>? methods))
        {
            return null;
        }

        if (!methods.ContainsKey(name))
        {
            return (methods.Count > MaxListedMethods ? "メソッドの名前を確認してください。" : $"使用できるメソッドは {string.Join("・", methods.Keys.Order(StringComparer.Ordinal))} です。", HlslCompilerSet.Both);
        }

        if (!called)
        {
            return IsTypeArgumentStart(member)
                ? ($"'{name}' はメソッドです。FXC では、メソッドに型引数を指定できません。", HlslCompilerSet.Fxc)
                : ($"'{name}' はメソッドです。引数を括弧で囲んで呼び出してください。", HlslCompilerSet.Both);
        }

        return DxcOnlyMethods.Contains(name) ? ("FXC では使用できません。", HlslCompilerSet.Fxc) : null;
    }

    /// <summary>型引数の並び (<c>Load&lt;float[3]&gt;(0)</c>) を、比較の式として解析したものか。</summary>
    /// <remarks>キャストや二項演算の右辺にあるメソッド (<c>(float4)b.Load&lt;float4&gt;(0)</c>) は、それらを含む式が <c>&lt;</c> の左辺になる。</remarks>
    private static bool IsTypeArgumentStart(MemberAccessExpressionSyntax member)
        => member.Ancestors()
            .TakeWhile(a => a is ExpressionSyntax)
            .OfType<BinaryExpressionSyntax>()
            .Any(b => b.OperatorToken.Text == "<" && b.Left.Span.End == member.Span.End);

    /// <summary>静的なメソッドを呼び出す <c>dx::HitObject</c> か。</summary>
    private static bool IsHitObject(ExpressionSyntax target) => target is MemberAccessExpressionSyntax { Name: "HitObject", Target: IdentifierExpressionSyntax { Name: "dx" } };

    private static FrozenSet<string> Set(params string[] items) => items.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>受け付けない引数。</summary>
    /// <param name="Place">報告する位置。</param>
    /// <param name="Message">メソッドの名前に続く文。</param>
    private sealed record Finding(Location? Place, string Message);

    /// <summary>メソッドの呼び出し 1 つ。</summary>
    private sealed class Call(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        HlslAggregateTypes types,
        InvocationExpressionSyntax invocation,
        MemberAccessExpressionSyntax method,
        HlslValueType owner)
    {
        private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
        private readonly ExpressionSyntax[] _arguments = [.. invocation.ArgumentExpressions];
        private readonly HlslValueType?[] _types = [.. invocation.ArgumentExpressions.Select(types.TypeOf)];

        private readonly HlslWriteTarget _writes = new(compilation, program);

        /// <summary>エントリポイントから到達する関数の中の呼び出しか。DXC は、変数でない値への書き込みなどを、到達する関数の中でだけ誤りにする。</summary>
        private readonly Lazy<bool> _isReached = new(() => compilation.GetReachableFunctions(program) is { } reachable
            && invocation.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } function
            && reachable.Contains(function));

        /// <summary>要素の型。宣言から特定できない場合は <see langword="null"/>。</summary>
        private readonly string? _element = ElementOf(compilation.GetExpressionTypeBinder(program), method.Target);

        /// <summary>コンパイラが、どの多重定義でも受け付けない引数を探す。</summary>
        public Finding? Find(MethodOverload[] overloads, HlslCompilerSet compiler)
        {
            if (invocation.HasTypeArguments && DescribeTypeArguments(compiler) is { } invalid)
            {
                return new Finding(method.NameToken.GetLocation(), invalid);
            }

            MethodOverload[] candidates = [.. overloads.Where(o => o.Parameters.Length == _arguments.Length)];

            if (candidates.Length == 0)
            {
                string counts = string.Join("・", overloads.Select(o => o.Parameters.Length).Distinct().Order());
                return new Finding(method.NameToken.GetLocation(), $"に {_arguments.Length} 個の引数を渡すことはできません。渡せる引数の数は {counts} 個です。");
            }

            int[][] rejected = [.. candidates.Select(c => Enumerable.Range(0, _arguments.Length).Where(i => !Accepts(c.Parameters[i], i, compiler)).ToArray())];

            if (rejected.Any(r => r.Length == 0))
            {
                return FindElement(compiler);
            }

            foreach (int index in rejected[0].Where(i => rejected.All(r => r.Contains(i))))
            {
                string expected = string.Join("か、", candidates.Select(c => Describe(c.Parameters[index])).Distinct());
                string value = _types[index] is { } type ? $"{type} の値" : "変数でない値";
                return new Finding(_arguments[index].GetLocation(), $"の第 {index + 1} 引数に{(value.StartsWith("変数", StringComparison.Ordinal) ? value : " " + value)}を渡すことはできません。{expected}を渡してください。");
            }

            return new Finding(method.NameToken.GetLocation(), $"に、引数の型の組 ({string.Join(", ", _types.Select(t => t?.ToString() ?? "?"))}) を受け付ける多重定義は存在しません。");
        }

        /// <summary>メソッドに指定した型引数 (<c>Load&lt;T&gt;</c>) の誤り。</summary>
        private string? DescribeTypeArguments(HlslCompilerSet compiler)
        {
            // DXC は、空の型引数を、書いていないものとして扱う。
            if (compiler == HlslCompilerSet.Dxc && invocation.TypeArgumentTokens.IsEmpty)
            {
                return null;
            }

            if (compiler == HlslCompilerSet.Fxc
                || method.Name is not ("Load" or "Store")
                || owner.Name is not ("ByteAddressBuffer" or "RWByteAddressBuffer" or "RasterizerOrderedByteAddressBuffer"))
            {
                return "に型引数を指定することはできません。";
            }

            ImmutableArray<ShaderSyntaxToken> tokens = invocation.TypeArgumentTokens;
            string first = (tokens is [_, { Kind: ShaderSyntaxKind.ColonColonToken }, .., { } qualified] ? qualified : tokens.FirstOrDefault())?.Text ?? string.Empty;
            bool several = tokens is [_, { Kind: ShaderSyntaxKind.CommaToken }, ..];

            return several || first == "string" || (first == "void" && _isReached.Value) || tokens is [{ Kind: ShaderSyntaxKind.NumericLiteralToken }]
                   || new RestrictedTypePlacementAnalyzer.RestrictedTypes(compilation, program).FindObject(tokens) is not null
                   || ResourceElementTypeAnalyzer.IsResource(first)
                   || ResourceElementTypeAnalyzer.FindResource(compilation, program, invocation, first) is not null
                ? "の型引数には、数値の型か、リソースを含まない構造体を 1 つだけ指定してください。"
                : null;
        }

        /// <summary>メソッドが、テクスチャの要素の型を扱えるかを検査する。</summary>
        private Finding? FindElement(HlslCompilerSet compiler)
        {
            if (!compilation.TypeSystem.TryDescribeNumeric(_element, out ShaderNumericShape shape))
            {
                return null;
            }

            bool samples = method.Name.StartsWith("Sample", StringComparison.Ordinal);
            string? problem = null;

            if (compiler == HlslCompilerSet.Fxc)
            {
                if (shape.BaseName == "double" && (samples || method.Name.StartsWith("Gather", StringComparison.Ordinal) || method.Name.StartsWith("Calculate", StringComparison.Ordinal))
                    && method.Name != "SampleGrad")
                {
                    problem = "要素が double のテクスチャでは使用できません。";
                }
            }
            else if (method.Name == "GatherRaw")
            {
                problem = shape.Kind == ShaderNumericKind.Scalar && shape.BaseName is "uint" or "uint32_t" or "uint16_t" or "uint64_t" or "dword"
                    ? null
                    : "要素が uint16_t・uint・uint64_t のテクスチャだけで使用できます。";
            }
            else if (samples && IsInteger(shape.BaseName))
            {
                // シェーダーモデル 6.7 以降の Sample は、整数のテクスチャを受け付ける。
                if (method.Name.StartsWith("SampleCmp", StringComparison.Ordinal) || shape.BaseName == "bool")
                {
                    problem = $"要素が {_element} のテクスチャでは使用できません。";
                }
                else if (HlslShaderModels.Of(program) is < 67)
                {
                    problem = $"要素が {_element} のテクスチャで使用できるのは、シェーダーモデル 6.7 以降です。Load を使用してください。";
                }
            }

            return problem is null ? null : new Finding(method.NameToken.GetLocation(), "は、" + problem);
        }

        private static bool IsInteger(string name)
            => name is "bool" or "int" or "uint" or "dword" or "min16int" or "min12int" or "min16uint"
                or "int16_t" or "uint16_t" or "int32_t" or "uint32_t" or "int64_t" or "uint64_t";

        private bool Accepts(MethodParameter parameter, int index, HlslCompilerSet compiler)
        {
            bool written = parameter.Usage != IntrinsicParameterUsage.In;

            if (written && _writes.Describe(_arguments[index], null) is { } problem)
            {
                // const の変数などへの書き込みは HL0365 が報告する。DXC の IsValue は、変数でない値をどの形でも含む。
                return !problem.IsValue || (compiler == HlslCompilerSet.Fxc ? !problem.Rejecting.HasFlag(HlslCompilerSet.Fxc) : !_isReached.Value);
            }

            if (_types[index] is not { } type)
            {
                return true;
            }

            if (type.IsArray && parameter.ComponentClass is "ray_desc" or "acceleration_struct" or "RayQuery" or "DxHitObject" or "udt")
            {
                return false;
            }

            ShaderNumericKind? kind = null;
            string component = string.Empty;

            if (!type.IsArray && compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape))
            {
                (kind, component) = (shape.Kind, shape.BaseName);
            }
            else if (!type.IsArray && _binder.TryGetEnum(type.Name, out _))
            {
                (kind, component, shape) = (ShaderNumericKind.Scalar, type.Name, default);
            }
            else
            {
                shape = default;
            }

            bool resource = ResourceElementTypeAnalyzer.IsResource(type.Name) || Samplers.Contains(type.Name) || LegacySamplers.Contains(type.Name);

            if (kind is null && !resource && !types.IsAggregate(type))
            {
                return true;
            }

            if (parameter.ComponentClass == "element")
            {
                return _element is null ? compiler == HlslCompilerSet.Dxc || !type.IsArray : AcceptsValue(_element, type, kind, resource, compiler);
            }

            switch (parameter.ComponentClass)
            {
                case "sampler":
                    return !type.IsArray && type.Name is "SamplerState" or "sampler";

                case "sampler_cmp":
                    return !type.IsArray && type.Name == "SamplerComparisonState";

                case "any_sampler":
                    return !type.IsArray && (type.Name is "SamplerState" or "sampler" || (compiler == HlslCompilerSet.Dxc && type.Name == "SamplerComparisonState" && (HlslShaderModels.Of(program) is not < 68 || !_isReached.Value)));

                case "acceleration_struct":
                    return type is { IsArray: false, Name: "RaytracingAccelerationStructure" };

                case "ray_desc":
                    return type is { IsArray: false, Name: "RayDesc" };

                case "RayQuery":
                    return type.Name == "RayQuery";

                case "DxHitObject":
                    return type.Name == "HitObject";

                case "udt":
                    return kind is null && !resource;

                case "function" when compiler == HlslCompilerSet.Fxc:
                    return kind == ShaderNumericKind.Scalar;

                case "function" when resource || ResourceElementTypeAnalyzer.FindResource(compilation, program, invocation, type.Name) is not null:
                    return !_isReached.Value;

                case "function":
                    return invocation.TypeArgumentTokens is not [{ Kind: ShaderSyntaxKind.IdentifierToken } single]
                           || AcceptsValue(single.Text, type, kind, resource, compiler);
            }

            if (kind is null)
            {
                return false;
            }

            if (written)
            {
                return kind == ShaderNumericKind.Scalar
                    && (parameter.ComponentClass != "uint_only" || component is "uint" or "uint32_t" or "dword");
            }

            return kind switch
            {
                ShaderNumericKind.Scalar => true,
                ShaderNumericKind.Vector when compiler == HlslCompilerSet.Fxc && parameter.Components <= 1 => !IsStrictScalarInFxc(),
                ShaderNumericKind.Vector => parameter.Components > 0 && shape.Rows * shape.Columns >= parameter.Components,
                _ => false,
            };
        }

        private bool IsStrictScalarInFxc()
            => StrictScalarTypes.Contains(owner.Name)
               || method.Name == "GetDimensions"
               || (_arguments.Length == 3 && owner.Name is "TextureCube" or "TextureCubeArray" && method.Name is "SampleCmp" or "SampleCmpLevelZero");

        /// <summary>要素の型 (<c>Append</c>) か型引数の型 (<c>Store&lt;T&gt;</c>) の仮引数が、値を受け付けるか。</summary>
        private bool AcceptsValue(string target, HlslValueType type, ShaderNumericKind? kind, bool resource, HlslCompilerSet compiler)
        {
            if (compiler == HlslCompilerSet.Fxc && type.IsArray)
            {
                return false;
            }

            HlslValueType element = new(target, []);
            bool numericElement = compilation.TypeSystem.TryDescribeNumeric(target, out _);

            if (!numericElement && !types.IsAggregate(element))
            {
                return true;
            }

            if (resource)
            {
                return false;
            }

            if (kind is not null)
            {
                return numericElement && (_binder.TryGetEnum(type.Name, out _) || compilation.TypeSystem.IsConvertible(type.Name, target));
            }

            if (compiler == HlslCompilerSet.Dxc && !type.IsArray && !numericElement && type.Name != target)
            {
                if (DerivesFrom(type.Name, target))
                {
                    return !_isReached.Value;
                }

                if (!program.Tree.Hlsl().Features.ImplicitUserTypeConversion)
                {
                    return false;
                }
            }

            return types.IsConvertible(type, element) != false;
        }

        private bool DerivesFrom(string name, string ancestor)
        {
            for (int depth = 0; depth < 8; depth++)
            {
                if (program.Structs.FirstOrDefault(s => s.Name == name)?.BaseTypeName is not { } parent)
                {
                    return false;
                }

                if (parent == ancestor)
                {
                    return true;
                }

                name = parent;
            }

            return false;
        }

        private string Describe(MethodParameter parameter) => parameter switch
        {
            { ComponentClass: "sampler" } => "SamplerState",
            { ComponentClass: "sampler_cmp" } => "SamplerComparisonState",
            { ComponentClass: "any_sampler" } => "SamplerState",
            { ComponentClass: "acceleration_struct" } => "RaytracingAccelerationStructure",
            { ComponentClass: "ray_desc" } => "RayDesc の値",
            { ComponentClass: "RayQuery" } => "RayQuery",
            { ComponentClass: "DxHitObject" } => "dx::HitObject",
            { ComponentClass: "udt" } => "構造体の値",
            { ComponentClass: "element" } => $"{_element} の値",
            { ComponentClass: "function" } => "スカラーの値",
            { Usage: not IntrinsicParameterUsage.In, ComponentClass: "uint_only" } => "uint の変数",
            { Usage: not IntrinsicParameterUsage.In } => "スカラーの変数",
            { Components: 0 or 1 } => "スカラーの値",
            _ => $"{parameter.Components} 成分のベクトル",
        };

        private static string? ElementOf(ExpressionTypeBinder binder, ExpressionSyntax target) => target switch
        {
            ParenthesizedExpressionSyntax parenthesized => ElementOf(binder, parenthesized.Expression),
            ElementAccessExpressionSyntax element => ElementOf(binder, element.Target),
            IdentifierExpressionSyntax identifier => binder.ResolveName(identifier).Candidates is [{ Type.TemplateArgument: var argument }] ? argument : null,
            _ => null,
        };
    }
}
