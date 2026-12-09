using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.ShaderLab.Syntax;
using Shaderlyn.Rules;

namespace Shaderlyn.Unity.Rules;

// プロパティ名の命名規約を検査する (SL1030)。
// アンダースコア始まりのみを検査する。それ以降の綴り方 (PascalCase かどうかなど) はプロジェクトごとに方針が異なるため、既定で有効なルールとしては強すぎる。
// 綴り方の規約は設定ファイルで宣言できるユーザー定義ルール (M4) の領分とする。
internal sealed class PropertyNamingAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [ShaderLabRuleDescriptors.PropertyNamingConvention];

    public override void Initialize(AnalysisContext context)
        => context.RegisterNodeAction<PropertyDeclarationSyntax>(AnalyzeProperty);

    // プロパティ名を検査する。
    private static void AnalyzeProperty(NodeAnalysisContext<PropertyDeclarationSyntax> context)
    {
        SyntaxToken nameToken = context.Node.NameToken;

        if (nameToken.IsMissing || nameToken.Text.Length == 0)
        {
            return;
        }

        if (nameToken.Text[0] == '_')
        {
            return;
        }

        // Unity エンジンが提供する組み込みプロパティは unity_ 接頭辞を使う。
        // Unity 同梱のシェーダーがこの形で宣言しており、報告すると誤検出になる。
        if (nameToken.Text.StartsWith("unity_", StringComparison.Ordinal))
        {
            return;
        }

        context.ReportDiagnostic(
            ShaderLabRuleDescriptors.PropertyNamingConvention, nameToken.Span, nameToken.Text);
    }
}

// プロパティ属性の引数を検査する (SL1031)。
// 未知の属性名は報告しない。属性は MaterialPropertyDrawer を継承したクラスを書くことでプロジェクトごとに自由に追加できるため、このツールが知らないこと自体は誤りではない。
// 未知の名前を報告する実装にすると、独自ドロワーを使っているプロジェクトで大量の誤検出が出て、ルール全体が無効化される。
internal sealed class PropertyAttributeAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [ShaderLabRuleDescriptors.InvalidAttributeArguments];

    public override void Initialize(AnalysisContext context)
        => context.RegisterNodeAction<PropertyAttributeSyntax>(AnalyzeAttribute);

    // 属性 1 件を検査する。
    private static void AnalyzeAttribute(NodeAnalysisContext<PropertyAttributeSyntax> context)
    {
        PropertyAttributeSyntax attribute = context.Node;

        if (attribute.NameToken.IsMissing)
        {
            return;
        }

        int argumentCount = CountArguments(attribute);

        if (string.Equals(attribute.Name, "Enum", StringComparison.OrdinalIgnoreCase))
        {
            ValidateEnum(context, attribute, argumentCount);
            return;
        }

        if (!ShaderLabKnownValues.AttributeArgumentCounts.TryGetValue(
                attribute.Name, out (int Min, int Max) expected))
        {
            return;
        }

        if (argumentCount < expected.Min || argumentCount > expected.Max)
        {
            context.ReportDiagnostic(
                ShaderLabRuleDescriptors.InvalidAttributeArguments,
                attribute.NameToken.Span,
                attribute.Name,
                argumentCount,
                DescribeExpectedCount(expected));
        }
    }

    // Enum 属性を検査する。
    // attribute は検査する属性。
    // argumentCount は引数の個数。
    // Enum は引数の形が 2 通りある。
    // C# の列挙型名を 1 つ渡す形 (Enum(UnityEngine.Rendering.CullMode)) と、名前と値の組を並べる形 (Enum(Off, 0, On, 1)) である。
    // 後者は必ず偶数個になるため、個数だけで両者を区別できる。
    private static void ValidateEnum(
        NodeAnalysisContext<PropertyAttributeSyntax> context,
        PropertyAttributeSyntax attribute,
        int argumentCount)
    {
        if (argumentCount == 1 || (argumentCount >= 2 && argumentCount % 2 == 0))
        {
            return;
        }

        context.ReportDiagnostic(
            ShaderLabRuleDescriptors.InvalidAttributeArguments,
            attribute.NameToken.Span,
            attribute.Name,
            argumentCount,
            "列挙型名 1 つか、名前と値の組を偶数個指定する必要があります (例: Enum(Off, 0, On, 1))");
    }

    // 属性の引数の個数を数える。
    // attribute は対象の属性。
    // 引数の個数。
    // 修飾名 UnityEngine.Rendering.CullMode は 1 つの引数として数える必要がある。字句解析の段階では識別子とドットに分かれているため、ドットで連結された並びを1 つにまとめてから数える。
    private static int CountArguments(PropertyAttributeSyntax attribute)
    {
        int count = 0;
        bool expectingNewArgument = true;

        foreach (SyntaxToken token in attribute.ArgumentTokens)
        {
            // 引数の区切りはカンマだけである。
            if (token.Kind == SyntaxKind.CommaToken)
            {
                expectingNewArgument = true;
                continue;
            }

            // ドットは修飾名の途中を示すので、引数の個数には影響しない。
            // UnityEngine.Rendering.CullMode 全体で 1 つの引数である。
            if (token.Kind == SyntaxKind.DotToken)
            {
                continue;
            }

            if (expectingNewArgument)
            {
                count++;
                expectingNewArgument = false;
            }
        }

        return count;
    }

    // 期待される引数の個数を説明する文字列を作る。
    // expected は期待される個数の範囲。
    // 説明文。
    private static string DescribeExpectedCount((int Min, int Max) expected)
        => expected.Min == expected.Max
            ? $"{expected.Min} 個の引数が必要です"
            : $"{expected.Min} 個から {expected.Max} 個の引数が必要です";
}

// シェーダー名の構造を検査する (SL1040)。
// シェーダー名は Unity のマテリアルインスペクタでスラッシュ区切りのメニュー階層になる。構造が壊れているとメニューに現れない、あるいは選択できない項目になるが、Unity は警告を出さないため気づきにくい。
internal sealed class ShaderNameAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [ShaderLabRuleDescriptors.InvalidShaderName];

    public override void Initialize(AnalysisContext context)
        => context.RegisterNodeAction<ShaderDeclarationSyntax>(AnalyzeShaderName);

    // シェーダー名を検査する。
    private static void AnalyzeShaderName(NodeAnalysisContext<ShaderDeclarationSyntax> context)
    {
        SyntaxToken nameToken = context.Node.NameToken;

        if (nameToken.IsMissing)
        {
            return;
        }

        string name = nameToken.ValueText;
        string? problem = FindProblem(name);

        if (problem is not null)
        {
            context.ReportDiagnostic(
                ShaderLabRuleDescriptors.InvalidShaderName, nameToken.Span, name, problem);
        }
    }

    // シェーダー名の構造上の問題を探す。
    // name は検査するシェーダー名。
    // 問題の説明。問題が無ければ null。
    // スラッシュを含まない名前は問題としない。階層に属さないシェーダーはメニューの最上位に表示されるだけで、正常に動作する。
    private static string? FindProblem(string name)
    {
        if (name.Length == 0)
        {
            return "シェーダー名が空です。";
        }

        if (name.Trim() != name)
        {
            return "先頭または末尾に空白があります。";
        }

        string[] segments = name.Split('/');

        foreach (string segment in segments)
        {
            if (segment.Length == 0)
            {
                return "空の階層があります。";
            }

            if (segment.Trim() != segment)
            {
                return $"階層 '{segment}' の先頭または末尾に空白があります。";
            }
        }

        return null;
    }
}
