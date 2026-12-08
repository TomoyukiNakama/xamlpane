using System;
using System.Collections.Generic;

namespace XamlPane.LanguageService
{
    /// <summary>An element of a parsed document, with its place in the tree.</summary>
    public sealed class XamlNode
    {
        public XamlElement Element = null!;
        public XamlNode? Parent;
        public List<XamlNode> Children = new List<XamlNode>();

        /// <summary>Offset of the "&lt;/" of the end tag; -1 for self-closing or unclosed elements.</summary>
        public int EndTagStart = -1;

        /// <summary>Offset after the whole element (after "/&gt;" or after the end tag's '&gt;').</summary>
        public int End;

        /// <summary>Prefix → URI declarations in scope here (shared with the parent when this element declares none).</summary>
        public Dictionary<string, string> Namespaces = null!;

        public string Name => Element.Name;
        public int Start => Element.Start;

        public bool IsPropertyElement => XamlAnalyzer.IsPropertyElement(Element);

        /// <summary>The nearest ancestor that is a real element (not a property element such as Grid.RowDefinitions).</summary>
        public XamlNode? ParentElement
        {
            get
            {
                var node = Parent;
                while (node != null && node.IsPropertyElement) node = node.Parent;
                return node;
            }
        }

        /// <summary>A context equivalent to what <see cref="XamlScanner.GetContext"/> gives inside this element's start tag.</summary>
        public XamlContext CreateContext()
        {
            var context = new XamlContext { Element = Element, Namespaces = Namespaces };
            for (var node = Parent; node != null; node = node.Parent) context.Ancestors.Insert(0, node.Element);
            return context;
        }

        public IEnumerable<XamlNode> Descendants()
        {
            foreach (var child in Children)
            {
                yield return child;
                foreach (var d in child.Descendants()) yield return d;
            }
        }
    }

    /// <summary>The element tree of a XAML document. Tolerant like <see cref="XamlScanner"/>: unbalanced tags don't throw.</summary>
    public sealed class XamlDocument
    {
        public string Text { get; private set; } = "";
        public XamlNode? Root { get; private set; }

        /// <summary>All elements in document order.</summary>
        public List<XamlNode> Nodes { get; } = new List<XamlNode>();

        /// <summary>False when start and end tags don't match up (the document is being edited).</summary>
        public bool IsWellFormed { get; private set; } = true;

        public static XamlDocument Parse(string text)
        {
            var document = new XamlDocument { Text = text };
            var stack = new List<XamlNode>();
            var i = 0;
            while (i < text.Length)
            {
                var lt = text.IndexOf('<', i);
                if (lt < 0) break;
                if (Starts(text, lt, "<!--"))
                {
                    var end = text.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                    if (end < 0) { document.IsWellFormed = false; break; }
                    i = end + 3;
                    continue;
                }
                if (Starts(text, lt, "<![CDATA["))
                {
                    var end = text.IndexOf("]]>", lt + 9, StringComparison.Ordinal);
                    if (end < 0) { document.IsWellFormed = false; break; }
                    i = end + 3;
                    continue;
                }
                if (Starts(text, lt, "<?") || Starts(text, lt, "<!"))
                {
                    var end = text.IndexOf('>', lt);
                    if (end < 0) { document.IsWellFormed = false; break; }
                    i = end + 1;
                    continue;
                }
                if (Starts(text, lt, "</"))
                {
                    var nameEnd = lt + 2;
                    while (nameEnd < text.Length && XamlScanner.IsNameChar(text[nameEnd])) nameEnd++;
                    var name = text.Substring(lt + 2, nameEnd - lt - 2);
                    var gt = text.IndexOf('>', nameEnd);
                    var after = gt < 0 ? nameEnd : gt + 1;
                    if (gt < 0) document.IsWellFormed = false;

                    var index = stack.FindLastIndex(n => n.Name == name);
                    if (index < 0)
                    {
                        document.IsWellFormed = false; // stray end tag
                    }
                    else
                    {
                        if (index != stack.Count - 1) document.IsWellFormed = false;
                        // Elements left open inside are closed here too.
                        for (var k = stack.Count - 1; k > index; k--) stack[k].End = lt;
                        stack[index].EndTagStart = lt;
                        stack[index].End = after;
                        stack.RemoveRange(index, stack.Count - index);
                    }
                    i = after;
                    continue;
                }
                if (lt + 1 >= text.Length || !XamlScanner.IsNameStart(text[lt + 1]))
                {
                    i = lt + 1;
                    continue;
                }

                var element = XamlScanner.ParseTag(text, lt);
                var parent = stack.Count > 0 ? stack[stack.Count - 1] : null;
                var node = new XamlNode { Element = element, Parent = parent, End = element.End };
                node.Namespaces = DeclareNamespaces(parent?.Namespaces, element);
                if (parent != null) parent.Children.Add(node);
                else if (document.Root == null) document.Root = node;
                document.Nodes.Add(node);
                if (element.CloseIndex < 0) document.IsWellFormed = false;
                if (!element.SelfClosing) stack.Add(node);
                i = Math.Max(element.End, lt + 1);
            }

            if (stack.Count > 0)
            {
                document.IsWellFormed = false;
                foreach (var open in stack) open.End = text.Length;
            }
            return document;
        }

        private static Dictionary<string, string> DeclareNamespaces(Dictionary<string, string>? inherited, XamlElement element)
        {
            Dictionary<string, string>? own = null;
            foreach (var attribute in element.Attributes)
            {
                string? prefix = null;
                if (attribute.Name == "xmlns") prefix = "";
                else if (attribute.Name.StartsWith("xmlns:", StringComparison.Ordinal)) prefix = attribute.Name.Substring(6);
                if (prefix == null) continue;
                own ??= inherited != null ? new Dictionary<string, string>(inherited, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal);
                own[prefix] = attribute.Value;
            }
            return own ?? inherited ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }

        /// <summary>The innermost element whose text range contains <paramref name="offset"/>.</summary>
        public XamlNode? FindNode(int offset)
        {
            XamlNode? best = null;
            foreach (var node in Nodes)
            {
                if (node.Start > offset) break;
                if (offset <= node.End) best = node;
            }
            return best;
        }

        /// <summary>
        /// The elements around <paramref name="offset"/>, innermost first, without property elements (such as
        /// Grid.RowDefinitions): what the preview can show for a caret position.
        /// </summary>
        public List<XamlNode> GetElementChain(int offset)
        {
            var chain = new List<XamlNode>();
            for (var node = FindNode(offset); node != null; node = node.Parent)
            {
                if (!node.IsPropertyElement) chain.Add(node);
            }
            return chain;
        }

        /// <summary>The element whose start tag begins at <paramref name="tagStart"/> (the '&lt;').</summary>
        public XamlNode? FindElementStartingAt(int tagStart)
        {
            foreach (var node in Nodes)
            {
                if (node.Start == tagStart) return node;
                if (node.Start > tagStart) break;
            }
            return null;
        }

        private static bool Starts(string text, int index, string value) =>
            string.CompareOrdinal(text, index, value, 0, value.Length) == 0;
    }
}
