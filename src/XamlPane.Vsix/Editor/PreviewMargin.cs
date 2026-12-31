using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace XamlPane.Editor
{
    internal enum SlotSide
    {
        Right,
        Left,
        Bottom,
        Top,
    }

    /// <summary>
    /// The preview of one text view: owns the pane and its controller, and places the pane into one of the four margin
    /// slots (or a separate window) according to the document view (Design / Split / Source), the split orientation and
    /// "swapped". The VS counterpart of Rider's split "text + preview" editor (AvaloniaPreviewerXamlEditorExtension) and
    /// of the official extension's Design / Split / Source tabs.
    /// </summary>
    internal sealed class PreviewHost : IDisposable
    {
        private const double MinPaneSize = 120;
        private const double StripSize = 26;

        /// <summary>Raised when the layout defaults change, so that every open preview follows.</summary>
        private static event EventHandler? LayoutDefaultsChanged;

        private readonly IWpfTextView _view;
        private readonly FrameworkElement _hostControl;
        private readonly string _filePath;
        private readonly Dictionary<SlotSide, PreviewMarginSlot> _slots = new Dictionary<SlotSide, PreviewMarginSlot>();
        private readonly PreviewPane _pane = new PreviewPane();
        private readonly FrameworkElement _strip;
        private readonly PreviewController _controller;
        private DocumentView _documentView;
        private SplitOrientation _orientation;
        private bool _swapped;
        private double _ratio;
        private double _otherMarginsExtent = double.NaN; // editor chrome (scroll bars, line numbers) along the split axis
        private Window? _detachedWindow;
        private bool _disposed;

        private PreviewHost(IWpfTextViewHost host, string filePath)
        {
            _view = host.TextView;
            _hostControl = host.HostControl;
            _filePath = filePath;
            var options = XamlPanePackage.Options;
            _documentView = options.DefaultView;
            _orientation = options.Orientation;
            _swapped = options.Swapped;
            _ratio = Math.Max(10, Math.Min(90, options.PaneSizePercent)) / 100.0;
            _strip = CreateStrip();

            _controller = new PreviewController(_view, filePath, _pane);
            _pane.DetachToggleRequested += (_, __) =>
            {
                if (_detachedWindow == null) Detach();
                else _detachedWindow.Close(); // reattaches in Closed
            };
            _pane.ViewRequested += (_, view) => SetDocumentView(view);
            _pane.OrientationToggleRequested += (_, __) => SaveLayoutDefaults(
                _orientation == SplitOrientation.Horizontal ? SplitOrientation.Vertical : SplitOrientation.Horizontal, _swapped);
            _pane.SwapToggleRequested += (_, __) => SaveLayoutDefaults(_orientation, !_swapped);
            LayoutDefaultsChanged += OnLayoutDefaultsChanged;

            _hostControl.SizeChanged += OnSizeChanged;
            _view.VisualElement.SizeChanged += OnSizeChanged;
            _view.Closed += (_, __) => Dispose();

            // Let the editor paint first, then start the (comparatively slow) previewer.
            _pane.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_disposed) _controller.Start();
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        public static PreviewHost GetOrCreate(IWpfTextViewHost host, string filePath) =>
            host.TextView.Properties.GetOrCreateSingletonProperty(typeof(PreviewHost), () => new PreviewHost(host, filePath));

        private SlotSide ActiveSide => _orientation == SplitOrientation.Horizontal
            ? (_swapped ? SlotSide.Left : SlotSide.Right)
            : (_swapped ? SlotSide.Top : SlotSide.Bottom);

        private bool AlongWidth => _orientation == SplitOrientation.Horizontal;

        private double HostExtent => AlongWidth ? _hostControl.ActualWidth : _hostControl.ActualHeight;

        private double TextExtent => AlongWidth ? _view.VisualElement.ActualWidth : _view.VisualElement.ActualHeight;

        public void Register(PreviewMarginSlot slot)
        {
            _slots[slot.Side] = slot;
            Apply();
        }

        public void Unregister(PreviewMarginSlot slot)
        {
            if (_slots.TryGetValue(slot.Side, out var current) && ReferenceEquals(current, slot)) _slots.Remove(slot.Side);
        }

        /// <summary>The preview of a text view; null when the view has none (preview turned off).</summary>
        public static PreviewHost? TryGet(ITextView view) =>
            view.Properties.TryGetProperty(typeof(PreviewHost), out PreviewHost host) ? host : null;

        /// <summary>
        /// View Designer (Shift+F7): the designer is part of this editor, so switch to the Design view, or back to the
        /// view used before when it is already shown, the way Shift+F7 toggles a WPF designer and its XAML.
        /// </summary>
        public void ToggleDesignView() =>
            SetDocumentView(_documentView == DocumentView.Design ? _viewBeforeDesign : DocumentView.Design);

        private DocumentView _viewBeforeDesign = DocumentView.Split;

        private void SetDocumentView(DocumentView view)
        {
            if (_documentView == view) return;
            if (view == DocumentView.Design) _viewBeforeDesign = _documentView;
            _documentView = view;
            Apply();
            if (view == DocumentView.Source) _view.VisualElement.Focus();
        }

        private void SaveLayoutDefaults(SplitOrientation orientation, bool swapped)
        {
            var options = XamlPanePackage.Options;
            options.Orientation = orientation;
            options.Swapped = swapped;
            if (!ReferenceEquals(options, PreviewerOptions.Defaults)) options.SaveSettingsToStorage();
            LayoutDefaultsChanged?.Invoke(null, EventArgs.Empty);
        }

        private void OnLayoutDefaultsChanged(object sender, EventArgs e)
        {
            var options = XamlPanePackage.Options;
            if (options.Orientation == _orientation && options.Swapped == _swapped) return;
            if (options.Orientation != _orientation) _otherMarginsExtent = double.NaN;
            _orientation = options.Orientation;
            _swapped = options.Swapped;
            Apply();
        }

        /// <summary>Puts the pane (or the Source-view strip) into the active slot and empties the others.</summary>
        private void Apply()
        {
            if (_disposed) return;
            _pane.SetLayoutState(_documentView, _orientation, _swapped, _detachedWindow != null);
            foreach (var slot in _slots.Values)
            {
                if (slot.Side != ActiveSide || _detachedWindow != null)
                {
                    slot.SetContent(null, 0, false);
                    continue;
                }
                switch (_documentView)
                {
                    case DocumentView.Source:
                        slot.SetContent(_strip, StripSize, false);
                        break;
                    case DocumentView.Design:
                        slot.SetContent(_pane, DesignExtent(slot), false);
                        break;
                    default:
                        slot.SetContent(_pane, SplitExtent(), true);
                        break;
                }
            }
        }

        private double SplitExtent()
        {
            var host = HostExtent;
            if (host <= 0) return MinPaneSize;
            var max = Math.Max(MinPaneSize, host - 150); // always leave some room for the text
            return Math.Max(MinPaneSize, Math.Min(max, host * _ratio));
        }

        /// <summary>Design view: the pane takes everything the text would get.</summary>
        private double DesignExtent(PreviewMarginSlot slot)
        {
            var host = HostExtent;
            if (host <= 0) return MinPaneSize;
            if (double.IsNaN(_otherMarginsExtent))
            {
                // Not measured yet (the document opened in Design view): absorb the text area as laid out right now.
                return Math.Max(MinPaneSize, slot.ContentExtent + TextExtent);
            }
            return Math.Max(MinPaneSize, host - _otherMarginsExtent);
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_disposed || _detachedWindow != null) return;
            if (_slots.TryGetValue(ActiveSide, out var slot) && TextExtent > 1 && HostExtent > 0)
            {
                // Everything along the axis that is neither text nor our slot.
                _otherMarginsExtent = Math.Max(0, HostExtent - TextExtent - slot.Extent);
            }
            Apply();
        }

        /// <summary>Called by the slot's splitter.</summary>
        public void OnSplitterDragged(PreviewMarginSlot slot, double delta)
        {
            var host = HostExtent;
            if (host <= 0 || _documentView != DocumentView.Split) return;
            var size = slot.ContentExtent + (slot.Side == SlotSide.Right || slot.Side == SlotSide.Bottom ? -delta : delta);
            var max = Math.Max(MinPaneSize, host - 150);
            size = Math.Max(MinPaneSize, Math.Min(max, size));
            _ratio = size / host;
            slot.SetContent(_pane, size, true);
        }

        public void OnSplitterDragCompleted()
        {
            var options = XamlPanePackage.Options;
            options.PaneSizePercent = (int)Math.Round(_ratio * 100);
            if (!ReferenceEquals(options, PreviewerOptions.Defaults)) options.SaveSettingsToStorage();
        }

        /// <summary>Source view: a thin strip at the edge to bring the preview back.</summary>
        private FrameworkElement CreateStrip()
        {
            var panel = new StackPanel { Margin = new Thickness(1) };
            foreach (var (view, glyph, tip) in new[]
                     {
                         (DocumentView.Split, "◫", "Split: show the preview next to the text"),
                         (DocumentView.Design, "▣", "Design: show only the preview"),
                     })
            {
                var v = view;
                var button = new Button { Content = glyph, ToolTip = tip, Margin = new Thickness(1), Padding = new Thickness(2, 0, 2, 0), MinWidth = 20 };
                button.SetResourceReference(FrameworkElement.StyleProperty, VsResourceKeys.ButtonStyleKey);
                button.Click += (_, __) => SetDocumentView(v);
                panel.Children.Add(button);
            }
            var border = new Border { Child = panel };
            border.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.CommandBarGradientBeginBrushKey);
            return border;
        }

        /// <summary>
        /// Moves the preview into its own window (e.g. onto another monitor) — AvaloniaRider's "detached preview".
        /// The slots collapse meanwhile; closing the window puts the preview back.
        /// </summary>
        private void Detach()
        {
            var size = new Size(Math.Max(480, _pane.ActualWidth), Math.Max(360, _pane.ActualHeight));
            foreach (var slot in _slots.Values) slot.SetContent(null, 0, false);

            var window = new Window
            {
                Title = $"{Path.GetFileName(_filePath)} - XamlPane Preview",
                Content = _pane,
                Width = size.Width,
                Height = size.Height,
                ShowInTaskbar = false,
                Owner = Application.Current?.MainWindow,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            window.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            window.Closed += (_, __) => Reattach(window);
            _detachedWindow = window;
            _pane.SetDetached(true);
            _pane.SetLayoutState(_documentView, _orientation, _swapped, true);
            window.Show();
        }

        private void Reattach(Window window)
        {
            if (!ReferenceEquals(_detachedWindow, window)) return;
            _detachedWindow = null;
            window.Content = null;
            if (_disposed) return;
            _pane.SetDetached(false);
            if (_documentView == DocumentView.Source) _documentView = DocumentView.Split;
            Apply();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            LayoutDefaultsChanged -= OnLayoutDefaultsChanged;
            _hostControl.SizeChanged -= OnSizeChanged;
            _view.VisualElement.SizeChanged -= OnSizeChanged;
            _detachedWindow?.Close();
            _controller.Dispose();
        }
    }

    /// <summary>One of the four editor margins the preview can live in. Empty (zero size) unless it is the active one.</summary>
    internal sealed class PreviewMarginSlot : Grid, IWpfTextViewMargin
    {
        private const double SplitterSize = 5;

        private readonly PreviewHost _host;
        private readonly string _name;
        private readonly Thumb _splitter;
        private readonly Border _contentHost = new Border();
        private bool _disposed;

        public PreviewMarginSlot(PreviewHost host, SlotSide side, string name)
        {
            _host = host;
            Side = side;
            _name = name;
            ClipToBounds = true;

            var thumbVisual = new FrameworkElementFactory(typeof(Border));
            thumbVisual.SetBinding(Border.BackgroundProperty,
                new System.Windows.Data.Binding(nameof(Background)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            _splitter = new Thumb
            {
                Cursor = IsColumn ? Cursors.SizeWE : Cursors.SizeNS,
                Template = new ControlTemplate(typeof(Thumb)) { VisualTree = thumbVisual },
            };
            _splitter.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBorderBrushKey);
            _splitter.DragDelta += (_, e) => _host.OnSplitterDragged(this, IsColumn ? e.HorizontalChange : e.VerticalChange);
            _splitter.DragCompleted += (_, __) => _host.OnSplitterDragCompleted();

            // The splitter is on the text side of the pane.
            var splitterFirst = side == SlotSide.Right || side == SlotSide.Bottom;
            for (var i = 0; i < 2; i++)
            {
                if (IsColumn) ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
                else RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
            }
            SetCell(_splitter, splitterFirst ? 0 : 1);
            SetCell(_contentHost, splitterFirst ? 1 : 0);
            Children.Add(_splitter);
            Children.Add(_contentHost);
            _splitterIndex = splitterFirst ? 0 : 1;
            _host.Register(this);
        }

        private readonly int _splitterIndex;

        public SlotSide Side { get; }

        private bool IsColumn => Side == SlotSide.Right || Side == SlotSide.Left;

        /// <summary>Total size along the split axis.</summary>
        public double Extent => IsColumn ? ActualWidth : ActualHeight;

        /// <summary>Size of the content cell along the split axis.</summary>
        public double ContentExtent => CellSize(1 - _splitterIndex);

        private void SetCell(UIElement element, int index)
        {
            if (IsColumn) SetColumn(element, index);
            else SetRow(element, index);
        }

        private double CellSize(int index) => IsColumn ? ColumnDefinitions[index].Width.Value : RowDefinitions[index].Height.Value;

        private void SetCellSize(int index, double size)
        {
            if (IsColumn) ColumnDefinitions[index].Width = new GridLength(size);
            else RowDefinitions[index].Height = new GridLength(size);
        }

        /// <summary>Shows <paramref name="content"/> with the given extent; null empties (collapses) the slot.</summary>
        public void SetContent(FrameworkElement? content, double extent, bool splitter)
        {
            if (_disposed) return;
            if (!ReferenceEquals(_contentHost.Child, content))
            {
                // A pane can only have one parent: take it from wherever it is.
                if (content?.Parent is Border previous) previous.Child = null;
                else if (content?.Parent is Window window) window.Content = null;
                _contentHost.Child = content;
            }
            SetCellSize(_splitterIndex, content != null && splitter ? SplitterSize : 0);
            SetCellSize(1 - _splitterIndex, content != null ? extent : 0);
            _splitter.Visibility = splitter ? Visibility.Visible : Visibility.Collapsed;
        }

        public FrameworkElement VisualElement => this;
        public double MarginSize => IsColumn ? ActualWidth : ActualHeight;
        public bool Enabled => true;

        public ITextViewMargin? GetTextViewMargin(string marginName) =>
            string.Equals(marginName, _name, StringComparison.OrdinalIgnoreCase) ? this : null;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _contentHost.Child = null;
            _host.Unregister(this);
        }
    }

    internal abstract class PreviewMarginProviderBase : IWpfTextViewMarginProvider
    {
        private readonly SlotSide _side;
        private readonly string _name;

        protected PreviewMarginProviderBase(SlotSide side, string name)
        {
            _side = side;
            _name = name;
        }

        [Import]
        internal ITextDocumentFactoryService DocumentFactory { get; set; } = null!;

        public IWpfTextViewMargin? CreateMargin(IWpfTextViewHost host, IWpfTextViewMargin marginContainer)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (IsDiffView(host.TextView)) return null;
            if (!DocumentFactory.TryGetTextDocument(host.TextView.TextDataModel.DocumentBuffer, out var document)) return null;
            if (!IsAvaloniaXaml(document.FilePath, host.TextView.TextBuffer)) return null;

            XamlPanePackage.EnsureLoaded();
            try
            {
                Language.XamlCommandFilterInstaller.EnsureAttached(host.TextView);
            }
            catch (Exception ex)
            {
                // Language features must never cost us the preview.
                Services.OutputLog.Write("Attaching the XAML command filter failed: " + ex);
            }
            if (!XamlPanePackage.Options.Enabled) return null;

            return new PreviewMarginSlot(PreviewHost.GetOrCreate(host, document.FilePath), _side, _name);
        }

        /// <summary>
        /// A pane of a diff / compare view (Git changes, file comparison). Its editable side has the PrimaryDocument role
        /// too, but a margin there makes it shorter than the other side, so the panes scroll out of line (issue #13).
        /// The role names are those of DifferenceViewerRoles.
        /// </summary>
        internal static bool IsDiffView(ITextView view)
        {
            var roles = view.Roles;
            return roles.Contains("DIFF") || roles.Contains("LEFTDIFF") || roles.Contains("RIGHTDIFF") || roles.Contains("INLINEDIFF");
        }

        /// <summary>*.axaml / *.paml always; *.xaml only when it uses the Avalonia namespace (old-style projects).</summary>
        internal static bool IsAvaloniaXaml(string path, ITextBuffer buffer)
        {
            var extension = Path.GetExtension(path);
            if (string.Equals(extension, ".axaml", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".paml", StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.Equals(extension, ".xaml", StringComparison.OrdinalIgnoreCase)) return false;
            var snapshot = buffer.CurrentSnapshot;
            var head = snapshot.GetText(0, Math.Min(snapshot.Length, 4096));
            return head.IndexOf("https://github.com/avaloniaui", StringComparison.Ordinal) >= 0;
        }
    }

    internal static class PreviewMarginNames
    {
        public const string Right = "XamlPane.PreviewMargin.Right";
        public const string Left = "XamlPane.PreviewMargin.Left";
        public const string Bottom = "XamlPane.PreviewMargin.Bottom";
        public const string Top = "XamlPane.PreviewMargin.Top";
    }

    [Export(typeof(IWpfTextViewMarginProvider))]
    [Name(PreviewMarginNames.Right)]
    [Order(After = PredefinedMarginNames.RightControl)]
    [MarginContainer(PredefinedMarginNames.Right)]
    [ContentType("text")]
    [TextViewRole(PredefinedTextViewRoles.PrimaryDocument)]
    internal sealed class RightPreviewMarginProvider : PreviewMarginProviderBase
    {
        public RightPreviewMarginProvider() : base(SlotSide.Right, PreviewMarginNames.Right) { }
    }

    [Export(typeof(IWpfTextViewMarginProvider))]
    [Name(PreviewMarginNames.Left)]
    [Order(Before = PredefinedMarginNames.Glyph)]
    [MarginContainer(PredefinedMarginNames.Left)]
    [ContentType("text")]
    [TextViewRole(PredefinedTextViewRoles.PrimaryDocument)]
    internal sealed class LeftPreviewMarginProvider : PreviewMarginProviderBase
    {
        public LeftPreviewMarginProvider() : base(SlotSide.Left, PreviewMarginNames.Left) { }
    }

    [Export(typeof(IWpfTextViewMarginProvider))]
    [Name(PreviewMarginNames.Bottom)]
    [Order(After = PredefinedMarginNames.BottomControl)]
    [MarginContainer(PredefinedMarginNames.Bottom)]
    [ContentType("text")]
    [TextViewRole(PredefinedTextViewRoles.PrimaryDocument)]
    internal sealed class BottomPreviewMarginProvider : PreviewMarginProviderBase
    {
        public BottomPreviewMarginProvider() : base(SlotSide.Bottom, PreviewMarginNames.Bottom) { }
    }

    [Export(typeof(IWpfTextViewMarginProvider))]
    [Name(PreviewMarginNames.Top)]
    [MarginContainer(PredefinedMarginNames.Top)]
    [ContentType("text")]
    [TextViewRole(PredefinedTextViewRoles.PrimaryDocument)]
    internal sealed class TopPreviewMarginProvider : PreviewMarginProviderBase
    {
        public TopPreviewMarginProvider() : base(SlotSide.Top, PreviewMarginNames.Top) { }
    }
}
