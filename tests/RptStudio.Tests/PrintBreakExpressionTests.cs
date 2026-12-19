using System.Xml.Linq;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintBreakExpressionTests
{
    [Theory]
    [InlineData("false", "(True)")]
    [InlineData(" TRUE ", null)]
    [InlineData("=Fields!Hide.Value", "(Not (Fields!Hide.Value))")]
    public void FollowingBreakRowsContributeOnlyWhenVisible(string hidden, string? expected)
    {
        var rows = XElement.Parse($"""
            <TableRows>
              <TableRow><TableCells><TableCell /></TableCells></TableRow>
              <TableRow>
                <Height>0pt</Height><Visibility><Hidden>{hidden}</Hidden></Visibility>
                <TableCells><TableCell><ReportItems>
                  <Rectangle><PageBreakAtEnd>true</PageBreakAtEnd></Rectangle>
                </ReportItems></TableCell></TableCells>
              </TableRow>
            </TableRows>
            """);
        var cell = rows.Descendants("TableCell").First();
        Assert.Equal(expected, PrintBreakExpressions.AfterRecord(cell, XNamespace.None));
        Assert.Equal("\"1\"", PrintBreakExpressions.AfterSectionRow(rows.Elements().Last(), XNamespace.None));
    }

    [Theory]
    [InlineData(" true ", "IIf(Fields!Split.Value, \"1\", \"0\")")]
    [InlineData("false", "\"0\"")]
    [InlineData("=Fields!Hide.Value", "\"0\"")]
    public void OnlyStaticallyHiddenRowsCanFollowTheFooterBreakMarker(string hidden, string expected)
    {
        var group = XElement.Parse($"""
            <TableGroup xmlns="urn:report">
              <Grouping>
                <PageBreakAtEnd>true</PageBreakAtEnd>
                <PageBreakCondition>=Fields!Split.Value</PageBreakCondition>
              </Grouping>
              <Footer><TableRows>
                <TableRow />
                <TableRow><Visibility><Hidden>{hidden}</Hidden></Visibility></TableRow>
              </TableRows></Footer>
            </TableGroup>
            """);
        XNamespace ns = group.Name.Namespace;
        Assert.Equal(expected, PrintBreakExpressions.AfterSectionRow(group.Descendants(ns + "TableRow").First(), ns));
    }

    [Fact]
    public void AGroupBreakChecksTheFirstRecordAtTheStartAndTheLastRecordAtTheEnd()
    {
        var table = XElement.Parse("""
            <Table>
              <TableGroups>
                <TableGroup>
                  <Grouping Name="Harbor">
                    <PageBreakAtStart>true</PageBreakAtStart>
                    <PageBreakAtEnd>true</PageBreakAtEnd>
                    <PageBreakCondition>=Fields!Split.Value</PageBreakCondition>
                  </Grouping>
                </TableGroup>
              </TableGroups>
              <Details><TableRows><TableRow><TableCells><TableCell /></TableCells></TableRow></TableRows></Details>
            </Table>
            """);
        var cell = table.Descendants("TableCell").Single();
        Assert.Equal("IIf(First(Fields!Split.Value, \"Harbor\"), (RowNumber(Nothing) - RowNumber(\"Harbor\") + 1), 0)",
            PrintBreakExpressions.BeforeGroupRow(cell, XNamespace.None));
        Assert.Equal("((RowNumber(\"Harbor\") = CountRows(\"Harbor\")) AndAlso (Fields!Split.Value))",
            PrintBreakExpressions.AfterRecord(cell, XNamespace.None));
    }
}
