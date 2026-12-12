using System.Collections.Concurrent;
using XamlPane.Previewer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace XamlPane.Previewer.Tests;

/// <summary>
/// GitHub issue #6: once a TextBox had been clicked, a click in the preview no longer found any element. Avalonia then
/// adds a TextSelectorLayer over the whole window, and the hit test took that layer for the element under the mouse
/// (so the answer was "the root element").
/// </summary>
[Collection("designer host")]
public class HitTestLayerTests
{
    private readonly ITestOutputHelper _out;
    public HitTestLayerTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task HitTest_AfterATextBoxHadTheFocus_StillFindsTheElements()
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
        var xaml = "<UserControl xmlns=\"https://github.com/avaloniaui\" Width=\"300\" Height=\"200\">\n"
                   + "  <StackPanel>\n"
                   + "    <CheckBox Content=\"Check me\" Height=\"40\" />\n"
                   + "    <TextBox Text=\"abc\" Height=\"40\" />\n"
                   + "  </StackPanel>\n"
                   + "</UserControl>";

        using var session = new PreviewerSession(p, l => _out.WriteLine("[host] " + l));
        var frames = new BlockingCollection<FrameMessage>();
        session.SessionStarted += s => { _ = session.SendDpiAsync(96); _ = session.UpdateXamlAsync(xaml, "/Layers.axaml"); };
        session.FrameReceived += f => frames.Add(f);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = session.RunAsync(cts.Token);
        FrameMessage frame;
        do Assert.True(frames.TryTake(out frame!, TimeSpan.FromSeconds(60)), "no frame"); while (frame.Width == 0);

        var before = (await session.HitTestAsync(10, 10)).Hit;
        Assert.Equal("CheckBox", before?.TypeName);
        Assert.Equal(3, before!.Line);

        // The click that gives the TextBox the focus.
        await session.SendAsync(new PointerPressedEventMessage { X = 150, Y = 60, Button = MouseButton.Left });
        await session.SendAsync(new PointerReleasedEventMessage { X = 150, Y = 60, Button = MouseButton.Left });
        await Task.Delay(500);

        var textBox = (await session.HitTestAsync(150, 60)).Hit;
        var after = (await session.HitTestAsync(10, 10)).Hit;
        cts.Cancel();
        await run;
        Assert.Equal(4, textBox?.Line);
        Assert.Equal("CheckBox", after?.TypeName);
        Assert.Equal(3, after!.Line);
    }
}
