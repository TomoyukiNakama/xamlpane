using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Shapes;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XamlPane.Previewer;
using XamlPane.Previewer.Protocol;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using MouseButton = XamlPane.Previewer.Protocol.MouseButton;
using PixelFormat = XamlPane.Previewer.Protocol.PixelFormat;

namespace XamlPane.Editor
{
    internal enum PreviewStatus
    {
        Idle,
        Starting,
        Working,
        XamlError,
        Suspended,
        NeedsBuild,
        SetupError,
        Terminated,
    }

    /// <summary>
    /// The preview UI: toolbar, rendered frame and error bar. Pure view — PreviewController owns the logic.
    /// Counterpart of AvaloniaRider's BitmapPreviewEditorComponent / PreviewImageView / AvaloniaMessageMouseListener.
    /// </summary>
    internal sealed class PreviewPane : DockPanel
    {
        public static readonly double[] ZoomLevels = { 0.25, 0.33, 0.5, 0.67, 0.75, 0.8, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4 };

        private readonly Ellipse _statusDot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(6, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _statusText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        private readonly ComboBox _projectCombo = new ComboBox { MinWidth = 120, MaxWidth = 220, Margin = new Thickness(2), ToolTip = "Executable project used to host the preview" };
        private readonly ComboBox _zoomCombo = new ComboBox { Width = 70, Margin = new Thickness(2), ToolTip = "Zoom (Ctrl+Wheel)" };
        private readonly ComboBox _themeCombo = new ComboBox { Width = 70, Margin = new Thickness(2), ToolTip = "Theme variant injected into the preview" };
        private readonly ComboBox _sizeCombo = new ComboBox { Width = 110, Margin = new Thickness(2), ToolTip = "Form factor: preview the design at a device size" };
        private Button _rotateButton = null!;
        private bool _rotated;
        private readonly Dictionary<DocumentView, Button> _viewButtons = new Dictionary<DocumentView, Button>();
        private Button _orientationButton = null!;
        private Button _swapButton = null!;

        private Button _variantsButton = null!;
        private readonly ScrollViewer _scroller;

        /// <summary>The document under several conditions at once; covers the live preview while it is shown.</summary>
        public VariantsView Variants { get; } = new VariantsView { Visibility = Visibility.Collapsed };

        private readonly Image _image = new Image { Stretch = Stretch.None, Focusable = true };
        private readonly Grid _imageHost = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        // The overlay has no background: only the selection's body and handles take the mouse.
        private readonly Canvas _overlay = new Canvas();
        private readonly Rectangle _highlight = new Rectangle { StrokeThickness = 2, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        private readonly Border _highlightLabel = new Border { Padding = new Thickness(4, 1, 4, 1), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        private readonly TextBlock _highlightText = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _notice = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0), Opacity = 0.85, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 400 };
        private readonly System.Windows.Threading.DispatcherTimer _noticeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        // Buttons whose press did not go to the application: their release does not either.
        private readonly HashSet<System.Windows.Input.MouseButton> _notForwarded = new HashSet<System.Windows.Input.MouseButton>();
        private Button _modeButton = null!;
        private bool _altClick; // Alt+Click was passed on to the application: letting go of Alt must not open the menu bar
        // The element at the editor's caret (see ShowSourceElement): drawn under the selection, never takes the mouse.
        private readonly Canvas _sourceLayer = new Canvas { IsHitTestVisible = false };
        private IReadOnlyList<Rect> _sourceRects = Array.Empty<Rect>();
        private string _sourceLabel = "";
        private readonly TextBlock _placeholder = new TextBlock { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16), Opacity = 0.8 };
        private readonly Border _errorBar = new Border { Padding = new Thickness(6), Visibility = Visibility.Collapsed, BorderThickness = new Thickness(0, 1, 0, 0) };
        private readonly TextBox _errorText = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 140, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(0), Background = Brushes.Transparent };
        private readonly Button _goToErrorButton = new Button { Content = "Go to error", Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 1, 6, 1) };

        // Zoom combo items that follow the pane size.
        private const double FitZoomValue = 0;       // "Fit": only shrinks; zoom in explicitly for magnification
        private const double FitWidthZoomValue = -1; // "Fit width"
        private const double FitAllZoomValue = -2;   // "Fit all": shrinks or enlarges to fill the pane
        private const double MinFitZoom = 0.1;
        private const double MaxFitZoom = 4;
        private double _fitKind = FitZoomValue; // one of the values above, when IsFitMode

        private WriteableBitmap? _bitmap;
        private Size? _logicalSize; // size of the previewed content in Avalonia units
        private double _shownZoom = 1; // zoom of the displayed frame; differs from Zoom until the host has rendered the new one
        private (Point Content, Point Viewport)? _zoomAnchor; // content point to keep at a place of the scroll viewer while zooming
        private bool _zoomAnchorPending; // the frame at the new zoom has not arrived yet
        private bool _updatingCombos;
        private (int Line, int Position)? _errorLocation;

        public PreviewPane()
        {
            this.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            this.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            ClipToBounds = true;

            // --- toolbar ---
            var toolbar = new WrapPanel { Margin = new Thickness(2) };
            toolbar.SetResourceReference(BackgroundProperty, EnvironmentColors.CommandBarGradientBeginBrushKey);
            toolbar.Children.Add(_statusDot);
            toolbar.Children.Add(_statusText);
            foreach (var view in new[] { DocumentView.Design, DocumentView.Split, DocumentView.Source })
            {
                var v = view;
                var tip = v switch
                {
                    DocumentView.Design => "Design: preview only",
                    DocumentView.Split => "Split: text and preview",
                    _ => "Source: text only",
                };
                var button = MakeButton(v.ToString(), tip, () => ViewRequested?.Invoke(this, v));
                _viewButtons[v] = button;
                toolbar.Children.Add(button);
            }
            _orientationButton = MakeButton("⇅", "Split orientation", () => OrientationToggleRequested?.Invoke(this, EventArgs.Empty));
            toolbar.Children.Add(_orientationButton);
            _swapButton = MakeButton("⇄", "Swap the preview and the text", () => SwapToggleRequested?.Invoke(this, EventArgs.Empty));
            toolbar.Children.Add(_swapButton);
            _modeButton = MakeButton("", "", () => SetClickMode(ClickMode == PreviewClickMode.Select ? PreviewClickMode.Interact : PreviewClickMode.Select));
            toolbar.Children.Add(_modeButton);
            SetClickMode(ClickMode);
            foreach (var combo in new[] { _projectCombo, _zoomCombo, _sizeCombo, _themeCombo })
            {
                combo.SetResourceReference(StyleProperty, VsResourceKeys.ComboBoxStyleKey);
                toolbar.Children.Add(combo);
                if (combo == _sizeCombo)
                {
                    _rotateButton = MakeButton("⟳", "Rotate the form factor", () =>
                    {
                        _rotated = !_rotated;
                        RaiseDesignSize();
                    });
                    _rotateButton.IsEnabled = false;
                    toolbar.Children.Add(_rotateButton);
                }
            }
            _variantsButton = MakeButton("Variants", "Show the document in several themes, sizes, text sizes and languages at once, and check the layout of each",
                () => ShowVariants(!VariantsVisible));
            toolbar.Children.Add(_variantsButton);
            toolbar.Children.Add(MakeButton("↻", "Restart previewer", () => RestartRequested?.Invoke(this, EventArgs.Empty)));
            toolbar.Children.Add(MakeButton("Log", "Show the previewer output", () => ShowLogRequested?.Invoke(this, EventArgs.Empty)));
            _debugButton = MakeButton("Debug", "Restart the previewer under the Visual Studio debugger (developer mode)",
                () => DebugRequested?.Invoke(this, EventArgs.Empty));
            _debugButton.Visibility = Visibility.Collapsed;
            toolbar.Children.Add(_debugButton);
            _detachButton = MakeButton("⧉", "Show the preview in a separate window", () => DetachToggleRequested?.Invoke(this, EventArgs.Empty));
            toolbar.Children.Add(_detachButton);
            toolbar.Children.Add(_notice);
            SetDock(toolbar, Dock.Top);
            Children.Add(toolbar);

            // --- error bar ---
            var errorPanel = new StackPanel();
            errorPanel.Children.Add(_errorText);
            errorPanel.Children.Add(_goToErrorButton);
            _goToErrorButton.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
            _goToErrorButton.Click += (_, __) =>
            {
                if (_errorLocation != null) GoToLineRequested?.Invoke(this, _errorLocation.Value);
            };
            _errorText.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            _errorBar.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
            _errorBar.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.CommandBarGradientBeginBrushKey);
            _errorBar.Child = errorPanel;
            SetDock(_errorBar, Dock.Bottom);
            Children.Add(_errorBar);

            // --- frame ---
            RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.NearestNeighbor);
            var surface = new Grid();
            _imageHost.Children.Add(_image);
            _imageHost.Children.Add(_overlay);
            _highlight.SetResourceReference(Shape.StrokeProperty, EnvironmentColors.SystemHighlightBrushKey);
            _highlightLabel.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.SystemHighlightBrushKey);
            _highlightText.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.SystemHighlightTextBrushKey);
            _highlightLabel.Child = _highlightText;
            _overlay.Children.Add(_sourceLayer);
            _overlay.Children.Add(_highlight);
            _overlay.Children.Add(_highlightLabel);
            InitializeSelection();
            _noticeTimer.Tick += (_, __) =>
            {
                _noticeTimer.Stop();
                _notice.Text = "";
            };
            surface.Children.Add(_imageHost);
            var scroller = _scroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = surface,
            };
            scroller.SetResourceReference(StyleProperty, VsResourceKeys.ScrollViewerStyleKey);
            var center = new Grid();
            center.Children.Add(scroller);
            center.Children.Add(Variants);
            center.Children.Add(_placeholder);
            Children.Add(center); // LastChildFill

            // --- combos ---
            _zoomCombo.ItemsSource = new[]
                {
                    new ComboItem<double>(FitZoomValue, "Fit"),
                    new ComboItem<double>(FitWidthZoomValue, "Fit width"),
                    new ComboItem<double>(FitAllZoomValue, "Fit all"),
                }
                .Concat(ZoomLevels.Select(z => new ComboItem<double>(z, $"{z * 100:0}%"))).ToList();
            _sizeCombo.ItemsSource = FormFactor.All.Select((f, i) => new ComboItem<int>(i, f.Size == null ? f.Name : $"{f.Name} ({f.Size})")).ToList();
            _sizeCombo.SelectedIndex = 0;
            _sizeCombo.SelectionChanged += (_, __) =>
            {
                _rotated = false;
                RaiseDesignSize();
            };
            scroller.SizeChanged += (_, __) => UpdateFitZoom();
            scroller.PreviewMouseDown += (_, __) => _zoomAnchor = null; // perhaps the scroll bar: the next zoom starts afresh
            _themeCombo.ItemsSource = Enum.GetValues(typeof(PreviewerTheme)).Cast<PreviewerTheme>()
                .Select(t => new ComboItem<PreviewerTheme>(t, t == PreviewerTheme.None ? "Theme" : t.ToString())).ToList();
            SetFitMode();
            SetTheme(PreviewerTheme.None);
            _zoomCombo.SelectionChanged += (_, __) =>
            {
                if (_updatingCombos || !(_zoomCombo.SelectedItem is ComboItem<double> z)) return;
                if (z.Value <= FitZoomValue)
                {
                    IsFitMode = true;
                    _fitKind = z.Value;
                    UpdateFitZoom();
                }
                else
                {
                    IsFitMode = false;
                    ApplyZoom(z.Value);
                }
            };
            _themeCombo.SelectionChanged += (_, __) =>
            {
                if (!_updatingCombos && _themeCombo.SelectedItem is ComboItem<PreviewerTheme> t) ThemeChanged?.Invoke(this, t.Value);
            };
            _projectCombo.SelectionChanged += (_, __) =>
            {
                if (!_updatingCombos && _projectCombo.SelectedItem is ComboItem<string> p) ProjectChanged?.Invoke(this, p.Value);
            };

            // --- input forwarding ---
            _image.MouseMove += (_, e) =>
            {
                // The hand: the modifier that makes a click do the other thing is down (Interact: Ctrl selects;
                // Select: Alt clicks the application).
                var modifier = ClickMode == PreviewClickMode.Interact ? ModifierKeys.Control : ModifierKeys.Alt;
                _image.Cursor = (Keyboard.Modifiers & modifier) != 0 ? Cursors.Hand : null;
                SendPointer(e, PointerKind.Moved);
            };
            EnableToolboxDrop("XamlPane.ToolboxControl");
            _image.MouseDown += (_, e) =>
            {
                _image.Focus();
                var left = e.ChangedButton == System.Windows.Input.MouseButton.Left;
                var action = RouteClick(left);
                if (action != PreviewClickAction.Forward)
                {
                    // Not forwarded to the preview, and neither is the matching button release.
                    _notForwarded.Add(e.ChangedButton);
                    if (action == PreviewClickAction.Select && _bitmap != null)
                    {
                        var (x, y) = ToAvaloniaPoint(e);
                        ElementPickRequested?.Invoke(this, new Point(x, y));
                    }
                    e.Handled = true;
                    return;
                }
                _image.CaptureMouse();
                SendPointer(e, PointerKind.Pressed, ToAvalonia(e.ChangedButton));
                if (left && _bitmap != null && ClickMode == PreviewClickMode.Interact)
                {
                    var (x, y) = ToAvaloniaPoint(e);
                    ElementClicked?.Invoke(this, new Point(x, y));
                }
                e.Handled = true;
            };
            _image.MouseUp += (_, e) =>
            {
                if (_notForwarded.Remove(e.ChangedButton))
                {
                    e.Handled = true;
                    return;
                }
                SendPointer(e, PointerKind.Released, ToAvalonia(e.ChangedButton));
                _image.ReleaseMouseCapture();
                e.Handled = true;
            };
            PreviewMouseWheel += OnPreviewMouseWheel;
            PreviewKeyUp += (_, e) =>
            {
                // Letting go of Alt after Alt+Click would put the focus on Visual Studio's menu bar.
                var key = e.Key == Key.System ? e.SystemKey : e.Key;
                if (!_altClick || (key != Key.LeftAlt && key != Key.RightAlt)) return;
                _altClick = false;
                e.Handled = true;
            };

            SetStatus(PreviewStatus.Idle, null);
        }

        public double Zoom { get; private set; } = 1;

        /// <summary>What a click on the preview does (the toolbar button switches it).</summary>
        public PreviewClickMode ClickMode { get; private set; } = PreviewClickMode.Select;

        public void SetClickMode(PreviewClickMode mode)
        {
            ClickMode = mode;
            _modeButton.Content = mode.ToString();
            _modeButton.ToolTip = mode == PreviewClickMode.Select
                ? "Select: a click selects the element and its XAML; drag the selected element to move it, a handle to resize it. " +
                  "The application does not get the click (Alt+Click: click the application). Click to switch to Interact."
                : "Interact: a click goes to the application (Ctrl+Click selects the element). Click to switch to Select.";
            _image.Cursor = null;
        }

        /// <summary>Whether the outlines show the element's name at their corner.</summary>
        public bool ShowElementNames
        {
            get => _showElementNames;
            set
            {
                if (_showElementNames == value) return;
                _showElementNames = value;
                if (!value) _highlightLabel.Visibility = Visibility.Collapsed;
                else if (_selection != null) _highlightLabel.Visibility = Visibility.Visible;
                LayoutSourceElement();
            }
        }

        private bool _showElementNames = true;

        private PreviewClickAction RouteClick(bool left)
        {
            var keys = Keyboard.Modifiers;
            var action = PreviewClickRouting.Route(ClickMode, left, (keys & ModifierKeys.Control) != 0, (keys & ModifierKeys.Alt) != 0);
            if (action == PreviewClickAction.Forward && ClickMode == PreviewClickMode.Select) _altClick = true;
            return action;
        }

        /// <summary>When true, the zoom follows the pane size so the whole design fits.</summary>
        public bool IsFitMode { get; private set; } = true;

        public event EventHandler? RestartRequested;
        public event EventHandler<DocumentView>? ViewRequested;
        public event EventHandler? OrientationToggleRequested;
        public event EventHandler? SwapToggleRequested;

        /// <summary>The form factor changed; null = the document's own design size.</summary>
        public event EventHandler<DesignSize?>? DesignSizeChanged;

        private void RaiseDesignSize()
        {
            var size = _sizeCombo.SelectedItem is ComboItem<int> item ? FormFactor.All[item.Value].Size : null;
            _rotateButton.IsEnabled = size != null;
            if (size != null && _rotated) size = size.Value.Rotated;
            DesignSizeChanged?.Invoke(this, size);
        }

        public bool VariantsVisible => Variants.Visibility == Visibility.Visible;

        /// <summary>The Variants view was opened or closed.</summary>
        public event EventHandler? VariantsVisibleChanged;

        public void ShowVariants(bool show)
        {
            if (VariantsVisible == show) return;
            Variants.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            // Hidden, not collapsed: "Fit" keeps following the size of the pane.
            _scroller.Visibility = show ? Visibility.Hidden : Visibility.Visible;
            _variantsButton.FontWeight = show ? FontWeights.Bold : FontWeights.Normal;
            VariantsVisibleChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Sets theme and form factor of the live preview, as if chosen in the toolbar.</summary>
        public void SelectConditions(PreviewerTheme theme, FormFactor formFactor)
        {
            _themeCombo.SelectedItem = ((IEnumerable<ComboItem<PreviewerTheme>>)_themeCombo.ItemsSource).First(i => i.Value == theme);
            var index = Array.IndexOf(FormFactor.All.ToArray(), formFactor);
            if (_sizeCombo.SelectedIndex != index) _sizeCombo.SelectedIndex = index; // (un-rotates)
            else if (_rotated)
            {
                _rotated = false;
                RaiseDesignSize();
            }
        }

        /// <summary>Reflects the editor layout on the toolbar buttons.</summary>
        public void SetLayoutState(DocumentView view, SplitOrientation orientation, bool swapped, bool detached)
        {
            foreach (var pair in _viewButtons)
            {
                pair.Value.FontWeight = pair.Key == view && !detached ? FontWeights.Bold : FontWeights.Normal;
                pair.Value.IsEnabled = !detached;
            }
            _orientationButton.Content = orientation == SplitOrientation.Horizontal ? "⇅" : "⇆";
            _orientationButton.ToolTip = orientation == SplitOrientation.Horizontal
                ? "Show the preview below the text"
                : "Show the preview beside the text";
            _orientationButton.IsEnabled = !detached;
            _swapButton.ToolTip = orientation == SplitOrientation.Horizontal
                ? (swapped ? "Show the preview right of the text" : "Show the preview left of the text")
                : (swapped ? "Show the preview below the text" : "Show the preview above the text");
            _swapButton.IsEnabled = !detached;
        }

        public void SetZoomPreset(ZoomPreset preset)
        {
            switch (preset)
            {
                case ZoomPreset.Fit: SetFit(FitZoomValue); break;
                case ZoomPreset.FitWidth: SetFit(FitWidthZoomValue); break;
                case ZoomPreset.FitAll: SetFit(FitAllZoomValue); break;
                case ZoomPreset.Zoom50: SetZoom(0.5); break;
                case ZoomPreset.Zoom75: SetZoom(0.75); break;
                case ZoomPreset.Zoom125: SetZoom(1.25); break;
                case ZoomPreset.Zoom150: SetZoom(1.5); break;
                case ZoomPreset.Zoom200: SetZoom(2); break;
                default: SetZoom(1); break;
            }
        }
        public event EventHandler? DebugRequested;
        public event EventHandler? DetachToggleRequested;

        private Button? _detachButton;

        /// <summary>Updates the detach button for the pane's current host (editor margin or separate window).</summary>
        public void SetDetached(bool detached)
        {
            if (_detachButton == null) return;
            _detachButton.Content = detached ? "↩" : "⧉";
            _detachButton.ToolTip = detached ? "Put the preview back next to the XAML editor" : "Show the preview in a separate window";
        }

        private Button? _debugButton;

        /// <summary>The "Debug" button is only shown in developer mode, like in AvaloniaRider.</summary>
        public void SetDeveloperMode(bool enabled)
        {
            if (_debugButton != null) _debugButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        }
        public event EventHandler? ShowLogRequested;
        public event EventHandler<double>? ZoomChanged;
        public event EventHandler<PreviewerTheme>? ThemeChanged;
        public event EventHandler<string>? ProjectChanged;
        public event EventHandler<(int Line, int Position)>? GoToLineRequested;
        public event EventHandler<OutgoingMessage>? InputEvent;

        /// <summary>Interact: a plain left click on the preview (also forwarded to the app), in logical coordinates of the previewed content.</summary>
        public event EventHandler<Point>? ElementClicked;

        /// <summary>The element at this point is to be selected (Select: a click; Interact: Ctrl+Click), in logical coordinates of the previewed content.</summary>
        public event EventHandler<Point>? ElementPickRequested;

        /// <summary>A toolbox control dropped onto the preview: its type and the point, in logical coordinates.</summary>
        public event Action<string, Point>? ControlDropped;

        private void EnableToolboxDrop(string format)
        {
            _image.AllowDrop = true;
            _image.DragOver += (_, e) =>
            {
                e.Effects = e.Data.GetDataPresent(format) && _bitmap != null ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            _image.Drop += (_, e) =>
            {
                if (!(e.Data.GetData(format) is string type) || _bitmap == null) return;
                var p = e.GetPosition(_image);
                ControlDropped?.Invoke(type, new Point(p.X / Zoom, p.Y / Zoom));
                e.Handled = true;
            };
        }
        public event EventHandler? MonitorDpiChanged;

        /// <summary>Device pixels per inch of the monitor showing the pane (96 = 100% scaling).</summary>
        public double MonitorDpi => VisualTreeHelper.GetDpi(this).PixelsPerInchX;

        public void SetStatus(PreviewStatus status, string? message)
        {
            var (color, text) = status switch
            {
                PreviewStatus.Idle => (Colors.Gray, "Idle"),
                PreviewStatus.Starting => (Colors.Goldenrod, "Starting…"),
                PreviewStatus.Working => (Colors.LimeGreen, "Live"),
                PreviewStatus.XamlError => (Colors.OrangeRed, "XAML error"),
                PreviewStatus.Suspended => (Colors.Gray, "Paused (building)"),
                PreviewStatus.NeedsBuild => (Colors.Goldenrod, "Build required"),
                PreviewStatus.SetupError => (Colors.OrangeRed, "Unavailable"),
                PreviewStatus.Terminated => (Colors.Gray, "Stopped"),
                _ => (Colors.Gray, status.ToString()),
            };
            _statusDot.Fill = new SolidColorBrush(color);
            _statusText.Text = text;
            _statusText.ToolTip = message;

            var showPlaceholder = _bitmap == null || status == PreviewStatus.NeedsBuild || status == PreviewStatus.SetupError;
            _placeholder.Text = showPlaceholder ? message ?? (status == PreviewStatus.Starting ? "Starting the previewer…" : "") : "";
            _placeholder.Visibility = showPlaceholder && !string.IsNullOrEmpty(_placeholder.Text) ? Visibility.Visible : Visibility.Collapsed;
            if (status == PreviewStatus.NeedsBuild || status == PreviewStatus.SetupError) _image.Visibility = Visibility.Collapsed;
            else _image.Visibility = Visibility.Visible;
        }

        public void ShowError(string? text, (int Line, int Position)? location)
        {
            _errorLocation = location;
            _errorText.Text = text ?? "";
            _goToErrorButton.Visibility = location != null ? Visibility.Visible : Visibility.Collapsed;
            _goToErrorButton.Content = location != null ? $"Go to line {location.Value.Line}" : "";
            _errorBar.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        public void SetProjects(IEnumerable<(string Path, string Name)> projects, string? selectedPath)
        {
            _updatingCombos = true;
            try
            {
                var items = projects.Select(p => new ComboItem<string>(p.Path, p.Name)).ToList();
                _projectCombo.ItemsSource = items;
                _projectCombo.SelectedItem = items.FirstOrDefault(i => string.Equals(i.Value, selectedPath, StringComparison.OrdinalIgnoreCase));
                _projectCombo.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            finally
            {
                _updatingCombos = false;
            }
        }

        public void SetFitMode() => SetFit(FitZoomValue);

        private void SetFit(double kind)
        {
            IsFitMode = true;
            _fitKind = kind;
            SelectZoomItem(kind);
            UpdateFitZoom();
        }

        /// <summary>Sets an explicit zoom level (leaves fit mode).</summary>
        public void SetZoom(double zoom) => SetZoom(zoom, null);

        /// <param name="zoom">The zoom level.</param>
        /// <param name="center">The point (of the scroll viewer) that stays in place; null: the middle of the visible area.</param>
        private void SetZoom(double zoom, Point? center)
        {
            IsFitMode = false;
            SelectZoomItem(zoom);
            ApplyZoom(zoom, center);
        }

        /// <summary>Briefly outlines an element (logical coordinates of the previewed content).</summary>
        public void HighlightElement(double x, double y, double width, double height, string label)
        {
            Canvas.SetLeft(_highlight, x * Zoom);
            Canvas.SetTop(_highlight, y * Zoom);
            _highlight.Width = Math.Max(2, width * Zoom);
            _highlight.Height = Math.Max(2, height * Zoom);
            _highlight.Visibility = Visibility.Visible;
            _highlightText.Text = label;
            _highlightLabel.MaxWidth = LabelMaxWidth(width * Zoom);
            Canvas.SetLeft(_highlightLabel, x * Zoom);
            Canvas.SetTop(_highlightLabel, Math.Max(0, y * Zoom - 18));
            _highlightLabel.Visibility = ShowElementNames ? Visibility.Visible : Visibility.Collapsed;
            // It stays selected: its frame can be dragged (move) and has handles (resize).
            _selection = new Rect(x, y, Math.Max(0, width), Math.Max(0, height));
            LayoutSelection();
            LayoutSourceElement();
        }

        private void ClearHighlight()
        {
            _selection = null;
            _drag = DragMode.None;
            _highlight.Visibility = Visibility.Collapsed;
            _highlightLabel.Visibility = Visibility.Collapsed;
            LayoutSelection();
            LayoutSourceElement();
        }

        /// <summary>Removes the selection frame (the document changed, Esc).</summary>
        public void ClearSelection() => ClearHighlight();

        /// <summary>
        /// Outlines where the element at the editor's caret is shown (several rectangles for an item template), in
        /// logical coordinates of the previewed content; <paramref name="reveal"/> scrolls the first one into view.
        /// </summary>
        public void ShowSourceElement(IReadOnlyList<Rect> rects, string label, bool reveal)
        {
            _sourceRects = rects;
            _sourceLabel = label;
            LayoutSourceElement();
            if (reveal && rects.Count > 0 && _bitmap != null)
            {
                var r = rects[0];
                _zoomAnchor = null; // scrolled elsewhere
                _overlay.BringIntoView(new Rect(r.X * Zoom, r.Y * Zoom, Math.Max(2, r.Width * Zoom), Math.Max(2, r.Height * Zoom)));
            }
        }

        public void ClearSourceElement()
        {
            if (_sourceRects.Count == 0) return;
            _sourceRects = Array.Empty<Rect>();
            LayoutSourceElement();
        }

        private void LayoutSourceElement()
        {
            _sourceLayer.Children.Clear();
            for (var i = 0; i < _sourceRects.Count; i++)
            {
                var r = _sourceRects[i];
                // The selection frame is around the same element: it says it all (and has the name).
                if (_selection is Rect s && Math.Abs(s.X - r.X) + Math.Abs(s.Y - r.Y) + Math.Abs(s.Width - r.Width) + Math.Abs(s.Height - r.Height) < 1) continue;
                double left = r.X * Zoom, top = r.Y * Zoom, width = Math.Max(2, r.Width * Zoom), height = Math.Max(2, r.Height * Zoom);
                var fill = new Rectangle { Width = width, Height = height, Opacity = 0.12 };
                fill.SetResourceReference(Shape.FillProperty, EnvironmentColors.SystemHighlightBrushKey);
                var outline = new Rectangle { Width = width, Height = height, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 3, 2 } };
                outline.SetResourceReference(Shape.StrokeProperty, EnvironmentColors.SystemHighlightBrushKey);
                foreach (var shape in new[] { fill, outline })
                {
                    Canvas.SetLeft(shape, left);
                    Canvas.SetTop(shape, top);
                    _sourceLayer.Children.Add(shape);
                }
                if (i > 0 || _sourceLabel.Length == 0 || !ShowElementNames) continue;
                var label = new Border { Padding = new Thickness(3, 0, 3, 0), Opacity = 0.85, MaxWidth = LabelMaxWidth(width),
                    Child = new TextBlock { Text = _sourceLabel, FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis } };
                label.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.SystemHighlightBrushKey);
                ((TextBlock)label.Child).SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.SystemHighlightTextBrushKey);
                // Above the element, like the selection frame's label; inside its corner when there is no room above.
                Canvas.SetLeft(label, left);
                Canvas.SetTop(label, top >= 14 ? top - 14 : top);
                _sourceLayer.Children.Add(label);
            }
        }

        /// <summary>A name longer than its element is cut off ("…"), so that it does not cover what is next to it.</summary>
        private static double LabelMaxWidth(double elementWidth) => Math.Max(80, elementWidth);

        // ------------------------------------------------------------------ selected element: move and resize

        private enum DragMode { None, Move, East, South, SouthEast }

        private readonly Rectangle _selectionBody = new Rectangle { Fill = Brushes.Transparent, Cursor = Cursors.SizeAll, Visibility = Visibility.Collapsed,
            ToolTip = "Drag to move, drag a handle to resize, Esc to deselect" };
        private readonly Rectangle[] _handles =
        {
            new Rectangle { Width = 9, Height = 9, Cursor = Cursors.SizeWE, Visibility = Visibility.Collapsed },
            new Rectangle { Width = 9, Height = 9, Cursor = Cursors.SizeNS, Visibility = Visibility.Collapsed },
            new Rectangle { Width = 9, Height = 9, Cursor = Cursors.SizeNWSE, Visibility = Visibility.Collapsed },
        };
        private readonly Rectangle _ghost = new Rectangle { StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 3 }, Opacity = 0.9,
            Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        private Rect? _selection;        // in logical units of the previewed content
        private DragMode _drag;
        private Point _dragStart;         // on the screen, in device pixels: the preview may shift while dragging
        private bool _dragMoved;
        private PreviewClickAction _dragClick; // what the press does if it turns out to be a click, not a drag

        /// <summary>
        /// The selected element was dragged: by (dx, dy) in logical units, dropped at <c>drop</c>; <c>expect</c> is
        /// where its centre should be afterwards (to select it again).
        /// </summary>
        public event Action<double, double, Point, Point>? ElementMoveRequested;

        /// <summary>A handle of the selected element was dragged: its new width and/or height (null: unchanged).</summary>
        public event Action<double?, double?, Point>? ElementResizeRequested;

        private void InitializeSelection()
        {
            _overlay.Children.Add(_selectionBody);
            _overlay.Children.Add(_ghost);
            _ghost.SetResourceReference(Shape.StrokeProperty, EnvironmentColors.SystemHighlightBrushKey);
            var modes = new[] { DragMode.East, DragMode.South, DragMode.SouthEast };
            for (var i = 0; i < _handles.Length; i++)
            {
                var mode = modes[i];
                _handles[i].SetResourceReference(Shape.FillProperty, EnvironmentColors.SystemHighlightBrushKey);
                _handles[i].MouseLeftButtonDown += (s, e) => BeginDrag((UIElement)s, e, mode);
                _handles[i].MouseMove += OnSelectionDrag;
                _handles[i].MouseLeftButtonUp += EndDrag;
                _overlay.Children.Add(_handles[i]);
            }
            _selectionBody.MouseLeftButtonDown += (s, e) =>
            {
                _dragClick = RouteClick(true);
                if (_dragClick == PreviewClickAction.Select && ClickMode == PreviewClickMode.Interact && _bitmap != null)
                {
                    // Ctrl+Click selects what is under the mouse, also inside the current selection.
                    var (x, y) = ToAvaloniaPoint(e);
                    ElementPickRequested?.Invoke(this, new Point(x, y));
                    e.Handled = true;
                    return;
                }
                BeginDrag((UIElement)s, e, DragMode.Move);
            };
            _selectionBody.MouseMove += OnSelectionDrag;
            _selectionBody.MouseLeftButtonUp += EndDrag;
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape || _selection == null) return;
                if (_drag != DragMode.None)
                {
                    _drag = DragMode.None;
                    Mouse.Capture(null);
                    LayoutSelection();
                }
                else ClearHighlight();
                e.Handled = true;
            };
        }

        private void LayoutSelection()
        {
            _ghost.Visibility = Visibility.Collapsed;
            var visible = _selection != null ? Visibility.Visible : Visibility.Collapsed;
            _selectionBody.Visibility = visible;
            foreach (var handle in _handles) handle.Visibility = visible;
            if (_selection == null) return;
            var r = _selection.Value;
            double left = r.X * Zoom, top = r.Y * Zoom, width = Math.Max(2, r.Width * Zoom), height = Math.Max(2, r.Height * Zoom);
            Canvas.SetLeft(_selectionBody, left);
            Canvas.SetTop(_selectionBody, top);
            _selectionBody.Width = width;
            _selectionBody.Height = height;
            Canvas.SetLeft(_handles[0], left + width - 3); Canvas.SetTop(_handles[0], top + height / 2 - 4);   // east
            Canvas.SetLeft(_handles[1], left + width / 2 - 4); Canvas.SetTop(_handles[1], top + height - 3);   // south
            Canvas.SetLeft(_handles[2], left + width - 3); Canvas.SetTop(_handles[2], top + height - 3);       // south-east
        }

        private void BeginDrag(UIElement source, MouseButtonEventArgs e, DragMode mode)
        {
            if (_selection == null) return;
            _drag = mode;
            _dragMoved = false;
            _dragStart = ScreenPosition(e);
            Services.OutputLog.Write(LogVerbosity.Debug, $"Preview drag {mode} starts at {_dragStart}");
            _image.Focus(); // Esc cancels
            source.CaptureMouse();
            e.Handled = true;
        }

        private Point ScreenPosition(MouseEventArgs e) => PointToScreen(e.GetPosition(this));

        /// <summary>The selection as it would be if the drag ended at <paramref name="position"/> (screen pixels).</summary>
        private Rect Dragged(Point position, out double dx, out double dy)
        {
            var r = _selection!.Value;
            // Device pixels → WPF units (monitor scaling) → units of the previewed content (zoom).
            var scale = MonitorDpi / 96.0 * Zoom;
            dx = (position.X - _dragStart.X) / scale;
            dy = (position.Y - _dragStart.Y) / scale;
            switch (_drag)
            {
                case DragMode.Move: return new Rect(r.X + dx, r.Y + dy, r.Width, r.Height);
                case DragMode.East: return new Rect(r.X, r.Y, Math.Max(1, r.Width + dx), r.Height);
                case DragMode.South: return new Rect(r.X, r.Y, r.Width, Math.Max(1, r.Height + dy));
                default: return new Rect(r.X, r.Y, Math.Max(1, r.Width + dx), Math.Max(1, r.Height + dy));
            }
        }

        private void OnSelectionDrag(object sender, MouseEventArgs e)
        {
            if (_drag == DragMode.None || _selection == null || e.LeftButton != MouseButtonState.Pressed) return;
            var position = ScreenPosition(e);
            if (!_dragMoved && Math.Abs(position.X - _dragStart.X) + Math.Abs(position.Y - _dragStart.Y) < 4) return;
            _dragMoved = true;
            var r = Dragged(position, out _, out _);
            Canvas.SetLeft(_ghost, r.X * Zoom);
            Canvas.SetTop(_ghost, r.Y * Zoom);
            _ghost.Width = Math.Max(2, r.Width * Zoom);
            _ghost.Height = Math.Max(2, r.Height * Zoom);
            _ghost.Visibility = Visibility.Visible;
            e.Handled = true;
        }

        private void EndDrag(object sender, MouseButtonEventArgs e)
        {
            if (_drag == DragMode.None || _selection == null) return;
            var mode = _drag;
            var r = Dragged(ScreenPosition(e), out var dx, out var dy);
            Services.OutputLog.Write(LogVerbosity.Debug, $"Preview drag {mode}: from {_dragStart} to {ScreenPosition(e)}, moved {_dragMoved}, dpi {MonitorDpi}, zoom {Zoom:0.###} -> {dx:0.#}, {dy:0.#}");
            var position = e.GetPosition(_overlay); // where it was dropped, in the preview as it is laid out now
            _drag = DragMode.None;
            ((UIElement)sender).ReleaseMouseCapture();
            _ghost.Visibility = Visibility.Collapsed;
            e.Handled = true;
            if (!_dragMoved)
            {
                if (mode != DragMode.Move || _bitmap == null) return;
                var (x, y) = ToAvaloniaPoint(e);
                if (_dragClick == PreviewClickAction.Select)
                {
                    // Select: a click inside the selected element selects what is under the mouse (one of its children).
                    ElementPickRequested?.Invoke(this, new Point(x, y));
                    return;
                }
                // The click goes to the application, as if the frame were not there.
                SendPointer(e, PointerKind.Pressed, MouseButton.Left);
                SendPointer(e, PointerKind.Released, MouseButton.Left);
                if (ClickMode == PreviewClickMode.Interact) ElementClicked?.Invoke(this, new Point(x, y));
                return;
            }
            if (mode == DragMode.Move)
            {
                ElementMoveRequested?.Invoke(dx, dy, new Point(position.X / Zoom, position.Y / Zoom), new Point(r.X + r.Width / 2, r.Y + r.Height / 2));
            }
            else
            {
                var expect = new Point(r.X + Math.Min(r.Width, 8) / 2, r.Y + Math.Min(r.Height, 8) / 2);
                ElementResizeRequested?.Invoke(mode == DragMode.South ? (double?)null : r.Width, mode == DragMode.East ? (double?)null : r.Height, expect);
            }
        }

        /// <summary>Shows a short message in the toolbar for a few seconds.</summary>
        public void ShowNotice(string text)
        {
            _notice.Text = text;
            _notice.ToolTip = text;
            _noticeTimer.Stop();
            _noticeTimer.Start();
        }

        private void ApplyZoom(double zoom, Point? center = null)
        {
            if (IsFitMode) _zoomAnchor = null;
            if (Math.Abs(zoom - Zoom) < 0.001) return;
            if (!IsFitMode && _bitmap != null)
            {
                // The image only changes size when the host has rendered at the new zoom: RenderFrame scrolls.
                var viewport = center ?? new Point(_scroller.ViewportWidth / 2, _scroller.ViewportHeight / 2);
                // The mouse has not moved since the last step: still the same content point, even if it could not be
                // kept in place so far (the image is centered as long as there is nothing to scroll).
                if (!(center != null && _zoomAnchor is { } last && (last.Viewport - viewport).Length < 3))
                {
                    var p = _scroller.TranslatePoint(viewport, _image);
                    _zoomAnchor = (new Point(p.X / _shownZoom, p.Y / _shownZoom), viewport);
                }
                _zoomAnchorPending = true;
            }
            Zoom = zoom;
            ClearHighlight();
            LayoutSourceElement();
            _zoomCombo.ToolTip = $"Zoom {zoom * 100:0}% (Ctrl+Wheel)";
            ZoomChanged?.Invoke(this, zoom);
        }

        private void UpdateFitZoom()
        {
            if (!IsFitMode || _logicalSize == null) return;
            var size = _logicalSize.Value;
            const double padding = 8;
            var width = _scroller.ActualWidth - padding;
            var height = _scroller.ActualHeight - padding;
            if (width <= 0 || height <= 0 || size.Width <= 0 || size.Height <= 0) return;
            var fit = _fitKind == FitWidthZoomValue ? width / size.Width : Math.Min(width / size.Width, height / size.Height);
            var max = _fitKind == FitZoomValue ? 1 : MaxFitZoom;
            fit = Math.Max(MinFitZoom, Math.Min(max, Math.Floor(fit * 100) / 100));
            // Ignore tiny differences so that rounding can't make us bounce between two zoom levels.
            if (Math.Abs(fit - Zoom) >= 0.015) ApplyZoom(fit);
        }

        private void SelectZoomItem(double zoom)
        {
            _updatingCombos = true;
            try
            {
                var items = (IEnumerable<ComboItem<double>>)_zoomCombo.ItemsSource;
                _zoomCombo.SelectedItem = zoom <= FitZoomValue
                    ? items.First(i => i.Value == zoom)
                    : items.Where(i => i.Value > FitZoomValue).OrderBy(i => Math.Abs(i.Value - zoom)).First();
            }
            finally
            {
                _updatingCombos = false;
            }
        }

        public void SetTheme(PreviewerTheme theme)
        {
            _updatingCombos = true;
            try
            {
                _themeCombo.SelectedItem = ((IEnumerable<ComboItem<PreviewerTheme>>)_themeCombo.ItemsSource).First(i => i.Value == theme);
            }
            finally
            {
                _updatingCombos = false;
            }
        }

        /// <summary>Copies a frame into the displayed bitmap. UI thread only.</summary>
        public void RenderFrame(FrameMessage frame)
        {
            if (frame.Width <= 0 || frame.Height <= 0 || frame.Data.Length < frame.Stride * frame.Height) return;

            // The host renders at (monitor DPI × zoom); showing the bitmap at the monitor DPI maps one frame pixel to
            // one device pixel, i.e. the content appears at "zoom" logical size and stays crisp.
            var dpi = MonitorDpi;
            // Newer hosts report the scaling they rendered with; otherwise assume the one we requested.
            var renderDpi = frame.DpiX > 0 ? frame.DpiX : dpi * Zoom;
            // A large window may come at a lower scaling than requested (#8): stretch it to the requested size.
            var requestedDpi = frame.RequestedDpi > renderDpi ? frame.RequestedDpi : renderDpi;
            var bitmapDpi = dpi * renderDpi / requestedDpi;
            if (_bitmap == null || _bitmap.PixelWidth != frame.Width || _bitmap.PixelHeight != frame.Height || Math.Abs(_bitmap.DpiX - bitmapDpi) > 0.01)
            {
                _bitmap = new WriteableBitmap(frame.Width, frame.Height, bitmapDpi, bitmapDpi, PixelFormats.Pbgra32, null);
                _image.Source = _bitmap;
                RenderOptions.SetBitmapScalingMode(_image, requestedDpi > renderDpi ? BitmapScalingMode.HighQuality : BitmapScalingMode.NearestNeighbor);
            }

            var data = frame.Data;
            if (frame.Format == PixelFormat.Rgba8888)
            {
                data = (byte[])data.Clone();
                for (var i = 0; i + 3 < data.Length; i += 4)
                    (data[i], data[i + 2]) = (data[i + 2], data[i]);
            }
            else if (frame.Format != PixelFormat.Bgra8888)
            {
                return; // Rgb565 is never requested.
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), data, frame.Stride, 0);

            _logicalSize = new Size(frame.Width * 96.0 / renderDpi, frame.Height * 96.0 / renderDpi);
            UpdateFitZoom();
            _placeholder.Visibility = Visibility.Collapsed;
            _image.Visibility = Visibility.Visible;
            _shownZoom = requestedDpi / dpi;
            ScrollToZoomAnchor();
        }

        /// <summary>Scrolls so that the point that was zoomed at is where it was before (as far as there is room to scroll).</summary>
        private void ScrollToZoomAnchor()
        {
            if (!_zoomAnchorPending || !(_zoomAnchor is { } anchor)) return;
            _scroller.UpdateLayout(); // the new image size
            var now = _image.TranslatePoint(new Point(anchor.Content.X * _shownZoom, anchor.Content.Y * _shownZoom), _scroller);
            // Whole device pixels keep the image crisp.
            var pixel = 96.0 / MonitorDpi;
            _scroller.ScrollToHorizontalOffset(Math.Round((_scroller.HorizontalOffset + now.X - anchor.Viewport.X) / pixel) * pixel);
            _scroller.ScrollToVerticalOffset(Math.Round((_scroller.VerticalOffset + now.Y - anchor.Viewport.Y) / pixel) * pixel);
            // Fast wheel turns: frames of the zoom levels in between arrive first.
            if (Math.Abs(_shownZoom - Zoom) < 0.005) _zoomAnchorPending = false;
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            MonitorDpiChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                var index = Array.FindIndex(ZoomLevels, z => z >= Zoom - 0.001);
                if (index < 0) index = ZoomLevels.Length - 1;
                index = Math.Max(0, Math.Min(ZoomLevels.Length - 1, index + (e.Delta > 0 ? 1 : -1)));
                SetZoom(ZoomLevels[index], e.GetPosition(_scroller));
                e.Handled = true;
                return;
            }

            if (!_image.IsMouseOver) return;
            var (x, y) = ToAvaloniaPoint(e);
            InputEvent?.Invoke(this, new ScrollEventMessage
            {
                Modifiers = GetModifiers(),
                X = x,
                Y = y,
                DeltaY = e.Delta / 120.0,
            });
            e.Handled = true;
        }

        private enum PointerKind { Moved, Pressed, Released }

        private void SendPointer(MouseEventArgs e, PointerKind kind, MouseButton button = MouseButton.None)
        {
            if (_bitmap == null) return;
            var (x, y) = ToAvaloniaPoint(e);
            OutgoingMessage message = kind switch
            {
                PointerKind.Pressed => new PointerPressedEventMessage { Modifiers = GetModifiers(), X = x, Y = y, Button = button },
                PointerKind.Released => new PointerReleasedEventMessage { Modifiers = GetModifiers(), X = x, Y = y, Button = button },
                _ => new PointerMovedEventMessage { Modifiers = GetModifiers(), X = x, Y = y },
            };
            InputEvent?.Invoke(this, message);
        }

        /// <summary>WPF DIPs on the image → Avalonia logical coordinates (the image is shown at "zoom" logical size).</summary>
        private (double X, double Y) ToAvaloniaPoint(MouseEventArgs e)
        {
            var p = e.GetPosition(_image);
            return (p.X / Zoom, p.Y / Zoom);
        }

        private InputModifiers[] GetModifiers()
        {
            var result = new List<InputModifiers>();
            var keys = Keyboard.Modifiers;
            // Select: Alt is what passes a click on to the application, the application gets a plain click.
            if ((keys & ModifierKeys.Alt) != 0 && ClickMode == PreviewClickMode.Interact) result.Add(InputModifiers.Alt);
            if ((keys & ModifierKeys.Control) != 0) result.Add(InputModifiers.Control);
            if ((keys & ModifierKeys.Shift) != 0) result.Add(InputModifiers.Shift);
            if ((keys & ModifierKeys.Windows) != 0) result.Add(InputModifiers.Windows);
            if (Mouse.LeftButton == MouseButtonState.Pressed) result.Add(InputModifiers.LeftMouseButton);
            if (Mouse.RightButton == MouseButtonState.Pressed) result.Add(InputModifiers.RightMouseButton);
            if (Mouse.MiddleButton == MouseButtonState.Pressed) result.Add(InputModifiers.MiddleMouseButton);
            return result.ToArray();
        }

        private static MouseButton ToAvalonia(System.Windows.Input.MouseButton button) => button switch
        {
            System.Windows.Input.MouseButton.Left => MouseButton.Left,
            System.Windows.Input.MouseButton.Right => MouseButton.Right,
            System.Windows.Input.MouseButton.Middle => MouseButton.Middle,
            _ => MouseButton.None,
        };

        private static Button MakeButton(string content, string tooltip, Action onClick)
        {
            var button = new Button { Content = content, ToolTip = tooltip, Margin = new Thickness(2), Padding = new Thickness(6, 0, 6, 0), MinWidth = 26 };
            button.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
            button.Click += (_, __) => onClick();
            return button;
        }

        private sealed class ComboItem<T>
        {
            public ComboItem(T value, string text)
            {
                Value = value;
                Text = text;
            }

            public T Value { get; }
            public string Text { get; }
            public override string ToString() => Text;
        }
    }
}
