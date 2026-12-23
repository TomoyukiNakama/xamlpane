# XamlPane

An **unofficial** XAML previewer and editing toolkit for [Avalonia®](https://avaloniaui.net/) applications in Visual Studio 2022
and 2026. The preview is rendered with the Avalonia framework your application uses (in XamlPane's own preview host,
connected over a named pipe, no TCP), so what you see is what the framework renders.

> Not affiliated with, sponsored by or endorsed by AvaloniaUI OÜ. Avalonia is a registered trademark of AvaloniaUI OÜ.
> An early version (0.x): please report problems on
> [GitHub](https://github.com/TomoyukiNakama/xamlpane/issues).

![XamlPane in Visual Studio 2026: toolbox, XAML editor, live preview of a task board app, outline](https://raw.githubusercontent.com/TomoyukiNakama/xamlpane/main/docs/images/overview.png)

## Features

- **Live preview** next to the XAML, updated as you type. Zoom, theme variant, device form factors with rotation,
  host application selection, a detachable preview window.
- **Click** an element in the preview to select it and its markup; the element at the caret is outlined in the
  preview. The **Select / Interact** button of the preview chooses what a click does: in *Select* the application
  does not get it (Alt+Click passes one on, to open a tab or a drop-down), in *Interact* it does (Ctrl+Click selects).
- **Variants**: the document in several conditions at once (light and dark, phone, tablet and other sizes, large text,
  the languages of the application), updated as you type.
- **Layout checks** in every variant shown: cut-off text, elements that do not fit, overlapping texts, low contrast,
  small touch targets; marked in the picture and reported at the element in the XAML.
- **Design in the preview**: drop controls from the XamlPane Toolbox onto the preview; select an element and drag
  it to move it (Canvas position, order in a StackPanel / WrapPanel / DockPanel, or Margin) or drag its handles to
  resize it.
- **Completion** for elements, properties, attached properties, events, enum values, markup extensions, bindings
  (through `x:DataType`), resources and selectors; namespaces are added automatically; new event handlers are written
  into the code-behind.
- **Quick info** with pictures (Grid cells, Margin/Padding/CornerRadius, path data, images) and **go to definition**.
- **Diagnostics** with quick fixes, and **refactorings**: extract shared properties into a style, move a brush or a
  DataTemplate to the resources, remove redundant values across a document.
- Renaming an opening tag renames its closing tag as you type, and the other way round.
- Document outline, breadcrumbs, style indicators, colour swatches, XAML colour schemes, snippets and item templates.

## Screenshots

![Completion for properties and events](https://raw.githubusercontent.com/TomoyukiNakama/xamlpane/main/docs/images/completion.png)

![Quick info showing the Grid cell of an element](https://raw.githubusercontent.com/TomoyukiNakama/xamlpane/main/docs/images/quick-info-grid.png)

![XAML error: the preview keeps the last good result and links to the line](https://raw.githubusercontent.com/TomoyukiNakama/xamlpane/main/docs/images/xaml-error.png)

![Dark theme variant at a phone size](https://raw.githubusercontent.com/TomoyukiNakama/xamlpane/main/docs/images/dark-phone.png)

## Getting started

1. Install the .NET SDK 8 or later.
2. Open your Avalonia application, or create one: **File > New > Project**, search for "xamlpane" (or choose the project
   type *XamlPane*) and pick XamlPane App, XamlPane MVVM App or XamlPane Cross-Platform App (desktop, Android, iOS,
   browser). They run AvaloniaUI's
   official `dotnet new` templates, and ask before installing them. (The official C# templates themselves are hidden in
   Visual Studio since version 12.1.1.)
3. Build it once.
4. Open an `.axaml` file: the preview appears next to it.

Options are in **Tools > Options > XamlPane**. Developed and tested with Avalonia 12.2 on Windows.

The extension for Visual Studio Code is
[tomoyukinakama.xamlpane](https://marketplace.visualstudio.com/items?itemName=tomoyukinakama.xamlpane).

## License

MIT. Parts are ported from the [AvaloniaRider](https://github.com/fornever/avaloniarider) project (MIT).

Avalonia is a registered trademark of AvaloniaUI OÜ. All other trademarks are the property of their respective owners.
