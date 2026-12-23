using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XamlPane.LanguageService;
using XamlPane.Services;
using Microsoft.VisualStudio.Core.Imaging;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using CompletionItem = Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data.CompletionItem;
using XamlItem = XamlPane.LanguageService.CompletionItem;

namespace XamlPane.Language
{
    [Export(typeof(IAsyncCompletionSourceProvider))]
    [Name("XamlPane completion")]
    [ContentType("text")]
    internal sealed class XamlCompletionSourceProvider : IAsyncCompletionSourceProvider
    {
        public IAsyncCompletionSource? GetOrCreate(ITextView textView)
        {
            var language = XamlDocumentLanguage.TryGet(textView.TextDataModel.DocumentBuffer);
            if (language == null) return null;
            return textView.Properties.GetOrCreateSingletonProperty(typeof(XamlCompletionSource), () => new XamlCompletionSource(language));
        }
    }

    internal sealed class XamlCompletionSource : IAsyncCompletionSource
    {
        /// <summary>Key of our item in <see cref="CompletionItem.Properties"/>.</summary>
        public const string ItemKey = "XamlPane.Item";

        /// <summary>Key of the snapshot the item's edit offsets refer to.</summary>
        public const string SnapshotKey = "XamlPane.Snapshot";

        private readonly XamlDocumentLanguage _language;

        public XamlCompletionSource(XamlDocumentLanguage language) => _language = language;

        public CompletionStartData InitializeCompletion(CompletionTrigger trigger, SnapshotPoint triggerLocation, CancellationToken token)
        {
            switch (trigger.Reason)
            {
                case CompletionTriggerReason.Invoke:
                case CompletionTriggerReason.InvokeAndCommitIfUnique:
                    break;
                case CompletionTriggerReason.Insertion:
                    if (!char.IsLetter(trigger.Character) && !XamlLanguageService.IsTriggerCharacter(trigger.Character))
                        return CompletionStartData.DoesNotParticipateInCompletion;
                    break;
                default:
                    return CompletionStartData.DoesNotParticipateInCompletion;
            }

            var snapshot = triggerLocation.Snapshot;
            var text = snapshot.GetText();
            if (_language.IsLoaded)
            {
                var result = _language.CurrentService.GetCompletions(text, triggerLocation.Position);
                XamlCommandFilter.Trace($"completion init ({trigger.Reason} '{trigger.Character}') at {triggerLocation.Position}: {(result == null ? "none" : result.Items.Count + " items")}");
                if (result == null) return CompletionStartData.DoesNotParticipateInCompletion;
                return new CompletionStartData(CompletionParticipation.ProvidesItems, new SnapshotSpan(snapshot, result.ReplaceStart, result.ReplaceLength));
            }

            // Metadata is still loading: claim the identifier around the caret, the items follow asynchronously.
            if (XamlScanner.GetContext(text, triggerLocation.Position).Kind <= XamlContextKind.Text)
                return CompletionStartData.DoesNotParticipateInCompletion;
            var start = triggerLocation.Position;
            while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_')) start--;
            var end = triggerLocation.Position;
            while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
            return new CompletionStartData(CompletionParticipation.ProvidesItems, new SnapshotSpan(snapshot, start, end - start));
        }

        public async Task<CompletionContext> GetCompletionContextAsync(IAsyncCompletionSession session, CompletionTrigger trigger,
            SnapshotPoint triggerLocation, SnapshotSpan applicableToSpan, CancellationToken token)
        {
            XamlCompletionState.Get(session.TextView).Track(session);
            var service = await _language.GetServiceAsync(token).ConfigureAwait(false);
            var snapshot = triggerLocation.Snapshot;
            var result = service.GetCompletions(snapshot.GetText(), triggerLocation.Position);
            if (result == null) return CompletionContext.Empty;

            var builder = ImmutableArray.CreateBuilder<CompletionItem>(result.Items.Count);
            foreach (var item in result.Items)
            {
                var sort = (item.Priority <= 0 ? "0" : item.Priority >= 7 ? "9" : "5") + item.DisplayText;
                var completion = new CompletionItem(
                    item.DisplayText, this, GetIcon(item.Kind), ImmutableArray<CompletionFilter>.Empty,
                    suffix: item.Detail ?? "", insertText: item.InsertText, sortText: sort,
                    filterText: item.DisplayText.TrimStart('<', '{', ':'), attributeIcons: ImmutableArray<ImageElement>.Empty);
                completion.Properties[ItemKey] = item;
                completion.Properties[SnapshotKey] = snapshot;
                builder.Add(completion);
            }
            // Regular (not "soft") selection, so that Enter accepts the item even before anything was typed.
            return new CompletionContext(builder.ToImmutable(), null, InitialSelectionHint.RegularSelection);
        }

        public Task<object> GetDescriptionAsync(IAsyncCompletionSession session, CompletionItem item, CancellationToken token)
        {
            if (!item.Properties.TryGetProperty(ItemKey, out XamlItem xamlItem)) return Task.FromResult<object>(item.DisplayText);
            return Task.Run<object>(() =>
            {
                var summary = _language.Documentation?.GetSummary(xamlItem.DocumentationId);
                return XamlQuickInfoSource.CreateContent(xamlItem.Description ?? xamlItem.DisplayText, summary,
                    xamlItem.AdditionalEdits.Count > 0 ? new[] { xamlItem.Detail ?? "" } : Array.Empty<string>());
            }, token);
        }

        private static ImageElement GetIcon(CompletionKind kind)
        {
            ImageMoniker moniker;
            switch (kind)
            {
                case CompletionKind.Class: moniker = KnownMonikers.ClassPublic; break;
                case CompletionKind.Property: moniker = KnownMonikers.PropertyPublic; break;
                case CompletionKind.AttachedProperty: moniker = KnownMonikers.PropertyShortcut; break;
                case CompletionKind.Event: moniker = KnownMonikers.EventPublic; break;
                case CompletionKind.EnumValue: moniker = KnownMonikers.EnumerationItemPublic; break;
                case CompletionKind.Namespace: moniker = KnownMonikers.Namespace; break;
                case CompletionKind.MarkupExtension: moniker = KnownMonikers.ExtensionMethod; break;
                case CompletionKind.Resource: moniker = KnownMonikers.Key; break;
                case CompletionKind.Method: moniker = KnownMonikers.MethodPrivate; break;
                case CompletionKind.Color: moniker = KnownMonikers.ColorPalette; break;
                case CompletionKind.Name: moniker = KnownMonikers.Field; break;
                case CompletionKind.Snippet: moniker = KnownMonikers.Snippet; break;
                default: moniker = KnownMonikers.IntellisenseKeyword; break;
            }
            return new ImageElement(new ImageId(moniker.Guid, moniker.Id));
        }
    }

    /// <summary>What the completion list of a view last showed; see <see cref="XamlCompletionCommitManager.TryCommitDismissed"/>.</summary>
    internal sealed class XamlCompletionState
    {
        public CompletionItem? Selected;
        public ITrackingSpan? Span;
        public DateTime DismissedUtc;
        public bool Committed;

        /// <summary>
        /// The token of a list that closed because nothing matched what was typed (see
        /// <see cref="XamlCompletionItemManager"/>): deleting characters inside it opens the list again (#9).
        /// </summary>
        public ITrackingSpan? NoMatchSpan;
        private IAsyncCompletionSession? _tracked;

        public static XamlCompletionState Get(ITextView view) =>
            view.Properties.GetOrCreateSingletonProperty(typeof(XamlCompletionState), () => new XamlCompletionState());

        public void Track(IAsyncCompletionSession session)
        {
            if (ReferenceEquals(_tracked, session)) return;
            _tracked = session;
            NoMatchSpan = null;
            Selected = null;
            Committed = false;
            Span = session.ApplicableToSpan;
            session.ItemsUpdated += (_, e) =>
            {
                if (ReferenceEquals(_tracked, session)) Selected = e.Items.SuggestionItemSelected ? null : e.Items.SelectedItem;
            };
            session.ItemCommitted += (_, __) =>
            {
                if (ReferenceEquals(_tracked, session)) Committed = true;
            };
            session.Dismissed += (_, __) =>
            {
                if (ReferenceEquals(_tracked, session)) DismissedUtc = DateTime.UtcNow;
            };
        }
    }

    [Export(typeof(IAsyncCompletionCommitManagerProvider))]
    [Name("XamlPane completion commit")]
    [ContentType("text")]
    internal sealed class XamlCompletionCommitManagerProvider : IAsyncCompletionCommitManagerProvider
    {
        [Import]
        internal IAsyncCompletionBroker Broker { get; set; } = null!;

        public IAsyncCompletionCommitManager? GetOrCreate(ITextView textView)
        {
            var language = XamlDocumentLanguage.TryGet(textView.TextDataModel.DocumentBuffer);
            if (language == null) return null;
            return textView.Properties.GetOrCreateSingletonProperty(typeof(XamlCompletionCommitManager),
                () => new XamlCompletionCommitManager(textView, language, Broker));
        }
    }

    /// <summary>
    /// Applies our items: the main replacement plus additional edits (xmlns), caret placement inside <c>=""</c>,
    /// re-triggering for the value, and creating event handlers in the code-behind.
    /// </summary>
    internal sealed class XamlCompletionCommitManager : IAsyncCompletionCommitManager
    {
        private static readonly char[] CommitCharacters = { ' ', '>', '/', '=', '.' };

        private readonly ITextView _view;
        private readonly XamlDocumentLanguage _language;
        private readonly IAsyncCompletionBroker _broker;

        public XamlCompletionCommitManager(ITextView view, XamlDocumentLanguage language, IAsyncCompletionBroker broker)
        {
            _view = view;
            _language = language;
            _broker = broker;
        }

        public IEnumerable<char> PotentialCommitCharacters => CommitCharacters;

        public bool ShouldCommitCompletion(IAsyncCompletionSession session, SnapshotPoint location, char typedChar, CancellationToken token) => true;

        public CommitResult TryCommit(IAsyncCompletionSession session, ITextBuffer buffer, CompletionItem item, char typedChar, CancellationToken token)
        {
            if (!item.Properties.TryGetProperty(XamlCompletionSource.ItemKey, out XamlItem xamlItem)) return CommitResult.Unhandled;
            XamlCommandFilter.Trace($"commit '{item.DisplayText}' typed=U+{(int)typedChar:X4} caret={_view.Caret.Position.BufferPosition.Position} span={session.ApplicableToSpan.GetSpan(buffer.CurrentSnapshot)}");

            // Which characters accept the item depends on what it is: '=' after an attribute, '.' after a type or a
            // path segment, space or '>' after an element name. Anything else just keeps typing.
            if (typedChar != '\0' && typedChar != '\t' && typedChar != '\n' && !AcceptsCommitCharacter(xamlItem, typedChar))
                return new CommitResult(isHandled: true, CommitBehavior.CancelCommit);

            var applicable = session.ApplicableToSpan.GetSpan(buffer.CurrentSnapshot);
            var typedText = applicable.GetText().Trim();
            if (typedText.Length > 0 && XamlCompletionItemManager.Match(item.FilterText, typedText, out _) == int.MaxValue)
            {
                // The list no longer shows this item (nothing matches what was typed): don't insert it.
                session.Dismiss();
                return new CommitResult(isHandled: true, CommitBehavior.CancelCommit);
            }
            if (!IsSaneReplacement(applicable))
            {
                // The buffer was rewritten under the open list (reload, format document, ...): the tracked span no
                // longer means "the word being completed". Replacing it could wipe out the document.
                session.Dismiss();
                return new CommitResult(isHandled: true, CommitBehavior.CancelCommit);
            }
            XamlCompletionState.Get(_view).Committed = true;
            var swallowed = Apply(buffer, applicable, item, xamlItem, typedChar);
            return new CommitResult(isHandled: true, swallowed ? CommitBehavior.SuppressFurtherTypeCharCommandHandlers : CommitBehavior.None);
        }

        /// <summary>
        /// Accepts the item the list had selected when Visual Studio closed it on Enter without committing (it does
        /// that while nothing has been typed yet, e.g. right after <c>Click=""</c>). Called for the Enter that follows.
        /// </summary>
        public bool TryCommitDismissed()
        {
            var state = XamlCompletionState.Get(_view);
            var item = state.Selected;
            var tracked = state.Span;
            if (item == null || tracked == null || state.Committed || DateTime.UtcNow - state.DismissedUtc > TimeSpan.FromMilliseconds(250)) return false;
            if (!item.Properties.TryGetProperty(XamlCompletionSource.ItemKey, out XamlItem xamlItem)) return false;
            var buffer = _view.TextBuffer;
            var span = tracked.GetSpan(buffer.CurrentSnapshot);
            var caret = _view.Caret.Position.BufferPosition.Position;
            if (caret < span.Start || caret > span.End || !IsSaneReplacement(span)) return false;
            state.Selected = null;
            XamlCommandFilter.Trace($"commit '{item.DisplayText}' on Enter after the list was dismissed");
            Apply(buffer, span, item, xamlItem, '\n');
            return true;
        }

        /// <summary>Accepts <paramref name="item"/> of an open list without going through the session (see the caller).</summary>
        public bool CommitSelected(IAsyncCompletionSession session, CompletionItem item)
        {
            if (!item.Properties.TryGetProperty(XamlCompletionSource.ItemKey, out XamlItem xamlItem)) return false;
            var buffer = _view.TextBuffer;
            var span = session.ApplicableToSpan.GetSpan(buffer.CurrentSnapshot);
            if (!IsSaneReplacement(span)) return false;
            XamlCompletionState.Get(_view).Committed = true;
            session.Dismiss();
            XamlCommandFilter.Trace($"commit '{item.DisplayText}' on Enter (soft selection)");
            Apply(buffer, span, item, xamlItem, '\n');
            return true;
        }

        /// <summary>A completion replaces a name or an attribute value: never markup, never more than a few lines.</summary>
        private static bool IsSaneReplacement(SnapshotSpan span)
        {
            if (span.Length > 2000) return false;
            var text = span.GetText();
            return text.IndexOf('<') < 0 && text.IndexOf('>') < 0;
        }

        /// <summary>Performs the edit; returns true when the typed character is part of what was inserted.</summary>
        private bool Apply(ITextBuffer buffer, SnapshotSpan span, CompletionItem item, XamlItem xamlItem, char typedChar)
        {
            var snapshot = buffer.CurrentSnapshot;
            item.Properties.TryGetProperty(XamlCompletionSource.SnapshotKey, out ITextSnapshot itemSnapshot);

            var insertText = xamlItem.InsertText;
            var swallow = false;
            if (typedChar == '=' && insertText.IndexOf('=') >= 0) swallow = true; // Name="" / Mode= already contain it
            if (typedChar == '.' && insertText.EndsWith(".", StringComparison.Ordinal)) swallow = true;
            if (typedChar == '>' && insertText.EndsWith(">", StringComparison.Ordinal)) swallow = true;

            var start = snapshot.CreateTrackingPoint(span.Start, PointTrackingMode.Negative);
            using (var edit = buffer.CreateEdit())
            {
                edit.Replace(span, insertText);
                foreach (var additional in xamlItem.AdditionalEdits)
                {
                    if (itemSnapshot == null || additional.Offset > itemSnapshot.Length) continue;
                    var at = new SnapshotPoint(itemSnapshot, additional.Offset).TranslateTo(snapshot, PointTrackingMode.Negative);
                    edit.Replace(at.Position, additional.Length, additional.Text);
                }
                edit.Apply();
            }

            var current = buffer.CurrentSnapshot;
            var caret = start.GetPosition(current) + insertText.Length - xamlItem.CaretBackOffset;
            _view.Caret.MoveTo(new SnapshotPoint(current, Math.Min(caret, current.Length)));
            if (insertText.EndsWith("=\"\"", StringComparison.Ordinal) && xamlItem.CaretBackOffset == 1)
            {
                // The quotes were typed for the user: a quote typed next goes over the opening one (see XamlCommandFilter).
                _view.Properties[XamlCommandFilter.AutoQuoteKey] = current.CreateTrackingPoint(Math.Min(caret, current.Length), PointTrackingMode.Negative);
            }

            if (typedChar == '\n') KeepCaret();
            if (xamlItem.NewHandler != null) CodeBehind.AddHandler(_language.FilePath, xamlItem.NewHandler);
            if (xamlItem.Retrigger && (typedChar == '\0' || typedChar == '\t' || typedChar == '\n' || swallow)) Retrigger();
            return swallow;
        }

        /// <summary>
        /// After a commit with Enter the XML editor re-indents the line and leaves the caret at the indentation:
        /// put it back where the commit left it.
        /// </summary>
        private void KeepCaret()
        {
            var wanted = _view.TextSnapshot.CreateTrackingPoint(_view.Caret.Position.BufferPosition.Position, PointTrackingMode.Positive);
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                await Task.Yield();
                if (_view.IsClosed) return;
                var point = wanted.GetPoint(_view.TextSnapshot);
                if (_view.Caret.Position.BufferPosition != point) _view.Caret.MoveTo(point);
            }).FileAndForget("xamlpane/language/caret");
        }

        private static bool AcceptsCommitCharacter(XamlItem item, char c)
        {
            switch (c)
            {
                case '=':
                    return item.InsertText.IndexOf('=') >= 0;
                case '.':
                    return item.Kind == CompletionKind.Class || item.Kind == CompletionKind.Property || item.Kind == CompletionKind.Name;
                case ' ':
                case '>':
                case '/':
                    return item.Kind == CompletionKind.Class && item.CaretBackOffset == 0 && !item.InsertText.EndsWith(".", StringComparison.Ordinal);
                default:
                    return false;
            }
        }

        /// <summary>Opens the list again once the commit has gone through (e.g. for the value after <c>Name=""</c>).</summary>
        private void Retrigger()
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                await Task.Yield();
                if (_view.IsClosed) return;
                var point = _view.Caret.Position.BufferPosition;
                var trigger = new CompletionTrigger(CompletionTriggerReason.Invoke, point.Snapshot);
                _broker.TriggerCompletion(_view, trigger, point, CancellationToken.None)?.OpenOrUpdate(trigger, point, CancellationToken.None);
            }).FileAndForget("xamlpane/language/retrigger");
        }
    }

    /// <summary>Edits the code-behind file of a XAML document.</summary>
    internal static class CodeBehind
    {
        private static bool HasUtf8Bom(string path)
        {
            using var stream = File.OpenRead(path);
            return stream.ReadByte() == 0xEF && stream.ReadByte() == 0xBB && stream.ReadByte() == 0xBF;
        }

        /// <summary>Adds the handler method to "X.axaml.cs".</summary>
        public static void AddHandler(string xamlPath, NewEventHandler handler)
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var path = xamlPath + ".cs";
                if (!File.Exists(path))
                {
                    OutputLog.Write($"{Path.GetFileName(xamlPath)}: {Path.GetFileName(path)} not found; add {handler.MethodName} to {handler.ClassName} yourself.");
                    return;
                }
                try
                {
                    // Edit the open document if there is one (keeps undo and unsaved changes), the file otherwise.
                    var buffer = Navigation.FindOpenBuffer(path);
                    var source = buffer != null ? buffer.CurrentSnapshot.GetText() : File.ReadAllText(path);
                    if (System.Text.RegularExpressions.Regex.IsMatch(source, @"\b" + System.Text.RegularExpressions.Regex.Escape(handler.MethodName) + @"\s*\("))
                    {
                        // Already there (e.g. added a moment ago and not built yet): the attribute just refers to it.
                        return;
                    }
                    var edit = CodeBehindEditor.CreateHandler(source, handler, out _);
                    if (edit == null)
                    {
                        OutputLog.Write($"{Path.GetFileName(path)}: class {handler.ClassName} not found; add {handler.MethodName} yourself.");
                        return;
                    }
                    if (buffer != null)
                    {
                        buffer.Insert(edit.Offset, edit.Text);
                    }
                    else
                    {
                        var hasBom = HasUtf8Bom(path);
                        File.WriteAllText(path, source.Insert(edit.Offset, edit.Text), new System.Text.UTF8Encoding(hasBom));
                    }
                    OutputLog.Write($"{Path.GetFileName(path)}: added {handler.MethodName} (F12 on the handler name goes there).");
                }
                catch (Exception ex)
                {
                    OutputLog.Write($"{Path.GetFileName(path)}: adding {handler.MethodName} failed: {ex.Message}");
                }
            }).FileAndForget("xamlpane/language/handler");
        }
    }
}
