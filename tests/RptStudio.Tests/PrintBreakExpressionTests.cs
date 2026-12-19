using System.Xml.Linq;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintBreakExpressionTests
{
    [Fact]
    public void AConditionalBreakFallsBackToTheNextUnconditionalStart()
    {
        var table = XElement.Parse("""
            <Table>
              <TableGroups>
                <TableGroup><Grouping Name="Outer"><PageBreakAtEnd>true</PageBreakAtEnd></Grouping></TableGroup>
                <TableGroup><Grouping Name="Middle"><PageBreakAtStart>true</PageBreakAtStart></Grouping></TableGroup>
                <TableGroup><Grouping Name="Inner"><PageBreakAtStart>true</PageBreakAtStart></Grouping></TableGroup>
              </TableGroups>
              <Details><TableCell /></Details>
            </Table>
            """);
        const string outer = "(RowNumber(Nothing) - RowNumber(\"Outer\") + 1)";
        const string middle = "(RowNumber(Nothing) - RowNumber(\"Middle\") + 1)";
        Assert.Equal($"IIf({outer} > 1, {outer}, {middle})",
            PrintBreakExpressions.BeforeGroupRow(table.Descendants("TableCell").Single(), XNamespace.None));
    }

    [Fact]
    public void MoreBreakLevelsDoNotDuplicateTheOuterCondition()
    {
        var cell = new XElement("TableCell");
        var groups = new XElement("TableGroups");
        _ = new XElement("Table", groups, new XElement("Details", cell));
        for (int level = 1; level <= 8; level++)
        {
            groups.Add(new XElement("TableGroup",
                new XElement("Grouping", new XAttribute("Name", $"Level{level}"),
                    new XElement("PageBreakAtStart", true),
                    new XElement("PageBreakCondition", $"=Fields!Split{level}.Value"))));
        }
        var expression = PrintBreakExpressions.BeforeGroupRow(cell, XNamespace.None)!;
        for (int level = 1; level <= 8; level++)
            Assert.Equal(1, expression.Split($"Fields!Split{level}.Value", StringSplitOptions.None).Length - 1);
    }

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
