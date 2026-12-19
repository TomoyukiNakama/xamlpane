using System.Collections.Concurrent;
using XamlPane.Previewer.Protocol;
using XamlPane.Previewer.Wire;
using Xunit;
using Xunit.Abstractions;

namespace XamlPane.Previewer.Tests;

public class VariantSelectionTests
{
    [Fact]
    public void Default_CombinesThemesAndSizes_AndAddsLargeText()
    {
        var names = VariantSelection.Default.Create().Select(v => v.Name).ToList();
        Assert.Equal(new[]
        {
            "Design size · Light", "Phone · Light", "Tablet · Light", "Design size · Dark", "Phone · Dark", "Tablet · Dark",
            "Design size · Light · text 150%", "Phone · Light · text 150%", "Tablet · Light · text 150%",
        }, names);
    }

    [Fact]
    public void Selection_RoundTrips_AndIgnoresUnknownItems()
    {
        var selection = VariantSelection.Parse("Dark,Purple;phone,Watch;;ja,de");
        Assert.Equal(new[] { PreviewerTheme.Dark }, selection.Themes);
        Assert.Equal(new[] { "phone" }, selection.Sizes);
        Assert.False(selection.LargeText);
        Assert.Equal(new[] { "Phone · Dark", "Phone · Dark · ja", "Phone · Dark · de" }, selection.Create().Select(v => v.Name));
        Assert.Equal(selection.ToString(), VariantSelection.Parse(selection.ToString()).ToString());
    }

    [Fact]
    public void NothingSelected_StillShowsTheDocument()
    {
        var variant = Assert.Single(VariantSelection.Parse(";;;").Create());
        Assert.Equal("Design size", variant.Name);
    }

    [Theory]
    [InlineData("<A/><B/>", "<A/> <B/>", 4, 5)]     // after the edit
    [InlineData("<A/><B/>", "<A/><B/><C/>", 4, 4)]   // before it
    [InlineData("<A/><B/>", "<A/><B/>", 4, 4)]
    [InlineData("<A/><B/><C/>", "<A/><C/>", 4, null)] // removed
    public void Follow_MovesOffsetsWithAnEdit(string from, string to, int offset, int? expected)
    {
        Assert.Equal(expected, LayoutChecks.Follow(from, to, offset));
    }

    [Theory]
    [InlineData("Unable to resolve type X from namespace Y Line 35, position 8.", "Unable to resolve type X from namespace Y")]
    [InlineData("Line 3, position 4 is mentioned first", "Line 3, position 4 is mentioned first")]
    public void WithoutPosition_RemovesOnlyTheEnd(string message, string expected)
    {
        Assert.Equal(expected, XamlSourceMap.WithoutPosition(message));
    }

    [Fact]
    public void Merge_ReportsOneFindingPerElementAndKind_WithItsVariants()
    {
        var phone = FormFactor.All.First(f => f.Name == "Phone");
        VariantResult Result(int index, PreviewerTheme theme, params VariantIssue[] issues)
        {
            var r = new VariantResult(new PreviewVariant(theme, phone), 1, index);
            r.Issues.AddRange(issues);
            return r;
        }
        var findings = LayoutChecks.Merge(new[]
        {
            Result(1, PreviewerTheme.Dark, new VariantIssue { Kind = LayoutIssueKind.TextCut, Offset = 10, Message = "dark" }),
            Result(0, PreviewerTheme.Light, new VariantIssue { Kind = LayoutIssueKind.TextCut, Offset = 10, Message = "light" },
                new VariantIssue { Kind = LayoutIssueKind.SmallTarget, Offset = 10, Message = "small" },
                new VariantIssue { Kind = LayoutIssueKind.Outside, Offset = null, Message = "nowhere" }),
        });
        Assert.Equal(2, findings.Count);
        var cut = findings.Single(f => f.Code == "XP021");
        Assert.True(cut.IsWarning);
        Assert.Equal("light [Phone · Light, Phone · Dark]", cut.Message);
        Assert.False(findings.Single(f => f.Code == "XP025").IsWarning);
    }
}

/// <summary>The Variants view's side of the real preview host: pictures under several conditions and the layout checks.</summary>
[Collection("designer host")]
public class VariantRenderingTests
{
    private readonly ITestOutputHelper _out;
    public VariantRenderingTests(ITestOutputHelper output) => _out = output;

    private const string Avalonia11Version = "11.3.23";
    private const string Avalonia12Version = "12.2.0";

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
        }
    }

    private PreviewerParameters? Parameters(string app, string tfm)
    {
        var dir = Path.Combine(RepoRoot, "samples", app, "bin", "Debug", tfm);
        var netfx = tfm.StartsWith("net4", StringComparison.Ordinal);
        var target = Path.Combine(dir, app + (netfx ? ".exe" : ".dll"));
        var tools = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", "avalonia",
            app == "SampleApp" ? Avalonia12Version : Avalonia11Version, "tools");
        var compiler = netfx
            ? Path.Combine(tools, "net461", "designer", "Avalonia.Designer.HostApp.exe")
            : new[] { "net8.0", "netstandard2.0" }.Select(f => Path.Combine(tools, f, "designer", "Avalonia.Designer.HostApp.dll")).FirstOrDefault(File.Exists);
        if (!File.Exists(target) || !File.Exists(compiler))
        {
            _out.WriteLine($"SKIPPED: build samples/{app} ({tfm}) first.");
            return null;
        }
        return new PreviewerParameters
        {
            Runtime = netfx ? PreviewerRuntime.NetFramework : PreviewerRuntime.NetCore,
            PreviewerPath = compiler, TargetDir = dir + Path.DirectorySeparatorChar, TargetName = app, TargetPath = target,
            XamlAssemblyPath = target, WorkingDirectory = dir,
        };
    }

    private sealed class Host : IDisposable
    {
        private readonly PreviewerSession _session;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(180));
        private readonly Task<PreviewerExitInfo> _run;
        private readonly BlockingCollection<VariantResult> _results = new();
        public ConcurrentQueue<FrameMessage> Frames { get; } = new();
        public PreviewerSession Session => _session;

        public Host(PreviewerParameters parameters, ITestOutputHelper output)
        {
            _session = new PreviewerSession(parameters, line => { try { output.WriteLine("[host] " + line); } catch (InvalidOperationException) { } });
            var started = new TaskCompletionSource();
            _session.SessionStarted += _ => started.TrySetResult();
            _session.VariantReceived += _results.Add;
            _session.FrameReceived += Frames.Enqueue;
            _run = _session.RunAsync(_cts.Token);
            Assert.True(Task.WaitAny(new Task[] { started.Task, _run }, TimeSpan.FromSeconds(120)) == 0, "the host did not start");
        }

        public int Request(string xaml, params PreviewVariant[] variants) =>
            _session.RenderVariants(xaml, "/Views/Test.axaml", variants, t => new ThemeInjectionSettings { Theme = t }, 300, 300, 1);

        public List<VariantResult> Take(int id, int count)
        {
            var results = new List<VariantResult>();
            while (results.Count < count)
            {
                Assert.True(_results.TryTake(out var r, TimeSpan.FromSeconds(60)), "no variant: " + (_run.IsCompleted ? _run.Result.Output : "timeout"));
                if (r!.RequestId == id) results.Add(r);
            }
            return results;
        }

        public VariantResult One(string xaml, PreviewVariant variant) => Take(Request(xaml, variant), 1)[0];

        public void Dispose()
        {
            _cts.Cancel();
            _session.Dispose();
        }
    }

    private static FormFactor Size(string name) => FormFactor.All.First(f => f.Name == name);
    private static PreviewVariant Variant(string size, PreviewerTheme theme = PreviewerTheme.Light, double text = 1, string? culture = null) => new(theme, Size(size), text, culture);

    private static string View(string content, string attributes = "") =>
        "<UserControl xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"\n" +
        "  xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\" xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\"\n" +
        "  mc:Ignorable=\"d\" d:DesignWidth=\"400\" d:DesignHeight=\"300\" " + attributes + ">\n" + content + "\n</UserControl>";

    private void Dump(VariantResult r)
    {
        _out.WriteLine($"{r.Index} {r.Variant.Name}: {r.Width}x{r.Height} picture {r.Frame?.Width}x{r.Frame?.Height} {r.Error}");
        foreach (var i in r.Issues) _out.WriteLine($"   {i.Kind} @{i.Offset} [{i.X:0},{i.Y:0},{i.Width:0}x{i.Height:0}] {i.Message}");
    }

    private static (byte R, byte G, byte B) Corner(FrameMessage f)
    {
        var i = (f.Height - 3) * f.Stride + (f.Width - 3) * 4;
        return f.Format == PixelFormat.Rgba8888 ? (f.Data[i], f.Data[i + 1], f.Data[i + 2]) : (f.Data[i + 2], f.Data[i + 1], f.Data[i]);
    }

    [Theory]
    [InlineData("SampleApp", "net8.0")]
    [InlineData("SampleApp11", "net8.0")]
    [InlineData("SampleApp11", "net48")]
    public void Variants_HaveTheirThemeAndSize_AndProblemsAreFound(string app, string tfm)
    {
        if (!OperatingSystem.IsWindows() && tfm == "net48") return;
        if (Parameters(app, tfm) is not { } parameters) return;
        using var host = new Host(parameters, _out);

        // A clean view: nothing to report, whatever the conditions.
        var clean = View("<ScrollViewer><StackPanel Margin=\"16\" Spacing=\"8\">\n" +
                         "<TextBlock Text=\"Settings\" FontSize=\"20\" />\n" +
                         "<TextBlock Text=\"A longer explanation that wraps onto more lines when there is little room.\" TextWrapping=\"Wrap\" />\n" +
                         "<TextBox Text=\"Some text\" /><CheckBox Content=\"Check me\" /><Button Content=\"Save\" />\n" +
                         "<Button Content=\"Off\" IsEnabled=\"False\" /><Border Height=\"2000\" /><TextBlock Text=\"Far below\" /></StackPanel></ScrollViewer>");
        var id = host.Request(clean, Variant("Design size"), Variant("Phone", PreviewerTheme.Dark), Variant("Tablet"), Variant("Phone", text: 1.5));
        var results = host.Take(id, 4).OrderBy(r => r.Index).ToList();
        results.ForEach(Dump);
        Assert.All(results, r => Assert.Null(r.Error));
        Assert.Equal((400, 300), (results[0].Width, results[0].Height));
        Assert.Equal((390, 844), (results[1].Width, results[1].Height));
        Assert.Equal((820, 1180), (results[2].Width, results[2].Height));
        Assert.All(results, r => Assert.True(r.Frame!.Width <= 300 && r.Frame.Height <= 300));
        Assert.True(Corner(results[0].Frame!).G > 200, "light");
        Assert.True(Corner(results[1].Frame!).G < 60, "dark");
        Assert.All(results, r => Assert.Empty(r.Issues));

        // One problem of each kind.
        const string bad = "<Grid RowDefinitions=\"Auto,Auto,Auto,Auto,Auto\">\n" +
                           "<TextBlock Width=\"60\" Text=\"This label is much too long\" />\n" +
                           "<Border Grid.Row=\"1\" Width=\"380\" Height=\"40\" HorizontalAlignment=\"Left\" Background=\"Gray\"><TextBlock Text=\"right\" HorizontalAlignment=\"Right\" Foreground=\"Black\" /></Border>\n" +
                           "<Grid Grid.Row=\"2\"><TextBlock Text=\"First text\" /><TextBlock Text=\"Second one\" /></Grid>\n" +
                           "<TextBlock Grid.Row=\"3\" Text=\"Hardly readable\" Foreground=\"#CCCCCC\" HorizontalAlignment=\"Left\" />\n" +
                           "<Button Grid.Row=\"4\" Width=\"14\" Height=\"14\" MinWidth=\"0\" MinHeight=\"0\" Padding=\"0\" />\n</Grid>";
        var view = View(bad);
        id = host.Request(view, Variant("Design size"), Variant("Small phone"));
        results = host.Take(id, 2).OrderBy(r => r.Index).ToList();
        results.ForEach(Dump);
        int At(string markup) => view.IndexOf(markup, StringComparison.Ordinal);
        var phone = results[1].Issues.Select(i => (i.Kind, i.Offset)).ToList();
        Assert.Contains((LayoutIssueKind.TextCut, (int?)At("<TextBlock Width=\"60\"")), phone);
        Assert.Contains((LayoutIssueKind.Outside, (int?)At("<Border Grid.Row=\"1\"")), phone);
        Assert.Contains((LayoutIssueKind.Overlap, (int?)At("<TextBlock Text=\"Second one\"")), phone);
        Assert.Contains((LayoutIssueKind.Contrast, (int?)At("<TextBlock Grid.Row=\"3\"")), phone);
        Assert.Contains((LayoutIssueKind.SmallTarget, (int?)At("<Button Grid.Row=\"4\"")), phone);
        Assert.Equal(5, phone.Count);
        // 380 fits into the design size, and nobody taps there.
        Assert.DoesNotContain(results[0].Issues, i => i.Kind == LayoutIssueKind.Outside || i.Kind == LayoutIssueKind.SmallTarget);
    }

    [Fact]
    public void ConditionsMatter_LargeText_Culture_Errors_AndNormalDesignsStaySilent()
    {
        if (Parameters("SampleApp", "net8.0") is not { } parameters) return;
        using var host = new Host(parameters, _out);

        // Fits normally, not with large text.
        var tight = View("<TextBlock Width=\"100\" Text=\"Just fits here\" HorizontalAlignment=\"Left\" VerticalAlignment=\"Top\" />");
        Assert.Empty(host.One(tight, Variant("Design size")).Issues);
        Assert.Equal(LayoutIssueKind.TextCut, Assert.Single(host.One(tight, Variant("Design size", text: 1.5)).Issues).Kind);

        // Rows running off the bottom without a ScrollViewer: one problem, not one per row.
        var rows = View("<StackPanel>" + string.Concat(Enumerable.Range(1, 12).Select(i => $"<Button Content=\"Row {i}\" Height=\"40\" />")) + "</StackPanel>");
        var off = host.One(rows, Variant("Design size"));
        Dump(off);
        Assert.Contains("more after it", Assert.Single(off.Issues).Message);

        // The language: a culture-dependent value differs.
        var date = View("<TextBlock Text=\"{Binding Source={x:Static globalization:CultureInfo.CurrentUICulture}, Path=Name, StringFormat='{}{0}{0}{0}{0}{0}{0}'}\" Width=\"90\" />",
            "xmlns:globalization=\"using:System.Globalization\"");
        var german = host.One(date, Variant("Design size", culture: "de-DE"));
        Dump(german);
        Assert.Contains("de-DE", Assert.Single(german.Issues).Message);

        // Intended designs: covered texts, ellipsis, things waiting outside, an empty template's placeholder.
        var normal = View("<Grid ClipToBounds=\"True\"><TextBlock Text=\"Behind the dialog\" /><Border Background=\"White\"><TextBlock Text=\"The dialog\" Foreground=\"Black\" /></Border>" +
                          "<TextBlock Width=\"50\" HorizontalAlignment=\"Right\" VerticalAlignment=\"Bottom\" TextTrimming=\"CharacterEllipsis\" Text=\"Trimmed with an ellipsis\" Foreground=\"Black\" />" +
                          "<Border Width=\"200\" HorizontalAlignment=\"Right\"><Border.RenderTransform><TranslateTransform X=\"200\" /></Border.RenderTransform><TextBlock Text=\"Slides in\" VerticalAlignment=\"Center\" /></Border>" +
                          "<TextBox VerticalAlignment=\"Bottom\" HorizontalAlignment=\"Left\" Width=\"80\" Text=\"A text that is longer than its box\" /></Grid>");
        foreach (var theme in new[] { PreviewerTheme.Light, PreviewerTheme.Dark })
        {
            var result = host.One(normal, Variant("Design size", theme));
            Dump(result);
            Assert.Empty(result.Issues);
        }

        // A document that cannot be loaded is an error of its variants, and the host goes on.
        Assert.Contains("NoSuchControl", host.One(View("<NoSuchControl />"), Variant("Phone")).Error);

        // A new request replaces the running one; the live preview is left alone by all of this.
        var replaced = host.Request(rows, Enumerable.Repeat(Variant("Phone"), 8).ToArray());
        var last = host.Take(host.Request(tight, Variant("Tablet")), 1)[0];
        Assert.Equal(820, last.Width);
        Assert.NotEqual(replaced, last.RequestId);
        Assert.Empty(host.Frames);
    }

    [Theory]
    [InlineData("MainWindow.axaml")]
    [InlineData("DemoView.axaml")]
    public void SampleViews_RenderInEveryDefaultVariant(string file)
    {
        if (Parameters("SampleApp", "net8.0") is not { } parameters) return;
        using var host = new Host(parameters, _out);
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "samples", "SampleApp", "Views", file));
        var variants = VariantSelection.Default.Create();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var results = host.Take(host.Request(xaml, variants.ToArray()), variants.Count);
        _out.WriteLine($"{variants.Count} variants in {clock.ElapsedMilliseconds} ms");
        results.ForEach(Dump);
        Assert.All(results, r => Assert.Null(r.Error));
    }

    /// <summary>Documents without a theme style or a size of their own: the host applies the conditions itself.</summary>
    [Fact]
    public void Styles_AreShownInTheThemeAndSize()
    {
        if (Parameters("SampleApp", "net8.0") is not { } parameters) return;
        using var host = new Host(parameters, _out);
        const string styles = "<Styles xmlns=\"https://github.com/avaloniaui\"><Design.PreviewWith><Border Padding=\"20\"><TextBlock Text=\"Sample\" /></Border></Design.PreviewWith>\n" +
                              "<Style Selector=\"TextBlock\"><Setter Property=\"FontSize\" Value=\"20\" /></Style></Styles>";
        var dark = host.One(styles, Variant("Phone", PreviewerTheme.Dark));
        Dump(dark);
        Assert.Null(dark.Error);
        Assert.Equal(390, dark.Width);
        Assert.True(Corner(dark.Frame!).G < 60);
    }
}
