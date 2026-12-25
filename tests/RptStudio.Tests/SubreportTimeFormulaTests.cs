using System.Text.Json;
using Majorsilence.Crystal.Model;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

// Each report is the customer list sample with one Crystal formula added, inserted as subreport
// "Customer list.rpt" into a blank report and given two made-up customers or none. SAP SP40
// printed the same reports with the same rows on an en-US machine: the title, the column
// headings and each customer, and a placed Time() as "3:00:00AM". It prints every one of them,
// and it never evaluates a formula that nothing prints. The print engine has no Time function, and
// a subreport with a calculated field it cannot compile was dropped and threw a
// NullReferenceException where it printed.
[InvariantCulture]
public sealed class SubreportTimeFormulaTests
{
    private const string Clock = "Time({CReport_Models_Customer.CustomerID} mod 24, 0, 0)";
    // Crystal refuses this formula where it prints it ("A date is required here"): the customer's
    // name is no date. The print engine has no two-argument CDateTime either.
    private const string Stamp = "DateTime({CReport_Models_Customer.CustomerName}, Time(8, 0, 0))";

    private const string Headings = "Customers List Customer ID Customer Name Customer Email Country City";
    private const string Customers = "3 Alder Cycles alder@example.test Norway Northport 5 Beech Sports beech@example.test Norway Southport";

    [Theory]
    [InlineData(Clock, false)]
    [InlineData(Stamp, true)]
    [InlineData(Stamp, false)]
    public async Task AFormulaNothingPrintsDoesNotStopASubreport(string formula, bool rows)
    {
        var printed = await PrintedReport.RenderAsync(Subreport(formula), Data(rows));
        Assert.Equal(Words(rows ? Headings + " " + Customers : Headings), Words(printed.Pdf));
    }

    [Theory]
    [InlineData("Report header")]
    [InlineData("Details")]
    public async Task ATimeFormulaInASubreportWithNoRowsPrintsNothing(string section)
    {
        var printed = await PrintedReport.RenderAsync(Subreport(Clock, section), Data(rows: false));
        Assert.Empty(printed.Warnings);
        Assert.Equal(Words(Headings), Words(printed.Pdf));
    }

    // SP40 printed Clock in the subreport's report header as 3:00:00AM, the time of the first
    // customer. Read while printing, or through a summary, the same time is the print engine's
    // to compute rather than the row interpreter's; that SP40 prints it the same way is inferred.
    [Theory]
    [InlineData("WhilePrintingRecords; " + Clock)]
    [InlineData("Time(Minimum({CReport_Models_Customer.CustomerID}) mod 24, 0, 0)")]
    public async Task ATimeThePrintEngineComputesPrintsAsSp40PrintsIt(string formula)
    {
        var printed = await PrintedReport.RenderAsync(Subreport(formula, "Report header"), Data(rows: true));
        Assert.Empty(printed.Warnings);
        Assert.Equal(Words(Headings + " 3:00:00AM " + Customers), Words(printed.Pdf));
    }

    [Fact]
    public async Task ATimeFormulaInTheMainReportWithNoRowsPrintsNothing()
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Read("ReportCustomer.rpt")).SetScript(new("", "Clock", "Crystal", "Auto", Clock)));
        var file = doc.InsertControl(new("", Section(doc.Layout, "Report header"), "Field", "ClockField", new ObjectBounds(120, 250, 2400, 224))
            { BindingKind = "Formula", Binding = "@Clock" });
        var printed = await PrintedReport.RenderAsync(file, JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>() }));
        Assert.Equal(Words(Headings), Words(printed.Pdf));
    }

    [Fact]
    public async Task AFormulaThePrintEngineCannotCompileNamesItsSubreportAndFormulaWhereItPrints()
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(Subreport(Stamp, "Report header"), Data(rows: true)));
        Assert.Equal("Subreport Customer list.rpt cannot be printed: the print engine cannot compile its formula @Stamp. Function CDateTime is not known.", error.Message);
    }

    [Theory]
    [InlineData("=Time(8, 30, 0)", "=DateAdd(\"s\", (8) * 3600 + (30) * 60 + (0), DateSerial(1899, 12, 30))")]
    [InlineData("=TimeSerial(h, m, s) & CTime(Fields!Stamp.Value)",
        "=DateAdd(\"s\", (h) * 3600 + (m) * 60 + (s), DateSerial(1899, 12, 30)) & DateAdd(\"d\", 693593, TimeValue(Fields!Stamp.Value))")]
    [InlineData("=time( Hour(Time(1, 2, 3)), 0, 0)",
        "=DateAdd(\"s\", (Hour(DateAdd(\"s\", (1) * 3600 + (2) * 60 + (3), DateSerial(1899, 12, 30)))) * 3600 + (0) * 60 + (0), DateSerial(1899, 12, 30))")]
    [InlineData("=\"Time(1, 2, 3)\" & Fields!Time.Value & Code.Time(1, 2, 3) & TimeValue(\"8:00\") & Time(1, 2)",
        "=\"Time(1, 2, 3)\" & Fields!Time.Value & Code.Time(1, 2, 3) & DateAdd(\"d\", 693593, TimeValue(\"8:00\")) & Time(1, 2)")]
    public void TimeCallsBecomeFunctionsThePrintEngineHas(string expression, string expected) =>
        Assert.Equal(expected, PrintTimeFunctions.Expression(expression));

    [Fact]
    public void ASubreportThatDoesNotCompileKeepsEveryFieldSomethingNames()
    {
        const string rdl = """
            <Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition"><DataSets><DataSet Name="DataSet1"><Fields>
            <Field Name="Kept"><Value>=Fields!Named.Value</Value></Field><Field Name="Named"><Value>=1</Value></Field>
            <Field Name="Filtered"><Value>=2</Value></Field><Field Name="Unused"><Value>=Bad(1)</Value></Field>
            <Field Name="Read"><DataField>Read</DataField></Field></Fields>
            <Filters><Filter><FilterExpression>=Fields!Filtered.Value</FilterExpression></Filter></Filters></DataSet></DataSets>
            <Body><ReportItems><Textbox Name="T"><Value>=Fields!Kept.Value</Value></Textbox></ReportItems></Body></Report>
            """;
        var names = System.Xml.Linq.XElement.Parse(SubreportCompilation.WithoutUnusedFields(rdl))
            .Descendants().Where(e => e.Name.LocalName == "Field").Select(e => (string?)e.Attribute("Name")).ToArray();
        Assert.Equal(new[] { "Kept", "Named", "Filtered", "Read" }, names);
    }

    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static int Section(ReportLayout layout, string name) => layout.Sections.ToList().FindIndex(s => s.Name == name);

    // The customer list with the formula, as subreport "Customer list.rpt"; placed in the named
    // section of the subreport when one is given.
    private static byte[] Subreport(string formula, string? section = null)
    {
        string name = formula.Contains("DateTime", StringComparison.Ordinal) ? "Stamp" : "Clock";
        var child = ReportDocument.Open(Read("ReportCustomer.rpt")).SetScript(new("", name, "Crystal", "Auto", formula));
        var file = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(new("", 0, "Subreport", "Subreport1",
            new ObjectBounds(120, 60, 9000, 2600)) { Report = child, ReportName = "Customer list.rpt" });
        if (section == null) return file;
        var doc = ReportDocument.Open(file);
        var sub = doc.Layout.Subreports.Single();
        return doc.InsertControl(new(sub.Id, Section(sub.Layout, section), "Field", name + "Field", new ObjectBounds(120, 250, 2400, 224))
            { BindingKind = "Formula", Binding = "@" + name });
    }

    private static JsonElement Data(bool rows) => JsonSerializer.SerializeToElement(new
    {
        rows = new[] { new { } },
        subreports = new Dictionary<string, object[]>
        {
            ["Customer list.rpt"] = rows
                ? new[] { Customer(3, "Alder Cycles", "alder@example.test", "Northport"), Customer(5, "Beech Sports", "beech@example.test", "Southport") }
                : Array.Empty<object>(),
        },
        reportDate = "2026-03-14",
        reportTime = "09:26:53",
    });

    private static object Customer(int id, string name, string email, string city) => new Dictionary<string, object>
    {
        ["CustomerID"] = id, ["CustomerName"] = name, ["CustomerEmail"] = email, ["CustomerCountry"] = "Norway", ["CustomerCity"] = city,
    };

    private static string[] Words(string text) => [.. text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)];

    private static string[] Words(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return [.. document.GetPages().SelectMany(page => page.GetWords()).Select(word => word.Text).Order(StringComparer.Ordinal)];
    }
}
