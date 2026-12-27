// Slang の標準ライブラリ (slang のソースの source/slang/*.meta.slang) の、関数の外で宣言した関数の仮引数の形を表にする。
//
//   node tools/slang/signatures.mjs [<slang のリポジトリ>]   (既定は .work/corpus/slang-tests)
//
// 出力: src/Shaderlyn.Semantics/Symbols/SlangFunctions.g.txt。1 行に 1 つの多重定義で、「名前<TAB>仮引数;仮引数;…」。
// 仮引数は次の形にする。末尾の = は既定値を持つことを、先頭の & は out / inout であることを示す。
//   S      組み込みのスカラーの型だけを受け付ける型の仮引数 (T : __BuiltinFloatingPointType)
//   V<N>   vector<T, N>。N は型の仮引数の名前か数
//   M<N,M> matrix<T, N, M>
//   C<型>  数値の型 (uint・float3)
//   X<型>  数値でない型 (CoopVec・Texture2D・Ptr など)。数値を受け付けない
//   *      そのほか。どの値も受け付けるものとして扱う
// S・V・M と、型の仮引数そのものの * の後ろには、「:制約の種類:型の仮引数の名前」を付ける。
//   F 浮動小数 (__BuiltinFloatingPointType)、I 整数 (__BuiltinIntegerType など)、A そのほかの組み込みの型だけの制約、C インターフェイスの制約、N 制約が存在しない
// 仮引数の形を決められない多重定義 (可変長のもの、C++ のコードで組み立てるもの) は、「名前<TAB>?」とする。
// GLSL の書き方を有効にした場合だけ使用できる多重定義 (glsl.meta.slang だけにあるもの) は、3 列目に glsl を付ける。
import { readFileSync, writeFileSync } from "node:fs";
import { join, resolve } from "node:path";

const root = resolve(process.argv[2] ?? join(".work", "corpus", "slang-tests"));
const rows = new Set();
const glslRows = new Set();
let current = rows;
const scalarOnly = /^__Builtin(FloatingPoint|Real|Arithmetic|SignedArithmetic|Integer|Logical|Int32|Int64)?Type$/;
const numeric = /^(bool|half|float|double|int|uint|u?int(8|16|32|64)_t|float(16|32|64)_t)([1-4](x[1-4])?)?$/;

const opaque = /^(CoopVec|CoopMat|Tensor\w*|Ptr|DescriptorHandle|(RW|RasterizerOrdered)?(Texture|StructuredBuffer|ByteAddressBuffer|Buffer)\w*|Sampler\w*|sampler\w+|image\w+|uimage\w+|iimage\w+|\w*texture\w*|DifferentialPair|RayDesc|HitObject|RaytracingAccelerationStructure|String|NativeString|__none_t|__\w*Texture\w*|__TextureImpl|_Texture)$/;

const split = source => {
  // 関数の型 (functype (A) -> B) の -> は、括弧ではない。
  const text = source.replaceAll("->", "→");
  const parts = [];
  let depth = 0;
  let current = "";
  for (const c of text) {
    depth += "<([{".includes(c) ? 1 : ">)]}".includes(c) ? -1 : 0;
    if (c === "," && depth === 0) {
      parts.push(current);
      current = "";
    } else {
      current += c;
    }
  }
  return [...parts, current].map(p => p.trim()).filter(p => p);
};

/** open にある括弧に対応する閉じ括弧の位置。 */
const close = (text, open) => {
  const pairs = { "(": ")", "<": ">", "{": "}", "[": "]" };
  let depth = 0;
  for (let i = open; i < text.length; i++) {
    if (text[i] === text[open]) depth++;
    if (text[i] === pairs[text[open]] && --depth === 0) return i;
  }
  return -1;
};

for (const file of ["core", "diff", "glsl", "hlsl"]) {
  current = file === "glsl" ? glslRows : rows;
  let text = readFileSync(join(root, "source", "slang", `${file}.meta.slang`), "utf8");
  text = text.replace(/\$\{\{\{\{[\s\S]*?\}\}\}\}/g, " ").replace(/"(?:[^"\\\n]|\\.)*"/g, '""').replace(/\/\*[\s\S]*?\*\//g, " ").replace(/\/\/[^\n]*/g, " ");
  text = text.replace(/\$\([^)]*\)/g, "§").replace(/^\s*#.*$/gm, " ");

  // 名前空間の外と中の宣言だけを、; か { か } で区切って読む。
  let start = 0;
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (c === "}" || c === ";") {
      if (c === ";") declaration(text.slice(start, i));
      start = i + 1;
    } else if (c === "{") {
      const head = text.slice(start, i);
      if (!/\bnamespace\s+[\w.:]+\s*$/.test(head) && !/^\s*__generic\s*<[^{]*>\s*$/.test(head)) {
        declaration(head);
        i = close(text, i);
        if (i < 0) throw new Error(`${file}: 波括弧が閉じていません`);
      }
      start = i + 1;
    }
  }
}

for (const row of glslRows) if (!rows.has(row)) rows.add(`${row}\tglsl`);

// 名前を C++ の繰り返しで作る宣言 (dd$(xOrY) と WaveActive$(opName.name))。制約は __generic の並びと同じ。
for (const [names, kind] of [
  [["x", "y"].flatMap(a => ["", "_coarse", "_fine"].map(s => `dd${a}${s}`)), "F"],
  [["BitAnd", "BitOr", "BitXor"].map(o => `WaveActive${o}`), "I"],
  [["Min", "Max", "Product", "Sum"].map(o => `WaveActive${o}`), "A"],
]) {
  for (const name of names) for (const form of ["S", "V<N>", "M<N,M>"]) rows.add(`${name}\t${form}:${kind}:T`);
}

function declaration(head) {
  const generics = new Map();
  const readGenerics = list => {
    for (const part of split(list)) {
      const m = /^(let\s+|int\s+|uint\s+|bool\s+)?(each\s+)?([A-Za-z_]\w*)\s*(?::\s*([^=]+?))?\s*(?:=.*)?$/.exec(part);
      if (m) generics.set(m[3], m[1] ? "value" : m[2] ? "each" : m[4] ?? "");
    }
  };

  let rest = head.trim();
  for (let m; (m = /^(\[|__generic\s*<|__\w+\s*\()/.exec(rest)); ) {
    const open = m[0].length - 1;
    const end = close(rest, open);
    if (end < 0) return;
    if (m[0].startsWith("__generic")) readGenerics(rest.slice(open + 1, end));
    rest = rest.slice(end + 1).trim();
  }

  // 戻り値の型の vector<…> を、関数の名前と区別する。
  const m = /^([^(=]*?[\s>*\]])(?!(?:vector|matrix)\b)([A-Za-z_]\w*§?\w*)\s*(<|\()/.exec(rest);
  if (!m || /\b(struct|class|interface|enum|extension|typealias|typedef|property|syntax|attribute_syntax|__magic_type|operator|static\s+const|let|var)\b/.test(m[1])) return;
  let open = m[0].length - 1;
  if (m[3] === "<") {
    const end = close(rest, open);
    if (end < 0) return;
    readGenerics(rest.slice(open + 1, end));
    open = end + 1 + /^\s*/.exec(rest.slice(end + 1))[0].length;
    if (rest[open] !== "(") return;
  }
  const end = close(rest, open);
  if (end < 0 || m[2].includes("§")) return;

  // where の制約は、受け付ける型を狭めるだけなので使わない。
  const parameters = split(rest.slice(open + 1, end)).filter(p => p !== "void");
  if (parameters.some(p => /\b(expand|each)\b/.test(p)) || rest.slice(open, end).includes("...") || [...generics.values()].includes("each")) {
    current.add(`${m[2]}\t?`);
    return;
  }

  current.add(`${m[2]}\t${parameters.map(p => encode(p, generics)).join(";")}`);
}

function encode(parameter, generics) {
  const hasDefault = /[^=<>!]=[^=]/.test(parameter);
  let type = parameter.replace(/\s*=[\s\S]*$/, "").trim();
  const isOut = /^(\w+\s+)*(out|inout|__ref|ref)\s/.test(type);
  // f(x : T) の書き方と、T x の書き方。
  const typed = /^(?:\w+\s+)*?([A-Za-z_]\w*)\s*:\s*([^:]+)$/.exec(type);
  type = typed && !/^\w+\s+\w+\s*:/.test(type) ? typed[2] : type.replace(/\s*:\s*\w+$/, "").replace(/\s+[A-Za-z_]\w*\s*((?:\[[^\]]*\])*)$/, "$1");
  type = type.replace(/^((const|constexpr|in|out|inout|__ref|__constref|ref|borrow|no_diff|globallycoherent|constref|precise)\s+)+/, "").trim();
  return `${isOut ? "&" : ""}${shape(type, generics)}${hasDefault ? "=" : ""}`;
}

function shape(type, generics) {
  if (generics.has(type)) return `${scalarOnly.test(generics.get(type)) ? "S" : "*"}${constraint(type, generics)}`;
  if (numeric.test(type)) return `C<${type}>`;
  const m = /^(vector|matrix)\s*<([\s\S]*)>$/.exec(type);
  if (!m) {
    const name = /^([A-Za-z_]\w*)\s*(?:<[\s\S]*>)?$/.exec(type)?.[1];
    return name && !generics.has(name) && opaque.test(name) ? `X<${name}>` : "*";
  }

  const [element, ...lengths] = split(m[2]);
  if (lengths.length !== (m[1] === "vector" ? 1 : 2) || lengths.some(l => !/^\d+$/.test(l) && generics.get(l) !== "value")) return "*";
  return `${m[1] === "vector" ? "V" : "M"}<${lengths.join(",")}>${generics.has(element) ? constraint(element, generics) : ""}`;
}

function constraint(name, generics) {
  const text = generics.get(name);
  if (text === "value" || text === "each") return "";
  const kind = /^__BuiltinFloatingPointType$/.test(text) ? "F" : /^__Builtin(Integer|Int32|Int64)Type$/.test(text) ? "I" : scalarOnly.test(text) ? "A" : text ? "C" : "N";
  return `:${kind}:${name}`;
}

const out = join("src", "Shaderlyn.Semantics", "Symbols", "SlangFunctions.g.txt");
const lines = [
  "# 元のデータ: slang 2026.19 の source/slang/*.meta.slang (https://github.com/shader-slang/slang)。ライセンスは THIRD-PARTY-NOTICES.txt にある。",
  "# tools/slang/signatures.mjs が作る。手で書き換えない。",
  ...[...rows].sort(),
];
writeFileSync(out, lines.join("\n") + "\n");
console.log(`${out}: ${new Set([...rows].map(r => r.split("\t")[0])).size} 個の関数、${rows.size} 個の多重定義`);
