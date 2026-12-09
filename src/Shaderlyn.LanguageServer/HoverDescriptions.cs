using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Core.Text;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Conditional;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;
using Shaderlyn.Unity;

namespace Shaderlyn.LanguageServer;

// 要素ごとの説明文。
internal static partial class HoverBuilder
{
    // GLSL の組み込み関数の説明に並べる多重定義の数。
    private const int MaxListedOverloads = 8;

    // 型名を説明する。
    // types は型を尋ねる先。
    // name は型名。
    // span は対応する範囲。
    // 説明。
    // 型名の上で「型を判定できません」と答えてはならない。half4 は型であって、型が不明な式ではない。分類が分からない型 (構造体など) でも、型であることは分かる。
    private static HoverResult DescribeType(ShaderTypeSystem types, string name, TextSpan span)
    {
        string body = types.TryDescribeNumeric(name, out ShaderNumericShape shape)
            ? shape.Kind switch
            {
                ShaderNumericKind.Scalar => $"{shape.BaseName} のスカラー",
                ShaderNumericKind.Vector => $"{shape.BaseName} の {shape.Columns} 成分ベクトル",
                ShaderNumericKind.Matrix => $"{shape.BaseName} の {shape.Rows} 行 {shape.Columns} 列の行列",
                _ => "数値型",
            }
            : types.Classify(name) switch
            {
                ShaderTypeClass.Unknown => "型 (構造体、またはこのツールが知らない型)",
                ShaderTypeClass.Sampler => "サンプラ",
                ShaderTypeClass.Buffer => "バッファ",
                { } classified => $"テクスチャ ({classified})",
            };

        return new HoverResult($"```hlsl\n{name}\n```\n\n{body}", span);
    }

    // 変数の宣言を説明する。
    // declarator はカーソルの下にある宣言子。
    // 説明。
    // uniform であるかどうかと、どの定数バッファに入っているかを出す。SRP Batcher が効くかどうかはこの 2 つで決まる。
    private static HoverResult DescribeVariable(
        ShaderCompilation compilation,
        VariableDeclarationSyntax declaration,
        VariableDeclaratorSyntax declarator)
    {
        string type = declaration.Type.Name + (declarator.IsArray ? "[]" : string.Empty);
        string body = $"```hlsl\n{type} {declarator.Name}\n```";

        if (compilation.IsGodot)
        {
            // Godot には定数バッファが無い。uniform と varying は、ヒントと補間の修飾子を添える。
            string[] hints = [.. declarator.Semantics.Select(h => h.Name)];
            string[] modifiers = [.. declaration.ModifierTokens.Select(t => t.Text).Where(t => t is "instance" or "global" or "flat" or "smooth")];
            string kind = declaration.HasModifier("uniform") ? "uniform" : declaration.HasModifier("varying") ? "varying" : declaration.HasModifier("const") ? "定数" : string.Empty;

            if (kind.Length > 0)
            {
                body += $"\n\n{string.Join(" ", modifiers.Append(kind))}"
                        + (hints.Length == 0 ? string.Empty : $" (ヒント: {string.Join(", ", hints)})");
            }
        }
        else if (compilation.TryGetUniform(declarator.Name, out UniformSymbol? uniform))
        {
            body += uniform.ContainingBufferName is { } buffer
                ? $"\n\nuniform (`{buffer}` の中)"
                : "\n\nuniform (定数バッファの外)";
        }

        if (declaration.Type.Name is { Length: > 0 })
        {
            body += $"\n\n型: {DescribeTypeBody(compilation.TypeSystem, declaration.Type.Name)}";
        }

        return new HoverResult(body, declarator.NameToken.Span);
    }

    // 仮引数を説明する。
    // parameter は対象の仮引数。
    // 説明。
    // セマンティクスは何が入ってくるかを決めるため、あわせて出す。
    private static HoverResult DescribeParameter(ParameterSyntax parameter)
    {
        string semantics = parameter.Semantics.IsEmpty
            ? string.Empty
            : " : " + string.Join(" ", parameter.Semantics.Select(s => s.Name));

        return new HoverResult(
            $"```hlsl\n{parameter.Type.Name} {parameter.Name}{semantics}\n```\n\n仮引数",
            parameter.NameToken.Span);
    }

    // 関数の宣言を説明する。
    // 説明。
    private static HoverResult DescribeFunction(FunctionDeclarationSyntax function)
        => new(
            $"```hlsl\n{FormatSignature(function)}\n```\n\n関数",
            function.NameToken.Span);

    // 関数の形を 1 行で表す。
    // 組み立てた文字列。
    private static string FormatSignature(FunctionDeclarationSyntax function)
    {
        string parameters = string.Join(
            ", ", function.ParameterList.Select(p => $"{p.Type.Name} {p.Name}"));

        return $"{function.ReturnType.Name} {function.Name}({parameters})";
    }

    // 構造体の宣言を説明する。
    // structure は対象の構造体。
    // nameToken は構造体の名前のトークン。
    // 説明。
    // フィールドの一覧を出す。型を辿るときに最初に見たいものである。
    private static HoverResult DescribeStruct(StructDeclarationSyntax structure, ShaderSyntaxToken nameToken)
    {
        IEnumerable<string> fields = structure.Members
            .OfType<VariableDeclarationSyntax>()
            .SelectMany(m => m.Variables.Select(v => $"    {m.Type.Name} {v.Name};"));

        return new HoverResult(
            $"```hlsl\nstruct {structure.Name}\n{{\n{string.Join("\n", fields)}\n}}\n```",
            nameToken.Span);
    }

    // 定数バッファの宣言を説明する。
    // buffer は対象の定数バッファ。
    // nameToken は定数バッファの名前のトークン。
    // 説明。
    private static HoverResult DescribeConstantBuffer(
        ShaderCompilation compilation,
        ConstantBufferDeclarationSyntax buffer,
        ShaderSyntaxToken nameToken)
    {
        int members = buffer.Members.OfType<VariableDeclarationSyntax>().Sum(m => m.Variables.Count());

        string note = compilation.GetUnity()?.Profile.MaterialConstantBufferName is { } material
                      && string.Equals(buffer.Name, material, StringComparison.Ordinal)
            ? $"\n\n{compilation.GetUnity()?.Profile.DisplayName} がマテリアルの値に使用する定数バッファ。"
              + "ここに入っていない uniform があると SRP Batcher が無効になる。"
            : string.Empty;

        return new HoverResult(
            $"```hlsl\nCBUFFER_START({buffer.Name})\n```\n\n定数バッファ ({members} 件の uniform){note}",
            nameToken.Span);
    }

    // GLSL の組み込み関数の多重定義を並べる。
    // types は木の言語のバージョンとステージの型システム。
    // name は関数の名前。
    // argumentTypes は呼び出しの実引数の型。合う形を先に並べる。
    // 説明の Markdown。
    // 実引数の型と合う形、拡張の型 (16 ビットの型など) を使わない形、拡張の要らない形の順に並べる (SignatureHelpBuilder.OrderBuiltins)。
    // そうした形で数十になる関数があるので、決まった数までにする。
    private static string DescribeGlslBuiltin(GlslTypeSystem types, string name, IReadOnlyList<string?> argumentTypes)
    {
        GlslBuiltinFunction[] overloads = [.. SignatureHelpBuilder.OrderBuiltins(types.Builtins.GetFunctions(name), argumentTypes)];
        IEnumerable<string> forms = overloads
            .Take(MaxListedOverloads)
            .Select(f => $"{f.ReturnType} {name}({string.Join(", ", f.Parameters.Select((p, i) => f.WritesBack[i] ? $"out {p}" : p))})");
        string rest = overloads.Length > MaxListedOverloads ? $"\n\nほかに {overloads.Length - MaxListedOverloads} 個の形がある。" : string.Empty;
        string extensions = overloads.All(f => !f.Extensions.IsEmpty)
            ? $"\n\n使用するには拡張が必要 ({string.Join(", ", overloads.SelectMany(f => f.Extensions).Distinct(StringComparer.Ordinal).Take(3))})。"
            : string.Empty;

        return $"```hlsl\n{string.Join("\n", forms)}\n```\n\n組み込み関数{rest}{extensions}";
    }

    // 呼び出しの対象を説明する。
    // binder は式の型を求める束縛器。型と組み込みは、この木の言語のバージョンのもの (ExpressionTypeBinder.TypeSystem) を使う。
    // program は対象のコードブロック。
    // identifier は呼び出しの対象となっている識別子。
    // 説明。
    // コンストラクタは型である。half4(1, 0, 0, 0) の half4 を「型が不明な式」として扱ってはならない。
    private static HoverResult DescribeCallee(ExpressionTypeBinder binder, AnalyzedProgram program, IdentifierExpressionSyntax identifier)
    {
        ShaderTypeSystem types = binder.TypeSystem;
        string name = identifier.Name;

        if (types.IsBuiltInTypeName(name))
        {
            HoverResult type = DescribeType(types, name, identifier.Span);
            return type with { Markdown = type.Markdown + "\n\nこの位置ではコンストラクタとして使用されている。" };
        }

        // 実際の宣言が見つかるなら、そこから仮引数を取り出す。
        // 「引数 1 個」では、何を渡せばよいのかが分からない。
        List<string> declared = FindDeclaredSignatures(program, name);

        if (declared.Count > 0)
        {
            string note = declared.Count > 1
                ? "\n\n同じ名前の宣言が複数ある。実引数の個数で絞れない場合、戻り値の型は主張しない。"
                : string.Empty;

            return new HoverResult(
                $"```hlsl\n{string.Join("\n", declared)}\n```\n\n宣言されている関数{note}", identifier.Span);
        }

        if (program.FunctionSignatures.TryGetValue(name, out var signatures) && !signatures.IsEmpty)
        {
            // 宣言そのものを取り出せなかった場合の控え。
            // マクロで組み立てられた関数などがここに来る。
            string forms = string.Join(
                "\n", signatures.Select(s => $"{s.ReturnType} {name}(引数 {DescribeArity(s)})"));

            string note = signatures.Length > 1
                ? "\n\n同じ名前の宣言が複数ある。実引数の個数で絞れない場合、戻り値の型は主張しない。"
                : string.Empty;

            return new HoverResult($"```hlsl\n{forms}\n```\n\n宣言されている関数{note}", identifier.Span);
        }

        // Godot も組み込み関数の多重定義の表 (Godot のソースから作ったもの) を持つ。
        if (types is GodotTypeSystem godot && godot.Functions.TryGetValue(name, out ImmutableArray<GodotBuiltinFunction> godotOverloads))
        {
            ExpressionTypeEvaluator godotEvaluator = binder.GetEvaluatorFor(identifier);
            string?[] godotArguments = identifier.Parent is InvocationExpressionSyntax godotInvocation
                ? [.. godotInvocation.ArgumentExpressions.Select(godotEvaluator.Evaluate)]
                : [];
            return new HoverResult(DescribeGodotBuiltin(name, godotOverloads, godotArguments), identifier.Span);
        }

        // GLSL は組み込み関数の多重定義の表を持つので、形を並べる。
        if (types is GlslTypeSystem glsl && !glsl.Builtins.GetFunctions(name).IsEmpty)
        {
            ExpressionTypeEvaluator evaluator = binder.GetEvaluatorFor(identifier);
            string?[] arguments = identifier.Parent is InvocationExpressionSyntax invocation
                ? [.. invocation.ArgumentExpressions.Select(evaluator.Evaluate)]
                : [];
            return new HoverResult(DescribeGlslBuiltin(glsl, name, arguments), identifier.Span);
        }

        return types.GetResultShape(name) != IntrinsicResultRule.Unknown
               || types.GetTextureMethodReturnType(name) != TextureMethodReturnType.Unknown
            ? new HoverResult($"```hlsl\n{name}\n```\n\n組み込み関数", identifier.Span)
            : new HoverResult(
                $"```hlsl\n{name}\n```\n\n宣言が見つからない。"
                + "include が解決できていないか、マクロとして定義されている可能性がある。",
                identifier.Span);
    }

    // 呼び出された関数の宣言を探し、仮引数まで含めた形を組み立てる。
    // program は対象のコードブロック。
    // name は関数の名前。
    // 見つかった形。無い場合は空。
    // 引数の個数だけでは、何を渡せばよいか分からない。TransformObjectToHClip(引数 1 個) と言われても、渡すのが float3 なのか float4 なのかが分からない。
    // 構文木には取り込んだヘッダの宣言も入っているので、そこから取り出す。
    // 同じ形が複数回現れることがある。プロトタイプ宣言と定義の両方が書かれている場合や、ヘッダを複数の経路で取り込んでいる場合である。同じ文字列は 1 度だけ出す。
    private static List<string> FindDeclaredSignatures(AnalyzedProgram program, string name)
    {
        List<string> forms = [];

        foreach (SyntaxNode node in program.Tree.Root.DescendantNodesAndSelf())
        {
            if (node is not FunctionDeclarationSyntax function || function.Name != name)
            {
                continue;
            }

            string form = FormatSignature(function);

            if (!forms.Contains(form, StringComparer.Ordinal))
            {
                forms.Add(form);
            }
        }

        return forms;
    }

    // 関数が受け取れる引数の個数を表す。
    // signature は対象の形。
    // 組み立てた文字列。
    private static string DescribeArity(FunctionSignature signature)
        => signature.MinimumArguments == signature.MaximumArguments
            ? $"{signature.MinimumArguments} 個"
            : $"{signature.MinimumArguments}〜{signature.MaximumArguments} 個";

    // 値を表す式を説明する。
    // binder は型の評価器を用意する束縛器。
    // 説明。
    // ここだけが「型を判定できません」と答えてよい場所である。値を表す式について型が分からないことは、型を根拠にするルールが何も報告しないことと直結している。
    // ただし、そう答える前に構成ごとの型を試す。同じ名前を条件ごとに違う型で宣言するのは普通の書き方であり、1 本の木では型が決まらなくても、構成を決めれば決まる。
    // 診断はすでにそうしている (ExpressionTypeBinder.EnumerateAssumptions(ShaderSyntaxNode, ExpressionSyntax, ConditionMap))。
    // ホバーだけが「判定できません」と答えると、指摘が出ない理由を調べる利用者を誤った方向へ導く。
    private static HoverResult DescribeExpression(
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        ExpressionSyntax expression)
    {
        string text = Shorten(compilation.Text.ToString(expression.Span));

        string body = binder.GetEvaluatorFor(expression).Evaluate(expression) is { } type
            ? $"型: **`{type}`**"
            : DescribeTypeByConfiguration(compilation, binder, expression)
              ?? "**型を判定できません。**\n\n"
                 + "型を根拠にするルールは、この式について何も報告しません。";

        // 宣言の無い名前が組み込み変数 (GLSL の gl_FragCoord など) なら、そう添える。
        if (expression is IdentifierExpressionSyntax identifier
            && binder.TypeSystem is GlslTypeSystem glsl
            && binder.ResolveName(identifier).Kind == DeclaredNameKind.NotFound
            && glsl.Builtins.GetVariable(identifier.Name) is { } builtin)
        {
            body += $"\n\n組み込み変数 ({builtin.Storage}{(builtin.Extensions.IsEmpty ? string.Empty : $"、{string.Join(" か ", builtin.Extensions)} が必要")})";
        }

        // Godot の組み込みの変数と定数 (ALBEDO、TIME、PI)。どの関数で使えるかと、書き込めるかを添える。
        if (expression is IdentifierExpressionSyntax godotName
            && binder.TypeSystem is GodotTypeSystem godot
            && binder.ResolveName(godotName).Kind == DeclaredNameKind.NotFound
            && godot.FindBuiltinVariable(godotName.Name, EnclosingFunction(godotName)) is { } variable)
        {
            string where = variable.Function switch
            {
                "constants" => "どこでも使用できる",
                "global" => "どの関数でも使用できる",
                { } stage => $"{stage} 関数で使用できる",
            };
            body += $"\n\n{CompletionBuilder.DescribeGodotBuiltin(variable)} ({where})";
        }

        return new HoverResult($"```hlsl\n{text}\n```\n\n{body}", expression.Span);
    }

    // ノードを囲む関数の名前。関数の外なら null。
    // 関数の名前。
    private static string? EnclosingFunction(SyntaxNode node)
    {
        for (SyntaxNode? current = node; current is not null; current = current.Parent)
        {
            if (current is FunctionDeclarationSyntax function)
            {
                return function.Name;
            }
        }

        return null;
    }

    // Godot の組み込み関数の多重定義を並べる。
    // name は関数の名前。
    // overloads は多重定義。
    // argumentTypes は呼び出しの実引数の型。合う形を先に並べる。
    // 説明の Markdown。
    private static string DescribeGodotBuiltin(string name, ImmutableArray<GodotBuiltinFunction> overloads, IReadOnlyList<string?> argumentTypes)
    {
        GodotBuiltinFunction[] ordered = [.. SignatureHelpBuilder.OrderGodotBuiltins(overloads, argumentTypes)];
        IEnumerable<string> forms = ordered.Take(MaxListedOverloads).Select(SignatureHelpBuilder.FormatGodotBuiltin);
        string rest = ordered.Length > MaxListedOverloads ? $"\n\nほかに {ordered.Length - MaxListedOverloads} 個の形がある。" : string.Empty;
        string highEnd = overloads.All(f => f.HighEnd)
            ? "\n\nhigh-end の関数。Compatibility のレンダラーでは使用できない (Forward+ と Mobile で使用できる)。"
            : string.Empty;
        string[] stages = [.. GodotBuiltins.Instance.StageFunctions.Where(f => f.Function.Name == name).Select(f => f.StageFunction).Distinct(StringComparer.Ordinal)];
        string stage = stages.Length > 0 ? $"\n\n{string.Join(" と ", stages)} 関数の中でだけ使用できる。" : string.Empty;

        return $"```hlsl\n{string.Join("\n", forms)}\n```\n\n組み込み関数{rest}{highEnd}{stage}";
    }

    // 構成ごとに型を求めて説明する。
    // binder は型の評価器を用意する束縛器。
    // 説明。構成を決めても型が分からない場合は null。
    // どの構成でも型が分かるときだけ答える。一部の構成しか分からない状態で型を並べると、並んでいない構成が「存在しない」のか「分からなかった」のか区別が付かない。
    // どの構成でも同じ型になるなら、構成を並べない。float と float3 のどちらで宣言されていても a.x は float であり、その事実に構成の一覧は要らない。
    private static string? DescribeTypeByConfiguration(
        ShaderCompilation compilation,
        ExpressionTypeBinder binder,
        ExpressionSyntax expression)
    {
        ConditionMap conditions = compilation.GetConditionMap();
        List<(SymbolCondition Condition, string Type)> found = [];

        foreach (SymbolCondition assumption in binder.EnumerateAssumptions(expression, expression, conditions))
        {
            if (binder.GetEvaluatorFor(expression, assumption, conditions).Evaluate(expression) is not { } type)
            {
                return null;
            }

            found.Add((assumption, type));
        }

        if (found.Count == 0)
        {
            return null;
        }

        string[] types = [.. found.Select(f => f.Type).Distinct(StringComparer.Ordinal)];

        if (types.Length == 1)
        {
            return $"型: **`{types[0]}`**\n\n"
                   + "宣言は構成によって変わりますが、型はどの構成でも同じです。";
        }

        return "**型は構成によって変わります。**\n\n"
               + string.Join(
                   "\n",
                   found.Select(f => $"- {(f.Condition.IsAlways ? "既定" : $"`{f.Condition}`")} のとき **`{f.Type}`**"));
    }

    // 型の分類を短く表す。
    // types は型を尋ねる先。
    // name は型名。
    // 組み立てた文字列。
    private static string DescribeTypeBody(ShaderTypeSystem types, string name)
    {
        HoverResult described = DescribeType(types, name, default);
        int separator = described.Markdown.LastIndexOf("\n\n", StringComparison.Ordinal);

        return separator < 0 ? name : described.Markdown[(separator + 2)..];
    }

    // 表示できる長さに整えて返す。
    // 表示する文字列。
    private static string Shorten(string text)
    {
        string flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length <= 80 ? flat : flat[..80] + "…";
    }
}
