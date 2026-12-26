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
            if (member.Target is not IdentifierExpressionSyntax identifier || _extends || compilation.UnanalyzedIdentifiers.Contains(member.Name)
                || _binder.ResolveName(identifier).Candidates is not [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Type: { IsPointer: false } type } } variable }]
                || !type.NestedTypeTokens.IsDefaultOrEmpty)
            {
                return;
            }

            string? advice = type.Name switch
            {
                "Optional" when member.Name is not ("hasValue" or "value") => "hasValue と value を使用できます。",
                "Tuple" when !type.TemplateArguments.IsDefaultOrEmpty && !type.TemplateArguments.Any(t => t.Text is "expand" or "each")
                             && member.Name.Length is > 1 and < 6 && member.Name[0] == '_' && int.TryParse(member.Name.AsSpan(1), out int position) && position >= SplitArguments(type.TemplateArguments).Length
                    => $"要素は {SplitArguments(type.TemplateArguments).Length} 個なので、_0 から _{SplitArguments(type.TemplateArguments).Length - 1} を使用できます。",
                "var" or "let" when variable.Initializer is InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "diffPair" } }
                                    && !compilation.AllDeclaredNames.Contains("diffPair") && member.Name is not ("p" or "d" or "v" or "getPrimal" or "getDifferential") && !member.Name.StartsWith('_')
                    => "p と d (v) を使用できます。",
                _ => null,
            };

            if (advice is not null && compilation.IsReportable(member) && member.NameToken.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, location, type.Name is "var" or "let" ? "DifferentialPair" : type.Name, $"メンバー '{member.Name}' ", advice));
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
