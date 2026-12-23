using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace XamlPane.Previewer
{
    /// <summary>
    /// Which target framework of an application the preview host can run. The host runs the app on this computer, so
    /// only desktop target frameworks qualify: "net10.0", "net48", and "net10.0-windows" on Windows. Android, iOS,
    /// browser and other platform target frameworks don't (issue #12).
    /// </summary>
    public static class HostTargetFramework
    {
        private static readonly Regex PackageReferenceRegex =
            new Regex("<PackageReference\\s+Include\\s*=\\s*\"Avalonia(\\.[A-Za-z.]+)?\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Splits a TargetFrameworks value ("net10.0;net10.0-android").</summary>
        public static IReadOnlyList<string> Split(string? targetFrameworks) =>
            (targetFrameworks ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .ToList();

        /// <summary>The platform part of a target framework, without its version: "android" for "net10.0-android36.0"; "" for none.</summary>
        public static string Platform(string targetFramework)
        {
            var dash = targetFramework.IndexOf('-');
            if (dash < 0) return "";
            return new string(targetFramework.Substring(dash + 1).TakeWhile(char.IsLetter).ToArray()).ToLowerInvariant();
        }

        /// <summary>Whether an app built for <paramref name="targetFramework"/> can run on this computer.</summary>
        public static bool IsDesktop(string targetFramework) => IsDesktop(targetFramework, RuntimeInformation.IsOSPlatform(OSPlatform.Windows));

        public static bool IsDesktop(string targetFramework, bool windows)
        {
            var platform = Platform(targetFramework);
            return platform.Length == 0 || (windows && platform == "windows");
        }

        /// <summary>
        /// The target framework to run: <paramref name="targetFramework"/> when the project has a single one (whatever it
        /// is), otherwise the first desktop one of <paramref name="targetFrameworks"/>, or its first one when none is.
        /// </summary>
        public static string? Pick(string? targetFramework, string? targetFrameworks) =>
            Pick(targetFramework, targetFrameworks, RuntimeInformation.IsOSPlatform(OSPlatform.Windows));

        public static string? Pick(string? targetFramework, string? targetFrameworks, bool windows)
        {
            if (!string.IsNullOrEmpty(targetFramework)) return targetFramework;
            var all = Split(targetFrameworks);
            return all.FirstOrDefault(t => IsDesktop(t, windows)) ?? all.FirstOrDefault();
        }

        private static readonly Regex TargetFrameworkElementRegex =
            new Regex(@"<TargetFrameworks?(\s[^>]*)?>([^<]*)</TargetFrameworks?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>The target frameworks written in a project file (TargetFramework and TargetFrameworks elements, conditional ones too).</summary>
        public static IReadOnlyList<string> WrittenTargetFrameworks(string projectText) =>
            TargetFrameworkElementRegex.Matches(projectText ?? "").Cast<Match>()
                .SelectMany(m => Split(m.Groups[2].Value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>
        /// Whether the target frameworks written in a project file include one that runs on this computer; null when the
        /// file doesn't say (none written, e.g. they come from Directory.Build.props, or set from MSBuild properties).
        /// </summary>
        public static bool? HasDesktopTarget(string projectText) => HasDesktopTarget(projectText, RuntimeInformation.IsOSPlatform(OSPlatform.Windows));

        public static bool? HasDesktopTarget(string projectText, bool windows)
        {
            var frameworks = WrittenTargetFrameworks(projectText);
            if (frameworks.Count == 0 || frameworks.Any(f => f.IndexOf("$(", StringComparison.Ordinal) >= 0)) return null;
            return frameworks.Any(t => IsDesktop(t, windows));
        }

        private static readonly Regex ExecutableRegex =
            new Regex(@"<OutputType(\s[^>]*)?>\s*(Win)?Exe\s*</OutputType>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Whether the project file sets OutputType Exe or WinExe (for some target framework at least).</summary>
        public static bool DeclaresExecutable(string projectText) => ExecutableRegex.IsMatch(projectText ?? "");

        /// <summary>Whether the project file itself references an Avalonia package (PackageReference Include="Avalonia...").</summary>
        public static bool ReferencesAvalonia(string projectText) => PackageReferenceRegex.IsMatch(projectText ?? "");

        /// <summary>
        /// The explanation shown when the only Avalonia apps found are built for Android, iOS or the browser, e.g.
        /// "AppBaseUi (net10.0-android)".
        /// </summary>
        public static string NoDesktopTargetMessage(IEnumerable<string> appsWithTargets) =>
            "The Avalonia app " + string.Join(", ", appsWithTargets) + " can't run on this computer, so it can't host the preview: " +
            "the previewer runs the app on the desktop. Add a desktop target framework to it " +
            "(e.g. <TargetFrameworks>net10.0;net10.0-android</TargetFrameworks>) or add a desktop project that references it, " +
            "like the Desktop project of the cross-platform template.";
    }
}
