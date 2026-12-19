using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using XamlPane.LanguageService;
using XamlPane.Previewer;
using XamlPane.Services;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using Task = System.Threading.Tasks.Task;

namespace XamlPane.Language
{
    /// <summary>
    /// Keeps the diagnostics of one XAML buffer up to date (recomputed a moment after each edit, off the UI thread)
    /// and mirrors them into the Error List.
    /// </summary>
    internal sealed class XamlDiagnosticsService
    {
        private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(600);
        private static ErrorListProvider? _errorList;

        private readonly ITextBuffer _buffer;
        private readonly XamlDocumentLanguage _language;
        private readonly DispatcherTimer _timer;
        private readonly List<ErrorTask> _tasks = new List<ErrorTask>();
        private int _views;
        private int _generation;

        private XamlDiagnosticsService(ITextBuffer buffer, XamlDocumentLanguage language)
        {
            _buffer = buffer;
            _language = language;
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Delay };
            _timer.Tick += (_, __) =>
            {
                _timer.Stop();
                Refresh();
            };
            _buffer.Changed += (_, __) => Schedule();
            BuildMonitor.BuildFinished += (_, __) => Schedule(); // new types may have appeared
        }

        public static XamlDiagnosticsService Get(ITextBuffer buffer, XamlDocumentLanguage language) =>
            buffer.Properties.GetOrCreateSingletonProperty(typeof(XamlDiagnosticsService), () => new XamlDiagnosticsService(buffer, language));

        public static XamlDiagnosticsService? TryGet(ITextBuffer buffer)
        {
            var language = XamlDocumentLanguage.TryGet(buffer);
            return language == null ? null : Get(buffer, language);
        }

        /// <summary>The snapshot <see cref="Diagnostics"/> were computed for.</summary>
        public ITextSnapshot? Snapshot { get; private set; }

        public IReadOnlyList<XamlDiagnostic> Diagnostics { get; private set; } = Array.Empty<XamlDiagnostic>();

        public event EventHandler? Updated;

        /// <summary>Starts analysing while <paramref name="view"/> is open; the Error List entries go away with the last view.</summary>
        public void Attach(ITextView view)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _views++;
            view.Closed += (_, __) =>
            {
                if (--_views > 0) return;
                _generation++;
                _timer.Stop();
                SetTasks(Array.Empty<XamlDiagnostic>(), null);
            };
            Schedule();
        }

        private void Schedule()
        {
            if (!_timer.Dispatcher.CheckAccess())
            {
                _timer.Dispatcher.BeginInvoke(new Action(Schedule));
                return;
            }
            _timer.Stop();
            if (_views > 0) _timer.Start();
        }

        private void Refresh()
        {
            var generation = ++_generation;
            var snapshot = _buffer.CurrentSnapshot;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                IReadOnlyList<XamlDiagnostic> diagnostics = Array.Empty<XamlDiagnostic>();
                if (XamlPanePackage.Options.ShowDiagnostics)
                {
                    var service = await _language.GetServiceAsync(CancellationToken.None);
                    await TaskScheduler.Default;
                    diagnostics = service.GetDiagnostics(snapshot.GetText());
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (generation != _generation) return; // edited again meanwhile
                _analyzed = diagnostics;
                Publish(snapshot);
            }).FileAndForget("xamlpane/language/diagnostics");
        }

        private IReadOnlyList<XamlDiagnostic> _analyzed = Array.Empty<XamlDiagnostic>();
        private ITextSnapshot? _layoutSnapshot;
        private IReadOnlyList<LayoutFinding> _layout = Array.Empty<LayoutFinding>();

        /// <summary>What the layout checks of the Variants view found in the text of <paramref name="snapshot"/>; replaces the previous findings.</summary>
        public void SetLayoutFindings(ITextSnapshot? snapshot, IReadOnlyList<LayoutFinding> findings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (findings.Count == 0 && _layout.Count == 0) return;
            _layoutSnapshot = snapshot;
            _layout = findings;
            // The analysis of the text is for the last snapshot it ran on; before that there is only the layout.
            var target = Snapshot ?? snapshot;
            if (target != null && _views > 0) Publish(target);
        }

        private void Publish(ITextSnapshot snapshot)
        {
            var all = _analyzed.ToList();
            if (_layoutSnapshot != null && XamlPanePackage.Options.ShowDiagnostics)
            {
                var document = _layout.Count == 0 ? null : XamlDocument.Parse(_layoutSnapshot.GetText());
                foreach (var finding in _layout)
                {
                    // Underlined: the element's name.
                    var node = document?.FindElementStartingAt(finding.Offset);
                    if (node == null || node.Element.NameEnd <= finding.Offset + 1) continue;
                    var span = new SnapshotSpan(_layoutSnapshot, finding.Offset + 1, node.Element.NameEnd - finding.Offset - 1);
                    var moved = span.TranslateTo(snapshot, SpanTrackingMode.EdgeExclusive);
                    if (moved.IsEmpty) continue;
                    all.Add(new XamlDiagnostic
                    {
                        Start = moved.Start, Length = moved.Length, Code = finding.Code, Message = finding.Message,
                        Severity = finding.IsWarning ? DiagnosticSeverity.Warning : DiagnosticSeverity.Information,
                    });
                }
            }
            Snapshot = snapshot;
            Diagnostics = all;
            SetTasks(all, snapshot);
            Updated?.Invoke(this, EventArgs.Empty);
        }

        private void SetTasks(IReadOnlyList<XamlDiagnostic> diagnostics, ITextSnapshot? snapshot)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_tasks.Count == 0 && diagnostics.Count == 0) return;
            var list = _errorList ??= new ErrorListProvider(ServiceProvider.GlobalProvider) { ProviderName = "XamlPane", ProviderGuid = new Guid("5b1f5a0e-7c0d-4f2b-9a61-2f3f4f5a6b7c") };
            list.SuspendRefresh();
            try
            {
                foreach (var task in _tasks) list.Tasks.Remove(task);
                _tasks.Clear();
                if (snapshot == null) return;
                foreach (var diagnostic in diagnostics)
                {
                    if (diagnostic.Start > snapshot.Length) continue;
                    var line = snapshot.GetLineFromPosition(diagnostic.Start);
                    var offset = diagnostic.Start;
                    var task = new ErrorTask
                    {
                        Category = TaskCategory.CodeSense,
                        ErrorCategory = diagnostic.Severity == DiagnosticSeverity.Error ? TaskErrorCategory.Error
                            : diagnostic.Severity == DiagnosticSeverity.Warning ? TaskErrorCategory.Warning : TaskErrorCategory.Message,
                        Text = diagnostic.Code + ": " + diagnostic.Message,
                        Document = _language.FilePath,
                        Line = line.LineNumber,
                        Column = diagnostic.Start - line.Start.Position,
                    };
                    task.Navigate += (_, __) =>
                    {
                        ThreadHelper.ThrowIfNotOnUIThread();
                        // The document may have changed since: follow the position.
                        var current = _buffer.CurrentSnapshot;
                        var point = new SnapshotPoint(snapshot, offset).TranslateTo(current, PointTrackingMode.Negative);
                        Navigation.GoTo(_language.FilePath, point.Position);
                    };
                    _tasks.Add(task);
                    list.Tasks.Add(task);
                }
            }
            finally
            {
                list.ResumeRefresh();
            }
        }
    }

    // ---------------------------------------------------------------------- squiggles

    [Export(typeof(ITaggerProvider))]
    [ContentType("XML")]
    [TagType(typeof(IErrorTag))]
    internal sealed class XamlErrorTaggerProvider : ITaggerProvider
    {
        public ITagger<T>? CreateTagger<T>(ITextBuffer buffer) where T : ITag
        {
            var service = XamlDiagnosticsService.TryGet(buffer);
            if (service == null) return null;
            return buffer.Properties.GetOrCreateSingletonProperty(typeof(XamlErrorTagger), () => new XamlErrorTagger(buffer, service)) as ITagger<T>;
        }
    }

    internal sealed class XamlErrorTagger : ITagger<IErrorTag>
    {
        private readonly XamlDiagnosticsService _service;

        public XamlErrorTagger(ITextBuffer buffer, XamlDiagnosticsService service)
        {
            _service = service;
            _service.Updated += (_, __) =>
            {
                var snapshot = buffer.CurrentSnapshot;
                TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snapshot, 0, snapshot.Length)));
            };
        }

        public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

        public IEnumerable<ITagSpan<IErrorTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            var computedFor = _service.Snapshot;
            if (spans.Count == 0 || computedFor == null) yield break;
            var snapshot = spans[0].Snapshot;
            foreach (var diagnostic in _service.Diagnostics)
            {
                if (diagnostic.Start + diagnostic.Length > computedFor.Length) continue;
                var span = new SnapshotSpan(computedFor, diagnostic.Start, diagnostic.Length).TranslateTo(snapshot, SpanTrackingMode.EdgeExclusive);
                if (span.IsEmpty || !spans.IntersectsWith(span)) continue;
                var type = diagnostic.Severity == DiagnosticSeverity.Error ? PredefinedErrorTypeNames.SyntaxError
                    : diagnostic.Severity == DiagnosticSeverity.Warning ? PredefinedErrorTypeNames.Warning : PredefinedErrorTypeNames.HintedSuggestion;
                yield return new TagSpan<IErrorTag>(span, new ErrorTag(type, diagnostic.Code + ": " + diagnostic.Message));
            }
        }
    }

    // ---------------------------------------------------------------------- light bulb

    [Export(typeof(ISuggestedActionsSourceProvider))]
    [Name("XamlPane suggested actions")]
    [ContentType("XML")]
    internal sealed class XamlSuggestedActionsSourceProvider : ISuggestedActionsSourceProvider
    {
        public ISuggestedActionsSource? CreateSuggestedActionsSource(ITextView textView, ITextBuffer textBuffer)
        {
            var language = XamlDocumentLanguage.TryGet(textBuffer);
            return language == null ? null : new XamlSuggestedActionsSource(textBuffer, language);
        }
    }

    internal sealed class XamlSuggestedActionsSource : ISuggestedActionsSource
    {
        private readonly ITextBuffer _buffer;
        private readonly XamlDocumentLanguage _language;

        public XamlSuggestedActionsSource(ITextBuffer buffer, XamlDocumentLanguage language)
        {
            _buffer = buffer;
            _language = language;
            var diagnostics = XamlDiagnosticsService.Get(buffer, language);
            diagnostics.Updated += (_, __) => SuggestedActionsChanged?.Invoke(this, EventArgs.Empty);
        }

        public event EventHandler<EventArgs>? SuggestedActionsChanged;

        private List<CodeAction> Compute(SnapshotSpan range)
        {
            if (!_language.IsLoaded || !XamlPanePackage.Options.ShowDiagnostics) return new List<CodeAction>();
            return _language.CurrentService.GetCodeActions(range.Snapshot.GetText(), range.Start.Position, range.Length);
        }

        public Task<bool> HasSuggestedActionsAsync(ISuggestedActionCategorySet requestedActionCategories, SnapshotSpan range, CancellationToken cancellationToken) =>
            Task.Run(() => Compute(range).Count > 0, cancellationToken);

        public IEnumerable<SuggestedActionSet> GetSuggestedActions(ISuggestedActionCategorySet requestedActionCategories, SnapshotSpan range, CancellationToken cancellationToken)
        {
            var actions = Compute(range);
            var fixes = actions.Where(a => !a.IsRefactoring).Select(a => (ISuggestedAction)new XamlSuggestedAction(_buffer, range.Snapshot, a)).ToList();
            var refactorings = actions.Where(a => a.IsRefactoring).Select(a => (ISuggestedAction)new XamlSuggestedAction(_buffer, range.Snapshot, a)).ToList();
            if (fixes.Count > 0)
                yield return new SuggestedActionSet(PredefinedSuggestedActionCategoryNames.CodeFix, fixes, null, SuggestedActionSetPriority.High, range.Span);
            if (refactorings.Count > 0)
                yield return new SuggestedActionSet(PredefinedSuggestedActionCategoryNames.Refactoring, refactorings, null, SuggestedActionSetPriority.Low, range.Span);
        }

        public bool TryGetTelemetryId(out Guid telemetryId)
        {
            telemetryId = Guid.Empty;
            return false;
        }

        public void Dispose()
        {
        }
    }

    internal sealed class XamlSuggestedAction : ISuggestedAction
    {
        private readonly ITextBuffer _buffer;
        private readonly ITextSnapshot _snapshot;
        private readonly CodeAction _action;

        public XamlSuggestedAction(ITextBuffer buffer, ITextSnapshot snapshot, CodeAction action)
        {
            _buffer = buffer;
            _snapshot = snapshot;
            _action = action;
        }

        public string DisplayText => _action.Title;
        public bool HasActionSets => false;
        public bool HasPreview => false;
        public string? IconAutomationText => null;
        public ImageMoniker IconMoniker => default;
        public string? InputGestureText => null;

        public Task<IEnumerable<SuggestedActionSet>> GetActionSetsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Enumerable.Empty<SuggestedActionSet>());

        public Task<object?> GetPreviewAsync(CancellationToken cancellationToken) => Task.FromResult<object?>(null);

        public void Invoke(CancellationToken cancellationToken)
        {
            // Offsets belong to the snapshot the action was computed for; the buffer may have moved on since.
            var current = _buffer.CurrentSnapshot;
            using var edit = _buffer.CreateEdit();
            foreach (var change in _action.Edits)
            {
                if (change.Offset + change.Length > _snapshot.Length) return;
                var span = new SnapshotSpan(_snapshot, change.Offset, change.Length).TranslateTo(current, SpanTrackingMode.EdgeExclusive);
                edit.Replace(span, change.Text);
            }
            edit.Apply();
        }

        public bool TryGetTelemetryId(out Guid telemetryId)
        {
            telemetryId = Guid.Empty;
            return false;
        }

        public void Dispose()
        {
        }
    }
}
