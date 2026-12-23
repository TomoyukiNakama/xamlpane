using System;
using System.ComponentModel;
using System.Linq;
using XamlPane.Previewer;
using Microsoft.VisualStudio.Shell;

namespace XamlPane
{
    /// <summary>What a XAML document shows: the official extension's Design / Split / Source views.</summary>
    public enum DocumentView
    {
        Split,
        Design,
        Source,
    }

    /// <summary>Horizontal: preview beside the text. Vertical: preview below (or above) the text.</summary>
    public enum SplitOrientation
    {
        Horizontal,
        Vertical,
    }

    public enum ZoomPreset
    {
        /// <summary>Shrinks the design to fit the pane, never enlarges it.</summary>
        Fit,
        FitWidth,
        FitAll,
        Zoom50,
        Zoom75,
        Zoom100,
        Zoom125,
        Zoom150,
        Zoom200,
    }

    public enum LogVerbosity
    {
        Debug,
        Information,
        Warning,
        None,
    }

    /// <summary>Tools → Options → XamlPane → Previewer. Mirrors AvaloniaRider's project settings page.</summary>
    public sealed class PreviewerOptions : DialogPage
    {
        public static readonly PreviewerOptions Defaults = new PreviewerOptions();

        [Category("General")]
        [DisplayName("Enable previewer")]
        [Description("Show the previewer next to .axaml files.")]
        [DefaultValue(true)]
        public bool Enabled { get; set; } = true;

        [Category("Layout")]
        [DisplayName("Default document view")]
        [Description("Split: text and preview. Design: preview only. Source: text only (the preview can be shown again from the strip at the edge).")]
        [DefaultValue(DocumentView.Split)]
        public DocumentView DefaultView { get; set; } = DocumentView.Split;

        [Category("Layout")]
        [DisplayName("Split orientation")]
        [Description("Horizontal: preview beside the text. Vertical: preview below the text.")]
        [DefaultValue(SplitOrientation.Horizontal)]
        public SplitOrientation Orientation { get; set; } = SplitOrientation.Horizontal;

        [Category("Layout")]
        [DisplayName("Swapped")]
        [Description("Put the preview before the text (left of it, or above it) instead of after it.")]
        [DefaultValue(false)]
        public bool Swapped { get; set; }

        [Category("Layout")]
        [DisplayName("Preview size (%)")]
        [Description("Share of the editor taken by the preview pane in split view, 10-90. Updated when you drag the splitter.")]
        [DefaultValue(45)]
        public int PaneSizePercent { get; set; } = 45;

        [Category("Layout")]
        [DisplayName("Default zoom")]
        [Description("Fit: shrink the design to fit the pane. FitWidth: scale it to the pane width. FitAll: scale it to fill the pane.")]
        [DefaultValue(ZoomPreset.Fit)]
        public ZoomPreset DefaultZoom { get; set; } = ZoomPreset.Fit;

        [Category("Editor")]
        [DisplayName("Show XAML diagnostics")]
        [Description("Underline unknown types, properties and values, bad Grid positions and similar problems in XAML, list them in the Error List and offer fixes and refactorings in the light bulb.")]
        [DefaultValue(true)]
        public bool ShowDiagnostics { get; set; } = true;

        [Category("Editor")]
        [DisplayName("Show breadcrumb bar")]
        [Description("Show the elements around the caret (and the Outline / Toolbox links) above the XAML editor. Takes effect for newly opened documents.")]
        [DefaultValue(true)]
        public bool ShowBreadcrumb { get; set; } = true;

        [Category("Editor")]
        [DisplayName("Show style indicators")]
        [Description("Show an \"S\" after elements that a style of the same document selects; its tooltip lists the styles. Takes effect for newly opened documents.")]
        [DefaultValue(true)]
        public bool ShowStyleIndicators { get; set; } = true;

        [Category("Editor")]
        [DisplayName("Sync preview and source")]
        [Description("Clicking an element in the preview selects its XAML in the editor, and the element at the caret is outlined in the preview.")]
        [DefaultValue(true)]
        public bool SyncPreviewWithSource { get; set; } = true;

        [Category("Editor")]
        [DisplayName("Click in preview")]
        [Description("Select: a click on the preview selects the element and its XAML, and the selected element can be moved and resized; the application does not get the click (Alt+Click passes one on, e.g. to open a tab). " +
                     "Interact: a click goes to the application, Ctrl+Click selects. The button in the preview's toolbar switches for the open document; this is what newly opened documents start with.")]
        [DefaultValue(PreviewClickMode.Select)]
        public PreviewClickMode ClickInPreview { get; set; } = PreviewClickMode.Select;

        [Category("Editor")]
        [DisplayName("Show element names in the preview")]
        [Description("Show the element's name at the corner of the outlines in the preview (the selected element and the element at the caret).")]
        [DefaultValue(true)]
        public bool ShowElementNames { get; set; } = true;

        [Category("Preview")]
        [DisplayName("Variants")]
        [Description("What the Variants view shows, as chosen in its Conditions menu: themes;sizes;large;languages (lists separated by commas).")]
        public string Variants { get; set; } = VariantSelection.Default.ToString();

        [Category("Editor")]
        [DisplayName("XAML colour scheme")]
        [Description("Colours of XAML documents. Editor: the colours of Visual Studio's WPF XAML editor as set in Fonts and Colors (\"XAML Name\", \"XAML Attribute\"...). Detailed: elements, properties, attached properties, " +
                     "events and directives each in their own colour. Classic: fixed colours like Visual Studio's XAML editor defaults.")]
        [DefaultValue(XamlPane.LanguageService.XamlColorScheme.Editor)]
        public XamlPane.LanguageService.XamlColorScheme ColorScheme
        {
            get => _colorScheme;
            set
            {
                if (_colorScheme == value) return;
                _colorScheme = value;
                // Open editors switch right away (whether set in Tools > Options or through automation).
                if (!ReferenceEquals(this, Defaults)) XamlPane.Language.XamlColorSchemeHost.OnOptionsChanged();
            }
        }

        private XamlPane.LanguageService.XamlColorScheme _colorScheme = XamlPane.LanguageService.XamlColorScheme.Editor;

        [Category("Editor")]
        [DisplayName("Show colour swatches")]
        [Description("Show a small colour swatch in front of colour values in XAML. Takes effect for newly opened documents.")]
        [DefaultValue(true)]
        public bool ShowColorSwatches { get; set; } = true;

        [Category("Editor")]
        [DisplayName("Rename the matching tag")]
        [Description("Renaming an element's opening tag renames its closing tag as you type, and the other way round.")]
        [DefaultValue(true)]
        public bool RenameMatchingTag { get; set; } = true;

        [Category("General")]
        [DisplayName("Minimum log verbosity")]
        [Description("What is written to the \"XamlPane\" output pane. Debug includes the preview host's own output. " +
                     "The log file in %TEMP%\\xamlpane always gets everything.")]
        [DefaultValue(LogVerbosity.Information)]
        public LogVerbosity LogVerbosity { get; set; } = LogVerbosity.Information;

        [Category("Process")]
        [DisplayName("Developer mode")]
        [Description("Show a \"Debug\" button that restarts the previewer and attaches the Visual Studio debugger to it, " +
                     "so breakpoints in the previewed app (App, design-time data, converters, controls) are hit.")]
        [DefaultValue(false)]
        public bool DeveloperMode { get; set; }

        [Category("Process")]
        [DisplayName("FPS limit")]
        [Description("Maximum preview frames per second; 0 = unlimited. Lower it to reduce the previewer's CPU usage, " +
                     "e.g. for designs with running animations.")]
        [DefaultValue(0)]
        public int FpsLimit { get; set; }

        [Category("Process")]
        [DisplayName("Use shadow copy")]
        [Description("Run the previewer from a copy of the output directory so it never locks your build output. " +
                     "When disabled, the previewer is stopped for the duration of each build.")]
        [DefaultValue(true)]
        public bool UseShadowCopy { get; set; } = true;

        [Category("Process")]
        [DisplayName("Shadow copy folder")]
        [Description("Where the shadow copies are created (environment variables such as %LOCALAPPDATA% are expanded). " +
                     "Empty: %TEMP%\xamlpane-previewer-shadow. Change it when a security policy forbids running code from %TEMP%.")]
        [DefaultValue("")]
        public string ShadowCopyFolder { get; set; } = "";

        [Category("Process")]
        [DisplayName("Working directory")]
        [Description("OutputDirectory: the runnable project's $(TargetDir). SolutionDirectory: the folder of the .sln.")]
        [DefaultValue(WorkingDirectoryKind.OutputDirectory)]
        public WorkingDirectoryKind WorkingDirectory { get; set; } = WorkingDirectoryKind.OutputDirectory;

        [Category("Theme")]
        [DisplayName("Default theme")]
        [Description("Theme variant injected into previewed documents by default.")]
        [DefaultValue(PreviewerTheme.None)]
        public PreviewerTheme DefaultTheme { get; set; } = PreviewerTheme.None;

        [Category("Theme")]
        [DisplayName("Applicable root elements")]
        [Description("Comma-separated root element names the theme is injected into.")]
        [DefaultValue("Window,UserControl")]
        public string ThemeApplicableTags { get; set; } = "Window,UserControl";

        [Category("Theme")]
        [DisplayName("Light theme style")]
        public string LightThemeStyle { get; set; } = ThemeInjectionSettings.DefaultLightThemeStyle;

        [Category("Theme")]
        [DisplayName("Dark theme style")]
        public string DarkThemeStyle { get; set; } = ThemeInjectionSettings.DefaultDarkThemeStyle;

        public ThemeInjectionSettings CreateThemeSettings(PreviewerTheme theme) => new ThemeInjectionSettings
        {
            Theme = theme,
            ApplicableTags = (ThemeApplicableTags ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToArray(),
            LightThemeStyle = LightThemeStyle,
            DarkThemeStyle = DarkThemeStyle,
        };
    }

    public enum WorkingDirectoryKind
    {
        OutputDirectory,
        SolutionDirectory,
    }
}
