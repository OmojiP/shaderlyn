using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

internal sealed partial class SlangConversionAnalyzer
{
    /// <summary><c>property</c>・<c>__subscript</c>・バッファの要素・ラムダ式・微分した関数・利用者の演算子の検査。</summary>
    private sealed partial class Checker
    {
        private readonly ILookup<string, FunctionDeclarationSyntax> _operators = program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()
            .Where(f => f.Name.StartsWith("operator", StringComparison.Ordinal))
            .ToLookup(f => f.Name["operator".Length..].Trim(), StringComparer.Ordinal);

        /// <summary>ラムダ式で初期化した変数の名前のトークンと、仮引数の型。型を特定できない仮引数は <see langword="null"/>。</summary>
        private readonly Dictionary<ShaderSyntaxToken, string?[]> _lambdas = FindLambdas(program.Tree.PreprocessResult.Tokens);

        private static Dictionary<ShaderSyntaxToken, string?[]> FindLambdas(ImmutableArray<ShaderSyntaxToken> tokens)
        {
            Dictionary<ShaderSyntaxToken, string?[]> lambdas = new(ReferenceEqualityComparer.Instance);

            for (int i = 1; i + 2 < tokens.Length; i++)
            {
                if (tokens[i - 1].Text is not ("let" or "var") || tokens[i + 1].Kind != ShaderSyntaxKind.EqualsToken || tokens[i + 2].Kind != ShaderSyntaxKind.OpenParenToken)
                {
                    continue;
                }

                int close = i + 2;

                for (int depth = 0; close < tokens.Length; close++)
                {
                    depth += tokens[close].Kind switch { ShaderSyntaxKind.OpenParenToken => 1, ShaderSyntaxKind.CloseParenToken => -1, _ => 0 };

                    if (depth == 0)
                    {
                        break;
                    }
                }

                if (close + 2 < tokens.Length && tokens[close + 1].Kind == ShaderSyntaxKind.EqualsToken && tokens[close + 2].Kind == ShaderSyntaxKind.GreaterThanToken)
                {
                    ImmutableArray<ShaderSyntaxToken> parameters = tokens[(i + 3)..close];
                    lambdas[tokens[i]] = parameters.IsEmpty ? [] : [.. SplitArguments(parameters).Select(TypeOfHeader)];
                }
            }

            return lambdas;
        }

        /// <summary>1 つのトークンで書いた型 (<c>int x</c> と <c>x : int</c>)。</summary>
        private static string? TypeOfHeader(ShaderSyntaxToken[] tokens) => tokens switch
        {
            [{ Kind: ShaderSyntaxKind.IdentifierToken }, { Kind: ShaderSyntaxKind.ColonToken }, var type] => type.Text,
            [var type, { Kind: ShaderSyntaxKind.IdentifierToken }] when type.Text is not ("expand" or "each") => type.Text,
            _ => null,
        };

        private static ShaderSyntaxToken[] HeaderOf(IncompleteDeclarationSyntax declaration, string keyword)
            => [.. declaration.Tokens.TakeWhile(t => t.Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken)).SkipWhile(t => t.Text != keyword).Skip(1)];

        /// <summary>構造体が宣言する <c>property</c> の型。</summary>
        private Value? TypeOfProperty(Value structure, string name)
            => DeclarationOf(structure) is { GenericParameterTokens.IsDefaultOrEmpty: true } declaration
               && declaration.Members.OfType<IncompleteDeclarationSyntax>().Select(m => HeaderOf(m, "property")).Where(h => h is [_, _] or [_, _, _] && h.Any(t => t.Text == name)).ToArray() is [var header]
               && (header is [var first, { Kind: ShaderSyntaxKind.ColonToken }, _] ? first.Text == name : header is [_, var last] && last.Text == name)
               && TypeOfHeader(header) is { } type
                ? Classify(type)
                : null;

        /// <summary>構造体が 1 つだけ宣言する <c>__subscript</c> の、仮引数の型と要素の型。</summary>
        private (string?[] Parameters, Value? Element)? SubscriptOf(Value structure)
        {
            if (_extends || DeclarationOf(structure) is not { GenericParameterTokens.IsDefaultOrEmpty: true, BaseType: null } declaration
                || declaration.Members.OfType<IncompleteDeclarationSyntax>().Where(m => m.Tokens.TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBraceToken).Any(t => t.Text == "__subscript")).ToArray() is not [var only]
                || HeaderOf(only, "__subscript") is not [{ Kind: ShaderSyntaxKind.OpenParenToken }, .. var rest])
            {
                return null;
            }

            int close = Array.FindIndex(rest, t => t.Kind == ShaderSyntaxKind.CloseParenToken);
            return close > 0 && !rest[..close].Any(t => t.Kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.EqualsToken)
                ? ([.. SplitArguments([.. rest[..close]]).Select(TypeOfHeader)], rest.Length - close <= 4 ? Classify(rest[^1].Text) : null)
                : null;
        }

        /// <summary>利用者の <c>__subscript</c> に指定した添字の型。</summary>
        private void CheckUserSubscript(ElementAccessExpressionSyntax element, Value target)
        {
            if (SubscriptOf(target) is ([{ } type], _) && Classify(type) is { } to && TypeOf(element.Index) is { } from && IsNotConvertible(from, to))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, element.Index, $"{from.Display} は、{target.Display} の __subscript の仮引数の型 {to.Display} に変換できません。");
            }
        }

        /// <summary>変数の宣言に書いた、1 つの型引数を持つ組み込みの型。</summary>
        private (string Name, string Argument)? BufferOf(ExpressionSyntax expression)
        {
            VariableDeclarationSyntax? declaration = expression is not IdentifierExpressionSyntax identifier ? null
                : _binder.ResolveName(identifier).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax local } }] ? local
                : _binder.ResolveName(identifier).Candidates.IsDefaultOrEmpty && FindOutside(identifier) is { IsArray: false, Parent: VariableDeclarationSyntax outside } ? outside
                : null;
            return declaration is { Type: { IsPointer: false, TemplateArguments: [var argument], NestedTypeTokens.IsDefaultOrEmpty: true } type } && !IsGenericParameter(argument.Text, declaration) ? (type.Name, argument.Text) : null;
        }

        /// <summary><c>AppendStructuredBuffer.Append</c> に渡す要素の型。</summary>
        private void CheckAppended(InvocationExpressionSyntax call)
        {
            if (call is { Target: MemberAccessExpressionSyntax { Name: "Append" } member } && call.ArgumentExpressions.ToArray() is [not InitializerListExpressionSyntax and var argument]
                && BufferOf(member.Target) is ("AppendStructuredBuffer", var element) && Classify(element) is { } to && TypeOf(argument) is { } from && IsNotConvertible(from, to))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, argument, $"{from.Display} は、バッファの要素の型 {to.Display} に変換できません。");
            }
        }

        /// <summary>変数に代入したラムダ式の呼び出し。</summary>
        private void CheckLambdaCall(InvocationExpressionSyntax call)
        {
            if (call.Target is not IdentifierExpressionSyntax identifier
                || _binder.ResolveName(identifier).Candidates is not [{ Declarator: VariableDeclaratorSyntax { NameToken: { } name } }]
                || !_lambdas.TryGetValue(name, out string?[]? parameters))
            {
                return;
            }

            ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

            if (arguments.Length != parameters.Length)
            {
                ReportCount(call, identifier.Name, arguments.Length, $"ラムダ式の仮引数は {parameters.Length} 個です");
                return;
            }

            for (int i = 0; i < arguments.Length; i++)
            {
                if (parameters[i] is { } type && Classify(type) is { } to && TypeOf(arguments[i]) is { } from && IsNotConvertible(from, to))
                {
                    Report(SlangRuleDescriptors.ValueNotConvertible, arguments[i], $"{from.Display} は、ラムダ式の仮引数の型 {to.Display} に変換できません。");
                }
            }
        }

        /// <summary>関数の型 (<c>functype(int) -&gt; float</c> と <c>IFunc&lt;float, int&gt;</c>) の仮引数に渡したラムダ式の、仮引数の数と型。</summary>
        /// <remarks>ラムダ式の仮引数の型は、数値でも暗黙に変換されない。構文木に型の中身が残らないため、トークンの並びから取得する。</remarks>
        private void CheckLambdaArguments(InvocationExpressionSyntax call, FunctionDeclarationSyntax function)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

            if (!function.ParameterList.Any(p => p.DescendantTokens().Any(t => t.Text is "functype" or "IFunc"))
                || SplitAt(function.OpenParen) is not { } parameters || SplitAt(call.OpenParen) is not { } arguments || parameters.Length != arguments.Length)
            {
                return;
            }

            for (int i = 0; i < parameters.Length; i++)
            {
                if (FunctionTypeOf(parameters[i]) is not { } expected || LambdaOf(arguments[i]) is not { } actual)
                {
                    continue;
                }

                if (parameters[i].Any(t => t.Text == "functype") && expected.Length == actual.Length && CapturedBy(call, arguments[i]) is { } captured)
                {
                    if (compilation.IsReportable(captured) && captured.GetLocation() is { } capturedAt)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ValueNotConvertible, capturedAt,
                            $"'{captured.Text}' を取り込むラムダ式は、functype の仮引数に渡せません。仮引数の型を IFunc にしてください。"));
                    }

                    continue;
                }

                bool isMismatch = expected.Length != actual.Length
                    || expected.Zip(actual).Any(p => p is ({ } to, { } from) && to != from && IsNumeric(to) && IsNumeric(from) && Canonical(to) != Canonical(from));

                if (isMismatch && compilation.IsReportable(arguments[i][0]) && arguments[i][0].GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.ValueNotConvertible, location,
                        $"ラムダ式の仮引数の型は、関数の型の仮引数 ({string.Join(", ", expected.Select(e => e ?? "?"))}) と一致させてください。"));
                }
            }

            string Canonical(string name) => program.Tree.Root.TypeAliases.GetValueOrDefault(name, name) is var type && ShapeOf(type) is { } shape ? compilation.TypeSystem.Compose(shape with { BaseName = SlangConformanceModel.Canonical(shape.BaseName) }) ?? type : type;

            ShaderSyntaxToken[][]? SplitAt(ShaderSyntaxToken open)
            {
                int start = tokens.IndexOf(open);
                int depth = 0;

                for (int i = start; i >= 0 && i < tokens.Length; i++)
                {
                    depth += tokens[i].Kind switch { ShaderSyntaxKind.OpenParenToken => 1, ShaderSyntaxKind.CloseParenToken => -1, _ => 0 };

                    if (depth == 0)
                    {
                        return i == start + 1 ? [] : SplitTopLevel(tokens[(start + 1)..i]);
                    }
                }

                return null;
            }

            // -> と => の > は、括弧として数えない。
            static ShaderSyntaxToken[][] SplitTopLevel(ImmutableArray<ShaderSyntaxToken> tokens)
            {
                List<List<ShaderSyntaxToken>> parts = [[]];
                int depth = 0;

                for (int i = 0; i < tokens.Length; i++)
                {
                    bool isArrow = i > 0 && tokens[i].Kind == ShaderSyntaxKind.GreaterThanToken && tokens[i - 1].Kind is ShaderSyntaxKind.MinusToken or ShaderSyntaxKind.EqualsToken;
                    depth += isArrow ? 0 : tokens[i].Text switch { "(" or "[" or "{" or "<" => 1, ")" or "]" or "}" or ">" => -1, ">>" => -2, _ => 0 };

                    if (depth == 0 && tokens[i].Kind == ShaderSyntaxKind.CommaToken)
                    {
                        parts.Add([]);
                    }
                    else
                    {
                        parts[^1].Add(tokens[i]);
                    }
                }

                return [.. parts.Select(p => p.ToArray())];
            }

            static string?[]? FunctionTypeOf(ShaderSyntaxToken[] parameter)
            {
                int at = Array.FindIndex(parameter, t => t.Text is "functype" or "IFunc");

                if (at < 0 || at + 2 >= parameter.Length || parameter.Any(t => t.Text is "expand" or "each"))
                {
                    return null;
                }

                (string open, string close) = parameter[at].Text == "functype" ? ("(", ")") : ("<", ">");
                int end = Array.FindIndex(parameter, at, t => t.Text == close);

                if (parameter[at + 1].Text != open || end < 0 || parameter[(at + 2)..end].Any(t => t.Kind is not (ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.CommaToken)))
                {
                    return null;
                }

                string?[] types = end == at + 2 ? [] : [.. SplitTopLevel([.. parameter[(at + 2)..end]]).Select(p => p is [var only] ? only.Text : null)];
                // IFunc の最初の型引数は、戻り値の型。
                return parameter[at].Text == "IFunc" ? types[1..] : types;
            }

            static string?[]? LambdaOf(ShaderSyntaxToken[] argument)
            {
                int end = Array.FindIndex(argument, t => t.Kind == ShaderSyntaxKind.CloseParenToken);

                return argument is [{ Kind: ShaderSyntaxKind.OpenParenToken }, ..] && end + 2 < argument.Length && argument[end + 1].Kind == ShaderSyntaxKind.EqualsToken && argument[end + 2].Kind == ShaderSyntaxKind.GreaterThanToken
                       && !argument[1..end].Any(t => t.Kind == ShaderSyntaxKind.OpenParenToken || t.Text is "expand" or "each")
                    ? end == 1 ? [] : [.. SplitTopLevel([.. argument[1..end]]).Select(TypeOfHeader)]
                    : null;
            }
        }

        /// <summary>ラムダ式が取り込む、関数の局所変数・仮引数と、構造体のフィールド。</summary>
        private static ShaderSyntaxToken? CapturedBy(InvocationExpressionSyntax call, ShaderSyntaxToken[] lambda)
        {
            if (call.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is not { Body: { } body } function)
            {
                return null;
            }

            HashSet<Shaderlyn.Core.Syntax.SyntaxNode> scopes = [.. call.Ancestors()];
            HashSet<string> outer =
            [
                .. function.ParameterList.Select(p => p.Name),
                .. body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Where(v => v.Ancestors().FirstOrDefault(a => a is StatementSyntax and not LocalDeclarationStatementSyntax) is { } scope && scopes.Contains(scope)).Select(v => v.Name),
                .. function.Parent is StructDeclarationSyntax structure ? structure.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables).Select(v => v.Name) : [],
            ];

            // ラムダ式の仮引数と、本体で宣言した名前。
            for (int i = 1; i + 1 < lambda.Length; i++)
            {
                if (lambda[i].Kind == ShaderSyntaxKind.IdentifierToken
                    && (lambda[i - 1].Kind is ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.GreaterThanToken && lambda[i - 1].Text != "return" && lambda[i - 2].Kind != ShaderSyntaxKind.EqualsToken
                        || lambda[i + 1].Kind == ShaderSyntaxKind.ColonToken))
                {
                    outer.Remove(lambda[i].Text);
                }
            }

            int start = Array.FindIndex(lambda, t => t.Kind == ShaderSyntaxKind.CloseParenToken) + 3;
            return lambda.Skip(start).Where((t, k) => t.Kind == ShaderSyntaxKind.IdentifierToken && outer.Contains(t.Text)
                && lambda[start + k - 1].Kind is not (ShaderSyntaxKind.DotToken or ShaderSyntaxKind.ColonColonToken)).FirstOrDefault();
        }

        /// <summary>微分した関数の呼び出し (<c>fwd_diff(f)(…)</c> と <c>bwd_diff(f)(…)</c>) の引数の数と、微分の対の代わりに渡した数値。</summary>
        private void CheckDerivativeCall(InvocationExpressionSyntax call)
        {
            if (call.Target is not InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var kind } } derivative
                || kind is not ("fwd_diff" or "bwd_diff" or "__fwd_diff" or "__bwd_diff")
                || derivative.ArgumentExpressions.ToArray() is not [IdentifierExpressionSyntax { Name: var name }]
                || compilation.MayLackOverloadsOf(name, call) || compilation.TypeSystem.IsKnownFunction(name, program.Tree) || _binder.CallsNonGlobalFunction(call, name)
                || compilation.GetFunctionDeclarations(name, program) is not [{ GenericParameterTokens.IsDefaultOrEmpty: true, Parent: CompilationUnitSyntax } function])
            {
                return;
            }

            ParameterSyntax[] parameters = [.. function.ParameterList];

            // 書き込む仮引数と no_diff の仮引数は、引数の並びが変わる。float とそのベクトル以外の型は、対にならない場合がある。
            if (parameters.Any(p => p.IsArray || p.DefaultValue is not null || p.ModifierTokens.Any(t => t.Text != "in") || !IsFloat(p.Type)) || !IsFloat(function.ReturnType) || function.ReturnType.ModifierTokens.Length > 0)
            {
                return;
            }

            bool isForward = kind.EndsWith("fwd_diff", StringComparison.Ordinal);
            ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];
            int count = parameters.Length + (isForward ? 0 : 1);

            if (arguments.Any(a => a.DescendantTokens().Any(t => t.Text is "expand" or "each")))
            {
                return;
            }

            if (arguments.Length != count)
            {
                ReportCount(call, $"{kind}({name})", arguments.Length, $"引数は {count} 個必要です");
            }
            else if (arguments.Take(parameters.Length).FirstOrDefault(a => TypeOf(a) is { Kind: Kind.Numeric }) is { } plain)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, plain, $"{TypeOf(plain)?.Display} は微分の対 (DifferentialPair) に変換できません。diffPair(値, 微分の値) で作成してください。");
            }

            bool IsFloat(TypeSyntax type) => !type.IsPointer && type.ArrayRanks.IsDefaultOrEmpty && ShapeOf(type.Name) is { BaseName: "float" };
        }

        private void ReportCount(InvocationExpressionSyntax call, string name, int count, string expected)
        {
            if (compilation.IsReportable(call) && call.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ArgumentCountMismatch, location, name, count, expected, string.Empty));
            }
        }

        /// <summary>利用者が定義したどの演算子も受け付けない、構造体の値の演算。</summary>
        /// <remarks>演算子を定義していない場合は、<see cref="SlangOperatorAnalyzer"/> が報告する。</remarks>
        private void CheckUserOperator(ExpressionSyntax expression, ShaderSyntaxToken symbol, ExpressionSyntax leftOperand, ExpressionSyntax rightOperand)
        {
            bool isCompound = expression is AssignmentExpressionSyntax;

            if (_extends || (!_operators.Contains(symbol.Text) && !(isCompound && _operators.Contains(symbol.Text.TrimEnd('=')))) || (isCompound && _operators.Contains(symbol.Text))
                || (TypeOf(leftOperand), TypeOf(rightOperand)) is not (({ } left, { } right))
                || !(IsPlain(left) || IsPlain(right)))
            {
                return;
            }

            // a += b は operator+ を使用しない。
            bool accepts = !isCompound && _operators[symbol.Text].Any(f => f.ParameterList.ToArray() is not [var first, var second]
                ? f.ParameterList.Any(p => p.ModifierTokens.Any(t => t.Text is "expand" or "each")) || f.Parent is not CompilationUnitSyntax
                : f.Parent is not CompilationUnitSyntax || !f.GenericParameterTokens.IsDefaultOrEmpty || (MayAccept(first, left) && MayAccept(second, right)));

            if (!accepts && compilation.IsReportable(symbol) && symbol.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, location,
                    isCompound ? $"演算子 '{symbol.Text}' は {left.Display} と {right.Display} に使用できません。operator{symbol.Text} を定義するか、a = a {symbol.Text.TrimEnd('=')} b と書いてください。"
                        : $"{left.Display} と {right.Display} を受け取る operator{symbol.Text} が存在しません。"));
            }

            bool IsPlain(Value value) => value.Kind == Kind.Structure && IsKnown(value) && DeclarationOf(value) is { BaseType: null };

            bool MayAccept(ParameterSyntax parameter, Value value) => Declared(parameter.Type, parameter.AllArrayRanks, parameter) is not { } to || !IsNotConvertible(value, to);
        }

        /// <summary>利用者が定義した演算子の結果の型。1 つに特定できない場合は <see langword="null"/>。</summary>
        private Value? TypeOfOperation(BinaryExpressionSyntax binary)
            => _operators.Contains(binary.OperatorToken.Text) && (TypeOf(binary.Left), TypeOf(binary.Right)) is ({ } left, { } right) && (left.Kind == Kind.Structure || right.Kind == Kind.Structure)
               && _operators[binary.OperatorToken.Text].Where(f => f.ParameterList.ToArray() is [var first, var second]
                   && Declared(first.Type, first.AllArrayRanks, first) == left && Declared(second.Type, second.AllArrayRanks, second) == right).ToArray() is [{ GenericParameterTokens.IsDefaultOrEmpty: true } function]
                ? Declared(function.ReturnType, function.ReturnType.ArrayRanks, function)
                : null;

        /// <summary>組み込みの型 (<c>Optional</c>・<c>Tuple</c>・<c>DifferentialPair</c>) に存在しないメンバー。</summary>
        private void CheckBuiltInMember(MemberAccessExpressionSyntax member)
        {
            VariableDeclaratorSyntax? variable = null;
            TypeSyntax? type = null;

            if (_extends || compilation.UnanalyzedIdentifiers.Contains(member.Name))
            {
                return;
            }

            if (member.Target is IdentifierExpressionSyntax identifier
                && _binder.ResolveName(identifier).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Type: var declared } } only }])
            {
                (variable, type) = (only, declared);
            }
            else if (member.Target is InvocationExpressionSyntax { HasTypeArguments: false, Target: IdentifierExpressionSyntax { Name: var called } } call
                     && !_binder.CallsNonGlobalFunction(call, called) && !compilation.MayLackOverloadsOf(called, call)
                     && compilation.GetFunctionDeclarations(called, program) is [{ GenericParameterTokens.IsDefaultOrEmpty: true } function])
            {
                type = function.ReturnType;
            }

            // let t = makeTuple(…) と makeTuple(…)._0。
            if ((type is null ? member.Target : type.Name is "var" or "let" ? variable?.Initializer : null) is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "makeTuple" } } tuple
                && !compilation.AllDeclaredNames.Contains("makeTuple") && !tuple.DescendantTokens().Any(t => t.Text is "expand" or "each")
                && member.Name is ['_', _, ..] && int.TryParse(member.Name.AsSpan(1), out int element) && tuple.ArgumentExpressions.Count() is var elements && element >= elements && member.Name.Length < 6)
            {
                if (compilation.IsReportable(member) && member.NameToken.GetLocation() is { } place)
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, place, "Tuple", $"メンバー '{member.Name}' ", $"要素は {elements} 個なので、_0 から _{elements - 1} を使用できます。"));
                }

                return;
            }

            if (type is not { IsPointer: false, ArrayRanks.IsEmpty: true } || !type.NestedTypeTokens.IsDefaultOrEmpty)
            {
                return;
            }

            string? advice = type.Name switch
            {
                "Optional" when member.Name is not ("hasValue" or "value") => "hasValue と value を使用できます。",
                "Tuple" when member.Name.Length is > 0 and <= 4 && member.Name.All("xyzwrgba".Contains) => "要素は _0・_1 のように指定してください。",
                "Tuple" when !type.TemplateArguments.IsDefaultOrEmpty && !type.TemplateArguments.Any(t => t.Text is "expand" or "each")
                             && member.Name.Length is > 1 and < 6 && member.Name[0] == '_' && int.TryParse(member.Name.AsSpan(1), out int position) && position >= SplitArguments(type.TemplateArguments).Length
                    => $"要素は {SplitArguments(type.TemplateArguments).Length} 個なので、_0 から _{SplitArguments(type.TemplateArguments).Length - 1} を使用できます。",
                "var" or "let" when variable?.Initializer is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "diffPair" } }
                                    && !compilation.AllDeclaredNames.Contains("diffPair") && member.Name is not ("p" or "d" or "v" or "getPrimal" or "getDifferential") && !member.Name.StartsWith('_')
                    => "p と d (v) を使用できます。",
                _ => null,
            };

            if (advice is not null && compilation.IsReportable(member) && member.NameToken.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, location, type.Name is "var" or "let" ? "DifferentialPair" : type.Name, $"メンバー '{member.Name}' ", advice));
            }
        }

        /// <summary>数値の型だけを対象とする <c>extension</c> の関数と、対象の型の名前。</summary>
        private readonly Dictionary<FunctionDeclarationSyntax, string> _extensionFunctions = new(ReferenceEqualityComparer.Instance);

        /// <summary><c>extension</c> が宣言する名前と、対象の型の名前。1 つのトークンで書いた数値の型でない場合は <see langword="null"/>。</summary>
        private ILookup<string, string?>? _extensionNames;

        private ILookup<string, string?> ExtensionNames => _extensionNames ??= program.Tree.Root.DescendantNodesAndSelf().OfType<IncompleteDeclarationSyntax>()
            .Where(d => d.Tokens is [{ Text: "extension" or "__extension" }, ..])
            .SelectMany(d =>
            {
                string? target = d.Tokens is [_, var type, { Kind: ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.ColonToken }, ..] && IsNumeric(type.Text) ? type.Text : null;

                foreach (FunctionDeclarationSyntax function in d.BodyMembers.OfType<FunctionDeclarationSyntax>().Where(_ => target is not null))
                {
                    _extensionFunctions[function] = target!;
                }

                return SlangOpenTypes.OutsideFunctionBodies(d).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => (t.Text, target)).Distinct();
            })
            .ToLookup(p => p.Text, p => p.target, StringComparer.Ordinal);

        private bool? _importsStandardModule;

        private bool ImportsStandardModule => _importsStandardModule ??= SlangLibraryCallAnalyzer.ImportsStandardModule(program.Tree.PreprocessResult.Tokens);

        /// <summary>数値の値 (<c>x.f()</c>) と型の名前 (<c>float.f</c>) に存在しないメンバーと、<c>extension</c> で追加したメソッドの引数。</summary>
        private void CheckNumericMember(MemberAccessExpressionSyntax member)
        {
            string name = member.Name;
            InvocationExpressionSyntax? call = member.Parent is InvocationExpressionSyntax parent && ReferenceEquals(parent.Target, member) ? parent : null;
            bool isType = member.Target is IdentifierExpressionSyntax { Name: var typeName } identifier && IsNumeric(typeName) && _binder.ResolveName(identifier).Candidates.IsDefaultOrEmpty;

            // 値のメンバーの参照は、共通の CF0312 が報告する。
            if (member.NameToken.IsMissing || (call is null && !isType) || (!isType && (name.All("xyzwrgba".Contains) || name[0] == '_'))
                || (isType ? new Value(Kind.Numeric, ((IdentifierExpressionSyntax)member.Target).Name) : TypeOf(member.Target)) is not { Kind: Kind.Numeric } value
                || ShapeOf(value.Name) is not { } shape)
            {
                return;
            }

            string?[] targets = [.. ExtensionNames[name]];

            // slang.functional は、数値に map・generate を追加する。
            if (ImportsStandardModule || targets.Contains(null) || (targets.Length == 0 && compilation.UnanalyzedIdentifiers.Contains(name)) || (call is not null && compilation.MayLackOverloadsOf(name, call))
                || !SlangFunctionSignatures.FindMember(shape.Kind switch { ShaderNumericKind.Vector => "$vector", ShaderNumericKind.Matrix => "$matrix", _ => "$scalar" }, name).IsDefault)
            {
                return;
            }

            if (!targets.Contains(value.Name))
            {
                if (compilation.IsReportable(member) && member.NameToken.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, location, value.Name, $"メンバー '{name}' ",
                        targets.Length > 0 ? $"extension の対象は {string.Join("・", targets.Order(StringComparer.Ordinal))} です。" : string.Empty));
                }

                return;
            }

            if (call is { HasTypeArguments: false } && _extensionFunctions.Where(f => f.Value == value.Name && f.Key.Name == name).Select(f => f.Key).ToArray() is [{ GenericParameterTokens.IsDefaultOrEmpty: true } method]
                && targets.Length == 1 && !method.ParameterList.Any(p => p.ModifierTokens.Any(t => t.Text is "expand" or "each")))
            {
                int count = call.ArgumentExpressions.Count();
                int total = method.ParameterList.Count();

                if (count > total || count < method.ParameterList.Count(p => p.DefaultValue is null))
                {
                    ReportCount(call, $"{value.Name}.{name}", count, $"引数は {total} 個必要です");
                    return;
                }

                foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in method.ParameterList.Zip(call.ArgumentExpressions))
                {
                    if (!parameter.ModifierTokens.Any(t => t.Text is "out" or "inout") && Declared(parameter.Type, parameter.AllArrayRanks, parameter) is { } to && TypeOf(argument) is { } from && IsNotConvertible(from, to))
                    {
                        Report(SlangRuleDescriptors.ValueNotConvertible, argument, $"{from.Display} は、仮引数 '{parameter.Name}' の型 {to.Display} に変換できません。");
                    }
                }
            }
        }

        /// <summary>結果が列挙型になる、列挙型の値どうしのビット演算・反転・選択の、列挙型の名前。変数と列挙子だけの式は HL0347 の共通の検査が報告する。</summary>
        private string? EnumResultOf(ExpressionSyntax expression)
        {
            if (_declaresOperators || _declaresConversions)
            {
                return null;
            }

            return expression switch
            {
                ParenthesizedExpressionSyntax parenthesized => EnumResultOf(parenthesized.Expression),
                BinaryExpressionSyntax { OperatorToken.Text: "&" or "|" or "^" } binary when EnumOf(binary.Left) is { } left && EnumOf(binary.Right) == left => left,
                PrefixUnaryExpressionSyntax { OperatorToken.Text: "~" or "!" } complement => EnumOf(complement.Operand),
                ConditionalExpressionSyntax conditional when EnumOf(conditional.WhenTrue) is { } whenTrue && EnumOf(conditional.WhenFalse) == whenTrue => whenTrue,
                InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "select" } } select when compilation.GetFunctionDeclarations("select").IsEmpty
                    && select.ArgumentExpressions.ToArray() is [_, var first, var second] && EnumOf(first) is { } chosen && EnumOf(second) == chosen => chosen,
                _ => null,
            };

            string? EnumOf(ExpressionSyntax operand) => EnumResultOf(operand) ?? (TypeOf(operand) is { Kind: Kind.Enumeration } value ? value.Name : null);
        }

        /// <summary>列挙型の値は、基の型 (書かない場合は <c>int</c>) と同じ成分の型と、<c>bool</c> に暗黙に変換される。</summary>
        private bool AcceptsEnum(string type, string enumeration)
        {
            EnumDeclarationSyntax[] declarations = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<EnumDeclarationSyntax>().Where(e => e.NameToken?.Text == enumeration)];
            return declarations is not [var declaration] || ShapeOf(type) is not { } shape || shape.BaseName == "bool"
                || (declaration.BaseTypeTokens.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken)?.Text ?? "int") is var underlying
                   && (ShapeOf(underlying) is not { } known || known.BaseName == shape.BaseName);
        }

        /// <summary>1 つのインターフェイスを制約とするジェネリックの型の値の、宣言が存在しないメンバーと、メソッドの引数の数。</summary>
        private void CheckInterfaceMember(MemberAccessExpressionSyntax member)
        {
            if (_extends || _usesWhere || compilation.UnanalyzedIdentifiers.Contains(member.Name) || member.NameToken.IsMissing
                || TypeOf(member.Target) is not { Kind: Kind.Generic } value
                || GenericParameterOf(value.Name, member) is not [_, { Kind: ShaderSyntaxKind.ColonToken }, var constraint]
                || _structures[constraint.Text].ToArray() is not [{ Keyword.Text: "interface", BaseType: null, ColonToken: null } declared])
            {
                return;
            }

            InvocationExpressionSyntax? call = member.Parent is InvocationExpressionSyntax parent && ReferenceEquals(parent.Target, member) ? parent : null;

            if (call is null)
            {
                // 宣言が存在しないメソッドの呼び出しとスウィズルは、ほかの検査が報告する。
                if (!(member.Name.Length <= 4 && member.Name.All("xyzwrgba".Contains)) && !declared.DescendantTokens().Any(t => t.Text == member.Name)
                    && compilation.IsReportable(member) && member.NameToken.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, location, value.Name, $"メンバー '{member.Name}' ", $"インターフェイス {declared.Name} が宣言したメンバーだけを使用できます。"));
                }

                return;
            }

            if (!call.HasTypeArguments && declared.Members.All(m => m is not IncompleteDeclarationSyntax incomplete || !incomplete.Tokens.Any(t => t.Text == member.Name))
                && declared.Members.OfType<FunctionDeclarationSyntax>().Where(f => f.Name == member.Name).ToArray() is [{ GenericParameterTokens.IsDefaultOrEmpty: true } method]
                && !method.ParameterList.Any(p => p.ModifierTokens.Any(t => t.Text is "expand" or "each")))
            {
                int count = call.ArgumentExpressions.Count();
                int total = method.ParameterList.Count();

                if (count > total || count < method.ParameterList.Count(p => p.DefaultValue is null))
                {
                    ReportCount(call, $"{declared.Name}.{member.Name}", count, $"引数は {total} 個必要です");
                }
            }
        }

        /// <summary>関数が返した値への代入 (<c>f(x) = 1</c>)。</summary>
        private void CheckResultWrite(AssignmentExpressionSyntax assignment)
        {
            if (assignment.Left is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var name }, HasTypeArguments: false } call
                && !compilation.MayLackOverloadsOf(name, call) && !_binder.CallsNonGlobalFunction(call, name)
                && compilation.GetFunctionDeclarations(name, program) is var functions
                && (functions.IsDefaultOrEmpty ? !SlangFunctionSignatures.Find(name).IsDefaultOrEmpty && !name.StartsWith("__", StringComparison.Ordinal) : functions.All(f => f.Parent is CompilationUnitSyntax && !f.DescendantTokens().TakeWhile(t => t != f.NameToken).Any(t => t.Text is "ref" or "__ref" or "Ref" or "Ptr")))
                && compilation.IsReportable(assignment.OperatorToken) && assignment.OperatorToken.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.NotWritable, location, $"関数 '{name}' が返した値には代入できません。"));
            }
        }
    }
}
