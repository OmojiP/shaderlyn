// 記録済みの比較を一覧から 1 つずつ実行し、誤報告・見落とし・先走りの件数を前回と比較する。リリースの前に実行する。
//
// 使い方 (リポジトリのルートで):
//   node tools/oracles/regress.mjs <一覧の JSON> [--only=<名前の一部>] [--update] [--out=<フォルダー>]
//
// 一覧の形:
//   { "comparisons": [ { "name": "slang-tests", "tool": "compare.mjs", "args": ["<正解の JSON>", "--use-args"], "env": { }, "counts": { } } ] }
//   tool は compare.mjs (省略した場合) か compare-glsl.mjs。counts は --update が書き込むので、初めは書かなくてよい。
//
// --update: 今回の件数を一覧に書き込む。件数が増えた理由を確認してから使用する。
// --out:    一致しない箇所の一覧を <名前>.txt に書くフォルダー (既定は、一覧と同じ場所の regress)。前回のファイルがあれば、増えた行を表示する。
//
// 終了コードは、どの件数も増えていなければ 0、増えたか、実行できない比較があれば 1、使い方の誤りは 2。

import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const args = process.argv.slice(2);
const option = name => args.find(a => a.startsWith(`--${name}=`))?.slice(name.length + 3);
const [listPath, ...rest] = args.filter(a => !a.startsWith("--"));
const only = option("only");

if (!listPath || rest.length > 0 || !existsSync(listPath)) {
  console.error("使い方: node tools/oracles/regress.mjs <一覧の JSON> [--only=<名前の一部>] [--update] [--out=<フォルダー>]");
  process.exit(2);
}

const list = JSON.parse(readFileSync(listPath, "utf8"));
const out = resolve(option("out") ?? join(dirname(listPath), "regress"));
const tools = dirname(fileURLToPath(import.meta.url));
const selected = list.comparisons.filter(c => !only || c.name.includes(only));
mkdirSync(out, { recursive: true });

if (selected.length === 0) {
  console.error(`'${only ?? ""}' に当てはまる比較が、一覧に存在しません。`);
  process.exit(2);
}

/** 比較の道具の要約の行から、件数を取り出す。正解を複数渡した場合は合計する。要約が無ければ null。 */
function countsOf(tool, output) {
  const sum = pattern => [...output.matchAll(pattern)].reduce((all, m) => all.map((n, i) => n + Number(m[i + 1])), new Array(4).fill(0));

  if (tool === "compare-glsl.mjs") {
    const files = /^ファイル (\d+) 件$/m.exec(output);
    const passed = /^glslang が通す .*?\(エラー (\d+) 件\)、警告のあるファイル (\d+) 件/m.exec(output);
    const failed = /^glslang が誤りにする .*?\(行 (\d+) 件\)/m.exec(output);
    return files && passed && failed ? { ファイル: Number(files[1]), 誤報告: Number(passed[1]), 警告のあるファイル: Number(passed[2]), 見落とし: Number(failed[1]) } : null;
  }

  const summary = /^.*: (\d+) ファイル、コンパイラが誤りにする \d+。誤報告 (\d+) 件、見落とし (\d+) 件、先走り (\d+) 件/gm;
  if (!summary.test(output)) {
    return null;
  }
  summary.lastIndex = 0;
  const [files, falsePositives, misses, early] = sum(summary);
  return { ファイル: files, 誤報告: falsePositives, 見落とし: misses, 先走り: early };
}

let failed = false;

for (const comparison of selected) {
  const tool = comparison.tool ?? "compare.mjs";
  const started = Date.now();
  const run = spawnSync(process.execPath, [join(tools, tool), ...comparison.args, "--details"], { encoding: "utf8", maxBuffer: 1 << 30, env: { ...process.env, ...comparison.env } });
  const counts = countsOf(tool, run.stdout ?? "");
  const seconds = Math.round((Date.now() - started) / 1000);

  if (!counts) {
    failed = true;
    console.log(`${comparison.name}: 実行できませんでした。\n${(run.stderr || run.error?.message || "").trim().split("\n").slice(-3).join("\n")}`);
    continue;
  }

  const before = comparison.counts;
  // ファイルの数は、減った場合も比較の範囲が変わっているため知らせる。
  const worse = before ? Object.keys(counts).filter(k => (k === "ファイル" ? counts[k] !== before[k] : counts[k] > (before[k] ?? 0))) : [];
  const text = Object.entries(counts).map(([k, n]) => `${k} ${n}${before && before[k] !== n ? ` (前回 ${before[k] ?? "なし"})` : ""}`).join("、");
  console.log(`${worse.length > 0 ? "NG" : before ? "OK" : "--"} ${comparison.name}: ${text} (${seconds} 秒)`);

  const file = join(out, `${comparison.name}.txt`);
  const lines = run.stdout.split(/\r?\n/).filter(l => /^(誤報告|見落とし|先走り)/.test(l));

  if (worse.length > 0) {
    failed = true;
    const known = new Set(existsSync(file) ? readFileSync(file, "utf8").split("\n") : lines);
    const added = lines.filter(l => !known.has(l));
    added.slice(0, 20).forEach(l => console.log(`   + ${l.slice(0, 220)}`));
    if (added.length > 20) {
      console.log(`   ほか ${added.length - 20} 行`);
    }
  }

  // 増えた場合は、次の実行でも増えた行を表示できるように、前回のファイルを残す。
  if (worse.length === 0 || args.includes("--update")) {
    writeFileSync(file, lines.join("\n"));
  }

  if (args.includes("--update")) {
    comparison.counts = counts;
    writeFileSync(listPath, JSON.stringify(list, null, 2) + "\n");
  }
}

console.log(failed && !args.includes("--update") ? "件数が増えた比較か、実行できない比較があります。" : "終わりました。");
process.exit(failed && !args.includes("--update") ? 1 : 0);
