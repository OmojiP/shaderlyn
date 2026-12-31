using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

internal sealed partial class HlslTemplates
{
    /// <summary>テンプレートの引数の誤り。</summary>
    /// <param name="At">報告する位置。</param>
    /// <param name="Message">誤りの説明。</param>
    internal readonly record struct Problem(ShaderSyntaxToken At, string Message);

    /// <summary>求めた型の、要素の型か大きさの誤り。型そのものは求められる。</summary>
    /// <param name="At">報告する位置。</param>
    /// <param name="Kind">種類。</param>
    /// <param name="Message">誤りの説明。</param>
    /// <param name="IsTemplate">要素の型がテンプレートの構造体か。ほかのルールは、この場合を検査しない。</param>
    internal readonly record struct ElementProblem(ShaderSyntaxToken At, FindingKind Kind, string Message, bool IsTemplate = false);

    /// <summary>型を解決する。</summary>
    /// <returns>型。特定できない場合は <see langword="null"/>。</returns>
    internal HlslTemplateType? Resolve(TypeSyntax type, HlslTemplateBindings bindings, List<Problem>? problems = null, List<ElementProblem>? elements = null)
    {
        Reader reader = new(this, TokensOf(type), type, bindings, 0);
        HlslTemplateType? resolved = reader.ReadWholeType();
        problems?.AddRange(reader.Problems);
        elements?.AddRange(reader.Elements);
        return reader.Problems.Count > 0 ? null : resolved;
    }

    /// <summary>組み込みの型の要素に、その型を使用できない場合、その内容を返す。</summary>
    private string? DescribeElement(string resource, HlslTemplateType element)
    {
        bool numeric = ShapeOf(element) is not null;
        bool enumeration = element is { IsArray: false, Declaration: EnumDeclarationSyntax };

        if (ResourceElementTypeAnalyzer.IsNodeRecord(resource) && IsEmpty(element, 0))
        {
            return $"{resource} のレコードに、フィールドの存在しない構造体 ({element}) は使用できません。フィールドを 1 つ以上持つ構造体を使用してください";
        }

        if (ResourceElementTypeAnalyzer.IsNodeRecord(resource) && element.Declaration is not null && FindObject(element) is { } contained)
        {
            return $"{resource} のレコードに {element} は使用できません。リソース ({contained}) を含んでいます";
        }

        if (resource is "vector" or "matrix")
        {
            return element.Declaration is null && !numeric && !element.IsArray && !ResourceElementTypeAnalyzer.IsResource(element.Name) || (numeric && element.Name is not ("vector" or "matrix")) || enumeration
                ? null
                : $"{resource} の要素に {element} は使用できません。要素にはスカラーの型を使用してください";
        }

        if (resource is "ConstantBuffer" or "TextureBuffer")
        {
            return numeric || enumeration || element.IsArray ? $"{resource} の要素に {element} は使用できません。要素に使用できるのは構造体だけです" : null;
        }

        return ResourceElementTypeAnalyzer.DescribeElement(resource, element.IsArray, isObject: !element.IsArray && ResourceElementTypeAnalyzer.IsResource(element.Name), isStructure: !element.IsArray && element.Declaration is not null && !enumeration, ShapeOf(element), Is64Bit(element), element.ToString());

        static bool Is64Bit(HlslTemplateType type) => (type.Arguments is [{ Type: { } component }, ..] ? component : type).Name is "double" or "int64_t" or "uint64_t";
    }

    /// <summary>テンプレートの外に書いた型が、値を持つフィールドの存在しない構造体か。</summary>
    internal bool IsEmptyStructure(TypeSyntax type)
    {
        lock (_values)
        {
            return Resolve(type, HlslTemplateBindings.Empty) is { IsArray: false } resolved && IsEmpty(resolved, 0);
        }
    }

    /// <summary>値を持つフィールドが存在しない構造体か。特定できない場合は <see langword="false"/>。</summary>
    private bool IsEmpty(HlslTemplateType type, int depth)
        => depth < 8 && InstanceOf(type with { Dimensions = [] }) is { } instance
           && !instance.Structure.Members.OfType<StructDeclarationSyntax>().Any()
           && instance.Structure.Fields.All(f => f.HasModifier("static") || (Resolve(f.Type, instance.Bindings) is { } field && IsEmpty(field, depth + 1)))
           && (instance.Structure.BaseType is not { } parent || (Resolve(parent, instance.Bindings) is { } inherited && IsEmpty(inherited, depth + 1)));

    /// <summary>テンプレートの外に書いた型が含むリソースの型の名前。含まないか、特定できない場合は <see langword="null"/>。</summary>
    internal string? FindObject(TypeSyntax type)
    {
        lock (_values)
        {
            return Resolve(type, HlslTemplateBindings.Empty) is { } resolved ? FindObject(resolved)?.ToString() : null;
        }
    }

    /// <summary>構造体のフィールド 1 つ。</summary>
    /// <param name="Variable">フィールドの宣言。</param>
    /// <param name="Type">テンプレートの引数を当てはめた型。</param>
    /// <param name="Declarations">外側の構造体のフィールドから順に並べた宣言。最後は、フィールド自身の宣言。</param>
    internal readonly record struct ResolvedField(VariableDeclaratorSyntax Variable, HlslTemplateType Type, ImmutableArray<VariableDeclarationSyntax> Declarations);

    /// <summary>テンプレートの外に書いた型の、基底と入れ子の構造体を含むフィールドを、宣言の順に返す。構造体の配列の中は含まない。</summary>
    /// <param name="type">構造体の型。</param>
    /// <param name="ofElement">型の最初の型引数 (<c>NodeOutput&lt;T&gt;</c> の <c>T</c>) を対象にするか。</param>
    /// <returns>フィールド。型を特定できないか、構成によって異なる場合は <see langword="null"/>。</returns>
    internal ImmutableArray<ResolvedField>? FieldsOf(TypeSyntax type, bool ofElement = false)
    {
        lock (_values)
        {
            ImmutableArray<ResolvedField>.Builder fields = ImmutableArray.CreateBuilder<ResolvedField>();
            HlslTemplateType? resolved = Resolve(type, HlslTemplateBindings.Empty);
            resolved = ofElement ? resolved?.Arguments is [{ Type: { } element }, ..] ? element : null : resolved;
            return resolved is { IsArray: false, IsKnown: true } && Add(resolved, [], 0) ? fields.ToImmutable() : null;

            bool Add(HlslTemplateType owner, ImmutableArray<VariableDeclarationSyntax> path, int depth)
            {
                if (depth > 8 || InstanceOf(owner) is not { } instance || instance.Structure.Members.OfType<StructDeclarationSyntax>().Any())
                {
                    return false;
                }

                if (instance.Structure.BaseType is { } parent && !(Resolve(parent, instance.Bindings) is { } inherited && Add(inherited, path, depth + 1)))
                {
                    return false;
                }

                foreach (VariableDeclarationSyntax field in instance.Structure.Fields.Where(f => !f.HasModifier("static")))
                {
                    if (!_conditions.GetCondition(field).Equals(_conditions.GetCondition(instance.Structure)))
                    {
                        return false;
                    }

                    foreach (VariableDeclaratorSyntax variable in field.Variables)
                    {
                        if (DeclaredType(variable, instance.Bindings, 0) is not { } declared)
                        {
                            return false;
                        }

                        fields.Add(new ResolvedField(variable, declared, [.. path, field]));

                        if (declared is { IsArray: false, Declaration: StructDeclarationSyntax or TemplateDeclarationSyntax } && !Add(declared, [.. path, field], depth + 1))
                        {
                            return false;
                        }
                    }
                }

                return true;
            }
        }
    }

    /// <summary>型がリソースか、リソースのフィールドを含む構造体の場合に、そのリソースの型を返す。</summary>
    private HlslTemplateType? FindObject(HlslTemplateType type, int depth = 0)
        => type.Declaration is null
            ? ResourceElementTypeAnalyzer.IsContainedObject(type.Name) ? type with { Dimensions = [] } : null
            : depth < 8 && InstanceOf(type with { Dimensions = [] }) is { } instance
                ? instance.Structure.Fields.Where(f => !f.HasModifier("static")).Select(f => Resolve(f.Type, instance.Bindings) is { } field ? FindObject(field, depth + 1) : null).FirstOrDefault(f => f is not null)
                : null;

    /// <summary>宣言に書いた型と、名前の後ろの配列の次元から、型を求める。</summary>
    private HlslTemplateType? Declared(TypeSyntax type, ImmutableArray<ShaderSyntaxToken> ranks, SyntaxNode at, HlslTemplateBindings bindings, int depth, List<Problem>? problems = null)
    {
        Reader reader = new(this, TokensOf(type), at, bindings, depth);
        HlslTemplateType? element = reader.ReadWholeType();
        problems?.AddRange(reader.Problems);

        return element is null || ranks.IsDefaultOrEmpty ? element
            : new Reader(this, ranks, at, bindings, depth).ReadWholeDimensions() is { } dimensions ? element with { Dimensions = [.. dimensions, .. element.Dimensions] }
            : null;
    }

    /// <summary>定数式の値を求める。</summary>
    /// <returns>値。定数式でないか、特定できない場合は <see langword="null"/>。</returns>
    internal HlslTemplateValue? Evaluate(ImmutableArray<ShaderSyntaxToken> tokens, SyntaxNode at, HlslTemplateBindings bindings)
    {
        Reader reader = new(this, tokens, at, bindings, 0);
        return reader.ReadWholeValue() is { } value && reader.Problems.Count == 0 ? value : null;
    }

    /// <summary>数値の型を、書き方によらない形にする。数値の型でない場合は <see langword="null"/>。</summary>
    private HlslTemplateType? Numeric(string name)
    {
        if (name is "vector")
        {
            return Vector(HlslTemplateType.Of("float"), 4);
        }

        if (!_compilation.TypeSystem.TryDescribeNumeric(name, out ShaderNumericShape shape))
        {
            return null;
        }

        // 16 ビットの型が有効な場合、half と float16_t は同じ型である。
        HlslTemplateType element = HlslTemplateType.Of(shape.BaseName switch
        {
            "float32_t" => "float",
            "float64_t" => "double",
            "int32_t" => "int",
            "uint32_t" or "dword" => "uint",
            "float16_t" => "half",
            _ => shape.BaseName,
        });

        return shape.Kind switch
        {
            ShaderNumericKind.Scalar => element,
            ShaderNumericKind.Vector => Vector(element, shape.Rows * shape.Columns),
            _ => HlslTemplateType.Of("matrix", element, new HlslTemplateValue(shape.Rows, HlslTemplateValue.Integer), new HlslTemplateValue(shape.Columns, HlslTemplateValue.Integer)),
        };
    }

    /// <summary>変数の型。長さを省略した配列の長さは、初期化の値の数から求める。</summary>
    private HlslTemplateType? SizedType(SyntaxNode declaration, HlslTemplateBindings bindings, int depth)
    {
        if (DeclaredType(declaration, bindings, depth) is not { } type || !type.IsArray || type.Dimensions[0] is not null)
        {
            return DeclaredType(declaration, bindings, depth);
        }

        int? element = Components(type with { Dimensions = type.Dimensions.RemoveAt(0) });
        int? given = (declaration as VariableDeclaratorSyntax)?.Initializer is InitializerListExpressionSyntax list ? Count(list) : null;
        return element is > 0 && given is { } count && count % element == 0 ? type with { Dimensions = type.Dimensions.SetItem(0, count / element.Value) } : null;

        int? Count(ExpressionSyntax value) => value is InitializerListExpressionSyntax inner
            ? inner.Elements.Select(e => e.Node).OfType<ExpressionSyntax>().Aggregate((int?)0, (sum, e) => sum + Count(e))
            : TypeOf(value, bindings, depth + 1) is { } known ? Components(known) : null;
    }

    /// <summary>数値の型の成分の数。配列では、すべての要素の成分の数。</summary>
    private static int? Components(HlslTemplateType type)
        => ShapeOf(type with { Dimensions = [] }) is { } shape && type.Dimensions.All(d => d is not null) ? type.Dimensions.Aggregate(shape.Rows * shape.Columns, (total, d) => total * d!.Value) : null;

    /// <summary>数値の型と、その配列の <c>sizeof</c> の値。16 ビット以下の型の大きさは、コンパイラの設定で変わる。</summary>
    private static int? SizeOf(HlslTemplateType type)
        => Components(type) * ((type.Name is "vector" or "matrix" ? type.Arguments[0].Type!.Name : type.Name) switch
        {
            "bool" or "int" or "uint" or "float" or "uint8_t4_packed" or "int8_t4_packed" => 4,
            "double" or "int64_t" or "uint64_t" => 8,
            _ => null,
        });

    private static HlslTemplateType Vector(HlslTemplateType element, int count) => HlslTemplateType.Of("vector", element, new HlslTemplateValue(count, HlslTemplateValue.Integer));

    /// <summary>テンプレートの仮引数に、書いた引数と既定の引数を当てはめる。</summary>
    /// <param name="template">テンプレート。</param>
    /// <param name="arguments">書いた引数と、その最初のトークン。</param>
    /// <param name="name">テンプレートの名前のトークン。</param>
    /// <param name="outer">テンプレートを囲む宣言の引数。</param>
    /// <param name="problems">見つけた誤りの追加先。</param>
    /// <param name="depth">名前を解決した深さ。</param>
    /// <param name="partial">引数を実引数から推論する関数か。書いていない引数を誤りにしない。</param>
    /// <returns>当てはめた引数。特定できない場合は <see langword="null"/>。</returns>
    private HlslTemplateBindings? Bind(TemplateDeclarationSyntax template, IReadOnlyList<(HlslTemplateArgument Argument, ShaderSyntaxToken At)> arguments, ShaderSyntaxToken name, HlslTemplateBindings outer, List<Problem> problems, int depth, bool partial = false)
    {
        ImmutableArray<HlslTemplateParameter> parameters = HlslTemplateParameter.Read(template);

        // 可変個の仮引数は、最後に 1 つだけある場合に、残りの引数をすべて当てはめる。
        if (parameters.SkipLast(1).Any(p => p.IsPack))
        {
            return null;
        }

        if (parameters is [.., { IsPack: true } pack])
        {
            ImmutableArray<HlslTemplateArgument> rest = [.. arguments.Skip(parameters.Length - 1).Select(a => a.Argument)];

            if (rest.Any(a => !a.IsKnown || pack.IsType != a.Type is not null))
            {
                return null;
            }

            HlslTemplateBindings? leading = BindEach(template, parameters[..^1], [.. arguments.Take(parameters.Length - 1)], name, outer, problems, depth, partial);
            return partial ? leading : leading?.With(pack.Name, new HlslTemplateArgument(null) { Pack = rest });
        }

        return BindEach(template, parameters, arguments, name, outer, problems, depth, partial);
    }

    private HlslTemplateBindings? BindEach(TemplateDeclarationSyntax template, ImmutableArray<HlslTemplateParameter> parameters, IReadOnlyList<(HlslTemplateArgument Argument, ShaderSyntaxToken At)> arguments, ShaderSyntaxToken name, HlslTemplateBindings outer, List<Problem> problems, int depth, bool partial)
    {
        string kind = template.Declaration is FunctionDeclarationSyntax ? "関数" : "型";

        if (arguments.Count > parameters.Length)
        {
            problems.Add(new Problem(name, $"テンプレートの{kind} '{name.Text}' の引数が多すぎます。引数は {parameters.Length} 個です"));
            return null;
        }

        HlslTemplateBindings bindings = outer;

        for (int i = 0; i < parameters.Length; i++)
        {
            HlslTemplateParameter parameter = parameters[i];
            string display = parameter.IsNamed ? $" ({parameter.Name}) " : string.Empty;
            HlslTemplateArgument argument;

            if (i < arguments.Count)
            {
                (argument, ShaderSyntaxToken at) = arguments[i];

                if (parameter.IsType && (argument.Value is not null || argument.Placeholder is not null))
                {
                    problems.Add(new Problem(at, $"テンプレートの{kind} '{name.Text}' の第 {i + 1} 引数{display}には、型を指定してください"));
                    return null;
                }

                if (!parameter.IsType && argument.Type is not null)
                {
                    problems.Add(new Problem(at, $"テンプレートの{kind} '{name.Text}' の第 {i + 1} 引数{display}には、型でなく値を指定してください"));
                    return null;
                }

                if (!parameter.IsType && argument.Value is { } value)
                {
                    HlslTemplateType? expected = new Reader(this, parameter.ValueType, template, bindings, depth + 1).ReadWholeType();

                    if (value.IsFloating)
                    {
                        problems.Add(new Problem(at, $"テンプレートの{kind} '{name.Text}' の第 {i + 1} 引数{display}に、浮動小数の値は指定できません。整数か列挙子を指定してください"));
                        return null;
                    }

                    // 列挙型の仮引数には、同じ列挙型の値だけを指定できる。
                    if (expected is { Declaration: EnumDeclarationSyntax } && value.Type.Key != expected.Key)
                    {
                        problems.Add(new Problem(at, $"テンプレートの{kind} '{name.Text}' の第 {i + 1} 引数{display}には、列挙型 {expected} の値を指定してください"));
                        return null;
                    }

                    argument = expected is null ? default(HlslTemplateArgument) : value.ConvertTo(expected);
                }
            }
            else if (!parameter.Default.IsEmpty)
            {
                Reader reader = new(this, parameter.Default, template, bindings, depth + 1);
                argument = parameter.IsType
                    ? new HlslTemplateArgument(reader.ReadWholeType())
                    : reader.ReadWholeValue() is { } value && new Reader(this, parameter.ValueType, template, bindings, depth + 1).ReadWholeType() is { } type ? value.ConvertTo(type) : default(HlslTemplateArgument);
            }
            else if (partial)
            {
                continue;
            }
            else
            {
                problems.Add(new Problem(name, $"テンプレートの{kind} '{name.Text}' の引数が不足しています。第 {i + 1} 引数{display}を指定してください"));
                return null;
            }

            bindings = bindings.With(parameter.Name, argument);
        }

        return bindings;
    }

    /// <summary><c>static const</c> の変数か列挙子の値を求める。</summary>
    private HlslTemplateValue? ValueOf(SyntaxNode declaration, HlslTemplateBindings bindings, int depth)
    {
        (SyntaxNode, string) key = (declaration, bindings.Key);

        if (_values.TryGetValue(key, out HlslTemplateValue? known))
        {
            return known;
        }

        if (depth > MaxDepth || !_evaluating.Add(key))
        {
            return null;
        }

        HlslTemplateValue? value = Compute();
        _evaluating.Remove(key);
        _values[key] = value;
        return value;

        HlslTemplateValue? Compute()
        {
            switch (declaration)
            {
                case EnumMemberSyntax { Parent: EnumDeclarationSyntax enumeration } member:
                    HlslTemplateType type = EnumType(enumeration, bindings);
                    int index = enumeration.Members.IndexOf(member);

                    if (member.Value is { } written)
                    {
                        return new Reader(this, TokensOf(written), member, bindings, depth + 1).ReadWholeValue() is { } explicitly ? new HlslTemplateValue(explicitly.Number, type) { EnumeratorName = member.Name } : null;
                    }

                    return index == 0 ? new HlslTemplateValue(0, type) { EnumeratorName = member.Name }
                        : ValueOf(enumeration.Members[index - 1], bindings, depth + 1) is { } previous ? new HlslTemplateValue(previous.Number + 1, type) { EnumeratorName = member.Name }
                        : null;

                case VariableDeclaratorSyntax { Initializer: { } initializer, IsArray: false, Parent: VariableDeclarationSyntax variables } when IsConstant(variables):
                    return new Reader(this, TokensOf(variables.Type), variables, bindings, depth + 1).ReadWholeType() is { } declared
                           && (declared.Declaration is EnumDeclarationSyntax || declared.Arguments.IsEmpty && declared.Declaration is null)
                           && new Reader(this, TokensOf(initializer), variables, bindings, depth + 1).ReadWholeValue() is { } result
                        ? result.ConvertTo(declared)
                        : null;

                default:
                    return null;
            }
        }
    }

    /// <summary>値を定数式に使用できる変数か。関数の外の変数には <c>static</c> も必要である。</summary>
    private static bool IsConstant(VariableDeclarationSyntax declaration)
        => (declaration.HasModifier("const") || declaration.Type.ModifierTokens.Any(t => t.Text == "const"))
           && (declaration.HasModifier("static") || declaration.Ancestors().Any(a => a is BlockStatementSyntax));

    private static HlslTemplateType EnumType(EnumDeclarationSyntax enumeration, HlslTemplateBindings bindings)
        => HlslTemplateType.Of(QualifiedName(enumeration, enumeration.Name, bindings)) with { Declaration = enumeration, Outer = bindings };

    /// <summary>宣言した型の、外側の名前空間と型で修飾した名前。</summary>
    private static string QualifiedName(SyntaxNode declaration, string name, HlslTemplateBindings bindings)
    {
        string owner = declaration.Ancestors().OfType<StructDeclarationSyntax>().Any() && bindings.This is { } outer ? outer.Key : PathOf(declaration);
        string unique = name.Length > 0 ? name : $"#{declaration.GetHashCode().ToString(CultureInfo.InvariantCulture)}";
        return owner.Length == 0 ? unique : $"{owner}::{unique}";
    }

    /// <summary>トークンの並びから、型と定数式を読み取る。</summary>
    private sealed class Reader(HlslTemplates owner, ImmutableArray<ShaderSyntaxToken> tokens, SyntaxNode at, HlslTemplateBindings bindings, int depth)
    {
        private int _index;

        /// <summary><c>&gt;&gt;</c> の片方だけで、内側の山括弧を閉じたか。</summary>
        private bool _halfClosed;

        /// <summary>テンプレートの引数の中にあり、<c>&gt;</c> を比較の演算子として扱わないか。</summary>
        private bool _stopsAtAngle;

        /// <summary>特定できない名前のため、続きの構文を決められないか。</summary>
        private bool _lost;

        /// <summary>見つけた誤り。</summary>
        public List<Problem> Problems { get; } = [];

        /// <summary>要素の型と大きさの誤り。型そのものは求められる。</summary>
        public List<ElementProblem> Elements { get; } = [];

        private ShaderSyntaxToken? Current => _index < tokens.Length ? tokens[_index] : null;

        private ShaderSyntaxToken? Next => _index + 1 < tokens.Length ? tokens[_index + 1] : null;

        private enum Kind
        {
            Unknown,
            Type,
            Value,
            Namespace,
            Function,
        }

        private readonly record struct Entity(Kind Kind, HlslTemplateArgument Argument = default, string Path = "");

        /// <summary>並び全体を型として読む。</summary>
        public HlslTemplateType? ReadWholeType() => depth <= MaxDepth && ReadType(out HlslTemplateType? type) && !_lost && Current is null ? type : null;

        /// <summary>並び全体を定数式として読む。</summary>
        public HlslTemplateValue? ReadWholeValue() => depth <= MaxDepth && ReadConditional() is { } value && !_lost && Current is null ? value : null;

        /// <summary>特殊化の名前の後ろの、山括弧を含む引数を読む。</summary>
        public ImmutableArray<HlslTemplateArgument>? ReadSpecialization()
            => depth <= MaxDepth && ReadArguments() is { } arguments && Problems.Count == 0 && Current is null ? [.. arguments.Select(a => a.Argument)] : null;

        /// <summary>関数に書いた、山括弧を含まない引数を読む。</summary>
        public List<(HlslTemplateArgument Argument, ShaderSyntaxToken At)>? ReadList()
        {
            List<(HlslTemplateArgument, ShaderSyntaxToken)> arguments = [];
            _stopsAtAngle = true;

            while (Current is { } first)
            {
                if (ReadArgument() is not { } argument)
                {
                    return null;
                }

                arguments.Add((argument, first));

                if (Current is not null && !Take(","))
                {
                    return null;
                }
            }

            return arguments;
        }

        private bool Take(string text)
        {
            if (Current?.Text != text)
            {
                return false;
            }

            _index++;
            return true;
        }

        /// <summary>内側の山括弧を閉じる。<c>&gt;&gt;</c> は 2 つ分として扱う。</summary>
        private bool CloseAngle()
        {
            if (Current?.Text == ">>" && !_halfClosed)
            {
                _halfClosed = true;
                return true;
            }

            if (Current?.Text is ">" or ">>")
            {
                _halfClosed = false;
                _index++;
                return true;
            }

            // 構文木では、外側の型の >> が内側の山括弧も閉じる。
            return false;
        }

        /// <summary>山括弧で囲んだ引数を読む。</summary>
        private List<(HlslTemplateArgument Argument, ShaderSyntaxToken At)>? ReadArguments()
        {
            List<(HlslTemplateArgument, ShaderSyntaxToken)> arguments = [];
            bool outer = _stopsAtAngle;
            _stopsAtAngle = true;

            try
            {
                if (!Take("<"))
                {
                    return null;
                }

                if (CloseAngle())
                {
                    return arguments;
                }

                while (true)
                {
                    if (Current is not { } first || ReadArgument() is not { } argument)
                    {
                        _lost = true;
                        return null;
                    }

                    arguments.Add((argument, first));

                    if (Take(","))
                    {
                        continue;
                    }

                    if (CloseAngle())
                    {
                        return arguments;
                    }

                    _lost = true;
                    return null;
                }
            }
            finally
            {
                _stopsAtAngle = outer;
            }
        }

        private bool AtArgumentEnd => Current is null || Current.Text is "," or ">" or ">>";

        /// <summary>引数 1 つを読む。</summary>
        /// <returns>引数。続きの構文を決められない場合は <see langword="null"/>。</returns>
        private HlslTemplateArgument? ReadArgument()
        {
            if (Current is { Kind: ShaderSyntaxKind.StringLiteralToken } text)
            {
                Problems.Add(new Problem(text, "テンプレートの引数に文字列は指定できません。型か、整数の定数式を指定してください"));
                _index++;
                return default(HlslTemplateArgument);
            }

            (int index, bool half, int problems) = (_index, _halfClosed, Problems.Count);

            if (ReadType(out HlslTemplateType? type) && !_lost && AtArgumentEnd)
            {
                return new HlslTemplateArgument(type);
            }

            (_index, _halfClosed, _lost) = (index, half, false);
            Problems.RemoveRange(problems, Problems.Count - problems);

            // 値の仮引数をそのまま渡す場合は、まだ決まっていない値として扱う。
            if (Current is { Kind: ShaderSyntaxKind.IdentifierToken } name && (_index + 1 >= tokens.Length || tokens[_index + 1].Text is "," or ">" or ">>")
                && owner.Lookup(name.Text, at, bindings) is { Argument: { Placeholder: not null } placeholder })
            {
                _index++;
                return placeholder;
            }

            HlslTemplateValue? value = ReadConditional();

            if (!_lost && AtArgumentEnd)
            {
                return value is { } known ? known : default(HlslTemplateArgument);
            }

            // 特定できない名前の < は、比較か引数の並びかを決められない。
            (_index, _halfClosed, _lost) = (index, half, false);
            int parentheses = 0;

            while (Current is { } skipped && !(parentheses == 0 && AtArgumentEnd))
            {
                if (skipped.Text == "<" && parentheses == 0)
                {
                    _lost = true;
                    return null;
                }

                parentheses += skipped.Text switch { "(" => 1, ")" => -1, _ => 0 };
                _index++;
            }

            return default(HlslTemplateArgument);
        }

        /// <summary>型を読む。</summary>
        /// <param name="type">型。特定できない場合は <see langword="null"/>。</param>
        /// <returns>型を表す書き方か。特定できない名前の場合も <see langword="true"/>。</returns>
        private bool ReadType(out HlslTemplateType? type)
        {
            type = null;
            bool unsigned = false;

            while (Current is { Text: "const" or "typename" or "unsigned" or "struct" or "class" or "enum" or "row_major" or "column_major" or "snorm" or "unorm" or "precise" or "groupshared" } modifier)
            {
                unsigned |= modifier.Text == "unsigned";
                _index++;
            }

            if (unsigned && Current?.Text != "int")
            {
                type = HlslTemplateValue.Unsigned;
                return true;
            }

            if (Current is not { Kind: ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.ColonColonToken })
            {
                return false;
            }

            Entity entity = ReadName();

            if (_lost)
            {
                return true;
            }

            if (entity.Kind is not (Kind.Type or Kind.Unknown))
            {
                return false;
            }

            type = unsigned ? HlslTemplateValue.Unsigned : entity.Argument.Type;

            // 行列のハンドルの属性 ([[__LinAlgMatrix_Attributes(…)]]) は、型の一部である。
            if (Current?.Kind == ShaderSyntaxKind.OpenBracketToken && Next?.Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                type = ReadAnnotation() is { } arguments && type is { Name: "__builtin_LinAlgMatrix" } ? type with { Arguments = arguments } : null;
            }

            ImmutableArray<int?> dimensions = ReadDimensions();

            if (_lost)
            {
                return true;
            }

            // 配列の別名の配列では、後から書いた長さが外側の次元になる。
            type = type is null ? null : type with { Dimensions = [.. dimensions, .. type.Dimensions] };

            if (Current?.Text is "&" or "*")
            {
                (type, _) = (null, _index++);
            }

            return true;
        }

        /// <summary>並び全体を、配列の次元 (<c>[2][N]</c>) として読む。</summary>
        public ImmutableArray<int?>? ReadWholeDimensions() => ReadDimensions() is var dimensions && !_lost && Current is null ? dimensions : null;

        private ImmutableArray<int?> ReadDimensions()
        {
            ImmutableArray<int?>.Builder dimensions = ImmutableArray.CreateBuilder<int?>();

            while (Current?.Kind == ShaderSyntaxKind.OpenBracketToken)
            {
                _index++;
                bool outer = _stopsAtAngle;
                _stopsAtAngle = false;
                ShaderSyntaxToken? first = Current;
                HlslTemplateValue? length = first?.Kind != ShaderSyntaxKind.CloseBracketToken ? ReadConditional() : null;
                dimensions.Add(length is { } value ? (int)value.Number : null);
                _stopsAtAngle = outer;

                if (length is { Number: < 0 })
                {
                    Elements.Add(new ElementProblem(first!, FindingKind.ArraySize, $"配列の大きさに {length} は指定できません。1 以上の値を指定してください"));
                }

                if (!Take("]"))
                {
                    _lost = true;
                    break;
                }
            }

            return dimensions.ToImmutable();
        }

        /// <summary>型の後ろの二重角括弧の属性の引数を読む。</summary>
        private ImmutableArray<HlslTemplateArgument>? ReadAnnotation()
        {
            _index += 2;
            ImmutableArray<HlslTemplateArgument>.Builder arguments = ImmutableArray.CreateBuilder<HlslTemplateArgument>();
            bool recognized = Take("__LinAlgMatrix_Attributes") && Take("(");
            bool outer = _stopsAtAngle;
            _stopsAtAngle = false;

            while (recognized && Current is { } && !Take(")"))
            {
                arguments.Add(ReadConditional() is { } value ? value : default(HlslTemplateArgument));
                recognized = !_lost && (Current?.Text == ")" || Take(","));
            }

            _stopsAtAngle = outer;

            while (Current is { } && !(Current.Kind == ShaderSyntaxKind.CloseBracketToken && Next?.Kind == ShaderSyntaxKind.CloseBracketToken))
            {
                _index++;
            }

            _index += 2;
            _lost &= !recognized;
            return recognized ? arguments.ToImmutable() : null;
        }

        /// <summary><c>::</c> で修飾した名前を読む。</summary>
        private Entity ReadName()
        {
            bool global = Take("::");
            ShaderSyntaxToken name = tokens[_index++];
            Named? found = global
                ? owner.FindIn(string.Empty, name.Text, []) is { Count: > 0 } nodes ? new Named(nodes, HlslTemplateBindings.Empty) : null
                : owner.Lookup(name.Text, at, bindings);
            Entity entity = found is { } named ? Interpret(name, named) : BuiltIn(name);

            while (!_lost && Current?.Kind == ShaderSyntaxKind.ColonColonToken)
            {
                _index++;
                Take("template");

                if (Current is not { Kind: ShaderSyntaxKind.IdentifierToken } member)
                {
                    _lost = true;
                    break;
                }

                _index++;
                entity = Member(entity, member);
            }

            return entity;
        }

        private Entity Member(Entity target, ShaderSyntaxToken name)
        {
            Named? found = null;

            if (target.Kind == Kind.Namespace)
            {
                found = owner.FindIn(target.Path, name.Text, []) is { Count: > 0 } nodes ? new Named(nodes, HlslTemplateBindings.Empty) : null;
            }
            else if (target is { Kind: Kind.Type, Argument.Type: { IsArray: false } type })
            {
                if (type.Declaration is EnumDeclarationSyntax enumeration)
                {
                    found = enumeration.Members.FirstOrDefault(m => m.Name == name.Text) is { } member ? new Named([member], type.Outer) : new Named([], type.Outer) { IsMissing = true };
                }
                else if (owner.InstanceOf(type) is { } instance)
                {
                    found = owner.MemberOf(instance.Structure, instance.Bindings, name.Text, 0);
                }

                if (found is { IsMissing: true })
                {
                    Problems.Add(new Problem(name, $"{type} に '{name.Text}' は存在しません"));
                    return default;
                }
            }

            if (found is not { } named)
            {
                _lost |= Current?.Text == "<";
                return default;
            }

            return Interpret(name, named);
        }

        /// <summary>宣言した名前が表すものを求める。テンプレートの場合は、続く引数も読む。</summary>
        private Entity Interpret(ShaderSyntaxToken name, Named named)
        {
            if (named.Argument is { } argument)
            {
                _lost |= argument is { Type: null, Value: null, Placeholder: null } && Current?.Text == "<";
                return argument.Type is not null ? new Entity(Kind.Type, argument) : argument.Value is not null || argument.Placeholder is not null ? new Entity(Kind.Value, argument) : default;
            }

            if (named.Nodes.Count == 0 || !named.Nodes.All(owner.AlwaysExists))
            {
                _lost |= Current?.Text == "<";
                return default;
            }

            if (named.Nodes.All(n => n is FunctionDeclarationSyntax or TemplateDeclarationSyntax { Declaration: FunctionDeclarationSyntax }))
            {
                return new Entity(Kind.Function);
            }

            switch (named.Nodes[0])
            {
                case NamespaceDeclarationSyntax space:
                    return new Entity(Kind.Namespace, Path: string.Join("::", new[] { PathOf(space), space.Name }.Where(p => p.Length > 0)));

                case TemplateDeclarationSyntax:
                    return Instantiate(name, named);

                case StructDeclarationSyntax when Current?.Text == "<":
                    _lost = true;
                    return default;

                case StructDeclarationSyntax structure when named.Nodes is [_]:
                    return bindings.This is { } own && ReferenceEquals(own.Declaration, structure)
                        ? new Entity(Kind.Type, own)
                        : new Entity(Kind.Type, HlslTemplateType.Of(QualifiedName(structure, structure.Name, named.Bindings)) with { Declaration = structure, Outer = named.Bindings });

                case EnumDeclarationSyntax enumeration when named.Nodes is [_]:
                    return new Entity(Kind.Type, EnumType(enumeration, named.Bindings));

                // 前方宣言だけの構造体。
                case IncompleteDeclarationSyntax forward when IsForward(forward) && named.Nodes is [_]:
                    return new Entity(Kind.Type, HlslTemplateType.Of(QualifiedName(forward, NameOf(forward)!, named.Bindings)) with { Declaration = forward, Outer = named.Bindings });

                case EnumMemberSyntax or VariableDeclaratorSyntax when named.Nodes is [{ } single]:
                    if (single is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variables } variable && !IsConstant(variables))
                    {
                        // 変数の値は、定数式に使用できない。
                        if (_stopsAtAngle && AtArgumentEnd)
                        {
                            Problems.Add(new Problem(name, $"テンプレートの引数に、変数 '{variable.Name}' の値は指定できません。リテラルか static const の整数を指定してください"));
                        }

                        return new Entity(Kind.Value);
                    }

                    return owner.ValueOf(single, named.Bindings, depth + 1) is { } value ? new Entity(Kind.Value, value) : new Entity(Kind.Value);

                case ParameterSyntax parameter:
                    if (_stopsAtAngle && AtArgumentEnd)
                    {
                        Problems.Add(new Problem(name, $"テンプレートの引数に、仮引数 '{parameter.Name}' の値は指定できません。リテラルか static const の整数を指定してください"));
                    }

                    return new Entity(Kind.Value);

                case { } alias when named.Nodes.Count == 1 && AliasTokens(alias) is { } aliased:
                    return new Reader(owner, aliased, alias, named.Bindings, depth + 1).ReadWholeType() is { } type ? new Entity(Kind.Type, type) : new Entity(Kind.Unknown);

                default:
                    _lost |= Current?.Text == "<";
                    return default;
            }
        }

        /// <summary>構造体か別名のテンプレートの引数を読み、型を作る。</summary>
        private Entity Instantiate(ShaderSyntaxToken name, Named named)
        {
            TemplateDeclarationSyntax[] general = [.. named.Nodes.OfType<TemplateDeclarationSyntax>().Where(t => t.Declaration is not StructDeclarationSyntax { SpecializationTokens.IsEmpty: false })];
            bool written = Current?.Text == "<";

            if (general is not [{ } template])
            {
                _lost |= written;
                return default;
            }

            // 自分の中では、引数を省略した名前が自分を表す。
            if (!written && (ReferenceEquals(template, at) || at.Ancestors().Any(a => ReferenceEquals(a, template) || named.Nodes.Contains(a))))
            {
                return bindings.This is { } own && ReferenceEquals(own.Declaration, template) ? new Entity(Kind.Type, own) : default;
            }

            List<(HlslTemplateArgument Argument, ShaderSyntaxToken At)>? arguments = written ? ReadArguments() : [];

            if (arguments is null)
            {
                return default;
            }

            int before = Problems.Count;

            if (owner.Bind(template, arguments, name, named.Bindings, Problems, depth) is not { } bound)
            {
                return new Entity(Problems.Count > before ? Kind.Type : Kind.Unknown);
            }

            if (AliasTokens(template.Declaration) is { } aliased)
            {
                return new Reader(owner, aliased, template, bound, depth + 1).ReadWholeType() is { } type ? new Entity(Kind.Type, type) : new Entity(Kind.Unknown);
            }

            return new Entity(Kind.Type, new HlslTemplateType(
                QualifiedName(template, NameOf(template.Declaration)!, named.Bindings),
                [.. HlslTemplateParameter.Read(template).Select(p => bound.Values[p.Name])],
                [])
            {
                Declaration = template,
                Outer = named.Bindings,
            });
        }

        /// <summary>組み込みの型と名前を求める。</summary>
        private Entity BuiltIn(ShaderSyntaxToken name)
        {
            if (name.Text is "vector" or "matrix" && Current?.Text == "<")
            {
                int before = Problems.Count;

                if (ReadArguments() is not { Count: > 0 } arguments)
                {
                    return default;
                }

                // 要素の数に書いた変数は、VectorTypeArgumentAnalyzer が報告する。
                Problems.RemoveRange(before, Problems.Count - before);
                HlslTemplateArgument[] given = [.. arguments.Select(a => a.Argument)];
                CheckElement(name.Text, arguments);
                HlslTemplateArgument four = new HlslTemplateValue(4, HlslTemplateValue.Integer);

                return new Entity(Kind.Type, HlslTemplateType.Of(name.Text, name.Text == "vector" ? [given[0], given.ElementAtOrDefault(1) is var count && given.Length > 1 ? count : four] : [given[0], given.Length > 1 ? given[1] : four, given.Length > 2 ? given[2] : four]));
            }

            // 8 ビットの値 4 つを詰めた型は、uint と別の型である。void は、enable_if の引数に使用する。
            if ((name.Text is "uint8_t4_packed" or "int8_t4_packed" or "void" ? HlslTemplateType.Of(name.Text) : owner.Numeric(name.Text)) is { } numeric)
            {
                return new Entity(Kind.Type, numeric);
            }

            if (name.Text is "true" or "false")
            {
                return new Entity(Kind.Value, HlslTemplateValue.Of(name.Text == "true"));
            }

            if (owner._compilation.TypeSystem.ForTree(owner._program.Tree).IsBuiltInTypeName(name.Text) || ResourceElementTypeAnalyzer.IsResource(name.Text) || ResourceElementTypeAnalyzer.IsNodeRecord(name.Text) || name.Text == "__builtin_LinAlgMatrix")
            {
                List<(HlslTemplateArgument Argument, ShaderSyntaxToken At)>? arguments = Current?.Text == "<" ? ReadArguments() : [];

                CheckElement(name.Text, arguments);

                // 要素の型を省略したテクスチャとバッファの要素は float4 である。
                return arguments is null ? default : new Entity(Kind.Type, HlslTemplateType.Of(
                    name.Text,
                    arguments.Count == 0 && (name.Text is "Buffer" || (name.Text.StartsWith("Texture", StringComparison.Ordinal) && name.Text != "TextureBuffer")) ? [Vector(HlslTemplateType.Of("float"), 4)] : [.. arguments.Select(a => a.Argument)]));
            }

            _lost |= Current?.Text == "<";
            return default;
        }

        private void CheckElement(string resource, List<(HlslTemplateArgument Argument, ShaderSyntaxToken At)>? arguments)
        {
            if (arguments is not [var (first, token), .. var rest])
            {
                return;
            }

            if (first.Type is { IsKnown: true } element && owner.DescribeElement(resource, element) is { } message)
            {
                Elements.Add(new ElementProblem(token, resource is "vector" or "matrix" ? FindingKind.VectorElement : FindingKind.ResourceElement, message, element.Declaration is TemplateDeclarationSyntax));
                return;
            }

            // シェーダーモデル 6.9 以降の DXC は、長いベクトルを受け付ける。
            int maximum = resource == "vector" ? VectorTypeArgumentAnalyzer.MaximumLength(owner._compilation, owner._program) : 4;

            foreach ((HlslTemplateArgument count, ShaderSyntaxToken at) in resource is "vector" or "matrix" ? rest : [])
            {
                if (count.Value is { } value && (value.Number < 1 || value.Number > maximum))
                {
                    Elements.Add(new ElementProblem(at, FindingKind.VectorElement, $"{resource} の{(resource == "vector" ? "要素の数" : "行と列の数")}に {value} は指定できません。1 以上 {maximum} 以下の値を指定してください"));
                }
            }
        }

        private HlslTemplateValue? ReadConditional()
        {
            HlslTemplateValue? condition = ReadBinary(0);

            if (!Take("?"))
            {
                return condition;
            }

            HlslTemplateValue? whenTrue = ReadConditional();

            if (!Take(":"))
            {
                _lost = true;
                return null;
            }

            HlslTemplateValue? whenFalse = ReadConditional();
            return condition is not { } known ? null : known.Number != 0 ? whenTrue : whenFalse;
        }

        private HlslTemplateValue? ReadBinary(int minimum)
        {
            HlslTemplateValue? left = ReadUnary();

            while (!_lost && Current is { } symbol && !(_stopsAtAngle && symbol.Text is ">" or ">>") && Precedence(symbol.Text) is var precedence && precedence > minimum)
            {
                _index++;
                left = Apply(symbol.Text, left, ReadBinary(precedence));
            }

            return left;
        }

        private HlslTemplateValue? ReadUnary()
        {
            if (Current is { Text: "+" or "-" or "~" or "!" } symbol)
            {
                _index++;

                if (ReadUnary() is not { } operand)
                {
                    return null;
                }

                return symbol.Text switch
                {
                    "!" => HlslTemplateValue.Of(operand.Number == 0),
                    "~" when !operand.IsFloating => new HlslTemplateValue(~(long)operand.Number, Arithmetic(operand.Type)).ConvertTo(Arithmetic(operand.Type)),
                    "-" => new HlslTemplateValue(-operand.Number, Arithmetic(operand.Type)).ConvertTo(Arithmetic(operand.Type)),
                    "+" => operand,
                    _ => null,
                };
            }

            if (Current?.Kind == ShaderSyntaxKind.OpenParenToken)
            {
                return ReadParenthesized();
            }

            switch (Current)
            {
                case { Kind: ShaderSyntaxKind.NumericLiteralToken } literal:
                    _index++;
                    return Literal(literal);

                case { Text: "sizeof" }:
                    return ReadSize();

                case { Kind: ShaderSyntaxKind.IdentifierToken or ShaderSyntaxKind.ColonColonToken }:
                    Entity entity = ReadName();

                    // 関数の呼び出しと、型のコンストラクターの値は求めない。
                    if (_lost || Current is { Kind: ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.DotToken or ShaderSyntaxKind.OpenBracketToken } || (Current?.Text == "<" && entity.Kind == Kind.Function))
                    {
                        _lost = true;
                        return null;
                    }

                    return entity.Kind == Kind.Value ? entity.Argument.Value : null;

                default:
                    _lost = true;
                    return null;
            }
        }

        /// <summary>型か変数の <c>sizeof</c> と、可変個の仮引数に当てはめた引数の数 (<c>sizeof...(Ts)</c>) を読む。</summary>
        private HlslTemplateValue? ReadSize()
        {
            _index++;

            if (_index + 5 < tokens.Length && tokens[_index].Kind == ShaderSyntaxKind.DotToken)
            {
                string pack = tokens[_index + 4].Text;
                _index += 6;
                return bindings.Values.TryGetValue(pack, out HlslTemplateArgument expanded) && !expanded.Pack.IsDefault ? new HlslTemplateValue(expanded.Pack.Length, HlslTemplateValue.Unsigned) : null;
            }

            int start = _index;
            int depth = 0;

            do
            {
                depth += Current?.Text switch { "(" => 1, ")" => -1, _ => 0 };
                _index++;
            }
            while (Current is not null && depth > 0);

            if (depth != 0 || _index - start < 3)
            {
                _lost = true;
                return null;
            }

            ImmutableArray<ShaderSyntaxToken> operand = tokens[(start + 1)..(_index - 1)];

            if (operand is [{ Kind: ShaderSyntaxKind.DotToken }, ..])
            {
                return null;
            }

            HlslTemplateType? type = operand is [{ Kind: ShaderSyntaxKind.IdentifierToken } name] && owner.Lookup(name.Text, at, bindings) is { Argument: null, Nodes: [VariableDeclaratorSyntax or ParameterSyntax] } named
                ? owner.SizedType(named.Nodes[0], named.Bindings, depth + 1)
                : new Reader(owner, operand, at, bindings, depth + 1).ReadWholeType();

            return type is not null && SizeOf(type) is { } size ? new HlslTemplateValue(size, HlslTemplateType.Of("uint")) : null;
        }

        /// <summary>括弧で囲んだ式か、型変換を読む。</summary>
        private HlslTemplateValue? ReadParenthesized()
        {
            (int index, bool half, int problems, bool outer) = (_index, _halfClosed, Problems.Count, _stopsAtAngle);
            _index++;
            _stopsAtAngle = false;

            try
            {
                if (ReadType(out HlslTemplateType? type) && !_lost && type is not null && Take(")"))
                {
                    _stopsAtAngle = outer;
                    return ReadUnary() is { } operand && type.Arguments.IsEmpty ? operand.ConvertTo(type) : null;
                }

                (_index, _halfClosed, _lost) = (index + 1, half, false);
                Problems.RemoveRange(problems, Problems.Count - problems);
                HlslTemplateValue? inner = ReadConditional();
                _lost |= !Take(")");
                return inner;
            }
            finally
            {
                _stopsAtAngle = outer;
            }
        }

        private HlslTemplateValue? Literal(ShaderSyntaxToken token)
        {
            string type = ShaderLiteral.GetTypeName(token) ?? string.Empty;
            bool plain = ShaderLiteral.GetSuffix(token).Length == 0;

            if (type is "int" or "uint")
            {
                // 0 で始まる整数は 8 進数である。構成によって値が変わる定数は、特定できない値として扱う。
                return token.Text is ['0', >= '0' and <= '9', ..] || at is not ShaderSyntaxNode node || owner._binder.GetLiteralValues(token, node) is not [{ Value: var number }]
                    ? null
                    : new HlslTemplateValue(number, plain ? HlslTemplateValue.LiteralInteger : HlslTemplateType.Of(type));
            }

            return type.Length > 0 && owner._binder.GetFloatingLiteral(token) is { } real
                ? new HlslTemplateValue(real, plain ? HlslTemplateValue.LiteralFloat : HlslTemplateType.Of(type))
                : null;
        }

        /// <summary>演算の結果の型を決めるための、値の型。<c>bool</c> と列挙型は整数として計算する。</summary>
        private static HlslTemplateType Arithmetic(HlslTemplateType type) => type.Name is "bool" || type.Declaration is not null ? HlslTemplateValue.Integer : type;

        private static HlslTemplateValue? Apply(string symbol, HlslTemplateValue? first, HlslTemplateValue? second)
        {
            // 片方だけで結果が決まる論理演算。
            if (symbol == "&&" && (first is { Number: 0 } || second is { Number: 0 }))
            {
                return HlslTemplateValue.Of(false);
            }

            if (symbol == "||" && (first is { Number: not 0 } || second is { Number: not 0 }))
            {
                return HlslTemplateValue.Of(true);
            }

            if (first is not { } left || second is not { } right)
            {
                return null;
            }

            HlslTemplateType a = Arithmetic(left.Type);
            HlslTemplateType b = Arithmetic(right.Type);
            HlslTemplateType type = left.IsFloating || right.IsFloating ? (left.IsFloating ? a : b)
                : a.Name is "int64_t" or "uint64_t" ? a
                : b.Name is "int64_t" or "uint64_t" ? b
                : a.Name == "uint" || b.Name == "uint" ? HlslTemplateValue.Unsigned
                : a.Name == "literal int" ? b
                : a;
            (double x, double y) = (left.ConvertTo(type).Number, right.ConvertTo(type).Number);
            bool floating = left.IsFloating || right.IsFloating;

            switch (symbol)
            {
                case "&&": return HlslTemplateValue.Of(true);
                case "||": return HlslTemplateValue.Of(false);
                case "==": return HlslTemplateValue.Of(x == y);
                case "!=": return HlslTemplateValue.Of(x != y);
                case "<": return HlslTemplateValue.Of(x < y);
                case ">": return HlslTemplateValue.Of(x > y);
                case "<=": return HlslTemplateValue.Of(x <= y);
                case ">=": return HlslTemplateValue.Of(x >= y);
            }

            if (floating || Math.Abs(x) > int.MaxValue * 2.0 || Math.Abs(y) > int.MaxValue * 2.0 || (symbol is "/" or "%" && y == 0) || (symbol is "<<" or ">>" && y is < 0 or > 31))
            {
                return null;
            }

            (long i, long j) = ((long)x, (long)y);
            long? result = symbol switch
            {
                "+" => i + j,
                "-" => i - j,
                "*" => i * j,
                "/" => i / j,
                "%" => i % j,
                "&" => i & j,
                "|" => i | j,
                "^" => i ^ j,
                "<<" => i << (int)j,
                ">>" => i >> (int)j,
                _ => null,
            };

            return result is { } number ? new HlslTemplateValue(number, type).ConvertTo(type) : null;
        }

        /// <summary>二項演算子の優先順位。大きいほど先に結び付く。二項演算子でない場合は 0。</summary>
        private static int Precedence(string symbol) => symbol switch
        {
            "||" => 1,
            "&&" => 2,
            "|" => 3,
            "^" => 4,
            "&" => 5,
            "==" or "!=" => 6,
            "<" or ">" or "<=" or ">=" => 7,
            "<<" or ">>" => 8,
            "+" or "-" => 9,
            "*" or "/" or "%" => 10,
            _ => 0,
        };
    }
}
