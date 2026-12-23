using System;
using System.Collections.Generic;
using System.Linq;
using XamlPane.LanguageService.Metadata;

namespace XamlPane.LanguageService
{
    public sealed partial class XamlLanguageService
    {
        /// <summary>The symbol under a position, shared by quick info and go-to-definition.</summary>
        private sealed class Symbol
        {
            public int Start;
            public int Length;
            public XamlType? Type;
            public XamlProperty? Property;
            public XamlEvent? Event;
            public string? MethodName;      // with Type = the code-behind class, or the declaring type of Method
            public XamlMethod? Method;      // a method a binding path names (Command="{Binding Save}")
            public string? EnumValue;       // with Type = the enum
            public XamlAttribute? InDocument; // x:Name / x:Key declaration
            public string? ResourceKey;
            public XamlType? DataType;
        }

        private Symbol? FindSymbol(string text, int offset)
        {
            // Analyse up to the end of the identifier under the caret, so the "prefix" is the whole name.
            var end = Math.Max(0, Math.Min(offset, text.Length));
            while (end < text.Length && IsIdentifierChar(text[end])) end++;
            if (end == 0 || !(IsIdentifierChar(text[end - 1]))) return null;

            Site site;
            DocumentIndex document;
            lock (_analyzer)
            {
                site = _analyzer.Classify(text, end);
                document = _analyzer.Document;
            }
            if (site.Kind == SiteKind.None || site.Token.Length == 0 || site.Start > offset) return null;

            var context = site.Context;
            var symbol = new Symbol { Start = site.Start, Length = end - site.Start };
            switch (site.Kind)
            {
                case SiteKind.ElementType:
                case SiteKind.TypeName:
                case SiteKind.SelectorType:
                {
                    var ns = _analyzer.GetNamespace(context, site.NsPrefix);
                    symbol.Type = ns == null ? null : _metadata.FindType(ns, site.Token);
                    break;
                }
                case SiteKind.ClosingElement:
                {
                    var (prefix, local) = XamlAnalyzer.SplitName(site.Token);
                    var dot = local.IndexOf('.');
                    var ns = _analyzer.GetNamespace(context, prefix);
                    symbol.Type = ns == null ? null : _metadata.FindType(ns, dot < 0 ? local : local.Substring(0, dot));
                    if (dot >= 0) symbol.Property = FindMember(symbol.Type, local.Substring(dot + 1));
                    break;
                }
                case SiteKind.ClassName:
                    symbol.Type = _metadata.FindType(context.Attribute!.Value.Trim());
                    symbol.Start = context.Attribute.ValueStart;
                    symbol.Length = context.Attribute.ValueEnd - context.Attribute.ValueStart;
                    break;
                case SiteKind.PropertyElement:
                case SiteKind.AttachedProperty:
                case SiteKind.PropertyName:
                case SiteKind.BindingPath:
                case SiteKind.DesignProperty:
                    symbol.Property = FindMember(site.Owner, site.Token);
                    if (site.Kind == SiteKind.BindingPath)
                    {
                        symbol.DataType = site.Owner;
                        // A command bound straight to a method of the data context (Avalonia's method binding).
                        if (symbol.Property == null && (symbol.Method = _metadata.FindMethod(site.Owner, site.Token)) != null)
                        {
                            symbol.Type = _metadata.FindType(symbol.Method.DeclaringType);
                            symbol.MethodName = symbol.Method.Name;
                        }
                    }
                    break;
                case SiteKind.AttributeProperty:
                    symbol.Property = _metadata.FindProperty(site.Owner, site.Token);
                    if (symbol.Property == null) symbol.Event = _metadata.GetEvents(site.Owner).FirstOrDefault(e => e.Name == site.Token);
                    // "Grid" of "Grid.Row": the owner type.
                    if (symbol.Property == null && symbol.Event == null) symbol.Type = _analyzer.ResolveType(context, site.Token);
                    break;
                case SiteKind.ExtensionName:
                    symbol.Type = _analyzer.FindExtensionType(context, site.Token);
                    break;
                case SiteKind.ExtensionParam:
                    symbol.Property = _metadata.FindProperty(site.ExtensionType, site.Token.TrimEnd('='));
                    break;
                case SiteKind.StaticMember:
                    if (site.Owner != null && site.Owner.EnumValues.Contains(site.Token))
                    {
                        symbol.Type = site.Owner;
                        symbol.EnumValue = site.Token;
                    }
                    else symbol.Property = site.Owner?.Properties.FirstOrDefault(p => p.IsStatic && p.Name == site.Token);
                    break;
                case SiteKind.PropertyValue:
                {
                    var type = _metadata.FindType(XamlAnalyzer.UnwrapNullable(site.ValueTypeName ?? ""));
                    if (type == null || !type.IsEnum || !type.EnumValues.Contains(site.Token)) return null;
                    symbol.Type = type;
                    symbol.EnumValue = site.Token;
                    break;
                }
                case SiteKind.ResourceKey:
                    symbol.ResourceKey = site.Token;
                    document.Keys.TryGetValue(site.Token, out symbol.InDocument);
                    break;
                case SiteKind.ElementNameRef:
                case SiteKind.SelectorName:
                    symbol.InDocument = document.FindNameAttribute(site.Token);
                    if (document.Names.TryGetValue(site.Token, out var named)) symbol.Type = _analyzer.ResolveElementType(context, named);
                    break;
                case SiteKind.EventHandler:
                    symbol.Type = GetCodeBehindType(context);
                    symbol.MethodName = site.Token;
                    symbol.Event = site.Event;
                    break;
                default:
                    return null;
            }

            if (symbol.Type == null && symbol.Property == null && symbol.Event == null && symbol.InDocument == null && symbol.ResourceKey == null)
                return null;
            if (site.Kind != SiteKind.BindingPath) symbol.DataType = _analyzer.GetDataType(context);
            return symbol;
        }

        private XamlProperty? FindMember(XamlType? owner, string name) =>
            _metadata.FindProperty(owner, name) ?? _metadata.FindAttachedProperty(owner, name);

        // ------------------------------------------------------------------ quick info

        public QuickInfo? GetQuickInfo(string text, int offset)
        {
            var visual = GetValueVisual(text, offset, out var visualStart, out var visualLength, out var visualTitle);
            var symbol = FindSymbol(text, offset);
            if (symbol == null)
            {
                // A value without a symbol of its own (Margin="4", Data="M 0 0 ...", Grid.Row="1"): just the picture.
                if (visual == null) return null;
                return new QuickInfo { Start = visualStart, Length = visualLength, Signature = visualTitle, Visual = visual };
            }
            var info = GetSymbolQuickInfo(text, symbol);
            if (info != null && visual != null)
            {
                info.Visual = visual;
                info.Notes.Insert(0, visualTitle);
            }
            else if (info == null && visual != null)
            {
                info = new QuickInfo { Start = visualStart, Length = visualLength, Signature = visualTitle, Visual = visual };
            }
            return info;
        }

        private QuickInfo? GetSymbolQuickInfo(string text, Symbol symbol)
        {
            var info = new QuickInfo { Start = symbol.Start, Length = symbol.Length };

            if (symbol.Method != null)
            {
                var m = symbol.Method;
                info.Signature = (m.ReturnType == "System.Void" ? "void" : ShortTypeName(m.ReturnType)) + " " + ShortTypeName(m.DeclaringType) + "." + m.Name + "(" + string.Join(", ", m.ParameterTypes.Select(ShortTypeName)) + ")";
                info.DocumentationId = "M:" + m.DeclaringType + "." + m.Name + (m.ParameterTypes.Count == 0 ? "" : "(" + string.Join(",", m.ParameterTypes) + ")");
            }
            else if (symbol.MethodName != null)
            {
                info.Signature = "void " + (symbol.Type?.Name ?? "?") + "." + symbol.MethodName + "(object? sender, " + ShortTypeName(symbol.Event?.ArgsTypeName ?? "System.EventArgs") + " e)";
            }
            else if (symbol.EnumValue != null && symbol.Type != null)
            {
                info.Signature = symbol.Type.FullName + "." + symbol.EnumValue;
                info.DocumentationId = "F:" + symbol.Type.FullName + "." + symbol.EnumValue;
            }
            else if (symbol.Property != null)
            {
                var p = symbol.Property;
                info.Signature = (p.IsAttached ? "(attached) " : "") + ShortTypeName(p.TypeName) + " " + ShortTypeName(p.DeclaringType) + "." + p.Name;
                info.DocumentationId = p.IsAttached ? "F:" + p.DeclaringType + "." + p.Name + "Property" : "P:" + p.DeclaringType + "." + p.Name;
                info.Notes.Add("Type: " + p.TypeName);
            }
            else if (symbol.Event != null)
            {
                info.Signature = "event " + ShortTypeName(symbol.Event.DeclaringType) + "." + symbol.Event.Name + " (" + ShortTypeName(symbol.Event.ArgsTypeName) + ")";
                info.DocumentationId = "E:" + symbol.Event.DeclaringType + "." + symbol.Event.Name;
            }
            else if (symbol.ResourceKey != null)
            {
                info.Signature = "resource " + symbol.ResourceKey;
                info.Notes.Add(symbol.InDocument != null
                    ? "Defined at line " + LineOf(text, symbol.InDocument.NameStart)
                    : "Not defined in this document (it may come from the application or a merged dictionary).");
            }
            else if (symbol.Type != null)
            {
                var kind = symbol.Type.IsEnum ? "enum " : symbol.Type.IsInterface ? "interface " : symbol.Type.IsValueType ? "struct " : "class ";
                info.Signature = kind + symbol.Type.FullName;
                info.DocumentationId = "T:" + symbol.Type.FullName;
                if (symbol.Type.BaseTypeName != null && !symbol.Type.IsEnum && symbol.Type.BaseTypeName != "System.Object")
                    info.Notes.Add("Inherits " + symbol.Type.BaseTypeName);
                if (symbol.Type.AssemblyName.Length > 0) info.Notes.Add("Assembly: " + symbol.Type.AssemblyName);
            }
            else
            {
                return null;
            }

            if (symbol.DataType != null) info.Notes.Add("x:DataType: " + symbol.DataType.FullName);
            return info;
        }

        private static int LineOf(string text, int offset)
        {
            var line = 1;
            for (var i = 0; i < offset && i < text.Length; i++)
            {
                if (text[i] == '\n') line++;
            }
            return line;
        }

        // ------------------------------------------------------------------ go to definition

        public DefinitionTarget? GetDefinition(string text, int offset)
        {
            var symbol = FindSymbol(text, offset);
            if (symbol == null) return null;
            var target = new DefinitionTarget { Start = symbol.Start, Length = symbol.Length };

            if (symbol.InDocument != null)
            {
                target.Kind = DefinitionKind.Document;
                target.DocumentOffset = symbol.InDocument.ValueStart;
                return target;
            }
            if (symbol.MethodName != null && symbol.Type != null)
            {
                target.Kind = DefinitionKind.Member;
                target.TypeName = symbol.Type.FullName;
                target.MemberName = symbol.MethodName;
                target.AssemblyName = symbol.Type.AssemblyName;
                return target;
            }
            if (symbol.Property != null || symbol.Event != null || symbol.EnumValue != null)
            {
                var declaring = symbol.Property?.DeclaringType ?? symbol.Event?.DeclaringType ?? symbol.Type!.FullName;
                target.Kind = DefinitionKind.Member;
                target.TypeName = declaring;
                target.MemberName = symbol.Property?.Name ?? symbol.Event?.Name ?? symbol.EnumValue;
                target.AssemblyName = _metadata.FindType(declaring)?.AssemblyName;
                return target;
            }
            if (symbol.Type != null)
            {
                target.Kind = DefinitionKind.Type;
                target.TypeName = symbol.Type.FullName;
                target.AssemblyName = symbol.Type.AssemblyName;
                return target;
            }
            return null;
        }
    }
}
