using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using EnvDTE;
using EnvDTE80;
using XamlPane.Previewer;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TemplateWizard;

namespace XamlPane.Services
{
    /// <summary>
    /// Behind the "XamlPane ... App" entries of the New Project dialog. They have no content of their own: the project is
    /// created by AvaloniaUI's <c>dotnet new</c> template, which Visual Studio itself does not list, and added to the
    /// solution. (Named in the .vstemplate files.)
    /// </summary>
    public sealed class OfficialTemplateWizard : IWizard
    {
        private IReadOnlyList<string> _projects = Array.Empty<string>();
        private string _directory = "";
        private DTE2? _dte;

        /// <summary>
        /// What dotnet says, written to the Output window once the UI thread is free again: writing needs the options,
        /// which are created on that thread, and it is the one that waits here.
        /// </summary>
        private readonly ConcurrentQueue<string> _log = new ConcurrentQueue<string>();

        public void RunStarted(object automationObject, Dictionary<string, string> replacements, WizardRunKind runKind, object[] customParams)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _dte = automationObject as DTE2;
            var template = replacements["$xamlpane_template$"];
            var name = replacements["$projectname$"];
            _directory = replacements["$destinationdirectory$"];
            var existed = Directory.Exists(_directory) && Directory.EnumerateFileSystemEntries(_directory).Any();
            try
            {
                if (existed && Directory.EnumerateFiles(_directory, "*.csproj", SearchOption.AllDirectories).Any())
                    throw new InvalidOperationException($"The folder already contains a project: {_directory}");
                Directory.CreateDirectory(_directory);
                var templates = new OfficialTemplates(_directory, _log.Enqueue);

                var installed = false;
                Wait("Looking for the Avalonia templates…", async ct => installed = await templates.IsInstalledAsync(template, ct).ConfigureAwait(false));
                if (!installed)
                {
                    var answer = VsShellUtilities.ShowMessageBox(ServiceProvider.GlobalProvider,
                        $"This uses the official project templates of AvaloniaUI, which are not installed on this computer yet.\n\nInstall the NuGet package {OfficialTemplates.Package} now?\n(dotnet new install {OfficialTemplates.Package})",
                        "XamlPane", OLEMSGICON.OLEMSGICON_QUERY, OLEMSGBUTTON.OLEMSGBUTTON_YESNO, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
                    if (answer != 6 /* IDYES */) throw new OperationCanceledException();
                    Wait("Installing the Avalonia templates…", ct => templates.InstallAsync(ct));
                }
                string[] Solutions() => Directory.GetFiles(_directory, "*.sln*");
                var solutions = Solutions();
                Wait($"Creating {name}…", async ct => _projects = await templates.CreateAsync(template, name, _directory, ct).ConfigureAwait(false));
                // The cross-platform template also writes a solution; the projects go into the one of Visual Studio.
                foreach (var solution in Solutions().Except(solutions)) File.Delete(solution);
                if (_projects.Count == 0) throw new InvalidOperationException("The template created no C# project.");
            }
            catch (Exception e)
            {
                if (!existed) TryDelete(_directory);
                if (!(e is OperationCanceledException))
                {
                    OutputLog.Write("New project failed: " + e);
                    VsShellUtilities.ShowMessageBox(ServiceProvider.GlobalProvider, e.Message, "XamlPane",
                        OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
                }
                throw new WizardBackoutException(); // back to the New Project dialog
            }
        }

        public void RunFinished()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_dte == null) return;
            var newSolution = _dte.Solution.Projects.Count == 0;
            foreach (var project in _projects)
            {
                try
                {
                    _dte.Solution.AddFromFile(project);
                }
                catch (Exception e)
                {
                    // e.g. the Android workload is missing: the other projects are still of use.
                    OutputLog.Write($"{Path.GetFileName(project)} was not added to the solution: {e.Message}");
                }
            }
            try
            {
                var desktop = _projects.FirstOrDefault(p => p.EndsWith(".Desktop.csproj", StringComparison.OrdinalIgnoreCase)) ?? _projects[0];
                foreach (Project project in _dte.Solution.Projects)
                {
                    // A solution that already had projects keeps its startup project.
                    if (newSolution && string.Equals(project.FullName, desktop, StringComparison.OrdinalIgnoreCase))
                        _dte.Solution.SolutionBuild.StartupProjects = project.UniqueName;
                }
                // Device projects are deployed to run them, as in the template's own solution.
                foreach (SolutionConfiguration configuration in _dte.Solution.SolutionBuild.SolutionConfigurations)
                {
                    foreach (SolutionContext context in configuration.SolutionContexts)
                    {
                        if (context.ProjectName.EndsWith(".Android.csproj", StringComparison.OrdinalIgnoreCase)
                            || context.ProjectName.EndsWith(".iOS.csproj", StringComparison.OrdinalIgnoreCase)) context.ShouldDeploy = true;
                    }
                }
            }
            catch (Exception e)
            {
                OutputLog.Write("Solution settings of the new project: " + e.Message);
            }
            // As other templates do, show the main view: this is also where the preview is.
            var view = new[] { "MainView.axaml", "MainWindow.axaml" }
                .SelectMany(f => Directory.GetFiles(_directory, f, SearchOption.AllDirectories)).FirstOrDefault();
            if (view != null) _dte.ItemOperations.OpenFile(view);
        }

        private void Wait(string message, Func<CancellationToken, System.Threading.Tasks.Task> action)
        {
            try
            {
                ThreadHelper.JoinableTaskFactory.Run(message, (progress, ct) => System.Threading.Tasks.Task.Run(() => action(ct), ct));
            }
            finally
            {
                while (_log.TryDequeue(out var line)) OutputLog.Write(line);
            }
        }

        private static void TryDelete(string directory)
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                OutputLog.Write("Could not remove " + directory + ": " + e.Message);
            }
        }

        public bool ShouldAddProjectItem(string filePath) => true;
        public void ProjectFinishedGenerating(Project project) { }
        public void ProjectItemFinishedGenerating(ProjectItem projectItem) { }
        public void BeforeOpeningFile(ProjectItem projectItem) { }
    }
}
