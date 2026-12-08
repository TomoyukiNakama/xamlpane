using System.Diagnostics;
using System.Text.Json;
using XamlPane.LanguageService;
using XamlPane.Previewer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace XamlPane.Previewer.Tests;

/// <summary>Preview ↔ source: the way from a caret position to what the host is asked for (and back).</summary>
public class SourceSyncMappingTests
{
    private const string Xaml =
        "<Window xmlns=\"https://github.com/avaloniaui\">\n" +
        "  <Grid>\n" +
        "    <Grid.RowDefinitions><RowDefinition /></Grid.RowDefinitions>\n" +
        "    <StackPanel>\n" +
        "      <Button Content=\"A\" />\n" +
        "    </StackPanel>\n" +
        "  </Grid>\n" +
        "</Window>";

    [Fact]
    public void ElementChain_IsInnermostFirst_WithoutPropertyElements()
    {
        var document = XamlDocument.Parse(Xaml);
        var chain = document.GetElementChain(Xaml.IndexOf("Content", StringComparison.Ordinal));
        Assert.Equal(new[] { "Button", "StackPanel", "Grid", "Window" }, chain.Select(n => n.Name));
        var inRow = document.GetElementChain(Xaml.IndexOf("<RowDefinition", StringComparison.Ordinal) + 3);
        Assert.Equal(new[] { "RowDefinition", "Grid", "Window" }, inRow.Select(n => n.Name));
    }

    [Fact]
    public void FindElementStartingAt_GivesTheWholeElement()
    {
        var document = XamlDocument.Parse(Xaml);
        var start = Xaml.IndexOf("<StackPanel", StringComparison.Ordinal);
        var node = document.FindElementStartingAt(start);
        Assert.NotNull(node);
        var end = Xaml.IndexOf("</StackPanel>", StringComparison.Ordinal) + "</StackPanel>".Length;
        Assert.Equal(end, node!.End);
        Assert.Null(document.FindElementStartingAt(start + 1));
    }

    [Theory]
    [InlineData(PreviewerTheme.None)]
    [InlineData(PreviewerTheme.Dark)]
    public void ToSentElement_RoundTripsThroughTheDesignersPositions(PreviewerTheme theme)
    {
        var map = XamlPreprocessor.Prepare(Xaml, new ThemeInjectionSettings { Theme = theme }, new DesignSize(390, 844));
        var document = XamlDocument.Parse(Xaml);
        Assert.Equal(0, map.ToSentElement(document.Root!.Start, document.Root.Element.NameEnd).Line);
        foreach (var node in document.Nodes.Where(n => n.Parent != null))
        {
            var sent = map.ToSentElement(node.Start, node.Element.NameEnd);
            Assert.True(sent.Line > 0, node.Name);
            // The designer reports either the '<' or the name: both must lead back to the same start tag.
            Assert.Equal(node.Start, map.ToOriginalOffset(sent.Line, sent.FromColumn));
            Assert.Equal(node.Start, map.ToOriginalOffset(sent.Line, sent.FromColumn + 1));
            Assert.True(sent.ToColumn >= sent.FromColumn + node.Name.Length, node.Name);
        }
    }
}

/// <summary>End-to-end with the real preview host (samples/SampleApp must be built).</summary>
[Collection("designer host")]
public class SourceSyncIntegrationTests
{
    private readonly ITestOutputHelper _out;
    public SourceSyncIntegrationTests(ITestOutputHelper output) => _out = output;

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
        }
    }

    [Fact]
    public async Task CaretElement_IsFoundWhereTheHitTestFindsIt()
    {
        var parameters = GetParameters(Path.Combine(RepoRoot, "samples", "SampleApp", "SampleApp.csproj"));
        if (!File.Exists(parameters.TargetPath))
        {
            _out.WriteLine("SKIPPED: build samples/SampleApp first.");
            return;
        }
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "samples", "SampleApp", "Views", "MainWindow.axaml"))
            .Replace("<CheckBox Content=\"Check me\" IsChecked=\"True\" />",
                "<CheckBox Content=\"Check me\" IsChecked=\"True\"><ToolTip.Tip><TextBlock Text=\"tip\" /></ToolTip.Tip></CheckBox>");
        var map = XamlPreprocessor.Prepare(xaml, new ThemeInjectionSettings { Theme = PreviewerTheme.Dark }, null);
        var document = XamlDocument.Parse(xaml);

        using var session = new PreviewerSession(parameters, line => _out.WriteLine("[host] " + line));
        var results = new System.Collections.Concurrent.BlockingCollection<UpdateXamlResultMessage>();
        session.SessionStarted += started =>
        {
            _ = session.SendDpiAsync(96);
            _ = session.UpdateXamlAsync(map.SentText, "/Views/MainWindow.axaml");
        };
        session.XamlResultReceived += r => results.Add(r);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var run = session.RunAsync(cts.Token);
        Assert.True(results.TryTake(out var ok, TimeSpan.FromSeconds(60)), "no XAML result: " + (run.IsCompleted ? run.Result.Output : "timeout"));
        Assert.Null(ok.Error);
        await Task.Delay(500); // layout

        async Task<(string Name, ElementHit Bounds)> CaretAt(string marker, int delta = 0)
        {
            var chain = document.GetElementChain(xaml.IndexOf(marker, StringComparison.Ordinal) + delta);
            var found = await session.FindElementsAsync(chain.Select(n => map.ToSentElement(n.Start, n.Element.NameEnd)).ToList());
            Assert.True(found.Index >= 0 && found.Elements.Count > 0, marker);
            var e = found.Elements[0];
            _out.WriteLine($"caret at {marker} → {chain[found.Index].Name} ({e.TypeName}) [{e.X}, {e.Y}, {e.Width}x{e.Height}] x{found.Elements.Count}");
            return (chain[found.Index].Name, e);
        }

        // The same element the hit test finds at a point inside it, with the same bounds.
        var button = await CaretAt("Click me");
        Assert.Equal("Button", button.Name);
        var hit = (await session.HitTestAsync(button.Bounds.X + button.Bounds.Width / 2, button.Bounds.Y + button.Bounds.Height / 2)).Hit;
        Assert.NotNull(hit);
        Assert.Equal(xaml.IndexOf("<Button", StringComparison.Ordinal), map.ToOriginalOffset(hit!.Line, hit.Column));
        Assert.Equal((hit.X, hit.Y, hit.Width, hit.Height), (button.Bounds.X, button.Bounds.Y, button.Bounds.Width, button.Bounds.Height));

        Assert.Equal("TextBlock", (await CaretAt("Hello from")).Name);
        Assert.Equal("StackPanel", (await CaretAt("Spacing")).Name);
        Assert.Equal("Window", (await CaretAt("Title=")).Name);           // the root: no source info of its own
        // A tooltip's content is not on screen: its nearest shown ancestor is outlined instead.
        Assert.Equal("CheckBox", (await CaretAt("\"tip\"")).Name);

        cts.Cancel();
        await run;
    }

    private static PreviewerParameters GetParameters(string project)
    {
        var psi = new ProcessStartInfo("dotnet",
            $"msbuild \"{project}\" -getProperty:AvaloniaPreviewerNetCoreToolPath -getProperty:TargetPath -getProperty:TargetDir -getProperty:TargetName")
        {
            RedirectStandardOutput = true, UseShellExecute = false,
        };
        using var process = Process.Start(psi)!;
        var json = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var props = JsonDocument.Parse(json).RootElement.GetProperty("Properties");
        string Get(string n) => props.GetProperty(n).GetString()!;
        return new PreviewerParameters
        {
            Runtime = PreviewerRuntime.NetCore,
            PreviewerPath = Path.GetFullPath(Get("AvaloniaPreviewerNetCoreToolPath")),
            TargetDir = Get("TargetDir"),
            TargetName = Get("TargetName"),
            TargetPath = Get("TargetPath"),
            XamlAssemblyPath = Get("TargetPath"),
            WorkingDirectory = Get("TargetDir"),
        };
    }
}
