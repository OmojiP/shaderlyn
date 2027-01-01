using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>テクスチャ・バッファ・サンプラー・文字列・関数の名前を、変換できない型として使用しているコードを報告する (HL0512)。</summary>
/// <remarks>規則は、DXC 1.10 と FXC 10.1 で、変換元と変換先の組をコンパイルした結果に基づく。演算子での使用は HL0501 が報告する。
/// Slang の規則は slangc 2026.19 で同様に確認したもので、演算子での使用は SG0301 が報告する。</remarks>
internal sealed class ObjectConversionAnalyzer : SemanticRuleAnalyzer
{
    private const int MaxDepth = 8;

    /// <summary>値の種類。</summary>
    private enum Kind
    {
        /// <summary>数値。</summary>
        Numeric,

        /// <summary>構造体。</summary>
        Struct,

        /// <summary>テクスチャ・バッファ・サンプラー。</summary>
        Object,

        /// <summary>文字列。</summary>
        String,

        /// <summary>関数の名前。</summary>
        Function,

        /// <summary>構造体を読み取る <c>ConstantBuffer&lt;T&gt;</c>・<c>TextureBuffer&lt;T&gt;</c>。</summary>
        BufferView,
    }

    /// <summary>値か、値を受け取る側の型。</summary>
    /// <param name="Kind">種類。</param>
    /// <param name="Name">型の名前。</param>
    /// <param name="Element">リソースの要素の型。書いていない場合は既定の型。特定できない場合は <see langword="null"/>。</param>
    private readonly record struct ValueType(Kind Kind, string Name, string? Element = null)
    {
        /// <summary><c>unorm</c>・<c>snorm</c> を除いた要素の型。</summary>
        public string? PlainElement => Element?.Split(' ')[^1];

        public string Display => Kind switch
        {
            Kind.String => "文字列",
            Kind.Function => $"関数 '{Name}'",
            _ => Element is null ? Name : $"{Name}<{Element}>",
        };
    }

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.ObjectNotConvertible];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        Dictionary<AnalyzedProgram, Checker> checkers = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            // Slang のコンパイラは 1 つだけなので、DXC と同じ扱いにする。
            HlslCompilerSet compilers = compilation.IsSlang ? HlslCompilerSet.Dxc
                : program.Tree.Language is HlslLanguageOptions language ? HlslCompilerSets.Of(language)
                : HlslCompilerSet.None;

            if (compilers == HlslCompilerSet.None || !compilation.IsReportable(node))
            {
                continue;
            }

            if (!checkers.TryGetValue(program, out Checker? checker))
            {
                checkers.Add(program, checker = new Checker(compilation, program, compilers, reported));
            }

            checker.Check(node);
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    private sealed class Checker(ShaderCompilation compilation, AnalyzedProgram program, HlslCompilerSet compilers, ReportedLocations reported)
    {
        private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
        private readonly HlslAggregateTypes _types = new(compilation, program);

        /// <summary>Slang で、構造体とほかの型の間の暗黙の変換を宣言しうるか。</summary>
        private readonly bool _convertsStructs = compilation.IsSlang && program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "__implicit_conversion");

        /// <summary>型を特定できないまま使用した、<c>ResourceDescriptorHeap[i]</c>・<c>SamplerDescriptorHeap[i]</c> を報告する。</summary>
        private void CheckHeap(ExpressionSyntax? value)
        {
            if (value is ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax { Name: "ResourceDescriptorHeap" or "SamplerDescriptorHeap" } heap }
                && !compilation.IsSlang && compilers.HasFlag(HlslCompilerSet.Dxc) && _binder.ResolveName(heap).Candidates.IsDefaultOrEmpty && value.GetLocation() is { } location)
            {
                string text = $"{heap.Name} の要素の型を特定できません。Texture2D・SamplerState など、使用する型の変数に代入してください。{HlslCompilerSet.Dxc.Suffix(compilers)}";
                reported.AddConditional(program, value, SymbolCondition.Always, HlslRuleDescriptors.ObjectNotConvertible, location, text, when => [ConditionalReports.Describe(when) + text]);
            }
        }

        public void Check(ShaderSyntaxNode node)
        {
            switch (node)
            {
                case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member:
                    CheckHeap(member.Target);
                    break;

                case VariableDeclarationSyntax declaration:
                    CheckLists(declaration);

                    foreach (VariableDeclaratorSyntax variable in declaration.Variables.Where(v => !v.IsArray))
                    {
                        if (declaration.Type.Name == "auto" || compilation.TypeSystem.TryDescribeNumeric(declaration.Type.Name, out _))
                        {
                            CheckHeap(variable.Initializer);
                        }

                        if (variable.Initializer is { } initializer and not InitializerListExpressionSyntax)
                        {
                            CheckConversion(TypeOf(declaration.Type), initializer, isCast: false);
                        }
                    }

                    break;

                case AssignmentExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.EqualsToken } assignment:
                    CheckConversion(TypeOf(assignment.Left), assignment.Right, isCast: false);
                    break;

                case ReturnStatementSyntax { Expression: { } value } statement when statement.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function
                                                                                    && function.ReturnType.ArrayRanks.IsDefaultOrEmpty:
                    CheckConversion(TypeOf(function.ReturnType), value, isCast: false);
                    break;

                // リソースと数値から 1 つを選ぶ ?: は、値の型に関係なく誤りになる。
                case ConditionalExpressionSyntax conditional when !compilation.IsSlang && TypeOf(conditional.WhenTrue) is { } chosen && TypeOf(conditional.WhenFalse) is { } other:
                    if (chosen.Kind == Kind.Object && other.Kind == Kind.Numeric)
                    {
                        Report(conditional.WhenTrue, chosen, other, HlslCompilerSet.Both);
                    }
                    else if (chosen.Kind == Kind.Numeric && other.Kind == Kind.Object)
                    {
                        Report(conditional.WhenFalse, other, chosen, HlslCompilerSet.Both);
                    }

                    break;

                case CastExpressionSyntax cast when !compilation.IsSlang && CheckArrayCast(cast):
                    break;

                case CastExpressionSyntax cast when cast.Type.ArrayRanks.IsDefaultOrEmpty:
                    CheckConversion(TypeOf(cast.Type), cast.Operand, isCast: true);
                    break;

                case InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } call when compilation.TypeSystem.TryDescribeNumeric(name, out _):
                    foreach (ExpressionSyntax argument in call.ArgumentExpressions)
                    {
                        if (TypeOf(argument) is { Kind: not (Kind.Numeric or Kind.Struct) })
                        {
                            CheckConversion(new ValueType(Kind.Numeric, name), argument, isCast: TypeOf(argument) is { Kind: Kind.BufferView });
                        }
                    }

                    break;

                case InvocationExpressionSyntax call when HlslMemberCall.Find(compilation, program, call) is { } member:
                    CheckArguments(call, member.Declarations);
                    break;

                case InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } call
                    when !compilation.MayLackOverloadsOf(name, call) && !_binder.CallsNonGlobalFunction(call, name) && !compilation.TypeSystem.IsKnownFunction(name, program.Tree):
                    CheckArguments(call, compilation.GetFunctionDeclarations(name, program));
                    break;
            }
        }

        /// <summary>リソースの配列と数値の間の型変換と、複数のメンバーを持つ構造体へのリソースの型変換を検査する。</summary>
        /// <returns>報告した場合は <see langword="true"/>。</returns>
        private bool CheckArrayCast(CastExpressionSyntax cast)
        {
            if (_types.TypeOf(cast.Operand) is not { } from || cast.Operand.GetLocation() is not { } location)
            {
                return false;
            }

            HlslValueType to = _types.Declared(cast.Type.Name, cast.Type.ArrayRanks);
            bool isRejected = from.IsArray || to.IsArray
                ? (ResourceElementTypeAnalyzer.IsResource(from.Name) && IsNumeric(to.Name)) || (IsNumeric(from.Name) && ResourceElementTypeAnalyzer.IsResource(to.Name))
                : ResourceElementTypeAnalyzer.IsResource(from.Name) && CountMembers(to.Name) > 1;

            if (isRejected)
            {
                string text = $"{from} は {to} に変換できません。";
                reported.AddConditional(program, cast, SymbolCondition.Always, HlslRuleDescriptors.ObjectNotConvertible, location, text, when => [ConditionalReports.Describe(when) + text]);
            }

            return isRejected;

            bool IsNumeric(string name) => compilation.TypeSystem.TryDescribeNumeric(name, out _);
        }

        /// <summary>構造体のメンバーの数。特定できない場合は 0。</summary>
        private int CountMembers(string name)
            => program.Structs.Where(s => s.Name == name).ToArray() is [{ BaseTypeName: null } structure]
                && structure.Fields.All(f => ResourceElementTypeAnalyzer.IsResource(f.Type.Name) || compilation.TypeSystem.TryDescribeNumeric(f.Type.Name, out _))
                    ? structure.Fields.Where(f => !f.HasModifier("static")).Sum(f => f.Variables.Count())
                    : 0;

        /// <summary>数値だけを受け取る初期化リストに書いたリソースを報告する。FXC は誤りにしない。</summary>
        private void CheckLists(VariableDeclarationSyntax declaration)
        {
            if (TypeOf(declaration.Type) is not { } target
                || (target.Kind != Kind.Numeric
                    && !(program.Structs.Where(s => s.Name == target.Name).ToArray() is [{ BaseTypeName: null } structure]
                         && structure.Fields.All(f => compilation.TypeSystem.TryDescribeNumeric(f.Type.Name, out _)))))
            {
                return;
            }

            foreach (InitializerListExpressionSyntax list in declaration.Variables.Select(v => v.Initializer).OfType<InitializerListExpressionSyntax>())
            {
                foreach (ExpressionSyntax element in Flatten(list))
                {
                    if (TypeOf(element) is { Kind: Kind.Object } value)
                    {
                        Report(element, value, target, HlslCompilerSet.Dxc);
                    }
                }
            }

            static IEnumerable<ExpressionSyntax> Flatten(InitializerListExpressionSyntax list)
                => list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>().SelectMany(e => e is InitializerListExpressionSyntax inner ? Flatten(inner) : [e]);
        }

        /// <summary>どの多重定義の仮引数にも変換できない実引数を報告する。</summary>
        private void CheckArguments(InvocationExpressionSyntax call, ImmutableArray<FunctionDeclarationSyntax> declarations)
        {
            ImmutableArray<ExpressionSyntax> arguments = call.ArgumentArray;
            FunctionDeclarationSyntax[] functions = [.. declarations.Where(f => f.ParameterArray.Length >= arguments.Length)];

            if (arguments.IsEmpty || functions.Length == 0 || functions.Any(f => f.Parent is TemplateDeclarationSyntax))
            {
                return;
            }

            // 可変長の仮引数を持つ関数と、extension で多重定義を追加しうるメソッドは、どの多重定義を呼び出すかを特定できない。
            if (compilation.IsSlang
                && (declarations.Any(f => f.ParameterList.Any(p => p.ModifierTokens.Any(t => t.Text is "expand" or "each")) || f.GenericParameterTokens.Any(t => t.Text == "each"))
                    || declarations.Any(f => f.Parent is StructDeclarationSyntax owner && SlangOpenTypes.Of(compilation).MayHaveMember(owner.Name, f.Name))))
            {
                return;
            }

            (ExpressionSyntax Argument, ValueType Value, ValueType Target, HlslCompilerSet Rejecting)[] mismatches = [.. functions.Select(Mismatch).OfType<(ExpressionSyntax, ValueType, ValueType, HlslCompilerSet)>()];

            if (mismatches.Length == functions.Length)
            {
                (ExpressionSyntax argument, ValueType value, ValueType target, _) = mismatches[0];
                Report(argument, value, target, mismatches.Aggregate(HlslCompilerSet.Both, (all, m) => all & m.Rejecting));
            }

            (ExpressionSyntax, ValueType, ValueType, HlslCompilerSet)? Mismatch(FunctionDeclarationSyntax function)
            {
                ImmutableArray<ParameterSyntax> parameters = function.ParameterArray;

                for (int i = 0; i < arguments.Length; i++)
                {
                    if (!parameters[i].IsArray
                        && TypeOf(parameters[i].Type) is { } target
                        && TypeOf(arguments[i]) is { } value
                        && Rejecting(target, value, isCast: false) is var rejecting and not HlslCompilerSet.None)
                    {
                        return (arguments[i], value, target, rejecting);
                    }
                }

                return null;
            }
        }

        private void CheckConversion(ValueType? target, ExpressionSyntax value, bool isCast)
        {
            if (target is { } to && TypeOf(value) is { } from)
            {
                Report(value, from, to, Rejecting(to, from, isCast));
            }
        }

        private void Report(ExpressionSyntax value, ValueType from, ValueType to, HlslCompilerSet rejecting)
        {
            if ((rejecting & compilers) == HlslCompilerSet.None || value.GetLocation() is not { } location)
            {
                return;
            }

            string advice = from.Kind switch
            {
                Kind.Function => "関数を呼び出す場合は、() を付けてください。",
                Kind.BufferView => $"{from.Element} のメンバーを指定するか、{from.Element} の変数に代入してください。",
                Kind.Object when from.Name is "ResourceDescriptorHeap" or "SamplerDescriptorHeap" => "[] で要素を指定し、リソースの変数に代入してください。",
                Kind.Object when to.Kind != Kind.Object && !from.Name.StartsWith("Sampler", StringComparison.Ordinal) => "Sample・Load などのメソッドで値を読み取ってください。",
                _ => string.Empty,
            };
            string text = $"{from.Display} は {to.Display} に変換できません。{advice}{rejecting.Suffix(compilers)}";
            reported.AddConditional(program, value, SymbolCondition.Always, HlslRuleDescriptors.ObjectNotConvertible, location, text, when => [ConditionalReports.Describe(when) + text]);
        }

        /// <summary>変換を誤りにするコンパイラ。リソース・文字列・関数のどれも関わらない変換は、ほかの規則が検査する。</summary>
        private HlslCompilerSet Rejecting(ValueType target, ValueType value, bool isCast)
        {
            if (compilation.IsSlang)
            {
                return IsRejectedBySlang(target, value, isCast) ? HlslCompilerSet.Dxc : HlslCompilerSet.None;
            }

            if (target.Kind == Kind.String)
            {
                return value.Kind == Kind.Numeric ? HlslCompilerSet.Both : HlslCompilerSet.None;
            }

            if (value.Kind is Kind.String or Kind.Function)
            {
                return HlslCompilerSet.Both;
            }

            // DXC は、T と異なる型には変換しない。FXC は、型変換と、並びが同じ構造体への代入を受け付ける。
            if (value.Kind == Kind.BufferView || target.Kind == Kind.BufferView)
            {
                if (value.Element is not { } element || target.Kind is not (Kind.Numeric or Kind.Struct) || element == target.Name)
                {
                    return HlslCompilerSet.None;
                }

                (HlslValueType from, HlslValueType to) = (new(element, []), new(target.Name, []));
                return (isCast ? _types.LacksComponents(from, to) : _types.IsConvertible(from, to) is false) ? HlslCompilerSet.Both : HlslCompilerSet.Dxc;
            }

            // 添字を付けないヒープは、リソースの変数にだけ代入できる。
            if (value.Name is "ResourceDescriptorHeap" or "SamplerDescriptorHeap")
            {
                return target.Kind == Kind.Numeric ? HlslCompilerSet.Dxc : HlslCompilerSet.None;
            }

            if (value.Kind == Kind.Object && target.Kind == Kind.Object)
            {
                return value.Name != target.Name ? HlslCompilerSet.Both
                    : value.Element is null || target.Element is null || value.Element == target.Element ? HlslCompilerSet.None
                    : value.PlainElement == target.PlainElement ? HlslCompilerSet.Fxc
                    : HlslCompilerSet.Both;
            }

            if (value.Kind == Kind.Object || target.Kind == Kind.Object)
            {
                ValueType other = value.Kind == Kind.Object ? target : value;

                // 型変換では、リソース 1 つだけを持つ構造体とリソースの間を変換できる。
                return isCast && other.Kind == Kind.Struct && HoldsObject(other.Name, 0) is not false ? HlslCompilerSet.None : HlslCompilerSet.Both;
            }

            // リソースを持つ構造体と、リソースを持たない値の間の型変換。
            return isCast
                   && ((target.Kind == Kind.Struct && HoldsObject(target.Name, 0) is true && (value.Kind == Kind.Numeric || HoldsObject(value.Name, 0) is false))
                       || (value.Kind == Kind.Struct && target.Kind == Kind.Numeric && HoldsObject(value.Name, 0) is true && !StartsWithNumeric(value.Name)))
                ? HlslCompilerSet.Both
                : HlslCompilerSet.None;
        }

        /// <summary>slangc が変換を誤りにするか。</summary>
        /// <remarks>型変換では、初期化関数とフィールドの値の指定も候補になるため、構造体への変換は判定しない。</remarks>
        private bool IsRejectedBySlang(ValueType target, ValueType value, bool isCast)
            => (value.Kind, target.Kind) switch
            {
                (Kind.String, Kind.Numeric or Kind.Object) => true,
                (Kind.Function, Kind.Numeric or Kind.Object or Kind.String) => true,
                (Kind.Object, Kind.String) => true,
                (Kind.Object, Kind.Object) => value.Name != target.Name || (value.Element is not null && target.Element is not null && value.Element != target.Element),
                (Kind.Object, Kind.Numeric) => true,
                (Kind.Numeric, Kind.Object) => !(isCast && target.Name == "RaytracingAccelerationStructure"),
                (Kind.Object, Kind.Struct) or (Kind.Struct, Kind.Object) => !isCast && !_convertsStructs,
                (Kind.Struct, Kind.Numeric) => isCast && !_convertsStructs && !SlangOpenTypes.Of(compilation).Contains(target.Name),
                _ => false,
            };

        /// <summary>構造体の最初のフィールドが、リソースでないか。FXC と DXC は、変換に必要な数だけ前から取り出す。</summary>
        private bool StartsWithNumeric(string name)
            => program.Structs.FirstOrDefault(s => s.Name == name)?.Fields.FirstOrDefault(f => !f.HasModifier("static")) is not { } first || !ResourceElementTypeAnalyzer.IsResource(first.Type.Name);

        /// <summary>構造体が、リソースのフィールドを持つか。特定できない型のフィールドがある場合は <see langword="null"/>。</summary>
        private bool? HoldsObject(string name, int depth)
        {
            if (depth > MaxDepth || program.Structs.Where(s => s.Name == name).ToArray() is not [{ } structure])
            {
                return null;
            }

            bool? held = structure.BaseTypeName is { } parent ? HoldsObject(parent, depth + 1) : false;

            foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static")))
            {
                if (ResourceElementTypeAnalyzer.IsResource(field.Type.Name))
                {
                    return true;
                }

                if (!compilation.TypeSystem.TryDescribeNumeric(field.Type.Name, out _))
                {
                    bool? nested = HoldsObject(field.Type.Name, depth + 1);

                    if (nested is true)
                    {
                        return true;
                    }

                    held = nested is null ? null : held;
                }
            }

            return held;
        }

        /// <summary>宣言に書いた型。リソース・数値・構造体のどれでもない場合は <see langword="null"/>。</summary>
        private ValueType? TypeOf(TypeSyntax type)
        {
            string name = type.Name;

            if (compilation.IsSlang)
            {
                // ポインター、型の中の型 (Texture2D.Handle)、インターフェイスは、値の種類を特定できない。
                if (type.IsPointer || !type.NestedTypeTokens.IsDefaultOrEmpty || !type.QualifierTokens.IsDefaultOrEmpty || !type.ArrayRanks.IsDefaultOrEmpty
                    || program.Structs.Any(s => s.Name == name && s.Keyword.Text != "struct"))
                {
                    return null;
                }

                if (name == "String")
                {
                    return new ValueType(Kind.String, name);
                }
            }

            if (program.Structs.Any(s => s.Name == name) || _binder.IsStructType(name))
            {
                return _binder.IsTemplateStruct(name) ? null : new ValueType(Kind.Struct, name);
            }

            // sampler は SamplerState の別名である。
            return name == "string" ? new ValueType(Kind.String, name)
                : name is "ConstantBuffer" or "TextureBuffer" ? new ValueType(Kind.BufferView, name, ElementOf(type))
                : name == "sampler" ? new ValueType(Kind.Object, "SamplerState")
                : ResourceElementTypeAnalyzer.IsResource(name) ? new ValueType(Kind.Object, name, ElementOf(type))
                : compilation.TypeSystem.TryDescribeNumeric(name, out _) ? new ValueType(Kind.Numeric, name)
                : null;
        }

        /// <summary>比較できる要素の型 (<c>float4</c>、<c>unorm float4</c>、構造体の名前)。</summary>
        private string? ElementOf(TypeSyntax type)
        {
            // typedef の名前からは、要素の型を取得できない。
            if (type.AliasOf is not null || type.NameToken.Text != type.Name)
            {
                return null;
            }

            ImmutableArray<ShaderSyntaxToken> tokens = type.TemplateArguments;

            if (tokens.IsDefaultOrEmpty)
            {
                // slangc は、Buffer の要素の型の省略を認めない。
                return type.Name.StartsWith("Texture", StringComparison.Ordinal) || (type.Name == "Buffer" && !compilation.IsSlang) ? "float4" : null;
            }

            ShaderSyntaxToken last = tokens[^1];
            bool simple = tokens.Length == 1 || (tokens.Length == 2 && tokens[0].Text is "unorm" or "snorm");

            if (!simple)
            {
                return null;
            }

            bool known = compilation.TypeSystem.TryDescribeNumeric(last.Text, out ShaderNumericShape shape)
                ? shape.BaseName is "float" or "int" or "uint" or "bool" or "half" or "min16float" && last.Text.StartsWith(shape.BaseName, StringComparison.Ordinal)
                : program.Structs.Count(s => s.Name == last.Text) == 1;
            return known ? string.Join(' ', tokens.Select(t => t.Text)) : null;
        }

        /// <summary>式の値の型。配列か、特定できない場合は <see langword="null"/>。</summary>
        private ValueType? TypeOf(ExpressionSyntax expression)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return TypeOf(parenthesized.Expression);

                case BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.CommaToken } comma:
                    return TypeOf(comma.Right);

                case ConditionalExpressionSyntax conditional when !compilation.IsSlang && TypeOf(conditional.WhenTrue) is { Kind: Kind.Object } chosen:
                    return TypeOf(conditional.WhenFalse) == chosen ? chosen : null;

                case IdentifierExpressionSyntax { Name: "ResourceDescriptorHeap" or "SamplerDescriptorHeap" } heap when !compilation.IsSlang && _binder.ResolveName(heap).Candidates.IsDefaultOrEmpty:
                    return new ValueType(Kind.Object, heap.Name);

                case IdentifierExpressionSyntax or MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken }
                    when !compilation.IsSlang && _binder.GetEvaluatorFor(expression).Evaluate(expression) is { } enumeration && _binder.TryGetEnum(enumeration, out _):
                    return new ValueType(Kind.Numeric, enumeration);

                case LiteralExpressionSyntax literal when literal.DescendantTokens().All(t => t.Kind == ShaderSyntaxKind.StringLiteralToken):
                    return new ValueType(Kind.String, "string");

                case IdentifierExpressionSyntax identifier when _binder.ResolveName(identifier).Candidates is { IsDefaultOrEmpty: true }
                                                                && compilation.GetFunctionDeclarations(identifier.Name, program) is { IsDefaultOrEmpty: false } named
                                                                && (!compilation.IsSlang || (named.All(f => f.Parent is CompilationUnitSyntax) && !compilation.UnanalyzedIdentifiers.Contains(identifier.Name) && !IsMemberName(identifier))):
                    return new ValueType(Kind.Function, identifier.Name);

                case InvocationExpressionSyntax { TargetName: { } name, HasTypeArguments: false } call
                    when !_binder.CallsNonGlobalFunction(call, name) && !compilation.TypeSystem.IsKnownFunction(name, program.Tree)
                         && compilation.GetFunctionDeclarations(name, program) is { IsDefaultOrEmpty: false } functions
                         && ResourceElementTypeAnalyzer.IsResource(functions[0].ReturnType.Name):
                    ValueType?[] returned = [.. functions.Select(f => f.ReturnType.ArrayRanks.IsDefaultOrEmpty && f.Parent is not TemplateDeclarationSyntax ? TypeOf(f.ReturnType) : null).Distinct()];
                    return returned is [{ } only] ? only : null;
            }

            if (DeclarationOf(expression) is { } declaration)
            {
                return declaration.Dimensions == 0 ? TypeOf(declaration.Type) : null;
            }

            return _binder.GetEvaluatorFor(expression).Evaluate(expression) is not { } evaluated || (compilation.IsSlang && program.Structs.Any(s => s.Name == evaluated && s.Keyword.Text != "struct")) ? null
                : compilation.TypeSystem.TryDescribeNumeric(evaluated, out _) ? new ValueType(Kind.Numeric, evaluated)
                : _binder.IsStructType(evaluated) && !_binder.IsTemplateStruct(evaluated) ? new ValueType(Kind.Struct, evaluated)
                : null;
        }

        /// <summary>囲む構造体のフィールドの名前か。Slang では、関数と同じ名前のフィールドが優先される。</summary>
        private static bool IsMemberName(IdentifierExpressionSyntax identifier)
            => identifier.Ancestors().OfType<StructDeclarationSyntax>().Any(s => s.BaseType is not null || s.Fields.Any(f => f.Variables.Any(v => v.Name == identifier.Name)));

        /// <summary>変数・フィールド・配列の要素を宣言した型と、残っている配列の次元の数。</summary>
        private (TypeSyntax Type, int Dimensions)? DeclarationOf(ExpressionSyntax expression)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return DeclarationOf(parenthesized.Expression);

                case IdentifierExpressionSyntax identifier:
                    return _binder.ResolveName(identifier).Candidates is [{ Declarator: { } declarator }] ? Declared(declarator) : null;

                case ElementAccessExpressionSyntax element when DeclarationOf(element.Target) is { Dimensions: > 0 } array:
                    return (array.Type, array.Dimensions - 1);

                case MemberAccessExpressionSyntax member when DeclarationOf(member.Target) is { Dimensions: 0 } owner
                                                              && _binder.IsStructType(owner.Type.Name) && !_binder.IsTemplateStruct(owner.Type.Name)
                                                              && _binder.TryGetStructField(owner.Type.Name, member.Name, out VariableDeclaratorSyntax? field, out _):
                    return Declared(field);

                default:
                    return null;
            }

            static (TypeSyntax, int)? Declared(SyntaxNode declarator) => declarator switch
            {
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable => (declaration.Type, Ranks(variable.AllArrayRanks)),
                ParameterSyntax parameter => (parameter.Type, Ranks(parameter.AllArrayRanks)),
                _ => null,
            };

            static int Ranks(ImmutableArray<ShaderSyntaxToken> tokens)
            {
                int depth = 0;
                int count = 0;

                foreach (ShaderSyntaxToken token in tokens.IsDefaultOrEmpty ? [] : tokens)
                {
                    count += token.Kind == ShaderSyntaxKind.OpenBracketToken && depth == 0 ? 1 : 0;
                    depth += token.Kind == ShaderSyntaxKind.OpenBracketToken ? 1 : token.Kind == ShaderSyntaxKind.CloseBracketToken ? -1 : 0;
                }

                return count;
            }
        }
    }
}
