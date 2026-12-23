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

    [Fact]
    public void ClassificationTypes_AreNotBasedOnTheXmlEditorTypes()
    {
        var sources = Directory.EnumerateFiles(Path.Combine(RepoRoot, "src", "XamlPane.Vsix"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                        && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .ToList();
        Assert.NotEmpty(sources);
        var pattern = new Regex(@"BaseDefinition\(\s*""xml\b", RegexOptions.IgnoreCase);
        var found = sources
            .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, line, i)))
            .Where(x => pattern.IsMatch(x.line))
            .Select(x => $"{Path.GetRelativePath(RepoRoot, x.f)}:{x.i + 1}: {x.line.Trim()}")
            .ToList();
        Assert.True(found.Count == 0, "Based on an XML editor type:\n" + string.Join("\n", found));
    }
}
