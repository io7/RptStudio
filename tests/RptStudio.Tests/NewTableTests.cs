using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;
using Majorsilence.Crystal.Parser.Sections;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using System.Text.Json;
using Xunit;

namespace RptStudio.Tests;

public class NewTableTests
{
    private static readonly TableColumn[] Columns = [
        new("OrderId", TableColumnType.Integer),
        new("Department", TableColumnType.Text),
        new("Price", TableColumnType.Decimal),
        new("Units", TableColumnType.Number)
    ];

    [Fact]
    public async Task DetailFieldsAndGroupTotalsPrintFromTheSelectedDatabase()
    {
        var bytes = ReportDocument.CreateFromTable("customer", [
            new("name", TableColumnType.Text), new("credit_limit", TableColumnType.Decimal),
            new("tier", TableColumnType.Text)]);
        bytes = ReportDocument.Open(bytes).InsertControl(new("", 2, "Field", "Customer", new(0, 0, 3200, 240))
            { Binding = "customer.name" });
        bytes = ReportDocument.Open(bytes).InsertControl(new("", 2, "Field", "Credit", new(3600, 0, 2100, 240))
            { Binding = "customer.credit_limit" });
        bytes = ReportDocument.Open(bytes).InsertGroup(new("", "customer.tier", "Ascending", "customer.credit_limit"));
        Assert.Single(ReportDocument.Open(bytes).Layout.Groups);
        using var request = JsonDocument.Parse("{}");
        string database = Path.Combine(AppContext.BaseDirectory, "PreviewCustomers.sqlite");
        var print = await PrintedReport.RenderAsync(bytes, request.RootElement, sqlitePath: database);
        var page = PrintedReport.ReadPage(print.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Contains("Key", page.Text);
        Assert.Contains("50.00", page.Text);
        Assert.Contains("Strategic", page.Text);
        Assert.Contains("Alpha", page.Text);
        Assert.EndsWith("75.00", page.Text);
    }

    [Fact]
    public async Task ANewTableAcceptsRunningTotalsBeforeAndAfterGrouping()
    {
        string database = Path.Combine(AppContext.BaseDirectory, "PreviewCustomers.sqlite");
        var table = Assert.Single(SqliteReportSource.Inspect(database).Tables);
        var columns = table.Columns.Where(c => c.Name is "name" or "credit_limit" or "tier").ToArray();
        var doc = ReportDocument.Open(SqliteReportSource.Create(database, table.Name, columns));
        const string amount = "customer.credit_limit";
        doc = ReportDocument.Open(doc.InsertRunningTotal(new("", "Balance", amount, "Sum")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
        doc = ReportDocument.Open(doc.InsertRunningTotal(new("", "InGroup", amount, "Sum", Reset: new(Group: 1))));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        foreach (var (source, left) in new[] { ("customer.name", 0), (amount, 2300), ("#Balance", 4600), ("#InGroup", 6900) })
        {
            doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "Field" + left, new(left, 0, 2100, 240))
                { Binding = source, BindingKind = source.StartsWith('#') ? "Running total" : null }));
        }
        var file = doc.SaveDesign(new());
        using var request = JsonDocument.Parse("{}");
        var print = await PrintedReport.RenderAsync(file, request.RootElement, sqlitePath: database);
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("Birch 50.00 50.00 50.00", text);
        Assert.Contains("Alpha 100.00 150.00 100.00", text);
        Assert.Contains("Cedar -25.00 125.00 75.00", text);
    }

    [Fact]
    public void OneTableCanBeDesignedWithoutAReportTemplateFromTheUser()
    {
        byte[] blank = ReportDocument.CreateBlank();
        byte[] bytes = ReportDocument.CreateFromTable("Orders", Columns);
        var doc = ReportDocument.Open(bytes);
        Assert.Equal(blank, ReportDocument.CreateBlank());
        Assert.Equal(5, doc.Layout.Sections.Count);
        Assert.All(doc.Layout.Sections, s => { Assert.Empty(s.Objects); Assert.True(s.CanInsert); });
        Assert.Equal(Columns.Select(c => "Orders." + c.Name).Order(), doc.Layout.DatabaseFields.Order());
        Assert.Equal(bytes, doc.SaveDesign(new()));

        using var root = RootStorage.Open(new MemoryStream(bytes));
        using var session = root.OpenStream("QESession");
        byte[] encoded = new byte[session.Length];
        session.ReadExactly(encoded);
        int budget = ReportDocument.MaxFileSize;
        byte[] raw = ContentsCodec.DecodeQuerySession(encoded, ref budget);
        Assert.Equal(raw.Length, BinaryPrimitives.ReadInt32BigEndian(encoded.AsSpan(14)));
        var graph = QeDependencyGraphReader.Read(raw);
        Assert.Equal("crdb_adoplus.dll", graph.DriverName);
        Assert.Equal("NewDataSet", graph.DatabaseName);
        var table = Assert.Single(graph.Tables);
        Assert.Equal("Orders", table.Name);
        Assert.Equal("Orders", table.Alias);
        Assert.Empty(graph.Links);
        Assert.Equal(Columns.Select(c => c.Name), table.Fields.Select(f => f.Name));
        Assert.Equal(new[] {4, 11, 16, 6}, table.Fields.Select(f => f.ValueType));
        var records = TslvReader.ReadAll(NativeReportFixture.Payload(bytes));
        var order = Assert.Single(records, r => r.Tag == 351).Data;
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(order));
        Assert.Equal(table.Id, BinaryPrimitives.ReadInt32BigEndian(order.AsSpan(2)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(order.AsSpan(6)));
        Assert.Equal(table.Fields.Select(f => f.Id), records.Where(r => r.Tag == 115)
            .Select(r => BinaryPrimitives.ReadInt32BigEndian(r.Data.AsSpan(r.Data.Length - 10))));
        for (int i = 0; i < Columns.Length; i++)
        {
            string source = "Orders." + Columns[i].Name;
            bytes = ReportDocument.Open(bytes).InsertControl(new("", 2, "Field", "Field" + i,
                new(i * 1800, 0, 1690, 240)) { Binding = source });
        }
        Assert.Equal(Columns.Select(c => "Orders." + c.Name),
            ReportDocument.Open(bytes).Layout.Sections[2].Objects.Select(o => o.Binding));
    }
}
