using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace XamlPane.Previewer
{
    /// <summary>
    /// The XAML actually sent to the designer (the document plus injected text: theme style, design size, ...) and the
    /// way back from positions the designer reports (1-based line/column in the sent text) to offsets in the document.
    /// </summary>
    public sealed class XamlSourceMap
    {
        private readonly IReadOnlyList<(int Offset, string Text)> _inserts; // in original coordinates, sorted

        public XamlSourceMap(string original, int insertOffset, string inserted)
            : this(original, original, inserted.Length == 0 ? new (int, string)[0] : new[] { (insertOffset, inserted) })
        {
        }

        private XamlSourceMap(string original, string blanked, IReadOnlyList<(int Offset, string Text)> inserts)
        {
            Original = original;
            _inserts = inserts;
            var sb = new StringBuilder(blanked.Length + inserts.Sum(i => i.Text.Length));
            var last = 0;
            foreach (var (offset, text) in inserts)
            {
                sb.Append(blanked, last, offset - last).Append(text);
                last = offset;
            }
            sb.Append(blanked, last, blanked.Length - last);
            SentText = sb.ToString();
        }

        public static XamlSourceMap Identity(string original) => new XamlSourceMap(original, original, new (int, string)[0]);

        /// <summary>The document text before preprocessing.</summary>
        public string Original { get; }

        /// <summary>The text that is sent to the designer.</summary>
        public string SentText { get; }

        /// <summary>
        /// Returns the offset in the original text of the element start tag ('&lt;') reported at
        /// <paramref name="line"/>/<paramref name="column"/> of the sent text, or null if it is out of range or inside
        /// injected text. Line 0 stands for the root element.
        /// </summary>
        public int? ToOriginalOffset(int line, int column)
        {
            if (line == 0)
            {
                // The designer's "root element" marker (the root object itself carries no source info).
                ThemeInjection.TryFindRootStartTag(Original, out _, out var rootStart, out _);
                return rootStart >= 0 ? rootStart : (int?)null;
            }
            var sentOffset = OffsetOf(SentText, line, column);
            if (sentOffset == null) return null;
            var offset = sentOffset.Value;
            var shift = 0;
            foreach (var (insertOffset, text) in _inserts)
            {
                var sentStart = insertOffset + shift;
                if (offset < sentStart) break;
                if (offset < sentStart + text.Length) return null;
                shift += text.Length;
            }
            return FindTagStart(Original, offset - shift);
        }

        /// <summary>
        /// A compiler message without the position at its end ("... Line 35, position 8."): that is one in the sent text,
        /// other than the line shown to the user when something was injected before it.
        /// </summary>
        public static string WithoutPosition(string message) =>
            System.Text.RegularExpressions.Regex.Replace(message, @"\s*Line \d+, position \d+\.?\s*$", "");

        /// <summary>
        /// The way there: where the element start tag at <paramref name="tagStart"/> of the original text (name ending
        /// at <paramref name="nameEnd"/>) is in the sent text, as the designer reports positions. The root element is
        /// line 0 (the designer gives the root object no source info).
        /// </summary>
        public ElementSourcePosition ToSentElement(int tagStart, int nameEnd)
        {
            ThemeInjection.TryFindRootStartTag(Original, out _, out var rootStart, out _);
            if (tagStart == rootStart) return new ElementSourcePosition(0, 0, 0);
            var (line, column) = LineColumnOf(SentText, ToSentOffset(tagStart));
            var (endLine, endColumn) = LineColumnOf(SentText, ToSentOffset(Math.Max(tagStart, nameEnd)));
            return new ElementSourcePosition(line, column, endLine == line ? endColumn : int.MaxValue);
        }

        /// <summary>Offset in the original text → offset in the sent text (injected text before it shifts it).</summary>
        public int ToSentOffset(int offset)
        {
            var shift = 0;
            foreach (var (insertOffset, text) in _inserts)
            {
                if (insertOffset > offset) break;
                shift += text.Length;
            }
            return offset + shift;
        }

        /// <summary>0-based offset → 1-based line/column (XML line info, '\n' separated).</summary>
        public static (int Line, int Column) LineColumnOf(string text, int offset)
        {
            offset = Math.Max(0, Math.Min(offset, text.Length));
            var line = 1;
            var lineStart = 0;
            for (var i = 0; i < offset; i++)
            {
                if (text[i] != '\n') continue;
                line++;
                lineStart = i + 1;
            }
            return (line, offset - lineStart + 1);
        }

        /// <summary>1-based line/column (XML line info, '\n' separated) → 0-based offset.</summary>
        public static int? OffsetOf(string text, int line, int column)
        {
            if (line < 1 || column < 1) return null;
            var offset = 0;
            for (var l = 1; l < line; l++)
            {
                var newline = text.IndexOf('\n', offset);
                if (newline < 0) return null;
                offset = newline + 1;
            }
            var lineEnd = text.IndexOf('\n', offset);
            if (lineEnd < 0) lineEnd = text.Length;
            return Math.Min(offset + column - 1, lineEnd);
        }

        /// <summary>
        /// XML line info points at the element name (or at the '&lt;', depending on the parser); step back to the '&lt;'.
        /// </summary>
        internal static int FindTagStart(string text, int offset)
        {
            offset = Math.Max(0, Math.Min(offset, text.Length));
            for (var i = Math.Min(offset, text.Length - 1); i >= 0 && i >= offset - 256; i--)
            {
                var c = text[i];
                if (c == '<') return i;
                if (i < offset && !(char.IsLetterOrDigit(c) || c == ':' || c == '.' || c == '_' || c == '-')) break;
            }
            return offset;
        }

        /// <summary>Collects edits on the original text. Offsets are always in original coordinates.</summary>
        public sealed class Builder
        {
            private readonly string _original;
            private readonly char[] _blanked;
            private readonly List<(int Offset, string Text)> _inserts = new List<(int, string)>();

            public Builder(string original)
            {
                _original = original;
                _blanked = original.ToCharArray();
            }

            public string Original => _original;

            public Builder Insert(int offset, string text)
            {
                if (offset < 0 || offset > _original.Length) throw new ArgumentOutOfRangeException(nameof(offset));
                if (text.Length > 0) _inserts.Add((offset, text));
                return this;
            }

            /// <summary>Replaces a range with spaces (keeping line breaks), so no position moves.</summary>
            public Builder Blank(int start, int length)
            {
                for (var i = start; i < start + length && i < _blanked.Length; i++)
                {
                    if (_blanked[i] != '\n' && _blanked[i] != '\r') _blanked[i] = ' ';
                }
                return this;
            }

            public XamlSourceMap Build()
            {
                // Stable sort: inserts at the same offset keep the order they were added in.
                var inserts = _inserts.Select((x, i) => (x, i)).OrderBy(p => p.x.Offset).ThenBy(p => p.i).Select(p => p.x).ToList();
                return new XamlSourceMap(_original, new string(_blanked), inserts);
            }
        }
    }
}
