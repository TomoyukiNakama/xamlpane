namespace XamlPane.Previewer
{
    /// <summary>An element found under the mouse: its start tag position in the XAML that was sent, and its bounds.</summary>
    public sealed class ElementHit
    {
        public int Line { get; set; }
        public int Column { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public string TypeName { get; set; } = "";
    }

    public sealed class ElementHitResult
    {
        public ElementHit? Hit { get; set; }
        public string? Error { get; set; }
    }
}

namespace XamlPane.Previewer
{
    /// <summary>A start tag of the sent XAML to look for in the preview: its line and the columns its name spans (line 0: the root element).</summary>
    public struct ElementSourcePosition
    {
        public ElementSourcePosition(int line, int fromColumn, int toColumn)
        {
            Line = line;
            FromColumn = fromColumn;
            ToColumn = toColumn;
        }

        public int Line { get; }
        public int FromColumn { get; }
        public int ToColumn { get; }
    }

    /// <summary>Where an element of the document is shown: which candidate was found, and the bounds of its controls.</summary>
    public sealed class ElementBoundsResult
    {
        /// <summary>Index of the candidate that was found; -1 if none is in the preview.</summary>
        public int Index { get; set; } = -1;

        public System.Collections.Generic.List<ElementHit> Elements { get; } = new System.Collections.Generic.List<ElementHit>();
    }
}
