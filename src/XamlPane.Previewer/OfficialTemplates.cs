using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace XamlPane.Previewer
{
    /// <summary>
    /// Creates projects with AvaloniaUI's own <c>dotnet new</c> templates (the NuGet package Avalonia.Templates). Since
    /// 12.1.1 its C# templates are hidden in Visual Studio; on the command line, which is what this uses, they work.
    /// </summary>
    public sealed class OfficialTemplates
    {
        public const string Package = "Avalonia.Templates";

        private readonly string _workingDirectory;
        private readonly Action<string> _log;

        /// <param name="workingDirectory">An existing folder at or above the new project: a global.json there chooses the SDK.</param>
        /// <param name="log">Gets the commands and their output.</param>
        public OfficialTemplates(string workingDirectory, Action<string> log)
        {
            _workingDirectory = workingDirectory;
            _log = log;
        }

        /// <summary>Is the template (e.g. "avalonia.xplat") installed for this user?</summary>
        public async Task<bool> IsInstalledAsync(string template, CancellationToken ct = default) =>
            (await RunAsync(ct, "new", "list", template, "--language", "C#").ConfigureAwait(false)).ExitCode == 0;

        /// <summary>Downloads the template package from the user's NuGet sources.</summary>
        public async Task InstallAsync(CancellationToken ct = default) =>
            Check(await RunAsync(ct, "new", "install", Package).ConfigureAwait(false), "The official templates could not be installed");

        /// <summary>Creates the project(s) in a folder; returns the project files, the one the others refer to first.</summary>
        public async Task<IReadOnlyList<string>> CreateAsync(string template, string name, string directory, CancellationToken ct = default)
        {
            var version = await RunAsync(ct, "--version").ConfigureAwait(false);
            Check(version, "The .NET SDK was not found");
            var help = (await RunAsync(ct, "new", template, "--language", "C#", "--help").ConfigureAwait(false)).Output;

            var args = new List<string> { "new", template, "--language", "C#", "--name", name, "--output", directory };
            if (PickFramework(help, version.Output) is string framework) args.AddRange(new[] { "--framework", framework });
            if (help.Contains("--no-restore")) args.Add("--no-restore"); // the IDE restores what it opens
            Check(await RunAsync(ct, args.ToArray()).ConfigureAwait(false), "The project could not be created");
            return FindProjects(directory, name);
        }

        /// <summary>
        /// The newest framework the template offers that the SDK can build: the template's default is the newest one it
        /// knows, also with an older SDK. null = leave it to the template.
        /// </summary>
        internal static string? PickFramework(string help, string sdkVersion)
        {
            var sdk = Regex.Match(sdkVersion, @"^\s*(\d+)\.", RegexOptions.Multiline);
            var option = Regex.Match(help, @"--framework\s+<([^>]+)>");
            if (!sdk.Success || !option.Success) return null;
            var major = int.Parse(sdk.Groups[1].Value);
            return option.Groups[1].Value.Split('|').Select(f => (Name: f.Trim(), Version: Regex.Match(f.Trim(), @"^net(\d+)\.0$")))
                .Where(f => f.Version.Success && int.Parse(f.Version.Groups[1].Value) <= major)
                .OrderByDescending(f => int.Parse(f.Version.Groups[1].Value)).Select(f => f.Name).FirstOrDefault();
        }

        internal static IReadOnlyList<string> FindProjects(string directory, string name) =>
            Directory.GetFiles(directory, "*.csproj", SearchOption.AllDirectories)
                .OrderBy(p => !string.Equals(Path.GetFileNameWithoutExtension(p), name, StringComparison.OrdinalIgnoreCase))
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

        private static void Check((int ExitCode, string Output) result, string what)
        {
            if (result.ExitCode != 0) throw new InvalidOperationException($"{what} (exit code {result.ExitCode}).\n\n{result.Output.Trim()}");
        }

        private async Task<(int ExitCode, string Output)> RunAsync(CancellationToken ct, params string[] args)
        {
            ct.ThrowIfCancellationRequested();
            var arguments = string.Join(" ", args.Select(PreviewerProcess.QuoteArgument));
            var psi = new ProcessStartInfo(PreviewerProcess.FindDotNetHost(), arguments)
            {
                WorkingDirectory = _workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            // When called from inside devenv.exe, these point at Visual Studio's MSBuild and confuse the SDK resolver.
            foreach (var variable in new[] { "MSBuildExtensionsPath", "MSBUILD_EXE_PATH", "MSBuildSDKsPath", "MSBuildLoadMicrosoftTargetsReadOnly" })
                psi.EnvironmentVariables.Remove(variable);
            psi.EnvironmentVariables["DOTNET_CLI_UI_LANGUAGE"] = "en"; // the help is parsed
            psi.EnvironmentVariables["DOTNET_NOLOGO"] = "1";

            _log("> dotnet " + arguments);
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("dotnet could not be started.");
            using var registration = ct.Register(() => PreviewerProcess.KillTree(process));
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await Task.Run(() => process.WaitForExit()).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var output = await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false);
            if (!args.Contains("--help")) _log(output.Trim());
            return (process.ExitCode, output);
        }
    }
}
