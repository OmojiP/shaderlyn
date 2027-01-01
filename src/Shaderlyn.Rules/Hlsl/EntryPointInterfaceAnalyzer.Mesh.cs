using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <content>メッシュシェーダーと増幅シェーダーの検査。規則は DXC 1.10 の実測に基づく。</content>
internal sealed partial class EntryPointInterfaceAnalyzer
{
    private sealed partial class Checker
    {
        /// <summary>1 つのグループのスレッドの数の上限。</summary>
        private const int MaxThreads = 128;

        /// <summary>出力する頂点の数と、プリミティブの数の上限。</summary>
        private const int MaxOutputs = 256;

        /// <summary>ペイロードの大きさの上限。</summary>
        private const int MaxPayloadBytes = 16384;

        /// <summary>頂点とプリミティブの出力の大きさの合計の上限。</summary>
        private const int MaxOutputBytes = 32768;

        /// <summary>ペイロードと出力の大きさの合計の上限。</summary>
        private const int MaxPayloadAndOutputBytes = 48128;

        /// <summary>メッシュシェーダーの属性、仮引数、出力の数の設定、出力の配列の使用を検査する。必要な属性と、配列でない出力は CF0303 が報告する。</summary>
        private void CheckMesh(FunctionDeclarationSyntax function)
        {
            CheckMeshThreads(function, "メッシュシェーダー");

            foreach ((string kind, string subject) in new[] { ("vertices", "頂点"), ("indices", "インデックス"), ("primitives", "プリミティブ"), ("payload", "ペイロード") })
            {
                ParameterSyntax[] parameters = [.. function.ParameterList.Where(p => Has(p, kind))];

                if (parameters.Length > 1 && !parameters.Any(p => IsConditional(function, p)))
                {
                    ReportMesh(function, parameters[1].NameToken, $"{kind} を付けた仮引数は 1 つだけ使用できます。");
                }

                foreach (ParameterSyntax parameter in parameters)
                {
                    string direction = kind == "payload" ? "in" : "out";

                    if (!Has(parameter, direction) && !Has(parameter, "inout"))
                    {
                        ReportMesh(function, parameter.NameToken, $"{kind} を付けた仮引数 '{parameter.Name}' には、{direction} も付けてください。");
                    }
                    else if (kind == "payload")
                    {
                        // 使用しないペイロードは最適化で削除されるため、大きさも検査されない。
                        if (!_emitsSpirv && IsRead(function, parameter))
                        {
                            CheckPayloadSize(function, parameter.NameToken, parameter.Type.Name);
                        }
                    }
                    else if (!_emitsSpirv && parameter.IsArray)
                    {
                        foreach ((SymbolCondition when, long[] length) in Values(function, _binder.GetArrayLengths(parameter)).Where(v => v.Values[0] > MaxOutputs))
                        {
                            Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, parameter.NameToken, HlslCompilerSet.Dxc,
                                $"{subject}の出力 '{parameter.Name}' の配列の大きさは {MaxOutputs} 以下にしてください ({length[0]} を指定しています)。");
                        }
                    }
                }
            }

            ParameterSyntax? vertices = Single("vertices");
            ParameterSyntax? indices = Single("indices");
            ParameterSyntax? primitives = Single("primitives");

            if (indices is not null)
            {
                CheckIndices(function, indices);
            }

            if (indices is { IsArray: true } && primitives is { IsArray: true })
            {
                foreach ((SymbolCondition when, long[] lengths) in Values(function, _binder.GetArrayLengths(indices), _binder.GetArrayLengths(primitives)).Where(v => v.Values[0] != v.Values[1]))
                {
                    Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, primitives.NameToken, HlslCompilerSet.Dxc,
                        $"プリミティブの出力 '{primitives.Name}' の配列の大きさ ({lengths[1]}) を、インデックスの出力 '{indices.Name}' の大きさ ({lengths[0]}) と同じにしてください。");
                }
            }

            if (_emitsSpirv)
            {
                CheckWholeRead(function, vertices, indices, primitives);
                return;
            }

            if (primitives is not null && program.Structs.Where(s => s.Name == primitives.Type.Name).ToArray() is [{ } primitive])
            {
                foreach (VariableDeclarationSyntax field in primitive.Fields)
                {
                    if (field.ModifierTokens.Concat(field.Type.ModifierTokens).FirstOrDefault(t => t.Text is "linear" or "noperspective" or "centroid" or "sample") is { } interpolation
                        && _conditions.GetCondition(field).Equals(_conditions.GetCondition(primitive)))
                    {
                        ReportMesh(function, interpolation, $"プリミティブの出力 '{field.Variables.First().Name}' には、{interpolation.Text} を付けられません。プリミティブごとの値は補間されません。");
                    }
                }
            }

            CheckOutputSize(function, vertices, primitives);
            InvocationExpressionSyntax? counts = CheckSingleCall(function, "SetMeshOutputCounts", "メッシュシェーダー");

            if (function.Body is { } body)
            {
                CheckOutputUse(function, body, vertices, indices, primitives, counts);
            }

            CheckGroupShared(function, 28672);

            ParameterSyntax? Single(string kind)
                => function.ParameterList.Where(p => Has(p, kind)).ToArray() is [{ } only] && !IsConditional(function, only) ? only : null;
        }

        /// <summary>増幅シェーダーの属性と、<c>DispatchMesh</c> の呼び出しを検査する。</summary>
        private void CheckAmplification(FunctionDeclarationSyntax function)
        {
            CheckMeshThreads(function, "増幅シェーダー");

            if (_emitsSpirv)
            {
                return;
            }

            if (CheckSingleCall(function, "DispatchMesh", "増幅シェーダー") is { } call
                && call.ArgumentExpressions.ToArray() is [_, _, _, { } payload]
                && _binder.GetEvaluatorFor(call).Evaluate(payload) is { } type
                && call.Target is IdentifierExpressionSyntax target)
            {
                CheckPayloadSize(function, target.Identifier, type);
            }

            CheckGroupShared(function, 32768);
        }

        /// <summary>頂点とプリミティブの出力の大きさの合計を検査する。</summary>
        private void CheckOutputSize(FunctionDeclarationSyntax function, ParameterSyntax? vertices, ParameterSyntax? primitives)
        {
            if (vertices is not { IsArray: true }
                || SizeOf(vertices.Type.Name, 0) is not { } vertex
                || function.ParameterList.Any(p => Has(p, "primitives")) != primitives is { IsArray: true })
            {
                return;
            }

            long primitive = 0;
            long payload = function.ParameterList.Where(p => Has(p, "payload")).ToArray() is [{ } input] && !IsConditional(function, input) ? SizeOf(input.Type.Name, 0) ?? 0 : 0;

            if (primitives is not null)
            {
                if (SizeOf(primitives.Type.Name, 0) is not { } known)
                {
                    return;
                }

                primitive = known;
            }

            ImmutableArray<ConstantChoice>[] lengths = primitives is null
                ? [_binder.GetArrayLengths(vertices)]
                : [_binder.GetArrayLengths(vertices), _binder.GetArrayLengths(primitives)];

            foreach ((SymbolCondition when, long[] counts) in Values(function, lengths).Where(v => v.Values.All(c => c is > 0 and <= MaxOutputs)))
            {
                long total = (Allocated(counts[0]) * vertex) + (counts.Length > 1 ? Allocated(counts[1]) * primitive : 0);

                if (total > MaxOutputBytes)
                {
                    Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, vertices.NameToken, HlslCompilerSet.Dxc,
                        $"頂点とプリミティブの出力の大きさの合計は {MaxOutputBytes} バイト以下にしてください ({total} バイトです)。配列の大きさは 32 の倍数に切り上げて計算します。");
                }
                else if (total + payload > MaxPayloadAndOutputBytes)
                {
                    Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, vertices.NameToken, HlslCompilerSet.Dxc,
                        $"ペイロードと出力の大きさの合計は {MaxPayloadAndOutputBytes} バイト以下にしてください ({total + payload} バイトです)。配列の大きさは 32 の倍数に切り上げて計算します。");
                }
            }

            static long Allocated(long count) => (count + 31) / 32 * 32;
        }

        /// <summary>エントリポイントから使用する <c>groupshared</c> の配列の大きさの合計を検査する。</summary>
        /// <remarks>最適化で削除される可能性のある読み取りだけの変数、配列でない変数、構造体は数えない。</remarks>
        private void CheckGroupShared(FunctionDeclarationSyntax function, int limit)
        {
            if (program.Unit.Target is { Stage: HlslShaderStage.Library } || Find(function, "GroupSharedLimit") is not null)
            {
                return;
            }

            HlslAggregateTypes types = new(compilation, program);
            HlslConstantEvaluator constants = new(compilation, program, types);
            HashSet<SyntaxNode> visited = new(ReferenceEqualityComparer.Instance);
            long total = 0;

            Visit(function);

            void Visit(FunctionDeclarationSyntax current)
            {
                if (current.Body is not { } body || !visited.Add(current))
                {
                    return;
                }

                foreach (ExpressionSyntax expression in body.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
                {
                    if (expression is InvocationExpressionSyntax call
                        && declared.Where(f => f.IsDefinition && f.Name == call.TargetName).ToArray() is [{ } target]
                        && IsUsed(call, current, body))
                    {
                        Visit(target);
                    }

                    ExpressionSyntax? written = expression switch
                    {
                        AssignmentExpressionSyntax assignment => assignment.Left,
                        InvocationExpressionSyntax { TargetName: { } name } atomic when name.StartsWith("Interlocked", StringComparison.Ordinal) => atomic.ArgumentExpressions.FirstOrDefault(),
                        _ => null,
                    };

                    if (written is null || !IsUsed(expression, current, body))
                    {
                        continue;
                    }

                    if (RootOf(written) is { } identifier
                        && _binder.ResolveName(identifier).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: true, Parent: VariableDeclarationSyntax declaration } variable }]
                        && declaration.HasModifier("groupshared")
                        && _conditions.GetCondition(declaration).Equals(_conditions.GetCondition(function))
                        && !visited.Contains(variable)
                        && compilation.TypeSystem.TryDescribeNumeric(declaration.Type.Name, out _)
                        && SizeOf(declaration.Type.Name, 0) is { } element
                        && CountOf(types, declaration, variable) is { } count)
                    {
                        visited.Add(variable);
                        bool exceeded = total > limit;
                        total += element * count;

                        if (total > limit && !exceeded)
                        {
                            ReportMesh(function, variable.NameToken, $"'{function.Name}' から使用する groupshared の変数の大きさの合計は {limit} バイト以下にしてください ('{variable.Name}' までで {total} バイトです)。");
                        }
                    }
                }
            }

            bool IsUsed(ExpressionSyntax expression, FunctionDeclarationSyntax current, BlockStatementSyntax body)
                => _conditions.GetCondition(expression).Equals(_conditions.GetCondition(current))
                   && _conditions.GetCondition(current).Equals(_conditions.GetCondition(function))
                   && !StageRestrictedFeatureAnalyzer.MayBeRemoved(expression, body, constants);
        }

        /// <summary>出力の配列の要素に、必ず残る代入で書き込んでいるか。</summary>
        private bool WritesOutput(FunctionDeclarationSyntax function, int depth = 0)
        {
            if (function.Body is not { } body)
            {
                return false;
            }

            HlslConstantEvaluator constants = new(compilation, program, new HlslAggregateTypes(compilation, program));

            return body.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(assignment => assignment.Left is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax
                && RootOf(assignment.Left) is { } target
                && function.ParameterList.Any(p => p.Name == target.Name && (Has(p, "vertices") || Has(p, "indices") || Has(p, "primitives")))
                && _conditions.GetCondition(assignment).Equals(_conditions.GetCondition(function))
                && !StageRestrictedFeatureAnalyzer.MayBeRemoved(assignment, body, constants))
                || (depth < 16 && body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(call =>
                    declared.Where(f => f.IsDefinition && f.Name == call.TargetName).ToArray() is [{ } target]
                    && call.ArgumentExpressions.OfType<IdentifierExpressionSyntax>().Any(a => function.ParameterList.Any(p => p.Name == a.Name && (Has(p, "vertices") || Has(p, "indices") || Has(p, "primitives"))))
                    && _conditions.GetCondition(call).Equals(_conditions.GetCondition(function))
                    && !StageRestrictedFeatureAnalyzer.MayBeRemoved(call, body, constants)
                    && WritesOutput(target, depth + 1)));
        }

        /// <summary>仮引数の値が、出力に影響するか。</summary>
        private bool IsRead(FunctionDeclarationSyntax function, ParameterSyntax parameter)
        {
            if (function.Body is not { } body)
            {
                return false;
            }

            HlslAggregateTypes types = new(compilation, program);
            HlslValueUse use = new(compilation, program, new HlslConstantEvaluator(compilation, program, types), types, function);

            return body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(identifier => identifier.Name == parameter.Name
                && _binder.ResolveName(identifier).Candidates is [{ Declarator: ParameterSyntax resolved }]
                && ReferenceEquals(resolved, parameter)
                && _conditions.GetCondition(identifier).Equals(_conditions.GetCondition(function))
                && use.IsOutput(identifier, function, []));
        }

        /// <summary>メンバーと添字の参照をたどった先の変数。変数でない場合は <see langword="null"/>。</summary>
        private static IdentifierExpressionSyntax? RootOf(ExpressionSyntax expression)
        {
            while (expression is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)
            {
                expression = expression is MemberAccessExpressionSyntax member ? member.Target : ((ElementAccessExpressionSyntax)expression).Target;
            }

            return expression as IdentifierExpressionSyntax;
        }

        private static bool Has(ParameterSyntax parameter, string modifier)
            => parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(t => t.Text == modifier);

        private void ReportMesh(FunctionDeclarationSyntax function, ShaderSyntaxToken at, string message)
            => Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, SymbolCondition.Always, at, HlslCompilerSet.Dxc, message);

        private void CheckMeshThreads(FunctionDeclarationSyntax function, string shader)
        {
            if (Find(function, "numthreads") is not { } attribute)
            {
                ReportMesh(function, function.NameToken, $"{shader} '{function.Name}' に [numthreads(x, y, z)] の属性がありません。");
                return;
            }

            ImmutableArray<ConstantChoice>[] arguments = [.. attribute.ArgumentTokens.Where(t => t.Kind != ShaderSyntaxKind.CommaToken).Select(t => _binder.GetLiteralValues(t, function))];

            if (arguments.Length != 3 || arguments.Any(a => a.IsEmpty))
            {
                return;
            }

            int limit = _emitsSpirv ? 1024 : MaxThreads;

            foreach ((SymbolCondition when, long[] sizes) in Values(function, arguments).Where(v => v.Values.Any(s => s == 0 || s > limit) || v.Values[0] * v.Values[1] * v.Values[2] > limit))
            {
                Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, when, attribute.NameToken, HlslCompilerSet.Dxc,
                    $"[numthreads({string.Join(", ", sizes)})] は指定できません。{shader}では、どの値も 1 以上、3 つの積は {limit} 以下にしてください。");
            }
        }

        /// <summary>インデックスの出力の要素の型を、出力の種類と照合する。</summary>
        private void CheckIndices(FunctionDeclarationSyntax function, ParameterSyntax indices)
        {
            string? topology = Find(function, "outputtopology") is { ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal] } ? literal.Text.Trim('"') : null;
            string? required = topology switch
            {
                "line" => "uint2",
                "triangle" or "triangle_cw" or "triangle_ccw" => "uint3",
                _ => null,
            };

            if (!_emitsSpirv && topology == "point" && indices.Type.Name is "uint" or "int" or "float")
            {
                ReportMesh(function, indices.NameToken, $"インデックスの出力 '{indices.Name}' の要素の型は、ベクトルにしてください ({indices.Type.Name} を指定しています)。");
            }

            if (required is not null
                && compilation.TypeSystem.TryDescribeNumeric(indices.Type.Name, out ShaderNumericShape shape)
                && (shape.Kind != ShaderNumericKind.Vector || shape.Columns != required[^1] - '0' || shape.BaseName is not ("uint" or "uint32_t" or "dword")))
            {
                ReportMesh(function, indices.NameToken, $"[outputtopology(\"{topology}\")] のインデックスの出力 '{indices.Name}' の要素の型は {required} にしてください ({indices.Type.Name} を指定しています)。");
            }
        }

        private void CheckPayloadSize(FunctionDeclarationSyntax function, ShaderSyntaxToken at, string type)
        {
            if (SizeOf(type, 0) is > MaxPayloadBytes and { } size)
            {
                ReportMesh(function, at, $"ペイロード ({type}) の大きさは {MaxPayloadBytes} バイト以下にしてください ({size} バイトです)。");
            }
        }

        /// <summary>32 ビットの値だけを持つ型の大きさ。それ以外の型か、構成によって変わる場合は <see langword="null"/>。</summary>
        private long? SizeOf(string type, int depth)
        {
            if (compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
            {
                return shape.BaseName is "float" or "int" or "uint" ? 4L * shape.Rows * shape.Columns : null;
            }

            if (depth > 8 || program.Structs.Where(s => s.Name == type).ToArray() is not [{ BaseTypeName: null } structure])
            {
                return null;
            }

            HlslAggregateTypes types = new(compilation, program);
            long total = 0;

            foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static")))
            {
                if (!_conditions.GetCondition(field).Equals(_conditions.GetCondition(structure)) || SizeOf(field.Type.Name, depth + 1) is not { } element)
                {
                    return null;
                }

                foreach (VariableDeclaratorSyntax variable in field.Variables)
                {
                    if (CountOf(types, field, variable) is not { } count)
                    {
                        return null;
                    }

                    total += element * count;
                }
            }

            return total;
        }

        /// <summary>配列のすべての次元の大きさの積。配列でない場合は 1。大きさが決まらない場合は <see langword="null"/>。</summary>
        private long? CountOf(HlslAggregateTypes types, VariableDeclarationSyntax declaration, VariableDeclaratorSyntax variable)
        {
            long count = 1;

            if (!variable.IsArray)
            {
                return count;
            }

            ImmutableArray<ImmutableArray<ShaderSyntaxToken>> sizes = ArraySizeAnalyzer.Split(variable.AllArrayRanks);
            ImmutableArray<int?> dimensions = types.Declared(declaration.Type.Name, variable.AllArrayRanks).Dimensions;

            for (int i = 0; i < dimensions.Length; i++)
            {
                long? length = dimensions[i];

                // 大きさを式で指定した次元。
                if (length is null
                    && sizes.Length == dimensions.Length
                    && sizes[i].Length > 3
                    && HlslTokenExpression.Create(sizes[i][1..^1], variable, name => compilation.TypeSystem.TryDescribeNumeric(name, out _)) is { } size
                    && new HlslConstantEvaluator(compilation, program, types).Evaluate(size) is { IsInteger: true, Value: > 0 and <= int.MaxValue } value)
                {
                    length = (long)value.Value;
                }

                if (length is not { } known)
                {
                    return null;
                }

                count *= known;
            }

            return count;
        }

        /// <summary>1 回だけ、必ず実行される位置で呼び出す必要のある関数の呼び出しを検査する。</summary>
        /// <returns>呼び出しが 1 つに決まり、問題がない場合はその呼び出し。</returns>
        private InvocationExpressionSyntax? CheckSingleCall(FunctionDeclarationSyntax function, string name, string shader)
        {
            if (function.Body is null || declared.Any(f => f.Name == name))
            {
                return null;
            }

            List<(InvocationExpressionSyntax Call, InvocationExpressionSyntax Site)> calls = [];

            if (!Collect(function, null, 0))
            {
                return null;
            }

            if (calls.Count == 0)
            {
                // 頂点もインデックスも書き込まないメッシュシェーダーは、出力の数を設定しなくてもよい。
                if (stage == HlslShaderStage.Mesh && !WritesOutput(function))
                {
                    return null;
                }

                ReportMesh(function, function.NameToken, $"{shader} '{function.Name}' から {name} を呼び出していません。必ず 1 回呼び出してください。");
                return null;
            }

            if (calls.Count > 1)
            {
                ReportMesh(function, NameOf(calls[1].Site), $"{name} は 1 回だけ呼び出してください。条件で分ける場合は、引数の値を先に決めてから呼び出してください。");
                return null;
            }

            InvocationExpressionSyntax site = calls[0].Site;

            if (site.Ancestors().TakeWhile(a => !ReferenceEquals(a, function)).OfType<IfStatementSyntax>().Any(b => name == "DispatchMesh" || WritesOutside(b))
                || (name != "DispatchMesh" && site.Ancestors().TakeWhile(a => !ReferenceEquals(a, function)).Any(a => a is ForStatementSyntax loop && WritesOutside(loop)
                    && IndexRangeAnalyzer.ValuesOf(loop, new HlslConstantEvaluator(compilation, program, new HlslAggregateTypes(compilation, program)), 2) is null))
                || (name == "DispatchMesh" && ReturnsBefore(function.Body, site)))
            {
                ReportMesh(function, NameOf(site), $"{name} は、条件によらず必ず実行される位置で呼び出してください。");
                return null;
            }

            return calls[0].Call;

            // 呼び出しと同じ分岐の中だけで出力に書き込む場合は、書き込む前に必ず呼び出している。
            bool WritesOutside(StatementSyntax statement)
            {
                StatementSyntax branch = statement is IfStatementSyntax { ElseStatement: { } otherwise } && site.Ancestors().Contains(otherwise) ? otherwise
                    : statement is IfStatementSyntax conditional ? conditional.ThenStatement : statement;
                string[] outputs = [.. function.ParameterList.Where(p => Has(p, "vertices") || Has(p, "indices") || Has(p, "primitives")).Select(p => p.Name)];

                return function.Body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => outputs.Contains(i.Name) && !i.Ancestors().Contains(branch));
            }

            // 構成や定数の条件によって存在しない可能性のある呼び出しがあれば、数えられない。
            bool Collect(FunctionDeclarationSyntax current, InvocationExpressionSyntax? outer, int depth)
            {
                if (depth > 16 || current.Body is not { } body)
                {
                    return false;
                }

                HlslConstantEvaluator constants = new(compilation, program, new HlslAggregateTypes(compilation, program));

                foreach (InvocationExpressionSyntax call in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (call.TargetName is not { } called)
                    {
                        continue;
                    }

                    FunctionDeclarationSyntax[] targets = [.. declared.Where(f => f.IsDefinition && f.Name == called)];

                    if (called != name && !targets.Any(t => Mentions(t, 0)))
                    {
                        continue;
                    }

                    if (!_conditions.GetCondition(call).Equals(_conditions.GetCondition(current))
                        || StageRestrictedFeatureAnalyzer.MayBeRemoved(call, body, constants)
                        || call.Ancestors().TakeWhile(a => !ReferenceEquals(a, body)).Any(a => a is SwitchStatementSyntax || (a is IfStatementSyntax branch && constants.Evaluate(branch.Condition) is not null)))
                    {
                        return false;
                    }

                    if (called == name)
                    {
                        calls.Add((call, outer ?? call));
                    }
                    else if (targets is not [{ } target] || !Collect(target, outer ?? call, depth + 1))
                    {
                        return false;
                    }
                }

                return true;
            }

            bool Mentions(FunctionDeclarationSyntax target, int depth)
                => depth > 16 || (target.Body?.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
                    .Any(c => c.TargetName == name || declared.Any(f => f.IsDefinition && f.Name == c.TargetName && Mentions(f, depth + 1))) ?? false);

            static ShaderSyntaxToken NameOf(InvocationExpressionSyntax call) => ((IdentifierExpressionSyntax)call.Target).Identifier;
        }

        /// <summary>呼び出しより前に、条件の中の <c>return</c> があるか。</summary>
        private static bool ReturnsBefore(BlockStatementSyntax body, InvocationExpressionSyntax call)
            => body.DescendantNodesAndSelf().TakeWhile(n => !ReferenceEquals(n, call)).OfType<ReturnStatementSyntax>()
                .Any(r => r.Ancestors().TakeWhile(a => !ReferenceEquals(a, body)).Any(a => a is IfStatementSyntax));

        /// <summary>SPIR-V に変換する場合に誤りになる、出力の配列の要素全体の読み取りを報告する。</summary>
        private void CheckWholeRead(FunctionDeclarationSyntax function, params ParameterSyntax?[] outputs)
        {
            foreach (ElementAccessExpressionSyntax element in function.Body?.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>() ?? [])
            {
                if (element.Target is IdentifierExpressionSyntax identifier
                    && _binder.ResolveName(identifier).Candidates is [{ Declarator: ParameterSyntax output }] && outputs.Contains(output)
                    && _conditions.GetCondition(element).Equals(_conditions.GetCondition(function))
                    && element.Parent is VariableDeclaratorSyntax or AssignmentExpressionSyntax && !(element.Parent is AssignmentExpressionSyntax written && ReferenceEquals(written.Left, element)))
                {
                    ReportMesh(function, identifier.Identifier, $"メッシュシェーダーの出力 '{output.Name}' から値を読み取れません。局所変数に計算した値を書き込んでください。");
                }
            }
        }

        /// <summary>出力の配列からの読み取り、インデックスの成分ごとの書き込み、書き込まれない位置を報告する。</summary>
        private void CheckOutputUse(FunctionDeclarationSyntax function, BlockStatementSyntax body, ParameterSyntax? vertices, ParameterSyntax? indices, ParameterSyntax? primitives, InvocationExpressionSyntax? counts)
        {
            HlslConstantEvaluator constants = new(compilation, program, new HlslAggregateTypes(compilation, program));
            SyntaxNode[] nodes = [.. body.DescendantNodesAndSelf()];
            int countsIndex = counts is null ? -1 : Array.IndexOf(nodes, counts);
            bool conditionalWrite = false;

            if (vertices is not null
                && !body.DescendantTokens().Any(t => t.Text == vertices.Name)
                && new EntrySemantics(compilation, program).SignaturesOf(function, stage).Any(s => s.IsOutput
                    && s.Elements.Any(e => e.Name == "SV_POSITION" && ReferenceEquals(e.Origin, vertices.NameToken) && _conditions.GetCondition(e.Semantic).Equals(_conditions.GetCondition(function)))))
            {
                ReportMesh(function, vertices.NameToken, $"頂点の出力 '{vertices.Name}' の SV_Position に値を書き込んでいません。");
            }

            foreach (ElementAccessExpressionSyntax element in nodes.OfType<ElementAccessExpressionSyntax>())
            {
                if (element.Target is not IdentifierExpressionSyntax identifier
                    || new[] { vertices, indices, primitives }.FirstOrDefault(p => p?.Name == identifier.Name) is not { } output
                    || _binder.ResolveName(identifier).Candidates is not [{ Declarator: ParameterSyntax resolved }]
                    || !ReferenceEquals(resolved, output)
                    || !_conditions.GetCondition(element).Equals(_conditions.GetCondition(function))
                    || StageRestrictedFeatureAnalyzer.MayBeRemoved(element, body, constants))
                {
                    continue;
                }

                SyntaxNode whole = element;

                while (whole.Parent is MemberAccessExpressionSyntax or ParenthesizedExpressionSyntax
                       || (whole.Parent is ElementAccessExpressionSyntax outer && ReferenceEquals(outer.Target, whole)))
                {
                    whole = whole.Parent;
                }

                if (ReferenceEquals(output, indices) && whole is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax && !ReferenceEquals(whole, element))
                {
                    ReportMesh(function, identifier.Identifier, $"インデックスの出力 '{output.Name}' の要素は、成分ごとに使用できません。{output.Type.Name} の値をまとめて書き込んでください。");
                    continue;
                }

                // 出力の数を設定する前の書き込みは、必ず実行される位置にある場合だけ使用できる。
                if (!conditionalWrite
                    && whole.Parent is AssignmentExpressionSyntax
                    && Array.IndexOf(nodes, element) < countsIndex
                    && element.Ancestors().TakeWhile(a => !ReferenceEquals(a, body)).Any(a => a is IfStatementSyntax or SwitchStatementSyntax))
                {
                    conditionalWrite = true;
                    ReportMesh(function, identifier.Identifier, $"SetMeshOutputCounts より前の条件の中で、出力 '{output.Name}' に書き込んでいます。SetMeshOutputCounts を先に呼び出してください。");
                }

                bool read = whole.Parent switch
                {
                    AssignmentExpressionSyntax assignment => !ReferenceEquals(assignment.Left, whole) || assignment.OperatorToken.Text != "=",
                    BinaryExpressionSyntax or VariableDeclaratorSyntax => true,
                    _ => false,
                };

                if (read)
                {
                    ReportMesh(function, identifier.Identifier, $"メッシュシェーダーの出力 '{output.Name}' から値を読み取れません。局所変数に計算した値を書き込んでください。");
                }
            }
        }

        /// <summary>パッチ定数関数の InputPatch と OutputPatch の要素の型を、ハルシェーダーの入出力の型と比較する。</summary>
        /// <remarks>FXC は型の名前を比較する。DXC は、要素のセマンティクスがハルシェーダーの入出力に存在することだけを確認する。</remarks>
        private void CheckPatchElements(FunctionDeclarationSyntax function, FunctionDeclarationSyntax patch, ParameterSyntax? input)
        {
            EntrySemantics semantics = new(compilation, program);

            foreach (ParameterSyntax parameter in patch.ParameterList)
            {
                if (parameter.Type.Name is "InputPatch" or "OutputPatch" && ElementOf(parameter) is { } element && Provides(parameter.Type.Name) == false)
                {
                    if (semantics.ElementsOf(element, parameter.NameToken).FirstOrDefault(e => e.Condition.IsAlways) is { } unavailable && !IsConditional(patch, parameter))
                    {
                        string absent = parameter.Type.Name == "InputPatch" ? "InputPatch の仮引数" : "出力";
                        Report(HlslRuleDescriptors.InvalidEntryPointSignature, patch, SymbolCondition.Always, parameter.NameToken, HlslCompilerSet.Dxc,
                            $"ハルシェーダー '{function.Name}' に{absent}が存在しないため、{parameter.Type.Name} の要素のセマンティクス '{unavailable.Semantic.Name}' を受け取れません。");
                    }

                    continue;
                }

                (string? declaredType, string subject) = parameter.Type.Name switch
                {
                    "InputPatch" when input is not null => (ElementOf(input), "InputPatch の要素"),
                    "OutputPatch" when function.ReturnType.Name != "void" => (function.ReturnType.Name, "戻り値"),
                    "OutputPatch" when function.ParameterList.Where(p => Has(p, "out") || Has(p, "inout")).ToArray() is [{ } output] => (output.Type.Name, $"出力 '{output.Name}' "),
                    _ => (null, string.Empty),
                };

                if (declaredType is null
                    || ElementOf(parameter) is not { } written
                    || written == declaredType
                    || Resolve(declaredType) is not { } expected
                    || Resolve(written) is not { } actual
                    || (parameter.Type.Name == "OutputPatch" && actual == expected)
                    || new[] { expected, actual }.Any(name => program.Structs.Where(s => s.Name == name).ToArray() is not [{ Parent: not TemplateDeclarationSyntax } structure] || !_conditions.GetCondition(structure).Equals(_conditions.GetCondition(patch)))
                    || IsConditional(patch, parameter)
                    || !_conditions.GetCondition(patch).Equals(_conditions.GetCondition(function)))
                {
                    continue;
                }

                EntryElement[] own = [.. semantics.ElementsOf(expected, function.NameToken)];
                EntryElement? missing = semantics.ElementsOf(actual, parameter.NameToken).FirstOrDefault(e => !own.Any(o => o.Name == e.Name && o.Index == e.Index));

                if (missing is not null && missing.Condition.IsAlways && own.All(o => o.IsSizeKnown))
                {
                    Report(HlslRuleDescriptors.InvalidEntryPointSignature, patch, SymbolCondition.Always, parameter.NameToken, HlslCompilerSet.Both,
                        $"{parameter.Type.Name} の要素の型 {written} のセマンティクス '{missing.Semantic.Name}' が、'{function.Name}' の{subject}の型 {declaredType} に存在しません。");
                }
                else
                {
                    Report(HlslRuleDescriptors.InvalidEntryPointSignature, patch, SymbolCondition.Always, parameter.NameToken, HlslCompilerSet.Fxc,
                        $"{parameter.Type.Name} の要素の型 {written} を、'{function.Name}' の{subject}の型 {declaredType} と同じにしてください。");
                }
            }

            // ハルシェーダーが、パッチの要素になる値を宣言しているか。
            bool Provides(string type)
                => type == "InputPatch"
                    ? function.ParameterList.Any(p => p.Type.Name == "InputPatch")
                    : function.ReturnType.Name != "void" || function.ParameterList.Any(p => Has(p, "out") || Has(p, "inout"));

            // 別名の指す構造体。
            string? Resolve(string name)
                => program.Structs.Any(s => s.Name == name) ? name
                    : program.Tree.Root.Declarations.OfType<TypedefDeclarationSyntax>().Where(t => t.Tokens is [.., { } alias] && alias.Text == name).ToArray() is [{ Tokens: [{ } aliased, _] } typedef]
                        && _conditions.GetCondition(typedef).Equals(_conditions.GetCondition(patch)) ? aliased.Text : null;

            static string? ElementOf(ParameterSyntax parameter)
                => parameter.Type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } element, ..] ? element.Text : null;
        }

        /// <summary>パッチ定数関数の入力に使用できないセマンティクスを報告する。</summary>
        /// <remarks>FXC は、使用できない一部のシステム値を、値を使用しない場合だけ受け付ける。</remarks>
        private void CheckPatchInputs(FunctionDeclarationSyntax patch)
        {
            EntrySemantics semantics = new(compilation, program);

            foreach (ParameterSyntax parameter in patch.ParameterList.Where(p => p.Type.Name is not ("InputPatch" or "OutputPatch") && !Has(p, "out") && !Has(p, "uniform")))
            {
                IEnumerable<(string Name, SymbolCondition When)> inputs = parameter.Semantics.IsEmpty
                    ? semantics.ElementsOf(parameter.Type.Name, parameter.NameToken).Select(e => (e.Semantic.Name, e.Condition))
                    : parameter.Semantics.Where(s => !s.Name.Equals("register", StringComparison.OrdinalIgnoreCase)).Select(s => (s.Name, SymbolCondition.Always));

                foreach ((string name, SymbolCondition when) in inputs)
                {
                    HlslCompilerSet rejecting = name.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').ToUpperInvariant() switch
                    {
                        "SV_PRIMITIVEID" => HlslCompilerSet.None,
                        "SV_VIEWID" => HlslCompilerSet.Fxc,
                        "SV_POSITION" or "SV_CLIPDISTANCE" or "SV_CULLDISTANCE" or "SV_RENDERTARGETARRAYINDEX" or "SV_VIEWPORTARRAYINDEX" => HlslCompilerSet.Dxc,
                        _ => HlslCompilerSet.Both,
                    };

                    if (rejecting != HlslCompilerSet.None)
                    {
                        Report(HlslRuleDescriptors.InvalidEntryPointSignature, patch, when, parameter.NameToken, rejecting,
                            $"パッチ定数関数 '{patch.Name}' の入力 '{parameter.Name}' には、セマンティクス '{name}' を使用できません。InputPatch・OutputPatch 以外の入力に使用できるのは SV_PrimitiveID と SV_ViewID (DXC だけ) です。");
                    }
                }
            }
        }

        /// <summary>[patchconstantfunc] で指定した名前の関数のうち、使用される関数。多重定義では、テッセレーション係数を出力する最後の関数。</summary>
        private FunctionDeclarationSyntax? SelectPatchConstant(FunctionDeclarationSyntax[] targets)
        {
            if (targets is [{ } only])
            {
                return only;
            }

            EntrySemantics semantics = new(compilation, program);

            return targets.All(t => _conditions.GetCondition(t).Equals(_conditions.GetCondition(targets[0])) && t.ParameterList.All(p => !Has(p, "out")))
                ? targets.LastOrDefault(t => semantics.ElementsOf(t.ReturnType.Name, t.NameToken).Any(e => e.Name == "SV_TESSFACTOR"))
                : null;
        }

        /// <summary><c>InputPatch</c> と <c>OutputPatch</c> の仮引数に付けた <c>out</c> と <c>inout</c> を報告する。</summary>
        private void CheckPatchDirections(FunctionDeclarationSyntax function)
        {
            foreach (ParameterSyntax parameter in function.ParameterList.Where(p => p.Type.Name is "InputPatch" or "OutputPatch" && (Has(p, "out") || Has(p, "inout"))))
            {
                ReportSignature(function, parameter.NameToken, $"{parameter.Type.Name} の仮引数 '{parameter.Name}' には、out と inout を付けられません。");
            }
        }

        /// <summary>ハルシェーダーとパッチ定数関数の、パッチの仮引数を検査する。</summary>
        private void CheckPatches(FunctionDeclarationSyntax function, FunctionDeclarationSyntax? patch)
        {
            ParameterSyntax? input = function.ParameterList.Where(p => p.Type.Name == "InputPatch").ToArray() is [{ } own] && !IsConditional(function, own) ? own : null;

            if (function.ParameterList.FirstOrDefault(p => p.Type.Name is not ("InputPatch" or "OutputPatch") && (Has(p, "out") || Has(p, "inout"))) is { } output)
            {
                Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, SymbolCondition.Always, output.NameToken, HlslCompilerSet.Fxc,
                    $"ハルシェーダー '{function.Name}' の出力は、仮引数 '{output.Name}' でなく戻り値で返してください。");
            }
            else if (function.ReturnType.Name == "void" && !function.ParameterList.Any(p => p.Type.Name == "InputPatch"))
            {
                Report(HlslRuleDescriptors.InvalidEntryPointSignature, function, SymbolCondition.Always, function.NameToken, HlslCompilerSet.Fxc,
                    $"値を返さないハルシェーダー '{function.Name}' には、InputPatch の仮引数が必要です。");
            }

            foreach (FunctionDeclarationSyntax current in patch is null ? [function] : new[] { function, patch })
            {
                ParameterSyntax[] inputs = [.. current.ParameterList.Where(p => p.Type.Name == "InputPatch")];

                if (inputs.Length > 1 && !inputs.Any(p => IsConditional(current, p)))
                {
                    ReportSignature(current, inputs[1].NameToken, $"'{current.Name}' の InputPatch の仮引数は 1 つだけにしてください。");
                }

                CheckPatchDirections(current);

                foreach (ParameterSyntax parameter in current.ParameterList)
                {
                    if (parameter.Type.Name is "InputPatch" or "OutputPatch")
                    {
                        if (parameter.Type.Name == "InputPatch" && CountOf(parameter) is { } count)
                        {
                            foreach ((SymbolCondition when, long[] value) in Values(current, count).Where(v => v.Values[0] is 0 or > 32))
                            {
                                ReportSignature(current, when, parameter.NameToken, $"InputPatch の制御点の数に {value[0]} は指定できません。1 以上 32 以下にしてください。");
                            }
                        }
                    }
                    else if (ReferenceEquals(current, patch) && Has(parameter, "inout"))
                    {
                        Report(HlslRuleDescriptors.InvalidEntryPointSignature, current, SymbolCondition.Always, parameter.NameToken, HlslCompilerSet.Dxc,
                            $"パッチ定数関数 '{current.Name}' の仮引数 '{parameter.Name}' には、inout を付けられません。");
                    }
                }
            }

            if (patch is null)
            {
                return;
            }

            CheckPatchInputs(patch);
            CheckPatchElements(function, patch, input);

            foreach (ParameterSyntax parameter in patch.ParameterList)
            {
                (ImmutableArray<ConstantChoice>? Count, string Subject) expected = parameter.Type.Name switch
                {
                    "InputPatch" when input is not null => (CountOf(input), $"'{function.Name}' の InputPatch"),
                    "OutputPatch" when Find(function, "outputcontrolpoints") is { ArgumentTokens: [{ } number] } => (_binder.GetLiteralValues(number, function), "[outputcontrolpoints]"),
                    _ => (null, string.Empty),
                };

                if (expected.Count is not { } required || CountOf(parameter) is not { } actual)
                {
                    continue;
                }

                foreach ((SymbolCondition when, long[] counts) in Values(patch, required, actual).Where(v => v.Values[0] != v.Values[1]))
                {
                    ReportSignature(patch, when, parameter.NameToken, $"{parameter.Type.Name} の制御点の数 ({counts[1]}) が、{expected.Subject} の数 ({counts[0]}) と一致しません。");
                }
            }

            CheckReachable(function, patch, HlslCompilerSet.Dxc, $"パッチ定数関数 '{patch.Name}' を、ハルシェーダー '{function.Name}' から呼び出せません。");
            CheckReachable(patch, function, HlslCompilerSet.Both, $"ハルシェーダー '{function.Name}' を、パッチ定数関数 '{patch.Name}' から呼び出せません。");

            void CheckReachable(FunctionDeclarationSyntax from, FunctionDeclarationSyntax to, HlslCompilerSet rejecting, string message)
            {
                if (declared.Count(f => f.IsDefinition && f.Name == to.Name) == 1
                    && compilation.EnumerateCallees(from, program, int.MaxValue).FirstOrDefault(c => ReferenceEquals(c.Function, to)) is { Call.Target: IdentifierExpressionSyntax called } found
                    && _conditions.IsPossible(found.When.And(_compiled)))
                {
                    Report(HlslRuleDescriptors.InvalidEntryPointSignature, from, found.When, called.Identifier, rejecting, message);
                }
            }

            ImmutableArray<ConstantChoice>? CountOf(ParameterSyntax parameter)
                => parameter.Type.TemplateArguments is [_, { Kind: ShaderSyntaxKind.CommaToken }, { } number] && _binder.GetLiteralValues(number, function) is { IsEmpty: false } values ? values : null;
        }
    }
}
