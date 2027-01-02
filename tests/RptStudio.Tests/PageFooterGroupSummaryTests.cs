using System.Data;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

// Apply the page field's last-record rule to a formula that names a group.
// There is no Crystal reference print for this combination.
public sealed class PageFooterGroupSummaryTests
{
    // Exercise the inline aggregate directly. A formula placed on a report can also
    // reach the footer as a reference to a calculated dataset field.
    [Fact]
    public async Task AnInlineGroupSumRepeatsOnPagesEndedByBreakRows()
    {
        string rdl = Rdl("Group1", """
            <TableGroup><Grouping Name="Group1"><GroupExpressions>
              <GroupExpression>=Fields!Region.Value</GroupExpression>
            </GroupExpressions></Grouping></TableGroup>
            """, """
            <TableRow><Height>0pt</Height><Visibility><Hidden>=Fields!Amount.Value = 40</Hidden></Visibility>
              <TableCells><TableCell><ReportItems><Rectangle Name="NextPage">
                <PageBreakAtEnd>true</PageBreakAtEnd><ReportItems><Textbox Name="Blank"><Value /></Textbox></ReportItems>
              </Rectangle></ReportItems></TableCell></TableCells>
            </TableRow>
            """);
        string[][] pages = await Texts(rdl, ("North", 1, 10), ("North", 2, 20), ("South", 3, 40));
        Assert.Equal(["Total 30", "Total 30", "Total 40"], pages.Select(Total));
    }

    // The first page ends below the header of South, before the header of its first id. The footer then
    // needs the total of id 3, which is 45. The id that printed before it has 20, and South has 125.
    [Fact]
    public async Task AnInlineInnerGroupSumBelowAnOuterHeaderIsThatOfTheNextInnerGroup()
    {
        string rdl = Rdl("Group2", """
            <TableGroup><Grouping Name="Group1"><GroupExpressions>
              <GroupExpression>=Fields!Region.Value</GroupExpression>
            </GroupExpressions></Grouping>
              <Header><TableRows><TableRow><Height>15pt</Height><TableCells><TableCell><ReportItems>
                <Textbox Name="RegionName"><Value>=Fields!Region.Value</Value></Textbox>
              </ReportItems></TableCell></TableCells></TableRow></TableRows></Header>
            </TableGroup>
            <TableGroup><Grouping Name="Group2"><GroupExpressions>
              <GroupExpression>=Fields!Id.Value</GroupExpression>
            </GroupExpressions>
              <PageBreakAtStart>true</PageBreakAtStart><PageBreakCondition>=Fields!Id.Value = 3</PageBreakCondition>
            </Grouping>
              <Header><TableRows><TableRow><Height>15pt</Height><TableCells><TableCell><ReportItems>
                <Textbox Name="IdName"><Value>="Item " &amp; CStr(Fields!Id.Value)</Value></Textbox>
              </ReportItems></TableCell></TableCells></TableRow></TableRows></Header>
            </TableGroup>
            """);
        string[][] pages = await Texts(rdl, ("North", 1, 10), ("North", 2, 20), ("South", 3, 40), ("South", 3, 5), ("South", 4, 80));
        Assert.Contains("South", pages[0]);
        Assert.DoesNotContain("Item 3", pages[0]);
        Assert.Equal(["Total 45", "Total 80"], pages.Select(Total));
    }

    private static string Total(string[] page) => Assert.Single(page, t => t.StartsWith("Total ", StringComparison.Ordinal));

    // The texts on each page.
    private static async Task<string[][]> Texts(string rdl, params (string Region, int Id, int Amount)[] records)
    {
        using var rows = new DataTable();
        rows.Columns.Add("Region", typeof(string));
        rows.Columns.Add("Id", typeof(int));
        rows.Columns.Add("Amount", typeof(int));
        foreach (var (region, id, amount) in records) rows.Rows.Add(region, id, amount);
        var footers = new PrintPageFooterRecords();
        using var report = await SubreportCompilation.ParseAsync(footers.Rewrite(rdl), "", [], null);
        await report.DataSets["DataSet1"].SetData(rows);
        await report.RunGetData(new System.Collections.Hashtable());
        using var pages = await report.BuildPages();
        footers.Complete(pages);
        return Enumerable.Range(0, pages.Count)
            .Select(i => pages[i].Cast<PageItem>().OfType<PageText>().Select(t => t.Text ?? "").ToArray()).ToArray();
    }

    // A table with these groups, and the total of one of them in the row at the foot of the page.
    private static string Rdl(string scope, string groups, string afterRecord = "") => $$"""
            <Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition">
              <PageHeight>11in</PageHeight><PageWidth>8.5in</PageWidth><Width>3in</Width>
              <DataSources><DataSource Name="DataSource1"><ConnectionProperties>
                <DataProvider>SQL</DataProvider><ConnectString />
              </ConnectionProperties></DataSource></DataSources>
              <DataSets><DataSet Name="DataSet1">
                <Query><DataSourceName>DataSource1</DataSourceName><CommandText>SELECT 1</CommandText></Query>
                <Fields>
                  <Field Name="Region"><DataField>Region</DataField><TypeName>String</TypeName></Field>
                  <Field Name="Id"><DataField>Id</DataField><TypeName>Int32</TypeName></Field>
                  <Field Name="Amount"><DataField>Amount</DataField><TypeName>Int32</TypeName></Field>
                </Fields>
              </DataSet></DataSets>
              <Body><Height>1in</Height><ReportItems><Table Name="Table1">
                <DataSetName>DataSet1</DataSetName>
                <TableColumns><TableColumn><Width>3in</Width></TableColumn></TableColumns>
                <TableGroups>{{groups}}</TableGroups>
                <Details><TableRows>
                  <TableRow><Height>15pt</Height><TableCells><TableCell><ReportItems>
                    <Textbox Name="Entry"><Value>=Fields!Amount.Value</Value></Textbox>
                  </ReportItems></TableCell></TableCells></TableRow>
                  {{afterRecord}}
                </TableRows></Details>
                <Footer><TableRows><TableRow><Height>15pt</Height><TableCells><TableCell><ReportItems>
                  <Textbox Name="Regional"><Value>="Total " &amp; CStr(Sum(Fields!Amount.Value, "{{scope}}"))</Value></Textbox>
                </ReportItems></TableCell></TableCells></TableRow></TableRows></Footer>
                <Custom><FooterRowsAtBottomOfPage>1</FooterRowsAtBottomOfPage></Custom>
              </Table></ReportItems></Body>
            </Report>
            """;

    [Theory]
    [InlineData("Details", "NewPageBefore", "{ledger.id} = 2")]
    [InlineData("Details", "NewPageAfter", "{ledger.id} = 2")]
    [InlineData("Group header 0", "NewPageBefore", "Not OnFirstRecord")]
    [InlineData("Group footer 0", "NewPageAfter", "Not OnLastRecord")]
    public async Task EveryFooterShowsTheWholeGroupOfItsLastRecord(string section, string property, string formula)
    {
        byte[] report = Report("Sum({ledger.amount}, {ledger.region})");
        report = Break(report, section, property, formula);
        Assert.Equal(["30.00", "120.00"], await Amounts(report));
    }

    [Fact]
    public async Task AGroupSummaryAndAFieldFollowTheSameRecordAcrossSeveralBreaks()
    {
        byte[] report = Report("Sum({ledger.amount}, {ledger.region}) + {ledger.amount}");
        report = Break(report, "Details", "NewPageAfter", "Not OnLastRecord");
        Assert.Equal(["40.00", "50.00", "160.00", "200.00"], await Amounts(report));
    }

    // Id 3 has 40 and 5. In the first case the page ends below the header of South, where no section of id 3
    // has printed. In the second it ends with the footer of North, after id 2.
    [Theory]
    [InlineData("Group header 1", "NewPageBefore", "{ledger.id} = 3", "45.00", true)]
    [InlineData("Group footer 0", "NewPageAfter", "Not OnLastRecord", "20.00", false)]
    public async Task AFooterShowsTheInnerGroupOfTheLastOuterSection(string section, string property, string formula, string first, bool south)
    {
        byte[] report = Break(Report("Sum({ledger.amount}, {ledger.id})", nested: true), section, property, formula);
        var pages = await Pages(report, ("North", 1, 10m), ("North", 2, 20m), ("South", 3, 40m), ("South", 3, 5m), ("South", 4, 80m));
        Assert.Equal([first, "80.00"], pages.Select(p => p.Amount));
        Assert.Equal(south, pages[0].Words.Contains("South"));
        Assert.DoesNotContain("3", pages[0].Words);
    }

    private static byte[] Report(string formula, bool nested = false)
    {
        byte[] report = ReportDocument.Open(TopNPrintTests.Table()).InsertGroup(new("", "ledger.region", "Ascending"));
        if (nested) report = ReportDocument.Open(report).InsertGroup(new("", "ledger.id", "Ascending"));
        report = TopNPrintTests.Whole(TopNPrintTests.Place(report), "Page footer", formula);
        var doc = ReportDocument.Open(report);
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page footer");
        return doc.InsertControl(new("", footer, "Text", "Label", new(0, 0, 3000, 240), "Regional"));
    }

    private static byte[] Break(byte[] report, string section, string property, string formula)
    {
        var doc = ReportDocument.Open(report);
        int index = doc.Layout.Sections.ToList().FindIndex(s => s.Name == section);
        return doc.SetObjectFormat(new(new FormatTarget("", Section: index),
            [new PropertyEdit(property, Formula: formula, Syntax: "Crystal")]));
    }

    private static async Task<string[]> Amounts(byte[] report) =>
        (await Pages(report, ("North", 1, 10m), ("North", 2, 20m), ("South", 3, 40m), ("South", 4, 80m))).Select(p => p.Amount).ToArray();

    // The amount beside the label in the footer of each page, and all words of the page.
    private static async Task<(string Amount, string[] Words)[]> Pages(byte[] report, params (string? Region, int Id, decimal Amount)[] records)
    {
        var printed = await PrintedReport.RenderAsync(report, TopNPrintTests.Rows(records));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        return pdf.GetPages().Select(page =>
        {
            var words = page.GetWords().ToArray();
            var label = Assert.Single(words, w => w.Text == "Regional");
            string amount = Assert.Single(words, w => w != label && Math.Abs(w.Letters[0].StartBaseLine.Y - label.Letters[0].StartBaseLine.Y) < 2).Text;
            return (amount, words.Select(w => w.Text).ToArray());
        }).ToArray();
    }
}
