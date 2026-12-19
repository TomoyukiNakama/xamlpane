using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using XamlPane.Previewer.Wire;

namespace XamlPane.PreviewHost
{
    internal sealed class LayoutIssue
    {
        public LayoutIssueKind Kind;

        /// <summary>The element's start tag in the sent XAML; line 0: the root element, -1: not known.</summary>
        public int Line = -1, Column;

        /// <summary>Where it is in the view (logical coordinates).</summary>
        public Rect Bounds;

        public string Message = "";
    }

    /// <summary>
    /// Looks for what is visibly wrong in a rendered view: cut-off text, elements over the edge, texts over each other,
    /// low contrast, tiny touch targets. It works on the arranged visual tree and the rendered pixels, so it sees what
    /// no check of the XAML can. When in doubt it stays silent: overlays, scrolled content, trimmed text (TextTrimming)
    /// and things moved away with a transform are normal. The window is of no use afterwards (texts are measured again).
    /// </summary>
    internal static class LayoutAnalyzer
    {
        private const double Tolerance = 1.5;
        private const double MinTarget = 24; // WCAG 2.2, 2.5.8 (AA)
        private const int MaxTexts = 600;
        private const int MaxIssues = 100;

        /// <summary>The area an element may cover: unlimited on an axis it can be scrolled on.</summary>
        private struct Limits
        {
            public double Left, Top, Right, Bottom;

            public static Limits Of(Rect r) => new Limits { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };

            public Limits And(Rect r, bool horizontal, bool vertical) => new Limits
            {
                Left = horizontal ? Math.Max(Left, r.Left) : Left,
                Right = horizontal ? Math.Min(Right, r.Right) : Right,
                Top = vertical ? Math.Max(Top, r.Top) : Top,
                Bottom = vertical ? Math.Min(Bottom, r.Bottom) : Bottom,
            };

            public Limits Free(bool horizontal, bool vertical) => new Limits
            {
                Left = horizontal ? double.NegativeInfinity : Left,
                Right = horizontal ? double.PositiveInfinity : Right,
                Top = vertical ? double.NegativeInfinity : Top,
                Bottom = vertical ? double.PositiveInfinity : Bottom,
            };

            /// <summary>How far <paramref name="r"/> reaches over one edge.</summary>
            public double Over(string side, Rect r)
            {
                switch (side)
                {
                    case "right": return r.Right - Right;
                    case "bottom": return r.Bottom - Bottom;
                    case "left": return Left - r.Left;
                    default: return Top - r.Top;
                }
            }

            /// <summary>The edge <paramref name="r"/> reaches over most; null when it fits.</summary>
            public string? CrossedSide(Rect r)
            {
                string? worst = null;
                var by = Tolerance;
                foreach (var side in Sides)
                {
                    var over = Over(side, r);
                    if (over <= by) continue;
                    worst = side;
                    by = over;
                }
                return worst;
            }

            private static readonly string[] Sides = { "right", "bottom", "left", "top" };
        }

        private sealed class Item
        {
            public Control Control = null!;
            public Rect Rect;        // the text itself, or the control's bounds
            public Rect Own;         // the control's bounds
            public Limits Limits;
            public Rect Painted;     // the part of the view it can be painted in
            public double Opacity;
            public int Order;        // painting order
            public bool Transformed; // it or an ancestor has a render transform
        }

        private sealed class Scan
        {
            public Window Window = null!;
            public readonly List<Item> Texts = new List<Item>();
            public readonly List<Item> Controls = new List<Item>();
            public readonly List<(Rect Rect, int Order)> Opaque = new List<(Rect, int)>();
            public int Order;
        }

        public static List<LayoutIssue> Run(Window window, object root, RenderedFrame frame, bool touch)
        {
            var scan = new Scan { Window = window };
            var view = new Rect(window.ClientSize);
            Collect(scan, window, Limits.Of(view), view, 1, false);
            var source = new Source(root);
            var issues = new List<LayoutIssue>();

            // What an opaque surface painted later covers completely is not visible: no problem of the view.
            scan.Texts.RemoveAll(t => scan.Opaque.Any(o => o.Order > t.Order && Contains(o.Rect, t.Rect)));

            CheckContrast(scan, frame, source, issues);
            CheckOverlap(scan, source, issues);
            CheckOutside(scan, source, issues);
            if (touch) CheckTargets(scan, source, issues);
            CheckTextCut(scan, source, issues); // last: it measures the texts again
            return Merge(issues);
        }

        private static void Collect(Scan scan, Visual visual, Limits limits, Rect painted, double opacity, bool transformed)
        {
            if (!visual.IsVisible || scan.Order > 50000) return;
            opacity *= visual.Opacity;
            if (opacity < 0.05) return;
            transformed |= visual.RenderTransform != null && !visual.RenderTransform.Value.IsIdentity;
            var order = scan.Order++;
            if (!(BoundsOf(visual, new Rect(visual.Bounds.Size), scan.Window) is Rect bounds)) return;

            void Add(List<Item> list, Rect rect) => list.Add(new Item
            {
                Control = (Control)visual, Rect = rect, Own = bounds, Limits = limits, Painted = painted, Opacity = opacity, Order = order,
                Transformed = transformed,
            });

            if (visual is TextBlock text)
            {
                if (scan.Texts.Count < MaxTexts && TextRect(text) is Rect local && BoundsOf(visual, local, scan.Window) is Rect rect) Add(scan.Texts, rect);
            }
            else if ((IsTarget(visual) || visual is Image) && bounds.Width > 0 && bounds.Height > 0)
            {
                Add(scan.Controls, bounds);
            }
            if (opacity > 0.99 && !transformed && IsOpaque(visual)) scan.Opaque.Add((bounds.Intersect(painted), order));

            if (visual is ScrollContentPresenter scroller)
            {
                // What is scrolled out of sight can be scrolled to; an axis that does not scroll cuts off.
                bool h = scroller.CanHorizontallyScroll, v = scroller.CanVerticallyScroll;
                limits = limits.And(bounds, !h, !v).Free(h, v);
                painted = painted.Intersect(bounds);
            }
            else if (visual.ClipToBounds)
            {
                limits = limits.And(bounds, true, true);
                painted = painted.Intersect(bounds);
            }
            foreach (var (child, _) in visual.GetVisualChildren().Select((c, i) => (c, i)).OrderBy(t => t.c.ZIndex).ThenBy(t => t.i).ToList())
                Collect(scan, child, limits, painted, opacity, transformed);
        }

        private static Rect? BoundsOf(Visual visual, Rect local, Window window) =>
            visual.TransformToVisual(window) is Matrix m ? local.TransformToAABB(m) : (Rect?)null;

        /// <summary>Something to tap. Parts of a template (the arrows of a scroll bar...) belong to their control.</summary>
        private static bool IsTarget(Visual v) =>
            (v is Button || v is TextBox || v is ComboBox || v is Slider) && ((Control)v).TemplatedParent == null && ((Control)v).IsEffectivelyEnabled;

        private static bool IsOpaque(Visual v)
        {
            IBrush? brush = null;
            switch (v)
            {
                case Image _: return true;
                case Border b: brush = b.Background; break;
                case Panel p: brush = p.Background; break;
                case ContentPresenter c: brush = c.Background; break;
                case Rectangle r: brush = r.Fill; break;
            }
            return brush is ISolidColorBrush solid && solid.Color.A == 255 && solid.Opacity > 0.99;
        }

        /// <summary>Where the lines of a text are, in the TextBlock's coordinates; null if there is nothing to see.</summary>
        private static Rect? TextRect(TextBlock text)
        {
            if (Snippet(text).Length == 0) return null;
            double left = double.MaxValue, right = 0, height = 0;
            foreach (var line in text.TextLayout.TextLines)
            {
                left = Math.Min(left, line.Start);
                right = Math.Max(right, line.Start + line.Width);
                height += line.Height;
            }
            if (right <= left || height <= 0) return null;
            return new Rect(text.Padding.Left + left, text.Padding.Top, right - left, height);
        }

        // ------------------------------------------------------------------ checks

        private static void CheckTextCut(Scan scan, Source source, List<LayoutIssue> issues)
        {
            foreach (var item in scan.Texts)
            {
                var text = (TextBlock)item.Control;
                if (text.TextTrimming != TextTrimming.None) continue; // cut off on purpose, with an ellipsis
                var size = text.Bounds.Size;
                if (size.Width <= 0 || size.Height <= 0) continue;
                var wraps = text.TextWrapping != TextWrapping.NoWrap;
                // Its own size limits would only be reported back: measure without them.
                text.SetCurrentValue(Layoutable.WidthProperty, double.NaN);
                text.SetCurrentValue(Layoutable.HeightProperty, double.NaN);
                text.SetCurrentValue(Layoutable.MaxWidthProperty, double.PositiveInfinity);
                text.SetCurrentValue(Layoutable.MaxHeightProperty, double.PositiveInfinity);
                var margin = text.Margin;
                text.InvalidateMeasure();
                text.Measure(new Size(wraps ? size.Width + margin.Left + margin.Right : double.PositiveInfinity, double.PositiveInfinity));
                var needed = text.DesiredSize.Deflate(margin);
                var lineRoom = Math.Max(Tolerance, text.FontSize * 0.2); // a line is higher than its glyphs
                string what;
                if (!wraps && needed.Width > size.Width + Tolerance) what = $"needs a width of {Number(needed.Width)}, has {Number(size.Width)}";
                else if (needed.Height > size.Height + lineRoom) what = $"needs a height of {Number(needed.Height)}, has {Number(size.Height)}";
                else continue;
                issues.Add(source.Issue(LayoutIssueKind.TextCut, text, item.Own, $"The text \"{Snippet(text)}\" is cut off: it {what}."));
            }
        }

        private sealed class OutsideGroup
        {
            public Visual First = null!;
            public Rect Bounds;
            public string Side = "";
            public double By;
            public readonly HashSet<Visual> All = new HashSet<Visual>();
        }

        private static void CheckOutside(Scan scan, Source source, List<LayoutIssue> issues)
        {
            var groups = new Dictionary<(Visual?, string), OutsideGroup>();
            foreach (var item in scan.Texts.Concat(scan.Controls).OrderBy(i => i.Order))
            {
                // A text that is cut off by its own TextBlock is the other check's business.
                var rect = item.Rect.Intersect(item.Own);
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                var side = item.Limits.CrossedSide(rect);
                if (side == null) continue;
                // Moved by a transform, or completely out of sight to the left or top: waiting to slide in.
                if (item.Transformed || rect.Right <= item.Limits.Left || rect.Bottom <= item.Limits.Top) continue;

                // The cause is the outermost element that reaches over this edge, not everything inside it.
                Visual cause = item.Control;
                var bounds = rect;
                for (var v = item.Control.GetVisualParent(); v != null && !(v is Window); v = v.GetVisualParent())
                {
                    if (!(BoundsOf(v, new Rect(v.Bounds.Size), scan.Window) is Rect b) || item.Limits.Over(side, b) <= Tolerance) break;
                    cause = v;
                    bounds = b;
                }
                var key = (cause.GetVisualParent(), side);
                if (!groups.TryGetValue(key, out var group)) groups[key] = group = new OutsideGroup { First = cause, Bounds = bounds, Side = side };
                group.By = Math.Max(group.By, item.Limits.Over(side, bounds));
                group.All.Add(cause);
            }
            foreach (var group in groups.Values)
            {
                var name = Describe(group.First);
                var subject = group.All.Count == 1 ? $"{name} does" : $"{name} and {group.All.Count - 1} more after it do";
                issues.Add(source.Issue(LayoutIssueKind.Outside, group.First, group.Bounds,
                    $"{subject} not fit: {Number(group.By)} cut off at the {group.Side}, and it cannot be scrolled there."));
            }
        }

        private static void CheckOverlap(Scan scan, Source source, List<LayoutIssue> issues)
        {
            var texts = scan.Texts.Where(t => !t.Transformed && t.Opacity > 0.3)
                .Select(t => (Item: t, Rect: t.Rect.Intersect(t.Painted).Intersect(t.Own)))
                .Where(t => t.Rect.Width > 0 && t.Rect.Height > 0).ToList();
            for (var j = 1; j < texts.Count; j++)
            {
                for (var i = 0; i < j; i++)
                {
                    var both = texts[i].Rect.Intersect(texts[j].Rect);
                    if (both.Width < 3 || both.Height < 4) continue;
                    if (Area(both) < Math.Min(Area(texts[i].Rect), Area(texts[j].Rect)) * 0.15) continue;
                    Control lower = texts[i].Item.Control, upper = texts[j].Item.Control;
                    if (upper.GetVisualAncestors().Contains(lower)) continue;
                    string a = Snippet((TextBlock)lower), b = Snippet((TextBlock)upper);
                    if (a == b) continue; // the same text twice: a shadow or an outline
                    // Something opaque between the two: the lower one is simply covered there.
                    if (scan.Opaque.Any(o => o.Order > texts[i].Item.Order && o.Order < texts[j].Item.Order && Contains(o.Rect, both))) continue;
                    issues.Add(source.Issue(LayoutIssueKind.Overlap, upper, texts[j].Rect, $"The text \"{b}\" is drawn over the text \"{a}\"."));
                    break;
                }
            }
        }

        private static void CheckTargets(Scan scan, Source source, List<LayoutIssue> issues)
        {
            foreach (var item in scan.Controls)
            {
                if (item.Control is Image || item.Transformed) continue;
                var size = item.Rect.Size;
                if (size.Width >= MinTarget - 0.5 && size.Height >= MinTarget - 0.5) continue;
                issues.Add(source.Issue(LayoutIssueKind.SmallTarget, item.Control, item.Rect,
                    $"{Describe(item.Control)} is small to tap: {Number(size.Width)}×{Number(size.Height)}, at least {Number(MinTarget)}×{Number(MinTarget)} is recommended."));
            }
        }

        private static void CheckContrast(Scan scan, RenderedFrame frame, Source source, List<LayoutIssue> issues)
        {
            foreach (var item in scan.Texts)
            {
                var text = (TextBlock)item.Control;
                if (!text.IsEffectivelyEnabled || !(text.Foreground is ISolidColorBrush brush)) continue;
                var visible = item.Rect.Intersect(item.Own).Intersect(item.Painted);
                if (visible.Width < 4 || visible.Height < 4) continue;
                if (!(Behind(frame, visible) is (double, double, double) back)) continue;
                var alpha = brush.Color.A / 255.0 * brush.Opacity * item.Opacity;
                if (alpha < 0.05) continue;
                double r = brush.Color.R * alpha + back.Item1 * (1 - alpha);
                double g = brush.Color.G * alpha + back.Item2 * (1 - alpha);
                double b = brush.Color.B * alpha + back.Item3 * (1 - alpha);
                double l1 = Luminance(r, g, b), l2 = Luminance(back.Item1, back.Item2, back.Item3);
                var ratio = (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
                // WCAG 2, 1.4.3 (AA): large text and symbols need less.
                var large = text.FontSize >= 24 || (text.FontSize >= 18.66 && (int)text.FontWeight >= 700) || IsSymbol(Snippet(text));
                var needed = large ? 3 : 4.5;
                if (ratio >= needed - 0.05) continue;
                issues.Add(source.Issue(LayoutIssueKind.Contrast, text, visible,
                    $"The text \"{Snippet(text)}\" has a contrast of {ratio.ToString("0.0", CultureInfo.InvariantCulture)}:1 " +
                    $"({Hex(r, g, b)} on {Hex(back.Item1, back.Item2, back.Item3)}), at least {needed.ToString("0.#", CultureInfo.InvariantCulture)}:1 is recommended."));
            }
        }

        /// <summary>The colour behind a text: the most frequent one in its rectangle; null for pictures and gradients.</summary>
        private static (double R, double G, double B)? Behind(RenderedFrame frame, Rect rect)
        {
            int x0 = Math.Max(0, (int)(rect.Left * frame.Scaling)), x1 = Math.Min(frame.Width, (int)Math.Ceiling(rect.Right * frame.Scaling));
            int y0 = Math.Max(0, (int)(rect.Top * frame.Scaling)), y1 = Math.Min(frame.Height, (int)Math.Ceiling(rect.Bottom * frame.Scaling));
            var buckets = new Dictionary<int, (int Count, long R, long G, long B)>();
            var total = 0;
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var i = y * frame.Stride + x * 4;
                    if (frame.Pixels[i + 3] != 255) return null; // nothing opaque behind it: not known
                    int r = frame.Pixels[i + (frame.Format == 1 ? 0 : 2)], g = frame.Pixels[i + 1], b = frame.Pixels[i + (frame.Format == 1 ? 2 : 0)];
                    var key = (r >> 3) << 10 | (g >> 3) << 5 | (b >> 3);
                    buckets.TryGetValue(key, out var n);
                    buckets[key] = (n.Count + 1, n.R + r, n.G + g, n.B + b);
                    total++;
                }
            }
            if (total == 0) return null;
            var most = buckets.Values.OrderByDescending(v => v.Count).First();
            if (most.Count < total * 0.4) return null;
            return ((double)most.R / most.Count, (double)most.G / most.Count, (double)most.B / most.Count);
        }

        private static double Luminance(double r, double g, double b)
        {
            static double Linear(double c)
            {
                c /= 255;
                return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
        }

        // ------------------------------------------------------------------ helpers

        /// <summary>An item template repeats its elements: the same problem of the same element is reported once.</summary>
        private static List<LayoutIssue> Merge(List<LayoutIssue> issues) =>
            issues.GroupBy(i => (i.Kind, i.Line, i.Column, Text: i.Line < 0 ? i.Message : ""))
                .Select(g =>
                {
                    var first = g.First();
                    if (g.Count() > 1) first.Message += $" (and {g.Count() - 1} more like it)";
                    return first;
                }).Take(MaxIssues).ToList();

        private static double Area(Rect r) => r.Width * r.Height;

        private static bool Contains(Rect outer, Rect inner) =>
            inner.Left >= outer.Left - 1 && inner.Top >= outer.Top - 1 && inner.Right <= outer.Right + 1 && inner.Bottom <= outer.Bottom + 1;

        private static string Number(double value) => Math.Round(value).ToString(CultureInfo.InvariantCulture);

        private static string Hex(double r, double g, double b) => $"#{(int)Math.Round(r):X2}{(int)Math.Round(g):X2}{(int)Math.Round(b):X2}";

        private static string Describe(Visual v)
        {
            var type = v.GetType().Name;
            var name = (v as Control)?.Name;
            if (!string.IsNullOrEmpty(name) && !name!.StartsWith("PART_", StringComparison.Ordinal)) return $"{type} '{name}'";
            var text = v as TextBlock;
            if (text == null && v is ContentControl && !(v is UserControl))
                text = v.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => Snippet(t).Length > 0);
            return text == null ? type : $"{type} \"{Snippet(text)}\"";
        }

        private static string Snippet(TextBlock text)
        {
            var s = text.Text;
            if (string.IsNullOrEmpty(s) && text.Inlines != null) s = string.Concat(text.Inlines.OfType<Run>().Select(r => r.Text));
            s = (s ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            return s.Length <= 30 ? s : s.Substring(0, 29) + "…";
        }

        /// <summary>Only characters of a private use area: an icon font.</summary>
        private static bool IsSymbol(string text) => text.Length > 0 && text.All(c => (c >= '\uE000' && c <= '\uF8FF') || char.IsSurrogate(c));

        /// <summary>From a visual to the element of this document it belongs to.</summary>
        private sealed class Source
        {
            private readonly object _root;
            private readonly string? _document;

            public Source(object root)
            {
                _root = root;
                _document = SourceInfo.Supported ? SourceInfo.Get(root)?.Uri ?? HitTester.FirstSourceUri(root as Visual) : null;
            }

            public LayoutIssue Issue(LayoutIssueKind kind, Visual visual, Rect bounds, string message)
            {
                var issue = new LayoutIssue { Kind = kind, Bounds = bounds, Message = message };
                if (!SourceInfo.Supported) return issue;
                for (Visual? v = visual; v != null; v = v.GetVisualParent())
                {
                    if (ReferenceEquals(v, _root))
                    {
                        issue.Line = 0;
                        break;
                    }
                    var info = SourceInfo.Get(v);
                    if (info == null || info.Value.Line <= 0 || !Equals(info.Value.Uri, _document)) continue;
                    issue.Line = info.Value.Line;
                    issue.Column = info.Value.Column;
                    break;
                }
                return issue;
            }
        }
    }
}
