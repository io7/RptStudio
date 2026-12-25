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
            Assert.Contains(marker.Trim(), text.Split('\n', StringSplitOptions.TrimEntries));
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
    public async Task AReportWithNoRowsStillNeedsAnAnswerForAReferencedOptionalCustomer()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
        var input = JsonNode.Parse("""{"rows":[],"parameters":{"StatementDate":"2025-10-31","ReportingCurrency":12.34}}""")!.AsObject();
        async Task<PrintedReport> Print() => await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(input));
        Assert.Equal("Missing parameter values. Supply 'Customer'. Use null for No Value.",
            (await Assert.ThrowsAsync<ArgumentException>(Print)).Message);
        input["parameters"]!["Customer"] = null;
        Assert.NotEmpty((await Print()).Pdf);
        input["parameters"]!["Customer"] = 417;
        Assert.NotEmpty((await Print()).Pdf);
    }

    [Fact]
    public async Task DirectlyPlacedParametersShowTheFirstSelectionWhileFormulasUseAllEntries()
    {
        // The dates and times are on the machine's formats; an invariant culture prints en-US's,
        // as SP40 printed them (" 4:05:06AM", and the record's two spaces in "2/3/2011   4:05:06AM").
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PlacedPrompts.rpt"));
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        try
        {
            await Check(bytes, new JsonObject { ["rows"] = new JsonArray(new JsonObject()) },
                "ECHO", "7.00", "1/2/2019", "$5.10", " 4:05:06AM", "2/3/2011   4:05:06AM", "PECHO|LIMA:2", "N4/2033", "BLIMA:38");
            await Check(bytes, Sample,
                "GOLD", "10.00", "5/2/2044", "$5.13", " 3:04:05AM", "2/3/2024   4:05:06AM", "PASS", "PGOLD|BLUE|GOLD:3", "BBLUE:30");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("true", "True|1|yes 1", "True")]
    [InlineData("[false]", "False|1|no 1", "False")]
    [InlineData("[false, true]", "False|2|no 2", "False")]
    [InlineData("[\"True\", false]", "True|2|yes 2", "True")]
    public async Task AYesNoParameterTakesSeveralValues(string answer, string expected, string placed)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text)]));
        doc = ReportDocument.Open(doc.SetParameter(new("", "Create", Definition: new() { Name = "Ask", Type = "Boolean", AllowMultipleValues = true })));
        doc = ReportDocument.Open(doc.SetScript(new("", "Shown", "Crystal", "String",
            "ToText({?Ask}[1]) & \"|\" & ToText(UBound({?Ask}), 0) & \"|\" & (If {?Ask}[1] Then \"yes\" Else \"no\") & \" \" & ToText(Count({?Ask}), 0)")));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "S", new(0, 0, 4000, 240)) { Binding = "@Shown", BindingKind = "Formula" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "P", new(5000, 0, 2000, 240)) { Binding = "?Ask", BindingKind = "Parameter" }));
        byte[] report = doc.SaveDesign(new());
        var data = JsonDocument.Parse($$$"""{"rows":[{"sales.city":"Oslo"}],"parameters":{"Ask":{{{answer}}}}}""").RootElement;
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf))
            Assert.Equal(expected + " " + placed, string.Join(" ", pdf.GetPage(1).GetWords().Select(w => w.Text)));
        var row = doc.PreviewRow("", $$$"""{"row":{"sales.city":"Oslo"},"parameters":{"Ask":{{{answer}}}}}""");
        Assert.Empty(row.Diagnostics);
        Assert.Equal([expected, placed], row.Sections.SelectMany(s => s.Objects).Select(o => o.Text));
        // Crystal's Format Editor can store Yes or No for it.
        Assert.Equal(["Yes", "No"], new[] { "[true]", "[false, true]" }.Select(a =>
            new PlacedParameter(doc.Layout.Inputs!.Prompts["Ask"], 0, null, null, Truth: new(2, null)).Text(JsonDocument.Parse(a).RootElement)));

        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report,
            JsonDocument.Parse("""{"rows":[{}],"parameters":{"Ask":[1]}}""").RootElement));
        Assert.Equal("Invalid Boolean selection for 'Ask'.", error.Message);
    }

    [Fact]
    public async Task SavedAndSuppliedScalarPromptsRetainTheirTypesAndRejectMultipleEntries()
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ScalarPrompts.rpt"));
        var doc = ReportDocument.Open(bytes);
        await Check(bytes, JsonNode.Parse("""{"rows":[{}]}""")!.AsObject(), "T12/34", "TRUE", "A$5.1250/2033", "BONE:31");
        var data = JsonNode.Parse("""
            {"rows":[{}],"parameters":{"Tags":"TWO","Nums":99,"Amounts":0.375,"Dates":"2044-01-15",
                "Times":"19:17:05","Stamps":"2055-02-03T03:24:11","Flags":false}}
            """)!.AsObject();
        await Check(bytes, data, "T19/24", "FALSE", "A$0.3750/2044", "BTWO:99");
        var field = doc.Layout.Scripts.Single(f => f.Name == "Legacy");
        foreach (string expression in new[] { "UBound({?Nums})", "Sum({?Nums})" })
        {
            string error = expression.StartsWith("UBound") ? "An array is required here." : "This field cannot be summarized.";
            Assert.Contains(error, Assert.Throws<ArgumentException>(() => doc.CheckScript(
                new("", field.Name, "Crystal", "Number", expression) { Ordinal = field.Ordinal })).Message);
        }
        data["parameters"]!["Tags"] = new JsonArray("ONE", "TWO");
        string row = new JsonObject { ["row"] = new JsonObject(), ["parameters"] = data["parameters"]!.DeepClone() }.ToJsonString();
        Assert.Contains("accepts one String", Assert.Throws<ArgumentException>(() => doc.PreviewRow("", row)).Message);
        Assert.Contains("accepts one String", (await Assert.ThrowsAsync<ArgumentException>(
            () => PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(data)))).Message);
    }

    [Theory]
    [InlineData("RangeCustomers.rpt")]
    [InlineData("StringRangeCustomers.rpt")]
    public void ExistingXmlRangeReportsCanPreviewTheirCustomerRow(string fixture)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, fixture)));
        var row = doc.PreviewRow("", """
            {"CustomerID":12,"CustomerName":"Alder Cycles","CustomerCity":"Oslo","CustomerCountry":"Norway","CustomerEmail":"qa@example.com"}
            """);
        Assert.Empty(row.Diagnostics);
        Assert.Contains(row.Sections.SelectMany(s => s.Objects), field => field.Text == "Alder Cycles");
    }

    [Fact]
    public void NativeXmlRangeTakesPrecedenceOverTheBinaryProjection()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "StringRangeCustomers.rpt"));
        var payload = ContentsCodec.Decode(NativeReportFixture.StreamBytes(source, "", "ReportParametersStream 0l"));
        var record = TslvReader.ReadAll(payload).Single(r => r.Tag == 49);
        // This copy keeps the native Values XML intact and deliberately changes only the earlier binary endpoint.
        "Cedar Sports"u8.CopyTo(record.Data.AsSpan(record.Data.AsSpan().IndexOf("Beech Sports"u8)));
        var prompt = new NativeParameterPrompt(7, "Customer interval", 11, false, false, true, false);
        var selected = NativeParameterSelection.Read(record, prompt)!;
        Assert.True(selected.Ranges);
        Assert.Equal("Beech Sports", selected.Values[0].GetProperty("upper").GetString());
    }

    [Fact]
    public async Task ARepeatedEngineIndexInAnEmbeddedDefinitionCannotSupplyAPromptInEitherPreview()
    {
        byte[] source = Template;
        byte[] blankChild = ReportDocument.Open(source).InsertControl(new("", 3, "Subreport", "PromptChild", new(0, 0, 4000, 500))
            { Report = ReportDocument.CreateBlank(), ReportName = "Prompt child.rpt" });
        // Duplicate all seven declarations in the embedded definition without changing the root's saved values.
        var nested = NativeReportFixture.ReplaceContents(blankChild, "Subdocument 1", _ => NativeReportFixture.StreamBytes(source));
        var doc = ReportDocument.Open(nested);
        Assert.Contains("Missing parameter values", Assert.Throws<ArgumentException>(() => doc.PreviewRow("", "{}")).Message);
        Assert.Contains("Missing parameter values", (await Assert.ThrowsAsync<ArgumentException>(
            () => PrintedReport.RenderAsync(nested, JsonSerializer.SerializeToElement(new { rows = new[] { new { } } })))).Message);
        var preview = doc.PreviewRow("", new JsonObject { ["row"] = new JsonObject(), ["parameters"] = Sample["parameters"]!.DeepClone() }.ToJsonString());
        Assert.Empty(preview.Diagnostics);
        Assert.Contains(preview.Sections.SelectMany(s => s.Objects), o => o.Text == "OPASS");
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
