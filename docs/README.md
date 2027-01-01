# 各ドキュメントへのマッピング

shaderlyn のドキュメントを、読む人ごとにまとめたページです。自分に当てはまる順路から読み始めてください。

## ツールを使用する人向け

1. [CLI の使い方](guide/cli-usage.md) — インストール、実行、出力の読み方、オプション
2. [設定ファイル](guide/configuration.md) — `.shaderlyn.yaml` と抑制コメント
3. [環境ごとの使い方](guide/environments.md) — Unity、汎用の HLSL（DXC）、Unreal Engine、GLSL、Godot、Slang、WGSL、独自エンジン
   - [Unity](guide/environments/unity.md) / [汎用の HLSL](guide/environments/hlsl.md) / [Unreal Engine](guide/environments/unreal.md) / [GLSL](guide/environments/glsl.md) / [Godot](guide/environments/godot.md) / [Slang](guide/environments/slang.md) / [WGSL](guide/environments/wgsl.md)
4. [ルール](rules/README.md) — 組み込みルールの一覧と、ルールごとの説明

### バージョンを上げるとき

- [0.1 から 0.2 へ移行する](guide/migration-0.2.md) — 設定ファイルと自作ルールの書き換え
- [0.2.0 から 0.2.1 へ移行する](guide/migration-0.2.1.md) — 付け替えたルール ID の書き換え
- [0.2.1 から 0.3.0 へ移行する](guide/migration-0.3.0.md) — 自作ルールの型と名前空間の書き換え
- [0.3.0 から 0.3.1 へ移行する](guide/migration-0.3.1.md) — C 系の言語に共通するルール ID の変更（HL → CF）

### 必要に応じて読む

- [CI に組み込む](guide/ci-setup.md) — GitHub Actions のセルフホストランナーで PR ごとに動かす
- [条件付きコンパイルの扱い](guide/conditional-compilation.md) — `#ifdef` の分岐をどう解析しているか。`CF0102` / `CF0103` が出たとき
- [VS Code 拡張](../editors/vscode/README.ja.md) — 導入、機能、設定
- [Visual Studio 拡張](../editors/visualstudio/README.ja.md) — Visual Studio 2022 (17.14 以降) と 2026。導入、機能、HLSL Tools との併用、設定
- [Rider プラグイン](../editors/rider/README.ja.md) — Rider 2026.3 以降。指摘とクイックフィックス、導入、設定
- [トラブルシューティング](guide/troubleshooting.md) — 症状から原因と対処を探す

## 自作ルールを書く人

プロジェクト固有の規約を C# のルールとして書き、CLI やエディタで動かす人向けです。

1. [自作ルールの作り方](custom-rules/tutorial.md) — プロジェクトの用意から、最初のルールを CLI とエディタで動かすまで
2. [自作ルールの書き方の手引き](custom-rules/guide.md) — ShaderLab を見るルール、集計、セマンティックモデル、ルールを書くときの原則
3. [ルールの実例集](custom-rules/cookbook.md) — そのまま使用できるか、写して書き換えられる例
4. [ルール API リファレンス](custom-rules/api-reference.md) — 型とメンバーの一覧

## 開発に参加する人

shaderlyn 自体のコードを変更する人向けです。

1. [貢献の手引き](../CONTRIBUTING.md) — ビルド、テスト、ルールを追加するときに揃えるもの
2. [解析の流れ](internals/architecture.md) — CLI と言語サーバーが診断を返すまでの処理
3. [条件付きコンパイルの実装](internals/conditional-compilation.md) — `#ifdef` の分岐を解析する処理と、対応するコード
4. [設計判断](internals/design-decisions.md) — なぜそう作ったか、採らなかった案

## ドキュメントの置き場所

| 場所 | 内容 |
| --- | --- |
| `docs/guide/` | ツールを使用する人向け |
| `docs/custom-rules/` | 自作ルールを書く人向け |
| `docs/rules/` | ルールごとの説明。診断のヘルプリンクがここを指すので、ファイル名はルール ID のまま動かさない |
| `docs/internals/` | 開発に参加する人向け |
| `docs/changelog/` | [CHANGELOG](../CHANGELOG.md) から分けた、0.4.0 の変更の詳細と、0.2.1 以前の変更履歴 |
| `docs/images/` | ドキュメントで使用する画像 |
