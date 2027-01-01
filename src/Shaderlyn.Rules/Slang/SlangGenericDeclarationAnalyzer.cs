using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang のジェネリックの仮引数・制約・型引数と、インターフェイス要件の初期値を検査する。</summary>
/// <remarks>ジェネリックの仮引数と <c>where</c> は構文木に残らないため、トークン列を解析する。</remarks>
internal sealed class SlangGenericDeclarationAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>ジェネリックの仮引数 1 つ。</summary>
    private sealed record Parameter(ShaderSyntaxToken Name, bool Value, bool Pack, List<ShaderSyntaxToken> Constraint, bool HasDefault, List<ShaderSyntaxToken> Default);

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <summary>型引数を省略できない、組み込みのジェネリックの型。</summary>
    private static readonly FrozenSet<string> BuiltinGenerics = FrozenSet.Create(
        StringComparer.Ordinal,
        "Tuple", "Buffer", "RWBuffer", "RasterizerOrderedBuffer", "StructuredBuffer", "RWStructuredBuffer", "AppendStructuredBuffer", "ConsumeStructuredBuffer",
        "RasterizerOrderedStructuredBuffer", "ConstantBuffer", "TextureBuffer", "ParameterBlock", "Optional", "Ptr", "Array", "Conditional", "DescriptorHandle");

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.GenericParameterForm, SlangRuleDescriptors.DeclarationNotAllowed, HlslRuleDescriptors.ArgumentCountMismatch, HlslRuleDescriptors.MemberNotFound];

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
            CompilationUnitSyntax root = program.Tree.Root;
            ExpressionTypeBinder binder = compilation.GetExpressionTypeBinder(program);

            void Report(DiagnosticDescriptor descriptor, ShaderSyntaxToken at, string message)
            {
                if (!at.IsMissing && compilation.IsReportable(at) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(descriptor, location, message));
                }
            }

            Dictionary<string, string> kinds = new(StringComparer.Ordinal);

            foreach (StructDeclarationSyntax type in root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>())
            {
                if (type.NameToken is { } name)
                {
                    kinds[name.Text] = kinds.ContainsKey(name.Text) ? "?" : type.Keyword.Text;
                }
            }

            // ジェネリックの関数の、型の仮引数の数 (多重定義のうち最も多いもの)。
            Dictionary<string, int> functionTotals = new(StringComparer.Ordinal);

            // 既定の型引数の無いジェネリックの型 (利用者が宣言したもの)。
            Dictionary<string, bool> requiresArguments = new(StringComparer.Ordinal);

            // 利用者のジェネリックの型の、型引数の数 (要る数・書ける数。可変長の並びがあれば上限なし)。同じ名前が 2 つあれば null。
            Dictionary<string, (int Required, int Total)?> arities = new(StringComparer.Ordinal);

            // 利用者のジェネリックの型の仮引数の並び。型の仮引数はその名前、値の仮引数は null。同じ名前が 2 つあるか可変長の並びがあれば null。
            Dictionary<string, string?[]?> typeParameters = new(StringComparer.Ordinal);

            // 仮引数がどれも並びの型 (TwoPacks<let each A : int, let each B : int>) の、並びの数。型引数は並びの数で割り切れなければならない。
            Dictionary<string, int> packGroups = new(StringComparer.Ordinal);

            // each で宣言した仮引数の名前 (ファイルのどこかのもの)。
            HashSet<string> packNames = new(StringComparer.Ordinal);

            for (int i = 1; i + 1 < tokens.Length; i++)
            {
                if (tokens[i].Text == "each" && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                    && (tokens[i - 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken || tokens[i - 1].Text == "let"))
                {
                    packNames.Add(tokens[i + 1].Text);
                }

                // extension IFoo (インターフェイスの extension。E30852)
                if (tokens[i].Text is "extension" && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                    && kinds.TryGetValue(tokens[i + 1].Text, out string? extendedKind) && extendedKind == "interface"
                    && i + 2 < tokens.Length && tokens[i + 2].Kind is not (ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken))
                {
                    Report(SlangRuleDescriptors.GenericParameterForm, tokens[i + 1],
                        $"インターフェイス {tokens[i + 1].Text} は extension で広げられません。適合する型すべてに追加する場合は extension<T : {tokens[i + 1].Text}> T と書いてください。");
                }
            }

            for (int i = 0; i + 2 < tokens.Length; i++)
            {
                ShaderSyntaxToken token = tokens[i];

                if (token.Kind != ShaderSyntaxKind.IdentifierToken)
                {
                    continue;
                }

                bool typeDeclaration = token.Text is "struct" or "class" or "interface" && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken
                                       && tokens[i + 2].Kind == ShaderSyntaxKind.LessThanToken;
                bool extension = token.Text is "extension" && tokens[i + 1].Kind == ShaderSyntaxKind.LessThanToken;
                bool function = tokens[i + 1].Kind == ShaderSyntaxKind.LessThanToken && i > 0 && tokens[i - 1].Kind == ShaderSyntaxKind.IdentifierToken
                                && tokens[i - 1].Text is not ("return" or "new" or "struct" or "class" or "interface" or "extension" or "typealias" or "case" or "else");
                int open = typeDeclaration ? i + 2 : i + 1;

                if (!typeDeclaration && !extension && !function)
                {
                    continue;
                }

                if (ReadParameters(tokens, open) is not { } read)
                {
                    continue;
                }

                (List<Parameter> parameters, int close) = read;

                // 関数は、仮引数の並びの ( が続くものだけ。
                if (function && (close >= tokens.Length || tokens[close].Kind != ShaderSyntaxKind.OpenParenToken))
                {
                    continue;
                }

                if (function)
                {
                    int total = parameters.Any(p => p.Pack) ? int.MaxValue : parameters.Count;
                    functionTotals[token.Text] = Math.Max(functionTotals.GetValueOrDefault(token.Text), total);
                }

                if (typeDeclaration)
                {
                    requiresArguments[tokens[i + 1].Text] = kinds.GetValueOrDefault(tokens[i + 1].Text) != "?" && !requiresArguments.ContainsKey(tokens[i + 1].Text) && parameters.Any(p => !p.HasDefault && !p.Pack);
                    arities[tokens[i + 1].Text] = arities.ContainsKey(tokens[i + 1].Text) || kinds.GetValueOrDefault(tokens[i + 1].Text) == "?"
                        ? null
                        : (parameters.Count(p => !p.HasDefault && !p.Pack), parameters.Any(p => p.Pack) ? int.MaxValue : parameters.Count);
                    typeParameters[tokens[i + 1].Text] = arities[tokens[i + 1].Text] is null || parameters.Any(p => p.Pack)
                        ? null
                        : [.. parameters.Select(p => p.Value ? null : p.Name.Text)];

                    if (parameters.Count >= 2 && parameters.All(p => p.Pack))
                    {
                        packGroups[tokens[i + 1].Text] = parameters.Count;
                    }

                }

                CheckParameters(parameters, kinds, binder, Report);

                // = T.member と = S.member (T の制約か S が宣言しないメンバー。使用しなくても誤りになる)。
                foreach (Parameter parameter in parameters)
                {
                    if (parameter.Default is [{ Kind: ShaderSyntaxKind.IdentifierToken } owner, { Kind: ShaderSyntaxKind.DotToken }, { Kind: ShaderSyntaxKind.IdentifierToken } member]
                        && parameters.FirstOrDefault(q => q.Name.Text == owner.Text) is var named
                        && (named is not null
                            ? named is { Value: false, Pack: false } && !HasWhereFor(tokens, close, owner.Text)
                              && (named.Constraint.Count == 0 || (named.Constraint is [var constraint] && LacksMember(constraint.Text, member.Text, 0)))
                              && !MayExtend(member.Text)
                            : LacksMember(owner.Text, member.Text, 0))
                        && compilation.IsReportable(member) && member.GetLocation() is { } location)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, location, owner.Text, $"メンバー '{member.Text}' ",
                            named is null ? string.Empty : $"{owner.Text} に、このメンバーを宣言したインターフェイスの制約を付けてください。"));
                    }
                }

                // [shader]・[numthreads] のジェネリックの関数 (特殊化しないエントリポイント。E38014)。API か -specialize で特殊化するなら slang: generic-entry-points。
                // CUDA のコンパイル先 (cuda・ptx) では、[numthreads] だけの関数はエントリポイントにならない (cpp ではなる。slangc 2026.19 で確かめた)。
                if (function && compilation.Environment is not Semantics.Environments.SlangEnvironment { GenericEntryPoints: true }
                    && EntryPointAttributeBefore(tokens, i) is { } entry
                    && (entry == "shader" || compilation.Environment is not Semantics.Environments.SlangEnvironment { Target: "cuda" or "ptx" }))
                {
                    Report(SlangRuleDescriptors.GenericParameterForm, token,
                        $"エントリポイント '{token.Text}' のジェネリックの仮引数が決まりません。slangc の -specialize か API (specialize) で型引数を決める場合は、設定ファイルの slang: generic-entry-points を true にしてください。");
                }

                // where D : int (宣言の後ろの where)
                int end = close;

                if (function && Matching(tokens, close) is { } parenClose)
                {
                    end = parenClose + 1;
                }

                for (int j = end; j + 3 < tokens.Length && tokens[j].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken); j++)
                {
                    if (tokens[j].Text == "where")
                    {
                        CheckWhere(tokens, j, parameters, kinds, packNames, binder, Report);
                    }

                    if (tokens[j].Text == "where" && tokens[j + 1].Kind == ShaderSyntaxKind.IdentifierToken && tokens[j + 2].Kind == ShaderSyntaxKind.ColonToken
                        && parameters.FirstOrDefault(p => p.Name.Text == tokens[j + 1].Text && !p.Value) is { } constrained
                        && tokens[j + 3].Kind == ShaderSyntaxKind.IdentifierToken
                        && DescribeNonInterface(tokens[j + 3].Text, kinds, binder) is { } what)
                    {
                        Report(SlangRuleDescriptors.GenericParameterForm, tokens[j + 3], $"{tokens[j + 3].Text} は{what}なので、制約に書けません。{(what == "組み込みの型" ? $"値の仮引数の場合は let {constrained.Name.Text} : {tokens[j + 3].Text} と書いてください。" : "インターフェイスを書いてください。")}");
                    }
                }

                // extension<T> T (制約の無い型の仮引数そのものの extension。E30850)
                if (extension && close < tokens.Length && parameters.FirstOrDefault(p => p.Name.Text == tokens[close].Text && !p.Value && !p.Pack) is { Constraint.Count: 0 } bare
                    && (close + 1 >= tokens.Length || tokens[close + 1].Kind != ShaderSyntaxKind.DotToken)
                    && !HasWhereFor(tokens, close, bare.Name.Text))
                {
                    Report(SlangRuleDescriptors.GenericParameterForm, tokens[close], $"制約が存在しない型の仮引数 {bare.Name.Text} は、extension で広げられません。extension<{bare.Name.Text} : IFoo> {bare.Name.Text} のように制約を書いてください。");
                }

                // extension<T> int (拡張する型に出てこない型の仮引数)
                if (extension)
                {
                    List<string> target = [];

                    for (int j = close; j < tokens.Length && tokens[j].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.ColonToken or ShaderSyntaxKind.SemicolonToken) && tokens[j].Text != "where"; j++)
                    {
                        target.Add(tokens[j].Text);
                    }

                    // 拡張する型に出てくる仮引数の制約の中に出てくる仮引数 (extension<T, U : IBuf<T>> U の T) も、決まるので通る。
                    HashSet<string> referenced = [.. parameters.Select(p => p.Name.Text).Where(target.Contains)];
                    bool grew = true;

                    while (grew)
                    {
                        grew = false;

                        foreach (Parameter known in parameters.Where(p => referenced.Contains(p.Name.Text)).ToArray())
                        {
                            foreach (ShaderSyntaxToken used in known.Constraint)
                            {
                                grew |= parameters.Any(p => p.Name.Text == used.Text) && referenced.Add(used.Text);
                            }
                        }
                    }

                    foreach (Parameter parameter in parameters.Where(p => !referenced.Contains(p.Name.Text)))
                    {
                        Report(SlangRuleDescriptors.GenericParameterForm, parameter.Name,
                            $"extension の型の仮引数 {parameter.Name.Text} が、拡張する型 ({string.Join(" ", target)}) に出てきません。");
                    }
                }
            }

            CheckArity(tokens, arities, typeParameters, packGroups, Report);

            // extension が追加する可能性のあるメンバーか。
            bool MayExtend(string member)
                => root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>().Any(d => d.Tokens is [{ Text: "extension" or "__extension" }, ..] && d.Tokens.Any(t => t.Text == member));

            // このファイルで宣言した型と、その基底のどれにも存在しないメンバーか。
            bool LacksMember(string type, string member, int depth)
                => depth < 8 && !MayExtend(member)
                   && root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.Name == type).ToArray() is [var declared]
                   && !declared.DescendantTokens().Any(t => t.Text == member)
                   && declared.BaseTypes.All(b => LacksMember(b.Name, member, depth + 1));

            // f<float, int>(x) (f の型の仮引数は 1 つ。E39999)
            void CheckFunctionArity(InvocationExpressionSyntax call, ShaderSyntaxToken name, ImmutableArray<ShaderSyntaxToken> arguments)
            {
                if (functionTotals.TryGetValue(name.Text, out int total) && !kinds.ContainsKey(name.Text) && !compilation.TypeSystem.FunctionNames.Contains(name.Text)
                    && compilation.GetFunctionDeclarations(name.Text, program) is { IsEmpty: false } declarations && declarations.All(d => d.Parent is CompilationUnitSyntax)
                    && !arguments.Any(t => t.Text is "expand" or "each"))
                {
                    int count = CountArguments(arguments);

                    if (declarations is [{ GenericParameterTokens: var parameters }] && DescribeKindMismatch(parameters, arguments) is { } kind)
                    {
                        Report(SlangRuleDescriptors.GenericParameterForm, kind.At, kind.Message);
                    }
                    else if (count > total)
                    {
                        Report(SlangRuleDescriptors.GenericParameterForm, name, $"'{name.Text}' の型の仮引数は {total} 個ですが、型引数を {count} 個書いています。");
                    }
                    else if (total != int.MaxValue && declarations.All(d => !CallCompatibility.AcceptsArgumentCount(d.ParameterArray, call.ArgumentExpressions.Count()))
                             && compilation.IsReportable(name) && call.GetLocation() is { } location)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ArgumentCountMismatch, location, name.Text, call.ArgumentExpressions.Count(), "この個数の引数を受け付ける宣言は存在しません", ""));
                    }
                }
            }

            // f<float>() の仮引数が値 (let N : int) か、f<3>() の仮引数が型 (E30019・E30060)。1 つのトークンで書いた先頭の型引数だけを検査する。
            (ShaderSyntaxToken At, string Message)? DescribeKindMismatch(ImmutableArray<ShaderSyntaxToken> declared, ImmutableArray<ShaderSyntaxToken> arguments)
            {
                if (declared is not [_, var first, var second, ..]
                    || arguments.Where(t => t.Kind is not (ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken)).ToArray() is not [var argument, ..]
                    || CountArguments(arguments) != 1 || arguments.Count(t => t.Kind is not (ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.GreaterThanToken)) != 1)
                {
                    return null;
                }

                // 値の仮引数は、let N : int と int N のどちらでも宣言できる。
                bool isValue = first.Text is "let" || (first.Text is not ("each" or "typename") && second.Kind == ShaderSyntaxKind.IdentifierToken);
                return isValue && compilation.TypeSystem.TryDescribeNumeric(argument.Text, out _) ? (argument, $"値の仮引数 {second.Text} に、型 {argument.Text} を指定しています。")
                    : !isValue && first.Kind == ShaderSyntaxKind.IdentifierToken && first.Text is not ("each" or "typename") && argument.Kind == ShaderSyntaxKind.NumericLiteralToken
                        ? (argument, $"型の仮引数 {first.Text} に、値 {argument.Text} を指定しています。")
                    : null;
            }

            static int CountArguments(ImmutableArray<ShaderSyntaxToken> arguments)
            {
                int depth = 0;
                int count = arguments.IsDefaultOrEmpty ? 0 : 1;

                foreach (ShaderSyntaxToken argument in arguments)
                {
                    depth += argument.Kind switch
                    {
                        ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.OpenBracketToken => 1,
                        ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.CloseParenToken or ShaderSyntaxKind.CloseBracketToken => -1,
                        ShaderSyntaxKind.GreaterThanGreaterThanToken => -2,
                        _ => 0,
                    };
                    count += depth == 0 && argument.Kind == ShaderSyntaxKind.CommaToken ? 1 : 0;
                }

                return count;
            }

            // nonGeneric<G>() (ジェネリックでない利用者の関数に型引数を書く。E39999)。同じ名前のジェネリックの宣言・型・標準ライブラリの関数があれば見ない。
            void CheckNotGeneric(ShaderSyntaxToken name)
            {
                if (arities.ContainsKey(name.Text) || kinds.ContainsKey(name.Text) || root.TypeAliases.ContainsKey(name.Text)
                    || compilation.TypeSystem.FunctionNames.Contains(name.Text) || compilation.TypeSystem.IsBuiltInTypeName(name.Text)
                    || compilation.UnanalyzedIdentifiers.Contains(name.Text)
                    || compilation.GetFunctionDeclarations(name.Text, program) is not { IsEmpty: false } declarations
                    || declarations.Any(d => !d.GenericParameterTokens.IsDefaultOrEmpty)
                    || tokens.Any(t => t.Text == name.Text && t.Kind == ShaderSyntaxKind.IdentifierToken && !ReferenceEquals(t, name)
                                       && tokens.IndexOf(t) is var at and > 0 && at + 1 < tokens.Length && tokens[at + 1].Kind == ShaderSyntaxKind.LessThanToken
                                       && tokens[at - 1].Kind == ShaderSyntaxKind.IdentifierToken && tokens[at - 1].Text is not ("return" or "else" or "case")))
                {
                    return;
                }

                Report(SlangRuleDescriptors.GenericParameterForm, name, $"'{name.Text}' はジェネリックの関数ではないので、型引数 (<…>) を書けません。");
            }

            // ジェネリックでない構造体か、数値の型。
            bool IsPlainStruct(string name)
                => !arities.ContainsKey(name) && !root.TypeAliases.ContainsKey(name) && !compilation.UnanalyzedIdentifiers.Contains(name)
                   && (compilation.TypeSystem.IsBuiltInTypeName(name)
                       ? name is not ("vector" or "matrix") && compilation.TypeSystem.TryDescribeNumeric(name, out _)
                       : program.Structs.Where(s => s.Name == name).ToArray() is [{ Keyword.Text: "struct", GenericParameterTokens.IsDefaultOrEmpty: true }]
                         && compilation.GetFunctionDeclarations(name, program).IsDefaultOrEmpty);

            foreach (ShaderSyntaxNode node in root.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case InvocationExpressionSyntax { HasTypeArguments: true, Target: IdentifierExpressionSyntax { Name: var constructed } plain } when IsPlainStruct(constructed):
                        Report(SlangRuleDescriptors.GenericParameterForm, plain.Identifier, $"'{constructed}' はジェネリックの型ではないので、型引数 (<…>) を書けません。");
                        break;

                    case InvocationExpressionSyntax { HasTypeArguments: true, Target: IdentifierExpressionSyntax typedTarget }:
                        CheckNotGeneric(typedTarget.Identifier);
                        CheckFunctionArity((InvocationExpressionSyntax)node, typedTarget.Identifier, ((InvocationExpressionSyntax)node).TypeArgumentTokens);
                        break;

                    case InvocationExpressionSyntax { Target: GenericNameExpressionSyntax { Name: var constructed } plain } when IsPlainStruct(constructed):
                        Report(SlangRuleDescriptors.GenericParameterForm, plain.Identifier, $"'{constructed}' はジェネリックの型ではないので、型引数 (<…>) を書けません。");
                        break;

                    case InvocationExpressionSyntax { Target: GenericNameExpressionSyntax typedName }:
                        CheckNotGeneric(typedName.Identifier);
                        CheckFunctionArity((InvocationExpressionSyntax)node, typedName.Identifier, typedName.TypeArguments);
                        break;

                    // N<int> n; (N はジェネリックでない構造体)
                    case TypeSyntax { OpenAngle: not null } typed
                        when typed.QualifierTokens.IsDefaultOrEmpty
                             && IsPlainStruct(typed.NameToken.Text):
                        Report(SlangRuleDescriptors.GenericParameterForm, typed.NameToken, $"'{typed.NameToken.Text}' はジェネリックの型ではないので、型引数 (<…>) を書けません。");
                        break;

                    // interface I { static const int x = 0; }
                    case VariableDeclarationSyntax { Parent: StructDeclarationSyntax { Keyword.Text: "interface" } } requirement:
                        foreach (VariableDeclaratorSyntax variable in requirement.Variables.Where(v => v.Initializer is not null))
                        {
                            Report(SlangRuleDescriptors.DeclarationNotAllowed, variable.NameToken, $"インターフェイスの要件 '{variable.Name}' に初期値は書けません。値は、適合する型の側で決めてください。");
                        }

                        break;

                    // Buffer b0;・Tuple t0;・IProcessor obj (型引数を書かないジェネリックの型)
                    case TypeSyntax { OpenAngle: null, IsPointer: false } bare
                        when bare.Parent is VariableDeclarationSyntax or ParameterSyntax
                             && bare.NestedTypeTokens.IsDefaultOrEmpty && bare.QualifierTokens.IsDefaultOrEmpty
                             && !bare.Ancestors().OfType<FunctionDeclarationSyntax>().Any(f => !f.GenericParameterTokens.IsDefaultOrEmpty && f.GenericParameterTokens.Any(t => t.Text == bare.NameToken.Text))
                             && (BuiltinGenerics.Contains(bare.NameToken.Text)
                                 || (requiresArguments.TryGetValue(bare.NameToken.Text, out bool required) && required))
                             && !program.Tree.Root.TypeAliases.ContainsKey(bare.NameToken.Text) && !binder.NamesOfSeveralKinds.Contains(bare.NameToken.Text):
                        Report(SlangRuleDescriptors.GenericParameterForm, bare.NameToken, $"ジェネリックの型 {bare.NameToken.Text} には型引数を書いてください ({bare.NameToken.Text}<…>)。");
                        break;
                }
            }

            // type_param T : IFoo; と __generic_value_param N : int; (ファイル全体のジェネリックの仮引数) を、エントリポイントから届く関数で使うもの (E38207)。
            // 型引数は API か -specialize で決めるもので、決めなければ型が決まらない。決めるなら slang: generic-entry-points。
            if (compilation.Environment is not Semantics.Environments.SlangEnvironment { GenericEntryPoints: true })
            {
                CheckGlobalGenericParameters(compilation, program, tokens, Report);
            }
        }
    }

    /// <summary>
    /// ファイル全体のジェネリックの仮引数 (<c>type_param T</c>・<c>__generic_value_param N</c>) を、エントリポイント ([shader]・[numthreads] の関数) から届く関数で使うものを、宣言の位置で報告する (E38207)。
    /// 型の仮引数に同じ名前を書いた関数 (<c>void f&lt;T&gt;()</c>) の中は見ない。
    /// </summary>
    private static void CheckGlobalGenericParameters(ShaderCompilation compilation, AnalyzedProgram program, ImmutableArray<ShaderSyntaxToken> tokens,
        Action<DiagnosticDescriptor, ShaderSyntaxToken, string> report)
    {
        Dictionary<string, ShaderSyntaxToken> declared = new(StringComparer.Ordinal);
        int depth = 0;

        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            depth += tokens[i].Kind switch { ShaderSyntaxKind.OpenBraceToken => 1, ShaderSyntaxKind.CloseBraceToken => -1, _ => 0 };

            if (depth == 0 && tokens[i].Text is "type_param" or "__generic_value_param" && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                declared.TryAdd(tokens[i + 1].Text, tokens[i + 1]);
            }
        }

        if (declared.Count == 0)
        {
            return;
        }

        FunctionDeclarationSyntax[] entries = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()
            .Where(f => f.Body is not null && f.Attributes.Any(a => a.Is("shader") || a.Is("numthreads")))];
        HashSet<FunctionDeclarationSyntax> reachable = [.. entries];

        foreach (FunctionDeclarationSyntax entry in entries)
        {
            reachable.UnionWith(compilation.EnumerateCallees(entry, program, int.MaxValue).Select(c => c.Function));
        }

        HashSet<string> used = new(StringComparer.Ordinal);

        foreach (FunctionDeclarationSyntax function in reachable)
        {
            HashSet<string> own = [.. function.GenericParameterTokens.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text)];
            used.UnionWith(function.DescendantTokens().Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken && declared.ContainsKey(t.Text) && !own.Contains(t.Text)).Select(t => t.Text));
        }

        foreach ((string name, ShaderSyntaxToken at) in declared.Where(p => used.Contains(p.Key)))
        {
            report(SlangRuleDescriptors.GenericParameterForm, at,
                $"ファイル全体のジェネリックの仮引数 '{name}' を、エントリポイントから届くコードで使用しています。型引数が決まらないので、slangc はコンパイルの誤り (E38207) にします。"
                + "slangc の -specialize か API で型引数を決める場合は、設定ファイルの slang: generic-entry-points を true にしてください。");
        }
    }

    /// <summary>
    /// ジェネリックの型の型引数の数 (<c>Foo&lt;int&gt;</c> の Foo が 2 つの仮引数を持つ。E30441・E39999) と、空の <c>Buffer&lt;&gt;</c> (E30441) を見る。
    /// </summary>
    private static void CheckArity(ImmutableArray<ShaderSyntaxToken> tokens, Dictionary<string, (int Required, int Total)?> arities,
        Dictionary<string, string?[]?> typeParameters, Dictionary<string, int> packGroups, Action<DiagnosticDescriptor, ShaderSyntaxToken, string> report)
    {
        for (int i = 1; i + 1 < tokens.Length; i++)
        {
            ShaderSyntaxToken name = tokens[i];

            if (name.Kind != ShaderSyntaxKind.IdentifierToken || tokens[i + 1].Kind != ShaderSyntaxKind.LessThanToken
                || tokens[i - 1].Kind is ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken
                || tokens[i - 1].Text is "struct" or "class" or "interface")
            {
                continue;
            }

            (int Required, int Total)? arity = null;
            bool builtin = name.Text is "Buffer" or "RWBuffer" && !arities.ContainsKey(name.Text);

            if (!builtin && !(arities.TryGetValue(name.Text, out arity) && arity is not null))
            {
                continue;
            }

            // <…> の中の、深さ 0 の , で分けた型引数の数。
            int depth = 0;
            int paren = 0;
            int count = 0;
            bool any = false;
            bool closed = false;

            // 型引数ごとの最初のトークン。
            List<ShaderSyntaxToken> starts = [];

            for (int j = i + 1; j < tokens.Length; j++)
            {
                ShaderSyntaxKind kind = tokens[j].Kind;

                if (depth == 1 && paren == 0 && starts.Count == count && kind is not (ShaderSyntaxKind.CommaToken or ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken))
                {
                    starts.Add(tokens[j]);
                }

                if (kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken
                    or ShaderSyntaxKind.AmpersandAmpersandToken or ShaderSyntaxKind.BarBarToken || (kind == ShaderSyntaxKind.CloseParenToken && paren == 0))
                {
                    break;
                }

                if (kind == ShaderSyntaxKind.OpenParenToken)
                {
                    paren++;
                }
                else if (kind == ShaderSyntaxKind.CloseParenToken)
                {
                    paren--;
                }
                else if (kind == ShaderSyntaxKind.LessThanToken)
                {
                    depth++;

                    if (depth == 1)
                    {
                        continue;
                    }
                }
                else if (kind is ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.GreaterThanGreaterThanToken)
                {
                    depth -= kind == ShaderSyntaxKind.GreaterThanToken ? 1 : 2;

                    if (depth <= 0)
                    {
                        // Foo<Bar<int>> の >> は、外の閉じも兼ねる。
                        closed = depth == 0 || (depth == -1 && kind == ShaderSyntaxKind.GreaterThanGreaterThanToken && any);
                        break;
                    }
                }
                else if (kind == ShaderSyntaxKind.CommaToken && depth == 1 && paren == 0)
                {
                    count++;
                    continue;
                }

                any = true;
            }

            if (!closed)
            {
                continue;
            }

            int arguments = any ? count + 1 : 0;

            if (builtin)
            {
                if (arguments == 0)
                {
                    report(SlangRuleDescriptors.GenericParameterForm, name, $"{name.Text}<> には、要素の型を書いてください ({name.Text}<float>)。");
                }

                continue;
            }

            (int required, int total) = arity!.Value;

            if (arguments < required || arguments > total)
            {
                report(SlangRuleDescriptors.GenericParameterForm, name,
                    $"ジェネリックの型 {name.Text} の型引数は {(required == total ? $"{required} 個" : total == int.MaxValue ? $"{required} 個以上" : $"{required} 個から {total} 個")}ですが、{arguments} 個書いています。");
            }
            else if (packGroups.TryGetValue(name.Text, out int groups) && arguments % groups != 0)
            {
                report(SlangRuleDescriptors.GenericParameterForm, name,
                    $"ジェネリックの型 {name.Text} の {groups} つの並びに、型引数 {arguments} 個を同じ数ずつ分けられません。");
            }
            else if (typeParameters.GetValueOrDefault(name.Text) is { } names && starts.Count == arguments)
            {
                // 型の仮引数に、数のリテラルや true・false で始まる値を書いた (Check<2 + 2>。E30060)。
                for (int k = 0; k < starts.Count && k < names.Length; k++)
                {
                    if (names[k] is { } parameter
                        && (starts[k].Kind == ShaderSyntaxKind.NumericLiteralToken || starts[k].Text is "true" or "false"))
                    {
                        report(SlangRuleDescriptors.GenericParameterForm, starts[k],
                            $"ジェネリックの型 {name.Text} の仮引数 {parameter} は型の仮引数なので、型を書いてください (値は書けません)。");
                    }
                }
            }
        }
    }

    /// <summary>where の後ろの、制約の左の型 (E30402)・== の右の型 (E30404)・nonempty の対象 (E30413・E30416) を見る。</summary>
    private static void CheckWhere(ImmutableArray<ShaderSyntaxToken> tokens, int where, List<Parameter> parameters, Dictionary<string, string> kinds, HashSet<string> packNames,
        ExpressionTypeBinder binder, Action<DiagnosticDescriptor, ShaderSyntaxToken, string> report)
    {
        int i = where + 1;

        // where nonempty(X)
        if (i + 3 < tokens.Length && tokens[i].Text == "nonempty" && tokens[i + 1].Kind == ShaderSyntaxKind.OpenParenToken
            && tokens[i + 2].Kind == ShaderSyntaxKind.IdentifierToken && tokens[i + 3].Kind == ShaderSyntaxKind.CloseParenToken)
        {
            ShaderSyntaxToken target = tokens[i + 2];

            if (parameters.Any(p => p.Pack && p.Name.Text == target.Text))
            {
                return;
            }

            if (parameters.Any(p => p.Name.Text == target.Text) || DescribeNonInterface(target.Text, kinds, binder) is not null)
            {
                report(SlangRuleDescriptors.GenericParameterForm, target, $"nonempty(…) には、可変長の並びの仮引数 (each で宣言したもの) を書いてください ({target.Text} はそうではありません)。");
            }
            else if (packNames.Contains(target.Text))
            {
                report(SlangRuleDescriptors.GenericParameterForm, target, $"nonempty(…) には、この宣言の可変長の並びの仮引数を書いてください ({target.Text} は外の宣言の仮引数です)。");
            }

            return;
        }

        // where expand each __trimFirst(T) : IM (並びを削った結果は、制約の左に書けない)
        int left = i;

        while (left < tokens.Length && tokens[left].Text is "expand" or "each")
        {
            left++;
        }

        if (left + 1 < tokens.Length && tokens[left].Text is "__trimFirst" or "__trimLast" && tokens[left + 1].Kind == ShaderSyntaxKind.OpenParenToken
            && Matching(tokens, left + 1) is { } trimClose && trimClose + 1 < tokens.Length && tokens[trimClose + 1].Kind == ShaderSyntaxKind.ColonToken)
        {
            report(SlangRuleDescriptors.GenericParameterForm, tokens[left], $"{tokens[left].Text}(…) の結果は、where の制約の左に書けません。ジェネリックの型の仮引数を書いてください。");
            return;
        }

        // where int : IInteger (左が仮引数でない組み込みの型)
        if (i + 1 < tokens.Length && tokens[i].Kind == ShaderSyntaxKind.IdentifierToken && tokens[i + 1].Kind == ShaderSyntaxKind.ColonToken
            && !parameters.Any(p => p.Name.Text == tokens[i].Text) && binder.TypeSystem.TryDescribeNumeric(tokens[i].Text, out _))
        {
            report(SlangRuleDescriptors.GenericParameterForm, tokens[i], $"where の制約の左には、ジェネリックの型の仮引数を書いてください ({tokens[i].Text} は組み込みの型です)。");
            return;
        }

        // where T == IAlpha & IBeta・where T == IFoo (== の右がインターフェイス)
        int equals = i;

        while (equals < tokens.Length && tokens[equals].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.DotToken)
        {
            equals++;
        }

        if (equals == i || equals + 1 >= tokens.Length || tokens[equals].Kind != ShaderSyntaxKind.EqualsEqualsToken)
        {
            return;
        }

        int angle = 0;
        List<ShaderSyntaxToken> right = [];

        for (int j = equals + 1; j < tokens.Length && tokens[j].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken) && tokens[j].Text != "where"; j++)
        {
            angle += tokens[j].Kind switch { ShaderSyntaxKind.LessThanToken => 1, ShaderSyntaxKind.GreaterThanToken => -1, ShaderSyntaxKind.GreaterThanGreaterThanToken => -2, _ => 0 };

            if (angle == 0 && tokens[j].Kind == ShaderSyntaxKind.CommaToken)
            {
                break;
            }

            right.Add(tokens[j]);
        }

        if (right.Count == 0)
        {
            return;
        }

        bool conjunction = right.Any(t => t.Kind == ShaderSyntaxKind.AmpersandToken);
        bool isInterface = right[0].Kind == ShaderSyntaxKind.IdentifierToken && kinds.TryGetValue(right[0].Text, out string? kind) && kind == "interface"
                           && (right.Count == 1 || right[1].Kind == ShaderSyntaxKind.LessThanToken);

        if (conjunction || isInterface)
        {
            report(SlangRuleDescriptors.GenericParameterForm, right[0],
                $"== の制約の右に、{(conjunction ? "インターフェイスを & でつないだ型" : $"インターフェイス {right[0].Text}")} は書けません。具体的な型を書くか、: の制約にしてください。");
        }
    }

    private static void CheckParameters(List<Parameter> parameters, Dictionary<string, string> kinds, ExpressionTypeBinder binder, Action<DiagnosticDescriptor, ShaderSyntaxToken, string> report)
    {
        for (int i = 0; i < parameters.Count; i++)
        {
            Parameter parameter = parameters[i];

            // <each T, U> (可変長の並びの後ろの仮引数。E30522)
            if (!parameter.Pack && parameters.Take(i).FirstOrDefault(p => p.Pack) is { } pack)
            {
                report(SlangRuleDescriptors.GenericParameterForm, parameter.Name, $"可変長の並びの仮引数 {pack.Name.Text} の後ろに、仮引数 {parameter.Name.Text} は書けません。可変長の並びは最後に書いてください。");
            }

            // <A = B, B = int> (後ろの仮引数を指す既定の値。E30122)
            HashSet<string> following = [.. parameters.Skip(i + 1).Select(p => p.Name.Text)];

            if (parameter.Default.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken && following.Contains(t.Text)) is { } forwardDefault)
            {
                report(SlangRuleDescriptors.GenericParameterForm, forwardDefault, $"既定の値の中の {forwardDefault.Text} は、後ろで宣言する仮引数です。{forwardDefault.Text} を {parameter.Name.Text} より前に書いてください。");
            }

            if (parameter.Value)
            {
                if (parameter.Constraint.Count == 0)
                {
                    report(SlangRuleDescriptors.GenericParameterForm, parameter.Name, $"値の仮引数 {parameter.Name.Text} には型を書いてください (let {parameter.Name.Text} : int)。");
                }
                else if (parameter.Constraint is [{ Text: "float" or "double" or "half" } floating])
                {
                    report(SlangRuleDescriptors.GenericParameterForm, floating, $"値の仮引数の型に {floating.Text} は使用できません。整数か列挙型か bool にしてください。");
                }

                continue;
            }

            if (parameter.Constraint is [{ Kind: ShaderSyntaxKind.IdentifierToken } single] && DescribeNonInterface(single.Text, kinds, binder) is { } what)
            {
                report(SlangRuleDescriptors.GenericParameterForm, single, what == "組み込みの型"
                    ? $"{single.Text} は制約に書けません。値の仮引数の場合は let {(parameter.Pack ? "each " : string.Empty)}{parameter.Name.Text} : {single.Text} と書いてください。"
                    : $"{single.Text} は{what}なので、制約に書けません。インターフェイスを書いてください。");
                continue;
            }

            // 後ろの仮引数を指す制約 (IFoo<T> の T が後ろの仮引数)
            HashSet<string> later = [.. parameters.Skip(i + 1).Select(p => p.Name.Text)];

            if (parameter.Constraint.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken && later.Contains(t.Text)) is { } forward)
            {
                report(SlangRuleDescriptors.GenericParameterForm, forward, $"制約の中の {forward.Text} は、後ろで宣言する仮引数です。{forward.Text} を {parameter.Name.Text} より前に書いてください。");
            }
        }
    }

    /// <summary>インターフェイスでない型の説明 (組み込みの型・構造体)。インターフェイスか分からなければ <see langword="null"/>。</summary>
    private static string? DescribeNonInterface(string name, Dictionary<string, string> kinds, ExpressionTypeBinder binder)
    {
        if (kinds.TryGetValue(name, out string? kind))
        {
            return kind is "struct" or "class" ? "構造体" : null;
        }

        return binder.TypeSystem.TryDescribeNumeric(name, out _) || name == "bool" ? "組み込みの型" : null;
    }

    /// <summary><c>&lt;…&gt;</c> の仮引数を読む。仮引数の並びでなければ <see langword="null"/>。</summary>
    private static (List<Parameter> Parameters, int Close)? ReadParameters(ImmutableArray<ShaderSyntaxToken> tokens, int open)
    {
        if (open >= tokens.Length || tokens[open].Kind != ShaderSyntaxKind.LessThanToken)
        {
            return null;
        }

        List<List<ShaderSyntaxToken>> parts = [[]];
        int depth = 0;
        int i = open;

        for (; i < tokens.Length; i++)
        {
            ShaderSyntaxToken token = tokens[i];

            if (token.Kind == ShaderSyntaxKind.LessThanToken && depth++ == 0)
            {
                continue;
            }

            if (token.Kind == ShaderSyntaxKind.GreaterThanToken && --depth == 0)
            {
                break;
            }

            // IFoo<T>> の >> (2 つの閉じ)
            if (token.Kind == ShaderSyntaxKind.GreaterThanGreaterThanToken)
            {
                depth -= 2;

                if (depth <= 0)
                {
                    break;
                }
            }

            if (token.Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.CloseParenToken)
            {
                return null;
            }

            if (token.Kind == ShaderSyntaxKind.CommaToken && depth == 1)
            {
                parts.Add([]);
                continue;
            }

            parts[^1].Add(token);
        }

        List<Parameter> parameters = [];

        foreach (List<ShaderSyntaxToken> part in parts)
        {
            int k = 0;
            bool value = false;
            bool pack = false;

            while (k < part.Count && part[k].Text is "let" or "each")
            {
                value |= part[k].Text == "let";
                pack |= part[k].Text == "each";
                k++;
            }

            if (k >= part.Count || part[k].Kind != ShaderSyntaxKind.IdentifierToken)
            {
                return null;
            }

            List<ShaderSyntaxToken> constraint = [];

            // int N (型を前に書く値の仮引数)
            if (k + 1 < part.Count && part[k + 1].Kind == ShaderSyntaxKind.IdentifierToken)
            {
                value = true;
                constraint.Add(part[k++]);
            }

            ShaderSyntaxToken name = part[k++];
            List<ShaderSyntaxToken> initial = [];

            if (k < part.Count && part[k].Kind == ShaderSyntaxKind.ColonToken)
            {
                for (k++; k < part.Count && part[k].Kind != ShaderSyntaxKind.EqualsToken; k++)
                {
                    constraint.Add(part[k]);
                }
            }

            if (k < part.Count && part[k].Kind == ShaderSyntaxKind.EqualsToken)
            {
                initial.AddRange(part.Skip(k + 1));
            }
            else if (k < part.Count)
            {
                return null;
            }

            parameters.Add(new Parameter(name, value, pack, constraint, k < part.Count, initial));
        }

        return parameters.Count == 0 ? null : (parameters, i + 1);
    }

    /// <summary>
    /// 関数の名前 (index) の前の宣言の中の、エントリポイントの属性 ("shader" か "numthreads"。両方あれば "shader")。無ければ <see langword="null"/>。
    /// 前の宣言の終わり (; { }) まで見る。
    /// </summary>
    private static string? EntryPointAttributeBefore(ImmutableArray<ShaderSyntaxToken> tokens, int index)
    {
        string? found = null;

        for (int i = index - 1; i > 0; i--)
        {
            if (tokens[i].Kind is ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.CloseBraceToken)
            {
                break;
            }

            if (tokens[i].Text is "shader" or "numthreads" && tokens[i - 1].Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                found = found == "shader" ? found : tokens[i].Text;
            }
        }

        return found;
    }

    /// <summary>位置 <paramref name="start"/> から { か ; までに、where NAME : の制約があるか。</summary>
    private static bool HasWhereFor(ImmutableArray<ShaderSyntaxToken> tokens, int start, string name)
    {
        for (int i = start; i + 2 < tokens.Length && tokens[i].Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken); i++)
        {
            if (tokens[i].Text == "where" && tokens[i + 1].Text == name)
            {
                return true;
            }
        }

        return false;
    }

    private static int? Matching(ImmutableArray<ShaderSyntaxToken> tokens, int open)
    {
        int depth = 0;

        for (int i = open; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == ShaderSyntaxKind.OpenParenToken)
            {
                depth++;
            }
            else if (tokens[i].Kind == ShaderSyntaxKind.CloseParenToken && --depth == 0)
            {
                return i;
            }
        }

        return null;
    }
}
