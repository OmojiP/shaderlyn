using System.Collections.Immutable;
using Shaderlyn.Core.Analysis;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.ShaderLab.Syntax;
using Shaderlyn.Rules;

namespace Shaderlyn.Unity.Rules;

// 半透明描画と深度書き込みの組み合わせの矛盾を検出する (SL1020)。
// ZWrite の既定値が On であることが、このルールが必要な理由である。
// Transparent キューのシェーダーを書く際に ZWrite Off を書き忘れると、半透明オブジェクトが深度バッファへ書き込み、後ろにある半透明オブジェクトが深度テストで捨てられる。
// 見え方が描画順とカメラ位置に依存するため、開発中は気づかず特定の視点でだけ破綻するという厄介な形で現れる。
// レンダーステートは Shader / Category / SubShader / Pass の各階層で指定でき、内側の指定が外側を上書きする。そのため Pass を起点に外へ向かって最も近い指定を探す必要がある。
internal sealed class TransparencyAnalyzer : DiagnosticAnalyzer
{
    // 半透明とみなす描画キューの下限値。
    // Unity の Transparent キューの基準値が 3000 であることによる。
    private const int TransparentQueueThreshold = 3000;

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [ShaderLabRuleDescriptors.TransparentWithZWrite];

    public override void Initialize(AnalysisContext context)
        => context.RegisterNodeAction<PassSyntax>(AnalyzePass);

    // Pass 1 つの実効レンダーステートを求めて矛盾を検査する。
    private static void AnalyzePass(NodeAnalysisContext<PassSyntax> context)
    {
        PassSyntax pass = context.Node;
        List<BlockSyntax> blocks = [.. EnclosingBlocks(pass)];

        string? queue = FindNearestQueue(blocks);
        if (queue is null || !IsTransparentQueue(queue))
        {
            return;
        }

        CommandSyntax? blend = FindNearestCommand(blocks, "Blend");
        if (blend is null || !IsBlendEnabled(blend))
        {
            return;
        }

        CommandSyntax? zwrite = FindNearestCommand(blocks, "ZWrite");

        // ZWrite が未指定なら既定値の On が効く。これが最も多い書き忘れの形である。
        if (zwrite is null)
        {
            context.ReportDiagnostic(
                ShaderLabRuleDescriptors.TransparentWithZWrite, pass.Keyword.Span, queue);
            return;
        }

        if (zwrite.ValueArguments.FirstOrDefault() is not LiteralArgumentSyntax literal)
        {
            // プロパティ参照で切り替えている場合、実際の値は静的には分からない。
            // 判断できないものを誤りとして報告してはならない。
            return;
        }

        if (literal.Token.TextIs("On"))
        {
            context.ReportDiagnostic(
                ShaderLabRuleDescriptors.TransparentWithZWrite, literal.Token.Span, queue);
        }
    }

    // Pass を内側として、外へ向かって順に囲んでいるブロックを列挙する。
    // pass は起点となる Pass。
    // Pass 自身の本体を先頭とする、内側から外側へのブロックの列。
    // Category を含めているのは、旧来のシェーダーが複数の SubShader に共通のレンダーステートを Category 階層に置くためである。
    // これを見落とすと、正しく設定されているシェーダーを誤検出することになる。
    private static IEnumerable<BlockSyntax> EnclosingBlocks(PassSyntax pass)
    {
        yield return pass.Body;

        for (SyntaxNode? node = pass.Parent; node is not null; node = node.Parent)
        {
            BlockSyntax? block = node switch
            {
                SubShaderSyntax subShader => subShader.Body,
                CategorySyntax category => category.Body,
                ShaderDeclarationSyntax shader => shader.Body,
                _ => null,
            };

            if (block is not null)
            {
                yield return block;
            }
        }
    }

    // 最も内側にある指定された命令を探す。
    // blocks は内側から外側へ並んだブロック。
    // commandName は探す命令名。
    // 見つかった命令。無い場合は null。
    private static CommandSyntax? FindNearestCommand(List<BlockSyntax> blocks, string commandName)
    {
        foreach (BlockSyntax block in blocks)
        {
            CommandSyntax? found = block.Statements
                .OfType<CommandSyntax>()
                .LastOrDefault(c => c.NameIs(commandName));

            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    // 最も内側で指定されている描画キューを探す。
    // blocks は内側から外側へ並んだブロック。
    // 描画キューの値。指定が無い場合は null。
    private static string? FindNearestQueue(List<BlockSyntax> blocks)
    {
        foreach (BlockSyntax block in blocks)
        {
            foreach (TagsBlockSyntax tags in block.Statements.OfType<TagsBlockSyntax>())
            {
                TagSyntax? queue = tags.Tags
                    .LastOrDefault(t => string.Equals(t.Key, "Queue", StringComparison.OrdinalIgnoreCase));

                if (queue is not null && !queue.ValueToken.IsMissing)
                {
                    return queue.Value.Trim();
                }
            }
        }

        return null;
    }

    // 描画キューの値が半透明の領域かを判定する。
    // queue は描画キューの値。
    // 半透明とみなす場合は true。
    // 数値指定 ("3100" など) にも対応する必要がある。基準名にオフセットが付く形 (Transparent+100) は基準名だけを見れば足りる。
    private static bool IsTransparentQueue(string queue)
    {
        if (int.TryParse(queue, out int numeric))
        {
            return numeric >= TransparentQueueThreshold;
        }

        int signIndex = queue.IndexOfAny(['+', '-']);
        string baseName = signIndex < 0 ? queue : queue[..signIndex].TrimEnd();

        return ShaderLabKnownValues.TransparentQueues.Contains(baseName);
    }

    // ブレンドが有効かを判定する。
    // blend はBlend 命令。
    // 有効な場合は true。
    private static bool IsBlendEnabled(CommandSyntax blend)
        => blend.ValueArguments.FirstOrDefault() is not LiteralArgumentSyntax first
            || !first.Token.TextIs("Off");
}
