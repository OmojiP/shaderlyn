using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Rules;

/// <summary>組み込みの型に指定した引数の数と種類の誤り (<c>Buffer&lt;float, 4&gt;</c>・<c>Texture2DMS&lt;float, float&gt;</c> など) と、可変個の仮引数の誤りを報告する (HL0422)。</summary>
/// <remarks>表は、DXC 1.10 と FXC 10.1 で、型と引数の組をコンパイルした結果に基づく。</remarks>
internal sealed class BuiltInTypeArgumentAnalyzer : HlslNodeAnalyzer
{
    /// <summary>型ごとの引数の種類。<c>T</c> は型、<c>N</c> は値を表す。空の場合は引数を指定できない。</summary>
    private static readonly FrozenDictionary<string, string> Parameters = BuildParameters();

    /// <summary>FXC が、すべての引数を必要とする型。</summary>
    private static readonly FrozenSet<string> CompleteInFxc = new[] { "vector", "matrix", "InputPatch", "OutputPatch" }.ToFrozenSet(StringComparer.Ordinal);

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidTemplateArgument;

    /// <summary>組み込みの型の、指定した位置の引数が型か。</summary>
    internal static bool IsTypeParameter(string name, int index) => Parameters.TryGetValue(name, out string? kinds) && index < kinds.Length && kinds[index] == 'T';

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        CheckPack(node, scope);

        if (node is TypeSyntax { QualifierTokens.IsDefaultOrEmpty: true, OpenAngle: not null, NameToken: { } structure }
            && !Parameters.ContainsKey(structure.Text) && scope.Binder.IsStructType(structure.Text) && !scope.Binder.IsTemplateStruct(structure.Text))
        {
            scope.Report(node, structure, HlslCompilerSet.Both, $"'{structure.Text}' はテンプレートではないので、引数を指定できません");
            return;
        }

        ImmutableArray<ShaderSyntaxToken> tokens = node switch
        {
            TypeSyntax { OpenAngle: { } open } type => [.. type.QualifierTokens, type.NameToken, open, .. type.TemplateArguments, .. Close(type.CloseAngle)],
            InvocationExpressionSyntax { HasTypeArguments: true, OpenAngle: { } open, Target: IdentifierExpressionSyntax target } call => [target.Identifier, open, .. call.TypeArgumentTokens, .. Close(call.CloseAngle)],
            TypedefDeclarationSyntax typedef => typedef.Tokens,
            IncompleteDeclarationSyntax { Tokens: [{ Text: "_Static_assert" or "static_assert" }, ..] } assertion => assertion.Tokens,
            _ => [],
        };

        CheckPointers(node, scope, tokens);

        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            string name = tokens[i].Text;

            // vk::SampledTexture2D などの型は、vk 名前空間だけに存在する。
            if (tokens[i + 1].Text == "<"
                && (i > 0 && tokens[i - 1].Kind == ShaderSyntaxKind.ColonColonToken ? i > 1 && tokens[i - 2].Text == "vk" && ResourceElementTypeAnalyzer.IsSampledTexture(name) : Parameters.ContainsKey(name))
                && !scope.Binder.IsStructType(name))
            {
                CheckArguments(node, scope, tokens[i], tokens[i + 1], VectorTypeArgumentAnalyzer.ReadArguments(tokens, i + 2));
            }
        }

        static ImmutableArray<ShaderSyntaxToken> Close(ShaderSyntaxToken? token) => token is null ? [] : [token];
    }

    /// <summary>型引数に書いた、ポインターと参照の型を検査する。演算の <c>*</c> と <c>&amp;</c> は、後ろに値が続く。</summary>
    private static void CheckPointers(ShaderSyntaxNode node, Scope scope, ImmutableArray<ShaderSyntaxToken> tokens)
    {
        int depth = 0;

        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            depth += tokens[i].Text switch { "<" => 1, ">" => -1, ">>" => -2, _ => 0 };

            if (depth > 0
                && tokens[i].Kind is ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.AmpersandToken
                && tokens[i - 1].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.GreaterThanToken
                && tokens[i + 1].Kind is ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken or ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.AmpersandToken)
            {
                scope.Report(node, tokens[i], HlslCompilerSet.Both, $"型引数に{(tokens[i].Kind == ShaderSyntaxKind.AsteriskToken ? "ポインター" : "参照")}の型は指定できません");
                return;
            }
        }
    }

    /// <summary>可変個の仮引数 (HLSL 202x) の宣言の順序と、<c>sizeof...</c> に指定した名前を検査する。</summary>
    private static void CheckPack(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            // 関数のテンプレートでは、後ろの仮引数を実引数から決められる。
            case TemplateDeclarationSyntax { Declaration: StructDeclarationSyntax { SpecializationTokens.IsEmpty: true } } template
                when HlslTemplateParameter.Read(template).SkipLast(1).Any(p => p.IsPack) && template.ParameterTokens.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.DotToken) is { } dots:
                scope.Report(template, dots, HlslCompilerSet.Dxc, "構造体のテンプレートの可変個の仮引数は、最後に書いてください");
                break;

            case IncompleteExpressionSyntax { Tokens: [{ Text: "sizeof" }, { Kind: ShaderSyntaxKind.DotToken }, _, _, _, { Kind: ShaderSyntaxKind.IdentifierToken } pack, _] } when !IsPackName(pack.Text):
                scope.Report(node, pack, HlslCompilerSet.Dxc, $"sizeof... に '{pack.Text}' は指定できません。可変個の仮引数の名前を指定してください");
                break;
        }

        bool IsPackName(string name) => node.Ancestors().Any(a => a switch
        {
            TemplateDeclarationSyntax template => HlslTemplateParameter.Read(template).Any(p => p.IsPack && p.Name == name),
            FunctionDeclarationSyntax function => function.ParameterList.Any(p => p.IsPack && p.Name == name),
            _ => false,
        });
    }

    private static void CheckArguments(ShaderSyntaxNode node, Scope scope, ShaderSyntaxToken name, ShaderSyntaxToken open, List<ImmutableArray<ShaderSyntaxToken>> arguments)
    {
        string expected = Parameters.GetValueOrDefault(name.Text, "T");

        if (expected.Length == 0)
        {
            scope.Report(node, open, HlslCompilerSet.Both, $"{name.Text} に型引数は指定できません。型引数を付けずに使用してください");
            return;
        }

        // Texture2D<> のように、引数を 1 つも指定しない場合。
        if (arguments is [{ IsEmpty: true }])
        {
            return;
        }

        for (int i = 0; i < Math.Min(arguments.Count, expected.Length); i++)
        {
            if (arguments[i] is [{ } first, ..] argument && IsType(node, scope, argument) is { } isType && isType != (expected[i] == 'T'))
            {
                scope.Report(node, first, HlslCompilerSet.Both, $"{name.Text} の第 {i + 1} 引数に {string.Concat(argument.Select(t => t.Text))} は指定できません。{(isType ? "整数の値" : "型")}を指定してください");
                return;
            }
        }

        if (arguments.Count > expected.Length)
        {
            if (arguments[expected.Length] is [{ } extra, ..])
            {
                scope.Report(node, extra, HlslCompilerSet.Both, $"{name.Text} の引数が多すぎます。指定できる引数は {expected.Length} 個までです");
            }
        }
        else if (arguments.Count < expected.Length && CompleteInFxc.Contains(name.Text))
        {
            scope.Report(node, name, HlslCompilerSet.Fxc, $"{name.Text} の引数を省略できません。{expected.Length} 個の引数を指定してください");
        }
    }

    /// <summary>引数が型か値か。特定できない場合は <see langword="null"/>。</summary>
    private static bool? IsType(ShaderSyntaxNode node, Scope scope, ImmutableArray<ShaderSyntaxToken> argument)
    {
        if (argument is [{ Kind: ShaderSyntaxKind.NumericLiteralToken } or { Text: "true" or "false" }] or [{ Text: "-" or "+" or "~" or "!" or "(" }, ..])
        {
            return false;
        }

        string name = argument[0].Text;

        return (argument.Length == 1 || argument[1].Text == "<")
            && (scope.IsNumeric(name) || Parameters.ContainsKey(name) || scope.Binder.IsStructType(name))
            && !node.Ancestors().OfType<TemplateDeclarationSyntax>().Any(t => t.ParameterNames.Contains(name))
                ? true
                : null;
    }

    private static FrozenDictionary<string, string> BuildParameters()
    {
        Dictionary<string, string> parameters = new(StringComparer.Ordinal);

        Add("T", "Buffer RWBuffer RasterizerOrderedBuffer Texture1D Texture1DArray Texture2D Texture2DArray Texture3D TextureCube TextureCubeArray RWTexture1D RWTexture1DArray RWTexture2D RWTexture2DArray RWTexture3D "
            + "RasterizerOrderedTexture1D RasterizerOrderedTexture1DArray RasterizerOrderedTexture2D RasterizerOrderedTexture2DArray RasterizerOrderedTexture3D StructuredBuffer RWStructuredBuffer AppendStructuredBuffer "
            + "ConsumeStructuredBuffer RasterizerOrderedStructuredBuffer ConstantBuffer TextureBuffer PointStream LineStream TriangleStream DispatchNodeInputRecord RWDispatchNodeInputRecord GroupNodeInputRecords "
            + "RWGroupNodeInputRecords ThreadNodeInputRecord RWThreadNodeInputRecord NodeOutput NodeOutputArray ThreadNodeOutputRecords GroupNodeOutputRecords");
        Add("TN", "Texture2DMS Texture2DMSArray RWTexture2DMS RWTexture2DMSArray InputPatch OutputPatch vector");
        Add("TNN", "matrix");
        Add("N", "FeedbackTexture2D FeedbackTexture2DArray");
        Add("NN", "RayQuery");
        Add(string.Empty, "SamplerState SamplerComparisonState ByteAddressBuffer RWByteAddressBuffer RasterizerOrderedByteAddressBuffer RaytracingAccelerationStructure");
        return parameters.ToFrozenDictionary(StringComparer.Ordinal);

        void Add(string kinds, string names)
        {
            foreach (string name in names.Split(' '))
            {
                parameters.Add(name, kinds);
            }
        }
    }
}
