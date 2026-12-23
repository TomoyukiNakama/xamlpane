using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using XamlPane.Previewer.Wire;

namespace XamlPane.PreviewHost
{
    internal static class HostMain
    {
        public static int Run(HostOptions options)
        {
            var engine = new PreviewEngine();
            try
            {
                engine.Initialize(options);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[xamlpane] The application could not be started in design mode:");
                Console.Error.WriteLine(ex);
                return 3;
            }
            return options.PipeName != null ? new HostServer(engine, options.PipeName).Run() : RenderOnce(engine, options);
        }

        /// <summary>--render: one document to a PNG file (diagnostics and tests).</summary>
        private static int RenderOnce(PreviewEngine engine, HostOptions options)
        {
            engine.SetScaling(options.Scale);
            var xaml = File.ReadAllText(options.RenderFile!);
            var error = engine.Load(xaml, options.XamlAssemblyPath ?? options.AppPath, options.ProjectPath);
            if (error != null)
            {
                Console.Error.WriteLine($"[xamlpane] XAML error ({error.Line},{error.Column}): {error.Message}");
                Console.Error.WriteLine(error.Details);
                return 4;
            }
            for (var i = 0; i < 3; i++) PreviewEngine.Pump();
            var frame = engine.Render()!;
            var handle = GCHandle.Alloc(frame.Pixels, GCHandleType.Pinned);
            try
            {
                using var bitmap = new WriteableBitmap(frame.Format == 1 ? PixelFormat.Rgba8888 : PixelFormat.Bgra8888, AlphaFormat.Premul,
                    handle.AddrOfPinnedObject(), new PixelSize(frame.Width, frame.Height),
                    new Vector(96 * frame.Scaling, 96 * frame.Scaling), frame.Stride);
                bitmap.Save(options.OutFile!);
            }
            finally
            {
                handle.Free();
            }
            Console.WriteLine($"[xamlpane] Rendered {frame.Width}x{frame.Height} to {options.OutFile}");
            return 0;
        }
    }

    /// <summary>
    /// Pipe mode: connects to the IDE's named pipe, applies its messages on the UI thread and streams frames back.
    /// Frames are rendered by a timer that speeds up after any change and slows down while nothing changes; a frame is
    /// sent only when its pixels differ from the previous one, and never while the previous one is still being written
    /// (the pipe itself is the back pressure, no acknowledgements needed).
    /// </summary>
    internal sealed class HostServer
    {
        private static readonly TimeSpan FastInterval = TimeSpan.FromMilliseconds(16);
        private static readonly TimeSpan SlowInterval = TimeSpan.FromMilliseconds(500);

        /// <summary>XAMLPANE_TRACE_INPUT=1 also logs XAML updates and frames sent (diagnostics).</summary>
        private static readonly bool Trace = Environment.GetEnvironmentVariable("XAMLPANE_TRACE_INPUT") == "1";

        private readonly PreviewEngine _engine;
        private readonly string _pipeName;
        private readonly CancellationTokenSource _exit = new CancellationTokenSource();
        private WireChannel _channel = null!;
        private VariantRenderer _variants = null!;
        private DispatcherTimer _timer = null!;
        private byte[]? _lastPixels;
        private int _lastWidth, _lastHeight;
        private long _sequence;
        private int _sending;
        private int _quietFrames;
        private bool _forceSend;
        private TimeSpan _minInterval = FastInterval;
        private DateTime _lastSent;

        public HostServer(PreviewEngine engine, string pipeName)
        {
            _engine = engine;
            _pipeName = pipeName;
        }

        public int Run()
        {
            var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                pipe.Connect(30000);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xamlpane] Could not connect to the IDE pipe {_pipeName}: {ex.Message}");
                return 5;
            }
            _channel = new WireChannel(pipe);
            _variants = new VariantRenderer(_engine, _channel.Send);
            _channel.Send(new WireWriter(HostMessageKind.Started)
                .Int(HostWireConstants.ProtocolVersion)
                .String(AssemblyResolver.AvaloniaVersion() ?? typeof(AvaloniaObject).Assembly.GetName().Version?.ToString()));

            _timer = new DispatcherTimer(FastInterval, DispatcherPriority.Background, (_, __) => Tick());
            _timer.Start();
            _ = Task.Run(ReadLoopAsync);
            Dispatcher.UIThread.MainLoop(_exit.Token);
            _channel.Dispose();
            return 0;
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (true)
                {
                    var message = await _channel.ReadAsync().ConfigureAwait(false);
                    if (message == null || message.Kind == HostMessageKind.Shutdown) break;
                    _incoming.Enqueue(message);
                    Dispatcher.UIThread.Post(Drain);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xamlpane] Pipe closed: {ex.Message}");
            }
            // The IDE went away: exit.
            Dispatcher.UIThread.Post(() => _exit.Cancel());
        }

        private readonly System.Collections.Concurrent.ConcurrentQueue<WireReader> _incoming = new System.Collections.Concurrent.ConcurrentQueue<WireReader>();
        private bool _draining;

        /// <summary>
        /// Handles the received messages strictly in order. Avalonia.Headless' input methods (MouseDown, ...) run the
        /// dispatcher's pending jobs first; if each message were its own dispatcher job, a release received right after a
        /// press would run inside MouseDown, before the press: no click. Re-entrant calls therefore only return, and the
        /// outer call carries on with the queue.
        /// </summary>
        private void Drain()
        {
            if (_draining) return;
            _draining = true;
            try
            {
                while (_incoming.TryDequeue(out var message)) Handle(message);
            }
            finally
            {
                _draining = false;
            }
        }

        private void Handle(WireReader m)
        {
            try
            {
                switch (m.Kind)
                {
                    case HostMessageKind.UpdateXaml:
                    {
                        var xaml = m.String() ?? "";
                        var assembly = m.String();
                        var projectPath = m.String();
                        if (Trace) Console.WriteLine($"[xamlpane] update xaml ({xaml.Length} chars)");
                        var error = _engine.Load(xaml, assembly, projectPath);
                        var reply = new WireWriter(HostMessageKind.XamlResult).Bool(error == null);
                        if (error != null)
                            reply.String(error.Message).String(error.ExceptionType).Int(error.Line).Int(error.Column).String(error.Details);
                        _channel.Send(reply);
                        if (error == null) _forceSend = true;
                        break;
                    }
                    case HostMessageKind.RenderInfo:
                        _engine.SetScaling(m.Double());
                        _forceSend = true;
                        break;
                    case HostMessageKind.FrameRate:
                    {
                        var fps = m.Int();
                        _minInterval = fps > 0 ? TimeSpan.FromMilliseconds(1000.0 / fps) : FastInterval;
                        break;
                    }
                    case HostMessageKind.Pointer:
                    {
                        var kind = (WirePointerKind)m.Byte();
                        _engine.Pointer(kind, m.Double(), m.Double(), m.Int(), m.Int(), m.Double(), m.Double());
                        break;
                    }
                    case HostMessageKind.Key:
                    {
                        var kind = (WireKeyKind)m.Byte();
                        _engine.Key(kind, m.Int(), m.Int(), m.String());
                        break;
                    }
                    case HostMessageKind.HitTest:
                    {
                        var id = m.Int();
                        var reply = HitTester.Run(_engine, m.Double(), m.Double(), id);
                        _channel.Send(reply);
                        break;
                    }
                    case HostMessageKind.FindElements:
                    {
                        var id = m.Int();
                        var count = m.Int();
                        var candidates = new (int Line, int FromColumn, int ToColumn)[count];
                        for (var i = 0; i < count; i++) candidates[i] = (m.Int(), m.Int(), m.Int());
                        _channel.Send(HitTester.FindElements(_engine, candidates, id));
                        break;
                    }
                    case HostMessageKind.RenderVariants:
                        _variants.Start(VariantRequest.Read(m));
                        return; // the live preview did not change
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xamlpane] {m.Kind} failed: {ex}");
            }
            SpeedUp();
        }

        private void SpeedUp()
        {
            _quietFrames = 0;
            if (_timer.Interval != _minInterval) _timer.Interval = _minInterval;
        }

        private void Tick()
        {
            if (Volatile.Read(ref _sending) != 0) return;
            // Frame rate limit (an option of the IDE): never send more often than that.
            if (DateTime.UtcNow - _lastSent < _minInterval - TimeSpan.FromMilliseconds(2)) return;
            RenderedFrame? frame;
            try
            {
                PreviewEngine.Pump();
                frame = _engine.Render();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xamlpane] Rendering failed: {ex.Message}");
                return;
            }
            if (frame == null) return;

            var changed = _forceSend || frame.Width != _lastWidth || frame.Height != _lastHeight || _lastPixels == null
                          || !frame.Pixels.AsSpan().SequenceEqual(_lastPixels);
            _forceSend = false;
            if (!changed)
            {
                // Nothing moves: back off gradually so an idle preview costs (almost) nothing.
                if (++_quietFrames > 30 && _timer.Interval < SlowInterval && _minInterval < SlowInterval)
                    _timer.Interval = TimeSpan.FromMilliseconds(Math.Min(SlowInterval.TotalMilliseconds, _timer.Interval.TotalMilliseconds * 2));
                return;
            }
            _quietFrames = 0;
            _lastPixels = frame.Pixels;
            _lastWidth = frame.Width;
            _lastHeight = frame.Height;
            if (Trace) Console.WriteLine($"[xamlpane] frame {_sequence + 1} {frame.Width}x{frame.Height}");
            var message = new WireWriter(HostMessageKind.Frame)
                .Long(++_sequence).Int(frame.Width).Int(frame.Height).Int(frame.Stride).Double(frame.Scaling).Byte(frame.Format)
                .Bytes(frame.Pixels, 0, frame.Pixels.Length)
                .Double(frame.RequestedScaling);
            Interlocked.Exchange(ref _sending, 1);
            _lastSent = DateTime.UtcNow;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _channel.SendAsync(message).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[xamlpane] Sending a frame failed: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _sending, 0);
                }
            });
        }
    }
}
