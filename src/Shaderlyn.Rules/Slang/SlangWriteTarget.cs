using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>Slang の式が、書き込めない変数 (定数バッファ・uniform・const・let・関数の外のリソース) か、書き込めない添字の要素を指すかを判定する。</summary>
/// <remarks>
/// リソース・ポインターを経由する書き込みは変数の書き換えではないため、書き込めるものとして扱う。
/// <c>set</c> を呼び出す property と <c>__subscript</c> への書き込みは、<c>[nonmutating]</c> を付けていない場合に変数の書き換えになる。
/// </remarks>
internal static class SlangWriteTarget
{
    /// <summary>property (<paramref name="property"/> が <see langword="null"/> の場合は <c>__subscript</c>) への書き込みが、値を書き換える <c>set</c> を呼び出すか。</summary>
    public static bool HasMutatingSetter(StructDeclarationSyntax structure, string? property)
    {
        ImmutableArray<ShaderSyntaxToken>[] accessors = AccessorsOf(structure, property);
        return accessors.Length > 0 && accessors.All(a => a.Any(t => t.Text is "set" or "ref" or "__ref") && !a.Any(t => t.Text is "nonmutating" or "static"));
    }

    private static ImmutableArray<ShaderSyntaxToken>[] AccessorsOf(StructDeclarationSyntax structure, string? property)
    {
        return [.. structure.Members.OfType<IncompleteDeclarationSyntax>().Select(m => m.Tokens).Where(t => property is null ? t.Any(k => k.Text == "__subscript") : IsPropertyNamed(t, property))];

        static bool IsPropertyNamed(ImmutableArray<ShaderSyntaxToken> tokens, string name)
        {
            ShaderSyntaxToken[] header = [.. tokens.TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBraceToken)];
            return header.Any(t => t.Text == "property") && header.Any(t => t.Text == name);
        }
    }

    /// <summary>書き込めない理由 (「〜の」の形)。書き込めるか、判定できない場合は <see langword="null"/>。</summary>
    public static string? Describe(ExpressionTypeBinder binder, ExpressionSyntax target)
    {
        ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(target);
        ExpressionSyntax expression = HlslWriteTarget.Strip(target);

        if (DescribeResource(binder, expression) is { } resource)
        {
            return resource;
        }

        while (true)
        {
            switch (expression)
            {
                case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member:
                {
                    ExpressionSyntax inner = HlslWriteTarget.Strip(member.Target);
                    string? type = TypeOf(evaluator, inner);

                    if (binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
                    {
                        if (shape.Kind == ShaderNumericKind.Vector && HlslWriteTarget.HasDuplicateComponents(member.Name, shape))
                        {
                            return $"スウィズル '.{member.Name}' は同じ成分を 2 回以上含む";
                        }
                    }
                    else if (FieldOf(evaluator, inner, member.Name) is null && !HasMutatingSetter(StructOf(evaluator, inner), member.Name))
                    {
                        return null;
                    }

                    expression = inner;
                    continue;
                }

                case ElementAccessExpressionSyntax element:
                {
                    ExpressionSyntax inner = HlslWriteTarget.Strip(element.Target);

                    if (DescribeIndex(binder, evaluator, inner, element.Index) is { } index)
                    {
                        return index;
                    }

                    // set には、値の全体だけを渡せる。
                    if (inner is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } property && IsComposedProperty(StructOf(evaluator, HlslWriteTarget.Strip(property.Target)), property.Name))
                    {
                        return $"property '{property.Name}' の値の 1 つの要素である";
                    }

                    if (!binder.TypeSystem.TryDescribeNumeric(TypeOf(evaluator, inner), out _) && !IsValueArray(evaluator, inner) && !HasMutatingSetter(StructOf(evaluator, inner), property: null))
                    {
                        return null;
                    }

                    expression = inner;
                    continue;
                }

                case IdentifierExpressionSyntax identifier:
                    return DescribeVariable(evaluator, identifier);

                default:
                    return null;
            }
        }

        // 要素を書き換えるのではなく、リソースの変数そのものに代入する場合。
        static string? DescribeResource(ExpressionTypeBinder binder, ExpressionSyntax expression)
        {
            bool indexed = expression is ElementAccessExpressionSyntax;

            return (expression is ElementAccessExpressionSyntax element ? HlslWriteTarget.Strip(element.Target) : expression) is IdentifierExpressionSyntax identifier
                   && binder.ResolveName(identifier) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type.IsPointer: false } declaration } variable, Condition.IsAlways: true }] }
                   && variable.AllArrayRanks.Count(t => t.Kind == ShaderSyntaxKind.OpenBracketToken) == (indexed ? 1 : 0)
                   && (SlangTypeContents.IsShaderResource(declaration.Type.NameToken.Text) || declaration.Type.NameToken.Text is "SamplerState" or "SamplerComparisonState")
                   && declaration.Type.NestedTypeTokens.IsDefaultOrEmpty
                   && declaration.ModifierTokens.Concat(declaration.Type.ModifierTokens).All(t => t.Text is "uniform" or "public" or "internal" or "private")
                   && !identifier.Ancestors().OfType<StructDeclarationSyntax>().Any()
                ? $"'{identifier.Name}' は関数の外で static を付けずに宣言したリソースである"
                : null;
        }

        // slangc は、整数でない添字を付けた構造化バッファの要素を、読み取り専用として扱う。
        static string? DescribeIndex(ExpressionTypeBinder binder, ExpressionTypeEvaluator evaluator, ExpressionSyntax buffer, ExpressionSyntax index)
            => buffer is IdentifierExpressionSyntax identifier
               && binder.ResolveName(identifier).Candidates is [{ Type: { TypeName: "RWStructuredBuffer" or "RasterizerOrderedStructuredBuffer", IsArray: false } type }]
               && evaluator.Evaluate(index) is { } indexType
               && (binder.TryGetEnum(indexType, out _)
                   || (binder.TypeSystem.TryDescribeNumeric(indexType, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Scalar
                       && shape.BaseName is "float" or "half" or "double" or "bool" or "float16_t" or "float32_t" or "float64_t"))
                ? $"{type.TypeName} の添字が整数でない ({indexType}) "
                : null;

        // set を持つ property か、すべての __subscript (property が null の場合)。
        bool HasMutatingSetter(string? type, string? property) => StructNamed(type) is { } structure && SlangWriteTarget.HasMutatingSetter(structure, property);

        // ref を持たない、配列・ベクトル・行列の property。
        bool IsComposedProperty(string? type, string property)
            => AccessorsOf(type, property) is [var tokens] && !tokens.Any(t => t.Text is "ref" or "__ref")
               && (PropertyType(type, property) is not null || Header(tokens).Any(t => t.Kind == ShaderSyntaxKind.OpenBracketToken));

        // 数値の property の型。配列の場合は null。
        string? PropertyType(string? type, string property)
            => AccessorsOf(type, property) is [var tokens] && !Header(tokens).Any(t => t.Kind is ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.AsteriskToken)
                ? Header(tokens).FirstOrDefault(t => binder.TypeSystem.TryDescribeNumeric(t.Text, out _))?.Text
                : null;

        static IEnumerable<ShaderSyntaxToken> Header(ImmutableArray<ShaderSyntaxToken> tokens) => tokens.TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBraceToken);

        ImmutableArray<ShaderSyntaxToken>[] AccessorsOf(string? type, string? property)
            => StructNamed(type) is { } structure ? SlangWriteTarget.AccessorsOf(structure, property) : [];

        StructDeclarationSyntax? StructNamed(string? type)
            => type is not null && binder.Program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.Name == type).ToArray() is [{ BaseType: null } structure] ? structure : null;

        // 値を持つフィールド。ポインターとリソースのフィールドは除く。
        VariableDeclaratorSyntax? FieldOf(ExpressionTypeEvaluator types, ExpressionSyntax owner, string name)
            => StructOf(types, owner) is { } type
               && binder.TryGetStructField(type, name, out VariableDeclaratorSyntax? field, out _)
               && field.Parent is VariableDeclarationSyntax declaration && !declaration.HasModifier("static") && IsValue(declaration.Type)
                ? field
                : null;

        bool IsValueArray(ExpressionTypeEvaluator types, ExpressionSyntax owner) => owner switch
        {
            IdentifierExpressionSyntax identifier => binder.ResolveName(identifier).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: true, Parent: VariableDeclarationSyntax declaration } }] && IsValue(declaration.Type),
            MemberAccessExpressionSyntax member => FieldOf(types, HlslWriteTarget.Strip(member.Target), member.Name) is { IsArray: true },
            ElementAccessExpressionSyntax element => IsValueArray(types, HlslWriteTarget.Strip(element.Target)),
            _ => false,
        };

        string? StructOf(ExpressionTypeEvaluator types, ExpressionSyntax owner)
            => owner is IdentifierExpressionSyntax identifier
               && binder.ResolveName(identifier) is { Candidates: [{ Type: { TypeName: "ConstantBuffer" or "ParameterBlock", IsArray: false } wrapper }] }
                ? wrapper.TemplateArgument
                : TypeOf(types, owner);

        // ConstantBuffer<T> の変数のメンバー (c.v) の型は、フィールドの宣言から決める。
        string? TypeOf(ExpressionTypeEvaluator types, ExpressionSyntax value)
            => types.Evaluate(value)
               ?? (value is MemberAccessExpressionSyntax member && FieldOf(types, HlslWriteTarget.Strip(member.Target), member.Name) is { IsArray: false, Parent: VariableDeclarationSyntax declaration }
                   ? declaration.Type.Name
                   : value is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } accessed ? PropertyType(StructOf(types, HlslWriteTarget.Strip(accessed.Target)), accessed.Name) : null);

        bool IsValue(TypeSyntax type) => !type.IsPointer && (binder.TypeSystem.TryDescribeNumeric(type.Name, out _) || binder.TryGetEnum(type.Name, out _) || IsPlainStruct(type.Name));

        bool IsPlainStruct(string name)
            => binder.IsStructType(name)
               && binder.Program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Where(s => s.Name == name).ToArray() is [{ Keyword.Text: "struct" }];

        string? DescribeVariable(ExpressionTypeEvaluator types, IdentifierExpressionSyntax identifier)
        {
            if (binder.ResolveName(identifier) is not { Kind: var kind, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable, Condition.IsAlways: true }] })
            {
                return null;
            }

            string[] modifiers = [.. declaration.ModifierTokens.Concat(declaration.Type.ModifierTokens).Select(t => t.Text)];

            if (kind == DeclaredNameKind.Local)
            {
                // let の変数は、初期値の型を特定できる場合だけ見る。ポインターの指す先には書き込める。
                bool isLet = declaration.Type.Name == "let" || modifiers.Contains("let");

                return isLet
                    ? variable.Initializer is { } initial and not PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AmpersandToken }
                      && types.Evaluate(initial) is { } type && (binder.TypeSystem.TryDescribeNumeric(type, out _) || IsPlainStruct(type))
                        ? $"'{identifier.Name}' は let で宣言している"
                        : null
                    : modifiers.Contains("const") && modifiers.All(m => m is "const" or "static") && IsValue(declaration.Type) ? $"'{identifier.Name}' は const で宣言している" : null;
            }

            if (kind != DeclaredNameKind.Global
                || modifiers.Any(m => m is not ("uniform" or "static" or "const" or "public" or "internal" or "private" or "row_major" or "column_major"))
                || !(IsValue(declaration.Type) || declaration.Type is { Name: "ConstantBuffer" or "ParameterBlock", IsPointer: false })
                || identifier.Ancestors().OfType<StructDeclarationSyntax>().Any(s => s.BaseType is not null || s.Members.OfType<VariableDeclarationSyntax>().Any(f => f.Variables.Any(v => v.Name == identifier.Name))))
            {
                return null;
            }

            return modifiers.Contains("const") ? $"'{identifier.Name}' は const で宣言している"
                : modifiers.Contains("static") ? null
                : $"'{identifier.Name}' は定数バッファの変数 (関数の外で static を付けずに宣言した変数) である";
        }
    }
}
