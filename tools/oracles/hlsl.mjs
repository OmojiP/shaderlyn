// HLSL のファイルを DXC か FXC に掛けて、誤りの行を集める (record.mjs から使う)。
//
// DXC は SHADERLYN_DXC (無ければ PATH の dxc)、FXC は SHADERLYN_FXC (無ければ PATH の fxc)。
// 誤りは「<ファイル>(<行>,<列>): error X3000: …」(FXC) か「<ファイル>:<行>:<列>: error: …」(DXC) の形で出る。
//
// 引数は、DXC の試験の RUN 行 (// RUN: %dxc …) の、最初のものから読む。2 つ目以降の RUN 行の引数でも掛け、そこで出た誤りと警告を others に記録する。
// %s をファイルのパスにし、出力のファイル (-Fo など)・-verify・-Vd・-fcgl・-ast-dump・パイプの後ろは除く。
// ファイルを入力にしない RUN 行 (%t の .cso を読むものなど) と、プリプロセッサだけを動かす RUN 行 (-P) は使用しない。
// RUN 行の無いファイルは、SHADERLYN_HLSL_ARGS (空白で区切る。-T lib_6_6 など) の引数で掛ける。それも無ければ記録しない。
// FXC は、RUN 行の -T・-E・-D・-I だけを /T・/E・/D・/I にして渡す。シェーダーモデル 6 以上のターゲットは FXC がコンパイルできないので記録しない。
// FXC の結果の注記 (fxc-error {{…}} など) を持つ DXC の試験は、DXC の VerifierHelper.py と同じ手順で掛ける (directive は FXC_VERIFY)。
// 末尾に空の cs_5_1 のエントリポイントを加えて掛け (:FXC_VERIFY_ARGUMENTS: があればその引数、RUN 行にステージを持つターゲットがあればそのエントリポイントで掛ける)、
// 最初の誤りの文かブロックをコメントにして掛け直す。
// これを誤りが出なくなるまで繰り返し、出た誤りと警告をすべて記録する。FXC は最初の誤りで止まることが多いので、行ごとの誤りを集めるための手順。

import { spawn } from "node:child_process";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { cpus, tmpdir } from "node:os";
import { basename, dirname, join, resolve } from "node:path";

/** 出力のファイルを書く引数 (値を後ろに取る)。 */
const OutputOptions = new Set(["Fo", "Fc", "Fe", "Fd", "Fh", "Fre", "Frs", "Fsh", "Fi", "Fx", "ftime-trace"]);

/** 使用しない RUN 行の引数 (ファイルのコンパイルではないもの)。 */
const UnusedOptions = new Set(["P", "dumpbin", "recompile", "link", "extractrootsignature", "Qstrip_rootsignature", "Qstrip_reflect",
  "Qstrip_debug", "setrootsignature", "M", "MD", "MF", "verifyrootsignature", "getprivate", "setprivate", "Qembed_debug"]);

/** 空白で区切る (引用符の中は区切らない)。 */
function split(text) {
  return [...text.trim().matchAll(/"([^"]*)"|(\S+)/g)].map(m => m[1] ?? m[2]);
}

/** 引数の名前 (先頭の - か / を除いたもの)。引数でなければ undefined。 */
function optionName(word) {
  return /^[-/][A-Za-z]/.test(word) ? word.slice(1) : undefined;
}

/** RUN 行それぞれから、dxc に掛ける引数を決める (同じ引数は 1 つにまとめる)。 */
export function allRunArguments(text, path) {
  const found = [];
  for (const match of text.matchAll(/^[ \t]*\/\/[ \t]*RUN:(.*)$/gm)) {
    const args = fromRunLine(match[1], path);
    if (args && !found.some(f => f.join(" ") === args.join(" "))) {
      found.push(args);
    }
  }
  return found;
}

/** 1 つの RUN 行から、dxc に掛ける引数を決める。ファイルのコンパイルでなければ undefined。 */
function fromRunLine(line, path) {
  const words = split(line);
  const start = words.indexOf("%dxc");
  if (start < 0) {
    return undefined;
  }

  const args = [];
  let input = false;
  for (let i = start + 1; i < words.length; i++) {
    // %S はファイルのフォルダー (-I %S/Inputs など)。
    const word = words[i].replaceAll("%S", dirname(path));
    if (["|", ">", "2>", "2>&1", ";", "&&", "||"].includes(word) || word.startsWith(">")) {
      break;
    }
    if (word === "%s") {
      input = true;
      continue;
    }
    const name = optionName(word);
    if (name === undefined) {
      // %t の中間ファイルなど、%s 以外の入力。
      if (word.includes("%")) {
        return undefined;
      }
      args.push(word);
      continue;
    }
    if (UnusedOptions.has(name)) {
      return undefined;
    }
    // -Vd (DXIL の検証を止める) と -fcgl (最適化と検証の前で止める) は、対応する設定が Shaderlyn に存在しないため除く (検証の誤りも記録する)。
    // -ast-dump と -ast-dump-implicit は、構文木の出力だけで止まるため除く。
    if (name === "verify" || name === "Vd" || name === "fcgl" || name.startsWith("ast-dump")) {
      continue;
    }
    // -Fo <パス> と -Fo<パス>、-ftime-trace=<パス> の形がある。
    const output = [...OutputOptions].find(o => name === o || name.startsWith(o));
    if (output) {
      if (name === output && words[i + 1] && optionName(words[i + 1]) === undefined) {
        i++;
      }
      continue;
    }
    if (word.includes("%")) {
      return undefined;
    }
    args.push(word);
  }

  // -T rootsig_1_1 は、ルートシグネチャだけをコンパイルする。
  const target = targetOf(args);
  if (!input || target === undefined || target.startsWith("rootsig")) {
    return undefined;
  }
  return args;
}

/** 引数のターゲット (-T ps_6_0、-Tps_6_0、/T ps_6_0)。複数あれば、dxc と同じく最後のもの。 */
export function targetOf(args) {
  return valuesOf(args, "T").at(-1);
}

/** 引数のエントリポイント (-E main、-Emain)。複数あれば、dxc と同じく最後のもの。 */
export function entryOf(args) {
  return valuesOf(args, "E").at(-1);
}

/**
 * 大文字 1 文字の名前の引数 (-T・-E・-D・-I) の値をすべて返す。値は後ろの語か、名前に続けて書く。
 * 小文字で始まる長い名前の引数 (-enable-16bit-types など) は当たらない。
 */
export function valuesOf(args, letter) {
  const values = [];
  for (let i = 0; i < args.length; i++) {
    const name = optionName(args[i]);
    if (name === letter && args[i + 1] !== undefined) {
      values.push(args[++i]);
    } else if (name?.startsWith(letter) && name.length > 1) {
      values.push(name.slice(1));
    }
  }
  return values;
}

/** dxc の引数から、FXC の引数 (/T・/E・/D・/I) を作る。FXC がコンパイルできないターゲットなら undefined。 */
function fxcArguments(args) {
  const target = targetOf(args);
  const model = target?.match(/_(\d+)_(\d+|x)$/);
  if (!model || Number(model[1]) >= 6) {
    return undefined;
  }
  return ["/T", target, ...["E", "D", "I"].flatMap(letter => valuesOf(args, letter).flatMap(v => [`/${letter}`, v]))];
}

/** 1 つのファイルをコンパイラに掛ける。 */
function run(tool, path, args) {
  const cwd = dirname(path);
  return new Promise(done => {
    const child = spawn(tool, [...args, path], { cwd });
    let stderr = "";
    let stdout = "";
    child.stdout.on("data", chunk => { if (stdout.length < 1 << 20) stdout += chunk; });
    child.stderr.on("data", chunk => { stderr += chunk; });
    const timer = setTimeout(() => child.kill(), 120000);
    child.on("close", code => {
      clearTimeout(timer);
      done({ code, stderr, stdout, cwd });
    });
    child.on("error", error => {
      clearTimeout(timer);
      done({ code: -1, stderr: String(error), stdout, cwd });
    });
  });
}

/** コンパイラの出力から、誤り (error・fatal error) と警告を読む。位置の無い誤りは行 0 にする。 */
function parse(output, cwd, path) {
  const errors = [];
  const warnings = [];
  const unlocated = [];
  const seen = new Set();
  for (const line of output.split(/\r?\n/)) {
    // DXC: <ファイル>:<行>:<列>: error: … (検証の誤りは、列か位置を含まないことがある)  FXC: <ファイル>(<行>,<列>[-<列>]): error X3000: …
    const match = line.match(/^(.+?):(\d+)(?::(\d+))?: (fatal error|error|warning): (.*)$/)
      ?? line.match(/^(.+?)\((\d+),(\d+)(?:-\d+)?\): (fatal error|error|warning) ?(.*)$/);
    if (!match) {
      const bare = line.match(/^(?:Function: .+?: )?(?:fatal error|error): (.*)$/);
      if (bare) {
        unlocated.push(bare[1]);
      }
      continue;
    }

    const file = resolve(cwd, match[1]);
    const lineNumber = Number(match[2]);
    const message = match[5].replace(/^: /, "");
    const key = `${file}:${lineNumber}:${match[4]}:${message}`;
    if (seen.has(key)) {
      continue;
    }
    seen.add(key);
    (match[4] === "warning" ? warnings : errors).push({ line: lineNumber, message, ...(file.toLowerCase() === path.toLowerCase() ? {} : { file }) });
  }

  if (errors.length === 0 && unlocated.length > 0) {
    errors.push({ line: 0, message: unlocated.join(" / ") });
  }
  return { errors, warnings };
}

/** ツールのバージョンを読み取る。 */
function version(tool, args) {
  return new Promise(done => {
    const child = spawn(tool, args);
    let text = "";
    child.stdout.on("data", c => { text += c; });
    child.stderr.on("data", c => { text += c; });
    child.on("close", () => done(text));
    child.on("error", () => done(""));
  });
}

/** 並べて掛ける。 */
async function each(items, work) {
  let next = 0;
  await Promise.all(Array.from({ length: Math.max(1, cpus().length - 2) }, async () => {
    while (next < items.length) {
      await work(items[next++]);
    }
  }));
}

/** ファイルごとの引数 (最初の RUN 行と、2 つ目以降の RUN 行)。 */
function plan(paths) {
  const extra = split(process.env.SHADERLYN_HLSL_ARGS ?? "").map((a, i, all) => (optionName(all[i - 1] ?? "") === "I" ? resolve(a) : a));
  const queue = [];
  for (const path of paths) {
    const all = allRunArguments(readFileSync(path, "utf8"), path);
    if (all.length > 0) {
      queue.push({ path, args: all[0], others: all.slice(1), directive: "RUN" });
    } else if (!/^[ \t]*\/\/[ \t]*RUN:/m.test(readFileSync(path, "utf8")) && targetOf(extra)) {
      queue.push({ path, args: extra, others: [], directive: "none" });
    }
  }
  return queue;
}

/** HLSL のファイルを DXC に掛け、誤りと警告を集める。 */
export async function recordDxc(paths) {
  const dxc = process.env.SHADERLYN_DXC || "dxc";
  const tool = `dxc ${(await version(dxc, ["--version"])).trim()}`;
  const files = {};

  await each(plan(paths), async item => {
    const { stderr, cwd, code } = await run(dxc, item.path, item.args);
    const { errors, warnings } = parse(stderr, cwd, item.path);
    if (errors.length === 0 && code !== 0) {
      errors.push({ line: 0, message: `dxc が失敗しました (終了コード ${code}): ${stderr.trim().split(/\r?\n/)[0] ?? ""}` });
    }

    const others = [];
    for (const args of item.others) {
      const other = await run(dxc, item.path, args);
      const found = parse(other.stderr, other.cwd, item.path);
      others.push(...[...found.errors, ...found.warnings].map(e => ({ ...e, args: args.join(" ") })));
    }

    files[item.path] = { errors, warnings, ...(others.length > 0 ? { others } : {}), args: item.args.join(" "), directive: item.directive };
  });

  return { tool, language: "hlsl", compiler: "dxc", files };
}

/** 注記と文字列を除いた行と、複数行のコメントが次の行へ続くか。 */
function stripComments(line, inComment) {
  if (inComment) {
    const end = line.indexOf("*/");
    return end < 0 ? ["", true] : stripComments(line.slice(end + 2), false);
  }
  const match = line.match(/\/\/|\/\*/);
  if (!match) {
    return [line, false];
  }
  if (match[0] === "//") {
    return [line.slice(0, match.index), false];
  }
  const [rest, continued] = stripComments(line.slice(match.index + 2), true);
  return [line.slice(0, match.index) + rest, continued];
}

/** start の行から始まる文かブロックをコメントにする (VerifierHelper.py の CommentStatementOrBlock と同じ)。 */
function commentStatementOrBlock(lines, start) {
  let continued = stripComments(lines[start], false)[0].trim().length > 0;
  let inComment = false;
  const depth = { "()": 0, "{}": 0, "[]": 0 };
  for (let i = start; i < lines.length; i++) {
    const original = lines[i];
    lines[i] = `//  ${original}`;
    let code;
    [code, inComment] = stripComments(original, inComment);
    for (const b of code.replace(/(['"]).*?(?<!\\)\1/g, "").match(/[()[\]{}]/g) ?? []) {
      const pair = b === "(" || b === ")" ? "()" : b === "[" || b === "]" ? "[]" : "{}";
      depth[pair] += "([{".includes(b) ? 1 : -1;
    }
    if (continued && !/[;{]/.test(code)) {
      continue;
    }
    continued = false;
    if (/\\$/.test(code)) {
      continue;
    }
    if (depth["{}"] < 1 && depth["()"] < 1 && depth["[]"] < 1) {
      return;
    }
  }
}

/** FXC の注記を持つ試験を、VerifierHelper.py と同じ手順で FXC に掛ける。 */
async function verifyWithFxc(fxc, path, scratch) {
  const text = readFileSync(path, "utf8");
  const custom = text.match(/^\s*\/\/\s*:FXC_VERIFY_ARGUMENTS:\s+(.*)$/m)?.[1]?.trim();
  if (custom) {
    return verifyOnce(fxc, path, scratch, text, split(custom), false);
  }

  // 試験の RUN 行にステージを持つターゲットがあれば、そのエントリポイントをシェーダーモデル 5.1 で掛ける (エントリポイントから届く所の誤りも出る)。
  // そのエントリポイントで掛けられなければ、VerifierHelper.py と同じく空のエントリポイントを加えて掛ける。
  const staged = allRunArguments(text, path).map(args => ({ target: targetOf(args), entry: entryOf(args) ?? "main" }))
    .find(run => /^(vs|ps|gs|hs|ds|cs)_/.test(run.target ?? ""));
  if (staged) {
    const result = await verifyOnce(fxc, path, scratch, text, ["/E", staged.entry, "/T", `${staged.target.slice(0, 2)}_5_1`], false);
    if (result) {
      return result;
    }
  }
  return verifyOnce(fxc, path, scratch, text, ["/E", "_test_main", "/T", "cs_5_1"], true);
}

/** エントリポイントを指定しない FXC の記録で、ファイルの末尾に加える空のエントリポイント (VerifierHelper.py と同じ)。 */
export const TEST_ENTRY = "[numthreads(1,1,1)] void _test_main() {  }";

/** VerifierHelper.py の手順で 1 回記録する。appendEntry で空のエントリポイントを加える。最初の 1 回が位置の無い誤りだけで失敗したら undefined。 */
async function verifyOnce(fxc, path, scratch, text, args, appendEntry) {
  const lines = text.replace(/\r?\n$/, "").split(/\r?\n/);
  const copy = join(scratch, basename(path));
  const errors = [];
  const warnings = [];
  for (let attempt = 0; attempt <= lines.length; attempt++) {
    writeFileSync(copy, lines.join("\n") + (appendEntry ? `\n${TEST_ENTRY}\n` : ""));
    const { stderr, stdout, code } = await run(fxc, copy, [...args, "/nologo", "/DVERIFY_FXC=1", "/I", dirname(path), "/Fo", "NUL"]);
    const found = parse(`${stderr}\n${stdout}`, scratch, copy);
    // 位置の無い誤り (エントリポイントが見つからないなど) だけで失敗した場合。
    // 最初の 1 回なら、エントリポイントを指定した記録では掛け直し、それ以外は行 0 の誤りとして残す。
    // 途中なら、誤りの文をコメントにしたことでエントリポイントが消えたので、そこで止める。
    if (code !== 0 && found.errors.every(e => e.line === 0 || e.file)) {
      if (attempt === 0 && !appendEntry && args[1] !== undefined && !/:FXC_VERIFY_ARGUMENTS:/.test(text)) {
        return undefined;
      }
      if (attempt === 0) {
        errors.push(found.errors.find(e => e.line === 0) ?? { line: 0, message: `fxc が失敗しました (終了コード ${code})` });
      }
      break;
    }
    // 最初の誤りの行までの誤りと警告を記録する (それより後ろは、その誤りに続いて出たものかもしれないので、コメントにしてから掛け直す)。
    const first = found.errors.filter(e => !e.file && e.line > 0).sort((a, b) => a.line - b.line)[0];
    for (const w of found.warnings.filter(w => !w.file && (!first || w.line <= first.line))) {
      if (!warnings.some(x => x.line === w.line && x.message === w.message)) {
        warnings.push(w);
      }
    }
    if (!first || first.line > lines.length) {
      break;
    }
    for (const e of found.errors.filter(e => !e.file && e.line === first.line)) {
      if (!errors.some(x => x.line === e.line && x.message === e.message)) {
        errors.push(e);
      }
    }
    commentStatementOrBlock(lines, first.line - 1);
  }
  return { errors, warnings, args: appendEntry ? [] : args, directive: "FXC_VERIFY" };
}

/** HLSL のファイルを FXC に掛け、誤りと警告を集める。シェーダーモデル 5 までのターゲットの RUN 行と、FXC の注記を持つ試験を使用する。 */
export async function recordFxc(paths) {
  const fxc = process.env.SHADERLYN_FXC || "fxc";
  const banner = await version(fxc, ["/?"]);
  const tool = `fxc ${banner.match(/Microsoft \(R\) Direct3D Shader Compiler ([\d.]+)/)?.[1] ?? ""}`.trim();
  const files = {};

  const scratch = mkdtempSync(join(tmpdir(), "shaderlyn-fxc-"));
  const annotated = paths.filter(path => /\bfxc-(error|warning|pass)\s*\{\{/.test(readFileSync(path, "utf8")));
  let index = 0;
  await each(annotated, async path => {
    const own = join(scratch, String(index++));
    mkdirSync(own);
    const { args, ...result } = await verifyWithFxc(fxc, path, own);
    files[path] = { ...result, args: args.join(" ") };
  });
  rmSync(scratch, { recursive: true, force: true });

  const queue = plan(paths.filter(path => !annotated.includes(path)))
    .map(item => ({ ...item, args: fxcArguments(item.args), others: item.others.map(fxcArguments).filter(Boolean) }))
    .filter(item => item.args);
  await each(queue, async item => {
    const { stderr, stdout, cwd, code } = await run(fxc, item.path, [...item.args, "/nologo", "/Fo", "NUL"]);
    const { errors, warnings } = parse(`${stderr}\n${stdout}`, cwd, item.path);
    if (errors.length === 0 && code !== 0) {
      errors.push({ line: 0, message: `fxc が失敗しました (終了コード ${code}): ${stderr.trim().split(/\r?\n/)[0] ?? ""}` });
    }

    const others = [];
    for (const args of item.others) {
      const other = await run(fxc, item.path, [...args, "/nologo", "/Fo", "NUL"]);
      const found = parse(`${other.stderr}\n${other.stdout}`, other.cwd, item.path);
      others.push(...[...found.errors, ...found.warnings].map(e => ({ ...e, args: args.join(" ") })));
    }

    files[item.path] = { errors, warnings, ...(others.length > 0 ? { others } : {}), args: item.args.join(" "), directive: item.directive };
  });

  return { tool, language: "hlsl", compiler: "fxc", files };
}
