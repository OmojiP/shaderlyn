using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;
using static Shaderlyn.Rules.Slang.SlangTypeMembers;

namespace Shaderlyn.Rules.Slang;

/// <summary>型と <c>extension</c> が、継承の並びに書いたインターフェイスの要件を満たすかと、継承の並びに書ける型かを検査する。</summary>
/// <remarks>
/// 要件とメンバーの型は、変換できないと特定できるものだけを報告する。<c>[mutating]</c>・<c>static</c>・<c>throws</c>・仮引数の方向などは
/// <see cref="SlangTypeDeclarationAnalyzer"/> が検査する。
/// </remarks>
internal sealed class SlangRequirementAnalyzer : SemanticRuleAnalyzer
{
    /// <summary>コンパイラが自動で作成するため、存在しなくても誤りにならないメンバー。</summary>
    private static readonly ImmutableHashSet<string> Synthesized = ImmutableHashSet.Create(StringComparer.Ordinal, "Differential", "dzero", "dadd", "dmul");

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [SlangRuleDescriptors.InterfaceRequirement, SlangRuleDescriptors.InheritanceAndOverride, SlangRuleDescriptors.DeclarationNotAllowed, HlslRuleDescriptors.UndeclaredIdentifier];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang)
        {
            return;
        }

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<ShaderSyntaxToken> tokens = program.Tree.PreprocessResult.Tokens;
            HashSet<(ShaderSyntaxToken, string)> reported = [];

            void Report(DiagnosticDescriptor descriptor, ShaderSyntaxToken at, params object[] arguments)
            {
                if (!at.IsMissing && compilation.IsReportable(at) && reported.Add((at, string.Concat(arguments))) && at.GetLocation() is { } location)
                {
                    context.ReportDiagnostic(Diagnostic.Create(descriptor, location, arguments));
                }
            }

            ShaderTypeSystem typeSystem = compilation.TypeSystem.ForTree(program.Tree);
            Model model = new(tokens, typeSystem, program.Tree);
            CheckInheritance(model, Report);
            CheckConstantRequirements(model, Report);

            if (compilation.HasCompleteDependencies)
            {
                CheckExtendedNames(compilation, model, tokens, Report);
            }

            foreach (Declaration declaration in model.Declarations)
            {
                CheckRequirements(model, declaration, (at, message) => Report(SlangRuleDescriptors.InterfaceRequirement, at, message));
            }
        }
    }

    /// <summary>ファイルの型の宣言と、型の変換と適合の判定。</summary>
    private sealed class Model
    {
        private readonly ShaderTypeSystem _typeSystem;
        private readonly ShaderSyntaxTree _tree;
        private readonly Dictionary<string, Declaration?> _types = new(StringComparer.Ordinal);

        /// <summary>型として宣言した名前のうち、別名・型の仮引数・関連型など、対象の型を特定できないもの。</summary>
        private readonly HashSet<string> _open = new(StringComparer.Ordinal);

        public Model(ImmutableArray<ShaderSyntaxToken> tokens, ShaderTypeSystem typeSystem, ShaderSyntaxTree tree)
        {
            _typeSystem = typeSystem;
            _tree = tree;
            Declarations = Collect(tokens);
            Conformance = SlangConformanceModel.Build(tokens, typeSystem);

            foreach (Declaration declaration in Declarations)
            {
                _open.UnionWith(declaration.GenericParameters);

                if (!declaration.IsExtension)
                {
                    _types[declaration.Target.Text] = _types.ContainsKey(declaration.Target.Text) ? null : declaration;
                }
            }

            for (int i = 0; i + 2 < tokens.Length; i++)
            {
                if (tokens[i].Text is "typealias" or "associatedtype")
                {
                    _open.Add(tokens[i + 1].Text);
                }
                else if (tokens[i].Text == "typedef")
                {
                    if (tokens.Skip(i).TakeWhile(t => t.Kind != ShaderSyntaxKind.SemicolonToken).LastOrDefault() is { } name)
                    {
                        _open.Add(name.Text);
                    }
                }
                else if (tokens[i].Kind == ShaderSyntaxKind.LessThanToken && tokens[i + 1].Kind == ShaderSyntaxKind.IdentifierToken && i > 0 && tokens[i - 1].Kind == ShaderSyntaxKind.IdentifierToken)
                {
                    // 関数の型の仮引数 f<T, U : I>( … )。型引数の並びと区別しないため、宣言した型の名前は含めない。
                    for (int k = i + 1; k < tokens.Length && k < i + 40 && tokens[k].Kind is not (ShaderSyntaxKind.GreaterThanToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.SemicolonToken); k++)
                    {
                        if (tokens[k - 1].Kind is ShaderSyntaxKind.LessThanToken or ShaderSyntaxKind.CommaToken && tokens[k].Kind == ShaderSyntaxKind.IdentifierToken && !_types.ContainsKey(tokens[k].Text)
                            && !typeSystem.IsBuiltInTypeName(tokens[k].Text))
                        {
                            _open.Add(tokens[k].Text);
                        }
                    }
                }
            }
        }

        /// <summary>本体のある型と <c>extension</c> の宣言。</summary>
        public List<Declaration> Declarations { get; }

        /// <summary>型とインターフェイスの適合。</summary>
        public SlangConformanceModel Conformance { get; }

        /// <summary>ファイルの中で 1 度だけ宣言した型。</summary>
        public Declaration? Find(string name) => _open.Contains(name) ? null : _types.GetValueOrDefault(name);

        /// <summary>同じ名前の型の宣言が 1 つだけか。</summary>
        public bool IsDeclaredOnce(string name) => _types.GetValueOrDefault(name) is not null;

        /// <summary>組み込みの数の型とリソースの型のメンバーに、その名前がないか。標準ライブラリの関数とメソッドの名前で判定する。</summary>
        public bool IsAbsentFromBuiltIn(Member requirement)
            => requirement.Kind == MemberKind.AssociatedType ? !_typeSystem.IsBuiltInTypeName(requirement.Name)
                : requirement.Kind == MemberKind.Method && !requirement.Name.StartsWith("operator", StringComparison.Ordinal) && !_typeSystem.IsKnownFunction(requirement.Name, _tree);

        /// <summary>名前をファイルの中で型として宣言しているか。</summary>
        public bool IsDeclared(string name) => _open.Contains(name) || _types.ContainsKey(name);

        /// <summary>組み込みの数の型の形。</summary>
        public ShaderNumericShape? Numeric(string name) => !IsDeclared(name) && _typeSystem.TryDescribeNumeric(name, out ShaderNumericShape shape) ? shape : null;

        /// <summary>数・<c>void</c>・リソースの組み込みの型か。</summary>
        public bool IsBuiltInValue(string name) => !IsDeclared(name) && (name == "void" || _typeSystem.Classify(name) != ShaderTypeClass.Unknown);

        /// <summary>値の型を特定できるか (数・<c>void</c>・列挙型・構造体)。</summary>
        private bool IsKnown(string name) => name == "void" || Numeric(name) is not null || Find(name) is { Keyword.Text: "enum" or "struct" };

        /// <summary><paramref name="from"/> の値を、<paramref name="to"/> の型に暗黙に変換できないことを特定できるか。</summary>
        public bool CannotConvert(string? from, string? to)
        {
            if (from is null || to is null || from == to || !IsKnown(from) || !IsKnown(to))
            {
                return false;
            }

            if (from == "void" || to == "void")
            {
                return true;
            }

            if (Numeric(to) is { } target)
            {
                return Numeric(from) is { } source
                    ? source.Kind != ShaderNumericKind.Scalar && (source.Rows, source.Columns) != (target.Rows, target.Columns)
                    : Find(from)!.Keyword.Text == "struct";
            }

            // 構造体は、__init と extension で変換を追加できる。基底の構造体への変換もある。
            return Find(to)!.Keyword.Text == "enum" || (!HasConversions(to) && (Find(from)! is not { Keyword.Text: "struct", Bases.Length: > 0 } || Numeric(from) is not null));
        }

        /// <summary>型が、数か列挙型か構造体として特定でき、互いに異なるか。</summary>
        public bool AreDifferent(string? a, string? b)
            => a is not null && b is not null && a != b && IsKnown(a) && IsKnown(b)
               && !(Numeric(a) is { } x && Numeric(b) is { } y && (x.Kind, x.Rows, x.Columns) == (y.Kind, y.Rows, y.Columns) && IsAliasPair(a, b));

        private static bool IsAliasPair(string a, string b) => a.Contains("_t", StringComparison.Ordinal) || b.Contains("_t", StringComparison.Ordinal);

        private bool HasConversions(string type)
            => Declarations.Any(d => d.Target.Text == type && d.IsExtension) || Declarations.Any(d => d.IsExtension && !d.IsPlainTarget)
               || Find(type)!.Members is not { } members || members.Any(m => m.Kind == MemberKind.Constructor);
    }

    /// <summary>継承の並びに書けない型と、自分に戻る継承を報告する。</summary>
    private static void CheckInheritance(Model model, Action<DiagnosticDescriptor, ShaderSyntaxToken, object[]> report)
    {
        foreach (Declaration declaration in model.Declarations)
        {
            string name = declaration.Target.Text;
            string keyword = declaration.Keyword.Text;

            foreach (ShaderSyntaxToken inherited in declaration.Bases)
            {
                string? kind = model.IsBuiltInValue(inherited.Text) ? "組み込みの型" : model.Find(inherited.Text)?.Keyword.Text switch
                {
                    "enum" => "列挙型",
                    "struct" when keyword is "interface" or "extension" or "__extension" or "enum" => "構造体",
                    "class" when keyword is "interface" or "extension" or "__extension" or "enum" => "class",
                    _ => null,
                };

                // enum E : uint は、値の型の指定。
                if (kind is null || (keyword == "enum" && kind == "組み込みの型"))
                {
                    continue;
                }

                report(SlangRuleDescriptors.InheritanceAndOverride, inherited,
                    [keyword switch
                    {
                        "enum" => $"列挙型 {name} の継承の並びに、{kind}の {inherited.Text} は書けません (整数の型かインターフェイスを書いてください)。",
                        "interface" => $"インターフェイス {name} は、{kind}の {inherited.Text} を継承できません。",
                        "extension" or "__extension" => $"extension の継承の並びに、{kind}の {inherited.Text} は書けません (インターフェイスを書いてください)。",
                        _ => $"{keyword} の {name} は、{kind}の {inherited.Text} を継承できません。",
                    }]);
                break;
            }

            if (keyword is not ("struct" or "class") || model.Find(name) != declaration)
            {
                continue;
            }

            // struct A : B と struct B : A。最初に宣言した型で報告する。
            HashSet<Declaration> visited = [declaration];
            Declaration? next = declaration;

            while ((next = next!.Bases.Select(b => model.Find(b.Text)).FirstOrDefault(b => b?.Keyword.Text == keyword)) is not null)
            {
                if (ReferenceEquals(next, declaration))
                {
                    if (model.Declarations.First(visited.Contains) == declaration)
                    {
                        report(SlangRuleDescriptors.InheritanceAndOverride, keyword == "class" ? declaration.Bases[0] : declaration.Target, [$"{name} の継承が、{name} 自身に戻っています。"]);
                    }

                    break;
                }

                if (!visited.Add(next))
                {
                    break;
                }
            }
        }
    }

    /// <summary>インターフェイスの、値の要件に書けない型と修飾子を報告する。</summary>
    private static void CheckConstantRequirements(Model model, Action<DiagnosticDescriptor, ShaderSyntaxToken, object[]> report)
    {
        foreach (Member member in model.Declarations.Where(d => d.Keyword.Text == "interface").SelectMany(d => d.Members ?? []))
        {
            if (member.Kind != MemberKind.Field || !member.Modifiers.Contains("static"))
            {
                continue;
            }

            if (!member.Modifiers.Contains("const"))
            {
                report(SlangRuleDescriptors.DeclarationNotAllowed, member.NameToken, [$"インターフェイスの値の要件 '{member.Name}' には、static const を書いてください。"]);
            }
            else if (member.Type is { } type && model.Numeric(type) is { Kind: ShaderNumericKind.Scalar } && type is "float" or "half" or "double" or "float16_t" or "float32_t" or "float64_t")
            {
                report(SlangRuleDescriptors.DeclarationNotAllowed, member.NameToken,
                    [$"static const の要件 '{member.Name}' の型に、{type} は使用できません (整数・bool・列挙型にするか、値を返す static のメソッドにしてください)。"]);
            }
        }
    }

    /// <summary>宣言が存在しない型の <c>extension</c> と、宣言が存在しないインターフェイスへの適合を報告する。</summary>
    private static void CheckExtendedNames(ShaderCompilation compilation, Model model, ImmutableArray<ShaderSyntaxToken> tokens, Action<DiagnosticDescriptor, ShaderSyntaxToken, object[]> report)
    {
        if (tokens.Any(t => t.Text is "import" or "__import" or "__include" or "implementing" or "namespace"))
        {
            return;
        }

        foreach (Declaration declaration in model.Declarations.Where(d => d.IsExtension))
        {
            foreach (ShaderSyntaxToken name in declaration.Bases.Prepend(declaration.Target))
            {
                if (!model.IsDeclared(name.Text) && !compilation.TypeSystem.IsBuiltInTypeName(name.Text) && name.Text is not ("vector" or "matrix")
                    && !name.Text.StartsWith("__", StringComparison.Ordinal)
                    && !tokens.Any(t => t.Text == name.Text && !ReferenceEquals(t, name) && !IsUseInExtension(t)))
                {
                    report(HlslRuleDescriptors.UndeclaredIdentifier, name, [name.Text, "どこにも"]);
                }
            }
        }

        // 同じ名前を、別の extension の対象か継承の並びに書いた位置。
        bool IsUseInExtension(ShaderSyntaxToken token)
            => model.Declarations.Any(d => d.IsExtension && (ReferenceEquals(d.Target, token) || d.Bases.Any(b => ReferenceEquals(b, token))));
    }

    /// <summary>宣言が継承の並びに書いたインターフェイスの要件を、型のメンバーが満たすかを検査する。</summary>
    private static void CheckRequirements(Model model, Declaration declaration, Action<ShaderSyntaxToken, string> report)
    {
        if (declaration.Keyword.Text == "interface" || declaration.Bases.IsEmpty)
        {
            return;
        }

        string typeName = declaration.Target.Text;
        bool blanket = declaration.IsExtension && declaration.GenericParameters.Contains(typeName);

        // extension float : I。組み込みの型のメンバーは解析できないため、標準ライブラリに存在しない名前の要件だけを検査する。
        bool builtIn = declaration.IsExtension && !blanket && (model.IsBuiltInValue(typeName) || (typeName is "vector" or "matrix" && !model.IsDeclared(typeName)));

        if ((builtIn ? MembersOfBuiltIn(model, declaration) : MembersOf(model, declaration, blanket)) is not { } members)
        {
            return;
        }

        // ジェネリックの extension と、どの型にも当たる extension が追加しうる名前。適用されるかを決めないため、書いてある名前の要件は検査しない。
        HashSet<string> uncertain = new(StringComparer.Ordinal);

        foreach (Declaration other in model.Declarations)
        {
            // extension<T : IA> T は、制約に適合しない型にはメンバーを追加しない。
            if (other.IsExtension && other.GenericParameters.Contains(other.Target.Text) && !blanket && !model.Conformance.MethodExtensionsMayApply(typeName))
            {
                continue;
            }

            if (other != declaration && other.IsExtension && (!other.IsPlainTarget || !other.GenericParameters.IsEmpty || (model.Find(other.Target.Text) is null && !(builtIn && other.Target.Text == typeName)) || model.Find(other.Target.Text) is { Keyword.Text: "interface" })
                || (other.Keyword.Text == "enum" && other.Target.Text == typeName))
            {
                uncertain.UnionWith(other.Body.Select(t => t.Text));
            }
        }

        // 型の宣言に書いたインターフェイスの要件は、extension でなく型の宣言で検査する。
        List<(Declaration Interface, ShaderSyntaxToken At)> own = InterfacesOf(model, declaration);

        if (declaration.IsExtension && !blanket && model.Find(typeName) is { } extended)
        {
            HashSet<Declaration> already = [.. InterfacesOf(model, extended).Select(i => i.Interface)];
            own.RemoveAll(i => already.Contains(i.Interface));
        }
        else if (blanket)
        {
            // extension<T : IA> T : IB の IB が継承したインターフェイスの要件は、T の制約で満たしうる。
            own.RemoveAll(i => !declaration.Bases.Contains(i.At) || i.Interface.Target.Text != i.At.Text);
        }

        HashSet<string> implemented = [.. own.SelectMany(i => i.Interface.Members ?? []).Where(m => m.Kind == MemberKind.Method && m.HasBody).Select(m => m.Name)];

        foreach ((Declaration owner, ShaderSyntaxToken at) in own)
        {
            foreach (Member requirement in owner.Members!.Value)
            {
                if (requirement.HasBody || implemented.Contains(requirement.Name) || Synthesized.Contains(requirement.Name) || uncertain.Contains(requirement.Name)
                    || requirement.Kind == MemberKind.Unknown || (requirement.Kind == MemberKind.Constructor && declaration.Keyword.Text == "enum")
                    || (requirement.Kind == MemberKind.Field && !(requirement.Modifiers.Contains("static") && requirement.Modifiers.Contains("const"))))
                {
                    continue;
                }

                Member[] candidates = [.. members.Where(m => m.Name == requirement.Name)];

                if (builtIn && !model.IsAbsentFromBuiltIn(requirement))
                {
                    continue;
                }

                if (candidates.Length == 0)
                {
                    report(at, $"{typeName} に、インターフェイス {owner.Target.Text} の要件 '{requirement.Name}' がありません。");
                    continue;
                }

                CheckRequirement(model, typeName, owner, at, requirement, candidates, report);
            }
        }
    }

    /// <summary>名前が同じメンバーが、要件を満たすかを検査する。</summary>
    private static void CheckRequirement(Model model, string typeName, Declaration owner, ShaderSyntaxToken at, Member requirement, Member[] candidates, Action<ShaderSyntaxToken, string> report)
    {
        string described = $"インターフェイス {owner.Target.Text} の要件 '{requirement.Name}'";

        if (candidates.Any(c => c.Kind == MemberKind.Unknown))
        {
            return;
        }

        switch (requirement.Kind)
        {
            case MemberKind.AssociatedType:
                if (candidates is [{ Kind: not MemberKind.Type } value])
                {
                    report(value.NameToken, $"{described} は関連型なので、型でないメンバーで満たせません。typealias {requirement.Name} = … を書いてください。");
                }
                else if (candidates is [{ Kind: MemberKind.Type, Type: { } target }] && model.Conformance is { } conformance
                         && requirement.Constraints.FirstOrDefault(c => conformance.Conforms(target, c) == false && (model.Numeric(target) is not null || model.Find(target) is not null || (candidates[0].DeclaresType && model.IsDeclaredOnce(target)))) is { } lacking)
                {
                    report(at, $"{typeName} の {requirement.Name} ({target}) は {lacking} に適合しないため、{described} を満たせません。");
                }

                break;

            case MemberKind.Field:
                if (candidates is [var constant])
                {
                    if (constant.Kind is MemberKind.Method or MemberKind.Type
                        || (constant.Kind == MemberKind.Field && !(constant.Modifiers.Contains("static") && constant.Modifiers.Contains("const"))))
                    {
                        report(constant.NameToken, $"{described} は static const なので、static const の値で満たしてください。");
                    }
                    else if (constant.Kind == MemberKind.Field && model.AreDifferent(constant.Type, requirement.Type))
                    {
                        report(constant.NameToken, $"{described} の型は {requirement.Type} なので、{constant.Type} の値で満たせません。");
                    }
                }

                break;

            case MemberKind.Property:
                if (candidates is not [var property])
                {
                    break;
                }

                if (property.Kind == MemberKind.Method)
                {
                    report(requirement.NameToken, $"{described} を、{typeName} がメソッドで満たそうとしています。{typeName} に、フィールドか property を書いてください。");
                }
                else if (property.Kind == MemberKind.Property && LacksSetter(requirement, property))
                {
                    report(property.NameToken, $"{described} には set が必要です。");
                }
                else if (requirement.Accessors.Contains("set") && property.Kind == MemberKind.Field && property.Modifiers.Contains("static") && property.Modifiers.Contains("const"))
                {
                    report(property.NameToken, $"{described} には set が必要なので、static const の値で満たせません。");
                }
                else if (requirement.Accessors.Contains("get") && model.CannotConvert(Substitute(property.Type), Substitute(requirement.Type)))
                {
                    report(requirement.NameToken, $"{described} の型は {requirement.Type} ですが、{typeName} の '{requirement.Name}' の型は {property.Type} です。");
                }

                break;

            case MemberKind.Subscript:
                if (candidates is [var subscript] && LacksSetter(requirement, subscript))
                {
                    report(subscript.NameToken, $"{described} には set が必要です。");
                    break;
                }

                CheckSignature();
                break;

            case MemberKind.Constructor:
                // 仮引数の無い __init の要件は、どの形の __init でも満たせる。
                if (requirement.Parameters is { Length: > 0 })
                {
                    CheckSignature();
                }

                break;

            case MemberKind.Method when candidates.All(c => c.Kind == MemberKind.Method):
                CheckSignature();
                break;
        }

        void CheckSignature()
        {
            Member[] matching = [.. candidates.Where(c => !HasDifferentSignature(model, requirement, c, Substitute))];

            if (matching.Length == 0)
            {
                if (candidates.Length > 1)
                {
                    report(at, $"{typeName} に、{described} と仮引数の合うメンバーがありません。");
                }
                else
                {
                    report(candidates[0].NameToken, $"仮引数が、{described} と合いません。");
                }
            }
            else if (requirement.Kind == MemberKind.Method && matching is [var method]
                     && requirement.Generics is not null && method.Generics is not null
                     && !(requirement.Generics ?? []).Concat(method.Generics ?? []).Any(g => g.Name == requirement.Type || g.Name == method.Type)
                     && model.CannotConvert(Substitute(method.Type), Substitute(requirement.Type)))
            {
                report(method.NameToken, $"戻り値の型 {method.Type} を、{described} の戻り値の型 {requirement.Type} に変換できません。");
            }
        }

        string? Substitute(string? type) => type == "This" ? typeName : type;
    }

    private static bool LacksSetter(Member requirement, Member candidate)
        => requirement.Accessors.Contains("set") && candidate.Accessors.Contains("get") && !candidate.Accessors.Contains("set") && !candidate.Accessors.Contains("ref");

    /// <summary>要件の仮引数の値を渡せないことを、数と型から特定できるか。</summary>
    private static bool HasDifferentSignature(Model model, Member requirement, Member candidate, Func<string?, string?> substitute)
    {
        if (requirement.Parameters is not { } expected || candidate.Parameters is not { } actual || requirement.Generics is not { } expectedGenerics || candidate.Generics is not { } actualGenerics)
        {
            return false;
        }

        if (actual.Length < expected.Length || actual.Skip(expected.Length).Any(p => !p.HasDefault))
        {
            return true;
        }

        HashSet<string> generics = [.. expectedGenerics.Concat(actualGenerics).Select(g => g.Name)];

        // ジェネリックの要件は、型の仮引数の数が同じメソッドで満たす。ジェネリックでない要件は、実引数から決まる型の仮引数だけのメソッドで満たせる。
        if (expectedGenerics.Length > 0
            ? expectedGenerics.Length != actualGenerics.Length && !actualGenerics.Any(g => g.HasDefault) && !expectedGenerics.Any(g => g.HasDefault)
            : actualGenerics.Any(g => !g.HasDefault && !actual.Any(p => p.Tokens.Any(t => t.Text == g.Name))))
        {
            return true;
        }

        for (int i = 0; i < expected.Length; i++)
        {
            (string? from, string? to) = (substitute(expected[i].Type), substitute(actual[i].Type));

            if (from is null || to is null || generics.Contains(from) || generics.Contains(to))
            {
                continue;
            }

            if (actual[i].Direction == "in" ? expected[i].Direction is "in" or "inout" && model.CannotConvert(from, to)
                : actual[i].Direction is "out" or "inout" && actual[i].Direction == expected[i].Direction && model.AreDifferent(from, to))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>組み込みの型に、ファイルの <c>extension</c> が追加したメンバー。解析できない宣言があれば <see langword="null"/>。</summary>
    private static List<Member>? MembersOfBuiltIn(Model model, Declaration declaration)
    {
        Declaration[] extensions = [.. model.Declarations.Where(d => d.IsExtension && (d == declaration || (d.IsPlainTarget && d.Target.Text == declaration.Target.Text)))];
        return extensions.All(e => e.Members is not null) ? [.. extensions.SelectMany(e => e.Members!.Value)] : null;
    }

    /// <summary>宣言の型が持つメンバー。解析できない宣言か、特定できない基底があれば <see langword="null"/>。</summary>
    private static List<Member>? MembersOf(Model model, Declaration declaration, bool blanket)
    {
        if (blanket || declaration.Target.Text is not { } name)
        {
            return declaration.Members?.ToList();
        }

        List<Member> members = [];
        HashSet<string> visited = new(StringComparer.Ordinal);
        string? next = name;

        while (next is not null)
        {
            // 組み込みの型は、標準ライブラリのメンバーで要件を満たしうる。
            if (!visited.Add(next) || model.Find(next) is not { Members: { } own } type)
            {
                return null;
            }

            members.AddRange(own);

            foreach (Declaration extension in model.Declarations.Where(d => d.IsExtension && (d == declaration || (d.IsPlainTarget && d.Target.Text == next))))
            {
                if (extension.Members is not { } added)
                {
                    return null;
                }

                members.AddRange(added);
            }

            next = null;

            foreach (ShaderSyntaxToken inherited in type.Keyword.Text == "enum" ? [] : type.Bases)
            {
                if (model.Find(inherited.Text) is { Keyword.Text: "struct" or "class" })
                {
                    next = inherited.Text;
                }
                else if (model.Find(inherited.Text) is null && !(inherited.Text.StartsWith('I') && !model.IsDeclared(inherited.Text)))
                {
                    return null;
                }
            }
        }

        return members;
    }

    /// <summary>継承の並びから到達する、要件を解析できる利用者のインターフェイスと、報告する位置。</summary>
    /// <remarks>slangc は、インターフェイスの名前を継承の並びに書いた位置で報告する。</remarks>
    private static List<(Declaration Interface, ShaderSyntaxToken At)> InterfacesOf(Model model, Declaration declaration)
    {
        List<(Declaration Interface, ShaderSyntaxToken At)> interfaces = [];
        Queue<ShaderSyntaxToken> pending = new(declaration.Bases);

        while (pending.TryDequeue(out ShaderSyntaxToken? at))
        {
            if (model.Find(at.Text) is not { Keyword.Text: "interface", IsPlainTarget: true, Members: not null } found || interfaces.Any(i => i.Interface == found))
            {
                continue;
            }

            interfaces.Add((found, at));

            foreach (ShaderSyntaxToken inherited in found.Bases)
            {
                pending.Enqueue(inherited);
            }
        }

        return interfaces;
    }
}
