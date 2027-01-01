// GLSL の書き方を有効にした場合だけ使用できる名前を、slangc に掛けて表にする。
//
//   node tools/slang/glsl-names.mjs --slangc <slangc の実行ファイル>
//
// 出力: src/Shaderlyn.Semantics/Symbols/SlangGlslNames.g.txt。1 行に 1 つの名前。
// 候補は SlangStdlib.g.txt と GlslBuiltins.g.txt の名前で、そのままでは未宣言 (E30015) になり、import glsl; を書くと未宣言にならないものを表に加える。
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const args = process.argv.slice(2);
const at = args.indexOf("--slangc");
const slangc = at >= 0 ? args.splice(at, 2)[1] : "slangc";
const symbols = join("src", "Shaderlyn.Semantics", "Symbols");
const names = new Set();

for (const line of readFileSync(join(symbols, "SlangStdlib.g.txt"), "utf8").split(/\r?\n/)) {
  const [kind, name, module] = line.split("\t");
  if (/^[TFV]$/.test(kind) && /^[A-Za-z_]\w*$/.test(name) && !module) names.add(name);
}

for (const [, name] of readFileSync(join(symbols, "GlslBuiltins.g.txt"), "utf8").matchAll(/(?:^|[\t ])([A-Za-z_]\w*)(?=[\t (;]|$)/gm)) names.add(name);

const folder = mkdtempSync(join(tmpdir(), "slang-glsl-"));

/** 未宣言になる名前。 */
function undeclared(candidates, head) {
  const missing = new Set();
  const size = 40;
  for (let i = 0; i < candidates.length; i += size) {
    const part = candidates.slice(i, i + size);
    const file = join(folder, "a.slang");
    writeFileSync(file, `${head}\nvoid f()\n{\n${part.map(name => `{ let probe_ = ${name}; }`).join("\n")}\n}\n`);
    const run = spawnSync(slangc, [file, "-target", "hlsl"], { encoding: "utf8" });
    const text = run.stdout + run.stderr;
    for (const name of part) {
      if (new RegExp(`undefined identifier[^\\n]*['"\`]${name}['"\`]`).test(text) || text.split(/(?=error\[)/).some(block => block.startsWith("error[E30015]") && new RegExp(`\\{ let probe_ = ${name}; \\}`).test(block))) missing.add(name);
    }
  }
  return missing;
}

try {
  const candidates = [...names].sort();
  const plain = undeclared(candidates, "");
  const imported = undeclared([...plain], "import glsl;");
  const result = [...plain].filter(name => !imported.has(name)).sort();
  writeFileSync(join(symbols, "SlangGlslNames.g.txt"), [
    "# slangc 2026.19 の結果。tools/slang/glsl-names.mjs が作る。手で書き換えない。",
    ...result, ""].join("\n"));
  console.log(`候補 ${candidates.length}、未宣言 ${plain.size}、GLSL だけ ${result.length}`);
} finally {
  rmSync(folder, { recursive: true, force: true });
}
