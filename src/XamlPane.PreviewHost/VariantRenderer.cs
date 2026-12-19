using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using XamlPane.Previewer.Wire;

namespace XamlPane.PreviewHost
{
    /// <summary>The document under one set of conditions (theme, size, language, text size).</summary>
    internal sealed class VariantItem
    {
        public string Xaml = "";
        public WireTheme Theme;

        /// <summary>Size of the view; 0 = the document's own design size.</summary>
        public int Width, Height;

        public string? Culture;
        public double TextScale = 1;
        public bool Touch;
    }

    internal sealed class VariantRequest
    {
        public int Id;
        public string? AssemblyPath;
        public string? ProjectPath;

        /// <summary>The pictures are scaled down to fit this box (pixels), and never rendered above <see cref="MaxScale"/>.</summary>
        public int MaxWidth, MaxHeight;

        public double MaxScale = 1;
        public VariantItem[] Items = Array.Empty<VariantItem>();

        public static VariantRequest Read(WireReader m)
        {
            var request = new VariantRequest
            {
                Id = m.Int(),
                AssemblyPath = m.String(),
                ProjectPath = m.String(),
                MaxWidth = Math.Max(16, m.Int()),
                MaxHeight = Math.Max(16, m.Int()),
                MaxScale = m.Double(),
            };
            request.Items = new VariantItem[m.Int()];
            for (var i = 0; i < request.Items.Length; i++)
            {
                request.Items[i] = new VariantItem
                {
                    Xaml = m.String() ?? "",
                    Theme = (WireTheme)m.Byte(),
                    Width = m.Int(),
                    Height = m.Int(),
                    Culture = m.String(),
                    TextScale = m.Double(),
                    Touch = m.Bool(),
                };
            }
            return request;
        }
    }

    /// <summary>
    /// Renders a document under several conditions, each in an offscreen window of its own, and runs the layout checks
    /// (<see cref="LayoutAnalyzer"/>) on it. The live preview is not touched. The work is cut into short steps on the UI
    /// thread so that the live preview keeps answering; a new request replaces a running one.
    /// </summary>
    internal sealed class VariantRenderer
    {
        /// <summary>Time for what a view does right after it opened (transitions, bindings) before its picture is taken.</summary>
        private static readonly TimeSpan Settling = TimeSpan.FromMilliseconds(150);

        /// <summary>Windows open at a time: each costs memory and is ticked along with the live preview.</summary>
        private const int MaxOpen = 4;

        private sealed class Opened
        {
            public int Index;
            public VariantItem Item = null!;
            public Window Window = null!;
            public object Root = null!;
            public DateTime Due;
            public readonly HashSet<Visual> Scaled = new HashSet<Visual>();
        }

        private readonly PreviewEngine _engine;
        private readonly Action<WireWriter> _send;
        private readonly DispatcherTimer _timer;
        private readonly Queue<Opened> _opened = new Queue<Opened>();
        private VariantRequest? _request;
        private int _next;
        private bool _busy;

        public VariantRenderer(PreviewEngine engine, Action<WireWriter> send)
        {
            _engine = engine;
            _send = send;
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(5), DispatcherPriority.Background, (_, __) => Step());
            _timer.Stop();
        }

        public void Start(VariantRequest request)
        {
            while (_opened.Count > 0) Close(_opened.Dequeue().Window);
            _request = request;
            _next = 0;
            if (request.Items.Length > 0) _timer.Start();
            else _timer.Stop();
        }

        private void Step()
        {
            var request = _request;
            // Loading a window pumps the dispatcher: a step never starts inside another one.
            if (_busy || request == null) return;
            _busy = true;
            try
            {
                if (_next < request.Items.Length && _opened.Count < MaxOpen)
                {
                    var index = _next++;
                    Open(request, index, request.Items[index]);
                }
                else if (_opened.Count > 0 && _opened.Peek().Due <= DateTime.UtcNow)
                {
                    Finish(request, _opened.Dequeue());
                }
                if (ReferenceEquals(request, _request) && _next >= request.Items.Length && _opened.Count == 0) _timer.Stop();
            }
            finally
            {
                _busy = false;
            }
        }

        private void Open(VariantRequest request, int index, VariantItem item)
        {
            Window? window = null;
            try
            {
                using (new CultureScope(item.Culture))
                {
                    var error = _engine.CreateWindow(item.Xaml, request.AssemblyPath, request.ProjectPath, 1, w => Prepare(w, item), out var created, out var root);
                    if (error != null)
                    {
                        Fail(request, index, error);
                        return;
                    }
                    window = created;
                    var opened = new Opened { Index = index, Item = item, Window = created, Root = root, Due = DateTime.UtcNow + Settling };
                    PreviewEngine.Pump();
                    ScaleText(opened);
                    PreviewEngine.Pump();
                    if (ReferenceEquals(request, _request)) _opened.Enqueue(opened);
                    else Close(created); // replaced while it was loading
                }
            }
            catch (Exception ex)
            {
                if (window != null) Close(window);
                Fail(request, index, PreviewEngine.Describe(ex));
            }
        }

        private static void Prepare(Window window, VariantItem item)
        {
            window.ShowActivated = false; // the focus stays in the live preview
            if (item.Width > 0 && item.Height > 0)
            {
                window.SizeToContent = SizeToContent.Manual;
                window.Width = item.Width;
                window.Height = item.Height;
            }
            // For documents the theme style is not injected into (styles, templated controls).
            if (item.Theme != WireTheme.Document && !window.IsSet(TopLevel.RequestedThemeVariantProperty))
                window.RequestedThemeVariant = item.Theme == WireTheme.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        }

        /// <summary>
        /// Larger text, as a system setting for the text size gives it: every text that is shown gets its own font size
        /// times the factor, whether that is inherited, styled or set.
        /// </summary>
        private static void ScaleText(Opened opened)
        {
            var factor = opened.Item.TextScale;
            if (factor <= 0 || Math.Abs(factor - 1) < 0.001) return;
            opened.Window.UpdateLayout();
            // All sizes first: setting one changes what others inherit.
            var texts = opened.Window.GetVisualDescendants().OfType<Control>()
                .Where(c => (c is TextBlock || c is TextPresenter) && !opened.Scaled.Contains(c))
                .Select(c => (Control: c, Size: TextElement.GetFontSize(c), LineHeight: c is TextBlock t ? t.LineHeight : double.NaN)).ToList();
            foreach (var (control, size, lineHeight) in texts)
            {
                opened.Scaled.Add(control);
                TextElement.SetFontSize(control, size * factor);
                if (control is TextBlock block && !double.IsNaN(lineHeight) && lineHeight > 0) block.LineHeight = lineHeight * factor;
            }
        }

        private void Finish(VariantRequest request, Opened opened)
        {
            try
            {
                using (new CultureScope(opened.Item.Culture))
                {
                    ScaleText(opened); // items that appeared meanwhile
                    PreviewEngine.Pump();
                    if (!ReferenceEquals(request, _request)) return;
                    _send(Render(request, opened));
                }
            }
            catch (Exception ex)
            {
                Fail(request, opened.Index, PreviewEngine.Describe(ex));
            }
            finally
            {
                Close(opened.Window);
            }
        }

        private WireWriter Render(VariantRequest request, Opened opened)
        {
            var window = opened.Window;
            window.UpdateLayout();
            var size = window.ClientSize;
            double width = Math.Max(1, size.Width), height = Math.Max(1, size.Height);
            var frame = _engine.Render(window, Math.Min(request.MaxScale, Math.Min(request.MaxWidth / width, request.MaxHeight / height)));
            var reply = Reply(request, opened.Index, true)
                .Double(size.Width).Double(size.Height)
                .Int(frame.Width).Int(frame.Height).Int(frame.Stride).Double(frame.Scaling).Byte(frame.Format)
                .Bytes(frame.Pixels, 0, frame.Pixels.Length);

            List<LayoutIssue> issues;
            try
            {
                // Colours are read from a picture at full size: in a small one, text is mixed with what is behind it.
                var full = _engine.Render(window, Math.Min(1, PreviewEngine.MaxPixels / Math.Max(width, height)));
                issues = LayoutAnalyzer.Run(window, opened.Root, full, opened.Item.Touch);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xamlpane] Layout checks failed: {ex}");
                issues = new List<LayoutIssue>();
            }
            reply.Int(issues.Count);
            foreach (var issue in issues)
            {
                reply.Byte((byte)issue.Kind).Int(issue.Line).Int(issue.Column)
                    .Double(issue.Bounds.X).Double(issue.Bounds.Y).Double(issue.Bounds.Width).Double(issue.Bounds.Height)
                    .String(issue.Message);
            }
            return reply;
        }

        private static WireWriter Reply(VariantRequest request, int index, bool ok) =>
            new WireWriter(HostMessageKind.VariantResult).Int(request.Id).Int(index).Bool(ok);

        private void Fail(VariantRequest request, int index, XamlLoadError error)
        {
            if (ReferenceEquals(request, _request)) _send(Reply(request, index, false).String(error.Message));
        }

        private static void Close(Window window)
        {
            try { window.Close(); } catch { /* the window's own code may throw */ }
        }

        /// <summary>The thread's culture while a variant loads and renders; null = the machine's.</summary>
        private sealed class CultureScope : IDisposable
        {
            private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
            private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;

            public CultureScope(string? name)
            {
                if (string.IsNullOrEmpty(name)) return;
                var culture = CultureInfo.GetCultureInfo(name!);
                CultureInfo.CurrentUICulture = culture;
                CultureInfo.CurrentCulture = culture.IsNeutralCulture ? CultureInfo.CreateSpecificCulture(name!) : culture;
            }

            public void Dispose()
            {
                CultureInfo.CurrentCulture = _culture;
                CultureInfo.CurrentUICulture = _uiCulture;
            }
        }
    }
}
