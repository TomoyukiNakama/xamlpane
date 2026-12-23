using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Xunit.Abstractions;

namespace XamlPane.Previewer.Tests;

/// <summary>
/// The language server as an editor sees it: started as a process, driven over stdin/stdout with LSP messages,
/// against samples/SampleApp (which must be built, as must src/XamlPane.Server).
/// </summary>
[Collection("designer host")] // the preview test launches the real designer host
public class ServerTests
{
    private readonly ITestOutputHelper _out;
    public ServerTests(ITestOutputHelper output) => _out = output;

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
            return dir!.FullName;
        }
    }

    private static string ServerDll => Path.Combine(RepoRoot, "src", "XamlPane.Server", "bin", "Debug", "net8.0", "XamlPane.Server.dll");
    private static string SampleDir => Path.Combine(RepoRoot, "samples", "SampleApp");
    private static string DemoViewPath => Path.Combine(SampleDir, "Views", "DemoView.axaml");

    private static string ToUri(string path) => new Uri(path).AbsoluteUri;

    private bool Available()
    {
        if (File.Exists(ServerDll) && File.Exists(Path.Combine(SampleDir, "bin", "Debug", "net8.0", "SampleApp.dll"))) return true;
        _out.WriteLine("SKIPPED: build src/XamlPane.Server and samples/SampleApp first.");
        return false;
    }

    /// <summary>A minimal LSP client.</summary>
    private sealed class Client : IDisposable
    {
        private readonly Process _process;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
        private readonly ITestOutputHelper _out;
        private int _nextId;

        public BlockingCollection<JsonObject> Notifications { get; } = new();

        /// <summary>window/logMessage texts.</summary>
        public ConcurrentQueue<string> Logs { get; } = new();

        public Client(ITestOutputHelper output)
        {
            _out = output;
            _process = Process.Start(new ProcessStartInfo("dotnet", $"\"{ServerDll}\"")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            })!;
            _process.ErrorDataReceived += (_, e) => { if (e.Data != null) Safe(() => _out.WriteLine("[stderr] " + e.Data)); };
            _process.BeginErrorReadLine();
            _ = Task.Run(ReadLoopAsync);
        }

        private static void Safe(Action action)
        {
            try { action(); } catch (InvalidOperationException) { /* test already finished */ }
        }

        private async Task ReadLoopAsync()
        {
            var stream = _process.StandardOutput.BaseStream;
            var one = new byte[1];
            while (true)
            {
                var header = new StringBuilder();
                var length = -1;
                while (true)
                {
                    if (await stream.ReadAsync(one) == 0) return;
                    if (one[0] != '\n') { header.Append((char)one[0]); continue; }
                    var line = header.ToString().TrimEnd('\r');
                    header.Clear();
                    if (line.Length == 0) break;
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line.Substring(15).Trim());
                }
                var body = new byte[length];
                var read = 0;
                while (read < length)
                {
                    var n = await stream.ReadAsync(body.AsMemory(read));
                    if (n == 0) return;
                    read += n;
                }
                var message = (JsonObject)JsonNode.Parse(body)!;
                if (message["method"] is JsonNode method)
                {
                    if (message["id"] != null)
                    {
                        // A request from the server (workspace/applyEdit): record it and accept.
                        Notifications.Add(message);
                        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(), ["result"] = new JsonObject { ["applied"] = true } });
                    }
                    else if (method.GetValue<string>() == "window/logMessage")
                    {
                        Logs.Enqueue(message["params"]!["message"]!.GetValue<string>());
                        Safe(() => _out.WriteLine("[server] " + message["params"]!["message"]));
                    }
                    else Notifications.Add(message);
                }
                else if (message["id"]?.GetValue<int>() is int id && _pending.TryRemove(id, out var tcs))
                {
                    if (message["error"] != null) tcs.TrySetException(new Exception(message["error"]!.ToJsonString()));
                    else tcs.TrySetResult(message["result"]?.DeepClone());
                }
            }
        }

        private void Send(JsonObject message)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(message);
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            lock (_process)
            {
                var stream = _process.StandardInput.BaseStream;
                stream.Write(header);
                stream.Write(body);
                stream.Flush();
            }
        }

        public async Task<JsonNode?> RequestAsync(string method, JsonObject parameters, int timeoutSeconds = 60)
        {
            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
            Assert.True(finished == tcs.Task, method + " timed out");
            return await tcs.Task;
        }

        public void Notify(string method, JsonObject parameters) =>
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

        /// <summary>Waits for a notification (or server request) matching the predicate.</summary>
        public JsonObject WaitFor(string method, Func<JsonObject, bool> predicate, int timeoutSeconds = 60)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            var seen = new List<string>();
            while (DateTime.UtcNow < deadline)
            {
                if (!Notifications.TryTake(out var message, 500)) continue;
                var p = message["params"] as JsonObject ?? new JsonObject();
                if (message["method"]!.GetValue<string>() == method && predicate(p)) return p;
                seen.Add(message["method"] + " " + (p["status"]?.ToString() ?? "") + " " + (p["message"]?.ToString() ?? ""));
            }
            throw new TimeoutException($"No {method} notification. Seen: {string.Join(" | ", seen)}");
        }

        public async Task InitializeAsync(string root)
        {
            var result = await RequestAsync("initialize", new JsonObject
            {
                ["processId"] = Environment.ProcessId,
                ["rootUri"] = ToUri(root),
                ["workspaceFolders"] = new JsonArray(new JsonObject { ["uri"] = ToUri(root), ["name"] = "sample" }),
                ["capabilities"] = new JsonObject(),
            });
            Assert.NotNull(result!["capabilities"]!["completionProvider"]);
            Notify("initialized", new JsonObject());
        }

        public void Open(string uri, string text) => Notify("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = "axaml", ["version"] = 1, ["text"] = text },
        });

        public void Change(string uri, string text, int version) => Notify("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = version },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text }),
        });

        public void Dispose()
        {
            try
            {
                Notify("exit", new JsonObject());
                if (!_process.WaitForExit(3000)) _process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                try { _process.Kill(entireProcessTree: true); } catch { /* gone */ }
            }
            _process.Dispose();
        }
    }

    /// <summary>LSP position of the '|' marker in a text, and the text without it.</summary>
    private static (string Text, JsonObject Position) Caret(string text)
    {
        var offset = text.IndexOf('|');
        var before = text.Substring(0, offset);
        var line = before.Count(c => c == '\n');
        var character = offset - (before.LastIndexOf('\n') + 1);
        return (text.Remove(offset, 1), new JsonObject { ["line"] = line, ["character"] = character });
    }

    private static JsonObject At(string uri, JsonObject position) => new()
    {
        ["textDocument"] = new JsonObject { ["uri"] = uri },
        ["position"] = position.DeepClone(),
    };

    [Fact]
    public async Task LanguageFeatures_OverLsp()
    {
        if (!Available()) return;
        using var client = new Client(_out);
        await client.InitializeAsync(SampleDir);
        var uri = ToUri(DemoViewPath);
        var original = File.ReadAllText(DemoViewPath).Replace("\r\n", "\n");

        // Completion: elements, with the textEdit replacing what was typed.
        var (text, position) = Caret(original.Replace("<StackPanel Grid.Row=\"1\"", "<But|\n    <StackPanel Grid.Row=\"1\""));
        client.Open(uri, text);
        var completion = await client.RequestAsync("textDocument/completion", At(uri, position));
        var items = completion!["items"]!.AsArray();
        var button = items.Single(i => i!["label"]!.GetValue<string>() == "Button")!;
        Assert.Equal("Button", button["textEdit"]!["newText"]!.GetValue<string>());
        Assert.Equal(position["character"]!.GetValue<int>() - 3, button["textEdit"]!["range"]!["start"]!["character"]!.GetValue<int>());
        var resolved = await client.RequestAsync("completionItem/resolve", (JsonObject)button.DeepClone());
        Assert.Contains("A standard button control", resolved!["documentation"]!["value"]!.GetValue<string>());

        // Attribute: a snippet that leaves the caret between the quotes and asks for suggestions again.
        (text, position) = Caret(original.Replace("<Button x:Name=\"OkButton\"", "<Button Hor| x:Name=\"OkButton\""));
        client.Change(uri, text, 2);
        completion = await client.RequestAsync("textDocument/completion", At(uri, position));
        var alignment = completion!["items"]!.AsArray().Single(i => i!["label"]!.GetValue<string>() == "HorizontalAlignment")!;
        Assert.Equal("HorizontalAlignment=\"$0\"", alignment["textEdit"]!["newText"]!.GetValue<string>());
        Assert.Equal(2, alignment["insertTextFormat"]!.GetValue<int>());
        Assert.Equal("editor.action.triggerSuggest", alignment["command"]!["command"]!.GetValue<string>());

        // Hover and go to definition on a binding path.
        (text, position) = Caret(original.Replace("{Binding Person.Name}", "{Binding Person.Na|me}"));
        client.Change(uri, text, 3);
        var hover = await client.RequestAsync("textDocument/hover", At(uri, position));
        Assert.Contains("String PersonViewModel.Name", hover!["contents"]!["value"]!.GetValue<string>());
        var definition = await client.RequestAsync("textDocument/definition", At(uri, position));
        Assert.EndsWith("ViewModels/MainViewModel.cs", Uri.UnescapeDataString(definition!["uri"]!.GetValue<string>()));
        Assert.Equal(7, definition["range"]!["start"]!["line"]!.GetValue<int>());

        // Diagnostics are pushed after an edit; the code action fixes the typo.
        client.Change(uri, original.Replace("Text=\"{Binding Title}\"", "Text=\"{Binding Title}\" Foregroud=\"Red\""), 4);
        // (Results for the earlier versions of the document may still arrive first.)
        var diagnostics = client.WaitFor("textDocument/publishDiagnostics",
            p => p["diagnostics"]!.AsArray().Count == 1 && p["diagnostics"]![0]!["code"]!.GetValue<string>() == "XP002");
        var diagnostic = diagnostics["diagnostics"]!.AsArray().Single()!;
        Assert.Equal("XP002", diagnostic["code"]!.GetValue<string>());
        Assert.Equal(1, diagnostic["severity"]!.GetValue<int>());
        var actions = await client.RequestAsync("textDocument/codeAction", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["range"] = diagnostic["range"]!.DeepClone(),
            ["context"] = new JsonObject { ["diagnostics"] = new JsonArray() },
        });
        var fix = actions!.AsArray().First()!;
        Assert.Equal("Change to 'Foreground'", fix["title"]!.GetValue<string>());
        Assert.Equal("Foreground", fix["edit"]!["changes"]![uri]![0]!["newText"]!.GetValue<string>());

        // Structure, colours and semantic tokens.
        client.Change(uri, original, 5);
        client.WaitFor("textDocument/publishDiagnostics", p => p["diagnostics"]!.AsArray().Count == 0);
        var request = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } };
        var symbols = await client.RequestAsync("textDocument/documentSymbol", (JsonObject)request.DeepClone());
        Assert.Equal("UserControl", symbols![0]!["name"]!.GetValue<string>());
        Assert.Equal(4, symbols[0]!["children"]!.AsArray().Count);
        var colors = await client.RequestAsync("textDocument/documentColor", (JsonObject)request.DeepClone());
        Assert.Equal(0x46 / 255.0, colors!.AsArray().Single()!["color"]!["red"]!.GetValue<double>(), 3); // SteelBlue
        var tokens = await client.RequestAsync("textDocument/semanticTokens/full", (JsonObject)request.DeepClone());
        Assert.True(tokens!["data"]!.AsArray().Count >= 5 * 4);
        // The whole document is classified now: far more tokens than the markup extensions alone, none of them
        // spanning lines (length within the line), and the colours of a scheme are served for the client to apply.
        Assert.True(tokens["data"]!.AsArray().Count >= 5 * 150, "tokens: " + tokens["data"]!.AsArray().Count / 5);
        var schemeColors = await client.RequestAsync("xamlpane/colorScheme", new JsonObject { ["scheme"] = "classic", ["dark"] = false });
        Assert.Equal("#A31515", schemeColors!["xamlElement"]!.GetValue<string>());
        Assert.Equal("#FF0000", schemeColors["xamlProperty"]!.GetValue<string>());
        Assert.Empty((await client.RequestAsync("xamlpane/colorScheme", new JsonObject { ["scheme"] = "editor" }))!.AsObject());

        // Style indicators: an inlay hint after each element that a style of the document applies to.
        var hints = await client.RequestAsync("textDocument/inlayHint", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["range"] = new JsonObject { ["start"] = new JsonObject { ["line"] = 0, ["character"] = 0 }, ["end"] = new JsonObject { ["line"] = 100, ["character"] = 0 } },
        });
        var lines = original.Split('\n');
        var title = hints!.AsArray().Single(h => lines[h!["position"]!["line"]!.GetValue<int>()].Contains("Classes=\"title\""))!;
        Assert.Equal("S", title["label"]![0]!["value"]!.GetValue<string>());
        Assert.Contains("TextBlock.title", title["label"]![0]!["tooltip"]!["value"]!.GetValue<string>());
        Assert.Contains("FontSize", title["label"]![0]!["tooltip"]!["value"]!.GetValue<string>());
        Assert.Contains("<Style Selector=\"TextBlock.title\"", lines[title["label"]![0]!["location"]!["range"]!["start"]!["line"]!.GetValue<int>()]);
        // A client with its own "reveal" command gets a command instead of the location.
        client.Notify("xamlpane/configuration", new JsonObject { ["revealCommand"] = "test.reveal" });
        await Task.Delay(300);
        var withCommand = await client.RequestAsync("textDocument/inlayHint", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } });
        var command = withCommand!.AsArray().Single(h => lines[h!["position"]!["line"]!.GetValue<int>()].Contains("Classes=\"title\""))!["label"]![0]!["command"]!;
        Assert.Equal("test.reveal", command["command"]!.GetValue<string>());
        Assert.Equal(uri, command["arguments"]![0]!.GetValue<string>());
        Assert.Contains("<Style Selector=\"TextBlock.title\"", lines[command["arguments"]![1]!.GetValue<int>()]);
        client.Notify("xamlpane/configuration", new JsonObject { ["revealCommand"] = "" });
        await Task.Delay(300);
        // ... and they, like diagnostics, can be switched off.
        client.Notify("xamlpane/configuration", new JsonObject { ["styleIndicators"] = false });
        await Task.Delay(300);
        hints = await client.RequestAsync("textDocument/inlayHint", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } });
        Assert.Empty(hints!.AsArray());
        client.Notify("xamlpane/configuration", new JsonObject { ["styleIndicators"] = true });

        // A new event handler goes into the code-behind through workspace/applyEdit.
        (text, position) = Caret(original.Replace("<Button x:Name=\"OkButton\"", "<Button x:Name=\"Save\" Click=\"|\" />\n      <Button x:Name=\"OkButton\""));
        client.Change(uri, text, 6);
        completion = await client.RequestAsync("textDocument/completion", At(uri, position));
        var create = completion!["items"]!.AsArray().Single(i => i!["label"]!.GetValue<string>() == "<New Event Handler>")!;
        Assert.Equal("Save_Click", create["textEdit"]!["newText"]!.GetValue<string>());
        await client.RequestAsync("workspace/executeCommand", new JsonObject
        {
            ["command"] = create["command"]!["command"]!.GetValue<string>(),
            ["arguments"] = create["command"]!["arguments"]!.DeepClone(),
        });
        var apply = client.WaitFor("workspace/applyEdit", _ => true, 15);
        var change = apply["edit"]!["changes"]!.AsObject().Single();
        Assert.EndsWith("DemoView.axaml.cs", change.Key);
        Assert.Contains("private void Save_Click(object? sender, RoutedEventArgs e)", change.Value![0]!["newText"]!.GetValue<string>());
    }

    [Fact]
    public async Task Preview_SendsFrames_AndPicksElements()
    {
        if (!Available()) return;
        using var client = new Client(_out);
        await client.InitializeAsync(SampleDir);
        var uri = ToUri(DemoViewPath);
        var text = File.ReadAllText(DemoViewPath).Replace("\r\n", "\n");
        client.Open(uri, text);

        await client.RequestAsync("xamlpane/preview/start", new JsonObject { ["uri"] = uri, ["scale"] = 1 });
        var frame = client.WaitFor("xamlpane/preview/frame", p => p["width"]!.GetValue<int>() > 0, 90);
        _out.WriteLine($"frame {frame["width"]}x{frame["height"]} scale {frame["scale"]}");
        Assert.Equal(420, frame["width"]!.GetValue<int>()); // d:DesignWidth
        Assert.Equal(300, frame["height"]!.GetValue<int>());
        var pixels = Convert.FromBase64String(frame["data"]!.GetValue<string>());
        Assert.Equal(420 * 300 * 4, pixels.Length);
        Assert.Contains(pixels, b => b != 0);

        // Ctrl+Click: which element is at the title? (Once the designer hook has re-sent the document.)
        JsonNode? pick = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            pick = await client.RequestAsync("xamlpane/preview/pick", new JsonObject { ["uri"] = uri, ["x"] = 40, ["y"] = 30 });
            if (pick?["error"] == null) break;
            await Task.Delay(500);
        }
        Assert.True(pick?["error"] == null, pick?["error"]?.ToString());
        _out.WriteLine("pick: " + pick!.ToJsonString());
        var line = text.Split('\n')[pick["line"]!.GetValue<int>()];
        Assert.Contains("<TextBlock Classes=\"title\"", line);
        Assert.Equal("TextBlock", pick["type"]!.GetValue<string>());

        // Finer elements: what is under a point, and what it maps to in the document.
        async Task<string> PickAt(double x, double y)
        {
            var result = await client.RequestAsync("xamlpane/preview/pick", new JsonObject { ["uri"] = uri, ["x"] = x, ["y"] = y });
            var where = result?["error"] != null ? "error: " + result["error"] : text.Split('\n')[result!["line"]!.GetValue<int>()].Trim();
            _out.WriteLine($"pick ({x},{y}): {result?["type"]} -> {where}");
            return where;
        }
        Assert.StartsWith("<TextBlock Text=\"{Binding Person.Name}\"", await PickAt(24, 62));   // text in a StackPanel
        Assert.StartsWith("<controls:Badge", await PickAt(52, 60));                              // a custom control
        Assert.StartsWith("<Button x:Name=\"OkButton\"", await PickAt(88, 62));                  // inside a Button's template: the Button
        Assert.StartsWith("<TextBlock Text=\"{Binding Name}\"", await PickAt(34, 108));          // an item created from a DataTemplate
        Assert.StartsWith("<ListBox", await PickAt(300, 250));                                    // empty area of the list
        Assert.StartsWith("<StackPanel", await PickAt(300, 62));                                  // empty area of a panel: the panel
        Assert.StartsWith("<UserControl", await PickAt(5, 60));                                   // the margin around the Grid: the root element

        // Preview -> source: "pick" also says where the element ends, so the editor can select all of it.
        static int OffsetOf(string t, int line, int character)
        {
            var offset = 0;
            for (var l = 0; l < line; l++) offset = t.IndexOf('\n', offset) + 1;
            return offset + character;
        }
        var button = (await client.RequestAsync("xamlpane/preview/pick", new JsonObject { ["uri"] = uri, ["x"] = 88, ["y"] = 62 }))!;
        var buttonStart = OffsetOf(text, button["line"]!.GetValue<int>(), button["character"]!.GetValue<int>());
        var buttonEnd = OffsetOf(text, button["endLine"]!.GetValue<int>(), button["endCharacter"]!.GetValue<int>());
        var buttonXaml = text.Substring(buttonStart, buttonEnd - buttonStart);
        _out.WriteLine("picked element: " + buttonXaml);
        Assert.StartsWith("<Button x:Name=\"OkButton\"", buttonXaml);
        Assert.Equal("Button", button["name"]!.GetValue<string>());   // the element as the XAML has it: the label of the selection frame
        Assert.True(buttonXaml.EndsWith("/>", StringComparison.Ordinal) || buttonXaml.EndsWith("</Button>", StringComparison.Ordinal), buttonXaml);

        // Source -> preview: where the element at a caret position is shown.
        async Task<JsonNode> LocateAt(string marker)
        {
            var offset = text.IndexOf(marker, StringComparison.Ordinal) + 2;
            var before = text.Substring(0, offset);
            var line = before.Count(c => c == '\n');
            var located = await client.RequestAsync("xamlpane/preview/locate", new JsonObject
            {
                ["uri"] = uri, ["line"] = line, ["character"] = offset - (before.LastIndexOf('\n') + 1),
            });
            _out.WriteLine($"locate {marker}: {located?.ToJsonString()}");
            return located!;
        }
        var title = await LocateAt("Classes=\"title\"");
        Assert.Equal("TextBlock", title["name"]!.GetValue<string>());
        var titleRect = Assert.Single(title["rects"]!.AsArray())!;
        Assert.True(titleRect["x"]!.GetValue<double>() <= 40 && titleRect["x"]!.GetValue<double>() + titleRect["width"]!.GetValue<double>() >= 40);
        Assert.True(titleRect["y"]!.GetValue<double>() <= 30 && titleRect["y"]!.GetValue<double>() + titleRect["height"]!.GetValue<double>() >= 30);
        // An item template: every item created from it.
        var items = await LocateAt("Text=\"{Binding Name}\"");
        Assert.True(items["rects"]!.AsArray().Count > 1, items.ToJsonString());

        // The document under several conditions; what the layout checks find is published with the diagnostics.
        while (client.Notifications.TryTake(out _)) { }
        var shown = (await client.RequestAsync("xamlpane/preview/variants", new JsonObject
        {
            ["uri"] = uri, ["show"] = true, ["selection"] = "Light,Dark;Phone;;", ["maxWidth"] = 200, ["maxHeight"] = 200,
        }))!;
        Assert.Equal(new[] { "Phone · Light", "Phone · Dark" }, shown["names"]!.AsArray().Select(n => n!.GetValue<string>()));
        var light = client.WaitFor("xamlpane/preview/variant", p => p["index"]!.GetValue<int>() == 0, 30);
        Assert.Equal("Phone · Light", light["name"]!.GetValue<string>());
        Assert.True(light["width"]!.GetValue<int>() <= 200 && light["height"]!.GetValue<int>() <= 200);
        Assert.Equal(390, light["viewWidth"]!.GetValue<double>());
        Assert.Equal(844, light["viewHeight"]!.GetValue<double>());
        // SteelBlue on white: 4.1:1.
        var issue = light["issues"]!.AsArray().First(i => i!["message"]!.GetValue<string>().Contains("\"Demo\""))!;
        Assert.Contains("Classes=\"title\"", text.Split('\n')[issue["line"]!.GetValue<int>()]);
        static JsonNode? Contrast(JsonNode p) => p["diagnostics"]!.AsArray().FirstOrDefault(d => d!["code"]!.GetValue<string>() == "XP024");
        var published = Contrast(client.WaitFor("textDocument/publishDiagnostics", p => Contrast(p) != null, 30))!;
        _out.WriteLine(published.ToJsonString());
        Assert.Equal(issue["line"]!.GetValue<int>(), published["range"]!["start"]!["line"]!.GetValue<int>());
        Assert.EndsWith("[Phone · Light]", published["message"]!.GetValue<string>());
        // Closed: its findings go away.
        await client.RequestAsync("xamlpane/preview/variants", new JsonObject { ["uri"] = uri, ["show"] = false });
        client.WaitFor("textDocument/publishDiagnostics", p => Contrast(p) == null, 30);

        // An edit is rendered: a larger design size gives a larger frame.
        while (client.Notifications.TryTake(out _)) { }
        client.Change(uri, text.Replace("d:DesignWidth=\"420\"", "d:DesignWidth=\"500\""), 2);
        var resized = client.WaitFor("xamlpane/preview/frame", p => p["width"]!.GetValue<int>() == 500, 30);
        Assert.Equal(300, resized["height"]!.GetValue<int>());

        // Broken XAML is reported with its position.
        client.Change(uri, text.Replace("<ListBox Grid.Row=\"2\"", "<NoSuchControl /><ListBox Grid.Row=\"2\""), 3);
        var error = client.WaitFor("xamlpane/preview/status", p => p["status"]!.GetValue<string>() == "error", 30);
        _out.WriteLine("error: " + error.ToJsonString());
        Assert.Contains("<NoSuchControl", text.Replace("<ListBox Grid.Row=\"2\"", "<NoSuchControl /><ListBox Grid.Row=\"2\"").Split('\n')[error["line"]!.GetValue<int>()]);

        await client.RequestAsync("xamlpane/preview/stop", new JsonObject { ["uri"] = uri });
    }

    /// <summary>
    /// VS Code sends a click as two requests, "down" then "up", without waiting in between. The server used to run
    /// every request on the thread pool, so the "up" could overtake the "down": the click was lost and the control
    /// stayed pressed. Input requests are now handled in order.
    /// </summary>
    [Fact]
    public async Task Preview_InputRequests_AreHandledInOrder()
    {
        if (!Available()) return;
        using var client = new Client(_out);
        await client.InitializeAsync(SampleDir);
        var uri = ToUri(DemoViewPath);
        var text = File.ReadAllText(DemoViewPath).Replace("\r\n", "\n")
            .Replace("<TextBlock Classes=\"title\" Text=\"{Binding Title}\" />", "<CheckBox Content=\"Check me\" />");
        Assert.Contains("<CheckBox Content=\"Check me\" />", text);
        client.Open(uri, text);
        await client.RequestAsync("xamlpane/preview/start", new JsonObject { ["uri"] = uri, ["scale"] = 1 });
        var frame = client.WaitFor("xamlpane/preview/frame", p => p["width"]!.GetValue<int>() > 0, 90);
        var pick = await client.RequestAsync("xamlpane/preview/pick", new JsonObject { ["uri"] = uri, ["x"] = 26, ["y"] = 32 });
        Assert.Equal("CheckBox", pick?["type"]?.GetValue<string>());

        // The pixels of the CheckBox's box (16..48, 16..48).
        static byte[] Box(JsonObject f)
        {
            var pixels = Convert.FromBase64String(f["data"]!.GetValue<string>());
            var width = f["width"]!.GetValue<int>();
            var box = new byte[32 * 32 * 4];
            for (var row = 0; row < 32; row++) Array.Copy(pixels, ((16 + row) * width + 16) * 4, box, row * 32 * 4, 32 * 4);
            return box;
        }
        JsonObject Input(string kind, double x, double y) => new JsonObject { ["uri"] = uri, ["kind"] = kind, ["x"] = x, ["y"] = y, ["button"] = "Left" };

        JsonObject Settled()
        {
            // The last frame once nothing has changed for a second (hover and press animations are over).
            var deadline = DateTime.UtcNow.AddSeconds(8);
            var quietSince = DateTime.UtcNow;
            while (DateTime.UtcNow < deadline && DateTime.UtcNow - quietSince < TimeSpan.FromSeconds(1))
            {
                if (client.Notifications.TryTake(out var n, 100) && n["method"]?.GetValue<string>() == "xamlpane/preview/frame")
                {
                    frame = (JsonObject)n["params"]!;
                    quietSince = DateTime.UtcNow;
                }
            }
            return frame;
        }

        await client.RequestAsync("xamlpane/preview/input", Input("move", 300, 250));
        var states = new List<byte[]> { Box(Settled()) };
        for (var i = 0; i < 6; i++)
        {
            _ = client.RequestAsync("xamlpane/preview/input", Input("down", 26, 32));
            _ = client.RequestAsync("xamlpane/preview/input", Input("up", 26, 32));
            _ = client.RequestAsync("xamlpane/preview/input", Input("move", 300, 250));
            states.Add(Box(Settled()));
        }
        await client.RequestAsync("xamlpane/preview/stop", new JsonObject { ["uri"] = uri });
        // Every click toggles: the settled pictures alternate between "unchecked" and "checked" (a lost click repeats
        // the previous one, a stuck press shows a third picture).
        for (var i = 1; i < states.Count; i++)
        {
            Assert.False(states[i].AsSpan().SequenceEqual(states[i - 1]), $"click {i} did not toggle the CheckBox");
            if (i >= 2) Assert.True(states[i].AsSpan().SequenceEqual(states[i - 2]), $"click {i} left the CheckBox in another state");
        }
    }

    [Fact]
    public async Task Preview_FormFactor_AndHosts()
    {
        if (!Available()) return;
        using var client = new Client(_out);
        await client.InitializeAsync(SampleDir);
        var uri = ToUri(DemoViewPath);
        client.Open(uri, File.ReadAllText(DemoViewPath).Replace("\r\n", "\n"));

        // A form factor replaces the design size of the document ...
        await client.RequestAsync("xamlpane/preview/start", new JsonObject
        {
            ["uri"] = uri, ["scale"] = 1, ["size"] = new JsonObject { ["width"] = 390, ["height"] = 844 },
        });
        var frame = client.WaitFor("xamlpane/preview/frame", p => p["width"]!.GetValue<int>() == 390, 90);
        Assert.Equal(844, frame["height"]!.GetValue<int>());
        // ... rotated ...
        await client.RequestAsync("xamlpane/preview/options", new JsonObject { ["uri"] = uri, ["size"] = new JsonObject { ["width"] = 844, ["height"] = 390 } });
        frame = client.WaitFor("xamlpane/preview/frame", p => p["width"]!.GetValue<int>() == 844, 30);
        Assert.Equal(390, frame["height"]!.GetValue<int>());
        // ... and null gives the document's own size back.
        await client.RequestAsync("xamlpane/preview/options", new JsonObject { ["uri"] = uri, ["size"] = null });
        frame = client.WaitFor("xamlpane/preview/frame", p => p["width"]!.GetValue<int>() == 420, 30);
        Assert.Equal(300, frame["height"]!.GetValue<int>());

        // The applications that can host the document.
        var hosts = await client.RequestAsync("xamlpane/hosts", new JsonObject { ["uri"] = uri });
        var host = hosts!.AsArray().Single()!;
        Assert.Equal("SampleApp", host["name"]!.GetValue<string>());
        Assert.True(host["current"]!.GetValue<bool>());

        await client.RequestAsync("xamlpane/preview/stop", new JsonObject { ["uri"] = uri });
    }

    /// <summary>Brightness (0..765) of the top-left corner of a frame notification.</summary>
    private static int Corner(JsonObject frame)
    {
        var pixels = Convert.FromBase64String(frame["data"]!.GetValue<string>());
        var offset = (2 * frame["width"]!.GetValue<int>() + 2) * 4;
        return pixels[offset] + pixels[offset + 1] + pixels[offset + 2];
    }

    [Fact]
    public async Task Settings_ThemeInjection_ShadowCopy_FpsLimit()
    {
        if (!Available()) return;
        using var client = new Client(_out);
        await client.InitializeAsync(SampleDir);
        var uri = ToUri(DemoViewPath);
        var text = File.ReadAllText(DemoViewPath).Replace("\r\n", "\n");
        client.Open(uri, text);

        // Theme injection: Dark gives a dark background ...
        await client.RequestAsync("xamlpane/preview/start", new JsonObject { ["uri"] = uri, ["scale"] = 1, ["theme"] = "Dark" });
        var frame = client.WaitFor("xamlpane/preview/frame", p => Corner(p) < 150, 90);
        _out.WriteLine($"dark corner {Corner(frame)}");
        Assert.Contains(client.Logs, l => l.Contains("xamlpane-previewer-shadow")); // runs from a shadow copy by default

        // ... but not when the root element is not one of the configured tags ...
        client.Notify("xamlpane/configuration", new JsonObject { ["themeTags"] = "Window" });
        await Task.Delay(200);
        await client.RequestAsync("xamlpane/preview/options", new JsonObject { ["uri"] = uri });
        frame = client.WaitFor("xamlpane/preview/frame", p => Corner(p) > 600, 30);
        _out.WriteLine($"not injected corner {Corner(frame)}");
        client.Notify("xamlpane/configuration", new JsonObject { ["themeTags"] = "Window,UserControl" });
        await Task.Delay(200);
        await client.RequestAsync("xamlpane/preview/options", new JsonObject { ["uri"] = uri });
        client.WaitFor("xamlpane/preview/frame", p => Corner(p) < 150, 30);

        // ... and the injected XAML can be replaced.
        client.Notify("xamlpane/configuration", new JsonObject { ["darkThemeStyle"] = ThemeInjectionSettings.DefaultLightThemeStyle });
        await Task.Delay(200);
        await client.RequestAsync("xamlpane/preview/options", new JsonObject { ["uri"] = uri });
        client.WaitFor("xamlpane/preview/frame", p => Corner(p) > 600, 30);
        client.Notify("xamlpane/configuration", new JsonObject { ["darkThemeStyle"] = "" });

        // Shadow copy off: the designer host runs from the build output.
        while (client.Logs.TryDequeue(out _)) { }
        client.Notify("xamlpane/configuration", new JsonObject { ["shadowCopy"] = false });
        await Task.Delay(200);
        await client.RequestAsync("xamlpane/preview/start", new JsonObject { ["uri"] = uri, ["scale"] = 1, ["theme"] = "None" });
        string? commandLine = null;
        for (var i = 0; i < 300 && commandLine == null; i++)
        {
            commandLine = client.Logs.FirstOrDefault(l => l.Contains(" exec "));
            if (commandLine == null) await Task.Delay(100);
        }
        Assert.NotNull(commandLine);
        while (client.Notifications.TryTake(out _)) { }
        client.WaitFor("xamlpane/preview/frame", p => p["width"]!.GetValue<int>() == 420, 90);
        Assert.DoesNotContain("xamlpane-previewer-shadow", commandLine);
        Assert.Contains(Path.Combine(SampleDir, "bin", "Debug", "net8.0", "SampleApp.dll"), commandLine, StringComparison.OrdinalIgnoreCase);
        client.Notify("xamlpane/configuration", new JsonObject { ["shadowCopy"] = true });

        // FPS limit: something that animates all the time, counted with and without the limit. It goes last, on top of
        // the ListBox of the same row: the host only sends frames whose pixels changed, a hidden animation sends none.
        client.Change(uri, text.Replace("</Grid>", "<ProgressBar IsIndeterminate=\"True\" Grid.Row=\"2\" VerticalAlignment=\"Bottom\" /></Grid>"), 2);
        await Task.Delay(2000);
        int Count(int seconds)
        {
            while (client.Notifications.TryTake(out _)) { }
            var until = DateTime.UtcNow.AddSeconds(seconds);
            var n = 0;
            while (DateTime.UtcNow < until)
            {
                if (client.Notifications.TryTake(out var m, 100) && m["method"]!.GetValue<string>() == "xamlpane/preview/frame") n++;
            }
            return n;
        }
        var unlimited = Count(3);
        if (unlimited < 10 && !OperatingSystem.IsWindows())
        {
            // Seen in a Linux container without a display: the designer host renders the document once and no
            // animation frames, so there is nothing to limit.
            _out.WriteLine($"SKIPPED the FPS limit: the designer host produced {unlimited} animation frames in 3 s.");
            await client.RequestAsync("xamlpane/preview/stop", new JsonObject { ["uri"] = uri });
            return;
        }
        client.Notify("xamlpane/configuration", new JsonObject { ["fpsLimit"] = 5 });
        await Task.Delay(500);
        var limited = Count(3);
        _out.WriteLine($"frames in 3 s: unlimited {unlimited}, limited to 5 fps {limited}");
        Assert.True(unlimited >= 30, $"the animation should produce many frames, got {unlimited}");
        Assert.InRange(limited, 8, 18);

        await client.RequestAsync("xamlpane/preview/stop", new JsonObject { ["uri"] = uri });
    }

    [Fact]
    public async Task Preview_Restarts_WhenTheApplicationIsRebuilt()
    {
        if (!Available()) return;
        using var client = new Client(_out);
        await client.InitializeAsync(SampleDir);
        var uri = ToUri(DemoViewPath);
        client.Open(uri, File.ReadAllText(DemoViewPath).Replace("\r\n", "\n"));
        await client.RequestAsync("xamlpane/preview/start", new JsonObject { ["uri"] = uri, ["scale"] = 1 });
        client.WaitFor("xamlpane/preview/frame", p => p["width"]!.GetValue<int>() == 420, 90);

        // What a build does as far as the server can tell: the application's assembly is written again.
        var assembly = Path.Combine(SampleDir, "bin", "Debug", "net8.0", "SampleApp.dll");
        var before = File.GetLastWriteTimeUtc(assembly);
        while (client.Notifications.TryTake(out _)) { }
        while (client.Logs.TryDequeue(out _)) { }
        File.SetLastWriteTimeUtc(assembly, DateTime.UtcNow);
        try
        {
            // The old host is stopped, a new one started from a fresh copy, and the document rendered again.
            client.WaitFor("xamlpane/preview/status", p => p["status"]!.GetValue<string>() == "starting", 30);
            var frame = client.WaitFor("xamlpane/preview/frame", p => p["width"]!.GetValue<int>() == 420, 90);
            Assert.Equal(300, frame["height"]!.GetValue<int>());
            Assert.Contains(client.Logs, l => l.Contains("the application was rebuilt, restarting the previewer"));
            Assert.Equal(2, client.Logs.Count(l => l.Contains(" exec ")) + 1); // one more designer host was launched
        }
        finally
        {
            File.SetLastWriteTimeUtc(assembly, before);
        }
        await client.RequestAsync("xamlpane/preview/stop", new JsonObject { ["uri"] = uri });
    }

    private static void CopyDirectory(string from, string to, params string[] skip)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(from))
        {
            if (!skip.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase)) CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)), skip);
        }
    }

    [Fact]
    public async Task Preview_BuildsTheApplication_WhenItWasNotBuilt()
    {
        if (!Available()) return;
        // A copy of the sample that was never built (no bin, no obj).
        var dir = Path.Combine(Path.GetTempPath(), "xamlpane-tests", "autobuild-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        CopyDirectory(SampleDir, dir, "bin", "obj", ".vs");
        try
        {
            using var client = new Client(_out);
            await client.InitializeAsync(dir);
            var file = Path.Combine(dir, "Views", "DemoView.axaml");
            var uri = ToUri(file);
            client.Open(uri, File.ReadAllText(file).Replace("\r\n", "\n"));

            await client.RequestAsync("xamlpane/preview/start", new JsonObject { ["uri"] = uri, ["scale"] = 1 });
            var building = client.WaitFor("xamlpane/preview/status", p => p["status"]!.GetValue<string>() == "building", 120);
            Assert.Contains("SampleApp", building["message"]!.GetValue<string>());
            var frame = client.WaitFor("xamlpane/preview/frame", p => p["width"]!.GetValue<int>() == 420, 300);
            Assert.Equal(300, frame["height"]!.GetValue<int>());
            Assert.True(File.Exists(Path.Combine(dir, "bin", "Debug", "net8.0", "SampleApp.dll")));
            Assert.Contains(client.Logs, l => l.Contains("Build of 'SampleApp' succeeded."));

            // Redundant default values: a style in another file of the project that sets the property keeps the
            // attribute (it may be there to win over that style).
            var text = File.ReadAllText(file).Replace("\r\n", "\n");
            var edited = text.Replace("<TextBlock Classes=\"title\"", "<TextBlock Classes=\"title\" Grid.Row=\"0\" TextWrapping=\"NoWrap\"");
            client.Change(uri, edited, 2);
            var both = client.WaitFor("textDocument/publishDiagnostics", p => p["diagnostics"]!.AsArray().Count == 2, 30);
            Assert.All(both["diagnostics"]!.AsArray(), d => Assert.Equal("XP020", d!["code"]!.GetValue<string>()));
            File.WriteAllText(Path.Combine(dir, "Extra.axaml"),
                "<Styles xmlns=\"https://github.com/avaloniaui\"><Style Selector=\"TextBlock\"><Setter Property=\"TextWrapping\" Value=\"Wrap\" /></Style></Styles>");
            await Task.Delay(3500); // the project's files are looked at every few seconds
            client.Change(uri, edited + "\n", 3);
            var one = client.WaitFor("textDocument/publishDiagnostics", p => p["diagnostics"]!.AsArray().Count == 1, 30);
            Assert.Contains("Grid.Row", one["diagnostics"]![0]!["message"]!.GetValue<string>());
            File.Delete(Path.Combine(dir, "Extra.axaml"));

            // A build that fails is reported, with the compiler's errors, and not repeated in a loop.
            await client.RequestAsync("xamlpane/preview/stop", new JsonObject { ["uri"] = uri });
            await Task.Delay(1500);
            Directory.Delete(Path.Combine(dir, "bin"), true);
            File.AppendAllText(Path.Combine(dir, "Program.cs"), "\nthis does not compile\n");
            while (client.Notifications.TryTake(out _)) { }
            await client.RequestAsync("xamlpane/preview/start", new JsonObject { ["uri"] = uri, ["scale"] = 1 });
            var failed = client.WaitFor("xamlpane/preview/status", p => p["status"]!.GetValue<string>() == "needsBuild", 180);
            _out.WriteLine("failed build: " + failed["message"]);
            Assert.Contains("Building 'SampleApp' failed", failed["message"]!.GetValue<string>());
            Assert.Contains("error CS", failed["message"]!.GetValue<string>());
            await client.RequestAsync("xamlpane/preview/stop", new JsonObject { ["uri"] = uri });
        }
        finally
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try { Directory.Delete(dir, true); break; }
                catch (Exception) { await Task.Delay(1000); }
            }
        }
    }
}
