using System;
using System.Runtime.InteropServices;
using System.Threading;
using XamlPane.Services;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace XamlPane
{
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid(PackageGuidString)]
    [InstalledProductRegistration("XamlPane", "Unofficial live XAML previewer for Avalonia® apps. Avalonia is a registered trademark of AvaloniaUI OÜ.", "0.1.2")]
    // Open *.axaml with the core text editor + the XML language service (completion, outlining, validation).
    [ProvideLanguageExtension(XmlLanguageServiceGuid, ".axaml")]
    [ProvideLanguageExtension(XmlLanguageServiceGuid, ".paml")]
    // Lets Visual Studio find this assembly by name: the wizard of the project templates.
    [ProvideBindingPath]
    [ProvideOptionPage(typeof(PreviewerOptions), "XamlPane", "Previewer", 0, 0, true)]
    // Docked next to the Solution Explorer / Toolbox by default.
    [ProvideToolWindow(typeof(Language.XamlPaneOutlineToolWindow), Style = VsDockStyle.Tabbed, Window = "3ae79031-e1bc-11d0-8f78-00a0c9110057")]
    [ProvideToolWindow(typeof(Language.XamlPaneToolboxToolWindow), Style = VsDockStyle.Tabbed, Window = "b1e99781-ab81-11d0-b683-00aa00a3ee26")]
    [ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed class XamlPanePackage : AsyncPackage
    {
        public const string PackageGuidString = "3b8f6a52-1c4d-4e7a-9d2b-6f0e1a2c3d4e";
        public const string XmlLanguageServiceGuid = "{f6819a78-a205-47b5-be1c-675b3c7f0b8e}";

        private static XamlPanePackage? _instance;

        public static PreviewerOptions Options =>
            (PreviewerOptions?)_instance?.GetDialogPage(typeof(PreviewerOptions)) ?? PreviewerOptions.Defaults;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            _instance = this;
            BuildMonitor.Initialize(this);
            SolutionMonitor.Initialize(this);
            OutputLog.Write($"Package initialized (build events: {BuildMonitor.IsAdvised}, solution events: {SolutionMonitor.IsAdvised})");
        }

        /// <summary>Shows (creating it on first use) one of the package's tool windows.</summary>
        public static void ShowToolWindow(Type toolWindowType)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            EnsureLoaded();
            var window = _instance?.FindToolWindow(toolWindowType, 0, true);
            if (window?.Frame is IVsWindowFrame frame) Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(frame.Show());
            else OutputLog.Write("Could not create the tool window " + toolWindowType.Name);
        }

        /// <summary>Loads the package if needed (the editor margin can be created before the auto-load fires).</summary>
        public static void EnsureLoaded()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_instance != null) return;
            if (Package.GetGlobalService(typeof(SVsShell)) is IVsShell shell)
            {
                var guid = new Guid(PackageGuidString);
                var hr = shell.LoadPackage(ref guid, out var package);
                OutputLog.Write($"EnsureLoaded: LoadPackage hr=0x{hr:X8}, package={(package == null ? "null" : package.GetType().FullName)}, initialized={_instance != null}");
            }
            else
            {
                OutputLog.Write("EnsureLoaded: SVsShell is not available");
            }
        }
    }
}
