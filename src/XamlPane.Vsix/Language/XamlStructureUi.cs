using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using XamlPane.Editor;
using XamlPane.LanguageService;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;

namespace XamlPane.Language
{
    /// <summary>The Avalonia XAML editor that last had the focus: what the outline and the toolbox work on.</summary>
    internal static class XamlActiveView
    {
        public static IWpfTextView? View { get; private set; }
        public static XamlDocumentLanguage? Language { get; private set; }

        public static event EventHandler? Changed;

        public static void Track(IWpfTextView view, XamlDocumentLanguage language)
        {
            void Activate()
            {
                if (ReferenceEquals(View, view)) return;
                View = view;
                Language = language;
                Changed?.Invoke(null, EventArgs.Empty);
            }
            view.GotAggregateFocus += (_, __) => Activate();
            view.Closed += (_, __) =>
            {
                if (!ReferenceEquals(View, view)) return;
                View = null;
                Language = null;
                Changed?.Invoke(null, EventArgs.Empty);
            };
            if (View == null || view.HasAggregateFocus) Activate();
        }

        /// <summary>Puts the caret at <paramref name="offset"/> of the active view.</summary>
        public static void GoTo(int offset, bool focus)
        {
            var view = View;
            if (view == null || view.IsClosed) return;
            var snapshot = view.TextSnapshot;
            var point = new SnapshotPoint(snapshot, Math.Max(0, Math.Min(offset, snapshot.Length)));
            view.Selection.Clear();
            view.Caret.MoveTo(point);
            view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point, 0), EnsureSpanVisibleOptions.MinimumScroll);
            if (focus) view.VisualElement.Focus();
        }
    }

    internal static class StructureUi
    {
        public static TextBlock Label(OutlineNode node)
        {
            var text = new TextBlock();
            text.Inlines.Add(new Run(node.Name) { FontStyle = node.IsPropertyElement ? FontStyles.Italic : FontStyles.Normal });
            if (node.Detail.Length > 0) text.Inlines.Add(new Run("  " + node.Detail) { Foreground = Brushes.Gray });
            return text;
        }

        public static void Theme(Control control)
        {
            control.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            control.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            control.BorderThickness = new Thickness(0);
        }
    }

    // ---------------------------------------------------------------------- document outline

    [Guid("6c7d1f0a-3b52-4a0e-9d41-7e2a5b8c9d10")]
    public sealed class XamlPaneOutlineToolWindow : ToolWindowPane
    {
        public XamlPaneOutlineToolWindow() : base(null)
        {
            Caption = "XamlPane Outline";
            Content = new OutlineControl();
        }
    }

    /// <summary>The element tree of the active XAML document. Click to go to an element; it follows the caret.</summary>
    internal sealed class OutlineControl : DockPanel
    {
        private readonly TreeView _tree = new TreeView();
        private readonly TextBlock _empty = new TextBlock { Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
        private readonly DispatcherTimer _refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        private readonly DispatcherTimer _follow = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        private readonly List<(OutlineNode Node, TreeViewItem Item)> _items = new List<(OutlineNode, TreeViewItem)>();
        private IWpfTextView? _view;
        private bool _selecting;

        public OutlineControl()
        {
            this.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            StructureUi.Theme(_tree);
            _empty.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            SetDock(_empty, Dock.Top);
            Children.Add(_empty);
            Children.Add(_tree);

            _refresh.Tick += (_, __) => { _refresh.Stop(); Rebuild(); };
            _follow.Tick += (_, __) => { _follow.Stop(); FollowCaret(); };
            XamlActiveView.Changed += (_, __) => Attach();
            Loaded += (_, __) => Attach();
        }

        private void Attach()
        {
            if (_view != null)
            {
                _view.TextBuffer.Changed -= OnTextChanged;
                _view.Caret.PositionChanged -= OnCaretMoved;
            }
            _view = XamlActiveView.View;
            if (_view != null)
            {
                _view.TextBuffer.Changed += OnTextChanged;
                _view.Caret.PositionChanged += OnCaretMoved;
            }
            Rebuild();
        }

        private void OnTextChanged(object sender, TextContentChangedEventArgs e)
        {
            _refresh.Stop();
            _refresh.Start();
        }

        private void OnCaretMoved(object sender, CaretPositionChangedEventArgs e)
        {
            _follow.Stop();
            _follow.Start();
        }

        private void Rebuild()
        {
            _items.Clear();
            _tree.Items.Clear();
            var view = _view;
            var root = view == null || view.IsClosed ? null : XamlLanguageService.GetOutline(view.TextSnapshot.GetText());
            _empty.Text = view == null ? "Open an .axaml file to see its elements." : root == null ? "The document has no elements yet." : "";
            _empty.Visibility = root == null ? Visibility.Visible : Visibility.Collapsed;
            if (root == null) return;
            _tree.Items.Add(Create(root));
            FollowCaret();
        }

        private TreeViewItem Create(OutlineNode node)
        {
            var item = new TreeViewItem { Header = StructureUi.Label(node), IsExpanded = true, Tag = node };
            item.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            item.PreviewMouseLeftButtonUp += (sender, e) =>
            {
                // Only the item that was actually clicked, not its ancestors (the event tunnels through them).
                if (!ReferenceEquals(FindItem(e.OriginalSource as DependencyObject), item)) return;
                XamlActiveView.GoTo(node.NameStart, focus: e.ClickCount > 1);
            };
            item.MouseDoubleClick += (sender, e) =>
            {
                if (!ReferenceEquals(FindItem(e.OriginalSource as DependencyObject), item)) return;
                XamlActiveView.GoTo(node.NameStart, focus: true);
                e.Handled = true;
            };
            _items.Add((node, item));
            foreach (var child in node.Children) item.Items.Add(Create(child));
            return item;
        }

        private static TreeViewItem? FindItem(DependencyObject? source)
        {
            while (source != null && !(source is TreeViewItem))
                source = source is Visual || source is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
            return source as TreeViewItem;
        }

        /// <summary>Selects the innermost element the caret is in.</summary>
        private void FollowCaret()
        {
            var view = _view;
            if (view == null || view.IsClosed || _selecting || _tree.IsKeyboardFocusWithin) return;
            var offset = view.Caret.Position.BufferPosition.Position;
            TreeViewItem? best = null;
            foreach (var (node, item) in _items)
            {
                if (node.Start <= offset && offset <= node.End) best = item; // document order: later = deeper
            }
            if (best == null || best.IsSelected) return;
            _selecting = true;
            try
            {
                best.IsSelected = true;
                best.BringIntoView();
            }
            finally
            {
                _selecting = false;
            }
        }
    }

    // ---------------------------------------------------------------------- toolbox

    [Guid("7d8e2a1b-4c63-4b1f-8e52-8f3b6c9d0e21")]
    public sealed class XamlPaneToolboxToolWindow : ToolWindowPane
    {
        public XamlPaneToolboxToolWindow() : base(null)
        {
            Caption = "XamlPane Toolbox";
            Content = new ToolboxControl();
        }
    }

    /// <summary>Every control the project can use. Double-click inserts it at the caret; it can also be dragged into the markup.</summary>
    internal sealed class ToolboxControl : DockPanel
    {
        private readonly TextBox _filter = new TextBox { Margin = new Thickness(4), ToolTip = "Filter controls" };
        private readonly ListBox _list = new ListBox();
        private readonly TextBlock _empty = new TextBlock { Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
        private List<ToolboxItem> _items = new List<ToolboxItem>();
        private XamlLanguageService? _service;
        private Point _dragStart;
        private ToolboxItem? _dragItem;

        public ToolboxControl()
        {
            this.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            StructureUi.Theme(_list);
            _filter.SetResourceReference(StyleProperty, VsResourceKeys.TextBoxStyleKey);
            _empty.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            SetDock(_filter, Dock.Top);
            SetDock(_empty, Dock.Top);
            Children.Add(_filter);
            Children.Add(_empty);
            Children.Add(_list);

            _filter.TextChanged += (_, __) => Show();
            _list.MouseDoubleClick += (_, __) => InsertSelected();
            _list.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                InsertSelected();
                e.Handled = true;
            };
            _list.PreviewMouseLeftButtonDown += (_, e) =>
            {
                _dragStart = e.GetPosition(null);
                // The item under the mouse: it is not the selected one yet when the drag starts with this press.
                _dragItem = null;
                // Only a press on an item starts a drag: not one on the scroll bar (dragging its thumb scrolls).
                for (var d = e.OriginalSource as DependencyObject; d != null && !ReferenceEquals(d, _list); d = VisualTreeHelper.GetParent(d))
                {
                    if (d is System.Windows.Controls.Primitives.ScrollBar) break;
                    if (d is ListBoxItem pressed)
                    {
                        _dragItem = pressed.Tag as ToolboxItem;
                        break;
                    }
                }
            };
            _list.PreviewMouseMove += OnDrag;

            XamlActiveView.Changed += (_, __) => Reload();
            Services.BuildMonitor.BuildFinished += (_, __) => Dispatcher.BeginInvoke(new Action(Reload), DispatcherPriority.Background);
            Loaded += (_, __) => Reload();
        }

        private void Reload()
        {
            var language = XamlActiveView.Language;
            if (language == null)
            {
                _service = null;
                _items = new List<ToolboxItem>();
                Show();
                return;
            }
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                var service = await language.GetServiceAsync(System.Threading.CancellationToken.None);
                var items = await System.Threading.Tasks.Task.Run(() => service.GetToolboxItems());
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (!ReferenceEquals(XamlActiveView.Language, language)) return;
                _service = service;
                _items = items;
                Show();
            }).FileAndForget("xamlpane/language/toolbox");
        }

        private void Show()
        {
            var filter = _filter.Text.Trim();
            _list.Items.Clear();
            string? category = null;
            foreach (var item in _items)
            {
                if (filter.Length > 0 && item.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (item.Category != category)
                {
                    category = item.Category;
                    var header = new ListBoxItem { Content = category, IsEnabled = false, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
                    header.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
                    _list.Items.Add(header);
                }
                var entry = new ListBoxItem { Content = item.Name, Tag = item, Padding = new Thickness(14, 1, 4, 1), ToolTip = item.FullName };
                entry.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
                _list.Items.Add(entry);
            }
            _empty.Text = XamlActiveView.Language == null ? "Open an .axaml file to see the controls of its project."
                : _items.Count == 0 ? "No controls found. Build the project first." : "";
            _empty.Visibility = _empty.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private ToolboxItem? Selected => (_list.SelectedItem as ListBoxItem)?.Tag as ToolboxItem;

        private void InsertSelected()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var item = Selected;
            var view = XamlActiveView.View;
            var service = _service;
            if (item == null || view == null || view.IsClosed || service == null) return;
            var caret = view.Caret.Position.BufferPosition;
            var action = service.CreateElementInsertion(caret.Snapshot.GetText(), caret.Position, item.FullName, out var newCaret);
            if (action == null)
            {
                Navigation.SetStatus($"XamlPane: put the caret between elements to insert {item.Name}.");
                return;
            }
            using (var edit = view.TextBuffer.CreateEdit())
            {
                foreach (var change in action.Edits) edit.Replace(change.Offset, change.Length, change.Text);
                edit.Apply();
            }
            XamlActiveView.GoTo(newCaret, focus: true);
        }

        /// <summary>Data format of a dragged toolbox item: the full name of the control's type.</summary>
        public const string ToolboxDragFormat = "XamlPane.ToolboxControl";

        private void OnDrag(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            var position = e.GetPosition(null);
            if (Math.Abs(position.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(position.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            var item = _dragItem;
            if (item == null) return;
            _dragItem = null;
            // The editor accepts dropped text. Project controls need their namespace prefix: double-click handles that.
            // ... and the preview accepts the control itself: it goes into the panel under the mouse.
            var data = new DataObject(DataFormats.UnicodeText, "<" + item.Name + " />");
            data.SetData(ToolboxDragFormat, item.FullName);
            DragDrop.DoDragDrop(_list, data, DragDropEffects.Copy);
        }
    }

    // ---------------------------------------------------------------------- breadcrumb bar

    /// <summary>A bar above the editor with the elements around the caret, and the buttons for the tool windows.</summary>
    internal sealed class BreadcrumbMargin : DockPanel, IWpfTextViewMargin
    {
        public const string MarginName = "XamlPane.Breadcrumb";

        private readonly IWpfTextView _view;
        private readonly WrapPanel _path = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        private bool _disposed;

        public BreadcrumbMargin(IWpfTextView view)
        {
            _view = view;
            this.SetResourceReference(BackgroundProperty, EnvironmentColors.CommandBarGradientBeginBrushKey);
            this.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            MinHeight = 22;

            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(Link("Outline", "Show the XamlPane Outline window", () => XamlPanePackage.ShowToolWindow(typeof(XamlPaneOutlineToolWindow))));
            buttons.Children.Add(Link("Toolbox", "Show the XamlPane Toolbox window", () => XamlPanePackage.ShowToolWindow(typeof(XamlPaneToolboxToolWindow))));
            SetDock(buttons, Dock.Right);
            Children.Add(buttons);
            Children.Add(_path);

            _timer.Tick += (_, __) => { _timer.Stop(); Update(); };
            _view.Caret.PositionChanged += OnChanged;
            _view.TextBuffer.Changed += OnChanged;
            Update();
        }

        private static TextBlock Link(string text, string tooltip, Action action)
        {
            var link = new TextBlock { Text = text, ToolTip = tooltip, Margin = new Thickness(6, 2, 6, 2), Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center };
            link.MouseLeftButtonUp += (_, e) =>
            {
                action();
                e.Handled = true;
            };
            link.MouseEnter += (_, __) => link.TextDecorations = TextDecorations.Underline;
            link.MouseLeave += (_, __) => link.TextDecorations = null;
            return link;
        }

        private void OnChanged(object sender, EventArgs e)
        {
            _timer.Stop();
            _timer.Start();
        }

        private void Update()
        {
            if (_disposed || _view.IsClosed) return;
            var caret = _view.Caret.Position.BufferPosition;
            var path = XamlLanguageService.GetBreadcrumb(caret.Snapshot.GetText(), caret.Position);
            _path.Children.Clear();
            for (var i = 0; i < path.Count; i++)
            {
                var node = path[i];
                if (i > 0) _path.Children.Add(new TextBlock { Text = "›", Margin = new Thickness(3, 0, 3, 0), Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
                var label = StructureUi.Label(node);
                label.Cursor = Cursors.Hand;
                label.VerticalAlignment = VerticalAlignment.Center;
                label.ToolTip = "Go to " + node.Name;
                label.MouseLeftButtonUp += (_, e) =>
                {
                    XamlActiveView.GoTo(node.NameStart, focus: true);
                    e.Handled = true;
                };
                _path.Children.Add(label);
            }
        }

        public FrameworkElement VisualElement => this;
        public double MarginSize => ActualHeight;
        public bool Enabled => true;

        public ITextViewMargin? GetTextViewMargin(string marginName) =>
            string.Equals(marginName, MarginName, StringComparison.OrdinalIgnoreCase) ? this : null;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _view.Caret.PositionChanged -= OnChanged;
            _view.TextBuffer.Changed -= OnChanged;
        }
    }

    [Export(typeof(IWpfTextViewMarginProvider))]
    [Name(BreadcrumbMargin.MarginName)]
    [Order(Before = PreviewMarginNames.Top)]
    [MarginContainer(PredefinedMarginNames.Top)]
    [ContentType("text")]
    [TextViewRole(PredefinedTextViewRoles.PrimaryDocument)]
    internal sealed class BreadcrumbMarginProvider : IWpfTextViewMarginProvider
    {
        public IWpfTextViewMargin? CreateMargin(IWpfTextViewHost host, IWpfTextViewMargin marginContainer)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (PreviewMarginProviderBase.IsDiffView(host.TextView)) return null;
            if (XamlDocumentLanguage.TryGet(host.TextView.TextDataModel.DocumentBuffer) == null) return null;
            XamlPanePackage.EnsureLoaded();
            return XamlPanePackage.Options.ShowBreadcrumb ? new BreadcrumbMargin(host.TextView) : null;
        }
    }

    // ---------------------------------------------------------------------- style indicators

    /// <summary>An "S" after the name of elements that a style of the document selects; the tooltip lists the styles.</summary>
    [Export(typeof(IViewTaggerProvider))]
    [ContentType("XML")]
    [TagType(typeof(IntraTextAdornmentTag))]
    internal sealed class XamlStyleIndicatorTaggerProvider : IViewTaggerProvider
    {
        public ITagger<T>? CreateTagger<T>(ITextView textView, ITextBuffer buffer) where T : ITag
        {
            if (!ReferenceEquals(textView.TextBuffer, buffer) || !(textView is IWpfTextView)) return null;
            var language = XamlDocumentLanguage.TryGet(buffer);
            if (language == null || !XamlPanePackage.Options.ShowStyleIndicators) return null;
            return textView.Properties.GetOrCreateSingletonProperty(typeof(XamlStyleIndicatorTagger),
                () => new XamlStyleIndicatorTagger(buffer, language)) as ITagger<T>;
        }
    }

    internal sealed class XamlStyleIndicatorTagger : ITagger<IntraTextAdornmentTag>
    {
        private readonly ITextBuffer _buffer;
        private readonly XamlDocumentLanguage _language;
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        private ITextSnapshot? _snapshot;
        private XamlLanguageService? _service;
        private List<ElementStyles> _matches = new List<ElementStyles>();

        public XamlStyleIndicatorTagger(ITextBuffer buffer, XamlDocumentLanguage language)
        {
            _buffer = buffer;
            _language = language;
            // Editing a style far away changes which elements it selects: refresh everything, a moment after typing stops.
            _timer.Tick += (_, __) =>
            {
                _timer.Stop();
                var snapshot = _buffer.CurrentSnapshot;
                TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snapshot, 0, snapshot.Length)));
            };
            _buffer.Changed += (_, __) => { _timer.Stop(); _timer.Start(); };
        }

        public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

        public IEnumerable<ITagSpan<IntraTextAdornmentTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            if (spans.Count == 0) yield break;
            var snapshot = spans[0].Snapshot;
            var service = _language.CurrentService;
            if (!ReferenceEquals(_snapshot, snapshot) || !ReferenceEquals(_service, service))
            {
                // While typing (timer running) keep showing the previous result at its tracked positions.
                if (_snapshot != null && _timer.IsEnabled && ReferenceEquals(_service, service)) yield break;
                _matches = service.GetStyleMatches(snapshot.GetText());
                _snapshot = snapshot;
                _service = service;
            }
            foreach (var span in spans)
            {
                foreach (var match in _matches)
                {
                    if (match.NameEnd > span.End) break;
                    if (match.NameEnd < span.Start || match.NameEnd > snapshot.Length) continue;
                    var tooltip = string.Join("\n\n", match.Styles.Select(s =>
                        "Style \"" + s.Selector + "\" (line " + (snapshot.GetLineNumberFromPosition(Math.Min(s.StyleStart, snapshot.Length)) + 1) + ")"
                        + (s.Setters.Count == 0 ? "" : "\n  " + string.Join("\n  ", s.Setters))));
                    var indicator = new TextBlock
                    {
                        Text = "S",
                        FontSize = 9,
                        FontWeight = FontWeights.Bold,
                        Foreground = Brushes.MediumPurple,
                        Margin = new Thickness(1, 0, 1, 0),
                        VerticalAlignment = VerticalAlignment.Top,
                        ToolTip = tooltip,
                        Cursor = Cursors.Help,
                    };
                    yield return new TagSpan<IntraTextAdornmentTag>(new SnapshotSpan(snapshot, match.NameEnd, 0),
                        new IntraTextAdornmentTag(indicator, null, PositionAffinity.Predecessor));
                }
            }
        }
    }
}
