using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class FormulaGroupInsertionTests
{
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static readonly NewGroup Target = new("", "@TargetPct", "Descending", "carrier_scorecard.claims_count");

    // A number group's header prints in the machine's culture ("94,0" under nb-NO), its details in the
    // report's ("80.00"). Which SP40 does is unmeasured.
    [Fact, InvariantCulture]
    public async Task ExistingNumericFormulaCreatesARealNestedGroupAndPrintsSeparateCarrierSubtotals()
    {
        var source = Sample("CarrierScorecard.rpt");
        var doc = ReportDocument.Open(source);
        Assert.Equal(["@TargetPct"], doc.Layout.GroupFields.Where(s => s.StartsWith('@')));
        Assert.DoesNotContain(Target.Field, doc.Layout.GroupSumFields);
        var saved = doc.InsertGroup(Target);
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(["carrier.name", "@TargetPct"], reopened.Layout.Groups.Select(g => g.Field));
        Assert.True(reopened.Layout.Groups[1].CanEditOrder);
        Assert.Equal("Descending", reopened.Layout.Groups[1].Order);
        Assert.Equal(doc.Layout.Formulas["TargetPct"], reopened.Layout.Formulas["TargetPct"]);
        Assert.Equal(StreamBytes(source, name: "QESession"), StreamBytes(saved, name: "QESession"));

        // TransitTime is an original Crystal-authored group on a different numeric formula at formula slot 1.
        var original = TslvReader.ReadAll(Payload(Sample("TransitTime.rpt")));
        var records = TslvReader.ReadAll(Payload(saved));
        byte[] Reference(TslvRecord record, int at, string name)
        {
            Assert.Equal(name, record.ReadMutf8String(at, out int size));
            return record.Data[(at + size)..(at + size + 3)];
        }
        byte[] OrderReference(List<TslvRecord> rows, string name, string field)
        {
            var formula = rows.Where(r => r.Tag == 119).Select(r => r.ParseChildren()[0])
                .Single(r => r.ParseChildren()[0].ReadMutf8String(0, out _) == name);
            int countAt = 8 + formula.ParseChildren()[0].Data.Length;
            Assert.Equal(1, formula.ReadInt16BE(countAt));
            return Reference(formula, countAt + 2, field);
        }
        var expected = OrderReference(original, "Group #1 Order", "@TransitDays");
        Assert.Equal(new byte[] { 1, 0, 1 }, expected);
        Assert.Equal(expected, Reference(original.First(r => r.Tag == 229), 0, "@TransitDays"));
        Assert.Equal(expected, Reference(records.Last(r => r.Tag == 229), 0, Target.Field));
        Assert.Equal(expected, OrderReference(records, "Group #2 Order", Target.Field));
        Assert.Equal(original.First(r => r.Tag == 121).ParseChildren()[0].Data, records.Last(r => r.Tag == 121).ParseChildren()[0].Data);

        var data = JsonSerializer.Deserialize<JsonElement>(Sample("FormulaScorecards.json"));
        var print = await PrintedReport.RenderAsync(saved, data);
        int count = PrintedReport.ReadPage(print.Pdf, 1).Count;
        string text = string.Join("\n", Enumerable.Range(1, count).Select(n => PrintedReport.ReadPage(print.Pdf, n).Text));
        Assert.Matches(@"(?s)Apex Freight.*?\b94\.0+\s.*?31\.00\s+85\.0+\s.*?20\.00\s+Avg.*?Claims:\s*51\.00", text);
        Assert.Matches(@"(?s)Beacon Line\s+85\.0+\s.*?18\.00\s+Avg.*?Claims:\s*18\.00", text);
    }

    [Theory]
    [InlineData("@TargetPct", null)]
    [InlineData("carrier_scorecard.period_month", "Monthly")]
    public void GroupReferencesResolveInsideTheSelectedChild(string field, string? interval)
    {
        using var file = new MemoryStream();
        file.Write(ControlTests.Fixture());
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var template = RootStorage.Open(new MemoryStream(Sample("CarrierScorecard.rpt"))))
        {
            var child = root.OpenStorage("Subdocument 7");
            foreach (string name in new[] { "Contents", "QESession" })
            {
                using var input = template.OpenStream(name);
                using var destination = child.TryOpenStream(name, out var old) ? old : child.CreateStream(name);
                destination.SetLength(0);
                input.CopyTo(destination);
            }
        }
        var original = file.ToArray();
        var parent = ReportDocument.Open(original);
        var scope = Assert.Single(parent.Layout.Subreports);
        Assert.Contains(field, scope.Layout.GroupFields);
        Assert.DoesNotContain(field, parent.Layout.GroupFields);
        var saved = parent.InsertGroup(Target with { Scope = scope.Id, Field = field, Interval = interval });
        var childGroup = ReportDocument.Open(saved).Layout.Subreports.Single().Layout.Groups.Last();
        Assert.Equal((field, "Descending", interval), (childGroup.Field, childGroup.Order, childGroup.Interval));
        Assert.Equal(StreamBytes(original), StreamBytes(saved));
        Assert.Equal(StreamBytes(original, "Subdocument 7", "Opaque"), StreamBytes(saved, "Subdocument 7", "Opaque"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StringBooleanBasicAndMisboundFormulaReferencesCannotCreateGroups(bool changedExpression)
    {
        var source = Sample("CarrierScorecard.rpt");
        var doc = ReportDocument.Open(source);
        foreach (string name in new[] { "@ReportTitle", "@IsUnderperformer", "@Group #1 Order", "@Missing" })
            Assert.Throws<ArgumentException>(() => doc.InsertGroup(Target with { Field = name }));
        var basic = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        Assert.DoesNotContain(basic.Layout.GroupFields, f => f.StartsWith('@'));
        Assert.Throws<ArgumentException>(() => basic.InsertGroup(Target with { Field = "@BasicDoubleFn", SumField = null }));

        var mismatch = ReplaceContents(source, "", stored =>
        {
            var bytes = ContentsCodec.Decode(stored);
            var wrapper = TslvReader.ReadAll(bytes).Single(r => r.Tag == 119 &&
                r.ParseChildren()[0].ParseChildren()[0].ReadMutf8String(0, out _) == "TargetPct");
            var body = wrapper.ParseChildren()[0];
            int at = 8 + body.ParseChildren()[0].Data.Length + 2;
            Assert.Equal("service_level.target_transit_days", body.ReadMutf8String(at, out int size));
            if (changedExpression)
            {
                int source = at + size + 3 + 4;
                int last = body.Data.AsSpan(source).IndexOf("days"u8) + 3;
                bytes[wrapper.StreamOffset + 16 + source + last] ^= (byte)('s' ^ 'x');
            }
            else
            {
                int slot = wrapper.StreamOffset + 16 + at + size + 1;
                bytes[slot + 1] ^= 1;
            }
            return ContentsCodec.Encode(bytes, stored);
        });
        var wrong = ReportDocument.Open(mismatch);
        Assert.Contains("service_level.target_transit_days", wrong.Layout.GroupFields);
        Assert.DoesNotContain(Target.Field, wrong.Layout.GroupFields);
        Assert.Throws<ArgumentException>(() => wrong.InsertGroup(Target));
        Assert.Equal(mismatch, wrong.SaveDesign(new()));
    }
}
