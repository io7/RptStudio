using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class ConverterTests
{
    private static readonly string DirectoryName = Path.Combine(AppContext.BaseDirectory, "legacy85");
    private static readonly HashSet<string> PlaceholderReports = ["GR01", "GR02", "GR03", "NF04"];
    private static readonly DateTime FixedStamp = new(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void EveryCorpusReportConvertsAndPassesStructuralValidators()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(DirectoryName, "manifest.json")));
        int total = 0;
        var unresolved = new List<string>();
        foreach (var entry in manifest.RootElement.GetProperty("reports").EnumerateArray())
        {
            string id = entry.GetProperty("id").GetString()!;
            byte[] original = File.ReadAllBytes(Path.Combine(DirectoryName, id + ".rpt"));

            var display = LegacyConverter.Convert(original, LegacyConvertMode.Display, FixedStamp);
            var displayAgain = LegacyConverter.Convert(original, LegacyConvertMode.Display, FixedStamp);

            // Determinism: identical inputs and savedAt produce byte-identical outputs.
            Assert.Equal(display.Bytes, displayAgain.Bytes);

            // A position-only match cannot prove which target column the report used.
            var upgrade = LegacyConverter.Convert(original, LegacyConvertMode.Upgrade, FixedStamp);
            int inferredKeys = id == "IN01" ? 2 : 0;
            if (display.Notices.Any(n => n.Kind == "UnresolvedFormat")) unresolved.Add(id);
            Assert.Equal(inferredKeys, display.Notices.Count(n => n.Kind == "InferredLink"));
            Assert.Equal(inferredKeys, upgrade.Losses.Count(l => l.Kind == "InferredLink"));
            if (PlaceholderReports.Contains(id))
            {
                Assert.False(display.Lossless);
                Assert.Single(display.Placeholders);
                Assert.Equal(id == "NF04" ? "Cross-tab" : "Chart", display.Placeholders[0].Kind);
                Assert.Equal("ReportFooterSection1", display.Placeholders[0].SectionName);
                Assert.False(upgrade.Lossless);
                Assert.NotEmpty(upgrade.Losses);
            }
            else
            {
                Assert.Empty(display.Placeholders);
                Assert.Equal(inferredKeys == 0, upgrade.Lossless);
                Assert.All(upgrade.Losses, l => Assert.Equal("InferredLink", l.Kind));
            }

            // Open with ReportDocument and verify no-op SaveDesign is byte-identical.
            var doc = ReportDocument.Open(display.Bytes);
            Assert.Null(doc.Layout.LegacyArchive);
            Assert.NotEmpty(doc.Layout.Sections);
            Assert.Equal(display.Bytes, doc.SaveDesign(new()));

            // Strict editing capability validators (G5): NativeGroupInsertion, NativeGroupSummary, NativeParameterRecord.
            Assert.NotEmpty(doc.Layout.GroupFields);
            if (doc.Layout.Groups.Count > 0)
                Assert.NotEmpty(doc.Layout.SummarySources);
            foreach (var p in doc.Layout.ParameterDefinitions ?? [])
            {
                Assert.True(p.CanEdit, $"{id}: parameter {p.Definition.Name} should be editable ({p.ReadOnlyReason})");
                Assert.Null(p.ReadOnlyReason);
            }

            // Verify raw OLE streams, non-degenerate IVs, TSLV framing, font triples, and native pools.
            using var ms = new MemoryStream(display.Bytes, writable: false);
            using var root = RootStorage.Open(ms);
            byte[] contentsEnv = ReadStream(root, "Contents");
            byte[] qeEnv = ReadStream(root, "QESession");
            byte[]? pmStream = root.TryOpenStream("PromptManager", out var pm) ? ReadAndDispose(pm) : null;

            AssertNonDegenerateIv(contentsEnv.AsSpan(16, 16));
            AssertNonDegenerateIv(qeEnv.AsSpan(22, 16));

            byte[] payload = ContentsCodec.Decode(contentsEnv);
            TextRecord.ValidateFrames(payload);
            var records = TslvReader.ReadAll(payload);

            // Every 257/8/258 font triple must keep 258.
            for (int i = 0; i < records.Count; i++)
            {
                if (records[i].Tag != 257) continue;
                Assert.True(i + 2 < records.Count && records[i + 1].Tag == 8 && records[i + 2].Tag == 258,
                    $"{id}: broken font triple at record {i}");
            }

            // Zero chart (180) or cross-tab (167) records in converted bytes.
            Assert.DoesNotContain(records, r => r.Tag is 167 or 180);

            // Field pool census consistency across all pools.
            var pool = Assert.IsType<NativeFieldPool>(NativeFieldPool.Locate(payload, records));
            foreach (var kind in new[] { NativeFieldPool.Database, NativeFieldPool.Formula, NativeFieldPool.Special,
                NativeFieldPool.Summary, NativeFieldPool.GroupName, NativeFieldPool.Parameter, NativeFieldPool.RunningTotal })
            {
                Assert.True(pool.Consistent(kind), $"{id}: inconsistent pool tag {kind.Tag}");
            }

            // NativeSection, ControlRecord, and NativePromptManager validators.
            var sections = NativeSection.Read(payload, records);
            Assert.Equal(doc.Layout.Sections.Count, sections.Count);
            var controls = ControlRecord.Read(payload, records, "");
            Assert.Equal(doc.Layout.Sections.Sum(s => s.Objects.Count), controls.Count);
            var promptManager = NativePromptManager.Read(payload, records, pmStream, out string? pmProblem);
            Assert.Null(pmProblem);
            Assert.NotNull(promptManager);

            // Every formula in the converted report parses cleanly (U5).
            var nonEmptyFormulas = doc.Layout.Formulas.Values
                .Where(f => !string.IsNullOrWhiteSpace(f.Text))
                .ToArray();
            if (nonEmptyFormulas.Length > 0)
            {
                var checks = FormulaEngine.CheckFormulas(nonEmptyFormulas);
                foreach (var check in checks)
                    Assert.Null(check.Error);
            }

            total++;
        }
        Assert.Equal(23, total);
        Assert.Empty(unresolved);
    }

    [Fact]
    public void ConvertedReportSupportsNativeLabelEditRoundTrip()
    {
        byte[] original = File.ReadAllBytes(Path.Combine(DirectoryName, "IN01.rpt"));
        var converted = LegacyConverter.Convert(original, LegacyConvertMode.Upgrade, FixedStamp);
        var doc = ReportDocument.Open(converted.Bytes);

        var textObj = doc.Layout.Sections
            .SelectMany(s => s.Objects)
            .First(o => o.Kind == "Text" && o.Editable);

        byte[] editedBytes = doc.SaveDesign(new() { Labels = { [textObj.Id] = "Updated heading" } });
        var reopened = ReportDocument.Open(editedBytes);
        var updatedObj = reopened.Layout.Sections
            .SelectMany(s => s.Objects)
            .Single(o => o.Id == textObj.Id);
        Assert.Equal("Updated heading", updatedObj.Text);
    }

    [Fact]
    public void SummaryReferencesUseTheNativeNamesForAllEditableOperations()
    {
        foreach (var function in GroupSummaryFunction.All)
            Assert.Equal(function.Prefix + " of ", LegacyFieldManagerWriter.SummaryPrefix(function.Operation));
        Assert.Throws<InvalidDataException>(() => LegacyFieldManagerWriter.SummaryPrefix(999));
    }

    [Theory]
    [InlineData(500, 0)]
    [InlineData(0, 150)]
    [InlineData(500, 150)]
    public void HeaderLinesEndInTheirOwnPrintedSectionWithTheirOriginalDimensions(int width, int height)
    {
        byte[] archive = new LegacyArchiveWriter(grouped: true, groupOrder: true) { HeaderLine = (width, height) }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, FixedStamp);
        var header = ReportDocument.Open(result.Bytes).Layout.Sections[0];
        var line = Assert.Single(header.Objects, o => o.Kind == "Line");
        Assert.Null(line.Stroke!.EndSection);
        Assert.Equal(new ObjectBounds(120, 20, width, height), line.Bounds);
        Assert.Equal(width != 0 && height != 0, line.IsDiagonal);
    }

    [Fact]
    public void PreservesTheLargestEditableLeftCoordinate()
    {
        byte[] archive = new LegacyArchiveWriter { TitleLeft = 32767 }.Report();
        var result = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, FixedStamp);
        var title = Assert.Single(ReportDocument.Open(result.Bytes).Layout.Sections[0].Objects);
        Assert.Equal(32767, title.Bounds.Left);
        Assert.Equal(20, title.Bounds.Top);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(32768)]
    [InlineData(70000)]
    public void RejectsPositionsOutsideTheNativeEditorsRange(int left)
    {
        byte[] archive = new LegacyArchiveWriter { TitleLeft = left }.Report();
        Assert.Throws<InvalidDataException>(() => LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, FixedStamp));
    }

    [Theory]
    [InlineData("")]
    [InlineData("A\0B")]
    [InlineData("West")]
    public void ReportsUnrepresentableStringDefaultsAndKeepsThePromptEditable(string text)
    {
        byte[] archive = new LegacyArchiveWriter { PromptDefault = text }.Report();
        var display = LegacyConverter.Convert(archive, LegacyConvertMode.Display, FixedStamp);
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, FixedStamp);
        bool supported = text == "West";
        Assert.Equal(!supported, display.Notices.Any(n => n.Kind == "ParameterDefault"));
        Assert.Equal(!supported, upgrade.Losses.Any(l => l.Kind == "ParameterDefault"));
        var prompt = Assert.Single(ReportDocument.Open(upgrade.Bytes).Layout.ParameterDefinitions!);
        Assert.True(prompt.CanEdit, prompt.ReadOnlyReason);
        Assert.Equal(supported ? text : null, prompt.Definition.DefaultValue);
    }

    [Fact]
    public void ReportsEachOmittedSearchFormulaWithoutCertifyingDisplayForUpgrade()
    {
        byte[] archive = new LegacyArchiveWriter(recordSearch: "True", groupSearch: "False").Report();
        var display = LegacyConverter.Convert(archive, LegacyConvertMode.Display, FixedStamp);
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, FixedStamp);

        Assert.Equal(2, display.Notices.Count(n => n.Kind == "SearchFormula"));
        Assert.Empty(display.Losses);
        Assert.False(display.Lossless);
        Assert.Equal(2, upgrade.Losses.Count(l => l.Kind == "SearchFormula"));
        Assert.False(upgrade.Lossless);
        Assert.Equal(display.Bytes, upgrade.Bytes);
    }

    [Fact]
    public void NonDivisibleTextFontSizeReportsLossInUpgradeModeAndNoticeInDisplayMode()
    {
        var writer = new LegacyArchiveWriter(grouped: false, secondSource: false, wide: false);
        byte[] contents = writer.Contents();
        // Change the synthetic title text font twips from 200 to 185 (185 * 9 = 1665, not divisible by 10).
        int twipsOffset = writer.Positions["title font"] + 17;
        BinaryPrimitives.WriteInt32LittleEndian(contents.AsSpan(twipsOffset), 185);

        using var file = new MemoryStream();
        using (var storage = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            using (var c = storage.CreateStream("Contents")) c.Write(contents);
            using (var d = storage.CreateStream("Database (TLV)")) d.Write(writer.Database());
            storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
        }
        byte[] archive = file.ToArray();

        var display = LegacyConverter.Convert(archive, LegacyConvertMode.Display, FixedStamp);
        Assert.Contains(display.Notices, n => n.Kind == "FontSize");
        Assert.Empty(display.Losses);

        var doc = ReportDocument.Open(display.Bytes);
        var titleObj = doc.Layout.Sections
            .SelectMany(s => s.Objects)
            .First(o => o.Kind == "Text");
        // Rounded twips: (185 * 9 + 5) / 10 = 167 -> 8.35 pt, floor whole-point byte = 8.
        Assert.Equal(8.35, titleObj.FontSize);

        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, FixedStamp);
        Assert.False(upgrade.Lossless);
        Assert.Contains(upgrade.Losses, l => l.Kind == "FontSize");
    }

    [Fact]
    public void RejectsModernReportAndNonEmptyAuxiliarySectionStreams()
    {
        // Modern Schema-7 report is rejected by LegacyConverter.
        byte[] blank = ReportDocument.CreateBlank();
        Assert.Throws<InvalidDataException>(() => LegacyConverter.Convert(blank));

        // 8.5 report with non-empty auxiliary Contents SS stream is rejected.
        var writer = new LegacyArchiveWriter(grouped: false);
        byte[] archive = writer.Report(extraData: true);
        Assert.Throws<InvalidDataException>(() => LegacyConverter.Convert(archive));
    }

    [Fact]
    public void PreservesMonthlyGroupIntervalCustomMarginsFontColorAndPromptGroupUri()
    {
        // 1. GR02 has a monthly date group (condition = 4, ascending).
        byte[] gr02 = File.ReadAllBytes(Path.Combine(DirectoryName, "GR02.rpt"));
        var gr02Converted = LegacyConverter.Convert(gr02, LegacyConvertMode.Display, FixedStamp);
        var gr02Doc = ReportDocument.Open(gr02Converted.Bytes);
        var group = Assert.Single(gr02Doc.Layout.Groups);
        Assert.Equal("Ascending", group.Order);
        Assert.Equal("Monthly", group.Interval);

        // 2. PromptGroupRef in PromptManager carries the crobj:// prefix.
        byte[] in01 = File.ReadAllBytes(Path.Combine(DirectoryName, "IN01.rpt"));
        var in01Converted = LegacyConverter.Convert(in01, LegacyConvertMode.Display, FixedStamp);
        using (var ms = new MemoryStream(in01Converted.Bytes, writable: false))
        using (var root = RootStorage.Open(ms))
        {
            byte[] payload = ContentsCodec.Decode(ReadStream(root, "Contents"));
            var records = TslvReader.ReadAll(payload);
            byte[] pmBytes = ReadStream(root, "PromptManager");
            var pm = Assert.IsType<NativePromptManager>(NativePromptManager.Read(payload, records, pmBytes, out string? err));
            Assert.Null(err);
            var paramRec = Assert.IsType<NativeParameterRecord>(NativeParameterRecord.Read(records.First(r => r.Tag == 122)));
            var entry = Assert.IsType<NativePromptManager.Entry>(pm.Find(paramRec.Link));
            Assert.StartsWith("crobj://{", entry.GroupId, StringComparison.Ordinal);
        }

        // 3. Distinct custom margins and a colored font (Win32 COLORREF 0x000000FF = #FF0000) survive conversion.
        var writer = new LegacyArchiveWriter(grouped: false);
        byte[] contents = writer.Contents();
        // Color u32 lies immediately after weight (twips at +17..21, unk +21..25, flags +25..29, weight +29..33 -> color at +33).
        int colorOffset = writer.Positions["title font"] + 33;
        BinaryPrimitives.WriteUInt32LittleEndian(contents.AsSpan(colorOffset), 0x000000ff);
        int[] margins = [360, 720, 900, 1440];
        for (int i = 0; i < margins.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(contents.AsSpan(writer.Positions["margins"] + 4 * i), margins[i]);
        using var synthStream = new MemoryStream();
        using (var storage = RootStorage.Create(synthStream, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            using (var c = storage.CreateStream("Contents")) c.Write(contents);
            using (var d = storage.CreateStream("Database (TLV)")) d.Write(writer.Database());
            storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
        }
        var synthConv = LegacyConverter.Convert(synthStream.ToArray(), LegacyConvertMode.Upgrade, FixedStamp);
        Assert.True(synthConv.Lossless);
        using (var ms = new MemoryStream(synthConv.Bytes, writable: false))
        using (var root = RootStorage.Open(ms))
        {
            byte[] payload = ContentsCodec.Decode(ReadStream(root, "Contents"));
            var r102 = Assert.Single(TslvReader.ReadAll(payload), r => r.Tag == 102);
            for (int i = 0; i < 4; i++)
                Assert.Equal(margins[i], BinaryPrimitives.ReadInt32BigEndian(r102.Data.AsSpan(3 + i * 4, 4)));
        }
        var synthDoc = ReportDocument.Open(synthConv.Bytes);
        Assert.Equal(12240 - margins[0] - margins[1], synthDoc.Layout.WidthTwips);
        var titleObj = synthDoc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.Kind == "Text");
        Assert.Equal("#FF0000", titleObj.Color);

        // 4. Unrecognized paper code reports a problem rather than silently falling back.
        Assert.Equal((15840, 24480, null), LegacyRecords.ResolvePageSize([0, 0, 1, 3])); // Tabloid portrait
        var unknownPaper = LegacyRecords.ResolvePageSize([0, 0, 1, 999]);
        Assert.NotNull(unknownPaper.Problem);
    }

    [Fact]
    public void HandlesSmallPaperSizesAndReportsBothUnknownPrinterSettings()
    {
        Assert.Equal((12240, 15840, null), LegacyRecords.ResolvePageSize([0, 0, 1, 2]));
        Assert.Equal((16838, 11906, null), LegacyRecords.ResolvePageSize([0, 0, 2, 10]));
        var unknown = LegacyRecords.ResolvePageSize([0, 0, 99, 999]);
        Assert.Contains("paper code 999", unknown.Problem);
        Assert.Contains("orientation code 99", unknown.Problem);
    }

    [Theory]
    [InlineData("sort order", 0)]
    [InlineData("group condition", 0)]
    [InlineData("group condition", 2)]
    [InlineData("group condition", 4)]
    public void RejectsWordsTooWideForTheNativeSortAndGroupRecords(string position, int offset)
    {
        var archive = WithWord(position, offset, 256);
        var error = Assert.Throws<InvalidDataException>(() => LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, FixedStamp));
        Assert.Contains("byte", error.Message);
    }

    [Theory]
    [InlineData(0, 1, "Ascending", true)]
    [InlineData(1, 0, "Descending", true)]
    [InlineData(1, 1, "Descending", false)]
    [InlineData(2, 2, "OriginalOrder", false)]
    [InlineData(3, 3, "Ascending", true)]
    public void PreservesRepresentableGroupOrdersAndReportsUncertainMappings(
        ushort first, ushort second, string order, bool needsReview)
    {
        var archive = WithWord("group condition", 2, first, second);
        var display = LegacyConverter.Convert(archive, LegacyConvertMode.Display, FixedStamp);
        Assert.Equal(needsReview, display.Notices.Any(n => n.Kind == "GroupOrder"));
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, FixedStamp);
        Assert.Equal(needsReview, upgrade.Losses.Any(l => l.Kind == "GroupOrder"));
        Assert.Equal(order, Assert.Single(ReportDocument.Open(upgrade.Bytes).Layout.Groups).Order);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void UnsupportedRecordOrderHasAnExplicitFallback(ushort order)
    {
        var archive = WithWord("sort order", 0, order);
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, FixedStamp);
        Assert.Contains(upgrade.Losses, l => l.Kind == "SortOrder");
        using var file = new MemoryStream(upgrade.Bytes);
        using var root = RootStorage.Open(file);
        var records = TslvReader.ReadAll(ContentsCodec.Decode(ReadStream(root, "Contents")));
        Assert.Equal(0, Assert.Single(records, r => r.Tag == 41).Data[^1]);
    }

    [Fact]
    public void UnresolvedFormatReferenceProducesANoticeWithoutGuessingTheFormula()
    {
        var archive = WithWord("number numeric settings", 4, 60000);
        var display = LegacyConverter.Convert(archive, LegacyConvertMode.Display, FixedStamp);
        Assert.Single(display.Notices, n => n.Kind == "UnresolvedFormat");
        Assert.NotEmpty(ReportDocument.Open(display.Bytes).Layout.Sections);
    }

    [Fact]
    public void AFormatReferenceToAnOrdinaryFormulaCannotUpgradeSilently()
    {
        var writer = new LegacyArchiveWriter(grouped: true, groupOrder: true);
        writer.Contents();
        var archive = WithWord("number numeric settings", 4, writer.FieldId("total"), writer: writer);
        var upgrade = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade, FixedStamp);
        Assert.Contains(upgrade.Losses, l => l.Kind == "UnresolvedFormat");
    }

    private static byte[] WithWord(string position, int offset, ushort value,
        ushort? next = null, LegacyArchiveWriter? writer = null)
    {
        writer ??= new LegacyArchiveWriter(grouped: true, groupOrder: true);
        byte[] contents = writer.Contents();
        BinaryPrimitives.WriteUInt16LittleEndian(contents.AsSpan(writer.Positions[position] + offset), value);
        if (next.HasValue)
            BinaryPrimitives.WriteUInt16LittleEndian(contents.AsSpan(writer.Positions[position] + offset + 2), next.Value);
        using var file = new MemoryStream();
        using (var storage = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            using (var c = storage.CreateStream("Contents")) c.Write(contents);
            using (var d = storage.CreateStream("Database (TLV)")) d.Write(writer.Database());
            storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
        }
        return file.ToArray();
    }

    [Fact]
    public void ContentsCodecMintRejectsDegenerateIvs()
    {
        byte[] blank = ReportDocument.CreateBlank();
        using var ms = new MemoryStream(blank, writable: false);
        using var root = RootStorage.Open(ms);
        byte[] env = ReadStream(root, "Contents");
        byte[] payload = ContentsCodec.Decode(env);

        Assert.Throws<ArgumentException>(() => ContentsCodec.Mint(payload, env, new byte[16]));
        Assert.Throws<ArgumentException>(() => ContentsCodec.Mint(payload, env, Enumerable.Repeat((byte)0xff, 16).ToArray()));
        Assert.Throws<ArgumentException>(() => ContentsCodec.Mint(payload, env, new byte[15]));
    }

    [Fact]
    public void DerivedIvIsNeverAllZeroOrAllFF()
    {
        byte[] sha = SHA256.HashData("test-seed"u8);
        byte[] iv1 = LegacyConverter.DeriveIv("RptStudio upgrade 1", sha);
        byte[] iv2 = LegacyConverter.DeriveIv("RptStudio qesession 1", sha);
        AssertNonDegenerateIv(iv1);
        AssertNonDegenerateIv(iv2);
        Assert.NotEqual(iv1, iv2);
    }

    private static void AssertNonDegenerateIv(ReadOnlySpan<byte> iv)
    {
        Assert.Equal(16, iv.Length);
        Assert.True(iv.IndexOfAnyExcept((byte)0x00) >= 0, "IV must not be all 0x00.");
        Assert.True(iv.IndexOfAnyExcept((byte)0xff) >= 0, "IV must not be all 0xff.");
    }

    private static byte[] ReadStream(RootStorage root, string name)
    {
        using var s = root.OpenStream(name);
        var buf = new byte[s.Length];
        s.ReadExactly(buf);
        return buf;
    }

    private static byte[] ReadAndDispose(Stream s)
    {
        using (s)
        {
            var buf = new byte[s.Length];
            s.ReadExactly(buf);
            return buf;
        }
    }
}
