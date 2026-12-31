using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

internal sealed partial class SlangConversionAnalyzer
{
    /// <summary>四則演算と符号の反転を宣言する、標準のインターフェイス。</summary>
    private static readonly string[] Arithmetic =
        ["IArithmetic", "IInteger", "IFloat", "__BuiltinFloatingPointType", "__BuiltinArithmeticType", "__BuiltinIntegerType", "__BuiltinSignedArithmeticType"];

    private static readonly string[] Logical = ["ILogical", "IInteger", "__BuiltinIntegerType", "__BuiltinLogicalType"];
    private static readonly string[] Ordered = [.. Arithmetic, "IComparable", "ILogical", "__BuiltinLogicalType"];
    private static readonly string[] Equatable = [.. Ordered, "__BuiltinType"];

    /// <summary>数値から作成できる、標準のインターフェイス。</summary>
    private static readonly string[] FromNumber = [.. Arithmetic, "ILogical", "__BuiltinLogicalType"];

    /// <summary>組み込みの数値の型だけが適合する制約。</summary>
    private static readonly string[] BuiltInNumber = ["__BuiltinFloatingPointType", "__BuiltinArithmeticType", "__BuiltinIntegerType", "__BuiltinSignedArithmeticType"];
    private static readonly string[] BuiltInLogical = ["__BuiltinIntegerType", "__BuiltinLogicalType"];
    private static readonly string[] BuiltInInteger = ["__BuiltinIntegerType"];
    private static readonly string[] BuiltInFloating = ["__BuiltinFloatingPointType"];

    private static readonly ImmutableHashSet<string> KnownConstraints = [.. Equatable, "IDefaultInitializable", "IRangedValue", "IDifferentiable"];

    private static readonly ImmutableHashSet<string> FloatingFunctions =
    [
        "sin", "cos", "tan", "sqrt", "rsqrt", "pow", "exp", "exp2", "log", "log2", "floor", "ceil", "frac", "round", "sign", "saturate", "lerp", "step", "smoothstep", "fmod", "dot", "length",
        "normalize", "isnan", "ddx", "trunc", "degrees", "radians", "rcp",
    ];

    private sealed partial class Checker
    {
        private readonly Dictionary<(ShaderSyntaxNode Owner, string Name), string[]?> _constraints = [];
        private Dictionary<ShaderSyntaxToken, int>? _positions;

        private SlangConformanceModel Conformance => _conformance ??= SlangConformanceModel.Build(program.Tree.PreprocessResult.Tokens, compilation.TypeSystem.ForTree(program.Tree));

        /// <summary>制約のインターフェイスが宣言しない、ジェネリックの型の値の演算・作成・組み込み関数の呼び出し。</summary>
        /// <remarks>slangc 2026.19 で、標準のインターフェイスと演算子・関数の組を確認した。</remarks>
        private void CheckConstrained(ExpressionSyntax expression)
        {
            if (_declaresConversions || _extends)
            {
                return;
            }

            switch (expression)
            {
                case BinaryExpressionSyntax { OperatorToken: var symbol } binary when RequiredBy(symbol.Text) is { } required && SameGeneric(binary.Left, binary.Right) is { } type:
                    CheckOperator(expression, symbol, type, required);
                    break;

                case BinaryExpressionSyntax { OperatorToken: var symbol } vector when RequiredBy(symbol.Text) is { } required && (VectorElementOf(vector.Left) ?? VectorElementOf(vector.Right)) is { } type:
                    CheckVectorOperator(expression, symbol, type, required);
                    break;

                case AssignmentExpressionSyntax { OperatorToken: { Kind: not ShaderSyntaxKind.EqualsToken } symbol } written when VectorElementOf(written.Left) is { } type:
                    CheckVectorOperator(expression, symbol, type, RequiredByWrite(symbol.Text));
                    break;

                case PrefixUnaryExpressionSyntax { OperatorToken: { Text: "-" or "~" or "!" } symbol } unary when VectorElementOf(unary.Operand) is { } type:
                    CheckVectorOperator(expression, symbol, type, symbol.Text == "-" ? Arithmetic : Logical);
                    break;

                case AssignmentExpressionSyntax { OperatorToken: { Kind: not ShaderSyntaxKind.EqualsToken } symbol } compound when SameGeneric(compound.Left, compound.Right) is { } type:
                    CheckOperator(expression, symbol, type, RequiredByWrite(symbol.Text));
                    break;

                case PrefixUnaryExpressionSyntax { OperatorToken: { Text: "-" or "~" or "!" } symbol } unary when GenericOf(unary.Operand) is { } type:
                    CheckOperator(expression, symbol, type, symbol.Text == "-" ? Arithmetic : Logical);
                    break;

                case PrefixUnaryExpressionSyntax { OperatorToken: { Text: "++" or "--" } symbol } prefix when GenericOf(prefix.Operand) is { } type:
                    CheckOperator(expression, symbol, type, BuiltInNumber);
                    break;

                case PostfixUnaryExpressionSyntax { OperatorToken: { Text: "++" or "--" } symbol } postfix when GenericOf(postfix.Operand) is { } type:
                    CheckOperator(expression, symbol, type, BuiltInNumber);
                    break;

                case CastExpressionSyntax { Type: { IsPointer: false, ArrayRanks.IsDefaultOrEmpty: true } target } cast when IsTypeParameter(target.Name, cast):
                    CheckCreated(cast, target.Name, [cast.Operand]);
                    break;

                case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax called, HasTypeArguments: false } call when IsTypeParameter(called.Name, call):
                    CheckCreated(call, called.Name, [.. call.ArgumentExpressions]);
                    break;

                case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax function, HasTypeArguments: false } call:
                    CheckBuiltInCall(call, function);
                    break;

                case MemberAccessExpressionSyntax member:
                    CheckConstrainedMember(member);
                    break;
            }
        }

        private static string[]? RequiredBy(string symbol) => symbol switch
        {
            "+" or "-" or "*" or "/" or "%" => Arithmetic,
            "&" or "|" or "&&" or "||" => Logical,
            "<" or ">" or "<=" or ">=" => Ordered,
            "==" or "!=" => Equatable,
            "<<" or ">>" => BuiltInInteger,
            _ => null,
        };

        private static string[] RequiredByWrite(string symbol) => symbol switch
        {
            "&=" or "|=" or "^=" => BuiltInLogical,
            "<<=" or ">>=" => BuiltInInteger,
            _ => BuiltInNumber,
        };

        /// <summary>式の型になる、型の仮引数の名前。<c>T[N]</c> と <c>vector&lt;T, N&gt;</c> の要素を含む。</summary>
        private string? GenericOf(ExpressionSyntax expression) => expression switch
        {
            ParenthesizedExpressionSyntax parenthesized => GenericOf(parenthesized.Expression),
            ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax target } => ElementOf(target, true),
            MemberAccessExpressionSyntax { Name: "x" or "y" or "z" or "w", Target: IdentifierExpressionSyntax target } when ElementOf(target, false) is { } element => element,
            _ => TypeOf(expression) is { Kind: Kind.Generic } value ? value.Name : null,
        };

        /// <summary><c>vector&lt;T, N&gt;</c> の値の、要素の型の仮引数。</summary>
        private string? VectorElementOf(ExpressionSyntax expression) => expression switch
        {
            ParenthesizedExpressionSyntax parenthesized => VectorElementOf(parenthesized.Expression),
            IdentifierExpressionSyntax name => ElementOf(name, false),
            MemberAccessExpressionSyntax { Name: { Length: > 1 and <= 4 } swizzle, Target: IdentifierExpressionSyntax target } when swizzle.All("xyzw".Contains) => ElementOf(target, false),
            _ => null,
        };

        private string? ElementOf(IdentifierExpressionSyntax name, bool allowsArray)
        {
            if (_binder.ResolveName(name).Candidates is not [{ Declarator: { } declarator }])
            {
                return null;
            }

            (TypeSyntax? type, ImmutableArray<ShaderSyntaxToken> ranks) = declarator switch
            {
                ParameterSyntax parameter => (parameter.Type, parameter.AllArrayRanks),
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable => (declaration.Type, variable.AllArrayRanks),
                _ => (null, default),
            };

            if (type is null || type.IsPointer || !type.NestedTypeTokens.IsDefaultOrEmpty || !type.QualifierTokens.IsDefaultOrEmpty)
            {
                return null;
            }

            string? element = type.NameToken.Text == "vector" && ranks.IsDefaultOrEmpty && type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } first, { Kind: ShaderSyntaxKind.CommaToken }, _] ? first.Text
                : allowsArray && type.TemplateArguments.IsDefaultOrEmpty && !ranks.IsDefaultOrEmpty && ArraySizeAnalyzer.Split(ranks).Length == 1 ? type.NameToken.Text
                : null;
            return element is not null && IsTypeParameter(element, name) ? element : null;
        }

        /// <summary>ベクトルの演算子は、組み込みの数値の型を要素とする場合だけ使用できる。</summary>
        private void CheckVectorOperator(ExpressionSyntax site, ShaderSyntaxToken symbol, string type, string[] required)
        {
            if (_declaresOperators || Lacking(site, type, required == Logical || required == BuiltInLogical ? BuiltInLogical : required == BuiltInInteger ? BuiltInInteger : BuiltInNumber) is not { } constraint
                || !compilation.IsReportable(symbol) || symbol.GetLocation() is not { } location)
            {
                return;
            }

            context.ReportDiagnostic(Core.Diagnostics.Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, location,
                $"{constraint}ジェネリックの型 {type} を要素とするベクトルに、{symbol.Text} は使用できません。{type} の制約を __BuiltinFloatingPointType などにするか、成分ごとに計算してください。"));
        }

        private string? SameGeneric(ExpressionSyntax left, ExpressionSyntax right) => GenericOf(left) is { } type && GenericOf(right) == type ? type : null;

        private void CheckOperator(ExpressionSyntax site, ShaderSyntaxToken symbol, string type, string[] required)
        {
            if (_declaresOperators || Lacking(site, type, required) is not { } constraint || !compilation.IsReportable(symbol) || symbol.GetLocation() is not { } location)
            {
                return;
            }

            bool isWrite = required == BuiltInNumber || required == BuiltInLogical;
            string advice = isWrite && Lacking(site, type, required == BuiltInNumber ? Arithmetic : Logical) is null
                ? "x = x + y のように、演算の結果を代入してください。"
                : $"{type} に {(required[0] == "IArithmetic" && required.Contains("IComparable") ? "IComparable" : isWrite ? "__BuiltinArithmeticType" : required[0])} などの制約を付けてください。";
            context.ReportDiagnostic(Core.Diagnostics.Diagnostic.Create(SlangRuleDescriptors.WrongOperandTypes, location, $"{constraint}ジェネリックの型 {type} の値に、{symbol.Text} は使用できません。{advice}"));
        }

        private void CheckCreated(ExpressionSyntax site, string type, ExpressionSyntax[] arguments)
        {
            if (ConstraintsOf(type, site) is not { } constraints || constraints.Any(c => Interfaces(c).Any(i => i.Members.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == "__init"))))
            {
                return;
            }

            if (arguments.Length == 0)
            {
                if (Includes(constraints, FromNumber) && !Satisfies(constraints, ["IDefaultInitializable"]))
                {
                    Report(SlangRuleDescriptors.ConstructionArgumentCount, site, $"ジェネリックの型 {type} の値を、引数なしで作成できません。{type}(0) と書いてください。");
                }

                return;
            }

            if (arguments is not [var argument] || TypeOf(argument) is not { Kind: Kind.Numeric } given || ShapeOf(given.Name) is not { Kind: ShaderNumericKind.Scalar })
            {
                return;
            }

            bool isFloating = argument is LiteralExpressionSyntax literal && ShaderLiteral.GetKind(literal.Token) == ShaderLiteralKind.Floating;

            if (!Satisfies(constraints, FromNumber))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, argument, $"{Describe(constraints)}ジェネリックの型 {type} の値は、数値から作成できません。{type} に IArithmetic などの制約を付けてください。");
            }
            else if (isFloating && Includes(constraints, ["IInteger", "__BuiltinIntegerType"]))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, argument, $"{Describe(constraints)}ジェネリックの型 {type} の値は、浮動小数点数から作成できません。整数を指定してください。");
            }
        }

        /// <summary>成分の数を推論するベクトルと、長さを推論する配列の仮引数に渡した、構造体とリソース。数値は SlangConformanceAnalyzer が報告する。</summary>
        private void CheckInference(InvocationExpressionSyntax call, FunctionDeclarationSyntax function)
        {
            if (_declaresConversions || function.GenericParameterTokens.Any(t => t.Text is "each" or "expand"))
            {
                return;
            }

            foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in function.ParameterList.Zip(call.ArgumentExpressions))
            {
                bool isVector = parameter.Type is { Name: "vector" or "matrix", IsPointer: false } && parameter.AllArrayRanks.IsDefaultOrEmpty && parameter.Type.TemplateArguments.Any(t => IsGenericParameter(t.Text, function));
                bool isArray = !parameter.AllArrayRanks.IsDefaultOrEmpty && !parameter.Type.IsPointer && parameter.AllArrayRanks.Any(t => t.Kind == ShaderSyntaxKind.IdentifierToken && IsGenericParameter(t.Text, function));

                if (!isVector && !isArray)
                {
                    continue;
                }

                string? given = TypeOf(argument) switch
                {
                    { Kind: Kind.Structure } structure when IsClosed(structure.Name) => structure.Display,
                    null when argument is IdentifierExpressionSyntax name && _binder.ResolveName(name).Candidates is [{ Type: { IsArray: false, TypeName: var resource } }]
                              && SlangDeclarationFormAnalyzer.IsResourceName(resource) => resource,
                    _ => null,
                };

                if (given is not null)
                {
                    Report(SlangRuleDescriptors.GenericArgumentNotInferred, argument, $"{given} の値は、'{function.Name}' の仮引数 '{parameter.Name}' の{(isVector ? "ベクトルや行列" : "配列")}に渡せないので、型引数を推論できません。");
                    return;
                }
            }
        }

        private void CheckBuiltInCall(InvocationExpressionSyntax call, IdentifierExpressionSyntax function)
        {
            string[]? required = function.Name switch
            {
                "asuint" or "asfloat" => [],
                "abs" or "clamp" or "mad" => ["__BuiltinFloatingPointType", "__BuiltinIntegerType", "__BuiltinSignedArithmeticType"],
                "min" or "max" => Equatable,
                "any" or "all" or "WaveActiveSum" => BuiltInNumber,
                var name when FloatingFunctions.Contains(name) => BuiltInFloating,
                _ => null,
            };

            ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

            if (required is null || arguments.Length == 0)
            {
                return;
            }

            bool isVector = VectorElementOf(arguments[0]) is not null;

            if (isVector)
            {
                required = function.Name switch { "dot" => BuiltInNumber, "min" or "max" => ["__BuiltinFloatingPointType", "__BuiltinIntegerType", "__BuiltinSignedArithmeticType"], _ => required };
            }

            if ((isVector ? VectorElementOf(arguments[0]) : GenericOf(arguments[0])) is not { } type || arguments.Any(a => (isVector ? VectorElementOf(a) : GenericOf(a)) != type)
                || ConstraintsOf(type, call) is not { } constraints || Satisfies(constraints, required)
                || compilation.UnanalyzedIdentifiers.Contains(function.Name)
                || program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Any(f => f.Name == function.Name))
            {
                return;
            }

            Report(SlangRuleDescriptors.WrongOperandTypes, call.Target, $"{Describe(constraints)}ジェネリックの型 {type} の{(isVector ? "ベクトル" : "値")}は、{function.Name} に渡せません。"
                + (required.Length == 0 ? "型引数ではなく、具体的な型を使用してください。" : $"{type} の制約を {(required == Equatable ? "IComparable" : required[0])} にしてください。"));
        }

        /// <summary>制約のどのインターフェイスも宣言しないメンバー。標準のインターフェイスのメンバーは対象から除く。</summary>
        private void CheckConstrainedMember(MemberAccessExpressionSyntax member)
        {
            string name = member.Name;

            // どこにも宣言が存在しない名前は、ほかの検査が報告する。
            if (member.NameToken.IsMissing || !compilation.AllDeclaredNames.Contains(name) || compilation.LocalOnlyDeclaredNames.Contains(name) || GenericOf(member.Target) is not { } type
                || ConstraintsOf(type, member) is not { } constraints || constraints.Any(KnownConstraints.Contains)
                || constraints.SelectMany(Interfaces).Any(i => i.DescendantTokens().Any(t => t.Text == name))
                || !compilation.IsReportable(member) || member.NameToken.GetLocation() is not { } location)
            {
                return;
            }

            context.ReportDiagnostic(Core.Diagnostics.Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, location, type, $"メンバー '{name}' ",
                constraints.Length == 0 ? $"{type} に、'{name}' を宣言するインターフェイスの制約を付けてください。" : $"{string.Join("・", constraints)} が宣言したメンバーだけを使用できます。"));
        }

        /// <summary>制約に <paramref name="required"/> のどのインターフェイスも含まれない場合の、制約の説明。含まれるか、特定できない場合は <see langword="null"/>。</summary>
        private string? Lacking(ShaderSyntaxNode? site, string type, string[] required)
            => site is not null && ConstraintsOf(type, site) is { } constraints && !Satisfies(constraints, required) ? Describe(constraints) : null;

        private static string Describe(string[] constraints) => constraints.Length == 0 ? "制約が存在しない" : $"{string.Join("・", constraints)} を制約とする";

        private bool Satisfies(string[] constraints, string[] required) => constraints.Any(required.Contains) || required.Any(r => Conformance.ConformsThrough(constraints, r));

        /// <summary>制約とその継承元に、<paramref name="names"/> のどれかを書いているか。適合を特定できない場合は偽になる。</summary>
        private bool Includes(string[] constraints, string[] names) => constraints.Concat(constraints.SelectMany(Interfaces).SelectMany(HeaderNames)).Any(names.Contains);

        /// <summary>利用者が宣言したインターフェイスと、その継承元の宣言。</summary>
        private IEnumerable<StructDeclarationSyntax> Interfaces(string name) => Interfaces(name, []);

        private IEnumerable<StructDeclarationSyntax> Interfaces(string name, HashSet<string> seen)
            => !seen.Add(name) ? [] : _structures[name].Where(s => s.Keyword.Text == "interface").SelectMany(s => HeaderNames(s).SelectMany(b => Interfaces(b, seen)).Prepend(s));

        private IEnumerable<string> HeaderNames(StructDeclarationSyntax declared) => TokensAfter(declared.NameToken).Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text);

        /// <summary>宣言の <c>{</c> か <c>;</c> までのトークン。</summary>
        private IEnumerable<ShaderSyntaxToken> TokensAfter(ShaderSyntaxToken? start)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;

            if (_positions is null)
            {
                _positions = new(ReferenceEqualityComparer.Instance);

                for (int i = 0; i < tokens.Length; i++)
                {
                    _positions[tokens[i]] = i;
                }
            }

            return start is not null && _positions.TryGetValue(start, out int at)
                ? tokens.Skip(at + 1).TakeWhile(t => t.Kind is not (ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.SemicolonToken))
                : [];
        }

        /// <summary>型の仮引数の、すべての制約の名前。規則が不明な制約がある場合は <see langword="null"/>。</summary>
        private string[]? ConstraintsOf(string name, ShaderSyntaxNode site)
        {
            ShaderSyntaxNode? owner = site.Ancestors().OfType<ShaderSyntaxNode>().FirstOrDefault(a => a is FunctionDeclarationSyntax or StructDeclarationSyntax);

            if (owner is null)
            {
                return null;
            }

            if (!_constraints.TryGetValue((owner, name), out string[]? found))
            {
                _constraints[(owner, name)] = found = FindConstraints(name, owner);
            }

            return found;
        }

        private string[]? FindConstraints(string name, ShaderSyntaxNode owner)
        {
            if (GenericParameterOf(name, owner) is not { } parameter)
            {
                return null;
            }

            List<string> constraints = [];

            if (parameter.Length > 1)
            {
                if (parameter[1].Kind != ShaderSyntaxKind.ColonToken || !Read(parameter[2..].TakeWhile(t => t.Kind != ShaderSyntaxKind.EqualsToken)))
                {
                    return null;
                }
            }

            foreach (ShaderSyntaxNode declared in owner.Ancestors().OfType<ShaderSyntaxNode>().Prepend(owner))
            {
                ShaderSyntaxToken[] header = [.. TokensAfter(declared switch { FunctionDeclarationSyntax function => function.CloseParen, StructDeclarationSyntax structure => structure.NameToken, _ => null })];

                for (int i = 0; i < header.Length; i++)
                {
                    if (header[i].Text != "where")
                    {
                        continue;
                    }

                    ShaderSyntaxToken[] clause = [.. header[(i + 1)..].TakeWhile(t => t.Text != "where")];

                    if (clause.Any(t => t.Text == name) && (clause is not [var constrained, { Kind: ShaderSyntaxKind.ColonToken }, .. var rest] || constrained.Text != name || !Read(rest)))
                    {
                        return null;
                    }
                }
            }

            return [.. constraints];

            // I & J と I, J。型引数を持つインターフェイスと、宣言が不明なインターフェイスは対象から除く。
            bool Read(IEnumerable<ShaderSyntaxToken> tokens)
            {
                foreach (ShaderSyntaxToken token in tokens)
                {
                    if (token.Kind is ShaderSyntaxKind.AmpersandToken or ShaderSyntaxKind.CommaToken)
                    {
                        continue;
                    }

                    if (token.Kind != ShaderSyntaxKind.IdentifierToken || !IsKnownConstraint(token.Text, []))
                    {
                        return false;
                    }

                    constraints.Add(token.Text);
                }

                return true;
            }
        }

        private bool IsKnownConstraint(string name, HashSet<string> seen)
            => _structures[name].ToArray() is [{ Keyword.Text: "interface", GenericParameterTokens.IsDefaultOrEmpty: true } declared]
                ? !seen.Add(name) || HeaderNames(declared).All(b => IsKnownConstraint(b, seen))
                : !_structures.Contains(name) && KnownConstraints.Contains(name);
    }
}
