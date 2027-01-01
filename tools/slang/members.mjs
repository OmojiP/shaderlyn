// Slang の組み込みの型 (テクスチャ・バッファ・サンプラーなど) のメンバーと、メソッドの仮引数の形を、slangc に掛けて表にする。
//
//   node tools/slang/members.mjs --slangc <slangc の実行ファイル> [<slang のリポジトリ>]   (既定は .work/corpus/slang-tests)
//
// 出力: src/Shaderlyn.Semantics/Symbols/SlangMembers.g.txt。1 行に 1 つの多重定義で、「型.メンバー<TAB>仮引数;仮引数;…」。
// 仮引数の形は signatures.mjs と同じで、添字 (型.[]) も 1 つの仮引数で表す。
// メソッドでないメンバーと、仮引数の形を特定できないメソッドは「型.メンバー<TAB>?」とする。表に存在する型の、表に存在しないメンバーは存在しない。
// 要素の型によって異なるメンバーは、どれかの要素の型で存在すれば表に加える。
// 数値の型のメンバーは、スカラー・ベクトル・行列の種類ごとに「$scalar.メンバー<TAB>?」とする。値と型の名前のどちらかから参照できれば表に加える。
import { execFile } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";

const args = process.argv.slice(2);
const at = args.indexOf("--slangc");
const slangc = at >= 0 ? args.splice(at, 2)[1] : "slangc";
const root = resolve(args[0] ?? join(".work", "corpus", "slang-tests"));

const textures = ["1D", "2D", "3D", "Cube", "1DArray", "2DArray", "CubeArray", "2DMS", "2DMSArray"];
const writable = ["1D", "2D", "3D", "1DArray", "2DArray"];
const generic = [
  ...textures.map(t => `Texture${t}`),
  ...writable.flatMap(t => [`RWTexture${t}`, `RasterizerOrderedTexture${t}`]),
  "Buffer", "RWBuffer", "RasterizerOrderedBuffer",
  "StructuredBuffer", "RWStructuredBuffer", "RasterizerOrderedStructuredBuffer", "AppendStructuredBuffer", "ConsumeStructuredBuffer",
];
const plain = ["ByteAddressBuffer", "RWByteAddressBuffer", "RasterizerOrderedByteAddressBuffer", "SamplerState", "SamplerComparisonState", "RaytracingAccelerationStructure"];
const elements = ["float", "float2", "float3", "float4", "int", "int2", "int4", "uint", "uint2", "uint3", "uint4"];
const probes = [...generic.flatMap(type => elements.map(element => ({ type, text: `${type}<${element}>` }))), ...plain.map(type => ({ type, text: type }))];

// メンバーの名前の候補は、標準ライブラリのソースに現れる名前と、C++ のコードで組み立てる名前 (HLSL のメソッドの表に存在する)。
const names = new Set();

// 引数から型引数を推論する ByteAddressBuffer のメソッド (Store<T>(uint, T))。この多重定義は候補の診断に現れない。
const inferred = new Set();
for (const file of ["core", "diff", "glsl", "hlsl"]) {
  const text = readFileSync(join(root, "source", "slang", `${file}.meta.slang`), "utf8");
  for (const [name] of text.matchAll(/\b[A-Za-z_]\w*\b/g)) names.add(name);
  for (const [, name] of text.matchAll(/\bvoid\s+(\w+)\s*<\s*T\b[^>]*>\s*\([^)]*\bT\s+\w+[^)]*\)/g)) inferred.add(name);
}
for (const [, name] of readFileSync(join("src", "Shaderlyn.Semantics", "Symbols", "HlslMethodSignatures.g.cs"), "utf8").matchAll(/"(\w+)"/g)) names.add(name);
for (const part of ["", "Red", "Green", "Blue", "Alpha", "Cmp", "CmpRed", "CmpGreen", "CmpBlue", "CmpAlpha", "Raw"]) names.add(`Gather${part}`);
for (const op of ["Add", "And", "Or", "Xor", "Min", "Max", "Exchange", "CompareExchange", "CompareStore"]) for (const suffix of ["", "64", "F16", "F32", "F64", "I64", "U64", "Float", "FloatBitwise"]) names.add(`Interlocked${op}${suffix}`);
for (const op of ["Add", "And", "Or", "Xor", "Min", "Max", "Exchange"]) inferred.add(`Interlocked${op}64`);
for (const granularity of ["Coarse", "Fine"]) for (const suffix of ["", "Bias", "Clamp", "BiasClamp", "Level", "Grad", "GradClamp"]) names.add(`queryFootprint${granularity}${suffix}`);

const keywords = new Set("if else for while do switch case default return break continue struct class interface enum namespace import typedef typealias extension this This true false in out inout is as let var func property static const throws try catch defer new no_diff nullptr none sizeof alignof countof expand each where using module implementing include export public private internal extern override ref uniform groupshared".split(" "));
const members = [...names].filter(n => !keywords.has(n) && !n.startsWith("__")).sort();

const directory = mkdtempSync(join(tmpdir(), "slang-members-"));
const run = (name, source) => new Promise(done => {
  const path = join(directory, `${name}.slang`);
  writeFileSync(path, source);
  execFile(slangc, [path, "-no-codegen", "-target", "spirv"], { maxBuffer: 1 << 30 }, (_, stdout, stderr) => done(stdout + stderr));
});

const numeric = /^(bool|half|float|double|int|uint|u?int(8|16|32|64)_t|float(16|32|64)_t)([1-4](x[1-4])?)?$/;
const shape = text => {
  const out = /^(out|inout|ref|__ref)\s+/.test(text) ? "&" : "";
  const type = text.replace(/^((out|inout|ref|__ref|constref|borrow|no_diff|constexpr)\s+)+/, "").replace(/^vector<(\w+),(\d)>$/, "$1$2").trim();
  const name = /^([A-Za-z_]\w*)(?:<.*>)?$/.exec(type)?.[1];
  return out + (numeric.test(type) ? `C<${type}>` : /^(Sampler(Comparison)?State|Texture\w+|\w+Buffer)$/.test(name ?? "") ? `X<${name}>` : "*");
};

/** 診断を、行ごとに (コード・候補の宣言) へ分ける。 */
const parse = output => {
  const lines = new Map();
  let current;
  for (const block of output.split(/\r?\n(?=(?:error|note|warning)\[)/)) {
    const error = /^error\[(E\d+)\]: [^\n]*\n\s*--> [^\n]*?\.slang:(\d+)/.exec(block.replace(/\r/g, ""));
    if (error) {
      const line = +error[2];
      if (!lines.has(line)) lines.set(line, { codes: [], candidates: [] });
      current = lines.get(line);
      current.codes.push(error[1]);
    } else if (current) {
      const candidate = /^note\[E40011\]: candidate: (.*)/.exec(block);
      if (candidate) current.candidates.push(candidate[1].trim());
    }
  }
  return lines;
};

const split = text => {
  const parts = [];
  let depth = 0;
  let from = 0;
  for (let i = 0; i <= text.length; i++) {
    if (i === text.length || (text[i] === "," && depth === 0)) {
      parts.push(text.slice(from, i).trim());
      from = i + 1;
    } else {
      depth += "<([".includes(text[i]) ? 1 : ">)]".includes(text[i]) ? -1 : 0;
    }
  }
  return parts.filter(p => p);
};

const rows = new Set();
let next = 0;
const worker = async () => {
  while (next < probes.length) {
    const index = next++;
    const { type, text } = probes[index];
    const header = `struct Zz{int q;}\n${text} x;\nvoid t(){Zz z;uint u=0;uint2 u2=0;uint3 u3=0;uint4 u4=0;\n`;
    const bad = Array(12).fill("z").join(",");
    const indices = ["u", "u2", "u3", "u4"];
    const source = `${header}${members.map(m => `x.${m}(${bad});`).join("\n")}\n${indices.map(i => `{let v=x[${i}];}`).join("\n")}\n}\n`;
    const result = parse(await run(`p${index}`, source));
    const first = 4;

    members.forEach((member, i) => {
      const found = result.get(first + i);
      if (found?.codes.includes("E30027")) return;
      const shapes = (found?.candidates ?? []).map(c => {
        const m = /^func .*?\.\w+\((.*)\) -> /.exec(c);
        return m && !(type.endsWith("ByteAddressBuffer") && inferred.has(member)) ? split(m[1]).map(shape).join(";") : "?";
      });
      for (const s of shapes.length === 0 || shapes.includes("?") ? ["?"] : shapes) rows.add(`${type}.${member}\t${s}`);
    });

    const accepted = indices.map((_, i) => !result.has(first + members.length + i));
    const longest = accepted.lastIndexOf(true);
    if (longest >= 0) rows.add(`${type}.[]\t${longest === 0 ? "S" : `C<uint${longest + 1}>`}`);
  }
};
await Promise.all(Array.from({ length: 6 }, worker));

const numericTypes = {
  scalar: ["float", "half", "double", "int", "uint", "int64_t", "uint8_t", "bool"],
  vector: ["float3", "half2", "int3", "uint4", "bool2"],
  matrix: ["float3x3", "float2x4", "int4x4"],
};
for (const [kind, types] of Object.entries(numericTypes)) for (const type of types) for (const target of ["x", type]) {
  const result = parse(await run("numeric", `void t(){${type} x;\n${members.map(m => `{let v=${target}.${m};}`).join("\n")}\n}\n`));
  members.forEach((member, i) => {
    if (!result.get(2 + i)?.codes.includes("E30027")) rows.add(`$${kind}.${member}\t?`);
  });
}
rmSync(directory, { recursive: true, force: true });

// 要素の型を受け取るメソッドは、測定した要素の型だけに制限しない。
for (const row of [...rows].filter(r => r.startsWith("AppendStructuredBuffer.Append\t"))) rows.delete(row);
rows.add("AppendStructuredBuffer.Append\t*");

// 形を特定できない多重定義を持つメンバーは、? だけにする。
const open = new Set([...rows].filter(r => r.endsWith("\t?")).map(r => r.split("\t")[0]));
const kept = [...rows].filter(r => r.endsWith("\t?") || !open.has(r.split("\t")[0])).sort();
const out = join("src", "Shaderlyn.Semantics", "Symbols", "SlangMembers.g.txt");
writeFileSync(out, [
  "# 元のデータ: slangc 2026.19 の診断 (候補の名前は slang のソースの source/slang/*.meta.slang から集める)。ライセンスは THIRD-PARTY-NOTICES.txt にある。",
  "# tools/slang/members.mjs が作る。手で書き換えない。",
  ...kept,
].join("\n") + "\n");
console.log(`${out}: ${members.length} 個の名前を ${probes.length} 個の型で確認。${new Set(kept.map(r => r.split("\t")[0])).size} 個のメンバー、${kept.length} 行`);
