# XamlPane

An unofficial XAML previewer and editing toolkit for [Avalonia®](https://avaloniaui.net/) applications in **Visual Studio 2022 / 2026**
and **Visual Studio Code**.

The preview is drawn by XamlPane's own preview host: it loads your application and renders the XAML offscreen with
the version of the Avalonia framework your application uses, so what you see is what the framework renders. It talks to the IDE over a named
pipe; no TCP port is opened (see [docs/OWN-PREVIEWER.md](docs/OWN-PREVIEWER.md), in Japanese). The editing features
live in editor-independent libraries; Visual Studio uses them directly and VS Code through a language server.

> XamlPane is an independent project. It is not affiliated with, sponsored by or endorsed by AvaloniaUI OÜ.
> Avalonia is a registered trademark of AvaloniaUI OÜ.
>
> It is an early version (0.x): expect rough edges.

[日本語の説明](#日本語)

![XamlPane in Visual Studio 2026: toolbox, XAML editor, live preview of a task board app with the New task button selected, outline](docs/images/overview.png)

## Features

- **Live preview** next to the XAML, updated as you type. Zoom, theme variant, device form factors with rotation,
  host application selection, detachable (Visual Studio).
- **Preview ↔ markup**: click an element in the preview to select it and its markup; the element at the caret is
  outlined in the preview. The **Select / Interact** button of the preview chooses what a click does: in *Select*
  the application does not get it (Alt+Click passes one on, to open a tab or a drop-down), in *Interact* it does
  (Ctrl+Click selects). The outlines carry the element's name; a long one is cut off, and the names can be turned off.
- **Variants**: the document in several conditions at once, updated as you type: light and dark, phone, tablet and
  other sizes, large text (150%), and the languages the application has resources for. Click one to open it in the
  live preview.
- **Layout checks** of what was actually rendered, in every variant shown: text that is cut off (XP021), elements
  that do not fit and cannot be scrolled to (XP022), overlapping texts (XP023), low contrast (XP024), touch targets
  that are too small (XP025). They are marked in the picture and reported at the element in the XAML, with the
  variants they occur in, while the Variants view is open.
- **Design in the preview**: drop controls from the toolbox onto the preview; move elements by dragging and resize
  them with handles (Canvas position, order in a StackPanel / WrapPanel / DockPanel, or Margin).
- **Completion** for elements, properties, attached properties, events, enum values, markup extensions, bindings
  (through `x:DataType`), resources, selectors; namespaces are added automatically. New event handlers are written
  into the code-behind.
- **Quick info and go to definition**, with pictures for Grid cells, Margin/Padding/CornerRadius, path data and images.
- **Editor commands in Visual Studio**: F12 also goes into types and members without source in the solution
  (the framework, packages: metadata or decompiled source, as in C#), F7 opens the code-behind, Shift+F7 toggles
  the Design view in the same tab. Renaming an opening tag renames its closing tag as you type, and the other way round.
- **Diagnostics** of the XAML itself (XP001…XP020) with quick fixes, and **refactorings**: extract shared properties into a style,
  move a brush or DataTemplate to the resources, remove redundant values across a document.
- Document outline, breadcrumbs, toolbox, style indicators, colour swatches, colour schemes for XAML.
- **New projects in Visual Studio**: *Create a new project* lists "XamlPane App", "XamlPane MVVM App" and "XamlPane
  Cross-Platform App" (desktop, Android, iOS, browser). They run AvaloniaUI's own `dotnet new` templates; see [Creating a project](#creating-a-project).
- Snippets and item templates (Window, UserControl, TemplatedControl, Styles, ResourceDictionary, converters).

## Creating a project

XamlPane has no project templates of its own: projects come from AvaloniaUI's official templates
([Avalonia.Templates](https://www.nuget.org/packages/Avalonia.Templates)).

**In Visual Studio**: *File > New > Project*, search for "xamlpane" (or choose *XamlPane* as the project type) and pick
"XamlPane App", "XamlPane MVVM App" or "XamlPane Cross-Platform App". If the official
templates are not installed yet, XamlPane asks before it installs them. The entries are there because the official C#
templates themselves **do not appear in Visual Studio**: since version 12.1.1 they are hidden there on purpose
([Avalonia.Templates #353](https://github.com/AvaloniaUI/Avalonia.Templates/pull/353)), so after
`dotnet new install` only the F# ones are listed, however often Visual Studio is restarted. (AvaloniaUI's own extension,
Avalonia for Visual Studio, brings a separate set of templates.)

**On the command line** (also for VS Code), then open the folder or the solution:

    dotnet new install Avalonia.Templates
    dotnet new avalonia.app -o MyApp        # desktop
    dotnet new avalonia.mvvm -o MyApp       # desktop, MVVM
    dotnet new avalonia.xplat -o MyApp      # desktop, Android, iOS and browser

Android and iOS also need their .NET workloads (`dotnet workload install android ios`). Build the application once; the
preview uses the desktop application of a cross-platform solution.

## Screenshots

| | |
|---|---|
| ![Completion for properties and events](docs/images/completion.png) | ![Quick info showing the Grid cell of an element](docs/images/quick-info-grid.png) |
| Completion: properties, attached properties and events with their types | Quick info: the Grid cell an element is placed in |
| ![XAML error: the preview keeps the last good result and links to the line](docs/images/xaml-error.png) | ![Dark theme variant at a small phone size](docs/images/dark-phone.png) |
| XAML errors: squiggles, and the preview keeps the last good result with a link to the line | Theme variant and device form factor (Dark, phone): the page's container query switches to its narrow layout; the dashed outline is the element at the caret |

Screenshots: XamlPane 0.4.4 in Visual Studio 2026 with the task board page of `samples/SampleApp` (`Views/TasksView.axaml`). In the first one the *New task* button was clicked in the preview (*Select*): its XAML is selected and it has the frame with handles.

## Requirements

- The .NET SDK (8 or later) on `PATH`.
- An Avalonia application that builds: Avalonia 12, or Avalonia 11 on .NET or .NET Framework (selecting
  elements in the preview needs 11.1 or later). Developed and tested with Avalonia 12.2 and 11.3.
- Visual Studio 2022 (17.x) or 2026 (18.x) on Windows, or VS Code 1.85 or later.

Tested on Windows; the language server and the VS Code extension are also tested on Linux. **macOS has not been
tested.**

## Install

From the Visual Studio Marketplace:

- Visual Studio 2022 / 2026: [XamlPane](https://marketplace.visualstudio.com/items?itemName=tomoyukinakama.xamlpane-vs)
  (*Extensions > Manage Extensions*, search for "XamlPane")
- VS Code: [XamlPane](https://marketplace.visualstudio.com/items?itemName=tomoyukinakama.xamlpane)
  (`ext install tomoyukinakama.xamlpane`)

The same files are attached to each [release](../../releases/latest): for Visual Studio, close it and double-click
`XamlPane.Vsix.vsix`; for VS Code, run `Extensions: Install from VSIX…` and pick `xamlpane-vscode.vsix`.

Then open an `.axaml` file of a built Avalonia application. In VS Code, run `XamlPane: Show Preview`
(the application is built automatically the first time).

## Build from source

    git clone --recurse-submodules <this repository>

- Libraries, language server and tests: `dotnet build` / `dotnet test tests/XamlPane.Previewer.Tests`
  (build `samples/SampleApp` first: the tests preview it).
- Visual Studio extension: build `src/XamlPane.Vsix` with Visual Studio's MSBuild
  (`msbuild src\XamlPane.Vsix\XamlPane.Vsix.csproj /restore`); `scripts/deploy-exp.ps1` installs the result into
  the experimental instance.
- VS Code extension: see [vscode/README.md](vscode/README.md).

## Layout

| Path | Contents |
|---|---|
| `src/XamlPane.Previewer` | Designer host process and protocol (netstandard2.0) |
| `src/XamlPane.LanguageService` | Completion, diagnostics, refactorings, design edits (netstandard2.0) |
| `src/XamlPane.PreviewHost` | Own preview host: loads the app, renders the XAML, input and hit testing (named pipe) |
| `src/XamlPane.PreviewHost.V11`, `.X86` | The same host built for Avalonia 11 (.NET, .NET Framework, .NET Framework x86) |
| `samples/SampleApp11` | An Avalonia 11 app for .NET and .NET Framework (tests) |
| `src/XamlPane.Server` | Language server (LSP over stdio) with the preview protocol |
| `src/XamlPane.Vsix` | Visual Studio extension |
| `vscode` | VS Code extension |
| `docs/ENTERPRISE.md` | Notes for locked-down machines (Japanese) |

## License

MIT, see [LICENSE.md](LICENSE.md). Parts are ported from the AvaloniaRider project (MIT), see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Trademarks

Avalonia is a registered trademark of AvaloniaUI OÜ. All other trademarks are the property of their respective
owners.

XamlPane is an independent project and is not affiliated with, sponsored by or endorsed by AvaloniaUI OÜ. The name
"Avalonia" is used here only to describe the applications this tool works with. Until December 2026 the project was
published under a name that contained that mark; it was renamed to follow the
[Avalonia trademark guidelines](https://avaloniaui.net/legal/trademark).

## 日本語

Avalonia® アプリケーション向けの非公式な XAML プレビューアー兼編集支援ツールです。Visual Studio 2022 / 2026 と Visual Studio Code で
使えます。プレビューは XamlPane 独自のプレビューホストが、アプリ自身が使う Avalonia フレームワークで描画します（TCP は使わず名前付きパイプで通信）。

- **インストール**: Visual Studio Marketplace から入れられます。Visual Studio 版は
  [XamlPane](https://marketplace.visualstudio.com/items?itemName=tomoyukinakama.xamlpane-vs)（拡張機能の管理で「XamlPane」を検索）、
  VS Code 版は [XamlPane](https://marketplace.visualstudio.com/items?itemName=tomoyukinakama.xamlpane)。
  [リリース](../../releases/latest)の `.vsix` ファイルからも入れられます。
- **必要なもの**: .NET SDK 8 以降、ビルドできる Avalonia アプリ（Avalonia 12、または .NET / .NET Framework の Avalonia 11。プレビューでの要素の選択は 11.1 以降。Avalonia 12.2 と 11.3 で確認）。
- **確認している環境**: Windows。言語サーバーと VS Code 拡張は Linux でも確認しています。macOS は未確認です。
- **主な機能**: ライブプレビュー、プレビューと XAML の相互移動（プレビューのクリックで要素と XAML を選択。ツールバーの Select / Interact で、クリックをアプリに渡すかを切り替え。枠の要素名は長いと省略され、非表示にもできます）、プレビュー上での配置・移動・
  サイズ変更、補完、定義へ移動（Visual Studio では F12 でフレームワークの型へも移動、F7 でコードビハインド、Shift+F7 で Design 表示の切り替え、開きタグの名前を変えると閉じタグも変わる）、診断とクイックフィックス、リファクタリング、アウトライン、ツールボックス、配色スキーム、
  スニペット、項目テンプレート。
- **プロジェクトの作成**: 公式テンプレート（`Avalonia.Templates`）から作成します。
  - **Visual Studio**: 「新しいプロジェクトの作成」で「xamlpane」を検索するか、プロジェクトの種類で *XamlPane* を選び、
    「XamlPane App」「XamlPane MVVM App」「XamlPane Cross-Platform App」のいずれかを選びます。公式テンプレートを実行する入口で、未導入なら確認のうえ導入します。
    公式の C# テンプレート自体は、12.1.1 以降 Visual Studio の一覧に**表示されません**（公式側の仕様。`dotnet new install` 後に
    再起動しても F# 用だけが出ます。公式の Visual Studio 拡張は別に専用のテンプレートを持っています）。
  - **コマンドライン / VS Code**: `dotnet new install Avalonia.Templates` の後、`dotnet new avalonia.app -o MyApp`
    （MVVM は `avalonia.mvvm`、Android / iOS / ブラウザーも含む場合は `avalonia.xplat`）で作成して開きます。
- 画面の例は上の [Screenshots](#screenshots) を参照してください（Visual Studio 2026）。
- 管理された PC（AppLocker など）で使う場合は [docs/ENTERPRISE.md](docs/ENTERPRISE.md) を参照してください。

AvaloniaUI OÜ とは関係のない非公式のプロジェクトで、同社の後援・承認を受けたものではありません。
Avalonia は AvaloniaUI OÜ の登録商標です。2026 年 12 月に、商標ガイドラインに従って現在の名前に改名しました。
初期版（0.x）のため、不具合があり得ます。
