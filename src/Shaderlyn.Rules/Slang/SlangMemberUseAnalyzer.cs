using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang のインスタンスメンバーへの参照と、<c>-&gt;</c>・添字・<c>sizeof</c> の適用先を検査する。</summary>
/// <remarks>
/// 配列の添字は負の値と定数式による範囲外を対象とし、数値リテラルは共通の CF0510 が検査する。
/// </remarks>
internal sealed class SlangMemberUseAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [SlangRuleDescriptors.NonStaticMemberFromStatic, SlangRuleDescriptors.WrongOperandTypes, HlslRuleDescriptors.ArrayIndexOutOfBounds, HlslRuleDescriptors.MemberNotFound];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(program.Tree.Text.ToString(), @"^\s*#\s*version\b", System.Text.RegularExpressions.RegexOptions.Multiline))
            {
                continue;
            }

            CompilationUnitSyntax root = program.Tree.Root;
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            SlangConstants constants = SlangConstants.Of(root);

            void Report(DiagnosticDescriptor descriptor, ShaderSyntaxToken at, string message)
            {
                if (!at.IsMissing && compilation.IsReportable(at) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(descriptor, location, message));
                }
            }

            Dictionary<string, StructDeclarationSyntax?> structs = new(StringComparer.Ordinal);

            foreach (StructDeclarationSyntax structure in root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>())
            {
                if (structure.NameToken is { } name && structure.Keyword.Text is "struct" or "class")
                {
                    structs[name.Text] = structs.ContainsKey(name.Text) ? null : structure;
                }
            }

            // extension で足されうる型 (extension S { … }) は、メンバーを決められない。
            SlangOpenTypes extended = SlangOpenTypes.Of(compilation);
            HashSet<string> globalFunctions = [.. root.Declarations.OfType<FunctionDeclarationSyntax>().Select(f => f.Name)];

            foreach (StructDeclarationSyntax structure in structs.Values.OfType<StructDeclarationSyntax>())
            {
                CheckStaticMethods(structure, globalFunctions, Report);
            }

            foreach (ShaderSyntaxNode node in root.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    // Color.Red (Color が構造体の型の名前で、Red が static でないフィールド)
                    case MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax target, DotToken.Kind: ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken } access
                        when structs.TryGetValue(target.Name, out StructDeclarationSyntax? structure) && structure is not null
                             && !extended.Contains(target.Name)
                             && binder.ResolveName(target).Kind == DeclaredNameKind.NotFound
                             && Members(structure).Fields.Contains(access.NameToken.Text)
                             && !(access.Parent is InvocationExpressionSyntax call && ReferenceEquals(call.Target, access)):
                        Report(SlangRuleDescriptors.NonStaticMemberFromStatic, access.NameToken,
                            $"型の名前 {target.Name} からは、static でないフィールド '{access.NameToken.Text}' を使用できません。値 (変数) から使用してください。");
                        break;

                    // Color.Get() (Get が static でないメソッド)
                    case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax target, DotToken.Kind: ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken } access }
                        when structs.TryGetValue(target.Name, out StructDeclarationSyntax? structure) && structure is not null
                             && !extended.Contains(target.Name)
                             && binder.ResolveName(target).Kind == DeclaredNameKind.NotFound
                             && Members(structure).Methods.Contains(access.NameToken.Text):
                        Report(SlangRuleDescriptors.NonStaticMemberFromStatic, access.NameToken,
                            $"型の名前 {target.Name} からは、static でないメソッド '{access.NameToken.Text}' を呼び出せません。値 (変数) から呼び出してください。");
                        break;

                    // Color.Bad・Color::Bad() (Color のどこにも存在しない名前)
                    case MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax target, DotToken.Kind: ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken } access
                        when structs.TryGetValue(target.Name, out StructDeclarationSyntax? structure) && structure is { BaseType: null, GenericParameterTokens.IsDefaultOrEmpty: true }
                             && !access.NameToken.IsMissing
                             && !access.Name.StartsWith("__", StringComparison.Ordinal)
                             && !extended.MayHaveMember(target.Name, access.Name)
                             && !extended.MayAddMethod(access.Name)
                             && binder.ResolveName(target).Kind == DeclaredNameKind.NotFound
                             && !root.DescendantNodesAndSelf().Any(n => n is NamespaceDeclarationSyntax space && space.Name == target.Name
                                                                        || n is VariableDeclaratorSyntax variable && variable.Name == target.Name && variable.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is null)
                             && !structure.DescendantTokens().Any(t => t.Text == access.Name):
                        if (compilation.IsReportable(access.NameToken) && access.NameToken.GetLocation() is { } staticLocation)
                        {
                            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, staticLocation, $"構造体 '{target.Name}'", $"メンバー '{access.Name}' ", string.Empty));
                        }

                        break;

                    // Mode.Bad (Mode は列挙型)
                    case MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax target, DotToken.Kind: ShaderSyntaxKind.DotToken } access
                        when binder.TryGetEnum(target.Name, out EnumInfo? enumeration)
                             && !enumeration.Members.Contains(access.Name)
                             && !access.NameToken.IsMissing
                             && binder.ResolveName(target).Kind == DeclaredNameKind.NotFound
                             && !(access.Parent is InvocationExpressionSyntax method && ReferenceEquals(method.Target, access))
                             && !access.Name.StartsWith("__", StringComparison.Ordinal)
                             && !SlangOpenTypes.Of(compilation).MayHaveMember(target.Name, access.Name):
                        if (compilation.IsReportable(access.NameToken) && access.NameToken.GetLocation() is { } memberLocation)
                        {
                            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, memberLocation,
                                $"enum '{target.Name}'", $"列挙子 '{access.Name}' ", $"使用できる列挙子は {string.Join("・", enumeration.Members.Order(StringComparer.Ordinal).Take(10))} です。"));
                        }

                        break;

                    // val->member (val がポインターでない構造体)
                    case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.MinusToken } arrow
                        when binder.GetTypesByConfiguration(arrow.Target) is [{ Type: { } type }]
                             && structs.ContainsKey(type)
                             && !(arrow.Target is IdentifierExpressionSyntax arrowTarget && binder.ResolveName(arrowTarget).Candidates.Any(c => c.Type.IsArray)):
                        Report(SlangRuleDescriptors.WrongOperandTypes, arrow.DotToken, $"-> はポインターにだけ使用できます ({type} はポインターではありません。'.' を使用してください)。");
                        break;

                    case ElementAccessExpressionSyntax element when element.Target is IdentifierExpressionSyntax indexed
                                                                    && binder.ResolveName(indexed).Candidates is [var candidate]
                                                                    && !(candidate.Type.IsArray && IsUnusedInitializer(root, element)):
                        CheckIndex(element, indexed, candidate, constants, (location, name, length, index) =>
                        {
                            if (compilation.IsReportable(element.OpenBracket))
                            {
                                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ArrayIndexOutOfBounds, location, name, length, index, string.Empty));
                            }
                        });
                        break;

                    // sizeof(func) (関数の名前)
                    case InvocationExpressionSyntax { TargetName: "sizeof" } size
                        when size.ArgumentExpressions.ToArray() is [IdentifierExpressionSyntax argument]
                             && globalFunctions.Contains(argument.Name)
                             && binder.ResolveName(argument).Kind == DeclaredNameKind.NotFound
                             && !structs.ContainsKey(argument.Name):
                        Report(SlangRuleDescriptors.WrongOperandTypes, argument.Identifier, $"sizeof には型か値を渡してください (関数 '{argument.Name}' は渡せません)。");
                        break;
                }
            }
        }
    }

    /// <summary>使用しない局所変数の初期値か。slangc は、その読み取りを取り除いてから添字を検査する。</summary>
    internal static bool IsUnusedInitializer(CompilationUnitSyntax root, ElementAccessExpressionSyntax element)
        => element.Parent is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } } variable
           && !root.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == variable.Name);

    private static void CheckIndex(
        ElementAccessExpressionSyntax element,
        IdentifierExpressionSyntax indexed,
        DeclaredName candidate,
        SlangConstants constants,
        Action<Location, string, int, long> outOfBounds)
    {
        if (candidate.Type.IsArray)
        {
            // 1 次元で、大きさを数で書いた配列だけ。
            if (candidate.Type.ArrayDimensions <= 1
                && candidate.TryGetArrayLength(out int length)
                && constants.Evaluate(element.Index) is { } index
                && (index < 0 || index >= length)
                && !(index >= 0 && element.Index is LiteralExpressionSyntax)
                && !element.OpenBracket.IsMissing)
            {
                // 数のリテラルの添字が長さを超えるものは、C 系の共通の CF0510 の本体が報告する。負の数と定数の式の添字を足す。
                outOfBounds(element.OpenBracket.GetLocation(), indexed.Name, length, index);
            }
        }
    }

    /// <summary>構造体の static でないメソッドとフィールドの名前と、static のメンバーの名前。</summary>
    private static (HashSet<string> Methods, HashSet<string> Fields, HashSet<string> Statics) Members(StructDeclarationSyntax structure)
    {
        HashSet<string> methods = new(StringComparer.Ordinal);
        HashSet<string> fields = new(StringComparer.Ordinal);
        HashSet<string> statics = new(StringComparer.Ordinal);

        foreach (DeclarationSyntax member in structure.Members)
        {
            switch (member)
            {
                case FunctionDeclarationSyntax method:
                    (method.ModifierTokens.Any(t => t.Text == "static") ? statics : methods).Add(method.Name);
                    break;

                case VariableDeclarationSyntax field:
                    bool isStatic = field.ModifierTokens.Any(t => t.Text is "static" or "const");

                    foreach (VariableDeclaratorSyntax variable in field.Variables)
                    {
                        (isStatic ? statics : fields).Add(variable.Name);
                    }

                    break;
            }
        }

        methods.ExceptWith(statics);
        fields.ExceptWith(statics);
        fields.ExceptWith(methods);
        return (methods, fields, statics);
    }

    /// <summary>static のメソッドの中の this と、修飾しない static でないメンバーの使用。</summary>
    private static void CheckStaticMethods(StructDeclarationSyntax structure, HashSet<string> globalFunctions, Action<DiagnosticDescriptor, ShaderSyntaxToken, string> report)
    {
        (HashSet<string> methods, HashSet<string> fields, _) = Members(structure);

        foreach (FunctionDeclarationSyntax method in structure.Members.OfType<FunctionDeclarationSyntax>())
        {
            if (method.Body is not { } body || !method.ModifierTokens.Any(t => t.Text == "static"))
            {
                continue;
            }

            // 仮引数と局所変数の名前 (メンバーを隠す)。
            HashSet<string> locals = [.. method.ParameterList.Select(p => p.Name)];
            locals.UnionWith(body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Select(v => v.Name));

            foreach (IdentifierExpressionSyntax identifier in body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>())
            {
                // メンバーの名前 (x.name の name) は見ない。
                if (identifier.Parent is MemberAccessExpressionSyntax access && !ReferenceEquals(access.Target, identifier))
                {
                    continue;
                }

                if (identifier.Name == "this")
                {
                    report(SlangRuleDescriptors.NonStaticMemberFromStatic, identifier.Identifier, $"static のメソッド '{method.Name}' の中では this を使用できません。");
                    continue;
                }

                if (locals.Contains(identifier.Name))
                {
                    continue;
                }

                bool called = identifier.Parent is InvocationExpressionSyntax call && ReferenceEquals(call.Target, identifier);

                if ((called && methods.Contains(identifier.Name) && !globalFunctions.Contains(identifier.Name))
                    || (!called && fields.Contains(identifier.Name)))
                {
                    report(SlangRuleDescriptors.NonStaticMemberFromStatic, identifier.Identifier,
                        $"static のメソッド '{method.Name}' からは、static でない{(called ? "メソッド" : "フィールド")} '{identifier.Name}' を使用できません。");
                }
            }
        }
    }
}
