using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace RptStudio.Tests;

// R-048. SP40 prints a text database field that a group footer places with no summary as the field's value on the
// group's last record: review-135-a751a4c/sap-parity/limits/sap/la_gfrn_ghsup_npa_hide_first_b.pdf prints R2, R4 and
// R5 in the footers of the groups R1-R2, R3-R4 (R3 hidden) and R5. Main printed nothing there: the footer cell held a
// Sum of the text. The reports below are the Meridian fixture grouped on its tier in code, with invented rows.
public sealed class GroupFooterFieldPrintTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static readonly JsonObject Rows = JsonNode.Parse("""
        {"rows":[
          {"name":"Ash","account_code":"K1","tier":"A","credit_limit":10},
          {"name":"Birch","account_code":"K2","tier":"A","credit_limit":20},
          {"name":"Cedar","account_code":"K3","tier":"B","credit_limit":30},
          {"name":"Dahlia","account_code":"K4","tier":"B","credit_limit":40},
          {"name":"Elm","account_code":"K5","tier":"C","credit_limit":50}]}
        """)!.AsObject();

    private static int Section(ReportDocument doc, string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);

    private static LayoutObject Detail(ReportDocument doc, string name) =>
        doc.Layout.Sections.Single(s => s.Name == "Details").Objects.Single(o => o.Name == name);

    // A Sum of the credit limit in the group's footer, moved under the limits, so that the footer is one row of the table.
    private static ReportDocument WithSum(ReportDocument doc, int group, string name)
    {
        doc = ReportDocument.Open(doc.InsertGroupSummary(new(doc.Layout.Groups[group].Id, "customer.credit_limit", "Sum")));
        var sum = doc.Layout.Sections[Section(doc, $"Group footer {group}")].Objects.Single(o => o.Name == name);
        var limit = Detail(doc, "DetCreditLimit").Bounds;
        return ReportDocument.Open(doc.SaveDesign(new() { Bounds = { [sum.Id] = new(limit.Left, sum.Bounds.Top, limit.Width, sum.Bounds.Height) } }));
    }

    // A database field placed in a group footer under the detail column of the same field, on the footer's first line.
    private static ReportDocument WithField(ReportDocument doc, int group, string name, string source, string column)
    {
        var bounds = Detail(doc, column).Bounds;
        return ReportDocument.Open(doc.InsertControl(new("", Section(doc, $"Group footer {group}"), "Field", name,
            new(bounds.Left, 0, bounds.Width, 240)) { Binding = source }));
    }

    private static async Task<string> Print(byte[] report)
    {
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(Rows));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        // The multiline patterns below expect LF. PdfPig separates lines with CRLF on Windows.
        return string.Join("\n", pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p))).ReplaceLineEndings("\n");
    }

    // The printed lines that hold a name and an amount and nothing else: the footers. A detail line holds more.
    private static string[] NameAndAmountLines(string text) =>
        Regex.Matches(text, @"^[A-Za-z]+ \d+\.\d\d$", RegexOptions.Multiline).Select(m => m.Value).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]  // As in the SP40 probe, the first record of the second group is hidden by the Details' Suppress formula.
    public async Task ATextFieldInAGroupFooterPrintsTheGroupsLastRecordBesideARealSum(bool hideFirstOfSecondGroup)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Fixture("BasicSyntax.rpt")).InsertGroup(new("", "customer.tier", "Ascending")));
        if (hideFirstOfSecondGroup)
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")),
                [new("SectionSuppress", Value: "false", Formula: "{customer.account_code} = \"K3\"", Syntax: "Crystal")])));
        doc = WithField(WithSum(doc, 0, "GroupSummary1"), 0, "FooterName", "customer.name", "DetName");
        var footer = doc.Layout.Sections[Section(doc, "Group footer 0")].Objects;
        var placed = footer.Single(o => o.Name == "FooterName");
        Assert.Equal("String", placed.BindingType);
        Assert.Null(placed.Detail);
        Assert.Equal("Sum of customer.credit_limit", footer.Single(o => o.Name == "GroupSummary1").Detail);

        string text = await Print(doc.SaveDesign(new()));
        Assert.Equal(new[] { "Birch 30.00", "Dahlia 70.00", "Elm 50.00" }, NameAndAmountLines(text));
        Assert.Equal(!hideFirstOfSecondGroup, text.Contains("Cedar", StringComparison.Ordinal));
    }

    // Each level's footer reads its own group: the outer footer prints the last record of the tier, the inner footers
    // their own totals. A number with no summary in a footer keeps the total main prints: no SP40 print on disk tells
    // its total from its value.
    [Fact]
    public async Task AnOuterGroupFooterPrintsTheLastRecordOfItsOwnGroupAndANumberWithNoSummaryKeepsItsTotal()
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Fixture("BasicSyntax.rpt")).InsertGroup(new("", "customer.tier", "Ascending")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.account_code", "Ascending")));
        doc = WithSum(doc, 1, "GroupSummary1");
        doc = WithField(WithField(doc, 0, "OuterName", "customer.name", "DetName"), 0, "OuterLimit", "customer.credit_limit", "DetCreditLimit");
        var outer = doc.Layout.Sections[Section(doc, "Group footer 0")].Objects;
        Assert.All(outer, o => Assert.Null(o.Detail));

        string text = await Print(doc.SaveDesign(new()));
        Assert.Equal(new[] { "Birch 30.00", "Dahlia 70.00", "Elm 50.00" }, NameAndAmountLines(text));
        Assert.Equal(new[] { "10.00", "20.00", "30.00", "40.00", "50.00" },
            Regex.Matches(text, @"^\d+\.\d\d$", RegexOptions.Multiline).Select(m => m.Value));
    }

    // The rule on the converted RDL: a footer field whose record binds a database text field becomes the group's Last;
    // one whose record is a summary keeps its aggregate even when the model has no summary function for it (a summary
    // whose function the parser does not read), and so does a text field that another footer of its level summarizes.
    [Fact]
    public void OnlyAFooterFieldWhoseRecordIsAPlacedTextFieldBecomesTheGroupsLast()
    {
        var bounds = new ObjectBounds(0, 0, 1800, 240);
        FieldObject Field(string name, string field) => new() { Name = name, FieldName = field, Bounds = bounds };
        var report = new ReportDefinition
        {
            Groups = [new() { Level = 0, FieldName = "tier" }],
            Sections =
            [
                new() { Type = SectionType.GroupFooter, GroupLevel = 0, Objects = [Field("Placed", "name"), Field("Unread", "region")] },
                new() { Type = SectionType.GroupFooter, GroupLevel = 0, Objects = [Field("Code", "code")] },
                new() { Type = SectionType.GroupFooter, GroupLevel = 0, Objects = [Field("CodeTotal", "code")] },
            ]
        };
        LayoutObject Control(string name, string? type, string? detail) =>
            new(name, "Field", "", false, bounds, null, null, false, false, false, null, null, "Left") { BindingType = type, Detail = detail };
        var layout = new ReportLayout(9000,
        [
            new("Group footer 0", 240, false, [Control("Placed", "String", null), Control("Unread", null, null)]) { FileIndex = 0 },
            new("Group footer 0", 240, false, [Control("Code", "String", null)]) { FileIndex = 1 },
            new("Group footer 0", 240, false, [Control("CodeTotal", null, "Count of t.code")]) { FileIndex = 2 },
        ]);
        const string rdl = """
            <Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition"><Body><ReportItems><Table Name="Table1">
            <TableGroups><TableGroup><Grouping Name="Group1"/><Footer><TableRows><TableRow><TableCells>
            <TableCell><ReportItems><Textbox Name="Textbox_1"><Value>=Sum(Fields!name.Value)</Value></Textbox></ReportItems></TableCell>
            <TableCell><ReportItems><Textbox Name="Textbox_2"><Value>=Sum(Fields!region.Value)</Value></Textbox></ReportItems></TableCell>
            <TableCell><ReportItems><Textbox Name="Textbox_3"><Value>=Sum(Fields!code.Value)</Value></Textbox></ReportItems></TableCell>
            </TableCells></TableRow></TableRows></Footer></TableGroup></TableGroups></Table></ReportItems></Body></Report>
            """;
        string rewritten = PrintGroupFooterFields.Rewrite(report, layout, rdl);
        Assert.Equal(new[] { "=Last(Fields!name.Value)", "=Sum(Fields!region.Value)", "=Sum(Fields!code.Value)" },
            Regex.Matches(rewritten, "<Value>([^<]*)</Value>").Select(m => m.Groups[1].Value));
    }

    [Fact]
    public void OnlyAnOverflowingSingleColumnWithAnUnpaddedNumericFooterGetsAnInset()
    {
        var field = new FieldObject { FieldName = "@Counter", Bounds = new(0, 0, 1500, 240) };
        var placement = new SubreportObject
        {
            Bounds = new(0, 0, 1700, 600),
            Report = new ReportDefinition
            {
                Groups = [new() { Level = 0, FieldName = "tier" }],
                Sections = [new() { Type = SectionType.GroupFooter, GroupLevel = 0, Objects = [field] }]
            }
        };
        string rdl = """
            <Report><Table><TableColumns><TableColumn><Width>90.5pt</Width></TableColumn></TableColumns>
            <TableGroups><TableGroup><Footer><TableRows><TableRow><TableCells><TableCell><ReportItems>
            <Textbox><Value>=Fields!Counter.Value</Value><Custom><NoWrap>true</NoWrap></Custom><Style><Format>0.00</Format></Style></Textbox>
            </ReportItems></TableCell></TableCells></TableRow></TableRows></Footer></TableGroup></TableGroups></Table></Report>
            """;
        string Fit(string value) => PrintGroupFooterFields.FitNarrowFooter(placement, value);
        var fitted = Fit(rdl);
        Assert.Equal(rdl.Replace("</Style>", "<PaddingRight>15.5pt</PaddingRight></Style>").ReplaceLineEndings(),
            fitted.ReplaceLineEndings());
        Assert.Equal(fitted, Fit(fitted));
        foreach (var keep in new[]
        {
            rdl.Replace("90.5pt", "85pt"),
            rdl.Replace("90.5pt", "1.5in"),
            rdl.Replace("</TableColumns>", "<TableColumn><Width>30pt</Width></TableColumn></TableColumns>"),
            rdl.Replace("Counter", "AnotherField"),
            rdl.Replace("true", "false"),
            rdl.Replace("0.00", "yyyy-MM-dd"),
            rdl.Replace("<Style>", "<Style><TextAlign>Left</TextAlign>"),
            rdl.Replace("<Style>", "<Style><PaddingRight>3pt</PaddingRight>"),
        }) Assert.Equal(keep, Fit(keep));
    }
}
