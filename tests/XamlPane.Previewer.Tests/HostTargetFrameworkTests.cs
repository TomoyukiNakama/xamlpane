#nullable enable
using XamlPane.Previewer;
using Xunit;

namespace XamlPane.Previewer.Tests;

/// <summary>Which target framework of an app hosts the preview (issue #12: Android and multi-targeted apps).</summary>
public class HostTargetFrameworkTests
{
    [Theory]
    [InlineData("net10.0", true, true)]
    [InlineData("net48", true, true)]
    [InlineData("netcoreapp3.1", true, true)]
    [InlineData("net10.0-windows", true, true)]
    [InlineData("net10.0-windows10.0.19041.0", true, true)]
    [InlineData("net10.0-windows", false, false)]
    [InlineData("net10.0-android", true, false)]
    [InlineData("net10.0-android36.0", true, false)]
    [InlineData("net10.0-ios", true, false)]
    [InlineData("net10.0-maccatalyst", true, false)]
    [InlineData("net10.0-browser", true, false)]
    public void IsDesktop(string targetFramework, bool windows, bool expected) =>
        Assert.Equal(expected, HostTargetFramework.IsDesktop(targetFramework, windows));

    [Theory]
    [InlineData("net10.0", null, "net10.0")]
    [InlineData("net10.0-android", null, "net10.0-android")] // a single one is evaluated as it is
    [InlineData(null, "net10.0;net10.0-android", "net10.0")]
    [InlineData(null, "net10.0-android;net10.0", "net10.0")] // the desktop one, not the first one
    [InlineData(null, " net10.0-android ; net10.0-ios ; net10.0-windows ", "net10.0-windows")]
    [InlineData(null, "net10.0-android;net10.0-ios", "net10.0-android")]
    [InlineData(null, "", null)]
    public void Pick(string? targetFramework, string? targetFrameworks, string? expected) =>
        Assert.Equal(expected, HostTargetFramework.Pick(targetFramework, targetFrameworks, windows: true));

    [Fact]
    public void DeclaresExecutable()
    {
        Assert.True(HostTargetFramework.DeclaresExecutable("<OutputType>WinExe</OutputType>"));
        Assert.True(HostTargetFramework.DeclaresExecutable("<OutputType Condition=\"'$(TargetFramework)' == 'net10.0-android'\">Exe</OutputType>"));
        Assert.False(HostTargetFramework.DeclaresExecutable("<OutputType>Library</OutputType>"));
        Assert.False(HostTargetFramework.DeclaresExecutable(""));
    }

    [Fact]
    public void HasDesktopTarget_FromTheProjectFile()
    {
        Assert.False(HostTargetFramework.HasDesktopTarget("<TargetFramework>net10.0-android</TargetFramework>", true));
        Assert.True(HostTargetFramework.HasDesktopTarget("<TargetFrameworks>net10.0-android;net10.0</TargetFrameworks>", true));
        Assert.True(HostTargetFramework.HasDesktopTarget(
            "<TargetFrameworks>net10.0-android</TargetFrameworks>\n<TargetFrameworks Condition=\"$([MSBuild]::IsOSPlatform('windows'))\">$(TargetFrameworks);net10.0-windows</TargetFrameworks>",
            true) != false);
        Assert.Null(HostTargetFramework.HasDesktopTarget("<OutputType>Exe</OutputType>", true));
        Assert.Null(HostTargetFramework.HasDesktopTarget("<TargetFramework>$(AppTargetFramework)</TargetFramework>", true));
        Assert.Equal(new[] { "net10.0-android", "net10.0" },
            HostTargetFramework.WrittenTargetFrameworks("<TargetFramework>net10.0-android</TargetFramework><TargetFrameworks Condition=\"x\">net10.0;net10.0-android</TargetFrameworks>"));
    }

    [Fact]
    public void ReferencesAvalonia()
    {
        Assert.True(HostTargetFramework.ReferencesAvalonia("<PackageReference Include=\"Avalonia\" Version=\"12.2.1\" />"));
        Assert.True(HostTargetFramework.ReferencesAvalonia("<PackageReference Include=\"Avalonia.Android\" />"));
        Assert.False(HostTargetFramework.ReferencesAvalonia("<PackageReference Include=\"AvaloniaEdit\" />")); // a different package
        Assert.False(HostTargetFramework.ReferencesAvalonia("<PackageReference Include=\"Newtonsoft.Json\" />"));
    }

    [Fact]
    public void NoDesktopTargetMessage_NamesTheAppAndWhatToDo()
    {
        var message = HostTargetFramework.NoDesktopTargetMessage(new[] { "AppBaseUi (net10.0-android)" });
        Assert.Contains("AppBaseUi (net10.0-android)", message);
        Assert.Contains("net10.0;net10.0-android", message);
    }
}
