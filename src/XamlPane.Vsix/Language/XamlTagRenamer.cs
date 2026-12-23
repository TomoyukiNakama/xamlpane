using System;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Operations;
using XamlPane.LanguageService;
using XamlPane.Services;

namespace XamlPane.Language
{
    /// <summary>
    /// Renames the closing tag of an element as its opening tag's name is typed, and the other way round (#9). The
    /// rename is an edit of its own right after the typed one; Visual Studio merges it into the typing's undo unit.
    /// </summary>
    internal sealed class XamlTagRenamer
    {
        private readonly ITextBuffer _buffer;
        private readonly ITextUndoHistory? _history;
        private ITextSnapshot? _pendingSnapshot;
        private TagRenameEdit? _pending;
        private bool _applying;

        private XamlTagRenamer(ITextBuffer buffer, ITextUndoHistoryRegistry? undo)
        {
            _buffer = buffer;
            if (undo != null && undo.TryGetHistory(buffer, out var history)) _history = history;
            buffer.Changed += OnChanged;
            buffer.PostChanged += OnPostChanged;
        }

        /// <summary>Once per document buffer, however many views show it.</summary>
        public static void Attach(ITextBuffer buffer, ITextUndoHistoryRegistry? undo) =>
            buffer.Properties.GetOrCreateSingletonProperty(typeof(XamlTagRenamer), () => new XamlTagRenamer(buffer, undo));

        private void OnChanged(object sender, TextContentChangedEventArgs e)
        {
            _pending = null;
            try
            {
                // Not our own edit, not undo / redo (their edits replay the rename themselves), one short change.
                if (_applying || !XamlPanePackage.Options.RenameMatchingTag || e.Changes.Count != 1) return;
                if (_history != null && _history.State != TextUndoHistoryState.Idle) return;
                var change = e.Changes[0];
                if (change.OldLength > 256 || change.NewLength > 256) return;
                var edit = TagRename.GetEdit(e.Before.GetText(), change.OldPosition, change.OldLength, e.After.GetText());
                if (edit == null) return;
                _pending = edit;
                _pendingSnapshot = e.After;
            }
            catch (Exception ex)
            {
                OutputLog.Write("Renaming the matching tag failed: " + ex);
            }
        }

        /// <summary>The buffer can't be edited while it raises Changed: apply the rename once every listener has seen the change.</summary>
        private void OnPostChanged(object sender, EventArgs e)
        {
            var edit = _pending;
            _pending = null;
            if (edit == null || !ReferenceEquals(_buffer.CurrentSnapshot, _pendingSnapshot)) return;
            _applying = true;
            try
            {
                using (var textEdit = _buffer.CreateEdit())
                {
                    textEdit.Replace(edit.Start, edit.Length, edit.NewName);
                    textEdit.Apply();
                }
            }
            catch (Exception ex)
            {
                OutputLog.Write("Renaming the matching tag failed: " + ex);
            }
            finally
            {
                _applying = false;
            }
        }
    }
}
