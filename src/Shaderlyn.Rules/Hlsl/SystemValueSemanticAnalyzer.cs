using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Hlsl.Parsing;
using Shaderlyn.Semantics;
using Shaderlyn.Slang;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules;

/// <summary>システム値のセマンティクス (<c>SV_Depth</c> など) が、エントリポイントのステージと向きで使用できるかを検査する (CF0302)。</summary>
/// <remarks>
/// FXC・DXC・slangc で異なる実測表 (<see cref="SystemValueSemantics"/>) をコンパイラごとに選ぶ。
/// ステージと表の組み合わせが判明した場合だけ、引数・戻り値・構造体のフィールドを検査する。
/// パッチ定数関数の戻り値も対象。
/// </remarks>
internal sealed class SystemValueSemanticAnalyzer : SemanticRuleAnalyzer
{
    private static readonly ImmutableHashSet<string> GeometryInputSpecifiers = ["point", "line", "triangle", "lineadj", "triangleadj"];

    private static readonly ImmutableHashSet<string> GeometryStreams = ["PointStream", "LineStream", "TriangleStream"];

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [HlslRuleDescriptors.SystemValueSemanticNotAllowed];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        // 同じ構造体を複数のコードブロックや複数のエントリポイントで使うので、同じ位置に同じ文を重ねて報告しない。
        HashSet<(string, int, string)> reported = [];

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(program).Where(f => f.IsDefinition)];

            foreach ((FunctionDeclarationSyntax function, HlslShaderStage stage) in EntryFunctions(program, functions))
            {
                ImmutableArray<SystemValueCompiler> compilers = CompilersOf(compilation, function, program);

                if (compilers.IsEmpty)
                {
                    continue;
                }

                Checker checker = new(context, compilation, program, stage, compilers, reported);
                checker.CheckFunction(function, functions);
            }
        }
    }

    /// <summary>ステージの分かるエントリポイントの関数を列挙する。</summary>
    /// <param name="program">コードブロック。</param>
    /// <param name="functions">コードブロックの関数の定義。</param>
    /// <returns>関数とステージ。</returns>
    internal static IEnumerable<(FunctionDeclarationSyntax Function, HlslShaderStage Stage)> EntryFunctions(
        AnalyzedProgram program,
        ImmutableArray<FunctionDeclarationSyntax> functions)
    {
        HashSet<FunctionDeclarationSyntax> seen = new(ReferenceEqualityComparer.Instance);

        // ステージを 1 つ指定してコンパイルする場合は、[shader] を付けたほかの関数をエントリポイントとして扱わない。
        foreach (FunctionDeclarationSyntax function in program.Unit.Target is null or { Stage: HlslShaderStage.Library } ? functions : [])
        {
            if (function.Attributes.FirstOrDefault(a => a.Is("shader")) is { ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal] }
                && StageOfAttribute(literal.Text.Trim('"')) is { } stage
                && seen.Add(function))
            {
                yield return (function, stage);
            }

            // [outputtopology] と out vertices などを持つ関数は、[shader("mesh")] が無くてもメッシュシェーダーである (slangc も検査する)。
            if (function.Attributes.Any(a => a.Is("outputtopology"))
                && function.ParameterList.Any(p => p.ModifierTokens.Concat(p.Type.ModifierTokens).Any(t => t.Text is "vertices" or "indices" or "primitives")
                                                   || p.Type.Name is "OutputVertices" or "OutputIndices" or "OutputPrimitives")
                && seen.Add(function))
            {
                yield return (function, HlslShaderStage.Mesh);
            }

            // slangc は、エントリポイントを指定しない場合に、[numthreads] だけを付けた関数もコンパイルする。
            if (program.Tree.Language is SlangLanguageOptions && program.EntryPoints.IsEmpty && function.Body is not null
                && function.Attributes.Any(a => a.Is("numthreads")) && seen.Add(function))
            {
                yield return (function, HlslShaderStage.Compute);
            }
        }

        foreach (ShaderEntryPoint entryPoint in program.EntryPoints)
        {
            // 同じ名前の定義が複数ある (多重定義) と、どれがエントリポイントか決められない。
            if (entryPoint.Stage is { } stage
                && functions.Where(f => f.Name == entryPoint.Name).ToArray() is [var function]
                && seen.Add(function))
            {
                yield return (function, stage);
            }
        }
    }

    /// <summary><c>[shader("…")]</c> のステージの名前から、ステージを返す。レイトレーシングのステージは <see langword="null"/>。</summary>
    internal static HlslShaderStage? StageOfAttribute(string name) => name switch
    {
        "vertex" => HlslShaderStage.Vertex,
        "fragment" or "pixel" => HlslShaderStage.Pixel,
        "compute" => HlslShaderStage.Compute,
        "geometry" => HlslShaderStage.Geometry,
        "hull" => HlslShaderStage.Hull,
        "domain" => HlslShaderStage.Domain,
        "mesh" => HlslShaderStage.Mesh,
        "amplification" or "task" => HlslShaderStage.Amplification,
        _ => null,
    };

    /// <summary>関数をコンパイルするコンパイラ。分からなければ空。</summary>
    internal static ImmutableArray<SystemValueCompiler> CompilersOf(ShaderCompilation compilation, FunctionDeclarationSyntax function, AnalyzedProgram program)
    {
        if (compilation.IsSlang)
        {
            return [SystemValueCompiler.Slang];
        }

        IEnumerable<HlslCompiler> compilers = CompileTargets.Reaching(compilation, function, program).Select(t => t.Dialect.Compiler).ToArray() is { Length: > 0 } reaching
            ? reaching
            : program.Tree.Hlsl().Dialects.Select(d => d.Compiler);

        return [.. compilers.Distinct().Select(c => c == HlslCompiler.Fxc ? SystemValueCompiler.Fxc : SystemValueCompiler.Dxc)];
    }

    /// <summary>1 つのエントリポイントを検査する。</summary>
    private sealed class Checker(
        SyntaxTreeAnalysisContext context,
        ShaderCompilation compilation,
        AnalyzedProgram program,
        HlslShaderStage stage,
        ImmutableArray<SystemValueCompiler> compilers,
        HashSet<(string, int, string)> reported)
    {
        public void CheckFunction(FunctionDeclarationSyntax function, ImmutableArray<FunctionDeclarationSyntax> functions)
        {
            foreach (ParameterSyntax parameter in function.ParameterList)
            {
                CheckParameter(parameter);
            }

            // 戻り値。ハルシェーダーの戻り値は制御点の出力。
            SystemValueShape returned = stage == HlslShaderStage.Hull ? SystemValueShape.OutControlPoint : SystemValueShape.Out;
            CheckSemantics(function.Semantics, function.NameToken, returned, function.ReturnType.Name);
            CheckStruct(function.ReturnType.Name, returned, 0);

            // ハルシェーダーのパッチ定数の関数の戻り値。
            if (stage == HlslShaderStage.Hull
                && function.Attributes.FirstOrDefault(a => a.Is("patchconstantfunc")) is { ArgumentTokens: [{ Kind: ShaderSyntaxKind.StringLiteralToken } literal] }
                && functions.Where(f => f.Name == literal.Text.Trim('"')).ToArray() is [var patchConstant])
            {
                CheckSemantics(patchConstant.Semantics, patchConstant.NameToken, SystemValueShape.OutPatchConstant, patchConstant.ReturnType.Name);
                CheckStruct(patchConstant.ReturnType.Name, SystemValueShape.OutPatchConstant, 0);
            }
        }

        private void CheckParameter(ParameterSyntax parameter)
        {
            string[] modifiers = [.. parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Select(t => t.Text)];

            if (modifiers.Contains("uniform"))
            {
                return;
            }

            bool output = modifiers.Contains("out") || modifiers.Contains("inout");
            bool input = !modifiers.Contains("out");
            string type = parameter.Type.Name;
            string? element = parameter.Type.TemplateArguments.FirstOrDefault(t => t.Kind == ShaderSyntaxKind.IdentifierToken)?.Text;

            switch (stage)
            {
                case HlslShaderStage.Mesh when modifiers.Contains("vertices") || type == "OutputVertices":
                    CheckStruct(type == "OutputVertices" ? element : type, SystemValueShape.OutVertices, 0);
                    return;

                case HlslShaderStage.Mesh when modifiers.Contains("primitives") || type == "OutputPrimitives":
                    CheckStruct(type == "OutputPrimitives" ? element : type, SystemValueShape.OutPrimitives, 0);
                    return;

                case HlslShaderStage.Mesh when modifiers.Contains("indices") || type == "OutputIndices":
                    CheckStruct(type == "OutputIndices" ? element : type, SystemValueShape.OutIndices, 0);
                    return;

                case HlslShaderStage.Mesh or HlslShaderStage.Amplification when modifiers.Contains("payload"):
                    return;

                case HlslShaderStage.Geometry when modifiers.Any(GeometryInputSpecifiers.Contains):
                    CheckStruct(type, SystemValueShape.InArray, 0);
                    CheckSemantics(parameter.Semantics, parameter.NameToken, SystemValueShape.InArray);
                    CheckArray(parameter.Semantics, parameter.NameToken, geometry: true);
                    return;

                case HlslShaderStage.Geometry when GeometryStreams.Contains(type):
                    CheckStruct(element, SystemValueShape.OutStream, 0);
                    return;

                case HlslShaderStage.Hull or HlslShaderStage.Domain when type is "InputPatch" or "OutputPatch":
                    CheckStruct(element, SystemValueShape.InPatch, 0);
                    return;

                case HlslShaderStage.Domain when input && !output && FindStruct(type) is not null:
                    // ドメインシェーダーが構造体で受け取る入力は、パッチ定数。
                    CheckStruct(type, SystemValueShape.InPatchConstant, 0);
                    return;
            }

            if (input)
            {
                CheckSemantics(parameter.Semantics, parameter.NameToken, SystemValueShape.In, parameter.IsArray ? null : type);

                if (parameter.IsArray)
                {
                    CheckArray(parameter.Semantics, parameter.NameToken);
                }

                CheckStruct(type, SystemValueShape.In, 0);
            }

            if (output)
            {
                CheckSemantics(parameter.Semantics, parameter.NameToken, SystemValueShape.Out, parameter.IsArray ? null : type);

                if (parameter.IsArray)
                {
                    CheckArray(parameter.Semantics, parameter.NameToken);
                }

                CheckStruct(type, SystemValueShape.Out, 0);
            }
        }

        /// <summary>構造体のフィールドを検査する。入れ子の構造体と基底の構造体もたどる。</summary>
        private void CheckStruct(string? name, SystemValueShape shape, int depth)
        {
            if (name is null || depth > 8 || FindStruct(name) is not { } declaration)
            {
                return;
            }

            CheckStruct(declaration.BaseTypeName, shape, depth + 1);

            foreach (VariableDeclarationSyntax field in declaration.Fields)
            {
                // このステージのコンパイルに無いフィールド (#if defined(SHADER_STAGE_FRAGMENT) の中など) は見ない。
                if (!_compiled.IsAlways && !compilation.GetConditionMap().IsPossible(compilation.GetEffectiveCondition(field, program).And(_compiled)))
                {
                    continue;
                }

                foreach (VariableDeclaratorSyntax declarator in field.Declarators.Select(d => d.Node).OfType<VariableDeclaratorSyntax>())
                {
                    CheckSemantics(declarator.Semantics, declarator.NameToken, shape, declarator.IsArray ? null : field.Type.Name);

                    if (declarator.IsArray && shape is SystemValueShape.In or SystemValueShape.Out)
                    {
                        CheckArray(declarator.Semantics, declarator.NameToken);
                    }
                }

                CheckStruct(field.Type.Name, shape, depth + 1);
            }
        }

        /// <summary>slangc が知らない名前の <c>SV_</c> のセマンティクスを報告する (E49999)。</summary>
        private bool CheckUnknown(string semantic, ShaderSyntaxToken name)
        {
            if (!compilation.IsSlang
                || SystemValueSemantics.IsKnown(SystemValueCompiler.Slang, semantic)
                || _otherSlangSystemValues.Contains(semantic.ToUpperInvariant().TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9')))
            {
                return false;
            }

            if (name.GetLocation() is { } location && reported.Add((location.FilePath, location.Span.Start, semantic)))
            {
                context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.SystemValueSemanticNotAllowed, location,
                    $"'{semantic}' というシステム値は存在しません", NameOf(SystemValueCompiler.Slang)));
            }

            return true;
        }

        /// <summary>使用できるステージの表には存在しない、slangc のシステム値。</summary>
        private static readonly HashSet<string> _otherSlangSystemValues =
        [
            "SV_BASEINSTANCEID", "SV_CULLPRIMITIVE", "SV_INTERSECTIONATTRIBUTES", "SV_RAYPAYLOAD", "SV_VULKANSAMPLEPOSITION",
            "SV_WAVEINDEX", "SV_WAVELANECOUNT", "SV_WAVELANEINDEX", "SV_DEVICEINDEX", "SV_DRAWINDEX", "SV_BARYCENTRIC",
        ];

        /// <summary>Slang で、配列の値に指定できないシステム値のセマンティクスを検査する (E30701・E30702・E38024)。</summary>
        /// <param name="semantics">セマンティクス。</param>
        /// <param name="name">値の名前。</param>
        /// <param name="geometry">ジオメトリシェーダーの頂点ごとの入力か。構造体のフィールドにはシステム値を指定できる。</param>
        private void CheckArray(ImmutableArray<SemanticSyntax> semantics, ShaderSyntaxToken name, bool geometry = false)
        {
            foreach (SemanticSyntax semantic in compilation.IsSlang ? semantics : [])
            {
                string bare = semantic.Name.ToUpperInvariant().TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');

                if (!_scalarSystemValues.Contains(bare) && !(geometry && bare is "SV_CLIPDISTANCE" or "SV_CULLDISTANCE"))
                {
                    continue;
                }

                string message = geometry
                    ? $"'{semantic.Name}' は、頂点ごとの入力の配列に直接は指定できません。構造体のフィールドに指定してください"
                    : $"'{semantic.Name}' は配列の値に指定できません";

                if (name.GetLocation() is { } location && reported.Add((location.FilePath, location.Span.Start, string.Empty)))
                {
                    context.ReportDiagnostic(Diagnostic.Create(HlslRuleDescriptors.SystemValueSemanticNotAllowed, location, message, NameOf(SystemValueCompiler.Slang)));
                }
            }
        }

        /// <summary>配列の値に指定できないシステム値。</summary>
        private static readonly HashSet<string> _scalarSystemValues =
        [
            "SV_POSITION", "SV_VERTEXID", "SV_INSTANCEID", "SV_PRIMITIVEID", "SV_RENDERTARGETARRAYINDEX", "SV_VIEWPORTARRAYINDEX",
            "SV_COVERAGE", "SV_ISFRONTFACE", "SV_SAMPLEINDEX", "SV_VIEWID", "SV_DEPTH", "SV_BARYCENTRICS", "SV_POINTSIZE",
            "SV_DISPATCHTHREADID", "SV_GROUPID", "SV_GROUPTHREADID", "SV_GROUPINDEX",
        ];

        /// <summary>このステージのエントリポイントをコンパイルする構成の条件。</summary>
        private readonly SymbolCondition _compiled = program.GetStageCondition(stage);

        private StructDeclarationSyntax? FindStruct(string name)
            => program.Structs.FirstOrDefault(s => s.Keyword.Text is "struct" or "class" && s.Name == name);

        private void CheckSemantics(ImmutableArray<SemanticSyntax> semantics, ShaderSyntaxToken name, SystemValueShape shape, string? type = null)
        {
            foreach (SemanticSyntax semantic in semantics)
            {
                if (!semantic.Name.StartsWith("SV_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (CheckUnknown(semantic.Name, name))
                {
                    continue;
                }

                CheckDepth(semantic.Name, name, shape);

                SystemValueCompiler[] rejecting = shape == SystemValueShape.OutIndices
                    ? [.. compilers.Where(c => IsPerPrimitive(c, semantic.Name))]
                    : [.. compilers.Where(c => SystemValueSemantics.IsAllowed(c, stage, shape, semantic.Name) == false)];

                string? newer = rejecting.Length == 0 ? DescribeNewerModel(semantic.Name) : null;

                if (rejecting.Length == 0 && newer is null)
                {
                    CheckType(semantic.Name, name, shape, type);
                    continue;
                }

                if (newer is not null)
                {
                    rejecting = [SystemValueCompiler.Dxc];
                }

                string message = newer ?? Describe(semantic.Name, shape, rejecting);
                Location location = name.GetLocation();

                if (reported.Add((location.FilePath, location.Span.Start, message)))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        HlslRuleDescriptors.SystemValueSemanticNotAllowed,
                        location,
                        message,
                        string.Join("・", rejecting.Select(NameOf))));
                }
            }
        }

        /// <summary>DXC のターゲットのシェーダーモデルが、セマンティクスに対応していない場合の説明。</summary>
        private string? DescribeNewerModel(string semantic)
        {
            if (program.Unit.Target is not { Major: 6, IsOfflineLibrary: false } target || !compilers.Contains(SystemValueCompiler.Dxc))
            {
                return null;
            }

            int minor = semantic.ToUpperInvariant() switch
            {
                "SV_BARYCENTRICS" or "SV_VIEWID" => 1,
                "SV_SHADINGRATE" => 4,
                "SV_STARTVERTEXLOCATION" or "SV_STARTINSTANCELOCATION" => 8,
                _ => 0,
            };

            return target.Minor < minor ? $"'{semantic}' は、シェーダーモデル 6.{minor} 以降で使用できます (6.{target.Minor} でコンパイルします)" : null;
        }

        /// <summary>セマンティクスを、受け取れない型の値に付けていないかを検査する (<c>uint2 id : SV_VertexID</c>・<c>float v : SV_ViewID</c>)。</summary>
        /// <remarks>
        /// 型の表 (<see cref="SystemValueSemantics.IsTypeAllowed"/>) で、コンパイラが型の誤りにした型だけを報告する
        /// (slangc 2026.19 の E30701、DXC 1.8 の「SV_VertexID must be uint.」、FXC の X4555 など)。
        /// 表に無い型 (half・min16uint・構造体など) と、調べていないステージと形は見ない。配列の値も見ない。
        /// FXC と DXC の型は <see cref="EntryPointInterfaceAnalyzer"/> が検査する。
        /// </remarks>
        private void CheckType(string semantic, ShaderSyntaxToken name, SystemValueShape shape, string? type)
        {
            if (type is null || !compilation.IsSlang)
            {
                return;
            }

            SystemValueCompiler[] rejecting = [.. compilers.Where(c => SystemValueSemantics.IsTypeAllowed(c, stage, shape, semantic, type) == false)];

            if (rejecting.Length == 0)
            {
                return;
            }

            string allowed = string.Join(" / ", SystemValueSemantics.AllowedTypes(rejecting[0], stage, shape, semantic).Order(StringComparer.Ordinal));
            string message = $"'{semantic}' は {type} の値に付けられません{(allowed.Length > 0 ? $"。受け取れる型は {allowed} です" : string.Empty)}";
            Location location = name.GetLocation();

            if (reported.Add((location.FilePath, location.Span.Start, message)))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    HlslRuleDescriptors.SystemValueSemanticNotAllowed,
                    location,
                    message,
                    string.Join("・", rejecting.Select(NameOf))));
            }
        }

        /// <summary>このエントリポイントで最初に見つけた深度の出力 (<see cref="CheckDepth"/>)。</summary>
        private string? _depth;

        /// <summary>
        /// ピクセルシェーダーの深度の出力 (<c>SV_Depth</c>・<c>SV_DepthGreaterEqual</c>・<c>SV_DepthLessEqual</c>) が 2 つ以上ないかを検査する。
        /// </summary>
        /// <remarks>
        /// DXC 1.8 は検証の誤り「Pixel Shader only allows one type of depth semantic to be declared」、slangc 2026.19 は E30705 にする。
        /// 仮引数・戻り値・構造体のフィールドをまたいで数え、添字 (<c>SV_Depth0</c>) は除く。FXC (ps_5_0) は誤りにしないので見ない。
        /// </remarks>
        private void CheckDepth(string semantic, ShaderSyntaxToken name, SystemValueShape shape)
        {
            string bare = semantic.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');

            if (stage != HlslShaderStage.Pixel || shape != SystemValueShape.Out || compilation.EmitsSpirv()
                || !(bare.Equals("SV_Depth", StringComparison.OrdinalIgnoreCase)
                     || bare.Equals("SV_DepthGreaterEqual", StringComparison.OrdinalIgnoreCase)
                     || bare.Equals("SV_DepthLessEqual", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            if (_depth is null)
            {
                _depth = semantic;
                return;
            }

            SystemValueCompiler[] rejecting = [.. compilers.Where(c => c != SystemValueCompiler.Fxc)];

            if (rejecting.Length == 0)
            {
                return;
            }

            string message = $"ピクセルシェーダーの深度の出力は 1 つだけです。'{semantic}' が、先の '{_depth}' と重なっています";
            Location location = name.GetLocation();

            if (reported.Add((location.FilePath, location.Span.Start, message)))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    HlslRuleDescriptors.SystemValueSemanticNotAllowed,
                    location,
                    message,
                    string.Join("・", rejecting.Select(NameOf))));
            }
        }

        private string Describe(string semantic, SystemValueShape shape, SystemValueCompiler[] rejecting)
        {
            if (rejecting.All(c => !SystemValueSemantics.IsKnown(c, semantic)))
            {
                return $"'{semantic}' はこのコンパイラでは使用できません。シェーダーモデル 6 以降のセマンティクスです";
            }

            string where = ShapeName(shape);
            string text = $"'{semantic}' は{StageName(stage)}の{where}{(where.EndsWith(')') ? " " : string.Empty)}には使用できません";

            // プリミティブごとの値を頂点やインデックスの出力に書いている (slangc の E30703)。
            if (shape is SystemValueShape.OutVertices or SystemValueShape.OutIndices && rejecting.All(c => IsPerPrimitive(c, semantic)))
            {
                text += "。プリミティブごとの値なので、out primitives の構造体に置いてください";
            }

            return text;
        }

        /// <summary>メッシュシェーダーの out primitives にだけ使用でき、out vertices には使用できない値か。</summary>
        private static bool IsPerPrimitive(SystemValueCompiler compiler, string semantic)
            => SystemValueSemantics.IsAllowed(compiler, HlslShaderStage.Mesh, SystemValueShape.OutPrimitives, semantic) == true
               && SystemValueSemantics.IsAllowed(compiler, HlslShaderStage.Mesh, SystemValueShape.OutVertices, semantic) == false;

        private static string StageName(HlslShaderStage stage) => stage switch
        {
            HlslShaderStage.Vertex => "頂点シェーダー",
            HlslShaderStage.Pixel => "ピクセルシェーダー",
            HlslShaderStage.Compute => "コンピュートシェーダー",
            HlslShaderStage.Geometry => "ジオメトリシェーダー",
            HlslShaderStage.Hull => "ハルシェーダー",
            HlslShaderStage.Domain => "ドメインシェーダー",
            HlslShaderStage.Mesh => "メッシュシェーダー",
            HlslShaderStage.Amplification => "増幅シェーダー",
            _ => stage.ToString(),
        };

        private static string ShapeName(SystemValueShape shape) => shape switch
        {
            SystemValueShape.In => "入力",
            SystemValueShape.Out => "出力",
            SystemValueShape.InArray => "頂点の入力",
            SystemValueShape.OutStream => "ストリームへの出力",
            SystemValueShape.InPatch => "制御点の入力",
            SystemValueShape.OutControlPoint => "制御点の出力",
            SystemValueShape.OutPatchConstant => "パッチ定数の出力",
            SystemValueShape.InPatchConstant => "パッチ定数の入力",
            SystemValueShape.OutVertices => "頂点の出力 (out vertices)",
            SystemValueShape.OutPrimitives => "プリミティブの出力 (out primitives)",
            SystemValueShape.OutIndices => "インデックスの出力 (out indices)",
            _ => shape.ToString(),
        };

        private static string NameOf(SystemValueCompiler compiler) => compiler switch
        {
            SystemValueCompiler.Fxc => "FXC",
            SystemValueCompiler.Dxc => "DXC",
            _ => "slangc",
        };
    }
}
