using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <content>1 行 1 列の行列の積、行列の成分への書き込み、構造体の変換、ビットフィールドを扱う検査。</content>
internal sealed partial class SpirvLimits
{
    /// <summary>成分が 1 つのベクトルか行列と、成分が 2 つ以上の行列の積か。整数だけの積は変換できる。</summary>
    private Limit? InSingleProduct(InvocationExpressionSyntax call, ExpressionSyntax[] arguments)
    {
        if (arguments is not [{ } left, { } right] || (!IsFloat(left) && !IsFloat(right)))
        {
            return null;
        }

        return (IsSingleComponent(left) && IsWideMatrix(right)) || (IsSingleComponent(right) && IsWideMatrix(left))
            ? At(call, call.Target, "mul に、成分が 1 つのベクトルか行列と、成分が 2 つ以上の行列は渡せません。成分が 1 つの値を float に変換してください。")
            : null;

        bool IsWideMatrix(ExpressionSyntax value)
            => types.TypeOf(value) is { IsArray: false } type && types.Describe(type) is { Kind: ShaderNumericKind.Matrix } shape && shape.Rows * shape.Columns > 1;
    }

    /// <summary>成分が 1 つのベクトルか行列か。スカラーは含まない。</summary>
    private bool IsSingleComponent(ExpressionSyntax value)
        => types.TypeOf(value) is { IsArray: false } type && types.Describe(type) is { Kind: ShaderNumericKind.Vector or ShaderNumericKind.Matrix } shape && shape.Rows * shape.Columns == 1;

    /// <summary>行列の成分を <c>_11</c> か <c>_m00</c> の形で参照しているか。</summary>
    private bool IsMatrixComponent(ExpressionSyntax expression, string? baseName = null)
        => WithoutParentheses(expression) is MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member
           && types.TypeOf(member.Target) is { IsArray: false } type && types.Describe(type) is { Kind: ShaderNumericKind.Matrix, Rows: > 1, Columns: > 1 } shape
           && (baseName is null || shape.BaseName == baseName);

    /// <summary>構造化バッファーの <c>bool</c> の行列に、<c>_11</c> の形で書き込んでいるか。</summary>
    private Limit? InMatrixComponent(AssignmentExpressionSyntax assignment)
        => IsMatrixComponent(assignment.Left, "bool") && HlslWrite.RootOf(assignment.Left) is { } root && types.TypeOf(root) is { } buffer && buffer.Name.EndsWith("StructuredBuffer", StringComparison.Ordinal)
            ? At(assignment, assignment.Left, $"{buffer.Name} の bool の行列の成分には、_11 の形で書き込めません。m[0][0] の形で書き込んでください。")
            : null;

    /// <summary><c>class</c> で宣言した型と、別の構造体の間の変換か。</summary>
    /// <remarks>HLSL 2021 の暗黙の変換は、出力の形式によらず誤りになる。</remarks>
    private Limit? InClassConversion(ShaderSyntaxNode node, string? target, ExpressionSyntax? value, bool isExplicit = false)
    {
        if (target is null || value is null || StructureOf(target) is not { } to || types.TypeOf(value) is not { IsArray: false } type || StructureOf(type.Name) is not { } from || ReferenceEquals(to, from)
            || (to.Keyword.Text != "class" && from.Keyword.Text != "class") || (!isExplicit && !program.Tree.Hlsl().Dialects.Any(d => d.LanguageVersion < HlslLanguageVersion.Hlsl2021)))
        {
            return null;
        }

        // 基底の型への変換は、どちらの宣言でも使用できる。
        for (StructDeclarationSyntax? parent = from; parent is not null; parent = parent.BaseTypeName is { } name ? StructureOf(name) : null)
        {
            if (ReferenceEquals(parent, to))
            {
                return null;
            }
        }

        return At(node, value, $"class で宣言した型は、別の構造体との間で変換できません ({from.Name} から {to.Name})。struct で宣言するか、メンバーごとに代入してください。");
    }

    /// <summary>値の全体を別の型の変数・仮引数・戻り値にする位置の、<c>class</c> で宣言した型の変換。</summary>
    private Limit? InClassUse(ShaderSyntaxNode node, FunctionDeclarationSyntax function)
    {
        switch (node)
        {
            case CastExpressionSyntax cast:
                return InClassConversion(cast, types.TypeOf(cast) is { IsArray: false } type ? type.Name : null, cast.Operand, isExplicit: true);

            case VariableDeclaratorSyntax { IsArray: false, Initializer: { } value and not InitializerListExpressionSyntax, Parent: VariableDeclarationSyntax declaration }:
                return InClassConversion(node, declaration.Type.Name, value);

            case AssignmentExpressionSyntax { OperatorToken.Text: "=" } assignment:
                return InClassConversion(assignment, types.TypeOf(assignment.Left) is { IsArray: false } left ? left.Name : null, assignment.Right);

            case ReturnStatementSyntax returned:
                return InClassConversion(returned, function.ReturnType.Name, returned.Expression);

            case InvocationExpressionSyntax { TargetName: { } name } call when compilation.GetFunctionDeclarations(name, program) is [{ } callee]:
                foreach ((ParameterSyntax parameter, ExpressionSyntax argument) in callee.ParameterList.Zip(call.ArgumentExpressions))
                {
                    if (!parameter.IsArray && InClassConversion(call, parameter.Type.Name, argument) is { } found)
                    {
                        return found;
                    }
                }

                return null;

            default:
                return null;
        }
    }

    /// <summary>64 ビットか 16 ビットの整数のビットフィールドを使用しているか。</summary>
    private Limit? InBitfield(MemberAccessExpressionSyntax member)
    {
        if (types.TypeOf(member.Target) is not { IsArray: false } type || StructureOf(type.Name) is not { } structure
            || structure.Fields.FirstOrDefault(f => f.Variables.Any(v => v.IsBitfield && v.Name == member.Name)) is not { } field
            || !compilation.TypeSystem.TryDescribeNumeric(field.Type.Name, out ShaderNumericShape shape) || WidthOf(shape.BaseName) is not ((64 or 16) and var width))
        {
            return null;
        }

        // 関数の中の変数への書き込みは、値を使用しない場合に最適化で除かれる。
        bool isRead = member.Parent is not AssignmentExpressionSyntax { OperatorToken.Text: "=" } assignment || assignment.Left != member;
        bool isKept = HlslWrite.RootOf(member) is { } root && types.TypeOf(root) is { } owner && IsResource(owner.Name);

        return isRead || isKept
            ? At(member, member.NameToken, $"{field.Type.Name} のビットフィールド '{member.Name}' は使用できません。uint で宣言してください。", width == 64 ? SpirvVersions.Middle : SpirvVersions.Previous)
            : null;
    }

    /// <summary>HLSL 2021 の条件演算子で選ぶと、型の変換に失敗するリソースの種類か。</summary>
    internal static bool IsConvertedInSelection(string type)
        => CountedBuffers.Contains(type) || type is "Buffer" or "RWBuffer" or "StructuredBuffer" or "ConstantBuffer" or "TextureBuffer"
            || type.StartsWith("Texture", StringComparison.Ordinal) || type.StartsWith("RWTexture", StringComparison.Ordinal);

    /// <summary>条件演算子でリソースを選んでいるか。HLSL 2021 では、条件が定数の場合も変換できない。</summary>
    /// <remarks>HLSL 2018 で、実行時の条件によって別々のリソースを選ぶ場合は、出力の形式によらず誤りになる (HL0602)。</remarks>
    private Limit? InSelectedResource(ConditionalExpressionSyntax conditional, HlslConstantEvaluator constants)
    {
        if (types.TypeOf(conditional.WhenTrue) is not { IsArray: false } type)
        {
            return null;
        }

        bool isCounted = CountedBuffers.Contains(type.Name);
        bool isLatest = program.Tree.Hlsl().Dialects.All(d => d.LanguageVersion >= HlslLanguageVersion.Hlsl2021);
        if (type.Name == "RayQuery" && isLatest)
        {
            return At(conditional, conditional.QuestionToken, "条件演算子で RayQuery を選べません。if で分けて使用してください。");
        }

        bool isReported = !isLatest && constants.Evaluate(conditional.Condition) is null
            && HlslWrite.RootOf(conditional.WhenTrue)?.Name != HlslWrite.RootOf(conditional.WhenFalse)?.Name;

        return IsConvertedInSelection(type.Name) && !isReported && (isCounted || isLatest)
            ? At(conditional, conditional.QuestionToken, $"条件演算子で {type.Name} を選べません。リソースを使用した結果を選んでください。", isCounted ? SpirvVersions.All : SpirvVersions.Middle | SpirvVersions.New)
            : null;
    }

    /// <summary>大文字で書いた、レジスタの種類の文字。</summary>
    private static IEnumerable<Limit> InUpperRegister(DeclarationSyntax declaration)
        => (declaration switch
        {
            VariableDeclarationSyntax variable => variable.Variables.SelectMany(v => v.Semantics),
            ConstantBufferDeclarationSyntax buffer => buffer.Semantics,
            _ => [],
        }).Where(s => s.HasArguments && s.Name == "register").SelectMany(s => s.ArgumentTokens.Where(t => t.Text is ['B' or 'T' or 'U' or 'S', >= '0' and <= '9', ..]).Take(1)
            .Select(t => At(declaration, t, $"レジスタ '{t.Text}' は、小文字 ({char.ToLowerInvariant(t.Text[0])}{t.Text[1..]}) で書いてください。")));

    /// <summary>ほかの種類の、ラスタライザー順序付きビューを使用しているか。併用する場合は、必要な機能が有効になる。</summary>
    private bool UsesOrderedViews()
        => program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>()
            .Where(v => v.Type.Name.StartsWith("RasterizerOrdered", StringComparison.Ordinal) && v.Type.Name != "RasterizerOrderedStructuredBuffer").SelectMany(v => v.Variables)
            .Any(v => program.Tree.Root.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == v.Name));

    /// <summary>関数の中で宣言した <c>enum class</c> の変数を、コンパイル時に決まる値で初期化しているか。</summary>
    private Limit? InScopedEnum(VariableDeclaratorSyntax variable, VariableDeclarationSyntax declaration, ExpressionSyntax value, HlslConstantEvaluator constants)
        => !declaration.HasModifier("static")
            && program.Tree.Root.DescendantNodesAndSelf().OfType<EnumDeclarationSyntax>().Any(e => e.IsScoped && e.Name == declaration.Type.Name)
            && IsConstantEnumerator(value, declaration.Type.Name, constants, 0)
                ? At(variable, variable.NameToken, $"enum class の変数 '{variable.Name}' を、宣言と同時に定数で初期化できません。宣言と代入を分けてください。", SpirvVersions.Old)
                : null;

    private bool IsConstantEnumerator(ExpressionSyntax value, string type, HlslConstantEvaluator constants, int depth) => value switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsConstantEnumerator(parenthesized.Expression, type, constants, depth),
        InitializerListExpressionSyntax list => list.ChildNodesAndTokens().Select(c => c.Node).OfType<ExpressionSyntax>().ToArray() is [{ } only] && IsConstantEnumerator(only, type, constants, depth),
        CastExpressionSyntax cast => constants.Evaluate(cast.Operand) is not null,
        MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.ColonColonToken, Target: IdentifierExpressionSyntax owner } => owner.Name == type,
        IdentifierExpressionSyntax identifier => depth < MaxDepth && constants.Evaluate(identifier) is not null,
        _ => false,
    };

    /// <summary>グローバル変数の構造体に含まれるリソースの配列を、実行時に決まる番号で参照しているか。</summary>
    private Limit? InMemberArray(ElementAccessExpressionSyntax element, HlslConstantEvaluator constants)
        => element.Target is MemberAccessExpressionSyntax member && types.TypeOf(member) is { IsArray: true } type && (IsResource(type.Name) || type.Name is "SamplerState" or "SamplerComparisonState")
            && HlslWrite.RootOf(member) is { } root && _binder.ResolveName(root) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: CompilationUnitSyntax } global } }] } && !global.HasModifier("static")
            && constants.Evaluate(element.Index) is null
                ? At(element, member.NameToken, $"構造体に含まれるリソースの配列 '{member.Name}' の番号には、コンパイル時に決まる値だけを使用できます。配列を構造体の外で宣言してください。", SpirvVersions.Old)
                : null;

    /// <summary>組み込み関数と同じ名前の、2 つの仮引数を持つ関数 <c>Barrier</c> を呼び出しているか。</summary>
    private static Limit? InBarrier(InvocationExpressionSyntax call, string name, ExpressionSyntax[] arguments)
        => name == "Barrier" && arguments.Length == 2 && call.Target is IdentifierExpressionSyntax
            ? At(call, call.Target, "組み込み関数と同じ名前の関数 'Barrier' は、2 つの引数で呼び出せません。関数の名前を変更してください。", SpirvVersions.Unreal)
            : null;

    /// <summary><c>DispatchMesh</c> の後ろに、同じブロックで実行する文があるか。</summary>
    private static Limit? InDispatched(InvocationExpressionSyntax call)
    {
        ShaderSyntaxNode? current = call.Parent as ExpressionStatementSyntax;

        while (current is { Parent: BlockStatementSyntax or SwitchStatementSyntax } inner)
        {
            if ((inner.Parent is BlockStatementSyntax block ? block.Statements : ((SwitchStatementSyntax)inner.Parent).Statements).SkipWhile(s => !ReferenceEquals(s, inner)).Skip(1).FirstOrDefault(IsExecuted) is { } next)
            {
                return At(call, call.Target, $"DispatchMesh の後ろに、同じブロックの文 ({next.DescendantTokens().First().Text} …) を書けません。DispatchMesh を最後に呼び出してください。", SpirvVersions.Unreal);
            }

            current = inner.Parent as BlockStatementSyntax;
        }

        return null;

        static bool IsExecuted(StatementSyntax statement) => statement switch
        {
            BlockStatementSyntax nested => nested.Statements.Any(IsExecuted),
            LocalDeclarationStatementSyntax local => local.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>().Any(v => v.Initializer is not null),
            _ => statement.DescendantTokens().Any(t => t.Text != ";"),
        };
    }

    /// <summary>条件によって代入するリソースが、変数に格納したほかのリソースと同じか。</summary>
    private bool IsSameResource(AssignmentExpressionSyntax assignment, ShaderSyntaxNode variable, FunctionDeclarationSyntax function, HlslConstantEvaluator constants)
    {
        string? name = (assignment.Left as IdentifierExpressionSyntax)?.Name;
        ExpressionSyntax[] values = [.. function.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()
            .Where(a => a.OperatorToken.Text == "=" && a.Left is IdentifierExpressionSyntax left && left.Name == name).Select(a => a.Right),
            .. variable is VariableDeclaratorSyntax { Initializer: { } initializer } ? [initializer] : Array.Empty<ExpressionSyntax>()];

        return values.Length > 1 && values.All(v => IsSame(v, values[0]));

        bool IsSame(ExpressionSyntax first, ExpressionSyntax second)
            => first.DescendantTokens().Select(t => t.Text).SequenceEqual(second.DescendantTokens().Select(t => t.Text))
                || (first is ElementAccessExpressionSyntax one && second is ElementAccessExpressionSyntax other && IsSame(one.Target, other.Target)
                    && constants.Evaluate(one.Index) is { } index && constants.Evaluate(other.Index) is { } compared && index.Value == compared.Value);
    }

    /// <summary>テンプレートの引数によって、行と列が 2 つ以上の行列に使用することになった演算子。</summary>
    private IEnumerable<Limit> InTemplates()
        => HlslTemplates.For(compilation, program) is not { } templates ? []
            : templates.Findings.Where(f => f.Kind == HlslTemplates.FindingKind.MatrixOperand && (f.At.Text is "~" or "!" || MatrixOperators.Contains(f.At.Text.TrimEnd('=')) || MatrixOperators.Contains(f.At.Text)))
                .Select(f => At(f.Node, f.At, $"{f.Message}。行ごとに計算してください。{f.Use}"))
                .Concat(templates.Findings.Where(f => f.Kind == HlslTemplates.FindingKind.Heap).Select(f => At(f.Node, f.At, HeapMessage(f.At.Text), SpirvVersions.Unreal)));

    /// <summary>構造体のフィールドがなく、基底の構造体だけを持つ型の変数か。定数バッファーの中では使用できる。</summary>
    private Limit? InEmptyDerived(VariableDeclarationSyntax variable, VariableDeclaratorSyntax declarator)
        => StructureOf(variable.Type.Name) is { BaseType: not null } structure && !structure.Fields.Any(f => !f.HasModifier("static"))
            ? At(declarator, declarator.NameToken, $"基底の構造体のほかにメンバーが存在しない '{structure.Name}' の変数は、関数の外で宣言できません。cbuffer の中で宣言するか、基底の構造体で宣言してください。")
            : null;

    /// <summary>使用する変数の後ろに、<c>register(c0)</c> の変数を宣言しているか。</summary>
    private Limit? InFirstRegister(IEnumerable<VariableDeclarationSyntax> globals, Func<VariableDeclaratorSyntax, bool> isUsed)
    {
        (VariableDeclaratorSyntax Variable, string? Register)[] placed = [.. globals.SelectMany(g => g.Variables).Where(isUsed).Select(v => (v, RegisterOf(v)))];

        // 同じレジスタを指定した変数がある場合は、エンジンの DXC が並べ直す。
        if (placed.Where(p => p.Register is not null).GroupBy(p => p.Register).Any(g => g.Count() > 1) || Array.FindIndex(placed, p => p.Register == "c0") is not (> 0 and var index))
        {
            return null;
        }

        VariableDeclaratorSyntax first = placed[index].Variable;
        return At(first, first.NameToken, $"register(c0) を指定した '{first.Name}' は、使用するほかの変数 ('{placed[0].Variable.Name}' など) より前に宣言してください。", SpirvVersions.Unreal);
    }

    /// <summary>リソースの配列を <c>{ }</c> で初期化できないバージョン。</summary>
    private static SpirvVersions InitializedArrayVersions(string type, VariableDeclaratorSyntax array)
        => type is "AppendStructuredBuffer" or "ConsumeStructuredBuffer" && ShaderSyntaxFacts.CountArrayDimensions(array.AllArrayRanks) > 1 ? SpirvVersions.All
            : type == "StructuredBuffer" ? SpirvVersions.Oldest | SpirvVersions.Unreal
            : StorageBuffers.Contains(type) ? SpirvVersions.All
            : SpirvVersions.Oldest;

    /// <summary>定数バッファーの変数から、リソースのメンバーを参照しているか。</summary>
    private bool IsResourceRead(IdentifierExpressionSyntax variable)
        => variable.Ancestors().TakeWhile(a => a is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax)
            .Any(a => a is MemberAccessExpressionSyntax member && types.TypeOf(member) is { } type && IsResource(type.Name));

    /// <summary>型変換した値への代入を誤りにするバージョン。基底の構造体への型変換と、番号で参照した 1 つの成分には代入できる。</summary>
    private SpirvVersions TargetVersions(ExpressionSyntax target, CastExpressionSyntax cast)
        => types.TypeOf(cast) is not { } to || (!to.IsArray && types.Describe(to) is null)
            ? WithoutParentheses(target) == cast && !IsDerived(types.TypeOf(cast.Operand)?.Name, types.TypeOf(cast)?.Name) ? SpirvVersions.All : 0
            : WithoutParentheses(target) is ElementAccessExpressionSyntax && types.TypeOf(target) is { IsArray: false } type && types.Describe(type) is null or { Rows: 1, Columns: 1 } ? SpirvVersions.AllUnity
            : SpirvVersions.All;

    /// <summary>構造体が、直接か間接に、もう一方の構造体を継承しているか。</summary>
    private bool IsDerived(string? type, string? ancestor)
    {
        for (int depth = 0; type is not null && depth < MaxDepth; depth++, type = StructureOf(type)?.BaseType?.Name)
        {
            if (type == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>フィールドに行列が含まれるか。</summary>
    private bool HoldsMatrix(StructDeclarationSyntax structure)
        => structure.Fields.Any(f => compilation.TypeSystem.TryDescribeNumeric(f.Type.Name, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Matrix);

    /// <summary>数値のフィールドが、入れ子の構造体も含めてスカラーだけか。</summary>
    private bool HoldsOnlyScalars(StructDeclarationSyntax structure, int depth)
        => structure.BaseType is null && depth < MaxDepth
           && structure.Fields.Where(f => !f.HasModifier("static")).All(f => IsScalar(f.Type.Name) || (StructureOf(f.Type.Name) is { } nested && HoldsOnlyScalars(nested, depth + 1)));

    /// <summary>コンパイル時に決まる値だけで計算するか。</summary>
    private bool IsKnownValue(ExpressionSyntax value, int depth)
        => depth < MaxDepth && value.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Where(i => i.Parent is not InvocationExpressionSyntax call || call.Target != i).All(i =>
            _binder.ResolveName(i) is { Candidates: [{ Declarator: VariableDeclaratorSyntax { Initializer: { } initializer, Parent: VariableDeclarationSyntax declaration } }] } resolved
            && (resolved.Kind != DeclaredNameKind.Global || declaration.HasModifier("static")) && IsKnownValue(initializer, depth + 1)
            && program.Tree.Root.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Where(a => HlslWrite.RootOf(a.Left)?.Name == i.Name).All(a => IsKnownValue(a.Right, depth + 1)));

    /// <summary>構造化バッファーの整数か真偽値の行列に、<c>++</c> か <c>--</c> を使用しているか。</summary>
    private Limit? InIncrement(ShaderSyntaxNode node, ShaderSyntaxToken symbol, ExpressionSyntax operand)
        => IsFullMatrix(operand) && !IsFloat(operand) && HlslWrite.RootOf(operand) is { } root && types.TypeOf(root) is { } buffer && buffer.Name.EndsWith("StructuredBuffer", StringComparison.Ordinal)
            ? At(node, symbol, $"{buffer.Name} の整数の行列に '{symbol.Text}' は使用できません。{(symbol.Text == "++" ? "+=" : "-=")} 1 を使用してください。")
            : null;

    private static string? RegisterOf(VariableDeclaratorSyntax variable)
        => variable.Semantics.FirstOrDefault(s => s.HasArguments && s.Name == "register") is { } annotation ? string.Concat(annotation.ArgumentTokens.Select(t => t.Text)).Split(',')[0] : null;

    /// <summary>使用する <c>static</c> の変数の初期値が、直接か関数の呼び出しで使用するヒープ。</summary>
    private IEnumerable<Limit> InInitialHeaps(IEnumerable<VariableDeclaratorSyntax> variables)
    {
        Queue<ShaderSyntaxNode> pending = new(variables.Select(v => v.Initializer).OfType<ExpressionSyntax>());
        HashSet<ShaderSyntaxNode> visited = new(ReferenceEqualityComparer.Instance);

        while (pending.TryDequeue(out ShaderSyntaxNode? region))
        {
            foreach (ShaderSyntaxNode node in visited.Add(region) ? region.DescendantNodesAndSelf() : [])
            {
                if (node is IdentifierExpressionSyntax identifier && InHeap(identifier) is { } heap)
                {
                    yield return heap;
                }
                else if (node is InvocationExpressionSyntax { TargetName: { } name } && compilation.GetFunctionDeclarations(name, program) is [{ Body: { } body }])
                {
                    pending.Enqueue(body);
                }
            }
        }
    }

    private Limit? InHeap(IdentifierExpressionSyntax heap)
        => heap.Name is "ResourceDescriptorHeap" or "SamplerDescriptorHeap" && _binder.ResolveName(heap).Candidates.IsDefaultOrEmpty
            ? At(heap, heap.Identifier, HeapMessage(heap.Name), SpirvVersions.Old)
            : null;

    private static string HeapMessage(string heap) => $"{heap} は使用できません。リソースを関数の外で宣言してください。";

    /// <summary>ビットフィールドを含む構造体の入力の番号が、後ろの入力の番号と重複するか。DXIL では、同じ値に入るビットフィールドをまとめて数える。</summary>
    private Limit? InBitfieldSemantics(FunctionDeclarationSyntax entry)
    {
        List<(ParameterSyntax Parameter, SemanticSyntax Semantic, string Name, int Index, int Count, bool HasBitfield)> inputs = [];

        foreach (ParameterSyntax parameter in entry.ParameterList.Where(p => !p.ModifierTokens.Any(m => m.Text == "out")))
        {
            if (parameter.Semantics.FirstOrDefault(s => !s.HasArguments && !s.NameToken.IsMissing) is not { } semantic || semantic.Name.StartsWith("SV_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string name = semantic.Name.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
            VariableDeclarationSyntax[] fields = [.. StructureOf(parameter.Type.Name)?.Fields.Where(f => !f.HasModifier("static")) ?? []];

            // 行列、配列、構造体のフィールドは、番号の数が 1 つではない。
            if (fields.Any(f => f.Variables.Any(v => v.IsArray) || !compilation.TypeSystem.TryDescribeNumeric(f.Type.Name, out ShaderNumericShape shape) || shape.Kind == ShaderNumericKind.Matrix))
            {
                return null;
            }

            inputs.Add((parameter, semantic, name, int.TryParse(semantic.Name.AsSpan(name.Length), out int index) ? index : 0, Math.Max(1, fields.Sum(f => f.Variables.Count())), fields.Any(f => f.Variables.Any(v => v.IsBitfield))));
        }

        foreach (var first in inputs.Where(i => i.HasBitfield))
        {
            if (inputs.FirstOrDefault(o => o.Parameter != first.Parameter && o.Name.Equals(first.Name, StringComparison.OrdinalIgnoreCase) && o.Index < first.Index + first.Count && first.Index < o.Index + o.Count) is { Parameter: not null } other)
            {
                return At(other.Semantic, other.Semantic.NameToken, $"'{first.Parameter.Name}' のビットフィールドが、それぞれ {first.Name} の番号を 1 つ使用するため、'{other.Semantic.Name}' が重複します。{first.Name}{first.Index + first.Count} 以降の番号にしてください。",
                    SpirvVersions.Previous | SpirvVersions.New | SpirvVersions.Unreal);
            }
        }

        return null;
    }
}
