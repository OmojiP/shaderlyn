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

/// <summary><c>dx::HitObject</c>・線形代数の行列・成分が 5 つ以上のベクトル・リソースを、使用できない場所に使用しているコードを報告する (HL0379)。</summary>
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
            if (node is not (TypeSyntax or InvocationExpressionSyntax)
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

            (Restricted Found, string Place)? problem = node switch
            {
                TypeSyntax type => Describe(known.Types, known.Entries, type) ?? DescribeExport(compilation, program, type),
                InvocationExpressionSyntax { TargetName: "TraceRay" or "CallShader" } call
                    when call.ArgumentExpressions.LastOrDefault() is { } payload
                        && compilation.GetExpressionTypeBinder(program).GetEvaluatorFor(call).Evaluate(payload) is { } name
                        && known.Types.Find(name) is { Kind: not RestrictedKind.Mutable } inPayload
                    => (inPayload, $"{call.TargetName} に渡す構造体"),
                _ => null,
            };

            if (problem is not { } found || node.GetLocation() is not { } location || reported.Contains(location))
            {
                continue;
            }

            string message = $"{found.Found.Type} は、{found.Place}には使用できません。"
                + (found.Found.Field is { } field ? $"フィールド '{field}' に含まれています。" : string.Empty)
                + HlslCompilerSet.Dxc.Suffix(HlslCompilerSets.Of(language));

            if (conditions.GetCopyCondition(node) is not null)
            {
                reported.AddConditional(program, node, SymbolCondition.Always, HlslRuleDescriptors.RestrictedTypePlacement, location, message, when => [ConditionalReports.Describe(when) + message]);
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

    private static HashSet<FunctionDeclarationSyntax> EntriesOf(AnalyzedProgram program)
    {
        ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program.Tree.Root.Declarations).Where(f => f.IsDefinition)];
        return new HashSet<FunctionDeclarationSyntax>(
            functions.Where(f => f.Attributes.Any(a => a.Name.Equals("shader", StringComparison.OrdinalIgnoreCase)))
                .Concat(SystemValueSemanticAnalyzer.EntryFunctions(program, functions).Select(e => e.Function)),
            ReferenceEqualityComparer.Instance);
    }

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
            _ when ResourceElementTypeAnalyzer.IsNodeRecord(name) => ("ノードシェーダーのレコード", false),
            _ => null,
        };

        if (container is { } element)
        {
            return types.Find(type.TemplateArguments) is { } inside && !(element.AllowsLongVector && inside.Kind == RestrictedKind.LongVector) && (inside.Kind != RestrictedKind.Mutable || name is "ConstantBuffer" or "TextureBuffer" or "StructuredBuffer") ? (inside, element.Place + (element.AllowsLongVector || name.EndsWith("Buffer", StringComparison.Ordinal) ? " の要素" : string.Empty)) : null;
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

    /// <summary>ライブラリの <c>export</c> の関数の仮引数と戻り値に使用した、リソースかそれを含む構造体を返す。</summary>
    private static (Restricted Found, string Place)? DescribeExport(ShaderCompilation compilation, AnalyzedProgram program, TypeSyntax type)
    {
        FunctionDeclarationSyntax? function = type.Parent as FunctionDeclarationSyntax ?? (type.Parent as ParameterSyntax)?.Parent as FunctionDeclarationSyntax;

        return program.Unit.Target is { Stage: HlslShaderStage.Library }
            && function is { IsDefinition: true }
            && function.ModifierTokens.Any(m => m.Text == "export")
            && !function.ModifierTokens.Any(m => m.Text == "static")
            && ResourceElementTypeAnalyzer.FindResource(compilation, program, type, type.Name.Split('<')[0]) is { } resource
                ? (new Restricted(RestrictedKind.Resource, resource.Type, resource.Field), "export の関数の仮引数と戻り値")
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

        public Restricted? Find(TypeSyntax type) => Find(type, NoArguments, 0);

        public Restricted? Find(string name) => Find(null, name, [], NoArguments, 0);

        /// <summary>型引数の並びの、最初の型を調べる。</summary>
        public Restricted? Find(ImmutableArray<ShaderSyntaxToken> arguments)
            => Split(arguments) is [{ } first, ..] ? FindTokens(first, NoArguments, 0) : null;

        /// <summary>型の並びに含まれる、<c>dx::HitObject</c> か線形代数の行列の書き方。</summary>
        public string? FindObject(ImmutableArray<ShaderSyntaxToken> type)
            => FindTokens(type, NoArguments, 0) is { Kind: not (RestrictedKind.LongVector or RestrictedKind.Mutable) } found ? found.Type : null;

        private Restricted? Find(TypeSyntax type, Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bound, int depth)
            => type.AliasOf is { } alias
                ? Find(null, alias, [], bound, depth)
                : Find(type.QualifierTokens is [{ } qualifier, _] ? qualifier.Text : null, type.NameToken.Text, type.TemplateArguments, bound, depth);

        private Restricted? FindTokens(ImmutableArray<ShaderSyntaxToken> tokens, Dictionary<string, ImmutableArray<ShaderSyntaxToken>> bound, int depth)
        {
            string? qualifier = null;

            if (tokens is [{ } outer, { Kind: ShaderSyntaxKind.ColonColonToken }, ..])
            {
                qualifier = outer.Text;
                tokens = tokens[2..];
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

            if (qualifier is not null || _structs[name].ToArray() is not [{ } structure])
            {
                return null;
            }

            Dictionary<string, ImmutableArray<ShaderSyntaxToken>> inner = NoArguments;

            if (structure.Parent is TemplateDeclarationSyntax template)
            {
                ImmutableArray<ShaderSyntaxToken>[] given = [.. Split(arguments).Select(a => a is [{ } single] && bound.TryGetValue(single.Text, out ImmutableArray<ShaderSyntaxToken> outer) ? outer : a)];

                if (given.Length != template.ParameterNames.Length)
                {
                    return null;
                }

                inner = template.ParameterNames.Zip(given).DistinctBy(p => p.First).ToDictionary(p => p.First, p => p.Second);
            }

            ConditionMap conditions = compilation.GetConditionMap();

            foreach (VariableDeclarationSyntax field in structure.Fields)
            {
                if (field.HasModifier("mutable"))
                {
                    return new Restricted(RestrictedKind.Mutable, "mutable のフィールドを持つ構造体", field.Variables.First().Name);
                }

                if (!field.HasModifier("static")
                    && conditions.GetCondition(field).Equals(conditions.GetCondition(structure))
                    && Find(field.Type, inner, depth + 1) is { } found)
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
