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

/// <summary>Slang のテクスチャ・バッファ・サンプラーについて、存在しないメンバー (CF0312) と、メソッドや添字が受け付けない引数 (SG0509) を検査する。</summary>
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

                    // 資源の配列には、要素の数を取得する getCount() だけがある。
                    case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Name: not "getCount" } whole
                        when types.TypeOf(whole.Target) is { IsArray: true } array && (SlangFunctionSignatures.KnowsMembersOf(array.Name) || array.Name is "ConstantBuffer" or "ParameterBlock") && compilation.IsReportable(whole.NameToken)
                             && !whole.NameToken.IsMissing && !compilation.AllDeclaredNames.Contains(whole.Name) && !compilation.UnanalyzedIdentifiers.Contains(whole.Name)
                             && !SlangLibraryCallAnalyzer.ImportsStandardModule(program.Tree.PreprocessResult.Tokens)
                             && !(whole.Name == "length" && compilation.TypeSystem.ForTree(program.Tree) is SlangTypeSystem { EqualityComparesWholeValues: true }):
                        Report(HlslRuleDescriptors.MemberNotFound, whole.NameToken.GetLocation(), $"{array.Name} の配列", $"メンバー '{whole.Name}' ", "要素のメンバーは、添字を付けて参照してください。");
                        break;

                    // WTexture2D などの書き込み専用のテクスチャは、Store だけで書き込む。
                    case ElementAccessExpressionSyntax written when WriteOnlyOwner(written.Target) is { } writeOnly && !IsExtended(writeOnly, "__subscript"):
                        Report(SlangRuleDescriptors.LibraryArgumentMismatch, written.OpenBracket.GetLocation(), $"{writeOnly} は添字を使用できません。Store(…) で書き込んでください。");
                        break;

                    case MemberAccessExpressionSyntax { Name: "Load" } read when WriteOnlyOwner(read.Target) is { } writeOnly && !IsExtended(writeOnly, "Load"):
                        Report(HlslRuleDescriptors.MemberNotFound, read.NameToken.GetLocation(), writeOnly, "メソッド 'Load' ", "書き込み専用のテクスチャは読み取れません。");
                        break;

                    case ElementAccessExpressionSyntax element when OwnerOf(element.Target) is { } owner && !IsExtended(owner, "__subscript"):
                        CheckSubscript(element, owner);
                        break;
                }
            }

            string? WriteOnlyOwner(ExpressionSyntax target)
                => compilation.GetExpressionTypeBinder(program) is var binder && target is IdentifierExpressionSyntax name
                   && binder.ResolveName(name).Candidates is [{ Declarator: ParameterSyntax { IsArray: false } or VariableDeclaratorSyntax { IsArray: false } } only] && only.Declarator is var declarator
                   && (declarator is ParameterSyntax parameter ? parameter.Type : (declarator.Parent as VariableDeclarationSyntax)?.Type)?.NameToken.Text is { } type
                   && type is "WTexture1D" or "WTexture2D" or "WTexture3D" or "WTexture1DArray" or "WTexture2DArray"
                   && !compilation.AllDeclaredNames.Contains(type) ? type : null;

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

                if (call is not null && DescribeAccess(owner, member.Name, call) is { } access)
                {
                    Report(SlangRuleDescriptors.LibraryArgumentMismatch, member.NameToken.GetLocation(), access);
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

                if (Array.FindIndex(arguments, a => a is LiteralExpressionSyntax) is >= 0 and var literal
                    && Enumerable.Range(literal, arguments.Length - literal).FirstOrDefault(i => arguments[i] is LiteralExpressionSyntax
                        && overloads.Where(o => SlangFunctionSignatures.AcceptsCount(o, arguments.Length)).All(o => o[i].IsOut), -1) is >= 0 and var written)
                {
                    Report(SlangRuleDescriptors.LibraryArgumentMismatch, member.NameToken.GetLocation(), $"{owner} のメソッド '{member.Name}' の第 {written + 1} 引数は書き込み先なので、変数を渡してください。");
                    return;
                }

                if (!overloads.Any(o => SlangFunctionSignatures.MayAccept(o, described, compilation.TypeSystem)))
                {
                    Report(SlangRuleDescriptors.LibraryArgumentMismatch, member.NameToken.GetLocation(),
                        $"{owner} のメソッド '{member.Name}' に、型の組み合わせが ({SlangArguments.List(described)}) の引数は渡せません。引数の型と、座標などの成分の数を確認してください。");
                }
            }

            // 型引数で決まる Load と Store の、引数の数と位置の型。
            string? DescribeAccess(string owner, string name, InvocationExpressionSyntax call)
            {
                bool isBytes = owner.EndsWith("ByteAddressBuffer", StringComparison.Ordinal);

                if (!(name == "Load" && (isBytes || owner is "StructuredBuffer" or "RWStructuredBuffer" or "RasterizerOrderedStructuredBuffer")) && !(name == "Store" && isBytes && owner != "ByteAddressBuffer"))
                {
                    return null;
                }

                ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];
                int required = name == "Load" ? 1 : 2;

                return SlangArguments.ExpandsPack(arguments) ? null
                    : arguments.Length < required ? $"{owner} のメソッド '{name}' に、引数を {arguments.Length} 個渡しています。{required} 個以上必要です。"
                    : name == "Load" && !isBytes && arguments.Length > 2 ? $"{owner} のメソッド '{name}' に、引数を {arguments.Length} 個渡しています。渡せる引数の数は 1・2 個です。"
                    : name == "Load" && (!isBytes || call.HasTypeArguments) && arguments is [_, LiteralExpressionSyntax]
                        ? $"{owner} のメソッド '{name}' の第 2 引数は{(isBytes ? "指定できません。" : "書き込み先なので、変数を渡してください。")}{(isBytes ? "アラインメントは LoadAligned で指定してください。" : string.Empty)}"
                    : shapes.Describe(arguments[0]) is { } position
                      && (position.Kind == SlangFunctionSignatures.ArgumentKind.Enumeration ? !isBytes || name == "Store"
                          : position.Shape is not { } shape || shape.Rows * shape.Columns != 1 || (!isBytes && shape.BaseName is "float" or "half" or "double"))
                        ? $"{owner} のメソッド '{name}' の位置に {position.Type} の値は使用できません。整数の値を渡してください。"
                    : null;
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
