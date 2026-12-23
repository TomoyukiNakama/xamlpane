using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XamlPane.Previewer.Protocol;
using XamlPane.Previewer.Wire;

namespace XamlPane.Previewer
{
    public sealed class PreviewerExitInfo
    {
        public int? ExitCode { get; set; }
        public bool Connected { get; set; }
        public bool Cancelled { get; set; }
        public string Output { get; set; } = "";

        /// <summary>A security policy or antivirus blocked the host; <see cref="Output"/> starts with this advice.</summary>
        public string? PolicyAdvice { get; set; }

        public bool BlockedByPolicy => PolicyAdvice != null;
    }

    /// <summary>
    /// One preview host process (XamlPane.PreviewHost, xamlpane' own renderer) and its named-pipe connection.
    /// No TCP port is opened. Events are raised on a background thread; the consumer marshals to its UI thread.
    /// <para>
    /// The message classes of <see cref="Protocol"/> are kept as the in-memory model so that the IDE layers did not have to
    /// change; on the wire they are translated to the host's own protocol (<see cref="Wire"/>).
    /// </para>
    /// </summary>
    public sealed class PreviewerSession : IDisposable
    {
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(60);

        private readonly PreviewerParameters _parameters;
        private readonly Action<string>? _log;
        private readonly OutputCollector _output = new OutputCollector();
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private readonly ConcurrentDictionary<int, TaskCompletionSource<ElementHitResult>> _hits =
            new ConcurrentDictionary<int, TaskCompletionSource<ElementHitResult>>();

        private NamedPipeServerStream? _pipe;
        private WireChannel? _channel;
        private Process? _process;
        private int _nextHitId;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<ElementBoundsResult>> _finds =
            new ConcurrentDictionary<int, TaskCompletionSource<ElementBoundsResult>>();

        public PreviewerSession(PreviewerParameters parameters, Action<string>? log = null)
        {
            _parameters = parameters;
            _log = log;
        }

        public event Action<StartDesignerSessionMessage>? SessionStarted;
        public event Action<FrameMessage>? FrameReceived;
        public event Action<UpdateXamlResultMessage>? XamlResultReceived;

        /// <summary>One variant of the last <see cref="RenderVariants"/> request; results of replaced requests are dropped.</summary>
        public event Action<VariantResult>? VariantReceived;

        public PreviewerParameters Parameters => _parameters;
        public bool IsConnected => _channel != null;
        public int? ProcessId => _process?.Id;

        /// <summary>Avalonia version reported by the host (e.g. "12.2.0").</summary>
        public string? AvaloniaVersion { get; private set; }

        /// <summary>Raised (on a background thread) with the host's process id right after it was started.</summary>
        public event Action<int>? ProcessStarted;

        /// <summary>Starts the host and processes messages until the host exits or <paramref name="ct"/> is cancelled.</summary>
        public async Task<PreviewerExitInfo> RunAsync(CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            var token = linked.Token;
            var result = new PreviewerExitInfo();

            var (hostPath, _, hostError) = _parameters.ResolvePreviewHost();
            if (hostPath == null)
            {
                _output.Append(hostError ?? "This application cannot be previewed.");
                return Finish(result, token);
            }
            if (!File.Exists(hostPath))
            {
                _output.Append($"The preview host is missing: {hostPath}. Reinstall xamlpane.");
                return Finish(result, token);
            }

            var pipeName = "xamlpane-preview-" + Guid.NewGuid().ToString("N");
            _pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                inBufferSize: 64 * 1024, outBufferSize: 64 * 1024);
            _log?.Invoke($"Waiting for the preview host on pipe {pipeName}");

            using var registration = token.Register(Shutdown);
            try
            {
                try
                {
                    _process = PreviewerProcess.Start(_parameters, pipeName, line =>
                    {
                        _output.Append(line);
                        _log?.Invoke(line);
                    });
                }
                catch (Exception ex) when (PolicyBlockDiagnostics.IsPolicyBlock(ex))
                {
                    // e.g. AppLocker refusing dotnet.exe: report it like a host failure, with advice.
                    _output.Append($"The preview host could not be started: {ex.Message}");
                    _log?.Invoke($"The preview host could not be started: {ex.Message}");
                    return Finish(result, token);
                }
                ProcessStarted?.Invoke(_process.Id);
                var exitTask = WaitForExitAsync(_process);
                var connectTask = _pipe.WaitForConnectionAsync(token);

                var connectTimeout = ConnectTimeout + TimeSpan.FromSeconds(Math.Max(0, _parameters.WaitForDebuggerSeconds));
                var first = await Task.WhenAny(connectTask, exitTask, Task.Delay(connectTimeout, token)).ConfigureAwait(false);
                if (first != connectTask || connectTask.Status != TaskStatus.RanToCompletion)
                {
                    if (!token.IsCancellationRequested && first != exitTask)
                        _output.Append($"The preview host did not connect within {connectTimeout.TotalSeconds:0} s.");
                    return Finish(result, token);
                }

                var channel = new WireChannel(_pipe);
                result.Connected = true;
                _log?.Invoke("Preview host connected.");

                try
                {
                    await ReadLoopAsync(channel, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is OperationCanceledException || ex is InvalidDataException)
                {
                    if (!token.IsCancellationRequested) _log?.Invoke($"Preview host connection closed: {ex.Message}");
                }

                // The pipe is gone; give the process a moment to exit on its own so we can report its exit code.
                await Task.WhenAny(exitTask, Task.Delay(2000)).ConfigureAwait(false);
                return Finish(result, token);
            }
            finally
            {
                Shutdown();
            }
        }

        private PreviewerExitInfo Finish(PreviewerExitInfo result, CancellationToken token)
        {
            result.Cancelled = token.IsCancellationRequested;
            try
            {
                if (_process != null && _process.HasExited)
                {
                    _process.WaitForExit(); // flush redirected output
                    result.ExitCode = _process.ExitCode;
                }
            }
            catch (InvalidOperationException)
            {
            }
            result.Output = _output.Content();
            if (!result.Cancelled && PolicyBlockDiagnostics.IsPolicyBlock(result.Output))
            {
                result.PolicyAdvice = PolicyBlockDiagnostics.Explain(_parameters, result.Output);
                result.Output = result.PolicyAdvice + "\n\n" + result.Output;
            }
            return result;
        }

        private async Task ReadLoopAsync(WireChannel channel, CancellationToken ct)
        {
            // The host speaks first (Started); only then is the channel usable for sending.
            while (!ct.IsCancellationRequested)
            {
                var m = await channel.ReadAsync(ct).ConfigureAwait(false);
                if (m == null) return; // end of stream

                switch (m.Kind)
                {
                    case HostMessageKind.Started:
                    {
                        var version = m.Int();
                        AvaloniaVersion = m.String();
                        if (version != HostWireConstants.ProtocolVersion)
                        {
                            _output.Append($"The preview host speaks protocol {version}, expected {HostWireConstants.ProtocolVersion}.");
                            return;
                        }
                        _channel = channel;
                        _log?.Invoke($"Preview host started (Avalonia {AvaloniaVersion}).");
                        if (_frameRateLimit > 0) await SendWireAsync(new WireWriter(HostMessageKind.FrameRate).Int(_frameRateLimit)).ConfigureAwait(false);
                        SessionStarted?.Invoke(new StartDesignerSessionMessage { SessionId = _process?.Id.ToString() ?? "" });
                        break;
                    }
                    case HostMessageKind.Frame:
                    {
                        var frame = new FrameMessage
                        {
                            SequenceId = m.Long(),
                            Width = m.Int(),
                            Height = m.Int(),
                            Stride = m.Int(),
                        };
                        var scaling = m.Double();
                        frame.Format = m.Byte() == 1 ? PixelFormat.Rgba8888 : PixelFormat.Bgra8888;
                        frame.DpiX = frame.DpiY = 96 * scaling;
                        frame.Data = m.Bytes();
                        if (m.HasMore) frame.RequestedDpi = 96 * m.Double();
                        FrameReceived?.Invoke(frame);
                        break;
                    }
                    case HostMessageKind.XamlResult:
                    {
                        var ok = m.Bool();
                        var message = new UpdateXamlResultMessage();
                        if (!ok)
                        {
                            var text = m.String();
                            var type = m.String();
                            var line = m.Int();
                            var column = m.Int();
                            var details = m.String();
                            message.Error = details ?? text;
                            message.Exception = new ExceptionDetails
                            {
                                ExceptionType = type,
                                Message = text,
                                LineNumber = line > 0 ? line : (int?)null,
                                LinePosition = column > 0 ? column : (int?)null,
                            };
                        }
                        XamlResultReceived?.Invoke(message);
                        break;
                    }
                    case HostMessageKind.HitResult:
                    {
                        var id = m.Int();
                        ElementHitResult hit;
                        if (m.Bool())
                        {
                            hit = new ElementHitResult
                            {
                                Hit = new ElementHit
                                {
                                    Line = m.Int(),
                                    Column = m.Int(),
                                    X = m.Double(),
                                    Y = m.Double(),
                                    Width = m.Double(),
                                    Height = m.Double(),
                                    TypeName = m.String() ?? "",
                                },
                            };
                        }
                        else
                        {
                            hit = new ElementHitResult { Error = m.String() ?? "No element found." };
                        }
                        if (_hits.TryRemove(id, out var tcs)) tcs.TrySetResult(hit);
                        break;
                    }
                    case HostMessageKind.ElementsResult:
                    {
                        var id = m.Int();
                        var found = new ElementBoundsResult { Index = m.Int() };
                        var count = m.Int();
                        for (var i = 0; i < count; i++)
                        {
                            found.Elements.Add(new ElementHit
                            {
                                X = m.Double(),
                                Y = m.Double(),
                                Width = m.Double(),
                                Height = m.Double(),
                                TypeName = m.String() ?? "",
                            });
                        }
                        if (_finds.TryRemove(id, out var tcs)) tcs.TrySetResult(found);
                        break;
                    }
                    case HostMessageKind.VariantResult:
                        OnVariantResult(m);
                        break;
                    default:
                        _log?.Invoke($"Ignored preview host message {m.Kind}");
                        break;
                }
            }
        }

        private async Task SendWireAsync(WireWriter message)
        {
            var channel = _channel;
            if (channel == null) return;
            try
            {
                await channel.SendAsync(message, _disposeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is OperationCanceledException || ex is InvalidOperationException)
            {
                _log?.Invoke($"Failed to send {message.Kind}: {ex.Message}");
            }
        }

        /// <summary>Sends a designer-protocol message, translated to the host protocol. Messages the host doesn't need are dropped.</summary>
        public Task SendAsync(OutgoingMessage message)
        {
            switch (message)
            {
                case UpdateXamlMessage update:
                    return SendWireAsync(new WireWriter(HostMessageKind.UpdateXaml)
                        .String(update.Xaml).String(update.AssemblyPath).String(update.XamlFileProjectPath));
                case ClientRenderInfoMessage info:
                    return SendWireAsync(new WireWriter(HostMessageKind.RenderInfo).Double(info.DpiX / 96.0));
                case PointerMovedEventMessage moved:
                    return SendPointerAsync(WirePointerKind.Move, moved, MouseButton.None, 0, 0);
                case PointerPressedEventMessage pressed:
                    return SendPointerAsync(WirePointerKind.Press, pressed, pressed.Button, 0, 0);
                case PointerReleasedEventMessage released:
                    return SendPointerAsync(WirePointerKind.Release, released, released.Button, 0, 0);
                case ScrollEventMessage scroll:
                    return SendPointerAsync(WirePointerKind.Wheel, scroll, MouseButton.None, scroll.DeltaX, scroll.DeltaY);
                default:
                    // Pixel formats, viewport allocation, frame acknowledgements: the own host doesn't need them.
                    return Task.CompletedTask;
            }
        }

        private Task SendPointerAsync(WirePointerKind kind, PointerEventMessageBase m, MouseButton button, double dx, double dy)
        {
            var wireButton = button switch
            {
                MouseButton.Right => 1,
                MouseButton.Middle => 2,
                _ => 0,
            };
            return SendWireAsync(new WireWriter(HostMessageKind.Pointer)
                .Byte((byte)kind).Double(m.X).Double(m.Y).Int(wireButton).Int(ToRawModifiers(m.Modifiers)).Double(dx).Double(dy));
        }

        /// <summary>The RawInputModifiers flags of the Avalonia framework.</summary>
        internal static int ToRawModifiers(IEnumerable<InputModifiers> modifiers)
        {
            var raw = 0;
            foreach (var m in modifiers)
            {
                raw |= m switch
                {
                    InputModifiers.Alt => 1,
                    InputModifiers.Control => 2,
                    InputModifiers.Shift => 4,
                    InputModifiers.Windows => 8,
                    InputModifiers.LeftMouseButton => 16,
                    InputModifiers.RightMouseButton => 32,
                    InputModifiers.MiddleMouseButton => 64,
                    _ => 0,
                };
            }
            return raw;
        }

        private int _frameRateLimit;

        /// <summary>
        /// Most frames per second the host sends (0 = as fast as it renders, about 60). Applied by the host, so frames
        /// over the limit are never rendered or transferred.
        /// </summary>
        public int FrameRateLimit
        {
            get => _frameRateLimit;
            set
            {
                if (_frameRateLimit == value) return;
                _frameRateLimit = value;
                _ = SendWireAsync(new WireWriter(HostMessageKind.FrameRate).Int(Math.Max(0, value)));
            }
        }

        /// <summary>Keyboard input for the preview (Avalonia <c>Key</c> values and RawInputModifiers flags).</summary>
        public Task SendKeyAsync(WireKeyKind kind, int key, int rawModifiers, string? text = null) =>
            SendWireAsync(new WireWriter(HostMessageKind.Key).Byte((byte)kind).Int(key).Int(rawModifiers).String(text));

        /// <summary>Finds the document element at (x, y), in logical coordinates of the previewed content.</summary>
        public async Task<ElementHitResult> HitTestAsync(double x, double y)
        {
            if (_channel == null) return new ElementHitResult { Error = "The previewer is not connected (yet)." };
            var id = Interlocked.Increment(ref _nextHitId);
            var tcs = new TaskCompletionSource<ElementHitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _hits[id] = tcs;
            await SendWireAsync(new WireWriter(HostMessageKind.HitTest).Int(id).Double(x).Double(y)).ConfigureAwait(false);
            var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            _hits.TryRemove(id, out _);
            return done == tcs.Task ? tcs.Task.Result : new ElementHitResult { Error = "The previewer did not answer." };
        }

        /// <summary>
        /// Finds where elements of the sent XAML are shown: the first of <paramref name="candidates"/> (innermost first)
        /// that produced visible controls. Never throws; an empty result when nothing is found or the host is gone.
        /// </summary>
        public async Task<ElementBoundsResult> FindElementsAsync(IReadOnlyList<ElementSourcePosition> candidates)
        {
            if (_channel == null || candidates.Count == 0) return new ElementBoundsResult();
            var id = Interlocked.Increment(ref _nextHitId);
            var tcs = new TaskCompletionSource<ElementBoundsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _finds[id] = tcs;
            var message = new WireWriter(HostMessageKind.FindElements).Int(id).Int(candidates.Count);
            foreach (var c in candidates) message.Int(c.Line).Int(c.FromColumn).Int(c.ToColumn);
            await SendWireAsync(message).ConfigureAwait(false);
            var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            _finds.TryRemove(id, out _);
            return done == tcs.Task ? tcs.Task.Result : new ElementBoundsResult();
        }

        private sealed class VariantBatch
        {
            public int Id;
            public IReadOnlyList<PreviewVariant> Variants = Array.Empty<PreviewVariant>();
            public IReadOnlyList<XamlSourceMap> Maps = Array.Empty<XamlSourceMap>();
        }

        private volatile VariantBatch? _variantBatch;

        /// <summary>
        /// Renders the document under several conditions and checks the layout of each; the live preview is not changed.
        /// The pictures fit into <paramref name="maxWidth"/> × <paramref name="maxHeight"/> pixels and arrive one by one
        /// through <see cref="VariantReceived"/>. A new request replaces a running one. Returns the request's id.
        /// </summary>
        public int RenderVariants(string xaml, string xamlFileProjectPath, IReadOnlyList<PreviewVariant> variants,
            Func<PreviewerTheme, ThemeInjectionSettings> themeSettings, int maxWidth, int maxHeight, double maxScale)
        {
            var maps = variants.Select(v => v.Theme).Distinct().ToDictionary(t => t, t => XamlPreprocessor.Prepare(xaml, themeSettings(t), null));
            var batch = new VariantBatch
            {
                Id = Interlocked.Increment(ref _nextHitId), Variants = variants, Maps = variants.Select(v => maps[v.Theme]).ToList(),
            };
            _variantBatch = batch;
            var message = new WireWriter(HostMessageKind.RenderVariants).Int(batch.Id)
                .String(_parameters.XamlAssemblyPath).String(xamlFileProjectPath).Int(maxWidth).Int(maxHeight).Double(maxScale).Int(variants.Count);
            for (var i = 0; i < variants.Count; i++)
            {
                var v = variants[i];
                var theme = v.Theme switch { PreviewerTheme.Light => WireTheme.Light, PreviewerTheme.Dark => WireTheme.Dark, _ => WireTheme.Document };
                message.String(batch.Maps[i].SentText).Byte((byte)theme).Int(v.FormFactor.Size?.Width ?? 0).Int(v.FormFactor.Size?.Height ?? 0)
                    .String(v.Culture).Double(v.TextScale).Bool(v.FormFactor.Touch);
            }
            _ = SendWireAsync(message);
            return batch.Id;
        }

        private void OnVariantResult(WireReader m)
        {
            var id = m.Int();
            var index = m.Int();
            var batch = _variantBatch;
            if (batch == null || batch.Id != id || index < 0 || index >= batch.Variants.Count) return;
            var result = new VariantResult(batch.Variants[index], id, index);
            if (!m.Bool())
            {
                result.Error = m.String() ?? "It could not be loaded.";
                VariantReceived?.Invoke(result);
                return;
            }
            result.Width = m.Double();
            result.Height = m.Double();
            var frame = new FrameMessage { Width = m.Int(), Height = m.Int(), Stride = m.Int() };
            frame.DpiX = frame.DpiY = 96 * m.Double();
            frame.Format = m.Byte() == 1 ? PixelFormat.Rgba8888 : PixelFormat.Bgra8888;
            frame.Data = m.Bytes();
            result.Frame = frame;
            var count = m.Int();
            for (var i = 0; i < count; i++)
            {
                var issue = new VariantIssue
                {
                    Kind = (LayoutIssueKind)m.Byte(), Line = m.Int(), Column = m.Int(),
                    X = m.Double(), Y = m.Double(), Width = m.Double(), Height = m.Double(), Message = m.String() ?? "",
                };
                if (issue.Line >= 0) issue.Offset = batch.Maps[index].ToOriginalOffset(issue.Line, issue.Column);
                result.Issues.Add(issue);
            }
            VariantReceived?.Invoke(result);
        }

        public Task UpdateXamlAsync(string xaml, string xamlFileProjectPath) =>
            SendAsync(new UpdateXamlMessage
            {
                Xaml = xaml,
                AssemblyPath = _parameters.XamlAssemblyPath,
                XamlFileProjectPath = xamlFileProjectPath,
            });

        public Task SendDpiAsync(double dpi) => SendAsync(new ClientRenderInfoMessage { DpiX = dpi, DpiY = dpi });

        private void Shutdown()
        {
            var channel = _channel;
            _channel = null;
            if (channel != null)
            {
                try { channel.SendAsync(new WireWriter(HostMessageKind.Shutdown)).Wait(500); } catch { /* ignore */ }
            }
            try { _pipe?.Dispose(); } catch { /* ignore */ }
            foreach (var pending in _hits.Values) pending.TrySetResult(new ElementHitResult { Error = "The previewer was closed." });
            _hits.Clear();
            foreach (var pending in _finds.Values) pending.TrySetResult(new ElementBoundsResult());
            _finds.Clear();
            var process = _process;
            if (process != null) PreviewerProcess.KillTree(process);
        }

        public void Dispose()
        {
            _disposeCts.Cancel();
            Shutdown();
            _process?.Dispose();
        }

        private static Task WaitForExitAsync(Process process)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.Exited += (_, __) => tcs.TrySetResult(true);
            if (process.HasExited) tcs.TrySetResult(true);
            return tcs.Task;
        }

        private sealed class OutputCollector
        {
            private const int MaxChars = 32 * 1024;
            private readonly StringBuilder _buffer = new StringBuilder();

            public void Append(string line)
            {
                lock (_buffer)
                {
                    _buffer.AppendLine(line);
                    if (_buffer.Length > MaxChars) _buffer.Remove(0, _buffer.Length - MaxChars);
                }
            }

            public string Content()
            {
                lock (_buffer) return _buffer.ToString();
            }
        }
    }
}
