namespace XamlPane.Previewer
{
    /// <summary>What a click on the preview is for.</summary>
    public enum PreviewClickMode
    {
        /// <summary>A click selects the element (and its XAML); the application does not get it. Alt+Click clicks the application.</summary>
        Select,

        /// <summary>A click goes to the application; Ctrl+Click selects the element.</summary>
        Interact,
    }

    public enum PreviewClickAction
    {
        /// <summary>The press and its release go to the application.</summary>
        Forward,

        /// <summary>The element under the mouse is selected; the application sees neither the press nor the release.</summary>
        Select,

        /// <summary>Nothing happens; the application sees neither the press nor the release.</summary>
        Ignore,
    }

    /// <summary>
    /// Where a mouse button press on the preview goes. The Visual Studio pane uses it; the VS Code webview has the same
    /// table in its script (vscode/src/preview.ts, <c>route</c>).
    /// </summary>
    public static class PreviewClickRouting
    {
        public static PreviewClickAction Route(PreviewClickMode mode, bool leftButton, bool control, bool alt)
        {
            if (mode == PreviewClickMode.Interact)
                return leftButton && control ? PreviewClickAction.Select : PreviewClickAction.Forward;
            // Select: the application only gets what is explicitly passed on to it (to open a tab, a drop-down...).
            if (alt) return PreviewClickAction.Forward;
            return leftButton ? PreviewClickAction.Select : PreviewClickAction.Ignore;
        }
    }
}
