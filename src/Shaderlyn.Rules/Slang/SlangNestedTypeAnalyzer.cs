using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の入れ子の型 (<c>Outer&lt;int&gt;.Inner</c>) の、代入・初期化・引数・戻り値の変換 (CF0410) と、<c>extension</c> に存在しないメソッドの呼び出し (CF0312) を検査する。</summary>
/// <remarks>外側の型の型引数が異なる入れ子の型は、別の型になる。別名を使用した型と、多重定義したメソッドの戻り値は対象にしない。</remarks>
internal sealed class SlangNestedTypeAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>型引数を置き換えた型。</summary>
    /// <param name="Text">外側の型から順に並べた名前 (<c>Outer&lt;int&gt;.Inner</c>)。</param>
    /// <param name="Declaration">構造体の宣言。数の型は <see langword="null"/>。</param>
    /// <param name="Arguments">外側の型も含む、仮引数の名前と型引数。</param>
    private sealed record NestedType(string Text, StructDeclarationSyntax? Declaration, ImmutableDictionary<string, string> Arguments);

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.ValueNotConvertible, HlslRuleDescriptors.MemberNotFound];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            CompilationUnitSyntax root = program.Tree.Root;

            // 入れ子の構造体を宣言しないファイルは対象にしない。
            if (!StructuresOf(root).Any(s => OwnerOf(s) is not null))
            {
                continue;
            }

            new Checker(context, compilation, program).Check();
        }
    }

    /// <summary>構造体の宣言。構文木の子に含まれない、<c>extension</c> の中のものを含む。</summary>
    private static IEnumerable<StructDeclarationSyntax> StructuresOf(CompilationUnitSyntax root)
        => root.DescendantNodesAndSelf().Concat(root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>().SelectMany(e => e.BodyMembers).SelectMany(m => m.DescendantNodesAndSelf())).OfType<StructDeclarationSyntax>().Distinct();

    /// <summary>宣言を直接含む構造体か <c>extension</c>。</summary>
    private static ShaderSyntaxNode? OwnerOf(ShaderSyntaxNode node)
        => node.Ancestors().OfType<ShaderSyntaxNode>().TakeWhile(n => n is not FunctionDeclarationSyntax).FirstOrDefault(n => n is StructDeclarationSyntax or IncompleteDeclarationSyntax { Tokens: [{ Text: "extension" }, ..] });

    private sealed class Checker(SyntaxTreeAnalysisContext context, ShaderCompilation compilation, AnalyzedProgram program)
    {
        private readonly CompilationUnitSyntax _root = program.Tree.Root;
        private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
        private readonly bool _declaresConversions = program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "__implicit_conversion");
        private readonly IncompleteDeclarationSyntax[] _extensions = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>().Where(d => d.Tokens is [{ Text: "extension" }, ..])];
        private readonly StructDeclarationSyntax[] _structures = [.. StructuresOf(program.Tree.Root).Where(s => s.NameToken is not null)];

        public void Check()
        {
            foreach (ShaderSyntaxNode node in _root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assignment:
                        CheckConversion(TypeOf(assignment.Left), assignment.Right);
                        break;

                    case VariableDeclaratorSyntax { IsArray: false, Initializer: { } initializer, Parent: VariableDeclarationSyntax declaration } variable:
                        CheckConversion(Resolve(declaration.Type, variable), initializer);
                        break;

                    case ReturnStatementSyntax { Expression: { } returned } when node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function:
                        CheckConversion(Resolve(function.ReturnType, function), returned);
                        break;

                    case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax access }:
                        CheckMethod(access);
                        break;

                    case InvocationExpressionSyntax { HasTypeArguments: false, Target: IdentifierExpressionSyntax { Name: var name } } call
                        when !_binder.CallsNonGlobalFunction(call, name) && compilation.GetFunctionDeclarations(name, program) is [{ Parent: CompilationUnitSyntax, GenericParameterTokens.IsDefaultOrEmpty: true } callee]:
                        foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in callee.ParameterList.Zip(call.ArgumentExpressions))
                        {
                            CheckConversion(parameter.IsArray ? null : Resolve(parameter.Type, parameter), argument);
                        }

                        break;
                }
            }
        }

        private void CheckConversion(NestedType? target, ExpressionSyntax value)
        {
            if (_declaresConversions || target is not { Declaration: { BaseType: null, Keyword.Text: not "interface" } declaration } || TypeOf(value) is not { Declaration: { BaseType: null } } source || source.Text == target.Text
                // 片方が入れ子の型で、外側の型の型引数か extension だけで違いが決まるものを報告する。そのほかは、名前を比較するルールが報告する。
                || !(target.Text.Contains('.', StringComparison.Ordinal) || source.Text.Contains('.', StringComparison.Ordinal))
                || IsComparedElsewhere(target, source, value)
                || declaration.Members.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == "__init")
                || _extensions.Any(e => e.BodyMembers.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == "__init") && (HeaderOf(e) is not { } header || header == target.Text))
                || !compilation.IsReportable(value)
                // 複数の行に書いたメソッドの呼び出しは、メソッドの名前の位置で報告する。
                || (value is InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax method } ? method.NameToken.GetLocation() : value.GetLocation()) is not { } location)
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ValueNotConvertible, location, target.Text, source.Text, "外側の型か型引数の違う入れ子の型どうしは、暗黙に変換されません。"));
        }

        /// <summary>型引数を書いた同じ名前の型どうしの代入と、型引数を持たない型だけの代入か。</summary>
        private static bool IsComparedElsewhere(NestedType target, NestedType source, ExpressionSyntax value)
        {
            string to = target.Text[(target.Text.LastIndexOf('.') + 1)..], from = source.Text[(source.Text.LastIndexOf('.') + 1)..];
            return value is IdentifierExpressionSyntax or MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax }
                       && to.EndsWith('>') && from.EndsWith('>') && to.Split('<')[0] == from.Split('<')[0];
        }

        /// <summary>別の型の <c>extension</c> だけが宣言するメソッドの呼び出し。</summary>
        private void CheckMethod(MemberAccessExpressionSyntax access)
        {
            if (access.DotToken.Kind != ShaderSyntaxKind.DotToken || TypeOf(access.Target) is not { Declaration: { BaseType: null, Keyword.Text: not "interface" } declaration } type || !type.Text.Contains('.', StringComparison.Ordinal)
                || declaration.Members.Any(m => m is IncompleteDeclarationSyntax || (m is FunctionDeclarationSyntax f && f.Name == access.Name) || (m is VariableDeclarationSyntax v && v.Variables.Any(d => d.Name == access.Name)))
                || _extensions.Where(e => Declares(e, access.Name)).ToArray() is not { Length: > 0 } extensions
                || extensions.Any(e => HeaderOf(e) is not { } header || header == type.Text)
                || !compilation.IsReportable(access.NameToken) || access.NameToken.GetLocation() is not { } location)
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, location, type.Text, $"メンバー '{access.Name}' ", $"このメソッドを宣言しているのは、{string.Join("・", extensions.Select(HeaderOf).Distinct())} の extension だけです。"));
        }

        private static bool Declares(IncompleteDeclarationSyntax extension, string method) => extension.BodyMembers.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == method);

        /// <summary><c>extension</c> の対象の型。ジェネリックの <c>extension</c> と、別名を使用したものは <see langword="null"/>。</summary>
        private string? HeaderOf(IncompleteDeclarationSyntax extension) => ExtendedType(extension)?.Text;

        private NestedType? ExtendedType(IncompleteDeclarationSyntax extension)
        {
            ShaderSyntaxToken[] header = [.. extension.Tokens.Skip(1).TakeWhile(t => t.Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.ColonToken) && t.Text != "where")];
            return header is [{ Kind: ShaderSyntaxKind.IdentifierToken }, ..] ? Resolve(header, null, ImmutableDictionary<string, string>.Empty) : null;
        }

        private NestedType? TypeOf(ExpressionSyntax expression)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return TypeOf(parenthesized.Expression);

                case IdentifierExpressionSyntax identifier when _binder.ResolveName(identifier).Candidates is [{ Type.IsArray: false } candidate]:
                    return candidate.Declarator switch
                    {
                        ParameterSyntax parameter => Resolve(parameter.Type, parameter),
                        VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } variable => Resolve(declaration.Type, variable),
                        _ => null,
                    };

                case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } access when TypeOf(access.Target) is { Declaration: { } structure } owner:
                    return structure.Fields.FirstOrDefault(f => f.Variables.Any(v => v.Name == access.Name && !v.IsArray)) is { } field ? Resolve(field.Type, field, owner.Arguments) : null;

                // 配列の変数の、extension<T, let N : int> Array<T, N> のメソッド。
                case InvocationExpressionSyntax { HasTypeArguments: false, Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Target: IdentifierExpressionSyntax array } appended } when ArrayTypeOf(array) is { } arrayType:
                    return _extensions.Where(e => Declares(e, appended.Name)).ToArray() is [var only] && Extends(only, arrayType) is not null
                           && only.BodyMembers.OfType<FunctionDeclarationSyntax>().Where(f => f.Name == appended.Name).ToArray() is [{ GenericParameterTokens.IsDefaultOrEmpty: true, ReturnType: { IsPointer: false, OpenAngle: null } result }]
                           && only.BodyMembers.OfType<StructDeclarationSyntax>().FirstOrDefault(s => s.NameToken?.Text == result.NameToken.Text) is { } inner
                        ? new NestedType($"{arrayType}.{result.NameToken.Text}", inner, ImmutableDictionary<string, string>.Empty) : null;

                case InvocationExpressionSyntax { HasTypeArguments: false, Target: MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } method } when TypeOf(method.Target) is { Declaration: { } structure } owner:
                    FunctionDeclarationSyntax[] own = [.. structure.Members.OfType<FunctionDeclarationSyntax>().Where(f => f.Name == method.Name)];
                    IncompleteDeclarationSyntax[] extensions = [.. _extensions.Where(e => Declares(e, method.Name))];

                    if (extensions.Any(e => HeaderOf(e) is null))
                    {
                        return null;
                    }

                    FunctionDeclarationSyntax[] added = [.. extensions.Where(e => HeaderOf(e) == owner.Text).SelectMany(e => e.BodyMembers.OfType<FunctionDeclarationSyntax>()).Where(f => f.Name == method.Name)];
                    return own.Concat(added).Distinct().ToArray() is [{ GenericParameterTokens.IsDefaultOrEmpty: true } called] ? Resolve(called.ReturnType, called, owner.Arguments) : null;

                default:
                    return null;
            }
        }

        /// <summary>大きさを数で書いた配列の変数の型 (<c>Array&lt;S, 3&gt;</c>)。</summary>
        private string? ArrayTypeOf(IdentifierExpressionSyntax variable)
            => _binder.ResolveName(variable).Candidates is [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type: { IsPointer: false, OpenAngle: null } element } } declarator }]
               && declarator.AllArrayRanks is [{ Kind: ShaderSyntaxKind.OpenBracketToken }, { Kind: ShaderSyntaxKind.NumericLiteralToken } length, { Kind: ShaderSyntaxKind.CloseBracketToken }]
               && Argument(element.NameToken, ImmutableDictionary<string, string>.Empty) is { } name
                ? $"Array<{name}, {length.Text}>" : null;

        /// <summary>仮引数だけを並べたジェネリックの <c>extension</c> (<c>extension&lt;T, let N : int&gt; Array&lt;T, N&gt;</c>) の、対象の型の名前。その型を拡張しない場合は <see langword="null"/>。</summary>
        private static string? Extends(IncompleteDeclarationSyntax extension, string type)
        {
            ShaderSyntaxToken[] header = [.. extension.Tokens.Skip(1).TakeWhile(t => t.Kind is not ShaderSyntaxKind.OpenBraceToken)];

            if (header is not [{ Kind: ShaderSyntaxKind.LessThanToken }, ..])
            {
                return null;
            }

            int close = Array.FindIndex(header, t => t.Kind == ShaderSyntaxKind.GreaterThanToken);
            string[] parameters = [.. header[1..Math.Max(1, close)].Where((t, i) => t.Kind == ShaderSyntaxKind.IdentifierToken && header[i].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken || header[i].Text == "let").Select(t => t.Text).Where(t => t != "let")];
            ShaderSyntaxToken[] target = [.. header[(close + 1)..].TakeWhile(t => t.Kind != ShaderSyntaxKind.ColonToken && t.Text != "where")];

            return target is [{ } name, { Kind: ShaderSyntaxKind.LessThanToken }, .., { Kind: ShaderSyntaxKind.GreaterThanToken }] && name.Text == type.Split('<')[0]
                   && target[2..^1].Where(t => t.Kind != ShaderSyntaxKind.CommaToken).Select(t => t.Text).SequenceEqual(parameters) ? name.Text : null;
        }

        private NestedType? Resolve(TypeSyntax type, ShaderSyntaxNode context, ImmutableDictionary<string, string>? arguments = null)
            => type.IsPointer || !type.ArrayRanks.IsDefaultOrEmpty ? null
                : Resolve([.. type.QualifierTokens, type.NameToken, .. type.OpenAngle is { } open ? [open] : Array.Empty<ShaderSyntaxToken>(), .. type.TemplateArguments, .. type.CloseAngle is { } close ? [close] : Array.Empty<ShaderSyntaxToken>(), .. type.NestedTypeTokens],
                    context, arguments ?? ImmutableDictionary<string, string>.Empty);

        /// <summary>型を表すトークンの並び (<c>Outer&lt;int&gt;.Inner</c>) が指す型。</summary>
        private NestedType? Resolve(ShaderSyntaxToken[] tokens, ShaderSyntaxNode? context, ImmutableDictionary<string, string> arguments)
        {
            NestedType? current = null;

            for (int i = 0; i < tokens.Length;)
            {
                if (tokens[i].Kind != ShaderSyntaxKind.IdentifierToken || _root.TypeAliases.ContainsKey(tokens[i].Text))
                {
                    return null;
                }

                string name = tokens[i++].Text;
                List<string> passed = [];

                if (i < tokens.Length && tokens[i].Kind == ShaderSyntaxKind.LessThanToken)
                {
                    // 名前か数だけの型引数を扱う。
                    for (i++; i + 1 < tokens.Length; i += 2)
                    {
                        if (Argument(tokens[i], arguments) is not { } argument || tokens[i + 1].Kind is not (ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.GreaterThanToken))
                        {
                            return null;
                        }

                        passed.Add(argument);

                        if (tokens[i + 1].Kind == ShaderSyntaxKind.GreaterThanToken)
                        {
                            break;
                        }
                    }

                    i += 2;
                }

                (StructDeclarationSyntax? declaration, NestedType? prefix) = Find(name, current, current is null ? context : null, arguments);

                if (declaration is null && current is null && passed.Count > 0 && i < tokens.Length && compilation.TypeSystem.IsBuiltInTypeName(name) && !_structures.Any(s => s.NameToken!.Text == name))
                {
                    // Array<S, 2>.Stats (extension<T, let N : int> Array<T, N> の中の型)。
                    current = new NestedType($"{name}<{string.Join(", ", passed)}>", null, ImmutableDictionary<string, string>.Empty);
                    i++;
                    continue;
                }

                if (declaration is null)
                {
                    return null;
                }

                string[] parameters = declaration.GenericParameterTokens.IsDefaultOrEmpty ? [] : SlangGenericNames.Of(declaration.GenericParameterTokens);

                if (parameters.Length != passed.Count)
                {
                    return null;
                }

                ImmutableDictionary<string, string> bound = (current?.Arguments ?? prefix?.Arguments ?? ImmutableDictionary<string, string>.Empty).SetItems(parameters.Zip(passed, (p, a) => KeyValuePair.Create(p, a)));
                string text = passed.Count == 0 ? name : $"{name}<{string.Join(", ", passed)}>";
                NestedType? outer = current ?? prefix;
                current = new NestedType(outer is null ? text : $"{outer.Text}.{text}", declaration, bound);

                if (i < tokens.Length && tokens[i++].Kind is not (ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken))
                {
                    return null;
                }
            }

            return current;
        }

        /// <summary>外側の型の中か、囲む宣言から参照できる構造体。囲む宣言の中の構造体は、その型も返す。</summary>
        private (StructDeclarationSyntax? Declaration, NestedType? Owner) Find(string name, NestedType? outer, ShaderSyntaxNode? context, ImmutableDictionary<string, string> arguments)
        {
            StructDeclarationSyntax[] named = [.. _structures.Where(s => s.NameToken!.Text == name)];

            if (outer is not null)
            {
                return (Only(named.Where(s => OwnerOf(s) switch
                {
                    StructDeclarationSyntax structure => structure == outer.Declaration,
                    IncompleteDeclarationSyntax extension => HeaderOf(extension) == outer.Text || (outer.Declaration is null && Extends(extension, outer.Text) is not null),
                    _ => false,
                })), null);
            }

            for (ShaderSyntaxNode? owner = context is null ? null : OwnerOf(context); owner is not null; owner = OwnerOf(owner))
            {
                NestedType? self = owner switch
                {
                    IncompleteDeclarationSyntax extension => ExtendedType(extension),
                    StructDeclarationSyntax structure => Self(structure, arguments),
                    _ => null,
                };

                if (named.Where(s => OwnerOf(s) == owner || (self is not null && OwnerOf(s) is IncompleteDeclarationSyntax other && HeaderOf(other) == self.Text) || (self?.Declaration is { } declared && OwnerOf(s) == declared)).ToArray() is { Length: > 0 } inside)
                {
                    return self is null ? (null, null) : (Only(inside), self);
                }
            }

            return (Only(named.Where(s => s.Parent is CompilationUnitSyntax)), null);

            static StructDeclarationSyntax? Only(IEnumerable<StructDeclarationSyntax> found) => found.ToArray() is [var only] ? only : null;
        }

        /// <summary>構造体の中から見た、その構造体の型。仮引数の値が決まらない場合は <see langword="null"/>。</summary>
        private NestedType? Self(StructDeclarationSyntax structure, ImmutableDictionary<string, string> arguments)
        {
            string[] parameters = structure.GenericParameterTokens.IsDefaultOrEmpty ? [] : SlangGenericNames.Of(structure.GenericParameterTokens);

            if (parameters.Any(p => !arguments.ContainsKey(p)))
            {
                return null;
            }

            string text = parameters.Length == 0 ? structure.NameToken!.Text : $"{structure.NameToken!.Text}<{string.Join(", ", parameters.Select(p => arguments[p]))}>";

            return OwnerOf(structure) switch
            {
                null => new NestedType(text, structure, arguments),
                StructDeclarationSyntax outer => Self(outer, arguments) is { } owner ? new NestedType($"{owner.Text}.{text}", structure, arguments) : null,
                IncompleteDeclarationSyntax extension => ExtendedType(extension) is { } extended ? new NestedType($"{extended.Text}.{text}", structure, arguments) : null,
                _ => null,
            };
        }

        /// <summary>型引数の表記。別名と、値の決まらない仮引数は <see langword="null"/>。</summary>
        private string? Argument(ShaderSyntaxToken token, ImmutableDictionary<string, string> arguments)
            => arguments.TryGetValue(token.Text, out string? given) ? given
                : token.Kind == ShaderSyntaxKind.NumericLiteralToken ? token.Text
                : _root.TypeAliases.ContainsKey(token.Text) ? null
                : compilation.TypeSystem.TryDescribeNumeric(token.Text, out _) ? SlangConformanceModel.Canonical(token.Text)
                : _structures.Count(s => s.NameToken!.Text == token.Text) == 1 && _structures.First(s => s.NameToken!.Text == token.Text) is { Parent: CompilationUnitSyntax, GenericParameterTokens.IsDefaultOrEmpty: true } ? token.Text
                : null;
    }
}
