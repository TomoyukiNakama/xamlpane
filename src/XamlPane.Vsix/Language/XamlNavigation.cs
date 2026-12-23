using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Threading;
using XamlPane.LanguageService;
using XamlPane.Services;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Utilities;

namespace XamlPane.Language
{
    /// <summary>Opening documents and moving the caret.</summary>
    internal static class Navigation
    {
        private static IVsEditorAdaptersFactoryService? Adapters =>
            (Package.GetGlobalService(typeof(SComponentModel)) as IComponentModel)?.GetService<IVsEditorAdaptersFactoryService>();

        /// <summary>The text buffer of a document that is open in an editor; null when it isn't open.</summary>
        public static ITextBuffer? FindOpenBuffer(string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!VsShellUtilities.IsDocumentOpen(ServiceProvider.GlobalProvider, path, Guid.Empty, out _, out _, out var frame) || frame == null)
                return null;
            var view = VsShellUtilities.GetTextView(frame);
            return view == null ? null : Adapters?.GetWpfTextView(view)?.TextBuffer;
        }

        public static IWpfTextView? OpenDocument(string path, bool activate)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            VsShellUtilities.OpenDocument(ServiceProvider.GlobalProvider, path, Guid.Empty, out _, out _, out var frame, out IVsTextView view);
            if (activate) frame?.Show();
            return view == null ? null : Adapters?.GetWpfTextView(view);
        }

        /// <summary>Opens <paramref name="path"/> and puts the caret at the 0-based <paramref name="offset"/>.</summary>
        public static bool GoTo(string path, int offset)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var view = OpenDocument(path, activate: true);
            if (view == null) return false;
            MoveCaret(view, offset);
            return true;
        }

        public static void MoveCaret(ITextView view, int offset)
        {
            var snapshot = view.TextSnapshot;
            var point = new SnapshotPoint(snapshot, Math.Max(0, Math.Min(offset, snapshot.Length)));
            view.Selection.Clear();
            view.Caret.MoveTo(point);
            view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point, 0), EnsureSpanVisibleOptions.AlwaysCenter);
            (view as IWpfTextView)?.VisualElement.Focus();
        }

        public static void SetStatus(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Package.GetGlobalService(typeof(SVsStatusbar)) is IVsStatusbar status)
            {
                status.IsFrozen(out var frozen);
                if (frozen == 0) status.SetText(text);
            }
        }
    }

    /// <summary>Hooks F12 (Go To Definition) and completion commands in Avalonia XAML editors.</summary>
    internal static class XamlCommandFilterInstaller
    {
        /// <summary>
        /// Adds the command filter to the view once. Called when the editor margins are created: by then the view is
        /// fully initialized (the document is known), which isn't the case in IVsTextViewCreationListener.
        /// </summary>
        public static void EnsureAttached(IWpfTextView view)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (view.Properties.ContainsProperty(typeof(XamlCommandFilter))) return;
            var language = XamlDocumentLanguage.TryGet(view.TextDataModel.DocumentBuffer);
            if (language == null) return;
            if (!(Package.GetGlobalService(typeof(SComponentModel)) is IComponentModel components)) return;
            var adapter = components.GetService<IVsEditorAdaptersFactoryService>().GetViewAdapter(view);
            if (adapter == null) return;
            var broker = components.GetService<Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.IAsyncCompletionBroker>();
            XamlDiagnosticsService.Get(view.TextDataModel.DocumentBuffer, language).Attach(view);
            XamlActiveView.Track(view, language);
            XamlTagRenamer.Attach(view.TextDataModel.DocumentBuffer, components.GetService<Microsoft.VisualStudio.Text.Operations.ITextUndoHistoryRegistry>());
            var filter = new XamlCommandFilter(view, language, broker) { QuickInfo = components.GetService<IAsyncQuickInfoBroker>() };
            view.Properties[typeof(XamlCommandFilter)] = filter;
            var hr = adapter.AddCommandFilter(filter, out var next);
            if (hr == VSConstants.S_OK) filter.Next = next;
            OutputLog.Write(LogVerbosity.Debug, $"{Path.GetFileName(language.FilePath)}: command filter added (hr=0x{hr:X8}, completion supported: {broker.IsCompletionSupported(view.TextBuffer.ContentType)})");

            // The XML editor adds its own filter after ours, i.e. in front of it. It must not see an Enter that accepted
            // a completion item (it would "smart indent" the line as if a line break had been typed), so move ours to
            // the front once the editor is set up.
            void MoveToFront()
            {
                if (view.IsClosed) return;
                if (adapter.RemoveCommandFilter(filter) != VSConstants.S_OK) return;
                if (adapter.AddCommandFilter(filter, out var after) == VSConstants.S_OK) filter.Next = after;
            }
            view.VisualElement.Dispatcher.BeginInvoke(new Action(MoveToFront), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            EventHandler? onFocus = null;
            onFocus = (_, __) =>
            {
                view.GotAggregateFocus -= onFocus;
                MoveToFront();
            };
            view.GotAggregateFocus += onFocus;
        }
    }

    internal sealed class XamlCommandFilter : IOleCommandTarget
    {
        private readonly IWpfTextView _view;
        private readonly XamlDocumentLanguage _language;

        private readonly Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.IAsyncCompletionBroker _completion;

        public XamlCommandFilter(IWpfTextView view, XamlDocumentLanguage language,
            Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.IAsyncCompletionBroker completion)
        {
            _view = view;
            _language = language;
            _completion = completion;
        }

        /// <summary>For Edit.QuickInfo (Ctrl+K, Ctrl+I), which the XML editor would otherwise answer.</summary>
        public IAsyncQuickInfoBroker? QuickInfo { get; set; }

        private static bool IsQuickInfoCommand(Guid group, uint id) =>
            group == VSConstants.VSStd2K && id == (uint)VSConstants.VSStd2KCmdID.QUICKINFO;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private bool TryShowQuickInfo()
        {
            var broker = QuickInfo;
            if (broker == null) return false;
            var point = _view.Caret.Position.BufferPosition;
            if (_language.CurrentService.GetQuickInfo(point.Snapshot.GetText(), point.Position) == null) return false;
            var tracking = point.Snapshot.CreateTrackingPoint(point.Position, PointTrackingMode.Negative);
            _ = broker.TriggerQuickInfoAsync(_view, tracking, QuickInfoSessionOptions.None, CancellationToken.None);
            return true;
        }

        private static bool IsCompletionCommand(Guid group, uint id) =>
            group == VSConstants.VSStd2K
            && (id == (uint)VSConstants.VSStd2KCmdID.COMPLETEWORD || id == (uint)VSConstants.VSStd2KCmdID.SHOWMEMBERLIST || id == (uint)VSConstants.VSStd2KCmdID.AUTOCOMPLETE);

        /// <summary>Opens our completion list at the caret. The XML editor would otherwise answer Ctrl+Space itself.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void TriggerCompletion(char typed)
        {
            if (_completion.IsCompletionActive(_view)) return;
            var point = _view.Caret.Position.BufferPosition;
            var trigger = typed == '\0'
                ? new Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data.CompletionTrigger(
                    Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data.CompletionTriggerReason.Invoke, point.Snapshot)
                : new Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data.CompletionTrigger(
                    Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data.CompletionTriggerReason.Insertion, point.Snapshot, typed);
            var session = _completion.TriggerCompletion(_view, trigger, point, CancellationToken.None);
            Trace($"completion trigger '{(typed == '\0' ? "invoke" : typed.ToString())}' at {point.Position}: {(session == null ? "no session" : "session")}");
            session?.OpenOrUpdate(trigger, point, CancellationToken.None);
        }

        /// <summary>The character of a TYPECHAR command (a VT_UI2 variant, but be liberal in what we accept).</summary>
        private static char ReadTypedChar(IntPtr variant)
        {
            try
            {
                switch (System.Runtime.InteropServices.Marshal.GetObjectForNativeVariant(variant))
                {
                    case ushort u: return (char)u;
                    case short s: return (char)s;
                    case char c: return c;
                    case int i: return (char)i;
                    case uint ui: return (char)ui;
                    case string text when text.Length == 1: return text[0];
                    default: return '\0';
                }
            }
            catch (Exception)
            {
                return '\0';
            }
        }

        public IOleCommandTarget? Next { get; set; }

        /// <summary>
        /// F12, F7 (View Code) and Shift+F7 (View Designer). Visual Studio would otherwise answer the last two for the
        /// project item: View Code does nothing for an .axaml, View Designer opens it again in another editor.
        /// </summary>
        private uint _lastCommand;
        private DateTime _lastCommandUtc;

        /// <summary>
        /// Visual Studio 2026 executes Go To Definition twice for one F12 (about 70 ms apart): run it once. A second
        /// View Designer would toggle the view straight back.
        /// </summary>
        private bool IsRepeat(uint id)
        {
            var now = DateTime.UtcNow;
            var repeat = id == _lastCommand && (now - _lastCommandUtc).TotalMilliseconds < 300;
            _lastCommand = id;
            _lastCommandUtc = now;
            return repeat;
        }

        private static bool IsOwnStd97Command(uint id) =>
            id == (uint)VSConstants.VSStd97CmdID.GotoDefn || id == (uint)VSConstants.VSStd97CmdID.ViewCode || id == (uint)VSConstants.VSStd97CmdID.ViewForm;

        public int QueryStatus(ref Guid pguidCmdGroup, uint cCmds, OLECMD[] prgCmds, IntPtr pCmdText)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (pguidCmdGroup == VSConstants.GUID_VSStandardCommandSet97 && cCmds == 1 && IsOwnStd97Command(prgCmds[0].cmdID))
            {
                prgCmds[0].cmdf = (uint)(OLECMDF.OLECMDF_SUPPORTED | OLECMDF.OLECMDF_ENABLED);
                return VSConstants.S_OK;
            }
            if (cCmds == 1 && (IsCompletionCommand(pguidCmdGroup, prgCmds[0].cmdID) || IsQuickInfoCommand(pguidCmdGroup, prgCmds[0].cmdID)))
            {
                prgCmds[0].cmdf = (uint)(OLECMDF.OLECMDF_SUPPORTED | OLECMDF.OLECMDF_ENABLED);
                return VSConstants.S_OK;
            }
            return Next != null ? Next.QueryStatus(ref pguidCmdGroup, cCmds, prgCmds, pCmdText) : -2147221248; // OLECMDERR_E_NOTSUPPORTED
        }

        public int Exec(ref Guid pguidCmdGroup, uint nCmdID, uint nCmdexecopt, IntPtr pvaIn, IntPtr pvaOut)
        {
            // Everything of ours runs in separate methods inside try/catch: an exception escaping from here (even one
            // thrown while JIT-compiling a helper) would make the editor drop the keystroke.
            var typed = (char)0;
            var deleted = false;
            try
            {
                if (TraceCommands) TraceCommand(pguidCmdGroup, nCmdID);
                if (pguidCmdGroup == VSConstants.GUID_VSStandardCommandSet97 && IsOwnStd97Command(nCmdID) && IsRepeat(nCmdID))
                    return VSConstants.S_OK;
                if (pguidCmdGroup == VSConstants.GUID_VSStandardCommandSet97 && nCmdID == (uint)VSConstants.VSStd97CmdID.GotoDefn)
                {
                    GoToDefinition();
                    return VSConstants.S_OK;
                }
                if (pguidCmdGroup == VSConstants.GUID_VSStandardCommandSet97 && nCmdID == (uint)VSConstants.VSStd97CmdID.ViewCode)
                {
                    ViewCode();
                    return VSConstants.S_OK;
                }
                if (pguidCmdGroup == VSConstants.GUID_VSStandardCommandSet97 && nCmdID == (uint)VSConstants.VSStd97CmdID.ViewForm)
                {
                    ViewDesigner();
                    return VSConstants.S_OK;
                }
                if (IsCompletionCommand(pguidCmdGroup, nCmdID))
                {
                    TriggerCompletion((char)0);
                    return VSConstants.S_OK;
                }
                if (IsQuickInfoCommand(pguidCmdGroup, nCmdID) && TryShowQuickInfo()) return VSConstants.S_OK;
                if (pguidCmdGroup == VSConstants.VSStd2K && nCmdID == (uint)VSConstants.VSStd2KCmdID.RETURN && TryCommitCompletion())
                    return VSConstants.S_OK;
                if (pguidCmdGroup == VSConstants.VSStd2K && nCmdID == (uint)VSConstants.VSStd2KCmdID.TYPECHAR && pvaIn != IntPtr.Zero)
                {
                    typed = ReadTypedChar(pvaIn);
                    if ((typed == '"' || typed == '\'') && TryTypeOverQuote(typed)) return VSConstants.S_OK;
                }
                deleted = pguidCmdGroup == VSConstants.VSStd2K
                          && (nCmdID == (uint)VSConstants.VSStd2KCmdID.BACKSPACE || nCmdID == (uint)VSConstants.VSStd2KCmdID.DELETE);
            }
            catch (Exception ex)
            {
                OutputLog.Write("XAML command handling failed: " + ex);
            }

            var hr = Next != null ? Next.Exec(ref pguidCmdGroup, nCmdID, nCmdexecopt, pvaIn, pvaOut) : -2147221248; // OLECMDERR_E_NOTSUPPORTED

            // The XML editor doesn't let typed characters start the editor's own completion: open the list ourselves
            // after a trigger character.
            if (typed != (char)0 && hr == VSConstants.S_OK)
            {
                try
                {
                    AfterTypedChar(typed);
                }
                catch (Exception ex)
                {
                    OutputLog.Write("XAML completion trigger failed: " + ex);
                }
            }
            if (deleted && hr == VSConstants.S_OK)
            {
                try
                {
                    AfterDeletion();
                }
                catch (Exception ex)
                {
                    OutputLog.Write("XAML completion after a deletion failed: " + ex);
                }
            }
            return hr;
        }

        /// <summary>
        /// A list that closed because nothing matched the typed text opens again while the typo is being deleted, as
        /// long as the caret stays in that token (#9). Deleting further, out of the token, leaves it closed.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void AfterDeletion()
        {
            var state = XamlCompletionState.Get(_view);
            var span = state.NoMatchSpan;
            if (span == null || _completion.IsCompletionActive(_view)) return;
            var caret = _view.Caret.Position.BufferPosition;
            var current = span.GetSpan(caret.Snapshot);
            Trace($"deleted: caret={caret.Position} no-match token={current}");
            if (caret.Position < current.Start.Position || caret.Position > current.End.Position)
            {
                state.NoMatchSpan = null;
                return;
            }
            TriggerCompletion((char)0);
        }

        /// <summary>Diagnostics: set XAMLPANE_TRACE_COMMANDS=1 to log every editor command and the completion state.</summary>
        private static readonly bool TraceCommands = Environment.GetEnvironmentVariable("XAMLPANE_TRACE_COMMANDS") == "1";

        internal static void Trace(string message)
        {
            if (TraceCommands) OutputLog.Write(LogVerbosity.Debug, message);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void TraceCommand(Guid group, uint id)
        {
            var name = group == VSConstants.VSStd2K ? ((VSConstants.VSStd2KCmdID)id).ToString()
                : group == VSConstants.GUID_VSStandardCommandSet97 ? ((VSConstants.VSStd97CmdID)id).ToString() : group + ":" + id;
            OutputLog.Write(LogVerbosity.Debug, $"cmd {name} active={_completion.IsCompletionActive(_view)}");
        }

        /// <summary>
        /// Enter while our list is open accepts the selected item. The XML editor handles Enter itself (smart indent)
        /// and never lets the completion session see it.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private bool TryCommitCompletion()
        {
            var session = _completion.GetSession(_view);
            if (session != null && !session.IsDismissed)
            {
                var computed = session.GetComputedItems(CancellationToken.None);
                Trace($"Enter: selected='{computed.SelectedItem?.DisplayText}' soft={computed.UsesSoftSelection} suggestion={computed.SuggestionItemSelected} items={System.Linq.Enumerable.Count(computed.Items)} span='{session.ApplicableToSpan.GetText(_view.TextSnapshot)}'");
                if (computed.SelectedItem == null) return false;
                if (computed.UsesSoftSelection && !computed.SuggestionItemSelected)
                {
                    // Until something is typed Visual Studio only "soft-selects" the first item and refuses to commit
                    // it with Enter. In XAML the first item is what Enter should insert (<New Event Handler>, True, ...).
                    return _view.Properties.TryGetProperty(typeof(XamlCompletionCommitManager), out XamlCompletionCommitManager soft)
                           && soft.CommitSelected(session, computed.SelectedItem);
                }
            }
            if (session == null || session.IsDismissed)
            {
                // Visual Studio already closed the list for this Enter (nothing was typed yet): accept what it showed.
                return _view.Properties.TryGetProperty(typeof(XamlCompletionCommitManager), out XamlCompletionCommitManager manager)
                       && manager.TryCommitDismissed();
            }
            var behavior = session.Commit((char)10, CancellationToken.None);
            Trace("completion committed with Enter: " + behavior);
            return true;
        }

        /// <summary>Key of the tracking point just inside quotes that completion inserted (<c>Name="|"</c>).</summary>
        public const string AutoQuoteKey = "XamlPane.AutoQuote";

        /// <summary>
        /// Keeps quotes balanced when the user types what was already inserted for them: the opening quote right
        /// after an attribute completion, and the closing quote at the end of a value.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private bool TryTypeOverQuote(char quote)
        {
            if (!_view.Selection.IsEmpty) return false;
            var caret = _view.Caret.Position.BufferPosition;
            var snapshot = caret.Snapshot;
            if (caret.Position >= snapshot.Length || snapshot[caret.Position] != quote) return false;

            if (_view.Properties.TryGetProperty(AutoQuoteKey, out ITrackingPoint auto))
            {
                _view.Properties.RemoveProperty(AutoQuoteKey);
                // Still inside the untouched pair: the typed quote is the opening one we already inserted.
                if (auto.GetPosition(snapshot) == caret.Position && caret.Position > 0 && snapshot[caret.Position - 1] == quote) return true;
            }

            var context = XamlScanner.GetContext(snapshot.GetText(), caret.Position);
            if (context.Kind != XamlContextKind.AttributeValue || context.Attribute == null || context.Attribute.ValueEnd != caret.Position) return false;
            _view.Caret.MoveTo(new SnapshotPoint(snapshot, caret.Position + 1));
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void AfterTypedChar(char typed)
        {
            Trace($"typed '{typed}' active={_completion.IsCompletionActive(_view)}");

            // A list that is open belongs to the token it was opened for. Typing ':' after a type in a selector, '.'
            // in a binding path, '{' in a value... starts a different token: close the list (it would otherwise
            // replace everything typed since) and open the one for the new position.
            var session = _completion.GetSession(_view);
            if (session != null && !session.IsDismissed && _language.IsLoaded)
            {
                var point = _view.Caret.Position.BufferPosition;
                var result = _language.CurrentService.GetCompletions(point.Snapshot.GetText(), point.Position);
                var start = session.ApplicableToSpan.GetStartPoint(point.Snapshot).Position;
                if (result != null && result.ReplaceStart == start) return;
                session.Dismiss();
            }
            if (char.IsLetter(typed) || XamlLanguageService.IsTriggerCharacter(typed)) TriggerCompletion(typed);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void GoToDefinition()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var point = _view.Caret.Position.BufferPosition;
            var text = point.Snapshot.GetText();
            var target = _language.CurrentService.GetDefinition(text, point.Position);
            if (target == null)
            {
                Navigation.SetStatus("XamlPane: no definition found here.");
                return;
            }
            if (target.Kind == DefinitionKind.Document)
            {
                Navigation.MoveCaret(_view, target.DocumentOffset);
                return;
            }

            var location = DefinitionResolver.Resolve(_language, target);
            if (location != null)
            {
                Navigation.GoTo(location.FilePath, location.Offset);
                return;
            }

            // No source in the solution (Avalonia itself, a package): let the C# language service show the type the way
            // F12 in C# does (metadata or decompiled source).
            var name = target.TypeName + (target.MemberName == null ? "" : "." + target.MemberName);
            Navigation.SetStatus($"XamlPane: looking up {name}...");
            var path = _language.FilePath;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                var found = false;
                try
                {
                    found = await MetadataNavigation.TryGoToAsync(path, target);
                }
                catch (Exception ex)
                {
                    OutputLog.Write("Go to definition through the C# language service failed: " + ex);
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Navigation.SetStatus(found ? "" : $"XamlPane: no definition found for {name}" +
                                                  (string.IsNullOrEmpty(target.AssemblyName) ? "." : $" (assembly {target.AssemblyName})."));
            }).FileAndForget("XamlPane/GoToDefinition");
        }

        /// <summary>View Code (F7): opens the code-behind (X.axaml.cs).</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void ViewCode()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var codeBehind = FindCodeBehind(_language.FilePath);
            if (codeBehind == null)
            {
                Navigation.SetStatus($"XamlPane: {Path.GetFileName(_language.FilePath)} has no code-behind file.");
                return;
            }
            Navigation.OpenDocument(codeBehind, activate: true);
        }

        internal static string? FindCodeBehind(string xamlPath)
        {
            foreach (var extension in new[] { ".cs", ".vb", ".fs" })
            {
                if (File.Exists(xamlPath + extension)) return xamlPath + extension;
            }
            return null;
        }

        /// <summary>View Designer (Shift+F7): the designer is this editor's preview, toggle its Design view.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void ViewDesigner()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var preview = XamlPane.Editor.PreviewHost.TryGet(_view);
            if (preview == null)
            {
                Navigation.SetStatus("XamlPane: the preview is turned off for this document.");
                return;
            }
            preview.ToggleDesignView();
        }
    }

    internal static class DefinitionResolver
    {
        public static SourceLocation? Resolve(XamlDocumentLanguage language, DefinitionTarget target)
        {
            if (target.TypeName == null) return null;
            // Framework types have no source in the solution: don't scan for them.
            if (target.AssemblyName != null && target.AssemblyName.StartsWith("Avalonia", StringComparison.Ordinal)) return null;
            try
            {
                return SourceLocator.Find(language.SourceDirectories, target.TypeName, target.Kind == DefinitionKind.Member ? target.MemberName : null);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                OutputLog.Write(LogVerbosity.Debug, "Source lookup failed: " + ex.Message);
                return null;
            }
        }
    }

    // ---------------------------------------------------------------------- Peek Definition (Alt+F12)

    [Export(typeof(IPeekableItemSourceProvider))]
    [Name("XamlPane peek")]
    [ContentType("text")]
    [SupportsStandaloneFiles(true)]
    internal sealed class XamlPeekableItemSourceProvider : IPeekableItemSourceProvider
    {
        [Import]
        internal IPeekResultFactory PeekResultFactory { get; set; } = null!;

        public IPeekableItemSource? TryCreatePeekableItemSource(ITextBuffer textBuffer)
        {
            var language = XamlDocumentLanguage.TryGet(textBuffer);
            return language == null ? null : new XamlPeekableItemSource(textBuffer, language, PeekResultFactory);
        }
    }

    internal sealed class XamlPeekableItemSource : IPeekableItemSource
    {
        private readonly ITextBuffer _buffer;
        private readonly XamlDocumentLanguage _language;
        private readonly IPeekResultFactory _factory;

        public XamlPeekableItemSource(ITextBuffer buffer, XamlDocumentLanguage language, IPeekResultFactory factory)
        {
            _buffer = buffer;
            _language = language;
            _factory = factory;
        }

        public void AugmentPeekSession(IPeekSession session, IList<IPeekableItem> peekableItems)
        {
            if (!string.Equals(session.RelationshipName, PredefinedPeekRelationships.Definitions.Name, StringComparison.OrdinalIgnoreCase)) return;
            var snapshot = _buffer.CurrentSnapshot;
            var point = session.GetTriggerPoint(snapshot);
            if (point == null) return;
            var target = _language.CurrentService.GetDefinition(snapshot.GetText(), point.Value.Position);
            if (target == null) return;

            SourceLocation? location;
            if (target.Kind == DefinitionKind.Document)
            {
                var line = snapshot.GetLineFromPosition(Math.Min(target.DocumentOffset, snapshot.Length));
                location = new SourceLocation { FilePath = _language.FilePath, Offset = target.DocumentOffset, Line = line.LineNumber + 1, Column = target.DocumentOffset - line.Start.Position + 1 };
            }
            else
            {
                location = DefinitionResolver.Resolve(_language, target);
            }
            if (location == null) return;
            peekableItems.Add(new XamlPeekableItem(target.MemberName ?? target.TypeName ?? Path.GetFileName(location.FilePath), location, _factory));
        }

        public void Dispose()
        {
        }
    }

    internal sealed class XamlPeekableItem : IPeekableItem, IPeekResultSource
    {
        private readonly SourceLocation _location;
        private readonly IPeekResultFactory _factory;

        public XamlPeekableItem(string name, SourceLocation location, IPeekResultFactory factory)
        {
            DisplayName = name;
            _location = location;
            _factory = factory;
        }

        public string DisplayName { get; }

        public IEnumerable<IPeekRelationship> Relationships => new[] { PredefinedPeekRelationships.Definitions };

        public IPeekResultSource GetOrCreateResultSource(string relationshipName) => this;

        public void FindResults(string relationshipName, IPeekResultCollection resultCollection, CancellationToken cancellationToken, IFindPeekResultsCallback callback)
        {
            var file = Path.GetFileName(_location.FilePath);
            var display = new PeekResultDisplayInfo(file, _location.FilePath, file, _location.FilePath);
            var line = _location.Line - 1;
            var column = _location.Column - 1;
            resultCollection.Add(_factory.Create(display, _location.FilePath, line, column, line, column + DisplayName.Length, line, column, false));
            callback.ReportProgress(1);
        }
    }
}
