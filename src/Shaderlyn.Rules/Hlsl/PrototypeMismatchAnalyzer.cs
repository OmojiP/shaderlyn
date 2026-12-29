using System.Globalization;
using System.Runtime.CompilerServices;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Core.Syntax;

namespace Shaderlyn.Rules;

/// <summary>同じ関数の 2 つの宣言で、戻り値の型・<c>static</c>・仮引数の既定値が一致しないことと、エントリポイントの多重定義 (DXC) を報告する (HL0411)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 の結果に基づく。FXC は、定義より後の宣言を検査しない。本体が 2 つ存在する場合は、CF0314 が報告する。</remarks>
internal sealed class PrototypeMismatchAnalyzer : HlslNodeAnalyzer
{
    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.PrototypeMismatch;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        if (node is not FunctionDeclarationSyntax { Parent: CompilationUnitSyntax or NamespaceDeclarationSyntax, NameToken.IsMissing: false, IsOperator: false } later)
        {
            return;
        }

        HlslCompilerSet compilers = HlslCompilerSets.Of(scope.Program.Tree.Hlsl());
        HashSet<string> aliases = compilers == HlslCompilerSet.Fxc ? RedeclarationAnalyzer.AliasesOf(scope.Program.Tree) : [];
        string shape = ShapeOf(later);
        ConditionMap conditions = scope.Compilation.GetConditionMap();

        foreach (FunctionDeclarationSyntax earlier in EarlierDeclarations(later, scope.Program))
        {
            if (earlier.Name == later.Name && earlier.Parent is CompilationUnitSyntax && earlier.QualifierTokens.IsEmpty && later.QualifierTokens.IsEmpty
                && ShapeOf(earlier) != shape
                && FindEntryOverload(earlier, later, scope.Program) is { } overload)
            {
                SymbolCondition exists = PresenceOf(earlier, conditions).And(PresenceOf(later, conditions));

                if (!exists.IsUnknown && conditions.IsPossible(exists))
                {
                    scope.Report(later, later.NameToken, HlslCompilerSet.Dxc, $"{overload} ({DescribeLine(earlier, later)}に別の宣言があります)", PresenceOf(earlier, conditions));
                    return;
                }
            }

            if (earlier.Name != later.Name || !earlier.QualifierTokens.IsEmpty || (earlier.IsDefinition && later.IsDefinition)
                || ShapeOf(earlier) != shape)
            {
                continue;
            }

            SymbolCondition when = PresenceOf(earlier, conditions);
            SymbolCondition both = when.And(PresenceOf(later, conditions));

            if (both.IsUnknown || !conditions.IsPossible(both))
            {
                continue;
            }

            HlslCompilerSet fxc = earlier.IsDefinition ? HlslCompilerSet.None : HlslCompilerSet.Fxc;
            string place = DescribeLine(earlier, later);

            if (HaveDifferentTypes(earlier.ReturnType, later.ReturnType))
            {
                scope.Report(later, later.NameToken, HlslCompilerSet.Dxc | fxc, $"関数 '{later.Name}' の戻り値の型が、{place}の宣言の型 '{earlier.ReturnType.Name}' と一致しません", when);
                return;
            }

            bool isStatic = IsStatic(later);

            // 構造体の外の定義には、static を付けない。
            if (IsStatic(earlier) != isStatic && !later.IsMethodDefinition)
            {
                scope.Report(later, later.NameToken, fxc | (isStatic ? HlslCompilerSet.Dxc : HlslCompilerSet.None), $"関数 '{later.Name}' の static の有無が、{place}の宣言と一致しません", when);
                return;
            }

            foreach ((ParameterSyntax before, ParameterSyntax after) in earlier.ParameterList.Zip(later.ParameterList))
            {
                if (after.DefaultValue is not null)
                {
                    scope.Report(
                        later,
                        after.NameToken,
                        fxc | (before.DefaultValue is not null ? HlslCompilerSet.Dxc : HlslCompilerSet.None),
                        $"仮引数 '{after.Name}' の既定値は、最初の宣言 ({place}) だけに指定してください",
                        when);
                    return;
                }
            }
        }

        string ShapeOf(FunctionDeclarationSyntax function)
            => RedeclarationAnalyzer.DescribeShape(function, compilers, aliases)[function.QualifierTokens.Sum(t => t.Text.Length)..];

        static bool IsStatic(FunctionDeclarationSyntax function) => function.ModifierTokens.Any(m => m.Text == "static");
    }

    /// <summary>木ごとの、名前空間と構造体の外で宣言した関数。名前ごとに、書いた順に並べる。</summary>
    private static readonly ConditionalWeakTable<AnalyzedProgram, ILookup<string, FunctionDeclarationSyntax>> FileScopeFunctions = [];

    private static ILookup<string, FunctionDeclarationSyntax> FindFileScopeFunctions(AnalyzedProgram program)
        => program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>().ToLookup(f => f.Name, StringComparer.Ordinal);

    /// <summary>同じ有効範囲の、先に書いた関数の宣言。構造体の外の定義の場合は、構造体の中の宣言。</summary>
    private static IEnumerable<FunctionDeclarationSyntax> EarlierDeclarations(FunctionDeclarationSyntax later, AnalyzedProgram program)
    {
        if (later.IsMethodDefinition)
        {
            return later.Parent is CompilationUnitSyntax && later.QualifierTokens.Length == 2
                && program.Structs.Where(s => s.Name == later.OwnerName).ToArray() is [{ GenericParameterTokens.IsEmpty: true, Parent: CompilationUnitSyntax } owner]
                    ? owner.Members.OfType<FunctionDeclarationSyntax>()
                    : [];
        }

        if (later.Parent is not NamespaceDeclarationSyntax inner)
        {
            return FileScopeFunctions.GetValue(program, FindFileScopeFunctions)[later.Name].TakeWhile(f => f != later);
        }

        string path = PathOf(inner);
        return Namespaces(program.Tree.Root.Declarations).Where(n => PathOf(n) == path).SelectMany(n => n.Members).TakeWhile(d => d != later).OfType<FunctionDeclarationSyntax>();

        static IEnumerable<NamespaceDeclarationSyntax> Namespaces(IEnumerable<DeclarationSyntax> declarations)
            => declarations.OfType<NamespaceDeclarationSyntax>().SelectMany(n => Namespaces(n.Members).Prepend(n));

        static string PathOf(NamespaceDeclarationSyntax space)
            => string.Join("::", space.Ancestors().OfType<NamespaceDeclarationSyntax>().Prepend(space).Select(n => n.NameToken?.Text));
    }

    /// <summary>仮引数の異なる同じ名前の関数が、エントリポイントの多重定義になる場合に、その説明を返す。</summary>
    /// <remarks>DXC は、ライブラリでは [shader] を付けた定義どうしだけを誤りにする。</remarks>
    private static string? FindEntryOverload(FunctionDeclarationSyntax earlier, FunctionDeclarationSyntax later, AnalyzedProgram program)
    {
        if (program.Unit.Target is null or { Stage: HlslShaderStage.Library })
        {
            return IsShader(earlier) && IsShader(later) ? $"[shader] を付けた関数 '{later.Name}' が 2 つ以上存在します" : null;
        }

        return program.EntryPoints.Any(e => e.Name == later.Name) ? $"エントリポイント '{later.Name}' は、多重定義できません" : null;

        static bool IsShader(FunctionDeclarationSyntax function) => function.IsDefinition && function.Attributes.Any(a => a.Name.Equals("shader", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>宣言の型がこの組み合わせになる条件。マクロで書いた型は、関数の一部だけが構成ごとに複製される。</summary>
    private static SymbolCondition PresenceOf(FunctionDeclarationSyntax function, ConditionMap conditions)
        => function.ParameterList.Aggregate(conditions.GetCondition(function).And(conditions.GetCondition(function.ReturnType)), (when, parameter) => when.And(conditions.GetCondition(parameter)));

    /// <summary>戻り値の型が異なるか。別名と、最小精度の型どうしのように、同じ型を表す可能性がある組は除く。</summary>
    private static bool HaveDifferentTypes(TypeSyntax first, TypeSyntax second)
    {
        return Describe(first) != Describe(second) && !(MayBeAlias(first) && MayBeAlias(second));

        static string Describe(TypeSyntax type) => (type.OverloadShape == "dword" ? "uint" : type.OverloadShape) + string.Concat(type.ArrayRanks.Select(t => t.Text));

        static bool MayBeAlias(TypeSyntax type)
            => type.Name.Contains("_t", StringComparison.Ordinal) || type.Name.StartsWith("min1", StringComparison.Ordinal) || type.Name.StartsWith("half", StringComparison.Ordinal);
    }

    private static string DescribeLine(FunctionDeclarationSyntax earlier, FunctionDeclarationSyntax later)
    {
        Location at = earlier.NameToken.GetLocation();
        string line = (at.LineSpan.Start.Line + 1).ToString(CultureInfo.InvariantCulture) + " 行目";
        return at.FilePath == later.NameToken.GetLocation().FilePath ? line : $"{Path.GetFileName(at.FilePath)} の {line}";
    }
}
