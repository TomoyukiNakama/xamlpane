using XamlPane.Previewer;
using Xunit;

namespace XamlPane.Previewer.Tests;

public class OfficialTemplatesTests
{
    private const string Help = "  -f, --framework <net10.0|net11.0>   The target framework for the project.\n  --no-restore   If specified";

    [Theory]
    [InlineData("11.0.101\n", "net11.0")]
    [InlineData("10.0.404", "net10.0")]  // the template's default, net11.0, would not build
    [InlineData("12.0.100-preview.1", "net11.0")]
    [InlineData("8.0.428", null)]
    [InlineData("", null)]
    public void PickFramework_IsTheNewestTheSdkCanBuild(string sdk, string? expected) =>
        Assert.Equal(expected, OfficialTemplates.PickFramework(Help, sdk));

    [Fact]
    public void PickFramework_LeavesItToATemplateWithoutTheOption() =>
        Assert.Null(OfficialTemplates.PickFramework("Template options:\n  (No options)", "11.0.101"));

    [Fact]
    public void FindProjects_PutsTheSharedProjectFirst()
    {
        var root = Directory.CreateTempSubdirectory("xamlpane-templates-").FullName;
        try
        {
            foreach (var name in new[] { "My.App.Android", "My.App", "My.App.Desktop" })
            {
                Directory.CreateDirectory(Path.Combine(root, name));
                File.WriteAllText(Path.Combine(root, name, name + ".csproj"), "<Project />");
            }
            Assert.Equal(new[] { "My.App", "My.App.Android", "My.App.Desktop" },
                OfficialTemplates.FindProjects(root, "My.App").Select(Path.GetFileNameWithoutExtension));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
