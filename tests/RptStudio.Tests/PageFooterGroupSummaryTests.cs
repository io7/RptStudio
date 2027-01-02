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
        const string rdl = """
            <Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition">
              <PageHeight>11in</PageHeight><PageWidth>8.5in</PageWidth><Width>3in</Width>
              <DataSources><DataSource Name="DataSource1"><ConnectionProperties>
                <DataProvider>SQL</DataProvider><ConnectString />
              </ConnectionProperties></DataSource></DataSources>
              <DataSets><DataSet Name="DataSet1">
                <Query><DataSourceName>DataSource1</DataSourceName><CommandText>SELECT 1</CommandText></Query>
                <Fields>
                  <Field Name="Region"><DataField>Region</DataField><TypeName>String</TypeName></Field>
                  <Field Name="Amount"><DataField>Amount</DataField><TypeName>Int32</TypeName></Field>
                </Fields>
              </DataSet></DataSets>
              <Body><Height>1in</Height><ReportItems><Table Name="Table1">
                <DataSetName>DataSet1</DataSetName>
                <TableColumns><TableColumn><Width>3in</Width></TableColumn></TableColumns>
                <TableGroups><TableGroup><Grouping Name="Group1"><GroupExpressions>
                  <GroupExpression>=Fields!Region.Value</GroupExpression>
                </GroupExpressions></Grouping></TableGroup></TableGroups>
                <Details><TableRows>
                  <TableRow><Height>15pt</Height><TableCells><TableCell><ReportItems>
                    <Textbox Name="Entry"><Value>=Fields!Amount.Value</Value></Textbox>
                  </ReportItems></TableCell></TableCells></TableRow>
                  <TableRow><Height>0pt</Height><Visibility><Hidden>=Fields!Amount.Value = 40</Hidden></Visibility>
                    <TableCells><TableCell><ReportItems><Rectangle Name="NextPage">
                      <PageBreakAtEnd>true</PageBreakAtEnd><ReportItems><Textbox Name="Blank"><Value /></Textbox></ReportItems>
                    </Rectangle></ReportItems></TableCell></TableCells>
                  </TableRow>
                </TableRows></Details>
                <Footer><TableRows><TableRow><Height>15pt</Height><TableCells><TableCell><ReportItems>
                  <Textbox Name="Regional"><Value>="Total " &amp; CStr(Sum(Fields!Amount.Value, "Group1"))</Value></Textbox>
                </ReportItems></TableCell></TableCells></TableRow></TableRows></Footer>
                <Custom><FooterRowsAtBottomOfPage>1</FooterRowsAtBottomOfPage></Custom>
              </Table></ReportItems></Body>
            </Report>
            """;
        using var rows = new DataTable();
        rows.Columns.Add("Region", typeof(string));
        rows.Columns.Add("Amount", typeof(int));
        rows.Rows.Add("North", 10);
        rows.Rows.Add("North", 20);
        rows.Rows.Add("South", 40);
        var footers = new PrintPageFooterRecords();
        using var report = await SubreportCompilation.ParseAsync(footers.Rewrite(rdl), "", [], null);
        await report.DataSets["DataSet1"].SetData(rows);
        await report.RunGetData(new System.Collections.Hashtable());
        using var pages = await report.BuildPages();
        footers.Complete(pages);
        Assert.Equal(3, pages.Count);
        Assert.Equal(["Total 30", "Total 30", "Total 40"], Enumerable.Range(0, pages.Count)
            .Select(i => Assert.Single(pages[i].Cast<PageItem>().OfType<PageText>(), t => t.Text?.StartsWith("Total ", StringComparison.Ordinal) == true).Text));
    }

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

    private static byte[] Report(string formula)
    {
        byte[] report = ReportDocument.Open(TopNPrintTests.Table()).InsertGroup(new("", "ledger.region", "Ascending"));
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

    private static async Task<string[]> Amounts(byte[] report)
    {
        var rows = TopNPrintTests.Rows([("North", 1, 10m), ("North", 2, 20m), ("South", 3, 40m), ("South", 4, 80m)]);
        var printed = await PrintedReport.RenderAsync(report, rows);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        return pdf.GetPages().Select(page =>
        {
            var words = page.GetWords().ToArray();
            var label = Assert.Single(words, w => w.Text == "Regional");
            return Assert.Single(words, w => w != label && Math.Abs(w.Letters[0].StartBaseLine.Y - label.Letters[0].StartBaseLine.Y) < 2).Text;
        }).ToArray();
    }
}
