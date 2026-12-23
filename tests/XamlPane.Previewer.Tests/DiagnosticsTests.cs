using XamlPane.LanguageService;
using XamlPane.LanguageService.Metadata;
using Xunit;
using Xunit.Abstractions;

namespace XamlPane.Previewer.Tests;

/// <summary>Diagnostics, quick fixes and refactorings against the real assemblies of samples/SampleApp.</summary>
public class DiagnosticsTests
{
    private const string Head =
        "<UserControl xmlns=\"https://github.com/avaloniaui\"\n" +
        "             xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"\n" +
        "             xmlns:vm=\"using:SampleApp.ViewModels\"\n" +
        "             x:Class=\"SampleApp.Views.DemoView\"\n" +
        "             x:DataType=\"vm:MainViewModel\">\n";

    private const string Tail = "</UserControl>\n";

    private static readonly Lazy<(XamlMetadata Metadata, string SampleDir)> Sample = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
        var sample = Path.Combine(dir!.FullName, "samples", "SampleApp");
        var bin = Path.Combine(sample, "bin", "Debug", "net8.0");
        return (File.Exists(Path.Combine(bin, "SampleApp.dll")) ? MetadataLoader.Load(bin) : XamlMetadata.Empty, sample);
    });

    private readonly ITestOutputHelper _out;
    public DiagnosticsTests(ITestOutputHelper output) => _out = output;

    private static bool Available => Sample.Value.Metadata.FindType("Avalonia.Controls.Button") != null;
    private static XamlLanguageService Service => new(Sample.Value.Metadata);

    private static string Apply(string text, CodeAction action)
    {
        foreach (var edit in action.Edits.OrderByDescending(e => e.Offset))
            text = text.Remove(edit.Offset, edit.Length).Insert(edit.Offset, edit.Text);
        return text;
    }

    /// <summary>The single diagnostic of a document body, as "CODE severity 'squiggled text'".</summary>
    private XamlDiagnostic Single(string body, out string text)
    {
        text = Head + body + Tail;
        var diagnostics = Service.GetDiagnostics(text);
        foreach (var d in diagnostics) _out.WriteLine($"{d.Code} {d.Severity} '{text.Substring(d.Start, d.Length)}': {d.Message}");
        return Assert.Single(diagnostics);
    }

    private static string Squiggle(string text, XamlDiagnostic d) => text.Substring(d.Start, d.Length);

    [Fact]
    public void SampleDocuments_HaveNoDiagnostics()
    {
        if (!Available) { _out.WriteLine("SKIPPED: build samples/SampleApp first."); return; }
        foreach (var file in Directory.GetFiles(Sample.Value.SampleDir, "*.axaml", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) || file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) continue;
            var text = File.ReadAllText(file);
            var diagnostics = Service.GetDiagnostics(text);
            foreach (var d in diagnostics) _out.WriteLine($"{Path.GetFileName(file)}: {d.Code} '{text.Substring(d.Start, d.Length)}' {d.Message}");
            Assert.Empty(diagnostics);
        }
    }

    [Fact]
    public void UnknownTypesAndMembers()
    {
        if (!Available) return;
        var d = Single("  <Buton Content=\"a\"></Buton>\n", out var text);
        Assert.Equal((XamlLanguageService.UnknownType, DiagnosticSeverity.Error, "Buton"), (d.Code, d.Severity, Squiggle(text, d)));
        Assert.Contains("<Button Content=\"a\"></Button>", Apply(text, d.Fixes.First(f => f.Title == "Change to 'Button'")));

        d = Single("  <TextBlock Foregroud=\"Red\" />\n", out text);
        Assert.Equal((XamlLanguageService.UnknownMember, "Foregroud"), (d.Code, Squiggle(text, d)));
        Assert.Contains("<TextBlock Foreground=\"Red\" />", Apply(text, d.Fixes[0]));

        d = Single("  <Grid><Button Grid.Rwo=\"1\" /></Grid>\n", out text);
        Assert.Equal((XamlLanguageService.UnknownAttachedProperty, "Rwo"), (d.Code, Squiggle(text, d)));
        Assert.Contains("Grid.Row=\"1\"", Apply(text, d.Fixes[0]));

        d = Single("  <Grid><Grid.RowDefinitons /></Grid>\n", out text);
        Assert.Equal((XamlLanguageService.UnknownMember, "RowDefinitons"), (d.Code, Squiggle(text, d)));

        // Attached properties on an element from another namespace are still looked up in the default one.
        Assert.Empty(Service.GetDiagnostics(Head.Replace("xmlns:vm=", "xmlns:c=\"using:SampleApp.Controls\" xmlns:vm=") +
            "  <Grid><c:Badge Grid.Row=\"0\" ToolTip.Tip=\"x\" c:Badge.Level=\"2\" /></Grid>\n" + Tail));

        // Events, attached properties used through another owner, style classes and design-time attributes are fine.
        Assert.Empty(Service.GetDiagnostics(Head + "  <Button Click=\"OkButton_Click\" TextBlock.FontSize=\"12\" Classes.big=\"{Binding IsBusy}\" ToolTip.Tip=\"x\" />\n" + Tail));
    }

    [Fact]
    public void Values()
    {
        if (!Available) return;
        var d = Single("  <Button HorizontalAlignment=\"Centre\" />\n", out var text);
        Assert.Equal((XamlLanguageService.InvalidValue, "Centre"), (d.Code, Squiggle(text, d)));
        Assert.Contains("HorizontalAlignment=\"Center\"", Apply(text, d.Fixes[0]));

        d = Single("  <Button IsEnabled=\"Yes\" />\n", out text);
        Assert.Equal(XamlLanguageService.InvalidValue, d.Code);

        Assert.Empty(Service.GetDiagnostics(Head + "  <Button HorizontalAlignment=\"center\" IsEnabled=\"{Binding IsBusy}\" IsVisible=\"false\" />\n" + Tail));
    }

    [Fact]
    public void Prefixes()
    {
        if (!Available) return;
        var d = Single("  <controls:Badge />\n", out var text);
        Assert.Equal((XamlLanguageService.UnknownPrefix, "controls"), (d.Code, Squiggle(text, d)));
        var fixedText = Apply(text, d.Fixes.Single());
        Assert.Contains("x:DataType=\"vm:MainViewModel\"\n             xmlns:controls=\"using:SampleApp.Controls\">", fixedText);
        Assert.Empty(Service.GetDiagnostics(fixedText));

        // A user type written without its prefix.
        d = Single("  <Badge />\n", out text);
        Assert.Equal(XamlLanguageService.UnknownType, d.Code);
        fixedText = Apply(text, d.Fixes.Single(f => f.Title.StartsWith("Use 'controls:Badge'")));
        Assert.Contains("<controls:Badge />", fixedText);
        Assert.Empty(Service.GetDiagnostics(fixedText));
    }

    [Fact]
    public void BindingPaths()
    {
        if (!Available) return;
        var d = Single("  <TextBlock Text=\"{Binding Person.Nme}\" />\n", out var text);
        Assert.Equal((XamlLanguageService.UnknownBindingMember, DiagnosticSeverity.Warning, "Nme"), (d.Code, d.Severity, Squiggle(text, d)));
        Assert.Contains("{Binding Person.Name}", Apply(text, d.Fixes[0]));

        d = Single("  <TextBlock Text=\"{Binding Path=Titel, Mode=OneWay}\" />\n", out text);
        Assert.Equal("Titel", Squiggle(text, d));

        // A command bound straight to a method of the data context.
        Assert.Empty(Service.GetDiagnostics(Head + "  <Button Command=\"{Binding AddPerson}\" />\n" + Tail));

        // Other sources and the data template's own type.
        Assert.Empty(Service.GetDiagnostics(Head +
            "  <TextBlock x:Name=\"A\" Text=\"{Binding Whatever, ElementName=B}\" />\n" +
            "  <ListBox><ListBox.ItemTemplate><DataTemplate x:DataType=\"vm:PersonViewModel\"><TextBlock Text=\"{Binding Age}\" /></DataTemplate></ListBox.ItemTemplate></ListBox>\n" +
            "  <ListBox><ListBox.ItemTemplate><DataTemplate><TextBlock Text=\"{Binding Unknown}\" /></DataTemplate></ListBox.ItemTemplate></ListBox>\n" + Tail));
    }

    [Fact]
    public void GridAndLayoutProperties()
    {
        if (!Available) return;
        var d = Single("  <Grid RowDefinitions=\"Auto,*\"><Button Grid.Row=\"2\" /></Grid>\n", out var text);
        Assert.Equal((XamlLanguageService.GridOutOfRange, DiagnosticSeverity.Warning, "2"), (d.Code, d.Severity, Squiggle(text, d)));

        d = Single("  <Grid><Grid.ColumnDefinitions><ColumnDefinition /><ColumnDefinition /></Grid.ColumnDefinitions><Button Grid.Column=\"1\" Grid.ColumnSpan=\"2\" /></Grid>\n", out text);
        Assert.Equal(XamlLanguageService.GridOutOfRange, d.Code);

        d = Single("  <StackPanel><Button Grid.Row=\"1\" Content=\"a\" /></StackPanel>\n", out text);
        Assert.Equal((XamlLanguageService.MisplacedAttachedProperty, DiagnosticSeverity.Information), (d.Code, d.Severity));
        Assert.Contains("<StackPanel><Button Content=\"a\" /></StackPanel>", Apply(text, d.Fixes[0]));

        // No definitions: nothing to compare with. Inside a Grid in a DockPanel: fine.
        Assert.Empty(Service.GetDiagnostics(Head + "  <DockPanel><Grid DockPanel.Dock=\"Top\"><Button Grid.Row=\"3\" /></Grid></DockPanel>\n" + Tail));
    }

    [Fact]
    public void DefaultValues_AreRedundant_AndCanBeRemovedTogether()
    {
        const string text = """
            <UserControl xmlns="https://github.com/avaloniaui">
              <UserControl.Styles>
                <Style Selector="Button">
                  <Setter Property="Opacity" Value="0.5" />
                </Style>
              </UserControl.Styles>
              <Grid RowDefinitions="Auto,*">
                <StackPanel Grid.Row="0" Orientation="Vertical" Spacing="4">
                  <TextBlock Text="a" IsVisible="True" TextWrapping="NoWrap" />
                  <Button Content="b" Opacity="1" IsEnabled="True" />
                </StackPanel>
                <Border Grid.Row="1" Grid.ColumnSpan="1" />
              </Grid>
            </UserControl>
            """;
        var diagnostics = Service.GetDiagnostics(text).Where(d => d.Code == XamlLanguageService.RedundantValue).ToList();
        Assert.Equal(new[] { "Grid.Row=\"0\"", "Orientation=\"Vertical\"", "IsVisible=\"True\"", "TextWrapping=\"NoWrap\"", "IsEnabled=\"True\"", "Grid.ColumnSpan=\"1\"" },
            diagnostics.Select(d => Squiggle(text, d)));
        // Opacity="1" on the Button is not reported: a style sets Opacity, the attribute may be there to win over it.
        Assert.All(diagnostics, d => Assert.Equal(DiagnosticSeverity.Information, d.Severity));
        Assert.Contains("is the default value", diagnostics[0].Message);

        var all = diagnostics[0].Fixes.Single(f => f.Title == "Remove all 6 redundant values in the document");
        var result = Apply(text, all);
        Assert.Contains("<StackPanel Spacing=\"4\">", result);
        Assert.Contains("<TextBlock Text=\"a\" />", result);
        Assert.Contains("<Button Content=\"b\" Opacity=\"1\" />", result);
        Assert.Contains("<Border Grid.Row=\"1\" />", result);
        Assert.Empty(Service.GetDiagnostics(result).Where(d => d.Code == XamlLanguageService.RedundantValue));
    }

    [Fact]
    public void Tokens_ClassifyTheWholeDocument()
    {
        const string text = """
            <?xml version="1.0"?>
            <UserControl xmlns="https://github.com/avaloniaui"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         xmlns:controls="using:SampleApp.Controls"
                         x:Class="SampleApp.Views.DemoView">
              <!-- a
                   comment -->
              <Grid.RowDefinitions />
              <Button Grid.Row="1" Content="OK" Click="OnClick" Tag="{Binding Name, Mode=OneWay}" />
              <controls:Badge Text="b"
            </UserControl>
            """;
        var tokens = Service.GetTokens(text);
        string Of(XamlTokenKind kind) => string.Join("|", tokens.Where(t => t.Kind == kind).Select(t => text.Substring(t.Start, t.Length)));

        Assert.Equal("UserControl|Grid|Button|Grid|controls:Badge|UserControl".Replace("controls:", ""), Of(XamlTokenKind.ElementName));
        Assert.Equal("controls:", Of(XamlTokenKind.Prefix).Replace("x:|", "").Replace("x:", ""));
        Assert.Equal(".RowDefinitions|Content|Tag|Text", Of(XamlTokenKind.PropertyName));
        Assert.Equal(".Row", Of(XamlTokenKind.AttachedPropertyName));
        Assert.Equal("Click", Of(XamlTokenKind.EventName));
        Assert.Equal("<?xml version=\"1.0\"?>|xmlns|xmlns:x|xmlns:controls|Class", Of(XamlTokenKind.Directive));
        Assert.Equal("Binding", Of(XamlTokenKind.ExtensionName));
        Assert.Equal("Mode", Of(XamlTokenKind.ParameterName));
        Assert.Equal("Name|OneWay", Of(XamlTokenKind.ParameterValue));
        Assert.Contains("\"OK\"", Of(XamlTokenKind.Value));
        Assert.Contains("\"OnClick\"", Of(XamlTokenKind.Value));
        Assert.StartsWith("<!-- a", Of(XamlTokenKind.Comment));
        Assert.EndsWith("comment -->", Of(XamlTokenKind.Comment));
        // In document order, without overlaps; an unfinished tag does not swallow what follows it.
        for (var i = 1; i < tokens.Count; i++) Assert.True(tokens[i].Start >= tokens[i - 1].Start + tokens[i - 1].Length, $"token {i} overlaps");
        Assert.Equal("</", text.Substring(tokens[^3].Start, tokens[^3].Length));

        // Every scheme has a colour for every kind, for dark and for light backgrounds.
        foreach (var scheme in new[] { XamlColorScheme.Detailed, XamlColorScheme.Classic })
        {
            foreach (var dark in new[] { true, false })
            {
                var colors = XamlColorSchemes.Get(scheme, dark);
                Assert.All(Enum.GetValues<XamlTokenKind>(), kind => Assert.Matches("^#[0-9A-F]{6}$", colors[kind]));
            }
        }
        Assert.Empty(XamlColorSchemes.Get(XamlColorScheme.Editor, true));
    }

    [Fact]
    public void DefaultValues_AreKept_WhenAStyleOfAnotherFileSetsTheProperty()
    {
        // A solution folder with the application's styles in one project and the view in another.
        var root = Path.Combine(Path.GetTempPath(), "xamlpane-tests", "styles-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(Path.Combine(root, "App", "bin"));
        Directory.CreateDirectory(Path.Combine(root, "Views", "Pages"));
        try
        {
            File.WriteAllText(Path.Combine(root, "All.sln"), "");
            File.WriteAllText(Path.Combine(root, "Views", "Views.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(root, "App", "App.axaml"), """
                <Application xmlns="https://github.com/avaloniaui">
                  <Application.Styles>
                    <Style Selector="TextBlock.muted">
                      <Setter Property="IsVisible" Value="False" />
                    </Style>
                  </Application.Styles>
                </Application>
                """);
            File.WriteAllText(Path.Combine(root, "App", "bin", "Copy.axaml"), "<Style><Setter Property=\"IsEnabled\" Value=\"False\" /></Style>"); // build output: ignored
            var view = Path.Combine(root, "Views", "Pages", "Page.axaml");
            const string text = """
                <UserControl xmlns="https://github.com/avaloniaui">
                  <StackPanel>
                    <TextBlock Classes="muted" Text="a" IsVisible="True" IsEnabled="True" />
                  </StackPanel>
                </UserControl>
                """;
            File.WriteAllText(view, text);

            var scanner = ProjectStyleScanner.ForDocument(view);
            Assert.Equal(new[] { "IsVisible" }, scanner.Get());
            var service = new XamlLanguageService(Sample.Value.Metadata) { StyledElsewhere = scanner.Get };
            // IsVisible="True" overrides the application's style: only IsEnabled="True" is redundant.
            Assert.Equal(new[] { "IsEnabled=\"True\"" }, service.GetDiagnostics(text).Where(d => d.Code == XamlLanguageService.RedundantValue).Select(d => Squiggle(text, d)));
            // Without that knowledge both are reported.
            Assert.Equal(2, Service.GetDiagnostics(text).Count(d => d.Code == XamlLanguageService.RedundantValue));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Placement_PutsAControlWhereItWasDropped()
    {
        const string text = """
            <UserControl xmlns="https://github.com/avaloniaui">
              <Grid RowDefinitions="Auto,*">
                <StackPanel>
                  <TextBlock Text="a" />
                  <Button Content="b" />
                </StackPanel>
                <Border Grid.Row="1" />
                <WrapPanel Grid.Row="1" />
              </Grid>
            </UserControl>
            """;
        string Place(string onto, string type, out ElementPlacement placement)
        {
            placement = Service.CreateElementPlacement(text, text.IndexOf(onto, StringComparison.Ordinal), type);
            return placement.Action == null ? text : Apply(text, placement.Action);
        }

        // Onto a child of a panel: right after that child.
        var result = Place("<TextBlock", "Avalonia.Controls.CheckBox", out var p);
        Assert.Contains("      <TextBlock Text=\"a\" />\n      <CheckBox />\n      <Button Content=\"b\" />", result.Replace("\r\n", "\n"));
        Assert.Equal("CheckBox added to StackPanel, after TextBlock", p.Message);
        Assert.StartsWith("<CheckBox />", result.Substring(p.NewElementOffset));

        // Onto the panel itself (its empty area): as its last child.
        result = Place("<StackPanel", "Avalonia.Controls.Slider", out p);
        Assert.Contains("      <Button Content=\"b\" />\n      <Slider />\n    </StackPanel>", result.Replace("\r\n", "\n"));
        Assert.StartsWith("<Slider />", result.Substring(p.NewElementOffset));

        // An empty self-closing panel is opened up.
        result = Place("<WrapPanel", "Avalonia.Controls.Button", out p);
        Assert.Contains("    <WrapPanel Grid.Row=\"1\">\n      <Button />\n    </WrapPanel>", result.Replace("\r\n", "\n"));
        Assert.StartsWith("<Button />", result.Substring(p.NewElementOffset));

        // An empty Border (a decorator inside a Grid): the Grid is the nearest panel, so it goes after the Border.
        result = Place("<Border", "Avalonia.Controls.TextBox", out p);
        Assert.Contains("    <Border Grid.Row=\"1\" />\n    <TextBox />", result.Replace("\r\n", "\n"));

        // A control of the project gets its namespace declared.
        result = Place("<Button", "SampleApp.Controls.Badge", out p);
        Assert.Contains("xmlns:controls=\"using:SampleApp.Controls\"", result);
        Assert.Contains("      <Button Content=\"b\" />\n      <controls:Badge />", result.Replace("\r\n", "\n"));
        Assert.StartsWith("<controls:Badge />", result.Substring(p.NewElementOffset));

        // No panel around, the element is an empty content control: it becomes the content.
        const string empty = "<UserControl xmlns=\"https://github.com/avaloniaui\">\n</UserControl>";
        var content = Service.CreateElementPlacement(empty, 0, "Avalonia.Controls.Grid");
        Assert.Equal("<UserControl xmlns=\"https://github.com/avaloniaui\">\n  <Grid />\n</UserControl>", Apply(empty, content.Action!).Replace("\r\n", "\n"));
        Assert.Equal("Grid added as the content of UserControl", content.Message);

        // ... but not a second one.
        const string full = "<UserControl xmlns=\"https://github.com/avaloniaui\">\n  <TextBlock />\n</UserControl>";
        var none = Service.CreateElementPlacement(full, full.IndexOf("<TextBlock", StringComparison.Ordinal), "Avalonia.Controls.Button");
        Assert.Null(none.Action);
        Assert.Contains("no panel around TextBlock", none.Message);
    }

    [Fact]
    public void Styles_Setters_Keys_AndDuplicateAttributes()
    {
        const string text = """
            <UserControl xmlns="https://github.com/avaloniaui"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         xmlns:controls="using:SampleApp.Controls">
              <UserControl.Resources>
                <SolidColorBrush x:Key="Accent" Color="Red" />
                <SolidColorBrush x:Key="Accent" Color="Blue" />
                <ControlTheme x:Key="T" TargetType="{x:Type Button}">
                  <Setter Property="Backgroud" Value="Red" />
                </ControlTheme>
              </UserControl.Resources>
              <UserControl.Styles>
                <Style Selector="StackPanel > Buton.primary:pointerover">
                  <Setter Property="Opacity" Value="1" />
                </Style>
                <Style Selector="TextBlock.title">
                  <Setter Property="FontSize" Value="20" />
                  <Setter Property="Contnt" Value="x" />
                  <Setter Property="Grid.Row" Value="1" />
                </Style>
                <Style Selector="controls|Badge[Text=a] /template/ TextBlock:nth-child(2n+1), :is(Button).x">
                  <Setter Property="NoSuchThing" Value="1" />
                </Style>
                <Style Selector="controls|Bage">
                  <Setter Property="Opacity" Value="1" />
                </Style>
              </UserControl.Styles>
              <TextBlock Text="a" Text="b" />
            </UserControl>
            """;
        var diagnostics = Service.GetDiagnostics(text).Where(d => d.Code is "XP011" or "XP013" or "XP014" or "XP015").ToList();
        Assert.Equal(new[]
        {
            ("XP013", "Accent"),       // the second brush with the same key
            ("XP011", "Backgroud"),    // ControlTheme TargetType Button
            ("XP015", "Buton"),        // a type in a selector
            ("XP011", "Contnt"),       // TextBlock has no such property (Grid.Row, attached, is left alone)
            ("XP015", "Bage"),         // with a namespace prefix; the complicated selector above gives nothing
            ("XP014", "Text"),         // set twice
        }, diagnostics.Select(d => (d.Code, Squiggle(text, d))));

        Assert.Contains("already used by the SolidColorBrush on line 5", diagnostics[0].Message);
        Assert.Equal(DiagnosticSeverity.Error, diagnostics[0].Severity);
        Assert.Equal("Change to 'Background'", diagnostics[1].Fixes[0].Title);
        Assert.Contains("Selector=\"StackPanel > Button.primary:pointerover\"", Apply(text, diagnostics[2].Fixes.Single(f => f.Title == "Change to 'Button'")));
        Assert.Equal(DiagnosticSeverity.Warning, diagnostics[3].Severity);
        Assert.Contains("'TextBlock' (selected by 'TextBlock.title') has no property 'Contnt'", diagnostics[3].Message);
        Assert.Contains("Selector=\"controls|Badge\"", Apply(text, diagnostics[4].Fixes.Single(f => f.Title == "Change to 'Badge'")));
        Assert.Contains("<TextBlock Text=\"a\" />", Apply(text, diagnostics[5].Fixes.Single()));
    }

    [Fact]
    public void Design_MoveAndResize()
    {
        const string text = """
            <UserControl xmlns="https://github.com/avaloniaui">
              <Grid>
                <Canvas>
                  <Rectangle Canvas.Left="10" Width="20" />
                  <Ellipse Canvas.Right="5" Canvas.Top="4" />
                </Canvas>
                <StackPanel>
                  <TextBlock Text="a" />
                  <Border>
                    <TextBlock Text="in a border" />
                  </Border>
                  <Button Content="c" />
                </StackPanel>
                <Button Content="plain" />
                <Button Content="margin" Margin="4" />
                <Button Content="bound" Margin="{StaticResource M}" Width="{Binding W}" />
              </Grid>
            </UserControl>
            """;
        int At(string marker) => text.IndexOf(marker, StringComparison.Ordinal);
        string Run(ElementPlacement p) => p.Action == null ? "(" + p.Message + ")" : Apply(text, p.Action).Replace("\r\n", "\n");

        // In a Canvas: Canvas.Left/Top, or Right/Bottom when that is what positions the element.
        Assert.Equal(MoveKind.Canvas, Service.GetMoveKind(text, At("<Rectangle")));
        var moved = Service.CreateMove(text, At("<Rectangle"), 15.4, -3);
        Assert.Contains("<Rectangle Canvas.Left=\"25\" Width=\"20\" Canvas.Top=\"-3\" />", Run(moved));
        Assert.Equal("Rectangle: Canvas.Left 25, Canvas.Top -3", moved.Message);
        Assert.Contains("<Ellipse Canvas.Right=\"-5\" Canvas.Top=\"6\" />", Run(Service.CreateMove(text, At("<Ellipse"), 10, 2)));

        // In a StackPanel: another place among the children. Dropped onto something inside a sibling counts as that sibling.
        Assert.Equal(MoveKind.Reorder, Service.GetMoveKind(text, At("<TextBlock Text=\"a\"")));
        var reordered = Service.CreateMove(text, At("<TextBlock Text=\"a\""), 0, 40, At("<TextBlock Text=\"in a border\""), afterTarget: true);
        var after = Run(reordered);
        Assert.Contains("    <StackPanel>\n      <Border>\n        <TextBlock Text=\"in a border\" />\n      </Border>\n      <TextBlock Text=\"a\" />\n      <Button Content=\"c\" />\n    </StackPanel>", after);
        Assert.Equal("TextBlock moved after Border", reordered.Message);
        Assert.StartsWith("<TextBlock Text=\"a\" />", Apply(text, reordered.Action!).Substring(reordered.NewElementOffset));
        var before = Service.CreateMove(text, At("<Button Content=\"c\""), 0, -80, At("<TextBlock Text=\"a\""), afterTarget: false);
        Assert.Contains("    <StackPanel>\n      <Button Content=\"c\" />\n      <TextBlock Text=\"a\" />\n      <Border>", Run(before));
        Assert.StartsWith("<Button Content=\"c\" />", Apply(text, before.Action!).Substring(before.NewElementOffset));
        Assert.Null(Service.CreateMove(text, At("<TextBlock Text=\"a\""), 0, 5).Action);                        // not dropped on a sibling
        Assert.Null(Service.CreateMove(text, At("<Border>"), 0, 5, At("<TextBlock Text=\"a\""), true).Action);  // already right after it

        // Anywhere else: the Margin is shifted (left/top grow, right/bottom shrink).
        Assert.Equal(MoveKind.Margin, Service.GetMoveKind(text, At("<Button Content=\"plain\"")));
        Assert.Contains("<Button Content=\"plain\" Margin=\"10,-4,-10,4\" />", Run(Service.CreateMove(text, At("<Button Content=\"plain\""), 10, -4)));
        Assert.Contains("<Button Content=\"margin\" Margin=\"9,4,-1,4\" />", Run(Service.CreateMove(text, At("<Button Content=\"margin\""), 5, 0)));
        // Moving back to nothing removes the attribute again.
        var shifted = Run(Service.CreateMove(text, At("<Button Content=\"plain\""), 10, -4));
        var back = Service.CreateMove(shifted, shifted.IndexOf("<Button Content=\"plain\"", StringComparison.Ordinal), -10, 4);
        Assert.Contains("<Button Content=\"plain\" />", Apply(shifted, back.Action!));
        Assert.Contains("is not a plain value", Run(Service.CreateMove(text, At("<Button Content=\"bound\""), 5, 5)));

        // Resize: Width and Height, whole numbers; bound values and the root are left alone.
        var resized = Service.CreateResize(text, At("<Rectangle"), 31.6, 12);
        Assert.Contains("<Rectangle Canvas.Left=\"10\" Width=\"32\" Height=\"12\" />", Run(resized));
        Assert.Equal("Rectangle: Width 32, Height 12", resized.Message);
        Assert.Contains("<Button Content=\"plain\" Height=\"40\" />", Run(Service.CreateResize(text, At("<Button Content=\"plain\""), null, 40)));
        Assert.Contains("is bound", Run(Service.CreateResize(text, At("<Button Content=\"bound\""), 50, null)));
        Assert.Contains("d:DesignWidth", Run(Service.CreateResize(text, 0, 50, 50)));
        Assert.Equal(MoveKind.None, Service.GetMoveKind(text, 0));
    }

    [Fact]
    public void DuplicateNames_AndRedundantValues()
    {
        if (!Available) return;
        var d = Single("  <Button x:Name=\"Ok\" />\n  <Button Name=\"Ok\" />\n", out var text);
        Assert.Equal((XamlLanguageService.DuplicateName, "Ok"), (d.Code, Squiggle(text, d)));

        d = Single(
            "  <StackPanel>\n" +
            "    <StackPanel.Styles>\n" +
            "      <Style Selector=\"Button\"><Setter Property=\"Margin\" Value=\"4\" /></Style>\n" +
            "    </StackPanel.Styles>\n" +
            "    <Button Margin=\"4\" Content=\"a\" />\n" +
            "    <Button Margin=\"8\" Content=\"b\" />\n" +
            "  </StackPanel>\n", out text);
        Assert.Equal((XamlLanguageService.RedundantValue, DiagnosticSeverity.Information, "Margin=\"4\""), (d.Code, d.Severity, Squiggle(text, d)));
        Assert.Contains("    <Button Content=\"a\" />\n", Apply(text, d.Fixes[0]));
    }

    [Fact]
    public void Refactoring_ExtractStyle()
    {
        if (!Available) return;
        var text = Head +
                   "  <StackPanel>\n" +
                   "    <Button Margin=\"4\" Padding=\"8,2\" Content=\"a\" />\n" +
                   "    <Button Margin=\"4\" Padding=\"8,2\" Content=\"b\" />\n" +
                   "    <Button Margin=\"4\"\n            Padding=\"8,2\" Content=\"c\" />\n" +
                   "  </StackPanel>\n" + Tail;
        var action = Assert.Single(Service.GetCodeActions(text, text.IndexOf("<Button", StringComparison.Ordinal) + 3, 0), a => a.IsRefactoring);
        Assert.Equal("Extract 2 shared properties of 3 Button elements into a style", action.Title);
        var result = Apply(text, action);
        _out.WriteLine(result);
        Assert.Contains(
            "  <StackPanel>\n" +
            "    <StackPanel.Styles>\n" +
            "      <Style Selector=\"Button\">\n" +
            "        <Setter Property=\"Margin\" Value=\"4\" />\n" +
            "        <Setter Property=\"Padding\" Value=\"8,2\" />\n" +
            "      </Style>\n" +
            "    </StackPanel.Styles>\n" +
            "    <Button Content=\"a\" />\n" +
            "    <Button Content=\"b\" />\n" +
            "    <Button Content=\"c\" />\n" +
            "  </StackPanel>\n", result);
        Assert.Empty(Service.GetDiagnostics(result));
        // Nothing shared: no refactoring.
        Assert.DoesNotContain(Service.GetCodeActions(result, result.IndexOf("<Button", StringComparison.Ordinal) + 3, 0), a => a.IsRefactoring);
    }

    [Fact]
    public void Refactoring_LiftDataTemplate_AndMoveStyle()
    {
        if (!Available) return;
        var text = Head +
                   "  <StackPanel>\n" +
                   "    <StackPanel.Styles>\n" +
                   "      <Style Selector=\"TextBlock\">\n" +
                   "        <Setter Property=\"Margin\" Value=\"2\" />\n" +
                   "      </Style>\n" +
                   "    </StackPanel.Styles>\n" +
                   "    <ListBox ItemsSource=\"{Binding People}\">\n" +
                   "      <ListBox.ItemTemplate>\n" +
                   "        <DataTemplate x:DataType=\"vm:PersonViewModel\">\n" +
                   "          <TextBlock Text=\"{Binding Name}\" />\n" +
                   "        </DataTemplate>\n" +
                   "      </ListBox.ItemTemplate>\n" +
                   "    </ListBox>\n" +
                   "  </StackPanel>\n" + Tail;

        var lift = Assert.Single(Service.GetCodeActions(text, text.IndexOf("<DataTemplate", StringComparison.Ordinal) + 2, 0), a => a.IsRefactoring);
        Assert.Equal("Move the ItemTemplate to the resources as 'ListBoxItemTemplate'", lift.Title);
        // Editors may ask for the whole line instead of the caret position.
        var lineStart = text.LastIndexOf('\n', text.IndexOf("<DataTemplate", StringComparison.Ordinal)) + 1;
        Assert.Single(Service.GetCodeActions(text, lineStart, text.IndexOf('\n', lineStart) - lineStart), a => a.IsRefactoring);
        var lifted = Apply(text, lift);
        _out.WriteLine(lifted);
        Assert.Contains(
            "x:DataType=\"vm:MainViewModel\">\n" +
            "  <UserControl.Resources>\n" +
            "    <DataTemplate x:Key=\"ListBoxItemTemplate\" x:DataType=\"vm:PersonViewModel\">\n" +
            "      <TextBlock Text=\"{Binding Name}\" />\n" +
            "    </DataTemplate>\n" +
            "  </UserControl.Resources>\n" +
            "  <StackPanel>\n", lifted);
        Assert.Contains("    <ListBox ItemsSource=\"{Binding People}\" ItemTemplate=\"{StaticResource ListBoxItemTemplate}\">\n    </ListBox>\n", lifted);
        Assert.Empty(Service.GetDiagnostics(lifted));

        var move = Assert.Single(Service.GetCodeActions(text, text.IndexOf("<Style", StringComparison.Ordinal) + 2, 0), a => a.IsRefactoring);
        var moved = Apply(text, move);
        _out.WriteLine(moved);
        Assert.Contains(
            "x:DataType=\"vm:MainViewModel\">\n" +
            "  <UserControl.Styles>\n" +
            "    <Style Selector=\"TextBlock\">\n" +
            "      <Setter Property=\"Margin\" Value=\"2\" />\n" +
            "    </Style>\n" +
            "  </UserControl.Styles>\n" +
            "  <StackPanel>\n" +
            "    <ListBox ItemsSource", moved);
    }

    [Fact]
    public void BrokenDocuments_DoNotThrow()
    {
        var service = Service;
        foreach (var text in new[] { "", "<", "<a", "<a b=\"", "</a>", "<a><b></a>", "<a xmlns=\"https://github.com/avaloniaui\"><Grid.", Head + "<Button Grid.Row=", Head + "<Style Selector=\"" })
        {
            service.GetDiagnostics(text);
            for (var i = 0; i <= text.Length; i += 3) service.GetCodeActions(text, i, 0);
        }
    }
}

/// <summary>
/// Not a test of ours: runs the diagnostics over a real application to look for false positives. Set
/// XAMLPANE_REAL_APP_BIN (output directory) and XAMLPANE_REAL_APP_DIR (source root); prints what it finds.
/// </summary>
public class RealAppDiagnostics
{
    private readonly ITestOutputHelper _out;
    public RealAppDiagnostics(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Report()
    {
        var bin = Environment.GetEnvironmentVariable("XAMLPANE_REAL_APP_BIN");
        var dir = Environment.GetEnvironmentVariable("XAMLPANE_REAL_APP_DIR");
        if (string.IsNullOrEmpty(bin) || string.IsNullOrEmpty(dir)) return;
        var service = new XamlLanguageService(MetadataLoader.Load(bin));
        var files = 0;
        foreach (var file in Directory.GetFiles(dir, "*.axaml", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) || file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) continue;
            files++;
            var text = File.ReadAllText(file);
            foreach (var d in service.GetDiagnostics(text))
                _out.WriteLine($"{Path.GetFileName(file)}({text.Take(d.Start).Count(c => c == '\n') + 1}): {d.Code} {d.Severity} '{text.Substring(d.Start, Math.Min(d.Length, 60))}' {d.Message}");
        }
        _out.WriteLine($"{files} files checked, {service.Metadata.Types.Count()} types");
    }
}
