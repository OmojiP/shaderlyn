using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;

namespace Shaderlyn.Rules;

/// <summary><c>dx::HitObject</c>・線形代数の行列・成分が 5 つ以上のベクトル・リソースを、使用できない場所に使用しているコードを報告する (HL0405)。</summary>
/// <remarks>規則は DXC 1.10 の実測に基づく。FXC にはどの型も存在しない。</remarks>
internal sealed class RestrictedTypePlacementAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.RestrictedTypePlacement];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        ConditionMap conditions = compilation.GetConditionMap();
        Dictionary<AnalyzedProgram, (HashSet<FunctionDeclarationSyntax> Entries, RestrictedTypes Types)> programs = [];

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (node is not (TypeSyntax or InvocationExpressionSyntax or MemberAccessExpressionSyntax)
                || program.Tree.Language is not HlslLanguageOptions language
                || !HlslCompilerSets.Of(language).HasFlag(HlslCompilerSet.Dxc)
                || !compilation.IsReportable(node)
                || node.Ancestors().Any(a => a is TemplateDeclarationSyntax))
            {
                continue;
            }

            if (!programs.TryGetValue(program, out (HashSet<FunctionDeclarationSyntax> Entries, RestrictedTypes Types) known))
            {
                known = programs[program] = (EntriesOf(program), new RestrictedTypes(compilation, program));
            }

            SymbolCondition when = SymbolCondition.Always;
            (Restricted Found, string Place)? problem = node switch
            {
                TypeSyntax type => Describe(known.Types, known.Entries, type) ?? DescribeExport(compilation, program, type),
                InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Load" or "Store" } method } call
                    when !call.TypeArgumentTokens.IsDefaultOrEmpty && known.Types.Find(call.TypeArgumentTokens) is { Kind: RestrictedKind.Matrix or RestrictedKind.HitObject } inBuffer
                    => (inBuffer, $"{method.Name} の型引数"),
                InvocationExpressionSyntax call when NameOfStructCall(call) is { } function
                    && call.ArgumentExpressions.LastOrDefault() is { } payload
                    && FindValue(payload, known.Types, compilation.GetExpressionTypeBinder(program)) is { Kind: not RestrictedKind.Mutable } inPayload
                    => (inPayload, $"{function} に渡す構造体"),
                MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken, Parent: not InvocationExpressionSyntax } member
                    when FindLongVector(member.Target, known.Types, compilation.GetExpressionTypeBinder(program), out when) is { } vector
                    => (vector, $"成分の取り出し (.{member.Name}) "),
                _ => null,
            };

            if (problem is not { } found || LocationOf(node) is not { } location || reported.Contains(location))
            {
                continue;
            }

            string message = $"{found.Found.Type} は、{found.Place}には使用できません。"
                + (found.Found.Field is { } field ? $"フィールド '{field}' に含まれています。" : string.Empty)
                + HlslCompilerSet.Dxc.Suffix(HlslCompilerSets.Of(language));

            if (!when.IsAlways || conditions.GetCopyCondition(node) is not null)
            {
                reported.AddConditional(program, node, when, HlslRuleDescriptors.RestrictedTypePlacement, location, message, condition => [ConditionalReports.Describe(condition) + message]);
                continue;
            }

            reported.Add(location);
            context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.RestrictedTypePlacement, location, message));
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>報告する位置。マクロの本体に書いた型は、同じ本体を展開したほかの宣言と区別できるように、宣言した名前の位置にする。</summary>
    private static Location? LocationOf(ShaderSyntaxNode node)
    {
        ShaderSyntaxToken? name = node.Parent switch
        {
            FunctionDeclarationSyntax function => function.NameToken,
            ParameterSyntax parameter when IsInMacroBody() => parameter.NameToken,
            VariableDeclarationSyntax declaration when IsInMacroBody() => declaration.Variables.FirstOrDefault()?.NameToken,
            _ => null,
        };

        return name is { IsMissing: false } ? name.GetLocation() : node.GetLocation();

        bool IsInMacroBody() => node.DescendantTokens().FirstOrDefault() is { IsFromMacroExpansion: true, MacroArgumentSpan: null };
    }

    /// <summary>関数に渡す値の型を調べる。</summary>
    private static Restricted? FindValue(ExpressionSyntax value, RestrictedTypes types, ExpressionTypeBinder binder)
        => value is IdentifierExpressionSyntax identifier && binder.ResolveName(identifier).Candidates is [{ Declarator: { } declarator }]
            ? declarator switch
            {
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => types.Find(declaration.Type),
                ParameterSyntax parameter => types.Find(parameter.Type),
                _ => null,
            }
            : binder.GetEvaluatorFor(value).Evaluate(value) is { } name ? types.Find(name) : null;

    private static bool IsTypedResource(string name)
        => name is "Buffer" or "RWBuffer" or "RasterizerOrderedBuffer" || (ResourceElementTypeAnalyzer.IsResource(name) && name.Contains("Texture", StringComparison.Ordinal));

    /// <summary>構造体を渡す組み込み関数か、<c>dx::HitObject</c> のメソッドの名前。</summary>
    private static string? NameOfStructCall(InvocationExpressionSyntax call) => call.Target switch
    {
        IdentifierExpressionSyntax { Name: "TraceRay" or "CallShader" or "ReportHit" or "DispatchMesh" } function => function.Name,
        MemberAccessExpressionSyntax { Name: "GetAttributes", DotToken.Kind: ShaderSyntaxKind.DotToken } => "GetAttributes",
        MemberAccessExpressionSyntax { Name: "TraceRay" or "Invoke", Target: MemberAccessExpressionSyntax { Name: "HitObject" } } method => $"dx::HitObject::{method.Name}",
        _ => null,
    };

    /// <summary>成分が 5 つ以上のベクトルであることを、型の書き方から特定できる値を調べる。</summary>
    /// <param name="value">調べる値。</param>
    /// <param name="types">使用できる場所の限られた型。</param>
    /// <param name="binder">名前を解決する仕組み。</param>
    /// <param name="when">変数の宣言が構成によって異なる場合に、長いベクトルになる構成。</param>
    private static Restricted? FindLongVector(ExpressionSyntax value, RestrictedTypes types, ExpressionTypeBinder binder, out SymbolCondition when)
    {
        when = SymbolCondition.Always;

        if (value is ParenthesizedExpressionSyntax parenthesized)
        {
            return FindLongVector(parenthesized.Expression, types, binder, out when);
        }

        if (value is IdentifierExpressionSyntax name && binder.ResolveName(name) is { Candidates: { Length: > 1 } candidates })
        {
            (Restricted Found, SymbolCondition Condition)[] vectors = [.. candidates.Select(c => (Found: FindDeclared(c.Declarator), c.Condition))
                .Where(c => c.Found is { Kind: RestrictedKind.LongVector, Field: null }).Select(c => (c.Found!.Value, c.Condition))];

            if (vectors.Length == 0)
            {
                return null;
            }

            when = vectors.Select(v => v.Condition).Aggregate((a, b) => a.Or(b));
            return vectors[0].Found;
        }

        Restricted? found = value switch
        {
            CastExpressionSyntax cast => types.Find(cast.Type),
            InvocationExpressionSyntax { TargetName: "vector" } constructor => types.FindVector(constructor.TypeArgumentTokens),
            IdentifierExpressionSyntax identifier when binder.ResolveName(identifier) is { Candidates: [{ Declarator: { } declarator }] } => FindDeclared(declarator),
            _ => null,
        };

        return found is { Kind: RestrictedKind.LongVector, Field: null } ? found : null;

        Restricted? FindDeclared(ShaderSyntaxNode declarator) => declarator switch
        {
            VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax declaration } => types.Find(declaration.Type),
            ParameterSyntax { IsArray: false } parameter => types.Find(parameter.Type),
            _ => null,
        };
    }

    private static HashSet<FunctionDeclarationSyntax> EntriesOf(AnalyzedProgram program)
    {
        ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program).Where(f => f.IsDefinition)];
        return new HashSet<FunctionDeclarationSyntax>(
            functions.Where(f => f.Attributes.Any(a => a.Is("shader")))
                .Concat(SystemValueSemanticAnalyzer.EntryFunctions(program, functions).Select(e => e.Function))
                // パッチ定数の関数にも、エントリポイントと同じ制限がある。
                .SelectMany(entry => functions.Where(f => IsPatchConstantFunctionOf(f, entry)).Prepend(entry)),
            ReferenceEqualityComparer.Instance);
    }

    private static bool IsPatchConstantFunctionOf(FunctionDeclarationSyntax function, FunctionDeclarationSyntax entry)
        => entry.Attributes.Any(a => a.Is("patchconstantfunc") && a.ArgumentTokens is [{ } name] && name.Text.Trim('"') == function.Name);

    /// <summary>型を書いた場所で使用できない型と、その場所の説明を返す。</summary>
    private static (Restricted Found, string Place)? Describe(RestrictedTypes types, HashSet<FunctionDeclarationSyntax> entries, TypeSyntax type)
    {
        string name = type.NameToken.Text;

        // 要素の型の場所は、宣言の場所によらず決まる。
        (string Place, bool AllowsLongVector)? container = name switch
        {
            "ConstantBuffer" or "TextureBuffer" => (name, false),
            "StructuredBuffer" or "RWStructuredBuffer" or "RasterizerOrderedStructuredBuffer" or "AppendStructuredBuffer" or "ConsumeStructuredBuffer" => (name, true),
            "PointStream" or "LineStream" or "TriangleStream" => ("ジオメトリシェーダーのストリーム", false),
            "InputPatch" or "OutputPatch" => ("テッセレーションのパッチ", false),
            _ when IsTypedResource(name) => (name, true),
            _ when ResourceElementTypeAnalyzer.IsNodeRecord(name) => ("ノードシェーダーのレコード", false),
            _ => null,
        };

        if (container is { } element)
        {
            return types.Find(type.TemplateArguments) is { } inside && !(element.AllowsLongVector && inside.Kind == RestrictedKind.LongVector) && (!IsTypedResource(name) || inside.Kind == RestrictedKind.Matrix) && (inside.Kind != RestrictedKind.Mutable || name is "ConstantBuffer" or "TextureBuffer" or "StructuredBuffer") ? (inside, element.Place + (element.AllowsLongVector || name.EndsWith("Buffer", StringComparison.Ordinal) ? " の要素" : string.Empty)) : null;
        }

        string? place = null;
        bool allowsLongVector = false;
        bool allowsMatrix = false;

        switch (type.Parent)
        {
            case VariableDeclarationSyntax { Parent: CompilationUnitSyntax or NamespaceDeclarationSyntax or ConstantBufferDeclarationSyntax } variable:
                if (variable.HasModifier("groupshared"))
                {
                    (place, allowsLongVector) = ("groupshared の変数", true);
                }
                else if (variable.HasModifier("static"))
                {
                    (place, allowsLongVector, allowsMatrix) = ("グローバル変数", true, true);
                }
                else
                {
                    place = "定数バッファの変数 (static を付けていないグローバル変数を含む) ";
                }

                break;

            case ParameterSyntax { Parent: FunctionDeclarationSyntax function } when entries.Contains(function):
                place = "エントリポイントの仮引数";
                break;

            case FunctionDeclarationSyntax function when entries.Contains(function):
                place = "エントリポイントの戻り値";
                break;
        }

        return place is not null
            && types.Find(type) is { } found
            && (found.Kind != RestrictedKind.Mutable || place.StartsWith("定数バッファ", StringComparison.Ordinal))
            && !(allowsLongVector && found.Kind == RestrictedKind.LongVector)
            && !(allowsMatrix && found.Kind == RestrictedKind.Matrix)
                ? (found, place)
                : null;
    }

    /// <summary>ライブラリの外部へ公開する関数の仮引数と戻り値に使用した、リソースかそれを含む構造体を返す。</summary>
    private static (Restricted Found, string Place)? DescribeExport(ShaderCompilation compilation, AnalyzedProgram program, TypeSyntax type)
    {
        FunctionDeclarationSyntax? function = type.Parent as FunctionDeclarationSyntax ?? (type.Parent as ParameterSyntax)?.Parent as FunctionDeclarationSyntax;

        // lib_6_x は、リンクするまで関数の仮引数と戻り値を検査しない。
        return program.Unit.Target is { Stage: HlslShaderStage.Library, Minor: < 15 }
            && function is not null
            && HlslLibrary.IsExported(program, function)
            && ((ShaderModelAnalyzer.IsNodeType(type.Name) && !function.Attributes.Any(a => a.Is("shader")) ? (type.Name, null) : ResourceElementTypeAnalyzer.FindResource(compilation, program, type, type.Name.Split('<')[0])) is { } resource)
                ? (new Restricted(RestrictedKind.Resource, resource.Type, resource.Field), "外部へ公開する関数の仮引数と戻り値")
                : null;
    }

    internal enum RestrictedKind
    {
        Mutable,
        HitObject,
        Matrix,
        LongVector,
        Resource,
    }

    /// <summary>使用できる場所の限られた型。</summary>
    /// <param name="Kind">種類。</param>
    /// <param name="Type">型の書き方。</param>
    /// <param name="Field">構造体に含まれる場合の、フィールドの経路。</param>
    internal readonly record struct Restricted(RestrictedKind Kind, string Type, string? Field);

    /// <summary>型が、使用できる場所の限られた型か、それを含む構造体かを調べる。</summary>
    internal sealed class RestrictedTypes(ShaderCompilation compilation, AnalyzedProgram program)
    {
        private const int MaxDepth = 8;

        private static readonly Dictionary<string, ImmutableArray<ShaderSyntaxToken>> NoArguments = [];

        private readonly HlslAggregateTypes _types = new(compilation, program);
        private readonly ILookup<string, StructDeclarationSyntax> _structs = program.Structs
            .Concat(ExpressionTypeBinder.TemplateStructsOf(program.Tree.Root.Declarations).Select(t => t.Structure))
            .ToLookup(s => s.Name, StringComparer.Ordinal);

        private Dictionary<string, ImmutableArray<ShaderSyntaxToken>?>? _aliases;

        private readonly Dictionary<TypeSyntax, Restricted?> _found = new(ReferenceEqualityComparer.Instance);

        public Restricted? Find(TypeSyntax type)
        {
            if (!_found.TryGetValue(type, out Restricted? found))
            {
                _found[type] = found = Find(type, NoArguments, 0);
            }

            return found;
        }

        /// <summary>typedef と using の別名が指す型。同じ名前の別名が複数ある場合は <see langword="null"/>。</summary>
        private ImmutableArray<ShaderSyntaxToken>? AliasOf(string name)
        {
            _aliases ??= program.Tree.Root.DescendantNodesAndSelf()
                .Where(n => n.Parent is not (TemplateDeclarationSyntax or StructDeclarationSyntax))
                .Select(AliasIn)
                .Where(t => t.Name.Length > 0)
                .GroupBy(t => t.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToArray() is [{ } only] ? only.Type : (ImmutableArray<ShaderSyntaxToken>?)null, StringComparer.Ordinal);

            return _aliases.GetValueOrDefault(name);
        }

        private static (string Name, ImmutableArray<ShaderSyntaxToken> Type) AliasIn(SyntaxNode declaration) => declaration switch
        {
            TypedefDeclarationSyntax { Tokens.Length: > 1 } typedef => (typedef.Tokens[^1].Text, typedef.Tokens[..^1]),
            IncompleteDeclarationSyntax { Tokens: [{ Text: "using" }, { } alias, { Kind: ShaderSyntaxKind.EqualsToken }, .. var type, { Kind: ShaderSyntaxKind.SemicolonToken }] } => (alias.Text, type),
            _ => (string.Empty, []),
        };

        public Restricted? Find(string name) => Find(null, name, [], NoArguments, 0);

        /// <summary><c>vector&lt;…&gt;</c> の型引数を調べる。</summary>
        public Restricted? FindVector(ImmutableArray<ShaderSyntaxToken> arguments) => Find(null, "vector", arguments, NoArguments, 0);

        /// <summary>型引数の並びの、最初の型を調べる。</summary>
        public Restricted? Find(ImmutableArray<ShaderSyntaxToken> arguments)
            => Split(arguments) is [{ } first, ..] ? FindTokens(first, NoArguments, 0) : null;

        /// <summary>型の並びに含まれる、<c>dx::HitObject</c> か線形代数の行列の書き方。</summary>
        public string? FindObject(ImmutableArray<ShaderSyntaxToken> type)
            => FindTokens(type, NoArguments, 0) is { Kind: not (RestrictedKind.LongVector or RestrictedKind.Mutable) } found ? found.Type : null;

        private Restricted? Find(TypeSyntax type, Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bound, int depth)
            => type.QualifierTokens.IsDefaultOrEmpty && type.NameToken.Text != "__builtin_LinAlgMatrix" && AliasOf(type.NameToken.Text) is { Length: > 0 } aliased && _structs[type.NameToken.Text].FirstOrDefault() is null
                ? FindTokens(aliased, bound, depth + 1)
                : type.AliasOf is { } alias
                ? Find(null, alias, [], bound, depth)
                : Find(type.QualifierTokens is [.., { } qualifier, _] ? qualifier.Text : null, type.NameToken.Text, type.TemplateArguments, bound, depth);

        private Restricted? FindTokens(ImmutableArray<ShaderSyntaxToken> tokens, Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bound, int depth)
        {
            string? qualifier = null;

            while (tokens is [{ } outer, { Kind: ShaderSyntaxKind.ColonColonToken }, ..])
            {
                qualifier = outer.Text;
                tokens = tokens[2..];
            }

            // 行列の属性 ([[__LinAlgMatrix_Attributes(…)]]) は、型の種類を変えない。
            if (tokens is [{ Text: "__builtin_LinAlgMatrix" } handle, { Kind: ShaderSyntaxKind.OpenBracketToken }, ..])
            {
                tokens = [handle];
            }

            return tokens switch
            {
                [{ } only] => Find(qualifier, only.Text, [], bound, depth),
                [{ } name, { Kind: ShaderSyntaxKind.LessThanToken }, .., _] => Find(qualifier, name.Text, tokens[2..^1], bound, depth),
                _ => null,
            };
        }

        private Restricted? Find(string? qualifier, string name, ImmutableArray<ShaderSyntaxToken> arguments, Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bound, int depth)
        {
            if (depth > MaxDepth)
            {
                return null;
            }

            if (qualifier is null && bound.TryGetValue(name, out ImmutableArray<ShaderSyntaxToken> actual))
            {
                return FindTokens(actual, NoArguments, depth + 1);
            }

            switch (name)
            {
                case "HitObject" when qualifier == "dx":
                    return new Restricted(RestrictedKind.HitObject, "dx::HitObject", null);

                case "__builtin_LinAlgMatrix":
                    return new Restricted(RestrictedKind.Matrix, "線形代数の行列", null);

                case "vector" when Split(arguments) is [{ } scalar, [{ } length]]:
                    if (bound.TryGetValue(length.Text, out ImmutableArray<ShaderSyntaxToken> given) && given is [{ } value])
                    {
                        length = value;
                    }

                    return _types.LiteralOf(length) is > 4 and { } count
                        ? new Restricted(RestrictedKind.LongVector, $"成分が 5 つ以上のベクトル (vector<{string.Concat(scalar.Select(t => t.Text))}, {count}>)", null)
                        : null;
            }

            if (qualifier is null && arguments.IsEmpty && _structs[name].FirstOrDefault() is null && AliasOf(name) is { Length: > 0 } aliased)
            {
                return FindTokens(aliased, bound, depth + 1);
            }

            StructDeclarationSyntax[] structures = [.. _structs[name].Where(s => qualifier is null || s.FirstAncestorOrDefault<NamespaceDeclarationSyntax>()?.Name == qualifier)];

            // 特殊化がある場合は、どの定義も使用できる場所の限られた型を含むときだけ、最初の定義で説明する。
            if (structures.Count(s => s.SpecializationTokens.IsEmpty) != 1)
            {
                return null;
            }

            Restricted? result = null;

            foreach (StructDeclarationSyntax structure in structures.OrderBy(s => s.SpecializationTokens.Length))
            {
                if (FindIn(structure, arguments, bound, depth) is not { } inside)
                {
                    return null;
                }

                result ??= inside;
            }

            return result;
        }

        private Restricted? FindIn(StructDeclarationSyntax structure, ImmutableArray<ShaderSyntaxToken> arguments, Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bound, int depth)
        {
            Dictionary<string, ImmutableArray<ShaderSyntaxToken>> inner = NoArguments;

            if (structure is { SpecializationTokens.IsEmpty: true, Parent: TemplateDeclarationSyntax template })
            {
                ImmutableArray<ShaderSyntaxToken>[] given = [.. Split(arguments).Select(a => a is [{ } single] && bound.TryGetValue(single.Text, out ImmutableArray<ShaderSyntaxToken> outer) ? outer : a)];

                if (given.Length != template.ParameterNames.Length)
                {
                    return null;
                }

                inner = template.ParameterNames.Zip(given).DistinctBy(p => p.First).ToDictionary(p => p.First, p => p.Second);
            }

            ConditionMap conditions = compilation.GetConditionMap();
            ILookup<string, ImmutableArray<ShaderSyntaxToken>> aliases = structure.Members.Select(AliasIn).Where(a => a.Name.Length > 0).ToLookup(a => a.Name, a => a.Type, StringComparer.Ordinal);

            foreach (VariableDeclarationSyntax field in structure.Fields)
            {
                if (field.HasModifier("mutable"))
                {
                    return new Restricted(RestrictedKind.Mutable, "mutable のフィールドを持つ構造体", field.Variables.First().Name);
                }

                if (!field.HasModifier("static")
                    && conditions.GetCondition(field).Equals(conditions.GetCondition(structure))
                    && (aliases[field.Type.NameToken.Text].ToArray() is [var aliased] ? FindTokens(aliased, inner, depth + 1) : Find(field.Type, inner, depth + 1)) is { } found)
                {
                    string own = field.Variables.First().Name;
                    return found with { Field = found.Field is null ? own : $"{own}.{found.Field}" };
                }
            }

            return structure.BaseType is { } parent ? Find(parent, inner, depth + 1) : null;
        }

        /// <summary>型引数を、外側のカンマで区切る。</summary>
        internal static ImmutableArray<ImmutableArray<ShaderSyntaxToken>> Split(ImmutableArray<ShaderSyntaxToken> tokens)
        {
            ImmutableArray<ImmutableArray<ShaderSyntaxToken>>.Builder parts = ImmutableArray.CreateBuilder<ImmutableArray<ShaderSyntaxToken>>();
            int depth = 0;
            int start = 0;

            for (int i = 0; i < tokens.Length; i++)
            {
                depth += tokens[i].Kind switch
                {
                    ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.OpenParenToken => 1,
                    ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.CloseParenToken => -1,
                    _ => 0,
                };

                if (depth == 0 && tokens[i].Kind == ShaderSyntaxKind.CommaToken)
                {
                    parts.Add(tokens[start..i]);
                    start = i + 1;
                }
            }

            if (start < tokens.Length)
            {
                parts.Add(tokens[start..]);
            }

            return parts.ToImmutable();
        }
    }
}
