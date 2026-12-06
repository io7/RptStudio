using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ModificationFormulaTests
{
    private static ReportDocument PlaceClock(ReportDocument document, string scope, string name, string kind, int left) =>
        ReportDocument.Open(document.InsertControl(new(scope, 0, "Field", name, new(left, 0, 3100, 265))
            { BindingKind = "Special", Binding = "Modification " + kind }));

    [Theory]
    [InlineData("Crystal", "Year(CurrentFieldValue) <> 2002")]
    [InlineData("Basic", "Formula = Year(CurrentFieldValue) <> 2002")]
    public async Task PlacedSpecialFieldsKeepTheirNativeBindingTypeAndCurrentValue(string syntax, string condition)
    {
        var doc = ReportDocument.Open(WithClock(Fixture("BasicSyntax"), "", 2_452_337, 11_045));
        // An existing formula with the evaluation helper's preferred name must keep its own value.
        doc = ReportDocument.Open(doc.SetScript(new("", "RptStudioSavedDate", "Crystal", "Number", "7182")));
        doc = ReportDocument.Open(doc.InsertControl(new("", 0, "Field", "RealFormula", new(6400, 0, 2200, 265))
            { BindingKind = "Formula", Binding = "@RptStudioSavedDate" }));
        doc = PlaceClock(doc, "", "SavedDay", "Date", 0);
        doc = PlaceClock(doc, "", "SavedHour", "Time", 3300);

        var choices = doc.Layout.FormulaReferences.Single(g => g.Pane == "Report Fields" && g.Name == "Special fields");
        Assert.Contains(new FormulaComponent("Modification Date", "ModificationDate"), choices.Items);
        Assert.Contains(new FormulaComponent("Modification Time", "ModificationTime"), choices.Items);
        var fields = doc.Layout.Sections[0].Objects;
        var day = fields.Single(o => o.Name == "SavedDay");
        var time = fields.Single(o => o.Name == "SavedHour");
        Assert.Null(day.BindingType);
        Assert.Null(time.BindingType);
        Assert.Equal("Modification Date", day.Binding);
        Assert.Equal("Modification Time", time.Binding);
        var dateTarget = new FormatTarget("", day.FormatIndex!.Value);
        var timeTarget = new FormatTarget("", time.FormatIndex!.Value);
        Assert.Contains(doc.InspectFormat(dateTarget).Properties, e => e.Tab == "Date" && e.Key == "DateOrder");
        Assert.Contains(doc.InspectFormat(timeTarget).Properties, e => e.Tab == "Time" && e.Key == "TimeBase");
        doc = ReportDocument.Open(doc.SetObjectFormat(new(dateTarget, [new("Suppress", Formula: condition, Syntax: syntax)])));
        timeTarget = new("", doc.Layout.Sections[0].Objects.Single(o => o.Name == "SavedHour").FormatIndex!.Value);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(timeTarget, [new("SystemDefaults", "false"), new("TimeBase", "1"),
            new("HourSeparator", "."), new("MinuteSeparator", ".")])));
        var native = doc.SaveDesign(new());
        doc = ReportDocument.Open(native);
        var preview = doc.PreviewRow("", """{"customer.name":"Marker","customer.tier":"A","customer.account_code":"Fixture","customer.credit_limit":2}""");
        Assert.Empty(preview.Diagnostics);
        var observed = doc.Layout.Sections[0].Objects.Zip(preview.Sections[0].Objects).ToDictionary(pair => pair.First.Name, pair => pair.Second);
        Assert.False(observed["SavedDay"].Hidden);
        Assert.Equal("3/4/2002", observed["SavedDay"].Text);
        Assert.Equal("3.04.05", observed["SavedHour"].Text);
        Assert.Equal("7182.0", observed["RealFormula"].Text);
        Assert.Single(doc.Layout.Scripts, s => s.Name.StartsWith("RptStudioSaved", StringComparison.Ordinal));
        foreach (var data in new[] { """{"rows":[{"customer.name":"Marker","customer.tier":"A","customer.account_code":"Fixture","customer.credit_limit":2}]}""", """{"rows":[]}""" })
        {
            var text = await PrintHeading(native, data);
            Assert.Contains("3/4/2002", text);
            Assert.Contains("3.04.05", text);
        }
    }

    [Fact]
    public async Task PlacedChildFieldsUseTheChildClockAndPreserveTheParentField()
    {
        var source = WithClock(Fixture("SharedInvoices"), "", 2_452_337, 11_045);
        int childDay = new DateOnly(2013, 4, 5).DayNumber + 1_721_425;
        var doc = ReportDocument.Open(WithClock(source, "Subdocument 1", childDay, 50_829));
        doc = PlaceClock(doc, "", "ParentSavedDay", "Date", 5000);
        doc = PlaceClock(doc, "/1", "ChildSavedTime", "Time", 3500);
        var sample = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json"));
        using var rows = JsonDocument.Parse(sample);
        var child = doc.Layout.Subreports.Single(s => s.Id == "/1").Layout;
        var preview = doc.PreviewRow("/1", rows.RootElement.GetProperty("subreports").GetProperty("/1")[0].GetRawText());
        var placed = child.Sections[0].Objects.Zip(preview.Sections[0].Objects).Single(pair => pair.First.Name == "ChildSavedTime");
        Assert.Equal("2:07:09PM", placed.Second.Text);
        var text = await PrintHeading(doc.SaveDesign(new()), sample);
        Assert.Contains("3/4/2002", text);
        Assert.Contains("2:07:09PM", text);
    }
}
