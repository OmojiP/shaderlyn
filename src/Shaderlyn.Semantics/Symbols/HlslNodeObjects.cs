using System.Collections.Frozen;

namespace Shaderlyn.Semantics.Symbols;

/// <summary>ワークグラフのノードの、レコードと出力の型 (シェーダーモデル 6.8)。</summary>
/// <remarks>メソッドと添字は、DXC 1.10 の実測に基づく。</remarks>
internal static class HlslNodeObjects
{
    /// <param name="HasSubscript">添字で要素を取り出せるか。</param>
    /// <param name="IsReadOnly">レコードが読み取り専用か。</param>
    /// <param name="Element">添字で取り出した要素の型。レコードの場合は <see langword="null"/>。</param>
    /// <param name="Methods">メソッドの名前と、引数の数の下限と上限。</param>
    internal sealed record NodeObject(bool HasSubscript, bool IsReadOnly, string? Element, FrozenDictionary<string, (int Minimum, int Maximum)> Methods)
    {
        /// <summary>レコードを取り出せる型か。</summary>
        public bool HasRecord => Methods.ContainsKey("Get");
    }

    private static readonly (string, int, int) Get = ("Get", 0, 0);
    private static readonly (string, int, int) GetAt = ("Get", 0, 1);
    private static readonly (string, int, int) Count = ("Count", 0, 0);
    private static readonly (string, int, int) Finished = ("FinishedCrossGroupSharing", 0, 0);
    private static readonly (string, int, int) Complete = ("OutputComplete", 0, 0);
    private static readonly (string, int, int) IsValid = ("IsValid", 0, 0);

    private static readonly FrozenDictionary<string, NodeObject> Objects = new Dictionary<string, NodeObject>
    {
        ["DispatchNodeInputRecord"] = Create(false, true, null, Get),
        ["RWDispatchNodeInputRecord"] = Create(false, false, null, Get, Finished),
        ["GroupNodeInputRecords"] = Create(true, true, null, GetAt, Count),
        ["RWGroupNodeInputRecords"] = Create(true, false, null, GetAt, Count),
        ["ThreadNodeInputRecord"] = Create(false, true, null, Get),
        ["RWThreadNodeInputRecord"] = Create(false, false, null, Get),
        ["EmptyNodeInput"] = Create(false, false, null, Count),
        ["ThreadNodeOutputRecords"] = Create(true, false, null, GetAt, Complete),
        ["GroupNodeOutputRecords"] = Create(true, false, null, GetAt, Complete),
        ["NodeOutput"] = Create(false, false, null, ("GetThreadNodeOutputRecords", 1, 1), ("GetGroupNodeOutputRecords", 1, 1), IsValid),
        ["NodeOutputArray"] = Create(true, false, "NodeOutput"),
        ["EmptyNodeOutput"] = Create(false, false, null, ("ThreadIncrementOutputCount", 1, 1), ("GroupIncrementOutputCount", 1, 1), IsValid),
        ["EmptyNodeOutputArray"] = Create(true, false, "EmptyNodeOutput"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>型の名前から、レコードか出力の型を検索する。</summary>
    /// <param name="type">型引数を除いた型の名前。</param>
    /// <returns>該当しない場合は <see langword="null"/>。</returns>
    public static NodeObject? Find(string? type) => type is null ? null : Objects.GetValueOrDefault(type);

    private static NodeObject Create(bool hasSubscript, bool isReadOnly, string? element, params (string Name, int Minimum, int Maximum)[] methods)
        => new(hasSubscript, isReadOnly, element, methods.ToFrozenDictionary(m => m.Name, m => (m.Minimum, m.Maximum), StringComparer.Ordinal));
}
