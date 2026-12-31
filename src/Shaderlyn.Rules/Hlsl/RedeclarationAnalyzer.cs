using System.Collections.Immutable;
using System.Globalization;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Glsl;
using Shaderlyn.Glsl.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>同じ名前が同一スコープの同じ構成で再宣言される箇所を報告する (CF0314)。</summary>
/// <remarks>
/// 関数は同一シグネチャの実装が複数ある場合に報告する。変数は <c>switch</c> の本体を単一の範囲とし、
/// 仮引数は関数の最外ブロックと同じ範囲として判定する。
/// FXC の <c>for</c> 初期化変数は囲むブロックに含める。後から宣言された初期化変数は X3078 の警告にとどまる。DXC では、ループの本体のブロックに含める。
/// HLSL では、変数と関数は同じ名前の空間にある。FXC では、構造体も同じ名前の空間にある。
/// </remarks>
internal sealed class RedeclarationAnalyzer : SemanticRuleAnalyzer
{
    /// <inheritdoc/>
    protected override bool AnalyzesGlsl => true;

    /// <inheritdoc/>
    protected override bool AnalyzesGodot => true;



    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    protected override bool AnalyzesWgsl => true;

    /// <summary>構造体の宣言の形。関数の形 (仮引数の型の並び) や変数の形 (空) とは重ならない。</summary>
    private const string StructShape = "<struct>";

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [HlslRuleDescriptors.Redeclaration];

    /// <summary>1 つの宣言。</summary>
    /// <param name="Name">宣言している名前。</param>
    /// <param name="Location">報告に使う位置。</param>
    /// <param name="Condition">その宣言が存在する条件。</param>
    /// <param name="Shape">同じ名前でも別のものとして扱う形。関数なら仮引数の型の並び。変数なら空。</param>
    /// <param name="IsLoopVariable"><c>for</c> の初期化で宣言した変数か。</param>
    /// <param name="IsGlsl">GLSL の宣言か。</param>
    /// <param name="IsFunction">関数 (プロトタイプを含む) か。</param>
    /// <param name="SharesFunctionNames">
    /// 変数と関数が同じ名前の空間にあるか。GLSL の 1.10 以外 (glslang は 1.10 だけ名前の空間を分ける。ShaderLang.cpp の setSeparateNameSpaces)。
    /// </param>
    /// <param name="SharesTypeNames">型と、変数と関数が同じ名前の空間にあるか (FXC の、関数の外の宣言)。</param>
    /// <param name="ReportAt">
    /// 後の宣言として報告するときの位置。省けば <paramref name="Location"/>。
    /// GLSL のブロックのインスタンスと名前の無いブロックのメンバーは、glslang と同じくブロックの名前の位置で報告する。
    /// </param>
    /// <param name="DirectionlessShape">DXC の関数の、<c>out</c> と <c>inout</c> を区別しない形。</param>
    /// <param name="SharesMangledName">DXC のライブラリに出力される関数の定義か。<c>out</c> と <c>inout</c> だけが異なる定義は、出力する名前が重複する。</param>
    /// <param name="AliasedType">typedef の別名の型 (<see cref="HlslAliasedTypes"/>)。特定できない場合は <see langword="null"/>。</param>
    private readonly record struct Declared(
        string Name,
        Location Location,
        SymbolCondition Condition,
        string Shape,
        bool IsLoopVariable = false,
        bool IsGlsl = false,
        bool IsFunction = false,
        bool SharesFunctionNames = false,
        bool SharesTypeNames = false,
        Location? ReportAt = null,
        string? DirectionlessShape = null,
        bool SharesMangledName = false,
        string? AliasedType = null);

    /// <summary>GLSL の関数の宣言だけ (プロトタイプ) の形の頭に付ける印。変数とだけぶつかる。</summary>
    private const string PrototypePrefix = "<prototype>";

    /// <summary>HLSL の typedef の別名の形。</summary>
    private const string TypedefShape = "<typedef>";

    /// <summary>GLSL のブロックの名前の形の頭に付ける印。後ろに記憶域 (uniform など) を付ける。ブロックの名前どうしは、記憶域が同じときだけぶつかる (SameName)。</summary>
    private const string BlockPrefix = "<block>";

    /// <summary>シンボルを有効にして展開した木 (バリアント) で見つかった宣言。</summary>
    /// <param name="EnabledSymbols">有効にしたシンボル。</param>
    /// <param name="DeclarationStarts">その木にある宣言の名前の位置。</param>
    private readonly record struct AnalyzedConfiguration(
        ImmutableArray<string> EnabledSymbols,
        HashSet<(string File, int Start)> DeclarationStarts);

    /// <summary>宣言の位置を、ファイルとファイルの中の位置の組で表す。</summary>
    /// <param name="location">宣言の位置。</param>
    /// <returns>位置の組。</returns>
    /// <remarks>
    /// 位置だけではファイルを見分けられない。
    /// 取り込んだヘッダの関数の開き波括弧が、別のファイルの関数と同じ位置にあると、
    /// 両方の局所変数を同じ範囲のものとして突き合わせてしまう。
    /// Unreal Engine のシェーダーのように、報告するヘッダが多い環境で起きていた
    /// (SobolRandom.ush の <c>Result</c> を、別のファイルの関数の <c>Result</c> と重複していると報告した)。
    /// </remarks>
    private static (string File, int Start) KeyOf(Location location) => (location.FilePath, location.Span.Start);

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        ConditionMap condition = compilation.GetConditionMap();

        // Pass ごとに別のコードとして組み立てられ、さらに波括弧ごとに別の範囲になる。
        // 別の Pass に同じ名前の関数があるのも、内側の波括弧で同じ名前を宣言するのも、二重宣言ではない。
        // 範囲はトップレベルを 0、関数の中は開き波括弧の位置で表す。
        // 範囲の位置は、ファイルと位置の組で持つ (KeyOf)。トップレベルはファイルを問わず 1 つの範囲である。
        Dictionary<(int Block, string ScopeFile, int Scope), Dictionary<string, List<Declared>>> byScope = [];

        // 同じ宣言が既定の木とバリアントの木の両方に現れる。位置で 1 つに数え、条件は木ごとのものを足し合わせる。
        // 条件には、その木が表す構成 (ShaderCompilation.GetTreeConfiguration) を掛ける。掛けないと、既定の値で読んだ
        // 連なりの宣言 (#if LIGHT_SOURCE_MODE == 0 の側) が条件を持たず、ほかの値の木の宣言 (== 2 の側) と
        // 同時にあることになって、二重の宣言と報告していた (Unreal の CapsuleShadowShaders.usf)。
        Dictionary<(int Block, string File, int Start), (List<Declared> List, int Index)> seen = [];

        // 報告の「先に書かれた」を決めるための、ファイルが現れた順。
        Dictionary<string, int> fileOrder = new(StringComparer.Ordinal);

        // バリアントの木は、有効にしたシンボルを固定した構成である (Collides)。
        Dictionary<int, List<AnalyzedConfiguration>> configurationsByBlock = [];

        // コードブロックを見分ける番号。
        // コンピュートシェーダーはカーネルごとに別のコードとして組み立てられ、どれも同じ位置から始まる。
        // 位置だけで見分けると、別のカーネルの宣言どうしを同じ範囲のものとして突き合わせてしまう。
        HashSet<Location> reportedBuiltIns = [];
        Dictionary<(int Start, string? Kernel), int> blocks = [];
        bool isHlsl = compilation.TypeSystem is HlslTypeSystem && !compilation.IsSlang;

        foreach (AnalyzedProgram program in compilation.Programs.Concat(compilation.SymbolVariants))
        {
            if (!blocks.TryGetValue(program.BlockKey, out int block))
            {
                block = blocks[program.BlockKey] = blocks.Count;
            }

            AnalyzedConfiguration? configuration = null;
            SymbolCondition tree = compilation.GetTreeConfiguration(program);

            if (!program.EnabledSymbols.IsDefaultOrEmpty)
            {
                configuration = new AnalyzedConfiguration(program.EnabledSymbols, []);

                if (!configurationsByBlock.TryGetValue(block, out List<AnalyzedConfiguration>? configurations))
                {
                    configurations = [];
                    configurationsByBlock[block] = configurations;
                }

                configurations.Add(configuration.Value);
            }

            HlslCompilerSet compilers = isHlsl && program.Tree.Language is HlslLanguageOptions dialect ? HlslCompilerSets.Of(dialect) : HlslCompilerSet.None;
            HlslAliasedTypes aliased = new(program.Tree);
            HashSet<string> aliases = compilers == HlslCompilerSet.Fxc ? AliasesOf(program.Tree) : [];

            foreach (DeclarationSyntax declaration in program.Tree.Root.Declarations)
            {
                if (!compilation.IsReportable(declaration))
                {
                    continue;
                }

                Collect(declaration, (string.Empty, 0));

                // 関数の中は、波括弧ごとに別の範囲として集める。switch の本体も 1 つの範囲である。
                foreach (SyntaxNode node in declaration.DescendantNodesAndSelf())
                {
                    // DXC が std に用意する型。
                    if (compilers.HasFlag(HlslCompilerSet.Dxc)
                        && node.Parent is NamespaceDeclarationSyntax { Name: "std", Parent: CompilationUnitSyntax }
                        && (node is TemplateDeclarationSyntax template ? template.Declaration : node) is StructDeclarationSyntax { Name: "is_same" or "true_type" or "false_type", NameToken: { } builtIn }
                        && reportedBuiltIns.Add(builtIn.GetLocation()))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.BuiltInRedeclaration, builtIn.GetLocation(), $"'std::{builtIn.Text}' は、DXC の組み込みの型として宣言されています。{HlslCompilerSet.Dxc.Suffix(compilers)}"));
                    }

                    if (compilers != HlslCompilerSet.None && node is StructDeclarationSyntax structure)
                    {
                        foreach (DeclarationSyntax member in structure.Members.Where(m => m is VariableDeclarationSyntax or FunctionDeclarationSyntax))
                        {
                            Collect(member, KeyOf(structure.OpenBrace.GetLocation()));
                        }
                    }

                    // 名前空間は、別の場所に書いた同じ名前の名前空間と 1 つの範囲になる。
                    if (compilers != HlslCompilerSet.None && node is NamespaceDeclarationSyntax { Name.Length: > 0 } space)
                    {
                        string path = string.Join("::", space.Ancestors().OfType<NamespaceDeclarationSyntax>().Reverse().Append(space).Select(n => n.Name));

                        foreach (DeclarationSyntax member in space.Members.Where(m => compilation.IsReportable(m)))
                        {
                            Collect(member, ("namespace " + path, 0));
                        }
                    }

                    // enum class の列挙子は、その列挙型の範囲に入る。
                    if (compilers != HlslCompilerSet.None && node is EnumDeclarationSyntax { IsScoped: true } enumeration)
                    {
                        foreach (EnumMemberSyntax member in enumeration.Members)
                        {
                            Add(DescribeMember(member, condition), KeyOf(enumeration.OpenBrace.GetLocation()));
                        }
                    }

                    (ShaderSyntaxToken open, ImmutableArray<StatementSyntax> statements) = node switch
                    {
                        BlockStatementSyntax body => (body.OpenBrace, body.Statements),
                        SwitchStatementSyntax body => (body.OpenBrace, body.Statements),
                        _ => (default(ShaderSyntaxToken)!, []),
                    };

                    if (statements.IsDefaultOrEmpty)
                    {
                        continue;
                    }

                    // 仮引数は、関数のいちばん外の波括弧と同じ範囲にある。Slang は、局所変数で仮引数を隠せる (別の範囲として扱う)。
                    if (node.Parent is FunctionDeclarationSyntax function && !compilation.IsSlang)
                    {
                        CollectParameters(function, KeyOf(open.GetLocation()));
                    }

                    if (compilers == HlslCompilerSet.Dxc && node.Parent is ForStatementSyntax { Initializer: VariableDeclarationSyntax counter } loop && loop.Body == node
                        && compilation.IsReportable(counter))
                    {
                        Collect(counter, KeyOf(open.GetLocation()));
                    }

                    foreach (StatementSyntax statement in statements)
                    {
                        if (statement is LocalDeclarationStatementSyntax local
                            && compilation.IsReportable(local.Declaration))
                        {
                            Collect(local.Declaration, KeyOf(open.GetLocation()));
                        }

                        // for の初期化の変数は、囲む波括弧へ漏れる (HLSL)。GLSL では漏れない (ループの中だけの範囲)。
                        if (statement is ForStatementSyntax { Initializer: VariableDeclarationSyntax initializer }
                            && program.Tree.Language is not GlslLanguageOptions
                            && compilers != HlslCompilerSet.Dxc
                            && compilation.IsReportable(initializer))
                        {
                            foreach (Declared declared in Describe(initializer, condition, glsl: false, sharesFunctionNames: false))
                            {
                                Add(declared with { IsLoopVariable = true }, KeyOf(open.GetLocation()));
                            }
                        }
                    }
                }
            }

            void CollectParameters(FunctionDeclarationSyntax function, (string File, int Start) scope)
            {
                foreach (ParameterSyntax parameter in function.ParameterList)
                {
                    if (!parameter.NameToken.IsMissing)
                    {
                        Add(
                            new Declared(parameter.Name, parameter.NameToken.GetLocation(), condition.GetCondition(parameter), string.Empty),
                            scope);
                    }
                }
            }

            void Collect(DeclarationSyntax declaration, (string File, int Start) scope)
            {
                if (compilers != HlslCompilerSet.None)
                {
                    foreach (Declared declared in DescribeHlsl(declaration, condition, compilers, aliases, aliased, isGlobal: scope == (string.Empty, 0)))
                    {
                        Add(declaration is FunctionDeclarationSyntax { IsDefinition: true, Parent: not StructDeclarationSyntax } function && !function.ModifierTokens.Any(m => m.Text == "static") && program.Unit.Target is { Stage: Shaderlyn.Semantics.Environments.HlslShaderStage.Library }
                            ? declared with { SharesMangledName = compilers.HasFlag(HlslCompilerSet.Dxc) }
                            : declared, scope);
                    }

                    return;
                }

                bool glsl = program.Tree.Language is GlslLanguageOptions;
                bool sharesFunctionNames = program.Tree.Language is GlslLanguageOptions { Version: { } version } && version != 110;

                // GLSL では、大きさを書かない配列 (float u[][7];) を、後から大きさを書いて再宣言できる (GLSL 4.60 の 4.1.9 節)。
                HashSet<string> unsized = glsl && declaration is VariableDeclarationSyntax variable
                    ? [.. variable.Variables
                        .Where(v => v.ArrayRankTokens is [{ Kind: ShaderSyntaxKind.OpenBracketToken }, { Kind: ShaderSyntaxKind.CloseBracketToken }, ..])
                        .Select(v => v.Name)]
                    : [];

                foreach (Declared declared in Describe(declaration, condition, glsl, sharesFunctionNames))
                {
                    // Slang の関数は、ジェネリックの制約 (__generic<T : IFloat> と <T : IInteger>) やコンパイル先 (__specialized_for_target) だけで
                    // 多重定義できる。今は仮引数の型しか比べられないので、関数の重複は報告しない。
                    if (compilation.IsSlang && declared.IsFunction)
                    {
                        continue;
                    }

                    // GLSL の組み込みの宣言し直し (layout(origin_upper_left) in vec4 gl_FragCoord;) は、何度書いても重複ではない。
                    // 再宣言できる組み込みかは glslang が別に調べる。
                    if (glsl && (declared.Name.StartsWith("gl_", StringComparison.Ordinal) || unsized.Contains(declared.Name)))
                    {
                        continue;
                    }

                    Add(declared, scope);
                }
            }

            void Add(Declared declared, (string File, int Start) scope)
            {
                (string file, int start) = KeyOf(declared.Location);
                configuration?.DeclarationStarts.Add((file, start));
                declared = declared with { Condition = declared.Condition.And(tree) };

                if (seen.TryGetValue((block, file, start), out (List<Declared> List, int Index) placed))
                {
                    Declared earlier = placed.List[placed.Index];
                    placed.List[placed.Index] = earlier with { Condition = earlier.Condition.Or(declared.Condition) };
                    return;
                }

                fileOrder.TryAdd(file, fileOrder.Count);

                if (!byScope.TryGetValue((block, scope.File, scope.Start), out Dictionary<string, List<Declared>>? byName))
                {
                    byName = new Dictionary<string, List<Declared>>(StringComparer.Ordinal);
                    byScope[(block, scope.File, scope.Start)] = byName;
                }

                if (!byName.TryGetValue(declared.Name, out List<Declared>? list))
                {
                    list = [];
                    byName[declared.Name] = list;
                }

                seen[(block, file, start)] = (list, list.Count);
                list.Add(declared);
            }
        }

        // 同じ宣言が複数の Pass から見える (HLSLINCLUDE) 場合、
        // その組は Pass の数だけ見つかる。位置の組で 1 度だけ報告する。
        HashSet<(string File, int Start)> reported = [];

        foreach (((int block, string _, int _), Dictionary<string, List<Declared>> byName) in byScope)
        {
            List<AnalyzedConfiguration> configurations =
                configurationsByBlock.TryGetValue(block, out List<AnalyzedConfiguration>? found) ? found : [];

            foreach (List<Declared> declarations in byName.Values)
            {
                Report(context, condition, declarations, configurations, fileOrder, reported);
            }
        }
    }

    /// <summary>宣言 1 つを、名前と形に分解する。</summary>
    /// <param name="declaration">対象の宣言。</param>
    /// <param name="condition">出現条件の索引。</param>
    /// <param name="glsl">GLSL の宣言か。</param>
    /// <param name="sharesFunctionNames">変数と関数が同じ名前の空間にあるか。</param>
    /// <returns>分解した宣言。対象外なら空。</returns>
    private static IEnumerable<Declared> Describe(
        DeclarationSyntax declaration,
        ConditionMap condition,
        bool glsl,
        bool sharesFunctionNames)
    {
        switch (declaration)
        {
            // 実装を持たない宣言 (プロトタイプ) は、実装と並んでいても誤りではない。
            case FunctionDeclarationSyntax function when function.IsDefinition
                                                         && !function.NameToken.IsMissing:
                yield return new Declared(
                    function.Name,
                    function.NameToken.GetLocation(),
                    condition.GetCondition(function),
                    DescribeShape(function, HlslCompilerSet.None, []),
                    IsGlsl: glsl,
                    IsFunction: true,
                    SharesFunctionNames: sharesFunctionNames);
                break;

            // GLSL のプロトタイプは、同じ名前の変数とだけぶつかる (Collides)。
            case FunctionDeclarationSyntax function when glsl && !function.NameToken.IsMissing:
                yield return new Declared(
                    function.Name,
                    function.NameToken.GetLocation(),
                    condition.GetCondition(function),
                    PrototypePrefix + DescribeShape(function, HlslCompilerSet.None, []),
                    IsGlsl: glsl,
                    IsFunction: true,
                    SharesFunctionNames: sharesFunctionNames);
                break;

            case VariableDeclarationSyntax variable:
                foreach (VariableDeclaratorSyntax declarator in variable.Variables)
                {
                    yield return new Declared(
                        declarator.Name,
                        declarator.NameToken.GetLocation(),
                        condition.GetCondition(variable),
                        string.Empty,
                        SharesFunctionNames: sharesFunctionNames);
                }

                break;

            // GLSL のブロックの名前は、関数の外の名前の空間に入る (glslang の declareBlock)。インスタンスの名前も変数として入る。
            case StructDeclarationSyntax block
                when glsl && block.Keyword.Text != "struct" && block.NameToken is { IsMissing: false } blockName:
                yield return new Declared(
                    blockName.Text,
                    blockName.GetLocation(),
                    condition.GetCondition(block),
                    BlockPrefix + block.Keyword.Text,
                    SharesFunctionNames: sharesFunctionNames);

                foreach (VariableDeclaratorSyntax instance in block.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>())
                {
                    yield return new Declared(
                        instance.Name,
                        instance.NameToken.GetLocation(),
                        condition.GetCondition(block),
                        string.Empty,
                        SharesFunctionNames: sharesFunctionNames,
                        ReportAt: blockName.GetLocation());
                }

                break;

            // 名前の無いブロックは、メンバーを関数の外の名前の空間に入れる。
            case InterfaceBlockDeclarationSyntax block when glsl && !block.NameToken.IsMissing:
                yield return new Declared(
                    block.Name,
                    block.NameToken.GetLocation(),
                    condition.GetCondition(block),
                    BlockPrefix + StorageOf(block.Modifiers),
                    SharesFunctionNames: sharesFunctionNames);

                foreach (VariableDeclarationSyntax member in block.Members.OfType<VariableDeclarationSyntax>())
                {
                    foreach (VariableDeclaratorSyntax declarator in member.Variables)
                    {
                        yield return new Declared(
                            declarator.Name,
                            declarator.NameToken.GetLocation(),
                            condition.GetCondition(member),
                            string.Empty,
                            SharesFunctionNames: sharesFunctionNames,
                            ReportAt: block.NameToken.GetLocation());
                    }
                }

                break;

            // GLSL の構造体の定義と一緒に宣言した変数 (struct { … } e;) も変数の名前の空間に入る。
            case StructDeclarationSyntax { Keyword.Text: "struct" } inline
                when glsl && inline.Declarators.Any(d => d.Node is VariableDeclaratorSyntax):
                if (inline.NameToken is { IsMissing: false } inlineName)
                {
                    yield return new Declared(inline.Name, inlineName.GetLocation(), condition.GetCondition(inline), StructShape);
                }

                foreach (VariableDeclaratorSyntax variable in inline.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>())
                {
                    yield return new Declared(variable.Name, variable.NameToken.GetLocation(), condition.GetCondition(inline), string.Empty, SharesFunctionNames: sharesFunctionNames);
                }

                break;

            // 構造体の名前は、変数や関数の名前とはぶつからない。C++ と同じく、同じ名前の変数は型の名前を隠すだけである
            // (ConstantBuffer<Constants> Constants。DXC はこれを受け付け、D3D12 のサンプルもこの書き方をする)。
            // 形を分けて、構造体どうしだけを比べる。
            case StructDeclarationSyntax structure
                when structure.NameToken is { IsMissing: false } structureName:
                yield return new Declared(
                    structure.Name,
                    structureName.GetLocation(),
                    condition.GetCondition(structure),
                    StructShape);
                break;

            default:
                break;
        }
    }

    /// <summary>HLSL の宣言 1 つを、名前と形に分解する。</summary>
    private static IEnumerable<Declared> DescribeHlsl(DeclarationSyntax declaration, ConditionMap condition, HlslCompilerSet compilers, HashSet<string> aliases, HlslAliasedTypes aliased, bool isGlobal)
    {
        switch (declaration)
        {
            // 構造体の外に書いたメソッドの定義は、関数の外の名前の空間に入らない。
            case FunctionDeclarationSyntax { NameToken.IsMissing: false } function:
                yield return new Declared(
                    function.Name,
                    function.NameToken.GetLocation(),
                    condition.GetCondition(function),
                    (function.IsDefinition ? string.Empty : PrototypePrefix) + DescribeShape(function, compilers, aliases),
                    IsFunction: true,
                    SharesFunctionNames: function.QualifierTokens.IsEmpty,
                    SharesTypeNames: isGlobal && compilers.HasFlag(HlslCompilerSet.Fxc) && function.IsDefinition,
                    DirectionlessShape: compilers.HasFlag(HlslCompilerSet.Dxc) && function.ParameterList.Any(CallCompatibility.IsWriteback) ? DescribeShape(function, HlslCompilerSet.Dxc, aliases).Replace("inout ", "out ", StringComparison.Ordinal) : null);
                break;

            case VariableDeclarationSyntax variable:
                foreach (Declared declared in DescribeVariables(variable))
                {
                    yield return declared;
                }

                break;

            // cbuffer のメンバーは、関数の外の変数と同じ名前の空間に入る。cbuffer の名前は、どの名前とも重複しない。
            case ConstantBufferDeclarationSyntax buffer:
                foreach (Declared declared in buffer.Fields.SelectMany(DescribeVariables))
                {
                    yield return declared;
                }

                break;

            case StructDeclarationSyntax { NameToken: { IsMissing: false } name } structure:
                yield return new Declared(
                    structure.Name, name.GetLocation(), condition.GetCondition(structure), StructShape, SharesTypeNames: isGlobal && compilers.HasFlag(HlslCompilerSet.Fxc));
                break;

            // enum class でない列挙型の列挙子は、変数と同じ名前の空間に入る。
            case EnumDeclarationSyntax enumeration:
                if (enumeration.NameToken is { IsMissing: false } enumName)
                {
                    yield return new Declared(enumeration.Name, enumName.GetLocation(), condition.GetCondition(enumeration), StructShape);
                }

                if (!enumeration.IsScoped)
                {
                    foreach (EnumMemberSyntax member in enumeration.Members)
                    {
                        yield return DescribeMember(member, condition);
                    }
                }

                break;

            case TypedefDeclarationSyntax or IncompleteDeclarationSyntax { Tokens: [{ Text: "using" }, ..] }:
                foreach ((ShaderSyntaxToken aliasName, string? type) in aliased.Describe(declaration))
                {
                    yield return new Declared(
                        aliasName.Text, aliasName.GetLocation(), condition.GetCondition(declaration), TypedefShape, SharesTypeNames: compilers.HasFlag(HlslCompilerSet.Fxc), AliasedType: type);
                }

                break;
        }

        IEnumerable<Declared> DescribeVariables(VariableDeclarationSyntax variable) => variable.Variables
            .Where(v => !v.NameToken.IsMissing && v.Name.Length > 0)
            .Select(v => new Declared(
                v.Name,
                v.NameToken.GetLocation(),
                condition.GetCondition(variable),
                string.Empty,
                SharesFunctionNames: true,
                SharesTypeNames: isGlobal && compilers.HasFlag(HlslCompilerSet.Fxc)));
    }

    private static Declared DescribeMember(EnumMemberSyntax member, ConditionMap condition)
        => new(member.Name, member.NameToken.GetLocation(), condition.GetCondition(member), string.Empty, SharesFunctionNames: true);

    /// <summary>関数の外で宣言した typedef の別名。</summary>
    internal static HashSet<string> AliasesOf(ShaderSyntaxTree tree) => [.. tree.Root.Declarations.OfType<TypedefDeclarationSyntax>().Select(t => AliasOf(t)?.Text).OfType<string>()];

    /// <summary>typedef の別名。複数の別名を宣言している場合は <see langword="null"/>。</summary>
    private static ShaderSyntaxToken? AliasOf(TypedefDeclarationSyntax alias)
        => alias.Tokens.Any(t => t.Kind == ShaderSyntaxKind.CommaToken)
            ? null
            : alias.Tokens.TakeWhile(t => t.Kind != ShaderSyntaxKind.OpenBracketToken).LastOrDefault() is { Kind: ShaderSyntaxKind.IdentifierToken } name ? name : null;

    /// <summary>名前の無いブロックの記憶域。<c>layout(…)</c> の外の最後の修飾子。</summary>
    private static string StorageOf(ImmutableArray<ShaderSyntaxToken> modifiers)
    {
        int depth = 0;
        string storage = string.Empty;

        foreach (ShaderSyntaxToken modifier in modifiers)
        {
            depth += modifier.Kind switch
            {
                ShaderSyntaxKind.OpenParenToken => 1,
                ShaderSyntaxKind.CloseParenToken => -1,
                _ => 0,
            };

            if (depth == 0 && modifier.Kind != ShaderSyntaxKind.CloseParenToken)
            {
                storage = modifier.Text;
            }
        }

        return storage;
    }

    /// <summary>関数を、多重定義として区別する形で表す。</summary>
    /// <returns>構造体の外の定義の修飾 (<c>c_f3::</c>) と、仮引数の型を並べた文字列。</returns>
    /// <remarks>
    /// 型引数 (<c>TLaneVector2D&lt;half, 3, …&gt;</c> と <c>&lt;half, 1, …&gt;</c>)、配列の長さ (<c>int2x3 e[1]</c> と <c>e[2]</c>)、
    /// <c>groupshared</c> の仮引数 (HLSL 202x) が違えば別の多重定義である。別の構造体のメソッドの定義 (<c>c_f2::get</c> と <c>c_f3::get</c>) もぶつからない。
    /// 長さを式で書いた配列は、書いた式の綴りで比べる。
    /// HLSL では、<c>f(float)</c> と <c>f(inout float)</c> も別の多重定義である。
    /// FXC では、typedef の別名と元の型も別の多重定義である。
    /// </remarks>
    internal static string DescribeShape(FunctionDeclarationSyntax function, HlslCompilerSet compilers, HashSet<string> aliases)
        => string.Concat(function.QualifierTokens.Select(t => t.Text))
           + string.Join(",", function.ParameterList.Where(p => p.Type.Name != "void").Select(p =>
               (p.ModifierTokens.Any(m => m.Text == "groupshared") ? "groupshared " : string.Empty)
               + (compilers == HlslCompilerSet.None ? string.Empty : CallCompatibility.DescribeHlslModifiers(p, fxc: compilers == HlslCompilerSet.Fxc) + " ")
               + (aliases.Contains(p.Type.NameToken.Text) ? "typedef " : string.Empty)
               + (p.Type.OverloadShape == "dword" ? "uint" : p.Type.OverloadShape)
               + string.Concat(p.ArrayRankTokens.Select(t => t.Text))
               + string.Concat(p.Type.ArrayRanks.Select(t => t.Text))))
           + (function.IsConstMethod ? " const" : string.Empty);

    /// <summary>同じ名前の宣言をつき合わせて報告する。</summary>
    /// <param name="context">解析コンテキスト。</param>
    /// <param name="condition">出現条件の索引。</param>
    /// <param name="declarations">同じ名前の宣言。</param>
    /// <param name="configurations">このブロックを構成を決めて展開した木。</param>
    /// <param name="fileOrder">ファイルが現れた順。別のファイルの宣言は、先に現れたファイルのものを先とする。</param>
    /// <param name="reported">既に報告した位置。</param>
    /// <remarks> 3 つ以上あるときは、先に書かれたものとの組を 1 つだけ報告する。先の宣言が別のファイルにあれば、行番号にファイル名を添える。同じ誤りを組み合わせの数だけ並べても読みにくくなるだけである。</remarks>
    private static void Report(
        SyntaxTreeAnalysisContext context,
        ConditionMap condition,
        List<Declared> declarations,
        List<AnalyzedConfiguration> configurations,
        Dictionary<string, int> fileOrder,
        HashSet<(string File, int Start)> reported)
    {
        if (declarations.Count < 2)
        {
            return;
        }

        declarations.Sort((left, right) =>
        {
            int byFile = fileOrder[left.Location.FilePath].CompareTo(fileOrder[right.Location.FilePath]);
            return byFile != 0 ? byFile : left.Location.Span.Start.CompareTo(right.Location.Span.Start);
        });

        for (int i = 1; i < declarations.Count; i++)
        {
            Declared later = declarations[i];

            for (int j = 0; j < i; j++)
            {
                Declared earlier = declarations[j];

                if (!Collides(condition, earlier, later, configurations))
                {
                    continue;
                }

                Location at = later.ReportAt ?? later.Location;

                if (!reported.Add(KeyOf(at)))
                {
                    break;
                }

                int line = earlier.Location.LineSpan.Start.Line + 1;

                context.ReportDiagnostic(Diagnostic.Create(
                    HlslRuleDescriptors.Redeclaration,
                    at,
                    later.Name,
                    string.Equals(earlier.Location.FilePath, later.Location.FilePath, StringComparison.Ordinal)
                        ? line.ToString(CultureInfo.InvariantCulture)
                        : $"{Path.GetFileName(earlier.Location.FilePath)} の {line}"));

                break;
            }
        }
    }

    /// <summary>
    /// 2 つの宣言が、同じ名前として重なるか。形が同じなら重なる (GLSL のプロトタイプどうしは除く)。
    /// GLSL では、関数の外の変数と関数 (プロトタイプを含む) も重なる (glslang の「redefinition」)。
    /// GLSL のブロックの名前は、記憶域の違うブロックの名前とは重ならず、変数と関数とは重なる。
    /// </summary>
    private static bool SameName(Declared earlier, Declared later)
    {
        static bool IsVariable(Declared declared) => !declared.IsFunction && declared.Shape is not (StructShape or TypedefShape);
        static bool IsType(Declared declared) => declared.Shape is StructShape or TypedefShape;
        static bool IsBlock(Declared declared) => declared.Shape.StartsWith(BlockPrefix, StringComparison.Ordinal);

        if (IsBlock(earlier) || IsBlock(later))
        {
            Declared other = IsBlock(earlier) ? later : earlier;

            return IsBlock(other)
                ? string.Equals(earlier.Shape, later.Shape, StringComparison.Ordinal)
                : other.IsFunction ? other.SharesFunctionNames : IsVariable(other);
        }

        if (earlier.Shape == TypedefShape)
        {
            // DXC は、同じ型の別名の再宣言を受け付ける。
            return later.Shape == TypedefShape
                ? earlier.SharesTypeNames || (earlier.AliasedType is { } first && later.AliasedType is { } second && first != second)
                : !later.IsFunction || later.SharesFunctionNames;
        }

        if (IsType(earlier) != IsType(later))
        {
            return earlier.SharesTypeNames && later.SharesTypeNames && later.Shape != TypedefShape;
        }

        if (earlier.DirectionlessShape is { } directionless && directionless == later.DirectionlessShape && DiffersOnlyInFirst(earlier.Shape, later.Shape) is { } onlyFirst)
        {
            return !onlyFirst || (earlier.SharesMangledName && later.SharesMangledName);
        }

        if (string.Equals(earlier.Shape, later.Shape, StringComparison.Ordinal))
        {
            // 仮引数の無い関数と変数は、どちらも形が空になる。GLSL の 1.10 では、関数と変数の名前の空間が分かれている。
            return !earlier.Shape.StartsWith(PrototypePrefix, StringComparison.Ordinal)
                   && (earlier.IsFunction == later.IsFunction || !earlier.IsGlsl || earlier.SharesFunctionNames);
        }

        return earlier.SharesFunctionNames && later.SharesFunctionNames
               && (IsVariable(earlier) && later.IsFunction || IsVariable(later) && earlier.IsFunction);
    }

    /// <summary>仮引数の <c>out</c> と <c>inout</c> だけが異なる 2 つの関数の、異なる位置。</summary>
    /// <returns>最初の仮引数だけが異なるか。どの仮引数も同じ場合は <see langword="null"/>。</returns>
    /// <remarks>DXC は、2 番目以降の仮引数の違いを宣言の重複として扱う。最初の仮引数だけが異なる場合は、出力する名前が重複するまで受け付ける。</remarks>
    private static bool? DiffersOnlyInFirst(string earlier, string later)
    {
        string[] left = [.. ParametersOf(earlier)];
        string[] right = [.. ParametersOf(later)];
        return left.SequenceEqual(right) || left.Length != right.Length ? null : left.Skip(1).SequenceEqual(right.Skip(1));

        static string[] ParametersOf(string shape) => (shape.StartsWith(PrototypePrefix, StringComparison.Ordinal) ? shape[PrototypePrefix.Length..] : shape).Split(',');
    }

    /// <summary>2 つの宣言が同時に存在する構成があるかを判定する。</summary>
    /// <remarks>
    /// 出現条件を特定できない場合は判定を見送る。両方の条件を満たすバリアントがあれば、宣言の有無はその木で確認する。
    /// バリアントから得た条件は有効にしなかったシンボルの否定を含まず、論理積だけでは別分岐の宣言を重複と誤認しうる。
    /// </remarks>
    private static bool Collides(
        ConditionMap condition,
        Declared earlier,
        Declared later,
        List<AnalyzedConfiguration> configurations)
    {
        // 後の宣言が for の初期化なら、前の宣言より優先されるだけで誤りではない (X3078)。
        if (later.IsLoopVariable || !SameName(earlier, later))
        {
            return false;
        }

        SymbolCondition both = earlier.Condition.And(later.Condition);

        if (both.IsUnknown || !condition.IsPossible(both))
        {
            return false;
        }

        bool expanded = false;

        foreach (AnalyzedConfiguration configuration in configurations)
        {
            if (!IsSatisfiedBy(both, configuration.EnabledSymbols))
            {
                continue;
            }

            if (configuration.DeclarationStarts.Contains(KeyOf(earlier.Location))
                && configuration.DeclarationStarts.Contains(KeyOf(later.Location)))
            {
                return true;
            }

            expanded = true;
        }

        return !expanded;
    }

    /// <summary>その構成で条件が成り立つかを判定する。</summary>
    /// <param name="condition">対象の条件。</param>
    /// <param name="enabledSymbols">有効にしたシンボル。ほかのシンボルは無いものとする。</param>
    /// <returns>成り立つなら <see langword="true"/>。</returns>
    private static bool IsSatisfiedBy(SymbolCondition condition, ImmutableArray<string> enabledSymbols)
    {
        SymbolCondition assignment = SymbolCondition.Always;

        foreach (string symbol in condition.EnumerateSymbols())
        {
            assignment = assignment.And(SymbolCondition.Symbol(symbol, enabledSymbols.Contains(symbol)));
        }

        return !condition.And(assignment).IsNever;
    }
}
