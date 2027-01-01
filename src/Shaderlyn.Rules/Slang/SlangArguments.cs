using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Hlsl.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Programs;
using Shaderlyn.Semantics.Symbols;

namespace Shaderlyn.Rules.Slang;

/// <summary>組み込みの関数とメソッドに渡す引数の、型の名前と形を求める。</summary>
internal sealed class SlangArguments(ShaderCompilation compilation, AnalyzedProgram program)
{
    private readonly ExpressionTypeBinder _binder = compilation.GetExpressionTypeBinder(program);

    /// <summary>構造体から数値への暗黙の変換を宣言しうるか。</summary>
    private readonly bool _convertsStructs = program.Tree.PreprocessResult.Tokens.Any(t => t.Text == "__implicit_conversion");

    /// <summary>可変長の引数を展開していて、引数の数を特定できないか。</summary>
    public static bool ExpandsPack(IEnumerable<ExpressionSyntax> arguments) => arguments.Any(a => a.DescendantTokens().Any(t => t.Text is "expand" or "each"));

    /// <summary>メッセージに使用する、型の並び。</summary>
    public static string List(IEnumerable<SlangFunctionSignatures.Argument?> arguments) => string.Join(", ", arguments.Select(a => a?.Type ?? "?"));

    /// <summary>引数の型の名前と形。特定できない場合は <see langword="null"/>。</summary>
    public SlangFunctionSignatures.Argument? Describe(ExpressionSyntax argument)
    {
        if (argument is LiteralExpressionSyntax { Token.Kind: ShaderSyntaxKind.StringLiteralToken })
        {
            return new("文字列", null);
        }

        if (argument is IdentifierExpressionSyntax reference
            && _binder.ResolveName(reference).Candidates is [{ Declarator: VariableDeclaratorSyntax { IsArray: false, Parent: VariableDeclarationSyntax { Type: { IsPointer: false, NameToken.Text: var declared } } } }]
            && (declared is "SamplerState" or "SamplerComparisonState" || SlangTypeContents.IsShaderResource(declared)))
        {
            return new(declared, null);
        }

        if (_binder.GetEvaluatorFor(argument).Evaluate(argument) is not { } type)
        {
            return null;
        }

        if (_binder.TypeSystem.TryDescribeNumeric(type, out ShaderNumericShape shape))
        {
            return new(type, shape);
        }

        if (_binder.TryGetEnum(type, out _))
        {
            return new(type, null, SlangFunctionSignatures.ArgumentKind.Enumeration);
        }

        if (_convertsStructs || !_binder.IsStructType(type) || _binder.IsTemplateStruct(type))
        {
            return null;
        }

        StructDeclarationSyntax[] structures = [.. program.Structs.Where(s => s.Name == type)];
        bool isPlain = structures is [{ Keyword.Text: "struct", BaseType: null, GenericParameterTokens.IsDefaultOrEmpty: true }] && !SlangOpenTypes.Of(compilation).Contains(type);
        return new(type, null, isPlain ? SlangFunctionSignatures.ArgumentKind.PlainStruct : SlangFunctionSignatures.ArgumentKind.Struct);
    }
}
