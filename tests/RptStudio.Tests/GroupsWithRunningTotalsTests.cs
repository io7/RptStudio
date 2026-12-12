using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class GroupsWithRunningTotalsTests
{
    private static byte[] Fixture(string path) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, path));
    private static byte[] Ledger() => Fixture("ledger/Ledger.rpt");

    [Theory]
    [InlineData("ledger/Ledger", "Entry.Item", "Entry.Amount")]
    [InlineData("ledger/LedgerFlat", "Entry.Amount", null)]
    [InlineData("CustomerStatement", "invoice.invoice_id", null)]
    [InlineData("ScriptRunningTotal", "invoice.invoice_id", null)]
    [InlineData("runningtotals/RtEval-placed", "customer.customer_id", "customer.credit_limit")]
    [InlineData("runningtotals/RtReset-placed", "customer.customer_id", null)]
    public void AppendInnerGroupKeepsEveryTotalAndSlot(string path, string field, string? measure)
    {
        var source = Fixture(path + ".rpt");
        var doc = ReportDocument.Open(source);
        Assert.NotEmpty(doc.Layout.RunningTotalDefinitions);
        Assert.Contains(field, doc.Layout.GroupFields);
        var grouped = doc.InsertGroup(new("", field, "Ascending", measure));
        var after = ReportDocument.Open(grouped).Layout;
        Assert.Equal(doc.Layout.Groups.Select(g => g.Field).Append(field), after.Groups.Select(g => g.Field));
        Assert.Equal(doc.Layout.RunningTotalDefinitions, after.RunningTotalDefinitions);
        Assert.Equal(doc.Layout.RunningTotals, after.RunningTotals);
        Assert.Contains(field, after.GroupFields);
        // Some files also contain formula records outside the field manager.
        static List<TslvRecord> Pool(byte[] bytes) => TslvReader.ReadAll(Payload(bytes))
            .SkipWhile(r => r.Tag != 111).TakeWhile(r => r.Tag != 112).ToList();
        var beforeRecords = Pool(source);
        var afterRecords = Pool(grouped);
        var firstTotal = afterRecords.FindIndex(r => r.Tag == 128);
        int parameters = beforeRecords.Count(r => r.Tag == 122);
        Assert.Equal(121, afterRecords[firstTotal - parameters - 1].Tag);
        Assert.All(afterRecords.GetRange(firstTotal - parameters, parameters), record => Assert.Equal(122, record.Tag));
        Assert.Equal(afterRecords.Count, firstTotal + doc.Layout.RunningTotalDefinitions.Count);
        foreach (int tag in new[] { 115, 119, 120, 127, 121, 122, 128 })
        {
            var before = beforeRecords.Where(r => r.Tag == tag).ToArray();
            var saved = afterRecords.Where(r => r.Tag == tag).ToArray();
            int count = tag is 119 or 121 || tag == 127 && measure != null ? 1 : 0;
            Assert.Equal(before.Length + count, saved.Length);
            for (int i = 0; i < before.Length; i++) Assert.Equal(before[i].Data, saved[i].Data);
        }
    }

    [Theory]
    [InlineData("RtEval-placed")]
    [InlineData("RtReset-placed")]
    [InlineData("RtGroupBands")]
    public async Task InnerCustomerGroupRetainsTheOuterGroupCalculations(string file)
    {
        var doc = ReportDocument.Open(Fixture($"runningtotals/{file}.rpt"));
        var grouped = doc.InsertGroup(new("", "customer.customer_id", "Ascending"));
        var data = JsonSerializer.Deserialize<JsonElement>(Fixture("runningtotals/Rows16.json"));
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var printed = await PrintedReport.RenderAsync(grouped, data);
            Assert.Empty(printed.Warnings);
            // The existing sort already orders these customers by ID. The extra headers
            // can change page breaks. Keep every original line including the outer totals.
            static string Text(string line) => line[(line.IndexOf(' ') + 1)..];
            var actual = RunningTotalPrintTests.Lines(printed.Pdf).Select(Text).ToArray();
            var archived = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "runningtotals", file + ".sap.txt"));
            Assert.Equal(Enumerable.Range(1, 16).Select(i => i.ToString(CultureInfo.InvariantCulture)),
                actual.Where(s => int.TryParse(s, out _)));
            Assert.Equal(archived.Select(Text), actual.Where(s => !int.TryParse(s, out _)));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("count")]
    [InlineData("group")]
    [InlineData("unknown")]
    public void InvalidTotalsCannotAcquireAnUnintendedGroup(string error)
    {
        var damaged = ReplaceContents(Ledger(), "", envelope =>
        {
            byte[] bytes = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(bytes);
            if (error == "count")
            {
                var manager = records.Single(r => r.Tag == 111);
                bytes[manager.StreamOffset + 16 + 15] ^= 1;
            }
            else
            {
                var total = records.First(r => r.Tag == 128 && NativeDatabaseFields.Nested(r.Data, 126, out var summary)
                    && r.Data[8 + summary.Length] == 2);
                Assert.True(NativeDatabaseFields.Nested(total.Data, 126, out var definition));
                int reset = total.StreamOffset + 8 + 8 + definition.Length;
                if (error == "unknown") bytes[reset] ^= 2 ^ 42;
                // The ledger has one group. Adding a second must not revive a dangling reference.
                else BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(reset + 1), 2 ^ 0x8080);
            }
            return ContentsCodec.Encode(bytes, envelope);
        });
        var doc = ReportDocument.Open(damaged);
        Assert.Empty(doc.Layout.GroupFields);
        Assert.Throws<ArgumentException>(() => doc.InsertGroup(new("", "Entry.Item", "Ascending")));
        Assert.Equal(damaged, doc.SaveDesign(new()));
    }

    [Fact]
    public void ASecondInsertionLeavesEarlierNumberedTriggersAndNewGroupNamesIntact()
    {
        var doc = ReportDocument.Open(Ledger());
        var grouped = ReportDocument.Open(doc.InsertGroup(new("", "Entry.Item", "Ascending", "Entry.Amount")));
        var nested = ReportDocument.Open(grouped.InsertGroup(new("", "Entry.EntryId", "Descending", "Entry.Price")));
        Assert.Equal(new[] { "Entry.Branch", "Entry.Item", "Entry.EntryId" }, nested.Layout.Groups.Select(g => g.Field));
        Assert.Equal(doc.Layout.RunningTotalDefinitions, nested.Layout.RunningTotalDefinitions);
        Assert.Equal(1, nested.Layout.RunningTotalDefinitions.Single(t => t.Name == "BranchSum").Reset.Group);
        foreach (int i in Enumerable.Range(1, 3))
            Assert.Contains(nested.Layout.ReportFields, f => f.Source == $"Group #{i} Name");
    }

    [Fact]
    public async Task GroupingInvoicesPreservesParametersLinksAndTheRunningBalance()
    {
        var bytes = Fixture("CustomerStatement.rpt");
        var report = ReportDocument.Open(bytes);
        int details = report.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        byte[] field = report.InsertControl(new("", details, "Field", "Currency", new(0, 480, 1800, 240))
            { BindingKind = "Parameter", Binding = "?ReportingCurrency" });
        var statement = ReportDocument.Open(ReportDocument.Open(field).InsertControl(
            new("", details, "Field", "BalanceTotal", new(1950, 480, 1800, 240))
                { BindingKind = "Running total", Binding = "#RTBalance" }));
        var grouped = statement.InsertGroup(new("", "invoice.invoice_id", "Ascending"));
        var saved = ReportDocument.Open(grouped).Layout;
        Assert.Equal(StreamBytes(bytes, name: "PromptManager"), StreamBytes(grouped, name: "PromptManager"));
        Assert.Equal(StreamBytes(bytes, name: "QESession"), StreamBytes(grouped, name: "QESession"));
        var child = Assert.Single(report.Layout.Subreports);
        Assert.Equal(child.Id, Assert.Single(saved.Subreports).Id);
        string storage = "Subdocument " + child.Id[1..];
        Assert.Equal(StreamBytes(bytes, storage), StreamBytes(grouped, storage));
        static SubreportFieldLink Link(ReportLayout layout) => Assert.Single(layout.Sections.SelectMany(s => s.Objects)
            .Single(o => o.SubreportId != null).SubreportLinks!);
        var link = Link(saved);
        Assert.Equal(("customer.customer_id", "invoice.customer_id", true), (link.Source, link.SelectionField, link.SelectData));
        Assert.Equal(Link(report.Layout) with { RecordIndex = link.RecordIndex }, link);
        Assert.Equal(report.Layout.Parameters, saved.Parameters);
        Assert.Equal(3, saved.ParameterDefinitions!.Count);
        Assert.Equal(statement.Layout.RunningTotalDefinitions, saved.RunningTotalDefinitions);
        using var rows = JsonDocument.Parse(Fixture("StatementFields.json"));
        var result = await PrintedReport.RenderAsync(grouped, rows.RootElement);
        var lines = RunningTotalPrintTests.Lines(result.Pdf);
        Assert.Contains(lines, s => s.EndsWith(" 12.34 81.25", StringComparison.Ordinal));
        Assert.Contains(lines, s => s.EndsWith(" 12.34 174.75", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParameterSlotsSurviveGroupingAndRemainEditable(bool damage)
    {
        var report = ReportDocument.Open(Fixture("BasicSyntax.rpt"));
        byte[] withParameter = report.SetParameter(new("", "Create", Definition: new() { Name = "Region", Type = "String" }));
        var request = new NewGroup("", "customer.tier", "Ascending");
        if (damage)
        {
            var invalid = ReplaceContents(withParameter, "", envelope =>
            {
                var payload = ContentsCodec.Decode(envelope);
                var head = TslvReader.ReadAll(payload).Single(r => r.Tag == 111);
                payload[head.StreamOffset + 16 + 13] ^= 1;
                return ContentsCodec.Encode(payload, envelope);
            });
            var damaged = ReportDocument.Open(invalid);
            Assert.Empty(damaged.Layout.GroupFields);
            Assert.Throws<ArgumentException>(() => damaged.InsertGroup(request));
            Assert.Equal(invalid, damaged.SaveDesign(new()));
            return;
        }
        byte[] grouped = ReportDocument.Open(withParameter).InsertGroup(request);
        var renamed = ReportDocument.Open(grouped).SetParameter(new("", "Rename", "Region", NewName: "Area"));
        var after = ReportDocument.Open(renamed).Layout;
        Assert.Equal("Area", Assert.Single(after.ParameterDefinitions!).Definition.Name);
        Assert.Equal(request.Field, Assert.Single(after.Groups).Field);
    }

    [Fact]
    public void UnknownParameterSchemaDisablesGroupInsertion()
    {
        byte[] invalid = ReplaceContents(Fixture("CustomerStatement.rpt"), "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var parameter = TslvReader.ReadAll(payload).First(r => r.Tag == 122);
            payload[parameter.StreamOffset + 3] = 0x7f;
            return ContentsCodec.Encode(payload, envelope);
        });
        var doc = ReportDocument.Open(invalid);
        Assert.Empty(doc.Layout.GroupFields);
        Assert.Throws<ArgumentException>(() => doc.InsertGroup(new("", "invoice.invoice_id", "Ascending")));
        Assert.Equal(invalid, doc.SaveDesign(new()));
    }
}
