using System.Collections.Concurrent;
using XamlPane.Previewer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace XamlPane.Previewer.Tests;

/// <summary>
/// GitHub issue #8: at 400 % display scaling the bottom-right of a Window was cut off. A frame has at most 4096 pixels
/// a side, and a 1280-wide window needs 5120: the host now renders such a window whole at a lower scaling and says
/// which one was requested, so the client can show it at the requested size.
/// </summary>
[Collection("designer host")]
public class LargeWindowTests
{
    private readonly ITestOutputHelper _out;
    public LargeWindowTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task WindowTooLargeForAFrame_IsRenderedWhole()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent!;
        var bin = Path.Combine(dir.FullName, "samples", "SampleApp", "bin", "Debug", "net8.0");
        var compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", "avalonia", "12.2.0", "tools", "net8.0", "designer", "Avalonia.Designer.HostApp.dll");
        if (!File.Exists(Path.Combine(bin, "SampleApp.dll")) || !File.Exists(compiler)) { _out.WriteLine("SKIPPED: build samples/SampleApp first."); return; }
        var p = new PreviewerParameters
        {
            Runtime = PreviewerRuntime.NetCore, PreviewerPath = compiler,
            TargetDir = bin + Path.DirectorySeparatorChar, TargetName = "SampleApp", TargetPath = Path.Combine(bin, "SampleApp.dll"),
            XamlAssemblyPath = Path.Combine(bin, "SampleApp.dll"), WorkingDirectory = bin,
        };
        // The bottom-right corner is red: it must be in the frame.
        var xaml = "<Window xmlns=\"https://github.com/avaloniaui\" Width=\"1280\" Height=\"800\" Background=\"White\">\n"
                   + "  <Border Width=\"100\" Height=\"100\" HorizontalAlignment=\"Right\" VerticalAlignment=\"Bottom\" Background=\"Red\" />\n"
                   + "</Window>";

        using var session = new PreviewerSession(p, l => _out.WriteLine("[host] " + l));
        var frames = new BlockingCollection<FrameMessage>();
        session.SessionStarted += s => { _ = session.SendDpiAsync(96 * 4); _ = session.UpdateXamlAsync(xaml, "/Large.axaml"); };
        session.FrameReceived += f => frames.Add(f);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = session.RunAsync(cts.Token);
        FrameMessage frame;
        do Assert.True(frames.TryTake(out frame!, TimeSpan.FromSeconds(60)), "no frame"); while (frame.Width == 0 || frame.RequestedDpi < 96 * 4 - 0.01);
        cts.Cancel();
        await run;

        _out.WriteLine($"frame {frame.Width}x{frame.Height} at {frame.DpiX / 96:0.###}, requested {frame.RequestedDpi / 96:0.###}");
        Assert.True(frame.Width <= 4096 && frame.Height <= 4096);
        Assert.True(frame.DpiX < frame.RequestedDpi);
        // The whole window, in Avalonia units.
        Assert.Equal(1280, frame.Width * 96 / frame.DpiX, 0);
        Assert.Equal(800, frame.Height * 96 / frame.DpiY, 0);
        // The pixel near the bottom-right corner is red (BGRA or RGBA: red and blue swap places).
        var x = frame.Width - 3;
        var y = frame.Height - 3;
        var i = y * frame.Stride + x * 4;
        var (b, g, r) = frame.Format == PixelFormat.Rgba8888 ? (frame.Data[i + 2], frame.Data[i + 1], frame.Data[i]) : (frame.Data[i], frame.Data[i + 1], frame.Data[i + 2]);
        Assert.True(r > 200 && g < 50 && b < 50, $"bottom-right pixel is {r},{g},{b}");
    }
}
