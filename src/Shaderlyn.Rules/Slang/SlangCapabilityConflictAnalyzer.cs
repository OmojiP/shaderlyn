using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の <c>[require(…)]</c> に指定したコンパイル先とステージが、対象の型や呼び出す関数の指定と両立するかを検査する (SG0702)。</summary>
/// <remarks>コンパイル先とステージの名前と、シェーダーモデルなどのバージョンだけを比較する。ほかの機能の名前は、条件を狭めるだけなので無視する。</remarks>
internal sealed class SlangCapabilityConflictAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.CapabilityConflict];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

            if (!tokens.Any(t => t.Text is "require" or "__target_switch" or "__stage_switch"))
            {
                continue;
            }

            void Report(ShaderSyntaxToken at, string message)
            {
                if (compilation.IsReportable(at) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.CapabilityConflict, location, message));
                }
            }

            CompilationUnitSyntax root = program.Tree.Root;
            SlangTypeContents types = new(program);
            CheckNames(tokens, Report);
            CheckCases(tokens, Report);
            CheckExtensions(root, types, Report);
            CheckInheritance(root, tokens, types, Report);
            CheckCalls(program, tokens, types, Report);
            CheckRequirements(root, types, Report);
        }
    }

    /// <summary>型付きバッファー (<c>Buffer</c>・<c>RWBuffer</c>) を使用できないコンパイル先。</summary>
    private static readonly int UntypedTargets = SlangSupport.TargetBit("wgsl") | SlangSupport.TargetBit("cuda");

    /// <summary>1 つの [require(…)] に、両立しないコンパイル先かステージを並べたもの (E36111)。</summary>
    private static void CheckNames(ImmutableArray<ShaderSyntaxToken> tokens, Action<ShaderSyntaxToken, string> report)
    {
        for (int i = 1; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Text == "require" && tokens[i - 1].Kind == ShaderSyntaxKind.OpenBracketToken && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken
                && SlangSupport.Read(tokens.Skip(i + 2).TakeWhile(t => t.Kind != ShaderSyntaxKind.CloseParenToken)) is null)
            {
                report(tokens[i], "1 つの [require(…)] に、同時に満たせないコンパイル先かステージを並べています。どれか 1 つを満たせばよい場合は、[require(…)] を分けて書いてください。");
            }
        }
    }

    /// <summary><c>__target_switch</c>・<c>__stage_switch</c> の <c>case</c> に書けない名前 (E29110・E29115・E31100・E36109)。</summary>
    private static void CheckCases(ImmutableArray<ShaderSyntaxToken> tokens, Action<ShaderSyntaxToken, string> report)
    {
        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Text is not ("__target_switch" or "__stage_switch") || tokens[i + 1].Kind != ShaderSyntaxKind.OpenBraceToken)
            {
                continue;
            }

            for (int k = i + 1, depth = 0; k + 1 < tokens.Length; k++)
            {
                depth += tokens[k].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

                if (depth == 0)
                {
                    break;
                }

                if (depth == 1 && tokens[k].Text == "case" && tokens[k + 1].Kind == ShaderSyntaxKind.IdentifierToken
                    && SlangCapabilityNames.DescribeCase(tokens[k + 1].Text, tokens[i].Text == "__stage_switch") is { } problem)
                {
                    report(tokens[k + 1], problem);
                }
            }
        }
    }

    /// <summary>構造体・インターフェイス・extension と、その基底のインターフェイスの指定が一致しないもの (E36108・E36117・E36118)。</summary>
    private static void CheckInheritance(CompilationUnitSyntax root, ImmutableArray<ShaderSyntaxToken> tokens, SlangTypeContents types, Action<ShaderSyntaxToken, string> report)
    {
        foreach (ShaderSyntaxNode node in root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
        {
            (ShaderSyntaxToken? name, ImmutableArray<AttributeSyntax> attributes) = node switch
            {
                StructDeclarationSyntax { NameToken: { } declared } type => (declared, type.LeadingAttributes),
                IncompleteDeclarationSyntax { Tokens: [{ Text: "extension" or "__extension" }, { Kind: ShaderSyntaxKind.IdentifierToken } extended, ..] } extension => (extended, extension.LeadingAttributes),
                _ => (null, []),
            };

            if (name is null || SlangSupport.Of(attributes) is not { } allowed)
            {
                continue;
            }

            foreach (StructDeclarationSyntax parent in tokens.Skip(tokens.IndexOf(name)).TakeWhile(t => t.Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken) && t.Text != "where")
                .SkipWhile(t => t.Kind != ShaderSyntaxKind.ColonToken).Select(t => types.Find(t.Text)).OfType<StructDeclarationSyntax>().Where(t => t.Keyword.Text == "interface"))
            {
                if (SlangCapabilityVersion.Missing(parent.LeadingAttributes, attributes) is { } version)
                {
                    report(name, $"'{name.Text}' に必要な {version} は、基底の '{parent.Name}' の [require(…)] にありません。");
                    break;
                }

                if (SlangSupport.Of(parent.LeadingAttributes) is not { } required || !OtherNames(attributes).SetEquals(OtherNames(parent.LeadingAttributes)))
                {
                    continue;
                }

                if (!SlangSupport.Covers(allowed, required))
                {
                    report(name, $"'{name.Text}' の [require(…)] に、基底の '{parent.Name}' の [require(…)] にあるコンパイル先かステージが不足しています。");
                    break;
                }

                if (!SlangSupport.Covers(required, allowed))
                {
                    report(name, $"'{name.Text}' の [require(…)] に、基底の '{parent.Name}' の [require(…)] にないコンパイル先かステージがあります。");
                    break;
                }
            }
        }
    }

    /// <summary>コンパイル先とステージ以外の機能の名前。</summary>
    private static HashSet<string> OtherNames(ImmutableArray<AttributeSyntax> attributes)
        => [.. attributes.Where(a => a.Name == "require").SelectMany(a => a.ArgumentTokens).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken && !SlangSupport.IsKnown(t.Text)).Select(t => t.Text)];

    /// <summary>extension とそのメンバーの指定が、対象の型の指定と両立しないもの (E36100)。</summary>
    private static void CheckExtensions(CompilationUnitSyntax root, SlangTypeContents types, Action<ShaderSyntaxToken, string> report)
    {
        foreach (IncompleteDeclarationSyntax extension in root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>()
            .Where(d => d.Tokens is [{ Text: "extension" or "__extension" }, ..]))
        {
            ImmutableArray<ShaderSyntaxToken> tokens = extension.Tokens;
            int at = 1;

            if (tokens.Length > 1 && tokens[1].Kind == ShaderSyntaxKind.LessThanToken)
            {
                for (int level = 0; at < tokens.Length; at++)
                {
                    level += tokens[at].Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, _ => 0 };

                    if (level == 0)
                    {
                        at++;
                        break;
                    }
                }
            }

            if (at + 1 >= tokens.Length || tokens[at + 1].Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken
                || types.Find(tokens[at].Text) is not { Keyword.Text: "struct" or "class" or "interface" } type
                || SlangSupport.Of(type.LeadingAttributes) is not { } allowed)
            {
                continue;
            }

            if (SlangSupport.Of(extension.LeadingAttributes) is { } declared && SlangSupport.AreDisjoint(allowed, declared))
            {
                report(tokens[at], $"'{type.Name}' の extension の [require(…)] は、'{type.Name}' の [require(…)] と両立しません。");
            }

            CheckMembers(tokens, at, type.Name, allowed, report);
        }
    }

    private static void CheckMembers(ImmutableArray<ShaderSyntaxToken> tokens, int start, string type, List<SlangSupport> allowed, Action<ShaderSyntaxToken, string> report)
    {
        int depth = 0;
        bool accessors = false;

        for (int i = start; i < tokens.Length; i++)
        {
            switch (tokens[i].Kind)
            {
                case ShaderSyntaxKind.OpenBraceToken:
                    depth++;
                    continue;

                case ShaderSyntaxKind.CloseBraceToken:
                    depth--;
                    continue;
            }

            if (depth == 1)
            {
                accessors = tokens[i].Text is "property" or "__subscript" || (accessors && tokens[i].Kind != ShaderSyntaxKind.SemicolonToken && tokens[i - 1].Kind != ShaderSyntaxKind.CloseBraceToken);
            }

            if (tokens[i].Kind != ShaderSyntaxKind.OpenBracketToken || (depth != 1 && !(depth == 2 && accessors)))
            {
                continue;
            }

            // 宣言の前の属性をまとめて読み、宣言の名前を探す。
            List<SlangSupport> declared = [];
            bool known = true;
            bool found = false;

            while (i + 1 < tokens.Length && tokens[i].Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                int close = i;

                for (int level = 0; close < tokens.Length; close++)
                {
                    level += tokens[close].Kind switch { ShaderSyntaxKind.OpenBracketToken => 1, ShaderSyntaxKind.CloseBracketToken => -1, _ => 0 };

                    if (level == 0)
                    {
                        break;
                    }
                }

                if (tokens[i + 1].Text == "require")
                {
                    found = true;

                    if (SlangSupport.Read(tokens.Skip(i + 2).Take(close - i - 2)) is { } support)
                    {
                        declared.Add(support);
                    }
                    else
                    {
                        known = false;
                    }
                }

                i = close + 1;
            }

            if (i >= tokens.Length)
            {
                return;
            }

            if (found && known && SlangSupport.AreDisjoint(allowed, declared) && MemberName(tokens, i, depth) is { } name)
            {
                report(name, $"'{type}' の extension のメンバー '{name.Text}' の [require(…)] は、'{type}' の [require(…)] と両立しません。");
            }

            i--;
        }
    }

    /// <summary>属性の後ろの宣言の名前。静的なメンバーの場合は <see langword="null"/>。</summary>
    private static ShaderSyntaxToken? MemberName(ImmutableArray<ShaderSyntaxToken> tokens, int start, int depth)
    {
        for (int i = start; i < tokens.Length; i++)
        {
            if (tokens[i].Text == "static")
            {
                return null;
            }

            if (tokens[i].Text is "__init" or "__subscript" || (depth == 2 && tokens[i].Text is "get" or "set" or "ref"))
            {
                return tokens[i];
            }

            if (tokens[i].Kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.EqualsToken)
            {
                return i > start && tokens[i - 1].Kind == ShaderSyntaxKind.IdentifierToken ? tokens[i - 1] : null;
            }
        }

        return null;
    }

    /// <summary>公開するインターフェイスの要件と、実装するメソッドの指定が一致しないもの (E36108・E36110・E36119)。</summary>
    private static void CheckRequirements(CompilationUnitSyntax root, SlangTypeContents types, Action<ShaderSyntaxToken, string> report)
    {
        foreach (StructDeclarationSyntax type in root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(t => t.Keyword.Text != "interface" && IsPublic(t.Modifiers)))
        {
            foreach (StructDeclarationSyntax parent in type.BaseTypes.Select(b => types.Find(b.NameToken.Text)).OfType<StructDeclarationSyntax>().Where(p => p.Keyword.Text == "interface" && IsPublic(p.Modifiers)))
            {
                foreach (FunctionDeclarationSyntax requirement in parent.Members.OfType<FunctionDeclarationSyntax>().Where(m => IsPublic(m.ModifierTokens)))
                {
                    if (parent.Members.OfType<FunctionDeclarationSyntax>().Count(m => m.Name == requirement.Name) != 1
                        || type.Members.OfType<FunctionDeclarationSyntax>().Where(m => m.Name == requirement.Name).ToArray() is not [var method] || !IsPublic(method.ModifierTokens)
                        || SlangSupport.Of(requirement.Attributes) is not { } required || SlangSupport.Of(method.Attributes) is not { } declared
                        || !SlangCapabilityVersion.IsExact(requirement.Attributes) || !SlangCapabilityVersion.IsExact(method.Attributes)
                        || SlangCapabilityVersion.HasOpenTargets(requirement.Attributes) != SlangCapabilityVersion.HasOpenTargets(method.Attributes))
                    {
                        continue;
                    }

                    if (!SlangSupport.Covers(declared, required))
                    {
                        report(method.NameToken, $"'{method.Name}' の [require(…)] に、'{parent.Name}' の要件の [require(…)] にあるコンパイル先かステージが不足しています。");
                    }
                    else if (!SlangSupport.Covers(required, declared))
                    {
                        report(method.NameToken, $"'{method.Name}' の [require(…)] に、'{parent.Name}' の要件の [require(…)] にないコンパイル先かステージがあります。");
                    }
                    else if (SlangCapabilityVersion.Missing(requirement.Attributes, method.Attributes) is { } version)
                    {
                        report(method.NameToken, $"'{method.Name}' に必要な {version} は、'{parent.Name}' の要件の [require(…)] にありません。");
                    }
                }
            }
        }

        static bool IsPublic(ImmutableArray<ShaderSyntaxToken> modifiers) => modifiers.Any(m => m.Text == "public");
    }

    /// <summary>関数の指定と、呼び出す関数・使用する型の指定が両立しないもの (E36104・E36108・E36117) と、両立しない関数を続けて呼び出すもの (E36100)。</summary>
    private static void CheckCalls(AnalyzedProgram program, ImmutableArray<ShaderSyntaxToken> tokens, SlangTypeContents types, Action<ShaderSyntaxToken, string> report)
    {
        CompilationUnitSyntax root = program.Tree.Root;
        FunctionDeclarationSyntax[] functions = [.. root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()];

        // slangc が関数の機能を確認するのは、module の宣言かエントリポイントがあるファイルだけである。
        if (!functions.Any(f => f.Body is not null && f.Attributes.Any(a => a.Is("shader") || a.Is("numthreads")))
            && !StageRestrictedFeatureAnalyzer.Entries(program, [.. functions.Where(f => f.Body is not null && f.Parent is CompilationUnitSyntax)]).Any()
            && !tokens.Where((t, i) => t.Text == "module" && i + 2 < tokens.Length && tokens[i + 2].Kind == ShaderSyntaxKind.SemicolonToken).Any())
        {
            return;
        }

        Dictionary<string, FunctionDeclarationSyntax> unique = functions.GroupBy(f => f.Name, StringComparer.Ordinal).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        Dictionary<FunctionDeclarationSyntax, List<SlangSupport>?> effective = new(ReferenceEqualityComparer.Instance);

        foreach (FunctionDeclarationSyntax function in functions.Where(f => f.Body is not null))
        {
            Effective(function);
        }

        foreach (FunctionDeclarationSyntax function in functions.Where(f => f.Body is not null && f.Attributes.Any(a => a.Name == "require")))
        {
            CheckUses(function);
        }

        foreach (StructDeclarationSyntax type in root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(t => t.NameToken is not null))
        {
            if (type.Keyword.Text == "struct" && AllowsMoreThanTypedBuffers(type.LeadingAttributes)
                && type.Fields.FirstOrDefault(f => !f.HasModifier("static") && f.Type.NameToken.Text is "Buffer" or "RWBuffer") is { } buffer)
            {
                report(type.NameToken!, $"'{type.Name}' の [require(…)] は、{buffer.Type.NameToken.Text} を使用できないコンパイル先 (WGSL か CUDA) を含みます。");
            }

            if (SlangSupport.Of(type.LeadingAttributes) is { } allowed)
            {
                foreach (FunctionDeclarationSyntax method in type.Members.OfType<FunctionDeclarationSyntax>()
                    .Where(m => m.Name != "__init" && !m.ModifierTokens.Any(t => t.Text == "static") && SlangSupport.Of(m.Attributes) is { } declared && SlangSupport.AreDisjoint(allowed, declared)))
                {
                    report(method.NameToken, $"メンバー '{method.Name}' の [require(…)] は、'{type.Name}' の [require(…)] と両立しません。");
                }
            }
        }

        // 指定のある関数が使用する、型の指定と、呼び出す関数に必要なバージョン。
        void CheckUses(FunctionDeclarationSyntax function)
        {
            if (SlangSupport.Of(function.Attributes) is not { } declared)
            {
                return;
            }

            if (AllowsMoreThanTypedBuffers(function.Attributes)
                && function.DescendantNodesAndSelf().OfType<TypeSyntax>().FirstOrDefault(t => t.NameToken.Text is "Buffer" or "RWBuffer" && t != function.ReturnType && !IsInTargetSwitch(t)) is { } typed)
            {
                report(function.NameToken, $"'{function.Name}' の [require(…)] は、{typed.NameToken.Text} を使用できないコンパイル先 (WGSL か CUDA) を含みます。");
                return;
            }

            foreach (TypeSyntax type in function.DescendantNodesAndSelf().OfType<TypeSyntax>())
            {
                if (types.Find(type.NameToken.Text) is not { } used || IsInTargetSwitch(type) || Compare(function.Attributes, declared, used.LeadingAttributes) is not { } problem)
                {
                    continue;
                }

                report(function.NameToken, $"'{function.Name}' の [require(…)] は、使用する型 '{used.Name}' に必要な機能と両立しません。{problem}");
                return;
            }

            if (UnsupportedBuiltIn(declared.Aggregate(0, (bits, s) => bits | s.Targets), function, []) is { } builtIn)
            {
                report(function.NameToken, $"'{function.Name}' の [require(…)] に指定したコンパイル先では、組み込みの関数 '{builtIn}' を使用できません。");
                return;
            }

            if (RequiredVersion(function.Attributes, function, []) is var (name, version))
            {
                report(function.NameToken, $"'{function.Name}' の [require(…)] に、呼び出す関数 '{name}' に必要な {version} がありません。");
            }
        }

        // 指定したどのコンパイル先でも使用できない組み込みの関数。指定のない関数は、その中の呼び出しを調べる。
        string? UnsupportedBuiltIn(int targets, FunctionDeclarationSyntax function, HashSet<FunctionDeclarationSyntax> visited)
        {
            foreach (InvocationExpressionSyntax call in visited.Add(function) && function.Body is { } body ? body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>() : [])
            {
                if (call.Target is MemberAccessExpressionSyntax || SlangExecutedCode.CalleeName(call) is not { } name || IsInTargetSwitch(call))
                {
                    continue;
                }

                if (unique.TryGetValue(name, out FunctionDeclarationSyntax? callee))
                {
                    if (!callee.Attributes.Any(a => a.Name == "require") && UnsupportedBuiltIn(targets, callee, visited) is { } nested)
                    {
                        return nested;
                    }
                }
                else if (!root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Any(f => f.Name == name) && SlangStageSupport.Of(name, null) is > 0 and var supported && (supported & targets) == 0)
                {
                    return name;
                }
            }

            return null;
        }

        // 呼び出す関数が必要とする、指定にないバージョンか SPIR-V の機能。指定のない関数は、その中の呼び出しを調べる。
        (string Name, string Version)? RequiredVersion(ImmutableArray<AttributeSyntax> attributes, FunctionDeclarationSyntax function, HashSet<FunctionDeclarationSyntax> visited)
        {
            foreach (InvocationExpressionSyntax call in visited.Add(function) && function.Body is { } body ? body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>() : [])
            {
                if (SlangExecutedCode.CalleeName(call) is not { } name || !unique.TryGetValue(name, out FunctionDeclarationSyntax? callee)
                    || !(callee.Parent is CompilationUnitSyntax || callee.Parent == function.Parent) || IsInTargetSwitch(call))
                {
                    continue;
                }

                (string Name, string Version)? found = callee.Attributes.Any(a => a.Name == "require")
                    ? (SlangCapabilityVersion.Missing(attributes, callee.Attributes) ?? SlangCapabilityImplications.Missing(attributes, callee.Attributes)) is { } version ? (name, version) : null
                    : RequiredVersion(attributes, callee, visited);

                if (found is not null)
                {
                    return found;
                }
            }

            return null;
        }

        // Buffer と RWBuffer を使用できないコンパイル先を許すか。コンパイル先を限定するかが不明な機能の名前がある場合は false。
        static bool AllowsMoreThanTypedBuffers(ImmutableArray<AttributeSyntax> attributes)
            => attributes.Where(a => a.Name == "require").ToArray() is { Length: > 0 } requires
               && requires.SelectMany(a => a.ArgumentTokens).All(t => t.Kind == ShaderSyntaxKind.CommaToken || SlangSupport.IsKnown(t.Text) || t.Text == "any_target" || t.Text.StartsWith("sm_", StringComparison.Ordinal))
               && SlangSupport.Of(attributes) is { } supports && supports.Any(s => (s.Targets & UntypedTargets) != 0);

        static string? Compare(ImmutableArray<AttributeSyntax> attributes, List<SlangSupport> declared, ImmutableArray<AttributeSyntax> used)
            => SlangSupport.Of(used) is not { } required ? null
               : IsInsufficient(attributes, declared, required) ? "コンパイル先とステージを揃えてください。"
               : SlangCapabilityVersion.Missing(attributes, used) is { } version ? $"{version} を追加してください。"
               : null;

        // 指定したコンパイル先とステージのどれかで、使用する宣言を使用できないか。
        static bool IsInsufficient(ImmutableArray<AttributeSyntax> attributes, List<SlangSupport> declared, List<SlangSupport> required)
            => SlangSupport.AreDisjoint(declared, required)
               || (SlangCapabilityVersion.IsExact(attributes) && !SlangSupport.Covers(required, SlangCapabilityVersion.HasOpenTargets(attributes) ? [.. declared.Select(d => d with { Targets = d.Targets & SlangSupport.TargetBit("hlsl") })] : declared));

        // 関数を使用できるコンパイル先とステージ。制約がない場合と、特定できない場合は null。
        List<SlangSupport>? Effective(FunctionDeclarationSyntax function)
        {
            if (effective.TryGetValue(function, out List<SlangSupport>? known))
            {
                return known;
            }

            List<SlangSupport>? declared = SlangSupport.Of(function.Attributes);
            effective[function] = declared;

            if (function.Body is null || (declared is null && function.Attributes.Any(a => a.Name == "require")))
            {
                return declared;
            }

            List<SlangSupport>? used = SwitchedSupport(function.Body, declared, function.Name, report);

            if (used is not null && declared is not null && IsInsufficient(function.Attributes, declared, used))
            {
                report(function.NameToken, $"'{function.Name}' の __target_switch に、[require(…)] に指定したコンパイル先の case がありません。");
                return declared;
            }

            foreach (InvocationExpressionSyntax call in function.Body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (SlangExecutedCode.CalleeName(call) is not { } name || !unique.TryGetValue(name, out FunctionDeclarationSyntax? callee) || callee == function
                    || !(callee.Parent is CompilationUnitSyntax || callee.Parent == function.Parent)
                    || IsInTargetSwitch(call)
                    || Effective(callee) is not { } required)
                {
                    continue;
                }

                if (declared is not null)
                {
                    if (IsInsufficient(function.Attributes, declared, required))
                    {
                        report(function.NameToken, $"'{function.Name}' の [require(…)] は、呼び出す関数 '{name}' に必要な機能と両立しません。");
                        return declared;
                    }
                }
                else if (used is null)
                {
                    used = required;
                }
                else if (SlangSupport.AreDisjoint(used, required))
                {
                    report(call.DescendantTokens().FirstOrDefault() ?? function.NameToken, $"'{name}' に必要な機能は、'{function.Name}' で先に呼び出している関数に必要な機能と両立しません。");
                    return null;
                }
                else
                {
                    used = [.. used.SelectMany(a => required.Select(b => new SlangSupport(a.Targets & b.Targets, a.Stages & b.Stages))).Where(s => s is { Targets: not 0, Stages: not 0 }).Distinct()];
                }
            }

            return effective[function] = declared ?? used;
        }
    }

    /// <summary><c>default</c> のない <c>__target_switch</c>・<c>__stage_switch</c> の <c>case</c> が許す組。指定と両立しない <c>case</c> (E36101) も報告する。</summary>
    /// <returns><c>case</c> だけでは決まらない場合は <see langword="null"/>。</returns>
    private static List<SlangSupport>? SwitchedSupport(BlockStatementSyntax body, List<SlangSupport>? declared, string function, Action<ShaderSyntaxToken, string> report)
    {
        ShaderSyntaxToken[] tokens = [.. body.DescendantTokens().OfType<ShaderSyntaxToken>()];
        List<SlangSupport>? result = null;

        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Text is not ("__target_switch" or "__stage_switch") || tokens[i + 1].Kind != ShaderSyntaxKind.OpenBraceToken)
            {
                continue;
            }

            List<SlangSupport> cases = [];
            List<string> features = [];
            bool hasDefault = false;
            int depth = 0;

            for (int k = i + 1; k + 2 < tokens.Length; k++)
            {
                depth += tokens[k].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

                if (depth == 0)
                {
                    break;
                }

                if (depth == 1 && tokens[k].Text == "case")
                {
                    if (features.Find(f => SlangCapabilityImplications.AreIndependent(f, tokens[k + 1].Text)) is { } earlier)
                    {
                        report(tokens[k + 1], $"case {earlier} と case {tokens[k + 1].Text} は、一方が他方を含まないため、同じ __target_switch に書けません。");
                    }

                    features.Add(tokens[k + 1].Text);
                }

                if (depth == 1 && tokens[k].Text == "default")
                {
                    hasDefault = true;
                }
                else if (depth == 1 && tokens[k].Text == "case" && SlangSupport.Read([tokens[k + 1]]) is { } support)
                {
                    cases.Add(support);

                    if (declared is not null && SlangSupport.AreDisjoint(declared, [support]))
                    {
                        report(tokens[k + 1], $"'{function}' の [require(…)] では、case {tokens[k + 1].Text} は選択されません。");
                    }
                }
            }

            if (!hasDefault && cases.Count > 0)
            {
                result ??= cases;
            }
        }

        return result;
    }

    /// <summary><c>__target_switch</c>・<c>__stage_switch</c> の中の呼び出しか。分岐ごとに必要な機能が異なるため、比較しない。</summary>
    internal static bool IsInTargetSwitch(ShaderSyntaxNode call)
        => call.Ancestors().TakeWhile(n => n is not FunctionDeclarationSyntax)
            .Any(n => n is ShaderSyntaxNode node && node.DescendantTokens().FirstOrDefault()?.Text is "__target_switch" or "__stage_switch");
}
