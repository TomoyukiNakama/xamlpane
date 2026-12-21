using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace XamlPane.Previewer.Tests;

/// <summary>
/// "Avalonia" is a registered trademark of AvaloniaUI OÜ. Its guidelines (https://avaloniaui.net/legal/trademark)
/// require written approval to use it in a name or identifier, so nothing XamlPane ships is named or tagged with it:
/// names, tags, keywords, categories, default names, snippet titles and shortcuts, extension identities. Descriptive
/// text ("an application for Avalonia®") is fair use and is not checked here. See CLAUDE.md.
/// </summary>
public class TrademarkTests
{
    private const string Mark = "avalonia";
    private static readonly XNamespace Vst = "http://schemas.microsoft.com/developer/vstemplate/2005";
    private static readonly XNamespace Snip = "http://schemas.microsoft.com/VisualStudio/2005/CodeSnippet";
    private static readonly XNamespace Vsx = "http://schemas.microsoft.com/developer/vsx-schema/2011";

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
            return dir!.FullName;
        }
    }

    private static string Vsix => Path.Combine(RepoRoot, "src", "XamlPane.Vsix");

    private static bool HasMark(string? value) => value != null && value.Contains(Mark, StringComparison.OrdinalIgnoreCase);

    private static string Relative(string path) => Path.GetRelativePath(RepoRoot, path).Replace('\\', '/');

    [Fact]
    public void VisualStudioTemplates_NamesAndTags()
    {
        // Elements a user sees as a name or picks in a filter; <Description> may describe what the template creates.
        string[] named = { "Name", "DefaultName", "LanguageTag", "PlatformTag", "ProjectTypeTag" };
        var files = Directory.GetFiles(Path.Combine(Vsix, "Templates"), "*.vstemplate", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        var found = files
            .SelectMany(f => XDocument.Load(f).Descendants().Where(e => e.Name.Namespace == Vst && named.Contains(e.Name.LocalName))
                .Where(e => HasMark(e.Value))
                .Select(e => $"{Relative(f)}: <{e.Name.LocalName}>{e.Value}"))
            .ToList();
        Assert.True(found.Count == 0, "The Avalonia trademark in template names or tags:\n" + string.Join("\n", found));
    }

    [Fact]
    public void Snippets_TitlesAndShortcuts()
    {
        var files = Directory.GetFiles(Path.Combine(Vsix, "Templates", "Snippets"), "*.snippet", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        var found = files
            .SelectMany(f => XDocument.Load(f).Descendants().Where(e => e.Name == Snip + "Title" || e.Name == Snip + "Shortcut")
                .Where(e => HasMark(e.Value))
                .Select(e => $"{Relative(f)}: <{e.Name.LocalName}>{e.Value}"))
            .ToList();
        Assert.True(found.Count == 0, "The Avalonia trademark in snippet titles or shortcuts:\n" + string.Join("\n", found));
    }

    [Fact]
    public void VisualStudioExtension_IdentityNameAndTags()
    {
        var manifest = XDocument.Load(Path.Combine(Vsix, "source.extension.vsixmanifest"));
        var metadata = manifest.Root!.Element(Vsx + "Metadata")!;
        var values = new Dictionary<string, string?>
        {
            ["Identity Id"] = metadata.Element(Vsx + "Identity")?.Attribute("Id")?.Value,
            ["Identity Publisher"] = metadata.Element(Vsx + "Identity")?.Attribute("Publisher")?.Value,
            ["DisplayName"] = metadata.Element(Vsx + "DisplayName")?.Value,
            ["Tags"] = metadata.Element(Vsx + "Tags")?.Value,
        };
        using (var publish = JsonDocument.Parse(File.ReadAllText(Path.Combine(Vsix, "publishManifest.json"))))
        {
            var root = publish.RootElement;
            values["publishManifest internalName"] = root.GetProperty("identity").GetProperty("internalName").GetString();
            values["publishManifest publisher"] = root.GetProperty("publisher").GetString();
            values["publishManifest categories"] = string.Join(", ", root.GetProperty("categories").EnumerateArray().Select(c => c.GetString()));
        }
        Assert.Equal("XamlPane", values["DisplayName"]);
        var found = values.Where(v => HasMark(v.Value)).Select(v => $"{v.Key}: {v.Value}").ToList();
        Assert.True(found.Count == 0, "The Avalonia trademark in the extension's identity, name or tags:\n" + string.Join("\n", found));
    }

    [Fact]
    public void VsCodeExtension_NamesKeywordsAndContributions()
    {
        using var package = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot, "vscode", "package.json")));
        var root = package.RootElement;
        var found = new List<string>();
        foreach (var field in new[] { "name", "displayName", "publisher" })
        {
            var value = root.GetProperty(field).GetString();
            if (HasMark(value)) found.Add($"{field}: {value}");
        }
        foreach (var field in new[] { "keywords", "categories" })
            foreach (var item in root.GetProperty(field).EnumerateArray())
                if (HasMark(item.GetString())) found.Add($"{field}: {item.GetString()}");
        // Commands, views, settings, languages...: every name, id and title, but not the descriptive texts.
        Walk(root.GetProperty("contributes"), "contributes", found);
        Assert.True(found.Count == 0, "The Avalonia trademark in the VS Code extension's names:\n" + string.Join("\n", found));
    }

    private static readonly HashSet<string> DescriptiveKeys = new(StringComparer.Ordinal)
    {
        "description", "markdownDescription", "enumDescriptions", "markdownEnumDescriptions", "deprecationMessage",
        "markdownDeprecationMessage", "contents", // walkthrough / views-welcome text
    };

    private static void Walk(JsonElement element, string path, List<string> found)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (HasMark(property.Name)) found.Add($"{path}: key {property.Name}");
                    if (!DescriptiveKeys.Contains(property.Name)) Walk(property.Value, path + "." + property.Name, found);
                }
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray()) Walk(item, $"{path}[{index++}]", found);
                break;
            case JsonValueKind.String:
                if (HasMark(element.GetString())) found.Add($"{path}: {element.GetString()}");
                break;
        }
    }
}
