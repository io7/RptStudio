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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedPlacementsShareTheGroupFieldAcrossTheirDataAndKeepTheirParameterDependentGroup(bool separateData)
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
            parent.Sections[0].Objects.Add(new SubreportObject { Name = name, SubreportName = name, ReportName = "Freight", Report = child, SubdocumentIndex = 0 });
        var parentLayout = ReportDocument.Open(parentBytes).Layout;
        var childLayout = ReportDocument.Open(Template).Layout;
        var formulas = new Dictionary<string, ReportFormula>(childLayout.Formulas) { ["ByParent"] = new(parameter.FormulaText) };
        parentLayout = parentLayout with { Subreports = [new("/0", "Freight", childLayout with { Formulas = formulas })] };
        using var input = JsonDocument.Parse(Shipments);
        var rows = input.RootElement.GetProperty("rows");
        var second = JsonNode.Parse(rows[1].GetRawText())!;
        second["RptStudioRecordValue1"] = "keep this source column";
        var data = separateData
            ? JsonSerializer.SerializeToElement(new { subreports = new { ByOrigin = rows, ByDestination = new[] { second } } })
            : JsonSerializer.SerializeToElement(new { subreports = new { Freight = rows } });
        var originalRows = new Dictionary<DataRow,JsonElement>();
        var bindings = PrintData.Read(data, parent, originalRows);
        var table = bindings.SubreportData[separateData ? "ByOrigin" : "Freight"];
        int beforeCount = table.Columns.Count;
        PrintRecordFormulas.Apply(parent, parentLayout, bindings, originalRows, DateOnly.MinValue);
        Assert.Equal(beforeCount + 1, table.Columns.Count);
        var field = child.Fields.OfType<FormulaField>().Single(f => f.Name == "TransitDays").FormulaText.Trim('{', '}');
        Assert.True(table.Columns.Contains(field));
        Assert.Equal(new[] { 2m, 5m, 2m }, table.Rows.Cast<DataRow>().Select(row => (decimal)row[field]));
        if (separateData)
        {
            var other = bindings.SubreportData["ByDestination"];
            Assert.Equal(5m, other.Rows[0][field]);
            Assert.Equal("keep this source column", other.Rows[0]["RptStudioRecordValue1"]);
        }
        Assert.Equal("{?Parent key} + 1", parameter.FormulaText);
        Assert.Equal(new[] { "@TransitDays", "@ByParent" }, child.Groups.Select(g => g.FieldName));
    }

    [Fact]
    public void DeferredErrorsIdentifyTheInputRowAcrossBatchesAndKeepExplicitNullOverrides()
    {
        var layout = ReportDocument.Open(Template).Layout with { Formulas = new Dictionary<string, ReportFormula> {
            ["Ratio"] = new("1 / {denominator}") } };
        var rows = Enumerable.Range(0, 67).Select(index => index switch
        {
            0 or 65 => JsonSerializer.SerializeToElement(new { denominator = 0 }),
            66 => JsonSerializer.Deserialize<JsonElement>("""{"denominator":0,"@Ratio":null}"""),
            _ => JsonSerializer.SerializeToElement(new { denominator = 2 })
        });
        var errors = new List<int>();
        var results = RecordFormulas.Project(rows, layout, ["@Ratio"], DateOnly.MinValue, (index, field, answer) =>
        {
            Assert.Equal("@Ratio", field);
            Assert.Contains("zero", answer.Error);
            Assert.False(answer.NativeError);
            errors.Add(index);
        }).ToArray();
        Assert.Equal(new[] { 0, 65 }, errors);
        Assert.Equal(0.5m, results[64].GetProperty("@Ratio").GetDecimal());
        Assert.Equal(JsonValueKind.Null, results[66].GetProperty("@Ratio").ValueKind);
    }

    [Fact]
    public async Task AnExcludedZeroDivisorDoesNotPreventTheOtherRowsFromPrintingInTheirDateGroups()
    {
        using var stream = new MemoryStream(Template);
        var model = RptParser.Parse(stream).Report!;
        var field = model.Fields.OfType<FormulaField>().Single(f => f.Name == "TransitDays");
        field.FormulaText = "(" + field.FormulaText.Trim().TrimEnd(';') + ") / {shipment.volume_m3}";
        model.RecordSelectionFormula = "{shipment.volume_m3} > 0";
        var layout = ReportDocument.Open(Template).Layout;
        layout = layout with { Formulas = new Dictionary<string, ReportFormula>(layout.Formulas) { [field.Name] = new(field.FormulaText) } };
        var input = JsonNode.Parse(Shipments)!;
        var rows = input["rows"]!.AsArray();
        foreach (var row in rows) row!["shipment.volume_m3"] = 1;
        var excluded = rows[0]!.DeepClone();
        excluded["shipment.volume_m3"] = 0;
        excluded["shipment.freight_cost"] = 999;
        rows.Insert(1, excluded);
        var originals = new Dictionary<DataRow, JsonElement>();
        var bindings = PrintData.Read(JsonSerializer.SerializeToElement(input), model, originals);
        PrintRecordFormulas.Apply(model, layout, bindings, originals, DateOnly.MinValue);
        var pdf = await ModelPrinter.RenderAsync(model, bindings, new HashSet<string>());
        string page = PrintedReport.ReadPage(pdf.Pdf, 1).Text;
        Assert.Contains("Transit days: 2.00", page);
        Assert.Contains("Transit days: 5.00", page);
        Assert.Contains("Weight (kg): 11.00 Cost: 15.00", page);
        Assert.Contains("Weight (kg): 11.00 Cost: 13.00", page);
        Assert.DoesNotContain("999", page);
    }
}
