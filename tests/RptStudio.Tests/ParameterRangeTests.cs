using System.Text.Json;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using Majorsilence.Crystal.Model.Fields;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    // An MIT customer list with a field selection and its last-used interval stored
    // in the report's separate parameter stream. The native engine index is deliberately nonzero.
    public static byte[] CreateRangeSample(string lower = "10", string upper = "20",
        string lowerKind = "Inclusive", string upperKind = "Exclusive", bool textRange = false, params string[] points)
    {
        var sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));
        using var file = new MemoryStream();
        file.Write(sample); file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        {
            using var contents = root.OpenStream("Contents");
            var envelope = new byte[(int)contents.Length]; contents.ReadExactly(envelope);
            var native = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(native);
            const string name = "Customer interval";
            string column = textRange ? "CReport_Models_Customer.CustomerName" : "CReport_Models_Customer.CustomerID";
            byte[] named(string title, byte type) => Frame(113, [.. Str(title), type, .. new byte[11]]);
            byte[] parameter = textRange
                ? StringParameterDefinition(named(name, 11), name, "Customer name range:", CustomerPromptId, true)
                : Frame(122, [.. named(name, 6), .. U16(7), .. Str("Customer number range:"), .. new byte[72]]);
            byte[] selection = Frame(119, [..Frame(118, [..named("Record Selection",8), ..U16(2),
                ..Str(column),0,0,0, ..Str("?" + name),0,0,0, ..Str("{" + column + "} = {?" + name + "}"), ..new byte[20]]), ..new byte[4]]);
            int fieldEnd = records.First(r => r.Tag == 112).StreamOffset;
            int area = records.First(r => r.Tag is 130 or 132 or 134).StreamOffset;
            var edited = ContentsCodec.Encode([..native.AsSpan(0,fieldEnd), ..parameter,
                ..native.AsSpan(fieldEnd,area-fieldEnd), ..selection, ..native.AsSpan(area)], envelope);
            contents.SetLength(edited.Length); contents.Position = 0; contents.Write(edited);

            string value = "<CRMetaObjects xmlns=\"http://www.crystaldecisions.com/report\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><MetaObject><Object xsi:type=\"Values\"><Value xsi:type=\"RangeValue\"><IsNull>false</IsNull>"
                + (lowerKind == "Unbounded" ? "" : "<LBound>" + System.Security.SecurityElement.Escape(lower) + "</LBound>")
                + (upperKind == "Unbounded" ? "" : "<UBound>" + System.Security.SecurityElement.Escape(upper) + "</UBound>")
                + "<LBoundType>" + lowerKind + "</LBoundType><UBoundType>" + upperKind + "</UBoundType></Value>"
                + string.Concat(points.Select(p => "<Value xsi:type=\"DiscreteValue\"><IsNull>false</IsNull><Value>"
                    + System.Security.SecurityElement.Escape(p) + "</Value></Value>")) + "</Object></MetaObject></CRMetaObjects>";
            var xml = System.Text.Encoding.UTF8.GetBytes(value);
            var current = textRange ? StringRangeCurrentValue(lower, upper, points, xml)
                : Frame(49, [.. I32(7), .. new byte[26], .. I32(xml.Length), .. xml]);
            if (textRange) WriteStringPrompt(root, envelope, name, CustomerPromptId);
            using var stored = root.CreateStream("ReportParametersStream 0l");
            stored.Write(ContentsCodec.Encode([.. Frame(303), .. Frame(59), .. Frame(48), .. current, .. Frame(51), .. Frame(60), .. Frame(304)], envelope));
        }
        return file.ToArray();
    }

    internal const string RangeRows = """
        [{"CustomerID":9,"CustomerName":"OutsideBefore"},{"CustomerID":10,"CustomerName":"AtLower"},
         {"CustomerID":18,"CustomerName":"InRange"},{"CustomerID":20,"CustomerName":"AtUpper"},
         {"CustomerID":21,"CustomerName":"OutsideAfter"}]
        """;

    [Fact]
    public async Task NativePrintAppliesTheSavedRangeAfterEditingAndReopening()
    {
        var template = CreateRangeSample();
        var def = RptParser.Parse(new MemoryStream(template)).Report!;
        Assert.Equal("Customer interval", Assert.Single(def.Fields.OfType<ParameterField>()).Name);
        Assert.Contains("= {?Customer interval}", def.RecordSelectionFormula);
        var doc = ReportDocument.Open(template);
        var saved = doc.SaveCopy(new Dictionary<string, string> { ["Text1"] = "Filtered list" });
        using var rows = JsonDocument.Parse(RangeRows);
        var result = await PrintedReport.RenderAsync(saved, rows.RootElement);
        string text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Contains("AtLower", text);
        Assert.Contains("InRange", text);
        Assert.DoesNotContain("OutsideBefore", text);
        Assert.DoesNotContain("AtUpper", text);
        Assert.DoesNotContain("OutsideAfter", text);
        Assert.Empty(result.Warnings);
    }
    [Theory]
    [InlineData("""{"lower":null,"upper":10}""", "OutsideBefore,AtLower")]
    [InlineData("""{"lower":18,"includeLower":false,"upper":null}""", "AtUpper,OutsideAfter")]
    [InlineData("""[{"lower":9,"upper":9},{"lower":20,"upper":21}]""", "OutsideBefore,AtUpper,OutsideAfter")]
    [InlineData("""{"lower":null,"upper":null}""", "OutsideBefore,AtLower,InRange,AtUpper,OutsideAfter")]
    public async Task PreviewOverridesKeepExactlyTheSelectedRows(string range, string expected)
    {
        using var data = JsonDocument.Parse("""{"rows":""" + RangeRows + ""","parameters":{"Customer interval":""" + range + "}}");
        var printed = await PrintedReport.RenderAsync(CreateRangeSample(), data.RootElement);
        var page = PrintedReport.ReadPage(printed.Pdf, 1);
        Assert.Empty(printed.Warnings);
        string[] markers = ["OutsideBefore", "AtLower", "InRange", "AtUpper", "OutsideAfter"];
        Assert.Equal(expected.Split(','), markers.Where(name => page.Text.Contains(name)));
    }

    [Theory]
    [InlineData("0.00001", "0.00001")]
    [InlineData("1e-7", "0.0000001")]
    [InlineData("1e-28", "0.0000000000000000000000000001")]
    public async Task SmallDecimalLowerBoundExcludesZeroInNativeAndEditedRanges(string lower, string expected)
    {
        var rows = JsonSerializer.Deserialize<JsonElement>("""
            [{"CustomerID":0,"CustomerName":"ZeroRow"},{"CustomerID":1,"CustomerName":"KeptRow"}]
            """);
        var edits = JsonSerializer.Deserialize<JsonElement>("""{"Customer interval":{"lower":""" + lower + ""","upper":2}}""");
        var stored = await PrintedReport.RenderAsync(CreateRangeSample(lower, "2"), rows);
        var edited = await PrintedReport.RenderAsync(CreateRangeSample(), rows, edits);
        foreach (var result in new[] { stored, edited })
        {
            Assert.Equal(expected, Assert.Single(Assert.Single(result.Ranges).Values).Lower);
            string page = PrintedReport.ReadPage(result.Pdf, 1).Text;
            Assert.Contains("KeptRow", page);
            Assert.DoesNotContain("ZeroRow", page);
        }
    }

    [Theory]
    [InlineData("""{"lower":1.0000000000000000000000000001}""", "Right")]
    [InlineData("""{"upper":1.0000000000000000000000000001,"includeUpper":false}""", "Left,Exact")]
    [InlineData("""{"lower":1,"includeLower":false}""", "Right")]
    [InlineData("""{"upper":1,"includeUpper":false}""", "Left")]
    [InlineData("""[{"lower":0,"upper":0.9999999999999999999999999999},{"lower":1.0000000000000000000000000001}]""", "Left,Right")]
    public async Task DecimalRangeFilterDistinguishesValuesOnEitherSideOfOne(string range, string matches)
    {
        var rows = JsonSerializer.Deserialize<JsonElement>("""
            [{"CustomerID":0.9999999999999999999999999999,"CustomerName":"Left"},
             {"CustomerID":1,"CustomerName":"Exact"},
             {"CustomerID":1.0000000000000000000000000001,"CustomerName":"Right"}]
            """);
        var edits = JsonSerializer.Deserialize<JsonElement>("""{"Customer interval":""" + range + "}");
        var result = await PrintedReport.RenderAsync(CreateRangeSample(), rows, edits);
        string page = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Equal(matches.Split(','), new[] { "Left", "Exact", "Right" }.Where(name => page.Contains(name)));
    }

    [Theory]
    [InlineData("-1.0000000000000000000000000001", "-1")]
    [InlineData("9007199254740993", "9007199254740992")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950334")]
    public async Task APointRangeSelectsOnlyTheExactDecimal(string bound, string neighbor)
    {
        var rows = JsonSerializer.Deserialize<JsonElement>($$"""
            [{"CustomerID":{{bound}},"CustomerName":"ExactRow"},{"CustomerID":{{neighbor}},"CustomerName":"NeighborRow"}]
            """);
        var result = await PrintedReport.RenderAsync(CreateRangeSample(bound, bound, upperKind: "Inclusive"), rows);
        string page = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Contains("ExactRow", page);
        Assert.DoesNotContain("NeighborRow", page);
    }

    [Theory]
    [InlineData("Currency", "-0.00001", "-0.00001")]
    [InlineData("Decimal", "+001.2300E-6", "0.00000123")]
    [InlineData("Decimal", "0.000000000000000000000000000100", "0.0000000000000000000000000001")]
    [InlineData("Decimal", "79228162514264337593543950335", "79228162514264337593543950335")]
    public void RangePromptsAndFormulaValuesUseTheSameDecimal(string type, string lower, string expected)
    {
        var field = new ParameterField { Name = "Size", DataType = type };
        var interval = ParameterInterval.FromJson(field, JsonSerializer.SerializeToElement(new { lower }), true);
        var value = JsonSerializer.SerializeToElement(interval.FormulaValue(field)).GetProperty("lower");
        Assert.Equal(expected, interval.Lower);
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            (type == "Currency" ? value.GetProperty("currency") : value).GetDecimal());
    }

    [Theory]
    [InlineData("1e-29")]
    [InlineData("-1.23456789012345678901234567895")]
    [InlineData("9.99999999999999999999999999999")]
    public void RangeBoundsThatWouldRoundToAnotherValueAreRejected(string lower)
    {
        var field = new ParameterField { Name = "Size", DataType = "Decimal" };
        var error = Assert.Throws<ArgumentException>(() =>
            ParameterInterval.FromJson(field, JsonSerializer.SerializeToElement(new { lower }), true));
        Assert.Contains("Size", error.Message);
    }

    [Theory]
    [InlineData("""{"lower":"bad","upper":20}""")]
    [InlineData("""{"lower":22,"upper":20}""")]
    [InlineData("""{"lower":4,"lower":5}""")]
    [InlineData("""{"start":4}""")]
    [InlineData("""{"lower":4,"includeLower":"yes"}""")]
    public async Task InvalidParameterEditsLeaveTheNativeRangeIntact(string range)
    {
        var file = CreateRangeSample();
        using var rows = JsonDocument.Parse(RangeRows);
        using var edits = JsonDocument.Parse("""{"customer INTERVAL":""" + range + "}");
        await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(file, rows.RootElement, edits.RootElement));
        var reopened = await PrintedReport.RenderAsync(file, rows.RootElement);
        Assert.Equal(new ParameterInterval("10", "20", true, false), Assert.Single(Assert.Single(reopened.Ranges).Values));
    }

    [Fact]
    public void MissingScalarCannotBypassTheOtherParametersSavedRange()
    {
        var report = new Majorsilence.Crystal.Model.ReportDefinition { RecordSelectionFormula = "{T.Id} = {?Interval} And {T.Region} = {?Region}" };
        report.Fields.Add(new ParameterField { Name = "Interval", DataType = "Int32" });
        report.Fields.Add(new ParameterField { Name = "Region", DataType = "String" });
        var intervals = new Dictionary<string, List<ParameterInterval>>(StringComparer.OrdinalIgnoreCase) { ["Interval"] = [new("10","20")] };
        var overrides = new Majorsilence.Crystal.Runtime.RuntimeOverrides();
        var error = Assert.Throws<ArgumentException>(() => PrintParameters.Apply(report,overrides,intervals,default));
        Assert.Contains("Region",error.Message);
        using var supplied = JsonDocument.Parse("""{"parameters":{"region":"West"}}""");
        Assert.Single(PrintParameters.Apply(report,overrides,intervals,supplied.RootElement));
        Assert.Equal("West",overrides.Parameters["Region"]);
        Assert.Contains("{?Region}",report.RecordSelectionFormula);
        Assert.DoesNotContain("{?Interval}",report.RecordSelectionFormula);
    }

    [Fact]
    public void RangeComparisonsPreserveSurroundingPredicatesAndQuotedParameterNames()
    {
        var fields = new Dictionary<string, ParameterField>(StringComparer.OrdinalIgnoreCase)
        {
            ["Window"] = new ParameterField { Name = "Window", DataType = "DateTime", DateOnly = true }
        };
        var intervals = new Dictionary<string, List<ParameterInterval>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Window"] = [new("2001-04-24", "2001-04-30")]
        };
        const string formula = """{T.Region} = "{?Window}" And ({?WINDOW} <> {T.Shipped} Or {T.Paid} In {?Window})""";
        string converted = PrintParameters.Rewrite(formula, fields, intervals);
        Assert.Contains("""{T.Region} = "{?Window}" And""", converted);
        Assert.Contains("Not ", converted);
        Assert.Contains("Date(2001,04,24)", converted);
        Assert.Contains("Date(2001,04,30)", converted);
        Assert.DoesNotContain("{?WINDOW}", converted, StringComparison.Ordinal);
        Assert.DoesNotContain("In {?Window}", converted);
        Assert.DoesNotContain("{?Window}", PrintParameters.Rewrite("{T.Shipped} >= Minimum({?Window}) And {T.Shipped} <= Maximum({?Window})", fields, intervals));
        Assert.Throws<ArgumentException>(() => PrintParameters.Rewrite("{?Window} + 9", fields, intervals));
    }

}
