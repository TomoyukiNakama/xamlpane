using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using XamlPane.LanguageService;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Utilities;

namespace XamlPane.Language
{
    /// <summary>
    /// Classification types of the colour schemes (option "XAML colour scheme"): one per kind of token. Their colours
    /// are not defined here but set from <see cref="XamlColorSchemes"/> (shared with the VS Code extension) by
    /// <see cref="XamlColorSchemeHost"/>, for a dark or a light editor background.
    /// They must not have a BaseDefinition on the XML editor's types ("xml name", "xml attribute", ...): that made
    /// the XML editor lose its colours and IntelliSense in every other XML file, e.g. .csproj (issue #11).
    /// </summary>
    internal static class XamlSchemeClassifications
    {
        public const string Prefix = "xamlpane.scheme.";

        public static readonly IReadOnlyDictionary<XamlTokenKind, string> Names = new Dictionary<XamlTokenKind, string>
        {
            [XamlTokenKind.Delimiter] = Prefix + "delimiter",
            [XamlTokenKind.Brace] = Prefix + "delimiter",
            [XamlTokenKind.Operator] = Prefix + "delimiter",
            [XamlTokenKind.ElementName] = Prefix + "element",
            [XamlTokenKind.Prefix] = Prefix + "prefix",
            [XamlTokenKind.PropertyName] = Prefix + "property",
            [XamlTokenKind.AttachedPropertyName] = Prefix + "attached",
            [XamlTokenKind.EventName] = Prefix + "event",
            [XamlTokenKind.Directive] = Prefix + "directive",
            [XamlTokenKind.Value] = Prefix + "value",
            [XamlTokenKind.Comment] = Prefix + "comment",
            [XamlTokenKind.ExtensionName] = Prefix + "extension",
            [XamlTokenKind.ParameterName] = Prefix + "parameter",
            [XamlTokenKind.ParameterValue] = Prefix + "parametervalue",
        };

#pragma warning disable CS0649, CS0169 // MEF reads these through reflection
        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "delimiter")]
        internal static ClassificationTypeDefinition? DelimiterType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "element")]
        internal static ClassificationTypeDefinition? ElementType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "prefix")]
        internal static ClassificationTypeDefinition? PrefixType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "property")]
        internal static ClassificationTypeDefinition? PropertyType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "attached")]
        internal static ClassificationTypeDefinition? AttachedType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "event")]
        internal static ClassificationTypeDefinition? EventType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "directive")]
        internal static ClassificationTypeDefinition? DirectiveType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "value")]
        internal static ClassificationTypeDefinition? ValueType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "comment")]
        internal static ClassificationTypeDefinition? CommentType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "extension")] [BaseDefinition("class name")]
        internal static ClassificationTypeDefinition? ExtensionType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "parameter")]
        internal static ClassificationTypeDefinition? ParameterType;

        [Export(typeof(ClassificationTypeDefinition))] [Name(Prefix + "parametervalue")]
        internal static ClassificationTypeDefinition? ParameterValueType;
#pragma warning restore CS0649, CS0169
    }

    /// <summary>The colour scheme in effect, and the editors to tell when it changes.</summary>
    internal static class XamlColorSchemeHost
    {
        private static readonly List<WeakReference<Action>> Listeners = new List<WeakReference<Action>>();
        private static readonly ConditionalWeakTable<IClassificationFormatMap, MapState> Maps = new ConditionalWeakTable<IClassificationFormatMap, MapState>();
        private static IClassificationFormatMap? _map;
        private static IClassificationTypeRegistryService? _registry;

        private sealed class MapState
        {
            public readonly HashSet<string> Added = new HashSet<string>();
            public XamlColorScheme Scheme;
            public bool? Dark;
            public bool Applying;
        }

        public static XamlColorScheme Scheme => XamlPanePackage.Options.ColorScheme;

        /// <summary>
        /// The colours given to the scheme's classification types. "Editor" uses Visual Studio's own XAML types, but
        /// those exist only once the WPF XAML tooling has loaded (opening a .xaml file); until then a document is
        /// coloured with the scheme's types in the "Classic" colours, which are the same as that editor's defaults.
        /// </summary>
        private static XamlColorScheme ColoursOf(XamlColorScheme scheme) => scheme == XamlColorScheme.Editor ? XamlColorScheme.Classic : scheme;

        /// <summary><paramref name="listener"/> is called (on the UI thread) when the scheme changes; held weakly.</summary>
        public static void Subscribe(Action listener)
        {
            lock (Listeners)
            {
                Listeners.RemoveAll(w => !w.TryGetTarget(out _));
                Listeners.Add(new WeakReference<Action>(listener));
            }
        }

        /// <summary>Called by the first XAML editor: remembers the editor's format map and colours the scheme's types.</summary>
        public static void Attach(IClassificationFormatMapService formats, IClassificationTypeRegistryService registry)
        {
            if (_map != null) return;
            _registry = registry;
            _map = formats.GetClassificationFormatMap("text");
            // A theme switch changes the background: the schemes have colours for dark and for light.
            _map.ClassificationFormatMappingChanged += (_, __) => Apply();
            Microsoft.VisualStudio.PlatformUI.VSColorTheme.ThemeChanged += _ => Apply();
            Apply();
        }

        /// <summary>The option changed (Tools > Options), or it is time to look at the theme again.</summary>
        public static void OnOptionsChanged()
        {
            Apply();
            Action[] listeners;
            lock (Listeners)
            {
                var live = new List<Action>();
                foreach (var weak in Listeners)
                {
                    if (weak.TryGetTarget(out var listener)) live.Add(listener);
                }
                listeners = live.ToArray();
            }
            foreach (var listener in listeners)
            {
                try { listener(); } catch (Exception) { /* an editor that is going away */ }
            }
        }

        private static bool IsDark(IClassificationFormatMap map)
        {
            // The editor background of the Visual Studio theme; the format map's own default background is not
            // always a solid colour, so it is only the fallback.
            try
            {
                var c = Microsoft.VisualStudio.PlatformUI.VSColorTheme.GetThemedColor(Microsoft.VisualStudio.PlatformUI.EnvironmentColors.ToolWindowBackgroundColorKey);
                return (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) < 128;
            }
            catch (Exception)
            {
                if (map.DefaultTextProperties.BackgroundBrush is SolidColorBrush brush)
                {
                    var c = brush.Color;
                    return (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) < 128;
                }
                return false;
            }
        }

        private static void Apply()
        {
            var map = _map;
            var registry = _registry;
            if (map == null || registry == null) return;
            var state = Maps.GetOrCreateValue(map);
            if (state.Applying) return; // our own changes raise ClassificationFormatMappingChanged
            var scheme = ColoursOf(Scheme);
            var dark = IsDark(map);
            if (state.Dark == dark && state.Scheme == scheme) return;
            state.Dark = dark;
            state.Scheme = scheme;
            var colors = XamlColorSchemes.Get(scheme, dark);

            state.Applying = true;
            try
            {
                map.BeginBatchUpdate();
                var done = new HashSet<string>();
                foreach (var pair in XamlSchemeClassifications.Names)
                {
                    if (!done.Add(pair.Value) || !colors.TryGetValue(pair.Key, out var hex)) continue;
                    var type = registry.GetClassificationType(pair.Value);
                    if (type == null) continue;
                    var color = (Color)ColorConverter.ConvertFromString(hex);
                    var properties = map.GetExplicitTextProperties(type).SetForeground(color);
                    // The first time at the top of the priority order, so that the scheme wins over the XML colours.
                    if (state.Added.Add(pair.Value)) map.AddExplicitTextProperties(type, properties);
                    else map.SetExplicitTextProperties(type, properties);
                }
            }
            finally
            {
                map.EndBatchUpdate();
                state.Applying = false;
            }
        }
    }
}
