using XamlPane.LanguageService;
using XamlPane.LanguageService.Metadata;
using Xunit;
using Xunit.Abstractions;

namespace XamlPane.Previewer.Tests;

/// <summary>
/// The XAML language service against the real assemblies of samples/SampleApp (which must be built).
/// A '|' in the XAML marks the caret.
/// </summary>
public class LanguageServiceTests
{
    private const string Head =
        "<UserControl xmlns=\"https://github.com/avaloniaui\"\n" +
        "             xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"\n" +
        "             xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\"\n" +
        "             xmlns:vm=\"using:SampleApp.ViewModels\"\n" +
        "             x:Class=\"SampleApp.Views.DemoView\"\n" +
        "             x:DataType=\"vm:MainViewModel\">\n";

    private static readonly Lazy<XamlMetadata> Metadata = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
        var bin = Path.Combine(dir!.FullName, "samples", "SampleApp", "bin", "Debug", "net8.0");
        return File.Exists(Path.Combine(bin, "SampleApp.dll")) ? MetadataLoader.Load(bin) : XamlMetadata.Empty;
    });

    private readonly ITestOutputHelper _out;
    public LanguageServiceTests(ITestOutputHelper output) => _out = output;

    private static bool Available => Metadata.Value.FindType("Avalonia.Controls.Button") != null;

    private static (string Text, int Offset) Caret(string xaml)
    {
        var offset = xaml.IndexOf('|');
        Assert.True(offset >= 0, "no caret marker");
        return (xaml.Remove(offset, 1), offset);
    }

    private static CompletionResult Complete(string xaml, out string text)
    {
        var (t, offset) = Caret(xaml);
        text = t;
        return new XamlLanguageService(Metadata.Value).GetCompletions(t, offset) ?? new CompletionResult();
    }

    private static List<string> Names(string xaml) => Complete(xaml, out _).Items.Select(i => i.DisplayText).ToList();

    /// <summary>Commits the item the way an editor would and returns the resulting text with the caret marker.</summary>
    private static string Commit(string xaml, string display)
    {
        var result = Complete(xaml, out var text);
        var item = result.Items.Single(i => i.DisplayText == display);
        var edits = item.AdditionalEdits.Select(e => (e.Offset, e.Length, e.Text))
            .Append((result.ReplaceStart, result.ReplaceLength, item.InsertText.Insert(item.InsertText.Length - item.CaretBackOffset, "|")))
            .OrderByDescending(e => e.Item1);
        foreach (var (offset, length, replacement) in edits) text = text.Remove(offset, length).Insert(offset, replacement);
        return text;
    }

    [Fact]
    public void Metadata_ReadsTypesPropertiesAndNamespaces()
    {
        if (!Available) { _out.WriteLine("SKIPPED: build samples/SampleApp first."); return; }
        var m = Metadata.Value;
        var button = m.FindType(XamlMetadata.AvaloniaNamespace, "Button");
        Assert.NotNull(button);
        Assert.Contains(m.GetProperties(button), p => p.Name == "Content" && p.IsXamlSettable);
        Assert.Contains(m.GetProperties(button), p => p.Name == "Command");
        Assert.Contains(m.GetEvents(button), e => e.Name == "Click" && e.ArgsTypeName == "Avalonia.Interactivity.RoutedEventArgs");
        Assert.Contains(":pressed", m.GetPseudoClasses(button));
        Assert.Contains(m.FindType("Avalonia.Controls.Grid")!.AttachedProperties, p => p.Name == "Row" && p.TypeName == "System.Int32");
        Assert.Contains(m.GetProperties(m.FindType("Avalonia.Controls.Grid")), p => p.Name == "RowDefinitions" && p.IsXamlSettable);
        var badge = m.FindType("SampleApp.Controls.Badge");
        Assert.NotNull(badge);
        Assert.Contains(badge!.AttachedProperties, p => p.Name == "Level");
        Assert.True(m.IsAssignableTo(badge, "Avalonia.Controls.Control"));
        Assert.Contains(m.FindType("SampleApp.Views.DemoView")!.Methods, x => x.Name == "OkButton_Click");
        _out.WriteLine($"{m.Types.Count()} types, {m.XmlNamespaces.Count()} xml namespaces");
    }

    [Fact]
    public void Elements()
    {
        if (!Available) return;
        var names = Names(Head + "  <|\n</UserControl>");
        Assert.Contains("Button", names);
        Assert.Contains("StackPanel", names);
        Assert.Contains("vm:MainViewModel", names);
        Assert.Contains("UserControl.Resources", names);
        Assert.DoesNotContain("RenderTargetNotReadyException", names);
        Assert.DoesNotContain("HorizontalAlignment", names); // enum
    }

    [Fact]
    public void Elements_PrefixesPropertyElementsAndClosingTags()
    {
        if (!Available) return;
        Assert.Equal(new[] { "MainViewModel", "MemberViewModel", "NavItemViewModel", "PersonViewModel", "TaskItemViewModel", "TasksViewModel" }, Names(Head + "  <vm:|\n</UserControl>").OrderBy(n => n));
        Assert.Contains("RowDefinitions", Names(Head + "  <Grid>\n    <Grid.|\n  </Grid>\n</UserControl>"));
        Assert.Equal(new[] { "Grid" }, Names(Head + "  <Grid>\n  </|\n</UserControl>"));
    }

    [Fact]
    public void Elements_UndeclaredNamespace_AddsXmlns()
    {
        if (!Available) return;
        var committed = Commit(Head + "  <Bad|\n</UserControl>", "Badge");
        Assert.Contains("xmlns:controls=\"using:SampleApp.Controls\"", committed);
        Assert.Contains("<controls:Badge|", committed);
        // Same indentation as the other root attributes.
        Assert.Contains("x:DataType=\"vm:MainViewModel\"\n             xmlns:controls=", committed);
    }

    [Fact]
    public void Attributes()
    {
        if (!Available) return;
        var names = Names(Head + "  <Grid>\n    <Button Content=\"a\" |/>\n  </Grid>\n</UserControl>");
        Assert.Contains("Command", names);
        Assert.Contains("Click", names);
        Assert.Contains("Grid.Row", names);
        Assert.Contains("x:Name", names);
        Assert.DoesNotContain("Content", names); // already set

        Assert.Equal("  <Button Content=\"|\"/>", Commit(Head + "  <Button Con|/>\n</UserControl>", "Content").Split('\n')[6]);
        // An existing value is kept.
        Assert.Equal("  <Button Content|=\"x\"/>", Commit(Head + "  <Button Con|=\"x\"/>\n</UserControl>", "Content").Split('\n')[6]);

        Assert.Contains("Row", Names(Head + "  <Button Grid.|/>\n</UserControl>"));
        Assert.Contains("DataType", Names(Head + "  <Button x:|/>\n</UserControl>"));
        Assert.Contains("DesignWidth", Names(Head + "  <Button d:|/>\n</UserControl>"));
    }

    [Fact]
    public void Values()
    {
        if (!Available) return;
        Assert.Contains("Stretch", Names(Head + "  <Button HorizontalAlignment=\"|\"/>\n</UserControl>"));
        Assert.Equal(new[] { "True", "False", "{Binding}", "{StaticResource}", "{DynamicResource}" }, Names(Head + "  <Button IsEnabled=\"|\"/>\n</UserControl>"));
        Assert.Contains("SteelBlue", Names(Head + "  <Button Background=\"Ste|\"/>\n</UserControl>"));
        Assert.Contains("Hand", Names(Head + "  <Button Cursor=\"|\"/>\n</UserControl>"));
        Assert.Contains("vm:PersonViewModel", Names(Head + "  <DataTemplate x:DataType=\"|\"/>\n</UserControl>"));
        Assert.Contains("PersonViewModel", Names(Head + "  <DataTemplate x:DataType=\"vm:|\"/>\n</UserControl>"));
        Assert.Contains("using:SampleApp.Controls", Names(Head.Replace("xmlns:vm=\"using:SampleApp.ViewModels\"", "xmlns:c=\"|\"") + "</UserControl>"));
        Assert.Contains("xmlns:controls", Names(Head + "  <Button xmlns:|/>\n</UserControl>"));
    }

    [Fact]
    public void MarkupExtensionsAndBindings()
    {
        if (!Available) return;
        var extensions = Names(Head + "  <TextBlock Text=\"{|\"/>\n</UserControl>");
        Assert.Contains("Binding", extensions);
        Assert.Contains("StaticResource", extensions);
        Assert.Contains("x:Static", extensions);

        var path = Names(Head + "  <TextBlock Text=\"{Binding |}\"/>\n</UserControl>");
        Assert.Contains("Title", path);
        Assert.Contains("Person", path);
        Assert.Contains("Mode", path); // parameters too, on the first argument

        Assert.Equal(new[] { "Age", "Name" }, Names(Head + "  <TextBlock Text=\"{Binding Person.|}\"/>\n</UserControl>").OrderBy(n => n));
        Assert.Contains("Count", Names(Head + "  <TextBlock Text=\"{Binding Path=Co|}\"/>\n</UserControl>"));
        Assert.Contains("TwoWay", Names(Head + "  <TextBlock Text=\"{Binding Title, Mode=|}\"/>\n</UserControl>"));
        // The data template changes the data type.
        Assert.Equal(new[] { "Age", "Name" },
            Names(Head + "  <DataTemplate x:DataType=\"vm:PersonViewModel\">\n    <TextBlock Text=\"{Binding |}\"/>\n  </DataTemplate>\n</UserControl>")
                .Where(n => n == "Age" || n == "Name" || n == "Title").OrderBy(n => n));
        // Named element as the source.
        Assert.Contains("IsPressed", Names(Head + "  <Button x:Name=\"Ok\"/>\n  <TextBlock Text=\"{Binding #Ok.|}\"/>\n</UserControl>"));

        var resources = Head + "  <UserControl.Resources>\n    <SolidColorBrush x:Key=\"Accent\" Color=\"Red\"/>\n  </UserControl.Resources>\n";
        Assert.Equal(new[] { "Accent" }, Names(resources + "  <Button Background=\"{StaticResource |}\"/>\n</UserControl>"));
        Assert.Contains("ElementName", Names(Head + "  <TextBlock Text=\"{Binding Title, |}\"/>\n</UserControl>"));
    }

    [Fact]
    public void StylesAndSelectors()
    {
        if (!Available) return;
        Assert.Contains("Button", Names(Head + "  <Style Selector=\"|\"/>\n</UserControl>"));
        Assert.Contains(":pointerover", Names(Head + "  <Style Selector=\"Button:|\"/>\n</UserControl>"));
        Assert.Contains(":pressed", Names(Head + "  <Style Selector=\"StackPanel > Button:p|\"/>\n</UserControl>"));
        Assert.Contains("title", Names(Head + "  <TextBlock Classes=\"title\"/>\n  <Style Selector=\"TextBlock.|\"/>\n</UserControl>"));
        Assert.Contains("template", Names(Head + "  <Style Selector=\"Button /|\"/>\n</UserControl>"));

        var style = Head + "  <Style Selector=\"Button.big:pointerover\">\n";
        Assert.Contains("Command", Names(style + "    <Setter Property=\"|\"/>\n  </Style>\n</UserControl>"));
        Assert.Contains("Center", Names(style + "    <Setter Property=\"HorizontalAlignment\" Value=\"|\"/>\n  </Style>\n</UserControl>"));
        // Nested "^" style: still Button.
        Assert.Contains("Command", Names(style + "    <Style Selector=\"^:pressed\">\n      <Setter Property=\"|\"/>\n    </Style>\n  </Style>\n</UserControl>"));
    }

    [Fact]
    public void EventHandlers()
    {
        if (!Available) return;
        var result = Complete(Head + "  <Button x:Name=\"Save\" Click=\"|\"/>\n</UserControl>", out _);
        var create = result.Items.First();
        Assert.Equal("<New Event Handler>", create.DisplayText);
        Assert.Equal("Save_Click", create.InsertText);
        Assert.Equal("SampleApp.Views.DemoView", create.NewHandler!.ClassName);
        Assert.Equal("Avalonia.Interactivity.RoutedEventArgs", create.NewHandler.ArgsTypeName);
        Assert.Contains(result.Items, i => i.DisplayText == "OkButton_Click");

        const string source = "using Avalonia.Controls;\nusing Avalonia.Interactivity;\n\nnamespace SampleApp.Views;\n\npublic partial class DemoView : UserControl\n{\n    public DemoView() => InitializeComponent();\n}\n";
        var edit = CodeBehindEditor.CreateHandler(source, create.NewHandler, out var caret);
        Assert.NotNull(edit);
        var updated = source.Insert(edit!.Offset, edit.Text);
        Assert.Contains("    public DemoView() => InitializeComponent();\n\n    private void Save_Click(object? sender, RoutedEventArgs e)\n    {\n        \n    }\n}\n", updated);
        Assert.Equal("        ", updated.Substring(caret - 8, 8));
    }

    [Fact]
    public void QuickInfo_AndDefinition()
    {
        if (!Available) return;
        var service = new XamlLanguageService(Metadata.Value);
        QuickInfo Info(string xaml)
        {
            var (text, offset) = Caret(xaml);
            var info = service.GetQuickInfo(text, offset);
            Assert.True(info != null, "no quick info for: " + xaml.Substring(Head.Length));
            return info!;
        }
        DefinitionTarget Definition(string xaml)
        {
            var (text, offset) = Caret(xaml);
            var target = service.GetDefinition(text, offset);
            Assert.True(target != null, "no definition for: " + xaml.Substring(Head.Length));
            return target!;
        }

        Assert.Equal("class Avalonia.Controls.Button", Info(Head + "  <But|ton/>\n</UserControl>").Signature);
        var content = Info(Head + "  <Button Cont|ent=\"a\"/>\n</UserControl>");
        Assert.Equal("Object ContentControl.Content", content.Signature);
        Assert.Equal("P:Avalonia.Controls.ContentControl.Content", content.DocumentationId);
        Assert.Contains("x:DataType: SampleApp.ViewModels.MainViewModel", content.Notes);
        Assert.Equal("event Button.Click (RoutedEventArgs)", Info(Head + "  <Button Cl|ick=\"a\"/>\n</UserControl>").Signature);
        Assert.Equal("(attached) Int32 Grid.Row", Info(Head + "  <Button Grid.R|ow=\"1\"/>\n</UserControl>").Signature);
        Assert.Equal("class Avalonia.Controls.Grid", Info(Head + "  <Button Gr|id.Row=\"1\"/>\n</UserControl>").Signature);
        Assert.Equal("String PersonViewModel.Name", Info(Head + "  <TextBlock Text=\"{Binding Person.Na|me}\"/>\n</UserControl>").Signature);
        Assert.Equal("Avalonia.Layout.HorizontalAlignment.Center", Info(Head + "  <Button HorizontalAlignment=\"Cen|ter\"/>\n</UserControl>").Signature);

        var docs = DocumentationProvider.For(Metadata.Value);
        var summary = docs.GetSummary(content.DocumentationId);
        _out.WriteLine("Content: " + summary);
        Assert.False(string.IsNullOrEmpty(summary));
        Assert.False(string.IsNullOrEmpty(docs.GetSummary("T:Avalonia.Controls.Button")));

        var person = Definition(Head + "  <TextBlock Text=\"{Binding Person.Na|me}\"/>\n</UserControl>");
        Assert.Equal((DefinitionKind.Member, "SampleApp.ViewModels.PersonViewModel", "Name"), (person.Kind, person.TypeName, person.MemberName));
        // A command bound straight to a method of the data context (#10).
        var method = Definition(Head + "  <Button Command=\"{Binding AddPer|son}\"/>\n</UserControl>");
        Assert.Equal((DefinitionKind.Member, "SampleApp.ViewModels.MainViewModel", "AddPerson"), (method.Kind, method.TypeName, method.MemberName));
        var methodInfo = Info(Head + "  <Button Command=\"{Binding AddPer|son}\"/>\n</UserControl>");
        Assert.Equal("void MainViewModel.AddPerson()", methodInfo.Signature);
        Assert.Equal("M:SampleApp.ViewModels.MainViewModel.AddPerson", methodInfo.DocumentationId);
        var handler = Definition(Head + "  <Button Click=\"OkButton_Cl|ick\"/>\n</UserControl>");
        Assert.Equal((DefinitionKind.Member, "SampleApp.Views.DemoView", "OkButton_Click"), (handler.Kind, handler.TypeName, handler.MemberName));
        var type = Definition(Head + "  <vm:MainVi|ewModel/>\n</UserControl>");
        Assert.Equal((DefinitionKind.Type, "SampleApp.ViewModels.MainViewModel"), (type.Kind, type.TypeName));
        var key = Head + "  <UserControl.Resources>\n    <SolidColorBrush x:Key=\"Accent\" Color=\"Red\"/>\n  </UserControl.Resources>\n  <Button Background=\"{StaticResource Acc|ent}\"/>\n</UserControl>";
        var resource = Definition(key);
        Assert.Equal(DefinitionKind.Document, resource.Kind);
        Assert.Equal(key.IndexOf("Accent\" Color", StringComparison.Ordinal), resource.DocumentOffset);

        // Source lookup in the sample project.
        var root = new DirectoryInfo(Metadata.Value.Directory!).Parent!.Parent!.Parent!.FullName;
        var location = SourceLocator.Find(new[] { root }, person.TypeName!, person.MemberName);
        Assert.NotNull(location);
        Assert.EndsWith("MainViewModel.cs", location!.FilePath);
        Assert.Equal(8, location.Line);
        var methodLocation = SourceLocator.Find(new[] { root }, method.TypeName!, method.MemberName);
        Assert.EndsWith("MainViewModel.cs", methodLocation!.FilePath);
        Assert.Equal(23, methodLocation.Line);
        var handlerLocation = SourceLocator.Find(new[] { root }, handler.TypeName!, handler.MemberName);
        Assert.EndsWith("DemoView.axaml.cs", handlerLocation!.FilePath);
        Assert.Equal(10, handlerLocation.Line);
        Assert.EndsWith("Badge.cs", SourceLocator.Find(new[] { root }, "SampleApp.Controls.Badge", null)!.FilePath);
    }

    [Fact]
    public void MarkupExtensionTokens()
    {
        const string xaml = "<TextBlock Text=\"{Binding Person.Name, Mode=OneWay, Converter={StaticResource conv}}\" Tag=\"{}{literal}\" />";
        var tokens = XamlLanguageService.GetMarkupExtensionTokens(xaml)
            .Select(t => t.Kind + ":" + xaml.Substring(t.Start, t.Length)).ToArray();
        Assert.Equal(new[]
        {
            "Brace:{", "ExtensionName:Binding", "ParameterValue:Person.Name", "Operator:,",
            "ParameterName:Mode", "Operator:=", "ParameterValue:OneWay", "Operator:,",
            "ParameterName:Converter", "Operator:=",
            "Brace:{", "ExtensionName:StaticResource", "ParameterValue:conv", "Brace:}", "Brace:}",
        }, tokens);
        // Unfinished input never throws.
        foreach (var broken in new[] { "<a b=\"{", "<a b=\"{Binding", "<a b=\"{Binding X,", "<a b=\"{Binding X={", "<a b=\"{ }" })
            XamlLanguageService.GetMarkupExtensionTokens(broken);
    }

    [Fact]
    public void Colors()
    {
        if (!Available) return;
        var xaml = Head + "  <Border Background=\"SteelBlue\" BorderBrush=\"#80FF0000\" Tag=\"Red\" Name=\"#abc\" />\n" +
                   "  <Style Selector=\"Button\"><Setter Property=\"Foreground\" Value=\"white\" /></Style>\n</UserControl>";
        var colors = new XamlLanguageService(Metadata.Value).GetColors(xaml)
            .Select(c => xaml.Substring(c.Start, c.Length) + $"={c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}").ToArray();
        // Tag="Red" is just a string; hex values count anywhere.
        Assert.Equal(new[] { "SteelBlue=FF4682B4", "#80FF0000=80FF0000", "#abc=FFAABBCC", "white=FFFFFFFF" }, colors);
    }

    [Fact]
    public void Snippets()
    {
        if (!Available) return;
        var grid = Commit(Head + "  <Grid>\n    <|\n  </Grid>\n</UserControl>", "Grid.RowDefinitions (rows)");
        Assert.Contains("    <Grid.RowDefinitions>\n      <RowDefinition Height=\"|Auto\" />\n      <RowDefinition Height=\"*\" />\n    </Grid.RowDefinitions>\n", grid);
        var setter = Commit(Head + "  <Style Selector=\"Button\">\n    <|\n  </Style>\n</UserControl>", "Setter (Property, Value)");
        Assert.Contains("    <Setter Property=\"|\" Value=\"\" />\n", setter);
        Assert.DoesNotContain("Setter (Property, Value)", Names(Head + "  <Grid>\n    <|\n  </Grid>\n</UserControl>"));
    }

    [Fact]
    public void Scanner_SurvivesBrokenDocuments()
    {
        var service = new XamlLanguageService(Metadata.Value);
        foreach (var text in new[] { "", "<", "<a b=\"", "<a b='c' d", "</", "<!-- x", "<a><b></a></b>", "<a b=\"{Binding", "<Style Selector=\"^:", "<a x:=\"" })
        {
            for (var i = 0; i <= text.Length; i++)
            {
                service.GetCompletions(text, i);
                service.GetQuickInfo(text, i);
                service.GetDefinition(text, i);
            }
        }
    }
}
