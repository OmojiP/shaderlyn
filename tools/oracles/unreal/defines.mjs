// エンジンがシェーダーに定義したマクロと、--unreal-generate が C++ から求めた値を比較する。
//
// 使い方 (リポジトリのルートで):
//   node tools/oracles/unreal/defines.mjs <デバッグ出力のフォルダー> <生成先のフォルダー> --engine=<Engine のフォルダー> [--details]
//
// デバッグ出力は、r.DumpShaderDebugInfo=1 でグローバルシェーダーをコンパイルして作る (…/ShaderDebugInfo/PCD3D_SM6/Global)。
// エンジンはシェーダーごとのファイルに、定義したすべてのマクロを「// #define 名前 値」と書き出す。
// 決めた値が違うマクロがあれば、終了コードは 1。使い方の誤りは 2。

import { closeSync, openSync, readdirSync, readFileSync, readSync } from "node:fs";
import { join } from "node:path";

const args = process.argv.slice(2);
const [dump, generated] = args.filter(a => !a.startsWith("--"));
const engine = args.find(a => a.startsWith("--engine="))?.slice(9);
const details = args.includes("--details");

if (!dump || !generated || !engine) {
  console.error("使い方: node tools/oracles/unreal/defines.mjs <デバッグ出力のフォルダー> <生成先のフォルダー> --engine=<Engine のフォルダー> [--details]");
  process.exit(2);
}

/** ファイルの先頭にある定義を読む。後ろの展開済みのコードは大きいので読まない。 */
function readDefines(file) {
  const handle = openSync(file, "r");
  const buffer = Buffer.alloc(60000);
  const length = readSync(handle, buffer, 0, buffer.length, 0);
  closeSync(handle);
  const text = buffer[0] === 0xff && buffer[1] === 0xfe ? buffer.toString("utf16le", 2, length) : buffer.toString("utf8", 0, length);
  return new Map([...text.matchAll(/^\/\/\s*#define[ \t]+(\w+)(?:[ \t]+(.*?))?[ \t]*\r?$/gm)].map(m => [m[1], m[2] ?? ""]));
}

/** シェーダーの種類ごとの、パーミュテーションの定義の一覧。フォルダーの 1 段目がシェーダーの種類。 */
const compiled = new Map();

function walk(folder, shader) {
  for (const entry of readdirSync(folder, { withFileTypes: true })) {
    const path = join(folder, entry.name);

    if (entry.isDirectory()) {
      walk(path, shader ?? entry.name);
    } else if (shader && /\.usf$/.test(entry.name) && !entry.name.includes("_Stripped")) {
      const defines = readDefines(path);

      if (defines.size > 0) {
        compiled.set(shader, [...(compiled.get(shader) ?? []), defines]);
      }
    }
  }
}

walk(dump);

/** エンジンが、出力するフォルダーの名前を短くする規則。 */
const abbreviations = [...readFileSync(join(engine, "Source/Runtime/Engine/Private/ShaderCompiler/ShaderCompiler.cpp"), "utf8")
  .matchAll(/DebugGroupName\.ReplaceInline\(TEXT\("([^"]+)"\),\s*TEXT\("([^"]*)"\)/g)].map(m => [m[1], m[2]]);
const shorten = name => abbreviations.reduce((s, [from, to]) => s.replaceAll(from, to), /^[FT]/.test(name) ? name.slice(1) : name);
const flat = name => name.replace(/[^A-Za-z0-9]/g, "").toLowerCase();

const globals = new Map();
const classes = new Map();

for (const line of readFileSync(join(generated, "ShaderlynShaderClasses.tsv"), "utf8").split(/\r?\n/)) {
  if (!line || line.startsWith("#")) {
    continue;
  }

  const [name, kind, key, value] = line.split("\t");

  if (kind === "global") {
    globals.set(key, value);
    continue;
  }

  const record = classes.get(name) ?? classes.set(name, { define: new Map(), permutation: new Map(), varies: new Set(), never: false }).get(name);

  if (kind === "never") {
    record.never = true;
  } else if (kind === "varies") {
    record.varies.add(key);
  } else if (kind === "define" || kind === "permutation") {
    record[kind].set(key, value);
  }
}

const byFolder = new Map([...classes].map(([name, record]) => [flat(shorten(name)), record]));
const same = (a, b) => a === b
  || (a !== "" && b !== "" && Number.isFinite(parseFloat(a)) && /^[-+.\deEf]+$/.test(a) && /^[-+.\deEf]+$/.test(b) && parseFloat(a) === parseFloat(b))
  || (a === "true" && b === "1") || (a === "false" && b === "0");

const wrong = [];
const never = [];
const unknown = new Map();
let decided = 0;
let without = 0;

for (const [shader, permutations] of compiled) {
  const record = byFolder.get(flat(shader));

  if (!record) {
    without++;
  } else if (record.never) {
    never.push(shader);
  }

  const values = new Map();

  for (const defines of permutations) {
    for (const [name, value] of defines) {
      (values.get(name) ?? values.set(name, new Set()).get(name)).add(value);
    }
  }

  for (const [name, actual] of values) {
    // エントリポイントの名前のマクロは、大文字と小文字だけが違うクラスの定義と区別できない。
    if (name.toLowerCase() === [...actual][0].toLowerCase()) {
      continue;
    }

    const permutation = record?.permutation.get(name)?.split(" ");
    const expected = permutation ?? [record?.define.get(name) ?? globals.get(name)];

    if (expected[0] === undefined || expected.some(e => e.includes("?"))) {
      if (!record?.varies.has(name)) {
        unknown.set(name, (unknown.get(name) ?? 0) + 1);
      }

      continue;
    }

    decided++;
    const bad = [...actual].filter(a => !expected.some(e => same(a, e)));

    if (bad.length > 0) {
      wrong.push(`${shader} ${name}: エンジン ${bad.join(" ")} / 求めた値 ${expected.join(" ")}`);
    }
  }
}

console.log(`シェーダー ${compiled.size} 種類 (${[...compiled.values()].reduce((n, p) => n + p.length, 0)} 件)、クラスを特定できないもの ${without} 種類`);
console.log(`値を求めた定義 ${decided} か所のうち、エンジンと違うもの ${wrong.length} か所。コンパイルされないとしたのに、コンパイルされるもの ${never.length} 種類`);
console.log([...wrong, ...never].join("\n"));

if (details) {
  console.log(`値を求めていないマクロ ${unknown.size} 個 (定義するシェーダーの種類の数)`);
  console.log([...unknown].sort((a, b) => b[1] - a[1]).map(([name, count]) => `  ${name} ${count}`).join("\n"));
}

process.exit(wrong.length + never.length > 0 ? 1 : 0);
