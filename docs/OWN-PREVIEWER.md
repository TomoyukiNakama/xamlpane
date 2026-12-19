# 自前プレビュー（TCP を使わない描画パイプライン）設計メモ

2026-11-28 作成。TCP 経由の designer host プレビューをやめ、xamlpane 独自のプレビュー機構に置き換えるための検討結果。

## 現状（置き換え前）

```
VS / LSP サーバー ──TCP(127.0.0.1, tcp-bson)── Avalonia.Designer.HostApp.dll（Avalonia 製）
                                                  └ RemoteDesignerEntryPoint / PreviewerWindowingPlatform
                                                     がオフスクリーン描画して FrameMessage を送る
       └─名前付きパイプ── DesignerHook（startup hook で注入：Ctrl+Click の当たり判定用）
```

問題点
- IDE 側で TCP リスナーを開く（ロックダウン環境・セキュリティ製品・ポリシーで止められる、ポート枯渇・誤接続の余地）。
- 描画・入力・フレーム制御が Avalonia® の designer プロトコルに縛られる（ACK を誤ると固まる、要素の当たり判定は
  startup hook で横から取るしかない、テキスト入力・オーバーレイ・要素単位の描画などが拡張できない）。
- HTML 方式は designer host がさらに HTTP/WebSocket サーバーを開く。

## 候補

| 案 | 内容 | 忠実度 | 判定 |
|---|---|---|---|
| A. 完全自前レンダラ | Avalonia XAML を自前で解釈し WPF / 独自描画で再現 | 低（テーマ・ユーザーコントロール・スタイル・テンプレート・バインディングを再実装する必要がある） | 不採用 |
| B. designer host の transport だけ差し替え | HostApp を使い続け、TCP の代わりの transport を注入 | 高 | 不可：transport は `tcp-bson` / `file` 固定、窓実装 `PreviewerWindowingPlatform` は internal |
| C. **自前ホスト + 自前描画ループ** | 自前のホストプロセスがアプリが使う Avalonia フレームワークで XAML を読み込み、自分で描画してパイプで送る | 高（アプリ自身が使う Avalonia フレームワーク・テーマ・コントロールで描く） | **採用** |

C を選んだ理由: 見た目の正しさは「アプリと同じ Avalonia フレームワークで描く」ことでしか担保できない（A は不可能に近い）。一方で
「どう起動し・どう描き・どう送り・どう入力するか」は全部こちらで持てる。

## 採用方式（C）の構成

```
VS / LSP サーバー ──名前付きパイプ（xamlpane 独自プロトコル）── XamlPane.PreviewHost.dll（自前・net8.0）
                                                                   ├ アプリの BuildAvaloniaApp() で AppBuilder を作る
                                                                   ├ 窓システムだけ Avalonia.Headless に差し替え（画面に出ない）
                                                                   ├ XAML コンパイラ: HostApp.dll を「ライブラリとして」読み、
                                                                   │   その DesignXamlLoader を使う（CreateSourceInfo=true）
                                                                   ├ 描画: RenderTargetBitmap で自前レンダリング → BGRA を送信
                                                                   ├ 入力: Headless の MouseDown/Move/Up/Wheel/KeyPress/TextInput
                                                                   └ 当たり判定・要素の位置: 同一プロセス内で直接（hook 不要）
```

- 起動: `dotnet exec --runtimeconfig <app>.runtimeconfig.json --depsfile <app>.deps.json XamlPane.PreviewHost.dll --pipe <名前> ...`
  アプリの deps.json で起動するので Avalonia 本体はアプリのバージョンが使われる。
- ホストは Avalonia 12.0.0 の参照でコンパイル（実行時はアプリの 12.x にバインドされる）。`[PrivateApi]`
  （`Design.CreatePreviewWithControl` など）や internal（`Design.IsDesignMode` の setter、`AppBuilder.Configure(Type)`）はリフレクション。
- Avalonia.Headless.dll / HostApp.dll は deps.json に無いので `AssemblyLoadContext.Default.Resolving` で解決。
  Headless は **アプリと完全に同じバージョン** が必要（Avalonia の private インターフェイスを実装しているため、
  12.0 の Headless を 12.2 で使うと `TypeLoadException` になることを確認済み）。アプリの出力フォルダ → NuGet キャッシュの
  同一バージョンの順に探し、無ければ初回だけ `dotnet restore`（使い捨て csproj）で取得する（`HeadlessProvisioner`）。
- 通信: 名前付きパイプ（Windows は名前付きパイプ、Linux/macOS は .NET が Unix ドメインソケットで実装）。
  TCP ポートを一切開かない。メッセージは `[長さ int32][種別 byte][本体]` の独自形式。
- フレーム: 送るのは「前回と画素が変わったとき」だけ。ACK 不要（ホスト側で送信中は次を描かない＝自然な背圧）。
- IDE 側は既存の `PreviewerSession` の公開 API（FrameReceived, UpdateXamlAsync, SendAsync(入力), HitTestAsync …）を
  保ったまま中身を差し替える。VS の UI と LSP サーバーはほぼ無改修。

## 実装結果（2026-11-28）

- `src/XamlPane.PreviewHost`（新規）: `Program`（引数・アセンブリ解決・デバッガ待ち）、`HeadlessProvisioner`、
  `PreviewEngine`（起動・XAML 読み込み・`RenderTargetBitmap` 描画・入力）、`HitTester`、`HostMain`（パイプ処理と描画ループ）。
  `--render x.axaml --out x.png` で単体でも PNG を出力できる（診断用）。
- 描画ループ: 変化があれば 16 ms 間隔、画素が変わらない間は最大 500 ms まで間隔を伸ばす。前回と同じ画素なら送らない。
  FPS 制限はホスト側で適用（`FrameRate` メッセージ）。ACK は廃止。
- IDE 側: `HostWire.cs`（両側で共有するプロトコル）、`PreviewerSession` を名前付きパイプ版に置き換え。
- 削除: `XamlPane.DesignerHook`（startup hook）、`ElementInspector`、tcp-bson（`Bson.cs`, `MessageStream.cs`）、
  HTML 方式（VS のオプション・「Open in browser」、LSP の `method: "html"`、VS Code の `xamlpane.preview.method`）、
  「Ctrl+Click helper」オプション（VS / VS Code の `designerHook`）。
- テスト 127 件すべて合格（実ホストを起動する統合テストを含む。全体 2分12秒 → 41秒）。

## 条件一覧（Variants）とレイアウト検査（2026-12-17）

- `RenderVariants`（IDE → ホスト）1 通に全条件（テーマ・サイズ・文字倍率・言語）の XAML を載せ、条件ごとに `VariantResult` を返す。
  新しい要求は実行中のものを置き換える。ライブ表示のウィンドウとは別の画面外ウィンドウを使い、ライブ表示には影響しない。
- `VariantRenderer`: 同時に最大 4 枚を開き、150 ms 落ち着かせてから縮小画像と検査用の等倍画像を描く。
- `LayoutAnalyzer`: 描画後のビジュアルツリーと画素から XP021〜XP025 を出す。意図した見た目を誤検出しないことを優先し、
  スクロールできる内容・`TextTrimming`・変形された要素・画面外に置かれた要素・覆われた文字などは報告しない。
- IDE 側: `PreviewVariants.cs`（条件の組み合わせ、同じ要素の指摘の統合）。指摘は一覧を開いている間だけ既存の診断に合流する。
- 文字倍率は OS の設定ではなく、読み込み後の各テキストの `FontSize` を 1.5 倍にした近似。

## 段階

1. PreviewHost 試作：XAML → PNG（パイプなし、コマンドラインで確認）。
2. パイプ通信 + PreviewerSession の新実装、既存統合テストを新方式で通す。
3. 入力転送・当たり判定・要素境界（Ctrl+Click、ドラッグ移動）を新ホストで実装。
4. VS で実機確認（vs-gui）、VS Code（LSP サーバー）で確認。
5. TCP 経路（tcp-bson, DesignerHook, HTML 方式）の削除。

## 制約・未対応

- Avalonia 10 以前は対象外。
- Avalonia 11.0 では Ctrl+Click（要素の位置）が使えない（`XamlSourceInfo` は 11.1 から）。

## Avalonia 11 / .NET Framework 対応（2026-11-29）

同じソースを `HOST_V11` 付きで Avalonia 11.0.0 の参照に対してもビルドする（`src/XamlPane.PreviewHost.V11`、
x86 用に `.X86`）。11 と 12 の差はリフレクションで吸収（`Design.CreatePreviewWithControl` が無い 11 は同等処理を自前で、
`CreateSourceInfo`/`XamlSourceInfo`、Headless の `SetRenderScaling` と `KeyPress` の引数違い）。

| アプリ | ホスト | 起動 |
|---|---|---|
| Avalonia 12（.NET） | `PreviewHost\XamlPane.PreviewHost.dll` | `dotnet exec`（アプリの runtimeconfig/deps.json） |
| Avalonia 11（.NET） | `PreviewHost\v11-netcore\XamlPane.PreviewHost.V11.dll` | 同上 |
| Avalonia 11（.NET Framework） | `PreviewHost\v11-netfx\XamlPane.PreviewHost.V11.exe`（x86 専用アプリは `v11-netfx-x86`） | exe を直接起動 |

- 判定は出力フォルダの `Avalonia.Base.dll` の版と TFM（`PreviewerParameters.ResolvePreviewHost`）。
- .NET Framework: アプリのフォルダを ApplicationBase、アプリの `.exe.config` を構成ファイルにした AppDomain を作り、
  その中でホストを実行する。Avalonia とアプリを Load コンテキストで 1 回だけ読み込むため（LoadFrom/LoadFile が混ざると
  型が二重になる）。ホストは 11.0.0 の厳密名を参照しているので、アプリのフォルダの同名アセンブリは実在する版で解決する。
- Headless は .NET Framework では `lib/netstandard2.0` を使う。
- Avalonia 11 では空の `ChromeOverlayLayer` がウィンドウ全体を覆うため、当たり判定は中身の無いオーバーレイ層を飛ばす。
- テスト: `Avalonia11PreviewTests`（net8.0 / net48 で描画・Ctrl+Click の判定・クリック・エラー位置）。VS 2026 で両方確認済み。

---

Avalonia は AvaloniaUI OÜ の登録商標です (Avalonia is a registered trademark of AvaloniaUI OÜ.)。
