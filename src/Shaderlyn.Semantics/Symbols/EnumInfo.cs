using System.Collections.Frozen;

namespace Shaderlyn.Semantics.Symbols;

// enum の型 1 つ分 (HLSL 2021)。
// Name は型の名前。
// IsScoped はenum class / enum struct なら true。
// Members は列挙子の名前。
// BaseType は基になる型 (enum E : uint の uint)。書かなければ null。
// DXC で確かめた規則: enum の型へ入れられるのは同じ enum の値 (か型変換したもの) だけである。
// enum class の値は数へ暗黙に変換されず、== / != (同じ enum どうし) と代入のほかに演算子を使えない。ふつうの enum の値は数へ変換される。++ / -- は使えない。
internal sealed record EnumInfo(string Name, bool IsScoped, FrozenSet<string> Members, string? BaseType = null)
{
    // 列挙子に型の名前の修飾が要るか (enum class のほか、Slang の [UnscopedEnum] の無い enum)。名前の見え方だけに使う。
    public bool MembersNeedQualification { get; init; } = IsScoped;
}
