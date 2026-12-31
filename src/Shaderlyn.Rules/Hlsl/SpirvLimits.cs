using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>SPIR-V への変換を誤りにする DXC のバージョン。</summary>
[Flags]
internal enum SpirvVersions
{
    /// <summary>1.6 だけ。</summary>
    Oldest = 1,

    /// <summary>1.7 と 1.8 だけ。</summary>
    Middle = 2,

    /// <summary>1.10 だけ。</summary>
    New = 4,

    /// <summary>1.8 以前だけ。</summary>
    Old = Oldest | Middle,

    /// <summary>確認したすべてのバージョン。</summary>
    All = Old | New,
}

/// <summary>DXC が SPIR-V を出力する場合に誤りにする書き方を探す。DXIL を出力する場合は、どれも使用できる。</summary>
/// <remarks>規則は、Unity 6.3 と 6.6 に付属する DXC と、DXC 1.8・1.10 の実測に基づく。</remarks>
internal sealed partial class SpirvLimits(ShaderCompilation compilation, AnalyzedProgram program, HlslAggregateTypes types)
{
    private const int MaxDepth = 8;

    /// <summary>使用できない組み込み関数。値は、DXC 1.10 で使用できるか。</summary>
    private static readonly FrozenDictionary<string, bool> Functions = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["AddUint64"] = false,
        ["GetRenderTargetSampleCount"] = false,
        ["GetRenderTargetSamplePosition"] = false,
        ["InterlockedCompareStoreFloatBitwise"] = false,
        ["InterlockedCompareExchangeFloatBitwise"] = false,
        ["abort"] = false,
        ["dot2add"] = true,
        ["EvaluateAttributeCentroid"] = true,
        ["EvaluateAttributeAtSample"] = true,
        ["EvaluateAttributeSnapped"] = true,
        ["QuadAny"] = true,
        ["QuadAll"] = true,
        ["WaveMatch"] = true,
        ["WaveMultiPrefixSum"] = true,
        ["WaveMultiPrefixProduct"] = true,
        ["WaveMultiPrefixCountBits"] = true,
        ["WaveMultiPrefixBitAnd"] = true,
        ["WaveMultiPrefixBitOr"] = true,
        ["WaveMultiPrefixBitXor"] = true,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>使用できない、リソースのメソッド。値は、DXC 1.10 で使用できるか。</summary>
    private static readonly FrozenDictionary<string, bool> Methods = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["GatherCmpGreen"] = false,
        ["GatherCmpBlue"] = false,
        ["GatherCmpAlpha"] = false,
        ["WriteSamplerFeedback"] = false,
        ["WriteSamplerFeedbackBias"] = false,
        ["WriteSamplerFeedbackGrad"] = false,
        ["WriteSamplerFeedbackLevel"] = false,
        ["InterlockedExchangeFloat"] = false,
        ["InterlockedCompareExchangeFloatBitwise"] = false,
        ["InterlockedCompareStoreFloatBitwise"] = false,
        ["SampleCmpLevel"] = true,
        ["SampleCmpBias"] = true,
        ["SampleCmpGrad"] = true,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>行と列が 2 つ以上の行列に使用できない二項演算子。</summary>
    private static readonly FrozenSet<string> MatrixOperators = new[]
    {
        "==", "!=", "<", ">", "<=", ">=", "<<", ">>", "&", "|", "^", ",",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>32 ビットの整数にだけ使用できる組み込み関数。値は、DXC 1.10 で 32 ビット以外にも使用できるか。</summary>
    private static readonly FrozenDictionary<string, bool> BitFunctions = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["firstbitlow"] = false,
        ["firstbithigh"] = false,
        ["countbits"] = true,
        ["reversebits"] = true,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> CountedBuffers =
        new[] { "RWStructuredBuffer", "AppendStructuredBuffer", "ConsumeStructuredBuffer" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>実引数が定数でも、SPIR-V への変換では結果が定数にならない組み込み関数と、そのバージョン。</summary>
    private static readonly FrozenDictionary<string, SpirvVersions> UnfoldedFunctions = new Dictionary<string, SpirvVersions>(StringComparer.Ordinal)
    {
        ["reversebits"] = SpirvVersions.Old,
        ["transpose"] = SpirvVersions.Oldest,
    }
        .Concat("abs all any ceil cosh countbits cross ddx ddy degrees determinant distance f16tof32 f32tof16 faceforward firstbithigh firstbitlow floor fmod frac fwidth isfinite isinf isnan length modf msad4 normalize radians reflect refract round rsqrt sign sinh smoothstep step tanh trunc"
            .Split(' ').Select(n => KeyValuePair.Create(n, SpirvVersions.All)))
        .ToFrozenDictionary(StringComparer.Ordinal);

    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);

    /// <summary>誤りになる書き方 1 つ。</summary>
    /// <param name="Node">誤りのあるノード。</param>
    /// <param name="At">報告する位置。</param>
    /// <param name="Message">誤りの説明と修正方法。</param>
    /// <param name="Versions">誤りにする DXC。</param>
    internal readonly record struct Limit(ShaderSyntaxNode Node, Location? At, string Message, SpirvVersions Versions);

    /// <summary>関数の外の宣言のうち、使用しない場合も誤りになるものを探す。</summary>
    public IEnumerable<Limit> InDeclarations()
    {
        foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
        {
            foreach (Limit found in FindMatrices(declaration).Concat(FindPackOffsets(declaration)))
            {
                yield return found;
            }

            if (declaration is VariableDeclarationSyntax variable && !variable.HasModifier("static") && !variable.HasModifier("groupshared"))
            {
                if (IsMixed(variable.Type.Name))
                {
                    yield return At(variable, variable.Variables.FirstOrDefault()?.NameToken,
                        $"リソースと数値の両方を含む構造体 '{variable.Type.Name}' の変数は、関数の外で宣言できません。リソースを構造体の外で宣言してください。");
                }

                if (InElement(variable.Type) is { Unused: not 0 } element)
                {
                    yield return At(variable, variable.Variables.FirstOrDefault()?.NameToken, $"{variable.Type.Name} の要素に、{element.Reason}", element.Unused);
                }

                foreach (VariableDeclaratorSyntax declarator in variable.Variables.Where(v => v.IsArray && CountedBuffers.Contains(variable.Type.Name)))
                {
                    bool isNested = ShaderSyntaxFacts.CountArrayDimensions(declarator.AllArrayRanks) > 1;
                    yield return At(declarator, declarator.NameToken,
                        $"{variable.Type.Name} の{(isNested ? "多次元の" : string.Empty)}配列は宣言できません。{(isNested ? "1 次元の配列にするか、" : string.Empty)}要素ごとに変数を宣言してください。", isNested ? SpirvVersions.All : SpirvVersions.Old);
                }
            }
        }

        foreach (ConstantBufferDeclarationSyntax buffer in program.Tree.Root.DescendantNodesAndSelf().OfType<ConstantBufferDeclarationSyntax>())
        {
            foreach (NamespaceDeclarationSyntax scope in buffer.Members.OfType<NamespaceDeclarationSyntax>())
            {
                yield return At(scope, scope.DescendantTokens().FirstOrDefault(), "定数バッファーの中で名前空間を宣言できません。変数の名前に接頭辞を付けてください。");
            }
        }

        // 名前空間の宣言を取り込む using。
        foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
        {
            ImmutableArray<ShaderSyntaxToken> tokens = node switch
            {
                IncompleteDeclarationSyntax declaration => declaration.Tokens,
                IncompleteStatementSyntax statement => statement.Tokens,
                _ => [],
            };

            if (DeclaredBy(node) is { } unsupported && !node.Ancestors().Any(a => a is FunctionDeclarationSyntax or StructDeclarationSyntax or TemplateDeclarationSyntax))
            {
                yield return unsupported;
            }

            if (tokens is [{ Text: "using" } keyword, _, { Text: not "=" }, ..])
            {
                yield return At(node, keyword, "名前空間を取り込む using は使用できません。名前空間を付けた名前 (n::Name) で書いてください。", SpirvVersions.Old);
            }
        }
    }

    /// <summary>変換できない宣言。構造体の中と、到達しない関数の中では使用できる。</summary>
    /// <remarks>1.6 は、型の別名の <c>using</c> そのものを認識しないため、対象に含めない。</remarks>
    private static Limit? DeclaredBy(ShaderSyntaxNode node)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = node switch
        {
            IncompleteDeclarationSyntax declaration => declaration.Tokens,
            IncompleteStatementSyntax statement => statement.Tokens,
            _ => [],
        };

        return tokens switch
        {
            [{ Text: "using" } keyword, _, { Text: "=" }, ..] => At(node, keyword, "using による型の別名は使用できません。typedef を使用してください。", SpirvVersions.Middle),
            [{ Text: "_Static_assert" or "static_assert" } keyword, { Kind: ShaderSyntaxKind.OpenParenToken }, ..] => At(node, keyword, $"{keyword.Text} は使用できません。#if !defined(SHADER_API_VULKAN) などで分けてください。"),
            _ => null,
        };
    }

    /// <summary>エントリポイントから到達する関数の中で、誤りになる書き方を探す。</summary>
    public IEnumerable<Limit> InFunction(FunctionDeclarationSyntax function, HlslConstantEvaluator constants)
    {
        if (function.ModifierTokens.FirstOrDefault(m => m.Text == "export") is { } exported)
        {
            yield return At(function, exported, "export を付けた関数は、エントリポイントを指定するコンパイルで使用できません。export を削除してください。", SpirvVersions.Middle | SpirvVersions.New);
        }

        foreach (ShaderSyntaxNode node in function.Body?.DescendantNodesAndSelf() ?? [])
        {
            Limit? found = node switch
            {
                InvocationExpressionSyntax call => InLoadedMatrix(call, function, constants) ?? InCall(call, constants),
                BinaryExpressionSyntax { OperatorToken.Text: "," } comma when IsFullMatrix(comma.Left) && IsVector(comma.Right)
                    => At(comma, comma.OperatorToken, "左側が行列の場合に、演算子 ',' は使用できません。別の文に分けてください。"),
                VariableDeclaratorSyntax { IsArray: false, Initializer: InitializerListExpressionSyntax list, Parent: VariableDeclarationSyntax declared } when StructureOf(declared.Type.Name) is { Keyword.Text: "class" }
                    => At(list, list.DescendantTokens().FirstOrDefault(), $"class で宣言した型 '{declared.Type.Name}' の変数は、{{ }} で初期化できません。struct で宣言するか、メンバーごとに代入してください。"),
                BinaryExpressionSyntax binary when MatrixOperators.Contains(binary.OperatorToken.Text) => InBinary(binary),
                AssignmentExpressionSyntax { OperatorToken.Text: "<<=" or ">>=" or "&=" or "|=" or "^=" } compound when IsFullMatrix(compound.Left)
                    => At(compound, compound.OperatorToken, $"行列に演算子 '{compound.OperatorToken.Text}' は使用できません。行ごとに計算してください。"),
                PrefixUnaryExpressionSyntax { OperatorToken.Text: "~" or "!" } unary when IsFullMatrix(unary.Operand)
                    => At(unary, unary.OperatorToken, $"行列に演算子 '{unary.OperatorToken.Text}' は使用できません。行ごとに計算してください。"),
                ConditionalExpressionSyntax conditional when types.TypeOf(conditional.WhenTrue) is { IsArray: false } type && IsResource(type.Name) && InResourceCondition(conditional, function, constants) is { } chosen => chosen,
                ConditionalExpressionSyntax conditional when types.TypeOf(conditional.WhenTrue) is { IsArray: false } type && IsResource(type.Name) && constants.Evaluate(conditional.Condition) is null && !IsDecidedByCalls(conditional.Condition, function, constants)
                    => At(conditional, conditional.QuestionToken, "条件演算子でリソースを選べません。リソースを使用した結果を選んでください。", SpirvVersions.New),
                IdentifierExpressionSyntax { Name: "ResourceDescriptorHeap" or "SamplerDescriptorHeap" } heap when _binder.ResolveName(heap).Candidates.IsDefaultOrEmpty
                    => At(heap, heap.Identifier, $"{heap.Name} は使用できません。リソースを関数の外で宣言してください。", SpirvVersions.Old),
                VariableDeclaratorSyntax { IsArray: true, Initializer: InitializerListExpressionSyntax } array when array.Parent is VariableDeclarationSyntax list && IsResource(list.Type.Name)
                    => At(array, array.NameToken, $"{list.Type.Name} の配列を、関数の中で初期化できません。要素ごとに変数を使用してください。",
                        CountedBuffers.Contains(list.Type.Name) || list.Type.Name is "ByteAddressBuffer" or "RWByteAddressBuffer" ? SpirvVersions.All : SpirvVersions.Oldest),
                ElementAccessExpressionSyntax element when types.TypeOf(element.Target) is { IsArray: false, Name: "RasterizerOrderedStructuredBuffer" }
                        && element.FirstAncestorOrDefault<InvocationExpressionSyntax>()?.TargetName?.StartsWith("Interlocked", StringComparison.Ordinal) != true
                    => At(element, element.DescendantTokens().First(), "RasterizerOrderedStructuredBuffer の要素は読み書きできません。RasterizerOrderedByteAddressBuffer か RasterizerOrderedBuffer を使用してください。", SpirvVersions.New),
                VariableDeclaratorSyntax { IsArray: false, Initializer: { } value and not InitializerListExpressionSyntax, Parent: VariableDeclarationSyntax holder } when InSingleConversion(value, new HlslValueType(holder.Type.Name, []), value) is { } widened => widened,
                AssignmentExpressionSyntax { OperatorToken.Text: "=" } stored when InSingleConversion(stored, types.TypeOf(stored.Left), stored.Right) is { } widened => widened,
                AssignmentExpressionSyntax written when CastIn(written.Left) is { } cast => At(cast, cast, "型変換した式には代入できません。変数の成分 (v.xyz など) に代入してください。"),
                AssignmentExpressionSyntax { OperatorToken.Text: "=" } copied when InBufferCopy(copied) is { } copy => copy,
                VariableDeclaratorSyntax { IsArray: true, Initializer: { } source and not InitializerListExpressionSyntax } copied when InBufferArray(copied, source) is { } copy => copy,
                AssignmentExpressionSyntax { OperatorToken.Text: "=" } assignment => InResourceAssignment(assignment, function, constants),
                PostfixUnaryExpressionSyntax postfix => InPostfix(postfix),
                CastExpressionSyntax cast => InCast(cast),
                InitializerListExpressionSyntax list when list.Parent is not InitializerListExpressionSyntax => InInitializer(list),
                IdentifierExpressionSyntax value when InStaticUse(value) is { } use => use,
                MemberAccessExpressionSyntax read when InReturnedView(read) is { } view => view,
                MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken or ShaderSyntaxKind.DotToken } member when InStaticMember(member) is { } use => use,
                ReturnStatementSyntax returned => InReturn(returned, function, constants),
                ExpressionSyntax read when ViewOf(read) is { } view => InViewCopy(read, view.Structure, view.IsElement),
                IncompleteDeclarationSyntax or IncompleteStatementSyntax => DeclaredBy(node),
                _ => null,
            };

            if (found is { } limit)
            {
                yield return limit;
            }
        }

        foreach (Limit view in InViewParameters(function))
        {
            yield return view;
        }
    }

    /// <summary>関数が使用する、関数の外の変数のうち、誤りになる宣言を探す。</summary>
    /// <param name="functions">エントリポイントから到達する関数。</param>
    public IEnumerable<Limit> InUsedVariables(IEnumerable<FunctionDeclarationSyntax> functions)
    {
        ILookup<ShaderSyntaxNode, IdentifierExpressionSyntax> used = functions.SelectMany(f => f.DescendantNodesAndSelf()).OfType<IdentifierExpressionSyntax>()
            .Select(i => (Use: i, Resolved: _binder.ResolveName(i))).Where(p => p.Resolved is { Kind: DeclaredNameKind.Global, Candidates: [_] })
            .ToLookup(p => p.Resolved.Candidates[0].Declarator, p => p.Use);

        // 関数の外の変数は、1 つの定数バッファーにまとめられる。
        VariableDeclarationSyntax[] globals = [.. program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>()
            .Where(v => !v.HasModifier("static") && !v.HasModifier("groupshared") && compilation.TypeSystem.TryDescribeNumeric(v.Type.Name, out _))];

        foreach (Limit member in FindMemberDefinitions(functions, used))
        {
            yield return member;
        }

        foreach (Limit unaligned in program.Tree.Root.Declarations.SelectMany(d => FindDoubleMatrices(d, used)).Concat(globals.SelectMany(g => g.Variables).Any(used.Contains) ? FindOverlappingMatrices(globals) : []))
        {
            yield return unaligned;
        }

        foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
        {
            if (declaration is ConstantBufferDeclarationSyntax buffer && buffer.Fields.SelectMany(f => f.Variables).Any(v => used.Contains(v)))
            {
                foreach (VariableDeclarationSyntax field in buffer.Fields.Where(f => IsResource(f.Type.Name)))
                {
                    yield return At(field, field.Variables.FirstOrDefault()?.NameToken, $"定数バッファーの中で、{field.Type.Name} は宣言できません。関数の外で宣言してください。", SpirvVersions.Oldest);
                }

                foreach (VariableDeclarationSyntax field in buffer.Fields.Where(f => HoldsResource(f.Type.Name, 0) && !IsResource(f.Type.Name)))
                {
                    yield return At(field, field.Variables.FirstOrDefault()?.NameToken,
                        $"定数バッファーの中で、リソースを含む構造体 '{field.Type.Name}' の変数は宣言できません。リソースを関数の外で宣言してください。");
                }
            }

            foreach (VariableDeclaratorSyntax inner in declaration.DescendantNodesAndSelf().OfType<ConstantBufferDeclarationSyntax>().Where(b => b.Ancestors().Any(a => a is ConstantBufferDeclarationSyntax))
                .SelectMany(b => b.Fields).SelectMany(f => f.Variables).Where(used.Contains))
            {
                yield return At(inner, inner.NameToken, $"定数バッファーの中に宣言した定数バッファーの変数 '{inner.Name}' は使用できません。2 つの定数バッファーを分けて宣言してください。");
            }

            foreach (VariableDeclaratorSyntax copied in declaration is VariableDeclarationSyntax buffers && buffers.HasModifier("static") ? buffers.Variables.Where(v => v.IsArray && used.Contains(v)) : [])
            {
                if (copied.Initializer is { } source and not InitializerListExpressionSyntax && InBufferArray(copied, source) is { } copy)
                {
                    yield return copy;
                }
            }

            if (declaration is VariableDeclarationSyntax shared && shared.HasModifier("static") && IsResource(shared.Type.Name)
                && shared.Variables.FirstOrDefault(v => v is { IsArray: true, Initializer: InitializerListExpressionSyntax } && used.Contains(v)) is { } holder)
            {
                yield return At(holder, holder.NameToken, $"{shared.Type.Name} の配列を初期化できません。要素ごとに変数を使用してください。",
                    CountedBuffers.Contains(shared.Type.Name) || shared.Type.Name is "ByteAddressBuffer" or "RWByteAddressBuffer" ? SpirvVersions.All : SpirvVersions.Oldest);
            }

            foreach (InitializerListExpressionSyntax list in declaration is VariableDeclarationSyntax constant ? constant.Variables.Where(used.Contains).Select(v => v.Initializer).OfType<InitializerListExpressionSyntax>() : [])
            {
                if (InInitializer(list) is { } initialized)
                {
                    yield return initialized;
                }
            }

            if (declaration is not VariableDeclarationSyntax variable || variable.HasModifier("static") || variable.HasModifier("groupshared"))
            {
                continue;
            }

            foreach (VariableDeclaratorSyntax declarator in variable.Variables.Where(v => used.Contains(v)))
            {
                if (InElement(variable.Type) is { } element && (element.Used & ~element.Unused) is not 0 and var remaining)
                {
                    yield return At(declarator, declarator.NameToken, $"{variable.Type.Name} の要素に、{element.Reason}", remaining);
                }

                if (variable.Type is { Name: "ConstantBuffer" or "TextureBuffer", TemplateArguments: [{ } content] } && HoldsResource(content.Text, 0))
                {
                    yield return At(declarator, declarator.NameToken, $"{variable.Type.Name} の型引数に、リソースを含む構造体 '{content.Text}' は使用できません。リソースを関数の外で宣言してください。");
                }

                if ((IsResource(variable.Type.Name) || variable.Type.Name is "ConstantBuffer" or "TextureBuffer") && !CountedBuffers.Contains(variable.Type.Name) && ShaderSyntaxFacts.CountArrayDimensions(declarator.AllArrayRanks) > 1
                    && used[declarator].Any(IsElementRead))
                {
                    yield return At(declarator, declarator.NameToken, $"{variable.Type.Name} の多次元の配列は使用できません。1 次元の配列にしてください。",
                        declarator.AllArrayRanks is [{ Text: "[" }, { Text: "]" }, ..] ? SpirvVersions.All : SpirvVersions.Old);
                }
            }
        }
    }

    /// <summary>エントリポイントの入出力の、誤りになる宣言を探す。</summary>
    public IEnumerable<Limit> InEntry(FunctionDeclarationSyntax entry, HlslShaderStage stage)
    {
        List<(EntryElement Element, bool IsOutput)> elements = [];
        int signature = 0;
        Dictionary<string, (int Signature, EntryElement Element)> streams = new(StringComparer.Ordinal);

        foreach ((bool isOutput, ImmutableArray<EntryElement> own) in new EntrySemantics(compilation, program).SignaturesOf(entry, stage))
        {
            signature++;
            elements.AddRange(own.Select(e => (e, isOutput)));

            if (stage == HlslShaderStage.Geometry && isOutput)
            {
                foreach (EntryElement element in own.Where(e => e.Condition.IsAlways && !e.Name.StartsWith("SV_", StringComparison.Ordinal)))
                {
                    if (!streams.TryAdd(element.Name + element.Index.ToString(CultureInfo.InvariantCulture), (signature, element))
                        && streams[element.Name + element.Index.ToString(CultureInfo.InvariantCulture)] is var first && first.Signature != signature)
                    {
                        yield return At(element.Semantic, element.Semantic.NameToken, $"複数の出力ストリームで、同じセマンティクス '{element.Semantic.Name}' は使用できません。別の名前にしてください。");
                    }
                }
            }
        }

        foreach ((EntryElement element, bool isOutput) in elements)
        {
            if (!isOutput && InThreadId(entry, element) is { } id)
            {
                yield return id;
            }

            if (element.Name == "SV_ISFRONTFACE" && stage == HlslShaderStage.Pixel && element.Shape is { BaseName: not "bool" })
            {
                yield return At(element.Semantic, element.Semantic.NameToken, "SV_IsFrontFace の型には bool を使用してください。");
            }
            else if (element.Name == "SV_CULLPRIMITIVE" && stage == HlslShaderStage.Pixel && !isOutput)
            {
                yield return At(element.Semantic, element.Semantic.NameToken, "SV_CullPrimitive は、ピクセルシェーダーの入力には使用できません。");
            }
            else if (element.Name == "SV_SHADINGRATE" && stage == HlslShaderStage.Mesh && isOutput)
            {
                yield return At(element.Semantic, element.Semantic.NameToken, "SV_ShadingRate は、メッシュシェーダーの出力には使用できません。", SpirvVersions.Old);
            }
            else if (element.Shape is { BaseName: "bool" } && stage == HlslShaderStage.Mesh && isOutput)
            {
                yield return At(element.Semantic, element.Semantic.NameToken, "メッシュシェーダーの出力に bool は使用できません。uint を使用してください。", SpirvVersions.Old);
            }
        }

        if (stage is HlslShaderStage.Vertex or HlslShaderStage.Pixel)
        {
            foreach (Limit array in FindBoolArrays(entry, entry.ReturnType.Name != "void"))
            {
                yield return array;
            }
        }

        SpirvLocations locations = new(compilation, program);

        foreach (ShaderSyntaxToken variable in locations.FindUnnamedArrays(entry, stage))
        {
            yield return At(entry, variable, $"エントリポイントの入出力に使用する構造体の配列 '{variable.Text}' には、セマンティクスが必要です。");
        }

        foreach ((SemanticSyntax semantic, ShaderSyntaxToken variable, SpirvVersions versions) in locations.FindOverlaps(entry, stage))
        {
            yield return At(semantic, semantic.NameToken, $"構造体の配列 '{variable.Text}' の location が、ほかの入出力と重複します。配列を分けて宣言するか、すべての入出力に [[vk::location]] を指定してください。", versions);
        }

        foreach (ParameterSyntax parameter in entry.ParameterList)
        {
            string[] modifiers = [.. parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Select(t => t.Text)];

            if (IsMatrix(parameter.Type.Name, "bool") || StructureOf(parameter.Type.Name)?.Fields.Any(f => IsMatrix(f.Type.Name, "bool")) == true)
            {
                yield return At(parameter, parameter.NameToken, "エントリポイントの入出力に bool の行列は使用できません。ベクトルに分けてください。");
            }

            // DXIL では、構造体の配列のフィールドのセマンティクスに、番号を順に割り当てる。
            if (stage is HlslShaderStage.Vertex or HlslShaderStage.Pixel && parameter.IsArray && parameter.Semantics.IsEmpty && StructureOf(parameter.Type.Name) is not null)
            {
                yield return At(parameter, parameter.NameToken, $"構造体の配列の仮引数 '{parameter.Name}' には、セマンティクスが必要です。");
            }

            if (stage == HlslShaderStage.Geometry && parameter.Type.Name == "InputPatch")
            {
                yield return At(parameter, parameter.NameToken, "ジオメトリシェーダーの入力に InputPatch は使用できません。point・line・triangle などを付けた配列を使用してください。");
            }

            if (stage == HlslShaderStage.Mesh && modifiers.Contains("vertices") && compilation.TypeSystem.TryDescribeNumeric(parameter.Type.Name, out _))
            {
                yield return At(parameter, parameter.NameToken, "メッシュシェーダーの頂点の出力には、構造体の配列を使用してください。");
            }

            if (stage == HlslShaderStage.Mesh && modifiers.Contains("indices") && entry.Attributes.FirstOrDefault(a => a.Is("outputtopology")) is { } topology
                && topology.DescendantTokens().Any(t => t.Text == "\"point\"") && parameter.Type.Name != "uint")
            {
                yield return At(parameter, parameter.NameToken, "[outputtopology(\"point\")] を指定する場合は、indices の型に uint を使用してください。");
            }
        }

        if (stage == HlslShaderStage.Geometry && !entry.ParameterList.Any(p => p.IsArray || p.Type.Name == "InputPatch"))
        {
            yield return At(entry, entry.NameToken, "ジオメトリシェーダーには、point・line・triangle などを付けた入力の配列が必要です。");
        }

        if (stage == HlslShaderStage.Mesh)
        {
            foreach (string required in (string[])["vertices", "indices"])
            {
                if (!entry.ParameterList.Any(p => p.ModifierTokens.Concat(p.Type.ModifierTokens).Any(t => t.Text == required)))
                {
                    yield return At(entry, entry.NameToken, $"メッシュシェーダーには、out {required} を付けた仮引数が必要です。");
                    break;
                }
            }
        }
    }

    private Limit? InCall(InvocationExpressionSyntax call, HlslConstantEvaluator constants)
    {
        ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

        if (call.Target is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } method)
        {
            return types.TypeOf(method.Target) is { IsArray: false } owner && (IsResource(owner.Name) || owner.Name == "RasterizerOrderedByteAddressBuffer" || owner.Name.StartsWith("FeedbackTexture", StringComparison.Ordinal))
                ? InMethod(call, method, owner.Name, arguments, constants)
                : null;
        }

        if (call.TargetName is not { } name)
        {
            return null;
        }

        if (compilation.GetFunctionDeclarations(name, program) is { IsEmpty: false } declared)
        {
            return declared is [{ } callee] ? InResourceArrays(call, callee, arguments) ?? InPassedBuffers(call, callee, arguments) ?? InWidenedArguments(call, callee, arguments) ?? InBufferArguments(callee, arguments) : null;
        }

        if (name == "dot2add" && !program.Tree.Hlsl().CompileTargets.Any(t => t.Dialect.Enable16BitTypes))
        {
            return At(call, call.Target, "dot2add は、16 ビットの型を有効にしない場合に使用できません。#pragma require Native16Bit を指定するか、dot で計算してください。");
        }

        if (Functions.TryGetValue(name, out bool isFixed))
        {
            return At(call, call.Target, $"{name} は使用できません。", isFixed ? SpirvVersions.Old : SpirvVersions.All);
        }

        // 値がコンパイル時に決まる呼び出しは、変換の前に定数になる。
        if (BitFunctions.TryGetValue(name, out bool isWide) && arguments is [{ } bits] && bits.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => !(i.Parent is InvocationExpressionSyntax created && created.Target == i))
            && types.TypeOf(bits) is { IsArray: false } operand
            && compilation.TypeSystem.TryDescribeNumeric(operand.Name, out ShaderNumericShape shape) && shape.BaseName is "int64_t" or "uint64_t" or "int16_t" or "uint16_t")
        {
            return At(call, call.Target, $"{name} に {operand.Name} は渡せません。32 ビットの整数に分けて計算してください。", isWide ? SpirvVersions.Middle : SpirvVersions.All);
        }

        if (name is "all" or "any" && arguments is [{ } condition] && IsLiteralVector(condition))
        {
            return At(call, condition, $"{name} に、整数のリテラルから選んだベクトルは渡せません。true と false を使用するか、int2 などに型変換してください。", SpirvVersions.Middle | SpirvVersions.New);
        }

        if (name == "determinant" && arguments is [{ } matrix] && types.TypeOf(matrix) is { IsArray: false } determined
            && types.Describe(determined) is { Kind: ShaderNumericKind.Matrix } rank && (rank.Rows == 1 || rank.Columns == 1))
        {
            return At(call, call.Target, $"determinant に {determined.Name} は渡せません。");
        }

        if (name == "asuint" && arguments.Length == 3 && arguments.FirstOrDefault(a => types.TypeOf(a) is { } part && !IsScalar(part.Name)) is not null)
        {
            return At(call, call.Target, "引数が 3 つの asuint に、ベクトルは渡せません。成分ごとに、スカラーの変数に代入してください。", SpirvVersions.Old);
        }

        if (name == "DispatchMesh" && arguments is [_, _, _, var payload] && !IsGroupShared(payload))
        {
            return At(call, payload, "DispatchMesh に渡すペイロードは、groupshared を付けて関数の外で宣言した変数にしてください。");
        }

        if (name.StartsWith("Interlocked", StringComparison.Ordinal) && arguments is [{ } destination, ..])
        {
            if (destination is CastExpressionSyntax)
            {
                return At(call, destination, $"{name} の対象を型変換できません。変数か要素を直接渡してください。");
            }

            if (destination is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax { Target: ElementAccessExpressionSyntax }
                && HlslWrite.RootOf(destination) is { } root && types.TypeOf(root) is { } resource
                && (resource.Name == "RWBuffer" || resource.Name.StartsWith("RWTexture", StringComparison.Ordinal)) && !resource.IsArray)
            {
                return At(call, destination, $"{resource.Name} の要素の成分は、{name} の対象にできません。要素がスカラーの {resource.Name} を使用してください。");
            }
        }

        return null;
    }

    /// <summary>ベクトルの条件で整数のリテラルを選ぶ、要素の型が決まらないベクトルか。</summary>
    private bool IsLiteralVector(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsLiteralVector(parenthesized.Expression),
        ConditionalExpressionSyntax conditional => IsVector(conditional.Condition) && IsLiteral(conditional.WhenTrue) && IsLiteral(conditional.WhenFalse),
        BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" or "%" } binary
            => (IsLiteralVector(binary.Left) && (IsLiteral(binary.Right) || IsLiteralVector(binary.Right))) || (IsLiteral(binary.Left) && IsLiteralVector(binary.Right)),
        PrefixUnaryExpressionSyntax { OperatorToken.Text: "+" or "-" } unary => IsLiteralVector(unary.Operand),
        _ => false,
    };

    private static bool IsLiteral(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsLiteral(parenthesized.Expression),
        PrefixUnaryExpressionSyntax { OperatorToken.Text: "+" or "-" } unary => IsLiteral(unary.Operand),
        LiteralExpressionSyntax literal => literal.Token.Text is [>= '0' and <= '9', ..] text && !text.Contains('.', StringComparison.Ordinal) && !text.EndsWith('u') && !text.EndsWith('U') && !text.EndsWith('l') && !text.EndsWith('L')
            && (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || text.IndexOfAny(['e', 'E', 'f', 'F', 'h', 'H']) < 0),
        _ => false,
    };

    /// <summary>スカラーの変数を、ベクトルの <c>out</c> か <c>inout</c> の仮引数に渡しているか。</summary>
    private Limit? InWidenedArguments(InvocationExpressionSyntax call, FunctionDeclarationSyntax callee, ExpressionSyntax[] arguments)
    {
        foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in callee.ParameterList.Zip(arguments))
        {
            if (parameter.ModifierTokens.Any(m => m.Text is "out" or "inout") && !parameter.IsArray
                && compilation.TypeSystem.TryDescribeNumeric(parameter.Type.Name, out ShaderNumericShape shape) && shape.Rows * shape.Columns > 1
                && types.TypeOf(argument) is { IsArray: false } type && IsScalar(type.Name))
            {
                return At(call, argument, $"{type} の変数を、{parameter.Type.Name} の {(parameter.ModifierTokens.Any(m => m.Text == "out") ? "out" : "inout")} の仮引数 '{parameter.Name}' に渡せません。{parameter.Type.Name} の変数を使用してください。", SpirvVersions.Old);
            }
        }

        return null;
    }

    /// <summary>基底の構造体を持つ構造体を、メンバーを並べた初期化子で初期化しているか。</summary>
    private Limit? InInitializer(InitializerListExpressionSyntax list)
        => list.FirstAncestorOrDefault<VariableDeclarationSyntax>() is { } declaration && list.Parent is VariableDeclaratorSyntax
           && StructureOf(declaration.Type.Name) is { BaseType: not null } structure && structure.Fields.Any(f => !f.HasModifier("static"))
            ? At(list, list.DescendantTokens().First(), $"構造体を継承する '{structure.Name}' は、{{ }} で初期化できません。メンバーごとに代入してください。", SpirvVersions.Old)
            : null;

    /// <summary>初期値のない <c>static const</c> のスカラーを使用しているか。</summary>
    private Limit? InStaticUse(IdentifierExpressionSyntax value)
        => value.Parent is not MemberAccessExpressionSyntax
           && _binder.ResolveName(value) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Initializer: null, Parent: VariableDeclarationSyntax declaration } }] }
           && declaration.HasModifier("static") && declaration.HasModifier("const") && IsScalar(declaration.Type.Name)
            ? At(value, value.Identifier, $"初期値のない static const の変数 '{value.Name}' は使用できません。初期値を書いてください。", SpirvVersions.New)
            : null;

    /// <summary>構造体の外で定義した <c>static</c> のメンバーのうち、関数の外の変数と同じ定数バッファーに入れられて誤りになるもの。</summary>
    private IEnumerable<Limit> FindMemberDefinitions(IEnumerable<FunctionDeclarationSyntax> functions, ILookup<ShaderSyntaxNode, IdentifierExpressionSyntax> used)
    {
        VariableDeclarationSyntax[] globals = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>()
            .Where(v => v.Ancestors().All(a => a is CompilationUnitSyntax or NamespaceDeclarationSyntax) && !v.HasModifier("static") && !v.HasModifier("groupshared")
                && (compilation.TypeSystem.TryDescribeNumeric(v.Type.Name, out _) || (StructureOf(v.Type.Name) is not null && !HoldsResource(v.Type.Name, 0))))];

        if (globals.Length == 0 || !program.Structs.Any(s => s.Fields.Any(f => f.HasModifier("static"))))
        {
            yield break;
        }

        ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

        for (int i = 1; i + 2 < tokens.Length; i++)
        {
            if (tokens[i + 1].Text != "::" || StructureOf(tokens[i].Text) is not { } structure
                || structure.Fields.Where(f => f.HasModifier("static")).FirstOrDefault(f => f.Variables.Any(v => v.Name == tokens[i + 2].Text)) is not { } field
                || !IsMemberDefinition(tokens[i + 2]))
            {
                continue;
            }

            ShaderSyntaxToken name = tokens[i + 2];
            string text = $"{structure.Name}::{name.Text}";
            bool isResource = IsResource(field.Type.Name);
            bool isConstant = field.HasModifier("const");
            bool isUsed = functions.SelectMany(f => f.DescendantNodesAndSelf()).OfType<MemberAccessExpressionSyntax>().Any(m => m.Name == name.Text
                && (m.DotToken.Kind == ShaderSyntaxKind.ColonColonToken ? NameOf(m.Target) : types.TypeOf(m.Target)?.Name) == structure.Name);
            VariableDeclarationSyntax[] later = [.. globals.Where(g => g.Span.Start > name.Span.Start)];
            SpirvVersions versions = isResource ? SpirvVersions.Oldest
                : (later.Length == globals.Length ? SpirvVersions.Old : isUsed && (!isConstant || IsAnyUsed(globals)) ? SpirvVersions.Middle : 0)
                    | (!isConstant || IsAnyUsed(later) ? SpirvVersions.New : 0);

            if (versions != 0)
            {
                yield return At(field, name, $"構造体の外で定義した static のメンバー '{text}' は、関数の外の変数 '{globals[0].Variables.First().Name}' と併用できません。変数を cbuffer の中で宣言するか、'{name.Text}' を構造体の外の static の変数にしてください。", versions);
            }
        }

        bool IsAnyUsed(IEnumerable<VariableDeclarationSyntax> variables) => variables.SelectMany(v => v.Variables).Any(used.Contains);

        static string? NameOf(ExpressionSyntax target) => target switch
        {
            IdentifierExpressionSyntax identifier => identifier.Name,
            MemberAccessExpressionSyntax member => member.Name,
            _ => null,
        };
    }

    /// <summary>構造体の外にあるメンバーの名前が、定義か。関数の中の <c>S::x</c> は定義ではない。</summary>
    private bool IsMemberDefinition(ShaderSyntaxToken name)
        => !program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Any(f => f.Span.Contains(name.Span.Start));

    /// <summary>構造体の外で定義していない、初期値のない <c>static</c> のメンバーを使用しているか。</summary>
    private Limit? InStaticMember(MemberAccessExpressionSyntax member)
    {
        string? owner = member.DotToken.Kind == ShaderSyntaxKind.ColonColonToken ? (member.Target as IdentifierExpressionSyntax)?.Name : types.TypeOf(member.Target) is { IsArray: false } type ? type.Name : null;

        return owner is not null && StructureOf(owner) is { } structure
            && structure.Fields.Where(f => f.HasModifier("static")).SelectMany(f => f.Variables).FirstOrDefault(v => v.Name == member.Name) is { Initializer: null }
            && !program.Tree.PreprocessResult.Tokens.Zip(program.Tree.PreprocessResult.Tokens.Skip(1), program.Tree.PreprocessResult.Tokens.Skip(2))
                .Any(t => t.First.Text == owner && t.Second.Text == "::" && t.Third.Text == member.Name && IsMemberDefinition(t.Third))
                ? At(member, member.NameToken, $"static のメンバー '{owner}::{member.Name}' を、構造体の外で定義していません。int {owner}::{member.Name} = 1; のように定義してください。")
                : null;
    }

    /// <summary>同じ配列の要素か同じリソースを、実行時の条件によって別々の <c>return</c> で返しているか。</summary>
    /// <remarks>別々のリソースを返す場合は、DXIL を出力するときも誤りになる (HL0602)。</remarks>
    private Limit? InReturn(ReturnStatementSyntax returned, FunctionDeclarationSyntax function, HlslConstantEvaluator constants)
    {
        if (!IsResource(function.ReturnType.Name) || returned.Expression is not { } value || HlslWrite.RootOf(value) is not { } root)
        {
            return null;
        }

        ReturnStatementSyntax[] all = [.. function.Body!.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>()];

        if (all.Length < 2 || !ReferenceEquals(all[^1], returned))
        {
            return null;
        }

        ExpressionSyntax[] conditions = [.. all.SelectMany(r => r.Ancestors().TakeWhile(a => a != function)).Select(a => a switch
            {
                IfStatementSyntax branch => branch.Condition,
                SwitchStatementSyntax choice => choice.Expression,
                _ => null,
            }).OfType<ExpressionSyntax>().Distinct()];
        bool isSame = all.All(r => r.Expression is { } other && HlslWrite.RootOf(other)?.Name == root.Name);

        return conditions.Any(c => constants.Evaluate(c) is null && IsRuntimeCondition(c, function, constants))
            ? isSame ? At(returned, value, $"条件によって別の return で '{root.Name}' を返せません。添字を条件で選び、return を 1 つにしてください。") : null
            : UnfoldedIn(conditions, function) is not 0 and var versions
                ? At(conditions[0], conditions[0], $"リソースを返す return を選ぶ条件が、コンパイル時に定数になりません。{UnfoldedAdvice}", versions)
                : null;
    }

    private const string UnfoldedAdvice = "abs や mad などの組み込み関数の結果と、ループの中で変わる値は、実行時の値として扱われます。リソースを使用した結果を選んでください。";

    /// <summary>条件演算子でリソースを選ぶ条件が、<c>bool</c> でないか、定数にならないか。</summary>
    private Limit? InResourceCondition(ConditionalExpressionSyntax conditional, FunctionDeclarationSyntax function, HlslConstantEvaluator constants)
    {
        if (IsRuntimeCondition(conditional.Condition, function, constants))
        {
            return null;
        }

        return types.TypeOf(conditional.Condition) is { IsArray: false } type && types.Describe(type) is { BaseName: not "bool" }
            ? At(conditional, conditional.QuestionToken, "リソースを選ぶ条件演算子の条件には、bool の値を使用してください。(x != 0) のように比較してください。", IsFloat(conditional.Condition) ? SpirvVersions.All : SpirvVersions.Oldest)
            : constants.Evaluate(conditional.Condition) is not null ? null
            : UnfoldedIn([conditional.Condition], function) is not 0 and var versions
                ? At(conditional, conditional.QuestionToken, $"リソースを選ぶ条件が、コンパイル時に定数になりません。{UnfoldedAdvice}", versions)
                : null;
    }

    private SpirvVersions UnfoldedIn(IEnumerable<ExpressionSyntax> values, FunctionDeclarationSyntax function, int depth = 0)
        => depth > MaxDepth ? 0 : values.SelectMany(v => v.DescendantNodesAndSelf()).Aggregate((SpirvVersions)0, (found, node) => found | node switch
        {
            InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: { } name } } call => UnfoldedCall(call, name, depth),
            BinaryExpressionSyntax { OperatorToken.Text: "%" } remainder when IsFloat(remainder.Left) || IsFloat(remainder.Right) => SpirvVersions.All,
            IdentifierExpressionSyntax identifier => UnfoldedVariable(identifier, function, depth),
            _ => 0,
        });

    private SpirvVersions UnfoldedCall(InvocationExpressionSyntax call, string name, int depth)
    {
        FunctionDeclarationSyntax[] own = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => f.Name == name && f.IsDefinition)];

        if (own.Length > 0)
        {
            return own.Length > 1 ? 0 : UnfoldedIn(own[0].Body!.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Select(r => r.Expression).OfType<ExpressionSyntax>(), own[0], depth + 1);
        }

        ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

        return name switch
        {
            "any" or "all" when !arguments.Any(IsVector) => 0,
            "abs" when arguments is [{ } value] && types.TypeOf(value) is { IsArray: false } type && types.Describe(type)?.BaseName == "uint" => SpirvVersions.Old,
            "mad" => arguments.Any(IsFloat) ? SpirvVersions.All : 0,
            "max" or "min" => arguments.Any(IsFloat) && !arguments.All(a => a is LiteralExpressionSyntax or PrefixUnaryExpressionSyntax { Operand: LiteralExpressionSyntax }) ? SpirvVersions.Middle : 0,
            "mul" => arguments.Any(IsFullMatrix) ? SpirvVersions.Oldest : 0,
            _ => UnfoldedFunctions.GetValueOrDefault(name),
        };
    }

    /// <summary>変数の値が、畳み込まれない関数か、<c>[unroll]</c> のないループで決まるバージョン。</summary>
    private SpirvVersions UnfoldedVariable(IdentifierExpressionSyntax identifier, FunctionDeclarationSyntax function, int depth)
    {
        if (_binder.ResolveName(identifier) is not { Candidates: [{ } declared] })
        {
            return 0;
        }

        if (declared.Declarator is ParameterSyntax parameter)
        {
            return function.ParameterList.ToList().IndexOf(parameter) is >= 0 and var index
                ? UnfoldedIn(HlslConstantEvaluator.CallsTo(program, function.Name).Select(c => c.ArgumentExpressions.ElementAtOrDefault(index)).OfType<ExpressionSyntax>(), function, depth + 1)
                : 0;
        }

        if (declared.Declarator is not VariableDeclaratorSyntax variable)
        {
            return 0;
        }

        // ループの中の return を選ぶ場合は、[unroll] を付けても定数にならない。
        if (variable.Ancestors().TakeWhile(a => a != function).OfType<ForStatementSyntax>().FirstOrDefault() is { } counted)
        {
            return counted.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().Any() || !counted.Attributes.Any(t => t.Is("unroll")) ? SpirvVersions.All : 0;
        }

        AssignmentExpressionSyntax[] writes = [.. function.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Where(a => HlslWrite.RootOf(a.Left)?.Name == variable.Name)];
        IEnumerable<ExpressionSyntax> changes = writes.Concat<ExpressionSyntax>(function.DescendantNodesAndSelf().Where(n => n switch
        {
            PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } prefix => HlslWrite.RootOf(prefix.Operand)?.Name == variable.Name,
            PostfixUnaryExpressionSyntax postfix => HlslWrite.RootOf(postfix.Operand)?.Name == variable.Name,
            _ => false,
        }).OfType<ExpressionSyntax>());

        return changes.Any(c => IsInKeptLoop(c, variable))
            ? SpirvVersions.All
            : UnfoldedIn(writes.Select(w => w.Right).Where(r => !r.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == variable.Name))
                .Concat(variable.Initializer is { } initializer ? [initializer] : []), function, depth + 1);
    }

    /// <summary>変数の宣言より内側の、<c>[unroll]</c> のないループに含まれるか。</summary>
    private static bool IsInKeptLoop(ShaderSyntaxNode node, ShaderSyntaxNode variable)
        => node.Ancestors().TakeWhile(a => !a.Span.Contains(variable.Span.Start)).Any(a => a switch
        {
            ForStatementSyntax loop => !loop.Attributes.Any(t => t.Is("unroll")),
            WhileStatementSyntax or DoWhileStatementSyntax => true,
            _ => false,
        });

    private bool IsFloat(ExpressionSyntax expression)
        => types.TypeOf(expression) is { IsArray: false } type && types.Describe(type) is { BaseName: "float" or "half" or "double" or "min16float" or "min10float" or "float16_t" or "float32_t" };

    /// <summary>条件が、どの呼び出しでも定数を渡す仮引数だけで決まるか。</summary>
    private bool IsDecidedByCalls(ExpressionSyntax condition, FunctionDeclarationSyntax function, HlslConstantEvaluator constants)
        => HlslConstantEvaluator.CallsTo(program, function.Name).Any()
           && condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().All(i => _binder.ResolveName(i) is { Candidates: [{ Declarator: ParameterSyntax }] } && !IsRuntimeCondition(i, function, constants));

    /// <summary>条件が、実行時に決まる実引数か、関数の外の変数で決まるか。</summary>
    private bool IsRuntimeCondition(ExpressionSyntax condition, FunctionDeclarationSyntax function, HlslConstantEvaluator constants)
        => condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => _binder.ResolveName(i) is { Candidates: [{ } candidate] } resolved
            && (resolved.Kind == DeclaredNameKind.Global
                ? candidate.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax global } && !global.HasModifier("static")
                : candidate.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: ForStatementSyntax loop } } ? IndexRangeAnalyzer.ValuesOf(loop, constants) is null
                : candidate.Declarator is ParameterSyntax parameter && function.ParameterList.ToList().IndexOf(parameter) is >= 0 and var index
                    && HlslConstantEvaluator.CallsTo(program, function.Name).Any(c => c.ArgumentExpressions.ElementAtOrDefault(index) is { } argument && constants.Evaluate(argument) is null)));

    /// <summary>大きさを書いたリソースの配列を、大きさを省略した仮引数に渡しているか、その逆か。</summary>
    private Limit? InResourceArrays(InvocationExpressionSyntax call, FunctionDeclarationSyntax callee, ExpressionSyntax[] arguments)
    {
        foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in callee.ParameterList.Zip(arguments))
        {
            if (parameter.IsArray && IsResource(parameter.Type.Name) && argument is IdentifierExpressionSyntax passed
                && _binder.ResolveName(passed) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: true } variable }] }
                && IsUnsized(parameter.AllArrayRanks) != IsUnsized(variable.AllArrayRanks))
            {
                return At(call, argument, $"リソースの配列 '{passed.Name}' と、仮引数 '{parameter.Name}' の配列の大きさが一致しません。同じ大きさを書いてください。");
            }
        }

        return null;

        static bool IsUnsized(ImmutableArray<ShaderSyntaxToken> ranks) => ranks is [{ Text: "[" }, { Text: "]" }];
    }

    private Limit? InMethod(InvocationExpressionSyntax call, MemberAccessExpressionSyntax method, string owner, ExpressionSyntax[] arguments, HlslConstantEvaluator constants)
    {
        if (Methods.TryGetValue(method.Name, out bool isFixed))
        {
            return At(call, method.NameToken, $"{owner} の {method.Name} は使用できません。", isFixed ? SpirvVersions.Old : SpirvVersions.All);
        }

        if (owner == "RasterizerOrderedByteAddressBuffer" && method.Name is "Load" or "Store" && call.HasTypeArguments)
        {
            return At(call, method.NameToken, $"{owner} の {method.Name} に型引数を指定できません。{method.Name}4 などを使用してください。");
        }

        if (owner == "RasterizerOrderedStructuredBuffer" && method.Name == "Load")
        {
            return At(call, method.NameToken, $"{owner} の要素は読み書きできません。RasterizerOrderedByteAddressBuffer か RasterizerOrderedBuffer を使用してください。", SpirvVersions.New);
        }

        if (method.Name.StartsWith("Interlocked", StringComparison.Ordinal) && method.Name.EndsWith("64", StringComparison.Ordinal))
        {
            return At(call, method.NameToken, $"{owner} の {method.Name} は使用できません。要素が 64 ビットの整数の RWStructuredBuffer を使用してください。");
        }

        if (method.Name is "InterlockedMin" or "InterlockedMax" && owner == "RWByteAddressBuffer" && arguments is [_, { } value, ..]
            && types.TypeOf(value) is { IsArray: false, Name: "float" or "half" or "double" })
        {
            return At(call, method.NameToken, $"{owner} の {method.Name} に浮動小数の値は渡せません。int か uint に型変換してください。", SpirvVersions.Old);
        }

        if (method.Name is "Load" or "Load2" or "Load3" or "Load4" && arguments.Length == 2
            && call.Parent is not MemberAccessExpressionSyntax
            && owner is "StructuredBuffer" or "RWStructuredBuffer" or "ByteAddressBuffer" or "RWByteAddressBuffer")
        {
            // 結果のメンバーをすぐに参照する場合は使用できる。
            return At(call, method.NameToken, $"{owner} の、読み取りの状態を受け取る {method.Name} は使用できません。");
        }

        // Gather のオフセットには、実行時に決まる値も使用できる。
        int offset = method.Name switch
        {
            "Sample" => 2,
            "Load" when owner.StartsWith("Texture2DMS", StringComparison.Ordinal) => 2,
            "Load" => 1,
            "SampleLevel" or "SampleBias" or "SampleCmp" or "SampleCmpLevelZero" => 3,
            "SampleGrad" => 4,
            _ => -1,
        };

        return offset > 0 && offset < arguments.Length && owner.StartsWith("Texture", StringComparison.Ordinal) && IsRuntimeOffset(arguments[offset], constants)
            ? At(call, arguments[offset], $"{method.Name} のオフセットには、コンパイル時に決まる値だけを使用できます。")
            : null;
    }

    /// <summary>オフセットが、エントリポイントの入力や、展開を指定していないループの変数など、実行時に決まる値を使用することが明らかか。</summary>
    private bool IsRuntimeOffset(ExpressionSyntax offset, HlslConstantEvaluator constants)
        => offset.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => _binder.ResolveName(i) is { Candidates: [{ } candidate] } resolved
            && (resolved.Kind == DeclaredNameKind.Global
                    ? candidate.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax global } && !global.HasModifier("static")
                : candidate.Declarator is ParameterSyntax parameter
                    ? parameter.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function && program.EntryPoints.Any(e => e.Name == function.Name)
                : candidate.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: ForStatementSyntax loop } }
                    && !loop.Attributes.Any(a => a.Is("unroll"))))
           && constants.Evaluate(offset) is null;

    /// <summary>書き込み先に含まれる型変換。同じ型への変換の全体に代入する場合は、変換を省略したものとして扱われる。</summary>
    private CastExpressionSyntax? CastIn(ExpressionSyntax target)
    {
        for (ExpressionSyntax? part = target; part is not null;)
        {
            switch (part)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    part = parenthesized.Expression;
                    break;
                case MemberAccessExpressionSyntax member:
                    part = member.Target;
                    break;
                case ElementAccessExpressionSyntax element:
                    part = element.Target;
                    break;
                case CastExpressionSyntax cast:
                    return types.TypeOf(cast) is { } to && types.TypeOf(cast.Operand) is { } from && !(to.Name == from.Name && to.Dimensions.SequenceEqual(from.Dimensions) && WithoutParentheses(target) == cast) ? cast : null;
                default:
                    return null;
            }
        }

        return null;
    }

    private static ExpressionSyntax WithoutParentheses(ExpressionSyntax expression)
        => expression is ParenthesizedExpressionSyntax { Expression: { } inner } ? WithoutParentheses(inner) : expression;

    /// <summary>1 行 1 列の行列に後置の <c>++</c> か <c>--</c> を使用し、成分を参照しているか。</summary>
    private Limit? InPostfix(PostfixUnaryExpressionSyntax postfix)
    {
        SyntaxNode? user = postfix.Parent;

        while (user is ParenthesizedExpressionSyntax)
        {
            user = user.Parent;
        }

        bool isResult = user is MemberAccessExpressionSyntax && IsSingle(postfix.Operand);

        if (!isResult && !(postfix.Operand is MemberAccessExpressionSyntax member && IsSingle(member.Target)))
        {
            return null;
        }

        bool isBuffer = HlslWrite.RootOf(postfix.Operand) is { } root && types.TypeOf(root) is { } type && IsResource(type.Name);
        return At(postfix, postfix.OperatorToken, $"1 行 1 列の行列の成分を参照する式で、後置の '{postfix.OperatorToken.Text}' は使用できません。スカラーの変数に代入してから計算してください。",
            isResult || isBuffer ? SpirvVersions.All : SpirvVersions.New);

        bool IsSingle(ExpressionSyntax value) => types.TypeOf(value) is { IsArray: false } type && types.Describe(type) is { Kind: ShaderNumericKind.Matrix, Rows: 1, Columns: 1 };
    }

    /// <summary>ベクトルか行列を、スカラーの配列か、スカラーだけを含む構造体に型変換しているか。</summary>
    private Limit? InCast(CastExpressionSyntax cast)
        => InSingleConversion(cast, types.TypeOf(cast), cast.Operand) ?? (types.TypeOf(cast) is { } to && types.TypeOf(cast.Operand) is { IsArray: false } from
           && types.Describe(from) is { Kind: ShaderNumericKind.Vector or ShaderNumericKind.Matrix } shape && shape.Rows * shape.Columns > 1
           && (to.IsArray ? IsScalar(to.Name) : StructureOf(to.Name) is { BaseType: null } structure && structure.Fields.Any() && structure.Fields.Where(f => !f.HasModifier("static")).All(f => IsScalar(f.Type.Name)))
            ? At(cast, cast, $"{from} から {to} への型変換は使用できません。要素ごとに代入してください。", SpirvVersions.Old)
            : null);

    /// <summary>要素が 16 ビットの型の変数を、使用しない場合も誤りにするバージョン。</summary>
    private SpirvVersions Unused16BitVersions(TypeSyntax type)
        => (type.Name.StartsWith("Texture", StringComparison.Ordinal) || type.TemplateArguments[0].Text.StartsWith("min", StringComparison.Ordinal) ? 0 : SpirvVersions.Oldest)
           | (compilation.TypeSystem.TryDescribeNumeric(type.TemplateArguments[0].Text, out ShaderNumericShape shape) && shape.BaseName is "half" or "float16_t" or "min16float" ? SpirvVersions.New : 0);

    /// <summary>ベクトルか行列を、成分が 1 つで、成分の大きさが異なるベクトルか行列に変換しているか。</summary>
    private Limit? InSingleConversion(ShaderSyntaxNode at, HlslValueType? to, ExpressionSyntax value)
    {
        if (to is not { IsArray: false } wanted || types.TypeOf(value) is not { IsArray: false } from
            || types.Describe(wanted) is not { Kind: ShaderNumericKind.Vector or ShaderNumericKind.Matrix } target || target.Rows * target.Columns != 1
            || types.Describe(from) is not { Kind: ShaderNumericKind.Vector or ShaderNumericKind.Matrix } source
            || WidthOf(target.BaseName) is not { } width || WidthOf(source.BaseName) is not { } own || width == own)
        {
            return null;
        }

        bool isMatrix = target.Kind == ShaderNumericKind.Matrix && source.Kind == ShaderNumericKind.Matrix;
        SpirvVersions versions = !isMatrix ? SpirvVersions.Oldest : IsFloatName(source.BaseName) && !IsFloatName(target.BaseName) ? SpirvVersions.Old : SpirvVersions.All;

        return At(at, value, $"{from.Name} から {wanted.Name} への変換は使用できません。成分 ({(source.Kind == ShaderNumericKind.Matrix ? "_11" : "x")}) を変換してください。", versions);

        static bool IsFloatName(string name) => name is "float" or "half" or "double" || name.StartsWith("float", StringComparison.Ordinal) || name is "min16float" or "min10float";
    }

    /// <summary>成分のビット数。<c>bool</c> の場合は <see langword="null"/>。</summary>
    private int? WidthOf(string baseName)
        => baseName == "bool" ? null : baseName is "double" or "int64_t" or "uint64_t" or "float64_t" ? 64 : IsNative16Bit(baseName) ? 16 : 32;

    /// <summary>16 ビットの型か。<c>half</c> は、16 ビットの型を有効にした場合だけ 16 ビットになる。</summary>
    private bool IsNative16Bit(string baseName)
        => baseName is "float16_t" or "int16_t" or "uint16_t"
           || (baseName is "half" or "min16float" or "min16int" or "min16uint" && program.Tree.Hlsl().CompileTargets is { IsDefaultOrEmpty: false } targets && targets.Any(t => t.Dialect is { Compiler: HlslCompiler.Dxc, Enable16BitTypes: true }));

    private bool IsScalar(string type) => compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Scalar;

    /// <summary><c>ConstantBuffer</c> か <c>TextureBuffer</c> の値全体を表す式の、構造体と、配列の要素か。</summary>
    private (StructDeclarationSyntax Structure, bool IsElement)? ViewOf(ExpressionSyntax expression)
        => (expression is ElementAccessExpressionSyntax element ? element.Target : expression) is IdentifierExpressionSyntax identifier
           && !(expression == identifier && expression.Parent is ElementAccessExpressionSyntax parent && parent.Target == expression)
           && expression.Parent is not MemberAccessExpressionSyntax
           && _binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type: { Name: "ConstantBuffer" or "TextureBuffer", TemplateArguments: [{ } content] } } } variable }] }
           && variable.IsArray == expression is ElementAccessExpressionSyntax
           && StructureOf(content.Text) is { } structure
            ? (structure, variable.IsArray)
            : null;

    /// <summary><c>bool</c> のベクトルを含む構造化バッファーの要素を、その値を書き込む <c>out</c> の仮引数に渡しているか。</summary>
    private Limit? InBufferArguments(FunctionDeclarationSyntax callee, ExpressionSyntax[] arguments)
    {
        foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in callee.ParameterList.Zip(arguments))
        {
            if (parameter.IsArray || !parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(t => t.Text is "out" or "inout")
                || argument is not ElementAccessExpressionSyntax || HlslWrite.RootOf(argument) is not { } root || types.TypeOf(root) is not { } buffer || !CountedBuffers.Contains(buffer.Name)
                || StructureOf(parameter.Type.Name) is not { } structure || NamesOfBoolVectors(structure, 0).ToArray() is not { Length: > 0 } names)
            {
                continue;
            }

            if (callee.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(a => HlslWrite.RootOf(a.Left)?.Name == parameter.Name
                && (types.TypeOf(a.Left)?.Name == structure.Name || a.Left.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>().Any(m => names.Contains(m.Name)))))
            {
                return At(argument, argument, $"bool のベクトルを含む構造体 '{structure.Name}' のバッファーの要素を、{parameter.Name} に渡して書き込めません。関数の中の変数を渡し、その変数を要素に代入してください。");
            }
        }

        return null;
    }

    /// <summary>エントリポイントの入出力に使用する <c>bool</c> の配列。1.6 は、使用しない入力も誤りにする。</summary>
    private IEnumerable<Limit> FindBoolArrays(FunctionDeclarationSyntax entry, bool hasReturn)
    {
        return entry.ParameterList.SelectMany(p => Find(p, p.NameToken, p.Name, p.Type.Name, p.IsArray, p.ModifierTokens.Concat(p.Type.ModifierTokens).Any(t => t.Text is "out" or "inout"), 0))
            .Concat(hasReturn && StructureOf(entry.ReturnType.Name) is { } result ? InStructure(result, false, true, 0) : []);

        IEnumerable<Limit> InStructure(StructDeclarationSyntax structure, bool isArray, bool isOutput, int depth)
            => depth > MaxDepth ? [] : structure.Fields.Where(f => !f.HasModifier("static"))
                .SelectMany(f => f.Variables.SelectMany(v => Find(v, v.NameToken, v.Name, f.Type.Name, isArray || v.IsArray, isOutput, depth + 1)));

        IEnumerable<Limit> Find(ShaderSyntaxNode node, ShaderSyntaxToken? token, string? name, string type, bool isArray, bool isOutput, int depth)
        {
            if (StructureOf(type) is { } structure)
            {
                return InStructure(structure, isArray, isOutput, depth);
            }

            if (!isArray || !compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) || shape.BaseName != "bool")
            {
                return [];
            }

            bool isUsed = isOutput || program.Tree.Root.DescendantNodesAndSelf().Any(n => n is MemberAccessExpressionSyntax member ? member.Name == name : n is IdentifierExpressionSyntax identifier && identifier.Name == name);

            return [At(node, token, $"エントリポイントの入出力に bool の配列 '{name}' は使用できません。uint で宣言してください。", isUsed ? SpirvVersions.All : SpirvVersions.Oldest)];
        }
    }

    /// <summary>定数バッファーの値全体を、変換できない形で読み取っているか。</summary>
    /// <remarks>1.8 以前は <c>Store</c> に渡す値を、1.6 は配列の要素から構造化バッファーへ格納する値を、1.10 は <c>bool</c> のベクトルを含む構造体の読み取りを変換できない。</remarks>
    private Limit? InViewCopy(ExpressionSyntax read, StructDeclarationSyntax structure, bool isElement)
    {
        ExpressionSyntax value = read;

        while (value.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax)
        {
            value = (ExpressionSyntax)value.Parent;
        }

        bool isStored = value.Parent is AssignmentExpressionSyntax { OperatorToken.Text: "=" } assignment && assignment.Right == value
            ? assignment.Left is not IdentifierExpressionSyntax && HlslWrite.RootOf(assignment.Left) is { } root && types.TypeOf(root) is { } target && CountedBuffers.Contains(target.Name)
            : value.FirstAncestorOrDefault<InvocationExpressionSyntax>() is { Target: MemberAccessExpressionSyntax { Name: "Append" or "Store" } method } call && call.ArgumentExpressions.Contains(value)
                && types.TypeOf(method.Target) is { } owner && IsResource(owner.Name);
        SpirvVersions rejecting = value.FirstAncestorOrDefault<InvocationExpressionSyntax>()?.Target is MemberAccessExpressionSyntax { Name: "Store" } ? SpirvVersions.Old : isElement ? SpirvVersions.Oldest : 0;
        const string Fix = "メンバーごとに代入してください。";

        if (NamesOfBoolVectors(structure, 0).Any())
        {
            if (!isStored && !IsBoolVectorRead(structure))
            {
                return null;
            }

            return At(read, read, $"bool のベクトルを含む構造体 '{structure.Name}' の値を、定数バッファーからまとめて読み取れません。{Fix}", isStored ? rejecting | SpirvVersions.New : SpirvVersions.New);
        }

        return isStored && rejecting != 0
            ? At(read, read, $"構造体 '{structure.Name}' の値を、定数バッファーからバッファーへ直接コピーできません。関数の中の変数に代入してからコピーしてください。", rejecting)
            : null;
    }

    /// <summary>定数バッファーの外にある構造体の値から、<c>bool</c> のベクトルを読み取るか、構造化バッファーへ格納するか。使用しない値の読み取りは、最適化で除かれる。</summary>
    private bool IsBoolVectorRead(StructDeclarationSyntax structure)
    {
        HashSet<string> names = [.. NamesOfBoolVectors(structure, 0)];

        return program.Tree.Root.DescendantNodesAndSelf().Any(node => node switch
        {
            MemberAccessExpressionSyntax member => names.Contains(member.Name) && !IsInView(member),
            AssignmentExpressionSyntax { OperatorToken.Text: "=", Left: not IdentifierExpressionSyntax } assignment
                => types.TypeOf(assignment.Right)?.Name == structure.Name && !IsInView(assignment.Right) && HlslWrite.RootOf(assignment.Left) is { } root && types.TypeOf(root) is { } target && CountedBuffers.Contains(target.Name),
            _ => false,
        });

        bool IsInView(ExpressionSyntax value)
            => HlslWrite.RootOf(value) is { } root && _binder.ResolveName(root) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type.Name: "ConstantBuffer" or "TextureBuffer" } } }] };
    }

    private IEnumerable<string> NamesOfBoolVectors(StructDeclarationSyntax structure, int depth)
        => depth >= MaxDepth ? [] : structure.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => IsBoolVector(f.Type.Name)
            ? f.Variables.Select(v => v.Name)
            : StructureOf(f.Type.Name) is { } nested ? NamesOfBoolVectors(nested, depth + 1) : []);

    private bool IsBoolVector(string type)
        => compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape is { BaseName: "bool", Kind: ShaderNumericKind.Vector } && Math.Max(shape.Rows, shape.Columns) > 1;

    private Limit? InBinary(BinaryExpressionSyntax binary)
        => binary.OperatorToken.Text == "," && !IsMatrixValue(binary.Right) ? null
            : (IsMatrixValue(binary.Left) && !IsVector(binary.Right)) || (IsMatrixValue(binary.Right) && !IsVector(binary.Left))
            ? At(binary, binary.OperatorToken, $"行列に演算子 '{binary.OperatorToken.Text}' は使用できません。行ごとに計算してください。")
            : null;

    /// <summary>初期化していないリソースの変数か、同じ配列のほかの要素を格納した変数に、実行時の条件によってリソースを代入しているか。</summary>
    /// <remarks>別々のリソースを代入する場合は、DXIL を出力するときも誤りになる (HL0602)。</remarks>
    private Limit? InResourceAssignment(AssignmentExpressionSyntax assignment, FunctionDeclarationSyntax function, HlslConstantEvaluator constants)
    {
        if (assignment is not { Left: IdentifierExpressionSyntax target, Parent: ExpressionStatementSyntax }
            || _binder.ResolveName(target) is not { Candidates: [{ } declared] }
            || declared.Declarator is not (VariableDeclaratorSyntax { IsArray: false, Parent.Parent: not CompilationUnitSyntax } or ParameterSyntax { IsArray: false })
            || !IsResource(declared.Type.TypeName))
        {
            return null;
        }

        IfStatementSyntax[] branches = [.. assignment.Ancestors().TakeWhile(a => a != function && !declared.Declarator.Ancestors().Contains(a)).OfType<IfStatementSyntax>()];

        if (!branches.Any(b => IsRuntimeCondition(b.Condition, function, constants)))
        {
            SpirvVersions unfolded = IsInKeptLoop(assignment, declared.Declarator) ? SpirvVersions.All : UnfoldedIn(branches.Select(b => b.Condition), function);

            if (unfolded != 0)
            {
                return At(assignment, target.Identifier, $"変数 '{target.Name}' にリソースを代入する条件が、コンパイル時に定数になりません。{UnfoldedAdvice}", unfolded);
            }
        }

        if (branches.LastOrDefault() is not { } branch || constants.Evaluate(branch.Condition) is not null)
        {
            return null;
        }

        string?[] roots = [.. function.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()
            .Where(a => a.OperatorToken.Text == "=" && a.Left is IdentifierExpressionSyntax left && left.Name == target.Name)
            .Select(a => a.Right).Concat(declared.Declarator is VariableDeclaratorSyntax { Initializer: { } initializer } ? [initializer] : []).Select(v => HlslWrite.RootOf(v)?.Name).Distinct()];
        ExpressionStatementSyntax[] later = [.. function.DescendantNodesAndSelf().OfType<ExpressionStatementSyntax>()
            .Where(s => s.Span.Start > branch.Span.End && s.Parent == branch.Parent && s.Expression is AssignmentExpressionSyntax { Left: IdentifierExpressionSyntax left } && left.Name == target.Name)];

        return roots is [not null]
            && (declared.Declarator is ParameterSyntax || function.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == target.Name && i.Span.Start > branch.Span.End && !later.Any(s => s.Span.Start <= i.Span.Start)))
                ? At(assignment, target.Identifier, $"実行時の条件によって、変数 '{target.Name}' にリソースを代入できません。リソースを使用した結果を選んでください。")
                : null;
    }

    /// <summary>宣言した定数バッファーの、次のメンバーと重なるものとして扱われる行列。</summary>
    /// <remarks>
    /// Unity は DirectX と同じ配置を指定するため、<c>double3</c> か <c>double4</c> が 2 つ以上並ぶ行列と、<c>row_major</c> の最後の行の余りに次のメンバーが入る行列は、
    /// SPIR-V の検証で誤りになる。
    /// </remarks>
    private IEnumerable<Limit> FindDoubleMatrices(DeclarationSyntax declaration, ILookup<ShaderSyntaxNode, IdentifierExpressionSyntax> used)
        => FindOverlappingMatrices(declaration switch
        {
            ConstantBufferDeclarationSyntax buffer when buffer.Fields.SelectMany(f => f.Variables).Any(used.Contains) => [.. buffer.Fields],
            VariableDeclarationSyntax { Type: { Name: "ConstantBuffer" or "TextureBuffer", TemplateArguments: [{ } content] } } view when view.Variables.Any(used.Contains) && StructureOf(content.Text) is { } structure
                => [.. structure.Fields.Where(f => !f.HasModifier("static"))],
            _ => [],
        });

    /// <summary>定数バッファーで、次のメンバーと重なるものとして扱われる行列。</summary>
    private IEnumerable<Limit> FindOverlappingMatrices(VariableDeclarationSyntax[] fields) => FindRowRemainders(fields, 0).Concat(FindDoubleMatrices(fields));

    /// <summary>行列の最後の行の余りに、次のメンバーを配置するか。<c>packoffset</c> を指定した場合は、その位置で決まる。</summary>
    private static bool IsAdjacent(VariableDeclarationSyntax field, int rows, VariableDeclarationSyntax next)
        => OffsetOf(next) is not { } offset || (OffsetOf(field) is { } start && offset > start + (4 * (rows - 1)) && offset < start + (4 * rows));

    private static int? OffsetOf(VariableDeclarationSyntax variable)
        => variable.Variables.First().Semantics.FirstOrDefault(s => s.HasArguments && s.Name == "packoffset") is { } annotation
            ? PositionOf(string.Concat(annotation.ArgumentTokens.Select(t => t.Text)))
            : null;

    private IEnumerable<Limit> FindRowRemainders(VariableDeclarationSyntax[] fields, int depth)
    {
        // 構造体の中の並びも、同じ配置になる。
        foreach (VariableDeclarationSyntax field in depth < MaxDepth ? fields : [])
        {
            if (StructureOf(field.Type.Name) is { } nested)
            {
                foreach (Limit found in FindRowRemainders([.. nested.Fields.Where(f => !f.HasModifier("static"))], depth + 1))
                {
                    yield return found;
                }
            }
        }

        foreach ((VariableDeclarationSyntax field, VariableDeclarationSyntax next) in fields.Zip(fields.Skip(1)))
        {
            if (RemainderOf(field.Type.Name, IsRowMajor(field)) is (> 0 and var remainder, var rows)
                && !next.Variables.First().IsArray && compilation.TypeSystem.TryDescribeNumeric(next.Type.Name, out ShaderNumericShape following)
                && following.BaseName is not ("double" or "int64_t" or "uint64_t") && (following.Kind != ShaderNumericKind.Matrix || following.Rows * following.Columns == 1)
                && following.Rows * following.Columns <= remainder && IsAdjacent(field, rows, next))
            {
                yield return At(next, next.Variables.First().NameToken, $"定数バッファーで、row_major の {field.Type.Name} の最後の行の余りに '{next.Variables.First().Name}' を配置できません。行列の後ろに float4 など 4 成分の変数を宣言するか、順番を入れ替えてください。");
            }
        }
    }

    private IEnumerable<Limit> FindDoubleMatrices(VariableDeclarationSyntax[] fields)
    {
        foreach (VariableDeclarationSyntax field in fields.SkipLast(1))
        {
            if (compilation.TypeSystem.TryDescribeNumeric(field.Type.Name, out ShaderNumericShape shape) && shape is { Kind: ShaderNumericKind.Matrix, BaseName: "double" }
                && (IsRowMajor(field) ? (shape.Columns, shape.Rows) : (shape.Rows, shape.Columns)) is (> 2, > 1))
            {
                yield return At(field, field.Variables.FirstOrDefault()?.NameToken, $"定数バッファーで、{field.Type.Name} の後ろに別のメンバーを宣言できません。double のベクトルに分けるか、最後に宣言してください。");
            }
        }
    }

    /// <summary>行優先の行列か。Unity は <c>#pragma pack_matrix</c> を DXC に渡さないため、修飾子だけで決まる。</summary>
    private static bool IsRowMajor(VariableDeclarationSyntax variable)
        => variable.HasModifier("row_major");

    /// <summary><c>row_major</c> の <c>float</c> の行列の、最後の行に残る成分の数と、行の数。</summary>
    private (int Remainder, int Rows)? RemainderOf(string type, bool isRowMajor)
        => compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape)
            ? isRowMajor && shape is { Kind: ShaderNumericKind.Matrix, BaseName: "float" or "half" or "min16float" or "min10float", Rows: > 1, Columns: > 1 } ? (4 - shape.Columns, shape.Rows) : null
            : null;

    /// <summary>関数の外で宣言した、整数か真偽値の行列。</summary>
    private IEnumerable<Limit> FindMatrices(DeclarationSyntax declaration)
    {
        IEnumerable<VariableDeclarationSyntax> variables = declaration switch
        {
            ConstantBufferDeclarationSyntax buffer => buffer.Fields,
            VariableDeclarationSyntax variable => [variable],
            _ => [],
        };

        foreach (VariableDeclarationSyntax variable in variables.Where(v => !v.HasModifier("static")))
        {
            string? type = variable.Type.Name is "StructuredBuffer" or "RWStructuredBuffer" or "ConstantBuffer" or "AppendStructuredBuffer" or "ConsumeStructuredBuffer"
                ? variable.Type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } element] && (variable.Type.Name != "ConstantBuffer") ? element.Text : null
                : variable.Type.Name;

            if (type is not null && FindMatrix(type, IsRowMajor(variable), 0) is { } matrix)
            {
                yield return At(variable, variable.Variables.FirstOrDefault()?.NameToken, $"関数の外で宣言した変数に {matrix} の行列を使用できません。row_major を付けるか、ベクトルの配列で宣言してください。");
            }
        }
    }

    /// <summary>型か、構造体のフィールドに含まれる、列優先の整数か真偽値の行列。</summary>
    private string? FindMatrix(string type, bool isRowMajor, int depth)
    {
        if (compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
        {
            return !isRowMajor && shape is { Kind: ShaderNumericKind.Matrix, Rows: > 1, Columns: > 1, BaseName: "int" or "uint" or "bool" or "int64_t" or "uint64_t" or "int16_t" or "uint16_t" or "min16int" or "min16uint" or "min12int" } ? type : null;
        }

        return depth < MaxDepth
            ? StructureOf(type)?.Fields.Where(f => !f.HasModifier("static")).Select(f => FindMatrix(f.Type.Name, f.HasModifier("row_major"), depth + 1)).FirstOrDefault(m => m is not null)
            : null;
    }

    /// <summary>宣言した順に並んでいない <c>packoffset</c>。範囲が重ならなくても誤りになる。複数の指定がある場合は、最初の指定を使用する。</summary>
    private static IEnumerable<Limit> FindPackOffsets(DeclarationSyntax declaration)
    {
        if (declaration is not ConstantBufferDeclarationSyntax buffer)
        {
            yield break;
        }

        int previous = -1;

        foreach (VariableDeclaratorSyntax variable in buffer.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables))
        {
            if (variable.Semantics.FirstOrDefault(s => s.HasArguments && s.Name == "packoffset") is not { } annotation
                || PositionOf(string.Concat(annotation.ArgumentTokens.Select(t => t.Text))) is not { } position)
            {
                continue;
            }

            if (position <= previous)
            {
                yield return new Limit(annotation, annotation.GetLocation(), "packoffset は、宣言した順に小さい位置から並べる必要があります。", SpirvVersions.All);
            }

            previous = Math.Max(previous, position);
        }
    }

    /// <summary><c>c1.y</c> の位置 (成分の数)。</summary>
    private static int? PositionOf(string text)
    {
        string[] parts = text.Split('.');

        return parts[0] is ['c', .. var number] && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int register)
            ? (register * 4) + (parts.Length > 1 && parts[1].Length > 0 ? Math.Max(0, "xyzwrgba".IndexOf(parts[1][0], StringComparison.Ordinal)) % 4 : 0)
            : null;
    }

    /// <summary>配列の要素のメソッドを呼び出すか、要素のリソースの値を読み取るか。ほかの変数へのコピーは、最適化で使用しない変数になる場合がある。</summary>
    private static bool IsElementRead(IdentifierExpressionSyntax identifier)
    {
        ExpressionSyntax value = identifier;

        while (value.Parent is ElementAccessExpressionSyntax element && element.Target == value)
        {
            value = element;
        }

        return value.Parent is MemberAccessExpressionSyntax or InvocationExpressionSyntax or BinaryExpressionSyntax or ReturnStatementSyntax || (value.Parent is AssignmentExpressionSyntax assignment && assignment.Left == value);
    }

    private StructDeclarationSyntax? StructureOf(string type) => program.Structs.Where(s => s.Name == type).ToArray() is [{ } structure] ? structure : null;

    private static bool IsResource(string type) => ResourceElementTypeAnalyzer.IsResource(type);

    /// <summary>リソースか、リソースを含む構造体か。</summary>
    private bool HoldsResource(string type, int depth)
        => IsResource(type) || (depth < MaxDepth && StructureOf(type)?.Fields.Any(f => !f.HasModifier("static") && HoldsResource(f.Type.Name, depth + 1)) == true);

    /// <summary>リソースと、数値かリソースを含まない構造体の両方をフィールドに持つ構造体か。</summary>
    private bool IsMixed(string type)
        => StructureOf(type) is { } structure
           && structure.Fields.Where(f => !f.HasModifier("static")).Select(f => HoldsResource(f.Type.Name, 0)).Distinct().Count() > 1;

    private bool IsMatrix(string type, string baseName)
        => compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) && shape is { Kind: ShaderNumericKind.Matrix, Rows: > 1, Columns: > 1 } && shape.BaseName == baseName;

    /// <summary>行と列がどちらも 2 つ以上の行列か。1 行か 1 列の行列は、ベクトルとして扱われる。</summary>
    private bool IsFullMatrix(ExpressionSyntax expression)
        => types.TypeOf(expression) is { IsArray: false } type && types.Describe(type) is { Kind: ShaderNumericKind.Matrix, Rows: > 1, Columns: > 1 };

    private bool IsVector(ExpressionSyntax expression)
        => types.TypeOf(expression) is { IsArray: false } type && types.Describe(type) is { Kind: ShaderNumericKind.Vector };

    /// <summary><c>groupshared</c> を付けて宣言した変数の全体か。宣言を特定できない場合も <see langword="true"/>。</summary>
    private bool IsGroupShared(ExpressionSyntax payload)
        => payload is IdentifierExpressionSyntax identifier
           && (_binder.ResolveName(identifier) is not { Candidates: [{ } candidate] }
               || (candidate.Declarator is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } && declaration.HasModifier("groupshared")));

    private static Limit At(ShaderSyntaxNode node, ShaderSyntaxToken? token, string message, SpirvVersions versions = SpirvVersions.All) => new(node, token?.GetLocation(), message, versions);

    private static Limit At(ShaderSyntaxNode node, ShaderSyntaxNode at, string message, SpirvVersions versions = SpirvVersions.All) => new(node, at.GetLocation(), message, versions);
}
