using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class MultiValueParameterTests
{
    private static byte[] Template => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "MultiValuePrompts.rpt"));
    private static JsonObject Sample => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "MultiValuePrompts.json")))!.AsObject();
    private static readonly string[] Stored = ["PECHO|LIMA:2", "N4/2033", "A$32.4745/2033", "BLIMA:38"];

    private static async Task Check(byte[] bytes, JsonObject data, params string[] markers)
    {
        var doc = ReportDocument.Open(bytes);
        JsonObject row = data["parameters"] is JsonObject parameters
            ? new() { ["row"] = new JsonObject(), ["parameters"] = parameters.DeepClone() } : new();
        var preview = doc.PreviewRow("", row.ToJsonString());
        Assert.Empty(preview.Diagnostics);
        var values = preview.Sections.SelectMany(s => s.Objects).Select(o => o.Text).ToArray();
        var print = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(data));
        Assert.Empty(print.Warnings);
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        foreach (string marker in markers)
        {
            Assert.Contains(marker, values);
            Assert.Contains(marker, text);
        }
    }

    [Fact]
    public async Task BothDialectsUseTypedOrderedSelectionsInRowAndPrintedOutput()
    {
        var bytes = Template;
        await Check(bytes, new JsonObject { ["rows"] = new JsonArray(new JsonObject()) }, Stored);
        var data = Sample;
        await Check(bytes, data, "PGOLD|BLUE|GOLD:3", "OPASS", "A$11.3750/2044", "BBLUE:30");
        data["parameters"]!["Choice"] = null;
        await Check(bytes, data, "N3/2055", "BBLUE:30");
        data["parameters"]!["Choice"] = new JsonArray("");
        await Check(bytes, data, "O");
        Assert.Equal(bytes, ReportDocument.Open(bytes).SaveDesign(new()));
    }

    [Fact]
    public void SavedStringsUseSeparateUtf16AndUtf8Lengths()
    {
        // Genuine SP40 tag 49 for AΩ😀Z and LIMA, checked again after SaveAs.
        byte[] data = Convert.FromHexString(
            "000000000B00000002000000060000000941CEA9F09F98805A0000000005000000054C494D4100000000000001000000000000");
        var record = new TslvRecord { Tag = 49, Schema = 0x702, Data = data };
        var prompt = new NativeParameterPrompt(0, "Tags", 11, true, true, false, false);
        Assert.Equal(new[] { "AΩ😀Z", "LIMA" }, NativeParameterSelection.Read(record, prompt)!.Values.Deserialize<string[]>());
        data[12]--;
        Assert.Throws<InvalidDataException>(() => NativeParameterSelection.Read(record, prompt));
        data[12]++;
        data[20] = 0xff;
        Assert.Throws<InvalidDataException>(() => NativeParameterSelection.Read(record, prompt));
    }

    [Theory]
    [InlineData("Tags", "null", "required")]
    [InlineData("Choice", "[]", "No Value")]
    [InlineData("Tags", "[5]", "String")]
    [InlineData("Dates", "[\"31/01/2024\"]", "Date")]
    [InlineData("Times", "[\"25:10:00\"]", "Time")]
    [InlineData("Amounts", "[\"12.15\"]", "Currency")]
    public async Task RejectsInvalidAnswersInBothPreviewModes(string prompt, string json, string diagnostic)
    {
        var bytes = Template;
        var data = Sample;
        data["parameters"]![prompt] = JsonNode.Parse(json);
        var doc = ReportDocument.Open(bytes);
        var row = new JsonObject { ["row"] = new JsonObject(), ["parameters"] = data["parameters"]!.DeepClone() };
        Assert.Contains(diagnostic, Assert.Throws<ArgumentException>(() => doc.PreviewRow("", row.ToJsonString())).Message);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(data)));
        Assert.Contains(diagnostic, error.Message);
    }

    [Theory]
    [InlineData("UBound", "An array is required here.")]
    [InlineData("Sum", "This field cannot be summarized.")]
    [InlineData("Count", "This field cannot be summarized.")]
    [InlineData("Minimum", "This field cannot be summarized.")]
    [InlineData("Maximum", "This field cannot be summarized.")]
    public void DirectNumericParameterAggregatesDistinguishScalarFromMultiple(string function, string error)
    {
        var formulas = new[] { new ReportFormula(function + "({?Nums})"), new ReportFormula("Formula = " + function + "({?Nums})", true) };
        var checks = FormulaEngine.CheckFormulas(formulas, new Dictionary<string, int> { ["?nums"] = 1 });
        Assert.All(checks, result => Assert.Equal(error, result.Error));
        checks = FormulaEngine.CheckFormulas(formulas, new Dictionary<string, int> { ["?nums"] = 15 });
        Assert.All(checks, result => Assert.Null(result.Error));
    }

    [Fact]
    public async Task MissingOptionalAnswerIsDistinctFromExplicitNoValue()
    {
        using var file = new MemoryStream();
        file.Write(Template);
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
            foreach (var stream in root.EnumerateEntries().Select(e => e.Name).Where(n => n.StartsWith("ReportParametersStream ")).ToArray())
                root.Delete(stream);
        var bytes = file.ToArray();
        var data = Sample;
        data["parameters"]!.AsObject().Remove("Choice");
        var row = new JsonObject { ["row"] = new JsonObject(), ["parameters"] = data["parameters"]!.DeepClone() };
        Assert.Contains("Supply 'Choice'", Assert.Throws<ArgumentException>(() => ReportDocument.Open(bytes).PreviewRow("", row.ToJsonString())).Message);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(data)));
        Assert.Contains("Supply 'Choice'", error.Message);
        data["parameters"]!["Choice"] = null;
        await Check(bytes, data, "N3/2055");
    }

    [Fact]
    public async Task ARangeAndAnIndividualChoiceCanShareOneNativePrompt()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "MixedValuePrompt.rpt"));
        var data = JsonNode.Parse("""{"rows":[{}],"parameters":{}}""")!.AsObject();
        await Check(bytes, data, "CYES", "BYES");
        data["parameters"]!["Pick"] = JsonNode.Parse("""[{"lower":"K","upper":"N"}]""");
        await Check(bytes, data, "CNO", "BNO");
        data["parameters"]!["Pick"] = JsonNode.Parse("""[{"lower":"K","upper":"N"},"ECHO"]""");
        await Check(bytes, data, "CYES", "BYES");
    }

    [Fact]
    public async Task RecordSelectionCanFilterByMembershipInTheProvidedArray()
    {
        var doc = ReportDocument.Open(Template);
        var selection = doc.Layout.Scripts.Single(slot => slot.Kind == "Record selection");
        var bytes = doc.SetScript(new("", selection.Name, "Crystal", "Boolean", """
            "BLUE" In {?Tags} And 20 In {?Nums}
            """) { Kind = selection.Kind, Ordinal = selection.Ordinal });
        var data = Sample;
        var selected = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(data));
        Assert.Empty(selected.Warnings);
        Assert.Contains("A$11.3750/2044", PrintedReport.ReadPage(selected.Pdf, 1).Text);
        data["parameters"]!["Nums"] = new JsonArray(10);
        var excluded = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(data));
        Assert.Empty(excluded.Warnings);
        Assert.DoesNotContain("A$11.3750/2044", PrintedReport.ReadPage(excluded.Pdf, 1).Text);
    }

    [Theory]
    [InlineData("Crystal", "WhileReadingRecords; \"Q\" + ToText(Sum({?Nums}),0,\"\") + {?Tags}[2]")]
    [InlineData("Crystal", "WhilePrintingRecords; \"Q\" + ToText(Sum({?Nums}),0,\"\") + {?Tags}[2]")]
    [InlineData("Basic", "WhileReadingRecords\nFormula = \"Q\" & CStr(Sum({?Nums}),0,\"\") & {?Tags}(2)")]
    [InlineData("Basic", "WhilePrintingRecords\nFormula = \"Q\" & CStr(Sum({?Nums}),0,\"\") & {?Tags}(2)")]
    public async Task WorkshopCheckedAndSavedScriptsKeepSelectionsAcrossPrintPhases(string dialect, string source)
    {
        var doc = ReportDocument.Open(Template);
        var field = doc.Layout.Scripts.Single(s => s.Name == "Legacy");
        var edit = new ScriptChange("", field.Name, dialect, "String", source) { Ordinal = field.Ordinal };
        doc.CheckScript(edit);
        var bytes = doc.SetScript(edit);
        Assert.Equal(source.ReplaceLineEndings(), ReportDocument.Open(bytes).Layout.Scripts.Single(s => s.Name == field.Name).Text.ReplaceLineEndings());
        var print = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(Sample));
        Assert.Empty(print.Warnings);
        Assert.Contains("Q30BLUE", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }
}
