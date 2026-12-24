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
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>大きさの上限を超える定数バッファを報告する (HL0380)。</summary>
/// <remarks>
/// 規則は DXC 1.10 と FXC 10.1 の実測に基づく。DXC は、使用するバッファの末尾の位置を検査する。
/// FXC は、使用しないバッファも含めて、<c>cbuffer</c> の変数 1 つずつの大きさを検査する。
/// </remarks>
internal sealed partial class ConstantBufferSizeAnalyzer : SemanticRuleAnalyzer
{
    private const int RegisterBytes = 16;
    private const int MaxRegisters = 4096;
    private const int MaxDepth = 8;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.ConstantBufferTooLarge];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ReportedLocations reported = new(compilation);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            if (program.Tree.Language is HlslLanguageOptions language && HlslCompilerSets.Of(language) is var compilers and not HlslCompilerSet.None)
            {
                new Checker(compilation, program, language, compilers, reported).Check();
            }
        }

        foreach (Diagnostic diagnostic in reported.BuildConditional())
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    /// <summary>packoffset の引数 (<c>c0</c>・<c>c1.y</c>)。</summary>
    [GeneratedRegex(@"^c(?<register>\d+)(\.(?<component>[xyzwrgba])[xyzwrgba]*)?$")]
    private static partial Regex OffsetPattern();

    private sealed class Checker(ShaderCompilation compilation, AnalyzedProgram program, HlslLanguageOptions language, HlslCompilerSet compilers, ReportedLocations reported)
    {
        private readonly HlslAggregateTypes _types = new(compilation, program);
        private readonly ConditionMap _conditions = compilation.GetConditionMap();
        private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);
        private readonly bool _sixteenBit = language.Dialects.IsDefaultOrEmpty || language.Dialects.Any(d => d.Enable16BitTypes);

        private HashSet<VariableDeclaratorSyntax>? _used;

        public void Check()
        {
            List<VariableDeclarationSyntax> globals = [];

            foreach (DeclarationSyntax declaration in Declarations(program.Tree.Root.Declarations))
            {
                switch (declaration)
                {
                    case ConstantBufferDeclarationSyntax { Keyword.Text: "cbuffer", NameToken: { } name } buffer:
                        CheckMembers(buffer, name, $"定数バッファ '{name.Text}'", [.. buffer.Fields], perVariable: true);
                        break;

                    case VariableDeclarationSyntax { Type: { Name: "ConstantBuffer", TemplateArguments: [{ Kind: ShaderSyntaxKind.IdentifierToken } element] } } variable:
                        CheckConstantBuffer(variable, element.Text);
                        break;

                    case VariableDeclarationSyntax variable when !variable.HasModifier("static") && !variable.HasModifier("groupshared"):
                        globals.Add(variable);
                        break;
                }
            }

            // レジスタを指定した変数があると、宣言の順には配置されない。
            if (globals.Count > 0 && !globals.Any(g => g.Variables.Any(v => !v.Semantics.IsEmpty)))
            {
                CheckMembers(program.Tree.Root, null, "グローバル変数の定数バッファ ($Globals)", [.. globals], perVariable: false);
            }
        }

        private static IEnumerable<DeclarationSyntax> Declarations(IEnumerable<DeclarationSyntax> declarations)
            => declarations.SelectMany(d => d is NamespaceDeclarationSyntax nested ? Declarations(nested.Members) : [d]);

        private void CheckMembers(ShaderSyntaxNode node, ShaderSyntaxToken? name, string subject, ImmutableArray<VariableDeclarationSyntax> fields, bool perVariable)
        {
            foreach ((SymbolCondition when, (ShaderSyntaxToken at, long size, HlslCompilerSet rejecting) found) in _types.Find(node, Measure))
            {
                Report(node, when, name ?? found.at, subject, found.size, found.rejecting);
            }

            IEnumerable<(ShaderSyntaxToken, long, HlslCompilerSet)> Measure()
            {
                long end = 0;
                ShaderSyntaxToken? exceeding = null;
                HlslCompilerSet rejecting = HlslCompilerSet.None;

                foreach (VariableDeclarationSyntax field in fields.Where(f => !f.HasModifier("static") && IsUnconditional(f, node)))
                {
                    foreach (VariableDeclaratorSyntax variable in field.Variables)
                    {
                        if (OffsetOf(variable) is not { } offset)
                        {
                            yield break;
                        }

                        long placed = Place(offset < 0 ? end : offset, field, variable, 0);
                        end = Math.Max(end, placed);

                        if (end > MaxRegisters * RegisterBytes)
                        {
                            exceeding ??= variable.NameToken;
                        }

                        if (perVariable && Place(0, field, variable, 0) / RegisterBytes > MaxRegisters)
                        {
                            rejecting |= HlslCompilerSet.Fxc;
                        }
                    }
                }

                if (exceeding is not null && (compilers & HlslCompilerSet.Dxc) != 0 && fields.Any(f => f.Variables.Any(Used.Contains)))
                {
                    rejecting |= HlslCompilerSet.Dxc;
                }

                if (exceeding is not null && (rejecting & compilers) != HlslCompilerSet.None)
                {
                    yield return (exceeding, end, rejecting);
                }
            }
        }

        private void CheckConstantBuffer(VariableDeclarationSyntax declaration, string element)
        {
            foreach (VariableDeclaratorSyntax variable in declaration.Variables)
            {
                foreach ((SymbolCondition when, long size) in _types.Find(declaration, () => StructureEnd(0, element, 0) is { } end ? [end] : Array.Empty<long>()))
                {
                    HlslCompilerSet rejecting = (size / RegisterBytes > MaxRegisters ? HlslCompilerSet.Fxc : HlslCompilerSet.None)
                                                | (size > MaxRegisters * RegisterBytes && Used.Contains(variable) ? HlslCompilerSet.Dxc : HlslCompilerSet.None);
                    Report(declaration, when, variable.NameToken, $"定数バッファ '{variable.Name}'", size, rejecting);
                }
            }
        }

        private void Report(ShaderSyntaxNode node, SymbolCondition when, ShaderSyntaxToken at, string subject, long size, HlslCompilerSet rejecting)
        {
            if ((rejecting & compilers) == HlslCompilerSet.None || !compilation.IsReportable(at) || at.GetLocation() is not { } location)
            {
                return;
            }

            string text = $"{subject} の大きさは {MaxRegisters * RegisterBytes} バイト以下にしてください ({size} バイトです){rejecting.Suffix(compilers)}";
            reported.AddConditional(program, node, when, HlslRuleDescriptors.ConstantBufferTooLarge, location, text, condition => [ConditionalReports.Describe(condition) + text]);
        }

        /// <summary>構成によって存在しない変数は数えない。求める大きさは、実際の大きさ以下になる。</summary>
        private bool IsUnconditional(ShaderSyntaxNode node, ShaderSyntaxNode owner)
            => ReferenceEquals(owner, program.Tree.Root) ? _conditions.GetCondition(node).IsAlways : _conditions.GetCondition(node).Equals(_conditions.GetCondition(owner));

        /// <summary>packoffset の位置。指定していない場合は -1、読み取れない場合は <see langword="null"/>。</summary>
        private static long? OffsetOf(VariableDeclaratorSyntax variable)
        {
            if (variable.Semantics.LastOrDefault(s => s.HasArguments && s.Name == "packoffset") is not { } annotation)
            {
                return -1;
            }

            Match match = OffsetPattern().Match(string.Concat(annotation.ArgumentTokens.Select(t => t.Text)));

            if (!match.Success || !int.TryParse(match.Groups["register"].ValueSpan, out int register))
            {
                return null;
            }

            int component = match.Groups["component"].Success ? "xyzwrgba".IndexOf(match.Groups["component"].Value[0], StringComparison.Ordinal) % 4 : 0;
            return ((long)register * RegisterBytes) + (component * 4);
        }

        /// <summary>変数を配置し、末尾の位置を返す。大きさを特定できない型は 0 バイト、長さを特定できない配列は 1 要素として扱う。</summary>
        private long Place(long offset, VariableDeclarationSyntax declaration, VariableDeclaratorSyntax variable, int depth)
        {
            string type = declaration.Type.Name;
            ImmutableArray<int?> dimensions = _types.Declared(type, variable.AllArrayRanks).Dimensions;
            long size;
            bool startsRegister = !dimensions.IsEmpty;

            if (compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
            {
                int component = ComponentBytes(shape.BaseName);

                if (component == 0)
                {
                    return offset;
                }

                if (shape.Kind == ShaderNumericKind.Matrix)
                {
                    size = MatrixBytes(declaration, shape, component);
                    startsRegister = true;
                }
                else
                {
                    size = (long)component * shape.Columns;
                    offset = Align(offset, component);
                    startsRegister |= (offset % RegisterBytes) + size > RegisterBytes;
                }
            }
            else if (StructureEnd(0, type, depth) is { } structure)
            {
                size = structure;
                startsRegister = true;
            }
            else
            {
                return offset;
            }

            long count = dimensions.Aggregate(1L, (total, length) => total * Math.Max(length ?? 1, 1));
            return size == 0 ? offset : (startsRegister ? Align(offset, RegisterBytes) : offset) + ((count - 1) * Align(size, RegisterBytes)) + size;
        }

        /// <summary>構造体のフィールドを順に配置した末尾の位置。構造体でない場合は <see langword="null"/>。</summary>
        private long? StructureEnd(long offset, string type, int depth)
        {
            if (depth > MaxDepth || program.Structs.Where(s => s.Name == type).ToArray() is not [{ Parent: not TemplateDeclarationSyntax } structure])
            {
                return null;
            }

            if (structure.BaseTypeName is { } parent)
            {
                offset = StructureEnd(offset, parent, depth + 1) ?? offset;
            }

            foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static") && IsUnconditional(f, structure)))
            {
                foreach (VariableDeclaratorSyntax variable in field.Variables)
                {
                    offset = Place(offset, field, variable, depth + 1);
                }
            }

            return offset;
        }

        /// <summary>行列の大きさ。行と列のどちらを優先するかを書いていない場合は、小さい方とする (コンパイラの指定や <c>#pragma pack_matrix</c> で変わるため)。</summary>
        private static long MatrixBytes(VariableDeclarationSyntax declaration, ShaderNumericShape shape, int component)
        {
            long rowMajor = ((shape.Rows - 1) * Align((long)shape.Columns * component, RegisterBytes)) + (shape.Columns * component);
            long columnMajor = ((shape.Columns - 1) * Align((long)shape.Rows * component, RegisterBytes)) + (shape.Rows * component);
            return Has("row_major") ? rowMajor : Has("column_major") ? columnMajor : Math.Min(rowMajor, columnMajor);

            bool Has(string modifier) => declaration.HasModifier(modifier) || declaration.Type.ModifierTokens.Any(t => t.Text == modifier);
        }

        private int ComponentBytes(string name) => name switch
        {
            "float" or "int" or "uint" or "bool" or "dword" or "float32_t" or "int32_t" or "uint32_t" => 4,
            "double" or "float64_t" or "int64_t" or "uint64_t" => 8,
            "half" or "min16float" or "min10float" or "min16int" or "min12int" or "min16uint" => _sixteenBit ? 2 : 4,
            "float16_t" or "int16_t" or "uint16_t" => 2,
            _ => 0,
        };

        private static long Align(long value, int alignment) => (value + alignment - 1) / alignment * alignment;

        /// <summary>エントリポイントから到達する関数の、削除されない式で使用する変数。</summary>
        private HashSet<VariableDeclaratorSyntax> Used
        {
            get
            {
                if (_used is not null)
                {
                    return _used;
                }

                _used = new(ReferenceEqualityComparer.Instance);
                HlslConstantEvaluator constants = new(compilation, program, _types);

                foreach (FunctionDeclarationSyntax function in compilation.GetReachableFunctions(program) ?? [])
                {
                    if (function.Body is not { } body)
                    {
                        continue;
                    }

                    foreach (IdentifierExpressionSyntax identifier in body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>())
                    {
                        if (IsConsumed(identifier, body)
                            && _binder.ResolveName(identifier).Candidates is [{ Declarator: VariableDeclaratorSyntax variable }]
                            && _conditions.GetCondition(identifier).Equals(_conditions.GetCondition(function))
                            && !StageRestrictedFeatureAnalyzer.MayBeRemoved(identifier, body, constants))
                        {
                            _used.Add(variable);
                        }
                    }
                }

                return _used;
            }
        }

        /// <summary>読み取った値を、戻り値か、別の場所で参照する変数の計算に使用しているか。</summary>
        private bool IsConsumed(IdentifierExpressionSyntax identifier, BlockStatementSyntax body)
        {
            for (SyntaxNode child = identifier; !ReferenceEquals(child, body) && child.Parent is { } parent; child = parent)
            {
                switch (parent)
                {
                    // 利用者の関数は、引数を使用しない場合がある。
                    case InvocationExpressionSyntax { TargetName: { } called } when !compilation.GetFunctionDeclarations(called, program).IsDefaultOrEmpty:
                        return false;

                    // 0 を掛けた値は、最適化で定数になる。
                    case BinaryExpressionSyntax { OperatorToken.Text: "*" } product when new[] { product.Left, product.Right }.Any(o => o is LiteralExpressionSyntax zero && zero.DescendantTokens().First().Text.All(c => c is '0' or '.' or 'f')):
                        return false;

                    case ReturnStatementSyntax:
                        return true;

                    case AssignmentExpressionSyntax assignment:
                        ExpressionSyntax target = assignment.Left;

                        while (target is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)
                        {
                            target = target is MemberAccessExpressionSyntax member ? member.Target : ((ElementAccessExpressionSyntax)target).Target;
                        }

                        return target is IdentifierExpressionSyntax written
                               && (IsReadAfter(written.Name, assignment)
                                   || (_binder.ResolveName(written).Candidates is [{ Type.TypeName: { } type }] && type.StartsWith("RW", StringComparison.Ordinal)));

                    case VariableDeclaratorSyntax variable:
                        return IsReadAfter(variable.Name, variable);
                }
            }

            return false;

            // 後の文で、値を上書きせずに参照しているか。
            bool IsReadAfter(string name, SyntaxNode definition)
            {
                IdentifierExpressionSyntax? next = body.DescendantNodesAndSelf().SkipWhile(n => !ReferenceEquals(n, definition))
                    .OfType<IdentifierExpressionSyntax>().FirstOrDefault(i => i.Name == name && !i.Ancestors().Contains(definition));
                return next is not null && next.Ancestors().OfType<ReturnStatementSyntax>().Any();
            }
        }
    }
}
