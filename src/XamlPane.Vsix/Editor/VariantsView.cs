using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using XamlPane.Previewer;
using XamlPane.Previewer.Protocol;
using XamlPane.Previewer.Wire;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using PixelFormat = XamlPane.Previewer.Protocol.PixelFormat;

namespace XamlPane.Editor
{
    /// <summary>
    /// The document under several conditions at once: one section per theme / text size / language with the sizes side by
    /// side, and above them what the layout checks found, each problem once. Pure view: PreviewController requests the
    /// pictures and gets the clicks.
    /// </summary>
    internal sealed class VariantsView : DockPanel
    {
        /// <summary>Largest picture on a card (device-independent pixels). The height is what most sizes are limited by: a section is one even row.</summary>
        public const int PictureWidth = 400, PictureHeight = 300;

        private const double Dim = 0.65;
        private static readonly Brush WarningBrush = Frozen(Color.FromRgb(0xE8, 0x6A, 0x17));
        private static readonly Brush WarningFill = Frozen(Color.FromArgb(0x28, 0xE8, 0x6A, 0x17));
        private static readonly Brush HintBrush = Frozen(Color.FromRgb(0x4C, 0x9B, 0xE8));
        private static readonly Brush HintFill = Frozen(Color.FromArgb(0x28, 0x4C, 0x9B, 0xE8));

        /// <summary>A button that is only its content: the hover look is set by whoever uses it.</summary>
        private static readonly ControlTemplate FlatButton = (ControlTemplate)XamlReader.Parse(
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>" +
            "<Border Background='{TemplateBinding Background}' CornerRadius='4' Padding='{TemplateBinding Padding}'><ContentPresenter/></Border></ControlTemplate>");

        private readonly TextBlock _summary = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 8, 0) };
        private readonly Button _conditions;
        private readonly Popup _popup;
        private DateTime _popupClosed;
        private readonly StackPanel _findings = new StackPanel();
        private readonly ScrollViewer _findingsScroller;
        private readonly StackPanel _sections = new StackPanel { Margin = new Thickness(12, 0, 4, 12) };
        private readonly List<Card> _all = new List<Card>();
        private VariantSelection _selection = VariantSelection.Default;
        private IReadOnlyList<string> _cultures = Array.Empty<string>();

        public VariantsView()
        {
            this.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            var header = new WrapPanel { Margin = new Thickness(10, 6, 10, 6) };
            _conditions = new Button { Content = "Conditions ▾", Padding = new Thickness(8, 1, 8, 1), ToolTip = "Choose the themes, sizes, text size and languages to show" };
            _conditions.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
            _popup = new Popup { PlacementTarget = _conditions, Placement = PlacementMode.Bottom, VerticalOffset = 4, StaysOpen = false, AllowsTransparency = true };
            _popup.Closed += (_, __) => _popupClosed = DateTime.UtcNow;
            _conditions.Click += (_, __) =>
            {
                // The press of this click has just closed it.
                if (DateTime.UtcNow - _popupClosed < TimeSpan.FromMilliseconds(250)) return;
                _popup.Child = CreateConditions();
                _popup.IsOpen = true;
            };
            header.Children.Add(_conditions);
            header.Children.Add(_popup);
            header.Children.Add(_summary);
            SetDock(header, Dock.Top);
            Children.Add(header);

            _findingsScroller = Scroller(_findings);
            _findingsScroller.MaxHeight = 120;
            _findingsScroller.Margin = new Thickness(6, 0, 4, 6);
            SetDock(_findingsScroller, Dock.Top);
            Children.Add(_findingsScroller);
            Children.Add(Scroller(_sections));
        }

        /// <summary>The user chose other conditions.</summary>
        public event Action<VariantSelection>? SelectionChanged;

        /// <summary>A card was clicked: show this variant in the live preview.</summary>
        public event Action<PreviewVariant>? VariantOpened;

        /// <summary>A problem was clicked: go to its element (an offset in the text the variants were made from).</summary>
        public event Action<int>? IssueOpened;

        public VariantSelection Selection
        {
            get => _selection;
            set => _selection = value;
        }

        /// <summary>The languages the application has resources for.</summary>
        public void SetCultures(IReadOnlyList<string> cultures) => _cultures = cultures;

        /// <summary>New pictures are on their way; the old ones stay until they arrive.</summary>
        public void Begin(IReadOnlyList<PreviewVariant> variants)
        {
            if (!_all.Select(c => c.Variant.Name).SequenceEqual(variants.Select(v => v.Name)))
            {
                _sections.Children.Clear();
                _all.Clear();
                foreach (var section in variants.GroupBy(SectionName))
                {
                    var title = new TextBlock { Text = section.Key, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 8) };
                    _sections.Children.Add(title);
                    var row = new WrapPanel();
                    _sections.Children.Add(row);
                    foreach (var variant in section)
                    {
                        var card = new Card(variant);
                        card.Click += (_, __) => VariantOpened?.Invoke(card.Variant);
                        _all.Add(card);
                        row.Children.Add(card);
                    }
                }
            }
            foreach (var card in _all) card.Pending = true;
            UpdateSummary();
        }

        public void Show(VariantResult result)
        {
            if (result.Index >= _all.Count) return;
            _all[result.Index].Show(result, VisualTreeHelper.GetDpi(this).PixelsPerInchX);
            if (_all.All(c => !c.Pending)) ShowFindings();
            UpdateSummary();
        }

        /// <summary>The conditions without the size: "Light", "Light · text 150%".</summary>
        private static string SectionName(PreviewVariant variant)
        {
            var separator = variant.Name.IndexOf(" · ", StringComparison.Ordinal);
            return separator < 0 ? "Default theme" : variant.Name.Substring(separator + 3);
        }

        private static SolidColorBrush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static ScrollViewer Scroller(UIElement content)
        {
            var scroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content,
            };
            scroller.SetResourceReference(StyleProperty, VsResourceKeys.ScrollViewerStyleKey);
            return scroller;
        }

        private static (LayoutIssueKind, int?, string?) Key(VariantIssue issue) => (issue.Kind, issue.Offset, issue.Offset == null ? issue.Message : null);

        private static string Count(int count, string what) => $"{count} {what}{(count == 1 ? "" : "s")}";

        private void UpdateSummary()
        {
            var pending = _all.Count(c => c.Pending);
            if (pending > 0)
            {
                _summary.Text = $"Updating… {_all.Count - pending} of {_all.Count}";
                return;
            }
            var found = _all.SelectMany(c => c.Issues).GroupBy(Key).Select(g => LayoutChecks.IsWarning(g.Key.Item1)).ToList();
            int warnings = found.Count(w => w), hints = found.Count - warnings, failed = _all.Count(c => c.Failed);
            var parts = new List<string> { Count(_all.Count, "variant") };
            if (failed > 0) parts.Add($"{failed} not shown");
            if (warnings > 0) parts.Add(Count(warnings, "problem"));
            if (hints > 0) parts.Add(Count(hints, "hint"));
            if (parts.Count == 1) parts.Add("no problems");
            _summary.Text = string.Join("  ·  ", parts);
        }

        /// <summary>Every problem once, with the number of variants it occurs in. Pointing at one marks it in the pictures.</summary>
        private void ShowFindings()
        {
            _findings.Children.Clear();
            Highlight(null);
            foreach (var group in _all.SelectMany(c => c.Issues.Select(i => (Card: c, Issue: i))).GroupBy(p => Key(p.Issue))
                         .OrderByDescending(g => LayoutChecks.IsWarning(g.Key.Item1)).ThenBy(g => g.Key.Item2))
            {
                var key = group.Key;
                var names = group.Select(p => p.Card.Variant.Name).Distinct().ToList();
                var message = group.First().Issue.Message;
                var code = LayoutChecks.Code(key.Item1);

                var line = new DockPanel();
                var dot = new Ellipse
                {
                    Width = 8, Height = 8, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
                    Fill = LayoutChecks.IsWarning(key.Item1) ? WarningBrush : HintBrush,
                };
                var where = new TextBlock
                {
                    Text = names.Count == _all.Count ? "all variants" : names.Count == 1 ? names[0] : $"{names.Count} of {_all.Count}",
                    Opacity = Dim, Margin = new Thickness(12, 0, 0, 0),
                };
                SetDock(where, Dock.Right);
                line.Children.Add(dot);
                line.Children.Add(where);
                line.Children.Add(new TextBlock { Text = message, TextTrimming = TextTrimming.CharacterEllipsis });

                var row = new Button
                {
                    Template = FlatButton, Background = Brushes.Transparent, Padding = new Thickness(6, 3, 6, 3), Content = line, Cursor = Cursors.Hand,
                    ToolTip = $"{code}: {message}\n{string.Join("\n", names)}",
                };
                row.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
                AutomationProperties.SetName(row, $"{code}: {message}");
                void Point(bool on)
                {
                    if (on) row.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.CommandBarMouseOverBackgroundBeginBrushKey);
                    else row.Background = Brushes.Transparent;
                    Highlight(on ? key : ((LayoutIssueKind, int?, string?)?)null);
                }
                row.MouseEnter += (_, __) => Point(true);
                row.MouseLeave += (_, __) => Point(false);
                row.GotKeyboardFocus += (_, __) => Point(true);
                row.LostKeyboardFocus += (_, __) => Point(false);
                if (key.Item2 is int offset) row.Click += (_, __) => IssueOpened?.Invoke(offset);
                _findings.Children.Add(row);
            }
            _findingsScroller.Visibility = _findings.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Highlight((LayoutIssueKind, int?, string?)? key)
        {
            foreach (var card in _all) card.Highlight(key);
        }

        private UIElement CreateConditions()
        {
            var columns = new StackPanel { Orientation = Orientation.Horizontal };
            StackPanel Group(string title)
            {
                var group = new StackPanel { Margin = new Thickness(0, 0, 24, 0) };
                group.Children.Add(new TextBlock { Text = title, Opacity = Dim, Margin = new Thickness(0, 0, 0, 4) });
                columns.Children.Add(group);
                return group;
            }
            void Check(Panel group, string text, bool on, Action<bool> set)
            {
                var box = new CheckBox { Content = text, IsChecked = on, Margin = new Thickness(0, 3, 0, 3) };
                box.SetResourceReference(StyleProperty, VsResourceKeys.CheckBoxStyleKey);
                // (Not Click: assistive technology toggles without one.)
                void Changed(object sender, RoutedEventArgs e)
                {
                    set(box.IsChecked == true);
                    SelectionChanged?.Invoke(_selection);
                }
                box.Checked += Changed;
                box.Unchecked += Changed;
                group.Children.Add(box);
            }
            void CheckIn<T>(Panel group, ICollection<T> list, T value, string text) => Check(group, text, list.Contains(value), on =>
            {
                list.Remove(value);
                if (on) list.Add(value);
            });

            var themes = Group("Theme");
            CheckIn(themes, _selection.Themes, PreviewerTheme.Light, "Light");
            CheckIn(themes, _selection.Themes, PreviewerTheme.Dark, "Dark");
            var sizes = Group("Size");
            foreach (var f in FormFactor.All) CheckIn(sizes, _selection.Sizes, f.Name, f.Size == null ? f.Name : $"{f.Name} ({f.Size})");
            Check(Group("Text"), $"Large ({VariantSelection.LargeTextScale * 100:0}%)", _selection.LargeText, on => _selection.LargeText = on);
            var cultures = _cultures.Union(_selection.Cultures, StringComparer.OrdinalIgnoreCase).ToList();
            if (cultures.Count > 0)
            {
                var languages = Group("Language");
                foreach (var culture in cultures) CheckIn(languages, _selection.Cultures, culture, culture);
            }

            var border = new Border { Child = columns, Padding = new Thickness(14, 10, 0, 10), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
            border.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            border.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
            border.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            return border;
        }

        /// <summary>One size: the picture with the problems marked, and below it the name, the size and the number of problems.</summary>
        private sealed class Card : Button
        {
            private readonly Grid _picture = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
            private readonly Image _image = new Image { Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            private readonly Canvas _marks = new Canvas { IsHitTestVisible = false };
            private readonly TextBlock _error = new TextBlock { TextWrapping = TextWrapping.Wrap, Width = 220, Margin = new Thickness(12), Visibility = Visibility.Collapsed };
            private readonly Border _outline = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), IsHitTestVisible = false };
            private readonly TextBlock _size = new TextBlock { Opacity = Dim, Margin = new Thickness(6, 0, 0, 0) };
            private readonly TextBlock _count = new TextBlock { Foreground = Brushes.White, FontSize = 10, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
            private readonly Border _badge;
            private (LayoutIssueKind, int?, string?)? _highlighted;

            public Card(PreviewVariant variant)
            {
                Variant = variant;
                Template = FlatButton;
                Background = Brushes.Transparent;
                Margin = new Thickness(0, 0, 20, 14);
                VerticalAlignment = VerticalAlignment.Top;
                Cursor = Cursors.Hand;
                ToolTip = "Show this variant in the live preview";
                this.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
                AutomationProperties.SetName(this, variant.Name);

                _badge = new Border
                {
                    Child = _count, Background = WarningBrush, CornerRadius = new CornerRadius(7), MinWidth = 14, Height = 14, Padding = new Thickness(4, 0, 4, 0),
                    Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
                };
                _picture.Children.Add(_image);
                _picture.Children.Add(_error);
                _picture.Children.Add(_marks);
                _picture.Children.Add(_outline);
                SetOutline(false);
                var caption = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(1, 6, 0, 0) };
                caption.Children.Add(new TextBlock { Text = variant.FormFactor.Name });
                caption.Children.Add(_size);
                caption.Children.Add(_badge);
                var panel = new StackPanel();
                panel.Children.Add(_picture);
                panel.Children.Add(caption);
                Content = panel;

                // Pointed at: also the hints are marked.
                MouseEnter += (_, __) => SetOutline(true);
                MouseLeave += (_, __) => SetOutline(false);
            }

            public PreviewVariant Variant { get; }
            public IReadOnlyList<VariantIssue> Issues { get; private set; } = Array.Empty<VariantIssue>();
            public bool Failed { get; private set; }
            public bool Pending { get; set; }

            private void SetOutline(bool hover)
            {
                _outline.SetResourceReference(Border.BorderBrushProperty, hover ? EnvironmentColors.SystemHighlightBrushKey : EnvironmentColors.ToolWindowBorderBrushKey);
                UpdateMarks();
            }

            public void Highlight((LayoutIssueKind, int?, string?)? key)
            {
                _highlighted = key;
                UpdateMarks();
            }

            private void UpdateMarks()
            {
                foreach (FrameworkElement mark in _marks.Children)
                {
                    var issue = (VariantIssue)mark.Tag;
                    var shown = _highlighted is { } key ? Key(issue).Equals(key) : LayoutChecks.IsWarning(issue.Kind) || IsMouseOver;
                    mark.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
                }
            }

            public void Show(VariantResult result, double dpi)
            {
                Pending = false;
                Issues = result.Issues;
                Failed = result.Error != null || result.Frame == null;
                _marks.Children.Clear();
                var warnings = result.Issues.Count(i => LayoutChecks.IsWarning(i.Kind));
                _badge.Visibility = warnings > 0 ? Visibility.Visible : Visibility.Collapsed;
                _count.Text = warnings.ToString();
                _error.Visibility = Failed ? Visibility.Visible : Visibility.Collapsed;
                _image.Visibility = Failed ? Visibility.Collapsed : Visibility.Visible;
                _size.Text = Failed ? "" : $"{result.Width:0}×{result.Height:0}";
                if (Failed)
                {
                    _error.Text = result.Error ?? "No picture.";
                    return;
                }

                var frame = result.Frame!;
                var data = frame.Format == PixelFormat.Rgba8888 ? Swap(frame) : frame.Data;
                var bitmap = BitmapSource.Create(frame.Width, frame.Height, dpi, dpi, PixelFormats.Pbgra32, null, data, frame.Stride);
                bitmap.Freeze();
                double width = bitmap.Width, height = bitmap.Height;
                _image.Source = bitmap;
                _image.Clip = new RectangleGeometry(new Rect(0, 0, width, height), 6, 6);

                var scale = frame.DpiX / dpi; // logical pixel of the view -> device-independent pixel here
                foreach (var issue in result.Issues)
                {
                    // A little around the element, so that the frame does not cover it; what sticks out is marked at the edge.
                    double left = Math.Max(1, Math.Min(width - 7, issue.X * scale - 2)), top = Math.Max(1, Math.Min(height - 7, issue.Y * scale - 2));
                    var warning = LayoutChecks.IsWarning(issue.Kind);
                    var mark = new Rectangle
                    {
                        Tag = issue, Stroke = warning ? WarningBrush : HintBrush, Fill = warning ? WarningFill : HintFill, StrokeThickness = 1, RadiusX = 2, RadiusY = 2,
                        Width = Math.Max(6, Math.Min(width - 1, (issue.X + issue.Width) * scale + 2) - left),
                        Height = Math.Max(6, Math.Min(height - 1, (issue.Y + issue.Height) * scale + 2) - top),
                    };
                    Canvas.SetLeft(mark, left);
                    Canvas.SetTop(mark, top);
                    _marks.Children.Add(mark);
                }
                UpdateMarks();
            }

            private static byte[] Swap(FrameMessage frame)
            {
                var data = (byte[])frame.Data.Clone();
                for (var i = 0; i + 3 < data.Length; i += 4) (data[i], data[i + 2]) = (data[i + 2], data[i]);
                return data;
            }
        }
    }
}
