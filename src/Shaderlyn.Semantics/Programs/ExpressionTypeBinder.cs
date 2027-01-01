using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Glsl.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Semantics.Programs;

/// <summary>
/// コードブロック 1 つの中で、式の型を求める評価器を用意する。
/// </summary>
/// <remarks>
/// 宣言は関数ごとに一度集める。
/// 型解決を各ルールで組み立て直すと、参照する宣言の差や繰り返し走査が生じるため。
/// </remarks>
public sealed partial class ExpressionTypeBinder
{
    private readonly Dictionary<FunctionDeclarationSyntax, ExpressionTypeEvaluator> _byFunction = [];
    private readonly Dictionary<FunctionDeclarationSyntax, LocalScopes> _scopes = [];

    /// <summary>宣言が存在する条件 (<see cref="DeclarationCondition"/>)。宣言ごとに 1 度だけ求める。</summary>
    private readonly Dictionary<ShaderSyntaxNode, SymbolCondition> _declarationConditions = new(ReferenceEqualityComparer.Instance);

    /// <summary>返す型が割れている関数を条件で分けられるか (<see cref="SplitsByCondition"/>)。名前ごとに 1 度だけ求める。</summary>
    private readonly Dictionary<string, bool> _functionSplits = new(StringComparer.Ordinal);

    /// <summary>式の中に型が構成によって変わる名前があるか (<see cref="MayVary"/>)。式ごとに 1 度だけ求める。</summary>
    private readonly Dictionary<SyntaxNode, bool> _mayVary = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// 仮定の下の評価器 (<see cref="GetEvaluatorFor(SyntaxNode, SymbolCondition, ConditionMap)"/>)。囲む関数 (関数の外なら <see langword="null"/>) と仮定の文字列が鍵。
    /// </summary>
    /// <remarks>同じ関数の中の呼び出しは同じ仮定を立てることが多い。呼び出しのたびに作り直すと、Unreal の 5 ファイルで検査の時間が 7% ほど増えた (作り直さなければ 4% ほど)。</remarks>
    private readonly Dictionary<(FunctionDeclarationSyntax? Function, string Assumption), ExpressionTypeEvaluator> _byAssumption = [];
    private readonly ShaderCompilation _compilation;
    private readonly FrozenDictionary<string, ImmutableArray<FunctionSignature>> _functionSignatures;
    private readonly FrozenDictionary<string, FrozenDictionary<string, ResolvedTypeName>> _structFields;
    private readonly FrozenDictionary<string, FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>> _structFunctions;
    private readonly FrozenDictionary<string, ImmutableArray<TemplateFunctionCandidate>> _templateFunctions;

    /// <summary>enum の名前から、その型への対応 (HLSL 2021)。</summary>
    private readonly FrozenDictionary<string, EnumInfo> _enums;

    /// <summary>template の構造体の名前から、型引数の名前への対応 (HLSL 2021)。</summary>
    private readonly FrozenDictionary<string, ImmutableArray<string>> _templateStructs;

    /// <summary>この木で宣言された uniform。名前ごとに最初の宣言。</summary>
    private readonly FrozenDictionary<string, UniformSymbol> _ownUniforms;

    /// <summary>この木で、条件ごとに違う型で宣言された uniform と、その宣言。仮定が無ければ型は 1 つに決まらない。</summary>
    /// <remarks>
    /// 仮定の下では、その仮定で見える宣言から型を決める (<see cref="EnumerateAssumptions(ShaderSyntaxNode, ImmutableArray{ExpressionSyntax}, ConditionMap)"/>)。
    /// 局所変数の型が割れているときと同じ扱いである。
    /// </remarks>
    private readonly FrozenDictionary<string, ImmutableArray<UniformSymbol>> _ambiguousUniforms;

    /// <summary>
    /// 構造体の名前から、条件ごとに違う型 (配列の長さを含む) で宣言したフィールドと、その宣言への対応。
    /// </summary>
    /// <remarks>
    /// <see cref="_structFields"/> には載せない (型は不明)。仮定の下では、その仮定で見える宣言から型を決める
    /// (<see cref="EnumerateAssumptions(ShaderSyntaxNode, ImmutableArray{ExpressionSyntax}, ConditionMap)"/>)。
    /// 局所変数や uniform の型が割れているときと同じ扱いである。
    /// </remarks>
    private readonly FrozenDictionary<string, FrozenDictionary<string, ImmutableArray<StructFieldVariant>>> _varyingFields;

    /// <summary><see cref="_varyingFields"/> のフィールドの名前。受け手の型を求める前に、名前で絞る。</summary>
    private readonly FrozenSet<string> _varyingFieldNames;

    /// <summary>仮定ごとの、構造体のフィールドの型の表 (<see cref="StructFieldsUnder"/>)。仮定の文字列が鍵。</summary>
    private readonly Dictionary<string, FrozenDictionary<string, FrozenDictionary<string, ResolvedTypeName>>> _structFieldsByAssumption = new(StringComparer.Ordinal);

    /// <summary>構造体の名前から、フィールド名とその宣言子への対応。配列の長さを読むのに使う。</summary>
    private readonly FrozenDictionary<string, FrozenDictionary<string, VariableDeclaratorSyntax>> _structFieldDeclarators;
    private readonly FrozenDictionary<string, ImmutableArray<(VariableDeclarationSyntax Declaration, VariableDeclaratorSyntax Declarator)>> _globalNames;
    private readonly FrozenDictionary<string, ResolvedTypeName?> _fileVariables;

    /// <summary>
    /// 関数の外の uniform ではない変数 (<c>static</c>・<c>groupshared</c>) のうち、条件ごとに違う型で宣言したものと、その宣言。
    /// </summary>
    /// <remarks>
    /// <see cref="_fileVariables"/> では型が不明 (<see langword="null"/>) になる。仮定の下では、その仮定で見える宣言から型を決める
    /// (<see cref="_ambiguousUniforms"/> と同じ扱い)。
    /// </remarks>
    private readonly FrozenDictionary<string, ImmutableArray<(ResolvedTypeName Type, ShaderSyntaxNode Declaration)>> _ambiguousVariables;
    private readonly ExpressionTypeEvaluator _fileScope;
    private FrozenDictionary<string, ImmutableArray<FunctionSignature>>? _varyingFunctions;

    /// <summary>条件によって違う型を返す関数。</summary>
    /// <remarks>
    /// <para>
    /// 同じ名前・同じ引数の個数で、返す型だけが違う宣言があるということである。
    /// <c>#ifdef _A</c> で <c>float3 Sample()</c>、<c>#else</c> で <c>float4 Sample()</c> と書けば、
    /// 戻り値の型は構成によって変わる。
    /// 個数で絞るだけの <see cref="ExpressionTypeEvaluator"/> は、ここで候補が割れて型を不明にする。
    /// </para>
    /// <para>
    /// 名前を先に集めておく。ほとんどのシェーダーでは 1 つも無く、
    /// 無ければ仮定を立てる処理そのものを行わない。
    /// </para>
    /// </remarks>
    private FrozenDictionary<string, ImmutableArray<FunctionSignature>> VaryingFunctions
        => _varyingFunctions ??= CollectVaryingFunctions(_functionSignatures);

    /// <summary>型を求める対象の木。</summary>
    public AnalyzedProgram Program { get; }

    /// <summary>解析した言語の型システム (<see cref="ShaderCompilation.TypeSystem"/>)。この木の言語のバージョンのもの。</summary>
    public ShaderTypeSystem TypeSystem { get; }

    /// <summary>束縛器を生成する。</summary>
    /// <param name="compilation">対象シェーダーのセマンティックモデル。</param>
    /// <param name="program">対象のコードブロック。</param>
    public ExpressionTypeBinder(ShaderCompilation compilation, AnalyzedProgram program)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(program);

        _compilation = compilation;
        Program = program;
        TypeSystem = compilation.TypeSystem.ForTree(program.Tree);
        _ownUniforms = program.Uniforms
            .GroupBy(uniform => uniform.Name, StringComparer.Ordinal)
            .ToFrozenDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        _ambiguousUniforms = program.Uniforms
            .GroupBy(uniform => uniform.Name, StringComparer.Ordinal)
            .Where(group => group.Select(UniformType).Distinct().Skip(1).Any())
            .ToFrozenDictionary(group => group.Key, group => group.ToImmutableArray(), StringComparer.Ordinal);
        _functionSignatures = program.FunctionSignatures.ToFrozenDictionary(StringComparer.Ordinal);
        _structFields = CollectStructFields(program, out _structFieldDeclarators, out _varyingFields);
        _varyingFieldNames = _varyingFields.Values.SelectMany(fields => fields.Keys).ToFrozenSet(StringComparer.Ordinal);
        _structFunctions = CollectStructFunctions(program);
        _templateFunctions = CollectTemplateFunctions(program.Tree.Root.Declarations);
        _enums = CollectEnums(program.Tree.Root.Declarations, includesNested: program.Tree.Language is HlslLanguageOptions);
        _templateStructs = TemplateStructsOf(program.Tree.Root.Declarations)
            .GroupBy(t => t.Structure.Name, StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.First().Template.ParameterNames, StringComparer.Ordinal);
        _globalNames = CollectGlobalNames(program.Tree.Root.Declarations);
        _fileVariables = CollectFileVariables(_globalNames, program.Tree.Root.Declarations, out _ambiguousVariables);
        _dialects = program.Tree.Hlsl().Dialects;
        _fileScope = new ExpressionTypeEvaluator(
            identifier => LookupGlobal(identifier.Name), _functionSignatures, _structFields)
        {
            TypeSystem = TypeSystem,
            Dialects = _dialects,
            TypeAliases = program.Tree.Root.TypeAliases,
            StructFunctions = _structFunctions,
            TemplateFunctions = _templateFunctions,
            TemplateStructs = _templateStructs,
            Enums = _enums,
        };

        // 後の __decltype の式は、前の __decltype で宣言した変数を使用できるため、宣言の順に型を決める。
        foreach (TypeSyntax type in program.Tree.Root.OperandTypes)
        {
            if (type is { CanonicalName: null, Operand: { } operand } && GetEvaluatorFor(operand).Evaluate(operand) is { } name)
            {
                type.CanonicalName = name.StartsWith("literal ", StringComparison.Ordinal) ? name["literal ".Length..] : name;

                // 型を決める前に作成した、関数の中の変数の型を破棄する。
                _byFunction.Clear();
                _scopes.Clear();
                _resolvedNames.Clear();
            }
        }
    }

    /// <summary>型を引く対象の構造体を並べる。ふつうの構造体と、template の構造体 (HLSL 2021) である。</summary>
    /// <param name="program">対象のコードブロック。</param>
    /// <returns>構造体の宣言。</returns>
    /// <remarks>
    /// template の構造体は <see cref="AnalyzedProgram.Structs"/> に載せていない。
    /// フィールドの型が型引数で決まるので、構造体の形を数える検査 (初期化の要素の数など) には使えないためである。
    /// 型を引くときは、受け手の型引数で置き換えるか、分からない型にする (<see cref="ExpressionTypeEvaluator"/>)。
    /// </remarks>
    private static IEnumerable<StructDeclarationSyntax> AllStructs(AnalyzedProgram program)
        => program.Structs.Concat(TemplateStructsOf(program.Tree.Root.Declarations).Select(t => t.Structure));

    /// <summary>template の構造体を並べる。名前空間の中のものを含む。</summary>
    /// <param name="declarations">トップレベルの宣言。</param>
    /// <returns>template の宣言と、その構造体。</returns>
    internal static IEnumerable<(TemplateDeclarationSyntax Template, StructDeclarationSyntax Structure)> TemplateStructsOf(
        ImmutableArray<DeclarationSyntax> declarations)
    {
        foreach (DeclarationSyntax declaration in declarations)
        {
            switch (declaration)
            {
                case TemplateDeclarationSyntax { Declaration: StructDeclarationSyntax { Name.Length: > 0 } structure } template:
                    yield return (template, structure);
                    break;

                case NamespaceDeclarationSyntax ns:
                    foreach ((TemplateDeclarationSyntax, StructDeclarationSyntax) inner in TemplateStructsOf(ns.Members))
                    {
                        yield return inner;
                    }

                    break;

                default:
                    break;
            }
        }
    }

    /// <summary>構造体ごとにフィールドの型と宣言子を収集する。</summary>
    /// <remarks>
    /// 配列は要素型を記録する。同名の宣言が異なる型を持つ場合は、単一の型を採用せず構成別の解決に回す。
    /// </remarks>
    private static FrozenDictionary<string, FrozenDictionary<string, ResolvedTypeName>> CollectStructFields(
        AnalyzedProgram program,
        out FrozenDictionary<string, FrozenDictionary<string, VariableDeclaratorSyntax>> declarators,
        out FrozenDictionary<string, FrozenDictionary<string, ImmutableArray<StructFieldVariant>>> varyingFields)
    {
        Dictionary<string, FrozenDictionary<string, ResolvedTypeName>> byStruct = new(StringComparer.Ordinal);
        Dictionary<string, FrozenDictionary<string, VariableDeclaratorSyntax>> declaratorsByStruct = new(StringComparer.Ordinal);
        Dictionary<string, FrozenDictionary<string, ImmutableArray<StructFieldVariant>>> varyingByStruct = new(StringComparer.Ordinal);

        // 同じ名前の構造体を条件ごとに宣言していれば (構造体ごと定義ごとに複製した場合も)、どの宣言のフィールドも合わせる。
        // 最初の宣言だけを使うと、ほかの構成の宣言のフィールドの型を、最初の宣言の型と見ることになる。
        foreach (IGrouping<string, StructDeclarationSyntax> group in AllStructs(program)
                     .Where(d => d.Name.Length > 0)
                     .GroupBy(d => d.Name, StringComparer.Ordinal))
        {
            Dictionary<string, ResolvedTypeName> fields = new(StringComparer.Ordinal);
            Dictionary<string, VariableDeclaratorSyntax> fieldDeclarators = new(StringComparer.Ordinal);
            Dictionary<string, List<StructFieldVariant>> variants = new(StringComparer.Ordinal);
            HashSet<string> varying = new(StringComparer.Ordinal);

            foreach (DeclarationSyntax member in group.SelectMany(declaration => declaration.Members))
            {
                // 中に宣言した構造体とその変数 (struct A { struct B { … } b; };、GLSL のディスクリプターヒープの中の名前の無いブロック)。
                if (member is StructDeclarationSyntax nested)
                {
                    foreach (VariableDeclaratorSyntax field in nested.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>())
                    {
                        fields[field.Name] = new ResolvedTypeName(nested.Name, field.IsArray, null, field.ArrayDimensions);
                        fieldDeclarators[field.Name] = field;
                    }

                    continue;
                }

                if (member is not VariableDeclarationSyntax variable)
                {
                    continue;
                }

                foreach (VariableDeclaratorSyntax field in variable.Variables)
                {
                    ResolvedTypeName type = new(
                        variable.Type.Name,
                        field.IsArray,
                        GetTemplateArgument(variable.Type),
                        field.ArrayDimensions);

                    // 配列の長さも型の一部である。ResolvedTypeName は次元の数しか持たないので、長さは宣言子で比較する。
                    // 比較しないと、定義ごとに複製したフィールド (Unreal の SSDSignalCore.ush の FSSDSignalSample Array[SIGNAL_ARRAY_SIZE]) の
                    // 後のほうの長さを使い、別の構成の多重定義の仮引数の長さと違うと報告していた (CF0405)。
                    if (fields.TryGetValue(field.Name, out ResolvedTypeName earlier)
                        && (earlier != type || ArrayLength(fieldDeclarators[field.Name]) != ArrayLength(field)))
                    {
                        varying.Add(field.Name);
                    }

                    fields[field.Name] = type;
                    fieldDeclarators[field.Name] = field;

                    if (!variants.TryGetValue(field.Name, out List<StructFieldVariant>? list))
                    {
                        variants[field.Name] = list = [];
                    }

                    list.Add(new StructFieldVariant(type, field, variable));
                }
            }

            foreach (string name in varying)
            {
                fields.Remove(name);
                fieldDeclarators.Remove(name);
            }

            byStruct[group.Key] = fields.ToFrozenDictionary(StringComparer.Ordinal);
            declaratorsByStruct[group.Key] = fieldDeclarators.ToFrozenDictionary(StringComparer.Ordinal);

            if (varying.Count > 0)
            {
                varyingByStruct[group.Key] = varying.ToFrozenDictionary(name => name, name => variants[name].ToImmutableArray(), StringComparer.Ordinal);
            }
        }

        // 継承した基底 (struct D : B) のフィールドも、その構造体のフィールドとして引ける。自身のフィールドを優先する。
        InheritBaseFields(program, byStruct, declaratorsByStruct);

        declarators = declaratorsByStruct.ToFrozenDictionary(StringComparer.Ordinal);
        varyingFields = varyingByStruct.ToFrozenDictionary(StringComparer.Ordinal);
        return byStruct.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>配列の長さ。配列でないか、長さが分からなければ <see langword="null"/>。</summary>
    /// <param name="declarator">宣言子。</param>
    /// <returns>長さ。</returns>
    private static int? ArrayLength(VariableDeclaratorSyntax declarator)
        => declarator.IsArray && declarator.TryGetArrayLength(out int length) ? length : null;

    /// <summary>条件ごとに違う型で宣言したフィールドの、1 つの宣言 (<see cref="_varyingFields"/>)。</summary>
    /// <param name="Type">型。</param>
    /// <param name="Declarator">宣言子。配列の長さを読むのに使う。</param>
    /// <param name="Declaration">宣言。出現条件を引くのに使う。</param>
    private readonly record struct StructFieldVariant(ResolvedTypeName Type, VariableDeclaratorSyntax Declarator, VariableDeclarationSyntax Declaration);

    /// <summary>メンバーアクセスが、条件ごとに違う型で宣言したフィールドを参照していれば、その宣言を返す。</summary>
    /// <param name="access">メンバーアクセス。</param>
    /// <returns>フィールドの宣言。参照していないか、受け手の型が分からなければ <see langword="null"/>。</returns>
    private ImmutableArray<StructFieldVariant>? VaryingFieldOf(MemberAccessExpressionSyntax access)
        => access.DotToken.Kind == ShaderSyntaxKind.DotToken
           && _varyingFieldNames.Contains(access.Name)
           && GetEvaluatorFor(access).Evaluate(access.Target) is { } receiver
           && _varyingFields.TryGetValue(receiver, out FrozenDictionary<string, ImmutableArray<StructFieldVariant>>? fields)
           && fields.TryGetValue(access.Name, out ImmutableArray<StructFieldVariant> variants)
            ? variants
            : null;

    /// <summary>仮定の下で、条件ごとに違う型で宣言したフィールドの型を決めた、構造体のフィールドの表を返す。</summary>
    /// <param name="assumption">成り立っているとする条件。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <returns>表。仮定の下で見える宣言の型 (配列の長さを含む) が 1 つに決まるフィールドだけを足す。</returns>
    private FrozenDictionary<string, FrozenDictionary<string, ResolvedTypeName>> StructFieldsUnder(SymbolCondition assumption, ConditionMap conditions)
    {
        string key = assumption.ToString();

        if (_structFieldsByAssumption.TryGetValue(key, out FrozenDictionary<string, FrozenDictionary<string, ResolvedTypeName>>? cached))
        {
            return cached;
        }

        Dictionary<string, FrozenDictionary<string, ResolvedTypeName>> byStruct = new(_structFields, StringComparer.Ordinal);

        foreach ((string structName, FrozenDictionary<string, ImmutableArray<StructFieldVariant>> fields) in _varyingFields)
        {
            Dictionary<string, ResolvedTypeName> resolved = _structFields.TryGetValue(structName, out FrozenDictionary<string, ResolvedTypeName>? known)
                ? new(known, StringComparer.Ordinal)
                : new(StringComparer.Ordinal);

            foreach ((string fieldName, ImmutableArray<StructFieldVariant> variants) in fields)
            {
                StructFieldVariant[] visible =
                [
                    .. variants.Where(v => DeclarationCondition(conditions, v.Declaration) is { IsUnknown: false } declared
                                           && conditions.IsPossible(assumption.And(declared))),
                ];

                if (visible.Length > 0
                    && visible.All(v => v.Type == visible[0].Type && ArrayLength(v.Declarator) == ArrayLength(visible[0].Declarator)))
                {
                    resolved[fieldName] = visible[0].Type;
                }
            }

            byStruct[structName] = resolved.ToFrozenDictionary(StringComparer.Ordinal);
        }

        return _structFieldsByAssumption[key] = byStruct.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>
    /// 構造体のメソッドと、多重定義した演算子を集める (HLSL 2021)。
    /// </summary>
    /// <param name="program">対象のコードブロック。</param>
    /// <returns>構造体の名前から、関数の名前 (<c>Get</c> / <c>operator+</c>) とその宣言への対応。</returns>
    /// <remarks>
    /// <para>
    /// template のメソッド (<c>template&lt;typename U&gt; U As()</c>) も、中の関数の宣言として載せる。
    /// 戻り値の型を求める側が、親が <see cref="TemplateDeclarationSyntax"/> であることを見て型を主張しない。
    /// </para>
    /// <para>
    /// 継承した基底 (<c>struct D : B</c>) の関数も載せる。派生で同じ名前を宣言していれば、基底の同じ名前の関数は隠れる。
    /// </para>
    /// </remarks>
    private static FrozenDictionary<string, FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>> CollectStructFunctions(
        AnalyzedProgram program)
    {
        Dictionary<string, Dictionary<string, ImmutableArray<FunctionDeclarationSyntax>>> byStruct = new(StringComparer.Ordinal);
        Dictionary<string, string> bases = new(StringComparer.Ordinal);

        foreach (StructDeclarationSyntax declaration in AllStructs(program))
        {
            if (declaration.Name.Length == 0 || byStruct.ContainsKey(declaration.Name))
            {
                continue;
            }

            Dictionary<string, List<FunctionDeclarationSyntax>> functions = new(StringComparer.Ordinal);

            foreach (DeclarationSyntax member in declaration.Members)
            {
                FunctionDeclarationSyntax? function = member switch
                {
                    FunctionDeclarationSyntax own => own,
                    TemplateDeclarationSyntax { Declaration: FunctionDeclarationSyntax generic } => generic,
                    _ => null,
                };

                if (function is null || function.NameToken.IsMissing)
                {
                    continue;
                }

                if (!functions.TryGetValue(function.Name, out List<FunctionDeclarationSyntax>? overloads))
                {
                    overloads = [];
                    functions[function.Name] = overloads;
                }

                overloads.Add(function);
            }

            byStruct[declaration.Name] = functions.ToDictionary(
                p => p.Key, p => (ImmutableArray<FunctionDeclarationSyntax>)[.. p.Value], StringComparer.Ordinal);

            // 型引数を付けた基底 (Box<T>) の関数の型は、その型引数で決まる。型を引けないので継がない。
            if (declaration.BaseTypeName is { } baseName && declaration.BaseType?.OpenAngle is null)
            {
                bases[declaration.Name] = baseName;
            }
        }

        Dictionary<string, FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>> result = new(StringComparer.Ordinal);

        foreach ((string name, Dictionary<string, ImmutableArray<FunctionDeclarationSyntax>> own) in byStruct)
        {
            Dictionary<string, ImmutableArray<FunctionDeclarationSyntax>> merged = new(own, StringComparer.Ordinal);
            string current = name;

            // 継承の深さは 8 までたどる。循環した継承 (誤ったコード) で止まらなくならないようにする。
            for (int depth = 0; depth < 8 && bases.TryGetValue(current, out string? baseName); depth++)
            {
                if (!byStruct.TryGetValue(baseName, out Dictionary<string, ImmutableArray<FunctionDeclarationSyntax>>? inherited))
                {
                    break;
                }

                foreach ((string function, ImmutableArray<FunctionDeclarationSyntax> overloads) in inherited)
                {
                    merged.TryAdd(function, overloads);
                }

                current = baseName;
            }

            if (merged.Count > 0)
            {
                result[name] = merged.ToFrozenDictionary(StringComparer.Ordinal);
            }
        }

        return result.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>enum を集める。名前空間の中のものを含む。同じ名前の enum が複数あれば載せない。</summary>
    /// <param name="declarations">トップレベルの宣言。</param>
    /// <param name="includesNested">構造体の中の enum も集めるか。</param>
    /// <returns>enum の名前から、その型への対応。</returns>
    private static FrozenDictionary<string, EnumInfo> CollectEnums(ImmutableArray<DeclarationSyntax> declarations, bool includesNested)
    {
        Dictionary<string, EnumInfo?> enums = new(StringComparer.Ordinal);

        void Collect(ImmutableArray<DeclarationSyntax> scope, string? owner)
        {
            foreach (DeclarationSyntax declaration in scope)
            {
                switch (declaration)
                {
                    case EnumDeclarationSyntax { Name.Length: > 0 } enumeration:
                        EnumInfo info = new(
                            enumeration.Name,
                            enumeration.IsScoped,
                            enumeration.Members.Select(m => m.Name).ToFrozenSet(StringComparer.Ordinal),
                            enumeration.BaseTypeTokens.LastOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken)?.Text)
                        {
                            MembersNeedQualification = enumeration.MembersNeedQualification,
                            Owner = owner,
                        };

                        // 同じ名前の enum が 2 つあれば (名前空間が違うなど)、どちらか決められない。
                        enums[enumeration.Name] = enums.TryGetValue(enumeration.Name, out EnumInfo? seen)
                                                  && (seen is null || !seen.Members.SetEquals(info.Members) || seen.IsScoped != info.IsScoped)
                            ? null
                            : info;
                        break;

                    case NamespaceDeclarationSyntax ns:
                        Collect(ns.Members, owner: null);
                        break;

                    case StructDeclarationSyntax structure when includesNested:
                        Collect(structure.Members, structure.Name);
                        break;

                    default:
                        break;
                }
            }
        }

        Collect(declarations, owner: null);

        return enums
            .Where(p => p.Value is not null)
            .ToFrozenDictionary(p => p.Key, p => p.Value!, StringComparer.Ordinal);
    }

    /// <summary>型名が enum ならその型を引く (HLSL 2021)。</summary>
    /// <param name="typeName">型名。</param>
    /// <param name="info">enum の型。</param>
    /// <returns>enum なら <see langword="true"/>。</returns>
    internal bool TryGetEnum(string typeName, [NotNullWhen(true)] out EnumInfo? info)
        => _enums.TryGetValue(typeName, out info);

    /// <summary>型名が、このコードブロックで見える構造体 (template の構造体を含む) の名前かを調べる。</summary>
    /// <returns>構造体なら <see langword="true"/>。</returns>
    internal bool IsStructType(string typeName) => _structFields.ContainsKey(typeName);

    /// <summary>型名が template の構造体 (HLSL 2021) の名前かを調べる。</summary>
    /// <returns>template の構造体なら <see langword="true"/>。型引数が違えば別の型だが、名前だけでは区別できない。</returns>
    internal bool IsTemplateStruct(string typeName) => _templateStructs.ContainsKey(typeName);

    /// <summary>構造体が、もう一方の構造体から (継承をたどって) 派生しているかを調べる (HLSL 2021)。</summary>
    /// <param name="derived">派生しているかを調べる構造体。</param>
    /// <param name="baseName">基底の構造体。</param>
    /// <returns>
    /// 派生していれば <see langword="true"/>、していなければ <see langword="false"/>。
    /// 継承の途中に引けない基底や型引数を付けた基底があれば <see langword="null"/>。
    /// </returns>
    internal bool? IsDerivedFrom(string derived, string baseName)
    {
        _structBases ??= AllStructs(Program)
            .Where(s => s.Name.Length > 0)
            .GroupBy(s => s.Name, StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.First().BaseType, StringComparer.Ordinal);

        string current = derived;

        // 継承の深さは 8 までたどる。循環した継承 (誤ったコード) で止まらなくならないようにする。
        for (int depth = 0; depth < 8; depth++)
        {
            if (!_structBases.TryGetValue(current, out TypeSyntax? baseType))
            {
                return null;
            }

            if (baseType is null)
            {
                return false;
            }

            if (baseType.OpenAngle is not null)
            {
                return null;
            }

            if (baseType.NameToken.Text == baseName)
            {
                return true;
            }

            current = baseType.NameToken.Text;
        }

        return null;
    }

    /// <summary>木をコンパイルするコンパイラと HLSL のバージョン。</summary>
    private readonly ImmutableArray<HlslDialect> _dialects;

    /// <summary>構造体の名前から、継承する基底の型への対応。継承していなければ <see langword="null"/>。</summary>
    private FrozenDictionary<string, TypeSyntax?>? _structBases;

    /// <summary>構造体のメソッドか演算子を引く (HLSL 2021)。</summary>
    /// <param name="structName">構造体の名前。</param>
    /// <param name="functionName">関数の名前 (<c>Get</c> / <c>operator+</c>)。</param>
    /// <param name="overloads">同じ名前の宣言。継承した基底のものを含む。</param>
    /// <returns>見つかれば <see langword="true"/>。</returns>
    internal bool TryGetStructFunctions(
        string structName,
        string functionName,
        out ImmutableArray<FunctionDeclarationSyntax> overloads)
    {
        overloads = default;
        return _structFunctions.TryGetValue(structName, out FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>? functions)
               && functions.TryGetValue(functionName, out overloads);
    }

    /// <summary>template の関数と、それと同じ名前の関数の、戻り値の型の決まり方を集める (HLSL 2021)。</summary>
    /// <param name="declarations">トップレベルの宣言。</param>
    /// <returns>template の関数の名前から、その名前を持つ関数すべての戻り値の決まり方への対応。</returns>
    /// <remarks>
    /// 戻り値の型が型引数を含む形 (<c>vector&lt;T, 3&gt;</c>) なら決められない (<see langword="null"/>)。
    /// 名前空間の中の関数もトップレベルと同じに扱う (<see cref="UniformCollector"/> と揃える)。
    /// </remarks>
    private static FrozenDictionary<string, ImmutableArray<TemplateFunctionCandidate>> CollectTemplateFunctions(
        ImmutableArray<DeclarationSyntax> declarations)
    {
        Dictionary<string, List<TemplateFunctionCandidate>> byName = new(StringComparer.Ordinal);
        HashSet<string> templates = new(StringComparer.Ordinal);

        void Collect(ImmutableArray<DeclarationSyntax> scope)
        {
            foreach (DeclarationSyntax declaration in scope)
            {
                switch (declaration)
                {
                    case TemplateDeclarationSyntax { Declaration: FunctionDeclarationSyntax function } template:
                        templates.Add(function.Name);

                        // 明示的な特殊化 (template<>) は、元の template がその型で推論されたときに選ばれる。
                        // 戻り値の型は元の template から決まるので、候補には足さない。
                        if (!template.ParameterNames.IsEmpty)
                        {
                            Add(function, template.ParameterNames);
                        }

                        break;

                    case FunctionDeclarationSyntax { IsMethodDefinition: false } function:
                        Add(function, []);
                        break;

                    case NamespaceDeclarationSyntax ns:
                        Collect(ns.Members);
                        break;

                    default:
                        break;
                }
            }
        }

        void Add(FunctionDeclarationSyntax function, ImmutableArray<string> parameters)
        {
            TypeSyntax type = function.ReturnType;
            bool dependsOnParameters = type.TemplateArguments.Any(t => parameters.Contains(t.Text));
            string? returnType = dependsOnParameters || !type.ArrayRanks.IsEmpty ? null : type.Name;

            if (!byName.TryGetValue(function.Name, out List<TemplateFunctionCandidate>? candidates))
            {
                candidates = [];
                byName[function.Name] = candidates;
            }

            candidates.Add(new TemplateFunctionCandidate(function, parameters, returnType));
        }

        Collect(declarations);

        return byName
            .Where(p => templates.Contains(p.Key))
            .ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutableArray(), StringComparer.Ordinal);
    }

    /// <summary>template の関数の名前から、同じ名前の関数すべての候補を引く (HLSL 2021)。</summary>
    /// <param name="name">関数の名前。</param>
    /// <param name="candidates">同じ名前の関数 (template でないものを含む)。</param>
    /// <returns>その名前の template の関数があれば <see langword="true"/>。</returns>
    internal bool TryGetTemplateFunctions(string name, out ImmutableArray<TemplateFunctionCandidate> candidates)
        => _templateFunctions.TryGetValue(name, out candidates);

    /// <summary>継承した基底のフィールドを、構造体のフィールドの表へ足す。</summary>
    /// <param name="program">対象のコードブロック。</param>
    /// <param name="fields">構造体の名前から、フィールドの型への対応。書き足す。</param>
    /// <param name="declarators">構造体の名前から、フィールドの宣言子への対応。書き足す。</param>
    /// <remarks>継承の深さは 8 までたどる。循環した継承 (誤ったコード) で止まらなくならないようにする。</remarks>
    private static void InheritBaseFields(
        AnalyzedProgram program,
        Dictionary<string, FrozenDictionary<string, ResolvedTypeName>> fields,
        Dictionary<string, FrozenDictionary<string, VariableDeclaratorSyntax>> declarators)
    {
        Dictionary<string, string> bases = new(StringComparer.Ordinal);

        foreach (StructDeclarationSyntax declaration in AllStructs(program))
        {
            // 型引数を付けた基底 (Box<T>) のフィールドの型は、その型引数で決まる。型を引けないので継がない。
            if (declaration.BaseTypeName is { } baseName && declaration.BaseType?.OpenAngle is null && declaration.Name.Length > 0)
            {
                bases.TryAdd(declaration.Name, baseName);
            }
        }

        foreach (string derived in bases.Keys)
        {
            if (!fields.TryGetValue(derived, out FrozenDictionary<string, ResolvedTypeName>? own))
            {
                continue;
            }

            Dictionary<string, ResolvedTypeName> merged = new(own, StringComparer.Ordinal);
            Dictionary<string, VariableDeclaratorSyntax> mergedDeclarators = new(declarators[derived], StringComparer.Ordinal);
            string current = derived;

            for (int depth = 0; depth < 8 && bases.TryGetValue(current, out string? baseName); depth++)
            {
                if (!fields.TryGetValue(baseName, out FrozenDictionary<string, ResolvedTypeName>? inherited))
                {
                    break;
                }

                foreach ((string name, ResolvedTypeName type) in inherited)
                {
                    merged.TryAdd(name, type);
                }

                foreach ((string name, VariableDeclaratorSyntax declarator) in declarators[baseName])
                {
                    mergedDeclarators.TryAdd(name, declarator);
                }

                current = baseName;
            }

            fields[derived] = merged.ToFrozenDictionary(StringComparer.Ordinal);
            declarators[derived] = mergedDeclarators.ToFrozenDictionary(StringComparer.Ordinal);
        }
    }

    /// <summary>構造体のフィールドの宣言子を引く。</summary>
    /// <param name="structType">構造体の名前。</param>
    /// <param name="fieldName">フィールドの名前。</param>
    /// <param name="declarator">フィールドの宣言子。</param>
    /// <param name="elementType">フィールドの型 (配列なら要素の型)。</param>
    /// <returns>見つかれば <see langword="true"/>。</returns>
    public bool TryGetStructField(
        string structType,
        string fieldName,
        [NotNullWhen(true)] out VariableDeclaratorSyntax? declarator,
        [NotNullWhen(true)] out string? elementType)
    {
        declarator = null;
        elementType = null;

        // template の構造体のフィールドの型は、型引数で決まる。
        if (_templateStructs.ContainsKey(structType)
            || !_structFieldDeclarators.TryGetValue(structType, out FrozenDictionary<string, VariableDeclaratorSyntax>? fields)
            || !fields.TryGetValue(fieldName, out declarator))
        {
            return false;
        }

        elementType = _structFields[structType][fieldName].TypeName;
        return true;
    }

    /// <summary>仮定の下で、構造体のフィールドの宣言子を引く。</summary>
    /// <param name="structType">構造体の名前。</param>
    /// <param name="fieldName">フィールドの名前。</param>
    /// <param name="assumption">成り立っているとする条件 (<see cref="EnumerateAssumptions(ShaderSyntaxNode, ImmutableArray{ExpressionSyntax}, ConditionMap)"/>)。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="declarator">フィールドの宣言子。</param>
    /// <param name="elementType">フィールドの型 (配列なら要素の型)。</param>
    /// <returns>見つかれば <see langword="true"/>。</returns>
    /// <remarks>
    /// 条件ごとに違う型 (配列の長さを含む) で宣言したフィールドは、仮定の下で見える宣言が 1 つの形に決まれば、その宣言子を返す。
    /// </remarks>
    internal bool TryGetStructField(
        string structType,
        string fieldName,
        SymbolCondition assumption,
        ConditionMap conditions,
        [NotNullWhen(true)] out VariableDeclaratorSyntax? declarator,
        [NotNullWhen(true)] out string? elementType)
    {
        ArgumentNullException.ThrowIfNull(conditions);

        if (TryGetStructField(structType, fieldName, out declarator, out elementType))
        {
            return true;
        }

        if (assumption.IsUnknown
            || _templateStructs.ContainsKey(structType)
            || !_varyingFields.TryGetValue(structType, out FrozenDictionary<string, ImmutableArray<StructFieldVariant>>? fields)
            || !fields.TryGetValue(fieldName, out ImmutableArray<StructFieldVariant> variants))
        {
            return false;
        }

        StructFieldVariant[] visible =
        [
            .. variants.Where(v => DeclarationCondition(conditions, v.Declaration) is { IsUnknown: false } declared
                                   && conditions.IsPossible(assumption.And(declared))),
        ];

        if (visible.Length == 0
            || !visible.All(v => v.Type == visible[0].Type && ArrayLength(v.Declarator) == ArrayLength(visible[0].Declarator)))
        {
            return false;
        }

        declarator = visible[0].Declarator;
        elementType = visible[0].Type.TypeName;
        return true;
    }

    /// <summary>式の型を、型が確定する構成ごとに返す。</summary>
    /// <returns>構成と型の組。型が不明な構成は含まない。</returns>
    /// <remarks>
    /// 返す条件には木の構成を含めない。診断では <see cref="ShaderCompilation.GetTreeConfiguration"/> と結合する。
    /// </remarks>
    public ImmutableArray<ConditionalType> GetTypesByConfiguration(ExpressionSyntax expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        ConditionMap conditions = _compilation.GetConditionMap();
        ImmutableArray<SymbolCondition> assumptions = EnumerateAssumptions(expression, expression, conditions);

        if (assumptions.IsEmpty)
        {
            return GetEvaluatorFor(expression).Evaluate(expression) is { } type
                ? [new ConditionalType(conditions.GetCondition(expression), type)]
                : [];
        }

        ImmutableArray<ConditionalType>.Builder types = ImmutableArray.CreateBuilder<ConditionalType>(assumptions.Length);

        foreach (SymbolCondition assumption in assumptions)
        {
            if (GetEvaluatorFor(expression, assumption, conditions).Evaluate(expression) is { } type)
            {
                types.Add(new ConditionalType(assumption, type));
            }
        }

        return types.ToImmutable();
    }

    /// <summary>ノードを囲む関数に対応する評価器を返す。</summary>
    /// <returns>評価器。関数の外にあるノードには、局所的な宣言を持たない評価器を返す。</returns>
    public ExpressionTypeEvaluator GetEvaluatorFor(SyntaxNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is not { } function)
        {
            return _fileScope;
        }

        if (!_byFunction.TryGetValue(function, out ExpressionTypeEvaluator? evaluator))
        {
            LocalScopes scopes = GetScopes(function);
            FrozenSet<string> unknown = UnknownNamesIn(function);
            Func<string, ResolvedTypeName?> outside = OutsideFunction(OwnerOf(function), LookupGlobal);

            evaluator = _byFunction[function] = new ExpressionTypeEvaluator(
                identifier => Hide(Resolve(scopes, identifier, static candidates => candidates, outside), unknown),
                _functionSignatures,
                _structFields)
            {
                TypeSystem = TypeSystem,
                Dialects = _dialects,
                TypeAliases = Program.Tree.Root.TypeAliases,
                StructFunctions = _structFunctions,
                TemplateFunctions = _templateFunctions,
                TemplateStructs = _templateStructs,
                Enums = _enums,
                UnknownTypeNames = unknown,
                ThisType = OwnerOf(function),
            };
        }

        return evaluator;
    }

    /// <summary>関数の中に宣言が存在しない名前の型を取得する関数を返す。HLSL と Slang のメソッドの中では、構造体のフィールドを優先する。</summary>
    /// <param name="owner">メソッドを持つ構造体の名前。</param>
    /// <param name="global">関数の外の名前の型を取得する関数。</param>
    private Func<string, ResolvedTypeName?> OutsideFunction(string? owner, Func<string, ResolvedTypeName?> global)
    {
        if (owner is null || TypeSystem is not (HlslTypeSystem or SlangTypeSystem))
        {
            return global;
        }

        FrozenDictionary<string, ResolvedTypeName>? fields = _structFields.GetValueOrDefault(owner);
        FrozenDictionary<string, ImmutableArray<StructFieldVariant>>? varying = _varyingFields.GetValueOrDefault(owner);

        return name => fields is not null && fields.TryGetValue(name, out ResolvedTypeName field)
            ? field
            : varying is not null && varying.ContainsKey(name) ? null
            // Slang の property と、extension か関連型のメンバーは構文木に含まれないため、型を決めない。
            : TypeSystem is SlangTypeSystem && Unanalyzed.Contains(name) ? null
            : global(name);
    }

    private FrozenSet<string> Unanalyzed => _unanalyzed ??= Program.Tree.UnanalyzedIdentifiers.Select(t => t.Text).ToFrozenSet(StringComparer.Ordinal);

    private FrozenSet<string>? _unanalyzed;

    /// <summary>名前だけの呼び出しが、囲む構造体のメソッドの呼び出し (<c>this.</c> を省いた形) かを判定する (HLSL 2021)。</summary>
    /// <param name="invocation">呼び出し。</param>
    /// <param name="name">呼ぶ名前。</param>
    /// <returns>囲むメソッドの構造体に、その名前のメソッドがあれば <see langword="true"/>。</returns>
    /// <remarks>
    /// <c>float3 GetTransmittanceColor() { return exp(-GetExtinction()); }</c> の <c>GetExtinction</c> は、
    /// 同じ構造体のメソッドである。大域の同じ名前の関数 (引数の個数が違う) と照らすと、正しい呼び出しを誤りと言うことになる。
    /// </remarks>
    internal bool IsEnclosingStructFunction(InvocationExpressionSyntax invocation, string name)
        => invocation.Target is not IdentifierExpressionSyntax { IsGloballyQualified: true }
           && EnclosingStructOf(invocation) is { } owner && TryGetStructFunctions(owner, name, out _);

    /// <summary>呼び出しを囲むメソッドの構造体の名前。メソッドの中でなければ <see langword="null"/>。</summary>
    internal static string? EnclosingStructOf(InvocationExpressionSyntax invocation)
        => invocation.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function ? OwnerOf(function) : null;

    /// <summary>名前だけの呼び出しが、同じ名前の大域の関数ではないものを呼んでいるかを判定する。</summary>
    /// <param name="invocation">呼び出し。</param>
    /// <param name="name">呼ぶ名前。</param>
    /// <returns>
    /// 囲む構造体のメソッド (<see cref="IsEnclosingStructFunction"/>) か、関数の中の変数や仮引数
    /// (template の関数に渡した関数オブジェクト) を呼んでいれば <see langword="true"/>。決められないときも <see langword="true"/>。
    /// </returns>
    /// <remarks>
    /// Unreal Engine の NaniteRasterizer.ush は、仮引数 <c>FWritePixel WritePixel</c> を <c>WritePixel(...)</c> と呼ぶ。
    /// 大域の同じ名前の関数と照らすと、正しい呼び出しを誤りと言うことになる (CF0401 / CF0402)。
    /// </remarks>
    internal bool CallsNonGlobalFunction(InvocationExpressionSyntax invocation, string name)
        => IsEnclosingStructFunction(invocation, name)
           || (invocation.Target is IdentifierExpressionSyntax target
               && ResolveName(target).Kind is DeclaredNameKind.Local or DeclaredNameKind.Undecidable);

    /// <summary>メソッドを持つ構造体の名前を求める (<c>this</c> の型)。</summary>
    /// <returns>構造体の中のメソッドか、構造体の外で定義したメソッドならその構造体の名前。それ以外は <see langword="null"/>。</returns>
    private static string? OwnerOf(FunctionDeclarationSyntax function)
    {
        if (function.OwnerName is { } owner)
        {
            return owner;
        }

        // Slang の、数値の型の extension のメソッド。
        if (function.Parent is IncompleteDeclarationSyntax { Tokens: [_, { Kind: ShaderSyntaxKind.IdentifierToken } extended, { Kind: ShaderSyntaxKind.OpenBraceToken or ShaderSyntaxKind.ColonToken }, ..] })
        {
            return extended.Text;
        }

        return function.FirstAncestorOrDefault<StructDeclarationSyntax>() is { Name.Length: > 0 } structure
            ? structure.Name
            : null;
    }

    /// <summary>Slang の、名前空間ごとに宣言の種類 (型・関数・変数など) が違う名前。</summary>
    /// <remarks>slangc は、<c>using namespace</c> で取り込んだ宣言から、使用する位置に合う種類のものを選ぶ。名前だけでは、どの宣言を指すか決まらない。</remarks>
    internal FrozenSet<string> NamesOfSeveralKinds => _namesOfSeveralKinds ??= FindNamesOfSeveralKinds();

    private FrozenSet<string>? _namesOfSeveralKinds;

    private FrozenSet<string> FindNamesOfSeveralKinds()
    {
        if (TypeSystem is not SlangTypeSystem)
        {
            return FrozenSet<string>.Empty;
        }

        NamespaceDeclarationSyntax[] namespaces = [.. Program.Tree.Root.DescendantNodesAndSelf().OfType<NamespaceDeclarationSyntax>()];

        if (namespaces.Length == 0)
        {
            return FrozenSet<string>.Empty;
        }

        Dictionary<string, int> kinds = new(StringComparer.Ordinal);
        HashSet<string> several = new(StringComparer.Ordinal);

        foreach ((string? name, int kind) in Program.Tree.Root.Declarations.Concat(namespaces.SelectMany(n => n.Members)).SelectMany(KindsOf))
        {
            if (!string.IsNullOrEmpty(name) && !kinds.TryAdd(name, kind) && kinds[name] != kind)
            {
                several.Add(name);
            }
        }

        return several.ToFrozenSet(StringComparer.Ordinal);

        static IEnumerable<(string? Name, int Kind)> KindsOf(DeclarationSyntax declaration) => declaration switch
        {
            FunctionDeclarationSyntax { OwnerName: null } function => [(function.Name, 0)],
            VariableDeclarationSyntax variables => variables.Variables.Select(v => ((string?)v.Name, 1)),
            StructDeclarationSyntax structure => [(structure.Name, structure.GenericParameterTokens.IsDefaultOrEmpty ? 2 : 3)],
            EnumDeclarationSyntax enumeration => [(enumeration.NameToken?.Text, 4)],
            NamespaceDeclarationSyntax inner => [(inner.Name, 5)],
            TypedefDeclarationSyntax typedef => [(typedef.Tokens.LastOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken)?.Text, 6)],
            IncompleteDeclarationSyntax { Tokens: [{ Text: "typealias" }, { } alias, ..] } => [(alias.Text, 6)],
            _ => [],
        };
    }

    /// <summary>関数の中で、指す型が決まらない名前。</summary>
    private FrozenSet<string> UnknownNamesIn(FunctionDeclarationSyntax function)
        => TemplateParametersOf(function) is { Count: > 0 } parameters
            ? NamesOfSeveralKinds.Count == 0 ? parameters : parameters.Union(NamesOfSeveralKinds).ToFrozenSet(StringComparer.Ordinal)
            : NamesOfSeveralKinds;

    /// <summary>関数を囲む <c>template</c> の型引数の名前を集める。</summary>
    /// <returns>型引数の名前。template の中でなければ空。</returns>
    /// <remarks>関数そのものの template と、関数を持つ構造体の template の両方を見る。</remarks>
    private FrozenSet<string> TemplateParametersOf(FunctionDeclarationSyntax function)
    {
        string[] names =
        [
            .. function.Ancestors().OfType<TemplateDeclarationSyntax>().SelectMany(t => t.ParameterNames),
            // Slang の仮引数は、同じ名前の構造体か型の別名と取り違える場合だけ、不明な型にする。
            .. GenericNames(function.GenericParameterTokens)
                .Concat(function.Ancestors().OfType<StructDeclarationSyntax>().SelectMany(s => GenericNames(s.GenericParameterTokens)))
                .Where(n => _structFields.ContainsKey(n) || Program.Tree.Root.TypeAliases.ContainsKey(n)),
        ];
        return names.Length == 0 ? FrozenSet<string>.Empty : names.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>Slang のジェネリックの仮引数の名前。</summary>
    private static IEnumerable<string> GenericNames(ImmutableArray<ShaderSyntaxToken> tokens)
        => tokens.Where((t, i) => i > 0 && t.Kind == ShaderSyntaxKind.IdentifierToken
            && (tokens[i - 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken || tokens[i - 1].Text is "each" or "let")).Select(t => t.Text);

    /// <summary>型引数を含む型を、分からない型にする。</summary>
    /// <param name="type">宣言から引いた型。</param>
    /// <param name="unknown">型引数の名前。</param>
    /// <returns>型引数を含まなければ <paramref name="type"/>。含めば <see langword="null"/>。</returns>
    private static ResolvedTypeName? Hide(ResolvedTypeName? type, FrozenSet<string> unknown)
        => type is { } known
           && unknown.Count > 0
           && (unknown.Contains(known.TypeName) || (known.TemplateArgument is { } argument && unknown.Contains(argument)))
            ? null
            : type;

    /// <summary>識別子が指す宣言の型を引く。</summary>
    /// <param name="scopes">識別子を囲む関数の範囲。</param>
    /// <param name="identifier">使っている識別子。</param>
    /// <param name="narrow">見える宣言を、その構成で見えるものに絞る。絞らないなら素通しにする。</param>
    /// <param name="global">関数の外の名前の型を引く。省略すると、型が割れている uniform を不明にする (<see cref="LookupGlobal"/>)。</param>
    /// <returns>型。見つからない、型が割れている、または判断できない場合は <see langword="null"/>。</returns>
    /// <remarks>関数の中に宣言が無ければ関数の外を引く。関数の中に位置を決められない宣言があれば、外は引かない。外にある同じ名前の宣言で型を決めると、別の変数の型で判定することになる。</remarks>
    private ResolvedTypeName? Resolve(
        LocalScopes scopes,
        IdentifierExpressionSyntax identifier,
        Func<ImmutableArray<LocalDeclaration>, ImmutableArray<LocalDeclaration>> narrow,
        Func<string, ResolvedTypeName?>? global = null)
    {
        if (scopes.Lookup(identifier) is not { } candidates)
        {
            return null;
        }

        if (candidates.IsEmpty)
        {
            return (global ?? LookupGlobal)(identifier.Name);
        }

        ImmutableArray<LocalDeclaration> visible = narrow(candidates);

        if (visible.IsEmpty)
        {
            return null;
        }

        ResolvedTypeName type = visible[0].Type;

        for (int i = 1; i < visible.Length; i++)
        {
            if (visible[i].Type != type)
            {
                return null;
            }
        }

        // Slang の型を書かない let / var は、初期値の式の型になる。
        // WGSL の let / var / const / override も同じ (const 以外は、抽象的な数を具体的な型にする)。
        if (TypeSystem is SlangTypeSystem && type.TypeName is "let" or "var")
        {
            return InferImplicitType(visible);
        }

        if (TypeSystem is WgslTypeSystem wgsl && WgslTypeSystem.IsDeclarationKeyword(type.TypeName))
        {
            return InferImplicitType(visible) is { } inferred
                ? inferred with { TypeName = wgsl.Concretize(type.TypeName, inferred.TypeName) }
                : null;
        }

        return type;
    }

    /// <summary>型を書かずに宣言した変数 (Slang の let / var) の宣言をたどっている途中のもの。自分を参照する初期値で回り続けないため。</summary>
    [ThreadStatic]
    private static HashSet<ShaderSyntaxNode>? _inferring;

    /// <summary>型を書かずに宣言した変数 (Slang の <c>let x = 1.0;</c>) の型を、初期値の式から求める。</summary>
    /// <param name="declarations">見える宣言。</param>
    /// <returns>型。宣言が 1 つでないか、初期値が無いか、初期値の型が分からなければ <see langword="null"/>。</returns>
    private ResolvedTypeName? InferImplicitType(ImmutableArray<LocalDeclaration> declarations)
    {
        if (declarations is not [{ Declarator: VariableDeclaratorSyntax { Initializer: { } initializer } declarator }]
            || initializer is InitializerListExpressionSyntax)
        {
            return null;
        }

        _inferring ??= [];

        if (!_inferring.Add(declarator))
        {
            return null;
        }

        try
        {
            return GetEvaluatorFor(initializer).Evaluate(initializer) is { } type
                ? new ResolvedTypeName(type, IsArray: false)
                : null;
        }
        finally
        {
            _inferring.Remove(declarator);
        }
    }

    /// <summary>式に含まれる名前の型が構成によって変わる場合に、型を評価するための仮定を列挙する。</summary>
    /// <remarks>
    /// 参照位置と候補の宣言の出現条件を結合する。全体で型が一つに決まる場合は空を返す。
    /// </remarks>
    public ImmutableArray<SymbolCondition> EnumerateAssumptions(
        ShaderSyntaxNode node,
        ExpressionSyntax expression,
        ConditionMap conditions)
    {
        ArgumentNullException.ThrowIfNull(expression);

        return EnumerateAssumptions(node, [expression], conditions);
    }

    /// <summary>型が構成によって変わる名前を含む複数の式について、どの式の型も決められる仮定を列挙する。</summary>
    /// <param name="node">式を含むノード。この位置の出現条件から始める。</param>
    /// <param name="expressions">型を求めたい式。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <returns>成り立つ仮定。どの式の中の名前も 1 つの型に決まっていれば空。</returns>
    /// <remarks>
    /// 代入の左辺と右辺のように、同じ構成で型を比べる式に使う。式ごとに別々に仮定を立てると、左辺は <c>_A</c>、右辺は <c>_D</c> という同時には比べられない組を比べることになる。
    /// 両方の式に出てくる名前をまとめて仮定を立てれば、1 つの仮定の下で両方の型が決まる。
    /// </remarks>
    public ImmutableArray<SymbolCondition> EnumerateAssumptions(
        ShaderSyntaxNode node,
        ImmutableArray<ExpressionSyntax> expressions,
        ConditionMap conditions)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(conditions);

        // 型が割れている名前を含まない式では仮定を立てない。ルールは多くの式で尋ねるが、たいていの式は割れた名前を含まない。
        if (!ContainsVaryingName(node, expressions, out LocalScopes? scopes))
        {
            return [];
        }

        // 使う位置の条件も、型が割れている名前を見つけてから求める。
        List<SymbolCondition>? assumptions = null;
        bool found = false;

        List<SymbolCondition>? Start()
            => conditions.GetCondition(node) is { IsUnknown: false } use ? [use] : null;

        // 同じ文の中の同じ名前は、同じ位置から引くので同じ宣言を指す。
        foreach (IdentifierExpressionSyntax identifier in expressions
                     .SelectMany(e => e.DescendantNodesAndSelf())
                     .OfType<IdentifierExpressionSyntax>()
                     .DistinctBy(i => i.Name, StringComparer.Ordinal))
        {
            // 型が割れている名前だけが、構成ごとに分ける対象になる。
            // 局所変数で無ければ、条件ごとに違う型で宣言した uniform も分ける。
            if (!IsVaryingName(identifier, scopes))
            {
                continue;
            }

            ImmutableArray<SymbolCondition> declarations;
            ImmutableArray<LocalDeclaration>? locals = scopes?.Lookup(identifier);

            if (locals is { Length: > 1 } candidates && candidates.Select(c => c.Type).Distinct().Count() >= 2)
            {
                // 宣言の出現条件ではなく、この位置から見える条件を使う。
                // 内側の同じ名前に隠される構成では、外側の宣言は見えない (LocalScopes)。
                declarations = [.. candidates.Select(c => c.Condition)];
            }
            else if ((scopes is null || locals is { IsEmpty: true })
                     && _ambiguousUniforms.TryGetValue(identifier.Name, out ImmutableArray<UniformSymbol> uniforms))
            {
                declarations = [.. uniforms.Select(u => DeclarationCondition(conditions, u.Declaration))];
            }
            else if ((scopes is null || locals is { IsEmpty: true })
                     && _ambiguousVariables.TryGetValue(identifier.Name, out ImmutableArray<(ResolvedTypeName Type, ShaderSyntaxNode Declaration)> variables))
            {
                declarations = [.. variables.Select(v => DeclarationCondition(conditions, v.Declaration))];
            }
            else
            {
                continue;
            }

            found = true;

            assumptions ??= Start();

            if (assumptions is null)
            {
                return [];
            }

            List<SymbolCondition> next = [];

            foreach (SymbolCondition assumption in assumptions)
            {
                foreach (SymbolCondition declared in declarations)
                {

                    if (declared.IsUnknown)
                    {
                        return [];
                    }

                    SymbolCondition combined = conditions.Simplify(assumption.And(declared));

                    if (!combined.IsUnknown && conditions.IsPossible(combined) && !next.Contains(combined))
                    {
                        next.Add(combined);
                    }
                }
            }

            assumptions = next;
        }

        // 条件ごとに違う型で宣言したフィールドを参照するメンバーアクセスも、同じように仮定を分ける。
        // 定義ごとに複製したフィールド (Unreal の SSDSignalBufferEncoding.ush の FSSDRawSample VGPRArray[…]) は、仮定が無ければ型が不明になる。
        if (_varyingFields.Count > 0)
        {
            HashSet<ImmutableArray<StructFieldVariant>> seen = [];

            foreach (MemberAccessExpressionSyntax access in expressions
                         .SelectMany(e => e.DescendantNodesAndSelf())
                         .OfType<MemberAccessExpressionSyntax>())
            {
                if (VaryingFieldOf(access) is not { } variants || !seen.Add(variants))
                {
                    continue;
                }

                found = true;

                assumptions ??= Start();

                if (assumptions is null)
                {
                    return [];
                }

                List<SymbolCondition> next = [];

                foreach (SymbolCondition assumption in assumptions)
                {
                    foreach (StructFieldVariant variant in variants)
                    {
                        SymbolCondition declared = DeclarationCondition(conditions, variant.Declaration);

                        if (declared.IsUnknown)
                        {
                            return [];
                        }

                        SymbolCondition combined = conditions.Simplify(assumption.And(declared));

                        if (!combined.IsUnknown && conditions.IsPossible(combined) && !next.Contains(combined))
                        {
                            next.Add(combined);
                        }
                    }
                }

                assumptions = next;
            }
        }

        // 条件によって違う型を返す関数も、呼んでいれば同じように仮定を分ける。
        foreach (string name in expressions
                     .SelectMany(e => e.DescendantNodesAndSelf())
                     .OfType<InvocationExpressionSyntax>()
                     .Select(i => i.TargetName)
                     .OfType<string>()
                     .Distinct(StringComparer.Ordinal))
        {
            if (!VaryingFunctions.TryGetValue(name, out ImmutableArray<FunctionSignature> candidates) || !SplitsByCondition(name, candidates))
            {
                continue;
            }

            found = true;

            assumptions ??= Start();

            if (assumptions is null)
            {
                return [];
            }

            List<SymbolCondition> next = [];

            foreach (SymbolCondition assumption in assumptions)
            {
                foreach (FunctionSignature candidate in candidates)
                {
                    if (candidate.Declaration is not { } declaration)
                    {
                        return [];
                    }

                    SymbolCondition declared = DeclarationCondition(conditions, declaration);

                    if (declared.IsUnknown)
                    {
                        return [];
                    }

                    SymbolCondition combined = conditions.Simplify(assumption.And(declared));

                    if (!combined.IsUnknown && conditions.IsPossible(combined) && !next.Contains(combined))
                    {
                        next.Add(combined);
                    }
                }
            }

            assumptions = next;
        }

        return found && assumptions is not null ? [.. assumptions] : [];
    }

    /// <summary>宣言が存在する条件を返す。</summary>
    /// <param name="conditions">出現条件の索引。</param>
    /// <param name="declaration">宣言。</param>
    /// <returns>存在する条件。</returns>
    /// <remarks>
    /// 仮定の下の評価器は、型が割れている名前を引くたびに宣言の条件と仮定を比べる。
    /// 条件は祖先を辿って求めるので (<see cref="ConditionMap.GetCondition"/>)、宣言ごとに覚えておく。
    /// </remarks>
    private SymbolCondition DeclarationCondition(ConditionMap conditions, ShaderSyntaxNode declaration)
    {
        if (!_declarationConditions.TryGetValue(declaration, out SymbolCondition condition))
        {
            condition = _declarationConditions[declaration] = conditions.GetCondition(declaration);
        }

        return condition;
    }

    /// <summary>
    /// 式の中に、型が構成によって変わる名前があるかを判定する。
    /// </summary>
    /// <param name="node">式を含むノード。</param>
    /// <param name="expressions">対象の式。</param>
    /// <returns>あれば <see langword="true"/>。無ければ、仮定を立てても型は変わらない。</returns>
    /// <remarks>
    /// ルールが式の型を求める前に尋ねる。式の型を求めるのは部分式を辿るので、仮定を分ける必要のある式でだけ求める。
    /// </remarks>
    internal bool ContainsVaryingName(ShaderSyntaxNode node, ImmutableArray<ExpressionSyntax> expressions)
        => ContainsVaryingName(node, expressions, out _);

    /// <summary>式の中に、型が構成によって変わる名前があるかを判定する。</summary>
    /// <param name="node">式を含むノード。</param>
    /// <param name="expressions">対象の式。</param>
    /// <param name="scopes">ノードを囲む関数の名前の範囲。関数の外なら <see langword="null"/>。</param>
    /// <returns>あれば <see langword="true"/>。</returns>
    private bool ContainsVaryingName(ShaderSyntaxNode node, ImmutableArray<ExpressionSyntax> expressions, out LocalScopes? scopes)
    {
        ArgumentNullException.ThrowIfNull(node);

        scopes = node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function
            ? GetScopes(function)
            : null;

        if (scopes?.HasVaryingTypes != true && VaryingFunctions.Count == 0 && _ambiguousUniforms.Count == 0 && _ambiguousVariables.Count == 0 && _varyingFields.Count == 0)
        {
            return false;
        }

        // 入れ子の式ごとに尋ねられるので、式ごとに覚えておく (MayVary)。
        LocalScopes? own = scopes;
        return expressions.Any(e => MayVary(e, own));
    }

    /// <summary>
    /// 式の中に、型が構成によって変わる名前があるかを判定する (部分式ごとに結果を覚える)。
    /// </summary>
    /// <param name="node">対象の式。</param>
    /// <param name="scopes">式を囲む関数の名前の範囲。関数の外の式なら <see langword="null"/>。</param>
    /// <returns>
    /// 条件ごとに違う型で宣言した局所変数・関数の外の変数・フィールド、または条件によって違う型を返す関数の呼び出しを含めば <see langword="true"/>。
    /// </returns>
    /// <remarks>
    /// <see cref="EnumerateAssumptions(ShaderSyntaxNode, ImmutableArray{ExpressionSyntax}, ConditionMap)"/> が仮定を分ける名前と同じものを見る。
    /// ルールは入れ子の式のそれぞれで仮定を尋ねるので、部分式の結果を覚えて、式の木を 1 度だけ辿るようにする。
    /// </remarks>
    private bool MayVary(SyntaxNode node, LocalScopes? scopes)
    {
        if (_mayVary.TryGetValue(node, out bool known))
        {
            return known;
        }

        bool result = node switch
        {
            IdentifierExpressionSyntax identifier => IsVaryingName(identifier, scopes),
            MemberAccessExpressionSyntax access when _varyingFields.Count > 0 && VaryingFieldOf(access) is not null => true,
            InvocationExpressionSyntax { TargetName: { } name }
                when VaryingFunctions.TryGetValue(name, out ImmutableArray<FunctionSignature> candidates) && SplitsByCondition(name, candidates) => true,
            _ => false,
        };

        if (!result)
        {
            foreach (SyntaxNode child in node.ChildNodes())
            {
                if (MayVary(child, scopes))
                {
                    result = true;
                    break;
                }
            }
        }

        _mayVary[node] = result;
        return result;
    }

    /// <summary>返す型が割れている関数が、条件で分けられるか (宣言の条件が 1 つでないか) を判定する。</summary>
    /// <param name="name">関数の名前。</param>
    /// <param name="candidates">その名前の宣言。</param>
    /// <returns>宣言の条件が 2 通り以上あれば <see langword="true"/>。条件を特定できない宣言があれば、判断を仮定の列挙に任せて <see langword="true"/>。</returns>
    /// <remarks>
    /// 型で多重定義した関数 (WaveReadLaneAt の int 版と float 版) は、どの宣言も同じ条件で存在するので、仮定を分けても型は決まらない。
    /// そうした関数の呼び出しで仮定を立てると、Unreal の BasePassPixelShader.usf では、型の判定を省略していた式ごとに仮定を立て、ルールの時間が延びていた。
    /// </remarks>
    private bool SplitsByCondition(string name, ImmutableArray<FunctionSignature> candidates)
    {
        if (_functionSplits.TryGetValue(name, out bool splits))
        {
            return splits;
        }

        ConditionMap conditions = _compilation.GetConditionMap();
        splits = candidates.Any(c => c.Declaration is null || DeclarationCondition(conditions, c.Declaration).IsUnknown)
                 || candidates.Select(c => DeclarationCondition(conditions, c.Declaration!)).Distinct().Count() > 1;
        _functionSplits[name] = splits;
        return splits;
    }

    /// <summary>名前が、条件ごとに違う型で宣言した局所変数か関数の外の変数かを判定する。</summary>
    /// <param name="identifier">名前。</param>
    /// <param name="scopes">名前を囲む関数の名前の範囲。関数の外なら <see langword="null"/>。</param>
    /// <returns>型が構成によって変わる名前なら <see langword="true"/>。</returns>
    private bool IsVaryingName(IdentifierExpressionSyntax identifier, LocalScopes? scopes)
    {
        // 名前の範囲を引く前に、違う型で宣言された名前かを名前だけで確かめる。範囲を引くには使う位置の条件が要る。
        if (scopes?.VaryingNames.Contains(identifier.Name) != true
            && !_ambiguousUniforms.ContainsKey(identifier.Name)
            && !_ambiguousVariables.ContainsKey(identifier.Name))
        {
            return false;
        }

        ImmutableArray<LocalDeclaration>? locals = scopes?.Lookup(identifier);

        if (locals is { Length: > 1 } candidates && candidates.Select(c => c.Type).Distinct().Count() >= 2)
        {
            return true;
        }

        return (scopes is null || locals is { IsEmpty: true })
               && (_ambiguousUniforms.ContainsKey(identifier.Name) || _ambiguousVariables.ContainsKey(identifier.Name));
    }

    /// <summary>条件によって違う型を返す関数を集める。</summary>
    /// <param name="signatures">関数の名前から、宣言されている形への対応。</param>
    /// <returns>返す型が割れている名前と、その形。</returns>
    /// <remarks>引数の個数で絞っても型が 1 つに決まらない名前だけを残す。個数で決まるなら、構成を分けて考える必要は無い。</remarks>
    private static FrozenDictionary<string, ImmutableArray<FunctionSignature>> CollectVaryingFunctions(
        FrozenDictionary<string, ImmutableArray<FunctionSignature>> signatures)
    {
        Dictionary<string, ImmutableArray<FunctionSignature>> varying = new(StringComparer.Ordinal);

        foreach ((string name, ImmutableArray<FunctionSignature> candidates) in signatures)
        {
            if (candidates.Length < 2
                || candidates.Select(c => c.ReturnType).Distinct(StringComparer.Ordinal).Count() < 2)
            {
                continue;
            }

            // 個数で絞れば型が決まる名前は、ふつうのオーバーロードである。
            bool decidedByCount = candidates
                .SelectMany(c => Enumerable.Range(c.MinimumArguments, c.MaximumArguments - c.MinimumArguments + 1))
                .Distinct()
                .All(count => candidates
                    .Where(c => count >= c.MinimumArguments && count <= c.MaximumArguments)
                    .Select(c => c.ReturnType)
                    .Distinct(StringComparer.Ordinal)
                    .Count() == 1);

            if (!decidedByCount)
            {
                varying[name] = candidates;
            }
        }

        return varying.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>仮定の下で、ノードを囲む関数に対応する評価器を返す。</summary>
    /// <param name="node">対象のノード。</param>
    /// <param name="assumption">
    /// 成り立っているとする条件 (<see cref="EnumerateAssumptions(ShaderSyntaxNode, ExpressionSyntax, ConditionMap)"/>)。
    /// </param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <returns>評価器。</returns>
    /// <remarks>型が構成によって変わる名前は、仮定の下で見える宣言だけから型を決める。見える宣言の型が 1 つに決まらなければ、今までどおり不明にする。</remarks>
    public ExpressionTypeEvaluator GetEvaluatorFor(SyntaxNode node, SymbolCondition assumption, ConditionMap conditions)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(conditions);

        LocalScopes? scopes =
            node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function
                ? GetScopes(function)
                : null;

        if ((scopes?.HasVaryingTypes != true && VaryingFunctions.Count == 0 && _ambiguousUniforms.Count == 0 && _ambiguousVariables.Count == 0 && _varyingFields.Count == 0) || assumption.IsUnknown)
        {
            return GetEvaluatorFor(node);
        }

        (FunctionDeclarationSyntax? Function, string Assumption) key = (node.FirstAncestorOrDefault<FunctionDeclarationSyntax>(), assumption.ToString());

        if (_byAssumption.TryGetValue(key, out ExpressionTypeEvaluator? cachedEvaluator))
        {
            return cachedEvaluator;
        }

        // 型が割れている名前は、仮定の下で見える宣言だけから型を決める。
        ImmutableArray<LocalDeclaration> Visible(ImmutableArray<LocalDeclaration> candidates)
            => [.. candidates.Where(c => c.Condition is { IsUnknown: false } declared
                                         && conditions.IsPossible(assumption.And(declared)))];

        FrozenSet<string> unknown = node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } enclosing
            ? UnknownNamesIn(enclosing)
            : FrozenSet<string>.Empty;
        // 条件ごとに違う型で宣言した uniform も、仮定の下で見える宣言だけから型を決める。
        ResolvedTypeName? Global(string name)
        {
            // 条件ごとに違う型で宣言した関数の外の変数 (static・groupshared) も同じである。
            if (_ambiguousVariables.TryGetValue(name, out ImmutableArray<(ResolvedTypeName Type, ShaderSyntaxNode Declaration)> variables))
            {
                ResolvedTypeName[] visible =
                [
                    .. variables
                        .Where(v => DeclarationCondition(conditions, v.Declaration) is { IsUnknown: false } declared
                                    && conditions.IsPossible(assumption.And(declared)))
                        .Select(v => v.Type)
                        .Distinct(),
                ];

                return visible.Length == 1 ? visible[0] : null;
            }

            if (!_ambiguousUniforms.TryGetValue(name, out ImmutableArray<UniformSymbol> uniforms))
            {
                return LookupGlobal(name);
            }

            ResolvedTypeName[] types =
            [
                .. uniforms
                    .Where(u => DeclarationCondition(conditions, u.Declaration) is { IsUnknown: false } declared
                                && conditions.IsPossible(assumption.And(declared)))
                    .Select(UniformType)
                    .Distinct(),
            ];

            return types.Length == 1 ? types[0] : null;
        }

        Func<string, ResolvedTypeName?> outside = OutsideFunction(key.Function is null ? null : OwnerOf(key.Function), Global);
        Func<IdentifierExpressionSyntax, ResolvedTypeName?> resolve = scopes is null
            ? identifier => Global(identifier.Name)
            : identifier => Hide(Resolve(scopes, identifier, Visible, outside), unknown);

        // 条件によって違う型を返す関数は、その構成で見える宣言だけに絞る。
        // 表を作り直すと関数の数だけ費用がかかるので、変わる名前だけを重ねる。
        Dictionary<string, ImmutableArray<FunctionSignature>> overrides = new(StringComparer.Ordinal);

        foreach ((string name, ImmutableArray<FunctionSignature> candidates) in VaryingFunctions)
        {
            ImmutableArray<FunctionSignature> visible =
            [
                .. candidates.Where(c =>
                    c.Declaration is not { } declaration
                    || (DeclarationCondition(conditions, declaration) is { IsUnknown: false } declared
                        && conditions.IsPossible(assumption.And(declared)))),
            ];

            if (visible.Length != candidates.Length)
            {
                overrides[name] = visible;
            }
        }

        return _byAssumption[key] = new ExpressionTypeEvaluator(
            resolve,
            _functionSignatures,
            _varyingFields.Count == 0 ? _structFields : StructFieldsUnder(assumption, conditions),
            overrides.Count == 0 ? null : overrides.ToFrozenDictionary(StringComparer.Ordinal))
        {
            TypeSystem = TypeSystem,
            Dialects = _dialects,
            TypeAliases = Program.Tree.Root.TypeAliases,
            StructFunctions = _structFunctions,
            TemplateFunctions = _templateFunctions,
            TemplateStructs = _templateStructs,
            Enums = _enums,
            UnknownTypeNames = unknown,
            ThisType = node.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } method ? OwnerOf(method) : null,
        };
    }

    /// <summary>関数の中の名前の範囲を、関数ごとに 1 回だけ作る。</summary>
    /// <returns>その関数の範囲。</returns>
    /// <remarks>式ごとに作り直すと走査が二乗になる。</remarks>
    private LocalScopes GetScopes(FunctionDeclarationSyntax function)
    {
        if (!_scopes.TryGetValue(function, out LocalScopes? scopes))
        {
            scopes = _scopes[function] = new LocalScopes(
                function,
                _compilation.GetConditionMap(),
                // Slang の for の変数は、DXC の HLSL 2021 と同じく for 文の中に閉じる (slangc は外の使用を E30015 にする)。
                loopVariablesLeak: Program.Tree.Language is not (Glsl.GlslLanguageOptions or Wgsl.WgslLanguageOptions or Slang.SlangLanguageOptions) && Program.Tree.Hlsl().Features.LoopVariableOutsideLoop,
                // Slang も GLSL と同じく、初期値の中では宣言している名前がまだ見えない (int e = e; の右の e は外側の e。無ければ slangc の E30015)。
                ownNameInInitializer: Program.Tree.Language is not (Glsl.GlslLanguageOptions or Slang.SlangLanguageOptions),
                unbracedBodyIsScope: Program.Tree.Language is Glsl.GlslLanguageOptions,
                // Slang の if (let a = x) の a は、then の側でだけ見える (else の側の使用は slangc の E30015)。
                conditionDeclarationsInThenOnly: Program.Tree.Language is Slang.SlangLanguageOptions);
        }

        return scopes;
    }

    /// <summary>式が持つ数値の成分の個数を求める。</summary>
    /// <returns>個数 (<c>float3</c> なら 3、<c>float2x2</c> なら 4)。型が分からない場合は <see langword="null"/>。</returns>
    /// <remarks>
    /// <para>
    /// コンストラクタの引数 (<c>float4(a.xy, 0, 1)</c>) と波括弧の初期化 (<c>{ 1, 2, 3 }</c>) は、
    /// どちらも成分を平らにして数える。その 1 要素分の数え方である。
    /// </para>
    /// <para>
    /// 数のリテラルは、型が決まらなくても成分は 1 つである。
    /// 接尾辞の無い <c>0</c> や <c>0.5</c> の型は文脈で決まるため、型としては判定できない。
    /// </para>
    /// </remarks>
    public int? CountComponents(ExpressionSyntax expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        if (expression is LiteralExpressionSyntax)
        {
            return 1;
        }

        return TypeSystem.TryDescribeNumeric(
                   GetEvaluatorFor(expression).Evaluate(expression), out ShaderNumericShape shape)
            ? shape.Rows * shape.Columns
            : null;
    }

    /// <summary>グローバルに宣言された名前の型を取得する。</summary>
    /// <returns>型を特定できなければ <see langword="null"/>。</returns>
    /// <remarks>
    /// uniform を優先し、存在しなければ <c>static</c>・<c>groupshared</c> の変数、構成を切り替えるシンボルの順に探す。
    /// uniform は現在の構成の木を優先し、存在しなければシェーダー全体から取得する。
    /// 現在の木で条件ごとに型が異なる場合は不明とする。
    /// 他のカーネルや構成での型による誤報告を避けるため。
    /// </remarks>
    private ResolvedTypeName? LookupGlobal(string name)
    {
        if (_ambiguousUniforms.ContainsKey(name))
        {
            return null;
        }

        ResolvedTypeName? found = _ownUniforms.TryGetValue(name, out UniformSymbol? uniform) || _compilation.TryGetUniform(name, out uniform)
            ? UniformType(uniform)
            : _fileVariables.TryGetValue(name, out ResolvedTypeName? variable) ? variable : null;

        // WGSL の関数の外の、型を書かない const / override / var は、初期値の型になる。
        if (TypeSystem is WgslTypeSystem wgsl
            && found is { } keyword
            && WgslTypeSystem.IsDeclarationKeyword(keyword.TypeName))
        {
            return _globalNames.TryGetValue(name, out ImmutableArray<(VariableDeclarationSyntax Declaration, VariableDeclaratorSyntax Declarator)> declarations)
                   && declarations is [{ Declarator: { } declarator }]
                   && InferImplicitType([new LocalDeclaration(keyword, declarator, SymbolCondition.Always)]) is { } inferred
                ? inferred with { TypeName = wgsl.Concretize(keyword.TypeName, inferred.TypeName) }
                : null;
        }

        // 有効な構成で置き換わる 1 も int なので、シンボルの名前はどの構成でも int になる。ステージや色空間のシンボルは、無効な構成では宣言されない。
        return found is null && _compilation.Environment.DeclaresDisabledSymbols && Program.Variants.IsDeclared(name) && !Program.Variants.IsEnvironmentSymbol(name)
            ? new ResolvedTypeName("int", IsArray: false)
            : found;
    }

    /// <summary>uniform の宣言の型。</summary>
    /// <param name="uniform">対象の uniform。</param>
    /// <returns>型。</returns>
    private static ResolvedTypeName UniformType(UniformSymbol uniform)
        => new(uniform.TypeName, uniform.IsArray, GetTemplateArgument(uniform.Declaration.Type), uniform.Declarator.ArrayDimensions);

    /// <summary>関数の外で宣言された、uniform ではない変数の型を集める。</summary>
    /// <param name="globals">関数の外の変数の宣言 (<see cref="CollectGlobalNames"/>)。</param>
    /// <param name="declarations">トップレベルの宣言。構造体の宣言に続けて宣言した変数を引く。</param>
    /// <param name="ambiguous">条件ごとに違う型で宣言した名前と、その宣言の型と宣言 (<see cref="_ambiguousVariables"/>)。</param>
    /// <returns>名前から型への対応。型が 1 つに決まらない名前は <see langword="null"/>。</returns>
    /// <remarks>
    /// <c>static</c>・<c>groupshared</c> は uniform の照合対象に含めず、式の型判定で参照する。
    /// 同名で型が異なる宣言は型を不明とし、条件付きの宣言は <paramref name="ambiguous"/> に保持して仮定ごとに判定する。
    /// </remarks>
    private static FrozenDictionary<string, ResolvedTypeName?> CollectFileVariables(
        FrozenDictionary<string, ImmutableArray<(VariableDeclarationSyntax Declaration, VariableDeclaratorSyntax Declarator)>> globals,
        ImmutableArray<DeclarationSyntax> declarations,
        out FrozenDictionary<string, ImmutableArray<(ResolvedTypeName Type, ShaderSyntaxNode Declaration)>> ambiguous)
    {
        Dictionary<string, ResolvedTypeName?> variables = new(StringComparer.Ordinal);
        Dictionary<string, List<(ResolvedTypeName Type, ShaderSyntaxNode Declaration)>> declared = new(StringComparer.Ordinal);

        void Note(string name, ResolvedTypeName type, ShaderSyntaxNode declaration)
        {
            variables[name] = variables.TryGetValue(name, out ResolvedTypeName? existing) && existing != type
                ? null
                : type;

            if (!declared.TryGetValue(name, out List<(ResolvedTypeName, ShaderSyntaxNode)>? list))
            {
                declared[name] = list = [];
            }

            list.Add((type, declaration));
        }

        // 構造体の宣言に続けて宣言した変数 (struct Light { … } g_light;) と、GLSL のインスタンスの名前を持つブロック (uniform UBO { … } ubo;)。
        foreach (StructDeclarationSyntax structure in declarations.OfType<StructDeclarationSyntax>())
        {
            foreach (VariableDeclaratorSyntax declarator in structure.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>())
            {
                Note(declarator.Name, new ResolvedTypeName(structure.Name, declarator.IsArray, null, declarator.ArrayDimensions), structure);
            }
        }

        foreach (EnumDeclarationSyntax enumeration in declarations.OfType<EnumDeclarationSyntax>())
        {
            foreach (VariableDeclaratorSyntax declarator in enumeration.Variables)
            {
                Note(declarator.Name, new ResolvedTypeName(enumeration.Name, declarator.IsArray, null, declarator.ArrayDimensions), enumeration);
            }
        }

        foreach ((string name, ImmutableArray<(VariableDeclarationSyntax Declaration, VariableDeclaratorSyntax Declarator)> named) in globals)
        {
            foreach ((VariableDeclarationSyntax declaration, VariableDeclaratorSyntax declarator) in named)
            {
                if (!declaration.HasModifier("static") && !declaration.HasModifier("groupshared"))
                {
                    continue;
                }

                Note(name, new ResolvedTypeName(declaration.Type.Name, declarator.IsArray, GetTemplateArgument(declaration.Type), declarator.ArrayDimensions), declaration);
            }
        }

        ambiguous = variables
            .Where(p => p.Value is null)
            .ToFrozenDictionary(p => p.Key, p => declared[p.Key].ToImmutableArray(), StringComparer.Ordinal);
        return variables.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>関数の外で宣言された変数を、名前ごとに集める。</summary>
    /// <param name="declarations">トップレベルの宣言。</param>
    /// <returns>名前から、その名前の宣言への対応。</returns>
    /// <remarks>
    /// uniform (定数バッファのメンバーを含む) と、<c>static</c> / <c>groupshared</c> の変数のどちらも入る。
    /// 名前空間の中の宣言もトップレベルと同じ扱いになる。
    /// 取り込んだヘッダの宣言も入る。関数の中から見える名前であることに変わりはない。
    /// </remarks>
    private static FrozenDictionary<string, ImmutableArray<(VariableDeclarationSyntax Declaration, VariableDeclaratorSyntax Declarator)>>
        CollectGlobalNames(ImmutableArray<DeclarationSyntax> declarations)
    {
        Dictionary<string, List<(VariableDeclarationSyntax, VariableDeclaratorSyntax)>> names = new(StringComparer.Ordinal);

        void Collect(IEnumerable<DeclarationSyntax> scope)
        {
            foreach (DeclarationSyntax declaration in scope)
            {
                switch (declaration)
                {
                    case VariableDeclarationSyntax variable:
                        foreach (VariableDeclaratorSyntax declarator in variable.Variables)
                        {
                            if (!names.TryGetValue(declarator.Name, out List<(VariableDeclarationSyntax, VariableDeclaratorSyntax)>? list))
                            {
                                list = [];
                                names[declarator.Name] = list;
                            }

                            list.Add((variable, declarator));
                        }

                        break;

                    case ConstantBufferDeclarationSyntax buffer:
                        Collect(buffer.Members);
                        break;

                    case InterfaceBlockDeclarationSyntax block:
                        Collect(block.Members);
                        break;

                    case NamespaceDeclarationSyntax ns:
                        Collect(ns.Members);
                        break;

                    default:
                        break;
                }
            }
        }

        Collect(declarations);
        return names.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.ToImmutableArray(), StringComparer.Ordinal);
    }

    /// <summary>名前が指す局所変数の宣言を引く。</summary>
    /// <param name="identifier">名前。</param>
    /// <returns>宣言の候補。関数の外の名前か、局所変数でなければ空。判断しない位置なら <see langword="null"/>。</returns>
    internal ImmutableArray<LocalDeclaration>? LookupLocal(IdentifierExpressionSyntax identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);

        return identifier.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function
            ? GetScopes(function).Lookup(identifier)
            : [];
    }

    /// <summary>識別子が指している変数の宣言を求める。</summary>
    /// <param name="identifier">使っている識別子。</param>
    /// <returns>名前が何を指していたかと、指しうる宣言。</returns>
    /// <remarks>
    /// <para>
    /// 型を求めるときと同じ解決を使う。
    /// 関数の中は、使っている位置から波括弧ごとに外側へたどる (<see cref="LocalScopes"/>)。
    /// 関数の中に宣言が無ければ、関数の外の変数を見る。
    /// </para>
    /// <para>
    /// 関数の中に、範囲を決められない場所で同じ名前が宣言されていれば
    /// <see cref="DeclaredNameKind.Undecidable"/> を返す。関数の外を見に行かない。
    /// 外にある同じ名前の宣言を指していると答えると、別の変数について判断することになる。
    /// </para>
    /// <para>
    /// 見ているのは、このコードブロック (この構成の木) の宣言だけである。
    /// 別の構成でしか宣言されていない名前は <see cref="DeclaredNameKind.NotFound"/> になる。
    /// </para>
    /// </remarks>
    public NameResolution ResolveName(IdentifierExpressionSyntax identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);

        if (!_resolvedNames.TryGetValue(identifier, out NameResolution resolved))
        {
            _resolvedNames[identifier] = resolved = ResolveNameCore(identifier);
        }

        return resolved;
    }

    /// <summary><see cref="ResolveName"/> の結果。多くのルールが同じ名前を解決する。</summary>
    private readonly Dictionary<IdentifierExpressionSyntax, NameResolution> _resolvedNames = new(ReferenceEqualityComparer.Instance);

    private NameResolution ResolveNameCore(IdentifierExpressionSyntax identifier)
    {
        if (identifier.FirstAncestorOrDefault<FunctionDeclarationSyntax>() is { } function)
        {
            if (GetScopes(function).Lookup(identifier) is not { } locals)
            {
                return NameResolution.Undecidable;
            }

            if (!locals.IsEmpty)
            {
                return new NameResolution(
                    DeclaredNameKind.Local,
                    [.. locals.Select(local => new DeclaredName(local.Declarator, local.Type, local.Condition))]);
            }
        }

        if (!_globalNames.TryGetValue(identifier.Name, out ImmutableArray<(VariableDeclarationSyntax Declaration, VariableDeclaratorSyntax Declarator)> globals))
        {
            return NameResolution.NotFound;
        }

        ConditionMap conditions = _compilation.GetConditionMap();

        return new NameResolution(
            DeclaredNameKind.Global,
            [
                .. globals.Select(global => new DeclaredName(
                    global.Declarator,
                    new ResolvedTypeName(global.Declaration.Type.Name, global.Declarator.IsArray, GetTemplateArgument(global.Declaration.Type), global.Declarator.ArrayDimensions),
                    conditions.GetCondition(global.Declaration))),
            ]);
    }

    /// <summary>型のテンプレート引数を取り出す。</summary>
    /// <param name="type">対象の型。</param>
    /// <returns>テンプレート引数の型名。無い場合は <see langword="null"/>。</returns>
    /// <remarks> <c>StructuredBuffer&lt;float4&gt;</c> から要素の型を得るために使う。引数が 1 つの単純な形だけを扱う。</remarks>
    internal static string? GetTemplateArgument(TypeSyntax type)
        => type is { Name: "InputPatch" or "OutputPatch", TemplateArguments: [{ Kind: ShaderSyntaxKind.IdentifierToken } point, { Kind: ShaderSyntaxKind.CommaToken }, ..] }
            ? point.Text
            : type.TemplateArguments switch
            {
                [{ Kind: ShaderSyntaxKind.IdentifierToken } single] => single.Text,
                [{ Text: "unorm" or "snorm" or "row_major" or "column_major" }, { Kind: ShaderSyntaxKind.IdentifierToken } modified] => modified.Text,
                _ => null,
            };
}

/// <summary>構成と、その構成での式の型 (<see cref="ExpressionTypeBinder.GetTypesByConfiguration"/>)。</summary>
/// <param name="When">構成。</param>
/// <param name="Type">型の名前。</param>
public readonly record struct ConditionalType(SymbolCondition When, string Type);
