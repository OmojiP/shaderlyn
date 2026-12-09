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

/// <summary>コードブロック 1 つの中で、式の型を求める評価器を用意する。</summary>
/// <remarks>
/// <para>
/// 評価器を作るには文脈が要る。
/// 名前の型はそれを囲む関数の宣言に依存し、
/// 関数の戻り値はそのブロックが取り込んだ宣言に依存する。
/// この組み立てをルールごとに書くと、片方が宣言を見落としたまま
/// 別の答えを出す、という食い違いが生まれる。
/// </para>
/// <para>
/// 関数 1 つにつき 1 回だけ宣言を集める。
/// 式ごとに集め直すと走査が二乗になる。
/// </para>
/// </remarks>
public sealed class ExpressionTypeBinder
{
    private readonly Dictionary<FunctionDeclarationSyntax, ExpressionTypeEvaluator> _byFunction = [];
    private readonly Dictionary<FunctionDeclarationSyntax, LocalScopes> _scopes = [];
    private readonly ShaderCompilation _compilation;
    private readonly FrozenDictionary<string, ImmutableArray<FunctionSignature>> _functionSignatures;
    private readonly FrozenDictionary<string, FrozenDictionary<string, ResolvedTypeName>> _structFields;
    private readonly FrozenDictionary<string, FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>> _structFunctions;
    private readonly FrozenDictionary<string, ImmutableArray<TemplateFunctionCandidate>> _templateFunctions;

    // enum の名前から、その型への対応 (HLSL 2021)。
    private readonly FrozenDictionary<string, EnumInfo> _enums;

    // template の構造体の名前から、型引数の名前への対応 (HLSL 2021)。
    private readonly FrozenDictionary<string, ImmutableArray<string>> _templateStructs;

    // この木で宣言された uniform。名前ごとに最初の宣言。
    private readonly FrozenDictionary<string, UniformSymbol> _ownUniforms;

    // この木で、条件ごとに違う型で宣言された uniform と、その宣言。仮定が無ければ型は 1 つに決まらない。
    // 仮定の下では、その仮定で見える宣言から型を決める (EnumerateAssumptions(ShaderSyntaxNode, ImmutableArray{ExpressionSyntax}, ConditionMap))。
    // 局所変数の型が割れているときと同じ扱いである。
    private readonly FrozenDictionary<string, ImmutableArray<UniformSymbol>> _ambiguousUniforms;

    // 構造体の名前から、フィールド名とその宣言子への対応。配列の長さを読むのに使う。
    private readonly FrozenDictionary<string, FrozenDictionary<string, VariableDeclaratorSyntax>> _structFieldDeclarators;
    private readonly FrozenDictionary<string, ImmutableArray<(VariableDeclarationSyntax Declaration, VariableDeclaratorSyntax Declarator)>> _globalNames;
    private readonly FrozenDictionary<string, ResolvedTypeName?> _fileVariables;
    private readonly ExpressionTypeEvaluator _fileScope;
    private FrozenDictionary<string, ImmutableArray<FunctionSignature>>? _varyingFunctions;

    // 条件によって違う型を返す関数。
    // 同じ名前・同じ引数の個数で、返す型だけが違う宣言があるということである。#ifdef _A で float3 Sample()、#else で float4 Sample() と書けば、戻り値の型は構成によって変わる。
    // 個数で絞るだけの ExpressionTypeEvaluator は、ここで候補が割れて型を不明にする。
    // 名前を先に集めておく。ほとんどのシェーダーでは 1 つも無く、無ければ仮定を立てる処理そのものを行わない。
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
        _structFields = CollectStructFields(program, out _structFieldDeclarators);
        _structFunctions = CollectStructFunctions(program);
        _templateFunctions = CollectTemplateFunctions(program.Tree.Root.Declarations);
        _enums = CollectEnums(program.Tree.Root.Declarations);
        _templateStructs = TemplateStructsOf(program.Tree.Root.Declarations)
            .GroupBy(t => t.Structure.Name, StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.First().Template.ParameterNames, StringComparer.Ordinal);
        _globalNames = CollectGlobalNames(program.Tree.Root.Declarations);
        _fileVariables = CollectFileVariables(_globalNames, program.Tree.Root.Declarations);
        _fileScope = new ExpressionTypeEvaluator(
            identifier => LookupGlobal(identifier.Name), _functionSignatures, _structFields)
        {
            TypeSystem = TypeSystem,
            TypeAliases = program.Tree.Root.TypeAliases,
            StructFunctions = _structFunctions,
            TemplateFunctions = _templateFunctions,
            TemplateStructs = _templateStructs,
            Enums = _enums,
        };
    }

    // 型を引く対象の構造体を並べる。ふつうの構造体と、template の構造体 (HLSL 2021) である。
    // program は対象のコードブロック。
    // 構造体の宣言。
    // template の構造体は AnalyzedProgram.Structs に載せていない。フィールドの型が型引数で決まるので、構造体の形を数える検査 (初期化の要素の数など) には使えないためである。
    // 型を引くときは、受け手の型引数で置き換えるか、分からない型にする (ExpressionTypeEvaluator)。
    private static IEnumerable<StructDeclarationSyntax> AllStructs(AnalyzedProgram program)
        => program.Structs.Concat(TemplateStructsOf(program.Tree.Root.Declarations).Select(t => t.Structure));

    // template の構造体を並べる。名前空間の中のものを含む。
    // declarations はトップレベルの宣言。
    // template の宣言と、その構造体。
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

    // 構造体のフィールドの型を集める。
    // program は対象のコードブロック。
    // declarators は構造体の名前から、フィールド名とその宣言子への対応。
    // 構造体の名前から、フィールド名と型への対応。
    // IN.uv のような書き方はシェーダーの至るところに現れる。フィールドの型を引けないと、頂点から受け取った値を使う式が軒並み判定できなくなる。
    // 配列のフィールドも載せる。data.v そのものは型を持たず、data.v[i] が要素の型になる。
    // 同じ名前で型の違うフィールドは載せない (型は不明)。
    // 両方の分岐を並べた構造体には、分岐ごとに違う型で宣言したフィールドが並ぶ(HDRP の VaryingMesh.hlsl の #ifdef VARYINGS_NEED_TEXCOORD1 の float4 interpolators3 と、#elif の float2 interpolators3)。
    // 後のほうの型を使うと、#ifdef の中の interpolators3.zw を、float2 に存在しない成分と報告していた (CF0312)。
    private static FrozenDictionary<string, FrozenDictionary<string, ResolvedTypeName>> CollectStructFields(
        AnalyzedProgram program,
        out FrozenDictionary<string, FrozenDictionary<string, VariableDeclaratorSyntax>> declarators)
    {
        Dictionary<string, FrozenDictionary<string, ResolvedTypeName>> byStruct = new(StringComparer.Ordinal);
        Dictionary<string, FrozenDictionary<string, VariableDeclaratorSyntax>> declaratorsByStruct = new(StringComparer.Ordinal);

        foreach (StructDeclarationSyntax declaration in AllStructs(program))
        {
            if (declaration.Name.Length == 0 || byStruct.ContainsKey(declaration.Name))
            {
                continue;
            }

            Dictionary<string, ResolvedTypeName> fields = new(StringComparer.Ordinal);
            Dictionary<string, VariableDeclaratorSyntax> fieldDeclarators = new(StringComparer.Ordinal);
            HashSet<string> varying = new(StringComparer.Ordinal);

            foreach (DeclarationSyntax member in declaration.Members)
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

                    if (fields.TryGetValue(field.Name, out ResolvedTypeName earlier) && earlier != type)
                    {
                        varying.Add(field.Name);
                    }

                    fields[field.Name] = type;
                    fieldDeclarators[field.Name] = field;
                }
            }

            foreach (string name in varying)
            {
                fields.Remove(name);
                fieldDeclarators.Remove(name);
            }

            byStruct[declaration.Name] = fields.ToFrozenDictionary(StringComparer.Ordinal);
            declaratorsByStruct[declaration.Name] = fieldDeclarators.ToFrozenDictionary(StringComparer.Ordinal);
        }

        // 継承した基底 (struct D : B) のフィールドも、その構造体のフィールドとして引ける。自身のフィールドを優先する。
        InheritBaseFields(program, byStruct, declaratorsByStruct);

        declarators = declaratorsByStruct.ToFrozenDictionary(StringComparer.Ordinal);
        return byStruct.ToFrozenDictionary(StringComparer.Ordinal);
    }

    // 構造体のメソッドと、多重定義した演算子を集める (HLSL 2021)。
    // program は対象のコードブロック。
    // 構造体の名前から、関数の名前 (Get / operator+) とその宣言への対応。
    // template のメソッド (template<typename U> U As()) も、中の関数の宣言として載せる。
    // 戻り値の型を求める側が、親が TemplateDeclarationSyntax であることを見て型を主張しない。
    // 継承した基底 (struct D : B) の関数も載せる。派生で同じ名前を宣言していれば、基底の同じ名前の関数は隠れる。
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

    // enum を集める。名前空間の中のものを含む。同じ名前の enum が複数あれば載せない。
    // declarations はトップレベルの宣言。
    // enum の名前から、その型への対応。
    private static FrozenDictionary<string, EnumInfo> CollectEnums(ImmutableArray<DeclarationSyntax> declarations)
    {
        Dictionary<string, EnumInfo?> enums = new(StringComparer.Ordinal);

        void Collect(ImmutableArray<DeclarationSyntax> scope)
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
                        };

                        // 同じ名前の enum が 2 つあれば (名前空間が違うなど)、どちらか決められない。
                        enums[enumeration.Name] = enums.TryGetValue(enumeration.Name, out EnumInfo? seen)
                                                  && (seen is null || !seen.Members.SetEquals(info.Members) || seen.IsScoped != info.IsScoped)
                            ? null
                            : info;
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

        return enums
            .Where(p => p.Value is not null)
            .ToFrozenDictionary(p => p.Key, p => p.Value!, StringComparer.Ordinal);
    }

    // 型名が enum ならその型を引く (HLSL 2021)。
    // info はenum の型。
    // enum なら true。
    internal bool TryGetEnum(string typeName, [NotNullWhen(true)] out EnumInfo? info)
        => _enums.TryGetValue(typeName, out info);

    // 型名が、このコードブロックで見える構造体 (template の構造体を含む) の名前かを調べる。
    // 構造体なら true。
    internal bool IsStructType(string typeName) => _structFields.ContainsKey(typeName);

    // 型名が template の構造体 (HLSL 2021) の名前かを調べる。
    // template の構造体なら true。型引数が違えば別の型だが、名前だけでは区別できない。
    internal bool IsTemplateStruct(string typeName) => _templateStructs.ContainsKey(typeName);

    // 構造体が、もう一方の構造体から (継承をたどって) 派生しているかを調べる (HLSL 2021)。
    // derived は派生しているかを調べる構造体。
    // baseName は基底の構造体。
    // 派生していれば true、していなければ false。継承の途中に引けない基底や型引数を付けた基底があれば null。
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

    // 構造体の名前から、継承する基底の型への対応。継承していなければ null。
    private FrozenDictionary<string, TypeSyntax?>? _structBases;

    // 構造体のメソッドか演算子を引く (HLSL 2021)。
    // structName は構造体の名前。
    // functionName は関数の名前 (Get / operator+)。
    // overloads は同じ名前の宣言。継承した基底のものを含む。
    // 見つかれば true。
    internal bool TryGetStructFunctions(
        string structName,
        string functionName,
        out ImmutableArray<FunctionDeclarationSyntax> overloads)
    {
        overloads = default;
        return _structFunctions.TryGetValue(structName, out FrozenDictionary<string, ImmutableArray<FunctionDeclarationSyntax>>? functions)
               && functions.TryGetValue(functionName, out overloads);
    }

    // template の関数と、それと同じ名前の関数の、戻り値の型の決まり方を集める (HLSL 2021)。
    // declarations はトップレベルの宣言。
    // template の関数の名前から、その名前を持つ関数すべての戻り値の決まり方への対応。
    // 戻り値の型が型引数を含む形 (vector<T, 3>) なら決められない (null)。名前空間の中の関数もトップレベルと同じに扱う (UniformCollector と揃える)。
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
            string? returnType = dependsOnParameters ? null : type.Name;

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

    // template の関数の名前から、同じ名前の関数すべての候補を引く (HLSL 2021)。
    // name は関数の名前。
    // candidates は同じ名前の関数 (template でないものを含む)。
    // その名前の template の関数があれば true。
    internal bool TryGetTemplateFunctions(string name, out ImmutableArray<TemplateFunctionCandidate> candidates)
        => _templateFunctions.TryGetValue(name, out candidates);

    // 継承した基底のフィールドを、構造体のフィールドの表へ足す。
    // program は対象のコードブロック。
    // fields は構造体の名前から、フィールドの型への対応。書き足す。
    // declarators は構造体の名前から、フィールドの宣言子への対応。書き足す。
    // 継承の深さは 8 までたどる。循環した継承 (誤ったコード) で止まらなくならないようにする。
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

    /// <summary>式の型を、構成ごとに求める。</summary>
    /// <returns>構成と、その構成での型の組。型が構成によって変わらなければ 1 つ (構成はその位置の条件)。型が分からない構成は含まない。どの構成でも分からなければ空。</returns>
    /// <remarks>
    /// <para>
    /// 同じ名前を条件ごとに違う型で宣言していても、構成ごとに見れば型は決まる。
    /// <c>#ifdef _A</c> で <c>float3 color</c>、<c>#else</c> で <c>float4 color</c> なら、
    /// <c>(_A, float3)</c> と <c>(!_A, float4)</c> を返す。<see cref="GetEvaluatorFor(SyntaxNode)"/> の評価器はこの型を不明にする。
    /// </para>
    /// <para>
    /// 仮定 (<see cref="EnumerateAssumptions(ShaderSyntaxNode, ExpressionSyntax, ConditionMap)"/>) を立て、仮定ごとに型を求めたものである。
    /// 仮定が多すぎるときは分けずに 1 つの型を求める (分からなければ空)。
    /// 構成には、木が表す構成 (<see cref="ShaderCompilation.GetTreeConfiguration"/>) は掛けていない。報告に使うときは掛けること。
    /// </para>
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

        if (node.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is not { } function)
        {
            return _fileScope;
        }

        if (!_byFunction.TryGetValue(function, out ExpressionTypeEvaluator? evaluator))
        {
            LocalScopes scopes = GetScopes(function);
            FrozenSet<string> unknown = TemplateParametersOf(function);

            evaluator = _byFunction[function] = new ExpressionTypeEvaluator(
                identifier => Hide(Resolve(scopes, identifier, static candidates => candidates), unknown),
                _functionSignatures,
                _structFields)
            {
                TypeSystem = TypeSystem,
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

    // 名前だけの呼び出しが、囲む構造体のメソッドの呼び出し (this. を省いた形) かを判定する (HLSL 2021)。
    // invocation は呼び出し。
    // name は呼ぶ名前。
    // 囲むメソッドの構造体に、その名前のメソッドがあれば true。
    // float3 GetTransmittanceColor() { return exp(-GetExtinction()); } の GetExtinction は、同じ構造体のメソッドである。
    // 大域の同じ名前の関数 (引数の個数が違う) と照らすと、正しい呼び出しを誤りと言うことになる。
    internal bool IsEnclosingStructFunction(InvocationExpressionSyntax invocation, string name)
        => invocation.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } function
           && OwnerOf(function) is { } owner
           && TryGetStructFunctions(owner, name, out _);

    // 名前だけの呼び出しが、同じ名前の大域の関数ではないものを呼んでいるかを判定する。
    // invocation は呼び出し。
    // name は呼ぶ名前。
    // 囲む構造体のメソッド (IsEnclosingStructFunction) か、関数の中の変数や仮引数(template の関数に渡した関数オブジェクト) を呼んでいれば true。決められないときも true。
    // Unreal Engine の NaniteRasterizer.ush は、仮引数 FWritePixel WritePixel を WritePixel(...) と呼ぶ。
    // 大域の同じ名前の関数と照らすと、正しい呼び出しを誤りと言うことになる (CF0401 / CF0402)。
    internal bool CallsNonGlobalFunction(InvocationExpressionSyntax invocation, string name)
        => IsEnclosingStructFunction(invocation, name)
           || (invocation.Target is IdentifierExpressionSyntax target
               && ResolveName(target).Kind is DeclaredNameKind.Local or DeclaredNameKind.Undecidable);

    // メソッドを持つ構造体の名前を求める (this の型)。
    // 構造体の中のメソッドか、構造体の外で定義したメソッドならその構造体の名前。それ以外は null。
    private static string? OwnerOf(FunctionDeclarationSyntax function)
    {
        if (function.OwnerName is { } owner)
        {
            return owner;
        }

        return function.Ancestors().OfType<StructDeclarationSyntax>().FirstOrDefault() is { Name.Length: > 0 } structure
            ? structure.Name
            : null;
    }

    // 関数を囲む template の型引数の名前を集める。
    // 型引数の名前。template の中でなければ空。
    // 関数そのものの template と、関数を持つ構造体の template の両方を見る。
    private static FrozenSet<string> TemplateParametersOf(FunctionDeclarationSyntax function)
    {
        string[] names = [.. function.Ancestors().OfType<TemplateDeclarationSyntax>().SelectMany(t => t.ParameterNames)];
        return names.Length == 0 ? FrozenSet<string>.Empty : names.ToFrozenSet(StringComparer.Ordinal);
    }

    // 型引数を含む型を、分からない型にする。
    // type は宣言から引いた型。
    // unknown は型引数の名前。
    // 型引数を含まなければ type。含めば null。
    private static ResolvedTypeName? Hide(ResolvedTypeName? type, FrozenSet<string> unknown)
        => type is { } known
           && unknown.Count > 0
           && (unknown.Contains(known.TypeName) || (known.TemplateArgument is { } argument && unknown.Contains(argument)))
            ? null
            : type;

    // 識別子が指す宣言の型を引く。
    // scopes は識別子を囲む関数の範囲。
    // identifier は使っている識別子。
    // narrow は見える宣言を、その構成で見えるものに絞る。絞らないなら素通しにする。
    // global は関数の外の名前の型を引く。省略すると、型が割れている uniform を不明にする (LookupGlobal)。
    // 型。見つからない、型が割れている、または判断できない場合は null。
    // 関数の中に宣言が無ければ関数の外を引く。関数の中に位置を決められない宣言があれば、外は引かない。外にある同じ名前の宣言で型を決めると、別の変数の型で判定することになる。
    private ResolvedTypeName? Resolve(
        LocalScopes scopes,
        IdentifierExpressionSyntax identifier,
        Func<ImmutableArray<LocalDeclaration>, IEnumerable<LocalDeclaration>> narrow,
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

        LocalDeclaration[] visible = [.. narrow(candidates)];
        ResolvedTypeName[] types = [.. visible.Select(c => c.Type).Distinct()];

        if (types.Length != 1)
        {
            return null;
        }

        // Slang の型を書かない let / var は、初期値の式の型になる。
        // WGSL の let / var / const / override も同じ (const 以外は、抽象的な数を具体的な型にする)。
        if (TypeSystem is SlangTypeSystem && types[0].TypeName is "let" or "var")
        {
            return InferImplicitType(visible);
        }

        if (TypeSystem is WgslTypeSystem wgsl && WgslTypeSystem.IsDeclarationKeyword(types[0].TypeName))
        {
            return InferImplicitType(visible) is { } inferred
                ? inferred with { TypeName = wgsl.Concretize(types[0].TypeName, inferred.TypeName) }
                : null;
        }

        return types[0];
    }

    // 型を書かずに宣言した変数 (Slang の let / var) の宣言をたどっている途中のもの。自分を参照する初期値で回り続けないため。
    [ThreadStatic]
    private static HashSet<ShaderSyntaxNode>? _inferring;

    // 型を書かずに宣言した変数 (Slang の let x = 1.0;) の型を、初期値の式から求める。
    // declarations は見える宣言。
    // 型。宣言が 1 つでないか、初期値が無いか、初期値の型が分からなければ null。
    private ResolvedTypeName? InferImplicitType(LocalDeclaration[] declarations)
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

    /// <summary>型が構成によって変わる名前を含む式について、型を決められる仮定を列挙する。</summary>
    /// <param name="node">式を含むノード。この位置の出現条件から始める。</param>
    /// <param name="expression">型を求めたい式。</param>
    /// <param name="conditions">出現条件の索引。</param>
    /// <returns>成り立つ仮定。式の中の名前がどれも 1 つの型に決まっていれば空。仮定が多すぎる場合も空 (判断しない)。</returns>
    /// <remarks>
    /// <para>
    /// 同じ名前を条件ごとに違う型で宣言するのは普通の書き方である。
    /// <c>#ifdef _A</c> で <c>float3 color</c>、<c>#else</c> で <c>float4 color</c> と書けば、
    /// <c>color</c> の型は構成によって変わる。<see cref="GetEvaluatorFor(SyntaxNode)"/> はこの名前の型を不明にする。
    /// </para>
    /// <para>
    /// 宣言ごとに「その宣言が見える」仮定 (使う位置の条件 ∧ 宣言の条件) を作り、成り立つものを返す。
    /// 仮定ごとに <see cref="GetEvaluatorFor(SyntaxNode, SymbolCondition, ConditionMap)"/> で型を求めれば、
    /// 「<c>_A</c> と <c>_B</c> のとき <c>color</c> は <c>float3</c>」のように構成ごとに判断できる。
    /// </para>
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
    /// <returns>成り立つ仮定。どの式の中の名前も 1 つの型に決まっていれば空。仮定が多すぎる場合も空 (判断しない)。</returns>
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

        LocalScopes? scopes =
            node.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } function
                ? GetScopes(function)
                : null;

        if (scopes?.HasVaryingTypes != true && VaryingFunctions.Count == 0 && _ambiguousUniforms.Count == 0)
        {
            return [];
        }

        SymbolCondition use = conditions.GetCondition(node);

        if (use.IsUnknown)
        {
            return [];
        }

        List<SymbolCondition> assumptions = [use];
        bool found = false;

        // 同じ文の中の同じ名前は、同じ位置から引くので同じ宣言を指す。
        foreach (IdentifierExpressionSyntax identifier in expressions
                     .SelectMany(e => e.DescendantNodesAndSelf())
                     .OfType<IdentifierExpressionSyntax>()
                     .DistinctBy(i => i.Name, StringComparer.Ordinal))
        {
            // 型が割れている名前だけが、構成ごとに分ける対象になる。
            // 局所変数で無ければ、条件ごとに違う型で宣言した uniform も分ける。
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
                declarations = [.. uniforms.Select(u => conditions.GetCondition(u.Declaration))];
            }
            else
            {
                continue;
            }

            found = true;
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

            // 仮定が増えすぎたら判断しない。どれも同じ重みで調べる理由が無い。
            if (next.Count > MaxAssumptions)
            {
                return [];
            }

            assumptions = next;
        }

        // 条件によって違う型を返す関数も、呼んでいれば同じように仮定を分ける。
        foreach (string name in expressions
                     .SelectMany(e => e.DescendantNodesAndSelf())
                     .OfType<InvocationExpressionSyntax>()
                     .Select(i => i.TargetName)
                     .OfType<string>()
                     .Distinct(StringComparer.Ordinal))
        {
            if (!VaryingFunctions.TryGetValue(name, out ImmutableArray<FunctionSignature> candidates))
            {
                continue;
            }

            found = true;
            List<SymbolCondition> next = [];

            foreach (SymbolCondition assumption in assumptions)
            {
                foreach (FunctionSignature candidate in candidates)
                {
                    if (candidate.Declaration is not { } declaration)
                    {
                        return [];
                    }

                    SymbolCondition declared = conditions.GetCondition(declaration);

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

            if (next.Count > MaxAssumptions)
            {
                return [];
            }

            assumptions = next;
        }

        return found ? [.. assumptions] : [];
    }

    // 条件によって違う型を返す関数を集める。
    // signatures は関数の名前から、宣言されている形への対応。
    // 返す型が割れている名前と、その形。
    // 引数の個数で絞っても型が 1 つに決まらない名前だけを残す。個数で決まるなら、構成を分けて考える必要は無い。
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
            node.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } function
                ? GetScopes(function)
                : null;

        if ((scopes?.HasVaryingTypes != true && VaryingFunctions.Count == 0 && _ambiguousUniforms.Count == 0) || assumption.IsUnknown)
        {
            return GetEvaluatorFor(node);
        }

        // 型が割れている名前は、仮定の下で見える宣言だけから型を決める。
        IEnumerable<LocalDeclaration> Visible(ImmutableArray<LocalDeclaration> candidates)
            => candidates.Where(c => c.Condition is { IsUnknown: false } declared
                                     && conditions.IsPossible(assumption.And(declared)));

        FrozenSet<string> unknown = node.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } enclosing
            ? TemplateParametersOf(enclosing)
            : FrozenSet<string>.Empty;
        // 条件ごとに違う型で宣言した uniform も、仮定の下で見える宣言だけから型を決める。
        ResolvedTypeName? Global(string name)
        {
            if (!_ambiguousUniforms.TryGetValue(name, out ImmutableArray<UniformSymbol> uniforms))
            {
                return LookupGlobal(name);
            }

            ResolvedTypeName[] types =
            [
                .. uniforms
                    .Where(u => conditions.GetCondition(u.Declaration) is { IsUnknown: false } declared
                                && conditions.IsPossible(assumption.And(declared)))
                    .Select(UniformType)
                    .Distinct(),
            ];

            return types.Length == 1 ? types[0] : null;
        }

        Func<IdentifierExpressionSyntax, ResolvedTypeName?> resolve = scopes is null
            ? identifier => Global(identifier.Name)
            : identifier => Hide(Resolve(scopes, identifier, Visible, Global), unknown);

        // 条件によって違う型を返す関数は、その構成で見える宣言だけに絞る。
        // 表を作り直すと関数の数だけ費用がかかるので、変わる名前だけを重ねる。
        Dictionary<string, ImmutableArray<FunctionSignature>> overrides = new(StringComparer.Ordinal);

        foreach ((string name, ImmutableArray<FunctionSignature> candidates) in VaryingFunctions)
        {
            ImmutableArray<FunctionSignature> visible =
            [
                .. candidates.Where(c =>
                    c.Declaration is not { } declaration
                    || (conditions.GetCondition(declaration) is { IsUnknown: false } declared
                        && conditions.IsPossible(assumption.And(declared)))),
            ];

            if (visible.Length != candidates.Length)
            {
                overrides[name] = visible;
            }
        }

        return new ExpressionTypeEvaluator(
            resolve,
            _functionSignatures,
            _structFields,
            overrides.Count == 0 ? null : overrides.ToFrozenDictionary(StringComparer.Ordinal))
        {
            TypeSystem = TypeSystem,
            TypeAliases = Program.Tree.Root.TypeAliases,
            StructFunctions = _structFunctions,
            TemplateFunctions = _templateFunctions,
            TemplateStructs = _templateStructs,
            Enums = _enums,
            UnknownTypeNames = unknown,
            ThisType = node.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } method ? OwnerOf(method) : null,
        };
    }

    // 1 つの式について調べる仮定の上限。
    private const int MaxAssumptions = 16;

    // 関数の中の名前の範囲を、関数ごとに 1 回だけ作る。
    // その関数の範囲。
    // 式ごとに作り直すと走査が二乗になる。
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

    // 関数の外で宣言された名前の型を引く。
    // 見つかった型。無ければ null。
    // uniform を先に引き、無ければ static / groupshared の変数を引く(CollectFileVariables)。
    // uniform はこの木の宣言から引く。
    // コンピュートシェーダーのカーネルごとに CTYPE=float3 / CTYPE=float4 と指定し、RWTexture2D<CTYPE> を宣言する書き方がある (HDRP の DepthOfFieldMip.compute)。
    // シェーダー全体で最初に見つかった宣言を使うと、別のカーネルの型で判定する。この木に無ければ、これまでどおりシェーダー全体から引く。
    // この木の中で条件ごとに違う型で宣言した uniform は、型を不明にする。
    // #if FORMAT == 0 の RWTexture2D<float2> と #else の RWTexture2D<float4> を両方並べた木で、最初の宣言の型を使うと、float4 を書く構成で成分が落ちると報告していた(Unreal の HairStrandsVelocity.usf)。
    // static の変数と同じ扱いである (CollectFileVariables)。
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

        return found;
    }

    // uniform の宣言の型。
    // uniform は対象の uniform。
    // 型。
    private static ResolvedTypeName UniformType(UniformSymbol uniform)
        => new(uniform.TypeName, uniform.IsArray, GetTemplateArgument(uniform.Declaration.Type), uniform.Declarator.ArrayDimensions);

    // 関数の外で宣言された、uniform ではない変数の型を集める。
    // globals は関数の外の変数の宣言 (CollectGlobalNames)。
    // declarations はトップレベルの宣言。構造体の宣言に続けて宣言した変数を引く。
    // 名前から型への対応。型が 1 つに決まらない名前は null。
    // static と groupshared の変数は uniform ではない。マテリアルから値が入らないので uniform の一覧には載せない (UniformCollector)。
    // ただし式の中では普通の変数として使われる。static const float4 KERNEL_WEIGHTS = ...; を関数の中で使うと、ここで型を引けなければ、その名前を含む式が軒並み検査されなかった。
    // 同じ名前を違う型で宣言していれば、その名前の型は不明にする。条件ごとに違う型で宣言した名前を構成ごとに決める仕組みは、今は関数の中にしか無い。
    // uniform の一覧は変えない。SL1001 などの対応検査が見るのはそちらである。
    private static FrozenDictionary<string, ResolvedTypeName?> CollectFileVariables(
        FrozenDictionary<string, ImmutableArray<(VariableDeclarationSyntax Declaration, VariableDeclaratorSyntax Declarator)>> globals,
        ImmutableArray<DeclarationSyntax> declarations)
    {
        Dictionary<string, ResolvedTypeName?> variables = new(StringComparer.Ordinal);

        // 構造体の宣言に続けて宣言した変数 (struct Light { … } g_light;) と、GLSL のインスタンスの名前を持つブロック (uniform UBO { … } ubo;)。
        foreach (StructDeclarationSyntax structure in declarations.OfType<StructDeclarationSyntax>())
        {
            foreach (VariableDeclaratorSyntax declarator in structure.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>())
            {
                ResolvedTypeName type = new(structure.Name, declarator.IsArray, null, declarator.ArrayDimensions);
                variables[declarator.Name] = variables.TryGetValue(declarator.Name, out ResolvedTypeName? existing) && existing != type
                    ? null
                    : type;
            }
        }

        foreach ((string name, ImmutableArray<(VariableDeclarationSyntax Declaration, VariableDeclaratorSyntax Declarator)> declared) in globals)
        {
            foreach ((VariableDeclarationSyntax declaration, VariableDeclaratorSyntax declarator) in declared)
            {
                if (!declaration.HasModifier("static") && !declaration.HasModifier("groupshared"))
                {
                    continue;
                }

                ResolvedTypeName type = new(declaration.Type.Name, declarator.IsArray, GetTemplateArgument(declaration.Type), declarator.ArrayDimensions);

                variables[name] = variables.TryGetValue(name, out ResolvedTypeName? existing) && existing != type
                    ? null
                    : type;
            }
        }

        return variables.ToFrozenDictionary(StringComparer.Ordinal);
    }

    // 関数の外で宣言された変数を、名前ごとに集める。
    // declarations はトップレベルの宣言。
    // 名前から、その名前の宣言への対応。
    // uniform (定数バッファのメンバーを含む) と、static / groupshared の変数のどちらも入る。名前空間の中の宣言もトップレベルと同じ扱いになる。取り込んだヘッダの宣言も入る。
    // 関数の中から見える名前であることに変わりはない。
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

    // 名前が指す局所変数の宣言を引く。
    // identifier は名前。
    // 宣言の候補。関数の外の名前か、局所変数でなければ空。判断しない位置なら null。
    internal ImmutableArray<LocalDeclaration>? LookupLocal(IdentifierExpressionSyntax identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);

        return identifier.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } function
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

        if (identifier.Ancestors().OfType<FunctionDeclarationSyntax>().FirstOrDefault() is { } function)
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

    // 型のテンプレート引数を取り出す。
    // type は対象の型。
    // テンプレート引数の型名。無い場合は null。
    // StructuredBuffer<float4> から要素の型を得るために使う。引数が 1 つの単純な形だけを扱う。
    internal static string? GetTemplateArgument(TypeSyntax type)
        => type.TemplateArguments is [{ Kind: ShaderSyntaxKind.IdentifierToken } single]
            ? single.Text
            : null;
}

/// <summary>構成と、その構成での式の型 (<see cref="ExpressionTypeBinder.GetTypesByConfiguration"/>)。</summary>
/// <param name="When">構成。</param>
/// <param name="Type">型の名前。</param>
public readonly record struct ConditionalType(SymbolCondition When, string Type);
