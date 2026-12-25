using System.Reflection;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

// A subreport link stores the child field that it selects on as a list and a slot, without a name.
public sealed class LinkedFieldRemovalTests
{
    private const string Child = "/1";

    private static ReportDocument Open(byte[] report) => ReportDocument.Open(report);

    private static byte[] Table() => ReportDocument.CreateFromTable("sales",
        [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]);

    private static LayoutObject Subreport(ReportDocument doc) => Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "Sub");

    private static SubreportFieldLink Link(ReportDocument doc) => Assert.Single(Subreport(doc).SubreportLinks!);

    private static (ReportDefinitionPart Part, ReportLayout Layout) Scope(ReportDocument doc, string scope) =>
        ((ReportDefinitionPart, ReportLayout))typeof(ReportDocument).GetMethod("WritableScope", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(doc, [scope])!;

    private static ReportDocument WithSubreport(params string[] parameters)
    {
        var doc = Open(Open(Table()).InsertControl(new("", 0, "Subreport", "Sub", new(0, 0, 6000, 600)) { Report = Table(), ReportName = "Sub.rpt" }));
        foreach (string name in parameters)
            doc = Open(doc.SetParameter(new(Child, "Create", Definition: new() { Name = name, Type = "Number" })));
        return doc;
    }

    [Fact]
    public void DeletingAPlacedParameterKeepsTheFormulaThatALinkSelectsOn()
    {
        var doc = WithSubreport("Limit", "Key");
        doc = Open(doc.InsertControl(new(Child, 0, "Field", "P1", new(100, 0, 1500, 240)) { Binding = "?Limit", BindingKind = "Parameter" }));
        int index = Scope(doc, Child).Part.Controls.FindIndex(c => c.Name == "P1");
        doc = Open(doc.SetObjectFormat(new(new(Child, index) { FormatDialog = true }, [new("FontColor", Formula: "crRed", Syntax: "Crystal")])));
        doc = Open(doc.SetScript(new(Child, "Twice", "Crystal", "Number", "{sales.amount} * 2")));
        doc = Open(doc.SetScript(new(Child, "Thrice", "Crystal", "Number", "{sales.amount} * 3")));
        doc = Open(doc.SetSubreportLink(new(Subreport(doc).Id, "Key", "sales.amount", "Add") { SelectData = true, SelectionField = "@Twice" }));
        Assert.Equal(("@Twice", true, true), (Link(doc).SelectionField, Link(doc).CanRemove, Link(doc).CanSetSelection));

        doc = Open(doc.SetParameter(new(Child, "Delete", "Limit")));

        Assert.Equal(("@Twice", true, true), (Link(doc).SelectionField, Link(doc).CanRemove, Link(doc).CanSetSelection));
        Assert.Equal(["Key"], doc.Layout.Subreports.Single().Layout.ParameterDefinitions!.Select(p => p.Definition.Name));
        // The condition is gone, or empty where the link holds its slot.
        Assert.DoesNotContain(Scope(doc, Child).Part.Formulas.OfType<NativeFormula>(), f => f.Text == "crRed");
    }

    // An earlier version offered the condition of a format as a field to link on. Such a link can still be changed and removed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALinkThatSelectsOnAConditionCanBeRemoved(bool twoOfTheName)
    {
        var doc = Open(WithSubreport("Key").SetScript(new(Child, "Twice", "Crystal", "Number", "{sales.amount} * 2")));
        doc = Open(doc.SetScript(new(Child, "Twicf", "Crystal", "Number", "{sales.amount} * 2")));
        doc = Open(doc.SetSubreportLink(new(Subreport(doc).Id, "Key", "sales.amount", "Add") { SelectData = true, SelectionField = "@Twice" }));
        doc = Open(NativeReportFixture.ReplaceContents(doc.SaveDesign(new()), "Subdocument 1", stored =>
        {
            byte[] payload = ContentsCodec.Decode(stored);
            // The purpose follows the text of the formula.
            byte[] text = [.. System.Text.Encoding.UTF8.GetBytes("{sales.amount} * 2"), 0, 0];
            for (int mask = 0; mask < 256; mask++)
                for (int at; (at = payload.AsSpan().IndexOf(text.Select(b => (byte)(b ^ mask)).ToArray())) >= 0;) payload[at + text.Length - 1] = (byte)(6 ^ mask);
            // Each object can have a condition of the same name.
            byte[] name = System.Text.Encoding.UTF8.GetBytes("Twicf");
            for (int mask = 0; mask < 256 && twoOfTheName; mask++)
                for (int at; (at = payload.AsSpan().IndexOf(name.Select(b => (byte)(b ^ mask)).ToArray())) >= 0;) payload[at + 4] = (byte)('e' ^ mask);
            return ContentsCodec.Encode(payload, stored);
        }));
        Assert.Equal(6, Scope(doc, Child).Part.Formulas.OfType<NativeFormula>().First(f => f.Name == "Twice").Purpose);
        Assert.DoesNotContain(doc.Layout.Subreports.Single().Layout.ReportFields, f => f.Source == "@Twice");
        Assert.Equal(("@Twice", true, true), (Link(doc).SelectionField, Link(doc).CanRemove, Link(doc).CanSetSelection));
        Assert.Empty(Subreport(Open(doc.SetSubreportLink(new(Subreport(doc).Id, "Key", null, "Remove")))).SubreportLinks ?? []);
    }

    [Fact]
    public void DeletingAParameterKeepsTheLaterParameterThatALinkSelectsOn()
    {
        var doc = WithSubreport("Limit", "Key", "Other", "Third");
        doc = Open(doc.SetSubreportLink(new(Subreport(doc).Id, "Key", "sales.amount", "Add") { SelectData = true, SelectionField = "sales.amount" }));
        // Crystal can store a parameter as the field to select on. The editors do not offer one.
        var selection = Assert.Single(doc.Layout.Subreports.Single().Layout.Scripts, s => s.Kind == "Record selection");
        doc = Open(doc.SetScript(new(Child, selection.Name, "Crystal", "Boolean", selection.Text.Replace("{sales.amount}", "{?Other}"))
            { Kind = selection.Kind, Ordinal = selection.Ordinal }));
        var other = Scope(doc, Child).Part.ReportFields.LinkSources.Single(f => f.Source == "?Other");
        var main = Scope(doc, "").Part;
        doc = Open((byte[])typeof(ReportDocument).GetMethod("WriteContents", BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(ReportDefinitionPart), typeof(byte[])])!.Invoke(doc, [main, NativeSubreportLink.SetSelection(main, [Link(doc)], other)])!);
        Assert.Equal(("?Other", true), (Link(doc).SelectionField, Link(doc).CanSetSelection));

        doc = Open(doc.SetParameter(new(Child, "Delete", "Limit")));

        Assert.Equal(("?Other", true, true), (Link(doc).SelectionField, Link(doc).CanRemove, Link(doc).CanSetSelection));
        // Without the comparison in the record selection the link alone uses the parameter.
        selection = Assert.Single(doc.Layout.Subreports.Single().Layout.Scripts, s => s.Kind == "Record selection");
        doc = Open(doc.SetScript(new(Child, selection.Name, "Crystal", "Boolean", "") { Kind = selection.Kind, Ordinal = selection.Ordinal }));
        Assert.Contains("subreport link", Assert.Throws<ArgumentException>(() => doc.SetParameter(new(Child, "Delete", "Other"))).Message);
    }
}
