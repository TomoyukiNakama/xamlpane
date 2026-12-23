using System;

namespace XamlPane.Previewer.Protocol
{
    // The IDE-side model of a preview session. The names come from the Avalonia designer protocol, which xamlpane used
    // until it got its own preview host; PreviewerSession translates them to the host's own wire format (Wire/HostWire.cs).

    public abstract class AvaloniaMessage { }

    /// <summary>Messages sent from the IDE to the preview host.</summary>
    public abstract class OutgoingMessage : AvaloniaMessage { }

    public enum PixelFormat
    {
        Rgb565 = 0,
        Rgba8888 = 1,
        Bgra8888 = 2,
    }

    public enum InputModifiers
    {
        Alt,
        Control,
        Shift,
        Windows,
        LeftMouseButton,
        RightMouseButton,
        MiddleMouseButton,
    }

    public enum MouseButton
    {
        None,
        Left,
        Right,
        Middle,
    }

    // ---------------- Incoming ----------------

    /// <summary>The host is up and accepts documents.</summary>
    public sealed class StartDesignerSessionMessage : AvaloniaMessage
    {
        public string SessionId { get; set; } = "";
    }

    public sealed class ExceptionDetails
    {
        public string? ExceptionType { get; set; }
        public string? Message { get; set; }
        public int? LineNumber { get; set; }
        public int? LinePosition { get; set; }

        /// <summary>
        /// The error location. Avalonia 12 reports XAML compile errors as an AggregateException without
        /// LineNumber, so fall back to the "Line N, position M" text inside the message.
        /// </summary>
        public (int Line, int Position)? GetLocation()
        {
            if (LineNumber is int line && line > 0) return (line, LinePosition ?? 0);
            var match = System.Text.RegularExpressions.Regex.Match(Message ?? "", @"Line (\d+), position (\d+)");
            if (match.Success) return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
            return null;
        }

        public override string ToString()
        {
            var loc = GetLocation();
            var location = loc != null ? $" (line {loc.Value.Line}, position {loc.Value.Position})" : "";
            return $"{ExceptionType}: {Message}{location}";
        }
    }

    /// <summary>Result of loading a document: <see cref="Error"/> is null on success.</summary>
    public sealed class UpdateXamlResultMessage : AvaloniaMessage
    {
        public string? Error { get; set; }
        public ExceptionDetails? Exception { get; set; }
    }

    /// <summary>A rendered preview (premultiplied 32-bit pixels, top-down).</summary>
    public sealed class FrameMessage : AvaloniaMessage
    {
        public long SequenceId { get; set; }
        public PixelFormat Format { get; set; }
        public byte[] Data { get; set; } = Array.Empty<byte>();
        public int Width { get; set; }
        public int Height { get; set; }
        public int Stride { get; set; }
        /// <summary>96 × render scaling.</summary>
        public double DpiX { get; set; }
        public double DpiY { get; set; }
        /// <summary>
        /// 96 × the scaling the frame was rendered for; more than <see cref="DpiX"/> when the host had to render a large
        /// window at a lower one. 0 when the host doesn't say.
        /// </summary>
        public double RequestedDpi { get; set; }
    }

    // ---------------- Outgoing ----------------

    public sealed class UpdateXamlMessage : OutgoingMessage
    {
        public string Xaml { get; set; } = "";
        public string AssemblyPath { get; set; } = "";
        public string XamlFileProjectPath { get; set; } = "";
    }

    /// <summary>Render scaling as a DPI (96 = 100 %).</summary>
    public sealed class ClientRenderInfoMessage : OutgoingMessage
    {
        public double DpiX { get; set; }
        public double DpiY { get; set; }
    }

    public abstract class PointerEventMessageBase : OutgoingMessage
    {
        public InputModifiers[] Modifiers { get; set; } = Array.Empty<InputModifiers>();
        /// <summary>Logical coordinates relative to the previewed content.</summary>
        public double X { get; set; }
        public double Y { get; set; }
    }

    public sealed class PointerMovedEventMessage : PointerEventMessageBase { }

    public sealed class PointerPressedEventMessage : PointerEventMessageBase
    {
        public MouseButton Button { get; set; }
    }

    public sealed class PointerReleasedEventMessage : PointerEventMessageBase
    {
        public MouseButton Button { get; set; }
    }

    public sealed class ScrollEventMessage : PointerEventMessageBase
    {
        public double DeltaX { get; set; }
        public double DeltaY { get; set; }
    }
}
