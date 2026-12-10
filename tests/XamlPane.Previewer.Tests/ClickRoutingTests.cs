using Xunit;

namespace XamlPane.Previewer.Tests;

/// <summary>Where a mouse button press on the preview goes (the VS Code webview has the same table in its script).</summary>
public class ClickRoutingTests
{
    [Theory]
    // Select: a click selects, the application gets nothing unless Alt passes the click on.
    [InlineData(PreviewClickMode.Select, true, false, false, PreviewClickAction.Select)]
    [InlineData(PreviewClickMode.Select, true, true, false, PreviewClickAction.Select)]     // Ctrl+Click selects in both modes
    [InlineData(PreviewClickMode.Select, true, false, true, PreviewClickAction.Forward)]
    [InlineData(PreviewClickMode.Select, true, true, true, PreviewClickAction.Forward)]
    [InlineData(PreviewClickMode.Select, false, false, false, PreviewClickAction.Ignore)]   // right / middle button
    [InlineData(PreviewClickMode.Select, false, false, true, PreviewClickAction.Forward)]
    // Interact: a click goes to the application, Ctrl+Click selects.
    [InlineData(PreviewClickMode.Interact, true, false, false, PreviewClickAction.Forward)]
    [InlineData(PreviewClickMode.Interact, true, true, false, PreviewClickAction.Select)]
    [InlineData(PreviewClickMode.Interact, true, false, true, PreviewClickAction.Forward)]
    [InlineData(PreviewClickMode.Interact, true, true, true, PreviewClickAction.Select)]
    [InlineData(PreviewClickMode.Interact, false, false, false, PreviewClickAction.Forward)]
    [InlineData(PreviewClickMode.Interact, false, true, false, PreviewClickAction.Forward)] // Ctrl+right click is the application's
    public void Route(PreviewClickMode mode, bool left, bool control, bool alt, PreviewClickAction expected) =>
        Assert.Equal(expected, PreviewClickRouting.Route(mode, left, control, alt));
}
