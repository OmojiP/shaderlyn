using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Environments;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>設定ファイルの <c>slang: target</c> のコンパイル先で使用できない型の宣言と、エントリポイントの入出力を検査する (SG0411)。</summary>
/// <remarks>関数と型の機能の不足は <see cref="SlangTargetSupportAnalyzer"/> が検査する。</remarks>
internal sealed partial class SlangTargetDeclarationAnalyzer : SemanticRuleAnalyzer
{
    private const int MaximumDepth = 8;
    private static readonly Regex VectorPattern = new(@"(?<![A-Za-z0-9_])(?:vector<)?(u?int(?:8|16|64)_t)(?:[2-4](?![0-9A-Za-z_])|,[2-4]>)", RegexOptions.CultureInvariant);

    /// <inheritdoc/>
    protected override bool AnalyzesSlang => true;

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [SlangRuleDescriptors.UnsupportedDeclaration];

    /// <inheritdoc/>
    protected override void Analyze(SyntaxTreeAnalysisContext context, ShaderCompilation compilation)
    {
        if (!compilation.IsSlang || compilation.Environment is not SlangEnvironment { Target: { } target })
        {
            return;
        }

        HashSet<ShaderSyntaxToken> reported = new(ReferenceEqualityComparer.Instance);

        foreach (AnalyzedProgram program in compilation.Programs)
        {
            Checker checker = new(compilation, program, target, Report);

            switch (target)
            {
                case "cuda" or "ptx":
                    checker.CheckMultisampledTextures();
                    checker.CheckHitAttributes();
                    break;

                case "torch":
                    checker.CheckTorchEntries();
                    checker.CheckBoundKernels();
                    break;

                case "metal":
                    checker.CheckMultisampledWrites();
                    checker.CheckParameterBlocks();
                    checker.CheckSubpassInputs();
                    checker.CheckRayTracingEntries();
                    checker.CheckMatrixDivisions();
                    checker.CheckMeshOutputWrites();
                    checker.CheckComponentAtomics();
                    checker.CheckScalars(["double"]);
                    break;

                case "cpp":
                    checker.CheckRayTracingEntries();
                    checker.CheckThreadCounts();
                    break;

                case "hlsl" or "dxil":
                    checker.CheckThreadCounts();
                    break;

                case "wgsl":
                    checker.CheckBufferArrays();
                    checker.CheckMatrixDivisions();
                    checker.CheckThreadCounts();
                    checker.CheckVectorElements();
                    checker.CheckRayTracingEntries();
                    checker.CheckStorageFormats();
                    checker.CheckScalars(["int8_t", "uint8_t", "int16_t", "uint16_t", "double"]);
                    break;

                case "spirv":
                    checker.CheckVaryings();
                    checker.CheckShaderRecords();
                    checker.CheckTessellationFactors();
                    checker.CheckPointerSpaces();
                    break;

                case "glsl":
                    checker.CheckShaderRecords();
                    checker.CheckTessellationFactors();
                    break;
            }

            checker.CheckIntrinsics();
        }

        void Report(ShaderSyntaxToken? token, string message)
        {
            if (token is not null && compilation.IsReportable(token) && token.GetLocation() is { } location && reported.Add(token))
            {
                context.ReportDiagnostic(Diagnostic.Create(SlangRuleDescriptors.UnsupportedDeclaration, location, message));
            }
        }
    }

    private sealed partial class Checker
    {
        private readonly ShaderCompilation _compilation;
        private readonly AnalyzedProgram _program;
        private readonly string _target;
        private readonly Action<ShaderSyntaxToken?, string> _report;
        private readonly SlangTypeContents _types;
        private readonly VariableDeclarationSyntax[] _globals;
        private readonly FunctionDeclarationSyntax[] _functions;
        private readonly Lazy<HashSet<FunctionDeclarationSyntax>> _reached;

        public Checker(ShaderCompilation compilation, AnalyzedProgram program, string target, Action<ShaderSyntaxToken?, string> report)
        {
            _compilation = compilation;
            _program = program;
            _target = target;
            _report = report;
            _types = new SlangTypeContents(program);
            _globals = [.. program.Tree.Root.Declarations.OfType<VariableDeclarationSyntax>()];
            _functions = [.. program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>()];
            _reached = new Lazy<HashSet<FunctionDeclarationSyntax>>(Reach);
        }

        /// <summary>CUDA のマルチサンプルのテクスチャ (E55215)。使用していない宣言も誤りになる。</summary>
        public void CheckMultisampledTextures()
        {
            foreach (VariableDeclarationSyntax global in _globals)
            {
                Check(global, 0);

                foreach (TypeSyntax argument in global.Type.DescendantNodesAndSelf().OfType<TypeSyntax>())
                {
                    CheckFields(argument, 0);
                }

                // 型引数のトークン (ConstantBuffer<Params> の Params)。
                foreach (ShaderSyntaxToken token in global.Type.DescendantTokens().Skip(1))
                {
                    CheckStructure(token.Text, 0);
                }
            }

            void Check(VariableDeclarationSyntax variable, int depth)
            {
                if (variable.Type is { IsPointer: false, NestedTypeTokens.IsEmpty: true }
                    && variable.Type.NameToken.Text is "Texture2DMS" or "Texture2DMSArray" or "RWTexture2DMS" or "RWTexture2DMSArray")
                {
                    _report(variable.Variables.FirstOrDefault()?.NameToken, $"{variable.Type.NameToken.Text} は、コンパイル先 {_target} では使用できません。");
                }

                CheckFields(variable.Type, depth);
            }

            void CheckFields(TypeSyntax type, int depth) => CheckStructure(type.NameToken.Text, depth);

            void CheckStructure(string name, int depth)
            {
                if (depth <= MaximumDepth && _types.Find(name) is { Keyword.Text: "struct" } structure)
                {
                    foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static")))
                    {
                        Check(field, depth + 1);
                    }
                }
            }
        }

        /// <summary>Metal の、マルチサンプルのテクスチャの一部の成分への書き込み (E41404)。</summary>
        public void CheckMultisampledWrites()
        {
            foreach (AssignmentExpressionSyntax assignment in _functions.SelectMany(f => f.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()))
            {
                if (assignment.Left is MemberAccessExpressionSyntax { Target: ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax texture } element }
                    && element.Index.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any()
                    && FindGlobal(texture.Name) is { } global && global.Declaration.Type.NameToken.Text is "RWTexture2DMS" or "RWTexture2DMSArray" && IsReached(assignment))
                {
                    _report(FindGlobal(texture.Name)?.Name, $"'{texture.Name}' に書き込んでいますが、コンパイル先 metal では、マルチサンプルのテクスチャに書き込めません。");
                }
            }
        }

        /// <summary>Metal の <c>ParameterBlock</c> の中の、リソースを含む <c>ConstantBuffer</c> と <c>SubpassInput</c> (E56101・E56109)。</summary>
        public void CheckParameterBlocks()
        {
            foreach (VariableDeclarationSyntax global in _globals.Where(g => g.Type.NameToken.Text == "ParameterBlock"))
            {
                ShaderSyntaxToken[] argument = [.. global.Type.DescendantTokens().Skip(2)];

                if (argument.Length < 2 || !IsUsed(global))
                {
                    continue;
                }

                argument = argument[..^1];

                if (_types.Contains(argument, n => n is "SubpassInput" or "SubpassInputMS"))
                {
                    _report(global.Variables.FirstOrDefault()?.NameToken, "コンパイル先 metal では、ParameterBlock の中で SubpassInput を使用できません。ParameterBlock の外で宣言してください。");
                }
                else if (NestsResources(argument, 0))
                {
                    _report(global.Variables.FirstOrDefault()?.NameToken, "コンパイル先 metal では、ParameterBlock の中で、リソースを含む ConstantBuffer を使用できません。ConstantBuffer の代わりに ParameterBlock を使用してください。");
                }
            }
        }

        private bool NestsResources(ShaderSyntaxToken[] type, int depth)
        {
            if (depth > MaximumDepth || type.Length == 0)
            {
                return false;
            }

            if (type[0].Text == "ConstantBuffer")
            {
                return type.Length > 3 && _types.Contains(type[2..^1], n => SlangTypeContents.IsShaderResource(n) || n is "SamplerState" or "SamplerComparisonState");
            }

            return type.Length == 1 && _types.Find(type[0].Text) is { Keyword.Text: "struct" } structure
                   && structure.Fields.Where(f => !f.HasModifier("static")).Any(f => NestsResources([.. f.Type.DescendantTokens()], depth + 1));
        }

        /// <summary>Metal の、フラグメントシェーダーのエントリポイント以外の関数での <c>SubpassInput</c> の使用 (E56108)。</summary>
        public void CheckSubpassInputs()
        {
            SlangExecutedCode executed = new(_compilation, _program);

            foreach (VariableDeclarationSyntax global in _globals.Where(g => g.Type.NameToken.Text is "SubpassInput" or "SubpassInputMS"))
            {
                foreach (VariableDeclaratorSyntax variable in global.Variables)
                {
                    if (References(variable.Name).Any(r => HlslConstantEvaluator.FunctionOf(r) is { } function && !executed.IsEntry(function) && !IsInlined(function)))
                    {
                        _report(variable.NameToken, $"コンパイル先 metal では、SubpassInput '{variable.Name}' を、フラグメントシェーダーのエントリポイントだけで使用できます。読み取った値を関数に渡してください。");
                    }
                }
            }
        }

        /// <summary>レイトレーシングの引数を受け渡せないコンパイル先の、エントリポイント (E39032)。</summary>
        public void CheckRayTracingEntries()
        {
            foreach (FunctionDeclarationSyntax function in _functions)
            {
                if (function.Attributes.FirstOrDefault(a => a.Is("shader")) is { ArgumentTokens: [{ } stage] }
                    && stage.Text.Trim('"') is "callable" or "closesthit" or "anyhit" or "miss"
                    && (function.ParameterList.Any() || function.ReturnType.Name != "void"))
                {
                    _report(function.NameToken, $"コンパイル先 {_target} では、{stage.Text.Trim('"')} シェーダー '{function.Name}' の引数と戻り値を使用できません。");
                }
            }
        }

        /// <summary>Metal と WGSL の、行列での割り算 (E56102)。</summary>
        public void CheckMatrixDivisions()
        {
            ExpressionTypeBinder binder = _compilation.GetExpressionTypeBinder(_program);

            foreach (ShaderSyntaxNode node in _reached.Value.SelectMany(f => f.DescendantNodesAndSelf().OfType<ShaderSyntaxNode>()))
            {
                (ExpressionSyntax Right, ShaderSyntaxToken Operator)? division = node switch
                {
                    BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.SlashToken } binary => (binary.Right, binary.OperatorToken),
                    AssignmentExpressionSyntax { OperatorToken.Text: "/=" } assignment => (assignment.Right, assignment.OperatorToken),
                    _ => null,
                };

                // 使用しない変数の初期値は、検査の前に取り除かれる。
                if (division is not { } found || binder.GetEvaluatorFor(found.Right).Evaluate(found.Right) is not { } type
                    || !_compilation.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape) || shape.Kind != ShaderNumericKind.Matrix
                    || (node.FirstAncestorOrDefault<VariableDeclaratorSyntax>() is { } variable
                        && !HlslConstantEvaluator.FunctionOf(node)!.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => i.Name == variable.Name)))
                {
                    continue;
                }

                _report(found.Operator, $"コンパイル先 {_target} では、行列 ({type}) で割れません。成分ごとに割るか、逆数を掛けてください。");
            }
        }

        /// <summary>特殊化定数の <c>[numthreads]</c> (E55205)。</summary>
        public void CheckThreadCounts()
        {
            HashSet<string> constants = [.. _globals.Where(g => SlangDeclarationAnalyzer.IsSpecializationConstant(_program.Tree.PreprocessResult.Tokens, g)).SelectMany(g => g.Variables).Select(v => v.Name)];

            foreach (AttributeSyntax attribute in _functions.SelectMany(f => f.Attributes).Where(a => a.Is("numthreads")))
            {
                if (attribute.ArgumentTokens.FirstOrDefault(t => constants.Contains(t.Text)) is { } constant)
                {
                    _report(attribute.NameToken, $"コンパイル先 {_target} では、[numthreads] に特殊化定数 '{constant.Text}' を使用できません。");
                }
            }
        }

        /// <summary>PyTorch の、本体が存在しない <c>[TorchEntryPoint]</c> の関数 (E55103)。</summary>
        public void CheckTorchEntries()
        {
            foreach (FunctionDeclarationSyntax function in _program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => !f.IsDefinition && f.Attributes.Any(a => a.Name == "TorchEntryPoint")))
            {
                _report(function.NameToken, $"コンパイル先 {_target} では、[TorchEntryPoint] を付けた関数 '{function.Name}' に本体が必要です。");
            }
        }

        /// <summary>Python から呼び出す関数を作成する <c>[AutoPyBindCUDA]</c> のカーネルの、CUDA の型に対応しない仮引数 (E56001)。</summary>
        public void CheckBoundKernels()
        {
            foreach (FunctionDeclarationSyntax function in _program.Tree.Root.DescendantNodesAndSelf().OfType<FunctionDeclarationSyntax>().Where(f => f.Attributes.Any(a => a.Name == "AutoPyBindCUDA") && f.Attributes.Any(a => a.Name == "CudaKernel")))
            {
                foreach (ParameterSyntax parameter in function.ParameterList)
                {
                    if (parameter.NameToken is { } name && (parameter.Type.IsPointer || parameter.Type.NameToken.Text is "String" or "NativeString" or "Ptr" || SlangTypeContents.IsShaderResource(parameter.Type.NameToken.Text)
                        || parameter.Type.NameToken.Text is "SamplerState" or "SamplerComparisonState"))
                    {
                        _report(name, $"[AutoPyBindCUDA] を付けたカーネル '{function.Name}' の仮引数 '{parameter.Name}' に、{parameter.Type.NameToken.Text} は使用できません。TensorView か数値の型を使用してください。");
                    }
                }
            }
        }

        /// <summary>WGSL の、8・16・64 ビットの整数のベクトル (E38203)。</summary>
        /// <remarks>定数バッファは、使用したメンバーの型にかかわらず、宣言したすべてのメンバーを検査する。</remarks>
        public void CheckVectorElements()
        {
            foreach (ConstantBufferDeclarationSyntax buffer in _program.Tree.Root.DescendantNodesAndSelf().OfType<ConstantBufferDeclarationSyntax>().Where(b => b.NameToken is not null))
            {
                VariableDeclarationSyntax[] members = [.. buffer.Members.OfType<VariableDeclarationSyntax>()];

                if (members.Select(m => SmallVectorOf(m.Type, 0)).FirstOrDefault(e => e is not null) is { } element
                    && members.Where(m => m.Variables.Any(v => References(v.Name).Any())).ToArray() is { Length: > 0 } used)
                {
                    // 使用したメンバーの型が原因の場合は、使用した位置に報告する。
                    (IdentifierExpressionSyntax Use, string Element)[] causes =
                    [
                        .. used.Select(m => (Member: m, Element: SmallVectorOf(m.Type, 0))).Where(m => m.Element is not null)
                            .SelectMany(m => m.Member.Variables.SelectMany(v => References(v.Name)).Select(u => (u, m.Element!))),
                    ];

                    foreach ((IdentifierExpressionSyntax cause, string found) in causes)
                    {
                        _report(cause.Identifier, $"コンパイル先 wgsl では、'{cause.Name}' の型のベクトルの要素に {found} を使用できません。");
                    }

                    if (causes.Length > 0)
                    {
                        continue;
                    }

                    _report(buffer.NameToken!, $"コンパイル先 wgsl では、'{buffer.NameToken!.Text}' のメンバーのベクトルの要素に {element} を使用できません。");
                }
            }

            foreach (VariableDeclarationSyntax global in _program.Tree.Root.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>().Where(v => v.Parent is CompilationUnitSyntax))
            {
                if (SmallVectorOf(global.Type, 0) is not { } element)
                {
                    continue;
                }

                foreach (IdentifierExpressionSyntax use in global.Variables.SelectMany(v => References(v.Name)))
                {
                    _report(use.Identifier, $"コンパイル先 wgsl では、'{use.Name}' の型のベクトルの要素に {element} を使用できません。");
                }
            }
        }

        /// <summary>型・型引数・構造体のフィールドに含まれる、WGSL で使用できないベクトルの要素の型。</summary>
        private string? SmallVectorOf(TypeSyntax type, int depth)
        {
            string text = string.Concat(type.DescendantTokens().Where(t => !type.ModifierTokens.Contains(t)).Select(t => t.Text));

            if (VectorPattern.Match(text) is { Success: true } match)
            {
                return match.Groups[1].Value;
            }

            string[] names = type.TemplateArguments.IsDefaultOrEmpty ? [type.Name] : [.. type.TemplateArguments.Where(t => t.Kind == ShaderSyntaxKind.IdentifierToken).Select(t => t.Text)];
            return depth > 8 ? null : _program.Tree.Root.DescendantNodesAndSelf().OfType<StructDeclarationSyntax>()
                .Where(s => names.Contains(s.Name) && s.GenericParameterTokens.IsDefaultOrEmpty)
                .SelectMany(s => s.Fields)
                .Where(f => !f.ModifierTokens.Any(t => t.Text is "static" or "const"))
                .Select(f => SmallVectorOf(f.Type, depth + 1))
                .FirstOrDefault(e => e is not null);
        }

        /// <summary>WGSL の、バッファの配列 (E56105)。</summary>
        public void CheckBufferArrays()
        {
            foreach (VariableDeclarationSyntax global in _globals.Where(g => g.Type.NameToken.Text is "StructuredBuffer" or "RWStructuredBuffer" or "ByteAddressBuffer" or "RWByteAddressBuffer"))
            {
                foreach (VariableDeclaratorSyntax variable in global.Variables.Where(v => v.IsArray))
                {
                    if (References(variable.Name).Any())
                    {
                        _report(variable.NameToken, $"コンパイル先 wgsl では、{global.Type.NameToken.Text} の配列は使用できません。");
                    }
                }
            }
        }

        /// <summary>SPIR-V の、頂点シェーダーとフラグメントシェーダーの入出力に使用できない型 (E38051)。</summary>
        public void CheckVaryings()
        {
            ImmutableArray<FunctionDeclarationSyntax> functions = [.. EntryPointAnalyzer.EnumerateFunctions(_program.Tree.Root.Declarations).Where(f => f.IsDefinition)];

            foreach ((FunctionDeclarationSyntax function, HlslShaderStage stage) in SystemValueSemanticAnalyzer.EntryFunctions(_program, functions))
            {
                if (stage is not (HlslShaderStage.Vertex or HlslShaderStage.Pixel))
                {
                    continue;
                }

                foreach (ParameterSyntax parameter in function.ParameterList.Where(p => !p.ModifierTokens.Concat(p.Type.ModifierTokens).Any(t => t.Text == "uniform")))
                {
                    if (FindVarying(parameter.Type, 0) is { } type)
                    {
                        _report(parameter.NameToken, $"コンパイル先 spirv では、エントリポイント '{function.Name}' の仮引数 '{parameter.Name}' に {type} を使用できません。整数のベクトルか float の行列にしてください。");
                    }
                }

                if (FindVarying(function.ReturnType, 0) is { } returned)
                {
                    _report(function.NameToken, $"コンパイル先 spirv では、エントリポイント '{function.Name}' の戻り値に {returned} を使用できません。整数のベクトルか float の行列にしてください。");
                }
            }
        }

        private string? FindVarying(TypeSyntax type, int depth)
        {
            string text = string.Concat(type.DescendantTokens().Where(t => t.Text is not ("nointerpolation" or "in" or "out" or "inout" or "const" or "linear" or "centroid" or "noperspective" or "sample")).Select(t => t.Text));

            if (text is "bool2" or "bool3" or "bool4" || text.StartsWith("vector<bool", StringComparison.Ordinal)
                || (text.StartsWith("matrix<", StringComparison.Ordinal) && IsIntegral(text["matrix<".Length..]))
                || (text.Length > 3 && text[^2] == 'x' && char.IsAsciiDigit(text[^1]) && char.IsAsciiDigit(text[^3]) && IsIntegral(text[..^3])))
            {
                return text;
            }

            return depth <= MaximumDepth && _types.Find(type.NameToken.Text) is { Keyword.Text: "struct" } structure
                ? structure.Fields.Where(f => !f.HasModifier("static")).Select(f => FindVarying(f.Type, depth + 1)).FirstOrDefault(f => f is not null)
                : null;

            static bool IsIntegral(string name) => name.StartsWith("int", StringComparison.Ordinal) || name.StartsWith("uint", StringComparison.Ordinal) || name.StartsWith("bool", StringComparison.Ordinal);
        }

        /// <summary>コンパイル先の定義が「使用できない」ことを表す文字列だけの関数の呼び出し (E55204)。</summary>
        public void CheckIntrinsics()
        {
            // SPIR-V では、文字列を spirv_asm として解析する別の誤りになる。
            if (_target == "spirv")
            {
                return;
            }

            ImmutableArray<ShaderSyntaxToken> tokens = _program.Tree.PreprocessResult.Tokens;
            HashSet<string> unsupported = new(StringComparer.Ordinal);

            for (int i = 0; i + 6 < tokens.Length; i++)
            {
                if (tokens[i].Text == "__target_intrinsic" && tokens[i + 2].Text == _target && tokens[i + 3].Kind == ShaderSyntaxKind.CommaToken && IsMarker(tokens[i + 4]))
                {
                    int open = Enumerable.Range(i + 6, Math.Min(12, tokens.Length - i - 6)).FirstOrDefault(j => tokens[j].Kind is ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.LessThanToken);

                    // 続けて書いた別のコンパイル先の __target_intrinsic の後ろにある、関数の名前。
                    while (open > 0 && tokens[open - 1].Text == "__target_intrinsic")
                    {
                        open = Enumerable.Range(open + 1, Math.Min(16, tokens.Length - open - 1)).FirstOrDefault(j => tokens[j].Kind == ShaderSyntaxKind.OpenParenToken);
                    }

                    if (open > 0 && tokens[open - 1].Kind == ShaderSyntaxKind.IdentifierToken)
                    {
                        unsupported.Add(tokens[open - 1].Text);
                    }
                }
                else if (tokens[i].Text == "case" && tokens[i + 1].Text == _target && tokens[i + 3].Text == "__intrinsic_asm" && IsMarker(tokens[i + 4])
                         && _functions.FirstOrDefault(f => f.DescendantTokens().Contains(tokens[i])) is { } function)
                {
                    unsupported.Add(function.Name);
                }
            }

            if (unsupported.Count == 0)
            {
                return;
            }

            SlangExecutedCode executed = new(_compilation, _program);

            foreach (InvocationExpressionSyntax call in _functions.SelectMany(f => f.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()))
            {
                if (SlangExecutedCode.CalleeName(call) is { } name && unsupported.Contains(name) && executed.IsExecuted(call))
                {
                    _report(call.Target.FirstToken, $"関数 '{name}' は、コンパイル先 {_target} では使用できないと宣言されています。");
                }
            }

            static bool IsMarker(ShaderSyntaxToken token) => token.Text.StartsWith("\"<invalid intrinsic", StringComparison.Ordinal) || token.Text is "\"<Not supported>\"" or "\"invalid texture shape\"";
        }

        private (VariableDeclarationSyntax Declaration, ShaderSyntaxToken Name)? FindGlobal(string name)
        {
            foreach (VariableDeclarationSyntax global in _globals)
            {
                if (global.Variables.FirstOrDefault(v => v.Name == name) is { } variable)
                {
                    return (global, variable.NameToken);
                }
            }

            return null;
        }

        private bool IsUsed(VariableDeclarationSyntax global) => global.Variables.Any(v => References(v.Name).Any());

        /// <summary>エントリポイントから到達する関数の中の、グローバル変数の参照。</summary>
        private IEnumerable<IdentifierExpressionSyntax> References(string name)
        {
            ExpressionTypeBinder binder = _compilation.GetExpressionTypeBinder(_program);
            return _reached.Value.SelectMany(f => f.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>())
                .Where(i => i.Name == name && binder.ResolveName(i).Kind == DeclaredNameKind.Global);
        }

        /// <summary>slangc が呼び出し元に展開する関数か。</summary>
        private static bool IsInlined(FunctionDeclarationSyntax function)
            => function.Attributes.Any(a => a.Name is "ForceInline" or "__unsafeForceInlineEarly");

        private bool IsReached(ShaderSyntaxNode node) => HlslConstantEvaluator.FunctionOf(node) is { } function && _reached.Value.Contains(function);

        private HashSet<FunctionDeclarationSyntax> Reach()
        {
            SlangExecutedCode executed = new(_compilation, _program);
            HashSet<FunctionDeclarationSyntax> found = new(ReferenceEqualityComparer.Instance);
            Stack<FunctionDeclarationSyntax> pending = new(_functions.Where(f => f.Body is not null && executed.IsEntry(f)));

            while (pending.TryPop(out FunctionDeclarationSyntax? function))
            {
                if (!found.Add(function))
                {
                    continue;
                }

                foreach (InvocationExpressionSyntax call in function.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (SlangExecutedCode.CalleeName(call) is { } name && _functions.Where(f => f.Name == name && f.Body is not null).ToArray() is [var callee])
                    {
                        pending.Push(callee);
                    }
                }
            }

            return found;
        }
    }
}
