# XamlPane

An **unofficial** XAML previewer and editing toolkit for [Avalonia®](https://avaloniaui.net/) applications in VS Code. The preview
is rendered with the Avalonia framework your application uses (in XamlPane's own preview host, no TCP), so what you see is what the framework renders. The same engine
as the [Visual Studio extension](https://marketplace.visualstudio.com/items?itemName=tomoyukinakama.xamlpane-vs),
behind a language server.

> Not affiliated with, sponsored by or endorsed by AvaloniaUI OÜ. Avalonia is a registered trademark of AvaloniaUI OÜ.
> An early version (0.x): please report problems on
> [GitHub](https://github.com/TomoyukiNakama/xamlpane/issues).

![XamlPane's preview and editing features, shown in Visual Studio 2026](https://raw.githubusercontent.com/TomoyukiNakama/xamlpane/main/docs/images/overview.png)

*The screenshot shows the Visual Studio extension, which uses the same engine; in VS Code the preview opens beside the editor.*

## Getting started

1. Install the .NET SDK 8 or later (`dotnet` on `PATH`).
2. Open the folder of an Avalonia application and an `.axaml` file in it.
3. Run **XamlPane: Show Preview** (or use the button in the editor title bar). The application is built the first
   time if it has not been built yet.

XamlPane previews and edits XAML; it does not create projects. Create your application with AvaloniaUI's official
templates and open its folder in VS Code:

    dotnet new install Avalonia.Templates
    dotnet new avalonia.app -o MyApp        # desktop (avalonia.mvvm: with MVVM)
    dotnet new avalonia.xplat -o MyApp      # desktop, Android, iOS and browser

Developed and tested with Avalonia 12.2 on Windows and Linux; macOS has not been tested.

## Features

- Live preview beside the editor (`XamlPane: Show Preview`, or the button in the editor title bar): rendered by the
  Avalonia framework your application uses (in XamlPane's own preview host, no TCP), updated as you type; XAML errors with a link to the line.
  Click an element to select it and its markup; the element at the caret is outlined in the preview. The
  Select / Interact button chooses what a click does: in Select the application does not get it (Alt+Click passes
  one on, to open a tab or a drop-down), in Interact it does (Ctrl+Click / Cmd+Click selects); the setting
  `xamlpane.preview.click` is what a new preview starts with. Toolbar: host application (when several can
  host the document), zoom (also Ctrl+Wheel), theme variant, form factor (phone, tablet, 720p ...) with rotation.
- Variants (the button in the preview, or `XamlPane: Show Preview Variants`): the document in several conditions at
  once, updated as you type: light and dark, phone, tablet and other sizes, large text (150%), and the languages the
  application has resources for. Click one to open it in the live preview. While the view is open, the layout of
  every variant is checked, and problems are marked in the picture and reported at the element: text that is cut
  off (XP021), elements that do not fit and cannot be scrolled to (XP022), overlapping texts (XP023), low contrast
  (XP024), small touch targets (XP025).
- Completion, hover, go to definition, diagnostics (XP001...) with quick fixes, refactorings, outline/breadcrumbs,
  colour swatches, markup-extension colouring, new event handlers in the code-behind.
- "S" after elements that styles of the document apply to (hover: the styles and setters; Ctrl+Click: go to the style).
- XamlPane Toolbox view (Explorer): the controls of the application and its packages; click to insert at the caret.
  `XamlPane: Insert Control...` does the same from the keyboard.
  Drag an item into the editor, or use its "Place in Preview" button and then click in the preview: the control is
  added to the panel under that point, right after the element that was clicked.
- Move and resize in the preview: the selected element has a frame with handles (Esc deselects). Drag a handle
  to set its Width / Height; drag the frame to move it: Canvas.Left/Top in a Canvas, another place among its
  siblings in a StackPanel / WrapPanel / DockPanel (drop it onto the sibling), its Margin anywhere else.
- Tooltips show pictures: the Grid cell of Grid.Row/Column, the sides of a Margin/Padding/CornerRadius, path data, images.
- `XamlPane: New Item...` (also in the Explorer context menu): Window, UserControl, TemplatedControl, Styles,
  ResourceDictionary, value converters.
- The whole document is classified (elements, properties, attached properties, events, directives, values, markup
  extensions). `XamlPane: Select Color Scheme...` (`xamlpane.colorScheme`) colours them: "Detailed", "Classic XAML"
  (the colours of Visual Studio's XAML editor), or the editor theme.
- The application is built automatically when the preview needs it and it was not built yet
  (`xamlpane.preview.autoBuild`); the Build button of the preview rebuilds it.
- Snippets for XAML (`grid`, `coldefs`, `rowdefs`, `style`, `setter`, `datatemplate`, `designdata`) and C#
  (`styledProperty`, `directProperty`, `attachedProperty`, `routedEvent`).

Snippets and item templates are generated from the Visual Studio extension's files (`npm run assets`).

## Development

The source is at https://github.com/TomoyukiNakama/xamlpane (folder `vscode`).

    npm install
    npm run server     # publishes the language server into ./server
    npm run compile
    code --extensionDevelopmentPath=. ../samples/SampleApp     # or F5 in VS Code

The custom protocol (`xamlpane/preview/*`) is documented in `src/XamlPane.Server/PreviewManager.cs`.

## Testing

`test/integration.js` runs inside a real VS Code against `samples/SampleApp` (build it and run `npm run server` first):

    code --extensionDevelopmentPath=. --extensionTestsPath=./test/integration.js ../samples/SampleApp

Set `XAMLPANE_TEST_OUT=<file>` to get the result of each step. The server itself is covered by
`tests/XamlPane.Previewer.Tests/ServerTests.cs`, which also passes on Linux (`mcr.microsoft.com/dotnet/sdk:10.0`
with `libfontconfig1` installed).

Package with `npx @vscode/vsce package`.

## Trademarks

Avalonia is a registered trademark of AvaloniaUI OÜ. All other trademarks are the property of their respective owners.
