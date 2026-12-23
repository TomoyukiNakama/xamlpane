using System.Text.RegularExpressions;
using XamlPane.LanguageService;
using XamlPane.LanguageService.Metadata;
using XamlPane.Previewer;

namespace XamlPane.Server;

/// <summary>What the server knows about the project a XAML file belongs to.</summary>
internal sealed class DocumentContext
{
    public string XamlProject = "";
    public string HostProject = "";

    /// <summary>Path of the XAML file inside its project ("/Views/MainWindow.axaml"): the designer needs it.</summary>
    public string ProjectRelativePath = "";

    /// <summary>Designer host parameters; null when the host project could not be evaluated.</summary>
    public PreviewerParameters? Parameters;

    public string? Problem;

    /// <summary>The project to build when <see cref="Parameters"/> is null or its output is missing.</summary>
    public string? BuildCandidate;
}

/// <summary>
/// Finds projects without an IDE project system: *.csproj files under the workspace folders, the host application
/// through <see cref="HostProjectSelector"/>, and MSBuild properties through "dotnet msbuild -getProperty".
/// </summary>
internal sealed class Workspace
{
    private static readonly string[] SkippedDirectories = { "bin", "obj", "node_modules", ".git", ".vs", ".vscode" };
    private static readonly string[] HostProperties =
    {
        "AvaloniaPreviewerNetCoreToolPath", "AvaloniaPreviewerNetFullToolPath", "TargetDir", "TargetName", "TargetPath",
        "TargetFrameworkIdentifier", "TargetFramework", "TargetFrameworks",
    };

    private readonly Action<string> _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, Task<DocumentContext>> _contexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Stamp, XamlLanguageService Service, DocumentationProvider Docs)> _services = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _hostOverrides = new(StringComparer.OrdinalIgnoreCase);
    private List<string>? _projects;

    public Workspace(Action<string> log) => _log = log;

    /// <summary>Client settings (see <see cref="ServerSettings"/>).</summary>
    public ServerSettings Settings { get; } = new();

    public List<string> Roots { get; } = new();

    public static readonly XamlLanguageService EmptyService = new(XamlMetadata.Empty);

    /// <summary>Project directories: where go-to-definition looks for C# declarations.</summary>
    public IReadOnlyList<string> SourceDirectories => Projects.Select(p => Path.GetDirectoryName(p)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private List<string> Projects
    {
        get
        {
            lock (_lock) return _projects ??= FindProjects();
        }
    }

    /// <summary>Forget everything derived from project files (they changed, or a build finished).</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _projects = null;
            _contexts.Clear();
        }
    }

    private List<string> FindProjects()
    {
        var result = new List<string>();
        foreach (var root in Roots.Where(Directory.Exists))
        {
            var pending = new Stack<(string Dir, int Depth)>();
            pending.Push((root, 0));
            while (pending.Count > 0)
            {
                var (dir, depth) = pending.Pop();
                try
                {
                    result.AddRange(Directory.GetFiles(dir, "*.csproj"));
                    if (depth >= 8) continue;
                    foreach (var child in Directory.GetDirectories(dir))
                    {
                        if (!SkippedDirectories.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase)) pending.Push((child, depth + 1));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        return result;
    }

    /// <summary>The project file that contains <paramref name="filePath"/>: the nearest *.csproj above it.</summary>
    public static string? FindProjectOfFile(string filePath)
    {
        for (var dir = Path.GetDirectoryName(filePath); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            try
            {
                var project = Directory.GetFiles(dir, "*.csproj").FirstOrDefault();
                if (project != null) return project;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        return null;
    }

    public Task<DocumentContext> GetContextAsync(string filePath)
    {
        var xamlProject = FindProjectOfFile(filePath);
        var key = xamlProject ?? filePath;
        Task<DocumentContext> task;
        lock (_lock)
        {
            if (!_contexts.TryGetValue(key, out task!)) _contexts[key] = task = ResolveAsync(xamlProject);
        }
        return WithRelativePath(task, xamlProject, filePath);
    }

    private static async Task<DocumentContext> WithRelativePath(Task<DocumentContext> task, string? xamlProject, string filePath)
    {
        var shared = await task.ConfigureAwait(false);
        var relative = xamlProject == null ? Path.GetFileName(filePath) : Path.GetRelativePath(Path.GetDirectoryName(xamlProject)!, filePath);
        return new DocumentContext
        {
            XamlProject = shared.XamlProject,
            HostProject = shared.HostProject,
            Parameters = shared.Parameters,
            Problem = shared.Problem,
            BuildCandidate = shared.BuildCandidate,
            ProjectRelativePath = "/" + relative.Replace('\\', '/'),
        };
    }

    private async Task<DocumentContext> ResolveAsync(string? xamlProject)
    {
        var context = new DocumentContext();
        if (xamlProject == null)
        {
            context.Problem = "The file is not inside a C# project (no .csproj found above it).";
            return context;
        }
        context.XamlProject = xamlProject;
        try
        {
            var candidates = RankHosts(xamlProject);
            if (candidates.Count == 0)
            {
                var mobileOnly = AppsWithoutDesktopTarget();
                context.Problem = mobileOnly.Count > 0
                    ? HostTargetFramework.NoDesktopTargetMessage(mobileOnly)
                    : "No executable project referencing Avalonia was found in the workspace. The previewer needs an Avalonia application (OutputType Exe/WinExe) to host the XAML.";
                return context;
            }

            foreach (var candidate in candidates.Take(3))
            {
                var parameters = await ReadParametersAsync(candidate.FilePath, xamlProject).ConfigureAwait(false);
                if (parameters == null) continue;
                context.HostProject = candidate.FilePath;
                context.Parameters = parameters;
                _log($"{Path.GetFileName(xamlProject)}: host project {Path.GetFileName(candidate.FilePath)}, output {parameters.TargetDir}");
                return context;
            }
            context.BuildCandidate = candidates[0].FilePath;
            context.Problem = $"'{candidates[0].Name}' doesn't define the Avalonia previewer tool path. Make sure it references the Avalonia NuGet package and that packages are restored.";
        }
        catch (Exception ex)
        {
            context.Problem = "Reading the project failed: " + ex.Message;
            _log(context.Problem);
        }
        return context;
    }

    /// <summary>Applications that can host the documents of a project, best first (a chosen one before the others).</summary>
    private List<ProjectDescriptor> RankHosts(string xamlProject)
    {
        var all = Projects.ToList();
        if (!all.Contains(xamlProject, StringComparer.OrdinalIgnoreCase)) all.Add(xamlProject);
        var candidates = HostProjectSelector.Rank(all.Select(Describe).ToList(), xamlProject, null).ToList();
        string? chosen;
        lock (_lock) _hostOverrides.TryGetValue(xamlProject, out chosen);
        var index = chosen == null ? -1 : candidates.FindIndex(c => string.Equals(c.FilePath, chosen, StringComparison.OrdinalIgnoreCase));
        if (index > 0)
        {
            var item = candidates[index];
            candidates.RemoveAt(index);
            candidates.Insert(0, item);
        }
        return candidates;
    }

    /// <summary>The host applications a document can be previewed in.</summary>
    public IReadOnlyList<string> GetHostCandidates(string filePath)
    {
        var xamlProject = FindProjectOfFile(filePath);
        return xamlProject == null ? Array.Empty<string>() : RankHosts(xamlProject).Select(c => c.FilePath).ToList();
    }

    /// <summary>Makes <paramref name="hostProject"/> the host of the documents in the project of <paramref name="filePath"/>.</summary>
    public void SetHost(string filePath, string hostProject)
    {
        var xamlProject = FindProjectOfFile(filePath);
        if (xamlProject == null) return;
        lock (_lock)
        {
            if (_hostOverrides.TryGetValue(xamlProject, out var current) && string.Equals(current, hostProject, StringComparison.OrdinalIgnoreCase)) return;
            _hostOverrides[xamlProject] = hostProject;
            _contexts.Remove(xamlProject);
        }
    }

    /// <summary>Avalonia apps of the workspace built only for Android, iOS or the browser, as "Name (targets)".</summary>
    private List<string> AppsWithoutDesktopTarget()
    {
        var result = new List<string>();
        foreach (var file in Projects)
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (IOException)
            {
                continue;
            }
            if (HostTargetFramework.HasDesktopTarget(text) != false || !HostTargetFramework.ReferencesAvalonia(text)) continue;
            var frameworks = HostTargetFramework.WrittenTargetFrameworks(text);
            result.Add($"{Path.GetFileNameWithoutExtension(file)} ({string.Join(";", frameworks)})");
        }
        return result;
    }

    private static ProjectDescriptor Describe(string file)
    {
        var text = "";
        try
        {
            text = File.ReadAllText(file);
        }
        catch (IOException)
        {
        }
        var executable = Regex.IsMatch(text, @"<OutputType>\s*(Win)?Exe\s*</OutputType>", RegexOptions.IgnoreCase);
        return new ProjectDescriptor
        {
            FilePath = file,
            Name = Path.GetFileNameWithoutExtension(file),
            IsExecutable = executable,
            // Whether it really is an Avalonia app shows when its properties are read; a browser head is not a previewer host.
            // Only an app that can run here hosts the preview: not one built only for Android, iOS or the browser.
            UsesAvalonia = executable && text.IndexOf("Microsoft.NET.Sdk.WebAssembly", StringComparison.OrdinalIgnoreCase) < 0
                           && HostTargetFramework.HasDesktopTarget(text) != false,
            IsTestProject = text.IndexOf("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase) >= 0,
            ProjectReferences = HostProjectSelector.ReadProjectReferences(file),
        };
    }

    private async Task<PreviewerParameters?> ReadParametersAsync(string hostProject, string xamlProject)
    {
        var props = await ReadPropertiesAsync(hostProject, HostProperties).ConfigureAwait(false);
        string Get(string name) => props.TryGetValue(name, out var v) ? v : "";

        var runtime = PreviewerParameters.DetectRuntime(Get("TargetFrameworkIdentifier"), Get("TargetFramework"));
        var tool = Get(PreviewerParameters.PreviewerPathProperty(runtime));
        if (string.IsNullOrEmpty(tool) || string.IsNullOrEmpty(Get("TargetPath"))) return null;

        var xamlAssembly = Get("TargetPath");
        if (!string.Equals(hostProject, xamlProject, StringComparison.OrdinalIgnoreCase))
        {
            var own = await ReadPropertiesAsync(xamlProject, new[] { "TargetPath", "TargetFramework", "TargetFrameworks" }).ConfigureAwait(false);
            if (own.TryGetValue("TargetPath", out var path) && !string.IsNullOrEmpty(path)) xamlAssembly = path;
        }

        return new PreviewerParameters
        {
            Runtime = runtime,
            PreviewerPath = Path.GetFullPath(tool),
            TargetDir = Get("TargetDir"),
            TargetName = Get("TargetName"),
            TargetPath = Get("TargetPath"),
            XamlAssemblyPath = xamlAssembly,
            WorkingDirectory = Get("TargetDir"),
            ShadowCopyRoot = Settings.ShadowCopyFolder,
        };
    }

    /// <summary>
    /// Evaluated properties; a multi-targeted project is evaluated for its first desktop target framework (one that
    /// runs here, e.g. net10.0 rather than net10.0-android), or its first one when it has none.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, string>> ReadPropertiesAsync(string project, IEnumerable<string> names)
    {
        var all = names.Concat(new[] { "TargetFramework", "TargetFrameworks" }).Distinct().ToList();
        var props = await MsBuildPropertyReader.ReadAsync(project, all, null, CancellationToken.None).ConfigureAwait(false);
        if (props.TryGetValue("TargetPath", out var targetPath) && !string.IsNullOrEmpty(targetPath)) return props;
        var picked = HostTargetFramework.Pick(null, props.TryGetValue("TargetFrameworks", out var f) ? f : "");
        if (picked == null) return props;
        return await MsBuildPropertyReader.ReadAsync(project, all, new Dictionary<string, string> { ["TargetFramework"] = picked }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The language service for the host application's output directory (reloaded when its assemblies change).</summary>
    public (XamlLanguageService Service, DocumentationProvider? Docs) GetService(DocumentContext context)
    {
        var directory = context.Parameters?.TargetDir;
        if (string.IsNullOrEmpty(directory)) return (EmptyService, null);
        var stamp = MetadataLoader.GetStamp(directory);
        lock (_services)
        {
            if (_services.TryGetValue(directory, out var cached) && cached.Stamp == stamp) return (cached.Service, cached.Docs);
            var metadata = MetadataLoader.Load(directory);
            if (!metadata.Types.Any())
            {
                _log($"No assemblies in {directory} yet: build the project for XAML completion.");
                return (EmptyService, null);
            }
            var service = new XamlLanguageService(metadata) { StyledElsewhere = new ProjectStyleScanner(SourceDirectories).Get };
            var docs = DocumentationProvider.For(metadata);
            _services[directory] = (stamp, service, docs);
            _log($"XAML metadata loaded from {directory} ({metadata.Types.Count()} types)");
            return (service, docs);
        }
    }
}

/// <summary>Settings the client sends with "initialize" (initializationOptions) and "xamlpane/configuration".</summary>
internal sealed class ServerSettings
{
    public bool Diagnostics = true;
    public bool StyleIndicators = true;

    /// <summary>Frames per second forwarded to the client; 0 = no limit.</summary>
    public int FpsLimit;

    /// <summary>Run the preview host from a copy of the output directory, so that the preview never locks a build.</summary>
    public bool ShadowCopy = true;

    /// <summary>Build the host application when the preview needs it and it was not built yet.</summary>
    public bool AutoBuild = true;

    /// <summary>The client knows the semantic token types "xamlElement", "xamlProperty"... (else standard types are used).</summary>
    public bool OwnTokenTypes;

    /// <summary>
    /// A client command taking (uri, line, character) that puts the caret there; null when the client has none.
    /// Used for links inside one document, which the generic "location" of a link does not always follow.
    /// </summary>
    public string? RevealCommand;

    /// <summary>Parent folder of the shadow copies (environment variables expanded); null = %TEMP%.</summary>
    public string? ShadowCopyFolder;


    public string[] ThemeTags = { "Window", "UserControl" };
    public string? LightThemeStyle;
    public string? DarkThemeStyle;

    public void Apply(System.Text.Json.Nodes.JsonObject? o)
    {
        if (o == null) return;
        bool? Bool(string name) => o[name] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        string? Text(string name) => o[name] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var t) ? t : null;
        Diagnostics = Bool("diagnostics") ?? Diagnostics;
        StyleIndicators = Bool("styleIndicators") ?? StyleIndicators;
        ShadowCopy = Bool("shadowCopy") ?? ShadowCopy;
        AutoBuild = Bool("autoBuild") ?? AutoBuild;
        OwnTokenTypes = Bool("xamlTokenTypes") ?? OwnTokenTypes;
        if (o.ContainsKey("revealCommand")) RevealCommand = string.IsNullOrWhiteSpace(Text("revealCommand")) ? null : Text("revealCommand");
        if (o.ContainsKey("shadowCopyFolder")) ShadowCopyFolder = string.IsNullOrWhiteSpace(Text("shadowCopyFolder")) ? null : Text("shadowCopyFolder");
        if (o["fpsLimit"] is System.Text.Json.Nodes.JsonValue fps && fps.TryGetValue<double>(out var limit)) FpsLimit = Math.Max(0, (int)limit);
        if (Text("themeTags") is string tags)
        {
            var list = tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (list.Length > 0) ThemeTags = list;
        }
        if (o.ContainsKey("lightThemeStyle")) LightThemeStyle = string.IsNullOrWhiteSpace(Text("lightThemeStyle")) ? null : Text("lightThemeStyle");
        if (o.ContainsKey("darkThemeStyle")) DarkThemeStyle = string.IsNullOrWhiteSpace(Text("darkThemeStyle")) ? null : Text("darkThemeStyle");
    }

    public ThemeInjectionSettings Theme(PreviewerTheme theme) => new()
    {
        Theme = theme,
        ApplicableTags = ThemeTags,
        LightThemeStyle = LightThemeStyle ?? ThemeInjectionSettings.DefaultLightThemeStyle,
        DarkThemeStyle = DarkThemeStyle ?? ThemeInjectionSettings.DefaultDarkThemeStyle,
    };
}
