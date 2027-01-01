using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>メモリの修飾子 (<c>globallycoherent</c>・<c>readonly</c> など) を付けた変数を、同じ修飾子のない仮引数に渡す呼び出し (SG0512) と、修飾子を書けない場所 (SG0102) を検査する。</summary>
/// <remarks>規則は slangc 2026.19 の結果に基づく (E30048・E31201・E31206)。slangc は、変数の名前を直接書いた実引数だけを検査する。</remarks>
internal sealed partial class SlangMemoryQualifierAnalyzer : SemanticRuleAnalyzer
{
    private const string Coherent = "coherent";

    /// <summary>メモリの修飾子。<c>restrict</c> は、実引数の検査の対象にならない。</summary>
    private static readonly FrozenSet<string> Qualifiers = FrozenSet.Create(StringComparer.Ordinal, Coherent, "globallycoherent", "readonly", "writeonly", "volatile", "restrict");

    /// <summary>画像を受け取る組み込み関数が、第 1 引数に受け付ける修飾子。</summary>
    private static readonly FrozenDictionary<string, string[]> ImageFunctions = new Dictionary<string, string[]>
    {
        ["imageSize"] = ["readonly", "writeonly"],
        ["imageLoad"] = ["readonly"],
        ["imageStore"] = ["writeonly"],
        ["imageAtomicAdd"] = [],
        ["imageAtomicMin"] = [],
        ["imageAtomicMax"] = [],
        ["imageAtomicAnd"] = [],
        ["imageAtomicOr"] = [],
        ["imageAtomicXor"] = [],
        ["imageAtomicExchange"] = [],
        ["imageAtomicCompSwap"] = [],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.MemoryQualifierMismatch, SlangRuleDescriptors.ModifierNotAllowed];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

            if (!tokens.Any(t => Qualifiers.Contains(t.Text)))
            {
                continue;
            }

            void Report(DiagnosticDescriptor descriptor, ShaderSyntaxToken at, string message)
            {
                if (compilation.IsReportable(at) && at.GetLocation() is { } location && reported.Add(location))
                {
                    context.ReportDiagnostic(Diagnostic.Create(descriptor, location, message));
                }
            }

            bool isGlsl = SlangTypeSystem.EnablesGlsl(program.Tree);
            FunctionDeclarationSyntax[] functions = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()];
            CheckVariables(tokens, isGlsl, Report);
            CheckFunctions(functions, compilation, isGlsl, Report);
            CheckArguments(program, functions, compilation, Report);
        }
    }

    /// <summary>局所変数と、GLSL の書き方で許可されていない構造体・ブロックのメンバーの修飾子。</summary>
    private static void CheckVariables(ImmutableArray<ShaderSyntaxToken> tokens, bool isGlsl, Action<DiagnosticDescriptor, ShaderSyntaxToken, string> report)
    {
        Stack<string> scopes = new();
        int parentheses = 0;
        string next = string.Empty;

        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenParenToken:
                    parentheses++;
                    break;

                case ShaderSyntaxKind.CloseParenToken:
                    parentheses--;
                    next = parentheses == 0 ? "function" : next;
                    break;

                case ShaderSyntaxKind.SemicolonToken:
                    next = string.Empty;
                    break;

                case ShaderSyntaxKind.OpenBraceToken:
                    // 関数の中のブロックと初期値の波括弧は、外側と同じ範囲にする。
                    scopes.Push(next.Length > 0 ? next : scopes.Count > 0 ? scopes.Peek() : string.Empty);
                    next = string.Empty;
                    break;

                case ShaderSyntaxKind.CloseBraceToken:
                    scopes.TryPop(out _);
                    next = string.Empty;
                    break;

                case ShaderSyntaxKind.IdentifierToken when tokens[i].Text is "struct" or "class" or "interface" or "extension":
                    next = scopes.Count > 0 && scopes.Peek() is "struct" or "nested" or "block" ? "nested" : "struct";
                    break;

                case ShaderSyntaxKind.IdentifierToken when tokens[i].Text is "namespace" or "enum" or "property" or "__subscript":
                    next = "other";
                    break;

                case ShaderSyntaxKind.IdentifierToken when tokens[i].Text is "cbuffer" or "tbuffer" or "buffer" or "uniform" && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken:
                    next = "block";
                    break;

                case ShaderSyntaxKind.IdentifierToken when parentheses == 0 && scopes.Count > 0 && Qualifiers.Contains(tokens[i].Text) && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                    && tokens[i - 1].Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken:
                {
                    string text = tokens[i].Text;

                    if (scopes.Peek() == "function")
                    {
                        report(SlangRuleDescriptors.ModifierNotAllowed, tokens[i], $"局所変数に {text} は書けません。関数の外の変数に書いてください。");
                    }
                    else if (text is not (Coherent or "globallycoherent") && !IsFunction(i) && (scopes.Peek() == "nested" || (!isGlsl && scopes.Peek() is "struct" or "block")))
                    {
                        report(SlangRuleDescriptors.ModifierNotAllowed, tokens[i], isGlsl
                            ? $"構造体かブロックの中の構造体のフィールドに {text} は書けません。"
                            : $"フィールドに {text} は書けません。");
                    }

                    break;
                }
            }
        }

        // 関数の修飾子は、CheckFunctions が報告する。
        bool IsFunction(int start)
            => tokens[start + 1].Text == "property" || tokens.Skip(start).FirstOrDefault(t => t.Kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EqualsToken or ShaderSyntaxKind.OpenBracketToken)?.Kind == ShaderSyntaxKind.OpenParenToken;
    }

    /// <summary>関数の戻り値と、画像でない仮引数の修飾子。</summary>
    private static void CheckFunctions(FunctionDeclarationSyntax[] functions, ShaderCompilation compilation, bool isGlsl, Action<DiagnosticDescriptor, ShaderSyntaxToken, string> report)
    {
        foreach (FunctionDeclarationSyntax function in functions)
        {
            if (function.ModifierTokens.FirstOrDefault(t => Qualifiers.Contains(t.Text)) is { } modifier)
            {
                report(SlangRuleDescriptors.ModifierNotAllowed, modifier, $"関数に {modifier.Text} は書けません。");
            }

            foreach (ParameterSyntax parameter in function.ParameterList)
            {
                foreach (ShaderSyntaxToken qualifier in parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Where(t => Qualifiers.Contains(t.Text)))
                {
                    if (qualifier.Text == "globallycoherent" || (!isGlsl && qualifier.Text is Coherent or "volatile"))
                    {
                        report(SlangRuleDescriptors.ModifierNotAllowed, qualifier, $"仮引数に {qualifier.Text} は書けません。");
                    }
                    else if (IsNotImage(parameter.Type, compilation))
                    {
                        report(SlangRuleDescriptors.ModifierNotAllowed, parameter.NameToken, $"{qualifier.Text} を書けるのは、画像の仮引数だけです ('{parameter.Name}' は {parameter.Type.Name})。");
                    }
                }
            }
        }
    }

    /// <summary>画像 (テクスチャ・型付きのバッファを含む) でないと特定できる型か。</summary>
    private static bool IsNotImage(TypeSyntax type, ShaderCompilation compilation)
        => type.IsPointer
           || type.Name is "StructuredBuffer" or "RWStructuredBuffer" or "RasterizerOrderedStructuredBuffer" or "AppendStructuredBuffer" or "ConsumeStructuredBuffer"
               or "ByteAddressBuffer" or "RWByteAddressBuffer" or "RasterizerOrderedByteAddressBuffer" or "ConstantBuffer" or "ParameterBlock" or "SamplerState" or "SamplerComparisonState" or "Ptr"
           || compilation.TypeSystem.TryDescribeNumeric(type.Name, out _) || GlslNumeric().IsMatch(type.Name)
           || compilation.Programs.Any(p => p.Tree.Root.Declarations.Any(d => d is StructDeclarationSyntax { Keyword.Text: "struct" } structure && structure.Name == type.Name
                                                                              || d is EnumDeclarationSyntax enumeration && enumeration.Name == type.Name));

    private static void CheckArguments(AnalyzedProgram program, FunctionDeclarationSyntax[] functions, ShaderCompilation compilation, Action<DiagnosticDescriptor, ShaderSyntaxToken, string> report)
    {
        ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
        ILookup<string, FunctionDeclarationSyntax> declared = functions.ToLookup(f => f.Name, StringComparer.Ordinal);

        foreach (InvocationExpressionSyntax call in program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

            for (int i = 0; i < arguments.Length; i++)
            {
                if (arguments[i] is not IdentifierExpressionSyntax argument
                    || binder.ResolveName(argument) is not { Candidates: [{ Declarator: { } declarator }] }
                    || Describe(declarator) is not { Qualifiers.Length: > 0 } passed)
                {
                    continue;
                }

                string callee = NameOf(call);
                string? unaccepted = null;
                FunctionDeclarationSyntax[] candidates =
                [
                    .. (call.Target is MemberAccessExpressionSyntax ? declared[callee].Where(f => f.Parent is StructDeclarationSyntax)
                            : declared[callee].Concat(declared["__init"].Where(f => f.Parent is StructDeclarationSyntax owner && owner.Name == callee)))
                        .Where(f => f.ParameterList.Count() > i && CallCompatibility.AcceptsArgumentCount(f.ParameterArray, arguments.Length) && Accepts(f, f.ParameterList.ElementAt(i), passed.Type)),
                ];

                if (candidates.Length > 0)
                {
                    string[] missing = [.. candidates.Select(f => passed.Qualifiers.FirstOrDefault(q => !Normalize(f.ParameterList.ElementAt(i).ModifierTokens.Concat(f.ParameterList.ElementAt(i).Type.ModifierTokens)).Contains(q))).OfType<string>()];
                    unaccepted = missing.Length == candidates.Length ? missing[0] : null;
                }
                else if (i == 0 && call.Target is IdentifierExpressionSyntax && ImageFunctions.TryGetValue(callee, out string[]? accepted))
                {
                    // readonly の画像の imageStore と writeonly の画像の imageLoad は、SG0309 と SG0506 が報告する。
                    unaccepted = passed.Qualifiers.FirstOrDefault(q => !accepted.Contains(q)
                        && !((callee == "imageStore" && q == "readonly") || (callee == "imageLoad" && q == "writeonly")));
                }

                if (unaccepted is not null)
                {
                    string written = unaccepted == Coherent && passed.Written.Contains("globallycoherent") ? "globallycoherent" : unaccepted;
                    report(SlangRuleDescriptors.MemoryQualifierMismatch, argument.Identifier, candidates.Length > 0
                        ? $"{written} を付けた '{argument.Name}' を、{written} のない仮引数 '{candidates[0].ParameterList.ElementAt(i).Name}' に渡しています。"
                        : $"{written} を付けた '{argument.Name}' は、{callee} に渡せません。");
                }
            }
        }

        static string NameOf(InvocationExpressionSyntax call) => call.Target switch
        {
            MemberAccessExpressionSyntax member => member.Name,
            GenericNameExpressionSyntax generic => generic.Name,
            _ => call.TargetName ?? string.Empty,
        };

        // 型の一致しない多重定義は、呼び出しの候補から外れる。
        static bool Accepts(FunctionDeclarationSyntax function, ParameterSyntax parameter, string type)
            => TextOf(parameter.Type) == type || function.GenericParameterTokens.Any(t => t.Text == parameter.Type.Name);
    }

    private static string TextOf(TypeSyntax type) => string.Concat(type.DescendantTokens().Where(t => !type.ModifierTokens.Contains(t)).Select(t => t.Text));

    /// <summary>変数か仮引数の、検査の対象になる修飾子と型。</summary>
    private static (string[] Qualifiers, string[] Written, string Type)? Describe(ShaderSyntaxNode declarator)
    {
        (IEnumerable<ShaderSyntaxToken> modifiers, TypeSyntax? type) = declarator switch
        {
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => (declaration.ModifierTokens.Concat(declaration.Type.ModifierTokens), declaration.Type),
            ParameterSyntax parameter => (parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens), parameter.Type),
            _ => ([], null),
        };

        return type is null ? null : (Normalize(modifiers), [.. modifiers.Select(t => t.Text)], TextOf(type));
    }

    private static string[] Normalize(IEnumerable<ShaderSyntaxToken> modifiers)
        => [.. modifiers.Select(t => t.Text).Where(t => t != "restrict" && Qualifiers.Contains(t)).Select(t => t == "globallycoherent" ? Coherent : t).Distinct()];

    [GeneratedRegex("^([dbiu]?vec[234]|d?mat[234](x[234])?)$")]
    private static partial Regex GlslNumeric();
}
