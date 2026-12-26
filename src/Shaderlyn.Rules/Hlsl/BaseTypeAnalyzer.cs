using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;

namespace Shaderlyn.Rules;

/// <summary>構造体の継承元に使用できない型、継承元の誤った組み合わせ、インターフェイスのメソッドの実装の誤りを報告する (HL0384)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 で、継承元の型を変えてコンパイルした結果に基づく。</remarks>
internal sealed class BaseTypeAnalyzer : HlslNodeAnalyzer
{
    /// <summary>継承できない、レイトレーシングの組み込みの型か。</summary>
    private static bool IsFinal(string name) => name is "RayDesc" or "BuiltInTriangleIntersectionAttributes" or "BuiltInTrianglePositions" or "RaytracingAccelerationStructure" or "RayQuery"
        or "GlobalRootSignature" or "LocalRootSignature" or "StateObjectConfig" or "SubobjectToExportsAssociation" or "RaytracingShaderConfig" or "RaytracingPipelineConfig" or "RaytracingPipelineConfig1"
        or "TriangleHitGroup" or "ProceduralPrimitiveHitGroup";

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidBaseType;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (node is not StructDeclarationSyntax { BaseType: not null } structure)
        {
            return;
        }

        if (structure.Keyword.Text == "interface")
        {
            scope.Report(structure, structure.BaseTypes[0].NameToken, HlslCompilerSet.Both, "インターフェイスは、ほかの型を継承できません");
            return;
        }

        HashSet<string> dependent = [.. structure.Ancestors().OfType<TemplateDeclarationSyntax>().SelectMany(t => t.ParameterNames)];
        List<string> parents = [];
        bool hasConcrete = false;
        List<StructDeclarationSyntax> interfaces = [];

        foreach (TypeSyntax parent in structure.BaseTypes)
        {
            string name = parent.NameToken.Text;

            if (name is "PointStream" or "LineStream" or "TriangleStream" or "InputPatch" or "OutputPatch" or "ConstantBuffer" or "TextureBuffer" && !scope.Binder.IsStructType(name))
            {
                scope.Report(structure, parent.NameToken, HlslCompilerSet.Both, $"'{name}' は継承できません。継承できるのは、構造体・クラス・インターフェイスだけです");
                continue;
            }

            if (!parent.NestedTypeTokens.IsEmpty || !parent.QualifierTokens.IsEmpty || dependent.Contains(name))
            {
                continue;
            }

            if (name == structure.Name)
            {
                scope.Report(structure, parent.NameToken, HlslCompilerSet.Both, $"構造体 '{structure.Name}' は、自分自身を継承できません");
            }
            else if (scope.IsNumeric(parent.Name) || ResourceElementTypeAnalyzer.IsResource(parent.Name) || parent.Name is "void" or "string" or "sampler" || (IsFinal(name) && !scope.Binder.IsStructType(name)) || scope.Binder.TryGetEnum(parent.Name, out _))
            {
                scope.Report(structure, parent.NameToken, HlslCompilerSet.Both, $"'{name}' は継承できません。継承できるのは、構造体・クラス・インターフェイスだけです");
            }
            else if (name is "public" or "private" or "protected")
            {
                scope.Report(structure, parent.NameToken, HlslCompilerSet.Both, $"継承元に '{name}' は指定できません");
            }
            else if (parent.AliasOf is not null && scope.Binder.IsStructType(parent.Name))
            {
                scope.Report(structure, parent.NameToken, HlslCompilerSet.Fxc, $"typedef の別名 '{name}' は継承できません。元の型の名前を書いてください");
            }
            else if (scope.Program.Structs.Where(s => s.Name == name).ToArray() is [{ } declared])
            {
                if (declared.Keyword.Text == "interface")
                {
                    interfaces.Add(declared);

                    if (parents.Contains(name))
                    {
                        scope.Report(structure, parent.NameToken, HlslCompilerSet.Dxc, $"インターフェイス '{name}' を 2 回継承しています");
                    }
                }
                else if (hasConcrete)
                {
                    scope.Report(structure, parent.NameToken, HlslCompilerSet.Both, "継承できる構造体は 1 つだけです。2 つ目以降には、インターフェイスだけを指定できます");
                }
                else
                {
                    hasConcrete = true;
                }
            }

            parents.Add(name);
        }

        // 継承した構造体のメソッドも、インターフェイスのメソッドの実装になる。
        if (!hasConcrete && structure.BaseTypes.Length == interfaces.Count && dependent.Count == 0)
        {
            foreach (StructDeclarationSyntax contract in interfaces)
            {
                CheckMethods(structure, contract, scope);
            }
        }
    }

    /// <summary>インターフェイスのメソッドの実装を検査する。DXC は、実装が存在しない構造体を、使用するまで誤りにしない。</summary>
    private static void CheckMethods(StructDeclarationSyntax structure, StructDeclarationSyntax contract, Scope scope)
    {
        FunctionDeclarationSyntax[] methods = [.. structure.Members.OfType<FunctionDeclarationSyntax>()];

        // マクロやテンプレートのメンバーを含む場合は、メソッドの一覧を特定できない。
        if (structure.Members.Concat(contract.Members).Any(m => m is not (FunctionDeclarationSyntax or VariableDeclarationSyntax)))
        {
            return;
        }

        ConditionMap conditions = scope.Compilation.GetConditionMap();

        foreach (FunctionDeclarationSyntax required in contract.Members.OfType<FunctionDeclarationSyntax>())
        {
            FunctionDeclarationSyntax[] matching = [.. methods.Where(m => m.Name == required.Name && HasSameParameters(m, required))];

            if (matching.Length == 0)
            {
                scope.Report(structure, structure.NameToken!, HlslCompilerSet.Fxc,
                    $"'{structure.Name}' に、インターフェイス '{contract.Name}' のメソッド '{required.Name}' の実装が存在しません。", conditions.GetCondition(required));
            }
            else if (matching is [{ } method] && method.ReturnType.Name != required.ReturnType.Name && IsComparable(method.ReturnType) && IsComparable(required.ReturnType))
            {
                scope.Report(method, method.NameToken, HlslCompilerSet.Both, $"'{method.Name}' の戻り値の型が、インターフェイス '{contract.Name}' の宣言 ({required.ReturnType.Name}) と一致しません。");
            }
        }

        bool HasSameParameters(FunctionDeclarationSyntax method, FunctionDeclarationSyntax required)
        {
            ParameterSyntax[] left = [.. method.ParameterList];
            ParameterSyntax[] right = [.. required.ParameterList];
            return left.Length == right.Length
                && left.Zip(right).All(p => p.First.Type.Name == p.Second.Type.Name || !IsComparable(p.First.Type) || !IsComparable(p.Second.Type));
        }

        bool IsComparable(TypeSyntax type) => type.Name == "void" || scope.IsNumeric(type.Name);
    }
}
