using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;

namespace Shaderlyn.Rules;

/// <summary>予約語か組み込みの型の名前を、宣言する名前に使用している箇所を報告する (HL0410)。</summary>
/// <remarks>表は、DXC 1.10 (HLSL 2018・2021・202x) と FXC 10.1 で、名前と宣言の場所の組をコンパイルした結果に基づく。</remarks>
internal sealed partial class ReservedNameAnalyzer : HlslNodeAnalyzer
{
    /// <summary>名前を使用できない宣言の範囲。</summary>
    [Flags]
    private enum Reach
    {
        None = 0,

        /// <summary>場所を問わない、構造体・enum・enum の値・定数バッファ・名前空間・セマンティクスの名前。</summary>
        Tag = 1,

        /// <summary>関数・構造体・名前空間の外の、構造体・enum・typedef の名前。</summary>
        FileType = 2,

        /// <summary>関数・構造体・名前空間の外の、変数と関数の名前。</summary>
        FileValue = 4,

        /// <summary>関数・構造体・名前空間の外の定数バッファの、変数の名前。</summary>
        BufferValue = 8,

        /// <summary>関数・構造体・名前空間の外の、型・変数・関数の名前。</summary>
        File = FileType | FileValue | BufferValue,

        Field = 16,

        Parameter = 32,

        /// <summary>場所を問わない typedef の名前。</summary>
        Typedef = 64,

        /// <summary>名前空間の変数の名前。</summary>
        NamespaceValue = 128,

        /// <summary>上のどれでもない名前 (局所変数・メソッドなど)。</summary>
        Other = 256,

        All = Tag | File | Field | Parameter | Typedef | NamespaceValue | Other,
    }

    private static readonly FrozenDictionary<string, (Reach Dxc, Reach Fxc)> Names = BuildNames();

    /// <summary>HLSL 202x では使用できる名前。</summary>
    private static readonly FrozenSet<string> AllowedIn202x = Words("interface sampler_state shared technique Technique technique10 technique11 uniform");

    /// <summary>FXC が大文字と小文字を区別しない予約語。</summary>
    private static readonly FrozenSet<string> CaseInsensitiveInFxc = new[] { "asm", "decl", "pass", "technique" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.ReservedName;

    [GeneratedRegex("^(?<component>bool|int|uint|dword|half|float|double|min16float|min10float|min16int|min12int|min16uint|int32_t|uint32_t|float32_t|int64_t|uint64_t|float64_t)([1-4](x[1-4])?)?$")]
    private static partial Regex NumericTypePattern();

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (Describe(node) is not ({ Text: { Length: > 0 } name } token, var place) || scope.Program.Tree.Language is not HlslLanguageOptions language)
        {
            return;
        }

        (Reach dxc, Reach fxc) = Find(name, scope.Program, language);
        HlslCompilerSet rejecting = ((dxc & place) != 0 ? HlslCompilerSet.Dxc : HlslCompilerSet.None) | ((fxc & place) != 0 ? HlslCompilerSet.Fxc : HlslCompilerSet.None);

        if (rejecting != HlslCompilerSet.None)
        {
            scope.Report(node, token, rejecting, $"'{name}' は{(name.EndsWith("DescriptorHeap", StringComparison.Ordinal) ? "ディスクリプタヒープの名前" : IsTypeName(name) ? "組み込みの型の名前" : "予約語")}なので、ここで宣言する名前には使用できません");
        }
    }

    private static (Reach Dxc, Reach Fxc) Find(string name, AnalyzedProgram program, HlslLanguageOptions language)
    {
        if (NumericTypePattern().Match(name) is { Success: true } numeric)
        {
            string component = numeric.Groups["component"].Value;
            bool isKeyword = name is "bool" or "int" or "float" or "double";
            bool isFxcType = !component.EndsWith("_t", StringComparison.Ordinal) && (component != "dword" || name == "dword");

            // 32 ビットと 64 ビットの幅を明示した型は、HLSL 2018 で追加された。
            bool isDxcType = component is not ("float32_t" or "float64_t" or "int32_t" or "uint32_t")
                             || language.Dialects.IsDefaultOrEmpty || language.Dialects.Any(d => d.Features.ExplicitWidthTypes);
            return (isKeyword ? Reach.All : isDxcType ? Reach.File : Reach.None, isFxcType ? Reach.File : Reach.None);
        }

        (Reach dxc, Reach fxc) = Names.GetValueOrDefault(name);

        if (CaseInsensitiveInFxc.Contains(name))
        {
            fxc = Reach.All;
        }

        bool has202x = language.Dialects.Any(d => d is { Compiler: HlslCompiler.Dxc, LanguageVersion: >= HlslLanguageVersion.Hlsl202x });
        bool hasOlder = language.Dialects.IsDefaultOrEmpty || language.Dialects.Any(d => d is { Compiler: HlslCompiler.Dxc, LanguageVersion: < HlslLanguageVersion.Hlsl202x });

        // HLSL 202x の mutable は、フィールドの修飾子である。
        if (name == "mutable" && !hasOlder)
        {
            dxc &= ~(Reach.Field | Reach.BufferValue);
        }

        if ((name == "static_assert" && !has202x) || (AllowedIn202x.Contains(name) && !hasOlder))
        {
            dxc = Reach.None;
        }

        // ディスクリプタヒープの名前は、シェーダーモデル 6.6 で追加された。
        if (name is "ResourceDescriptorHeap" or "SamplerDescriptorHeap" && HlslShaderModels.Of(program) is null or < 66)
        {
            dxc = Reach.None;
        }

        // FXC の ConstantBuffer<T> と TextureBuffer<T> は、シェーダーモデル 5.1 で追加された。
        if (name is "ConstantBuffer" or "TextureBuffer" && HlslShaderModels.Of(program) == 51)
        {
            fxc = Reach.All;
        }

        return (dxc, fxc);
    }

    /// <summary>宣言する名前と、宣言の場所を返す。</summary>
    private static (ShaderSyntaxToken? Name, Reach Place) Describe(ShaderSyntaxNode node)
    {
        switch (node)
        {
            case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable:
                return (variable.NameToken, declaration.Parent switch
                {
                    StructDeclarationSyntax => Reach.Field,
                    NamespaceDeclarationSyntax => Reach.NamespaceValue,
                    ConstantBufferDeclarationSyntax buffer => IsAtFileScope(buffer) ? Reach.BufferValue : Reach.NamespaceValue,
                    _ => IsAtFileScope(declaration) ? Reach.FileValue : Reach.Other,
                });

            case ParameterSyntax parameter:
                return (parameter.NameToken, Reach.Parameter);

            case FunctionDeclarationSyntax { OperatorTokens.IsDefaultOrEmpty: true } function:
                return (function.NameToken, IsAtFileScope(function) ? Reach.FileValue : Reach.Other);

            case StructDeclarationSyntax { NameToken: { } name } structure:
                return (name, IsAtFileScope(structure) ? Reach.Tag | Reach.FileType : Reach.Tag);

            case EnumDeclarationSyntax { NameToken: { } name } enumeration:
                return (name, IsAtFileScope(enumeration) ? Reach.Tag | Reach.FileType : Reach.Tag);

            case EnumMemberSyntax { Parent: EnumDeclarationSyntax parent } member:
                return (member.NameToken, !parent.IsScoped && IsAtFileScope(parent) ? Reach.Tag | Reach.FileValue : Reach.Tag);

            case ConstantBufferDeclarationSyntax { NameToken: { } name }:
                return (name, Reach.Tag);

            case NamespaceDeclarationSyntax { NameToken: { } name }:
                return (name, Reach.Tag);

            case SemanticSyntax { HasArguments: false } semantic:
                return (semantic.NameToken, Reach.Tag);

            case TypedefDeclarationSyntax typedef:
                return (typedef.Tokens.TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBracketToken).LastOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken),
                    IsAtFileScope(typedef) ? Reach.Typedef | Reach.FileType : Reach.Typedef);

            default:
                return default;
        }
    }

    private static bool IsAtFileScope(ShaderSyntaxNode declaration)
        => declaration.Parent is CompilationUnitSyntax || (declaration.Parent is TemplateDeclarationSyntax template && template.Parent is CompilationUnitSyntax);

    private static bool IsTypeName(string name) => char.IsUpper(name[0]) || NumericTypePattern().IsMatch(name) || name.StartsWith("sampler", StringComparison.Ordinal);

    private static FrozenSet<string> Words(string text) => text.Split(' ').ToFrozenSet(StringComparer.Ordinal);

    private static FrozenDictionary<string, (Reach Dxc, Reach Fxc)> BuildNames()
    {
        Dictionary<string, (Reach, Reach)> names = new(StringComparer.Ordinal);

        Add(Reach.All, Reach.All, "asm auto break case catch cbuffer centroid class column_major const_cast continue default delete discard do dynamic_cast else enum explicit export "
            + "false for friend goto groupshared if in inline inout interface line lineadj linear mutable namespace new nointerpolation noperspective operator out packoffset point private "
            + "protected public register reinterpret_cast return row_major sampler_state shared signed sizeof snorm static_cast struct switch tbuffer technique Technique technique10 "
            + "technique11 template throw triangle triangleadj true try typename uniform union unorm unsigned using virtual void volatile while");
        Add(Reach.All & ~(Reach.BufferValue | Reach.Field), Reach.All, "extern");
        Add(Reach.All & ~(Reach.BufferValue | Reach.Field | Reach.NamespaceValue), Reach.All, "static");
        Add(Reach.Tag | Reach.FileValue | Reach.Parameter | Reach.NamespaceValue | Reach.Other, Reach.All, "typedef");
        Add(Reach.Tag | Reach.FileValue | Reach.Other, Reach.All, "const");
        Add(Reach.All, Reach.None, "char long short this typeid wchar_t static_assert _Static_assert __asm __declspec __inline");
        Add(Reach.None, Reach.All, "asm_fragment BlendState compile compile_fragment CompileShader ComputeShader DepthStencilState DepthStencilView DomainShader fxgroup GeometryShader "
            + "HullShader NULL pixelfragment pixelshader PixelShader RasterizerState RenderTargetView sampler1D sampler2D sampler3D samplerCUBE stateblock stateblock_state String texture texture1D texture2D texture3D "
            + "textureCUBE vertexfragment vertexshader VertexShader");
        Add(Reach.File, Reach.All, "AppendStructuredBuffer Buffer ConsumeStructuredBuffer InputPatch LineStream matrix OutputPatch PointStream RasterizerOrderedBuffer RasterizerOrderedStructuredBuffer RasterizerOrderedTexture1D "
            + "RasterizerOrderedTexture1DArray RasterizerOrderedTexture2D RasterizerOrderedTexture2DArray RasterizerOrderedTexture3D "
            + "RWBuffer RWStructuredBuffer RWTexture1D RWTexture1DArray RWTexture2D RWTexture2DArray RWTexture3D sampler string StructuredBuffer Texture1D Texture1DArray Texture2D Texture2DArray "
            + "Texture2DMS Texture2DMSArray Texture3D TextureCube TextureCubeArray TriangleStream vector");
        Add(Reach.File, Reach.None, "ConstantBuffer DispatchNodeInputRecord dx FeedbackTexture2D int8_t4_packed NodeOutput RayQuery RWTexture2DMS std TextureBuffer uint8_t4_packed");
        Add(Reach.FileType, Reach.All, "ByteAddressBuffer RasterizerOrderedByteAddressBuffer RWByteAddressBuffer SamplerComparisonState SamplerState");
        Add(Reach.FileType, Reach.None, "BuiltInTriangleIntersectionAttributes EmptyNodeInput GlobalRootSignature RayDesc RaytracingAccelerationStructure RaytracingShaderConfig StateObjectConfig");
        Add(Reach.FileValue | Reach.BufferValue, Reach.None, "ResourceDescriptorHeap SamplerDescriptorHeap");
        Add(Reach.Tag, Reach.None, "center globallycoherent indices payload precise primitives reordercoherent sample vertices");

        return names.ToFrozenDictionary(StringComparer.Ordinal);

        void Add(Reach dxc, Reach fxc, string words)
        {
            foreach (string word in words.Split(' '))
            {
                names.Add(word, (dxc, fxc));
            }
        }
    }
}
