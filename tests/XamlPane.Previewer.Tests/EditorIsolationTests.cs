using System.Text.RegularExpressions;
using Xunit;

namespace XamlPane.Previewer.Tests;

/// <summary>
/// The Visual Studio extension must not change how other files are edited (issue #11). Its classification types
/// once had a BaseDefinition on the XML editor's types ("xml name", "xml attribute", ...), and with that every other
/// XML file, e.g. a .csproj, opened as plain text without colours or IntelliSense. The extension's sources are read
/// as text because the test project can't load the VS SDK assemblies.
/// </summary>
public class EditorIsolationTests
{
    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
            return dir!.FullName;
        }
    }

    private static List<string> Sources()
    {
        var sources = Directory.EnumerateFiles(Path.Combine(RepoRoot, "src", "XamlPane.Vsix"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                        && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .ToList();
        Assert.NotEmpty(sources);
        return sources;
    }

    [Fact]
    public void ClassificationTypes_AreNotBasedOnTheXmlEditorTypes()
    {
        var sources = Sources();
        var pattern = new Regex(@"BaseDefinition\(\s*""xml\b", RegexOptions.IgnoreCase);
        var found = sources
            .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, line, i)))
            .Where(x => pattern.IsMatch(x.line))
            .Select(x => $"{Path.GetRelativePath(RepoRoot, x.f)}:{x.i + 1}: {x.line.Trim()}")
            .ToList();
        Assert.True(found.Count == 0, "Based on an XML editor type:\n" + string.Join("\n", found));
    }

    /// <summary>
    /// The panes of a diff / compare view (Git changes, file comparison) scroll together; a margin on the editable side
    /// makes it shorter than the other side and the lines no longer face each other (issue #13). Every margin provider
    /// that implements the interface itself must leave diff views alone.
    /// </summary>
    [Fact]
    public void MarginProviders_SkipDiffViews()
    {
        var declaration = new Regex(@"class\s+(\w+)\s*:\s*IWpfTextViewMarginProvider\b");
        var providers = new List<string>();
        var missing = new List<string>();
        foreach (var file in Sources())
        {
            var text = File.ReadAllText(file);
            foreach (Match m in declaration.Matches(text))
            {
                var next = text.IndexOf(" class ", m.Index + m.Length, StringComparison.Ordinal);
                var body = next < 0 ? text.Substring(m.Index) : text.Substring(m.Index, next - m.Index);
                providers.Add(m.Groups[1].Value);
                if (!body.Contains("IsDiffView(")) missing.Add($"{Path.GetRelativePath(RepoRoot, file)}: {m.Groups[1].Value}");
            }
        }
        Assert.Contains("PreviewMarginProviderBase", providers);
        Assert.Contains("BreadcrumbMarginProvider", providers);
        Assert.True(missing.Count == 0, "Margin providers that also run in diff views:\n" + string.Join("\n", missing));
    }
}
