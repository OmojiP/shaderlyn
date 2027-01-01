using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>誤った packoffset の指定を報告する (HL0213)。</summary>
/// <remarks>
/// 決まりは DXC 1.10 と FXC 10.1 の実測に基づく。木をコンパイルするコンパイラのどれかが誤りにするものを報告し、片方だけが誤りにするものはそのコンパイラを添える。
/// 重なりの条件は、コンパイラによって異なる。DXC は、開始の位置が異なる変数の、配列や行列の余白を数えない範囲を比較する。
/// FXC は、使用する <c>cbuffer</c> だけについて、実際に配置される成分を比較する。実行時に決まる添字で参照する変数の重なりは、誤りにしない。
/// </remarks>
internal sealed partial class PackOffsetAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.InvalidPackOffset];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);
        Dictionary<AnalyzedProgram, Layout> layouts = [];

        void Report(Location? location, string message)
        {
            if (location is not null && reported.Add(location))
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.InvalidPackOffset, location, message));
            }
        }

        foreach ((ShaderSyntaxNode node, AnalyzedProgram program) in compilation.EnumerateRuleNodes())
        {
            if (program.Tree.Language is not HlslLanguageOptions language || !compilation.IsReportable(node))
            {
                continue;
            }

            HlslCompilerSet compilers = HlslCompilerSets.Of(language);

            switch (node)
            {
                case VariableDeclarationSyntax variable when variable.Parent is not ConstantBufferDeclarationSyntax:
                    foreach (SemanticSyntax annotation in variable.Variables.SelectMany(v => v.Semantics).Where(IsPackOffset))
                    {
                        Report(annotation.GetLocation(), "packoffset は、cbuffer と tbuffer の中の変数にだけ指定できます。");
                    }

                    break;
                case ConstantBufferDeclarationSyntax buffer:
                    if (!layouts.TryGetValue(program, out Layout? layout))
                    {
                        layouts.Add(program, layout = new Layout(compilation, program, language));
                    }

                    CheckBuffer(compilation, program, buffer, compilers, layout, Report);
                    break;
            }
        }
    }

    /// <summary>packoffset の注釈か。</summary>
    private static bool IsPackOffset(SemanticSyntax annotation)
        => annotation.HasArguments && annotation.Name == "packoffset";

    /// <summary>cbuffer・tbuffer の変数の packoffset を検査する。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">木。</param>
    /// <param name="buffer">cbuffer・tbuffer。</param>
    /// <param name="compilers">木をコンパイルするコンパイラ。</param>
    /// <param name="layout">変数の配置。</param>
    /// <param name="report">報告する関数。</param>
    private static void CheckBuffer(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        ConstantBufferDeclarationSyntax buffer,
        HlslCompilerSet compilers,
        Layout layout,
        Action<Location?, string> report)
    {
        // DXIL を出力する DXC は、1.8 まで重なりを受け付ける。SPIR-V の出力では、どのバージョンも誤りにする。
        IHlslEnvironment? environment = compilation.Environment as IHlslEnvironment;
        bool rejectsOverlap = environment is null || (program.Tree.Hlsl().CompileTargets is { IsDefaultOrEmpty: false } targets
            ? targets.Any(t => t.Dialect.Compiler == HlslCompiler.Dxc && environment.GetDxilCompilerVersion(t) is not < 109)
            : environment.GetDxilCompilerVersion(null) is not < 109);
        List<(VariableDeclaratorSyntax Variable, bool Packed)> members = [];
        List<(string Name, int Start, int? Count, HashSet<int>? Components)> placed = [];
        bool isUsed = buffer.Keyword.Text == "cbuffer" && buffer.Fields.Any(f => f.Variables.Any(layout.IsUsed));

        foreach (VariableDeclarationSyntax field in buffer.Fields.Where(f => !f.HasModifier("static")))
        {
            foreach (VariableDeclaratorSyntax variable in field.Variables)
            {
                SemanticSyntax? last = null;

                foreach (SemanticSyntax annotation in variable.Semantics.Where(IsPackOffset))
                {
                    last = annotation;

                    if (Problem(compilation, program, field, variable, annotation) is { } message)
                    {
                        report(annotation.GetLocation(), message);
                        last = null;
                    }
                }

                members.Add((variable, variable.Semantics.Any(IsPackOffset)));

                // DXC は最後の packoffset を使用する。
                if (last is null || StartOf(last) is not { } start)
                {
                    continue;
                }

                int? count = layout.CountOf(field, variable);
                HashSet<int>? components = isUsed && !layout.IsIndexedDynamically(variable) ? layout.ComponentsOf(start, field, variable) : null;

                foreach ((string name, int otherStart, int? otherCount, HashSet<int>? otherComponents) in placed)
                {
                    HlslCompilerSet rejecting = HlslCompilerSet.None;

                    if (rejectsOverlap && start != otherStart && count is { } length && otherCount is { } otherLength && start < otherStart + otherLength && otherStart < start + length)
                    {
                        rejecting |= HlslCompilerSet.Dxc;
                    }

                    if (components is not null && otherComponents?.Overlaps(components) == true)
                    {
                        rejecting |= HlslCompilerSet.Fxc;
                    }

                    if ((rejecting & compilers) != HlslCompilerSet.None)
                    {
                        report(last.GetLocation(), $"'{variable.Name}' の packoffset が '{name}' と重なっています。{rejecting.Suffix(compilers)}");
                        break;
                    }
                }

                placed.Add((variable.Name, start, count, components));
            }
        }

        // FXC は packoffset を指定していない変数のそれぞれで報告する (DXC は cbuffer に警告を出す)。
        if ((compilers & HlslCompilerSet.Fxc) != 0 && members.Any(m => m.Packed) && members.Any(m => !m.Packed))
        {
            foreach ((VariableDeclaratorSyntax mixed, _) in members.Where(m => !m.Packed))
            {
                report(mixed.NameToken.GetLocation(),
                    $"この cbuffer には、packoffset を指定した変数と指定していない変数が混ざっています。{HlslCompilerSet.Fxc.Suffix(compilers)}");
            }
        }
    }

    /// <summary>1 つの packoffset の誤りを求める。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">木。</param>
    /// <param name="field">変数の宣言。</param>
    /// <param name="variable">変数。</param>
    /// <param name="annotation">packoffset の注釈。</param>
    /// <returns>文。誤りが存在しない場合は <see langword="null"/>。</returns>
    private static string? Problem(ShaderCompilation compilation, AnalyzedProgram program, VariableDeclarationSyntax field, VariableDeclaratorSyntax variable, SemanticSyntax annotation)
    {
        Match match = OffsetPattern().Match(string.Concat(annotation.ArgumentTokens.Select(t => t.Text)));

        if (!match.Success)
        {
            return "packoffset の引数の書き方が誤っています。packoffset(c0) や packoffset(c1.y) のように指定してください。";
        }

        string register = match.Groups["register"].Value;

        if (register[0] is not ('c' or 'C'))
        {
            return $"'{register}' は packoffset に使用できません。packoffset には c のレジスタを指定してください (c0 など)。";
        }

        if (!match.Groups["component"].Success)
        {
            return null;
        }

        string component = match.Groups["component"].Value;
        int offset = component.Length == 1 ? "xyzw".IndexOf(component[0]) is >= 0 and var xyzw ? xyzw : "rgba".IndexOf(component[0]) : -1;

        if (offset < 0)
        {
            return $"'{component}' は packoffset の成分として使用できません。成分は x・y・z・w (r・g・b・a) のどれか 1 つで指定してください。";
        }

        if (offset == 0)
        {
            return null;
        }

        string typeName = field.Type.Name;
        bool numeric = compilation.TypeSystem.TryDescribeNumeric(typeName, out ShaderNumericShape shape);

        if (variable.IsArray || (numeric && shape.Kind == ShaderNumericKind.Matrix) || (!numeric && IsStruct(program, typeName)))
        {
            return $"配列・行列・構造体は、レジスタの先頭 (.x) からしか置けません。'{register}.{component}' は使用できません。";
        }

        return numeric && offset + shape.Columns > 4
            ? $"'{typeName}' を '{register}.{component}' から置くと、レジスタの 4 成分の境界をまたぎます。"
            : null;
    }

    /// <summary>packoffset の位置を、成分の番号で表した値 (c1.y → 5)。読み取れない場合は <see langword="null"/>。</summary>
    private static int? StartOf(SemanticSyntax annotation)
    {
        Match match = OffsetPattern().Match(string.Concat(annotation.ArgumentTokens.Select(t => t.Text)));

        if (!match.Success || !int.TryParse(match.Groups["register"].ValueSpan[1..], out int index))
        {
            return null;
        }

        int offset = match.Groups["component"].Success ? Math.Max("xyzw".IndexOf(match.Groups["component"].Value[0]), "rgba".IndexOf(match.Groups["component"].Value[0])) : 0;
        return (index * 4) + offset;
    }

    /// <summary>木の中で宣言された構造体の名前か。</summary>
    private static bool IsStruct(AnalyzedProgram program, string typeName)
        => program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>().Any(s => s.Name == typeName);

    /// <summary>packoffset の引数 (<c>c0</c>・<c>c1.y</c>)。</summary>
    [GeneratedRegex(@"^(?<register>[A-Za-z]\d+)(\.(?<component>[A-Za-z]+))?$")]
    private static partial Regex OffsetPattern();

    /// <summary>定数バッファの変数の配置。</summary>
    internal sealed class Layout(ShaderCompilation compilation, AnalyzedProgram program, HlslLanguageOptions language)
    {
        private const int MaxDepth = 8;
        private const int MaxComponents = 16384;

        private readonly HlslAggregateTypes _types = new(compilation, program);
        private readonly HlslConstantEvaluator _constants = new(compilation, program, new HlslAggregateTypes(compilation, program));
        private readonly HlslConsumedVariables _used = new(compilation, program);
        private readonly bool _sixteenBit = language.Dialects.IsDefaultOrEmpty || language.Dialects.Any(d => d.Enable16BitTypes);

        private HashSet<string>? _indexed;

        /// <summary>出力するコードで変数を使用するか。</summary>
        public bool IsUsed(VariableDeclaratorSyntax variable) => _used.Contains(variable);

        /// <summary>実行時に決まる添字で、変数の要素を参照するか。</summary>
        public bool IsIndexedDynamically(VariableDeclaratorSyntax variable)
        {
            _indexed ??= [.. program.Tree.Root.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>()
                .Where(e => _constants.Evaluate(e.Index) is null)
                .SelectMany(e => e.Target.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>())
                .Select(i => i.Name)];
            return _indexed.Contains(variable.Name);
        }

        /// <summary>余白を数えない、4 バイト単位の成分の数。特定できない場合は <see langword="null"/>。</summary>
        public int? CountOf(VariableDeclarationSyntax field, VariableDeclaratorSyntax variable, int depth = 0)
        {
            if (ElementsOf(field, variable) is not { } elements)
            {
                return null;
            }

            if (compilation.TypeSystem.TryDescribeNumeric(field.Type.Name, out ShaderNumericShape shape))
            {
                return WidthOf(shape.BaseName) is { } width ? elements * shape.Rows * shape.Columns * width : null;
            }

            int total = 0;

            foreach ((VariableDeclarationSyntax member, VariableDeclaratorSyntax inner) in MembersOf(field.Type.Name, depth) ?? [(field, variable)])
            {
                if (ReferenceEquals(inner, variable) || CountOf(member, inner, depth + 1) is not { } count)
                {
                    return null;
                }

                total += count;
            }

            return total * elements;
        }

        /// <summary>FXC が変数を配置する成分の番号。特定できない場合は <see langword="null"/>。</summary>
        public HashSet<int>? ComponentsOf(int start, VariableDeclarationSyntax field, VariableDeclaratorSyntax variable)
        {
            HashSet<int> components = [];
            return Place(components, start, field, variable, 0) is null ? null : components;
        }

        private int? Place(HashSet<int> components, int offset, VariableDeclarationSyntax field, VariableDeclaratorSyntax variable, int depth, int? count = null)
        {
            if ((count ?? ElementsOf(field, variable)) is not { } elements)
            {
                return null;
            }

            bool isNumeric = compilation.TypeSystem.TryDescribeNumeric(field.Type.Name, out ShaderNumericShape shape);
            (VariableDeclarationSyntax, VariableDeclaratorSyntax)[]? members = isNumeric ? null : MembersOf(field.Type.Name, depth);

            if (isNumeric ? WidthOf(shape.BaseName) != 1 : members is null)
            {
                return null;
            }

            (int Registers, int Columns)? matrix = null;

            if (isNumeric && shape.Kind == ShaderNumericKind.Matrix)
            {
                bool isRowMajor = Has("row_major");

                // 行と列のどちらを優先するかは、コンパイラの指定や #pragma pack_matrix で変わる。
                if (!isRowMajor && !Has("column_major") && shape.Rows != shape.Columns)
                {
                    return null;
                }

                matrix = isRowMajor ? (shape.Rows, shape.Columns) : (shape.Columns, shape.Rows);
            }

            for (int i = 0; i < elements; i++)
            {
                int length = shape.Rows * shape.Columns;

                if (variable.IsArray || field.Type.ArrayRanks.Length > 0 || !isNumeric || matrix is not null || (offset % 4) + length > 4)
                {
                    offset = (offset + 3) / 4 * 4;
                }

                if (members is not null)
                {
                    foreach ((VariableDeclarationSyntax member, VariableDeclaratorSyntax inner) in members)
                    {
                        if (Place(components, offset, member, inner, depth + 1) is not { } end)
                        {
                            return null;
                        }

                        offset = end;
                    }
                }
                else if (matrix is { } order)
                {
                    for (int register = 0; register < order.Registers; register++)
                    {
                        components.UnionWith(Enumerable.Range(offset + (register * 4), order.Columns));
                    }

                    offset += ((order.Registers - 1) * 4) + order.Columns;
                }
                else
                {
                    components.UnionWith(Enumerable.Range(offset, length));
                    offset += length;
                }
            }

            return offset;

            bool Has(string modifier) => field.HasModifier(modifier) || field.Type.ModifierTokens.Any(t => t.Text == modifier);
        }

        /// <summary>式の値が、定数バッファの最後のレジスターより後にあるか。配置を特定できない場合は <see langword="false"/>。</summary>
        /// <param name="access">定数バッファの変数の、フィールドか要素。</param>
        /// <param name="constants">添字の値を求める仕組み。</param>
        public bool IsOutsideBuffer(ExpressionSyntax access, HlslConstantEvaluator constants)
        {
            if (HlslWrite.RootOf(access) is not { } root || compilation.GetExpressionTypeBinder(program).ResolveName(root) is not { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable }] }
                || declaration.HasModifier("static") || declaration.HasModifier("groupshared"))
            {
                return false;
            }

            (VariableDeclarationSyntax Field, VariableDeclaratorSyntax Variable)[] members;
            string? structure = declaration.Type is { Name: "ConstantBuffer", TemplateArguments: [{ } element] } && !variable.IsArray ? element.Text : null;

            if (structure is not null)
            {
                members = MembersOf(structure, 0) ?? [];
            }
            else if (declaration.Parent is ConstantBufferDeclarationSyntax buffer)
            {
                members = [.. buffer.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>().SelectMany(f => f.Variables.Select(v => (f, v)))];
            }
            else
            {
                members = [.. program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>().Where(f => !f.HasModifier("static") && !f.HasModifier("groupshared")
                    && (compilation.TypeSystem.TryDescribeNumeric(f.Type.Name, out _) || IsStruct(program, f.Type.Name))).SelectMany(f => f.Variables.Select(v => (f, v)))];
            }

            if (members.Any(m => m.Field.DescendantTokens().Any(t => t.Text is "packoffset" or "register")))
            {
                return false;
            }

            int end = 0;
            int? start = structure is null ? null : 0;

            foreach ((VariableDeclarationSyntax field, VariableDeclaratorSyntax member) in members)
            {
                if (member == variable)
                {
                    start = end;
                }

                if (Place([], end, field, member, 0) is not { } next)
                {
                    return false;
                }

                end = next;
            }

            return start is { } from && Locate(access) is { } located && located.Offset / 4 >= (end + 3) / 4;

            // 式が指す変数と、その中の要素の位置。
            (int Offset, VariableDeclarationSyntax Field, VariableDeclaratorSyntax Variable, int Rank)? Locate(ExpressionSyntax expression)
            {
                switch (expression)
                {
                    case ParenthesizedExpressionSyntax parenthesized:
                        return Locate(parenthesized.Expression);

                    case IdentifierExpressionSyntax:
                        return (structure is null ? Align(from, declaration, variable) : 0, declaration, variable, 0);

                    case MemberAccessExpressionSyntax member when Locate(member.Target) is { } owner:
                        if (MembersOf(owner.Field == declaration && structure is not null ? structure : owner.Field.Type.Name, 0) is not { } fields)
                        {
                            return compilation.TypeSystem.TryDescribeNumeric(owner.Field.Type.Name, out _) ? owner : null;
                        }

                        int offset = owner.Offset;

                        foreach ((VariableDeclarationSyntax field, VariableDeclaratorSyntax inner) in fields)
                        {
                            if (inner.Name == member.Name)
                            {
                                return (Align(offset, field, inner), field, inner, 0);
                            }

                            if (Place([], offset, field, inner, 1) is not { } next)
                            {
                                return null;
                            }

                            offset = next;
                        }

                        return null;

                    case ElementAccessExpressionSyntax indexed when Locate(indexed.Target) is { } array:
                        ImmutableArray<int?> dimensions = _types.Declared(array.Field.Type.Name, array.Variable.AllArrayRanks).Dimensions;

                        // ベクトルと行列の中の位置は、先頭の成分の位置とみなす。
                        if (array.Rank >= dimensions.Length)
                        {
                            return array;
                        }

                        return constants.Evaluate(indexed.Index) is { IsInteger: true, Value: >= 0 and < MaxComponents } index && Place([], 0, array.Field, array.Variable, 0, count: 1) is { } size
                            ? (array.Offset + ((int)index.Value * ((size + 3) / 4 * 4) * dimensions.Skip(array.Rank + 1).Aggregate(1, (total, d) => total * (d ?? 1))), array.Field, array.Variable, array.Rank + 1)
                            : null;

                    default:
                        return null;
                }
            }
        }

        /// <summary>変数の先頭の位置。配列・構造体・行列と、レジスターをまたぐベクトルは、次のレジスターに配置する。</summary>
        private int Align(int offset, VariableDeclarationSyntax field, VariableDeclaratorSyntax variable)
            => variable.IsArray || field.Type.ArrayRanks.Length > 0 || !compilation.TypeSystem.TryDescribeNumeric(field.Type.Name, out ShaderNumericShape shape) || shape.Kind == ShaderNumericKind.Matrix || (offset % 4) + shape.Columns > 4
                ? (offset + 3) / 4 * 4
                : offset;

        /// <summary>配列の要素の総数。配列でない場合は 1、特定できない場合は <see langword="null"/>。</summary>
        private int? ElementsOf(VariableDeclarationSyntax field, VariableDeclaratorSyntax variable)
        {
            long total = 1;

            foreach (int? length in _types.Declared(field.Type.Name, variable.AllArrayRanks).Dimensions)
            {
                if (length is not > 0 || (total *= length.Value) > MaxComponents)
                {
                    return null;
                }
            }

            return (int)total;
        }

        /// <summary>構造体のフィールド。構造体を特定できない場合は <see langword="null"/>。</summary>
        private (VariableDeclarationSyntax, VariableDeclaratorSyntax)[]? MembersOf(string type, int depth)
            => depth > MaxDepth || program.Structs.Where(s => s.Name == type).ToArray() is not [{ BaseType: null, Parent: not TemplateDeclarationSyntax } structure]
                ? null
                : [.. structure.Fields.Where(f => !f.HasModifier("static")).SelectMany(f => f.Variables.Select(v => (f, v)))];

        /// <summary>スカラーの大きさ (4 バイト単位)。4 バイトの倍数でない場合は <see langword="null"/>。</summary>
        private int? WidthOf(string name) => name switch
        {
            "float" or "int" or "uint" or "bool" or "dword" or "float32_t" or "int32_t" or "uint32_t" => 1,
            "half" or "min16float" or "min10float" or "min16int" or "min12int" or "min16uint" => _sixteenBit ? null : 1,
            "double" or "float64_t" or "int64_t" or "uint64_t" => 2,
            _ => null,
        };
    }
}
