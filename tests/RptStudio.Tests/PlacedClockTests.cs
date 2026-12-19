using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ModificationFormulaTests
{
    private static ReportDocument PlaceClock(ReportDocument document, string scope, string name, string kind, int left, string source = "Modification") =>
        ReportDocument.Open(document.InsertControl(new(scope, 0, "Field", name, new(left, 0, 3100, 265))
            { BindingKind = "Special", Binding = source + " " + kind }));

    [Theory]
    [InlineData("Crystal", "Year(CurrentFieldValue) <> 2002")]
    [InlineData("Basic", "Formula = Year(CurrentFieldValue) <> 2002")]
    public async Task PlacedSpecialFieldsKeepTheirNativeBindingTypeAndCurrentValue(string syntax, string condition)
    {
        var doc = ReportDocument.Open(WithClock(Fixture("BasicSyntax"), "", 2_452_337, 11_045));
        // An existing formula with the evaluation helper's preferred name must keep its own value.
        doc = ReportDocument.Open(doc.SetScript(new("", "RptStudioModificationDate", "Crystal", "Number", "7182")));
        doc = ReportDocument.Open(doc.InsertControl(new("", 0, "Field", "RealFormula", new(6400, 0, 2200, 265))
            { BindingKind = "Formula", Binding = "@RptStudioModificationDate" }));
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
        Assert.Equal(" 3.04.05", observed["SavedHour"].Text);
        Assert.Equal("7182.0", observed["RealFormula"].Text);
        Assert.Single(doc.Layout.Scripts, s => s.Name.StartsWith("RptStudioModification", StringComparison.Ordinal));
        foreach (var data in new[] { """{"rows":[{"customer.name":"Marker","customer.tier":"A","customer.account_code":"Fixture","customer.credit_limit":2}]}""", """{"rows":[]}""" })
        {
            var text = await PrintHeading(native, data);
            Assert.Contains("3/4/2002", text);
            Assert.Contains("3.04.05", text);
        }
    }

    [Theory]
    [InlineData("Crystal", "Year(CurrentFieldValue) <> 2010")]
    [InlineData("Basic", "Formula = Year(CurrentFieldValue) <> 2010")]
    public async Task PlacedPrintFieldsKeepTheirTypesAndValuesBesideTheSavedFields(string syntax, string condition)
    {
        var doc = ReportDocument.Open(WithClock(Fixture("BasicSyntax"), "", 2_452_337, 11_045));
        doc = PlaceClock(doc, "", "SavedDay", "Date", 0);
        doc = PlaceClock(doc, "", "PrintDay", "Date", 2400, "Print");
        doc = PlaceClock(doc, "", "SavedHour", "Time", 4700);
        doc = PlaceClock(doc, "", "PrintHour", "Time", 7000, "Print");
        var choices = doc.Layout.FormulaReferences.Single(g => g.Pane == "Report Fields" && g.Name == "Special fields");
        Assert.Contains(new FormulaComponent("Print Date", "PrintDate"), choices.Items);
        Assert.Contains(new FormulaComponent("Print Time", "PrintTime"), choices.Items);
        var day = new FormatTarget("", doc.Layout.Sections[0].Objects.Single(o => o.Name == "PrintDay").FormatIndex!.Value);
        Assert.Contains(doc.InspectFormat(day).Properties, e => e.Tab == "Date" && e.Key == "DateOrder");
        doc = ReportDocument.Open(doc.SetObjectFormat(new(day, [new("Suppress", Formula: condition, Syntax: syntax)])));
        var time = new FormatTarget("", doc.Layout.Sections[0].Objects.Single(o => o.Name == "PrintHour").FormatIndex!.Value);
        Assert.Contains(doc.InspectFormat(time).Properties, e => e.Tab == "Time" && e.Key == "TimeBase");
        doc = ReportDocument.Open(doc.SetObjectFormat(new(time, [new("SystemDefaults", "false"), new("TimeBase", "1"),
            new("HourSeparator", "."), new("MinuteSeparator", ".")])));
        var native = doc.SaveDesign(new());
        var reopened = ReportDocument.Open(native);
        const string row = """{"customer.name":"Marker","customer.tier":"A","customer.account_code":"Fixture","customer.credit_limit":2}""";
        foreach (var (date, hidden) in new[] { ("2010-08-15", false), ("2011-08-15", true) })
        {
            var preview = reopened.PreviewRow("", $$"""{"row":{{row}},"reportDate":"{{date}}","reportTime":"14:35:47"}""");
            Assert.Empty(preview.Diagnostics);
            var values = reopened.Layout.Sections[0].Objects.Zip(preview.Sections[0].Objects).ToDictionary(p => p.First.Name, p => p.Second);
            Assert.Equal(hidden, values["PrintDay"].Hidden);
            Assert.Equal("3/4/2002", values["SavedDay"].Text);
            Assert.Equal(" 3:04:05AM", values["SavedHour"].Text);
            Assert.Equal("14.35.47", values["PrintHour"].Text);
            var page = await PrintHeading(native, $$"""{"rows":[{{row}}],"reportDate":"{{date}}","reportTime":"14:35:47"}""");
            string printedDate = hidden ? "8/15/2011" : "8/15/2010";
            Assert.Equal(!hidden, page.Contains(printedDate));
            Assert.Contains("3/4/2002", page);
            Assert.Contains("3:04:05AM", page);
            Assert.Contains("14.35.47", page);
        }
    }

    [Fact]
    public async Task PlacedPrintTimeInBothScopesUsesTheParentWhileModificationTimeStaysLocal()
    {
        var source = WithClock(Fixture("SharedInvoices"), "", 2_452_337, 11_045);
        source = WithClock(source, "Subdocument 1", 2_452_337, 50_829);
        source = PrintClockTests.SetNativePrintClock(source, "", new(2004, 7, 14), new(13, 24, 36), true);
        source = PrintClockTests.SetNativePrintClock(source, "Subdocument 1", new(2011, 2, 3), new(19, 42, 55), true);
        var doc = ReportDocument.Open(source);
        foreach (var (scope, printLeft, modifiedLeft) in new[] { ("", 3000, 6100), ("/1", 0, 2500) })
        {
            doc = PlaceClock(doc, scope, "WhenPrinted", "Time", printLeft, "Print");
            doc = PlaceClock(doc, scope, "WhenModified", "Time", modifiedLeft);
        }
        var sample = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json"));
        using var data = JsonDocument.Parse(sample);
        foreach (string scope in new[] { "", "/1" })
        {
            var rows = scope.Length == 0 ? data.RootElement.GetProperty("rows") : data.RootElement.GetProperty("subreports").GetProperty(scope);
            var layout = scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout;
            var preview = doc.PreviewRow(scope, rows[0].GetRawText());
            var sites = layout.Sections[0].Objects.Zip(preview.Sections[0].Objects).ToDictionary(p => p.First.Name, p => p.Second.Text);
            Assert.Equal(" 1:24:36PM", sites["WhenPrinted"]);
            Assert.Equal(scope.Length == 0 ? " 3:04:05AM" : " 2:07:09PM", sites["WhenModified"]);
        }
        var page = await PrintHeading(doc.SaveDesign(new()), sample);
        // The two selected customers each print a child heading. Both use the
        // parent print time and the child's own modification time.
        Assert.Equal(3, Regex.Matches(page, "1:24:36PM").Count);
        Assert.DoesNotContain("7:42:55PM", page);
        Assert.Equal(1, Regex.Matches(page, "3:04:05AM").Count);
        Assert.Equal(2, Regex.Matches(page, "2:07:09PM").Count);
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
        Assert.Equal(" 2:07:09PM", placed.Second.Text);
        var text = await PrintHeading(doc.SaveDesign(new()), sample);
        Assert.Contains("3/4/2002", text);
        Assert.Contains("2:07:09PM", text);
    }
}
