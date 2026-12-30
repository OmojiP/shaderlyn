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

/// <summary>構造体のメンバーに追加できない <c>extension</c> (<c>extension float3 { … }</c>) の関数の本体の、宣言されていない名前 (CF0310)、<c>this</c> に存在しない成分 (CF0312)、戻り値の型 (CF0411)、<c>[mutating]</c> のない関数での <c>this</c> への書き込み (SG0309) を検査する。</summary>
/// <remarks>拡張する構造体に追加した関数は、通常の検査の対象になる。</remarks>
internal sealed class SlangExtensionBodyAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [HlslRuleDescriptors.UndeclaredIdentifier, HlslRuleDescriptors.MemberNotFound, HlslRuleDescriptors.ReturnNotConvertible, SlangRuleDescriptors.NotWritable];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang || !compilation.HasCompleteDependencies)
        {
            return;
        }

        HashSet<Location> reported = [];
        HashSet<string>? declaredNames = null;

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            foreach (IncompleteDeclarationSyntax extension in program.Tree.Root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>())
            {
                foreach (FunctionDeclarationSyntax function in extension.BodyMembers.OfType<FunctionDeclarationSyntax>().Where(f => ReferenceEquals(f.Parent, extension) && f.Body is not null))
                {
                    AnalyzeFunction(program, extension, function);
                }
            }
        }

        void AnalyzeFunction(AnalyzedProgram program, IncompleteDeclarationSyntax extension, FunctionDeclarationSyntax function)
        {
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);
            string? target = extension.Tokens is [_, { Kind: ShaderSyntaxKind.IdentifierToken } name, { Kind: ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.ColonToken }, ..]
                             && binder.TypeSystem.TryDescribeNumeric(name.Text, out _) ? name.Text : null;

            foreach (SyntaxNode node in function.Body!.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case IdentifierExpressionSyntax { Parent: not MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken } } identifier
                        when IsUndeclared(program, binder, extension, target, identifier):
                        Report(identifier.Identifier, HlslRuleDescriptors.UndeclaredIdentifier, identifier.Name, "どこにも");
                        break;

                    case MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "this" }, NameToken.IsMissing: false } member
                        when target is not null && !IsMember(binder, target, member.Name) && !Declared().Contains(member.Name)
                             && MemberAccessAnalyzer.DescribeComponentError(binder.TypeSystem, target, member.Name) is { } reason:
                        Report(member.NameToken, HlslRuleDescriptors.MemberNotFound, target, $"成分 {member.Name} ", reason);
                        break;

                    case ReturnStatementSyntax { Expression: { } value } statement
                        when target is not null && ReferenceEquals(statement.FirstAncestorOrDefault<FunctionDeclarationSyntax>(), function)
                             && function.ReturnType is { ArrayRanks.IsEmpty: true, IsPointer: false, Name: var returnType } && binder.TypeSystem.TryDescribeNumeric(returnType, out _)
                             && function.GenericParameterTokens.IsDefaultOrEmpty && !SlangOperatorAnalyzer.IsArrayValue(binder, value)
                             && binder.GetEvaluatorFor(value).Evaluate(value) is { } type && !binder.TypeSystem.IsConvertible(type, returnType):
                        Report(statement.Keyword, HlslRuleDescriptors.ReturnNotConvertible, function.Name, returnType, $"{type} を返しています", string.Empty);
                        break;

                    case AssignmentExpressionSyntax { Left: var written } assignment when target is not null && WritesThis(extension, function, written):
                        Report(assignment.OperatorToken, SlangRuleDescriptors.NotWritable, $"メソッド '{function.Name}' は [mutating] でないので、this を書き換えられません。書き換える場合は [mutating] を付けてください。");
                        break;

                    default:
                        break;
                }
            }
        }

        bool IsUndeclared(AnalyzedProgram program, ExpressionTypeBinder binder, IncompleteDeclarationSyntax extension, string? target, IdentifierExpressionSyntax identifier)
        {
            string name = identifier.Name;

            return name is not ("this" or "This" or "super" or "true" or "false")
                && !binder.TypeSystem.IsKnownFunction(name, program.Tree) && !binder.TypeSystem.IsKnownConstant(name) && !binder.TypeSystem.IsBuiltInTypeName(name)
                && !program.Tree.Root.TypeAliases.ContainsKey(name) && !program.Tree.PreprocessResult.Macros.ContainsKey(name) && !compilation.IsFunctionLikeMacro(name)
                && !Declared().Contains(name)
                && (!compilation.AllDeclaredNames.Contains(name) || compilation.LocalOnlyDeclaredNames.Contains(name))
                && !MayBeMember(binder, extension, target, name)
                // 列挙型の extension の中では、列挙子を修飾せずに使用できる。
                && !(SlangOpenTypes.ExtendedType(extension) is { } extended
                     && program.Tree.Root.DescendantNodesAndSelf().OfType<EnumDeclarationSyntax>().Any(e => e.Name == extended && e.Members.Any(m => m.Name == name)))
                && binder.ResolveName(identifier).Kind == DeclaredNameKind.NotFound;
        }

        // 構文木に含まれない宣言の名前。関数の本体で使用しただけの名前は含まない。
        HashSet<string> Declared()
        {
            if (declaredNames is null)
            {
                declaredNames = UndeclaredIdentifierAnalyzer.SlangTokenDeclaredNames(compilation);

                foreach (AnalyzedProgram tree in compilation.Programs.Concat(compilation.SymbolVariants))
                {
                    declaredNames.UnionWith(tree.Tree.Root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>()
                        .SelectMany(SlangOpenTypes.OutsideFunctionBodies).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text));
                }
            }

            return declaredNames;
        }

        void Report(ShaderSyntaxToken at, DiagnosticDescriptor descriptor, params object[] arguments)
        {
            if (!at.IsMissing && compilation.IsReportable(at) && at.GetLocation() is { } location && reported.Add(location))
            {
                context.ReportDiagnostic(Diagnostic.Create(descriptor, location, arguments));
            }
        }
    }

    /// <summary><c>[mutating]</c> のない関数で、<c>this</c> かその成分に代入しているか。</summary>
    private static bool WritesThis(IncompleteDeclarationSyntax extension, FunctionDeclarationSyntax function, ExpressionSyntax written)
    {
        while (written is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)
        {
            written = written is MemberAccessExpressionSyntax member ? member.Target : ((ElementAccessExpressionSyntax)written).Target;
        }

        if (written is not IdentifierExpressionSyntax { Name: "this" } || function.Name == "__init")
        {
            return false;
        }

        // [[mutating]] は属性の並びに含まれないため、前の宣言の終わりまでのトークンを確認する。
        return !extension.Tokens.Take(extension.Tokens.IndexOf(function.NameToken)).Reverse()
            .TakeWhile(t => t.Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken))
            .Any(t => t.Text is "mutating" or "__init");
    }

    /// <summary>修飾しない名前が、拡張する型のメンバーになりうるか。</summary>
    private static bool MayBeMember(ExpressionTypeBinder binder, IncompleteDeclarationSyntax extension, string? target, string name)
    {
        if (target is not null)
        {
            return IsMember(binder, target, name);
        }

        int i = 1;

        // extension<T> Ptr<T> の仮引数の並びの後ろが、拡張する型の名前。
        if (extension.Tokens.Length > 1 && extension.Tokens[1].Kind == ShaderSyntaxKind.LessThanToken)
        {
            int depth = 0;

            for (; i < extension.Tokens.Length; i++)
            {
                depth += extension.Tokens[i].Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, ShaderSyntaxKind.GreaterThanGreaterThanToken => -2, _ => 0 };

                if (depth <= 0)
                {
                    i++;
                    break;
                }
            }
        }

        if (i >= extension.Tokens.Length || extension.Tokens[i].Kind != ShaderSyntaxKind.IdentifierToken)
        {
            return true;
        }

        string type = extension.Tokens[i].Text;

        return type switch
        {
            "vector" => !SlangFunctionSignatures.FindMember("$vector", name).IsDefault,
            "matrix" => !SlangFunctionSignatures.FindMember("$matrix", name).IsDefault,
            // 利用者の型のメンバーは、宣言した名前から確認できる。
            _ when !binder.TypeSystem.IsBuiltInTypeName(type) => false,
            _ => !SlangFunctionSignatures.KnowsMembersOf(type) || !SlangFunctionSignatures.FindMember(type, name).IsDefault,
        };
    }

    private static bool IsMember(ExpressionTypeBinder binder, string type, string name)
        // 成分の名前 (x・rgb) は、this を付けずに参照できない。
        => !name.All("xyzwrgba".Contains)
           && (!binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape)
           || !SlangFunctionSignatures.FindMember(shape.Kind switch { ShaderNumericKind.Vector => "$vector", ShaderNumericKind.Matrix => "$matrix", _ => "$scalar" }, name).IsDefault);
}
