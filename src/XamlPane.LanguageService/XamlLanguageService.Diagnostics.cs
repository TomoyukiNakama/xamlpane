using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using XamlPane.LanguageService.Metadata;

namespace XamlPane.LanguageService
{
    public enum DiagnosticSeverity
    {
        Error,
        Warning,
        Information,
    }

    /// <summary>A set of edits offered to the user: a fix for a diagnostic, or a refactoring.</summary>
    public sealed class CodeAction
    {
        public string Title { get; set; } = "";
        public bool IsRefactoring { get; set; }
        public List<TextEdit> Edits { get; } = new List<TextEdit>();
    }

    public sealed class XamlDiagnostic
    {
        public int Start { get; set; }
        public int Length { get; set; }
        public DiagnosticSeverity Severity { get; set; }

        /// <summary>Stable identifier, e.g. "XP002".</summary>
        public string Code { get; set; } = "";
        public string Message { get; set; } = "";
        public List<CodeAction> Fixes { get; } = new List<CodeAction>();
    }

    public sealed partial class XamlLanguageService
    {
        public const string UnknownType = "XP001";
        public const string UnknownMember = "XP002";
        public const string UnknownAttachedProperty = "XP003";
        public const string InvalidValue = "XP004";
        public const string UnknownPrefix = "XP005";
        public const string GridOutOfRange = "XP007";
        public const string MisplacedAttachedProperty = "XP008";
        public const string UnknownBindingMember = "XP009";
        public const string DuplicateName = "XP012";
        public const string RedundantValue = "XP020";

        private static readonly Dictionary<string, string[]> LayoutProperties = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Grid"] = new[] { "Row", "Column", "RowSpan", "ColumnSpan" },
            ["DockPanel"] = new[] { "Dock" },
            ["Canvas"] = new[] { "Left", "Top", "Right", "Bottom" },
        };

        private static readonly Regex BindingPath = new Regex(
            @"^\{\s*(?:Binding|CompiledBinding)\s+(?:Path\s*=\s*)?(?<path>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\s*(?:[,}]|$)", RegexOptions.Compiled);

        /// <summary>Problems that can be seen without building: unknown types and members, bad values, misplaced layout properties.</summary>
        public List<XamlDiagnostic> GetDiagnostics(string text)
        {
            var result = new List<XamlDiagnostic>();
            if (!_metadata.Types.Any()) return result; // nothing to check against
            var document = XamlDocument.Parse(text);
            lock (_analyzer)
            {
                var names = new Dictionary<string, XamlAttribute>(StringComparer.Ordinal);
                foreach (var node in document.Nodes)
                {
                    if (node.Element.Name.Length == 0) continue;
                    CheckNode(document, node, result, names);
                }
                AddStyleAndResourceDiagnostics(document, result);
                AddRedundantValues(document, result);
            }
            result.Sort((a, b) => a.Start.CompareTo(b.Start));
            return result;
        }

        private static XamlDiagnostic Report(List<XamlDiagnostic> result, int start, int length, DiagnosticSeverity severity, string code, string message)
        {
            var diagnostic = new XamlDiagnostic { Start = start, Length = Math.Max(1, length), Severity = severity, Code = code, Message = message };
            result.Add(diagnostic);
            return diagnostic;
        }

        private bool IsKnownNamespace(string ns)
        {
            if (ns == XamlMetadata.XamlNamespace || ns == XamlMetadata.DesignNamespace || ns == XamlMetadata.MarkupCompatibilityNamespace) return false;
            var clr = _metadata.GetClrNamespaces(ns);
            // "using:Foo" for an assembly we haven't read (not built, or not referenced by the host app) can't be judged.
            return clr.Count > 0 && clr.Any(n => _metadata.GetTypesInClrNamespace(n).Any());
        }

        private void CheckNode(XamlDocument document, XamlNode node, List<XamlDiagnostic> result, Dictionary<string, XamlAttribute> names)
        {
            var element = node.Element;
            var context = node.CreateContext();
            var (prefix, local) = XamlAnalyzer.SplitName(element.Name);
            var nameStart = element.Start + 1;
            var localStart = nameStart + (prefix == null ? 0 : prefix.Length + 1);

            if (!node.Namespaces.TryGetValue(prefix ?? "", out var ns))
            {
                if (prefix != null) ReportUnknownPrefix(document, result, nameStart, prefix, local);
                return;
            }

            var dot = local.IndexOf('.');
            var typeName = dot < 0 ? local : local.Substring(0, dot);
            XamlType? type = null;
            if (IsKnownNamespace(ns))
            {
                type = _metadata.FindType(ns, typeName);
                if (type == null)
                {
                    var diagnostic = Report(result, localStart, typeName.Length, ns == XamlMetadata.AvaloniaNamespace ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning,
                        UnknownType, $"The type '{typeName}' was not found in '{ns}'." + (ns == XamlMetadata.AvaloniaNamespace ? "" : " Build the project if it is new."));
                    foreach (var candidate in Closest(typeName, _metadata.GetTypes(ns).Select(t => t.Name)))
                        diagnostic.Fixes.Add(RenameElement(document, node, $"Change to '{candidate}'", prefix, candidate + (dot < 0 ? "" : local.Substring(dot))));
                    if (prefix == null) AddImportFixes(document, node, diagnostic, typeName, dot < 0 ? "" : local.Substring(dot));
                    return;
                }
                if (dot >= 0)
                {
                    var member = local.Substring(dot + 1);
                    if (FindMember(type, member) == null)
                    {
                        var diagnostic = Report(result, localStart + dot + 1, member.Length, DiagnosticSeverity.Error, UnknownMember,
                            $"'{type.Name}' has no property '{member}'.");
                        foreach (var candidate in Closest(member, _metadata.GetProperties(type).Where(p => p.IsXamlSettable).Select(p => p.Name)))
                            diagnostic.Fixes.Add(RenameElement(document, node, $"Change to '{candidate}'", prefix, typeName + "." + candidate));
                    }
                }
            }
            if (dot >= 0) return; // property elements have no attributes of their own (except directives)

            var nameScope = NameScope(node);
            foreach (var attribute in element.Attributes)
            {
                var (attributePrefix, attributeLocal) = XamlAnalyzer.SplitName(attribute.Name);
                if (attribute.Name == "xmlns" || attributePrefix == "xmlns" || attributePrefix == "xml") continue;

                var isName = attribute.Name == "Name";
                string? attributeNs = null;
                if (attributePrefix != null)
                {
                    if (!node.Namespaces.TryGetValue(attributePrefix, out attributeNs))
                    {
                        ReportUnknownPrefix(document, result, attribute.NameStart, attributePrefix, attributeLocal);
                        continue;
                    }
                    if (attributeNs == XamlMetadata.XamlNamespace && attributeLocal == "Name") isName = true;
                    if (!IsKnownNamespace(attributeNs) && !isName) continue; // x:, d:, mc:, unread assemblies
                }

                if (isName && attribute.HasValue && attribute.Value.Length > 0)
                {
                    var key = nameScope + "\n" + attribute.Value;
                    if (names.TryGetValue(key, out var first))
                    {
                        Report(result, attribute.ValueStart, attribute.Value.Length, DiagnosticSeverity.Error, DuplicateName,
                            $"The name '{attribute.Value}' is already used at line {LineOf(document.Text, first.NameStart)}.");
                    }
                    else names[key] = attribute;
                    if (attributePrefix != null) continue;
                }
                if (type == null) continue;

                XamlProperty? property;
                var attributeLocalStart = attribute.NameStart + (attributePrefix == null ? 0 : attributePrefix.Length + 1);
                var attributeDot = attributeLocal.LastIndexOf('.');
                if (attributeDot >= 0)
                {
                    var ownerName = attributeLocal.Substring(0, attributeDot);
                    var member = attributeLocal.Substring(attributeDot + 1);
                    if (ownerName == "Classes") continue; // Classes.foo="{Binding}" toggles a style class
                    // An unprefixed owner ("Grid.Row") is looked up in the default namespace, whatever the element's is.
                    var ownerNs = attributeNs;
                    if (ownerNs == null && !node.Namespaces.TryGetValue("", out ownerNs)) continue;
                    if (!IsKnownNamespace(ownerNs)) continue;
                    var owner = _metadata.FindType(ownerNs, ownerName);
                    if (owner == null)
                    {
                        var diagnostic = Report(result, attributeLocalStart, ownerName.Length, DiagnosticSeverity.Error, UnknownType, $"The type '{ownerName}' was not found.");
                        foreach (var candidate in Closest(ownerName, _metadata.GetTypes(ownerNs).Where(t => t.AttachedProperties.Count > 0).Select(t => t.Name)))
                            diagnostic.Fixes.Add(Replace($"Change to '{candidate}'", attributeLocalStart, ownerName.Length, candidate));
                        continue;
                    }
                    property = FindMember(owner, member);
                    if (property == null)
                    {
                        var diagnostic = Report(result, attributeLocalStart + attributeDot + 1, member.Length, DiagnosticSeverity.Error, UnknownAttachedProperty,
                            $"'{owner.Name}' has no attached property '{member}'.");
                        foreach (var candidate in Closest(member, _metadata.GetAttachedProperties(owner).Select(p => p.Name)))
                            diagnostic.Fixes.Add(Replace($"Change to '{candidate}'", attributeLocalStart + attributeDot + 1, member.Length, candidate));
                        continue;
                    }
                    if (attributePrefix == null) CheckLayoutProperty(document, node, attribute, ownerName, member, result);
                }
                else
                {
                    if (attributePrefix != null) continue;
                    property = _metadata.FindProperty(type, attributeLocal);
                    if (property == null)
                    {
                        if (_metadata.GetEvents(type).Any(e => e.Name == attributeLocal)) continue;
                        var diagnostic = Report(result, attribute.NameStart, attributeLocal.Length, DiagnosticSeverity.Error, UnknownMember,
                            $"'{type.Name}' has no property or event '{attributeLocal}'.");
                        var candidates = _metadata.GetProperties(type).Where(p => p.IsXamlSettable).Select(p => p.Name).Concat(_metadata.GetEvents(type).Select(e => e.Name));
                        foreach (var candidate in Closest(attributeLocal, candidates))
                            diagnostic.Fixes.Add(Replace($"Change to '{candidate}'", attribute.NameStart, attributeLocal.Length, candidate));
                        continue;
                    }
                }

                if (attribute.HasValue) CheckValue(context, attribute, property, result);
            }
        }

        /// <summary>Names are unique per name scope: templates have their own.</summary>
        private static int NameScope(XamlNode node)
        {
            for (var n = node.Parent; n != null; n = n.Parent)
            {
                if (XamlAnalyzer.LocalName(n.Element).EndsWith("Template", StringComparison.Ordinal)) return n.Start;
            }
            return -1;
        }

        private void CheckValue(XamlContext context, XamlAttribute attribute, XamlProperty property, List<XamlDiagnostic> result)
        {
            var value = attribute.Value;
            var trimmed = value.TrimStart();
            if (trimmed.StartsWith("{", StringComparison.Ordinal))
            {
                if (!trimmed.StartsWith("{}", StringComparison.Ordinal)) CheckBinding(context, attribute, result);
                return;
            }

            var typeName = XamlAnalyzer.UnwrapNullable(property.TypeName);
            if (typeName == "System.Boolean")
            {
                if (value.Length > 0 && !value.Equals("True", StringComparison.OrdinalIgnoreCase) && !value.Equals("False", StringComparison.OrdinalIgnoreCase))
                {
                    var diagnostic = Report(result, attribute.ValueStart, value.Length, DiagnosticSeverity.Error, InvalidValue, $"'{value}' is not a valid Boolean: use True or False.");
                    foreach (var candidate in Closest(value, new[] { "True", "False" }))
                        diagnostic.Fixes.Add(Replace($"Change to '{candidate}'", attribute.ValueStart, value.Length, candidate));
                }
                return;
            }

            var type = _metadata.FindType(typeName);
            if (type == null || !type.IsEnum || value.Length == 0) return;
            var offset = 0;
            foreach (var part in value.Split(','))
            {
                var name = part.Trim();
                var start = attribute.ValueStart + offset + (part.Length - part.TrimStart().Length);
                offset += part.Length + 1;
                if (name.Length == 0 || char.IsDigit(name[0]) || name[0] == '-') continue;
                if (type.EnumValues.Any(v => v.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                var diagnostic = Report(result, start, name.Length, DiagnosticSeverity.Error, InvalidValue,
                    $"'{name}' is not a value of {type.Name} ({string.Join(", ", type.EnumValues.Take(8))}{(type.EnumValues.Count > 8 ? ", ..." : "")}).");
                foreach (var candidate in Closest(name, type.EnumValues))
                    diagnostic.Fixes.Add(Replace($"Change to '{candidate}'", start, name.Length, candidate));
            }
        }

        /// <summary>Checks a simple binding path against x:DataType; anything fancier is left to the compiler.</summary>
        private void CheckBinding(XamlContext context, XamlAttribute attribute, List<XamlDiagnostic> result)
        {
            var value = attribute.Value;
            if (value.IndexOf("ElementName=", StringComparison.Ordinal) >= 0 || value.IndexOf("Source=", StringComparison.Ordinal) >= 0) return;
            var leading = value.Length - value.TrimStart().Length;
            var match = BindingPath.Match(value, leading, value.Length - leading);
            if (!match.Success) return;
            var type = _analyzer.GetDataType(context);
            if (type == null) return;

            var path = match.Groups["path"];
            var segmentStart = path.Index;
            foreach (var segment in path.Value.Split('.'))
            {
                var property = _metadata.FindProperty(type, segment);
                if (property == null)
                {
                    // A method (command binding) is fine; an unread base type can't be judged.
                    if (_metadata.FindMethod(type, segment) != null || !IsFullyKnown(type)) return;
                    var diagnostic = Report(result, attribute.ValueStart + segmentStart, segment.Length, DiagnosticSeverity.Warning, UnknownBindingMember,
                        $"'{type.Name}' has no property '{segment}' (x:DataType is {type.FullName}).");
                    foreach (var candidate in Closest(segment, _metadata.GetProperties(type).Where(p => !p.IsStatic).Select(p => p.Name)))
                        diagnostic.Fixes.Add(Replace($"Change to '{candidate}'", attribute.ValueStart + segmentStart, segment.Length, candidate));
                    return;
                }
                segmentStart += segment.Length + 1;
                type = _metadata.FindType(XamlAnalyzer.UnwrapNullable(property.TypeName));
                if (type == null) return;
            }
        }

        /// <summary>True when the whole base type chain was read, so a missing member really is missing.</summary>
        private bool IsFullyKnown(XamlType type)
        {
            foreach (var t in _metadata.GetHierarchy(type))
            {
                var b = t.BaseTypeName;
                if (b == null || b == "System.Object" || b == "System.ValueType") return true;
                if (_metadata.FindType(b) == null) return false;
            }
            return true;
        }

        private void CheckLayoutProperty(XamlDocument document, XamlNode node, XamlAttribute attribute, string ownerName, string member, List<XamlDiagnostic> result)
        {
            if (!LayoutProperties.TryGetValue(ownerName, out var members) || !members.Contains(member)) return;
            var parent = node.ParentElement;
            if (parent == null) return;
            // Only direct children of a container are laid out by it; skip templates, setters and item containers.
            if (node.Parent != parent && !(node.Parent != null && node.Parent.Name.EndsWith(".Children", StringComparison.Ordinal))) return;
            var parentType = _analyzer.ResolveElementType(parent.CreateContext(), parent.Element);
            if (parentType == null) return;

            var ownerType = _metadata.FindType("Avalonia.Controls." + ownerName);
            if (!_metadata.IsAssignableTo(parentType, "Avalonia.Controls." + ownerName))
            {
                if (ownerType != null && _metadata.IsAssignableTo(parentType, "Avalonia.Controls.Panel"))
                {
                    var diagnostic = Report(result, attribute.NameStart, attribute.Name.Length, DiagnosticSeverity.Information, MisplacedAttachedProperty,
                        $"{ownerName}.{member} has no effect here: the parent is a {parentType.Name}, not a {ownerName}.");
                    diagnostic.Fixes.Add(RemoveAttribute(node.Element, attribute, $"Remove {ownerName}.{member}", document.Text));
                }
                return;
            }

            if (ownerName != "Grid" || !int.TryParse(attribute.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)) return;
            var rows = member.StartsWith("Row", StringComparison.Ordinal);
            var count = CountDefinitions(parent, rows ? "RowDefinitions" : "ColumnDefinitions");
            if (count <= 0) return;
            var what = rows ? "row" : "column";
            if (member == "Row" || member == "Column")
            {
                if (index >= count)
                    Report(result, attribute.ValueStart, attribute.Value.Length, DiagnosticSeverity.Warning, GridOutOfRange,
                        $"Grid.{member} {index} is outside the {count} {what}{(count == 1 ? "" : "s")} the Grid defines (0 to {count - 1}).");
                return;
            }
            var startText = node.Element.GetValue("Grid." + (rows ? "Row" : "Column"));
            int.TryParse(startText ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out var first);
            if (first < count && first + index > count)
                Report(result, attribute.ValueStart, attribute.Value.Length, DiagnosticSeverity.Warning, GridOutOfRange,
                    $"Grid.{member} {index} from {what} {first} goes past the {count} {what}{(count == 1 ? "" : "s")} the Grid defines.");
        }

        private static int CountDefinitions(XamlNode grid, string property)
        {
            var inline = grid.Element.GetValue(property);
            if (inline != null)
            {
                if (inline.TrimStart().StartsWith("{", StringComparison.Ordinal)) return -1;
                return inline.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).Length;
            }
            var element = grid.Children.FirstOrDefault(c => c.Name.EndsWith("." + property, StringComparison.Ordinal));
            return element == null ? -1 : element.Children.Count;
        }

        // ------------------------------------------------------------------ fixes

        private static CodeAction Replace(string title, int offset, int length, string text)
        {
            var action = new CodeAction { Title = title };
            action.Edits.Add(new TextEdit { Offset = offset, Length = length, Text = text });
            return action;
        }

        private static CodeAction RenameElement(XamlDocument document, XamlNode node, string title, string? prefix, string newLocal)
        {
            var action = new CodeAction { Title = title };
            var name = (prefix == null ? "" : prefix + ":") + newLocal;
            action.Edits.Add(new TextEdit { Offset = node.Element.Start + 1, Length = node.Element.Name.Length, Text = name });
            if (node.EndTagStart >= 0)
                action.Edits.Add(new TextEdit { Offset = node.EndTagStart + 2, Length = node.Element.Name.Length, Text = name });
            return action;
        }

        /// <summary>Removes an attribute together with the whitespace (or the whole line) in front of it.</summary>
        private static CodeAction RemoveAttribute(XamlElement element, XamlAttribute attribute, string title, string text)
        {
            var action = new CodeAction { Title = title };
            action.Edits.Add(RemoveAttributeEdit(attribute, text));
            return action;
        }

        private static TextEdit RemoveAttributeEdit(XamlAttribute attribute, string text)
        {
            var start = attribute.NameStart;
            var end = AttributeEnd(attribute);
            while (start > 0 && start <= text.Length && (text[start - 1] == ' ' || text[start - 1] == '\t')) start--;
            if (start > 0 && start <= text.Length && text[start - 1] == '\n')
            {
                // The attribute had a line of its own.
                start--;
                if (start > 0 && text[start - 1] == '\r') start--;
            }
            return new TextEdit { Offset = start, Length = end - start, Text = "" };
        }

        private void ReportUnknownPrefix(XamlDocument document, List<XamlDiagnostic> result, int start, string prefix, string local)
        {
            var diagnostic = Report(result, start, prefix.Length, DiagnosticSeverity.Error, UnknownPrefix, $"The XML namespace prefix '{prefix}' is not declared.");
            var root = document.Root;
            if (root == null) return;
            var typeName = local.IndexOf('.') < 0 ? local : local.Substring(0, local.IndexOf('.'));
            var insertAt = root.Element.Attributes.Count > 0 ? AttributeEnd(root.Element.Attributes[root.Element.Attributes.Count - 1]) : root.Element.NameEnd;
            var lead = NewLineIndent(document.Text, root.Element);

            void Offer(string uri)
            {
                var action = new CodeAction { Title = $"Add xmlns:{prefix}=\"{uri}\"" };
                action.Edits.Add(new TextEdit { Offset = insertAt, Length = 0, Text = lead + "xmlns:" + prefix + "=\"" + uri + "\"" });
                diagnostic.Fixes.Add(action);
            }

            if (prefix == "x") Offer(XamlMetadata.XamlNamespace);
            else if (prefix == "d") Offer(XamlMetadata.DesignNamespace);
            else if (prefix == "mc") Offer(XamlMetadata.MarkupCompatibilityNamespace);
            foreach (var ns in _metadata.Types.Where(t => t.Name == typeName && IsUserAssembly(t) && t.Namespace.Length > 0).Select(t => t.Namespace).Distinct().Take(3))
                Offer("using:" + ns);
        }

        /// <summary>The type exists in one of the user's namespaces: use (and if needed declare) its prefix.</summary>
        private void AddImportFixes(XamlDocument document, XamlNode node, XamlDiagnostic diagnostic, string typeName, string suffix)
        {
            var root = document.Root;
            if (root == null) return;
            foreach (var type in _metadata.Types.Where(t => t.Name == typeName && IsUserAssembly(t) && t.Namespace.Length > 0).Take(3))
            {
                var declared = node.Namespaces.FirstOrDefault(p => p.Key.Length > 0 && _metadata.GetClrNamespaces(p.Value).Contains(type.Namespace)).Key;
                if (declared != null)
                {
                    diagnostic.Fixes.Add(RenameElement(document, node, $"Change to '{declared}:{typeName}'", declared, typeName + suffix));
                    continue;
                }
                if (ReferenceEquals(root, node)) continue;
                var prefix = MakePrefix(type.Namespace, node.Namespaces.Keys);
                var action = RenameElement(document, node, $"Use '{prefix}:{typeName}' and add xmlns:{prefix}=\"using:{type.Namespace}\"", prefix, typeName + suffix);
                var insertAt = root.Element.Attributes.Count > 0 ? AttributeEnd(root.Element.Attributes[root.Element.Attributes.Count - 1]) : root.Element.NameEnd;
                action.Edits.Add(new TextEdit { Offset = insertAt, Length = 0, Text = NewLineIndent(document.Text, root.Element) + "xmlns:" + prefix + "=\"using:" + type.Namespace + "\"" });
                diagnostic.Fixes.Add(action);
            }
        }

        /// <summary>Up to three candidates within a small edit distance of <paramref name="name"/>, best first.</summary>
        internal static List<string> Closest(string name, IEnumerable<string> candidates)
        {
            var limit = Math.Max(2, name.Length / 3);
            return candidates.Distinct()
                .Select(c => (Name: c, Distance: EditDistance(name.ToLowerInvariant(), c.ToLowerInvariant(), limit)))
                .Where(c => c.Distance <= limit)
                .OrderBy(c => c.Distance).ThenBy(c => c.Name, StringComparer.Ordinal)
                .Take(3).Select(c => c.Name).ToList();
        }

        private static int EditDistance(string a, string b, int limit)
        {
            if (Math.Abs(a.Length - b.Length) > limit) return limit + 1;
            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++) previous[j] = j;
            for (var i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                    // Adjacent transposition ("Rwo" → "Row").
                    if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) current[j] = Math.Min(current[j], previous[j - 1]);
                }
                var swap = previous;
                previous = current;
                current = swap;
            }
            return previous[b.Length];
        }

        // ------------------------------------------------------------------ redundant values

        private static readonly Regex SimpleSelector = new Regex(@"^(?<type>[A-Za-z_][\w|]*)(?:\.(?<class>[\w-]+))?$", RegexOptions.Compiled);

        /// <summary>Attributes that repeat what a style of the same document already sets for the element.</summary>
        private void AddRedundantValues(XamlDocument document, List<XamlDiagnostic> result)
        {
            var redundant = new List<(XamlDiagnostic Diagnostic, XamlAttribute Attribute)>();
            foreach (var style in document.Nodes)
            {
                if (XamlAnalyzer.LocalName(style.Element) != "Style" || style.Parent == null) continue;
                var holder = style.Parent;
                // <Scope.Styles><Style/> applies to Scope and below; a root <Styles> document has no elements to check.
                if (!holder.Name.EndsWith(".Styles", StringComparison.Ordinal) || holder.Parent == null) continue;
                var match = SimpleSelector.Match(style.Element.GetValue("Selector") ?? "");
                if (!match.Success) continue;
                var typeName = match.Groups["type"].Value.Replace('|', ':');
                var styleClass = match.Groups["class"].Success ? match.Groups["class"].Value : null;
                var setters = style.Children.Where(c => XamlAnalyzer.LocalName(c.Element) == "Setter")
                    .Select(c => (Property: c.Element.GetValue("Property"), Value: c.Element.GetValue("Value")))
                    .Where(s => s.Property != null && s.Value != null).ToList();
                if (setters.Count == 0) continue;

                var scope = holder.Parent;
                foreach (var node in new[] { scope }.Concat(scope.Descendants()))
                {
                    if (node.Name != typeName || node.Start > style.Start && node.End < style.End) continue;
                    if (styleClass != null && !(node.Element.GetValue("Classes") ?? "").Split(' ').Contains(styleClass)) continue;
                    foreach (var attribute in node.Element.Attributes)
                    {
                        var setter = setters.FirstOrDefault(s => s.Property == attribute.Name);
                        if (setter.Property == null || setter.Value != attribute.Value) continue;
                        var diagnostic = Report(result, attribute.NameStart, AttributeEnd(attribute) - attribute.NameStart, DiagnosticSeverity.Information, RedundantValue,
                            $"{attribute.Name}=\"{attribute.Value}\" repeats the style '{style.Element.GetValue("Selector")}' (line {LineOf(document.Text, style.Start)}).");
                        diagnostic.Fixes.Add(RemoveAttribute(node.Element, attribute, $"Remove redundant {attribute.Name}", document.Text));
                        redundant.Add((diagnostic, attribute));
                    }
                }
            }

            AddDefaultValues(document, result, redundant);

            // "Across the document": every redundant value in one go.
            if (redundant.Count > 1)
            {
                var all = new CodeAction { Title = $"Remove all {redundant.Count} redundant values in the document" };
                foreach (var (_, attribute) in redundant.GroupBy(r => r.Attribute.NameStart).Select(g => g.First()))
                    all.Edits.Add(RemoveAttributeEdit(attribute, document.Text));
                foreach (var (diagnostic, _) in redundant) diagnostic.Fixes.Add(all);
            }
        }

        /// <summary>
        /// The properties that styles outside the document set (see <see cref="ProjectStyleScanner"/>); null when
        /// the host does not know.
        /// </summary>
        public Func<ISet<string>>? StyledElsewhere { get; set; }

        /// <summary>Values that are a property's default whatever the element.</summary>
        private static readonly Dictionary<string, string[]> DefaultValues = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Grid.Row"] = new[] { "0" },
            ["Grid.Column"] = new[] { "0" },
            ["Grid.RowSpan"] = new[] { "1" },
            ["Grid.ColumnSpan"] = new[] { "1" },
            ["IsVisible"] = new[] { "True" },
            ["IsEnabled"] = new[] { "True" },
            ["IsHitTestVisible"] = new[] { "True" },
            ["Opacity"] = new[] { "1", "1.0" },
            ["ZIndex"] = new[] { "0" },
        };

        /// <summary>Defaults of particular (theme-less) elements: "Type.Property".</summary>
        private static readonly Dictionary<string, string[]> TypeDefaultValues = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["StackPanel.Orientation"] = new[] { "Vertical" },
            ["StackPanel.Spacing"] = new[] { "0" },
            ["WrapPanel.Orientation"] = new[] { "Horizontal" },
            ["DockPanel.LastChildFill"] = new[] { "True" },
            ["TextBlock.TextWrapping"] = new[] { "NoWrap" },
            ["Image.Stretch"] = new[] { "Uniform" },
            ["Border.BorderThickness"] = new[] { "0" },
        };

        /// <summary>
        /// Attributes that only repeat the default value of their property. Left alone when a style of the document
        /// sets that property: the attribute may be there to win over the style.
        /// </summary>
        private void AddDefaultValues(XamlDocument document, List<XamlDiagnostic> result, List<(XamlDiagnostic Diagnostic, XamlAttribute Attribute)> redundant)
        {
            var styled = new HashSet<string>(document.Nodes.Where(n => XamlAnalyzer.LocalName(n.Element) == "Setter")
                .Select(n => n.Element.GetValue("Property") ?? ""), StringComparer.Ordinal);
            // ... or a style of another file (App.axaml, a style file): the host tells which properties those set.
            try
            {
                if (StyledElsewhere?.Invoke() is ISet<string> elsewhere) styled.UnionWith(elsewhere);
            }
            catch (Exception)
            {
                // reading the project's files failed: judge by the document alone
            }
            foreach (var node in document.Nodes)
            {
                if (node.IsPropertyElement || node.Name.IndexOf(':') >= 0 || !node.Namespaces.TryGetValue("", out var ns) || ns != XamlMetadata.AvaloniaNamespace) continue;
                var type = _metadata.FindType(ns, node.Name);
                // Only what is drawn: a Setter or a ColumnDefinition has no such defaults.
                if (type == null || !_metadata.IsAssignableTo(type, "Avalonia.Visual")) continue;
                foreach (var attribute in node.Element.Attributes)
                {
                    if (!attribute.HasValue || styled.Contains(attribute.Name)) continue;
                    if (redundant.Any(r => ReferenceEquals(r.Attribute, attribute))) continue;
                    string[]? defaults;
                    if (DefaultValues.TryGetValue(attribute.Name, out defaults))
                    {
                        if (attribute.Name.IndexOf('.') < 0 && _metadata.FindProperty(type, attribute.Name) == null) continue;
                    }
                    else if (!TypeDefaultValues.TryGetValue(node.Name + "." + attribute.Name, out defaults)) continue;
                    if (!defaults.Contains(attribute.Value.Trim(), StringComparer.OrdinalIgnoreCase)) continue;

                    var diagnostic = Report(result, attribute.NameStart, AttributeEnd(attribute) - attribute.NameStart, DiagnosticSeverity.Information, RedundantValue,
                        $"{attribute.Name}=\"{attribute.Value}\" is the default value.");
                    diagnostic.Fixes.Add(RemoveAttribute(node.Element, attribute, $"Remove redundant {attribute.Name}", document.Text));
                    redundant.Add((diagnostic, attribute));
                }
            }
        }
    }
}
