using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace XamlPane.PreviewHost
{
    /// <summary>A rendered preview: premultiplied 32-bit pixels.</summary>
    internal sealed class RenderedFrame
    {
        public int Width;
        public int Height;
        public int Stride;
        /// <summary>The scaling the frame was rendered at: <see cref="RequestedScaling"/>, or less when that would exceed <see cref="PreviewEngine.MaxPixels"/>.</summary>
        public double Scaling;
        public double RequestedScaling;
        /// <summary>0 = BGRA8888, 1 = RGBA8888 (same numbering as the designer protocol).</summary>
        public byte Format;
        public byte[] Pixels = Array.Empty<byte>();
    }

    internal sealed class XamlLoadError
    {
        public string Message = "";
        public string? ExceptionType;
        public int Line = -1;
        public int Column = -1;
        public string Details = "";
    }

    /// <summary>
    /// The Avalonia side of the host: boots the app in design mode on the headless windowing platform, loads XAML into an
    /// offscreen window and renders it with <see cref="RenderTargetBitmap"/>. All members must be used on the UI thread.
    /// </summary>
    internal sealed class PreviewEngine
    {
        private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        /// <summary>Largest side of a frame (see HostWireConstants.MaxBody).</summary>
        public const int MaxPixels = 4096;

        private object _loader = null!;
        private MethodInfo _loadMethod = null!;
        private MethodInfo? _createPreviewWithControl;
        private MethodInfo _applyDesignModeProperties = null!;
        private MethodInfo? _immediateRender;
        private Window? _window;
        private double _scaling = 1;

        public Window? Window => _window;

        /// <summary>The object the XAML document produced (the root element), for hit testing.</summary>
        public object? Root { get; private set; }

        public double Scaling => _scaling;

        public void Initialize(HostOptions options)
        {
            // Design.IsDesignMode has an internal setter: the designer host sets it the same way (through friend access).
            typeof(Design).GetProperty(nameof(Design.IsDesignMode))!.SetValue(null, true);

            var app = AssemblyLoading.Load(options.AppPath);
            var entryType = app.EntryPoint?.DeclaringType
                            ?? throw new InvalidOperationException($"{options.AppPath} has no entry point (is it an executable?).");
            Console.WriteLine($"[xamlpane] Obtaining AppBuilder from {entryType.FullName}.BuildAvaloniaApp()");
            var configure = typeof(AppBuilder).GetMethod("Configure", AnyStatic, null, new[] { typeof(Type) }, null)
                            ?? throw new MissingMethodException("AppBuilder.Configure(Type) not found.");
            AppBuilder builder;
            try
            {
                builder = (AppBuilder)configure.Invoke(null, new object[] { entryType })!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw ex.InnerException;
            }

            // Keep the app's rendering subsystem (Skia) but replace its windowing: nothing is ever shown on screen.
            builder.UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false,
            });
            builder.SetupWithoutStarting();
            Console.WriteLine($"[xamlpane] Avalonia {typeof(AvaloniaObject).Assembly.GetName().Version} started headless"
                              + (AssemblyResolver.ResolvedHeadless != null ? $" ({AssemblyResolver.ResolvedHeadless})" : ""));

            // The runtime XAML compiler lives in the designer host assembly; it is used here as a plain library.
            var compiler = Assembly.LoadFrom(options.XamlCompilerPath);
            var loaderType = compiler.GetType("Avalonia.Designer.HostApp.DesignXamlLoader")
                             ?? throw new TypeLoadException($"DesignXamlLoader not found in {options.XamlCompilerPath}.");
            _loader = Activator.CreateInstance(loaderType, nonPublic: true)!;
            // AvaloniaXamlLoader.IRuntimeXamlLoader is internal: register it the way the designer host does, by reflection.
            var loaderInterface = typeof(AvaloniaXamlLoader).GetNestedType("IRuntimeXamlLoader", BindingFlags.Public | BindingFlags.NonPublic)
                                  ?? throw new TypeLoadException("AvaloniaXamlLoader.IRuntimeXamlLoader not found.");
            _loadMethod = loaderInterface.GetMethod("Load")!;
            var locatorType = typeof(AvaloniaObject).Assembly.GetType("Avalonia.AvaloniaLocator")!;
            var mutable = locatorType.GetProperty("CurrentMutable", AnyStatic)!.GetValue(null)!;
            var bind = mutable.GetType().GetMethods()
                .First(m => m.Name == "Bind" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
                .MakeGenericMethod(loaderInterface);
            var helper = bind.Invoke(mutable, null)!;
            var toConstant = helper.GetType().GetMethods().First(m => m.Name == "ToConstant" && m.GetParameters().Length == 1);
            if (toConstant.IsGenericMethodDefinition) toConstant = toConstant.MakeGenericMethod(loaderInterface);
            toConstant.Invoke(helper, new[] { _loader });

            // Avalonia 12; Avalonia 11 had this logic inline in its designer (see CreatePreviewControl).
            _createPreviewWithControl = typeof(Design).GetMethod("CreatePreviewWithControl", AnyStatic);
            _applyDesignModeProperties = typeof(Design).GetMethod("ApplyDesignModeProperties", AnyStatic)!;
            _immediateRender = typeof(Visual).Assembly.GetType("Avalonia.Rendering.ImmediateRenderer")
                ?.GetMethod("Render", AnyStatic, null, new[] { typeof(Avalonia.Media.DrawingContext), typeof(Visual) }, null);
        }

        /// <summary>Loads a document and makes it the current preview. On failure the previous preview stays.</summary>
        public XamlLoadError? Load(string xaml, string? assemblyPath, string? projectPath)
        {
            var error = CreateWindow(xaml, assemblyPath, projectPath, _scaling, null, out var window, out var loaded);
            if (error != null) return error;
            var old = _window;
            _window = window;
            Root = loaded;
            try { old?.Close(); } catch { /* the old window's own code may throw */ }
            return null;
        }

        /// <summary>
        /// Loads a document into an offscreen window of its own and shows it. <paramref name="prepare"/> runs after the
        /// design-time properties were applied and before the window is shown.
        /// </summary>
        public XamlLoadError? CreateWindow(string xaml, string? assemblyPath, string? projectPath, double scaling, Action<Window>? prepare,
            out Window window, out object loaded)
        {
            window = null!;
            loaded = null!;
            Window? created = null;
            try
            {
                // Unlike the designer host, no PlatformManager.DesignerMode(): that asks the windowing platform for
                // "embeddable" windows, which the headless platform doesn't have. Its plain windows are offscreen anyway.
                Uri? baseUri = null;
                Assembly? assembly = null;
                if (!string.IsNullOrEmpty(assemblyPath))
                {
                    baseUri = new Uri("avares://" + Path.GetFileNameWithoutExtension(assemblyPath)
                                      + (string.IsNullOrEmpty(projectPath) ? "/Fake.xaml" : projectPath));
                    assembly = AssemblyLoading.Load(assemblyPath!);
                }
                var compiledBindings = assembly?.GetCustomAttributes<AssemblyMetadataAttribute>()
                    .FirstOrDefault(a => a.Key == "AvaloniaUseCompiledBindingsByDefault")?.Value;
                var configuration = new RuntimeXamlLoaderConfiguration
                {
                    LocalAssembly = assembly,
                    DesignMode = true,
                    UseCompiledBindingsByDefault = bool.TryParse(compiledBindings, out var cb) && cb,
                };
                // Line/column of each element, for Ctrl+Click (Avalonia 11.1 and later).
                typeof(RuntimeXamlLoaderConfiguration).GetProperty("CreateSourceInfo")?.SetValue(configuration, true);
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xaml));
                loaded = InvokeOn(_loadMethod, _loader, new RuntimeXamlLoaderDocument(baseUri, stream), configuration);
                var control = _createPreviewWithControl != null
                    ? (Control)Invoke(_createPreviewWithControl, loaded)
                    : CreatePreviewControl(loaded);
                created = control as Window ?? new Window { Content = control };
                Invoke(_applyDesignModeProperties, created, control);
                prepare?.Invoke(created);
                if (!created.IsSet(Window.SizeToContentProperty))
                {
                    if (double.IsNaN(created.Width)) created.SizeToContent |= SizeToContent.Width;
                    if (double.IsNaN(created.Height)) created.SizeToContent |= SizeToContent.Height;
                }
                created.Show();
                HeadlessApi.SetRenderScaling(created, scaling);
                window = created;
                return null;
            }
            catch (Exception ex)
            {
                try { created?.Close(); } catch { /* it never opened */ }
                return Describe(ex);
            }
        }

        /// <summary>What Avalonia 11's designer shows for a loaded document (Design.CreatePreviewWithControl in 12).</summary>
        private static Control CreatePreviewControl(object loaded)
        {
            static Control Hint(string what, string where) => new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = $"{what} can't be previewed without Design.PreviewWith. Add" },
                    new TextBlock { Text = "<Design.PreviewWith>" },
                    new TextBlock { Text = "    <Border Padding=\"20\"><!-- YOUR CONTROL FOR PREVIEW HERE --></Border>" },
                    new TextBlock { Text = "</Design.PreviewWith>" },
                    new TextBlock { Text = where },
                },
            };

            switch (loaded)
            {
                case Avalonia.Styling.IStyle style:
                {
                    var previewWith = Design.GetPreviewWith((AvaloniaObject)style);
                    if (previewWith == null) return Hint("Styles", "before setters in your first Style");
                    previewWith.Styles.Add(style);
                    return previewWith;
                }
                case ResourceDictionary dictionary:
                {
                    var previewWith = Design.GetPreviewWith(dictionary);
                    if (previewWith == null) return Hint("ResourceDictionaries", "in your resource dictionary");
                    previewWith.Resources.MergedDictionaries.Add(dictionary);
                    return previewWith;
                }
                case Application _:
                    return new TextBlock { Text = "This file cannot be previewed in design view" };
                default:
                    return (Control)loaded;
            }
        }

        public void SetScaling(double scaling)
        {
            if (scaling <= 0 || double.IsNaN(scaling) || Math.Abs(scaling - _scaling) < 0.0001) return;
            _scaling = scaling;
            if (_window != null) HeadlessApi.SetRenderScaling(_window, scaling);
        }

        /// <summary>Runs pending dispatcher work and one render-timer tick (animations, layout).</summary>
        public static void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }

        /// <summary>Renders the current preview with xamlpane' own pipeline (no compositor frame, no transport).</summary>
        public RenderedFrame? Render()
        {
            return _window == null ? null : Render(_window, _scaling);
        }

        /// <summary>Renders any window of this host at <paramref name="scaling"/>.</summary>
        public RenderedFrame Render(Window window, double scaling)
        {
            window.UpdateLayout();
            var size = window.ClientSize;
            // A window too large for a frame at this scaling (1280 wide at 400 %, #8) is rendered at a lower one, whole,
            // instead of cut off at the right and bottom; the client shows it at the requested size.
            var requested = scaling;
            var largest = Math.Max(size.Width, size.Height);
            if (largest * scaling > MaxPixels) scaling = (MaxPixels - 0.5) / largest;
            var width = Math.Max(1, Math.Min(MaxPixels, (int)Math.Ceiling(size.Width * scaling)));
            var height = Math.Max(1, Math.Min(MaxPixels, (int)Math.Ceiling(size.Height * scaling)));
            using var bitmap = RenderScaled(window, new PixelSize(width, height), scaling);
            var stride = width * 4;
            var pixels = new byte[stride * height];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                bitmap.CopyPixels(new PixelRect(0, 0, width, height), handle.AddrOfPinnedObject(), pixels.Length, stride);
            }
            finally
            {
                handle.Free();
            }
            return new RenderedFrame
            {
                Width = width,
                Height = height,
                Stride = stride,
                Scaling = scaling,
                RequestedScaling = requested,
                Format = bitmap.Format == PixelFormat.Rgba8888 ? (byte)1 : (byte)0,
                Pixels = pixels,
            };
        }

        /// <summary>
        /// Renders the window at <paramref name="scaling"/>. A bitmap whose DPI is not 96 (RenderTargetBitmap.Render) loses
        /// the DPI scale after a Border with BoxShadow: the border's later children are scaled twice and land too small, too
        /// far up and left (seen in Avalonia 11.3 to 12.2, GitHub issue #5). So the bitmap is made at 96 DPI and the scale
        /// is an ordinary transform, drawn with the renderer RenderTargetBitmap.Render uses (the internal ImmediateRenderer).
        /// </summary>
        private RenderTargetBitmap RenderScaled(Window window, PixelSize size, double scaling)
        {
            if (_immediateRender == null || Math.Abs(scaling - 1) < 0.0001)
            {
                var plain = new RenderTargetBitmap(size, new Vector(96 * scaling, 96 * scaling));
                plain.Render(window);
                return plain;
            }
            var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
            try
            {
                using var context = bitmap.CreateDrawingContext();
                using (context.PushTransform(Matrix.CreateScale(scaling, scaling)))
                    Invoke(_immediateRender, context, window);
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        // ------------------------------------------------------------------ input

        /// <summary>XAMLPANE_TRACE_INPUT=1: log every pointer message (diagnostics).</summary>
        private static readonly bool TraceInput = Environment.GetEnvironmentVariable("XAMLPANE_TRACE_INPUT") == "1";

        public void Pointer(XamlPane.Previewer.Wire.WirePointerKind kind, double x, double y, int button, int modifiers, double deltaX, double deltaY)
        {
            var window = _window;
            if (window == null) return;
            var point = new Point(x, y);
            var raw = (RawInputModifiers)modifiers;
            if (TraceInput) Console.WriteLine($"[xamlpane] input {kind} ({x:0.#}, {y:0.#}) button {button} modifiers {raw}");
            var mouseButton = button switch
            {
                1 => MouseButton.Right,
                2 => MouseButton.Middle,
                3 => MouseButton.XButton1,
                4 => MouseButton.XButton2,
                _ => MouseButton.Left,
            };
            switch (kind)
            {
                case XamlPane.Previewer.Wire.WirePointerKind.Move: window.MouseMove(point, raw); break;
                case XamlPane.Previewer.Wire.WirePointerKind.Press: window.MouseDown(point, mouseButton, raw); break;
                case XamlPane.Previewer.Wire.WirePointerKind.Release: window.MouseUp(point, mouseButton, raw); break;
                case XamlPane.Previewer.Wire.WirePointerKind.Wheel: window.MouseWheel(point, new Vector(deltaX, deltaY), raw); break;
                case XamlPane.Previewer.Wire.WirePointerKind.Leave: window.MouseMove(new Point(-1, -1), raw); break;
            }
        }

        public void Key(XamlPane.Previewer.Wire.WireKeyKind kind, int key, int modifiers, string? text)
        {
            var window = _window;
            if (window == null) return;
            var raw = (RawInputModifiers)modifiers;
            switch (kind)
            {
                case XamlPane.Previewer.Wire.WireKeyKind.Down: HeadlessApi.Key(window, "KeyPress", (Key)key, raw); break;
                case XamlPane.Previewer.Wire.WireKeyKind.Up: HeadlessApi.Key(window, "KeyRelease", (Key)key, raw); break;
                case XamlPane.Previewer.Wire.WireKeyKind.Text when !string.IsNullOrEmpty(text): window.KeyTextInput(text!); break;
            }
        }

        // ------------------------------------------------------------------ helpers

        private static object Invoke(MethodInfo method, params object[] args) => InvokeOn(method, null, args);

        private static object InvokeOn(MethodInfo method, object? target, params object[] args)
        {
            try
            {
                return method.Invoke(target, args)!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        internal static XamlLoadError Describe(Exception ex)
        {
            var error = new XamlLoadError { Details = ex.ToString() };
            // The innermost exception that knows a position (XamlX / XmlException) is the useful one.
            for (var e = ex; e != null; e = e.InnerException)
            {
                var line = e.GetType().GetProperty("LineNumber")?.GetValue(e) as int?;
                var column = e.GetType().GetProperty("LinePosition")?.GetValue(e) as int?;
                if (line > 0)
                {
                    error.Line = line.Value;
                    error.Column = column ?? -1;
                    error.Message = e.Message;
                    error.ExceptionType = e.GetType().FullName;
                    return error;
                }
            }
            var inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
            error.Message = inner.Message;
            error.ExceptionType = inner.GetType().FullName;
            return error;
        }
    }

    /// <summary>
    /// Avalonia.Headless calls whose signatures differ between versions (resolved against the Avalonia.Headless that is
    /// actually loaded): SetRenderScaling only exists in newer versions; KeyPress/KeyRelease gained physical key
    /// arguments in 11.1.
    /// </summary>
    internal static class HeadlessApi
    {
        private static readonly MethodInfo[] Methods = typeof(HeadlessWindowExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static);

        public static void SetRenderScaling(TopLevel topLevel, double scaling)
        {
            var method = Methods.FirstOrDefault(m => m.Name == "SetRenderScaling" && m.GetParameters().Length == 2);
            // Without it the layout is done at scale 1; the bitmap is still rendered at the requested DPI.
            method?.Invoke(null, new object[] { topLevel, scaling });
        }

        public static void Key(TopLevel topLevel, string name, Key key, RawInputModifiers modifiers)
        {
            foreach (var method in Methods.Where(m => m.Name == name).OrderBy(m => m.GetParameters().Length))
            {
                var parameters = method.GetParameters();
                if (parameters.Length < 3 || parameters[1].ParameterType != typeof(Key)) continue;
                var args = new object?[parameters.Length];
                args[0] = topLevel;
                args[1] = key;
                args[2] = modifiers;
                for (var i = 3; i < parameters.Length; i++)
                    args[i] = parameters[i].ParameterType.IsValueType ? Activator.CreateInstance(parameters[i].ParameterType) : null;
                method.Invoke(null, args);
                return;
            }
        }
    }
}
