// 組み込み関数とリソースのメソッドの、引数の数と仮引数の型の表を、DirectXShaderCompiler の gen_intrin_main.txt から作る。
//
// 使い方 (リポジトリのルートで):
//   node tools/intrinsics/generate.mjs
//
// 固定したコミットの gen_intrin_main.txt を取得し、
// src/Shaderlyn.Semantics/Symbols/ に HlslIntrinsicArity.g.cs・HlslIntrinsicSignatures.g.cs・HlslMethodSignatures.g.cs を書き出す。
// 解析の実行時には何も取得しない。表は生成済みのファイルとしてリポジトリに入る。
//
// gen_intrin_main.txt は University of Illinois/NCSA Open Source License で配布されている。
// 生成したファイルの先頭にその旨と著作権表示を入れる (tools/intrinsics/LICENSE-DXC.txt)。

import { writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';

const Commit = 'b6a4228f970e6900a4caaf54e8ba95bf0d22f939';
const SourceUrl =
  `https://raw.githubusercontent.com/microsoft/DirectXShaderCompiler/${Commit}/utils/hct/gen_intrin_main.txt`;

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const output = join(root, 'src', 'Shaderlyn.Semantics', 'Symbols', 'HlslIntrinsicArity.g.cs');
const signatureOutput = join(root, 'src', 'Shaderlyn.Semantics', 'Symbols', 'HlslIntrinsicSignatures.g.cs');
const methodOutput = join(root, 'src', 'Shaderlyn.Semantics', 'Symbols', 'HlslMethodSignatures.g.cs');

const response = await fetch(SourceUrl);
if (!response.ok) {
  throw new Error(`取得できませんでした: ${response.status} ${SourceUrl}`);
}

const text = await response.text();

/** 名前ごとの、受け付ける引数の数。variadic は「その数以上」。 */
const functions = new Map();

/** 名前ごとの、多重定義の仮引数の並び。名前空間を付けずに呼ぶ Intrinsics の関数だけを入れる。 */
const signatures = new Map();

/** メソッドの名前空間と、そのメソッドを持つ型。 */
const methodTypes = {
  StreamMethods: ['PointStream', 'LineStream', 'TriangleStream'],
  Texture1DMethods: ['Texture1D'],
  Texture1DArrayMethods: ['Texture1DArray'],
  Texture2DMethods: ['Texture2D'],
  Texture2DMSMethods: ['Texture2DMS'],
  Texture2DArrayMethods: ['Texture2DArray'],
  Texture2DArrayMSMethods: ['Texture2DMSArray'],
  Texture3DMethods: ['Texture3D'],
  TextureCUBEMethods: ['TextureCube'],
  TextureCUBEArrayMethods: ['TextureCubeArray'],
  BufferMethods: ['Buffer'],
  RWTexture1DMethods: ['RWTexture1D', 'RasterizerOrderedTexture1D'],
  RWTexture1DArrayMethods: ['RWTexture1DArray', 'RasterizerOrderedTexture1DArray'],
  RWTexture2DMethods: ['RWTexture2D', 'RasterizerOrderedTexture2D'],
  RWTexture2DArrayMethods: ['RWTexture2DArray', 'RasterizerOrderedTexture2DArray'],
  RWTexture2DMSMethods: ['RWTexture2DMS'],
  RWTexture2DMSArrayMethods: ['RWTexture2DMSArray'],
  RWTexture3DMethods: ['RWTexture3D', 'RasterizerOrderedTexture3D'],
  RWBufferMethods: ['RWBuffer', 'RasterizerOrderedBuffer'],
  ByteAddressBufferMethods: ['ByteAddressBuffer'],
  RWByteAddressBufferMethods: ['RWByteAddressBuffer', 'RasterizerOrderedByteAddressBuffer'],
  StructuredBufferMethods: ['StructuredBuffer'],
  RWStructuredBufferMethods: ['RWStructuredBuffer', 'RasterizerOrderedStructuredBuffer'],
  AppendStructuredBufferMethods: ['AppendStructuredBuffer'],
  ConsumeStructuredBufferMethods: ['ConsumeStructuredBuffer'],
  RayQueryMethods: ['RayQuery'],
  DxHitObjectMethods: ['HitObject'],
};

/** 型の名前ごとの、メソッドの名前から多重定義の並びへの対応。 */
const methods = new Map();

/** 戻り値の型の表に入れる、レイトレーシングの型の名前空間。リソースのメソッドの戻り値は、要素の型によって決まる。 */
const returnTypeNamespaces = ['RayQueryMethods', 'DxHitObjectMethods'];

/** 型の名前ごとの、メソッドの名前から戻り値の型への対応。 */
const returnTypes = new Map();

let namespace = null;

for (const rawLine of text.split(/\r?\n/)) {
  const line = rawLine.replace(/\/\/.*$/, '').trim();

  if (line.length === 0) {
    continue;
  }

  const start = /^namespace\s+(\w+)\s*\{/.exec(line);
  if (start) {
    namespace = start[1];
    continue;
  }

  if (line.startsWith('}')) {
    namespace = null;
    continue;
  }

  if (methodTypes[namespace]) {
    const method = /(\w+)\s*\((.*)\)\s*(?::\s*\w+\s*)?;$/.exec(line);
    if (!method) {
      throw new Error(`読めない行です: ${rawLine}`);
    }

    if (returnTypeNamespaces.includes(namespace)) {
      const [, base, shape] = /^(\w+)(?:<([\d,]+)>)?/.exec(line);
      const name = { DxHitObject: 'HitObject', triangle_positions: 'BuiltInTrianglePositions' }[base] ?? base + (shape ?? '').replace(',', 'x');
      const type = methodTypes[namespace][0];
      returnTypes.set(type, (returnTypes.get(type) ?? new Map()).set(method[1], name));
    }

    const all = splitTopLevel(method[2]);
    const overload = all.map((parameter) => describeMethodParameter(parameter, all, rawLine));

    for (const type of methodTypes[namespace]) {
      const table = methods.get(type) ?? new Map();
      table.set(method[1], [...(table.get(method[1]) ?? []), overload]);
      methods.set(type, table);
    }

    continue;
  }

  // 関数形式の組み込み関数だけを扱う。
  // DxIntrinsics は dx:: の名前空間の組み込み関数 (dx::MaybeReorderThread、dx::__builtin_LinAlg_* など)。名前空間を除いた名前で入れる。
  if (namespace !== 'Intrinsics' && namespace !== 'DxIntrinsics') {
    continue;
  }

  const declaration = /(\w+)\s*\((.*)\)\s*(?::\s*\w+\s*)?;$/.exec(line);
  if (!declaration) {
    throw new Error(`読めない行です: ${rawLine}`);
  }

  const [, name, parameterText] = declaration;
  const parameters = splitTopLevel(parameterText);
  const variadic = parameters.length > 0 && parameters[parameters.length - 1] === '...';
  const count = variadic ? parameters.length - 1 : parameters.length;

  const entry = functions.get(name) ?? { counts: new Set(), variadicFrom: null };
  entry.counts.add(count);
  if (variadic) {
    entry.variadicFrom = entry.variadicFrom === null ? count : Math.min(entry.variadicFrom, count);
  }
  functions.set(name, entry);

  if (namespace === 'Intrinsics' && !variadic) {
    const overloads = signatures.get(name) ?? [];
    overloads.push(parameters.map((parameter) => describeParameter(parameter, parameters, rawLine)));
    signatures.set(name, overloads);
  }
}

/**
 * 仮引数 1 つを、使い方 (in・out・inout・ref)・成分の型の分類・スカラーだけかに分ける。
 * $typeN は N 番目の仮引数 (1 から数える) と同じ分類と形にする。$match<X, Y> は後ろに書いた型の分類を使用する。
 */
function describeParameter(parameter, all, rawLine) {
  const words = parameter.replace(/\b(col_major|row_major)\b/g, '').trim();
  const usage = /^(in|out|inout|ref)\s+/.exec(words);
  if (!usage) {
    throw new Error(`仮引数の使い方を読めません: ${rawLine}`);
  }

  const rest = words.slice(usage[0].length).replace(/^\$match<[^>]*>\s*/, '');
  const typeReference = /^\$type(\d+)\b/.exec(rest);
  if (typeReference) {
    const referenced = describeParameter(all[Number(typeReference[1]) - 1], all, rawLine);
    return { ...referenced, usage: usage[1] };
  }

  const type = /^([\w$]+)\s*(<[^>]*>)?/.exec(rest);
  if (!type) {
    throw new Error(`仮引数の型を読めません: ${rawLine}`);
  }

  return { usage: usage[1], componentClass: type[1], scalar: type[2] === undefined };
}

/**
 * メソッドの仮引数 1 つを、使い方・成分の型の分類・成分の数に分ける。
 * 成分の数は、山括弧の付かないスカラーを 0 にして、1 成分のベクトルも受け付ける <1> と区別する。
 * リソースの要素の型 ($match<-1, …> void) は element、メソッドの型引数の型 ($funcT) は function とする。
 */
function describeMethodParameter(parameter, all, rawLine) {
  const words = parameter.replace(/\b(col_major|row_major)\b/g, '').trim();
  const [, usage, declared] = /^(in|out|inout|ref)\s+(.*)$/.exec(words) ?? [];
  if (!usage) {
    throw new Error(`仮引数の使い方を読めません: ${rawLine}`);
  }

  if (/^\$match<\s*-1\s*,/.test(declared)) {
    return { usage, componentClass: 'element', components: 0 };
  }

  if (/^\$funcT\b/.test(declared)) {
    return { usage, componentClass: 'function', components: 0 };
  }

  const rest = declared.replace(/^\$match<[^>]*>\s*/, '');
  const typeReference = /^\$type(\d+)\b/.exec(rest);
  if (typeReference) {
    return { ...describeMethodParameter(all[Number(typeReference[1]) - 1], all, rawLine), usage };
  }

  const type = /^(\w+)\s*(?:<\s*(\d+)\s*>)?\s+\w+$/.exec(rest);
  if (!type) {
    throw new Error(`仮引数の型を読めません: ${rawLine}`);
  }

  return { usage, componentClass: type[1], components: Number(type[2] ?? 0) };
}

/** 山括弧の中のカンマでは分けずに、引数の並びを分ける。 */
function splitTopLevel(parameterText) {
  const result = [];
  let depth = 0;
  let current = '';

  for (const c of parameterText) {
    if (c === '<') depth++;
    if (c === '>') depth--;
    if (c === ',' && depth === 0) {
      result.push(current.trim());
      current = '';
      continue;
    }
    current += c;
  }

  if (current.trim().length > 0) {
    result.push(current.trim());
  }

  return result;
}

const names = [...functions.keys()].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));

const rows = names.map((name) => {
  const { counts, variadicFrom } = functions.get(name);
  const sorted = [...counts].sort((a, b) => a - b).join(', ');
  const variadic = variadicFrom === null ? '-1' : String(variadicFrom);
  return `        ["${name}"] = new([${sorted}], ${variadic}),`;
});

const generated = `// <auto-generated>
// tools/intrinsics/generate.mjs が生成した。手で書き換えないこと。
//
// 元のデータ: DirectXShaderCompiler の utils/hct/gen_intrin_main.txt (コミット ${Commit})
// Copyright (C) Microsoft Corporation. All rights reserved.
// University of Illinois/NCSA Open Source License で配布されている。
// 条文は tools/intrinsics/LICENSE-DXC.txt にある。
// </auto-generated>

using System.Collections.Frozen;

namespace Shaderlyn.Semantics.Symbols;

/// <summary>組み込み関数が受け付ける引数の数。</summary>
/// <param name="Counts">多重定義ごとの引数の数。</param>
/// <param name="VariadicFrom">この数以上ならいくつでも受け付ける。可変長でなければ -1。</param>
internal readonly record struct IntrinsicArity(int[] Counts, int VariadicFrom)
{
    /// <summary>その数の引数を受け付けるかを判定する。</summary>
    /// <param name="count">引数の数。</param>
    /// <returns>受け付けるなら <see langword="true"/>。</returns>
    public bool Accepts(int count) => Array.IndexOf(Counts, count) >= 0 || (VariadicFrom >= 0 && count >= VariadicFrom);
}

/// <summary>組み込み関数の引数の数の表。</summary>
internal static partial class HlslIntrinsicArity
{
    /// <summary>名前から、受け付ける引数の数への対応。</summary>
    public static FrozenDictionary<string, IntrinsicArity> Functions { get; } =
        new Dictionary<string, IntrinsicArity>(StringComparer.Ordinal)
    {
${rows.join('\n')}
    }.ToFrozenDictionary(StringComparer.Ordinal);
}
`;

writeFileSync(output, generated.replace(/\n/g, '\r\n'));
console.log(`${names.length} 個の組み込み関数を書き出しました: ${output}`);

const usageNames = { in: 'In', out: 'Out', inout: 'InOut', ref: 'Ref' };
const signatureNames = [...signatures.keys()].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
const signatureRows = signatureNames.map((name) => {
  const overloads = signatures.get(name).map((parameters) => {
    const items = parameters.map(
      (p) => `new(IntrinsicParameterUsage.${usageNames[p.usage]}, "${p.componentClass}", ${p.scalar})`);
    return `new([${items.join(', ')}])`;
  });
  return `        ["${name}"] = [${overloads.join(', ')}],`;
});

const signatureFile = `// <auto-generated>
// tools/intrinsics/generate.mjs が生成した。手で書き換えないこと。
//
// 元のデータ: DirectXShaderCompiler の utils/hct/gen_intrin_main.txt (コミット ${Commit})
// Copyright (C) Microsoft Corporation. All rights reserved.
// University of Illinois/NCSA Open Source License で配布されている。
// 条文は tools/intrinsics/LICENSE-DXC.txt にある。
// </auto-generated>

using System.Collections.Frozen;

namespace Shaderlyn.Semantics.Symbols;

/// <summary>組み込み関数の仮引数の使い方。</summary>
internal enum IntrinsicParameterUsage
{
    /// <summary>値を受け取る。</summary>
    In,

    /// <summary>結果を書き込む。</summary>
    Out,

    /// <summary>値を受け取り、結果を書き込む。</summary>
    InOut,

    /// <summary>変数そのものを受け取る (Interlocked の操作の対象)。</summary>
    Ref,
}

/// <summary>組み込み関数の仮引数 1 つ。</summary>
/// <param name="Usage">使い方。</param>
/// <param name="ComponentClass">成分の型の分類 (gen_intrin_main.txt の名前。<c>int32_only</c>・<c>float</c> など)。</param>
/// <param name="Scalar">スカラーだけを受け付けるか。</param>
internal readonly record struct IntrinsicParameter(IntrinsicParameterUsage Usage, string ComponentClass, bool Scalar);

/// <summary>組み込み関数の多重定義 1 つ。</summary>
/// <param name="Parameters">仮引数の並び。</param>
internal readonly record struct IntrinsicOverload(IntrinsicParameter[] Parameters);

/// <summary>名前空間を付けずに呼ぶ組み込み関数の、多重定義の表。可変長の関数は含まない。</summary>
internal static partial class HlslIntrinsicSignatures
{
    /// <summary>名前から、多重定義の並びへの対応。</summary>
    public static FrozenDictionary<string, IntrinsicOverload[]> Functions { get; } =
        new Dictionary<string, IntrinsicOverload[]>(StringComparer.Ordinal)
    {
${signatureRows.join('\n')}
    }.ToFrozenDictionary(StringComparer.Ordinal);
}
`;

writeFileSync(signatureOutput, signatureFile.replace(/\n/g, '\r\n'));
console.log(`${signatureNames.length} 個の組み込み関数の多重定義を書き出しました: ${signatureOutput}`);

const compareNames = ([a], [b]) => (a < b ? -1 : a > b ? 1 : 0);
const methodRows = [...methods].sort(compareNames).map(([type, table]) => {
  const inner = [...table].sort(compareNames).map(([name, overloads]) => {
    const items = overloads.map((parameters) => `new([${parameters
      .map((p) => `new(IntrinsicParameterUsage.${usageNames[p.usage]}, "${p.componentClass}", ${p.components})`)
      .join(', ')}])`);
    return `            ["${name}"] = [${items.join(', ')}],`;
  });
  return `        ["${type}"] = new Dictionary<string, MethodOverload[]>(StringComparer.Ordinal)
        {
${inner.join('\n')}
        }.ToFrozenDictionary(StringComparer.Ordinal),`;
});

const returnTypeRows = [...returnTypes].sort(compareNames).map(([type, table]) => `        ["${type}"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
${[...table].sort(compareNames).map(([name, returned]) => `            ["${name}"] = "${returned}",`).join('\n')}
        }.ToFrozenDictionary(StringComparer.Ordinal),`);

const methodFile = `// <auto-generated>
// tools/intrinsics/generate.mjs が生成した。手で書き換えないこと。
//
// 元のデータ: DirectXShaderCompiler の utils/hct/gen_intrin_main.txt (コミット ${Commit})
// Copyright (C) Microsoft Corporation. All rights reserved.
// University of Illinois/NCSA Open Source License で配布されている。
// 条文は tools/intrinsics/LICENSE-DXC.txt にある。
// </auto-generated>

using System.Collections.Frozen;

namespace Shaderlyn.Semantics.Symbols;

/// <summary>リソースのメソッドの仮引数 1 つ。</summary>
/// <param name="Usage">使い方。</param>
/// <param name="ComponentClass">
/// 成分の型の分類 (gen_intrin_main.txt の名前)。リソースの要素の型は <c>element</c>、メソッドの型引数の型は <c>function</c>。
/// </param>
/// <param name="Components">ベクトルの成分の数。スカラーだけを受け付ける場合は 0。</param>
internal readonly record struct MethodParameter(IntrinsicParameterUsage Usage, string ComponentClass, int Components);

/// <summary>リソースのメソッドの多重定義 1 つ。</summary>
/// <param name="Parameters">仮引数の並び。</param>
internal readonly record struct MethodOverload(MethodParameter[] Parameters);

/// <summary>リソースのメソッドの、多重定義の表。</summary>
internal static partial class HlslMethodSignatures
{
    /// <summary>型の名前から、メソッドの名前と多重定義の並びへの対応。</summary>
    public static FrozenDictionary<string, FrozenDictionary<string, MethodOverload[]>> Types { get; } =
        new Dictionary<string, FrozenDictionary<string, MethodOverload[]>>(StringComparer.Ordinal)
    {
${methodRows.join('\n')}
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>レイトレーシングの型の、メソッドの名前から戻り値の型への対応。</summary>
    public static FrozenDictionary<string, FrozenDictionary<string, string>> ReturnTypes { get; } =
        new Dictionary<string, FrozenDictionary<string, string>>(StringComparer.Ordinal)
    {
${returnTypeRows.join('\n')}
    }.ToFrozenDictionary(StringComparer.Ordinal);
}
`;

writeFileSync(methodOutput, methodFile.replace(/\n/g, '\r\n'));
console.log(`${methods.size} 個の型のメソッドを書き出しました: ${methodOutput}`);
