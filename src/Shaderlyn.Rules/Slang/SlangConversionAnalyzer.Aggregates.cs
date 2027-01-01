using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

internal sealed partial class SlangConversionAnalyzer
{
    /// <summary>構造体・配列・行列を、要素の値から作成する式 (<c>S(a, b)</c> と <c>{ a, b }</c>) の検査。</summary>
    private sealed partial class Checker
    {
        /// <summary>構造体のフィールド。</summary>
        private readonly record struct Field(string Name, Value? Type);

        /// <summary>変換できない要素。</summary>
        private readonly record struct Mismatched(ExpressionSyntax Element, Value From, Value To);

        private readonly bool _extends = program.Tree.PreprocessResult.Tokens.Any(t => t.Text is "extension" or "__extension");

        /// <summary>暗黙に変換できないことを特定できる組か。</summary>
        private bool IsNotConvertible(Value from, Value to)
        {
            if (from.Kind == to.Kind && from.Name == to.Name && from.Kind is not Kind.Array)
            {
                return from.Arguments is { } a && to.Arguments is { } b && !_declaresConversions
                       && a.Any(p => b.TryGetValue(p.Key, out string? other) && other != p.Value && Classify(p.Value) is not null && Classify(other) is not null);
            }

            return (from.Kind, to.Kind) switch
            {
                (Kind.Numeric, Kind.Numeric) => !_binder.TypeSystem.IsConvertible(from.Name, to.Name),
                (Kind.Enumeration, Kind.Numeric) => ShapeOf(to.Name) is { Kind: ShaderNumericKind.Scalar, BaseName: "float" or "half" or "double" or "float16_t" or "float32_t" or "float64_t" },
                (Kind.Numeric or Kind.Enumeration, Kind.Structure) => IsKnown(to),
                (Kind.Structure, Kind.Numeric or Kind.Enumeration) => IsKnown(from),
                (Kind.Structure, Kind.Structure) => IsKnown(from) && IsKnown(to) && _binder.IsDerivedFrom(from.Name, to.Name) is false,
                (Kind.Numeric or Kind.Enumeration, Kind.Enumeration) => true,
                (Kind.Numeric or Kind.Enumeration, Kind.Array) => true,
                (Kind.Structure, Kind.Array) => IsKnown(from),
                (Kind.Array, Kind.Numeric or Kind.Enumeration) => true,
                (Kind.Array, Kind.Structure) => IsKnown(to),
                _ => false,
            };
        }

        /// <summary>変換を宣言だけから決められる構造体か。<c>__init</c> は暗黙の変換に使用されないため、含めてよい。</summary>
        private bool IsKnown(Value structure)
            => !_declaresConversions && !_openTypes.Contains(structure.Name) && DeclarationOf(structure) is { } declaration
               && declaration.Members.All(m => m is not IncompleteDeclarationSyntax);

        private StructDeclarationSyntax? DeclarationOf(Value structure)
            => _structures[structure.Name].ToArray() is [{ Keyword.Text: "struct" } declaration] && declaration.GenericParameterTokens.IsDefaultOrEmpty == structure.Arguments is null
                ? declaration
                : null;

        /// <summary>型引数を書いたジェネリックの構造体。型引数を 1 つでも特定できない場合は <see langword="null"/>。</summary>
        private Value? Instantiate(string name, ImmutableArray<ShaderSyntaxToken> arguments, ShaderSyntaxNode context)
        {
            if ((arguments.IsDefaultOrEmpty && !_findsMembers) || _structures[name].ToArray() is not [{ Keyword.Text: "struct", GenericParameterTokens: { IsDefaultOrEmpty: false } parameters }]
                || parameters.Any(t => t.Text is "each" or "expand" or "let"))
            {
                return null;
            }

            ImmutableDictionary<string, string> substitutions = TypeArguments(parameters, arguments.IsDefault ? [] : arguments).ToImmutableDictionary();
            return substitutions.Count == SplitParameters(parameters).Length && substitutions.Values.All(v => !IsGenericParameter(v, context) && Classify(v) is not null)
                ? new Value(Kind.Structure, name) { Arguments = substitutions }
                : null;
        }

        /// <summary>構造体のフィールドの型。型引数を当てはめる。</summary>
        private Value? TypeOfField(VariableDeclarationSyntax declaration, VariableDeclaratorSyntax variable, ImmutableDictionary<string, string>? substitutions)
            => TypeOfMember(declaration.Type, variable.AllArrayRanks, variable, substitutions);

        /// <summary>構造体のフィールドかメソッドの戻り値の型。型引数を当てはめる。</summary>
        private Value? TypeOfMember(TypeSyntax type, ImmutableArray<ShaderSyntaxToken> ranks, ShaderSyntaxNode variable, ImmutableDictionary<string, string>? substitutions)
        {
            if (substitutions is null)
            {
                return Declared(type, ranks, variable) is { Kind: not Kind.Generic } declared ? declared : null;
            }

            if (!type.NestedTypeTokens.IsDefaultOrEmpty || !type.QualifierTokens.IsDefaultOrEmpty || type.IsPointer)
            {
                return null;
            }

            if (substitutions.TryGetValue(type.Name, out string? substituted))
            {
                return ranks.IsDefaultOrEmpty ? Classify(substituted)
                    : _findsMembers && Classify(substituted) is not null ? ArrayOf(substituted, [.. ArraySizeAnalyzer.Split(ranks).Select(_ => "?")])
                    : null;
            }

            if (!type.TemplateArguments.IsDefaultOrEmpty && ranks.IsDefaultOrEmpty
                && _structures[type.Name].ToArray() is [{ GenericParameterTokens: { IsDefaultOrEmpty: false } parameters }])
            {
                ImmutableDictionary<string, string> inner = TypeArguments(parameters, type.TemplateArguments)
                    .ToImmutableDictionary(p => p.Key, p => substitutions.GetValueOrDefault(p.Value, p.Value));
                return inner.Count == SplitParameters(parameters).Length && inner.Values.All(v => Classify(v) is not null)
                    ? new Value(Kind.Structure, type.Name) { Arguments = inner }
                    : null;
            }

            return Declared(type, ranks, variable) is { Kind: not Kind.Generic } known ? known : null;
        }

        /// <summary>作成するときに値を指定するフィールド。基底のフィールドから始まる。特定できない場合は <see langword="null"/>。</summary>
        private ImmutableArray<Field>? FieldsOf(Value structure, int depth = 0)
        {
            if (depth > 8 || !IsKnown(structure) || DeclarationOf(structure) is not { } declaration || Initializers(declaration).Length > 0)
            {
                return null;
            }

            ImmutableArray<Field>.Builder fields = ImmutableArray.CreateBuilder<Field>();

            if (declaration.BaseTypeName is { } baseName)
            {
                if (_structures[baseName].ToArray() is not [var inherited])
                {
                    return null;
                }

                if (inherited.Keyword.Text != "interface")
                {
                    if (!declaration.BaseType!.TemplateArguments.IsDefaultOrEmpty || FieldsOf(new Value(Kind.Structure, baseName), depth + 1) is not { } first)
                    {
                        return null;
                    }

                    fields.AddRange(first);
                }
            }

            foreach (VariableDeclarationSyntax field in declaration.Fields)
            {
                // 公開範囲を書いたフィールドは、作成のときの値に含まれない場合がある。const のフィールドは、含めても省略してもよい。
                if (field.ModifierTokens.Any(t => t.Text is "const" or "public" or "internal" or "private") && !field.HasModifier("static"))
                {
                    return null;
                }

                if (!field.HasModifier("static"))
                {
                    fields.AddRange(field.Variables.Select(v => new Field(v.Name, TypeOfField(field, v, structure.Arguments))));
                }
            }

            return fields.ToImmutable();
        }

        private static FunctionDeclarationSyntax[] Initializers(StructDeclarationSyntax structure) => [.. structure.Members.OfType<FunctionDeclarationSyntax>().Where(f => f.Name == "__init")];

        private static bool IsScalar(ShaderNumericShape shape) => shape.Rows * shape.Columns == 1;

        private static ExpressionSyntax[] ElementsOf(InitializerListExpressionSyntax list) => [.. list.Elements.Select(e => e.Node).OfType<ExpressionSyntax>()];

        /// <summary>構造体を作成する呼び出し (<c>S(a, b)</c>) の引数の型。</summary>
        private void CheckConstructed(InvocationExpressionSyntax call, Value structure)
        {
            if (!IsKnown(structure) || DeclarationOf(structure) is not { } declaration || !compilation.GetFunctionDeclarations(structure.Name, program).IsDefaultOrEmpty || _binder.NamesOfSeveralKinds.Contains(structure.Name))
            {
                return;
            }

            ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

            // 1 つの構造体の値からの作成は、同じ型か派生した型の値の複製になる。1 つのスカラーからの作成は、型変換と同じになる。
            if (arguments is [var only] && TypeOf(only) is var single && (single is null || (single is { Kind: Kind.Structure } copied && !IsNotConvertible(copied, structure))))
            {
                return;
            }

            if (Initializers(declaration).Length == 0 && arguments is [_] && TypeOf(arguments[0]) is { Kind: Kind.Numeric } converted && ShapeOf(converted.Name) is { } convertedShape && IsScalar(convertedShape))
            {
                return;
            }

            if (Initializers(declaration) is { Length: > 0 })
            {
                CheckInitializers(call, structure, declaration, arguments);
                return;
            }

            if (FieldsOf(structure) is not { } fields)
            {
                return;
            }

            if (arguments.Length > fields.Length)
            {
                Report(SlangRuleDescriptors.ConstructionArgumentCount, call, $"{structure.Display}(…) に引数を {arguments.Length} 個渡していますが、フィールドは {fields.Length} 個です。");
                return;
            }

            for (int i = 0; i < arguments.Length; i++)
            {
                if (fields[i].Type is not { } to)
                {
                    continue;
                }

                if (arguments[i] is InitializerListExpressionSyntax nested)
                {
                    CheckList(to, nested);
                }
                else if (TypeOf(arguments[i]) is { } from && IsNotConvertible(from, to))
                {
                    Report(SlangRuleDescriptors.ValueNotConvertible, arguments[i], $"{from.Display} は、フィールド '{fields[i].Name}' の型 {to.Display} に変換できません。");
                }
            }
        }

        /// <summary><c>__init</c> を宣言した構造体の作成。並び (<c>{ … }</c>) の要素の数は SG0351 が報告する。</summary>
        private void CheckInitializers(ExpressionSyntax site, Value structure, StructDeclarationSyntax declaration, ExpressionSyntax[] arguments)
        {
            FunctionDeclarationSyntax[] initializers = Initializers(declaration);

            if (declaration.BaseType is not null || arguments.Any(a => a is InitializerListExpressionSyntax || a.DescendantTokens().Any(t => t.Text is "expand" or "each"))
                || initializers.Any(f => !f.GenericParameterTokens.IsDefaultOrEmpty || f.ParameterList.Any(p => p.ModifierTokens.Any(t => t.Text is "out" or "inout" or "expand" or "each"))))
            {
                return;
            }

            FunctionDeclarationSyntax[] accepting = [.. initializers.Where(f => CallCompatibility.AcceptsArgumentCount(f.ParameterArray, arguments.Length))];

            if (accepting.Length == 0)
            {
                if (site is InvocationExpressionSyntax)
                {
                    Report(SlangRuleDescriptors.ConstructionArgumentCount, site,
                        $"{structure.Display}(…) に引数を {arguments.Length} 個渡していますが、受け取る __init が存在しません (仮引数の数は {string.Join("・", initializers.Select(f => f.ParameterList.Count()).Distinct().Order())})。");
                }

                return;
            }

            Mismatched? first = null;

            foreach (FunctionDeclarationSyntax initializer in accepting)
            {
                if (FindMismatch(initializer) is not { } mismatch)
                {
                    return;
                }

                first ??= mismatch;
            }

            Report(SlangRuleDescriptors.ValueNotConvertible, first!.Value.Element,
                accepting.Length == 1
                    ? $"{first.Value.From.Display} は、{structure.Display} の __init の仮引数の型 {first.Value.To.Display} に変換できません。"
                    : $"{structure.Display} には、{string.Join(", ", arguments.Select(a => TypeOf(a)?.Display ?? "?"))} を受け取る __init が存在しません。");

            Mismatched? FindMismatch(FunctionDeclarationSyntax initializer)
            {
                foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in initializer.ParameterList.Zip(arguments))
                {
                    Value? declared = structure.Arguments is { } substitutions && parameter.AllArrayRanks.IsDefaultOrEmpty && substitutions.TryGetValue(parameter.Type.Name, out string? substituted)
                        ? Classify(substituted)
                        : Declared(parameter.Type, parameter.AllArrayRanks, parameter);

                    if (declared is { Kind: not Kind.Generic } to && TypeOf(argument) is { } from && IsNotConvertible(from, to)
                        // extension int64_t { __init(S s) } を経由する変換。複数ある場合は、SlangImplicitConversionAnalyzer が報告する。
                        && !(site is InvocationExpressionSyntax && arguments.Length == 1 && SlangImplicitConversionAnalyzer.Converts(program.Tree.Root, from.Name, to.Name)))
                    {
                        return new(argument, from, to);
                    }
                }

                return null;
            }
        }

        /// <summary>波括弧で囲んだ値の並びの、要素の型。</summary>
        private void CheckList(Value target, InitializerListExpressionSyntax list)
        {
            ExpressionSyntax[] elements = ElementsOf(list);

            if (elements.Length == 0 || list.DescendantTokens().Any(t => t.Text is "expand" or "each"))
            {
                return;
            }

            if (target.Kind == Kind.Structure && IsKnown(target) && DeclarationOf(target) is { } declaration && Initializers(declaration).Length > 0)
            {
                CheckInitializers(list, target, declaration, elements);
                return;
            }

            // 成分の数が多すぎる並びは、ジェネリックの構造体の変数だけを報告する。ほかは CF0412 が報告する。
            (int Written, int Required)? excess = list.Parent is VariableDeclaratorSyntax && CountOf(target) is { } required && CountOf(list) is { } written && written > required ? (written, required) : null;

            if (excess is not null && target.Arguments is null)
            {
                return;
            }

            if (FindMismatched(target, elements) is { } found)
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, found.Element, $"{found.From.Display} は、並びのこの位置の型 {found.To.Display} に変換できません。");
            }
            else if (excess is var (count, limit) && compilation.IsReportable(list) && list.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Core.Diagnostics.Diagnostic.Create(HlslRuleDescriptors.InitializerCountMismatch, location, target.Display, count, limit, string.Empty));
            }
        }

        private int? CountOf(InitializerListExpressionSyntax list)
        {
            int total = 0;

            foreach (ExpressionSyntax element in ElementsOf(list))
            {
                if ((element is InitializerListExpressionSyntax nested ? CountOf(nested) : _binder.CountComponents(element)) is not { } count)
                {
                    return null;
                }

                total += count;
            }

            return total;
        }

        private int? CountOf(Value target)
        {
            switch (target.Kind)
            {
                case Kind.Numeric when ShapeOf(target.Name) is { } shape:
                    return shape.Rows * shape.Columns;

                case Kind.Array when target is { Dimensions: 1, Length: { } length } && Classify(target.Name) is { } element:
                    return length * CountOf(element);

                case Kind.Structure when FieldsOf(target) is { } fields:
                    int total = 0;

                    foreach (Field field in fields)
                    {
                        if (field.Type is not { } type || CountOf(type) is not { } count)
                        {
                            return null;
                        }

                        total += count;
                    }

                    return total;

                default:
                    return null;
            }
        }

        private Mismatched? FindMismatched(Value target, ExpressionSyntax[] elements)
        {
            switch (target.Kind)
            {
                case Kind.Numeric or Kind.Enumeration when target.Kind == Kind.Enumeration || (ShapeOf(target.Name) is { } scalar && IsScalar(scalar)):
                    return elements is [not InitializerListExpressionSyntax and var value] ? FindDirect(value, target) : null;

                case Kind.Numeric when ShapeOf(target.Name) is { Kind: ShaderNumericKind.Vector }:
                    // 足りない成分は、2 つ以上の値を書いた場合だけ補われる。
                    return elements is [not InitializerListExpressionSyntax and var whole]
                        ? FindDirect(whole, target)
                        : elements.Select(e => TypeOf(e) is { Kind: Kind.Structure or Kind.Array } from && IsNotConvertible(from, target) ? new Mismatched(e, from, target) : (Mismatched?)null).FirstOrDefault(m => m is not null);

                case Kind.Numeric when ShapeOf(target.Name) is { Kind: ShaderNumericKind.Matrix } matrix:
                    return FindInMatrix(target, matrix, elements);

                case Kind.Array:
                    return new ListReader(this, elements).FindIn(target);

                case Kind.Structure when FieldsOf(target) is { } fields:
                    // 要素とフィールドが 1 つずつ対応する場合は、スカラーをベクトルの全成分に複製する。変換できない場合だけ、成分ごとに対応させる。
                    return elements.Length <= fields.Length && !elements.Zip(fields).Any(p => p.First is not InitializerListExpressionSyntax && p.Second.Type is { } to && FindDirect(p.First, to) is not null)
                        && !elements.Zip(fields).Any(p => p.First is InitializerListExpressionSyntax inner && p.Second.Type is { } to && FindMismatched(to, ElementsOf(inner)) is not null)
                        ? null
                        : new ListReader(this, elements).FindIn(target);

                default:
                    return null;
            }
        }

        private Mismatched? FindDirect(ExpressionSyntax element, Value to) => TypeOf(element) is { } from && IsNotConvertible(from, to) ? new(element, from, to) : null;

        private Mismatched? FindInMatrix(Value target, ShaderNumericShape matrix, ExpressionSyntax[] elements)
        {
            if (elements.Any(e => e is InitializerListExpressionSyntax))
            {
                return null;
            }

            Value?[] types = [.. elements.Select(TypeOf)];

            if (Array.FindIndex(types, t => t is { Kind: Kind.Structure or Kind.Array } from && IsNotConvertible(from, target)) is >= 0 and var aggregate)
            {
                return new(elements[aggregate], types[aggregate]!.Value, target);
            }

            ShaderNumericShape?[] shapes = [.. types.Select(t => t is { Kind: Kind.Numeric } numeric ? ShapeOf(numeric.Name) : null)];

            if (shapes.Any(s => s is null))
            {
                return null;
            }

            if (elements.Length == 1)
            {
                return SlangShapeConversion.IsConvertible(shapes[0]!.Value, matrix) is false ? new(elements[0], types[0]!.Value, target) : null;
            }

            // 2 つの値と、行数と同じ数の値は、コンストラクターと同じ規則になる。そのほかは、行ごとに成分を対応させる。
            if (elements.Length == 2 || elements.Length == matrix.Rows)
            {
                if (SlangMatrixConstruction.Accepts(matrix, [.. shapes.Select(s => s!.Value)]) is not false || matrix is { Rows: 2, Columns: 2 } && CoversRows())
                {
                    return null;
                }

                int wrong = Array.FindIndex(shapes, s => s!.Value.Kind != ShaderNumericKind.Scalar && s.Value.Rows * s.Value.Columns != matrix.Columns);
                return new(elements[Math.Max(wrong, 0)], types[Math.Max(wrong, 0)]!.Value, target);
            }

            return new ListReader(this, elements).FindIn(target);

            bool CoversRows() => shapes.All(s => s!.Value.Kind == ShaderNumericKind.Scalar || s.Value.Rows * s.Value.Columns == matrix.Columns);
        }

        /// <summary>並びの要素を先頭から順に、入れ子の型の成分に対応させる。</summary>
        private sealed class ListReader(Checker checker, ExpressionSyntax[] elements)
        {
            private int _next;
            private Mismatched? _found;

            public Mismatched? FindIn(Value target)
            {
                _ = ReadParts(target, 0);
                return _found;
            }

            /// <summary>1 つの型の値を対応させる。</summary>
            /// <returns>続けて次の値を対応させられる場合は <see langword="true"/>。</returns>
            private bool Read(Value? target, int depth)
            {
                if (_next >= elements.Length || target is not { } to || depth > 8)
                {
                    return false;
                }

                ExpressionSyntax element = elements[_next];

                if (element is InitializerListExpressionSyntax nested)
                {
                    _next++;
                    _found = checker.FindMismatched(to, ElementsOf(nested));
                    return _found is null;
                }

                Value? type = checker.TypeOf(element);

                if (to.Kind == Kind.Enumeration || (to.Kind == Kind.Numeric && checker.ShapeOf(to.Name) is { } shape && IsScalar(shape)))
                {
                    _next++;
                    _found = checker.FindDirect(element, to);
                    return _found is null;
                }

                if (type is not { Kind: Kind.Numeric or Kind.Enumeration or Kind.Structure or Kind.Array } from || to.Kind is not (Kind.Numeric or Kind.Structure or Kind.Array))
                {
                    return false;
                }

                bool isScalar = from.Kind == Kind.Enumeration || (from.Kind == Kind.Numeric && checker.ShapeOf(from.Name) is { } value && IsScalar(value));

                if (!isScalar && !checker.IsNotConvertible(from, to))
                {
                    // 変換できるか、特定できない。特定できない構造体は、続きの位置も決まらない。
                    _next++;
                    return from.Kind != Kind.Structure || from.Name == to.Name || (checker.IsKnown(from) && checker.IsKnown(to));
                }

                return ReadParts(to, depth);
            }

            /// <summary>型の成分・行・要素・フィールドを、順に対応させる。</summary>
            private bool ReadParts(Value to, int depth)
            {
                switch (to.Kind)
                {
                    case Kind.Numeric when checker.ShapeOf(to.Name) is { } shape:
                        Value part = new(Kind.Numeric, shape.Kind == ShaderNumericKind.Matrix ? shape.BaseName + shape.Columns : shape.BaseName);
                        return Repeat(part, shape.Kind == ShaderNumericKind.Matrix ? shape.Rows : shape.Rows * shape.Columns, depth);

                    case Kind.Array when to.Dimensions == 1:
                        return Repeat(checker.Classify(to.Name), to.Length ?? (depth == 0 ? elements.Length : 0), depth) && to.Length is not null;

                    case Kind.Array when elements.All(e => e is InitializerListExpressionSyntax):
                        return Repeat(to with { Dimensions = to.Dimensions - 1, Length = null }, elements.Length, depth);

                    case Kind.Array when elements.Skip(_next).All(e => e is not InitializerListExpressionSyntax):
                        // 次元ごとの長さを保持しないため、続くフィールドの位置は特定できない。
                        return Repeat(checker.Classify(to.Name), depth == 0 ? elements.Length : 1, depth) && depth == 0;

                    case Kind.Structure when checker.FieldsOf(to) is { } fields:
                        return fields.All(f => Read(f.Type, depth + 1));

                    case Kind.Structure when checker.IsKnown(to) && checker.TypeOf(elements[_next]) is { } from && checker.IsNotConvertible(from, to):
                        _found = new(elements[_next], from, to);
                        return false;

                    default:
                        return false;
                }
            }

            private bool Repeat(Value? part, int count, int depth)
            {
                for (int i = 0; i < count; i++)
                {
                    if (!Read(part, depth + 1))
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        /// <summary>評価器が型を特定できない値 (ジェネリックの構造体のフィールドと、<c>ConstantBuffer</c> の中の値)。ほかのルールの検査対象にならない。</summary>
        private bool IsUnseen(ExpressionSyntax expression)
            => _binder.GetEvaluatorFor(expression).Evaluate(expression) is not { } type || (Classify(type) is null && !_structures.Contains(type));

        /// <summary>配列と、評価器が型を特定できない値のメンバー。</summary>
        private void CheckMember(MemberAccessExpressionSyntax member)
        {
            _findsMembers = true;
            CheckMemberOfValue(member);
            _findsMembers = false;
        }

        /// <summary>入れ子の型引数、省略した既定の型引数、メソッドの戻り値の型も求めるか。型の比較には使用しない。</summary>
        private bool _findsMembers;

        private void CheckMemberOfValue(MemberAccessExpressionSyntax member)
        {
            string name = member.Name;

            if (compilation.UnanalyzedIdentifiers.Contains(name) || (_extends && compilation.AllDeclaredNames.Contains(name)) || TypeOf(member.Target) is not { } value)
            {
                return;
            }

            bool isMissing = value.Kind switch
            {
                // glsl のモジュールは、配列に length() を追加する。
                Kind.Array => !ImportsStandardModule && name is not "getCount" && !(name == "length" && _binder.TypeSystem is SlangTypeSystem { EqualityComparesWholeValues: true }),
                Kind.Structure => IsUnseen(member.Target) && IsKnown(value) && DeclarationOf(value) is { BaseType: null } declaration && !declaration.DescendantTokens().Any(t => t.Text == name),
                Kind.Numeric => IsUnseen(member.Target) && ShapeOf(value.Name) is { Kind: ShaderNumericKind.Scalar or ShaderNumericKind.Vector } shape && name.Length <= 4
                                && (name.All("xyzw".Contains) || name.All("rgba".Contains)) && name.Any(c => Math.Max("xyzw".IndexOf(c, StringComparison.Ordinal), "rgba".IndexOf(c, StringComparison.Ordinal)) >= shape.Rows * shape.Columns),
                _ => false,
            };

            if (isMissing && compilation.IsReportable(member) && member.NameToken.GetLocation() is { } location)
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.MemberNotFound, location, value.Display, $"メンバー '{name}' ",
                    value.Kind == Kind.Array ? "要素の数は getCount() で取得できます。要素のメンバーは、添字を付けて参照してください。" : string.Empty));
            }
        }

        private static Value ArrayOf(string element, string[] lengths)
            => new(Kind.Array, element, lengths.Length, lengths is [var only] && int.TryParse(only, out int length) ? length : null) { Lengths = string.Join(',', lengths) };

        /// <summary>多次元の配列の、先頭の添字を指定した値。</summary>
        private static Value RowOf(Value array) => ArrayOf(array.Name, array.Lengths!.Split(',')[1..]);

        private static bool HasOtherLengths(Value from, Value to)
            => from.Lengths!.Split(',').Zip(to.Lengths!.Split(',')).Any(p => p.First != "?" && p.Second != "?" && p.First != p.Second);

        /// <summary><c>[…]</c> の中に書いた配列の長さ。</summary>
        private long? LengthOf(ImmutableArray<ShaderSyntaxToken> dimension, ShaderSyntaxNode context)
            => dimension.Length > 2 && HlslTokenExpression.Create(dimension[1..^1], context, IsNumeric) is { } size
               && SlangNonConstants.Find(_binder, size) is null && !size.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(n => IsGenericParameter(n.Name, context))
                ? _constants.Evaluate(size)
                : null;

        private readonly HashSet<InitializerListExpressionSyntax> _counting = new(ReferenceEqualityComparer.Instance);

        /// <summary>長さを省略した配列の要素の数。波括弧で囲んだ要素だけか、数値だけの並びを対象とする。</summary>
        private int? CountElements(string element, InitializerListExpressionSyntax list)
        {
            ExpressionSyntax[] elements = ElementsOf(list);

            if (elements.All(e => e is InitializerListExpressionSyntax))
            {
                return elements.Length > 0 ? elements.Length : null;
            }

            // 自分自身を参照する初期化子は、型を特定できない。
            if (ShapeOf(element) is not { } shape || !_counting.Add(list))
            {
                return null;
            }

            int written = 0;

            foreach (ExpressionSyntax value in elements)
            {
                ShaderNumericShape? found = value is LiteralExpressionSyntax ? null : TypeOf(value) is { Kind: Kind.Numeric } numeric ? ShapeOf(numeric.Name) : null;

                if (found is null && value is not (LiteralExpressionSyntax or PrefixUnaryExpressionSyntax { Operand: LiteralExpressionSyntax }))
                {
                    written = -1;
                    break;
                }

                written += found is { } known ? known.Rows * known.Columns : 1;
            }

            _counting.Remove(list);
            int components = shape.Rows * shape.Columns;
            return written > 0 && written % components == 0 ? written / components : null;
        }

        /// <summary>配列の範囲外の、定数の添字。</summary>
        /// <remarks>長さを数で書いた 1 次元の配列の変数は、ほかの検査が報告する。slangc は、定数の条件で取り除かれるコードと、使用しない変数の初期値を検査しない。</remarks>
        private void CheckIndexRange(ElementAccessExpressionSyntax element, Value array)
        {
            if (array is not { Kind: Kind.Array, Lengths: { } lengths } || !int.TryParse(lengths.Split(',')[0], out int length) || element.OpenBracket.IsMissing
                || _constants.Evaluate(element.Index) is not { } index || (index >= 0 && index < length)
                || SlangNonConstants.Find(_binder, element.Index) is not null
                || (element.Target is IdentifierExpressionSyntax identifier && HasWrittenLength(identifier))
                || element.Index.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => IsGenericParameter(i.Name, element))
                || !compilation.IsReportable(element.OpenBracket) || element.OpenBracket.GetLocation() is not { } location
                || SlangLiveCode.SeverityOf(compilation, program, element) is not { } severity)
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.ArrayIndexOutOfBounds, location, element.Target switch { IdentifierExpressionSyntax named => named.Name, MemberAccessExpressionSyntax field => field.Name, _ => array.Display }, length, index, SlangLiveCode.NoteOf(severity)).WithSeverity(severity));

            bool HasWrittenLength(IdentifierExpressionSyntax name)
                => (_binder.ResolveName(name).Candidates is [{ Declarator: var declarator }] ? declarator : FindOutside(name)) switch
                {
                    // メソッドの中で名前だけを書いたフィールドは、共通の検査の対象にならない。
                    { Parent.Parent: StructDeclarationSyntax } => false,
                    VariableDeclaratorSyntax variable => variable.ArrayDimensions <= 1 && variable.TryGetArrayLength(out _),
                    ParameterSyntax parameter => parameter.ArrayDimensions <= 1 && parameter.TryGetArrayLength(out _),
                    _ => false,
                };
        }

        /// <summary>配列・ベクトル・行列の添字の型。</summary>
        private void CheckIndexType(ElementAccessExpressionSyntax element, Value target)
        {
            if (target.Kind is Kind.Array or Kind.Numeric && !_declaresConversions && !(target.Kind == Kind.Numeric && _extends)
                && TypeOf(element.Index) is { } index
                && (index.Kind == Kind.Numeric ? ShapeOf(index.Name) is { } shape && !IsScalar(shape) : index.Kind == Kind.Structure && IsKnown(index)))
            {
                Report(SlangRuleDescriptors.ValueNotConvertible, element.Index, $"添字に {index.Display} の値は使用できません。整数の値を指定してください。");
            }
        }
    }
}
