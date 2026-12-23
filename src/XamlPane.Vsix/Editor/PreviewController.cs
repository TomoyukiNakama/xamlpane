using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using XamlPane.Previewer;
using XamlPane.Previewer.Protocol;
using XamlPane.Services;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Task = System.Threading.Tasks.Task;

namespace XamlPane.Editor
{
    /// <summary>
    /// Drives one preview: finds the projects, (re)starts the preview host, streams XAML edits to it and renders the
    /// frames it sends back. Port of AvaloniaRider's AvaloniaPreviewerSessionController.
    /// All members are used on the UI thread; session callbacks are marshalled onto it.
    /// </summary>
    internal sealed class PreviewController : IDisposable
    {
        private static readonly TimeSpan XamlEditThrottling = TimeSpan.FromMilliseconds(200);
        private static readonly TimeSpan ProjectLoadSettling = TimeSpan.FromSeconds(1.5);
        private static readonly TimeSpan ProjectLoadRetryWindow = TimeSpan.FromSeconds(90);
        private const int MaxProjectLoadRetries = 15;

        /// <summary>Host project picked by the user, per XAML project, shared by all documents of that project.</summary>
        private static readonly Dictionary<string, string> PreferredHostByXamlProject =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The host project the user picked for a XAML project in the preview toolbar, if any.</summary>
        public static string? GetPreferredHost(string xamlProjectFile) =>
            PreferredHostByXamlProject.TryGetValue(xamlProjectFile, out var path) ? path : null;

        private readonly IWpfTextView _view;
        private readonly string _filePath;
        private readonly PreviewPane _pane;
        private readonly DispatcherTimer _editThrottle;
        private readonly Dispatcher _dispatcher;
        private readonly DispatcherTimer _projectRetry;

        private PreviewerSession? _session;
        private CancellationTokenSource? _sessionCts;
        private OutputChangeWatcher? _outputWatcher;
        private bool _debugNextSession;
        private PreviewerRuntime _lastRuntime;
        private readonly FrameRateLimiter _frameLimiter = new FrameRateLimiter();
        private DispatcherTimer? _pendingFrameTimer;
        private int _generation;
        private bool _disposed;
        private bool _pendingRestart;
        private bool _suspended;
        private string? _xamlProjectFile;
        private bool _waitingForProjects;
        private int _projectRetries;
        private string _xamlProjectPath = "";
        private PreviewerTheme _theme;
        private DesignSize? _designSize; // form factor preset; null = the document's own design size

        // Start-up timing ("preview shown after ..." in the log), reset by every (re)start.
        private readonly System.Diagnostics.Stopwatch _startClock = new System.Diagnostics.Stopwatch();
        private readonly System.Text.StringBuilder _startPhases = new System.Text.StringBuilder();
        private long _lastPhaseMs;
        private bool _firstFramePending;
        private long _xamlSentMs = -1;

        private void MarkPhase(string phase)
        {
            var now = _startClock.ElapsedMilliseconds;
            _startPhases.Append(_startPhases.Length == 0 ? "" : ", ").Append(phase).Append(' ').Append(now - _lastPhaseMs).Append(" ms");
            _lastPhaseMs = now;
        }

        // What was last sent to the designer, to map the positions it reports back to the editor.
        private XamlSourceMap? _sentMap;
        private ITextSnapshot? _sentSnapshot;
        private XamlPane.LanguageService.XamlDocument? _sentDocument; // parsed on demand
        private bool _sentLoaded; // the host shows the last sent XAML (it loaded without errors)

        // Preview ↔ source: the element at the caret is outlined in the preview.
        private static readonly TimeSpan CaretSettling = TimeSpan.FromMilliseconds(120);
        private readonly DispatcherTimer _caretThrottle;
        private bool _revealSourceElement; // the caret moved: scroll the preview to its element
        private bool _sourceElementStale;  // the preview changed: outline the caret's element again after the next frame
        private int _sourceElementRequest;

        // The Variants view: its pictures are requested again a moment after the live preview took an edit.
        private static readonly TimeSpan VariantsSettling = TimeSpan.FromMilliseconds(400);
        private readonly DispatcherTimer _variantsThrottle;
        private readonly List<VariantResult> _variantResults = new List<VariantResult>();
        private int _variantsRequest;
        private int _variantsExpected;
        private ITextSnapshot? _variantsSnapshot;
        private readonly System.Diagnostics.Stopwatch _variantsClock = new System.Diagnostics.Stopwatch();

        public PreviewController(IWpfTextView view, string filePath, PreviewPane pane)
        {
            _view = view;
            _filePath = filePath;
            _pane = pane;
            _dispatcher = pane.Dispatcher;
            _theme = Options.DefaultTheme;
            _pane.SetTheme(_theme);
            _pane.SetZoomPreset(Options.DefaultZoom);
            _pane.SetClickMode(Options.ClickInPreview);
            _pane.ShowElementNames = Options.ShowElementNames;

            _editThrottle = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = XamlEditThrottling };
            _editThrottle.Tick += (_, __) =>
            {
                _editThrottle.Stop();
                OnDocumentSettled();
            };

            // Projects load (and CPS evaluates them) asynchronously after the solution opens: when the document couldn't
            // be resolved yet, try again once things settle.
            _projectRetry = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = ProjectLoadSettling };
            _projectRetry.Tick += (_, __) =>
            {
                _projectRetry.Stop();
                if (!_disposed && _waitingForProjects) Start();
            };
            SolutionMonitor.ProjectsChanged += OnProjectsChanged;

            _caretThrottle = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = CaretSettling };
            _caretThrottle.Tick += (_, __) =>
            {
                _caretThrottle.Stop();
                var reveal = _revealSourceElement;
                _revealSourceElement = false;
                ThreadHelper.JoinableTaskFactory.RunAsync(() => ShowSourceElementAsync(reveal))
                    .FileAndForget("xamlpane/previewer/sourceElement");
            };
            _view.Caret.PositionChanged += OnCaretMoved;

            _variantsThrottle = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = VariantsSettling };
            _variantsThrottle.Tick += (_, __) =>
            {
                _variantsThrottle.Stop();
                RequestVariants();
            };
            _pane.Variants.Selection = VariantSelection.Parse(Options.Variants);
            _pane.Variants.SelectionChanged += selection =>
            {
                var options = Options;
                options.Variants = selection.ToString();
                if (!ReferenceEquals(options, PreviewerOptions.Defaults)) options.SaveSettingsToStorage();
                ScheduleVariants();
            };
            _pane.VariantsVisibleChanged += (_, __) =>
            {
                if (_pane.VariantsVisible)
                {
                    // Another document may have changed the conditions meanwhile.
                    _pane.Variants.Selection = VariantSelection.Parse(Options.Variants);
                    RequestVariants();
                }
                else StopVariants();
            };
            _pane.Variants.VariantOpened += variant =>
            {
                _pane.ShowVariants(false);
                _pane.SelectConditions(variant.Theme, variant.FormFactor);
            };
            _pane.Variants.IssueOpened += offset =>
            {
                var snapshot = _variantsSnapshot;
                if (snapshot == null || offset > snapshot.Length) return;
                MoveCaret(new SnapshotPoint(snapshot, offset).TranslateTo(_view.TextBuffer.CurrentSnapshot, PointTrackingMode.Negative));
            };

            _view.TextBuffer.Changed += OnTextChanged;
            BuildMonitor.BuildStarted += OnBuildStarted;
            BuildMonitor.BuildFinished += OnBuildFinished;

            _pane.RestartRequested += (_, __) => Start();
            _pane.DebugRequested += (_, __) =>
            {
                _debugNextSession = true;
                Start();
            };
            _pane.SetDeveloperMode(Options.DeveloperMode);
            _pane.ShowLogRequested += (_, __) => OutputLog.Show();
            _pane.ZoomChanged += (_, zoom) => SendDpi();
            _pane.MonitorDpiChanged += (_, __) => SendDpi();
            _pane.DesignSizeChanged += (_, size) =>
            {
                _designSize = size;
                SendXaml();
            };
            _pane.ThemeChanged += (_, theme) =>
            {
                _theme = theme;
                SendXaml();
            };
            _pane.ProjectChanged += (_, path) =>
            {
                if (_xamlProjectFile != null) PreferredHostByXamlProject[_xamlProjectFile] = path;
                Start();
            };
            _pane.GoToLineRequested += (_, location) => GoTo(location.Line, location.Position);
            _pane.InputEvent += (_, message) =>
            {
                _ = _session?.SendAsync(message);
                // A click or a key may change the layout (an expander opens...): the caret's outline follows.
                if (!(message is PointerMovedEventMessage)) _sourceElementStale = true;
            };
            _pane.ElementClicked += (_, point) =>
            {
                if (!Options.SyncPreviewWithSource) return;
                ThreadHelper.JoinableTaskFactory.RunAsync(() => SelectClickedElementAsync(point.X, point.Y))
                    .FileAndForget("xamlpane/previewer/click");
            };
            _pane.ElementMoveRequested += (dx, dy, drop, expect) =>
                ThreadHelper.JoinableTaskFactory.RunAsync(() => DesignElementAsync(true, dx, dy, drop, null, null, expect))
                    .FileAndForget("XamlPane/MoveElement");
            _pane.ElementResizeRequested += (width, height, expect) =>
                ThreadHelper.JoinableTaskFactory.RunAsync(() => DesignElementAsync(false, 0, 0, default, width, height, expect))
                    .FileAndForget("XamlPane/ResizeElement");
            _pane.ControlDropped += (type, point) =>
                ThreadHelper.JoinableTaskFactory.RunAsync(() => PlaceControlAsync(type, point.X, point.Y))
                    .FileAndForget("XamlPane/PlaceControl");
            _pane.ElementPickRequested += (_, point) =>
                ThreadHelper.JoinableTaskFactory.RunAsync(() => PickElementAsync(point.X, point.Y))
                    .FileAndForget("xamlpane/previewer/pick");
        }

        private static PreviewerOptions Options => XamlPanePackage.Options;

        /// <summary>(Re)starts the preview host for this document.</summary>
        public void Start()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_disposed) return;
            var generation = StopSession();
            _pendingRestart = false;
            _waitingForProjects = false;
            _projectRetry.Stop();

            if (BuildMonitor.IsBuilding && !Options.UseShadowCopy)
            {
                _suspended = true;
                _pane.SetStatus(PreviewStatus.Suspended, "The previewer resumes when the build finishes.");
                return;
            }
            _suspended = false;

            ThreadHelper.JoinableTaskFactory.RunAsync(() => RunSessionAsync(generation))
                .FileAndForget("xamlpane/previewer/start");
        }

        private async Task RunSessionAsync(int generation)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            _pane.SetStatus(PreviewStatus.Starting, null);
            _pane.ShowError(null, null);
            _startClock.Restart();
            _startPhases.Clear();
            _lastPhaseMs = 0;
            _firstFramePending = true;
            var name = Path.GetFileName(_filePath);

            // 1. Projects.
            var xamlProject = ProjectResolver.FindProjectOfFile(_filePath);
            if (xamlProject == null)
            {
                SetupError($"{name} is not part of a loaded project, so it can't be previewed.\n" +
                           "The preview starts automatically once the solution containing it is loaded.", waitForProjects: true);
                return;
            }
            _xamlProjectFile = xamlProject.FilePath;
            _xamlProjectPath = ProjectResolver.GetProjectRelativePath(xamlProject, _filePath);

            var candidates = ProjectResolver.GetRunnableCandidates(xamlProject);
            PreferredHostByXamlProject.TryGetValue(xamlProject.FilePath, out var preferred);
            var runnable = candidates.FirstOrDefault(p => string.Equals(p.FilePath, preferred, StringComparison.OrdinalIgnoreCase))
                           ?? candidates.FirstOrDefault();
            _pane.SetProjects(candidates.Select(p => (p.FilePath, p.Name)), runnable?.FilePath);
            if (runnable == null)
            {
                var mobileOnly = ProjectResolver.GetAppsWithoutDesktopTarget();
                SetupError(mobileOnly.Count > 0
                               ? HostTargetFramework.NoDesktopTargetMessage(mobileOnly)
                               : "No executable project referencing Avalonia was found in the solution. " +
                                 "The previewer needs an Avalonia application (OutputType Exe/WinExe) to host the XAML.",
                           waitForProjects: true);
                return;
            }

            // An app whose packages are not restored yet (a project just created) doesn't look like an Avalonia app: don't
            // host its XAML in an unrelated app of the solution meanwhile.
            if (preferred == null && CanRetryProjects && xamlProject.IsExecutable
                && !candidates.Any(p => string.Equals(p.FilePath, xamlProject.FilePath, StringComparison.OrdinalIgnoreCase)))
            {
                SetupError($"Waiting for '{xamlProject.Name}' to be loaded and its packages to be restored.", waitForProjects: true);
                return;
            }

            // 2. Parameters.
            PreviewerParameters parameters;
            if (generation != _generation) return;
            var cts = new CancellationTokenSource();
            _sessionCts = cts;
            try
            {
                parameters = await ProjectResolver.CreateParametersAsync(runnable, xamlProject, Options, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (generation == _generation) SetupError(ex.Message, waitForProjects: ex is PreviewerSetupException);
                OutputLog.Write($"{name}: {ex}");
                return;
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (generation != _generation) return;
            MarkPhase("projects");

            var problems = parameters.Validate();
            if (problems.Count > 0)
            {
                _pendingRestart = true;
                _pane.SetStatus(PreviewStatus.NeedsBuild, $"Build '{runnable.Name}' to see the preview.\n\n{string.Join("\n", problems)}");
                return;
            }

            // "Debug": hold the host before the app's code runs, then attach the VS debugger to it.
            var debugThisSession = _debugNextSession;
            _debugNextSession = false;
            if (debugThisSession) parameters.WaitForDebuggerSeconds = 60;
            _lastRuntime = parameters.Runtime;
            parameters.ShadowCopyRoot = Options.ShadowCopyFolder;

            // The dotnet.exe matching the app's architecture (x86-only apps need the x86 host).
            if (parameters.Runtime == PreviewerRuntime.NetCore && parameters.DotNetHostPath == null)
            {
                var host = DotNetHostLocator.ForAssembly(parameters.TargetPath);
                if (host.Error != null)
                {
                    SetupError(host.Error);
                    return;
                }
                parameters.DotNetHostPath = host.HostPath;
                if (host.Platform != AssemblyPlatform.AnyCpu && host.Platform != AssemblyPlatform.Unknown)
                    OutputLog.Write($"{name}: {host.Platform} app, using {host.HostPath}");
            }

            // 3. Session.
            OutputLog.Write($"{name}: starting previewer with host project '{runnable.Name}' ({parameters.Runtime})");
            string? shadowDir = null;
            if (Options.UseShadowCopy)
            {
                // The copy doesn't lock the real output, so builds outside Visual Studio (dotnet build, another IDE)
                // can replace it: watch it and restart when it changes, like AvaloniaRider does.
                WatchOutputs(generation, parameters.TargetPath, parameters.XamlAssemblyPath);

                await TaskScheduler.Default;
                try
                {
                    parameters = ShadowCopy.Create(parameters, out shadowDir);
                }
                catch (Exception ex)
                {
                    OutputLog.Write($"{name}: shadow copy failed, running from the output directory: {ex.Message}");
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (generation != _generation)
                {
                    ShadowCopy.Release(shadowDir);
                    return;
                }
                MarkPhase("shadow copy");
            }

            var session = new PreviewerSession(parameters, line => OutputLog.Write(LogVerbosity.Debug, $"{name}: {line}"))
            {
                FrameRateLimit = Options.FpsLimit,
            };
            session.SessionStarted += _ => OnUi(generation, OnSessionStarted);
            if (parameters.WaitForDebuggerSeconds > 0 || debugThisSession)
                session.ProcessStarted += pid => OnUi(generation, () => AttachDebugger(pid));
            session.XamlResultReceived += result => OnUi(generation, () => OnXamlResult(result));
            session.FrameReceived += frame => OnUi(generation, () => OnFrame(session, frame));
            session.VariantReceived += variant => OnUi(generation, () => OnVariant(variant));
            _pane.Variants.SetCultures(SatelliteCultures.Find(parameters));
            _session = session;

            PreviewerExitInfo exit;
            try
            {
                exit = await Task.Run(() => session.RunAsync(cts.Token));
            }
            catch (Exception ex)
            {
                exit = new PreviewerExitInfo { Output = ex.ToString() };
            }
            finally
            {
                session.Dispose();
                var dir = shadowDir;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(500);
                    ShadowCopy.Release(dir);
                });
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            OutputLog.Write($"{name}: previewer exited (code {exit.ExitCode?.ToString() ?? "n/a"}{(exit.Cancelled ? ", stopped" : "")})");
            if (generation != _generation || exit.Cancelled) return;

            // The host died on its own (crash, bad app startup code, ...). Like Rider: show its output and retry on
            // the next edit.
            _session = null;
            _pendingRestart = true;
            var output = string.IsNullOrWhiteSpace(exit.Output) ? "(no output)" : exit.Output.Trim();
            _pane.SetStatus(PreviewStatus.Terminated, "The previewer process exited. Edit the file or press ↻ to restart.");
            if (exit.PolicyAdvice != null)
            {
                // Keep the advice visible: Tail() would cut the start of a long output.
                OutputLog.Write($"{name}: the previewer was blocked by a security policy or antivirus.");
                var details = output.StartsWith(exit.PolicyAdvice, StringComparison.Ordinal) ? output.Substring(exit.PolicyAdvice.Length).Trim() : output;
                _pane.ShowError($"The previewer process exited with code {exit.ExitCode?.ToString() ?? "?"}.\n{exit.PolicyAdvice}\n\n{Tail(details, 3000)}", null);
                return;
            }
            _pane.ShowError($"The previewer process exited with code {exit.ExitCode?.ToString() ?? "?"}.\n{Tail(output, 4000)}", null);
        }

        private void AttachDebugger(int processId)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var name = Path.GetFileName(_filePath);
            try
            {
                if (!(Package.GetGlobalService(typeof(EnvDTE.DTE)) is EnvDTE80.DTE2 dte)) throw new InvalidOperationException("DTE is not available.");
                foreach (EnvDTE.Process process in dte.Debugger.LocalProcesses)
                {
                    if (process.ProcessID != processId) continue;
                    // CoreCLR engine for .NET hosts, the .NET Framework engine otherwise.
                    var engine = _lastRuntime == PreviewerRuntime.NetFramework
                        ? "{FB0D4648-F776-4980-95F8-BB7F36EBC1EE}"
                        : "{2E36F1D4-B23C-435D-AB41-18E608940038}";
                    ((EnvDTE80.Process2)process).Attach2(engine);
                    OutputLog.Write($"{name}: debugger attached to the previewer (pid {processId})");
                    return;
                }
                OutputLog.Write($"{name}: previewer process {processId} not found for debugging");
            }
            catch (Exception ex)
            {
                OutputLog.Write($"{name}: attaching the debugger failed: {ex.Message}");
                _pane.ShowError($"Attaching the debugger to the previewer failed: {ex.Message}", null);
            }
        }

        private void OnSessionStarted()
        {
            if (_firstFramePending) MarkPhase("host start");
            _projectRetries = 0;
            _pane.SetStatus(PreviewStatus.Working, null);
            SendDpi();
            SendXaml();
        }

        private void OnXamlResult(UpdateXamlResultMessage result)
        {
            if (_firstFramePending) MarkPhase("XAML load");
            if (result.Error != null || result.Exception != null)
            {
                var location = result.Exception?.GetLocation();
                var text = result.Exception != null
                    ? $"{result.Exception.ExceptionType}: {FirstLine(result.Exception.Message)}"
                    : FirstLine(result.Error);
                if (location != null && _sentMap?.ToOriginalOffset(location.Value.Line, location.Value.Position) is int offset)
                {
                    // The position is one in the sent text, which may have a theme injected before it.
                    var before = _sentMap.Original.Substring(0, offset);
                    location = (before.Count(c => c == '\n') + 1, offset - (before.LastIndexOf('\n') + 1) + 1);
                    text = XamlSourceMap.WithoutPosition(text);
                }
                if (location != null) text = $"Line {location.Value.Line}, position {location.Value.Position}: {text}";
                _pane.SetStatus(PreviewStatus.XamlError, text);
                _pane.ShowError(text, location);
                OutputLog.Write($"{Path.GetFileName(_filePath)}: {result.Error}");
            }
            else
            {
                _pane.SetStatus(PreviewStatus.Working, null);
                _pane.ShowError(null, null);
                _sentLoaded = true;
                _sourceElementStale = true;
                ScheduleVariants();
            }
        }

        private void OnFrame(PreviewerSession session, FrameMessage frame)
        {
            // FPS limit: the host renders no more than that (an option change applies to the next frame); the
            // limiter here only spaces out what still arrives early.
            session.FrameRateLimit = Options.FpsLimit;
            _frameLimiter.FramesPerSecond = Options.FpsLimit;
            var delay = _frameLimiter.GetDelay(DateTime.UtcNow);
            if (delay <= TimeSpan.Zero)
            {
                PresentFrame(session, frame);
                return;
            }

            _pendingFrameTimer?.Stop();
            var timer = new DispatcherTimer(DispatcherPriority.Render, _dispatcher) { Interval = delay };
            var generation = _generation;
            timer.Tick += (_, __) =>
            {
                timer.Stop();
                if (!_disposed && generation == _generation) PresentFrame(session, frame);
            };
            _pendingFrameTimer = timer;
            timer.Start();
        }

        private void PresentFrame(PreviewerSession session, FrameMessage frame)
        {
            _frameLimiter.MarkPresented(DateTime.UtcNow);
            if (_firstFramePending)
            {
                _firstFramePending = false;
                MarkPhase("first frame");
                OutputLog.Write($"{Path.GetFileName(_filePath)}: preview shown after {_startClock.ElapsedMilliseconds} ms ({_startPhases})");
            }
            else if (_xamlSentMs >= 0)
            {
                OutputLog.Write(LogVerbosity.Debug, $"{Path.GetFileName(_filePath)}: edit shown after {_startClock.ElapsedMilliseconds - _xamlSentMs} ms");
            }
            _xamlSentMs = -1;
            _pane.RenderFrame(frame);
            if (_sourceElementStale)
            {
                _sourceElementStale = false;
                if (!_caretThrottle.IsEnabled) _caretThrottle.Start();
            }
        }

        private void SendXaml()
        {
            var session = _session;
            if (session == null || !session.IsConnected) return;
            var snapshot = _view.TextBuffer.CurrentSnapshot;
            var map = XamlPreprocessor.Prepare(snapshot.GetText(), Options.CreateThemeSettings(_theme), _designSize);
            _sentSnapshot = snapshot;
            _sentMap = map;
            if (!_firstFramePending) _xamlSentMs = _startClock.ElapsedMilliseconds;
            _sentDocument = null;
            _sentLoaded = false;
            _ = session.UpdateXamlAsync(map.SentText, _xamlProjectPath);
        }

        private void ScheduleVariants()
        {
            if (!_pane.VariantsVisible) return;
            _variantsThrottle.Stop();
            _variantsThrottle.Start();
        }

        /// <summary>Asks the host for the pictures of the Variants view, for the text the live preview shows.</summary>
        private void RequestVariants()
        {
            var session = _session;
            // Not loaded (yet): OnXamlResult comes back here when it is.
            if (_disposed || !_pane.VariantsVisible || session == null || !session.IsConnected || !_sentLoaded || _sentMap == null) return;
            var variants = _pane.Variants.Selection.Create();
            var scale = _pane.MonitorDpi / 96.0;
            _variantResults.Clear();
            _variantsExpected = variants.Count;
            _variantsSnapshot = _sentSnapshot;
            _variantsClock.Restart();
            _pane.Variants.Begin(variants);
            _variantsRequest = session.RenderVariants(_sentMap.Original, _xamlProjectPath, variants, Options.CreateThemeSettings,
                (int)(VariantsView.PictureWidth * scale), (int)(VariantsView.PictureHeight * scale), scale);
        }

        private void OnVariant(VariantResult result)
        {
            if (!_pane.VariantsVisible || result.RequestId != _variantsRequest) return;
            _pane.Variants.Show(result);
            _variantResults.Add(result);
            if (_variantResults.Count < _variantsExpected || _variantsSnapshot == null) return;

            // All there: the problems go to the editor and the Error List.
            OutputLog.Write(LogVerbosity.Debug, $"{Path.GetFileName(_filePath)}: {_variantsExpected} variants after {_variantsClock.ElapsedMilliseconds} ms, {_variantResults.Sum(r => r.Issues.Count)} problems");
            XamlPane.Language.XamlDiagnosticsService.TryGet(_view.TextBuffer)?.SetLayoutFindings(_variantsSnapshot, LayoutChecks.Merge(_variantResults));
        }

        /// <summary>The view was closed: nothing checks the layout any more, so its findings go too.</summary>
        private void StopVariants()
        {
            _variantsThrottle.Stop();
            _variantsRequest = 0;
            _variantResults.Clear();
            XamlPane.Language.XamlDiagnosticsService.TryGet(_view.TextBuffer)?.SetLayoutFindings(null, Array.Empty<LayoutFinding>());
        }

        private void SendDpi()
        {
            var session = _session;
            if (session == null || !session.IsConnected) return;
            _ = session.SendDpiAsync(_pane.MonitorDpi * _pane.Zoom);
        }

        /// <summary>The element selected in the preview (Ctrl+Click): the start of its tag, tracked through edits.</summary>
        private ITrackingPoint? _selectedElement;
        private bool _designEdit;

        /// <summary>
        /// The selected element was dragged in the preview (move) or one of its handles was (resize): the XAML is
        /// changed (see XamlLanguageService.CreateMove / CreateResize) and the element selected again where it is now.
        /// </summary>
        private async Task DesignElementAsync(bool move, double dx, double dy, System.Windows.Point drop, double? width, double? height, System.Windows.Point expect)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var session = _session;
            var language = XamlPane.Language.XamlDocumentLanguage.TryGet(_view.TextBuffer);
            var selected = _selectedElement;
            if (session == null || !session.IsConnected || language == null || selected == null)
            {
                _pane.ClearSelection();
                return;
            }
            var generation = _generation;
            var service = language.CurrentService;
            var snapshot = _view.TextBuffer.CurrentSnapshot;
            var offset = selected.GetPosition(snapshot);
            var text = snapshot.GetText();

            XamlPane.LanguageService.ElementPlacement placement;
            var reorder = move && service.GetMoveKind(text, offset) == XamlPane.LanguageService.MoveKind.Reorder;
            if (!move)
            {
                placement = service.CreateResize(text, offset, width, height);
            }
            else if (reorder)
            {
                // Which child of the panel was it dropped on, and on which half of it?
                var hit = (await session.HitTestAsync(drop.X, drop.Y)).Hit;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (_disposed || generation != _generation) return;
                int? target = null;
                if (hit != null && _sentMap != null && _sentSnapshot != null && _sentMap.ToOriginalOffset(hit.Line, hit.Column) is int sent && sent <= _sentSnapshot.Length)
                    target = _sentSnapshot.CreateTrackingPoint(sent, PointTrackingMode.Negative).GetPosition(snapshot);
                var after = hit != null && (service.IsHorizontalOrder(text, offset) ? drop.X > hit.X + hit.Width / 2 : drop.Y > hit.Y + hit.Height / 2);
                placement = service.CreateMove(text, offset, 0, 0, target, after);
                expect = drop;
            }
            else
            {
                placement = service.CreateMove(text, offset, dx, dy);
            }
            _pane.ShowNotice(placement.Message);
            if (placement.Action == null) return; // the frame stays where the element is

            _designEdit = true;
            try
            {
                using (var edit = _view.TextBuffer.CreateEdit())
                {
                    foreach (var change in placement.Action.Edits) edit.Replace(change.Offset, change.Length, change.Text);
                    edit.Apply();
                }
            }
            finally
            {
                _designEdit = false;
            }
            _pane.ClearSelection();
            _selectedElement = null;
            var current = _view.TextBuffer.CurrentSnapshot;
            if (placement.NewElementOffset < 0 || placement.NewElementOffset > current.Length) return;
            var moved = current.CreateTrackingPoint(placement.NewElementOffset, PointTrackingMode.Negative);

            // Select it again once the preview shows the change: it is the element at the expected point if that is
            // the one whose markup is at the new position.
            for (var attempt = 0; attempt < 10; attempt++)
            {
                await Task.Delay(350);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (_disposed || generation != _generation || _session == null) return;
                var now = _view.TextBuffer.CurrentSnapshot;
                if (!ReferenceEquals(_sentSnapshot, now)) continue; // the preview has not been sent this text yet
                var hit = (await _session.HitTestAsync(expect.X, expect.Y)).Hit;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (_disposed || generation != _generation) return;
                if (hit == null || _sentMap == null || !ReferenceEquals(_sentSnapshot, _view.TextBuffer.CurrentSnapshot)) continue;
                if (_sentMap.ToOriginalOffset(hit.Line, hit.Column) is int found && found == moved.GetPosition(_view.TextBuffer.CurrentSnapshot))
                {
                    _selectedElement = moved;
                    _pane.ShowElementNames = Options.ShowElementNames;
                    _pane.HighlightElement(hit.X, hit.Y, hit.Width, hit.Height, ElementName(found, hit));
                    return;
                }
            }
        }

        private void OnTextChanged(object sender, TextContentChangedEventArgs e)
        {
            // A selection frame shows where an element was: any other edit of the document makes it stale.
            if (!_designEdit && _selectedElement != null)
            {
                _selectedElement = null;
                _pane.ClearSelection();
            }
            _editThrottle.Stop();
            _editThrottle.Start();
        }

        private void OnDocumentSettled()
        {
            if (_disposed) return;
            if (_session?.IsConnected == true) SendXaml();
            else if (_pendingRestart && !_suspended) Start();
        }

        private void OnBuildStarted(object sender, EventArgs e)
        {
            if (Options.UseShadowCopy) return; // the copy doesn't lock anything; keep previewing during the build
            StopSession();
            _suspended = true;
            _pane.SetStatus(PreviewStatus.Suspended, "The previewer resumes when the build finishes.");
        }

        private void OnBuildFinished(object sender, bool succeeded)
        {
            // Restart to pick up freshly built assemblies (new controls, view models, resources...).
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed) return;
                OutputLog.Write($"{Path.GetFileName(_filePath)}: restarting after the build");
                Start();
            }), DispatcherPriority.Background);
        }

        private void WatchOutputs(int generation, params string[] files)
        {
            _outputWatcher?.Dispose();
            try
            {
                var watcher = new OutputChangeWatcher(files, TimeSpan.FromSeconds(1));
                watcher.Changed += () => OnUi(generation, OnOutputChanged);
                _outputWatcher = watcher;
            }
            catch (Exception ex)
            {
                OutputLog.Write($"{Path.GetFileName(_filePath)}: can't watch the build output: {ex.Message}");
            }
        }

        private void OnOutputChanged()
        {
            // A Visual Studio build restarts us when it finishes; only react to builds VS doesn't know about.
            if (BuildMonitor.IsBuilding) return;
            OutputLog.Write($"{Path.GetFileName(_filePath)}: build output changed outside Visual Studio, restarting");
            Start();
        }

        /// <summary>Stops the current session (if any); returns the new generation number.</summary>
        private int StopSession()
        {
            _generation++;
            _pendingFrameTimer?.Stop();
            _pendingFrameTimer = null;
            _frameLimiter.Reset();
            _outputWatcher?.Dispose();
            _outputWatcher = null;
            _sessionCts?.Cancel();
            _sessionCts = null;
            _session = null;
            return _generation;
        }

        private bool CanRetryProjects =>
            DateTime.UtcNow - SolutionMonitor.LastChangeUtc < ProjectLoadRetryWindow && _projectRetries < MaxProjectLoadRetries;

        private void SetupError(string message, bool waitForProjects = false)
        {
            _pane.SetStatus(PreviewStatus.SetupError, message);
            OutputLog.Write($"{Path.GetFileName(_filePath)}: {message}");
            if (!waitForProjects) return;

            _waitingForProjects = true;
            // Right after a solution load, project properties may simply not be evaluated yet: poll for a while.
            if (CanRetryProjects)
            {
                _projectRetries++;
                _projectRetry.Interval = TimeSpan.FromSeconds(3);
                _projectRetry.Start();
            }
        }

        private void OnProjectsChanged(object sender, EventArgs e)
        {
            if (_disposed || !_waitingForProjects) return;
            _projectRetries = 0;
            _projectRetry.Stop();
            _projectRetry.Interval = ProjectLoadSettling; // debounce: solutions raise one event per project
            _projectRetry.Start();
        }

        /// <summary>
        /// A toolbox control dropped onto the preview: it is added to the panel under the mouse, after the element
        /// that was hit (see XamlLanguageService.CreateElementPlacement).
        /// </summary>
        private async Task PlaceControlAsync(string typeFullName, double x, double y)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var session = _session;
            var language = XamlPane.Language.XamlDocumentLanguage.TryGet(_view.TextBuffer);
            if (session == null || !session.IsConnected || language == null)
            {
                _pane.ShowNotice("The previewer is not running.");
                return;
            }
            var generation = _generation;
            var result = await session.HitTestAsync(x, y);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_disposed || generation != _generation) return;

            var hit = result.Hit;
            var map = _sentMap;
            var sentSnapshot = _sentSnapshot;
            if (hit == null || map == null || sentSnapshot == null)
            {
                _pane.ShowNotice(result.Error ?? "No element found.");
                return;
            }
            var offset = map.ToOriginalOffset(hit.Line, hit.Column);
            if (offset == null || offset.Value > sentSnapshot.Length)
            {
                _pane.ShowNotice($"{hit.TypeName}: its position is not in this document.");
                return;
            }
            // The document may have changed since it was sent: track the element into the current text.
            var snapshot = _view.TextBuffer.CurrentSnapshot;
            var start = sentSnapshot.CreateTrackingPoint(offset.Value, PointTrackingMode.Negative).GetPoint(snapshot);
            var placement = language.CurrentService.CreateElementPlacement(snapshot.GetText(), start.Position, typeFullName);
            if (placement.Action == null)
            {
                _pane.ShowNotice(placement.Message);
                return;
            }
            using (var edit = _view.TextBuffer.CreateEdit())
            {
                foreach (var change in placement.Action.Edits) edit.Replace(change.Offset, change.Length, change.Text);
                edit.Apply();
            }
            _pane.ShowNotice(placement.Message);
            var current = _view.TextBuffer.CurrentSnapshot;
            if (placement.NewElementOffset >= 0 && placement.NewElementOffset <= current.Length) MoveCaret(new SnapshotPoint(current, placement.NewElementOffset));
        }

        /// <summary>The name of the element as the XAML has it (what the caret's outline shows too); the control's type if it can't be told.</summary>
        private string ElementName(int tagStart, ElementHit hit) => SentDocument?.FindElementStartingAt(tagStart)?.Name ?? hit.TypeName;

        /// <summary>
        /// The element under the mouse is selected in the preview (Select: a click; Interact: Ctrl+Click): it gets the
        /// selection frame and its XAML is selected. The keyboard focus goes to the editor for Ctrl+Click only: in
        /// Select mode it stays in the preview (Esc deselects), like on a design surface.
        /// </summary>
        private async Task PickElementAsync(double x, double y)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var session = _session;
            if (session == null || !session.IsConnected)
            {
                _pane.ShowNotice("The previewer is not running.");
                return;
            }

            var generation = _generation;
            var result = await session.HitTestAsync(x, y);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_disposed || generation != _generation) return;

            var hit = result.Hit;
            var map = _sentMap;
            var sentSnapshot = _sentSnapshot;
            if (hit == null || map == null || sentSnapshot == null)
            {
                _pane.ShowNotice(result.Error ?? "No element found.");
                return;
            }
            var offset = map.ToOriginalOffset(hit.Line, hit.Column);
            if (offset == null || offset.Value > sentSnapshot.Length)
            {
                _pane.ShowNotice($"{hit.TypeName}: its position is not in this document.");
                return;
            }

            _pane.ShowElementNames = Options.ShowElementNames;
            _pane.HighlightElement(hit.X, hit.Y, hit.Width, hit.Height, ElementName(offset.Value, hit));
            // The document may have changed since it was sent: track the position into the current text.
            var point = sentSnapshot.CreateTrackingPoint(offset.Value, PointTrackingMode.Negative)
                .GetPoint(_view.TextBuffer.CurrentSnapshot);
            _selectedElement = point.Snapshot.CreateTrackingPoint(point.Position, PointTrackingMode.Negative);
            SelectElementInEditor(sentSnapshot, offset.Value, focus: _pane.ClickMode == PreviewClickMode.Interact);
        }

        /// <summary>Interact: a plain click in the preview (the app gets it too) selects the clicked element's XAML, the focus stays.</summary>
        private async Task SelectClickedElementAsync(double x, double y)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var session = _session;
            if (session == null || !session.IsConnected) return;
            var generation = _generation;
            var hit = (await session.HitTestAsync(x, y)).Hit;
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_disposed || generation != _generation || hit == null || _sentMap == null || _sentSnapshot == null) return;
            var offset = _sentMap.ToOriginalOffset(hit.Line, hit.Column);
            if (offset == null || offset.Value > _sentSnapshot.Length) return;
            SelectElementInEditor(_sentSnapshot, offset.Value, focus: false);
        }

        private XamlPane.LanguageService.XamlDocument? SentDocument =>
            _sentDocument ?? (_sentMap == null ? null : _sentDocument = XamlPane.LanguageService.XamlDocument.Parse(_sentMap.Original));

        /// <summary>
        /// Selects the whole element whose start tag is at <paramref name="tagStart"/> of the sent text (tracked into the
        /// current text), caret on its start tag. The root element only gets the caret: selecting everything helps no one.
        /// </summary>
        private void SelectElementInEditor(ITextSnapshot sentSnapshot, int tagStart, bool focus)
        {
            var current = _view.TextBuffer.CurrentSnapshot;
            var node = ReferenceEquals(sentSnapshot, _sentSnapshot) ? SentDocument?.FindElementStartingAt(tagStart) : null;
            var start = new SnapshotPoint(sentSnapshot, tagStart).TranslateTo(current, PointTrackingMode.Negative);
            if (node == null || node.Parent == null || node.End <= node.Start || node.End > sentSnapshot.Length)
            {
                _view.Selection.Clear();
                _view.Caret.MoveTo(start);
            }
            else
            {
                var span = new SnapshotSpan(sentSnapshot, node.Start, node.End - node.Start).TranslateTo(current, SpanTrackingMode.EdgeExclusive);
                _view.Caret.MoveTo(span.Start);
                _view.Selection.Select(span, isReversed: true);
                start = span.Start;
            }
            _view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(start, 0));
            if (focus) _view.VisualElement.Focus();
        }

        private void OnCaretMoved(object sender, CaretPositionChangedEventArgs e)
        {
            _revealSourceElement = true;
            _caretThrottle.Stop();
            _caretThrottle.Start();
        }

        /// <summary>Outlines in the preview the element the caret is in (or its nearest ancestor the preview shows).</summary>
        private async Task ShowSourceElementAsync(bool reveal)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_disposed) return;
            var session = _session;
            var map = _sentMap;
            var sent = _sentSnapshot;
            if (!Options.SyncPreviewWithSource || session == null || !session.IsConnected || map == null || sent == null)
            {
                _pane.ClearSourceElement();
                return;
            }
            if (!_sentLoaded) return; // the preview still shows older XAML: wait for it (OnXamlResult)
            var document = SentDocument;
            var caret = _view.Caret.Position.BufferPosition;
            if (document == null || caret.Snapshot.TextBuffer != sent.TextBuffer) return;
            var offset = caret.TranslateTo(sent, PointTrackingMode.Negative).Position;
            var chain = document.GetElementChain(offset);
            if (chain.Count > 32) chain.RemoveRange(32, chain.Count - 32);
            if (chain.Count == 0)
            {
                _pane.ClearSourceElement();
                return;
            }
            var candidates = chain.Select(n => map.ToSentElement(n.Start, n.Element.NameEnd)).ToList();
            var request = ++_sourceElementRequest;
            var generation = _generation;
            var result = await session.FindElementsAsync(candidates);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_disposed || generation != _generation || request != _sourceElementRequest) return;
            if (result.Index < 0 || result.Index >= chain.Count || result.Elements.Count == 0)
            {
                _pane.ClearSourceElement();
                return;
            }
            var label = chain[result.Index].Name + (result.Elements.Count > 1 ? $" ×{result.Elements.Count}" : "");
            var rects = result.Elements.Select(h => new System.Windows.Rect(h.X, h.Y, Math.Max(0, h.Width), Math.Max(0, h.Height))).ToList();
            _pane.ShowElementNames = Options.ShowElementNames;
            _pane.ShowSourceElement(rects, label, reveal);
        }

        private void MoveCaret(SnapshotPoint point)
        {
            _view.Selection.Clear();
            _view.Caret.MoveTo(point);
            _view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point, 0));
            _view.VisualElement.Focus();
        }

        private void GoTo(int line, int position)
        {
            var snapshot = _view.TextSnapshot;
            if (line < 1 || line > snapshot.LineCount) return;
            var textLine = snapshot.GetLineFromLineNumber(line - 1);
            var point = new SnapshotPoint(snapshot, textLine.Start.Position + Math.Max(0, Math.Min(position - 1, textLine.Length)));
            _view.Caret.MoveTo(point);
            _view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point, 0), EnsureSpanVisibleOptions.AlwaysCenter);
            _view.VisualElement.Focus();
        }

        private void OnUi(int generation, Action action)
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_disposed && generation == _generation) action();
            }));
        }

        private static string FirstLine(string? text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var trimmed = text!.Trim();
            var newline = trimmed.IndexOfAny(new[] { '\r', '\n' });
            return newline < 0 ? trimmed : trimmed.Substring(0, newline);
        }

        private static string Tail(string text, int max) => text.Length <= max ? text : "…" + text.Substring(text.Length - max);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _editThrottle.Stop();
            _caretThrottle.Stop();
            _variantsThrottle.Stop();
            _view.Caret.PositionChanged -= OnCaretMoved;
            _projectRetry.Stop();
            SolutionMonitor.ProjectsChanged -= OnProjectsChanged;
            _view.TextBuffer.Changed -= OnTextChanged;
            BuildMonitor.BuildStarted -= OnBuildStarted;
            BuildMonitor.BuildFinished -= OnBuildFinished;
            StopSession();
        }
    }
}
