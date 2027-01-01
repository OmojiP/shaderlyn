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

/// <summary>Slang の、スカラーでない型を要素にした <c>vector</c> と、要素の数が 5 以上の <c>vector</c> の使用を検査する (SG0407)。</summary>
/// <remarks>slangc は、最適化の後に残る値の型だけを検査する (E38203・E38206)。取り除かれないことを示せない場合は報告しない。</remarks>
internal sealed class SlangVectorElementAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.InvalidDeclarationType];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        HlslOutputUse outputs = new(compilation);
        HashSet<Location> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CompilationUnitSyntax root = program.Tree.Root;

            if (!root.DescendantNodesAndSelf().OfType<TypeSyntax>().Any(t => !t.TemplateArguments.IsDefaultOrEmpty && (t.NameToken.Text == "vector" || t.TemplateArguments.Any(a => a.Text == "vector"))))
            {
                continue;
            }

            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(root.Declarations).Where(f => f.IsDefinition)];
            HashSet<FunctionDeclarationSyntax> entries = [.. StageRestrictedFeatureAnalyzer.Entries(program, functions).Select(e => e.Function)];
            ILookup<string?, StructDeclarationSyntax> structs = root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().ToLookup(s => s.NameToken?.Text);
            Dictionary<TypeSyntax, string?> elements = [];

            foreach (IdentifierExpressionSyntax identifier in root.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>())
            {
                if (binder.ResolveName(identifier) is not { Kind: var kind, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable, Condition.IsAlways: true }] }
                    || ElementOf(declaration.Type) is not { } element
                    || !(kind == DeclaredNameKind.Global ? IsGlobalUse(declaration, program, identifier) : kind == DeclaredNameKind.Local && IsLocalUse(program, binder, entries, identifier))
                    // slangc は、局所変数は宣言に、グローバル変数は使用した位置に誤りを出力する。
                    || (kind == DeclaredNameKind.Global ? identifier.Identifier : variable.NameToken) is not { } at
                    || !compilation.IsReportable(at)
                    || at.GetLocation() is not { } location
                    || !reported.Add(location))
                {
                    continue;
                }

                if (char.IsAsciiDigit(element[0]))
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InvalidDeclarationType, location,
                        $"'{variable.Name}' の型に含まれる vector の要素の数 ({element}) は、4 以下でなければなりません。"));
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InvalidDeclarationType, location,
                    $"'{variable.Name}' の型に含まれる vector の要素に {element} は使用できません。要素にはスカラーの型を使用してください。"));
            }

            // 仮引数の値を読み取る場合は、仮引数の宣言に誤りを出力する (E55200)。
            foreach (FunctionDeclarationSyntax function in functions)
            {
                foreach (ParameterSyntax parameter in function.ParameterList.Where(p => ElementOf(p.Type) is { } nested && !char.IsAsciiDigit(nested[0])))
                {
                    if (parameter.NameToken is { } name && compilation.IsReportable(name) && name.GetLocation() is { } at
                        && function.Body!.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == parameter.Name && outputs.IsOutput(program, Whole(i)))
                        && !IsConstantOnly(program, function, parameter)
                        && reported.Add(at))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.InvalidDeclarationType, at,
                            $"'{parameter.Name}' の型に含まれる vector の要素に {ElementOf(parameter.Type)} は使用できません。要素にはスカラーの型を使用してください。"));
                    }
                }
            }

            string? ElementOf(TypeSyntax type)
            {
                if (!elements.TryGetValue(type, out string? element))
                {
                    element = FindElement(binder, structs, type, 0);
                    elements.Add(type, element);
                }

                return element;
            }
        }

        static ExpressionSyntax Whole(IdentifierExpressionSyntax identifier)
        {
            ExpressionSyntax read = identifier;

            while (read.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax && read.Parent.ChildNodes().First() == read)
            {
                read = (ExpressionSyntax)read.Parent;
            }

            return read;
        }

        // どの呼び出しも、同じ名前の関数が複数あるなど、呼び出しを特定できないか。
        bool IsConstantOnly(AnalyzedProgram program, FunctionDeclarationSyntax function, ParameterSyntax parameter)
            => program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>().Count(f => f.Name == function.Name) != 1
               || !program.Tree.Root.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(c => c.TargetName == function.Name);

        // static const の変数は、値に置き換わる。
        bool IsGlobalUse(VariableDeclarationSyntax declaration, AnalyzedProgram program, IdentifierExpressionSyntax identifier)
            => !declaration.ModifierTokens.Any(t => t.Text == "const") && outputs.IsOutput(program, identifier);

        // 要素への代入、実行時に決まる添字、ほかの関数への引数は、変数を値に置き換えられない。
        bool IsLocalUse(AnalyzedProgram program, ExpressionTypeBinder binder, HashSet<FunctionDeclarationSyntax> entries, IdentifierExpressionSyntax identifier)
        {
            if (HlslConstantEvaluator.FunctionOf(identifier) is not { } function)
            {
                return false;
            }

            if (IsUnresolvedRead(program, binder, function, identifier))
            {
                return true;
            }

            if (!entries.Contains(function))
            {
                return false;
            }

            if (identifier.Parent is InvocationExpressionSyntax call
                && call.ArgumentExpressions.Contains(identifier)
                && program.Tree.Root.Declarations.OfType<FunctionDeclarationSyntax>().Count(f => f.Name == call.TargetName) == 1)
            {
                return outputs.IsOutput(program, call);
            }

            ShaderSyntaxNode target = identifier;

            while (target.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax && target.Parent.ChildNodes().First() == target)
            {
                target = (ShaderSyntaxNode)target.Parent;
            }

            return target != identifier
                && target.Parent is AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax statement } assignment
                && assignment.Left == target
                && statement.Parent == function.Body
                && !function.Body!.Statements.TakeWhile(s => s != statement).SelectMany(s => s.DescendantNodesAndSelf()).Any(n => n is ReturnStatementSyntax);
        }

        // 出力に影響する読み取りのうち、slangc が初期値に置き換えないもの。
        bool IsUnresolvedRead(AnalyzedProgram program, ExpressionTypeBinder binder, FunctionDeclarationSyntax function, IdentifierExpressionSyntax identifier)
        {
            if (binder.ResolveName(identifier).Candidates is not [{ Declarator: VariableDeclaratorSyntax variable }])
            {
                return false;
            }

            ExpressionSyntax read = identifier;

            while (read.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax && read.Parent.ChildNodes().First() == read)
            {
                read = (ExpressionSyntax)read.Parent;
            }

            if (read.Parent is AssignmentExpressionSyntax written && written.Left == read)
            {
                return false;
            }

            bool isRead = variable.Initializer switch
            {
                // 変数全体への代入がある場合は、その値に置き換わることがある。
                null => !function.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(a => a.Left is IdentifierExpressionSyntax left && left.Name == identifier.Name),
                InitializerListExpressionSyntax { } list when !list.ChildNodes().Any() => identifier.Parent is MemberAccessExpressionSyntax && !IsDynamic(binder, read, 0),
                _ => identifier.Parent is ElementAccessExpressionSyntax element && IsDynamic(binder, element.Index, 0),
            };

            return isRead && outputs.IsOutput(program, read);
        }

        // 仮引数の値で決まる、定数でない式か。
        static bool IsDynamic(ExpressionTypeBinder binder, ExpressionSyntax expression, int depth)
            => depth < 8 && expression.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => binder.ResolveName(i) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: { } declarator }] }
                && (declarator is ParameterSyntax
                    || (declarator is VariableDeclaratorSyntax { Initializer: { } initial, Parent.Parent: { } scope } && IsDynamic(binder, initial, depth + 1)
                        && !scope.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(a => a.Left is IdentifierExpressionSyntax left && left.Name == i.Name))));
    }

    /// <summary>型か、構造体のフィールドの型から、使用できない要素の型の名前か、使用できない要素の数を探す。</summary>
    private static string? FindElement(ExpressionTypeBinder binder, ILookup<string?, StructDeclarationSyntax> structs, TypeSyntax type, int depth)
    {
        ImmutableArray<ShaderSyntaxToken> tokens = [type.NameToken, .. type.OpenAngle is { } open ? [open] : ImmutableArray<ShaderSyntaxToken>.Empty, .. type.TemplateArguments.IsDefault ? [] : type.TemplateArguments];

        for (int i = 0; i + 2 < tokens.Length; i++)
        {
            if (tokens[i].Text == "vector" && tokens[i + 1].Text == "<" && !binder.IsStructType("vector") && IsInvalid(tokens[i + 2].Text)
                // slangc は、要素が 1 つの vector を、その要素に置き換える。要素の数を特定できない場合も報告しない。
                && HasTwoOrMore(i) && (tokens[i + 2].Text != "vector" || HasTwoOrMore(i + 2)))
            {
                return tokens[i + 2].Text;
            }

            if (tokens[i].Text == "vector" && tokens[i + 1].Text == "<" && !binder.IsStructType("vector") && tokens[i + 3].Kind == ShaderSyntaxKind.CommaToken
                && i + 4 < tokens.Length && int.TryParse(tokens[i + 4].Text, out int length) && length > 4 && (i + 5 >= tokens.Length || tokens[i + 5].Text is ">" or ">>"))
            {
                return tokens[i + 4].Text;
            }
        }

        if (depth > 8 || tokens.Length != 1
            || structs[type.Name].ToArray() is not [{ Keyword.Text: "struct" } structure])
        {
            return null;
        }

        return structure.Members.OfType<VariableDeclarationSyntax>()
            .Where(f => !f.ModifierTokens.Any(t => t.Text is "static" or "const"))
            .Select(f => FindElement(binder, structs, f.Type, depth + 1))
            .FirstOrDefault(e => e is not null);

        // start の vector の、要素の数が 2 以上のリテラルか。
        bool HasTwoOrMore(int start)
        {
            int nesting = 0;

            for (int k = start + 1; k + 1 < tokens.Length; k++)
            {
                nesting += tokens[k].Text switch { "<" => 1, ">" => -1, ">>" => -2, _ => 0 };

                if (nesting == 1 && tokens[k].Kind == ShaderSyntaxKind.CommaToken)
                {
                    return int.TryParse(tokens[k + 1].Text, out int count) && count >= 2 && (k + 2 >= tokens.Length || tokens[k + 2].Text is ">" or ">>");
                }
            }

            return false;
        }

        bool IsInvalid(string name)
            => name is "vector" or "matrix"
               || structs[name].ToArray() is [{ Keyword.Text: "struct" }]
               || (binder.TypeSystem.TryDescribeNumeric(name, out ShaderNumericShape shape) ? shape.Kind != ShaderNumericKind.Scalar && shape.Rows * shape.Columns > 1 : ResourceElementTypeAnalyzer.IsResource(name));
    }
}
