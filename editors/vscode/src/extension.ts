import * as fs from "fs";
import * as path from "path";
import * as vscode from "vscode";
import {
  LanguageClient,
  LanguageClientOptions,
  ServerOptions,
  TransportKind,
} from "vscode-languageclient/node";

let client: LanguageClient | undefined;

/** workspaceState で、定義済みシンボルをスクリプトの URI ごとに保存するキーの接頭辞。 */
const DefinedSymbolsKeyPrefix = "shaderlyn.definedSymbols:";

/** 非活性領域の行範囲。開始は 0 始まりで、終端は含まない。 */
interface InactiveRegionsParams {
  uri: string;
  regions: { start: { line: number }; end: { line: number } }[];
}

/** 選択した構成では、選択されていないシンボルを無効として表示する。 */
type SymbolDisplay = "allConfigurations" | "selectedConfiguration";

interface ConditionSymbolsResponse {
  display?: SymbolDisplay;
  symbols: ConditionSymbol[];
  /** 排他グループごとの必須選択。ID はシンボルの groups と共通で、旧サーバーは返さない。 */
  groups?: { id: number; requiresOne: boolean }[];
}

/** 構成を選択するためのシンボル。組内では同時に 1 つだけ有効にできる。 */
interface ConditionSymbol {
  name: string;
  defined: boolean;
  /** 構成の軸として宣言されたか (Unity の `#pragma multi_compile`、設定ファイルの `symbols:`)。 */
  declared?: boolean;
  /** v0.1 のサーバが返す名前。`declared` と同じ意味。 */
  declaredByPragma?: boolean;
  /** 最初の組の番号。組を 1 つしか知らない古いサーバとの互換のため。 */
  group?: number;
  /** 最初の組のどれか 1 つが必ず有効か。 */
  requiresOne?: boolean;
  /** 所属するすべての排他グループの ID。旧サーバーは group だけを返す。 */
  groups?: number[];
  /** 値を持つシンボルの名前 (`QUALITY`)。`name` は値ごとの名前 (`QUALITY==2`) になる。 */
  variable?: string;
  value?: number;
}

function isDeclared(symbol: ConditionSymbol): boolean {
  return (symbol.declared ?? symbol.declaredByPragma) === true;
}

// 表示用の表記と、サーバーに送る識別子 (QUALITY==2) は区別する。
function labelOf(symbol: ConditionSymbol): string {
  return symbol.variable !== undefined && symbol.value !== undefined
    ? `${symbol.variable} = ${symbol.value}`
    : symbol.name;
}

interface SymbolSelection {
  symbols: string[];
  display: SymbolDisplay;
}

export async function activate(context: vscode.ExtensionContext): Promise<void> {
  const server = resolveServerPath(context);

  if (server === undefined) {
    void vscode.window.showErrorMessage(
      "shaderlyn の言語サーバが見つかりません。" +
        "shaderlyn.serverPath に実行ファイルのパスを設定してください。",
    );
    return;
  }

  const serverOptions: ServerOptions = {
    run: { command: server, transport: TransportKind.stdio },
    debug: { command: server, transport: TransportKind.stdio },
  };

  const clientOptions: LanguageClientOptions = {
    documentSelector: [
      { scheme: "file", language: "shaderlab" },
      { scheme: "file", pattern: "**/*.shader" },
      // HLSL の言語 ID は導入した拡張に依存するため、サーバーの ShaderSourceKinds と同じ拡張子で選ぶ。
      { scheme: "file", pattern: "**/*.{hlsl,hlsli,cginc,hlslinc,compute,usf,ush}" },
      // .mesh は Unity のメッシュアセットにも使用されるため除外する。
      { scheme: "file", pattern: "**/*.{vert,frag,comp,geom,tesc,tese,task,rgen,rint,rahit,rchit,rmiss,rcall,glsl}" },
      { scheme: "file", pattern: "**/*.{gdshader,gdshaderinc}" },
      { scheme: "file", pattern: "**/*.slang" },
      { scheme: "file", pattern: "**/*.wgsl" },
    ],
    synchronize: {
      fileEvents: vscode.workspace.createFileSystemWatcher("**/.shaderlyn.yaml"),
    },
    // 非活性領域を表示するクライアントだけが、サーバーにセマンティックモデルの構築を要求する。
    initializationOptions: { inactiveRegions: true },
    outputChannelName: "Shaderlyn",
  };

  client = new LanguageClient("shaderlyn", "Shaderlyn", serverOptions, clientOptions);

  const inactive = new InactiveRegionDecorator();
  context.subscriptions.push(inactive);

  // 開始より前に登録する。開いているスクリプトの解析結果は、開始の直後に届く。
  client.onNotification("shaderlyn/inactiveRegions", (params: InactiveRegionsParams) =>
    inactive.update(params),
  );

  await client.start();

  context.subscriptions.push(
    { dispose: () => void client?.stop() },
    vscode.commands.registerCommand("shaderlyn.inspect", showInspector),
    vscode.commands.registerCommand("shaderlyn.selectConditionSymbols", () =>
      selectConditionSymbols(context),
    ),
  );

  await restoreDefinedSymbols(context);
}

/** 非活性領域に薄い表示を適用する。 */
class InactiveRegionDecorator implements vscode.Disposable {
  /** URI ごとの、最後に受け取った範囲。エディタを開き直したときに付け直すために持つ。 */
  private readonly regions = new Map<string, vscode.Range[]>();
  private readonly subscriptions: vscode.Disposable[] = [];
  private decoration: vscode.TextEditorDecorationType;

  constructor() {
    this.decoration = InactiveRegionDecorator.createDecoration();

    this.subscriptions.push(
      vscode.window.onDidChangeVisibleTextEditors(editors => editors.forEach(editor => this.apply(editor))),
      vscode.workspace.onDidCloseTextDocument(document => this.regions.delete(document.uri.toString())),
      vscode.workspace.onDidChangeConfiguration(event => {
        if (event.affectsConfiguration("shaderlyn.inactiveRegions")) {
          this.decoration.dispose();
          this.decoration = InactiveRegionDecorator.createDecoration();
          vscode.window.visibleTextEditors.forEach(editor => this.apply(editor));
        }
      }),
    );
  }

  update(params: InactiveRegionsParams): void {
    this.regions.set(
      params.uri,
      params.regions
        .filter(region => region.end.line > region.start.line)
        .map(region => new vscode.Range(region.start.line, 0, region.end.line - 1, Number.MAX_SAFE_INTEGER)),
    );

    vscode.window.visibleTextEditors
      .filter(editor => editor.document.uri.toString() === params.uri)
      .forEach(editor => this.apply(editor));
  }

  dispose(): void {
    this.decoration.dispose();
    this.subscriptions.forEach(subscription => subscription.dispose());
  }

  private apply(editor: vscode.TextEditor): void {
    const configuration = vscode.workspace.getConfiguration("shaderlyn.inactiveRegions");
    const ranges = configuration.get<boolean>("enabled", true)
      ? (this.regions.get(editor.document.uri.toString()) ?? [])
      : [];

    editor.setDecorations(this.decoration, ranges.map(range => editor.document.validateRange(range)));
  }

  private static createDecoration(): vscode.TextEditorDecorationType {
    const opacity = vscode.workspace.getConfiguration("shaderlyn.inactiveRegions").get<number>("opacity", 0.45);

    return vscode.window.createTextEditorDecorationType({
      opacity: String(Math.min(Math.max(opacity, 0.1), 1)),
      isWholeLine: true,
      rangeBehavior: vscode.DecorationRangeBehavior.ClosedClosed,
    });
  }
}

/** 構文解析・マクロ展開・型判定の結果をタブで表示する。 */
async function showInspector(): Promise<void> {
  const editor = vscode.window.activeTextEditor;

  if (client === undefined || editor === undefined) {
    void vscode.window.showWarningMessage("シェーダーを開いた状態で実行してください。");
    return;
  }

  const response = await client.sendRequest<{ html: string } | null>("shaderlyn/inspect", {
    textDocument: { uri: editor.document.uri.toString() },
  });

  if (response === null) {
    void vscode.window.showWarningMessage("解析の中身を取得できませんでした。");
    return;
  }

  const panel = vscode.window.createWebviewPanel(
    "shaderlyn.inspector",
    "解析の中身: " + editor.document.fileName.split(/[\\/]/).pop(),
    vscode.ViewColumn.Beside,
    // 解析結果の HTML は外部リソースを参照しない。
    { enableScripts: true },
  );

  panel.webview.html = response.html;
}

// 未定義のシンボルを選ぶと定義して再解析する。宣言済みのシンボルは既に解析済みなので、非活性領域の表示だけを切り替える。
async function selectConditionSymbols(context: vscode.ExtensionContext): Promise<void> {
  const editor = vscode.window.activeTextEditor;

  if (client === undefined || editor === undefined) {
    void vscode.window.showWarningMessage("シェーダーを開いた状態で実行してください。");
    return;
  }

  const uri = editor.document.uri.toString();

  const response = await client.sendRequest<ConditionSymbolsResponse | null>(
    "shaderlyn/conditionSymbols",
    { textDocument: { uri } },
  );

  if (response === null) {
    void vscode.window.showWarningMessage("シンボルの一覧を取得できませんでした。");
    return;
  }

  if (response.symbols.length === 0) {
    void vscode.window.showInformationMessage("このファイルの条件には、選べるシンボルがありません。");
    return;
  }

  const declared = response.symbols.filter(isDeclared);
  const others = response.symbols.filter(symbol => !isDeclared(symbol));
  const byLabel = new Map(response.symbols.map(symbol => [labelOf(symbol), symbol]));

  // 全構成の表示を外して空のまま確定すると、multi_compile の _ に対応する構成を選択できる。
  const allConfigurations: vscode.QuickPickItem = {
    label: "$(layers) すべての構成を合わせて表示",
    description: "シンボルを選ばないとき、シンボルで分かれる分岐を薄くしない",
    picked: response.display !== "selectedConfiguration",
  };

  const items: vscode.QuickPickItem[] = [];

  if (declared.length > 0) {
    items.push(
      allConfigurations,
      { label: "シンボル（選ばなかったものは無効として表示）", kind: vscode.QuickPickItemKind.Separator },
      ...declared.map(symbol => ({
        label: labelOf(symbol),
        picked: symbol.defined,
        description: describeGroup(symbol),
      })),
    );
  }

  if (others.length > 0) {
    items.push(
      { label: "定義されていないシンボル（#define して解析）", kind: vscode.QuickPickItemKind.Separator },
      ...others.map(symbol => ({ label: labelOf(symbol), picked: symbol.defined })),
    );
  }

  const picked = await pickSymbols(
    items,
    response.symbols,
    response.groups,
    declared.length > 0 ? allConfigurations : undefined,
  );

  // キャンセルと、選択をすべて解除して確定した場合を区別する。
  if (picked === undefined) {
    return;
  }

  const symbols = picked
    .filter(item => item !== allConfigurations)
    .map(item => byLabel.get(item.label)?.name ?? item.label);
  const declaredNames = new Set(declared.map(symbol => symbol.name));

  const display: SymbolDisplay =
    declared.length > 0 && (symbols.some(name => declaredNames.has(name)) || !picked.includes(allConfigurations))
      ? "selectedConfiguration"
      : "allConfigurations";

  await client.sendRequest("shaderlyn/setDefinedSymbols", { textDocument: { uri }, symbols, display });
  await context.workspaceState.update(
    DefinedSymbolsKeyPrefix + uri,
    symbols.length > 0 || display === "selectedConfiguration" ? ({ symbols, display } satisfies SymbolSelection) : undefined,
  );
}

// 排他グループの別の項目が外れる理由を、項目の説明に表示する。
function describeGroup(symbol: ConditionSymbol): string | undefined {
  if (symbol.group === undefined) {
    return undefined;
  }

  if (symbol.variable !== undefined) {
    return `${symbol.variable} の値を 1 つ選びます`;
  }

  if (groupsOf(symbol).length > 1) {
    return "複数の組に入っています。どの組でも、ほかのシンボルと同時には有効にできません";
  }

  return symbol.requiresOne === true
    ? "同じ行のどれか 1 つが必ず有効（外せません）"
    : "同じ行では 1 つだけ有効にできます";
}

// 旧サーバーは group だけを返すため、単一のグループとして補う。
function groupsOf(symbol: ConditionSymbol | undefined): number[] {
  if (symbol === undefined) {
    return [];
  }

  return symbol.groups ?? (symbol.group !== undefined ? [symbol.group] : []);
}

// 排他と必須選択を UI 側でも適用する。サーバーが補った構成と表示中の選択を一致させるため。
function pickSymbols(
  items: vscode.QuickPickItem[],
  symbols: ConditionSymbol[],
  groupInfo: ConditionSymbolsResponse["groups"],
  allConfigurations: vscode.QuickPickItem | undefined,
): Promise<readonly vscode.QuickPickItem[] | undefined> {
  const byName = new Map(symbols.map(symbol => [labelOf(symbol), symbol]));

  // 旧サーバーが組の情報を返さない場合は、シンボルの requiresOne を使用する。
  const requiresOne = new Map((groupInfo ?? []).map(group => [group.id, group.requiresOne]));

  const quickPick = vscode.window.createQuickPick();
  quickPick.items = items;
  quickPick.canSelectMany = true;
  quickPick.title = "条件のシンボルを選ぶ";
  quickPick.placeholder = "シンボルを選ぶと、その構成で無効な範囲を薄く表示します";

  quickPick.selectedItems = items.filter(
    item => item.kind !== vscode.QuickPickItemKind.Separator && item.picked === true,
  );

  let previous = new Set(quickPick.selectedItems);

  return new Promise(resolve => {
    quickPick.onDidChangeSelection(selection => {
      const repaired = repairSelection(selection, previous, items, byName, requiresOne, allConfigurations);

      if (repaired !== undefined) {
        // 選択の補正でも通知される。補正不要なら undefined を返して再通知を止める。
        previous = new Set(repaired);
        quickPick.selectedItems = repaired;
        return;
      }

      previous = new Set(selection);
    });

    quickPick.onDidAccept(() => {
      resolve(quickPick.selectedItems);
      quickPick.hide();
    });

    quickPick.onDidHide(() => {
      resolve(undefined);
      quickPick.dispose();
    });

    quickPick.show();
  });
}

// 排他グループでは直前に選んだ項目を優先する。必須の組が空になった場合は以前の選択へ戻す。
// 全構成を表示する場合は必須の組も空にできる。補正が不要な場合は undefined を返す。
function repairSelection(
  selection: readonly vscode.QuickPickItem[],
  previous: Set<vscode.QuickPickItem>,
  items: vscode.QuickPickItem[],
  byName: Map<string, ConditionSymbol>,
  groupRequiresOne: Map<number, boolean>,
  allConfigurations: vscode.QuickPickItem | undefined,
): vscode.QuickPickItem[] | undefined {
  const selected = new Set(selection);
  let changed = false;

  // 組ごとの項目。1 つの項目が複数の組に入ることがある。
  const groups = new Map<number, vscode.QuickPickItem[]>();

  for (const item of items) {
    for (const group of groupsOf(byName.get(item.label))) {
      const members = groups.get(group) ?? [];
      members.push(item);
      groups.set(group, members);
    }
  }

  // 全構成を表示しない場合、シンボルを選んでいなくても必須グループは空にできない。
  const choosingConfiguration =
    (allConfigurations !== undefined && !selected.has(allConfigurations)) ||
    [...groups.values()].some(members => members.some(item => selected.has(item)));

  for (const [group, members] of groups) {
    const chosen = members.filter(item => selected.has(item));

    if (chosen.length > 1) {
      const added = chosen.find(item => !previous.has(item)) ?? chosen[chosen.length - 1];

      for (const item of chosen) {
        if (item !== added) {
          selected.delete(item);
          changed = true;
        }
      }

      continue;
    }

    const requiresOne =
      groupRequiresOne.get(group) ?? members.some(item => byName.get(item.label)?.requiresOne === true);

    if (choosingConfiguration && requiresOne && chosen.length === 0) {
      // 前の選択が存在しない場合は、解析側と同じグループの先頭を選ぶ。
      const restored = members.find(item => previous.has(item)) ?? members[0];
      selected.add(restored);
      changed = true;
    }
  }

  return changed ? items.filter(item => selected.has(item)) : undefined;
}

// サーバーの再起動で消える選択を、エディタが保存した状態から復元する。
async function restoreDefinedSymbols(context: vscode.ExtensionContext): Promise<void> {
  if (client === undefined) {
    return;
  }

  for (const key of context.workspaceState.keys()) {
    if (!key.startsWith(DefinedSymbolsKeyPrefix)) {
      continue;
    }

    const saved = context.workspaceState.get<string[] | SymbolSelection>(key);

    // 旧形式はシンボル配列だけを保存していた。
    const selection: SymbolSelection | undefined = Array.isArray(saved)
      ? { symbols: saved, display: "allConfigurations" }
      : saved;

    if (selection !== undefined && (selection.symbols.length > 0 || selection.display === "selectedConfiguration")) {
      await client.sendRequest("shaderlyn/setDefinedSymbols", {
        textDocument: { uri: key.slice(DefinedSymbolsKeyPrefix.length) },
        symbols: selection.symbols,
        display: selection.display,
      });
    }
  }
}

export async function deactivate(): Promise<void> {
  await client?.stop();
  client = undefined;
}

function resolveServerPath(context: vscode.ExtensionContext): string | undefined {
  const configured = vscode.workspace
    .getConfiguration("shaderlyn")
    .get<string>("serverPath");

  if (configured !== undefined && configured.length > 0) {
    return fs.existsSync(configured) ? configured : undefined;
  }

  const executable = process.platform === "win32" ? "shaderlyn-lsp.exe" : "shaderlyn-lsp";

  // 配布物は OS 別。開発用に拡張の直下に置いた実行ファイルも参照する。
  const candidates = [
    path.join(context.extensionPath, "server", process.platform, executable),
    path.join(context.extensionPath, "server", executable),
  ];

  return candidates.find(candidate => fs.existsSync(candidate));
}
