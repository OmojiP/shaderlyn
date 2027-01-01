using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics.Analysis;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>関数の属性 (<c>[numthreads]</c>・<c>[domain]</c> など) の、引数の数・種類・値と、属性を付ける場所の誤りを報告する (HL0704)。</summary>
/// <remarks>
/// 規則は DXC 1.10 と FXC 10.1 の実測に基づく。DXC は呼び出していない関数の属性も検査し、FXC はエントリポイントの属性だけを検査する。
/// 属性の有無、ステージ、リテラルで指定した大きさは HL0214、<c>[WaveSize]</c> は HL0214、文の属性どうしの関係は HL0603 が報告する。
/// </remarks>
internal sealed class FunctionAttributeAnalyzer : HlslNodeAnalyzer
{
    private enum ArgumentKind
    {
        Any,
        Text,
        Integer,
        Number,
        ClipPlane,
    }

    /// <param name="Minimum">引数の数の下限。</param>
    /// <param name="Maximum">引数の数の上限。</param>
    /// <param name="Kind">引数の種類。</param>
    /// <param name="Choices">指定できる文字列。空の場合は検査しない。</param>
    /// <param name="FunctionOnly">DXC が、関数以外の宣言に付けると誤りにするか。</param>
    private sealed record Form(int Minimum, int Maximum, ArgumentKind Kind = ArgumentKind.Any, bool FunctionOnly = true, params string[] Choices);

    /// <summary>DXC が引数を検査する属性。DXC は属性の名前の大文字と小文字を区別しない。</summary>
    private static readonly FrozenDictionary<string, Form> Forms = new Dictionary<string, Form>
    {
        ["domain"] = new(1, 1, ArgumentKind.Text, true, "tri", "quad", "isoline"),
        ["partitioning"] = new(1, 1, ArgumentKind.Text, true, "integer", "fractional_even", "fractional_odd", "pow2"),
        ["outputtopology"] = new(1, 1, ArgumentKind.Text, true, "point", "line", "triangle", "triangle_cw", "triangle_ccw"),
        ["patchconstantfunc"] = new(1, 1, ArgumentKind.Text),
        ["outputcontrolpoints"] = new(1, 1, ArgumentKind.Integer),
        ["maxtessfactor"] = new(1, 1, ArgumentKind.Number),
        ["maxvertexcount"] = new(1, 1, ArgumentKind.Integer),
        ["instance"] = new(1, 1, ArgumentKind.Integer),
        ["numthreads"] = new(3, 3, ArgumentKind.Integer),
        ["clipplanes"] = new(1, 6, ArgumentKind.ClipPlane),
        ["earlydepthstencil"] = new(0, 0),
        ["shader"] = new(1, 1, ArgumentKind.Text),
        ["rootsignature"] = new(1, 1, ArgumentKind.Text),
        ["wavesize"] = new(0, int.MaxValue, ArgumentKind.Integer),
        ["nodelaunch"] = new(1, 1, ArgumentKind.Text),
        ["nodeisprogramentry"] = new(0, 0),
        ["nodelocalrootargumentstableindex"] = new(1, 1, ArgumentKind.Integer),
        ["nodedispatchgrid"] = new(3, 3, ArgumentKind.Integer),
        ["nodemaxdispatchgrid"] = new(3, 3, ArgumentKind.Integer),
        ["nodemaxrecursiondepth"] = new(1, 1, ArgumentKind.Integer),
        ["nodeshareinputof"] = new(1, 2, ArgumentKind.Text),
        ["experimental"] = new(2, 2),
        ["nodeid"] = new(1, 2, ArgumentKind.Text, FunctionOnly: false),
        ["maxrecords"] = new(1, 1, ArgumentKind.Integer, FunctionOnly: false),
        ["nodearraysize"] = new(1, 1, ArgumentKind.Integer, FunctionOnly: false),
        ["noinline"] = new(0, 0, FunctionOnly: false),
        ["loop"] = new(0, 0, FunctionOnly: false),
        ["fastopt"] = new(0, 0, FunctionOnly: false),
        ["branch"] = new(0, 0, FunctionOnly: false),
        ["flatten"] = new(0, 0, FunctionOnly: false),
        ["call"] = new(0, 0, FunctionOnly: false),
        ["forcecase"] = new(0, 0, FunctionOnly: false),
        ["allow_uav_condition"] = new(0, 0, FunctionOnly: false),
        ["unroll"] = new(0, 1, FunctionOnly: false),
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>FXC が、ステージのエントリポイントで引数を検査する属性。</summary>
    private static readonly FrozenDictionary<HlslShaderStage, string[]> FxcAttributes = new Dictionary<HlslShaderStage, string[]>
    {
        [HlslShaderStage.Hull] = ["domain", "partitioning", "outputtopology", "patchconstantfunc", "outputcontrolpoints"],
        [HlslShaderStage.Domain] = ["domain"],
        [HlslShaderStage.Geometry] = ["maxvertexcount"],
        [HlslShaderStage.Compute] = ["numthreads"],
    }.ToFrozenDictionary();

    /// <inheritdoc/>
    protected override DiagnosticDescriptor Descriptor => HlslRuleDescriptors.InvalidFunctionAttribute;

    /// <inheritdoc/>
    protected override void Check(ShaderSyntaxNode node, Scope scope)
    {
        switch (node)
        {
            case FunctionDeclarationSyntax function when function.Parent is not TemplateDeclarationSyntax:
                foreach (AttributeSyntax attribute in function.Attributes)
                {
                    if (attribute.Is("RootSignature")
                        && function.Attributes.FirstOrDefault(a => a.Is("shader")) is { ArgumentTokens: [{ } kind] }
                        && kind.Text.Trim('"') is "raygeneration" or "intersection" or "anyhit" or "closesthit" or "miss" or "callable")
                    {
                        scope.Report(function, attribute.NameToken, HlslCompilerSet.Dxc,
                            $"{kind.Text.Trim('"')} シェーダーに [RootSignature] は付けられません。GlobalRootSignature か LocalRootSignature のサブオブジェクトを宣言してください");
                    }

                    CheckArguments(attribute, function, function, scope);
                }

                if (function.Attributes.FirstOrDefault(a => a.Is("noinline")) is { } kept && scope.Compilers.HasFlag(HlslCompilerSet.Dxc) && FindUnsupportedSignature(function, scope) is { } unsupported)
                {
                    scope.Report(function, kept.NameToken, HlslCompilerSet.Dxc, $"[noinline] を付けた関数の{unsupported}");
                }

                break;

            case FunctionDeclarationSyntax { Attributes: [{ } attribute, ..] } function:
                scope.Report(function, attribute.NameToken, HlslCompilerSet.Dxc, "template の関数に、属性は付けられません");
                break;

            case ParameterSyntax { Attributes.IsEmpty: false } parameter:
                CheckDeclaration(parameter, parameter.Attributes, acceptedByFxc: false, scope);
                break;

            case LocalDeclarationStatementSyntax { LeadingAttributes.IsEmpty: false } local:
                CheckDeclaration(local, local.LeadingAttributes, acceptedByFxc: true, scope);
                break;

            case StatementSyntax { LeadingAttributes.IsEmpty: false } statement:
                foreach (AttributeSyntax attribute in statement.LeadingAttributes.Where(IsRejectedOnStatement))
                {
                    scope.Report(statement, attribute.NameToken, HlslCompilerSet.Dxc, $"[{attribute.Name}] は関数の属性なので、文には付けられません");
                }

                break;

            // DXC は、HLSL の属性ではない payload を、組み込みの語として扱う。
            case StructDeclarationSyntax structure when structure.Attributes.FirstOrDefault(a => a.Name == "payload") is { } misspelled:
                scope.Report(node, misspelled.NameToken, HlslCompilerSet.Dxc, "構造体に [payload] は付けられません。ペイロードの構造体には [raypayload] を付けてください");
                break;

            case StructDeclarationSyntax { LeadingAttributes: [{ } attribute, ..], Declarators.IsEmpty: true }:
                scope.Report(node, attribute.NameToken, HlslCompilerSet.Both, "構造体の宣言の前に、属性は付けられません");
                break;

            case EnumDeclarationSyntax { LeadingAttributes: [{ } attribute, ..] }:
                scope.Report(node, attribute.NameToken, HlslCompilerSet.Both, "列挙型の宣言の前に、属性は付けられません");
                break;

            case NamespaceDeclarationSyntax { LeadingAttributes: [{ } attribute, ..] }:
                scope.Report(node, attribute.NameToken, HlslCompilerSet.Both, "名前空間の宣言の前に、属性は付けられません");
                break;

            case VariableDeclarationSyntax { LeadingAttributes.IsEmpty: false } or ConstantBufferDeclarationSyntax { LeadingAttributes.IsEmpty: false }
                or TypedefDeclarationSyntax { LeadingAttributes.IsEmpty: false } or StructDeclarationSyntax { LeadingAttributes.IsEmpty: false }:
                CheckDeclaration(node, ((DeclarationSyntax)node).LeadingAttributes, acceptedByFxc: false, scope);
                break;
        }
    }

    /// <summary>DXC が文に付けられない属性か。</summary>
    private static bool IsRejectedOnStatement(AttributeSyntax attribute)
        => Forms.GetValueOrDefault(attribute.Name) is { FunctionOnly: true }
           || attribute.Name.ToLowerInvariant() is "noinline" or "nodeid" or "nodetrackrwinputsharing" or "maxrecordssharedwith"
           || (attribute.ArgumentTokens.IsEmpty && attribute.Name.ToLowerInvariant() is "allowsparsenodes" or "unboundedsparsenodes" or "raypayload");

    /// <summary>展開しない関数として出力できない、仮引数か戻り値の説明。</summary>
    /// <remarks>
    /// 使用しない仮引数は DXC が取り除くため、報告しない。ただし、多次元の配列は使用しない場合も誤りになる。
    /// ライブラリでは、数値のベクトルと構造体を受け渡しできる。
    /// </remarks>
    private static string? FindUnsupportedSignature(FunctionDeclarationSyntax function, Scope scope)
    {
        if (function.Body is not { } body || !scope.IsUsed(function)
            || (!scope.Program.EntryPoints.IsDefaultOrEmpty && scope.Program.EntryPoints.Any(e => e.Name == function.Name)))
        {
            return null;
        }

        bool isLibrary = scope.Program.Unit.Target is { Stage: HlslShaderStage.Library };
        bool usesResult = HlslConstantEvaluator.CallsTo(scope.Program, function.Name).Any(c => c.Parent is not ExpressionStatementSyntax);

        foreach (ParameterSyntax parameter in function.ParameterList)
        {
            string type = parameter.Type.Name;

            if (type.StartsWith("RW", StringComparison.Ordinal) && ResourceElementTypeAnalyzer.IsResource(type) || type is "AppendStructuredBuffer" or "ConsumeStructuredBuffer")
            {
                if (usesResult)
                {
                    return $"戻り値を使用する場合、仮引数 '{parameter.Name}' に、書き込めるリソース ({type}) は使用できません。リソースをグローバル変数として参照するか、戻り値を void にしてください";
                }

                continue;
            }

            if (parameter.ArrayDimensions > 1)
            {
                return $"仮引数 '{parameter.Name}' に、多次元の配列は使用できません";
            }

            if (!body.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == parameter.Name))
            {
                continue;
            }

            if (type == "ConstantBuffer" || HoldsResource(type, 0) || (ResourceElementTypeAnalyzer.IsResource(type) && (parameter.IsArray || CallCompatibility.IsWriteback(parameter))))
            {
                return $"仮引数 '{parameter.Name}' に、{(type == "ConstantBuffer" ? "ConstantBuffer" : parameter.IsArray ? "リソースの配列" : CallCompatibility.IsWriteback(parameter) ? "out と inout のリソース" : "リソースを含む構造体")}は使用できません";
            }

            if (!isLibrary && IsComposite(type))
            {
                return $"仮引数 '{parameter.Name}' に、{type} は使用できません。ライブラリ以外では、スカラーだけを受け渡しできます";
            }
        }

        string returned = function.ReturnType.Name;

        return ResourceElementTypeAnalyzer.IsResource(returned) || HoldsResource(returned, 0) ? "戻り値に、リソースは使用できません"
            : scope.Compilation.TypeSystem.TryDescribeNumeric(returned, out ShaderNumericShape shape) && shape.Kind == ShaderNumericKind.Matrix ? $"戻り値に、行列 ({returned}) は使用できません"
            : !isLibrary && IsComposite(returned) ? $"戻り値に、{returned} は使用できません。ライブラリ以外では、スカラーだけを受け渡しできます"
            : null;

        bool IsComposite(string name)
            => scope.Compilation.TypeSystem.TryDescribeNumeric(name, out ShaderNumericShape value) ? value.Kind != ShaderNumericKind.Scalar
                : scope.Program.Structs.FirstOrDefault(s => s.Name == name) is { } structure && structure.Fields.Any();

        bool HoldsResource(string name, int depth)
            => depth < 8 && scope.Program.Structs.FirstOrDefault(s => s.Name == name) is { } structure
               && structure.Fields.Any(f => ResourceElementTypeAnalyzer.IsResource(f.Type.Name) || f.Type.Name == "__builtin_LinAlgMatrix" || HoldsResource(f.Type.Name, depth + 1));
    }

    /// <summary>関数以外の宣言に付けた属性を検査する。</summary>
    private static void CheckDeclaration(ShaderSyntaxNode node, ImmutableArray<AttributeSyntax> attributes, bool acceptedByFxc, Scope scope)
    {
        foreach (AttributeSyntax attribute in attributes)
        {
            bool functionOnly = Forms.GetValueOrDefault(attribute.Name) is { FunctionOnly: true };

            if (functionOnly || !acceptedByFxc)
            {
                scope.Report(
                    node,
                    attribute.NameToken,
                    (functionOnly ? HlslCompilerSet.Dxc : HlslCompilerSet.None) | (acceptedByFxc ? HlslCompilerSet.None : HlslCompilerSet.Fxc),
                    functionOnly ? $"[{attribute.Name}] を付けられるのは関数だけです" : "属性を付けられるのは、関数と文だけです");
            }

            if (!functionOnly)
            {
                CheckArguments(attribute, node, null, scope);
            }
        }
    }

    /// <summary>属性の引数のうち、式の先頭に書けない演算子と、演算子を挟まずに並ぶ値を返す。</summary>
    private static IEnumerable<ShaderSyntaxToken> FindMalformed(ImmutableArray<ShaderSyntaxToken> argument)
    {
        if (argument[0].Kind is ShaderSyntaxKind.AsteriskToken or ShaderSyntaxKind.SlashToken or ShaderSyntaxKind.PercentToken or ShaderSyntaxKind.EqualsToken)
        {
            yield return argument[0];
        }

        for (int i = 1; i < argument.Length; i++)
        {
            if (argument[i].Kind == ShaderSyntaxKind.NumericLiteralToken && argument[i - 1].Kind is ShaderSyntaxKind.NumericLiteralToken or ShaderSyntaxKind.IdentifierToken)
            {
                yield return argument[i];
            }
        }
    }

    /// <summary>属性の引数を検査する。</summary>
    /// <param name="attribute">属性。</param>
    /// <param name="node">属性を付けた宣言。</param>
    /// <param name="function">属性を付けた関数。関数以外の宣言の場合は <see langword="null"/>。</param>
    /// <param name="scope">検査する木。</param>
    private static void CheckArguments(AttributeSyntax attribute, ShaderSyntaxNode node, FunctionDeclarationSyntax? function, Scope scope)
    {
        string name = attribute.Name.ToLowerInvariant();
        ImmutableArray<ImmutableArray<ShaderSyntaxToken>> arguments = EntryPointInterfaceAnalyzer.SplitArguments(attribute);

        if (attribute.OpenParen is not null && arguments.IsEmpty && function is not null)
        {
            // 引数を省略できない属性は、下の引数の数の検査で両方のコンパイラについて報告する。
            if (Forms.GetValueOrDefault(name) is not { Minimum: > 0 })
            {
                scope.Report(node, attribute.NameToken, HlslCompilerSet.Fxc, $"[{attribute.Name}()] には引数が必要です。引数を省略する場合は、括弧も省略してください");
                return;
            }
        }

        // DXC は、認識しない属性の引数を解析しない。
        HlslCompilerSet evaluating = Forms.ContainsKey(name) ? HlslCompilerSet.Both : HlslCompilerSet.Fxc;

        if (arguments.Any(a => a.IsEmpty))
        {
            scope.Report(node, attribute.NameToken, evaluating, $"[{attribute.Name}] の引数の間に、値のない ',' があります");
            return;
        }

        if (arguments.SelectMany(FindMalformed).FirstOrDefault() is { } malformed)
        {
            scope.Report(node, attribute.NameToken, evaluating, $"[{attribute.Name}] の引数が式になっていません。'{malformed.Text}' の位置を確認してください");
            return;
        }

        if (!Forms.TryGetValue(name, out Form? form))
        {
            return;
        }

        Lazy<HlslShaderStage?> stage = new(() => function is null ? null : StageOf(function, scope));

        if (arguments.Length < form.Minimum || arguments.Length > form.Maximum)
        {
            // リテラルだけの引数の数は、HL0214 (エントリポイントの numthreads と earlydepthstencil) か HL0702 (ノードの大きさ) が報告する。
            bool onlyLiterals = attribute.ArgumentTokens.All(t => t.Kind is ShaderSyntaxKind.NumericLiteralToken or ShaderSyntaxKind.CommaToken);

            if ((name == "earlydepthstencil" && function is { IsDefinition: true })
                || (name == "numthreads" && onlyLiterals && stage.Value is HlslShaderStage.Compute or HlslShaderStage.Mesh or HlslShaderStage.Amplification)
                || (name is "nodedispatchgrid" or "nodemaxdispatchgrid" && onlyLiterals && function is not null))
            {
                return;
            }

            string expected = form.Maximum == 0 ? "引数は指定できません"
                : form.Minimum == form.Maximum ? $"{form.Minimum} 個の値を指定してください ({arguments.Length} 個を指定しています)"
                : $"{form.Minimum} 個以上 {form.Maximum} 個以下の値を指定してください ({arguments.Length} 個を指定しています)";
            bool isEmptyList = attribute.OpenParen is not null && arguments.IsEmpty && function is not null;
            scope.Report(node, attribute.NameToken, HlslCompilerSet.Dxc | (isEmptyList || IsCheckedByFxc() ? HlslCompilerSet.Fxc : HlslCompilerSet.None), $"[{attribute.Name}] には、{expected}");
            return;
        }

        switch (form.Kind)
        {
            case ArgumentKind.Text:
                CheckText(arguments[0]);
                break;

            case ArgumentKind.Integer:
                CheckIntegers();
                break;

            case ArgumentKind.Number:
                CheckNumber(arguments[0]);
                break;

            case ArgumentKind.ClipPlane:
                foreach (ImmutableArray<ShaderSyntaxToken> argument in arguments)
                {
                    if (argument is [{ Kind: ShaderSyntaxKind.StringLiteralToken }])
                    {
                        scope.Report(node, attribute.NameToken, HlslCompilerSet.Dxc, "[clipplanes] に文字列は指定できません");
                        break;
                    }

                    if (ExpressionOf(argument) is { } plane && FindClipPlaneError(plane, scope) is { } message)
                    {
                        scope.Report(node, attribute.NameToken, HlslCompilerSet.Dxc | (stage.Value == HlslShaderStage.Vertex && IsClipPlaneRejectedByFxc(plane, scope) ? HlslCompilerSet.Fxc : HlslCompilerSet.None), message);
                        break;
                    }
                }

                break;
        }

        // FXC が引数を検査する、エントリポイントの属性か。FXC は属性の名前の大文字と小文字を区別する。
        bool IsCheckedByFxc() => stage.Value is { } entry && FxcAttributes.TryGetValue(entry, out string[]? names) && names.Contains(attribute.Name);

        ExpressionSyntax? ExpressionOf(ImmutableArray<ShaderSyntaxToken> argument) => HlslTokenExpression.Create(argument, node, scope.IsNumeric);

        void CheckText(ImmutableArray<ShaderSyntaxToken> argument)
        {
            if (argument.All(t => t.Kind == ShaderSyntaxKind.StringLiteralToken && t.Text.StartsWith('"')))
            {
                string value = string.Concat(argument.Select(t => t.Text.Trim('"')));

                // エントリポイントの値の誤りは HL0214 が報告する。
                if (form.Choices.Length > 0 && !form.Choices.Contains(value, StringComparer.Ordinal)
                    && !(argument.Length == 1 && stage.Value is HlslShaderStage.Hull or HlslShaderStage.Domain && name != "outputtopology")
                    && !(argument.Length == 1 && stage.Value is HlslShaderStage.Hull))
                {
                    scope.Report(node, attribute.NameToken, HlslCompilerSet.Dxc, $"[{attribute.Name}(\"{value}\")] は指定できません。{string.Join("・", form.Choices.Select(c => $"\"{c}\""))} のどれかを指定してください");
                }

                return;
            }

            // 名前だけの引数は、コンパイル時に定義されるマクロの可能性がある。
            if (argument is [{ Kind: ShaderSyntaxKind.IdentifierToken }])
            {
                return;
            }

            scope.Report(node, attribute.NameToken, HlslCompilerSet.Dxc | (IsCheckedByFxc() ? HlslCompilerSet.Fxc : HlslCompilerSet.None), $"[{attribute.Name}] には、文字列を指定してください");
        }

        void CheckNumber(ImmutableArray<ShaderSyntaxToken> argument)
        {
            if (argument is [{ Kind: ShaderSyntaxKind.NumericLiteralToken } literal])
            {
                if ((scope.Types.LiteralOf(literal) ?? scope.Binder.GetFloatingLiteral(literal)) is { } value and (< 1 or > 64) && stage.Value == HlslShaderStage.Hull)
                {
                    scope.Report(node, attribute.NameToken, HlslCompilerSet.Dxc | (value is > 0 and < 1 ? HlslCompilerSet.Fxc : HlslCompilerSet.None), $"[{attribute.Name}({literal.Text})] は指定できません。1 以上 64 以下の値を指定してください");
                }

                return;
            }

            if (argument is [{ Kind: ShaderSyntaxKind.IdentifierToken }] && !IsDeclaredVariable(ExpressionOf(argument), scope))
            {
                return;
            }

            scope.Report(node, attribute.NameToken, HlslCompilerSet.Dxc, $"[{attribute.Name}] には、数値のリテラルを指定してください。計算式と定数の名前は使用できません");
        }

        void CheckIntegers()
        {
            // リテラルの値は、エントリポイントでは HL0214 が、ノードでは HL0702 が検査する。
            bool isSimple = arguments.All(a => a is [{ Kind: ShaderSyntaxKind.NumericLiteralToken }] or [{ Kind: ShaderSyntaxKind.MinusToken }, { Kind: ShaderSyntaxKind.NumericLiteralToken }]);
            double?[] values = new double?[arguments.Length];

            for (int i = 0; i < arguments.Length; i++)
            {
                IntegerArgument argument = ClassifyInteger(arguments[i], ExpressionOf(arguments[i]), node, scope);
                values[i] = argument.Value;

                if (argument.Problem is not { } problem || (isSimple && name == "numthreads" && stage.Value is HlslShaderStage.Compute or HlslShaderStage.Mesh or HlslShaderStage.Amplification))
                {
                    continue;
                }

                HlslCompilerSet rejecting = (argument.RejectedByDxc ? HlslCompilerSet.Dxc : HlslCompilerSet.None)
                    | (argument.RejectedByFxc && (IsCheckedByFxc() || (attribute.Name == "instance" && argument.IsVariable && stage.Value == HlslShaderStage.Geometry)) ? HlslCompilerSet.Fxc : HlslCompilerSet.None);

                if (rejecting != HlslCompilerSet.None)
                {
                    scope.Report(node, attribute.NameToken, rejecting, $"[{attribute.Name}] {problem}");

                    if (rejecting.HasFlag(HlslCompilerSet.Dxc))
                    {
                        return;
                    }
                }
            }

            if (values.Any(v => v is null))
            {
                return;
            }

            double first = values[0]!.Value;

            switch (name)
            {
                case "outputcontrolpoints" when first is < 1 or > 32 && !(arguments[0].Length == 1 && isSimple && scope.Types.LiteralOf(arguments[0][0]) is not null && stage.Value == HlslShaderStage.Hull):
                    scope.Report(node, attribute.NameToken, HlslCompilerSet.Dxc, $"[{attribute.Name}] の値は {first:0} になります。1 以上 32 以下の整数を指定してください");
                    break;

                case "maxvertexcount" when first is < 0 or > 1024 && !(arguments[0].Length == 1 && isSimple) && stage.Value == HlslShaderStage.Geometry:
                    scope.Report(node, attribute.NameToken, HlslCompilerSet.Dxc, $"[{attribute.Name}] の値は {first:0} になります。1 以上 1024 以下の整数を指定してください");
                    break;

                case "instance" when first is < 1 or > 32 && stage.Value == HlslShaderStage.Geometry && !scope.Compilation.EmitsSpirv():
                    bool isInteger = scope.Constants.Evaluate(ExpressionOf(arguments[0])!) is { IsInteger: true };
                    scope.Report(node, attribute.NameToken, HlslCompilerSet.Dxc | (isInteger ? HlslCompilerSet.Fxc : HlslCompilerSet.None), $"[{attribute.Name}] の値は {first:0} になります。1 以上 32 以下の整数を指定してください");
                    break;

                // シェーダーモデル 4 のコンピュートシェーダーは、スレッドの数の上限が小さい。
                case "numthreads" when scope.Program.Unit.Target is { Stage: HlslShaderStage.Compute, Major: 4 } && stage.Value is HlslShaderStage.Compute
                    && values.All(v => v >= 1) && values[2] <= 64 && values[0] * values[1] * values[2] is > 768 and <= 1024:
                    scope.Report(node, attribute.NameToken, HlslCompilerSet.Fxc, "シェーダーモデル 4 では、[numthreads] の 3 つの値の積を 768 以下にしてください");
                    break;

                case "numthreads" when !isSimple && stage.Value is HlslShaderStage.Compute && (values.Any(v => v < 1) || values[2] > 64 || values[0] * values[1] * values[2] > 1024):
                    scope.Report(node, attribute.NameToken, HlslCompilerSet.Both, $"[{attribute.Name}] の値は {string.Join(", ", values)} になります。どの値も 1 以上、z は 64 以下、3 つの積は 1024 以下にしてください");
                    break;
            }
        }
    }

    /// <summary>関数をエントリポイントとしてコンパイルするステージ。エントリポイントでない場合は <see langword="null"/>。</summary>
    private static HlslShaderStage? StageOf(FunctionDeclarationSyntax function, Scope scope)
    {
        ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(scope.Program.Tree.Root.Declarations).Where(f => f.IsDefinition)];

        foreach ((FunctionDeclarationSyntax entry, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(scope.Program, functions))
        {
            if (ReferenceEquals(entry, function))
            {
                return stage;
            }
        }

        return null;
    }

    /// <param name="Problem">整数の定数でない理由。整数の定数か、不明な場合は <see langword="null"/>。</param>
    /// <param name="RejectedByDxc">DXC が誤りにするか。</param>
    /// <param name="RejectedByFxc">FXC がエントリポイントで誤りにするか。</param>
    /// <param name="IsVariable">値が変数に依存するか、負になるか。</param>
    /// <param name="Value">DXC が使用する値。不明な場合は <see langword="null"/>。</param>
    private readonly record struct IntegerArgument(string? Problem, bool RejectedByDxc, bool RejectedByFxc, bool IsVariable, double? Value);

    /// <summary>整数を指定する引数を分類する。</summary>
    private static IntegerArgument ClassifyInteger(ImmutableArray<ShaderSyntaxToken> tokens, ExpressionSyntax? expression, ShaderSyntaxNode node, Scope scope)
    {
        const string NotConstant = "には、整数の定数を指定してください";

        if (tokens is [{ Kind: ShaderSyntaxKind.StringLiteralToken } text])
        {
            return text.Text.StartsWith('"') ? new(NotConstant, true, true, false, null) : default;
        }

        if (expression is null)
        {
            return default;
        }

        if (ArraySizeAnalyzer.DependsOnVariable(expression, node, scope))
        {
            return new($"{NotConstant}。変数の値は使用できません", true, true, true, null);
        }

        HlslConstant? value = scope.Constants.Evaluate(expression);

        // 条件演算子と論理演算子は、評価しない側の式が検査されない。
        if (!expression.DescendantNodesAndSelf().Any(n => n is ConditionalExpressionSyntax or BinaryExpressionSyntax { OperatorToken.Text: "&&" or "||" })
            && expression.DescendantNodesAndSelf().Any(n => IsNotIntegerConstant(n, scope)))
        {
            return new($"{NotConstant}。配列とベクトルの要素、浮動小数点数の変数、関数は使用できません", true, value is { IsInteger: false }, false, null);
        }

        if (value is not { Form: not HlslConstantForm.Propagated } known)
        {
            return default;
        }

        if (!known.IsInteger)
        {
            // DXC は、浮動小数点数の値を 0 として扱う。
            return new($"{NotConstant}。浮動小数点数の値は使用できません", false, true, false, 0);
        }

        if (IsBoolean(expression, scope))
        {
            // DXC は、true を符号付きの 1 ビットの整数とみなすため、-1 になる。
            return new($"{NotConstant}。bool の値は使用できません", false, true, false, known.Value != 0 ? -1 : 0);
        }

        return known.Value < 0 ? new("に負の値は指定できません", false, true, true, known.Value) : new(null, false, false, false, known.Value);
    }

    private static bool IsNotIntegerConstant(SyntaxNode node, Scope scope) => node switch
    {
        ElementAccessExpressionSyntax => true,
        MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } => true,
        IdentifierExpressionSyntax identifier when scope.Binder.ResolveName(identifier) is { Candidates.IsDefaultOrEmpty: true }
            => !scope.Compilation.GetFunctionDeclarations(identifier.Name, scope.Program).IsDefaultOrEmpty,
        IdentifierExpressionSyntax identifier => scope.Binder.ResolveName(identifier).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false }, Type.TypeName: { } type }]
            && scope.Compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape)
            && shape.Kind == ShaderNumericKind.Scalar
            && type is "float" or "half" or "double" or "min16float" or "min10float" or "float16_t" or "float32_t" or "float64_t",
        InvocationExpressionSyntax { TargetName: { } name } => !scope.IsNumeric(name) && !scope.Compilation.GetFunctionDeclarations(name, scope.Program).IsDefaultOrEmpty,
        _ => false,
    };

    private static bool IsBoolean(ExpressionSyntax expression, Scope scope) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsBoolean(parenthesized.Expression, scope),
        PrefixUnaryExpressionSyntax { OperatorToken.Text: "!" } => true,
        BinaryExpressionSyntax { OperatorToken.Text: "==" or "!=" or "<" or ">" or "<=" or ">=" or "&&" or "||" } => true,
        LiteralExpressionSyntax { Token.Text: "true" or "false" } or IdentifierExpressionSyntax { Name: "true" or "false" } => true,
        CastExpressionSyntax { Type.Name: "bool" } or InvocationExpressionSyntax { TargetName: "bool" } => true,
        IdentifierExpressionSyntax identifier => scope.Binder.ResolveName(identifier).Candidates is [{ Type.TypeName: "bool" }],
        _ => false,
    };

    private static bool IsDeclaredVariable(ExpressionSyntax? expression, Scope scope)
        => expression is IdentifierExpressionSyntax { Name: "true" or "false" }
           || (expression is IdentifierExpressionSyntax identifier && !scope.Binder.ResolveName(identifier).Candidates.IsDefaultOrEmpty);

    /// <summary>DXC が <c>[clipplanes]</c> に指定できない式を探す。</summary>
    private static string? FindClipPlaneError(ExpressionSyntax plane, Scope scope)
    {
        const string Place = "[clipplanes] に指定できるのは、グローバル変数、そのメンバー、配列の要素だけです";

        bool? isReference = IsReference(plane);

        if (isReference is null)
        {
            return null;
        }

        if (isReference == false)
        {
            return Place;
        }

        if (HasVariableIndex(plane, scope))
        {
            return "[clipplanes] に指定した配列の添字は、数値の定数にしてください";
        }

        return scope.Types.TypeOf(plane) is { } type
            && (type.IsArray
                || ResourceElementTypeAnalyzer.IsResource(type.Name)
                || scope.Binder.IsStructType(type.Name)
                || (type.Name is not ("float2" or "float3" or "float4") && scope.Compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape)
                    && (shape.Kind != ShaderNumericKind.Vector || !type.Name.StartsWith("float", StringComparison.Ordinal))
                    && !type.Name.StartsWith("vector", StringComparison.Ordinal)))
            ? $"[clipplanes] には float4 の値を指定してください ({type} を指定しています)"
            : null;

        // 名前を解決できない場合は、判定しない。
        bool? IsReference(ExpressionSyntax expression)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    return IsReference(parenthesized.Expression);

                case IdentifierExpressionSyntax { Name: "true" or "false" }:
                    return false;

                case IdentifierExpressionSyntax identifier:
                    return scope.Binder.ResolveName(identifier).Candidates is [{ Declarator: VariableDeclaratorSyntax { Initializer: var initializer, Parent: VariableDeclarationSyntax declaration } }]
                        ? initializer is null || !(HasModifier(declaration, "static") && HasModifier(declaration, "const"))
                        : null;

                case MemberAccessExpressionSyntax { DotToken.Kind: ShaderSyntaxKind.DotToken } member:
                    return IsReference(member.Target) is not { } reference ? null
                        : !reference ? false
                        : scope.Types.TypeOf(member.Target) is not { IsArray: false } owner ? null
                        : scope.Binder.IsStructType(owner.Name) ? true
                        : scope.IsNumeric(owner.Name) ? false : null;

                case ElementAccessExpressionSyntax element:
                    return IsReference(element.Target) is not { } target ? null
                        : !target ? false
                        : scope.Types.TypeOf(element.Target) is not { } indexed ? null
                        : indexed.IsArray ? true
                        : scope.IsNumeric(indexed.Name) ? false : null;

                case LiteralExpressionSyntax or BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or ConditionalExpressionSyntax or InvocationExpressionSyntax or CastExpressionSyntax:
                    return false;

                default:
                    return null;
            }
        }

        static bool HasModifier(VariableDeclarationSyntax declaration, string modifier)
            => declaration.HasModifier(modifier) || declaration.Type.ModifierTokens.Any(t => t.Text == modifier);
    }

    private static bool HasVariableIndex(ExpressionSyntax plane, Scope scope)
        => plane.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>().Any(e => ArraySizeAnalyzer.DependsOnVariable(e.Index, plane.Parent as ShaderSyntaxNode ?? plane, scope));

    /// <summary>FXC が頂点シェーダーで誤りにする <c>[clipplanes]</c> の式か。</summary>
    private static bool IsClipPlaneRejectedByFxc(ExpressionSyntax plane, Scope scope) => plane switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsClipPlaneRejectedByFxc(parenthesized.Expression, scope),
        BinaryExpressionSyntax or ConditionalExpressionSyntax => true,
        InvocationExpressionSyntax { TargetName: { } name } invocation => scope.IsNumeric(name)
            ? invocation.ArgumentExpressions.All(a => a is LiteralExpressionSyntax)
            : !scope.Compilation.GetFunctionDeclarations(name, scope.Program).IsDefaultOrEmpty,
        ElementAccessExpressionSyntax => HasVariableIndex(plane, scope),
        _ => false,
    };
}
