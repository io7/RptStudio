using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class FormulaGroupTests
{
    private static byte[] Template => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TransitTime.rpt"));
    private static string Shipments => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TransitShipments.json"));

    [Fact]
    public async Task TransitDaysAgreeBetweenTheRowPreviewAndPrintedGroupSubtotalsAfterNativeSave()
    {
        var doc = ReportDocument.Open(Template);
        var (section, index, field) = Assert.Single(doc.Layout.Sections.SelectMany((s, i) =>
            s.Objects.Select((o, j) => (i, j, o))), x => x.o.Name == "GroupDayVal");
        var editedFont = field.Font! with { Bold = !field.Font!.Bold };
        var saved = doc.SaveDesign(new DesignChanges { Fonts = { [field.Id] = editedFont } });
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(editedFont, reopened.Layout.Sections[section].Objects[index].Font);
        using var data = JsonDocument.Parse(Shipments);
        var days = data.RootElement.GetProperty("rows").EnumerateArray()
            .Select(r => reopened.PreviewRow("", r.GetRawText()).Sections[section].Objects[index].Text);
        Assert.Equal(new[] { "2.0", "5.0", "2.0" }, days);
        var printed = await PrintedReport.RenderAsync(saved, data.RootElement);
        var page = PrintedReport.ReadPage(printed.Pdf, 1);
        Assert.Equal(1, page.Count);
        var groups = Regex.Split(page.Text, @"Transit days:[ \t]*");
        Assert.Equal(3, groups.Length);
        Assert.Matches(@"^2(?:\.0+)?\b", groups[1]);
        Assert.Matches(@"^5(?:\.0+)?\b", groups[2]);
        Assert.Contains("Shipments: 2 Weight (kg): 11.00 Cost: 15.00", groups[1]);
        Assert.Contains("Shipments: 1 Weight (kg): 11.00 Cost: 13.00", groups[2]);
    }

    [Fact]
    public async Task NumericOrderAndMissingDeliveriesRespectTheSavedRecordSelection()
    {
        var input = JsonNode.Parse(Shipments)!;
        var rows = input["rows"]!.AsArray();
        foreach (var (id, delivery) in new[] { (4,"2025-10-11T06:00:00"), (5,(string?)null), (6,"2025-10-01T06:00:00") })
        {
            var shipment = rows[0]!.DeepClone();
            shipment["shipment.shipment_id"] = id;
            shipment["shipment.actual_delivery"] = delivery;
            rows.Add(shipment);
        }
        var data = JsonSerializer.SerializeToElement(input);
        using var stream = new MemoryStream(Template);
        var model = RptParser.Parse(stream).Report!;
        var originalRows = new Dictionary<DataRow, JsonElement>();
        var bindings = PrintData.Read(data, model, originalRows);
        PrintRecordFormulas.Apply(model, ReportDocument.Open(Template).Layout, bindings, originalRows, DateOnly.MinValue);
        var formula = model.Fields.OfType<FormulaField>().Single(f => f.Name == "TransitDays");
        var column = bindings.Data!.Columns[formula.FormulaText.Trim('{','}')]!;
        Assert.Equal(typeof(decimal), column.DataType);
        Assert.Equal(new object[] { 2m, 5m, 2m, 10m, DBNull.Value, 0m }, bindings.Data.Rows.Cast<DataRow>().Select(row => row[column]));
        Assert.Equal("@TransitDays", Assert.Single(model.Groups).FieldName);

        var result = await PrintedReport.RenderAsync(Template, data);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        var allPages = string.Join("\n", Enumerable.Range(1,first.Count).Select(n =>
            n == 1 ? first.Text : PrintedReport.ReadPage(result.Pdf, n).Text));
        var groups = Regex.Matches(allPages, @"Transit days:[ \t]*([\d.]+)").Select(m => m.Groups[1].Value);
        Assert.Equal(new[] { "0.00", "2.00", "5.00", "10.00" }, groups);
        Assert.Contains("5TOTAL SHIPMENTS ANALYZED", allPages);
    }

    [Theory]
    [InlineData("{shipment.cost} * 1.5", true)]
    [InlineData("Round(Abs({shipment.cost}), 2)", true)]
    [InlineData("{?ParentKey} + 1", false)]
    [InlineData("Previous({shipment.cost})", false)]
    [InlineData("WhilePrintingRecords; {shipment.cost}", false)]
    [InlineData("Abs({#RunningTotal})", false)]
    [InlineData("Sum({shipment.cost})", false)]
    [InlineData("{@OtherFormula}", false)]
    public void OnlyNumericRecordArithmeticIsProjectedBeforeGrouping(string text, bool expected)
    {
        var formula = new FormulaField { FormulaText = text, ResultType = "Float64" };
        Assert.Equal(expected, CrystalExpressions.IsNumericRecordGroup(formula));
        formula.DefaultValuesForNulls = true;
        Assert.False(CrystalExpressions.IsNumericRecordGroup(formula));
    }

    [Fact]
    public void RepeatedPlacementsShareOneProjectionAndKeepTheirParameterDependentGroup()
    {
        var parentBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
        using var mainStream = new MemoryStream(parentBytes);
        using var childStream = new MemoryStream(Template);
        var parent = RptParser.Parse(mainStream).Report!;
        var child = RptParser.Parse(childStream).Report!;
        child.Groups.Add(new GroupDefinition { FieldName = "@ByParent" });
        var parameter = new FormulaField { Name = "ByParent", FormulaText = "{?Parent key} + 1", ResultType = "Float64" };
        child.Fields.Add(parameter);
        foreach (string name in new[] { "ByOrigin", "ByDestination" })
            parent.Sections[0].Objects.Add(new SubreportObject { Name = name, SubreportName = "Freight", Report = child, SubdocumentIndex = 0 });
        var parentLayout = ReportDocument.Open(parentBytes).Layout;
        var childLayout = ReportDocument.Open(Template).Layout;
        var formulas = new Dictionary<string, ReportFormula>(childLayout.Formulas) { ["ByParent"] = new(parameter.FormulaText) };
        parentLayout = parentLayout with { Subreports = [new("/0", "Freight", childLayout with { Formulas = formulas })] };
        using var input = JsonDocument.Parse(Shipments);
        var data = JsonSerializer.SerializeToElement(new { subreports = new { Freight = input.RootElement.GetProperty("rows") } });
        var originalRows = new Dictionary<DataRow,JsonElement>();
        var bindings = PrintData.Read(data, parent, originalRows);
        var table = bindings.SubreportData["Freight"];
        int beforeCount = table.Columns.Count;
        PrintRecordFormulas.Apply(parent, parentLayout, bindings, originalRows, DateOnly.MinValue);
        Assert.Equal(beforeCount + 1, table.Columns.Count);
        Assert.Equal("{?Parent key} + 1", parameter.FormulaText);
        Assert.Equal(new[] { "@TransitDays", "@ByParent" }, child.Groups.Select(g => g.FieldName));
    }
}
