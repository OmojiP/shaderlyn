// 比較で数えない誤りの一覧を読み込み、見落としと誤報告から分ける。compare.mjs と compare-glsl.mjs が --exclusions=<JSON> で使用する。
//
// 一覧の形:
//   { "reasons": { "<理由の名前>": "<説明>" },
//     "entries": [ { "file": "Test/a.frag", "line": 12, "message": "undeclared", "reason": "<理由の名前>", "reportedAt": "CF0302:10" } ] }
//   file       ファイルのパスの末尾 (区切りは /)
//   line       コンパイラの誤りの行。誤報告の場合は Shaderlyn の指摘の行。位置のない誤りの場合は省略する
//   message    コンパイラの文に含まれる文字列。省略した場合は、行だけで比較する。誤報告の場合は Shaderlyn のルール ID
//   kind       "falsePositive" は誤報告。省略した場合は見落とし
//   reportedAt Shaderlyn が同じ原因を報告する「ルール ID:行」。そのエラーがなくなった場合は、除外せずに見落としとして数える

import { readFileSync } from "node:fs";
import { resolve } from "node:path";

const normalize = path => resolve(path).replaceAll("\\", "/").toLowerCase();

export class Exclusions {
  #reasons;
  #entries = new Map();
  #counts = new Map();
  #used = new Set();

  constructor(path) {
    const { reasons = {}, entries = [] } = path ? JSON.parse(readFileSync(path, "utf8")) : {};
    this.#reasons = reasons;

    for (const entry of entries) {
      if (!(entry.reason in reasons)) {
        throw new Error(`${path}: 理由 '${entry.reason}' の説明が reasons に存在しません (${entry.file}:${entry.line ?? "-"})。`);
      }

      const file = entry.file.toLowerCase();
      const name = file.slice(file.lastIndexOf("/") + 1);
      this.#entries.set(name, [...(this.#entries.get(name) ?? []), { ...entry, file }]);
    }
  }

  /** 見落としを、数えるものだけにして返す。ours は、そのファイルを解析した Shaderlyn の指摘。 */
  misses(file, misses, ours) {
    const reported = new Set(ours.filter(d => d.severity === "error").map(d => `${d.id}:${d.line}`));
    return misses.filter(e => !this.#excludes(file, undefined, x => x.line === (e.line ?? undefined) && (!x.message || e.message.includes(x.message)) && (!x.reportedAt || reported.has(x.reportedAt))));
  }

  /** 誤報告を、数えるものだけにして返す。 */
  falsePositives(file, diagnostics) {
    return diagnostics.filter(d => !this.#excludes(file, "falsePositive", x => x.line === d.line && (!x.message || x.message === d.id)));
  }

  /** 数えなかった件数を理由ごとに返し、次の比較のために 0 に戻す。 */
  take() {
    const lines = [...this.#counts].sort((a, b) => b[1] - a[1]).map(([reason, count]) => ({ reason, count, description: this.#reasons[reason] }));
    this.#counts.clear();
    return lines;
  }

  /** 一度も使用しなかった項目。コンパイラの誤りがなくなったか、Shaderlyn が報告するようになったもの。 */
  unused() {
    return [...this.#entries.values()].flat().filter(e => !this.#used.has(e));
  }

  #excludes(file, kind, matches) {
    const path = normalize(file);
    const entry = this.#entries.get(path.slice(path.lastIndexOf("/") + 1))?.find(x => x.kind === kind && (path === x.file || path.endsWith(`/${x.file}`)) && matches(x));

    if (!entry) {
      return false;
    }

    this.#used.add(entry);
    this.#counts.set(entry.reason, (this.#counts.get(entry.reason) ?? 0) + 1);
    return true;
  }
}

/** 数えなかった件数と理由を表示する。 */
export function printExclusions(exclusions) {
  const excluded = exclusions.take();

  if (excluded.length > 0) {
    console.log(`対象外 ${excluded.reduce((sum, e) => sum + e.count, 0)} 件 (見落としと誤報告に含めない):`);
    for (const { count, description } of excluded) {
      console.log(`  ${count} 件: ${description}`);
    }
  }

  const unused = exclusions.unused();

  if (unused.length > 0) {
    console.log(`使用しなかった除外の指定 ${unused.length} 件: ${unused.slice(0, 5).map(e => `${e.file}:${e.line ?? "-"}`).join("、")}${unused.length > 5 ? " など" : ""}`);
  }
}
