// 使い方: node tools/slang/spirv-instructions.mjs <slang のインストール先> <作業フォルダー>
//
// spirv_asm に書ける命令の名前の表 (src/Shaderlyn.Semantics/Symbols/SpirvInstructions.g.txt) を作る。
// slangc のライブラリに含まれる Op で始まる名前を候補にして slangc でコンパイルし、「unrecognized SPIR-V opcode」(E29100) にならない名前だけを残す。
import { execFileSync } from 'node:child_process';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const [root, work] = process.argv.slice(2);

if (!root || !work) {
  console.error('使い方: node tools/slang/spirv-instructions.mjs <slang のインストール先> <作業フォルダー>');
  process.exit(2);
}

const library = readFileSync(join(root, 'bin', 'slang-compiler.dll'), 'latin1');
const candidates = [...new Set(library.match(/Op[A-Z][A-Za-z0-9]+/g))].sort();
mkdirSync(work, { recursive: true });

// 1 行に 1 つの命令を書き、誤りの行番号から名前を求める。先頭の名前は、誤りが出力されることの確認に使用する。
const names = ['OpNotAnInstruction', ...candidates];
const source = join(work, 'instructions.slang');
writeFileSync(source, `[shader("compute")][numthreads(1,1,1)] void main() {\n${names.map((n) => `spirv_asm { ${n}; };`).join('\n')}\n}\n`);
let output = '';

try {
  output = execFileSync(join(root, 'bin', 'slangc.exe'), [source, '-target', 'spirv-asm', '-entry', 'main'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], maxBuffer: 1 << 28 });
} catch (e) {
  output = (e.stdout ?? '') + (e.stderr ?? '');
}

const unknown = new Set([...output.matchAll(/29100[^]*?instructions\.slang:(\d+)/g)].map((m) => names[Number(m[1]) - 2]));

if (!unknown.has('OpNotAnInstruction')) {
  console.error('slangc が、知らない命令の誤り (E29100) を出力しませんでした。\n' + output.slice(0, 1000));
  process.exit(1);
}

const known = candidates.filter((n) => !unknown.has(n));
writeFileSync('src/Shaderlyn.Semantics/Symbols/SpirvInstructions.g.txt', `# tools/slang/spirv-instructions.mjs が作成する。slangc の spirv_asm に書ける命令の名前。\n${known.join('\n')}\n`);
console.log(`${known.length} 個 (候補 ${candidates.length} 個)`);
