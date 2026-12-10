using System.Diagnostics;
using System.Text.Json;
using XamlPane.Previewer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace XamlPane.Previewer.Tests;

/// <summary>
/// Launches the real Avalonia designer host against samples/SampleApp (which must be built) and checks that
/// we get rendered frames and XAML error reports. Frames are written as BMP files for manual inspection.
/// </summary>
[Collection("designer host")] // these launch the real host and measure time: never in parallel
public class RealPreviewerIntegrationTests
{
    private readonly ITestOutputHelper _out;
    public RealPreviewerIntegrationTests(ITestOutputHelper output) => _out = output;

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
        }
    }

    private static string SampleProject => Path.Combine(RepoRoot, "samples", "SampleApp", "SampleApp.csproj");

    private static PreviewerParameters GetParameters()
    {
        var psi = new ProcessStartInfo("dotnet",
            $"msbuild \"{SampleProject}\" -getProperty:AvaloniaPreviewerNetCoreToolPath -getProperty:TargetPath -getProperty:TargetDir -getProperty:TargetName")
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

    [Fact]
    public async Task RendersXaml_ReportsErrors_AndRecovers()
    {
        var parameters = GetParameters();
        if (!File.Exists(parameters.TargetPath))
        {
            _out.WriteLine($"SKIPPED: build {SampleProject} first.");
            return;
        }
        Assert.Empty(parameters.Validate());

        var xamlPath = Path.Combine(RepoRoot, "samples", "SampleApp", "Views", "MainWindow.axaml");
        var goodXaml = File.ReadAllText(xamlPath);
        var badXaml = goodXaml.Replace("<CheckBox", "<NoSuchControl");

        using var session = new PreviewerSession(parameters, line => _out.WriteLine("[host] " + line));
        var frames = new System.Collections.Concurrent.BlockingCollection<FrameMessage>();
        var results = new System.Collections.Concurrent.BlockingCollection<UpdateXamlResultMessage>();
        session.SessionStarted += started =>
        {
            _ = session.SendDpiAsync(96);
            _ = session.UpdateXamlAsync(goodXaml, "/Views/MainWindow.axaml");
        };
        session.FrameReceived += f =>
        {
            frames.Add(f);
        };
        session.XamlResultReceived += r => results.Add(r);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = session.RunAsync(cts.Token);

        var frame = TakeNonEmptyFrame(frames, run);
        _out.WriteLine($"Frame {frame.SequenceId}: {frame.Width}x{frame.Height} stride={frame.Stride} format={frame.Format} dpi={frame.DpiX}");
        Assert.Equal(480, frame.Width); // d:DesignWidth at 96 DPI
        Assert.Equal(320, frame.Height);
        Assert.Equal(PixelFormat.Bgra8888, frame.Format); // we asked for BGRA first so WPF can use it without conversion
        SaveBmp(frame, "frame-light.bmp");

        Assert.True(results.TryTake(out var ok, TimeSpan.FromSeconds(30)));
        Assert.Null(ok!.Error);

        // Broken XAML produces an error report with a location.
        await session.UpdateXamlAsync(badXaml, "/Views/MainWindow.axaml");
        UpdateXamlResultMessage error = null!;
        while (results.TryTake(out var r, TimeSpan.FromSeconds(30)))
        {
            if (r.Error != null) { error = r; break; }
        }
        Assert.NotNull(error);
        _out.WriteLine($"Error: {error.Error} / {error.Exception}");
        Assert.Equal((11, 6), error.Exception!.GetLocation());

        // Dark theme injection + HiDPI: recovers and renders at 2x.
        while (frames.TryTake(out _)) { }
        await session.SendDpiAsync(192);
        await session.UpdateXamlAsync(ThemeInjection.InjectIfNeeded(goodXaml, new ThemeInjectionSettings { Theme = PreviewerTheme.Dark }), "/Views/MainWindow.axaml");
        FrameMessage hiDpi;
        do { hiDpi = TakeNonEmptyFrame(frames, run); } while (hiDpi.Width != 960);
        Assert.Equal(640, hiDpi.Height);
        Assert.Equal(192, hiDpi.DpiX); // the pane derives the logical size (for "Fit" zoom) from this
        SaveBmp(hiDpi, "frame-dark-2x.bmp");

        // Form factor preset: Design.Width/Height injected into the root override d:DesignWidth/Height.
        while (frames.TryTake(out _)) { }
        await session.SendDpiAsync(96);
        await session.UpdateXamlAsync(XamlPreprocessor.Prepare(goodXaml, new ThemeInjectionSettings(), new DesignSize(390, 600)).SentText, "/Views/MainWindow.axaml");
        FrameMessage phone;
        var phoneDeadline = DateTime.UtcNow.AddSeconds(30);
        do { phone = TakeNonEmptyFrame(frames, run); } while (phone.Width != 390 && DateTime.UtcNow < phoneDeadline);
        Assert.Equal(390, phone.Width);
        Assert.Equal(600, phone.Height);

        cts.Cancel();
        var exit = await run;
        Assert.True(exit.Connected);
        Assert.True(exit.Cancelled);
    }

    /// <summary>
    /// A click that arrives as press + release only, with the pointer last seen elsewhere (as from the VS selection
    /// frame), still clicks.
    /// </summary>
    [Fact]
    public async Task ClickWithoutMove_TogglesACheckBox()
    {
        var parameters = GetParameters();
        if (!File.Exists(parameters.TargetPath)) { _out.WriteLine("SKIPPED: build the sample first."); return; }
        const string xaml = """
            <UserControl xmlns="https://github.com/avaloniaui" Width="200" Height="60">
              <CheckBox Margin="10" Content="Check me" />
            </UserControl>
            """;
        using var session = new PreviewerSession(parameters, line => _out.WriteLine("[host] " + line));
        var frames = new System.Collections.Concurrent.BlockingCollection<FrameMessage>();
        session.SessionStarted += started => { _ = session.SendDpiAsync(96); _ = session.UpdateXamlAsync(xaml, "/Click.axaml"); };
        session.FrameReceived += f => frames.Add(f);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = session.RunAsync(cts.Token);

        var before = TakeNonEmptyFrame(frames, run);
        // The pointer was last seen elsewhere (in VS: before the selection frame covered the element).
        await session.SendAsync(new PointerMovedEventMessage { X = 190, Y = 55 });
        await Task.Delay(500);
        while (frames.TryTake(out var f)) before = f;
        await session.SendAsync(new PointerPressedEventMessage { X = 20, Y = 30, Button = MouseButton.Left });
        await session.SendAsync(new PointerReleasedEventMessage { X = 20, Y = 30, Button = MouseButton.Left });
        await session.SendAsync(new PointerMovedEventMessage { X = 190, Y = 55 }); // away, so that only "checked" differs

        var deadline = DateTime.UtcNow.AddSeconds(10);
        var changed = false;
        while (!changed && DateTime.UtcNow < deadline)
        {
            if (frames.TryTake(out var f, TimeSpan.FromSeconds(1))) changed = !f.Data.AsSpan().SequenceEqual(before.Data);
        }
        Assert.True(changed, "the click did not change the preview");
        cts.Cancel();
        await run;
    }

    /// <summary>
    /// GitHub issue #5: rendered at a scale other than 1 (zoom "Fit", or 150 % Windows scaling), the children after the
    /// first of a Border with BoxShadow were scaled twice and drawn too small, up and to the left.
    /// </summary>
    [Theory]
    [InlineData(48)]  // scale 0.5
    [InlineData(144)] // scale 1.5
    public async Task BoxShadowBorder_ChildrenStayInPlace_WhenScaled(int dpi)
    {
        var parameters = GetParameters();
        if (!File.Exists(parameters.TargetPath)) { _out.WriteLine("SKIPPED: build the sample first."); return; }
        const string xaml = """
            <UserControl xmlns="https://github.com/avaloniaui" Width="200" Height="100" Background="Lime">
              <Border Margin="20" Background="Blue" CornerRadius="4" BoxShadow="5 5 10 0 DarkGray">
                <StackPanel>
                  <Border Height="20" Background="White" />
                  <Border Height="30" Background="Red" />
                </StackPanel>
              </Border>
            </UserControl>
            """;
        using var session = new PreviewerSession(parameters, line => _out.WriteLine("[host] " + line));
        var frames = new System.Collections.Concurrent.BlockingCollection<FrameMessage>();
        session.SessionStarted += started => { _ = session.SendDpiAsync(dpi); _ = session.UpdateXamlAsync(xaml, "/Shadow.axaml"); };
        session.FrameReceived += f => frames.Add(f);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = session.RunAsync(cts.Token);

        var scale = dpi / 96.0;
        FrameMessage frame;
        do { frame = TakeNonEmptyFrame(frames, run); } while (frame.Width != (int)Math.Ceiling(200 * scale));
        SaveBmp(frame, $"box-shadow-{dpi}.bmp");

        (byte R, byte G, byte B) At(double x, double y)
        {
            var i = (int)(y * scale) * frame.Stride + (int)(x * scale) * 4;
            return frame.Format == PixelFormat.Rgba8888
                ? (frame.Data[i], frame.Data[i + 1], frame.Data[i + 2])
                : (frame.Data[i + 2], frame.Data[i + 1], frame.Data[i]);
        }
        Assert.Equal(((byte)255, (byte)255, (byte)255), At(25, 30)); // first child (white): y 20..40
        Assert.Equal(((byte)255, (byte)0, (byte)0), At(100, 50));     // second child (red): y 40..70
        Assert.Equal(((byte)255, (byte)0, (byte)0), At(170, 65));
        Assert.Equal(((byte)0, (byte)0, (byte)255), At(100, 75));     // below the children: the border's blue (y 70..80)

        cts.Cancel();
        await run;
    }

    private static FrameMessage TakeNonEmptyFrame(System.Collections.Concurrent.BlockingCollection<FrameMessage> frames, Task<PreviewerExitInfo> run)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (run.IsCompleted) throw new Xunit.Sdk.XunitException("Previewer exited: " + run.Result.ExitCode + "\n" + run.Result.Output);
            if (frames.TryTake(out var f, TimeSpan.FromMilliseconds(500)) && f.Width > 0 && f.Data.Any(b => b != 0))
                return f;
        }
        throw new TimeoutException("No frame received");
    }

    private void SaveBmp(FrameMessage frame, string name)
    {
        var dir = Path.Combine(RepoRoot, "TestResults");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        using var w = new BinaryWriter(File.Create(path));
        var rowBytes = frame.Width * 4;
        w.Write((byte)'B'); w.Write((byte)'M'); w.Write(54 + rowBytes * frame.Height); w.Write(0); w.Write(54);
        w.Write(40); w.Write(frame.Width); w.Write(-frame.Height); w.Write((short)1); w.Write((short)32);
        w.Write(0); w.Write(rowBytes * frame.Height); w.Write(2835); w.Write(2835); w.Write(0); w.Write(0);
        for (var y = 0; y < frame.Height; y++)
        {
            for (var x = 0; x < frame.Width; x++)
            {
                var i = y * frame.Stride + x * 4;
                byte c0 = frame.Data[i], c1 = frame.Data[i + 1], c2 = frame.Data[i + 2], a = frame.Data[i + 3];
                if (frame.Format == PixelFormat.Rgba8888) (c0, c2) = (c2, c0);
                w.Write(c0); w.Write(c1); w.Write(c2); w.Write(a);
            }
        }
        _out.WriteLine("Saved " + path);
    }
}
