using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>ワークグラフのノードシェーダーの、属性と仮引数の誤り (HL0702) を報告する。</summary>
/// <remarks>規則は DXC 1.10 の実測に基づく。レコードに使用できない型は HL0403 が報告する。</remarks>
internal sealed class NodeShaderAnalyzer : SemanticRuleAnalyzer
{
    private const string Broadcasting = "broadcasting";
    private const string Coalescing = "coalescing";
    private const string Thread = "thread";

    /// <summary>入力の型と、使用できる <c>[NodeLaunch]</c> の値。</summary>
    private static readonly FrozenDictionary<string, string> Inputs = new Dictionary<string, string>
    {
        ["DispatchNodeInputRecord"] = Broadcasting,
        ["RWDispatchNodeInputRecord"] = Broadcasting,
        ["GroupNodeInputRecords"] = Coalescing,
        ["RWGroupNodeInputRecords"] = Coalescing,
        ["EmptyNodeInput"] = Coalescing,
        ["ThreadNodeInputRecord"] = Thread,
        ["RWThreadNodeInputRecord"] = Thread,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> Outputs = new[] { "NodeOutput", "NodeOutputArray", "EmptyNodeOutput", "EmptyNodeOutputArray" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> NodeAttributes = new[]
    {
        "nodelaunch", "nodeisprogramentry", "nodeid", "nodelocalrootargumentstableindex", "nodeshareinputof", "nodedispatchgrid", "nodemaxdispatchgrid", "nodemaxrecursiondepth",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.InvalidNodeShader];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (compilation.Environment is IHlslEnvironment { SupportsNodeShaders: false })
        {
            return;
        }

        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (program.Tree.Language is not HlslLanguageOptions language
                || !program.UnresolvedIncludes.IsDefaultOrEmpty
                || !HlslCompilerSets.Of(language).HasFlag(HlslCompilerSet.Dxc))
            {
                continue;
            }

            // 仮引数の属性の誤りは、メソッドでも検査される。
            foreach (FunctionDeclarationSyntax function in EntryPointAnalyzer.EnumerateFunctions(program)
                .Concat(program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => f.Parent is StructDeclarationSyntax && f.ParameterList.Any(p => !p.Attributes.IsEmpty))))
            {
                if (compilation.IsReportable(function.NameToken)
                    && ((function.IsDefinition && !function.Attributes.IsEmpty) || function.ParameterList.Any(p => !p.Attributes.IsEmpty)))
                {
                    new Checker(compilation, program, function, HlslCompilerSets.Of(language), reported).Check();
                }
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>関数 1 つを検査する。</summary>
    private sealed class Checker(
        ShaderCompilation compilation,
        AnalyzedProgram program,
        FunctionDeclarationSyntax function,
        HlslCompilerSet compilers,
        ReportedLocations reported)
    {
        private readonly ConditionMap _conditions = compilation.GetConditionMap();
        private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
        private readonly Lazy<HlslConstantEvaluator> _constants = new(() => new HlslConstantEvaluator(compilation, program, new HlslAggregateTypes(compilation, program)));

        public void Check()
        {
            // 構成によって属性や仮引数が変わる関数は、組み合わせを特定できない。
            SymbolCondition declared = _conditions.GetCondition(function);

            if (function.Attributes.Cast<ShaderSyntaxNode>()
                .Concat(function.ParameterList)
                .Concat(function.ParameterList.SelectMany(p => p.Attributes))
                .Any(n => !_conditions.GetCondition(n).Equals(declared)))
            {
                return;
            }

            if (function.IsDefinition)
            {
                CheckValues();
            }

            foreach (ParameterSyntax parameter in function.ParameterList)
            {
                CheckRecordCounts(parameter);
            }

            if (!function.IsDefinition)
            {
                return;
            }

            if (Find("shader") is not [{ ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } stage] } shader])
            {
                return;
            }

            if (stage.Text.Trim('"') == "node")
            {
                CheckNode();
            }
            else if (function.Attributes.FirstOrDefault(a => NodeAttributes.Contains(a.Name)) is { } attribute)
            {
                Report(attribute.NameToken, $"[{attribute.Name}] を使用できるのは、ノードシェーダー ([{shader.Name}(\"node\")]) だけです。");
            }
        }

        private AttributeSyntax[] Find(string name) => [.. function.Attributes.Where(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))];

        private static AttributeSyntax? Find(ParameterSyntax parameter, string name)
            => parameter.Attributes.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        /// <summary>属性の値の範囲を検査する。<c>[shader("node")]</c> のない関数でも誤りになる。</summary>
        private void CheckValues()
        {
            foreach (AttributeSyntax launch in Find("nodelaunch"))
            {
                if (launch.ArgumentTokens is [{ Kind: ShaderSyntaxKind.StringLiteralToken } name] && name.Text.Trim('"') is not (Broadcasting or Coalescing or Thread))
                {
                    Report(name, $"[NodeLaunch({name.Text})] は指定できません。指定できるのは {Broadcasting}・{Coalescing}・{Thread} だけです (大文字と小文字を区別します)。");
                }
            }

            foreach (AttributeSyntax depth in Find("nodemaxrecursiondepth"))
            {
                if (ValuesOf(depth) is [< 0 or > 32])
                {
                    Report(depth.NameToken, "[NodeMaxRecursionDepth(n)] に指定できるのは、0 以上 32 以下の値だけです。");
                }
            }

            foreach (AttributeSyntax grid in Find("nodedispatchgrid").Concat(Find("nodemaxdispatchgrid")))
            {
                int count = grid.ArgumentTokens.Count(t => t.Kind == ShaderSyntaxKind.CommaToken) + (grid.ArgumentTokens.IsEmpty ? 0 : 1);

                if (count != 3 && grid.ArgumentTokens.All(t => t.Kind is ShaderSyntaxKind.NumericLiteralToken or ShaderSyntaxKind.CommaToken))
                {
                    Report(grid.NameToken, $"[{grid.Name}(x, y, z)] には 3 つの値を指定してください。");
                }
                else if (ValuesOf(grid) is { Length: 3 } sizes
                    && (grid.ArgumentTokens.Any(t => t.Kind == ShaderSyntaxKind.NumericLiteralToken && t.Text.Contains('.', StringComparison.Ordinal))
                        || sizes.Any(s => s is < 1 or > 65535) || (sizes.All(s => s is not null) && sizes[0] * sizes[1] * sizes[2] > 16777215)))
                {
                    Report(grid.NameToken, $"[{grid.Name}(x, y, z)] の値は、どれも 1 以上 65535 以下の整数、3 つの積は 16777215 以下にしてください。");
                }
            }
        }

        /// <summary>属性の引数の値。求められない引数は <see langword="null"/>。</summary>
        private long?[] ValuesOf(AttributeSyntax attribute)
        {
            List<long?> values = [];
            List<ShaderSyntaxToken> argument = [];

            foreach (ShaderSyntaxToken token in attribute.ArgumentTokens)
            {
                if (token.Kind == ShaderSyntaxKind.CommaToken)
                {
                    values.Add(ValueOf(argument));
                    argument.Clear();
                }
                else
                {
                    argument.Add(token);
                }
            }

            values.Add(ValueOf(argument));
            return [.. values];
        }

        private long? ValueOf(List<ShaderSyntaxToken> tokens) => tokens switch
        {
            [{ Text: "-" }, { Kind: ShaderSyntaxKind.NumericLiteralToken } literal] => -LiteralValue(literal, function),
            [{ Kind: ShaderSyntaxKind.NumericLiteralToken } literal] => LiteralValue(literal, function),
            _ => HlslTokenExpression.Create([.. tokens], function, name => compilation.TypeSystem.TryDescribeNumeric(name, out _)) is { } expression
                 && _constants.Value.Evaluate(expression) is { IsInteger: true, Form: not HlslConstantForm.Propagated } value
                    ? (long)value.Value
                    : null,
        };

        private long? LiteralValue(ShaderSyntaxToken token, ShaderSyntaxNode at)
            => _binder.GetLiteralValues(token, at) is [{ Condition.IsAlways: true, Value: var value }] ? value : null;

        private void CheckNode()
        {
            CheckCompletedRecords();

            if (function.ReturnType.Name != "void")
            {
                Report(function.NameToken, "ノードシェーダーは値を返せません。戻り値の型を void にしてください。");
            }

            foreach (ParameterSyntax parameter in function.ParameterList)
            {
                CheckParameterAttributes(parameter);

                if (IsNodeObject(parameter) && !parameter.IsArray && UnusedArgumentOf(function, parameter, 0) is { } passed)
                {
                    Report(passed.FirstToken!, $"'{parameter.Name}' を渡した関数が、その仮引数を使用していません。呼び出しを最適化で取り除けず、コンパイルに失敗します。引数を渡さないか、仮引数を使用してください。");
                }

                if (Inputs.ContainsKey(parameter.Type.Name) && parameter.Type.Name != "RWDispatchNodeInputRecord"
                    && parameter.Type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } record]
                    && program.Structs.Where(s => s.Name == record.Text).ToArray() is [{ } structure]
                    && structure.Attributes.Any(a => a.Is("NodeTrackRWInputSharing")))
                {
                    Report(parameter.NameToken, $"[NodeTrackRWInputSharing] を付けた構造体 {record.Text} は、RWDispatchNodeInputRecord 以外の入力のレコードには使用できません。");
                }

                if (IsNodeObject(parameter) && parameter.IsArray)
                {
                    Report(parameter.NameToken, $"ノードシェーダーの仮引数 '{parameter.Name}' ({parameter.Type.Name}) は、配列にできません。"
                        + (parameter.Type.Name is "NodeOutput" or "EmptyNodeOutput" ? $"{parameter.Type.Name}Array を使用してください。" : string.Empty));
                }
            }

            string? launch = Find("nodelaunch") switch
            {
                [] => Broadcasting,
                [{ ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } name] }] => name.Text.Trim('"'),
                _ => null,
            };

            if (launch is not (Broadcasting or Coalescing or Thread))
            {
                return;
            }

            CheckLaunch(launch);
            CheckSystemValues(launch);
            CheckInputs(launch);
        }

        /// <summary><c>[NodeLaunch]</c> の値と、グリッドとスレッドの数の属性の組み合わせを検査する。</summary>
        private void CheckLaunch(string launch)
        {
            AttributeSyntax[] fixedGrids = Find("nodedispatchgrid");
            AttributeSyntax[] maximumGrids = Find("nodemaxdispatchgrid");
            AttributeSyntax[] threads = Find("numthreads");

            if (launch != Thread && threads.Length == 0)
            {
                Report(function.NameToken, $"[NodeLaunch(\"{launch}\")] のノードシェーダー '{function.Name}' に、[NumThreads(x, y, z)] の属性がありません。");
            }

            if (launch != Thread && threads is [{ } group] && ValuesOf(group) is [{ } x, { } y, { } z] && (x < 1 || y < 1 || z < 1 || x * y * z > 1024))
            {
                Report(group.NameToken, $"[NumThreads({x}, {y}, {z})] は指定できません。どの値も 1 以上、3 つの積は 1024 以下にしてください。");
            }

            if (launch == Thread && threads is [{ } single] && ValuesOf(single) is { Length: 3 } sizes && sizes.Any(s => s is not (null or 1)))
            {
                Report(single.NameToken, "[NodeLaunch(\"thread\")] のノードシェーダーの [NumThreads] に指定できるのは、(1, 1, 1) だけです。");
            }

            if (launch != Broadcasting)
            {
                if (fixedGrids.Concat(maximumGrids).FirstOrDefault() is { } grid)
                {
                    Report(grid.NameToken, $"[{grid.Name}] を使用できるのは、[NodeLaunch(\"{Broadcasting}\")] のノードシェーダーだけです (この関数の [NodeLaunch] の値は {launch} です)。");
                }
            }
            else if (fixedGrids.Length == 0 && maximumGrids.Length == 0)
            {
                Report(function.NameToken, $"[NodeLaunch(\"{Broadcasting}\")] のノードシェーダー '{function.Name}' には、[NodeDispatchGrid(x, y, z)] か [NodeMaxDispatchGrid(x, y, z)] のどちらかが必要です。");
            }
            else if (fixedGrids.Length > 0 && maximumGrids.Length > 0)
            {
                Report(maximumGrids[0].NameToken, "[NodeDispatchGrid] と [NodeMaxDispatchGrid] を、同じ関数に付けることはできません。");
            }
        }

        /// <summary>仮引数のセマンティクスを、<c>[NodeLaunch]</c> の値に対して検査する。</summary>
        private void CheckSystemValues(string launch)
        {
            string[] allowed = launch switch
            {
                Broadcasting => ["SV_DispatchThreadID", "SV_GroupID", "SV_GroupThreadID", "SV_GroupIndex"],
                Coalescing => ["SV_GroupThreadID", "SV_GroupIndex"],
                _ => [],
            };

            foreach (ParameterSyntax parameter in function.ParameterList.Where(p => compilation.TypeSystem.TryDescribeNumeric(p.Type.Name, out _)))
            {
                string choices = allowed.Length == 0 ? "この [NodeLaunch] の値では、システム値を使用できません。" : $"使用できるのは {string.Join("・", allowed)} だけです。";

                if (parameter.Semantics.IsEmpty)
                {
                    Report(parameter.NameToken, $"ノードシェーダーの入力 '{parameter.Name}' に、セマンティクスがありません。{choices}");
                }
                else if (parameter.Semantics is [{ } semantic] && !allowed.Contains(semantic.Name, StringComparer.OrdinalIgnoreCase))
                {
                    Report(semantic.NameToken, $"[NodeLaunch(\"{launch}\")] のノードシェーダーの入力に、'{semantic.Name}' は使用できません。{choices}");
                }
            }
        }

        /// <summary>入力のレコードの種類と数、<c>SV_DispatchGrid</c> を検査する。</summary>
        private void CheckInputs(string launch)
        {
            ParameterSyntax[] inputs = [.. function.ParameterList.Where(p => Inputs.ContainsKey(p.Type.Name))];

            if (inputs.FirstOrDefault(p => Inputs[p.Type.Name] != launch) is { } incompatible)
            {
                Report(incompatible.Type.NameToken, $"[NodeLaunch(\"{launch}\")] のノードシェーダーの入力に、{incompatible.Type.Name} は使用できません。"
                    + $"使用できるのは {string.Join("・", Inputs.Where(i => i.Value == launch).Select(i => i.Key).Order(StringComparer.Ordinal))} だけです。");
                return;
            }

            if (inputs.Length > 1)
            {
                Report(inputs[1].NameToken, $"ノードシェーダー '{function.Name}' に、入力のレコードを 2 つ以上宣言することはできません。");
                return;
            }

            foreach (ParameterSyntax parameter in function.ParameterList.Where(p => IsNodeObject(p) && !p.IsArray))
            {
                if (parameter.Type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } record] && GridsOf(record.Text) is { } grids)
                {
                    CheckDispatchGrids(record.Text, grids);
                }
                else if (FieldsOf(parameter) is { } fields)
                {
                    CheckDispatchGrids(string.Concat(parameter.Type.TemplateArguments.Select(t => t.Text)), fields);
                }
            }

            if (launch == Broadcasting
                && Find("nodemaxdispatchgrid") is [{ } maximum]
                && (inputs.Length == 0
                    || (inputs[0].Type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } input] ? GridsOf(input.Text)?.Count ?? FieldsOf(inputs[0])?.Length : FieldsOf(inputs[0])?.Length) == 0))
            {
                Report(function.NameToken, $"[{maximum.Name}] を使用するノードシェーダー '{function.Name}' には、SV_DispatchGrid を付けたフィールドを持つ入力のレコードが必要です。");
            }
        }

        /// <summary>レコードの、<c>SV_DispatchGrid</c> を付けたフィールドの型と数を検査する。</summary>
        private void CheckDispatchGrids(string record, List<VariableDeclaratorSyntax> grids)
        {
            if (grids.FirstOrDefault(g => !IsGridType(g)) is { } invalid)
            {
                ReportGridType(invalid);
            }
            else if (grids.Count > 1)
            {
                Report(grids[1].NameToken, $"レコード '{record}' に、SV_DispatchGrid を付けたフィールドが 2 つ以上あります。");
            }
        }

        /// <summary>テンプレートの引数を当てはめたレコードの、<c>SV_DispatchGrid</c> を付けたフィールドを検査する。</summary>
        private void CheckDispatchGrids(string record, ImmutableArray<HlslTemplates.ResolvedField> grids)
        {
            foreach (HlslTemplates.ResolvedField grid in grids)
            {
                HlslTemplateType element = grid.Type is { Name: "vector", Arguments: [{ Type: { } component }, _] } ? component : grid.Type;
                double count = grid.Type is { IsArray: true, Dimensions: [{ } length] } ? length : grid.Type is { Name: "vector", Arguments: [_, { Value: { } size }] } ? size.Number : 1;

                if (element.Declaration is not null || element.Name is not ("uint" or "uint16_t") || count > 3 || grid.Type.Dimensions.Length > (grid.Type.Name == "vector" ? 0 : 1))
                {
                    ReportGridType(grid.Variable);
                    return;
                }
            }

            if (grids.Length > 1)
            {
                Report(grids[1].Variable.NameToken, $"レコード '{record}' に、SV_DispatchGrid を付けたフィールドが 2 つ以上あります。");
            }
        }

        private void ReportGridType(VariableDeclaratorSyntax field)
            => Report(field.NameToken, $"SV_DispatchGrid を付けるフィールド '{field.Name}' の型は、uint か uint16_t の、スカラー・3 成分までのベクトル・要素が 3 つまでの配列にしてください。");

        /// <summary>テンプレートを使用したレコードの、<c>SV_DispatchGrid</c> を付けたフィールド。特定できない場合は <see langword="null"/>。</summary>
        private ImmutableArray<HlslTemplates.ResolvedField>? FieldsOf(ParameterSyntax parameter)
            => HlslTemplates.For(compilation, program)?.FieldsOf(parameter.Type, ofElement: true) is { } fields
                ? [.. fields.Where(f => f.Variable.Semantics.Any(s => s.Name == "SV_DispatchGrid"))]
                : null;

        private bool IsGridType(VariableDeclaratorSyntax field)
        {
            TypeSyntax type = ((VariableDeclarationSyntax)field.Parent!).Type;

            // typedef の別名や、値の求められない配列の長さは、誤りと決められない。
            if (!compilation.TypeSystem.TryDescribeNumeric(type.TemplateArguments.IsEmpty ? type.Name : null, out ShaderNumericShape shape))
            {
                return !_binder.IsStructType(type.Name) || _binder.IsTemplateStruct(type.Name);
            }

            if (shape.BaseName is not ("uint" or "dword" or "uint32_t" or "uint16_t"))
            {
                return false;
            }

            if (field.AllArrayRanks.IsEmpty)
            {
                return shape.Kind == ShaderNumericKind.Scalar || (shape.Kind == ShaderNumericKind.Vector && shape.Rows * shape.Columns <= 3);
            }

            ImmutableArray<ConstantChoice> lengths = _binder.GetArrayLengths(field);

            return shape.Kind == ShaderNumericKind.Scalar
                && ShaderSyntaxFacts.CountArrayDimensions(field.AllArrayRanks) == 1
                && (lengths.IsDefaultOrEmpty || lengths.Any(l => l.Value <= 3));
        }

        /// <summary>レコードと、その基底と入れ子の構造体から、<c>SV_DispatchGrid</c> を付けたフィールドを集める。</summary>
        /// <returns>フィールド。template や、構造体の中で宣言した構造体のように、内容を特定できない場合は <see langword="null"/>。</returns>
        /// <remarks>DXC は、構造体の配列の中を調べない。セマンティクスの大文字と小文字を区別し、番号を付けたものは対象にしない。</remarks>
        private List<VariableDeclaratorSyntax>? GridsOf(string name, int depth = 0)
        {
            if (compilation.TypeSystem.TryDescribeNumeric(name, out _))
            {
                return [];
            }

            if (depth > 8
                || program.Structs.Where(s => s.Name == name).ToArray() is not [{ Parent: not TemplateDeclarationSyntax } structure]
                || structure.Members.OfType<StructDeclarationSyntax>().Any()
                || !_conditions.GetCondition(structure).Equals(_conditions.GetCondition(function)))
            {
                return null;
            }

            List<VariableDeclaratorSyntax> grids = [];

            if (structure.BaseTypeName is { } parent)
            {
                if (GridsOf(parent, depth + 1) is not { } inherited)
                {
                    return null;
                }

                grids.AddRange(inherited);
            }

            foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static")))
            {
                if (!_conditions.GetCondition(field).Equals(_conditions.GetCondition(structure)))
                {
                    return null;
                }

                foreach (VariableDeclaratorSyntax variable in field.Variables)
                {
                    if (variable.Semantics.Any(s => s.Name == "SV_DispatchGrid"))
                    {
                        grids.Add(variable);
                    }
                    else if (variable.AllArrayRanks.IsEmpty)
                    {
                        if ((field.Type.TemplateArguments.IsEmpty ? GridsOf(field.Type.Name, depth + 1) : field.Type.Name is "vector" or "matrix" ? [] : null) is not { } nested)
                        {
                            return null;
                        }

                        grids.AddRange(nested);
                    }
                }
            }

            return grids;
        }

        /// <summary>仮引数の属性を、仮引数の型に対して検査する。</summary>
        private void CheckParameterAttributes(ParameterSyntax parameter)
        {
            bool output = Outputs.Contains(parameter.Type.Name);
            bool array = output && parameter.Type.Name.EndsWith("Array", StringComparison.Ordinal);
            AttributeSyntax? maximum = Find(parameter, "maxrecords");
            AttributeSyntax? shared = Find(parameter, "maxrecordssharedwith");
            AttributeSyntax? size = Find(parameter, "nodearraysize");
            AttributeSyntax? unbounded = Find(parameter, "unboundedsparsenodes");

            // 名前を特定できない型は、別名の可能性がある。
            if (!IsNodeObject(parameter) && !compilation.TypeSystem.TryDescribeNumeric(parameter.Type.Name, out _))
            {
                return;
            }

            if (maximum is not null && !output && parameter.Type.Name is not ("GroupNodeInputRecords" or "RWGroupNodeInputRecords" or "EmptyNodeInput"))
            {
                Report(maximum.NameToken, $"[{maximum.Name}] を付けられるのは、ノードの出力と、[NodeLaunch(\"{Coalescing}\")] の入力だけです。");
            }

            foreach (AttributeSyntax attribute in new[] { shared, Find(parameter, "allowsparsenodes"), size, unbounded }.OfType<AttributeSyntax>())
            {
                if (!output)
                {
                    Report(attribute.NameToken, $"[{attribute.Name}] を付けられるのは、ノードの出力だけです。");
                }
                else if (!array && (ReferenceEquals(attribute, size) || ReferenceEquals(attribute, unbounded)))
                {
                    Report(attribute.NameToken, $"[{attribute.Name}] を付けられるのは、NodeOutputArray と EmptyNodeOutputArray だけです。");
                }
            }

            if (array && size is not null && unbounded is not null && ValuesOf(size) is [not (null or -1)])
            {
                Report(size.NameToken, "[UnboundedSparseNodes] を付けた仮引数の [NodeArraySize(n)] に指定できるのは、-1 だけです。");
            }

            if (output && maximum is null && shared?.ArgumentTokens is [{ Kind: ShaderSyntaxKind.IdentifierToken } target] && target.Text != parameter.Name
                && !function.ParameterList.Any(p => p.Name == target.Text && !compilation.TypeSystem.TryDescribeNumeric(p.Type.Name, out _) && !Inputs.ContainsKey(p.Type.Name)))
            {
                Report(target, $"[MaxRecordsSharedWith] に指定した '{target.Text}' は、ノードの出力の仮引数ではありません。");
            }
        }

        /// <summary>レコードの数を指定する属性の、重複と組み合わせを検査する。DXC は、ノードシェーダーでない関数の仮引数でも誤りにする。</summary>
        private void CheckRecordCounts(ParameterSyntax parameter)
        {
            AttributeSyntax? maximum = Find(parameter, "maxrecords");
            AttributeSyntax? shared = Find(parameter, "maxrecordssharedwith");

            // DXC は、同じ値の重複を受け付ける。
            foreach (AttributeSyntax first in new[] { maximum, shared }.OfType<AttributeSyntax>())
            {
                if (parameter.Attributes.FirstOrDefault(a => a != first && a.Name.Equals(first.Name, StringComparison.OrdinalIgnoreCase)
                    && (first == maximum
                        ? ValueOf([.. a.ArgumentTokens]) is { } value && ValueOf([.. first.ArgumentTokens]) is { } known && value != known
                        : a.ArgumentTokens is [{ } other] && first.ArgumentTokens is [{ } name] && other.Text != name.Text)) is { } conflicting)
                {
                    Report(conflicting.NameToken, $"同じ仮引数に、値の異なる [{first.Name}] を付けることはできません。");
                }
            }

            if (maximum is not null && shared is not null)
            {
                Report(shared.NameToken, "[MaxRecords] と [MaxRecordsSharedWith] を、同じ仮引数に付けることはできません。");
            }

            if (maximum is null && shared?.ArgumentTokens is [{ Kind: ShaderSyntaxKind.IdentifierToken } target] && target.Text == parameter.Name)
            {
                Report(target, "[MaxRecordsSharedWith] に、属性を付けた仮引数自身は指定できません。");
            }
        }

        private static bool IsNodeObject(ParameterSyntax parameter) => Inputs.ContainsKey(parameter.Type.Name) || Outputs.Contains(parameter.Type.Name);

        /// <summary>ノードの仮引数を、それを使用しない関数の引数だけに使用する場合の、最初の引数。</summary>
        private ExpressionSyntax? UnusedArgumentOf(FunctionDeclarationSyntax owner, ParameterSyntax parameter, int depth)
        {
            ExpressionSyntax[] uses = owner.Body is { } body && depth <= 8
                ? [.. body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
                    .Where(i => i.Name == parameter.Name && !StageRestrictedFeatureAnalyzer.MayBeRemoved(i, body, _constants.Value))]
                : [];

            return uses.Length > 0 && uses.All(IsUnused) ? uses[0] : null;

            bool IsUnused(ExpressionSyntax use)
                => use.Parent is InvocationExpressionSyntax call && !ReferenceEquals(call.Target, use)
                   && CalleesOf(call) is { Length: > 0 } callees
                   && callees.All(c => IsUnusedIn(c, call.ArgumentExpressions.TakeWhile(a => !ReferenceEquals(a, use)).Count()));

            // テンプレートの関数は、同じ名前と仮引数の個数の関数をすべて調べる。
            FunctionDeclarationSyntax[] CalleesOf(InvocationExpressionSyntax call)
                => compilation.ResolveCallee(call, program) is { } resolved
                    ? [resolved]
                    : call.TargetName is { } name
                        ? [.. compilation.GetFunctionDeclarations(name, program)
                            .Concat(program.Tree.Root.Declarations.OfType<TemplateDeclarationSyntax>().Select(t => t.Declaration).OfType<FunctionDeclarationSyntax>().Where(f => f.Name == name))
                            .Distinct()
                            .Where(f => f.ParameterList.Count() == call.ArgumentExpressions.Count())]
                        : [];

            bool IsUnusedIn(FunctionDeclarationSyntax callee, int index)
                => callee.Body is { } inner
                   && callee.ParameterList.ElementAtOrDefault(index) is { } received
                   && (!inner.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == received.Name && !StageRestrictedFeatureAnalyzer.MayBeRemoved(i, inner, _constants.Value))
                       || UnusedArgumentOf(callee, received, depth + 1) is not null);
        }

        /// <summary><c>OutputComplete</c> で出力を終えた後に、同じレコードを使用する場合に報告する。</summary>
        private void CheckCompletedRecords()
        {
            if (function.Body?.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any() != true)
            {
                return;
            }

            foreach ((ShaderSyntaxToken used, string records) in new HlslCompletedRecords(compilation, program, _constants.Value).Find(function))
            {
                Report(used, $"'{records}' は OutputComplete で出力を終えているため、使用できません。レコードへの書き込みを OutputComplete より前に移動してください。");
            }
        }

        private void Report(ShaderSyntaxToken place, string message)
        {
            if (compilation.IsReportable(place))
            {
                string text = message + HlslCompilerSet.Dxc.Suffix(compilers);
                reported.AddConditional(
                    program, function, SymbolCondition.Always, HlslRuleDescriptors.InvalidNodeShader, place.GetLocation(), text, when => [ConditionalReports.Describe(when) + text]);
            }
        }
    }
}
