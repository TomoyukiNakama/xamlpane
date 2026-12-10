using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using XamlPane.LanguageService;
using XamlPane.Services;

namespace XamlPane.Language
{
    /// <summary>
    /// Go to definition of a type or member that has no source in the solution (Avalonia, packages): finds the symbol
    /// in the compilation of the XAML file's project and lets the C# language service navigate to it, which shows
    /// metadata or decompiled source like F12 in C# does.
    /// </summary>
    internal static class MetadataNavigation
    {
        public static async Task<bool> TryGoToAsync(string xamlPath, DefinitionTarget target, CancellationToken cancellationToken = default)
        {
            if (target.TypeName == null) return false;
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!(Package.GetGlobalService(typeof(SComponentModel)) is IComponentModel components)) return false;
            var workspace = components.GetService<VisualStudioWorkspace>();
            if (workspace == null) return false;
            var projectPath = ProjectResolver.FindProjectOfFile(xamlPath)?.FilePath;

            var solution = workspace.CurrentSolution;
            var own = solution.Projects.Where(p => string.Equals(p.FilePath, projectPath, StringComparison.OrdinalIgnoreCase)).ToList();
            // The XAML file's project first (one Roslyn project per target framework), then the others of the solution.
            var candidates = own.Concat(solution.Projects.Where(p => !own.Contains(p) && p.Language == LanguageNames.CSharp));

            foreach (var project in candidates)
            {
                var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
                var type = compilation?.GetTypeByMetadataName(target.TypeName);
                if (type == null) continue;
                var symbol = target.Kind == DefinitionKind.Member && target.MemberName != null ? FindMember(type, target.MemberName) ?? type : type;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                OutputLog.Write(LogVerbosity.Debug, $"Go to definition of {symbol.ToDisplayString()} through {project.Name}");
                return await workspace.TryGoToDefinitionAsync(symbol, project, cancellationToken);
            }
            return false;
        }

        /// <summary>
        /// The member a XAML name refers to: the CLR property, event or enum value, else what an Avalonia property is
        /// made of (the XxxProperty field, the SetXxx accessor of an attached property).
        /// </summary>
        private static ISymbol? FindMember(INamedTypeSymbol type, string name)
        {
            foreach (var candidate in new[] { name, name + "Property", name + "Event", "Set" + name, "Get" + name })
            {
                for (var current = type; current != null; current = current.BaseType)
                {
                    var member = current.GetMembers(candidate).FirstOrDefault();
                    if (member != null) return member;
                }
            }
            return null;
        }
    }
}
