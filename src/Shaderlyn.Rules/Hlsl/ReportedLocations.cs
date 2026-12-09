using Shaderlyn.CFamily.Syntax;
using Shaderlyn.Core.Diagnostics;
using Shaderlyn.Core.Syntax;
using Shaderlyn.Semantics;
using Shaderlyn.Semantics.Analysis;

namespace Shaderlyn.Rules;

// 報告した位置の集合。同じ位置を木ごとに重ねて報告しないために使う。
// 位置はファイルごとに数えるので、ファイルの名前と組にして覚える。文字位置だけで覚えると、取り込んだヘッダの指摘と、解析しているファイルの同じ文字位置の指摘を同じものとみなし、後の方を報告しない (見逃す)。
// 構成の条件が付く報告は、木をまたいで条件の和をとる (AddConditional)。最初の木の報告だけを残すと、ほかの木の構成の分が条件から落ちる。
// 集めた報告は解析の終わりに BuildConditional で出す。
internal sealed class ReportedLocations
{
    private readonly HashSet<(string File, int Start)> _locations = [];
    private readonly HashSet<(string File, int Start)> _conditionalLocations = [];
    private readonly ConditionalReports? _conditional;

    // 位置だけを覚える。
    public ReportedLocations()
    {
    }

    // 位置と、構成の条件が付く報告を覚える。
    public ReportedLocations(ShaderCompilation compilation) => _conditional = new ConditionalReports(compilation);

    // 位置を覚える。
    // location は報告する位置。
    // 初めての位置なら true。
    public bool Add(Location location) => _locations.Add(Key(location));

    // その位置を報告したかを判定する。
    // location は位置。
    // 報告していれば true。
    public bool Contains(Location location) => _locations.Contains(Key(location));

    // 構成の条件が付く報告を足す (ConditionalReports)。
    // program はノードのある木。
    // node は報告の元になったノード。
    // when は報告する構成。
    // location は報告の位置。
    // key は同じ位置の報告をまとめる鍵 (引数のうち条件以外のもの)。
    // arguments はまとめた条件から、メッセージの引数を作る手続き。
    // withTreeConfiguration は木が表す構成を掛けるか (ConditionalReports)。
    // 足したら true。
    // その位置に条件の付かない報告を先に出していれば、足さない。足したら位置も覚えるので、ほかの木から条件の付かない報告を重ねない。
    public bool AddConditional(
        AnalyzedProgram program,
        ShaderSyntaxNode node,
        SymbolCondition when,
        DiagnosticDescriptor descriptor,
        Location location,
        string key,
        Func<SymbolCondition, object?[]> arguments,
        bool withTreeConfiguration = true)
    {
        if (_conditional is null)
        {
            throw new InvalidOperationException("構成の条件が付く報告は、セマンティックモデルを渡して作ったときだけ集められる。");
        }

        if (Contains(location) && !_conditionalLocations.Contains(Key(location)))
        {
            return false;
        }

        if (!_conditional.Add(program, node, when, descriptor, location, key, arguments, withTreeConfiguration))
        {
            return false;
        }

        _conditionalLocations.Add(Key(location));
        Add(location);
        return true;
    }

    // 集めた構成の条件が付く報告を作る。
    public IEnumerable<Diagnostic> BuildConditional() => _conditional?.Build() ?? [];

    private static (string File, int Start) Key(Location location) => (location.FilePath, location.Span.Start);
}
