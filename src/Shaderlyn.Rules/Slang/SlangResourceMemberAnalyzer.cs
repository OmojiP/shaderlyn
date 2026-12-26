using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang のテクスチャ・バッファ・サンプラーについて、存在しないメンバー (CF0312) と、メソッドや添字が受け付けない引数 (SG0391) を検査する。</summary>
internal sealed class SlangResourceMemberAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.MemberNotFound, SlangRuleDescriptors.LibraryArgumentMismatch];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<Location> reported = [];
        SlangOpenTypes open = SlangOpenTypes.Of(compilation);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            HlslAggregateTypes types = new(compilation, program);
            SlangArguments shapes = new(compilation, program);

            foreach (SyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member when OwnerOf(member.Target) is { } owner:
                        CheckMember(member, owner);
                        break;

                    case ElementAccessExpressionSyntax element when OwnerOf(element.Target) is { } owner && !IsExtended(owner, "__subscript"):
                        CheckSubscript(element, owner);
                        break;
                }
            }

            string? OwnerOf(ExpressionSyntax target)
                => types.TypeOf(target) is { IsArray: false } type && SlangFunctionSignatures.KnowsMembersOf(type.Name) ? type.Name : null;

            void CheckMember(MemberAccessExpressionSyntax member, string owner)
            {
                // __ で始まるメンバーは、標準ライブラリの内部のもの。
                if (!compilation.IsReportable(member.NameToken) || member.Name.StartsWith("__", StringComparison.Ordinal) || IsExtended(owner, member.Name))
                {
                    return;
                }

                InvocationExpressionSyntax? call = member.Parent is InvocationExpressionSyntax parent && parent.Target == member ? parent : null;
                ImmutableArray<ImmutableArray<SlangFunctionSignatures.Parameter>> overloads = SlangFunctionSignatures.FindMember(owner, member.Name);

                if (overloads.IsDefault)
                {
                    Report(HlslRuleDescriptors.MemberNotFound, member.NameToken.GetLocation(),
                        owner, $"{(call is null ? "メンバー" : "メソッド")} '{member.Name}' ", call is null && !SlangFunctionSignatures.FindMember(owner, SlangFunctionSignatures.Subscript).IsDefault
                            ? "要素のメンバーを使用する場合は、添字を付けてください。"
                            : "名前と、対象の型を確認してください。");
                    return;
                }

                if (call is null || call.HasTypeArguments || overloads.IsEmpty)
                {
                    return;
                }

                ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

                if (SlangArguments.ExpandsPack(arguments))
                {
                    return;
                }

                if (!overloads.Any(o => SlangFunctionSignatures.AcceptsCount(o, arguments.Length)))
                {
                    string counts = string.Join("・", overloads.Select(o => o.Length).Distinct().Order());
                    Report(SlangRuleDescriptors.LibraryArgumentMismatch, member.NameToken.GetLocation(),
                        $"{owner} のメソッド '{member.Name}' に、引数を {arguments.Length} 個渡しています。渡せる引数の数は {counts} 個です。");
                    return;
                }

                SlangFunctionSignatures.Argument?[] described = [.. arguments.Select(shapes.Describe)];

                if (!overloads.Any(o => SlangFunctionSignatures.MayAccept(o, described, compilation.TypeSystem)))
                {
                    Report(SlangRuleDescriptors.LibraryArgumentMismatch, member.NameToken.GetLocation(),
                        $"{owner} のメソッド '{member.Name}' に、型の組み合わせが ({SlangArguments.List(described)}) の引数は渡せません。引数の型と、座標などの成分の数を確認してください。");
                }
            }

            void CheckSubscript(ElementAccessExpressionSyntax element, string owner)
            {
                if (!compilation.IsReportable(element) || element.Index is not { } index)
                {
                    return;
                }

                ImmutableArray<ImmutableArray<SlangFunctionSignatures.Parameter>> overloads = SlangFunctionSignatures.FindMember(owner, SlangFunctionSignatures.Subscript);

                if (overloads.IsDefault)
                {
                    Report(SlangRuleDescriptors.LibraryArgumentMismatch, index.GetLocation(), $"{owner} の値に添字は付けられません。");
                }
                else if (shapes.Describe(index) is { } argument && !overloads.Any(o => SlangFunctionSignatures.MayAccept(o, [argument], compilation.TypeSystem)))
                {
                    Report(SlangRuleDescriptors.LibraryArgumentMismatch, index.GetLocation(), $"{owner} の添字に {argument.Type} の値は使用できません。添字の成分の数を確認してください。");
                }
            }

            void Report(DiagnosticDescriptor descriptor, Location? location, params object[] arguments)
            {
                if (location is not null && reported.Add(location))
                {
                    context.ReportDiagnostic(Diagnostic.Create(descriptor, location, arguments));
                }
            }
        }

        // 標準ライブラリのテクスチャの型は、_Texture の別名である。
        bool IsExtended(string type, string member) => open.MayHaveMember(type, member) || open.MayHaveMember("_Texture", member);
    }
}
