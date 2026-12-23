using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;

namespace XamlPane.LanguageService.Metadata
{
    /// <summary>
    /// Builds <see cref="XamlMetadata"/> from the assemblies in an application's output directory. Files are read into
    /// memory and released again, so the user's build output is never locked.
    /// </summary>
    public static class MetadataLoader
    {
        private static readonly string[] SkippedPrefixes =
        {
            "System.", "Microsoft.", "SkiaSharp", "HarfBuzzSharp", "MicroCom", "Tmds.", "netstandard", "mscorlib",
            "WindowsBase", "api-ms-", "clr", "coreclr", "hostfxr", "hostpolicy", "libSkiaSharp", "libHarfBuzzSharp", "av_libglesv2",
        };

        /// <summary>A value that changes whenever an assembly in <paramref name="directory"/> does.</summary>
        public static string GetStamp(string directory)
        {
            try
            {
                long ticks = 0, size = 0;
                var count = 0;
                foreach (var file in EnumerateAssemblies(directory))
                {
                    var info = new FileInfo(file);
                    ticks = Math.Max(ticks, info.LastWriteTimeUtc.Ticks);
                    size += info.Length;
                    count++;
                }
                return $"{count}:{size}:{ticks}";
            }
            catch (IOException)
            {
                return "";
            }
        }

        private static IEnumerable<string> EnumerateAssemblies(string directory)
        {
            if (!Directory.Exists(directory)) yield break;
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var extension = Path.GetExtension(file);
                if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    continue;
                var name = Path.GetFileName(file);
                if (SkippedPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                yield return file;
            }
        }

        public static XamlMetadata Load(string directory)
        {
            var metadata = new XamlMetadata { Directory = directory };
            using var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(directory);
            var parameters = new ReaderParameters { AssemblyResolver = resolver, InMemory = true, ReadingMode = ReadingMode.Deferred };

            var assemblies = new List<AssemblyDefinition>();
            try
            {
                foreach (var file in EnumerateAssemblies(directory))
                {
                    try
                    {
                        var assembly = AssemblyDefinition.ReadAssembly(file, parameters);
                        // foo.exe is the native app host of foo.dll on .NET (Core): reading it throws BadImageFormat.
                        if (metadata.AssemblyPaths.ContainsKey(assembly.Name.Name)) { assembly.Dispose(); continue; }
                        metadata.AssemblyPaths[assembly.Name.Name] = file;
                        assemblies.Add(assembly);
                    }
                    catch (Exception ex) when (ex is BadImageFormatException || ex is IOException || ex is UnauthorizedAccessException)
                    {
                        // Native library, or being written by a build.
                    }
                }

                foreach (var assembly in assemblies) ReadAssembly(metadata, assembly);
            }
            finally
            {
                foreach (var assembly in assemblies) assembly.Dispose();
            }
            return metadata;
        }

        private static void ReadAssembly(XamlMetadata metadata, AssemblyDefinition assembly)
        {
            var assemblyName = assembly.Name.Name;
            var isFramework = assemblyName.StartsWith("Avalonia", StringComparison.Ordinal);

            foreach (var attribute in SafeAttributes(assembly))
            {
                if (attribute.AttributeType.Name == "XmlnsDefinitionAttribute" && attribute.ConstructorArguments.Count == 2
                    && attribute.ConstructorArguments[0].Value is string xmlNamespace
                    && attribute.ConstructorArguments[1].Value is string clrNamespace)
                {
                    metadata.AddXmlNamespace(xmlNamespace, clrNamespace);
                }
            }

            foreach (var module in assembly.Modules)
            {
                foreach (var definition in module.Types)
                {
                    try
                    {
                        // XAML compiled into the same assembly can use internal types, so keep them for user code.
                        if (!definition.IsPublic && isFramework) continue;
                        if (definition.Name.Length == 0 || definition.Name[0] == '<' || definition.Name.Contains("`")) continue;
                        if (definition.Namespace.StartsWith("CompiledAvaloniaXaml", StringComparison.Ordinal)) continue;
                        metadata.AddType(ReadType(definition, assemblyName, readMethods: !isFramework));
                    }
                    catch (Exception ex) when (ex is AssemblyResolutionException || ex is InvalidOperationException || ex is NotSupportedException)
                    {
                        // A type we can't fully understand must not take the rest down.
                    }
                }
            }
        }

        private static IEnumerable<CustomAttribute> SafeAttributes(ICustomAttributeProvider provider)
        {
            try
            {
                return provider.HasCustomAttributes ? provider.CustomAttributes.ToList() : Enumerable.Empty<CustomAttribute>();
            }
            catch (Exception)
            {
                return Enumerable.Empty<CustomAttribute>();
            }
        }

        private static XamlType ReadType(TypeDefinition definition, string assemblyName, bool readMethods)
        {
            var type = new XamlType
            {
                Name = definition.Name,
                Namespace = definition.Namespace,
                AssemblyName = assemblyName,
                BaseTypeName = definition.BaseType != null ? FormatType(definition.BaseType) : null,
                Interfaces = definition.Interfaces.Select(i => FormatType(i.InterfaceType)).ToList(),
                IsAbstract = definition.IsAbstract && !definition.IsSealed,
                IsStatic = definition.IsAbstract && definition.IsSealed,
                IsEnum = definition.IsEnum,
                IsInterface = definition.IsInterface,
                IsValueType = definition.IsValueType,
                HasDefaultConstructor = definition.IsValueType
                    || definition.Methods.Any(m => m.IsConstructor && !m.IsStatic && m.IsPublic && m.Parameters.Count == 0),
            };

            if (definition.IsEnum)
            {
                type.EnumValues = definition.Fields.Where(f => f.IsStatic && f.IsLiteral && f.IsPublic).Select(f => f.Name).ToList();
                return type;
            }

            foreach (var attribute in SafeAttributes(definition))
            {
                if (attribute.AttributeType.Name != "PseudoClassesAttribute" || attribute.ConstructorArguments.Count != 1) continue;
                if (attribute.ConstructorArguments[0].Value is CustomAttributeArgument[] values)
                    type.PseudoClasses = values.Select(v => v.Value as string).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToList();
            }

            foreach (var property in definition.Properties)
            {
                var getter = property.GetMethod;
                var setter = property.SetMethod;
                var accessor = getter ?? setter;
                if (accessor == null || property.HasParameters) continue;
                if (!(getter?.IsPublic ?? false) && !(setter?.IsPublic ?? false)) continue;
                var hasSetter = setter != null && setter.IsPublic;
                type.Properties.Add(new XamlProperty
                {
                    Name = property.Name,
                    TypeName = FormatType(property.PropertyType),
                    DeclaringType = type.FullName,
                    HasSetter = hasSetter,
                    IsStatic = accessor.IsStatic,
                    IsContent = SafeAttributes(property).Any(a => a.AttributeType.Name == "ContentAttribute"),
                    IsXamlSettable = !accessor.IsStatic && (hasSetter || (getter != null && getter.IsPublic && IsCollection(property.PropertyType))),
                });
            }

            // Attached properties: public static readonly AttachedProperty<T> FooProperty (+ GetFoo/SetFoo).
            foreach (var field in definition.Fields)
            {
                if (!field.IsStatic || !field.IsPublic || !field.Name.EndsWith("Property", StringComparison.Ordinal)) continue;
                if (!(field.FieldType is GenericInstanceType generic) || generic.ElementType.Name != "AttachedProperty`1") continue;
                type.AttachedProperties.Add(new XamlProperty
                {
                    Name = field.Name.Substring(0, field.Name.Length - "Property".Length),
                    TypeName = FormatType(generic.GenericArguments[0]),
                    DeclaringType = type.FullName,
                    IsAttached = true,
                    HasSetter = true,
                    IsXamlSettable = true,
                });
            }
            foreach (var method in definition.Methods)
            {
                // Attached properties declared only through accessors.
                if (!method.IsStatic || !method.IsPublic || method.Parameters.Count != 2 || !method.Name.StartsWith("Set", StringComparison.Ordinal)) continue;
                var name = method.Name.Substring(3);
                if (name.Length == 0 || type.AttachedProperties.Any(p => p.Name == name)) continue;
                if (!definition.Methods.Any(m => m.IsStatic && m.Name == "Get" + name && m.Parameters.Count == 1)) continue;
                type.AttachedProperties.Add(new XamlProperty
                {
                    Name = name,
                    TypeName = FormatType(method.Parameters[1].ParameterType),
                    DeclaringType = type.FullName,
                    IsAttached = true,
                    HasSetter = true,
                    IsXamlSettable = true,
                });
            }

            foreach (var e in definition.Events)
            {
                var add = e.AddMethod;
                if (add == null || !add.IsPublic || add.IsStatic) continue;
                type.Events.Add(new XamlEvent { Name = e.Name, ArgsTypeName = GetEventArgsType(e.EventType), DeclaringType = type.FullName });
            }

            if (readMethods)
            {
                foreach (var method in definition.Methods)
                {
                    if (method.IsConstructor || method.IsSpecialName || method.Name.Length == 0 || method.Name[0] == '<') continue;
                    type.Methods.Add(new XamlMethod
                    {
                        Name = method.Name,
                        ReturnType = FormatType(method.ReturnType),
                        ParameterTypes = method.Parameters.Select(p => FormatType(p.ParameterType)).ToList(),
                        DeclaringType = type.FullName,
                    });
                }
            }
            return type;
        }

        private static string GetEventArgsType(TypeReference handler)
        {
            if (handler is GenericInstanceType generic && generic.GenericArguments.Count == 1)
                return FormatType(generic.GenericArguments[0]);
            try
            {
                var invoke = handler.Resolve()?.Methods.FirstOrDefault(m => m.Name == "Invoke");
                if (invoke != null && invoke.Parameters.Count == 2) return FormatType(invoke.Parameters[1].ParameterType);
            }
            catch (Exception)
            {
                // Delegate declared in an assembly we can't see (e.g. System.EventHandler).
            }
            return "System.EventArgs";
        }

        /// <summary>Things XAML can add children to without a setter.</summary>
        private static bool IsCollection(TypeReference reference)
        {
            if (reference.IsArray) return false;
            if (reference.FullName == "System.String") return false;
            var guard = 0;
            var current = reference;
            while (current != null && guard++ < 16)
            {
                var name = current.FullName;
                if (name.StartsWith("System.Collections.", StringComparison.Ordinal)) return true;
                TypeDefinition? definition;
                try
                {
                    definition = current.Resolve();
                }
                catch (Exception)
                {
                    return false;
                }
                if (definition == null) return false;
                foreach (var i in definition.Interfaces)
                {
                    var interfaceName = i.InterfaceType.FullName;
                    if (interfaceName.StartsWith("System.Collections.", StringComparison.Ordinal)
                        && (interfaceName.Contains("IList") || interfaceName.Contains("ICollection") || interfaceName.Contains("IDictionary")))
                        return true;
                }
                current = definition.BaseType;
            }
            return false;
        }

        /// <summary>"Ns.Name" for plain types, "Ns.Name&lt;Arg, Arg&gt;" for generic instances.</summary>
        internal static string FormatType(TypeReference type)
        {
            if (type is GenericInstanceType generic)
            {
                return StripArity(generic.ElementType.FullName) + "<" + string.Join(", ", generic.GenericArguments.Select(FormatType)) + ">";
            }
            if (type is ByReferenceType byRef) return FormatType(byRef.ElementType);
            return StripArity(type.FullName).Replace('/', '.');
        }

        private static string StripArity(string name)
        {
            var tick = name.IndexOf('`');
            return tick < 0 ? name : name.Substring(0, tick);
        }
    }
}
