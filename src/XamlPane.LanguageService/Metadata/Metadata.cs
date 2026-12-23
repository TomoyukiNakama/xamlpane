using System;
using System.Collections.Generic;
using System.Linq;

namespace XamlPane.LanguageService.Metadata
{
    public sealed class XamlProperty
    {
        public string Name { get; set; } = "";

        /// <summary>Full name of the property type, e.g. "Avalonia.Media.IBrush" (generic arguments in &lt;&gt;).</summary>
        public string TypeName { get; set; } = "";
        public string DeclaringType { get; set; } = "";
        public bool IsAttached { get; set; }
        public bool HasSetter { get; set; }
        public bool IsStatic { get; set; }

        /// <summary>Marked with the [Content] attribute of the Avalonia framework.</summary>
        public bool IsContent { get; set; }

        /// <summary>Usable as an XML attribute or property element: settable, or a collection that can be added to.</summary>
        public bool IsXamlSettable { get; set; }
    }

    public sealed class XamlEvent
    {
        public string Name { get; set; } = "";

        /// <summary>Full name of the EventArgs type (the handler's second parameter).</summary>
        public string ArgsTypeName { get; set; } = "System.EventArgs";
        public string DeclaringType { get; set; } = "";
    }

    public sealed class XamlMethod
    {
        public string Name { get; set; } = "";
        public string ReturnType { get; set; } = "System.Void";
        public IReadOnlyList<string> ParameterTypes { get; set; } = Array.Empty<string>();
        public string DeclaringType { get; set; } = "";
    }

    public sealed class XamlType
    {
        public string Name { get; set; } = "";
        public string Namespace { get; set; } = "";
        public string FullName => Namespace.Length == 0 ? Name : Namespace + "." + Name;
        public string AssemblyName { get; set; } = "";
        public string? BaseTypeName { get; set; }
        public IReadOnlyList<string> Interfaces { get; set; } = Array.Empty<string>();
        public bool IsAbstract { get; set; }
        public bool IsStatic { get; set; }
        public bool IsEnum { get; set; }
        public bool IsInterface { get; set; }
        public bool IsValueType { get; set; }
        public bool HasDefaultConstructor { get; set; }
        public IReadOnlyList<string> EnumValues { get; set; } = Array.Empty<string>();

        /// <summary>Declared by this type only; see <see cref="XamlMetadata.GetProperties"/> for inherited ones.</summary>
        public List<XamlProperty> Properties { get; } = new List<XamlProperty>();
        public List<XamlProperty> AttachedProperties { get; } = new List<XamlProperty>();
        public List<XamlEvent> Events { get; } = new List<XamlEvent>();
        public List<XamlMethod> Methods { get; } = new List<XamlMethod>();

        /// <summary>From [PseudoClasses(":pressed", ...)].</summary>
        public IReadOnlyList<string> PseudoClasses { get; set; } = Array.Empty<string>();

        public override string ToString() => FullName;
    }

    /// <summary>
    /// What XAML can see of a set of assemblies: types by CLR namespace, and the XML namespaces
    /// ([XmlnsDefinition]) that map onto them. Immutable once built; see <see cref="MetadataLoader"/>.
    /// </summary>
    public sealed class XamlMetadata
    {
        public const string AvaloniaNamespace = "https://github.com/avaloniaui";
        public const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
        public const string DesignNamespace = "http://schemas.microsoft.com/expression/blend/2008";
        public const string MarkupCompatibilityNamespace = "http://schemas.openxmlformats.org/markup-compatibility/2006";

        private readonly Dictionary<string, XamlType> _byFullName = new Dictionary<string, XamlType>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<XamlType>> _byClrNamespace = new Dictionary<string, List<XamlType>>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _xmlNamespaces = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        public static readonly XamlMetadata Empty = new XamlMetadata();

        /// <summary>Directory the assemblies were read from (for documentation and symbol lookup).</summary>
        public string? Directory { get; set; }

        /// <summary>Assembly name → file path.</summary>
        public Dictionary<string, string> AssemblyPaths { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<XamlType> Types => _byFullName.Values;

        public IEnumerable<string> XmlNamespaces => _xmlNamespaces.Keys;

        public IEnumerable<string> ClrNamespaces => _byClrNamespace.Keys;

        public void AddType(XamlType type)
        {
            if (_byFullName.ContainsKey(type.FullName)) return; // first one wins (type forwarding, duplicates)
            _byFullName[type.FullName] = type;
            if (!_byClrNamespace.TryGetValue(type.Namespace, out var list))
                _byClrNamespace[type.Namespace] = list = new List<XamlType>();
            list.Add(type);
        }

        public void AddXmlNamespace(string xmlNamespace, string clrNamespace)
        {
            if (!_xmlNamespaces.TryGetValue(xmlNamespace, out var list))
                _xmlNamespaces[xmlNamespace] = list = new List<string>();
            if (!list.Contains(clrNamespace)) list.Add(clrNamespace);
        }

        public XamlType? FindType(string? fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            var generic = fullName!.IndexOf('<');
            if (generic > 0) fullName = fullName.Substring(0, generic);
            return _byFullName.TryGetValue(fullName, out var type) ? type : null;
        }

        /// <summary>
        /// CLR namespaces behind an xmlns value: an [XmlnsDefinition] URI, "using:Ns" or
        /// "clr-namespace:Ns;assembly=Asm".
        /// </summary>
        public IReadOnlyList<string> GetClrNamespaces(string xmlNamespace)
        {
            if (xmlNamespace.StartsWith("using:", StringComparison.Ordinal))
                return new[] { xmlNamespace.Substring("using:".Length).Trim() };
            if (xmlNamespace.StartsWith("clr-namespace:", StringComparison.Ordinal))
            {
                var ns = xmlNamespace.Substring("clr-namespace:".Length);
                var semicolon = ns.IndexOf(';');
                return new[] { (semicolon >= 0 ? ns.Substring(0, semicolon) : ns).Trim() };
            }
            return _xmlNamespaces.TryGetValue(xmlNamespace, out var list) ? (IReadOnlyList<string>)list : Array.Empty<string>();
        }

        public IEnumerable<XamlType> GetTypes(string xmlNamespace)
        {
            foreach (var ns in GetClrNamespaces(xmlNamespace))
            {
                if (!_byClrNamespace.TryGetValue(ns, out var list)) continue;
                foreach (var type in list) yield return type;
            }
        }

        public IEnumerable<XamlType> GetTypesInClrNamespace(string clrNamespace) =>
            _byClrNamespace.TryGetValue(clrNamespace, out var list) ? list : Enumerable.Empty<XamlType>();

        /// <summary>Finds a type by its XAML name, also trying the "Extension" suffix of markup extensions.</summary>
        public XamlType? FindType(string xmlNamespace, string name)
        {
            XamlType? extension = null;
            foreach (var type in GetTypes(xmlNamespace))
            {
                if (type.Name == name) return type;
                if (extension == null && type.Name == name + "Extension") extension = type;
            }
            return extension;
        }

        /// <summary>The type and its base types, most derived first.</summary>
        public IEnumerable<XamlType> GetHierarchy(XamlType? type)
        {
            var guard = 0;
            while (type != null && guard++ < 64)
            {
                yield return type;
                type = FindType(type.BaseTypeName);
            }
        }

        public bool IsAssignableTo(XamlType? type, string baseFullName)
        {
            foreach (var t in GetHierarchy(type))
            {
                if (t.FullName == baseFullName) return true;
                foreach (var i in t.Interfaces)
                {
                    var generic = i.IndexOf('<');
                    if ((generic > 0 ? i.Substring(0, generic) : i) == baseFullName) return true;
                }
            }
            return false;
        }

        /// <summary>Instance properties including inherited ones; a derived declaration hides the base one.</summary>
        public IEnumerable<XamlProperty> GetProperties(XamlType? type)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in GetHierarchy(type))
            {
                foreach (var p in t.Properties)
                {
                    if (seen.Add(p.Name)) yield return p;
                }
            }
        }

        public XamlProperty? FindProperty(XamlType? type, string name) =>
            GetProperties(type).FirstOrDefault(p => p.Name == name);

        /// <summary>A method of the type or a base type (only read for the application's own assemblies), the most derived first.</summary>
        public XamlMethod? FindMethod(XamlType? type, string name) =>
            GetHierarchy(type).SelectMany(t => t.Methods).FirstOrDefault(m => m.Name == name);

        public IEnumerable<XamlEvent> GetEvents(XamlType? type)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in GetHierarchy(type))
            {
                foreach (var e in t.Events)
                {
                    if (seen.Add(e.Name)) yield return e;
                }
            }
        }

        public XamlProperty? FindAttachedProperty(XamlType? owner, string name)
        {
            foreach (var t in GetHierarchy(owner))
            {
                var p = t.AttachedProperties.FirstOrDefault(a => a.Name == name);
                if (p != null) return p;
            }
            return null;
        }

        public IEnumerable<XamlProperty> GetAttachedProperties(XamlType? owner)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in GetHierarchy(owner))
            {
                foreach (var p in t.AttachedProperties)
                {
                    if (seen.Add(p.Name)) yield return p;
                }
            }
        }

        public IEnumerable<string> GetPseudoClasses(XamlType? type) =>
            GetHierarchy(type).SelectMany(t => t.PseudoClasses).Distinct();
    }
}
