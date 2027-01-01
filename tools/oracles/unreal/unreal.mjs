// シェーダーを Unreal Engine の ShaderCompileWorker でコンパイルし、エラーの行を JSON に記録する。compare.mjs が正解として読み込む。
//
// 使い方 (リポジトリのルートで、Windows だけ):
//   node tools/oracles/unreal/unreal.mjs <dxc か fxc の正解の JSON>... --cases=<写しを置くフォルダー> --out=<JSON のパス> [--format=PCD3D_SM6] [--jobs=4]
//
// ShaderCompileWorker.exe の場所は環境変数 SHADERLYN_SCW で渡す (Engine/Binaries/Win64)。
// record.mjs が記録した試験のうち、1 つのエントリポイントをコンパイルするものを .usf に写してコンパイルする。
// 直接のコンパイル (-directcompile) は前処理済みのコードを受け取るので、#include と -D・-I を使用する試験は除く。
// HLSL のバージョンと 16 ビットの型は、エンジンがデバッグ用に書き出すファイルと同じ形 (BASE64_ENV) で、写しの末尾に書いて渡す。
// 終了コードは、記録できれば 0、コンパイラが起動しない場合は 1、使い方の誤りは 2。

import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { basename, dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { entryOf, targetOf, valuesOf } from "../hlsl.mjs";

const args = process.argv.slice(2);
const option = name => args.find(a => a.startsWith(`--${name}=`))?.slice(name.length + 3);
const sources = args.filter(a => !a.startsWith("--"));
const cases = option("cases") && resolve(option("cases"));
const out = option("out");
const format = option("format") ?? "PCD3D_SM6";
// SM5 は FXC でコンパイルする。HLSL 2021 を指定すると、FXC を使用しない。
const legacy = format.endsWith("_SM5");
const jobs = Number(option("jobs")) || 4;
const worker = process.env.SHADERLYN_SCW;

if (sources.length === 0 || !cases || !out || !worker || !existsSync(worker)) {
  console.error("使い方: SHADERLYN_SCW=<ShaderCompileWorker.exe> node tools/oracles/unreal/unreal.mjs <正解の JSON>... --cases=<フォルダー> --out=<JSON のパス> [--format=PCD3D_SM6] [--jobs=4]");
  process.exit(2);
}

/** エンジンのステージの引数。UE 5 はハルシェーダーとドメインシェーダーを使用しない。 */
const STAGES = { vs: "vs", ps: "ps", cs: "cs", gs: "gs", ms: "ms", as: "as" };

/** ECompilerFlags の番号 (ShaderCompilerCore.h)。 */
const HLSL2021 = 28;
const ALLOW_REAL_TYPES = 26;

mkdirSync(cases, { recursive: true });
const list = [];
let skipped = 0;

for (const source of sources) {
  const oracle = JSON.parse(readFileSync(source, "utf8"));

  for (const [path, { args: line }] of Object.entries(oracle.files)) {
    const words = (line ?? "").split(/\s+/).filter(w => w.length > 0);
    const stage = STAGES[targetOf(words)?.slice(0, 2)];
    const text = existsSync(path) ? readFileSync(path, "utf8") : "";

    if (!stage || valuesOf(words, "D").length + valuesOf(words, "I").length > 0 || /^\s*#\s*include/m.test(text) || words.some(w => /^[-/](spirv|rootsig-define|Gec|exports)/.test(w))) {
      skipped++;
      continue;
    }

    const version = words.find((w, i) => /^[-/]HV$/.test(words[i - 1] ?? "")) ?? (legacy ? "2018" : "2021");
    if (!["2018", "2021"].includes(version)) {
      skipped++;
      continue;
    }

    const flags = [...(version === "2021" ? [HLSL2021] : []), ...(words.some(w => /^[-/]enable-16bit-types$/.test(w)) ? [ALLOW_REAL_TYPES] : [])];
    const file = join(cases, `${String(list.length).padStart(4, "0")}_${basename(path).replace(/\.\w+$/, "").replace(/[^\w.-]/g, "_")}.usf`);
    writeFileSync(file, `${text.replace(/\n?$/, "\n")}${environment(flags)}`);
    list.push({ file, stage, entry: entryOf(words) ?? "main", version, flags, source: path });
  }
}

const directory = mkdtempSync(join(tmpdir(), "shaderlyn-unreal-"));
const listPath = join(directory, "list.txt");
const rawPath = join(directory, "raw.json");
writeFileSync(listPath, list.map(c => [format, c.stage, c.entry, c.file.replaceAll("\\", "/")].join("\t")).join("\r\n"));
const run = spawnSync("powershell", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", join(dirname(fileURLToPath(import.meta.url)), "scw.ps1"), listPath, rawPath, String(jobs)], { stdio: "inherit" });

if (run.status !== 0 || !existsSync(rawPath)) {
  console.error("ShaderCompileWorker の結果を取得できませんでした。");
  process.exit(1);
}

const raw = JSON.parse(readFileSync(rawPath, "utf8"));
rmSync(directory, { recursive: true, force: true });
const files = {};
list.forEach((c, i) => {
  const { errors, warnings } = parse(raw[i].output);
  const lines = sourceLines(readFileSync(c.file, "utf8"));
  for (const diagnostic of [...errors, ...warnings]) {
    diagnostic.line = lines[diagnostic.line - 1] ?? diagnostic.line;
  }
  files[c.file] = { errors, warnings, entry: c.entry, stage: c.stage, version: c.version, realTypes: c.flags.includes(ALLOW_REAL_TYPES) };
});
mkdirSync(dirname(resolve(out)), { recursive: true });
writeFileSync(out, JSON.stringify({ language: "unreal", tool: `ShaderCompileWorker ${engineVersion()} ${format}`, format, engine: resolve(dirname(worker), "../..").replaceAll("\\", "/"), files }, null, 1));
console.log(`${out}: ${list.length} ファイル、エラーのあるもの ${Object.values(files).filter(f => f.errors.length > 0).length}、除いたもの ${skipped}`);

/** コンパイラの設定だけを持つ、エンジンの環境の書き出し。フラグの後ろ (描画先の形式・リソースの表など) は空にする。 */
function environment(flags) {
  const data = Buffer.alloc(76);
  data.writeBigUInt64LE(flags.reduce((all, flag) => all | (1n << BigInt(flag)), 0n), 4);
  return `/* BASE64_ENV\n${data.toString("base64")}\nBASE64_ENV */\n`;
}

/** 出力から、行のある誤りと警告、行のない誤りを取り出す。 */
function parse(output) {
  const errors = [];
  const warnings = [];

  for (const line of output.split(/\r?\n/)) {
    const located = /^__UE_FILENAME_SENTINEL:(\d+):\d+: (?:fatal )?(error|warning): (.*)$/.exec(line)
      ?? /^(?:.*\.usf)?\((\d+),[\d-]+\): (error|warning) (.*)$/.exec(line);

    if (located) {
      (located[2] === "error" ? errors : warnings).push({ line: Number(located[1]), message: located[3] });
    } else if (/^(?:.*: |Internal Compiler )?(?:fatal )?error: |^TIMEOUT|Fatal error/.test(line)) {
      errors.push({ line: 0, message: line });
    }
  }

  // コンパイラやエンジンが誤りを出力せずに終了した場合は、エンジンの確認の失敗か、scw.ps1 が加えた異常終了の行だけが残る。
  const abort = /Ensure condition failed: bSuccess|Assertion failed: [^\[\n]*|^CRASH: \w+/m.exec(output);
  if (errors.length === 0 && abort) {
    errors.push({ line: 0, message: abort[0].trim() });
  }

  return { errors, warnings };
}

/**
 * ShaderCompileWorker が報告する行に当たる、元のコードの行の一覧 (添字は報告される行 - 1)。
 * エンジンは、コメント・空行・#line を取り除いてからコンパイルする (ShaderPreprocessTypes.cpp の StripCode)。直接のコンパイルでは行を元に戻さない。
 */
function sourceLines(text) {
  const lines = [];
  let line = 1;
  let empty = true;

  for (let i = 0; i < text.length;) {
    if (text[i] === "\r" || text[i] === "\n") {
      if (!empty) {
        lines.push(line);
      }
      empty = true;
      line++;
      i += text.startsWith("\r\n", i) ? 2 : 1;
    } else if (text.startsWith("//", i)) {
      while (i < text.length && !/[\r\n]/.test(text[i])) i++;
    } else if (text.startsWith("/*", i)) {
      const end = text.indexOf("*/", i + 2);
      const next = end < 0 ? text.length : end + 2;
      line += text.slice(i, next).split("\n").length - 1;
      i = next;
    } else if (text.startsWith("#line", i)) {
      while (i < text.length && text[i] !== "\n") i++;
      i++;
      line++;
    } else {
      empty = false;
      i++;
    }
  }

  return lines;
}

function engineVersion() {
  try {
    const { MajorVersion, MinorVersion, PatchVersion } = JSON.parse(readFileSync(join(dirname(worker), "../../Build/Build.version"), "utf8"));
    return `${MajorVersion}.${MinorVersion}.${PatchVersion}`;
  } catch {
    return "";
  }
}
