using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using XamlPane.Previewer.Protocol;
using XamlPane.Previewer.Wire;

namespace XamlPane.Previewer
{
    /// <summary>A device size the design can be previewed at (logical pixels, portrait for handhelds).</summary>
    public sealed class FormFactor
    {
        private FormFactor(string name, DesignSize? size, bool touch)
        {
            Name = name;
            Size = size;
            Touch = touch;
        }

        public string Name { get; }

        /// <summary>null = the document's own design size.</summary>
        public DesignSize? Size { get; }

        /// <summary>Used with fingers: the size of touch targets is checked.</summary>
        public bool Touch { get; }

        public static readonly IReadOnlyList<FormFactor> All = new[]
        {
            new FormFactor("Design size", null, false),
            new FormFactor("Small phone", new DesignSize(360, 640), true),
            new FormFactor("Phone", new DesignSize(390, 844), true),
            new FormFactor("Tablet", new DesignSize(820, 1180), true),
            new FormFactor("720p", new DesignSize(1280, 720), false),
            new FormFactor("1080p", new DesignSize(1920, 1080), false),
            new FormFactor("4K", new DesignSize(3840, 2160), false),
        };
    }

    /// <summary>One set of conditions a document is shown under.</summary>
    public sealed class PreviewVariant
    {
        public PreviewVariant(PreviewerTheme theme, FormFactor formFactor, double textScale = 1, string? culture = null)
        {
            Theme = theme;
            FormFactor = formFactor;
            TextScale = textScale;
            Culture = culture;
        }

        public PreviewerTheme Theme { get; }
        public FormFactor FormFactor { get; }
        public double TextScale { get; }

        /// <summary>null = the machine's language.</summary>
        public string? Culture { get; }

        /// <summary>"Phone · Dark", "Phone · Light · text 150%", "Phone · Light · ja".</summary>
        public string Name => string.Join(" · ", new[]
        {
            FormFactor.Name,
            Theme == PreviewerTheme.None ? null : Theme.ToString(),
            TextScale == 1 ? null : $"text {TextScale * 100:0}%",
            Culture,
        }.Where(p => p != null));
    }

    /// <summary>
    /// Which conditions the Variants view shows. Every theme is combined with every size; large text and the languages
    /// are shown for every size in the first theme only (everything with everything would be too much to look at).
    /// </summary>
    public sealed class VariantSelection
    {
        public const double LargeTextScale = 1.5;

        public List<PreviewerTheme> Themes { get; } = new List<PreviewerTheme>();

        /// <summary>Names of <see cref="FormFactor.All"/>.</summary>
        public List<string> Sizes { get; } = new List<string>();

        public bool LargeText { get; set; }
        public List<string> Cultures { get; } = new List<string>();

        public static VariantSelection Default => Parse("Light,Dark;Design size,Phone,Tablet;large;");

        public IReadOnlyList<PreviewVariant> Create()
        {
            var sizes = FormFactor.All.Where(f => Sizes.Contains(f.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            if (sizes.Count == 0) sizes.Add(FormFactor.All[0]);
            var themes = Themes.Count > 0 ? Themes : new List<PreviewerTheme> { PreviewerTheme.None };
            var result = new List<PreviewVariant>();
            foreach (var theme in themes) result.AddRange(sizes.Select(s => new PreviewVariant(theme, s)));
            if (LargeText) result.AddRange(sizes.Select(s => new PreviewVariant(themes[0], s, LargeTextScale)));
            foreach (var culture in Cultures) result.AddRange(sizes.Select(s => new PreviewVariant(themes[0], s, 1, culture)));
            return result;
        }

        /// <summary>For the settings: "themes;sizes;large;languages", lists separated by commas.</summary>
        public override string ToString() =>
            $"{string.Join(",", Themes)};{string.Join(",", Sizes)};{(LargeText ? "large" : "")};{string.Join(",", Cultures)}";

        public static VariantSelection Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return Default;
            var parts = text!.Split(';');
            string[] Items(int index) => index < parts.Length
                ? parts[index].Split(',').Select(i => i.Trim()).Where(i => i.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                : Array.Empty<string>();
            var selection = new VariantSelection { LargeText = Items(2).Contains("large", StringComparer.OrdinalIgnoreCase) };
            foreach (var item in Items(0))
                if (Enum.TryParse<PreviewerTheme>(item, true, out var theme) && theme != PreviewerTheme.None) selection.Themes.Add(theme);
            selection.Sizes.AddRange(Items(1).Where(i => FormFactor.All.Any(f => string.Equals(f.Name, i, StringComparison.OrdinalIgnoreCase))));
            selection.Cultures.AddRange(Items(3));
            return selection;
        }
    }

    /// <summary>The languages an application has resources for: the satellite assemblies in its output folder.</summary>
    public static class SatelliteCultures
    {
        public static IReadOnlyList<string> Find(PreviewerParameters parameters)
        {
            try
            {
                var names = new[] { parameters.TargetPath, parameters.XamlAssemblyPath }
                    .Where(p => !string.IsNullOrEmpty(p)).Select(p => Path.GetFileNameWithoutExtension(p) + ".resources.dll").Distinct().ToList();
                var directory = Path.GetDirectoryName(parameters.TargetPath);
                if (directory == null || !Directory.Exists(directory)) return Array.Empty<string>();
                return Directory.GetDirectories(directory).Where(d => names.Any(n => File.Exists(Path.Combine(d, n))))
                    .Select(d => Path.GetFileName(d)).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return Array.Empty<string>();
            }
        }
    }

    /// <summary>Something the layout checks found in one variant.</summary>
    public sealed class VariantIssue
    {
        public LayoutIssueKind Kind { get; set; }

        /// <summary>The element's start tag in the sent XAML; line 0: the root element, -1: not known.</summary>
        public int Line { get; set; }
        public int Column { get; set; }

        /// <summary>The element's start tag in the document; null if it is not known.</summary>
        public int? Offset { get; set; }

        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public string Message { get; set; } = "";
    }

    public sealed class VariantResult
    {
        public VariantResult(PreviewVariant variant, int requestId, int index)
        {
            Variant = variant;
            RequestId = requestId;
            Index = index;
        }

        public PreviewVariant Variant { get; }
        public int RequestId { get; }
        public int Index { get; }

        /// <summary>The picture; null when the document could not be loaded under these conditions (<see cref="Error"/>).</summary>
        public FrameMessage? Frame { get; set; }

        public string? Error { get; set; }

        /// <summary>Size of the view in logical pixels.</summary>
        public double Width { get; set; }
        public double Height { get; set; }

        public List<VariantIssue> Issues { get; } = new List<VariantIssue>();
    }

    /// <summary>A problem of one element, with every variant it was found in.</summary>
    public sealed class LayoutFinding
    {
        public string Code { get; set; } = "";
        public bool IsWarning { get; set; }
        public int Offset { get; set; }
        public string Message { get; set; } = "";
    }

    public static class LayoutChecks
    {
        public static string Code(LayoutIssueKind kind) => "XP0" + (21 + (int)kind);

        /// <summary>Lost or unreadable content is a warning, the recommendations are not.</summary>
        public static bool IsWarning(LayoutIssueKind kind) =>
            kind == LayoutIssueKind.TextCut || kind == LayoutIssueKind.Outside || kind == LayoutIssueKind.Overlap;

        /// <summary>
        /// Where an offset of <paramref name="from"/> is in the edited text <paramref name="to"/>; null when it is inside
        /// what was changed (one changed range between a common start and a common end is assumed).
        /// </summary>
        public static int? Follow(string from, string to, int offset)
        {
            if (string.Equals(from, to, StringComparison.Ordinal)) return offset;
            var shorter = Math.Min(from.Length, to.Length);
            var start = 0;
            while (start < shorter && from[start] == to[start]) start++;
            if (offset + 1 < start) return offset; // (a common '<' alone does not make it the same element)
            var end = 0;
            while (end < shorter - start && from[from.Length - 1 - end] == to[to.Length - 1 - end]) end++;
            return offset >= from.Length - end ? offset + to.Length - from.Length : (int?)null;
        }

        /// <summary>The issues of all variants for the editor: one per element and kind, naming the variants.</summary>
        public static List<LayoutFinding> Merge(IEnumerable<VariantResult> results)
        {
            return results.OrderBy(r => r.Index).SelectMany(r => r.Issues.Where(i => i.Offset != null).Select(i => (Result: r, Issue: i)))
                .GroupBy(p => (p.Issue.Offset, p.Issue.Kind))
                .Select(g =>
                {
                    var names = g.Select(p => p.Result.Variant.Name).Distinct().ToList();
                    var shown = string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3} more" : "");
                    return new LayoutFinding
                    {
                        Code = Code(g.Key.Kind),
                        IsWarning = IsWarning(g.Key.Kind),
                        Offset = g.Key.Offset!.Value,
                        Message = $"{g.First().Issue.Message} [{shown}]",
                    };
                }).OrderBy(f => f.Offset).ToList();
        }
    }
}
