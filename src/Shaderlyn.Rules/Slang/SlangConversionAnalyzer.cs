using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>
/// Slang の、配列・<c>Optional</c>・ポインターなどの変換 (SG0392)、型変換の形 (HL0363)、初期値が存在しない <c>var</c> と <c>let</c> (SG0393)、
/// 型の作成に渡す引数の数 (SG0394) を検査する。
/// </summary>
/// <remarks>規則は、slangc 2026.19 の結果に基づく。値か変換先の種類を特定できない場合は報告しない。</remarks>
internal sealed class SlangConversionAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>値の種類。</summary>
    private enum Kind
    {
        Numeric,
        Enumeration,
        Structure,
        Array,
        Optional,
        Pointer,
        Text,

        /// <summary><c>none</c>。</summary>
        None,

        /// <summary><c>nullptr</c>。</summary>
        Null,
    }

    /// <summary>値の型。</summary>
    /// <param name="Kind">種類。</param>
    /// <param name="Name">型の名前。配列は要素の型、<c>Optional</c> は中の型。</param>
    /// <param name="Dimensions">配列の次元の数。</param>
    /// <param name="Length">1 次元の配列の長さ。</param>
    private readonly record struct Value(Kind Kind, string Name, int Dimensions = 0, int? Length = null)
    {
        public string Display => Kind switch
        {
            Kind.Array => Name + (Dimensions == 1 ? $"[{Length}]" : string.Concat(Enumerable.Repeat("[]", Dimensions))) + " の配列",
            Kind.Optional => $"Optional<{Name}>",
            Kind.Pointer => $"{Name}*",
            _ => Name,
        };
    }

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        SlangRuleDescriptors.ValueNotConvertible,
        SlangRuleDescriptors.InferredVariableWithoutInitializer,
        SlangRuleDescriptors.ConstructionArgumentCount,
        HlslRuleDescriptors.InvalidCastShape,
        HlslRuleDescriptors.EnumValueMismatch,
    ];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            Checker checker = new(context, compilation, program);

            foreach (ShaderSyntaxNode node in program.Tree.Root.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>())
            {
                checker.Check(node);
            }
        }
    }

    private sealed class Checker(SyntaxTreeAnalysisContext context, ShaderCompilation compilation, AnalyzedProgram program)
    {
        private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
        private readonly SlangConstants _constants = SlangConstants.Of(program.Tree.Root);
        private readonly ILookup<string, StructDeclarationSyntax> _structures = program.Structs.ToLookup(s => s.Name, StringComparer.Ordinal);
        private readonly SlangOpenTypes _openTypes = SlangOpenTypes.Of(compilation);

        /// <summary>構造体への暗黙の変換を宣言しているか。</summary>
        private readonly bool _declaresConversions = program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "__implicit_conversion");

        public void Check(ShaderSyntaxNode node)
        {
            switch (node)
            {
                case VariableDeclarationSyntax declaration:
                    foreach (VariableDeclaratorSyntax variable in declaration.Variables)
                    {
                        if (variable.Initializer is { } initializer and not InitializerListExpressionSyntax)
                        {
                            CheckConversion(Declared(declaration.Type, variable.AllArrayRanks, variable), initializer);
                        }
                    }

                    CheckInferred(declaration);
                    break;

                case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assignment when assignment.Right is not InitializerListExpressionSyntax:
                    CheckConversion(TypeOf(assignment.Left), assignment.Right);
                    break;

                case ReturnStatementSyntax { Expression: { } returned and not InitializerListExpressionSyntax } when node.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } function:
                    CheckConversion(Declared(function.ReturnType, function.ReturnType.ArrayRanks, function), returned);
                    break;

                case IfStatementSyntax { Condition: { } condition }:
                    CheckCondition(condition);
                    break;

                case WhileStatementSyntax { Condition: { } condition }:
                    CheckCondition(condition);
                    break;

                case CastExpressionSyntax cast when cast.Type.ArrayRanks.IsDefaultOrEmpty && !cast.Type.IsPointer:
                    CheckCast(cast);
                    break;

                case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var name } } call:
                    CheckConstruction(call, name);
                    CheckArguments(call, name);
                    break;
            }
        }

        private void Report(DiagnosticDescriptor descriptor, ShaderSyntaxNode node, string message)
        {
            if (compilation.IsReportable(node) && node.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(descriptor, location, message));
            }
        }

        private void CheckConversion(Value? target, ExpressionSyntax expression)
        {
            if (target is not { } to)
            {
                return;
            }

            if (to.Kind == Kind.Enumeration)
            {
                CheckEnumArithmetic(to, expression);
            }

            if (TypeOf(expression) is { } from && Mismatch(to, from, expression) is { } advice)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, expression, $"{from.Display} は {to.Display} に変換できません。{advice}");
            }
        }

        /// <summary>変換できない場合の、修正方法の説明。変換できるか、特定できない場合は <see langword="null"/>。</summary>
        private string? Mismatch(Value to, Value from, ExpressionSyntax expression)
        {
            bool isClosed = to.Kind is Kind.Numeric or Kind.Enumeration || (to.Kind == Kind.Structure && IsClosed(to.Name));

            return from.Kind switch
            {
                Kind.None => isClosed || to.Kind is Kind.Array or Kind.Pointer ? "none は Optional の値だけに使用できます。" : null,
                Kind.Null => isClosed || to.Kind == Kind.Array ? "nullptr はポインターだけに使用できます。" : null,
                Kind.Optional => isClosed || to.Kind == Kind.Array ? "hasValue を確認してから、.value で値を取り出してください。" : null,
                Kind.Array when to.Kind == Kind.Array => from.Dimensions == to.Dimensions && from.Dimensions == 1
                        && ((from.Length is { } a && to.Length is { } b && a != b) || (from.Name != to.Name && IsNumeric(from.Name) && IsNumeric(to.Name)))
                    ? "長さと要素の型が同じ配列だけを代入できます。"
                    : null,
                Kind.Array => isClosed ? "要素を 1 つずつ指定してください。" : null,
                Kind.Numeric when to.Kind == Kind.Array => "{ } で要素を指定してください。",
                Kind.Structure when to.Kind == Kind.Array => IsClosed(from.Name) ? "{ } で要素を指定してください。" : null,
                Kind.Numeric or Kind.Enumeration or Kind.Structure when to.Kind == Kind.Optional => MismatchOptional(to.Name, from),
                Kind.Numeric when to.Kind == Kind.Pointer => expression is LiteralExpressionSyntax or IdentifierExpressionSyntax ? "空のポインターは nullptr と書いてください。" : null,
                Kind.Numeric when to.Kind == Kind.Text => "文字列のリテラルを指定してください。",
                _ => null,
            };
        }

        /// <summary><c>Optional&lt;T&gt;</c> には、T と同じ型の値だけを代入できる。数値も暗黙に変換されない。</summary>
        private string? MismatchOptional(string element, Value from)
        {
            bool isKnown = IsNumeric(element) || _binder.TryGetEnum(element, out _) || IsClosed(element);

            if (!isKnown || from.Name == element || (from.Kind == Kind.Structure && !IsClosed(from.Name)))
            {
                return null;
            }

            return ShapeOf(element) is { } to && ShapeOf(from.Name) is { } value && to == value ? null : $"Optional には、同じ型の値だけを代入できます。{element} に型変換してください。";
        }

        /// <summary>列挙型の値の計算の結果は整数になる。ビット演算は、両辺が列挙型の値の場合だけ列挙型になる。</summary>
        private void CheckEnumArithmetic(Value target, ExpressionSyntax expression)
        {
            while (expression is ParenthesizedExpressionSyntax parenthesized)
            {
                expression = parenthesized.Expression;
            }

            bool isInteger = expression switch
            {
                BinaryExpressionSyntax { OperatorToken.Text: "+" or "-" or "*" or "/" or "%" } binary => IsEnum(binary.Left) || IsEnum(binary.Right),
                BinaryExpressionSyntax { OperatorToken.Text: "&" or "|" or "^" } binary => (IsEnum(binary.Left) && binary.Right is LiteralExpressionSyntax) || (IsEnum(binary.Right) && binary.Left is LiteralExpressionSyntax),
                PrefixUnaryExpressionSyntax { OperatorToken.Text: "+" or "-" } unary => IsEnum(unary.Operand),
                _ => false,
            };

            if (isInteger)
            {
                Report(HlslRuleDescriptors.EnumValueMismatch, expression, $"列挙型の値の計算の結果は整数なので、{target.Name} に代入できません。({target.Name})(…) で型変換してください。");
            }

            bool IsEnum(ExpressionSyntax operand) => TypeOf(operand) is { Kind: Kind.Enumeration };
        }

        private void CheckCondition(ExpressionSyntax condition)
        {
            if (TypeOf(condition) is { Kind: Kind.Array or Kind.Optional or Kind.None or Kind.Null } value)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, condition,
                    $"{value.Display} は bool に変換できません。{(value.Kind == Kind.Optional ? "hasValue を使用するか、if (let x = …) と書いてください。" : "条件には bool の値を書いてください。")}");
            }
        }

        private void CheckCast(CastExpressionSyntax cast)
        {
            if (ShapeOf(cast.Type.Name) is not { } target || TypeOf(cast.Operand) is not { } value)
            {
                return;
            }

            if (value.Kind is Kind.Array or Kind.Optional)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, cast.Operand, $"{value.Display} は {cast.Type.Name} に型変換できません。{(value.Kind == Kind.Array ? "要素を指定してください。" : ".value で値を取り出してください。")}");
            }
            else if (value.Kind == Kind.Numeric && ShapeOf(value.Name) is { } source && SlangShapeConversion.IsConvertible(source, target) is false)
            {
                string advice = source.Kind == ShaderNumericKind.Vector && target.Kind != ShaderNumericKind.Matrix && source.Columns * source.Rows > target.Columns * target.Rows
                    ? "Slang では、型変換でベクトルの成分を減らせません。.xyz などで成分を選択してください。"
                    : $"{cast.Type.Name}(…) に成分を指定して作成してください。";
                Report(HlslRuleDescriptors.InvalidCastShape, cast.Type, $"{value.Name} の値は {cast.Type.Name} に型変換できません。{advice}");
            }
        }

        /// <summary>初期値が存在しない <c>var x;</c>。型を書いた <c>var x : int;</c> は対象外。</summary>
        private void CheckInferred(VariableDeclarationSyntax declaration)
        {
            if (declaration.Type.Name is not ("var" or "let") || declaration.Variables.ToArray() is not [{ Initializer: null, EqualsToken: null } variable]
                || declaration.Parent is not (LocalDeclarationStatementSyntax or ForStatementSyntax) || variable.IsArray)
            {
                return;
            }

            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
            int position = 0;

            while (position < tokens.Length && !ReferenceEquals(tokens[position], variable.NameToken))
            {
                position++;
            }

            if (position + 1 < tokens.Length && tokens[position + 1].Kind == ShaderSyntaxKind.SemicolonToken)
            {
                Report(SlangRuleDescriptors.InferredVariableWithoutInitializer, variable,
                    $"{declaration.Type.Name} の変数 '{variable.Name}' に初期値が存在しないため、型が決まりません。初期値か型 ({declaration.Type.Name} {variable.Name} : int) を書いてください。");
            }
        }

        private void CheckConstruction(InvocationExpressionSyntax call, string name)
        {
            if (call.HasTypeArguments || !_binder.ResolveName((IdentifierExpressionSyntax)call.Target).Candidates.IsDefaultOrEmpty)
            {
                return;
            }

            int count = call.ArgumentExpressions.Count();

            if (count == 0 && IsNumeric(name))
            {
                Report(SlangRuleDescriptors.ConstructionArgumentCount, call, $"{name}() に引数が存在しません。{name}(0) のように値を指定してください。");
                return;
            }

            // 1 つの値からの作成は、型変換と同じ規則になる。数値の値は CF0404 が報告する。
            if (count == 1 && IsNumeric(name) && call.ArgumentExpressions.First() is var only && TypeOf(only) is { Kind: Kind.Array or Kind.Optional or Kind.None or Kind.Null } value)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, only, $"{value.Display} は {name} に変換できません。");
                return;
            }

            if (Structure(name) is { BaseType: null } structure && IsClosed(name) && compilation.GetFunctionDeclarations(name, program).IsDefaultOrEmpty
                && structure.Members.All(m => m is not IncompleteDeclarationSyntax))
            {
                int fields = structure.Fields.Where(f => !f.HasModifier("static")).Sum(f => f.Variables.Count());

                if (count > fields)
                {
                    Report(SlangRuleDescriptors.ConstructionArgumentCount, call, $"{name}(…) に引数を {count} 個渡していますが、フィールドは {fields} 個です。");
                }
            }
        }

        private void CheckArguments(InvocationExpressionSyntax call, string name)
        {
            if (call.HasTypeArguments || compilation.MayLackOverloadsOf(name, call) || _binder.CallsNonGlobalFunction(call, name) || compilation.TypeSystem.IsKnownFunction(name, program.Tree)
                || compilation.GetFunctionDeclarations(name, program) is not [var function] || !function.GenericParameterTokens.IsDefaultOrEmpty || function.Parent is not CompilationUnitSyntax)
            {
                return;
            }

            foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in function.ParameterList.Zip(call.ArgumentExpressions))
            {
                if (argument is InitializerListExpressionSyntax || parameter.ModifierTokens.Any(t => t.Text is "out" or "inout" or "expand" or "each"))
                {
                    continue;
                }

                // 配列どうしは CF0405 が報告する。
                if (Declared(parameter.Type, parameter.AllArrayRanks, parameter) is { } target && !(target.Kind == Kind.Array && TypeOf(argument) is { Kind: Kind.Array }))
                {
                    CheckConversion(target, argument);
                }
            }
        }

        private Value? TypeOf(ExpressionSyntax expression)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return TypeOf(parenthesized.Expression);

                case IdentifierExpressionSyntax identifier:
                    ImmutableArray<DeclaredName> candidates = _binder.ResolveName(identifier).Candidates;

                    if (candidates.IsDefaultOrEmpty)
                    {
                        return identifier.Name switch
                        {
                            "none" => new Value(Kind.None, "none"),
                            "nullptr" => new Value(Kind.Null, "nullptr"),
                            _ => null,
                        };
                    }

                    return candidates is [{ Declarator: { } declarator }] ? DeclaredBy(declarator) : null;

                case ElementAccessExpressionSyntax element when TypeOf(element.Target) is { Kind: Kind.Array } array:
                    return array.Dimensions > 1 ? array with { Dimensions = array.Dimensions - 1, Length = null } : Classify(array.Name);

                case MemberAccessExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var owner } } qualified when _binder.TryGetEnum(owner, out _) && _binder.ResolveName((IdentifierExpressionSyntax)qualified.Target).Candidates.IsDefaultOrEmpty:
                    return new Value(Kind.Enumeration, owner);

                case MemberAccessExpressionSyntax member when TypeOf(member.Target) is { Kind: Kind.Structure } structure && !_binder.IsTemplateStruct(structure.Name)
                                                              && _binder.TryGetStructField(structure.Name, member.Name, out VariableDeclaratorSyntax? field, out _):
                    return DeclaredBy(field);

                case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var name }, HasTypeArguments: false } call
                    when !_binder.CallsNonGlobalFunction(call, name) && !compilation.TypeSystem.IsKnownFunction(name, program.Tree)
                         && compilation.GetFunctionDeclarations(name, program) is [var function] && function.GenericParameterTokens.IsDefaultOrEmpty:
                    return Declared(function.ReturnType, function.ReturnType.ArrayRanks, function);
            }

            return _binder.GetEvaluatorFor(expression).Evaluate(expression) is { } evaluated ? Classify(evaluated) : null;
        }

        private Value? DeclaredBy(Shaderlyn.Core.Syntax.SyntaxNode declarator) => declarator switch
        {
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable => Declared(declaration.Type, variable.AllArrayRanks, variable),
            ParameterSyntax parameter => Declared(parameter.Type, parameter.AllArrayRanks, parameter),
            _ => null,
        };

        /// <summary>宣言に書いた型。</summary>
        private Value? Declared(TypeSyntax type, ImmutableArray<ShaderSyntaxToken> ranks, ShaderSyntaxNode context)
        {
            if (!type.NestedTypeTokens.IsDefaultOrEmpty || !type.QualifierTokens.IsDefaultOrEmpty || IsGenericParameter(type.Name, context))
            {
                return null;
            }

            if (type.IsPointer)
            {
                return ranks.IsDefaultOrEmpty ? new Value(Kind.Pointer, type.Name) : null;
            }

            if (!ranks.IsDefaultOrEmpty)
            {
                ImmutableArray<ImmutableArray<ShaderSyntaxToken>> dimensions = ArraySizeAnalyzer.Split(ranks);
                long? length = dimensions is [{ Length: > 2 } only] && HlslTokenExpression.Create(only[1..^1], context, IsNumeric) is { } size
                               && SlangNonConstants.Find(_binder, size) is null && !size.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(n => IsGenericParameter(n.Name, context))
                    ? _constants.Evaluate(size)
                    : null;
                return Classify(type.Name) is { Kind: Kind.Numeric or Kind.Enumeration or Kind.Structure } ? new Value(Kind.Array, type.Name, dimensions.Length, (int?)length) : null;
            }

            return type.Name == "Optional"
                ? type.TemplateArguments is [var element] && !IsGenericParameter(element.Text, context) ? new Value(Kind.Optional, element.Text) : null
                : Classify(type.Name);
        }

        private Value? Classify(string name)
            => IsNumeric(name) ? new Value(Kind.Numeric, name)
                : _binder.TryGetEnum(name, out _) ? new Value(Kind.Enumeration, name)
                : Structure(name) is not null ? new Value(Kind.Structure, name)
                : name is "String" or "string" ? new Value(Kind.Text, "String")
                : null;

        private bool IsNumeric(string name) => compilation.TypeSystem.TryDescribeNumeric(name, out _);

        private ShaderNumericShape? ShapeOf(string name) => compilation.TypeSystem.TryDescribeNumeric(name, out ShaderNumericShape shape) ? shape : null;

        private StructDeclarationSyntax? Structure(string name)
            => _structures[name].ToArray() is [{ Keyword.Text: "struct" } structure] && structure.GenericParameterTokens.IsDefaultOrEmpty ? structure : null;

        /// <summary>宣言だけから変換を決められる構造体か (初期化関数・extension・暗黙の変換を持たない)。</summary>
        private bool IsClosed(string name)
            => !_declaresConversions && !_openTypes.Contains(name) && Structure(name) is { } structure && !structure.Members.OfType<FunctionDeclarationSyntax>().Any(f => f.Name == "__init");

        private static bool IsGenericParameter(string name, ShaderSyntaxNode context)
            => context.Ancestors().Prepend(context).Any(a => (a is FunctionDeclarationSyntax { GenericParameterTokens: { IsDefaultOrEmpty: false } function } && function.Any(t => t.Text == name))
                                                   || (a is StructDeclarationSyntax { GenericParameterTokens: { IsDefaultOrEmpty: false } structure } && structure.Any(t => t.Text == name)));
    }
}
