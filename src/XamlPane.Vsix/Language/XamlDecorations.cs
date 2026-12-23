using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using XamlPane.LanguageService;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;
using Task = System.Threading.Tasks.Task;

namespace XamlPane.Language
{
    /// <summary>What the language service computed for one text snapshot, shared by the taggers of a buffer.</summary>
    internal sealed class XamlSnapshotData
    {
        private readonly XamlDocumentLanguage _language;
        private ITextSnapshot? _tokenSnapshot;
        private List<XamlToken> _tokens = new List<XamlToken>();
        private ITextSnapshot? _allTokenSnapshot;
        private XamlLanguageService? _allTokenService;
        private List<XamlToken> _allTokens = new List<XamlToken>();
        private ITextSnapshot? _colorSnapshot;
        private XamlLanguageService? _colorService;
        private List<XamlColor> _colors = new List<XamlColor>();

        private XamlSnapshotData(XamlDocumentLanguage language) => _language = language;

        public static XamlSnapshotData Get(ITextBuffer buffer, XamlDocumentLanguage language) =>
            buffer.Properties.GetOrCreateSingletonProperty(typeof(XamlSnapshotData), () => new XamlSnapshotData(language));

        public XamlDocumentLanguage Language => _language;

        public List<XamlToken> GetTokens(ITextSnapshot snapshot)
        {
            lock (this)
            {
                if (!ReferenceEquals(_tokenSnapshot, snapshot))
                {
                    _tokens = XamlLanguageService.GetMarkupExtensionTokens(snapshot.GetText());
                    _tokenSnapshot = snapshot;
                }
                return _tokens;
            }
        }

        /// <summary>Every token of the document (for a colour scheme): needs the metadata to tell events from properties.</summary>
        public List<XamlToken> GetAllTokens(ITextSnapshot snapshot)
        {
            var service = _language.CurrentService;
            lock (this)
            {
                if (!ReferenceEquals(_allTokenSnapshot, snapshot) || !ReferenceEquals(_allTokenService, service))
                {
                    _allTokens = service.GetTokens(snapshot.GetText());
                    _allTokenSnapshot = snapshot;
                    _allTokenService = service;
                }
                return _allTokens;
            }
        }

        public List<XamlColor> GetColors(ITextSnapshot snapshot)
        {
            var service = _language.CurrentService;
            lock (this)
            {
                // Named colours need the metadata (is this property a brush?): recompute once it has loaded.
                if (!ReferenceEquals(_colorSnapshot, snapshot) || !ReferenceEquals(_colorService, service))
                {
                    _colors = service.GetColors(snapshot.GetText());
                    _colorSnapshot = snapshot;
                    _colorService = service;
                }
                return _colors;
            }
        }
    }

    // ---------------------------------------------------------------------- markup extension colouring

    /// <summary>
    /// Colours the inside of markup extensions (<c>{Binding Path, Mode=TwoWay}</c>), which the XML editor shows as
    /// one plain attribute value.
    /// </summary>
    [Export(typeof(ITaggerProvider))]
    [ContentType("XML")]
    [TagType(typeof(ClassificationTag))]
    internal sealed class XamlMarkupClassifierProvider : ITaggerProvider
    {
        [Import]
        internal IClassificationTypeRegistryService Registry { get; set; } = null!;

        [Import]
        internal IClassificationFormatMapService Formats { get; set; } = null!;

        public ITagger<T>? CreateTagger<T>(ITextBuffer buffer) where T : ITag
        {
            var language = XamlDocumentLanguage.TryGet(buffer);
            if (language == null) return null;
            try
            {
                XamlColorSchemeHost.Attach(Formats, Registry);
            }
            catch (Exception ex)
            {
                Services.OutputLog.Write("Colour scheme: " + ex.Message);
            }
            return buffer.Properties.GetOrCreateSingletonProperty(typeof(XamlMarkupClassifier),
                () => new XamlMarkupClassifier(buffer, XamlSnapshotData.Get(buffer, language), Registry)) as ITagger<T>;
        }
    }

    internal sealed class XamlMarkupClassifier : ITagger<ClassificationTag>
    {
        private readonly XamlSnapshotData _data;
        private readonly Dictionary<XamlTokenKind, ClassificationTag> _tags = new Dictionary<XamlTokenKind, ClassificationTag>();
        private readonly Dictionary<XamlTokenKind, ClassificationTag> _schemeTags = new Dictionary<XamlTokenKind, ClassificationTag>();
        private readonly ITextBuffer _buffer;
        private readonly Action _schemeChanged;

        public XamlMarkupClassifier(ITextBuffer buffer, XamlSnapshotData data, IClassificationTypeRegistryService registry)
        {
            _data = data;
            _buffer = buffer;
            // With a colour scheme every token gets one of the scheme's own classification types.
            foreach (var pair in XamlSchemeClassifications.Names)
            {
                var schemeType = registry.GetClassificationType(pair.Value);
                if (schemeType != null) _schemeTags[pair.Key] = new ClassificationTag(schemeType);
            }
            _schemeChanged = () =>
            {
                var snapshot = _buffer.CurrentSnapshot;
                TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snapshot, 0, snapshot.Length)));
            };
            XamlColorSchemeHost.Subscribe(_schemeChanged);
            // Visual Studio's own XAML colours when the XAML tooling is installed (they follow the theme and the
            // user's Fonts and Colors settings); otherwise the scheme's, which always have colours (the "Classic" ones).
            void Map(XamlTokenKind kind, string preferred)
            {
                if (registry.GetClassificationType(preferred) is IClassificationType type) _tags[kind] = new ClassificationTag(type);
                else if (_schemeTags.TryGetValue(kind, out var scheme)) _tags[kind] = scheme;
            }
            Map(XamlTokenKind.ExtensionName, "XAML Markup Extension Class");
            Map(XamlTokenKind.ParameterName, "XAML Markup Extension Parameter Name");
            Map(XamlTokenKind.ParameterValue, "XAML Markup Extension Parameter Value");
            Map(XamlTokenKind.Brace, "XAML Delimiter");
            Map(XamlTokenKind.Operator, "XAML Delimiter");

            // The rest of the document in the WPF XAML editor's colours (the XML editor's colours are not shown for
            // .axaml in every Visual Studio version, e.g. 2026). Without the XAML tooling the "Classic" scheme stands in,
            // with the same roles (see GetRoles).
            ClassificationTag? Xaml(string name) => registry.GetClassificationType(name) is IClassificationType t ? new ClassificationTag(t) : null;
            ClassificationTag? Own(XamlTokenKind kind) => _tags.TryGetValue(kind, out var t) ? t : null;
            ClassificationTag? Scheme(XamlTokenKind kind) => _schemeTags.TryGetValue(kind, out var t) ? t : null;
            _editorTags[(int)Role.Name] = Xaml("XAML Name");
            _editorTags[(int)Role.Attribute] = Xaml("XAML Attribute");
            _editorTags[(int)Role.Value] = Xaml("XAML Attribute Value");
            _editorTags[(int)Role.Delimiter] = Xaml("XAML Delimiter");
            _editorTags[(int)Role.Comment] = Xaml("XAML Comment");
            _editorTags[(int)Role.Instruction] = Xaml("XAML Processing Instruction") ?? _editorTags[(int)Role.Delimiter];
            _editorTags[(int)Role.ExtensionClass] = Own(XamlTokenKind.ExtensionName);
            _editorTags[(int)Role.ParameterName] = Own(XamlTokenKind.ParameterName);
            _editorTags[(int)Role.ParameterValue] = Own(XamlTokenKind.ParameterValue);
            _classicTags[(int)Role.Name] = Scheme(XamlTokenKind.ElementName);
            _classicTags[(int)Role.Attribute] = Scheme(XamlTokenKind.PropertyName);
            _classicTags[(int)Role.Value] = Scheme(XamlTokenKind.Value);
            _classicTags[(int)Role.Delimiter] = Scheme(XamlTokenKind.Delimiter);
            _classicTags[(int)Role.Comment] = Scheme(XamlTokenKind.Comment);
            _classicTags[(int)Role.Instruction] = Scheme(XamlTokenKind.Directive);
            _classicTags[(int)Role.ExtensionClass] = Scheme(XamlTokenKind.ExtensionName);
            _classicTags[(int)Role.ParameterName] = Scheme(XamlTokenKind.ParameterName);
            _classicTags[(int)Role.ParameterValue] = Scheme(XamlTokenKind.ParameterValue);
        }

        /// <summary>What a piece of text is to the WPF XAML editor, which colours by these roles.</summary>
        private enum Role { Name, Attribute, Value, Delimiter, Comment, Instruction, ExtensionClass, ParameterName, ParameterValue, Count }

        private struct RoleSpan
        {
            public int Start;
            public int Length;
            public Role Role;
        }

        private readonly ClassificationTag?[] _editorTags = new ClassificationTag?[(int)Role.Count];
        private readonly ClassificationTag?[] _classicTags = new ClassificationTag?[(int)Role.Count];
        private List<XamlToken>? _roleTokens;
        private List<RoleSpan> _roles = new List<RoleSpan>();

        /// <summary>
        /// The tokens as the WPF XAML editor colours them: the whole element name of a tag (<c>&lt;controls:Badge</c>,
        /// <c>&lt;Grid.RowDefinitions</c>) is a name, every attribute name (<c>x:Name</c>, <c>Grid.Row</c>, <c>Click</c>)
        /// an attribute, the ':' after a namespace prefix a delimiter, and a positional markup extension argument
        /// (<c>{Binding Title}</c>, <c>{StaticResource Key}</c>) is coloured like a parameter name. Checked against
        /// the classifications of the WPF XAML editor in Visual Studio 2026 and its colours in Visual Studio 2022.
        /// </summary>
        private List<RoleSpan> GetRoles(List<XamlToken> tokens, ITextSnapshot snapshot)
        {
            lock (this)
            {
                if (ReferenceEquals(_roleTokens, tokens)) return _roles;
                var roles = new List<RoleSpan>(tokens.Count + 16);
                void Add(int start, int length, Role role)
                {
                    if (length > 0) roles.Add(new RoleSpan { Start = start, Length = length, Role = role });
                }
                // A name with ':' in it: the colon is a delimiter.
                void AddName(XamlToken token, Role role)
                {
                    var start = token.Start;
                    var end = token.Start + token.Length;
                    for (var p = start; p < end; p++)
                    {
                        if (snapshot[p] != ':') continue;
                        Add(start, p - start, role);
                        Add(p, 1, Role.Delimiter);
                        start = p + 1;
                    }
                    Add(start, end - start, role);
                }
                // A markup extension argument: '.' and ':' are delimiters. A named value ("Path=A.B") is a value
                // throughout; a positional one ("Person.Name", "SystemColors.ControlBrush") starts like a parameter
                // name and continues as a value after its first '.'. Text with quotes or brackets stays whole.
                void AddArgument(XamlToken token, bool named)
                {
                    var end = token.Start + token.Length;
                    for (var p = token.Start; p < end; p++)
                    {
                        var c = snapshot[p];
                        if (c == '\'' || c == '"' || c == '(' || c == '[' || char.IsWhiteSpace(c))
                        {
                            Add(token.Start, token.Length, named ? Role.ParameterValue : Role.ParameterName);
                            return;
                        }
                    }
                    var role = named ? Role.ParameterValue : Role.ParameterName;
                    var start = token.Start;
                    for (var p = token.Start; p < end; p++)
                    {
                        var c = snapshot[p];
                        if (c != '.' && c != ':') continue;
                        Add(start, p - start, role);
                        Add(p, 1, Role.Delimiter);
                        if (c == '.') role = Role.ParameterValue;
                        start = p + 1;
                    }
                    Add(start, end - start, role);
                }

                var inTagName = false;
                var nameEnd = -1;
                for (var i = 0; i < tokens.Count; i++)
                {
                    var token = tokens[i];
                    if (token.Start + token.Length > snapshot.Length) break;
                    switch (token.Kind)
                    {
                        case XamlTokenKind.Delimiter:
                            Add(token.Start, token.Length, Role.Delimiter);
                            inTagName = token.Length <= 2 && snapshot[token.Start] == '<'; // "<" or "</"
                            nameEnd = token.Start + token.Length;
                            break;
                        case XamlTokenKind.Prefix:
                        case XamlTokenKind.ElementName:
                        case XamlTokenKind.PropertyName:
                        case XamlTokenKind.AttachedPropertyName:
                        case XamlTokenKind.EventName:
                        case XamlTokenKind.Directive:
                            if (token.Kind == XamlTokenKind.Directive && token.Length > 1 && snapshot[token.Start] == '<')
                            {
                                Add(token.Start, token.Length, Role.Instruction); // <?xml ... ?>
                                inTagName = false;
                                break;
                            }
                            // Name parts of the tag follow the "<" without a gap; the first gap starts the attributes.
                            inTagName = inTagName && token.Start == nameEnd;
                            AddName(token, inTagName ? Role.Name : Role.Attribute);
                            nameEnd = token.Start + token.Length;
                            break;
                        case XamlTokenKind.Value:
                            // The opening quote of a markup extension ("{) is a delimiter, its closing quote a value.
                            var opensExtension = token.Length == 1 && i + 1 < tokens.Count &&
                                tokens[i + 1].Kind == XamlTokenKind.Brace && tokens[i + 1].Start == token.Start + 1;
                            Add(token.Start, token.Length, opensExtension ? Role.Delimiter : Role.Value);
                            inTagName = false;
                            break;
                        case XamlTokenKind.Comment:
                            Add(token.Start, token.Length, Role.Comment);
                            inTagName = false;
                            break;
                        case XamlTokenKind.Brace:
                        case XamlTokenKind.Operator:
                            Add(token.Start, token.Length, Role.Delimiter);
                            inTagName = false;
                            break;
                        case XamlTokenKind.ExtensionName:
                            AddName(token, Role.ExtensionClass);
                            inTagName = false;
                            break;
                        case XamlTokenKind.ParameterName:
                            Add(token.Start, token.Length, Role.ParameterName);
                            inTagName = false;
                            break;
                        case XamlTokenKind.ParameterValue:
                            // "Name=Value" has the '=' right before the value; a positional argument has not.
                            var named = i > 0 && tokens[i - 1].Kind == XamlTokenKind.Operator && snapshot[tokens[i - 1].Start] == '=';
                            AddArgument(token, named);
                            inTagName = false;
                            break;
                    }
                }
                _roleTokens = tokens;
                _roles = roles;
                return roles;
            }
        }

        // Tags change with the text (the editor re-queries edited lines itself) and with the colour scheme.
        public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

        public IEnumerable<ITagSpan<ClassificationTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            if (spans.Count == 0) yield break;
            var snapshot = spans[0].Snapshot;
            var tokens = _data.GetAllTokens(snapshot);
            if (tokens.Count == 0) yield break;
            var scheme = XamlColorSchemeHost.Scheme;
            if (scheme == XamlColorScheme.Detailed)
            {
                // Its own colour for each kind of token (properties, attached properties, events, directives...).
                foreach (var span in spans)
                {
                    // Tokens are in document order: binary search for the first one that can intersect.
                    int low = 0, high = tokens.Count;
                    while (low < high)
                    {
                        var mid = (low + high) / 2;
                        if (tokens[mid].Start + tokens[mid].Length <= span.Start) low = mid + 1;
                        else high = mid;
                    }
                    for (var i = low; i < tokens.Count && tokens[i].Start < span.End; i++)
                    {
                        var token = tokens[i];
                        if (token.Start + token.Length > snapshot.Length) yield break;
                        if (_schemeTags.TryGetValue(token.Kind, out var tag))
                            yield return new TagSpan<ClassificationTag>(new SnapshotSpan(snapshot, token.Start, token.Length), tag);
                    }
                }
                yield break;
            }

            // "Editor": the XAML editor's own classification types (until the WPF XAML tooling has loaded them, the
            // scheme's types in the same default colours); "Classic": the scheme's types in its colours.
            var tags = scheme == XamlColorScheme.Editor && _editorTags[(int)Role.Name] != null ? _editorTags : _classicTags;
            var roles = GetRoles(tokens, snapshot);
            foreach (var span in spans)
            {
                int low = 0, high = roles.Count;
                while (low < high)
                {
                    var mid = (low + high) / 2;
                    if (roles[mid].Start + roles[mid].Length <= span.Start) low = mid + 1;
                    else high = mid;
                }
                for (var i = low; i < roles.Count && roles[i].Start < span.End; i++)
                {
                    var role = roles[i];
                    var tag = tags[(int)role.Role];
                    if (tag != null)
                        yield return new TagSpan<ClassificationTag>(new SnapshotSpan(snapshot, role.Start, role.Length), tag);
                }
            }
        }
    }

    // ---------------------------------------------------------------------- inline colour swatches

    /// <summary>Shows a small swatch in front of colour values (<c>Background="SteelBlue"</c>, <c>#80FF0000</c>).</summary>
    [Export(typeof(IViewTaggerProvider))]
    [ContentType("XML")]
    [TagType(typeof(IntraTextAdornmentTag))]
    internal sealed class XamlColorSwatchTaggerProvider : IViewTaggerProvider
    {
        public ITagger<T>? CreateTagger<T>(ITextView textView, ITextBuffer buffer) where T : ITag
        {
            if (!ReferenceEquals(textView.TextBuffer, buffer) || !(textView is IWpfTextView)) return null;
            var language = XamlDocumentLanguage.TryGet(buffer);
            if (language == null || !XamlPanePackage.Options.ShowColorSwatches) return null;
            return textView.Properties.GetOrCreateSingletonProperty(typeof(XamlColorSwatchTagger),
                () => new XamlColorSwatchTagger(buffer, XamlSnapshotData.Get(buffer, language))) as ITagger<T>;
        }
    }

    internal sealed class XamlColorSwatchTagger : ITagger<IntraTextAdornmentTag>
    {
        private readonly ITextBuffer _buffer;
        private readonly XamlSnapshotData _data;
        private bool _waitingForMetadata;

        public XamlColorSwatchTagger(ITextBuffer buffer, XamlSnapshotData data)
        {
            _buffer = buffer;
            _data = data;
            _buffer.Changed += OnBufferChanged;
        }

        public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

        private void OnBufferChanged(object sender, TextContentChangedEventArgs e)
        {
            // A swatch appears or disappears with the value being typed: refresh the edited lines.
            foreach (var change in e.Changes)
            {
                var start = e.After.GetLineFromPosition(change.NewPosition).Start;
                var end = e.After.GetLineFromPosition(change.NewEnd).End;
                TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(start, end)));
            }
        }

        public IEnumerable<ITagSpan<IntraTextAdornmentTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            if (spans.Count == 0) yield break;
            var snapshot = spans[0].Snapshot;
            if (!_data.Language.IsLoaded) RefreshWhenLoaded();
            var colors = _data.GetColors(snapshot);
            foreach (var span in spans)
            {
                foreach (var color in colors)
                {
                    if (color.Start > span.End) break;
                    if (color.Start < span.Start || color.Start > snapshot.Length) continue;
                    var swatch = new Border
                    {
                        Width = 10,
                        Height = 10,
                        Margin = new Thickness(0, 0, 3, 0),
                        BorderThickness = new Thickness(1),
                        BorderBrush = Brushes.Gray,
                        // Translucent colours over a checkerboard would be nicer; a plain fill reads well enough.
                        Background = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B)),
                        VerticalAlignment = VerticalAlignment.Center,
                        SnapsToDevicePixels = true,
                        ToolTip = $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}",
                    };
                    yield return new TagSpan<IntraTextAdornmentTag>(new SnapshotSpan(snapshot, color.Start, 0),
                        new IntraTextAdornmentTag(swatch, null, PositionAffinity.Successor));
                }
            }
        }

        /// <summary>Colour names are only recognised with metadata: draw again once it is there.</summary>
        private void RefreshWhenLoaded()
        {
            if (_waitingForMetadata) return;
            _waitingForMetadata = true;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await _data.Language.GetServiceAsync(CancellationToken.None);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _waitingForMetadata = false;
                if (!_data.Language.IsLoaded) return;
                var snapshot = _buffer.CurrentSnapshot;
                TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snapshot, 0, snapshot.Length)));
            }).FileAndForget("xamlpane/language/colors");
        }
    }
}
