using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// The title, author and comments of a report are in the file's summary information. A damaged one must not stop the report.
public sealed class FilePropertyTests
{
    private const string StreamName = "\u0005SummaryInformation";
    private const string TitleGone = "Report Title prints nothing: it cannot be read in the file's properties.";
    private const string AuthorGone = "File Author prints nothing: it cannot be read in the file's properties.";
    private const string CommentsGone = "Report Comments prints nothing: it cannot be read in the file's properties.";
    private static readonly string[] AllGone = [TitleGone, AuthorGone, CommentsGone];

    public static TheoryData<string, bool, string> Damages()
    {
        var cases = new TheoryData<string, bool, string>();
        foreach (var (damage, seen) in new[]
        {
            ("no properties at all", "||"), ("an empty stream", "||"),
            ("nothing but noise", "TAC"), ("another set", "TAC"), ("more properties than the stream holds", "TAC"),
            ("a title at an offset before the stream", "T|Ada Berg|Second print"), ("a title at an offset after the stream", "T|Ada Berg|Second print"),
            ("a title that is longer than the stream", "T|Ada Berg|Second print"), ("a control character in the title", "T|Ada Berg|Second print"),
            ("a control character in the comments", "Crew list|Ada Berg|C"), ("a number for an author", "Crew list|A|Second print"),
            ("an old title after the end of the set", "T|Ada Berg|Second print"), ("a set of four bytes", "TAC"),
            ("a stream longer than the file", "TAC"), ("a stream that starts nowhere", "TAC"), ("a stream that ends too soon", "TAC"), ("a folder", "TAC")
        })
        {
            cases.Add(damage, false, seen);
            cases.Add(damage, true, seen);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Damages))]
    public async Task ADamagedPropertyPrintsNothingAndSaysSoWhereItIsShown(string damage, bool inText, string expected)
    {
        // T, A and C stand for what cannot be read.
        string[] values = expected.Contains('|') ? expected.Split('|') : ["T", "A", "C"];
        byte[] report = Damage(Shown(inText).SaveDesign(new()), damage);
        var print = await PrintedReport.RenderAsync(report, Rows);
        string text = Text(print);
        Assert.Contains("K7", text);
        Assert.Equal(AllGone.Where((_, i) => values[i] is "T" or "A" or "C").Order(), print.Warnings.Order());
        // A text prints its brackets around nothing.
        foreach (string value in values.Where(v => v.Length > 1)) Assert.Contains(inText ? $"[{value}]" : value, text);
        Assert.Equal(inText ? values.Count(v => v.Length < 2) : 0, text.Split("[]").Length - 1);

        // No warning about what the page does not show.
        Assert.Empty((await PrintedReport.RenderAsync(Damage(Plain.SaveDesign(new()), damage), Rows)).Warnings);

        // An edit and a save keep the damaged properties as they are.
        byte[] saved = ReportDocument.Open(ReportDocument.Open(report).SetScript(new("", "Added", "Crystal", "Number", "12"))).SaveDesign(new());
        Assert.NotEqual(report, saved);
        Assert.Equal(Stored(report), Stored(saved));
    }

    [Theory]
    [InlineData(1200, "Übersicht – Größe „neu“")]
    [InlineData(65001, "Übersicht – Größe „neu“")]
    [InlineData(1252, "Übersicht – Größe „neu“")]
    [InlineData(1250, "Płatność ździebło")]
    [InlineData(1251, "Отчёт за год")]
    [InlineData(null, "Übersicht – Größe „neu“")]
    public async Task TheTextsAreReadInTheirCodePage(int? page, string value)
    {
        var encoding = page is { } known ? CodePagesEncodingProvider.Instance.GetEncoding(known) ?? Encoding.GetEncoding(known) : Encoding.GetEncoding("utf-16");
        byte[] Text(int id) => page == null ? Wide(value + id) : Narrow(encoding.GetBytes(value + id + "\0"));
        byte[] report = Write(Shown(false).SaveDesign(new()), Set(page, (2, Text(2)), (4, Text(4)), (6, Text(6))));
        var print = await PrintedReport.RenderAsync(report, Rows);
        Assert.Empty(print.Warnings);
        foreach (int id in new[] { 2, 4, 6 }) Assert.Contains(value + id, FilePropertyTests.Text(print));
    }

    // Some writers store ANSI text and name UTF-8. The parser read such a title as Latin-1.
    [Fact]
    public async Task ATextThatIsNotInTheCodePageOfItsSetIsReadAsAnsi()
    {
        byte[] report = Write(Shown(false).SaveDesign(new()), Set(65001, (2, Narrow(Encoding.Latin1.GetBytes("Månedsrapport\0")))));
        var print = await PrintedReport.RenderAsync(report, Rows);
        Assert.Empty(print.Warnings);
        Assert.Contains("Månedsrapport", Text(print));
    }

    [Fact]
    public async Task ALongTitleAndCommentPrint()
    {
        string title = string.Join(" ", Enumerable.Range(100, 200)), comments = string.Join(" ", Enumerable.Range(400, 200));
        byte[] report = Write(Shown(false).SaveDesign(new()), Set(1252, (2, Narrow(Encoding.Latin1.GetBytes(title + "\0"))), (6, Wide(comments))));
        var print = await PrintedReport.RenderAsync(report, Rows);
        Assert.Empty(print.Warnings);
        Assert.Contains("100 101 102", Text(print));
        Assert.Contains("400 401 402", Text(print));
    }

    // A subreport has its own name for a title. Only the main report has the file's.
    [Fact]
    public async Task ASubreportDoesNotWarnForTheMainReportsTitle()
    {
        byte[] child = Shown(true).SaveDesign(new());
        byte[] report = Plain.InsertControl(new("", Section(Plain, "Report footer"), "Subreport", "Inner", new(0, 0, 9000, 1200)) { Report = child, ReportName = "Inner.rpt" });
        var data = JsonSerializer.SerializeToElement(new { rows = RowList, subreports = new Dictionary<string, object> { ["Inner"] = RowList } });
        var print = await PrintedReport.RenderAsync(Damage(report, "nothing but noise"), data);
        Assert.DoesNotContain(TitleGone, print.Warnings);
        Assert.DoesNotContain(CommentsGone, print.Warnings);
    }

    [Theory]
    [InlineData("a stream that starts nowhere", false)]
    [InlineData("nothing but noise", true)]
    public void AnUpgradeOfACrystal85ReportKeepsWhatItCanReadAndNamesTheRest(string damage, bool kept)
    {
        byte[] original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Legacy85Upgrade.rpt"));
        byte[] report = Damage(original, damage);
        Assert.NotNull(ReportDocument.Open(report).Layout.LegacyArchive);
        int losses = LegacyConverter.Convert(original, LegacyConvertMode.Upgrade).Losses.Count;
        var upgrade = LegacyConverter.Convert(report, LegacyConvertMode.Upgrade);
        Assert.Equal(kept ? losses : losses + 1, upgrade.Losses.Count);
        Assert.Equal(!kept, upgrade.Losses.Any(l => l.Message.StartsWith("The file's properties", StringComparison.Ordinal)));
        using var root = RootStorage.Open(new MemoryStream(upgrade.Bytes));
        Assert.Equal(kept, root.ContainsEntry(StreamName));
    }

    private static readonly ReportDocument Plain = Place(Open(ReportDocument.CreateFromTable("Crew",
        [new("Name", TableColumnType.Text), new("Key", TableColumnType.Text), new("Units", TableColumnType.Number)])), "Details", "KeyField", "Crew.Key", null, 9000);

    private static readonly object[] RowList = [new Dictionary<string, object> { ["Crew.Name"] = "A", ["Crew.Key"] = "K7", ["Crew.Units"] = 1 }];
    private static JsonElement Rows => JsonSerializer.SerializeToElement(new { rows = RowList });

    private static ReportDocument Shown(bool inText)
    {
        var doc = Plain;
        foreach (var (name, i) in new[] { "Report Title", "File Author", "Report Comments" }.Select((n, i) => (n, i)))
        {
            var bounds = new ObjectBounds(0, i * 300, 8000, 260);
            doc = Open(doc.InsertControl(inText ? new("", Section(doc, "Report header"), "Text", $"Shown{i}", bounds, "[{" + name + "}]")
                : new("", Section(doc, "Report header"), "Field", $"Shown{i}", bounds) { BindingKind = "Special", Binding = name }));
        }
        return doc;
    }

    private static string Text(PrintedReport print) => string.Join("\n", Enumerable.Range(1, PrintedReport.ReadPage(print.Pdf, 1).Count).Select(n => PrintedReport.ReadPage(print.Pdf, n).Text));

    private static byte[] Int(int value) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, value); return b; }
    private static byte[] Padded(byte[] text) => [.. text, .. new byte[(4 - text.Length % 4) % 4]];
    private static byte[] Narrow(byte[] text) => [.. Int(30), .. Int(text.Length), .. Padded(text)];
    private static byte[] Wide(string text) => [.. Int(31), .. Int(text.Length + 1), .. Padded(Encoding.Unicode.GetBytes(text + "\0"))];

    private static byte[] Set(int? page, params (int Id, byte[] Value)[] values)
    {
        if (page is { } known) values = [(1, [.. Int(2), .. Int(known)]), .. values];
        int at = 8 + 8 * values.Length;
        var directory = new List<byte>();
        foreach (var (id, value) in values)
        {
            directory.AddRange([.. Int(id), .. Int(at)]);
            at += value.Length;
        }
        return [0xfe, 0xff, .. new byte[22], .. Int(1), .. new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9").ToByteArray(), .. Int(48),
            .. Int(at), .. Int(values.Length), .. directory, .. values.SelectMany(v => v.Value)];
    }

    private static byte[] Damage(byte[] report, string damage)
    {
        byte[] Ansi(string text) => Narrow(Encoding.Latin1.GetBytes(text));
        byte[] set = Set(1252, (2, Ansi("Crew list\0")), (4, Ansi("Ada Berg\0")), (6, Ansi("Second print\0")));
        // The set has four entries of 8 bytes from 56 on: the code page, the title, the author and the comments.
        switch (damage)
        {
            case "an empty stream": return Write(report, []);
            case "nothing but noise": return Write(report, [.. Enumerable.Range(0, 200).Select(i => (byte)(i * 37 + 11))]);
            case "another set": set[28] ^= 1; break;
            case "more properties than the stream holds": Int(100000).CopyTo(set, 52); break;
            case "a title at an offset before the stream": Int(-200).CopyTo(set, 68); break;
            case "a title at an offset after the stream": Int(set.Length).CopyTo(set, 68); break;
            case "a title that is longer than the stream": Int(9999).CopyTo(set, 48 + BinaryPrimitives.ReadInt32LittleEndian(set.AsSpan(68)) + 4); break;
            case "a set of four bytes": Int(4).CopyTo(set, 48); break;
            case "an old title after the end of the set": Int(set.Length - 48).CopyTo(set, 68); set = [.. set, .. Ansi("Old list\0")]; break;
            case "a control character in the title": set[48 + BinaryPrimitives.ReadInt32LittleEndian(set.AsSpan(68)) + 11] = 2; break;
            case "a control character in the comments": set = Set(1252, (2, Ansi("Crew list\0")), (4, Ansi("Ada Berg\0")), (6, Wide("Second\u0002print"))); break;
            case "a number for an author": Int(3).CopyTo(set, 48 + BinaryPrimitives.ReadInt32LittleEndian(set.AsSpan(76))); break;
        }
        report = Write(report, set);
        switch (damage)
        {
            case "no properties at all":
            case "a folder":
                using (var file = new MemoryStream())
                {
                    file.Write(report); file.Position = 0;
                    using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
                    {
                        root.Delete(StreamName);
                        if (damage == "a folder") root.CreateStorage(StreamName);
                    }
                    return file.ToArray();
                }
            // Bytes 116 and 120 of a directory entry are the first sector and the length.
            case "a stream that starts nowhere": Int(0x00fffff0).CopyTo(report, Entry(report) + 116); break;
            case "a stream longer than the file": Int(0x7ffffff0).CopyTo(report, Entry(report) + 120); break;
            case "a stream that ends too soon": Int(3000).CopyTo(report, Entry(report) + 120); break;
        }
        return report;
    }

    private static byte[] Write(byte[] report, byte[] set)
    {
        using var file = new MemoryStream();
        file.Write(report); file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        {
            using var stream = root.TryOpenStream(StreamName, out var existing) ? existing : root.CreateStream(StreamName);
            stream.SetLength(set.Length); stream.Position = 0; stream.Write(set);
        }
        return file.ToArray();
    }

    private static int Entry(byte[] report) => report.AsSpan().IndexOf(Encoding.Unicode.GetBytes(StreamName + "\0"));

    // The directory entry without its links to its neighbours, and the content where it has one.
    private static string Stored(byte[] report)
    {
        int entry = Entry(report);
        if (entry < 0) return "none";
        string text = Convert.ToHexString(report.AsSpan(entry + 116, 8));
        try
        {
            using var root = RootStorage.Open(new MemoryStream(report));
            using var stream = root.OpenStream(StreamName);
            var data = new byte[Math.Min(stream.Length, report.Length)];
            stream.ReadExactly(data);
            // The sector of a whole stream may move. Its bytes may not change.
            return text[8..] + Convert.ToHexString(data);
        }
        catch (Exception ex) when (ex is IOException or FormatException or ArgumentException) { return text; }
    }
}
