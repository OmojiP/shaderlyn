using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

internal sealed partial class SlangTargetDeclarationAnalyzer
{
    private sealed partial class Checker
    {
        /// <summary>SPIR-V と GLSL の、2 つ以上のシェーダーレコードの定数バッファー (E39020)。使用していない宣言も数える。</summary>
        public void CheckShaderRecords()
        {
            ImmutableArray<ShaderSyntaxToken> tokens = _program.Tree.PreprocessResult.Tokens;

            if (_reached.Value.Count == 0)
            {
                return;
            }

            int count = 0;

            for (int i = 1; i < tokens.Length; i++)
            {
                // [[vk::shader_record]]・[shader_record]・layout(shaderRecordEXT) に続く宣言。
                if (tokens[i].Text is "shader_record" or "shaderRecordNV" or "shaderRecordEXT"
                    && tokens[i - 1].Kind is ShaderSyntaxKind.OpenBracketToken or ShaderSyntaxKind.OpenParenToken or ShaderSyntaxKind.ColonColonToken or ShaderSyntaxKind.CommaToken
                    && tokens.Skip(i + 1).Take(8).Any(t => t.Text is "cbuffer" or "ConstantBuffer" or "buffer" or "uniform")
                    && ++count == 2)
                {
                    _report(tokens[i], $"コンパイル先 {_target} では、シェーダーレコードの定数バッファーは 1 つだけ宣言できます。");
                }
            }
        }

        /// <summary>SPIR-V と GLSL の、パッチ定数関数の出力のうち、大きすぎるテッセレーション係数の配列 (E30024)。</summary>
        public void CheckTessellationFactors()
        {
            HashSet<string> patchFunctions = [.. _functions.SelectMany(f => f.Attributes)
                .Where(a => a.Name == "patchconstantfunc" && a.ArgumentTokens.Length == 1).Select(a => a.ArgumentTokens[0].Text.Trim('"'))];

            foreach (FunctionDeclarationSyntax function in _functions.Where(f => patchFunctions.Contains(f.Name)))
            {
                foreach (VariableDeclaratorSyntax factor in _types.Find(function.ReturnType.Name)?.Fields.SelectMany(f => f.Variables) ?? [])
                {
                    int maximum = factor.Semantics.FirstOrDefault()?.Name.ToUpperInvariant() switch { "SV_TESSFACTOR" => 4, "SV_INSIDETESSFACTOR" => 2, _ => 0 };

                    if (maximum > 0 && factor.AllArrayRanks is [_, { } size, _] && int.TryParse(size.Text, out int length) && length > maximum)
                    {
                        _report(factor.NameToken, $"コンパイル先 {_target} では、{factor.Semantics[0].Name} の配列の大きさは {maximum} 以下にしてください ({length} が指定されています)。");
                    }
                }
            }
        }

        /// <summary>
        /// SPIR-V の、構造化バッファの要素のアドレスと、デバイスのメモリのアドレスのどちらにもなる局所変数のポインター (E58003)。
        /// </summary>
        public void CheckPointerSpaces()
        {
            SlangExecutedCode executed = new(_compilation, _program);
            ExpressionTypeBinder binder = _compilation.GetExpressionTypeBinder(_program);
            HlslOutputUse outputs = new(_compilation);

            foreach (FunctionDeclarationSyntax function in _reached.Value)
            {
                foreach (VariableDeclaratorSyntax variable in function.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>()
                    .Where(v => !v.IsArray && v.Parent is VariableDeclarationSyntax { Type: { IsPointer: true, PointerTokens.Length: 1 } }))
                {
                    AssignmentExpressionSyntax[] assignments = [.. function.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()
                        .Where(a => a.Left is IdentifierExpressionSyntax left && left.Name == variable.Name)];
                    // if と else の両方で代入する場合は、その前の値が残らない。
                    int replaced = function.DescendantNodesAndSelf().OfType<IfStatementSyntax>()
                        .Where(b => b.Parent == function.Body && b.ElseStatement is not null && Assigns(b.ThenStatement) && Assigns(b.ElseStatement))
                        .Select(b => Array.FindIndex(assignments, a => a.Ancestors().Contains(b))).DefaultIfEmpty(-1).Max();
                    int last = Math.Max(replaced, Array.FindLastIndex(assignments, a => !IsConditional(a)));
                    List<ExpressionSyntax> values = [.. assignments.Skip(Math.Max(last, 0)).Select(a => a.Right)];

                    if (last < 0 && variable.Initializer is { } initializer)
                    {
                        values.Add(initializer);
                    }

                    // 分岐の中で関数を終える場合は、その値が分岐の後ろに到達しない。
                    if (assignments.Any(a => a.OperatorToken.Text != "=" || a.Ancestors().OfType<StatementSyntax>().TakeWhile(s => s != function.Body).Any(s => s.DescendantNodesAndSelf().Any(n => n is ReturnStatementSyntax or JumpStatementSyntax))))
                    {
                        continue;
                    }

                    // 条件が定数の分岐は、取り除かれる。
                    if (assignments.Any(a => a.Ancestors().OfType<IfStatementSyntax>().Any(b => !b.Condition.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => binder.ResolveName(i).Kind == DeclaredNameKind.Local))))
                    {
                        continue;
                    }

                    bool Assigns(ShaderSyntaxNode node) => assignments.Any(a => a.Ancestors().Contains(node));

                    int spaces = values.Aggregate(0, (all, value) => all | SpacesOf(value));
                    int end = assignments.Select(a => a.Span.End).Append(variable.Span.End).Max();

                    if (spaces == 3 && function.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>()
                        .Any(i => i.Name == variable.Name && i.Span.Start >= end && !i.Ancestors().OfType<IfStatementSyntax>().Any(Assigns) && binder.ResolveName(i) is { Kind: DeclaredNameKind.Local } && executed.IsExecuted(i) && (IsWrittenThrough(i) || outputs.IsOutput(_program, i.Parent is PrefixUnaryExpressionSyntax or ElementAccessExpressionSyntax ? (ExpressionSyntax)i.Parent : i))))
                    {
                        _report(variable.NameToken, $"コンパイル先 {_target} では、ポインター '{variable.Name}' に、構造化バッファの要素のアドレスと、ほかのメモリのアドレスの両方を格納できません。");
                    }
                }
            }

            // *p = 1 と p[0] = 1 の p。
            static bool IsWrittenThrough(IdentifierExpressionSyntax pointer)
                => pointer.Parent is PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AsteriskToken, Parent: AssignmentExpressionSyntax written } dereference && written.Left == dereference
                   || pointer.Parent is ElementAccessExpressionSyntax { Parent: AssignmentExpressionSyntax stored } element && stored.Left == element;

            static bool IsConditional(ShaderSyntaxNode node)
                => node.Ancestors().TakeWhile(a => a is not FunctionDeclarationSyntax).Any(a => a is StatementSyntax and not (BlockStatementSyntax or ExpressionStatementSyntax or LocalDeclarationStatementSyntax));

            // 1 は構造化バッファの要素、2 はデバイスのメモリ、4 は特定できない値。
            int SpacesOf(ExpressionSyntax value) => value switch
            {
                ParenthesizedExpressionSyntax inner => SpacesOf(inner.Expression),
                ConditionalExpressionSyntax choice => SpacesOf(choice.WhenTrue) | SpacesOf(choice.WhenFalse),
                BinaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.PlusToken or ShaderSyntaxKind.MinusToken } offset => SpacesOf(offset.Left),
                PrefixUnaryExpressionSyntax { OperatorToken.Kind: ShaderSyntaxKind.AmpersandToken, Operand: ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax buffer } }
                    when binder.GetEvaluatorFor(buffer).Evaluate(buffer) is { } type && type.StartsWith("RWStructuredBuffer", StringComparison.Ordinal) => 1,
                CastExpressionSyntax { Operand: LiteralExpressionSyntax or ParenthesizedExpressionSyntax { Expression: LiteralExpressionSyntax } } => 2,
                IdentifierExpressionSyntax { Name: "nullptr" } => 2,
                IdentifierExpressionSyntax global when binder.ResolveName(global) is { Kind: DeclaredNameKind.Global, Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Type.IsPointer: true } declaration } }] }
                                                       && !declaration.HasModifier("static") && !declaration.HasModifier("groupshared") => 2,
                _ => 4,
            };
        }

        /// <summary>WGSL の、読み書きできない形式のテクスチャ (E56106)。</summary>
        public void CheckStorageFormats()
        {
            ImmutableArray<ShaderSyntaxToken> tokens = _program.Tree.PreprocessResult.Tokens;

            foreach (VariableDeclarationSyntax global in _globals.Where(g => g.Type.NameToken.Text is "RWTexture1D" or "RWTexture2D" or "RWTexture2DArray" or "RWTexture3D" && IsUsed(g)))
            {
                int start = tokens.IndexOf(global.Type.NameToken);

                // [format("rgba16f")] か [[vk::image_format("rgba16f")]]。
                for (int i = start - 1; i > 1 && tokens[i].Kind is not (ShaderSyntaxKind.SemicolonToken or ShaderSyntaxKind.CloseBraceToken); i--)
                {
                    if (tokens[i].Text is "\"rgba16f\"" && tokens[i - 2].Text is "format" or "image_format")
                    {
                        _report(global.Variables.FirstOrDefault()?.NameToken, "コンパイル先 wgsl では、形式 rgba16f の読み書きできるテクスチャを使用できません。rgba32f などの形式を指定してください。");
                    }
                }
            }
        }

        /// <summary>出力に影響するコードの、コンパイル先に存在しないスカラーの型 (E56103)。</summary>
        /// <remarks>slangc は、使用しない値と定数を取り除いた後に検査する。</remarks>
        public void CheckScalars(ImmutableArray<string> missing)
        {
            HlslOutputUse outputs = new(_compilation);
            ExpressionTypeBinder binder = _compilation.GetExpressionTypeBinder(_program);

            foreach (FunctionDeclarationSyntax function in _reached.Value)
            {
                foreach (ExpressionSyntax node in function.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
                {
                    switch (node)
                    {
                        case InvocationExpressionSyntax { Target: IdentifierExpressionSyntax { Name: var name } target } conversion
                            when missing.Contains(name) && conversion.ArgumentExpressions.ToArray() is [not LiteralExpressionSyntax and var value] && IsGenerated(conversion, value):
                            _report(target.Identifier, Describe(name));
                            break;

                        case CastExpressionSyntax cast when missing.Contains(cast.Type.Name) && cast.Operand is not LiteralExpressionSyntax && IsGenerated(cast, cast.Operand):
                            _report(cast.Type.NameToken, Describe(cast.Type.Name));
                            break;
                    }
                }
            }

            foreach (VariableDeclarationSyntax global in _program.Tree.Root.DescendantNodesAndSelf().OfType<VariableDeclarationSyntax>().Where(v => v.Parent is CompilationUnitSyntax))
            {
                Check(global, global.Variables);
            }

            // cbuffer は、どのメンバーを使用しても全体が生成される。
            foreach (ConstantBufferDeclarationSyntax buffer in _program.Tree.Root.DescendantNodesAndSelf().OfType<ConstantBufferDeclarationSyntax>())
            {
                VariableDeclarationSyntax[] members = [.. buffer.Members.OfType<VariableDeclarationSyntax>()];

                foreach (VariableDeclarationSyntax member in members)
                {
                    Check(member, members.SelectMany(m => m.Variables));
                }
            }

            string Describe(string name) => $"コンパイル先 {_target} では、型 {name} を使用できません。";

            // 仮引数と、定数でない関数の外の変数からの変換は、定数に置き換えられない。
            bool IsGenerated(ExpressionSyntax use, ExpressionSyntax operand)
                => operand.DescendantNodesAndSelf().OfType<IdentifierExpressionSyntax>().Any(i => binder.ResolveName(i).Candidates is [{ Declarator: var declarator }]
                       && (declarator is ParameterSyntax || declarator.Parent is VariableDeclarationSyntax { Parent: CompilationUnitSyntax or ConstantBufferDeclarationSyntax } global
                           && !global.HasModifier("const") && !global.HasModifier("static")))
                   && !IsUnreachable(use) && outputs.IsOutput(_program, use);

            void Check(VariableDeclarationSyntax declaration, IEnumerable<VariableDeclaratorSyntax> used)
            {
                string? found = null;
                ShaderSyntaxToken[] type = [.. declaration.Type.DescendantTokens()];

                // バッファーは、要素の型を検査する。
                if (type.Length > 3 && type[1].Kind == ShaderSyntaxKind.LessThanToken && type[0].Text is "ConstantBuffer" or "ParameterBlock" or "StructuredBuffer" or "RWStructuredBuffer")
                {
                    type = type[2..^1];
                }

                if ((declaration.HasModifier("const") && !declaration.Variables.Any(v => v.IsArray))
                    || !_types.Contains(type, n => missing.Contains(n) && (found = n) is not null))
                {
                    return;
                }

                if (used.SelectMany(v => References(v.Name)).Any(r => !IsUnreachable(r) && ((IsWritten(r) && declaration.Type.NameToken.Text.EndsWith("Buffer", StringComparison.Ordinal)) || outputs.IsOutput(_program, r))))
                {
                    _report(declaration.Variables.FirstOrDefault()?.NameToken, Describe(found!));
                }
            }

            // 変数への書き込みは、読み取らなければ取り除かれる。バッファーへの書き込みは残る。
            static bool IsWritten(IdentifierExpressionSyntax reference)
                => reference.Parent is ElementAccessExpressionSyntax { Parent: AssignmentExpressionSyntax assignment } element && assignment.Left == element;
        }

        /// <summary>Metal の、メッシュシェーダーの出力の一部への書き込み (E56104)。</summary>
        public void CheckMeshOutputWrites()
        {
            ExpressionTypeBinder binder = _compilation.GetExpressionTypeBinder(_program);

            foreach (AssignmentExpressionSyntax assignment in _reached.Value.SelectMany(f => f.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>()))
            {
                for (ExpressionSyntax? current = assignment.Left; current is not null;)
                {
                    ExpressionSyntax? target = current switch { MemberAccessExpressionSyntax member => member.Target, ElementAccessExpressionSyntax element => element.Target, _ => null };

                    if (target is IdentifierExpressionSyntax root && current is ElementAccessExpressionSyntax && current != assignment.Left && !IsUnreachable(assignment)
                        && binder.ResolveName(root) is { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: ParameterSyntax parameter }] }
                        && (parameter.Type.Name is "OutputVertices" or "OutputIndices" or "OutputPrimitives"
                            || parameter.ModifierTokens.Concat(parameter.Type.ModifierTokens).Any(m => m.Text is "vertices" or "indices" or "primitives")))
                    {
                        _report(root.Identifier, $"コンパイル先 metal では、メッシュシェーダーの出力 '{root.Name}' の要素の一部だけに書き込めません。要素全体を 1 回で書き込んでください。");
                    }

                    current = target;
                }
            }
        }

        /// <summary>Metal の、テクスチャと型付きバッファーの 1 成分に対する <c>Interlocked</c> の関数 (E55204)。</summary>
        public void CheckComponentAtomics()
        {
            SlangExecutedCode executed = new(_compilation, _program);

            foreach (InvocationExpressionSyntax call in _reached.Value.SelectMany(f => f.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()))
            {
                if (call.Target is IdentifierExpressionSyntax { Name: var name } target && name.StartsWith("Interlocked", StringComparison.Ordinal) && !_functions.Any(f => f.Name == name)
                    && (call.ArgumentExpressions.FirstOrDefault() switch { MemberAccessExpressionSyntax member => member.Target, ElementAccessExpressionSyntax outer => outer.Target, _ => null })
                        is ElementAccessExpressionSyntax { Target: IdentifierExpressionSyntax resource }
                    && FindGlobal(resource.Name) is { } global && !global.Declaration.Variables.Any(v => v.IsArray)
                    && global.Declaration.Type.NameToken.Text is "RWBuffer" or "RWTexture1D" or "RWTexture2D" or "RWTexture3D" or "RWTexture1DArray" or "RWTexture2DArray"
                    && executed.IsExecuted(call))
                {
                    _report(target.Identifier, $"コンパイル先 metal では、'{resource.Name}' の要素の 1 成分に {name} を使用できません。");
                }
            }
        }

        /// <summary>CUDA (OptiX) の <c>ReportHit</c> に渡す属性の、使用できない型 (E55217) と大きさ (E55218)。</summary>
        public void CheckHitAttributes()
        {
            const int MaximumRegisters = 8;
            SlangExecutedCode executed = new(_compilation, _program);
            ExpressionTypeBinder binder = _compilation.GetExpressionTypeBinder(_program);

            foreach (InvocationExpressionSyntax call in _reached.Value.SelectMany(f => f.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()))
            {
                if (SlangExecutedCode.CalleeName(call) != "ReportHit" || _functions.Any(f => f.Name == "ReportHit") || call.ArgumentExpressions.ToArray() is not [_, _, IdentifierExpressionSyntax value]
                    || binder.ResolveName(value) is not { Kind: DeclaredNameKind.Local, Candidates: [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Type: { } type } } }] }
                    || !executed.IsExecuted(call))
                {
                    continue;
                }

                if (type.IsPointer || _types.Contains(type.DescendantTokens(), n => SlangTextureSupport.ScalarOf(n) is "double" or "half" or "int64_t" or "uint64_t"))
                {
                    _report(call.Target.FirstToken, $"コンパイル先 {_target} では、ReportHit の属性にポインターと、16 ビットの浮動小数・64 ビットの数値を使用できません。");
                }
                else if (CountRegisters(type, 0) is > MaximumRegisters and var count)
                {
                    _report(call.Target.FirstToken, $"コンパイル先 {_target} では、ReportHit の属性は 32 ビットの値 {MaximumRegisters} 個までです ({count} 個)。");
                }
            }
        }

        // 型が使用する 32 ビットの値の数。特定できない場合は null。
        private int? CountRegisters(TypeSyntax type, int depth)
        {
            if (type.IsPointer || !type.ArrayRanks.IsEmpty || !type.NestedTypeTokens.IsEmpty || depth > MaximumDepth)
            {
                return null;
            }

            if (_compilation.TypeSystem.TryDescribeNumeric(type.Name, out ShaderNumericShape shape))
            {
                return shape.Kind switch
                {
                    ShaderNumericKind.Scalar => 1,
                    ShaderNumericKind.Vector or ShaderNumericKind.Matrix => shape.Rows * shape.Columns,
                    _ => null,
                };
            }

            if (_types.Find(type.Name) is not { Keyword.Text: "struct", GenericParameterTokens.IsDefaultOrEmpty: true, BaseType: null } structure)
            {
                return null;
            }

            int total = 0;

            foreach (VariableDeclarationSyntax field in structure.Fields.Where(f => !f.HasModifier("static")))
            {
                foreach (VariableDeclaratorSyntax variable in field.Variables)
                {
                    int? length = variable.IsArray
                        ? variable.ArrayRankTokens is [_, { Kind: ShaderSyntaxKind.NumericLiteralToken } size, _] && int.TryParse(size.Text, out int parsed) ? parsed : null
                        : 1;

                    if (CountRegisters(field.Type, depth + 1) is not { } inner || length is not { } count)
                    {
                        return null;
                    }

                    total += inner * count;
                }
            }

            return total;
        }

        /// <summary>条件が定数の分岐の中か。</summary>
        private static bool IsUnreachable(ShaderSyntaxNode node)
            => node.Ancestors().Any(a => a is IfStatementSyntax { Condition: LiteralExpressionSyntax or IdentifierExpressionSyntax { Name: "true" or "false" } }
                or ConditionalExpressionSyntax { Condition: LiteralExpressionSyntax or IdentifierExpressionSyntax { Name: "true" or "false" } });
    }
}
