using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests.Legacy85;

// Links, sorts and summaries of an upgraded copy, read back by the print engine and by
// the upstream parser, which does not use the converter. Every expected value is worked
// out by hand from the rows below; none was measured in Crystal.
public sealed class UpgradeDefinitionTests
{
    private static readonly DateTime Stamp = new(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
    private static readonly string Corpus = Path.Combine(AppContext.BaseDirectory, "legacy85");

    // Record selection keeps Customer > 0, so 0/999 never prints.
    private static readonly JsonElement Orders = JsonSerializer.SerializeToElement(new[]
    {
        new { Customer = 10, Amount = 55 }, new { Customer = 42, Amount = 88 },
        new { Customer = 0, Amount = 999 }, new { Customer = 7, Amount = 20 }
    });

    // Both tables have a Customer column. Customer 10 has two orders and two directory rows,
    // so an equal join prints each of its orders twice. Customer 42 has no directory row.
    private static readonly JsonElement Joined = JsonSerializer.SerializeToElement(new
    {
        tables = new
        {
            Orders = new[]
            {
                new { Customer = 10, Amount = 55 }, new { Customer = 42, Amount = 88 }, new { Customer = 0, Amount = 999 },
                new { Customer = 7, Amount = 20 }, new { Customer = 10, Amount = 30 }
            },
            Customers = new[]
            {
                new { Customer = 10, Rating = 3 }, new { Customer = 7, Rating = 5 },
                new { Customer = 10, Rating = 4 }, new { Customer = 0, Rating = 1 }
            }
        }
    });

    private static byte[] Archive(LegacyArchiveWriter writer, params (string Position, ushort Value)[] words) =>
        Archive(writer, [.. words.Select(w => (w.Position, 0, w.Value))]);

    private static byte[] Archive(LegacyArchiveWriter writer, params (string Position, int Offset, ushort Value)[] words)
    {
        byte[] contents = writer.Contents();
        foreach (var (position, offset, value) in words)
            BinaryPrimitives.WriteUInt16LittleEndian(contents.AsSpan(writer.Positions[position] + offset), value);
        using var file = new MemoryStream();
        using (var storage = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            using (var c = storage.CreateStream("Contents")) c.Write(contents);
            using (var d = storage.CreateStream("Database (TLV)")) d.Write(writer.Database());
            storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
        }
        return file.ToArray();
    }

    private static string[] Lines(PrintedReport print) => PrintedReport.ReadPage(print.Pdf, 1).Text
        .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static List<TslvRecord> Records(byte[] copy)
    {
        using var file = new MemoryStream(copy, writable: false);
        using var root = RootStorage.Open(file);
        using var contents = root.OpenStream("Contents");
        var bytes = new byte[contents.Length];
        contents.ReadExactly(bytes);
        return TslvReader.ReadAll(ContentsCodec.Decode(bytes));
    }

    private static TableLink[] Links(byte[] copy)
    {
        using var stream = new MemoryStream(copy, writable: false);
        var parsed = RptParser.Parse(stream);
        Assert.True(parsed.Success, string.Join("; ", parsed.Errors));
        return [.. parsed.Report!.TableLinks];
    }

    // An equal join drops customer 42; across two servers the link is a left outer join and keeps it.
    [Theory]
    [InlineData(true, 1, new[] { "10 55 3", "10 55 4", "10 30 3", "10 30 4", "7 20 5" }, "190")]
    [InlineData(false, 0, new[] { "7 20 5", "10 55 3", "10 55 4", "10 30 3", "10 30 4", "42 88" }, "278")]
    public async Task JoinedTablesPrintTheirRowsInOrderWithTheirSumBeforeAndAfterAnEdit(bool oneServer, ushort order,
        string[] details, string sum)
    {
        var writer = new LegacyArchiveWriter(secondSource: true)
        {
            CustomersFirst = true, OneServer = oneServer, SumGross = true, SummaryTarget = "amount"
        };
        var upgrade = LegacyConverter.Convert(Archive(writer, ("sort order", order)), LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(upgrade.Losses);

        var join = oneServer ? TableJoinType.Inner : TableJoinType.LeftOuter;
        var link = Assert.Single(Links(upgrade.Bytes));
        Assert.Equal(("Orders", "Customer", "Customers", "Customer", join),
            (link.SourceTable, link.SourceColumn, link.TargetTable, link.TargetColumn, link.JoinType));
        await AssertPrint(upgrade.Bytes, "Open orders");

        var doc = ReportDocument.Open(upgrade.Bytes);
        var title = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.Kind == "Text" && o.Text == "Open orders");
        byte[] edited = doc.SaveDesign(new() { Labels = { [title.Id] = "Joined orders" } });
        var saved = Assert.Single(Links(edited));
        Assert.Equal((link.TargetColumn, link.JoinType), (saved.TargetColumn, saved.JoinType));
        await AssertPrint(edited, "Joined orders");

        async Task AssertPrint(byte[] bytes, string title)
        {
            var lines = Lines(await PrintedReport.RenderAsync(bytes, Joined));
            Assert.Equal([title, "Customer Price"], lines[..2]);
            var rows = lines[2..^1];
            // Crystal leaves the order of equal keys to the database, so compare those as a set.
            Assert.Equal(details.Select(Key), rows.Select(Key));
            Assert.Equal(details.Order(StringComparer.Ordinal), rows.Order(StringComparer.Ordinal));
            // 55 + 55 + 30 + 30 + 20, and 88 for customer 42 when the join keeps it.
            Assert.Equal(sum, lines[^1]);
        }

        static string Key(string row) => row[..row.IndexOf(' ')];
    }

    [Theory]
    [InlineData(0, "163")]
    [InlineData(4, "88")]
    [InlineData(6, "3")]
    [InlineData(13, "55")]
    public async Task SummariesOfOneFieldKeepTheirValue(ushort operation, string expected)
    {
        var writer = new LegacyArchiveWriter { SumGross = true, SummaryTarget = "amount" };
        var upgrade = LegacyConverter.Convert(Archive(writer, ("summary operation", operation)), LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(upgrade.Losses);
        Assert.Single(Records(upgrade.Bytes), r => r.Tag == 127);
        Assert.Equal(["7 20", "10 55", "42 88", expected], Lines(await PrintedReport.RenderAsync(upgrade.Bytes, Orders))[^4..]);
    }

    [Fact, InvariantCulture]
    public async Task AConvertedMedianUsesTheGrossFormulaAfterRecordSelection()
    {
        // Three selected amounts give 25, 68.75 and 110. The fourth would change the median.
        var writer = new LegacyArchiveWriter { SumGross = true };
        var upgrade = LegacyConverter.Convert(Archive(writer, ("summary operation", 13)), LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(upgrade.Losses);
        var print = await PrintedReport.RenderAsync(upgrade.Bytes, Orders);
        Assert.Equal("68.75", Lines(print)[^1]);
    }

    // The 8.5 grammar reads one field and no N for a summary, and no stored example shows where
    // the rest is kept. Writing the calculation without it printed a value Crystal would not.
    [Theory]
    [InlineData(10, "second field")]
    [InlineData(11, "second field")]
    [InlineData(12, "second field")]
    [InlineData(14, "percentile")]
    [InlineData(15, "N")]
    [InlineData(16, "N")]
    [InlineData(18, "N")]
    [InlineData(19, "percentage base")]
    public async Task ASummaryWithAnUnreadInputIsLeftOutAndNamedBeforeSaving(ushort operation, string missing)
    {
        var writer = new LegacyArchiveWriter { SumGross = true, SummaryTarget = "amount" };
        var archive = Archive(writer, ("summary operation", operation));
        string caption = LegacyFieldManagerWriter.SummaryPrefix(operation) + "Orders.Amount";

        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Collection(upgrade.Losses,
            l => Assert.Equal($"The converted report omits the summary '{caption}'. RptStudio cannot read its {missing} " +
                "from the Crystal 8.5 file, and a calculation without it would print a wrong value.", l.Message),
            l => Assert.StartsWith($"The converted report omits the field '{caption}' in ", l.Message));
        var display = LegacyConverter.Convert(archive, LegacyConvertMode.Display, Stamp);
        Assert.Empty(display.Losses);
        Assert.Equal(2, display.Notices.Count(n => n.Kind == "Summary"));

        Assert.DoesNotContain(Records(upgrade.Bytes), r => r.Tag == 127);
        Assert.DoesNotContain(ReportDocument.Open(upgrade.Bytes).Layout.Sections.SelectMany(s => s.Objects),
            o => o.Binding?.Contains(" of ", StringComparison.Ordinal) == true);
        Assert.Empty(Links(upgrade.Bytes));
        Assert.Equal(["Open orders", "Customer Price", "7 20", "10 55", "42 88"],
            Lines(await PrintedReport.RenderAsync(upgrade.Bytes, Orders)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ASortOnAKeptSummaryKeepsItsReferenceAndNamesTheUnverifiedOrder(ushort direction)
    {
        var writer = new LegacyArchiveWriter { SumGross = true, SummaryTarget = "amount", SortField = "grossSum" };
        var archive = Archive(writer, ("sort order", direction));
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        var loss = Assert.Single(upgrade.Losses, l => l.Kind == "GroupSort");
        Assert.Contains("Sum of Orders.Amount", loss.Message);
        Assert.Single(Records(upgrade.Bytes), r => r.Tag == 127);
        var sort = Assert.Single(Records(upgrade.Bytes), r => r.Tag == 41);
        Assert.Equal(direction, sort.Data[^1]);
        var display = LegacyConverter.Convert(archive, LegacyConvertMode.Display, Stamp);
        Assert.Empty(display.Losses);
        Assert.Contains(display.Notices, n => n.Kind == "GroupSort" && n.Message == loss.Message);
    }

    // A sort, a group selection, a text object and a format setting can each use a summary
    // that the copy leaves out. Each use is named before saving.
    [Fact]
    public void ASortOnALeftOutSummaryIsNamedAndLeftOut()
    {
        var writer = new LegacyArchiveWriter { SumGross = true, SummaryTarget = "amount", SortField = "grossSum" };
        var archive = Archive(writer, ("summary operation", 15));
        string message = $"The converted report omits the sort on the summary '{NthLargest}', because it omits that summary.";
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Contains(message, upgrade.Losses.Select(l => l.Message));
        Assert.DoesNotContain(Records(upgrade.Bytes), r => r.Tag == 41);
        Assert.Contains(message, LegacyConverter.Convert(archive, LegacyConvertMode.Display, Stamp).Notices.Select(n => n.Message));
    }

    [Fact]
    public void AGroupSelectionThatUsesALeftOutSummaryKeepsItsTextAndIsNamed()
    {
        const string text = "NthLargest (2, {Orders.Amount}) > 0";
        var writer = new LegacyArchiveWriter
        {
            SumGross = true, SummaryTarget = "amount", GroupSelection = text, GroupSelectionUses = ["grossSum"]
        };
        var archive = Archive(writer, ("summary operation", 15));
        string message = $"The group selection formula uses the summary '{NthLargest}', which the converted report omits. " +
            "It keeps its text but no longer refers to that summary.";
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Contains(message, upgrade.Losses.Select(l => l.Message));
        Assert.Equal(text, ReportDocument.Open(upgrade.Bytes).Layout.Selections.Group);
        Assert.Contains(message, LegacyConverter.Convert(archive, LegacyConvertMode.Display, Stamp).Notices.Select(n => n.Message));
    }

    [Fact]
    public void TheFieldInATextObjectHasTheLongerPlacementRecord()
    {
        byte[] Placement(bool embedded)
        {
            var writer = new LegacyArchiveWriter { SumGross = true, SummaryTarget = "amount", TotalInText = embedded };
            var upgrade = LegacyConverter.Convert(Archive(writer, ("summary operation", 0)), LegacyConvertMode.Upgrade, Stamp);
            var records = Records(upgrade.Bytes);
            // This report has one summary (pool 2) and several standalone database fields.
            return embedded ? records.Single(r => r.Tag == 196).Data : records.Single(r => r.Tag == 159 && r.Data[^12] == 2).Data;
        }

        // In SP40's 8.5 upgrades the slot is repeated after ten zero bytes inside text, six outside it.
        var placed = Placement(false)[^12..];
        var run = Placement(true);
        Assert.Equal(16, run.Length - 4 - BinaryPrimitives.ReadInt32BigEndian(run));
        Assert.Equal(placed[..3], run[^16..^13]);
        Assert.Equal(new byte[10], run[^13..^3]);
        Assert.Equal(placed[^3..], run[^3..]);
    }

    [Theory]
    [InlineData(0, "Total 163")]
    [InlineData(15, "Total")]
    public async Task ATextObjectKeepsItsTextWhenItsSummaryIsLeftOut(ushort operation, string printed)
    {
        var writer = new LegacyArchiveWriter { SumGross = true, SummaryTarget = "amount", TotalInText = true };
        var upgrade = LegacyConverter.Convert(Archive(writer, ("summary operation", operation)), LegacyConvertMode.Upgrade, Stamp);
        if (operation == 0) Assert.Empty(upgrade.Losses);
        else Assert.Contains(upgrade.Losses, l => l.Message.StartsWith($"The converted report omits the summary '{NthLargest}' from the text object '", StringComparison.Ordinal));
        Assert.Equal(["7 20", "10 55", "42 88", printed], Lines(await PrintedReport.RenderAsync(upgrade.Bytes, Orders))[^4..]);
    }

    // The print draws a text object in the colour of its last run. A summary that is left out must
    // not change the colour of the remaining text, black or blue.
    [Fact]
    public void TheTextAroundALeftOutSummaryKeepsItsColour()
    {
        string? Colour(params (string Position, int Offset, ushort Value)[] words)
        {
            var writer = new LegacyArchiveWriter { SumGross = true, SummaryTarget = "amount", TotalInText = true };
            var upgrade = LegacyConverter.Convert(Archive(writer, [("summary operation", 0, 15), .. words]), LegacyConvertMode.Upgrade, Stamp);
            return ReportDocument.Open(upgrade.Bytes).Layout.Sections.SelectMany(s => s.Objects)
                .Single(o => o.Kind == "Text" && o.Text.StartsWith("Total", StringComparison.Ordinal)).Color;
        }
        // A stored colour is 0x00BBGGRR: 0x0000FF is red, 0xFF0000 blue.
        var red = ("grossText value colour", 0, (ushort)0x00ff);
        var blue = ("grossText colour", 2, (ushort)0x00ff);
        Assert.Equal(Colour(), Colour(red));
        Assert.Equal("#0000FF", Colour(blue));
        Assert.Equal("#0000FF", Colour(blue, red));
    }

    [Fact]
    public void AFormatReferenceToALeftOutSummaryCannotUpgradeSilently()
    {
        var writer = new LegacyArchiveWriter { SumGross = true, SummaryTarget = "amount" };
        writer.Contents();
        var archive = Archive(writer, ("summary operation", 0, 15), ("number numeric settings", 4, writer.FieldId("grossSum")));
        Assert.Contains(LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp).Losses, l => l.Kind == "UnresolvedFormat");
    }

    private static readonly string NthLargest = LegacyFieldManagerWriter.SummaryPrefix(15) + "Orders.Amount";

    [Fact]
    public async Task ADescendingRecordSortPrintsDescending()
    {
        var upgrade = LegacyConverter.Convert(Archive(new LegacyArchiveWriter(), ("sort order", 1)), LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(upgrade.Losses);
        Assert.Equal(["42 88", "10 55", "7 20"], Lines(await PrintedReport.RenderAsync(upgrade.Bytes, Orders))[^4..^1]);
    }

    // Crystal 8.5 search formulas find records in the preview. They never select rows.
    [Fact]
    public async Task SearchFormulasNeverSelectRows()
    {
        var archive = new LegacyArchiveWriter(recordSearch: "{Orders.Customer} = 42", groupSearch: "False").Report();
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Equal([
            "The converted report omits the search formula 'Record Search'. It found records in the Crystal 8.5 preview " +
                "and never selected rows. Its text: {Orders.Customer} = 42",
            "The converted report omits the search formula 'Group Search'. It found records in the Crystal 8.5 preview " +
                "and never selected rows. Its text: False"
        ], upgrade.Losses.Where(l => l.Kind == "SearchFormula").Select(l => l.Message));
        // The fixture has no group, so the print alone cannot show a group selection.
        var selections = ReportDocument.Open(upgrade.Bytes).Layout.Selections;
        Assert.Equal(("{Orders.Customer} > 0", ""), (selections.Record, selections.Group));
        Assert.Equal(["7 20", "10 55", "42 88"], Lines(await PrintedReport.RenderAsync(upgrade.Bytes, Orders))[2..^1]);
    }

    // A number prompt with a stored default of 10 selects the rows by {?Minimum}.
    [Fact]
    public async Task APromptKeepsItsDefaultAndTheAnswerSelectsTheRows()
    {
        var archive = new LegacyArchiveWriter { PromptMinimum = 10, RecordSelection = "{Orders.Customer} >= {?Minimum}" }.Report();
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, Stamp);
        Assert.Empty(upgrade.Losses);
        var parameter = Assert.Single(ReportDocument.Open(upgrade.Bytes).Layout.ParameterDefinitions!).Definition;
        Assert.Equal(("Minimum", "Number", "10", false), (parameter.Name, parameter.Type, parameter.DefaultValue, parameter.Optional));
        Assert.Equal("10", Assert.Single(parameter.Values).Value);

        Assert.Equal(["10 55", "42 88"], Lines(await Print(new { rows = Orders, parameters = new { Minimum = 10 } }))[2..^1]);
        Assert.Equal(["42 88"], Lines(await Print(new { rows = Orders, parameters = new { Minimum = 42 } }))[2..^1]);
        // Without an answer the print says so. Which rows Crystal would print then is unmeasured.
        Assert.Contains((await Print(new { rows = Orders })).Warnings,
            w => w.Contains("'Minimum' is required and was not supplied", StringComparison.Ordinal));

        Task<PrintedReport> Print(object input) => PrintedReport.RenderAsync(upgrade.Bytes, JsonSerializer.SerializeToElement(input));
    }

    // The upstream parser reads the links of each upgraded copy, and they must match the links
    // that Crystal Reports for Visual Studio SP40 read from the original (expected.json).
    [Fact]
    public void EveryUpgradedCopyKeepsTheLinksCrystalReadFromTheOriginal()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Corpus, "manifest.json")));
        using var facts = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Corpus, "expected.json")));
        var expected = facts.RootElement.EnumerateArray().ToDictionary(x => x.GetProperty("id").GetString()!);
        int count = 0;
        foreach (var entry in manifest.RootElement.GetProperty("reports").EnumerateArray())
        {
            string id = entry.GetProperty("id").GetString()!;
            byte[] original = File.ReadAllBytes(Path.Combine(Corpus, id + ".rpt"));
            var upgrade = LegacyConverter.Convert(original, LegacyConvertMode.Upgrade, Stamp);
            var lines = new List<string>();
            var links = Links(upgrade.Bytes);
            // One record per key; the keys of one link are adjacent.
            for (int i = 0; i < links.Length;)
            {
                var first = links[i];
                var keys = new List<string>();
                for (; i < links.Length && links[i].SourceTable == first.SourceTable && links[i].TargetTable == first.TargetTable; i++)
                {
                    Assert.Equal(first.JoinType, links[i].JoinType);
                    Assert.Equal(LinkOperator.Equal, links[i].Operator);
                    keys.Add(Hash(links[i].SourceColumn) + "=" + Hash(links[i].TargetColumn));
                }
                string join = first.JoinType switch
                {
                    TableJoinType.Inner => "Equal",
                    TableJoinType.LeftOuter => "LeftOuter",
                    _ => throw new InvalidDataException(id + " has an unexpected join.")
                };
                lines.Add(string.Join('|', Hash(first.SourceTable), Hash(first.TargetTable), join, string.Join('|', keys)));
                count += keys.Count;
            }
            Assert.True(expected[id].GetProperty("links").GetString() == Hash(string.Join('\n', lines.Order(StringComparer.Ordinal))),
                id + ": the upgraded copy's links differ from Crystal's reading of the original.");
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(Corpus, id + ".rpt")));
        }
        Assert.Equal(65, count);
    }

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
