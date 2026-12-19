using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using XamlPane.LanguageService;
using XamlPane.Previewer;
using XamlPane.Previewer.Protocol;

namespace XamlPane.Server;

/// <summary>
/// Live previews for the client, one per document. Requests (client → server):
/// <c>avalonia/preview/start {uri, scale?, theme?, size?: {width, height} | null, host?: project path}</c>, <c>stop {uri}</c>, <c>options {uri, scale?, theme?, size?}</c>,
/// <c>input {uri, kind: move|down|up|wheel, x, y, button?, deltaX?, deltaY?, modifiers?}</c> and
/// <c>place {uri, x, y, type}</c> → <c>{edit, message, line, character}</c> or <c>{error}</c> (a control dropped onto
/// the preview: the edit that adds it to the panel under that point),
/// <c>move {uri, line, character, dx, dy, dropX?, dropY?}</c> and <c>resize {uri, line, character, width?, height?}</c>
/// → <c>{edit, message, newOffset, kind}</c> or <c>{error}</c> (the element whose start tag is at line/character, as
/// "pick" returned it, dragged in the preview: see XamlLanguageService.CreateMove / CreateResize),
/// <c>build {uri}</c> (builds the host application; the preview restarts when its output changes) and
/// <c>pick {uri, x, y}</c> → <c>{line, character, endLine?, endCharacter?, type, name?, x, y, width, height}</c> (end: after the
/// whole element, not for the root; name: the element as the XAML has it, type: the control's type) and
/// <c>locate {uri, line, character}</c> → <c>{name, rects: [{x, y, width, height}]}</c>, <c>{stale: true}</c> (the
/// preview does not show this text yet) or <c>{}</c> (where the element at that position is shown in the preview).
/// <c>variants {uri, show, selection?, maxWidth?, maxHeight?, scale?}</c> → <c>{selection, cultures, names}</c> (the document
/// under several conditions, see VariantSelection; while shown they are made again after every edit, and what the layout
/// checks find is published with the document's diagnostics).
/// Notifications (server → client): <c>xamlpane/preview/variants {uri, names, cultures}</c> (new pictures are on their way),
/// <c>xamlpane/preview/variant {uri, index, name, error? | width, height, scale, viewWidth, viewHeight, data, issues: [{code, warning, message,
/// x, y, width, height, line?, character?}]}</c>, <c>avalonia/preview/status {uri, status, host?, message?, line?, character?}</c> and
/// <c>avalonia/preview/frame {uri, width, height, scale, data}</c> (data: base64 RGBA, top-down).
/// </summary>
internal sealed class PreviewManager : IDisposable
{
    private readonly JsonRpc _rpc;
    private readonly Workspace _workspace;
    private readonly Func<string, string?> _getText;
    private readonly Action<string> _log;
    private readonly Action<string, string, IReadOnlyList<LayoutFinding>> _onFindings;
    private readonly ConcurrentDictionary<string, Preview> _previews = new();

    public PreviewManager(JsonRpc rpc, Workspace workspace, Func<string, string?> getText, Action<string> log,
        Action<string, string, IReadOnlyList<LayoutFinding>> onFindings)
    {
        _rpc = rpc;
        _workspace = workspace;
        _getText = getText;
        _log = log;
        _onFindings = onFindings;
    }

    public async Task<JsonNode?> HandleAsync(string method, JsonObject p)
    {
        var uri = p["uri"]?.GetValue<string>() ?? "";
        switch (method)
        {
            case "xamlpane/preview/start":
            {
                Stop(uri);
                var preview = new Preview(this, uri);
                preview.ApplyOptions(p);
                _previews[uri] = preview;
                _ = Task.Run(preview.RunAsync);
                return true;
            }
            case "xamlpane/preview/stop":
                Stop(uri);
                return true;
            case "xamlpane/preview/options":
                if (_previews.TryGetValue(uri, out var target))
                {
                    target.ApplyOptions(p);
                    await target.SendDpiAsync().ConfigureAwait(false);
                    await target.SendXamlAsync().ConfigureAwait(false);
                }
                return true;
            case "xamlpane/preview/input":
                if (_previews.TryGetValue(uri, out var input)) await input.SendInputAsync(p).ConfigureAwait(false);
                return null;
            case "xamlpane/preview/build":
                if (_previews.TryGetValue(uri, out var build)) _ = Task.Run(build.BuildNowAsync);
                return true;
            case "xamlpane/preview/move":
            case "xamlpane/preview/resize":
                return _previews.TryGetValue(uri, out var design)
                    ? await design.DesignAsync(p, method.EndsWith("/move", StringComparison.Ordinal)).ConfigureAwait(false)
                    : new JsonObject { ["error"] = "The previewer is not running." };
            case "xamlpane/preview/place":
                return _previews.TryGetValue(uri, out var place) ? await place.PlaceAsync(p).ConfigureAwait(false) : new JsonObject { ["error"] = "The previewer is not running." };
            case "xamlpane/preview/pick":
                return _previews.TryGetValue(uri, out var pick) ? await pick.PickAsync(p).ConfigureAwait(false) : null;
            case "xamlpane/preview/variants":
                return _previews.TryGetValue(uri, out var variants) ? variants.SetVariants(p) : new JsonObject { ["error"] = "The previewer is not running." };
            case "xamlpane/preview/locate":
                return _previews.TryGetValue(uri, out var locate) ? await locate.LocateAsync(p).ConfigureAwait(false) : new JsonObject();
            default:
                return null;
        }
    }

    public void OnDocumentChanged(string uri)
    {
        if (_previews.TryGetValue(uri, out var preview)) preview.ScheduleUpdate();
    }

    private void Stop(string uri)
    {
        if (_previews.TryRemove(uri, out var preview)) preview.Dispose();
    }

    public void Dispose()
    {
        foreach (var uri in _previews.Keys.ToList()) Stop(uri);
    }

    private sealed class Preview : IDisposable
    {
        private readonly PreviewManager _owner;
        private readonly string _uri;
        private readonly CancellationTokenSource _cts = new();
        private PreviewerSession? _session;
        private XamlSourceMap? _sentMap;
        private volatile bool _sentLoaded; // the host shows the last sent XAML
        private (XamlSourceMap Map, XamlDocument Document)? _sentDocument;
        private CancellationTokenSource? _updateTimer;
        private double _scale = 1;
        private PreviewerTheme _theme = PreviewerTheme.None;
        private DesignSize? _size;
        private string? _host;
        private string? _hostName;
        private readonly FrameRateLimiter _limiter = new();
        private readonly SemaphoreSlim _frameGate = new(1, 1);
        private static readonly bool TraceEnabled = Environment.GetEnvironmentVariable("XAMLPANE_TRACE") == "1";

        /// <summary>Protocol trace (XAMLPANE_TRACE=1): what is sent to and received from the preview host.</summary>
        private void Trace(string message)
        {
            if (TraceEnabled) _owner._log($"[trace {DateTime.UtcNow:HH:mm:ss.fff}] {message}");
        }
        private string? _hostStamp;

        public Preview(PreviewManager owner, string uri)
        {
            _owner = owner;
            _uri = uri;
        }

        public void ApplyOptions(JsonObject p)
        {
            if (p["scale"]?.GetValue<double>() is double scale && scale > 0) _scale = Math.Max(0.1, Math.Min(8, scale));
            if (p["theme"]?.GetValue<string>() is string theme && Enum.TryParse<PreviewerTheme>(theme, true, out var parsed)) _theme = parsed;
            if (p.ContainsKey("size"))
            {
                // A form factor: the design is previewed at this size instead of its own d:DesignWidth/Height.
                var width = (int)(p["size"]?["width"]?.GetValue<double>() ?? 0);
                var height = (int)(p["size"]?["height"]?.GetValue<double>() ?? 0);
                _size = width > 0 && height > 0 ? new DesignSize(width, height) : null;
            }
            if (p["host"]?.GetValue<string>() is string host && host.Length > 0) _host = host;
        }

        private Task StatusAsync(string status, string? message = null, (int Line, int Character)? location = null)
        {
            var payload = new JsonObject { ["uri"] = _uri, ["status"] = status };
            if (_hostName != null) payload["host"] = _hostName;
            if (message != null) payload["message"] = message;
            if (location != null)
            {
                payload["line"] = location.Value.Line;
                payload["character"] = location.Value.Character;
            }
            return _owner._rpc.NotifyAsync("xamlpane/preview/status", payload);
        }

        /// <summary>Runs preview hosts for this document until stopped: restarts when the application is rebuilt.</summary>
        public async Task RunAsync()
        {
            var name = Path.GetFileName(Uris.ToPath(_uri) ?? _uri);
            while (!_cts.IsCancellationRequested)
            {
                string? shadow = null;
                try
                {
                    await StatusAsync("starting").ConfigureAwait(false);
                    var path = Uris.ToPath(_uri);
                    if (path != null && _host != null) _owner._workspace.SetHost(path, _host);
                    var context = path == null ? null : await _owner._workspace.GetContextAsync(path).ConfigureAwait(false);
                    _hostName = string.IsNullOrEmpty(context?.HostProject) ? null : Path.GetFileNameWithoutExtension(context!.HostProject);
                    if (context?.Parameters == null)
                    {
                        // Packages not restored yet: a build restores them.
                        if (context?.BuildCandidate != null && await TryAutoBuildAsync(context.BuildCandidate).ConfigureAwait(false)) continue;
                        await StatusAsync("unavailable", context?.Problem ?? "Not a file.").ConfigureAwait(false);
                        if (!await WaitForChangeAsync(null).ConfigureAwait(false)) return;
                        _owner._workspace.Invalidate();
                        continue;
                    }

                    var parameters = context.Parameters.Clone();
                    var problems = parameters.Validate();
                    if (problems.Count > 0)
                    {
                        // Not built yet: do it, so that the preview appears without the user having to.
                        if (await TryAutoBuildAsync(context.HostProject).ConfigureAwait(false)) continue;
                        await StatusAsync("needsBuild", $"Build '{Path.GetFileNameWithoutExtension(context.HostProject)}' to see the preview.\n\n{string.Join("\n", problems)}").ConfigureAwait(false);
                        if (!await WaitForChangeAsync(parameters.TargetPath).ConfigureAwait(false)) return;
                        continue;
                    }

                    _hostStamp = Stamp(parameters.TargetPath);
                    _autoBuilt = null; // it starts: a later "not built" (after a clean) may build again
                    if (_owner._workspace.Settings.ShadowCopy)
                    {
                        try
                        {
                            // Run from a copy so that the preview never locks the build output.
                            parameters = ShadowCopy.Create(parameters, out shadow);
                        }
                        catch (Exception ex)
                        {
                            _owner._log($"{name}: shadow copy failed, running from the output directory: {ex.Message}");
                        }
                    }

                    using var session = new PreviewerSession(parameters, line => _owner._log($"{name}: {line}"));
                    _session = session;
                    session.SessionStarted += started =>
                    {
                        _ = StatusAsync("live");
                        _ = SendDpiAsync();
                        _ = SendXamlAsync();
                    };
                    session.FrameReceived += frame => _ = OnFrameAsync(session, frame);
                    session.XamlResultReceived += result => _ = OnXamlResultAsync(result);
                    session.VariantReceived += OnVariant;
                    _cultures = SatelliteCultures.Find(parameters);

                    using var run = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    var runTask = session.RunAsync(run.Token);
                    var rebuilt = WatchForRebuildAsync(context.Parameters.TargetPath, run);
                    var exit = await runTask.ConfigureAwait(false);
                    _session = null;
                    if (_cts.IsCancellationRequested) return;
                    if (await rebuilt.ConfigureAwait(false))
                    {
                        _owner._log($"{name}: the application was rebuilt, restarting the previewer");
                        _owner._workspace.Invalidate();
                        continue;
                    }

                    var output = string.IsNullOrWhiteSpace(exit.Output) ? "(no output)" : exit.Output.Trim();
                    if (output.Length > 3000) output = "…" + output.Substring(output.Length - 3000);
                    await StatusAsync("stopped", $"The previewer process exited with code {exit.ExitCode?.ToString() ?? "?"}.\n{output}").ConfigureAwait(false);
                    // Try again when the document changes or the app is rebuilt.
                    if (!await WaitForChangeAsync(context.Parameters.TargetPath).ConfigureAwait(false)) return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _owner._log($"{name}: preview failed: {ex}");
                    await StatusAsync("stopped", ex.Message).ConfigureAwait(false);
                    if (!await WaitForChangeAsync(null).ConfigureAwait(false)) return;
                }
                finally
                {
                    _session = null;
                    var dir = shadow;
                    if (dir != null)
                    {
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(500).ConfigureAwait(false);
                            ShadowCopy.Release(dir);
                        });
                    }
                }
            }
        }

        private static string Stamp(string? file)
        {
            try
            {
                return file != null && File.Exists(file) ? File.GetLastWriteTimeUtc(file).Ticks.ToString() : "";
            }
            catch (IOException)
            {
                return "";
            }
        }

        private int _changeCounter;

        /// <summary>Waits until the document is edited or <paramref name="hostAssembly"/> changes; false when the preview was stopped.</summary>
        private async Task<bool> WaitForChangeAsync(string? hostAssembly)
        {
            var counter = _changeCounter;
            var stamp = Stamp(hostAssembly);
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1000, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                if (_changeCounter != counter || Stamp(hostAssembly) != stamp) return true;
            }
            return false;
        }

        /// <summary>Cancels the running session when the host application's assembly is rewritten (and has settled).</summary>
        private async Task<bool> WatchForRebuildAsync(string hostAssembly, CancellationTokenSource run)
        {
            try
            {
                while (!run.IsCancellationRequested)
                {
                    await Task.Delay(1500, run.Token).ConfigureAwait(false);
                    var stamp = Stamp(hostAssembly);
                    if (stamp == _hostStamp || stamp.Length == 0) continue;
                    await Task.Delay(1500, run.Token).ConfigureAwait(false); // let the build finish writing
                    if (Stamp(hostAssembly) != stamp) continue;
                    run.Cancel();
                    return true;
                }
            }
            catch (OperationCanceledException)
            {
            }
            return false;
        }

        private string? _autoBuilt;
        private string? _buildFailure;
        private readonly SemaphoreSlim _buildGate = new(1, 1);

        /// <summary>
        /// Builds <paramref name="project"/> once (until a preview started): true when it succeeded and the caller
        /// should look at the project again. A failed build is reported and not repeated until something changes.
        /// </summary>
        private async Task<bool> TryAutoBuildAsync(string project)
        {
            if (!_owner._workspace.Settings.AutoBuild || string.IsNullOrEmpty(project) || string.Equals(_autoBuilt, project, StringComparison.OrdinalIgnoreCase))
            {
                if (_buildFailure != null && string.Equals(_autoBuilt, project, StringComparison.OrdinalIgnoreCase))
                {
                    await StatusAsync("needsBuild", _buildFailure).ConfigureAwait(false);
                    if (await WaitForChangeAsync(null).ConfigureAwait(false))
                    {
                        _autoBuilt = null; // edited: try again
                        _owner._workspace.Invalidate();
                    }
                    else return false;
                    return true;
                }
                return false;
            }
            _autoBuilt = project;
            var ok = await BuildAsync(project).ConfigureAwait(false);
            _owner._workspace.Invalidate();
            return ok || _buildFailure != null;
        }

        /// <summary>The "Build" button: builds the host application; the running preview restarts when its output changes.</summary>
        public async Task BuildNowAsync()
        {
            var path = Uris.ToPath(_uri);
            if (path == null) return;
            var context = await _owner._workspace.GetContextAsync(path).ConfigureAwait(false);
            var project = string.IsNullOrEmpty(context.HostProject) ? context.BuildCandidate : context.HostProject;
            if (string.IsNullOrEmpty(project)) return;
            var live = _session != null;
            if (await BuildAsync(project!).ConfigureAwait(false))
            {
                _owner._workspace.Invalidate();
                Interlocked.Increment(ref _changeCounter); // wakes a preview that waits for a build
                if (live) await StatusAsync("live").ConfigureAwait(false); // (it restarts by itself if the output changed)
            }
            else if (live)
            {
                await StatusAsync("live").ConfigureAwait(false);
                await _owner._rpc.NotifyAsync("window/showMessage", new JsonObject { ["type"] = 1, ["message"] = _buildFailure }).ConfigureAwait(false);
            }
        }

        private async Task<bool> BuildAsync(string project)
        {
            await _buildGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var name = Path.GetFileNameWithoutExtension(project);
                // (With a message the client shows it instead of the picture: only when there is no picture.)
                await StatusAsync("building", _session == null ? $"Building '{name}'…" : null).ConfigureAwait(false);
                _owner._log($"> dotnet build \"{project}\"");
                var psi = new System.Diagnostics.ProcessStartInfo(PreviewerProcess.FindDotNetHost(), $"build \"{project}\" -nologo -v q -clp:NoSummary")
                {
                    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(project)!,
                };
                // Compiler messages in English and one encoding, whatever the machine.
                psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
                psi.StandardOutputEncoding = System.Text.Encoding.UTF8;
                using var process = System.Diagnostics.Process.Start(psi)!;
                var stderr = process.StandardError.ReadToEndAsync();
                var output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                await process.WaitForExitAsync(_cts.Token).ConfigureAwait(false);
                output += await stderr.ConfigureAwait(false);
                if (process.ExitCode == 0)
                {
                    _owner._log($"Build of '{name}' succeeded.");
                    _buildFailure = null;
                    return true;
                }
                var errors = output.Split('\n').Select(l => l.Trim()).Where(l => l.Contains(": error ") || l.StartsWith("error ", StringComparison.Ordinal)).Distinct().Take(8).ToList();
                foreach (var line in output.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).TakeLast(30)) _owner._log(line);
                _buildFailure = $"Building '{name}' failed (exit code {process.ExitCode}). Fix the errors and edit the document, or build it yourself.\n\n{string.Join("\n", errors)}".TrimEnd();
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                _buildFailure = "The build could not be started: " + ex.Message;
                _owner._log(_buildFailure);
                return false;
            }
            finally
            {
                _buildGate.Release();
            }
        }

        public Task SendDpiAsync()
        {
            Trace($"render info dpi {96 * _scale}");
            return _session?.SendDpiAsync(96 * _scale) ?? Task.CompletedTask;
        }

        public async Task SendXamlAsync()
        {
            var session = _session;
            var text = _owner._getText(_uri);
            var path = Uris.ToPath(_uri);
            if (session == null || !session.IsConnected || text == null || path == null) return;
            var context = await _owner._workspace.GetContextAsync(path).ConfigureAwait(false);
            var map = XamlPreprocessor.Prepare(text, _owner._workspace.Settings.Theme(_theme), _size);
            _projectRelativePath = context.ProjectRelativePath;
            _sentLoaded = false;
            _sentMap = map;
            Trace($"update xaml ({map.SentText.Length} chars, size {_size?.ToString() ?? "document"})");
            await session.UpdateXamlAsync(map.SentText, context.ProjectRelativePath).ConfigureAwait(false);
        }

        public void ScheduleUpdate()
        {
            Interlocked.Increment(ref _changeCounter);
            var cts = new CancellationTokenSource();
            Interlocked.Exchange(ref _updateTimer, cts)?.Cancel();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(300, cts.Token).ConfigureAwait(false);
                    await SendXamlAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        private async Task OnXamlResultAsync(UpdateXamlResultMessage result)
        {
            var ok = result.Error == null && result.Exception == null;
            Trace($"xaml result: {(ok ? "ok" : "error")}");
            if (result.Error == null && result.Exception == null)
            {
                _sentLoaded = true;
                await StatusAsync("live").ConfigureAwait(false);
                RequestVariants();
                return;
            }
            var location = result.Exception?.GetLocation();
            var message = result.Exception != null ? $"{result.Exception.ExceptionType}: {FirstLine(result.Exception.Message)}" : FirstLine(result.Error);
            (int, int)? position = null;
            var map = _sentMap;
            if (location != null && map != null && map.ToOriginalOffset(location.Value.Line, location.Value.Position) is int offset)
            {
                position = Positions.At(map.Original, offset);
                message = XamlSourceMap.WithoutPosition(message);
            }
            await StatusAsync("error", message, position).ConfigureAwait(false);
        }

        // ---- the Variants view

        private sealed class VariantBatch
        {
            public int Id;
            public string Text = "";
            public int Expected;
            public List<VariantResult> Results { get; } = new();
        }

        private readonly object _variantLock = new();
        private VariantSelection? _variants; // null = the view is not shown
        private IReadOnlyList<string> _cultures = Array.Empty<string>();
        private int _variantWidth = 280, _variantHeight = 320;
        private double _variantScale = 1;
        private VariantBatch? _variantBatch;
        private string _projectRelativePath = "";

        public JsonNode SetVariants(JsonObject p)
        {
            if (p["show"]?.GetValue<bool>() != true)
            {
                lock (_variantLock)
                {
                    _variants = null;
                    _variantBatch = null;
                }
                _owner._onFindings(_uri, "", Array.Empty<LayoutFinding>());
                return new JsonObject();
            }
            var selection = VariantSelection.Parse(p["selection"]?.GetValue<string>());
            lock (_variantLock)
            {
                _variants = selection;
                _variantWidth = (int)Math.Clamp(p["maxWidth"]?.GetValue<double>() ?? _variantWidth, 16, 2048);
                _variantHeight = (int)Math.Clamp(p["maxHeight"]?.GetValue<double>() ?? _variantHeight, 16, 2048);
                _variantScale = Math.Clamp(p["scale"]?.GetValue<double>() ?? _variantScale, 0.1, 8);
            }
            RequestVariants();
            return new JsonObject
            {
                ["selection"] = selection.ToString(),
                ["cultures"] = Cultures(),
                ["names"] = Names(selection.Create()),
            };
        }

        private JsonArray Cultures() => new(_cultures.Select(c => (JsonNode)c).ToArray());

        private static JsonArray Names(IReadOnlyList<PreviewVariant> variants) => new(variants.Select(v => (JsonNode)v.Name).ToArray());

        /// <summary>Asks the host for the pictures, for the text the live preview shows.</summary>
        private void RequestVariants()
        {
            var session = _session;
            var map = _sentMap;
            lock (_variantLock)
            {
                // Not loaded (yet): the result of loading comes back here.
                if (_variants == null || session == null || !session.IsConnected || map == null || !_sentLoaded) return;
                var variants = _variants.Create();
                // Before the first picture of this request, which can arrive at any time from here on.
                _ = _owner._rpc.NotifyAsync("xamlpane/preview/variants", new JsonObject { ["uri"] = _uri, ["names"] = Names(variants), ["cultures"] = Cultures() });
                var id = session.RenderVariants(map.Original, _projectRelativePath, variants, _owner._workspace.Settings.Theme, _variantWidth, _variantHeight, _variantScale);
                _variantBatch = new VariantBatch { Id = id, Text = map.Original, Expected = variants.Count };
            }
        }

        private void OnVariant(VariantResult result)
        {
            VariantBatch? complete = null;
            string text;
            lock (_variantLock)
            {
                var batch = _variantBatch;
                if (batch == null || batch.Id != result.RequestId) return;
                batch.Results.Add(result);
                text = batch.Text;
                if (batch.Results.Count == batch.Expected) complete = batch;
            }
            var payload = new JsonObject { ["uri"] = _uri, ["index"] = result.Index, ["name"] = result.Variant.Name };
            var rgba = result.Frame == null ? null : ToRgba(result.Frame);
            if (rgba == null)
            {
                payload["error"] = result.Error ?? "No picture.";
            }
            else
            {
                payload["width"] = result.Frame!.Width;
                payload["height"] = result.Frame.Height;
                payload["scale"] = result.Frame.DpiX / 96.0;
                payload["viewWidth"] = result.Width;
                payload["viewHeight"] = result.Height;
                payload["data"] = Convert.ToBase64String(rgba);
                payload["issues"] = new JsonArray(result.Issues.Select(i =>
                {
                    var issue = new JsonObject
                    {
                        ["code"] = LayoutChecks.Code(i.Kind), ["warning"] = LayoutChecks.IsWarning(i.Kind), ["message"] = i.Message,
                        ["x"] = i.X, ["y"] = i.Y, ["width"] = i.Width, ["height"] = i.Height,
                    };
                    if (i.Offset is int offset)
                    {
                        var (line, character) = Positions.At(text, offset);
                        issue["line"] = line;
                        issue["character"] = character;
                    }
                    return (JsonNode)issue;
                }).ToArray());
            }
            _ = _owner._rpc.NotifyAsync("xamlpane/preview/variant", payload);
            if (complete != null) _owner._onFindings(_uri, complete.Text, LayoutChecks.Merge(complete.Results));
        }

        private static string FirstLine(string? text)
        {
            var trimmed = (text ?? "").Trim();
            var newline = trimmed.IndexOfAny(new[] { '\r', '\n' });
            return newline < 0 ? trimmed : trimmed.Substring(0, newline);
        }

        private async Task OnFrameAsync(PreviewerSession session, FrameMessage frame)
        {
            // One frame at a time, in the order they arrived (this is called from the session's read loop, and
            // waiters are served first come first served).
            Trace($"frame {frame.SequenceId} {frame.Width}x{frame.Height} received");
            await _frameGate.WaitAsync().ConfigureAwait(false);
            try
            {
                // The FPS limit is applied by the host (it doesn't render frames over the limit); the limiter here only
                // smooths what is left. Every frame is forwarded: the last one is what the user keeps looking at.
                session.FrameRateLimit = _owner._workspace.Settings.FpsLimit;
                _limiter.FramesPerSecond = _owner._workspace.Settings.FpsLimit;
                var delay = _limiter.GetDelay(DateTime.UtcNow);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, _cts.Token).ConfigureAwait(false);
                _limiter.MarkPresented(DateTime.UtcNow);
                var rgba = frame.Width > 0 && frame.Height > 0 && frame.Data.Length >= frame.Stride * frame.Height ? ToRgba(frame) : null;
                if (rgba != null)
                {
                    await _owner._rpc.NotifyAsync("xamlpane/preview/frame", new JsonObject
                    {
                        ["uri"] = _uri,
                        ["width"] = frame.Width,
                        ["height"] = frame.Height,
                        ["scale"] = frame.DpiX > 0 ? frame.DpiX / 96.0 : _scale,
                        ["data"] = Convert.ToBase64String(rgba),
                    }).ConfigureAwait(false);
                }
                else
                {
                    _owner._log($"Frame {frame.Width}x{frame.Height} ({frame.Format}, {frame.Data.Length} bytes) not forwarded.");
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _frameGate.Release();
            }
        }

        /// <summary>Tightly packed RGBA rows (what a canvas ImageData wants).</summary>
        private static byte[]? ToRgba(FrameMessage frame)
        {
            if (frame.Format != PixelFormat.Bgra8888 && frame.Format != PixelFormat.Rgba8888) return null;
            var swap = frame.Format == PixelFormat.Bgra8888;
            var result = new byte[frame.Width * frame.Height * 4];
            for (var y = 0; y < frame.Height; y++)
            {
                var source = y * frame.Stride;
                var target = y * frame.Width * 4;
                for (var x = 0; x < frame.Width; x++, source += 4, target += 4)
                {
                    result[target] = frame.Data[source + (swap ? 2 : 0)];
                    result[target + 1] = frame.Data[source + 1];
                    result[target + 2] = frame.Data[source + (swap ? 0 : 2)];
                    result[target + 3] = frame.Data[source + 3];
                }
            }
            return result;
        }

        public async Task SendInputAsync(JsonObject p)
        {
            var session = _session;
            if (session == null) return;
            var x = p["x"]?.GetValue<double>() ?? 0;
            var y = p["y"]?.GetValue<double>() ?? 0;
            var modifiers = (p["modifiers"] as JsonArray)?.Select(m => Enum.TryParse<InputModifiers>(m!.GetValue<string>(), true, out var v) ? v : (InputModifiers?)null)
                .Where(m => m != null).Select(m => m!.Value).ToArray() ?? Array.Empty<InputModifiers>();
            var button = Enum.TryParse<MouseButton>(p["button"]?.GetValue<string>() ?? "", true, out var b) ? b : MouseButton.Left;
            OutgoingMessage? message = p["kind"]?.GetValue<string>() switch
            {
                "move" => new PointerMovedEventMessage { X = x, Y = y, Modifiers = modifiers },
                "down" => new PointerPressedEventMessage { X = x, Y = y, Modifiers = modifiers, Button = button },
                "up" => new PointerReleasedEventMessage { X = x, Y = y, Modifiers = modifiers, Button = button },
                "wheel" => new ScrollEventMessage { X = x, Y = y, Modifiers = modifiers, DeltaX = p["deltaX"]?.GetValue<double>() ?? 0, DeltaY = p["deltaY"]?.GetValue<double>() ?? 0 },
                _ => null,
            };
            if (message != null) await session.SendAsync(message).ConfigureAwait(false);
        }

        /// <summary>An element dragged (move) or dragged by a handle (resize) in the preview: the edit that does it in the XAML.</summary>
        public async Task<JsonNode?> DesignAsync(JsonObject p, bool move)
        {
            var session = _session;
            var map = _sentMap;
            var path = Uris.ToPath(_uri);
            var text = _owner._getText(_uri);
            if (session == null || map == null || path == null || text == null) return new JsonObject { ["error"] = "The previewer is not running." };
            if (!string.Equals(map.Original, text, StringComparison.Ordinal)) return new JsonObject { ["error"] = "The preview is still updating: try again." };
            var offset = Positions.OffsetAt(text, p);
            var context = await _owner._workspace.GetContextAsync(path).ConfigureAwait(false);
            var (service, _) = _owner._workspace.GetService(context);

            ElementPlacement placement;
            var kind = service.GetMoveKind(text, offset);
            if (!move)
            {
                placement = service.CreateResize(text, offset, p["width"]?.GetValue<double>(), p["height"]?.GetValue<double>());
            }
            else if (kind == MoveKind.Reorder)
            {
                // Which child of the panel was it dropped on, and on which half of it?
                if (p["dropX"] == null || p["dropY"] == null) return new JsonObject { ["error"] = "Drop it onto another child of the panel." };
                double dropX = p["dropX"]!.GetValue<double>(), dropY = p["dropY"]!.GetValue<double>();
                var hit = (await session.HitTestAsync(dropX, dropY).ConfigureAwait(false)).Hit;
                var target = hit == null ? null : map.ToOriginalOffset(hit.Line, hit.Column);
                var after = hit != null && (service.IsHorizontalOrder(text, offset) ? dropX > hit.X + hit.Width / 2 : dropY > hit.Y + hit.Height / 2);
                placement = service.CreateMove(text, offset, 0, 0, target, after);
            }
            else
            {
                placement = service.CreateMove(text, offset, p["dx"]?.GetValue<double>() ?? 0, p["dy"]?.GetValue<double>() ?? 0);
            }
            if (placement.Action == null) return new JsonObject { ["error"] = placement.Message };
            return new JsonObject
            {
                ["message"] = placement.Message,
                ["kind"] = move ? kind.ToString() : "Resize",
                ["edit"] = new JsonObject
                {
                    ["changes"] = new JsonObject { [_uri] = new JsonArray(placement.Action.Edits.Select(e => (JsonNode)Positions.TextEdit(text, e)).ToArray()) },
                },
                ["newOffset"] = placement.NewElementOffset,
            };
        }

        /// <summary>A control dropped onto the preview at (x, y): the edit that adds it there.</summary>
        public async Task<JsonNode?> PlaceAsync(JsonObject p)
        {
            var session = _session;
            var map = _sentMap;
            var path = Uris.ToPath(_uri);
            var text = _owner._getText(_uri);
            if (session == null || map == null || path == null || text == null) return new JsonObject { ["error"] = "The previewer is not running." };
            // Positions come from the text the preview shows: wait for it to catch up with the editor.
            if (!string.Equals(map.Original, text, StringComparison.Ordinal)) return new JsonObject { ["error"] = "The preview is still updating: try again." };
            var result = await session.HitTestAsync(p["x"]?.GetValue<double>() ?? 0, p["y"]?.GetValue<double>() ?? 0).ConfigureAwait(false);
            if (result.Hit == null) return new JsonObject { ["error"] = result.Error ?? "No element found." };
            var offset = map.ToOriginalOffset(result.Hit.Line, result.Hit.Column);
            if (offset == null) return new JsonObject { ["error"] = $"{result.Hit.TypeName}: its position is not in this document." };

            var context = await _owner._workspace.GetContextAsync(path).ConfigureAwait(false);
            var (service, _) = _owner._workspace.GetService(context);
            var placement = service.CreateElementPlacement(text, offset.Value, p["type"]?.GetValue<string>() ?? "");
            if (placement.Action == null) return new JsonObject { ["error"] = placement.Message };
            var (line, character) = Positions.At(text, offset.Value);
            return new JsonObject
            {
                ["message"] = placement.Message,
                ["edit"] = new JsonObject
                {
                    ["changes"] = new JsonObject { [_uri] = new JsonArray(placement.Action.Edits.Select(e => (JsonNode)Positions.TextEdit(text, e)).ToArray()) },
                },
                // Where the new element is once the edit is applied.
                ["newOffset"] = placement.NewElementOffset,
                ["line"] = line,
                ["character"] = character,
            };
        }

        /// <summary>Which element of the document is at (x, y)? Returns its start tag position and bounds.</summary>
        public async Task<JsonNode?> PickAsync(JsonObject p)
        {
            var session = _session;
            var map = _sentMap;
            if (session == null || map == null) return new JsonObject { ["error"] = "The previewer is not running." };
            var result = await session.HitTestAsync(p["x"]?.GetValue<double>() ?? 0, p["y"]?.GetValue<double>() ?? 0).ConfigureAwait(false);
            if (result.Hit == null) return new JsonObject { ["error"] = result.Error ?? "No element found." };
            var offset = map.ToOriginalOffset(result.Hit.Line, result.Hit.Column);
            if (offset == null) return new JsonObject { ["error"] = $"{result.Hit.TypeName}: its position is not in this document." };
            var (line, character) = Positions.At(map.Original, offset.Value);
            var picked = new JsonObject
            {
                ["line"] = line,
                ["character"] = character,
                ["type"] = result.Hit.TypeName,
                ["x"] = result.Hit.X,
                ["y"] = result.Hit.Y,
                ["width"] = result.Hit.Width,
                ["height"] = result.Hit.Height,
            };
            // The whole element, for selecting it in the editor (the root only gets the caret).
            var node = DocumentOf(map).FindElementStartingAt(offset.Value);
            if (node != null) picked["name"] = node.Name;
            if (node != null && node.Parent != null && node.End > node.Start)
            {
                var (endLine, endCharacter) = Positions.At(map.Original, node.End);
                picked["endLine"] = endLine;
                picked["endCharacter"] = endCharacter;
            }
            return picked;
        }

        private XamlDocument DocumentOf(XamlSourceMap map)
        {
            var parsed = _sentDocument;
            if (parsed != null && ReferenceEquals(parsed.Value.Map, map)) return parsed.Value.Document;
            var document = XamlDocument.Parse(map.Original);
            _sentDocument = (map, document);
            return document;
        }

        /// <summary>Where the element at a caret position (or its nearest ancestor the preview shows) is in the preview.</summary>
        public async Task<JsonNode?> LocateAsync(JsonObject p)
        {
            var session = _session;
            var map = _sentMap;
            var text = _owner._getText(_uri);
            if (session == null || map == null || text == null) return new JsonObject();
            if (!_sentLoaded || !string.Equals(map.Original, text, StringComparison.Ordinal)) return new JsonObject { ["stale"] = true };
            var chain = DocumentOf(map).GetElementChain(Positions.OffsetAt(text, p));
            if (chain.Count > 32) chain.RemoveRange(32, chain.Count - 32);
            if (chain.Count == 0) return new JsonObject();
            var found = await session.FindElementsAsync(chain.Select(n => map.ToSentElement(n.Start, n.Element.NameEnd)).ToList()).ConfigureAwait(false);
            if (found.Index < 0 || found.Index >= chain.Count || found.Elements.Count == 0) return new JsonObject();
            return new JsonObject
            {
                ["name"] = chain[found.Index].Name,
                ["rects"] = new JsonArray(found.Elements.Select(e => (JsonNode)new JsonObject
                {
                    ["x"] = e.X, ["y"] = e.Y, ["width"] = Math.Max(0, e.Width), ["height"] = Math.Max(0, e.Height),
                }).ToArray()),
            };
        }

        public void Dispose()
        {
            _cts.Cancel();
            lock (_variantLock) _variantBatch = null;
            _owner._onFindings(_uri, "", Array.Empty<LayoutFinding>());
            try { _session?.Dispose(); } catch { /* already gone */ }
        }
    }
}
