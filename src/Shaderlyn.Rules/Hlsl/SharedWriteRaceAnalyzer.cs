using System.Collections.Immutable;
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

/// <summary>コンピュートシェーダーのすべてのスレッドが、同じ位置に異なる値を書き込むコードを報告する (HL0613)。</summary>
/// <remarks>
/// FXC 10.1 の X3694・X3695 の条件に合わせている。DXC は検査しない。
/// FXC は、スレッドごとに結果の異なる条件の中と、展開されないループの中の書き込みを検査しない。
/// </remarks>
internal sealed class SharedWriteRaceAnalyzer : SemanticRuleAnalyzer
{
    private const int MaxDepth = 8;

    /// <summary>引数の値が異なれば、結果も異なる組み込み関数。</summary>
    private static readonly ImmutableHashSet<string> Distinct =
        ["abs", "sqrt", "rsqrt", "sin", "cos", "exp", "exp2", "log", "log2", "pow", "dot", "length", "normalize", "saturate", "asfloat", "asuint", "asint", "f32tof16", "f16tof32"];

    /// <summary>値がスレッドによって異なるか。</summary>
    private enum Variance
    {
        /// <summary>判断できない。</summary>
        Unknown,

        /// <summary>コンパイル時に決まる。</summary>
        Constant,

        /// <summary>実行時に決まり、グループのすべてのスレッドで同じになる。</summary>
        Uniform,

        /// <summary>スレッドごとに異なる。</summary>
        Varying,
    }

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.SharedWriteRace];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            if (program.Tree.Language is not HlslLanguageOptions language
                || compilation.IsSlang
                || HlslCompilerSets.Of(language) is var compilers && !compilers.HasFlag(HlslCompilerSet.Fxc)
                || !program.UnresolvedIncludes.IsDefaultOrEmpty)
            {
                continue;
            }

            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program.Tree.Root.Declarations).Where(f => f.IsDefinition)];

            foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(program, functions))
            {
                if (stage != HlslShaderStage.Compute || ThreadsOf(compilation, program, entry) is not { } threads || threads.Aggregate(1L, (a, b) => a * b) <= 1)
                {
                    continue;
                }

                Walker walker = new(compilation, program, threads);

                foreach ((ExpressionSyntax node, string target, bool isMemory) in walker.Find(entry))
                {
                    if (!compilation.IsReportable(node) || node.GetLocation() is not { } location)
                    {
                        continue;
                    }

                    string message = $"すべてのスレッドが、{(isMemory ? "groupshared の変数" : "リソース")} '{target}' の同じ位置に異なる値を書き込みます。"
                        + "書き込む位置をスレッドごとに分けるか、1 つのスレッドだけが書き込む条件を追加するか、Interlocked の関数を使用してください。"
                        + HlslCompilerSet.Fxc.Suffix(compilers);

                    reported.AddConditional(
                        program,
                        node,
                        program.GetStageCondition(stage),
                        HlslRuleDescriptors.SharedWriteRace,
                        location,
                        message,
                        when => [ConditionalReports.Describe(when) + message]);
                }
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary><c>[numthreads(x, y, z)]</c> の値。リテラルと、定数で初期化した <c>static const</c> の変数だけを扱う。</summary>
    private static long[]? ThreadsOf(ShaderCompilation compilation, AnalyzedProgram program, FunctionDeclarationSyntax entry)
    {
        AttributeSyntax[] attributes = [.. entry.Attributes.Where(a => a.Name.Equals("numthreads", StringComparison.OrdinalIgnoreCase))];

        if (attributes is not [{ ArgumentTokens: [{ } x, { Kind: ShaderSyntaxKind.CommaToken }, { } y, { Kind: ShaderSyntaxKind.CommaToken }, { } z] }])
        {
            return null;
        }

        long?[] values = [ValueOf(x), ValueOf(y), ValueOf(z)];
        return values.All(v => v is not null) ? [.. values.Select(v => v!.Value)] : null;

        long? ValueOf(ShaderSyntaxToken token)
        {
            if (token.Kind == ShaderSyntaxKind.IdentifierToken)
            {
                return program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>().Where(d => d.HasModifier("const")).SelectMany(d => d.Variables)
                    .Where(v => v.Name == token.Text).ToArray() is [{ Initializer: { } initializer }]
                    && new HlslConstantEvaluator(compilation, program, new HlslAggregateTypes(compilation, program)).Evaluate(initializer) is { IsInteger: true } constant ? (long)constant.Value : null;
            }

            return compilation.GetExpressionTypeBinder(program).GetLiteralValues(token, entry) is [{ } value] ? value.Value : null;
        }
    }

    /// <summary>エントリポイントから関数をたどり、すべてのスレッドが必ず実行する書き込みを調べる。</summary>
    private sealed class Walker(ShaderCompilation compilation, AnalyzedProgram program, long[] threads)
    {
        private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
        private readonly HlslAggregateTypes _types = new(compilation, program);
        private readonly HlslConstantEvaluator _constants = new(compilation, program, new HlslAggregateTypes(compilation, program));
        private readonly List<(ExpressionSyntax Node, string Target, bool IsMemory)> _found = [];

        /// <summary>関数の仮引数の値。</summary>
        private sealed record Frame(FunctionDeclarationSyntax Function, Dictionary<string, Variance> Parameters, int Depth);

        public IReadOnlyList<(ExpressionSyntax Node, string Target, bool IsMemory)> Find(FunctionDeclarationSyntax entry)
        {
            Dictionary<string, Variance> parameters = new(StringComparer.Ordinal);

            foreach (ParameterSyntax parameter in entry.ParameterList)
            {
                parameters[parameter.Name] = parameter.Semantics.FirstOrDefault()?.Name.ToUpperInvariant() switch
                {
                    "SV_DISPATCHTHREADID" or "SV_GROUPINDEX" => Variance.Varying,
                    "SV_GROUPTHREADID" => threads.Count(t => t > 1) == 3 ? Variance.Varying : Variance.Unknown,
                    "SV_GROUPID" => Variance.Uniform,
                    _ => Variance.Unknown,
                };
            }

            Visit(new Frame(entry, parameters, 0));
            return _found;
        }

        private void Visit(Frame frame)
        {
            if (frame.Function.Body is not { } body)
            {
                return;
            }

            foreach (ExpressionSyntax node in body.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax assignment when TargetOf(assignment.Left, frame) is { } target
                        && (assignment.OperatorToken.Text != "=" || Classify(assignment.Right, frame) == Variance.Varying)
                        && IsAlwaysExecuted(assignment, frame):
                        _found.Add((assignment, target.Name, target.IsMemory));
                        break;

                    case PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } prefix when TargetOf(prefix.Operand, frame) is { } target && IsAlwaysExecuted(prefix, frame):
                        _found.Add((prefix, target.Name, target.IsMemory));
                        break;

                    case PostfixUnaryExpressionSyntax postfix when TargetOf(postfix.Operand, frame) is { } target && IsAlwaysExecuted(postfix, frame):
                        _found.Add((postfix, target.Name, target.IsMemory));
                        break;

                    case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Store" or "Store2" or "Store3" or "Store4", Target: IdentifierExpressionSyntax buffer } } store
                        when store.ArgumentExpressions.ToArray() is [{ } address, { } value]
                            && _types.TypeOf(buffer)?.Name == "RWByteAddressBuffer"
                            && Classify(address, frame) is Variance.Constant or Variance.Uniform
                            && Classify(value, frame) == Variance.Varying
                            && IsAlwaysExecuted(store, frame):
                        _found.Add((store, buffer.Name, false));
                        break;

                    case InvocationExpressionSyntax call
                        when frame.Depth < MaxDepth
                            && compilation.ResolveCallee(call, program) is { Body: not null } callee
                            && IsAlwaysExecuted(call, frame):
                        Visit(Enter(callee, call, frame));
                        break;

                    default:
                        break;
                }
            }
        }

        private Frame Enter(FunctionDeclarationSyntax callee, InvocationExpressionSyntax call, Frame frame)
        {
            Dictionary<string, Variance> parameters = new(StringComparer.Ordinal);
            ExpressionSyntax[] arguments = [.. call.ArgumentExpressions];

            foreach ((int i, ParameterSyntax parameter) in callee.ParameterList.Index())
            {
                parameters[parameter.Name] = i < arguments.Length ? Classify(arguments[i], frame) : Variance.Unknown;
            }

            return new Frame(callee, parameters, frame.Depth + 1);
        }

        /// <summary>すべてのスレッドが同じ位置を指す、共有する書き込み先。</summary>
        private (string Name, bool IsMemory)? TargetOf(ExpressionSyntax target, Frame frame)
        {
            int indices = 0;
            ExpressionSyntax root = target;

            while (root is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax)
            {
                if (root is ElementAccessExpressionSyntax element)
                {
                    if (Classify(element.Index, frame) is not (Variance.Constant or Variance.Uniform))
                    {
                        return null;
                    }

                    indices++;
                }

                root = root switch
                {
                    MemberAccessExpressionSyntax member => member.Target,
                    ElementAccessExpressionSyntax access => access.Target,
                    _ => ((ParenthesizedExpressionSyntax)root).Expression,
                };
            }

            if (root is not IdentifierExpressionSyntax identifier
                || _binder.ResolveName(identifier) is not { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }] })
            {
                return null;
            }

            string type = declaration.Type.Name;

            return declaration.HasModifier("groupshared") ? (identifier.Name, true)
                : indices > 0 && (type is "RWBuffer" or "RWStructuredBuffer" || type.StartsWith("RWTexture", StringComparison.Ordinal)) ? (identifier.Name, false)
                : null;
        }

        /// <summary>グループのすべてのスレッドが、同時に実行するか。確認できない場合は <see langword="false"/>。</summary>
        private bool IsAlwaysExecuted(ExpressionSyntax node, Frame frame)
        {
            SyntaxNode child = node;

            foreach (SyntaxNode parent in node.Ancestors().TakeWhile(a => !ReferenceEquals(a, frame.Function)))
            {
                switch (parent)
                {
                    case IfStatementSyntax fixedBranch when !ReferenceEquals(child, fixedBranch.Condition) && _constants.Evaluate(fixedBranch.Condition) is { } chosen:
                        if (chosen.Value != 0 != ReferenceEquals(child, fixedBranch.ThenStatement))
                        {
                            return false;
                        }

                        break;

                    // 1 回だけ実行するループ。
                    case DoWhileStatementSyntax once when _constants.Evaluate(once.Condition) is { Value: 0 }:
                        break;

                    case IfStatementSyntax branch when !ReferenceEquals(child, branch.Condition):
                        if (Classify(branch.Condition, frame) != Variance.Uniform)
                        {
                            return false;
                        }

                        break;

                    case SwitchStatementSyntax selection when !ReferenceEquals(child, selection.Expression) && Classify(selection.Expression, frame) == Variance.Uniform:
                        break;

                    case ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax or ConditionalExpressionSyntax
                        or BinaryExpressionSyntax { OperatorToken.Text: "&&" or "||" }:
                        return false;

                    default:
                        break;
                }

                child = parent;
            }

            SyntaxNode[] enclosing = [.. node.Ancestors()];

            // 前にある return は、スレッドで共通の条件の中の場合だけ、残りをすべてのスレッドが実行する。
            return frame.Function.Body!.DescendantNodesAndSelf()
                .Where(n => (n is ReturnStatementSyntax or JumpStatementSyntax { Keyword.Text: "discard" } || LeavesEnclosing(n)) && ((ShaderSyntaxNode)n).FirstToken is { } first
                    && node.FirstToken is { } start && first.Span.Start < start.Span.Start
                    && !StageRestrictedFeatureAnalyzer.MayBeRemoved((ShaderSyntaxNode)n, frame.Function.Body!, _constants))
                .All(n => n.Ancestors().TakeWhile(a => !ReferenceEquals(a, frame.Function)).All(a => a is not (ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax) || (a is DoWhileStatementSyntax && enclosing.Contains(a)))
                    && n.Ancestors().OfType<IfStatementSyntax>().Where(b => !enclosing.Contains(b)).ToArray() is { Length: > 0 } branches
                    && branches.All(b => Classify(b.Condition, frame) == Variance.Uniform));

            // break と continue は、囲む switch と do の残りを実行しない。
            bool LeavesEnclosing(SyntaxNode jump)
                => jump is JumpStatementSyntax { Keyword.Text: "break" or "continue" }
                    && jump.Ancestors().FirstOrDefault(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax or SwitchStatementSyntax) is { } left
                    && enclosing.Contains(left)
                    && (left is DoWhileStatementSyntax || jump.Ancestors().TakeWhile(a => !ReferenceEquals(a, left)).Any(a => a is IfStatementSyntax));
        }

        /// <summary>値の変化する変数の計算でも、結果が決まる場合のある式か (<c>c - c</c>、符号なし整数の <c>c &lt; 0</c> など)。</summary>
        private static bool MayBeFixed(BinaryExpressionSyntax binary)
            => (binary.OperatorToken.Text is not ("+" or "*" or "&&" or "||") && NamesIn(binary.Left).Overlaps(NamesIn(binary.Right)))
                || (binary.OperatorToken.Text is not ("+" or "-" or "==" or "!=" or "&&" or "||" or "|") && (IsZero(binary.Left) || IsZero(binary.Right))
                    && !(binary.OperatorToken.Text == ">" && IsZero(binary.Right)) && !(binary.OperatorToken.Text == "<" && IsZero(binary.Left)));

        private static bool IsZero(ExpressionSyntax expression) => expression is LiteralExpressionSyntax literal && !literal.Token.Text.Any(c => c is >= '1' and <= '9');

        /// <summary>どの成分もスレッドごとに異なるとみなせる、システム値の仮引数とリソースの読み取りか。</summary>
        private static bool IsWholeVarying(ExpressionSyntax expression, Frame frame)
            => expression is ElementAccessExpressionSyntax or InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax }
                || (expression is IdentifierExpressionSyntax identifier && frame.Depth == 0 && frame.Function.ParameterList.Any(p => p.Name == identifier.Name));

        private Variance Classify(ExpressionSyntax expression, Frame frame, int depth = 0)
        {
            if (depth > 32)
            {
                return Variance.Unknown;
            }

            switch (expression)
            {
                case LiteralExpressionSyntax or IdentifierExpressionSyntax { Name: "true" or "false" }:
                    return Variance.Constant;

                case ParenthesizedExpressionSyntax parenthesized:
                    return Next(parenthesized.Expression);

                case CastExpressionSyntax { Type.ArrayRanks.IsEmpty: true } cast:
                    return Next(cast.Operand);

                case PrefixUnaryExpressionSyntax { OperatorToken.Text: "-" or "+" or "~" or "!" } unary:
                    return Next(unary.Operand);

                case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member:
                    // 一部の成分だけがスレッドごとに異なるベクトルがある。
                    return ComponentsOf(member, frame)
                        ?? (Next(member.Target) is var whole && whole == Variance.Varying && !IsWholeVarying(member.Target, frame) ? Variance.Unknown : whole);

                case ElementAccessExpressionSyntax element:
                    return Read(element.Target, [Next(element.Index)]);

                case IdentifierExpressionSyntax identifier:
                    return Variable(identifier);

                case BinaryExpressionSyntax binary:
                    return Binary(binary);

                case ConditionalExpressionSyntax conditional:
                    return All([Next(conditional.Condition), Next(conditional.WhenTrue), Next(conditional.WhenFalse)]) is { } common ? common
                        : Next(conditional.Condition) == Variance.Varying && conditional is { WhenTrue: LiteralExpressionSyntax one, WhenFalse: LiteralExpressionSyntax other } && one.Token.Text != other.Token.Text
                            && !IsBoundary(conditional.Condition) ? Variance.Varying
                        : Variance.Unknown;

                case InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "Load" or "Sample" or "SampleLevel" } method } read:
                    return Read(method.Target, [.. read.ArgumentExpressions.Select(a => Next(a))]);

                case InvocationExpressionSyntax { TargetName: { } name } call:
                    Variance[] arguments = [.. call.ArgumentExpressions.Select(a => Next(a))];

                    if (compilation.TypeSystem.TryDescribeNumeric(name, out _))
                    {
                        return All(arguments) ?? (arguments.Contains(Variance.Varying) ? Variance.Varying : Variance.Unknown);
                    }

                    if (!compilation.GetFunctionDeclarations(name, program).IsEmpty)
                    {
                        return frame.Depth < MaxDepth
                            && compilation.ResolveCallee(call, program) is { Body.Statements: [ReturnStatementSyntax { Expression: { } returned }] } callee
                                ? Classify(returned, Enter(callee, call, frame), depth + 1)
                                : Variance.Unknown;
                    }

                    return Distinct.Contains(name) ? All(arguments) ?? (arguments is [Variance.Varying] ? Variance.Varying : Variance.Unknown) : Variance.Unknown;

                default:
                    return Variance.Unknown;
            }

            Variance Next(ExpressionSyntax inner) => Classify(inner, frame, depth + 1);

            // リソースと配列の読み取り。FXC は、書き込みのできるリソースの値を、スレッドで共通とみなさない。
            Variance Read(ExpressionSyntax source, Variance[] positions)
            {
                if (_types.TypeOf(source) is not { } type || positions.Contains(Variance.Unknown))
                {
                    return Variance.Unknown;
                }

                if (!type.IsArray && ResourceElementTypeAnalyzer.IsResource(type.Name))
                {
                    return type.Name.StartsWith("RW", StringComparison.Ordinal) || positions.Contains(Variance.Varying) ? Variance.Varying : Variance.Unknown;
                }

                Variance held = Next(source);
                return held == Variance.Varying ? held : held == Variance.Uniform && !positions.Contains(Variance.Varying) ? held : Variance.Unknown;
            }

            Variance Binary(BinaryExpressionSyntax binary)
            {
                Variance left = Next(binary.Left);
                Variance right = Next(binary.Right);

                if (All([left, right]) is { } common)
                {
                    return common == Variance.Uniform && MayBeFixed(binary) ? Variance.Unknown : common;
                }

                if (left == Variance.Unknown || right == Variance.Unknown)
                {
                    return Variance.Unknown;
                }

                bool isBoth = left == right;
                ExpressionSyntax other = left == Variance.Varying ? binary.Right : binary.Left;

                return binary.OperatorToken.Text switch
                {
                    "+" => Variance.Varying,
                    "-" => isBoth && NamesIn(binary.Left).Overlaps(NamesIn(binary.Right)) ? Variance.Unknown : Variance.Varying,
                    "*" => isBoth || other is not LiteralExpressionSyntax literal || literal.Token.Text.Any(c => c is >= '1' and <= '9') ? Variance.Varying : Variance.Unknown,
                    _ => Variance.Unknown,
                };
            }

            Variance Variable(IdentifierExpressionSyntax identifier)
            {
                NameResolution resolution = _binder.ResolveName(identifier);

                if (resolution.Candidates is not [{ } candidate])
                {
                    return Variance.Unknown;
                }

                switch (candidate.Declarator)
                {
                    case ParameterSyntax parameter when frame.Function.ParameterList.Contains(parameter):
                        return WritesOf(parameter.Name).Length == 0 && !parameter.ModifierTokens.Any(m => m.Text is "out" or "inout")
                            ? frame.Parameters.GetValueOrDefault(parameter.Name)
                            : Variance.Unknown;

                    case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } variable when resolution.Kind == DeclaredNameKind.Global:
                        // バリアの後の groupshared の値は、すべてのスレッドで同じになる場合がある。
                        return declaration.HasModifier("groupshared") ? Variance.Unknown
                            : declaration.HasModifier("static") ? declaration.HasModifier("const") && variable.Initializer is { } value and not InitializerListExpressionSyntax ? Next(value) : Variance.Unknown
                            : ResourceElementTypeAnalyzer.IsResource(declaration.Type.Name) ? Variance.Unknown
                            : Variance.Uniform;

                    case VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } } variable:
                        return Local(identifier, variable);

                    case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: ForStatementSyntax { Condition: BinaryExpressionSyntax { Left: IdentifierExpressionSyntax counter } limit } loop }, Initializer: { } start }
                        when counter.Name == identifier.Name
                            && Next(start) is Variance.Constant or Variance.Uniform
                            && Next(limit.Right) is Variance.Constant or Variance.Uniform
                            && !WritesOf(counter.Name).Any(w => w.Ancestors().Contains(loop.Body)):
                        return Variance.Uniform;

                    default:
                        return Variance.Unknown;
                }
            }

            // 使用する位置の直前に必ず実行される代入から、局所変数の値を求める。
            Variance Local(IdentifierExpressionSyntax identifier, VariableDeclaratorSyntax variable)
            {
                IdentifierExpressionSyntax[] writes = WritesOf(variable.Name);

                if (writes.Length == 0)
                {
                    return variable.Initializer is { } initializer and not InitializerListExpressionSyntax ? Next(initializer) : Variance.Unknown;
                }

                if (writes.Where(w => w.Identifier.Span.Start < identifier.Identifier.Span.Start).MaxBy(w => w.Identifier.Span.Start) is not { Parent: AssignmentExpressionSyntax assignment } last
                    || !ReferenceEquals(assignment.Left, last)
                    || identifier.Ancestors().Contains(assignment))
                {
                    return Variance.Unknown;
                }

                // 分岐かループの中の代入も、値がスレッドによって異なる原因になる。
                if (assignment.OperatorToken.Text is "=" or "+=" && Next(assignment.Right) == Variance.Varying)
                {
                    return Variance.Varying;
                }

                if (assignment.OperatorToken.Text != "="
                    || assignment.Parent is not ExpressionStatementSyntax { Parent: BlockStatementSyntax block }
                    || !identifier.Ancestors().Contains(block)
                    || identifier.Ancestors().TakeWhile(a => !ReferenceEquals(a, block)).Any(a => a is ForStatementSyntax or WhileStatementSyntax or DoWhileStatementSyntax))
                {
                    return Variance.Unknown;
                }

                return Next(assignment.Right);
            }

            IdentifierExpressionSyntax[] WritesOf(string name)
                => [.. frame.Function.Body!.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Name == name && IsWrite(i))];
        }

        /// <summary>1 スレッドだけの軸の <c>SV_GroupThreadID</c> の成分は、常に 0 になる。</summary>
        private Variance? ComponentsOf(MemberAccessExpressionSyntax member, Frame frame)
            => frame.Depth == 0
                && member.Target is IdentifierExpressionSyntax identifier
                && frame.Function.ParameterList.FirstOrDefault(p => p.Name == identifier.Name) is { } parameter
                && parameter.Semantics.Any(s => s.Name.Equals("SV_GroupThreadID", StringComparison.OrdinalIgnoreCase))
                && !frame.Function.Body!.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == identifier.Name && IsWrite(i))
                && member.Name.All(c => c is 'x' or 'y' or 'z')
                    ? member.Name.Any(c => threads[c - 'x'] > 1) ? Variance.Varying : Variance.Constant
                    : null;

        private bool IsWrite(IdentifierExpressionSyntax identifier)
        {
            ExpressionSyntax value = identifier;

            while (value.Parent is MemberAccessExpressionSyntax or ParenthesizedExpressionSyntax || (value.Parent is ElementAccessExpressionSyntax element && ReferenceEquals(element.Target, value)))
            {
                value = (ExpressionSyntax)value.Parent;
            }

            return value.Parent switch
            {
                AssignmentExpressionSyntax assignment => ReferenceEquals(assignment.Left, value),
                PrefixUnaryExpressionSyntax { OperatorToken.Text: "++" or "--" } or PostfixUnaryExpressionSyntax => true,
                InvocationExpressionSyntax { TargetName: { } name } call when !ReferenceEquals(call.Target, value)
                    => !compilation.TypeSystem.TryDescribeNumeric(name, out _) && !Distinct.Contains(name) && !IsInputOnly(call),
                InvocationExpressionSyntax { Target: MemberAccessExpressionSyntax { Name: "GetDimensions" } } => true,
                _ => false,
            };
        }

        /// <summary>どの仮引数にも <c>out</c> と <c>inout</c> が付いていない、ユーザー定義の関数の呼び出しか。</summary>
        private bool IsInputOnly(InvocationExpressionSyntax call)
            => compilation.ResolveCallee(call, program) is { } callee && !callee.ParameterList.Any(p => p.ModifierTokens.Concat(p.Type.ModifierTokens).Any(m => m.Text is "out" or "inout"));

        /// <summary>比較の結果が、すべてのスレッドで同じになる可能性のある条件か。</summary>
        private static bool IsBoundary(ExpressionSyntax condition) => condition is not IdentifierExpressionSyntax;

        private static HashSet<string> NamesIn(ExpressionSyntax expression) => [.. expression.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Select(i => i.Name)];

        /// <summary>すべての値がスレッドで共通の場合の、全体の値。</summary>
        private static Variance? All(Variance[] values)
            => values.All(v => v == Variance.Constant) ? Variance.Constant
                : values.All(v => v is Variance.Constant or Variance.Uniform) ? Variance.Uniform
                : null;
    }
}
