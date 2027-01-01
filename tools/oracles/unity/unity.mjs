// シェーダーを Unity でコンパイルし、エラーの行を JSON に記録する。compare.mjs が正解として読み込む。
//
// 使い方 (リポジトリのルートで):
//   node tools/oracles/unity/unity.mjs <フォルダー>... --project=<Unity のプロジェクト> --out=<JSON のパス> [--apis=dx11,dx12,vulkan] [--color-spaces=linear,gamma]
//
// Unity.exe の場所は環境変数 SHADERLYN_UNITY で渡す。プロジェクトと同じバージョンのエディターを指定する。
// フォルダーの中身を、プロジェクトの Assets/ShaderlynOracle/Cases/<番号> に写してコンパイルする。
// 写したファイルは、compare.mjs がプロジェクトの設定と合わせて解析するために残す。次の記録の前に作り直すので、専用のプロジェクトを使用する。
//
// 構成は、パスの #pragma multi_compile・shader_feature の組み合わせ。64 を超える場合は、既定の構成から 1 行ずつ変えたものだけにする。
// D3D の結果は起動したときの API で決まるので、dx11 と dx12 は 1 回ずつ起動する。コンピュートシェーダーの vulkan の結果も、Vulkan で起動して記録する。
// 6.6 からは API を指定してコンパイルできるが、dx11 と dx12 がコンパイル結果のキャッシュを共有し、先にコンパイルした API の結果になる。このため、起動のたびにキャッシュを消す。
// 2022.3 は、レイトレーシングのパスのコンパイル結果を取得できない。
// 色空間は、既定ではプロジェクトの設定のまま。2 つ以上を指定した場合、2 つ目からは最後の API の起動だけで記録する。記録したあとは、プロジェクトの設定を元に戻す。
// Unity は、プリプロセッサのエラーを実際より 1 行前に、#pragma で指定した関数が存在しないエラーを HLSLPROGRAM の行に出すので、実際の行に合わせる。
// 終了コードは、記録できれば 0、Unity が失敗した場合は 1、使い方の誤りは 2。

import { spawnSync } from "node:child_process";
import { copyFileSync, cpSync, existsSync, mkdirSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { basename, dirname, extname, isAbsolute, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const args = process.argv.slice(2);
const option = name => args.find(a => a.startsWith(`--${name}=`))?.slice(name.length + 3);
const folders = args.filter(a => !a.startsWith("--"));
const unity = process.env.SHADERLYN_UNITY;
const out = option("out");
const project = option("project") && resolve(option("project"));

if (folders.length === 0 || !out || !project || !unity) {
  console.error("使い方: SHADERLYN_UNITY=<Unity.exe> node tools/oracles/unity/unity.mjs <フォルダー>... --project=<Unity のプロジェクト> --out=<JSON のパス> [--apis=dx11,dx12,vulkan] [--color-spaces=linear,gamma]");
  process.exit(2);
}

if (!existsSync(join(project, "ProjectSettings", "ProjectVersion.txt"))) {
  console.error(`Unity のプロジェクトではありません (${project})。`);
  process.exit(2);
}

const root = join(project, "Assets", "ShaderlynOracle");
rmSync(root, { recursive: true, force: true });
mkdirSync(join(root, "Editor"), { recursive: true });
copyFileSync(join(dirname(fileURLToPath(import.meta.url)), "ShaderlynOracle.cs"), join(root, "Editor", "ShaderlynOracle.cs"));

const kept = [".shader", ".compute", ".hlsl", ".cginc", ".hlslinc", ".glslinc"];
folders.forEach((folder, index) => cpSync(folder, join(root, "Cases", String(index)), {
  recursive: true,
  filter: source => extname(source) === "" || kept.includes(extname(source).toLowerCase()),
}));

mkdirSync(dirname(resolve(out)), { recursive: true });

const apis = (option("apis") ?? "dx11,dx12,vulkan").split(",");
const vulkan = apis.includes("vulkan");
const devices = apis.filter(a => a === "dx11" || a === "dx12");
const all = new Map();
let tool = "";

const settingsFile = join(project, "ProjectSettings", "ProjectSettings.asset");
const settings = readFileSync(settingsFile, "utf8");
const spaces = option("color-spaces")?.split(",") ?? [undefined];
const [, major, minor] = /m_EditorVersion: (\d+)\.(\d+)/.exec(readFileSync(join(project, "ProjectSettings", "ProjectVersion.txt"), "utf8")).map(Number);
const hasD3D12 = major > 6000 || (major === 6000 && minor >= 6);
const boots = devices.length === 0
  ? [{ device: "dx11", platforms: ["Vulkan"] }]
  : devices.map((device, i) => ({ device, platforms: [hasD3D12 && device === "dx12" ? "D3D12" : "D3D", ...(vulkan && i === devices.length - 1 ? ["Vulkan"] : [])] }));
// コンピュートシェーダーは、起動したときの API でだけコンパイルされる。
const computes = vulkan && readdirSync(join(root, "Cases"), { recursive: true }).some(f => f.toLowerCase().endsWith(".compute"));
if (computes) {
  boots.push({ device: "vulkan", platforms: ["Vulkan"], computeOnly: true });
}

const starts = spaces.flatMap((space, s) => boots.slice(s === 0 ? 0 : computes ? -2 : -1).map(boot => ({ space, ...boot })));

if (spaces.some(space => space !== undefined && space !== "linear" && space !== "gamma") || !/^\s*m_ActiveColorSpace: \d/m.test(settings)) {
  console.error("--color-spaces には linear と gamma を指定します。");
  process.exit(2);
}

process.on("exit", () => writeFileSync(settingsFile, settings));

for (const { space, device, platforms, computeOnly = false } of starts) {
  if (space) {
    writeFileSync(settingsFile, settings.replace(/(m_ActiveColorSpace: )\d/, `$1${space === "linear" ? 1 : 0}`));
  }

  // dx11 を指定しない場合も、Vulkan の結果を記録するために DX11 で起動する。このときの DX11 の結果は記録しない。
  const isRecorded = platform => device === "vulkan" || apis.includes(device) || platform === "vulkan";
  const recorded = compile(device, platforms, computeOnly);
  tool = recorded.tool;

  for (const [path, messages] of Object.entries(recorded.files)) {
    const named = messages.map(m => ({ ...m, keywords: [m.keywords, spaces.length > 1 && space].filter(Boolean).join(" "), platform: m.platform === "Vulkan" ? "vulkan" : m.platform.startsWith("D3D") || device === "vulkan" ? device : `${m.platform} (${device})` })).filter(m => isRecorded(m.platform));
    all.set(path, [...(all.get(path) ?? []), ...named]);
  }
}

const files = {};

for (const [path, messages] of all) {
  const absolute = join(project, path);
  // Windows の Vulkan は、レイトレーシングのパスをコンパイルの対象にしない。
  const unsupported = m => m.message.startsWith("Ray Tracing Shader compilation is not supported on this platform");
  // 展開に失敗したコードでは、関数が存在しないエラーも出る。
  const broken = messages.some(m => /^Unexpected #\w+ directive|macro name|Unterminated conditional/.test(m.message));
  // コンパイラが落ちたファイルは、コードの誤りとは限らないので、コンパイルの対象にならなかったものとして記録する。
  const crashed = m => /^(?:Compiling \w+: )?(?:Internal error|Lost connection)/.test(m.message);
  const of = (severity, also = () => false) => merge(messages.filter(m => also(m) || (m.severity === severity && !unsupported(m) && !crashed(m) && !(broken && /^Did not find shader kernel/.test(m.message)))), absolute);
  files[absolute] = { errors: of("Error"), warnings: of("Warning"), notCompiled: of("NotCompiled", m => unsupported(m) || crashed(m)) };
}

writeFileSync(out, JSON.stringify({ language: "unity", tool, project, apis, files }, null, 1));
console.log(`${out}: ${Object.keys(files).length} ファイル、エラーのあるもの ${Object.values(files).filter(f => f.errors.length > 0).length}`);

/** メッセージの行。関数が存在しないエラーは、その関数を指定した #pragma の行も lines に加える。 */
function positionOf({ line, message }, file) {
  const lines = existsSync(file) ? readFileSync(file, "utf8").split(/\r?\n/) : [];
  const next = lines[line] ?? "";
  const kernel = /^Did not find shader kernel '(\w+)' to compile/.exec(message)?.[1];

  if (kernel) {
    const pragma = new RegExp(`^\\s*#\\s*pragma\\s+\\w+\\s+${kernel}\\b`);
    const end = lines.findIndex((l, i) => i >= line && /^\s*END(HLSL|CG)\b/.test(l));
    return { line, lines: lines.flatMap((l, i) => i >= line && i < end && pragma.test(l) ? [i + 1] : []) };
  }

  const preprocessor = /open include file|Unexpected #|macro name|conditional expression|single identifier/.test(message)
    || /recursively included/.test(message)
    || (/^\s*#\s*error\b/.test(next) && next.includes(message.trim()));

  if (preprocessor && /^\s*#/.test(next)) {
    return { line: line + 1 };
  }

  // 展開に失敗したあとのエラーは、Unity がコードの前に加えた行の分だけ後ろの行に出る。手前にある、その指令の行を lines に加える。
  const directive = /^Unexpected #(\w+) directive/.exec(message)?.[1]
    ?? (/macro name/.test(message) ? "ifn?def" : /Unterminated conditional/.test(message) ? "if\\w*" : null);

  if (directive) {
    const at = lines.findLastIndex((l, i) => i < line && new RegExp(`^\\s*#\\s*${directive}\\b`).test(l));
    return { line, lines: at >= 0 ? [at + 1] : [] };
  }

  return { line };
}

/** Unity を起動してコンパイルし、メッセージを返す。コンパイラのプロセスが落ちたら、その次のファイルから起動し直す。 */
function compile(device, platforms, computeOnly) {
  const files = {};
  let part;

  do {
    part = compileFrom(device, platforms, computeOnly, Object.keys(files).length);

    for (const [path, messages] of Object.entries(part.files)) {
      // 読み込みのときのメッセージは、落ちたあとのものがほかのファイルのものになる。
      files[path] = messages.filter(m => m.platform !== "import" || !belongsToOther(m, path));
    }
  } while (Object.keys(files).length < part.total);

  return { tool: part.tool, files };
}

function belongsToOther({ message }, path) {
  const name = /program '([^']+\.shader)'/.exec(message)?.[1];
  return name !== undefined && name !== basename(path);
}

/** Unity を 1 回起動し、先頭の skip 個のファイルを除いてコンパイルする。 */
function compileFrom(device, platforms, computeOnly, skip) {
  const raw = resolve(`${out}.${device}.raw.json`);
  const log = resolve(`${out}.${device}.log`);
  rmSync(raw, { force: true });

  for (const cache of skip === 0 ? ["ShaderCache", "ShaderCache.db"] : []) {
    rmSync(join(project, "Library", cache), { recursive: true, force: true });
  }

  const run = spawnSync(unity, [
    "-batchmode", { dx11: "-force-d3d11", dx12: "-force-d3d12", vulkan: "-force-vulkan" }[device], "-projectPath", project, "-executeMethod", "ShaderlynOracle.Run", "-logFile", log,
    "-oracleFolder", "Assets/ShaderlynOracle/Cases", "-oraclePlatforms", platforms.join(","), "-oracleSkip", String(skip), "-oracleOut", raw, "-oracleComputeOnly", String(computeOnly),
  ], { stdio: "inherit" });

  if (run.status !== 0 || !existsSync(raw)) {
    console.error(`Unity が記録できませんでした (終了コード ${run.status})。ログ: ${log}`);
    process.exit(1);
  }

  return JSON.parse(readFileSync(raw, "utf8"));
}

/** 同じ行の同じメッセージを 1 つにまとめ、出たプラットフォームとキーワードを並べる。行の順に返す。 */
function merge(messages, shader) {
  const found = new Map();

  for (const m of messages) {
    const file = m.file && resolve(isAbsolute(m.file) ? m.file : join(project, m.file));
    const other = file && file.toLowerCase() !== shader.toLowerCase() ? file : undefined;
    const id = `${other ?? ""}|${m.line}|${m.message}`;
    const entry = found.get(id) ?? { ...positionOf(m, file || shader), message: m.message, ...(other ? { file: other } : {}), configurations: [] };
    entry.configurations.push(`${m.platform}${m.keywords ? ` ${m.keywords}` : ""}`);
    found.set(id, entry);
  }

  return [...found.values()].sort((a, b) => a.line - b.line);
}
