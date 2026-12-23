using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace XamlPane.Language
{
    /// <summary>
    /// Sorting, filtering and selection of the completion list in XML-based editors. The default manager only
    /// "soft-selects" the first item until something is typed, and Enter then closes the list instead of accepting it
    /// (e.g. &lt;New Event Handler&gt; right after <c>Click=""</c>); this one always selects for real.
    /// </summary>
    [Export(typeof(IAsyncCompletionItemManagerProvider))]
    [Name("XamlPane completion item manager")]
    [ContentType("XML")]
    internal sealed class XamlCompletionItemManagerProvider : IAsyncCompletionItemManagerProvider
    {
        private readonly XamlCompletionItemManager _manager = new XamlCompletionItemManager();

        public IAsyncCompletionItemManager GetOrCreate(ITextView textView) => _manager;
    }

    internal sealed class XamlCompletionItemManager : IAsyncCompletionItemManager
    {
        public Task<ImmutableArray<CompletionItem>> SortCompletionListAsync(IAsyncCompletionSession session, AsyncCompletionSessionInitialDataSnapshot data, CancellationToken token)
        {
            var sorted = data.InitialList.OrderBy(i => i.SortText, StringComparer.OrdinalIgnoreCase).ToImmutableArray();
            return Task.FromResult(sorted);
        }

        public Task<FilteredCompletionModel> UpdateCompletionListAsync(IAsyncCompletionSession session, AsyncCompletionSessionDataSnapshot data, CancellationToken token)
        {
            var typed = session.ApplicableToSpan.GetText(data.Snapshot).Trim();
            var result = ImmutableArray.CreateBuilder<CompletionItemWithHighlight>();
            var selected = 0;
            var bestScore = int.MaxValue;

            foreach (var item in data.InitialSortedList)
            {
                var score = Match(item.FilterText, typed, out var matchStart);
                if (score == int.MaxValue) continue;
                if (score < bestScore)
                {
                    bestScore = score;
                    selected = result.Count;
                }
                result.Add(new CompletionItemWithHighlight(item, Highlight(item, typed, matchStart)));
            }

            XamlCommandFilter.Trace($"filter '{typed}': {result.Count} of {data.InitialSortedList.Length} items, selected {selected}");
            if (result.Count == 0)
            {
                // Nothing matches what was typed. An empty model alone leaves the session (and its last selection)
                // alive, so Tab would still insert an item the user can't even see: close it. Deleting the typo
                // opens it again (XamlCommandFilter.AfterDeletion).
                Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (session.IsDismissed) return;
                    session.Dismiss();
                    XamlCompletionState.Get(session.TextView).NoMatchSpan = session.ApplicableToSpan;
                }).FileAndForget("xamlpane/language/dismiss");
                return Task.FromResult(new FilteredCompletionModel(ImmutableArray<CompletionItemWithHighlight>.Empty, 0));
            }
            var unique = result.Count == 1 ? result[0].CompletionItem : null;
            return Task.FromResult(new FilteredCompletionModel(result.ToImmutable(), selected, ImmutableArray<CompletionFilterWithState>.Empty,
                UpdateSelectionHint.Selected, centerSelection: true, uniqueItem: unique));
        }

        /// <summary>
        /// How well <paramref name="typed"/> matches: lower is better, int.MaxValue = no match. Order: exact, prefix,
        /// case-insensitive prefix, capital letters ("tb" → TextBlock), substring.
        /// </summary>
        internal static int Match(string candidate, string typed, out int matchStart)
        {
            matchStart = 0;
            if (typed.Length == 0) return 5;
            if (string.Equals(candidate, typed, StringComparison.Ordinal)) return 0;
            if (string.Equals(candidate, typed, StringComparison.OrdinalIgnoreCase)) return 1;
            if (candidate.StartsWith(typed, StringComparison.Ordinal)) return 2;
            if (candidate.StartsWith(typed, StringComparison.OrdinalIgnoreCase)) return 3;

            matchStart = -1;
            var capitals = new string(candidate.Where(char.IsUpper).ToArray());
            if (capitals.Length > 1 && capitals.StartsWith(typed, StringComparison.OrdinalIgnoreCase)) return 4;

            var index = candidate.IndexOf(typed, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return int.MaxValue;
            matchStart = index;
            // A match at a word start ("Button" in "RadioButton", after '.' or ':') beats one in the middle of a word.
            var wordStart = char.IsUpper(candidate[index]) || !char.IsLetterOrDigit(candidate[index - 1]);
            return wordStart ? 6 : 7;
        }

        private static ImmutableArray<Span> Highlight(CompletionItem item, string typed, int matchStart)
        {
            if (typed.Length == 0 || matchStart < 0) return ImmutableArray<Span>.Empty;
            // FilterText can be DisplayText without leading punctuation: find where it starts in what is shown.
            var offset = item.DisplayText.IndexOf(item.FilterText, StringComparison.Ordinal);
            if (offset < 0 || offset + matchStart + typed.Length > item.DisplayText.Length) return ImmutableArray<Span>.Empty;
            return ImmutableArray.Create(new Span(offset + matchStart, typed.Length));
        }
    }
}
