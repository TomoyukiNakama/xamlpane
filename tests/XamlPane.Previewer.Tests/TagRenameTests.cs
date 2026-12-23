using XamlPane.LanguageService;
using Xunit;

namespace XamlPane.Previewer.Tests;

/// <summary>Renaming the other tag of an element as one of its names is edited (#9).</summary>
public class TagRenameTests
{
    /// <summary>Applies one change and the rename it causes; null when nothing is renamed.</summary>
    private static string? Edit(string before, int start, int oldLength, string inserted) => Apply(before, start, oldLength, inserted, out _);

    private static string? Apply(string before, int start, int oldLength, string inserted, out int shift)
    {
        shift = 0;
        var after = before.Substring(0, start) + inserted + before.Substring(start + oldLength);
        var edit = TagRename.GetEdit(before, start, oldLength, after);
        if (edit == null) return null;
        if (edit.Start < start) shift = edit.NewName.Length - edit.Length;
        return after.Substring(0, edit.Start) + edit.NewName + after.Substring(edit.Start + edit.Length);
    }

    /// <summary>Selects the name at <paramref name="nameStart"/> and types <paramref name="typed"/> over it, one character at a time.</summary>
    private static string Type(string text, int nameStart, int nameLength, string typed)
    {
        for (var i = 0; i < typed.Length; i++)
        {
            text = Apply(text, nameStart + i, i == 0 ? nameLength : 0, typed.Substring(i, 1), out var shift) ?? Fail(text);
            nameStart += shift; // the other tag came first
        }
        return text;
    }

    private static string Fail(string text)
    {
        Assert.Fail("no rename in: " + text);
        return text;
    }

    [Fact]
    public void OpeningTag_RenamesItsClosingTag()
    {
        // The issue's example: the outer element, not the first closing tag.
        const string text = "<TextBlock><TextBlock></TextBlock></TextBlock>";
        Assert.Equal("<Button><TextBlock></TextBlock></Button>", Type(text, 1, "TextBlock".Length, "Button"));
        Assert.Equal("<TextBlock><Button></Button></TextBlock>", Type(text, 12, "TextBlock".Length, "Button"));
    }

    [Fact]
    public void ClosingTag_RenamesItsOpeningTag()
    {
        const string text = "<StackPanel>\n  <TextBlock Text=\"a\" />\n</StackPanel>";
        var closing = text.LastIndexOf("StackPanel", System.StringComparison.Ordinal);
        Assert.Equal("<Grid>\n  <TextBlock Text=\"a\" />\n</Grid>", Type(text, closing, "StackPanel".Length, "Grid"));
    }

    [Fact]
    public void SingleCharacterEdits()
    {
        // Backspace at the end of the name, a character inserted in the middle, a prefix and a property element.
        Assert.Equal("<Butto></Butto>", Edit("<Button></Button>", 6, 1, ""));
        Assert.Equal("<Buxtton></Buxtton>", Edit("<Button></Button>", 3, 0, "x"));
        Assert.Equal("<ui:Button></ui:Button>", Edit("<Button></Button>", 1, 0, "ui:"));
        Assert.Equal("<Grid.ColumnDefinitions></Grid.ColumnDefinitions>", Edit("<Grid.RowDefinitions></Grid.RowDefinitions>", 6, 3, "Column"));
    }

    [Fact]
    public void NameDeletedAndRetyped()
    {
        var text = Edit("<Border><Button /></Border>", 1, "Border".Length, "");
        Assert.Equal("<><Button /></>", text);
        text = Edit(text!, 1, 0, "G");
        Assert.Equal("<G><Button /></G>", text);
    }

    [Fact]
    public void AttributesCommentsAndNesting()
    {
        const string text =
            "<?xml version=\"1.0\"?>\n" +
            "<Panel Tag=\"a > b\" Name='</Panel>'>\n" +
            "  <!-- <Panel> -->\n" +
            "  <Panel><TextBlock /></Panel>\n" +
            "  <![CDATA[ </Panel> ]]>\n" +
            "</Panel>";
        var renamed = Edit(text, text.IndexOf("<Panel", System.StringComparison.Ordinal) + 1, 5, "Grid");
        Assert.Equal(text.Replace("<Panel Tag", "<Grid Tag").Replace("]]>\n</Panel>", "]]>\n</Grid>"), renamed);
    }

    [Fact]
    public void NothingToRename()
    {
        // A space typed after the name (an attribute follows), a self-closing element, a change outside the name,
        // a change beyond the name, tags that don't match.
        Assert.Null(Edit("<Button></Button>", 7, 0, " "));
        Assert.Null(Edit("<Button />", 3, 0, "x"));
        Assert.Null(Edit("<Button Content=\"a\"></Button>", 17, 0, "b"));
        Assert.Null(Edit("<Button></Button>", 4, 6, ""));
        Assert.Null(Edit("<Button></Border>", 3, 0, "x"));
        Assert.Null(Edit("", 0, 0, "<"));
    }
}
