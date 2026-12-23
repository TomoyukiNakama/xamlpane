using System;
using System.Collections.Generic;

namespace XamlPane.LanguageService
{
    /// <summary>The name of the other tag of an element, to replace after its first tag was renamed.</summary>
    public sealed class TagRenameEdit
    {
        /// <summary>Start of the other tag's name in the edited text.</summary>
        public int Start { get; set; }
        public int Length { get; set; }
        public string NewName { get; set; } = "";
    }

    /// <summary>
    /// Renaming an element's opening tag renames its closing tag, and the other way round (#9): <c>&lt;TextBlock&gt;…&lt;/TextBlock&gt;</c>
    /// becomes <c>&lt;Button&gt;…&lt;/Button&gt;</c> as the name is typed.
    /// </summary>
    public static class TagRename
    {
        private struct NameSpan
        {
            public int Start;
            public string Name;
            public int End => Start + Name.Length;
        }

        /// <summary>
        /// The edit that keeps the other tag of an element in step with a single text change: <paramref name="before"/>
        /// is the text before it, the change replaced <paramref name="oldLength"/> characters at <paramref name="start"/>,
        /// giving <paramref name="after"/>. Null when the change isn't inside a tag name, the tags didn't match before it,
        /// or the new name isn't a name (a space typed after it, say).
        /// </summary>
        public static TagRenameEdit? GetEdit(string before, int start, int oldLength, string after)
        {
            if (start < 0 || oldLength < 0 || start + oldLength > before.Length) return null;
            var delta = after.Length - before.Length;
            var end = start + oldLength;
            foreach (var (open, close) in FindPairs(before))
            {
                NameSpan edited, other;
                if (open.Start <= start && end <= open.End) { edited = open; other = close; }
                else if (close.Start <= start && end <= close.End) { edited = close; other = open; }
                else continue;

                var newLength = edited.Name.Length + delta;
                if (newLength < 0 || edited.Start + newLength > after.Length) return null;
                var newName = after.Substring(edited.Start, newLength);
                if (newName == edited.Name || newName == other.Name) return null;
                foreach (var c in newName)
                {
                    if (!IsNameChar(c)) return null;
                }
                return new TagRenameEdit
                {
                    Start = other.Start > edited.Start ? other.Start + delta : other.Start,
                    Length = other.Name.Length,
                    NewName = newName,
                };
            }
            return null;
        }

        private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == ':';

        /// <summary>The name spans of matching opening and closing tags. An empty name counts (the name was deleted to be retyped).</summary>
        private static IEnumerable<(NameSpan Open, NameSpan Close)> FindPairs(string text)
        {
            var open = new List<NameSpan>();
            var i = 0;
            while (i < text.Length)
            {
                var lt = text.IndexOf('<', i);
                if (lt < 0) yield break;
                if (Starts(text, lt, "<!--")) { i = Skip(text, lt + 4, "-->"); continue; }
                if (Starts(text, lt, "<![CDATA[")) { i = Skip(text, lt + 9, "]]>"); continue; }
                if (Starts(text, lt, "<?")) { i = Skip(text, lt + 2, "?>"); continue; }
                if (Starts(text, lt, "<!")) { i = Skip(text, lt + 2, ">"); continue; }

                var closing = lt + 1 < text.Length && text[lt + 1] == '/';
                var nameStart = lt + (closing ? 2 : 1);
                var nameEnd = nameStart;
                while (nameEnd < text.Length && IsNameChar(text[nameEnd])) nameEnd++;
                var name = new NameSpan { Start = nameStart, Name = text.Substring(nameStart, nameEnd - nameStart) };

                // To the end of the tag, over quoted attribute values.
                var j = nameEnd;
                var selfClosing = false;
                while (j < text.Length && text[j] != '>')
                {
                    if (text[j] == '"' || text[j] == '\'')
                    {
                        var quote = text.IndexOf(text[j], j + 1);
                        if (quote < 0) yield break;
                        j = quote + 1;
                        continue;
                    }
                    if (text[j] == '<') break; // an unfinished tag: the next one starts here
                    j++;
                }
                if (j < text.Length && text[j] == '>') selfClosing = !closing && j > nameEnd && text[j - 1] == '/';
                i = j < text.Length && text[j] == '>' ? j + 1 : Math.Max(j, lt + 1);

                if (closing)
                {
                    // Unclosed elements inside are skipped; a closing tag nothing opened is ignored.
                    var match = open.FindLastIndex(o => o.Name == name.Name);
                    if (match < 0) continue;
                    var opening = open[match];
                    open.RemoveRange(match, open.Count - match);
                    yield return (opening, name);
                }
                else if (!selfClosing)
                {
                    open.Add(name);
                }
            }
        }

        private static bool Starts(string text, int index, string value) =>
            string.CompareOrdinal(text, index, value, 0, value.Length) == 0;

        private static int Skip(string text, int from, string terminator)
        {
            var end = text.IndexOf(terminator, from, StringComparison.Ordinal);
            return end < 0 ? text.Length : end + terminator.Length;
        }
    }
}
