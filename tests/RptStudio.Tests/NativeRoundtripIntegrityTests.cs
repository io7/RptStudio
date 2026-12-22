using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class NativeRoundtripIntegrityTests
{
    private static byte[] LoadFixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static byte[] StreamBytes(byte[] file, string path)
    {
        using var ms = new MemoryStream(file, writable: false);
        using var root = RootStorage.Open(ms);
        string[] parts = path.Split('/');
        Storage current = root;
        for (int i = 0; i < parts.Length - 1; i++) current = current.OpenStorage(parts[i]);
        using var stream = current.OpenStream(parts[^1]);
        byte[] buffer = new byte[stream.Length];
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static byte[] EnvelopeHeader(byte[] file, string contentsPath = "Contents") =>
        StreamBytes(file, contentsPath).AsSpan(0, 34).ToArray();

    private static SavedReportClock ModificationClock(byte[] file, string contentsPath = "Contents")
    {
        byte[] payload = ContentsCodec.Decode(StreamBytes(file, contentsPath));
        return NativeSubreportDirectory.Read(TslvReader.ReadAll(payload)[0])!.Modification;
    }

    private static Dictionary<string, byte[]> AllStreams(byte[] file)
    {
        var streams = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var ms = new MemoryStream(file, writable: false);
        using var root = RootStorage.Open(ms);
        void Walk(Storage storage, string prefix)
        {
            foreach (var entry in storage.EnumerateEntries())
            {
                string key = prefix.Length == 0 ? entry.Name : prefix + "/" + entry.Name;
                if (entry.Type == EntryType.Storage) Walk(storage.OpenStorage(entry.Name), key);
                else if (entry.Type == EntryType.Stream)
                {
                    using var stream = storage.OpenStream(entry.Name);
                    byte[] data = new byte[stream.Length];
                    stream.ReadExactly(data);
                    streams[key] = data;
                }
            }
        }
        Walk(root, "");
        return streams;
    }

    private static byte[] AddOpaqueStorage(byte[] file)
    {
        using var ms = new MemoryStream();
        ms.Write(file);
        ms.Position = 0;
        using (var root = RootStorage.Open(ms, StorageModeFlags.LeaveOpen))
        {
            var opaque = root.CreateStorage("CustomAudit");
            opaque.CLSID = new Guid("11223344-5566-7788-99aa-bbccddeeff00");
            opaque.StateBits = 42;
            opaque.CreationTime = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            opaque.ModifiedTime = new DateTime(2025, 6, 7, 8, 9, 10, DateTimeKind.Utc);
            using var stream = opaque.CreateStream("Stamp");
            stream.Write("OPAQUE-STREAM-VERBATIM"u8);
        }
        return ms.ToArray();
    }

    private static void AssertOpaqueStorageEqual(byte[] expected, byte[] actual)
    {
        static (Guid, uint, DateTime, DateTime, byte[]) Read(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var root = RootStorage.Open(ms);
            var stg = root.OpenStorage("CustomAudit");
            using var stream = stg.OpenStream("Stamp");
            byte[] data = new byte[stream.Length];
            stream.ReadExactly(data);
            return (stg.CLSID, stg.StateBits, stg.CreationTime, stg.ModifiedTime, data);
        }
        var a = Read(expected);
        var b = Read(actual);
        Assert.Equal((a.Item1, a.Item2, a.Item3, a.Item4), (b.Item1, b.Item2, b.Item3, b.Item4));
        Assert.Equal(a.Item5, b.Item5);
    }

    private static void AssertOnlyStreamsChanged(byte[] before, byte[] after, params string[] allowedChanges)
    {
        var a = AllStreams(before);
        var b = AllStreams(after);
        var allowed = allowedChanges.ToHashSet(StringComparer.Ordinal);
        foreach (string name in a.Keys.Union(b.Keys))
        {
            if (allowed.Contains(name)) continue;
            Assert.True(a.ContainsKey(name) && b.ContainsKey(name), $"Unexpected stream delta for '{name}'.");
            Assert.Equal(a[name], b[name]);
        }
    }

    private static void AssertReopenAndNoOp(byte[] file)
    {
        var parsed = RptParser.Parse(new MemoryStream(file, writable: false));
        Assert.True(parsed.Success && parsed.Report is { Sections.Count: > 0 });
        var reopened = ReportDocument.Open(file);
        Assert.Equal(file, reopened.SaveDesign(new()));
    }

    private static byte[] PatchSameLengthObjectName(byte[] file, string contentsPath, int wrapperTag, string oldName, string newName)
    {
        byte[] oldUtf8 = Encoding.UTF8.GetBytes(oldName);
        byte[] newUtf8 = Encoding.UTF8.GetBytes(newName);
        Assert.Equal(oldUtf8.Length, newUtf8.Length);
        byte[] envelope = StreamBytes(file, contentsPath);
        byte[] payload = ContentsCodec.Decode(envelope);
        var records = TslvReader.ReadAll(payload);
        byte mask = (byte)(wrapperTag ^ 158);
        bool patched = false;
        for (int i = records.Count - 1; i >= 0 && !patched; i--)
        {
            var r = records[i];
            if (r.Tag != wrapperTag) continue;
            int start = r.StreamOffset + 8;
            int end = start + r.Data.Length - oldUtf8.Length;
            for (int p = start; p < end; p++)
            {
                bool match = true;
                for (int k = 0; k < oldUtf8.Length && match; k++)
                    match = (payload[p + k] ^ mask) == oldUtf8[k];
                if (match && (payload[p + oldUtf8.Length] ^ mask) == 0)
                {
                    for (int k = 0; k < newUtf8.Length; k++)
                        payload[p + k] = (byte)(newUtf8[k] ^ mask);
                    patched = true;
                    break;
                }
            }
        }
        Assert.True(patched);
        byte[] encoded = ContentsCodec.Encode(payload, envelope);
        using var ms = new MemoryStream();
        ms.Write(file);
        ms.Position = 0;
        using (var root = RootStorage.Open(ms, StorageModeFlags.LeaveOpen))
        {
            string[] parts = contentsPath.Split('/');
            Storage cur = root;
            for (int i = 0; i < parts.Length - 1; i++) cur = cur.OpenStorage(parts[i]);
            using var st = cur.OpenStream(parts[^1]);
            st.SetLength(encoded.Length);
            st.Position = 0;
            st.Write(encoded);
        }
        return ms.ToArray();
    }

    private static async Task<string> RenderAllPagesTextAsync(byte[] report, JsonElement data)
    {
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        var first = PrintedReport.ReadPage(printed.Pdf, 1);
        var sb = new StringBuilder();
        for (int p = 1; p <= first.Count; p++)
            sb.AppendLine(p == 1 ? first.Text : PrintedReport.ReadPage(printed.Pdf, p).Text);
        return sb.ToString();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedParentAndChildSavesInBothOrdersPreserveFormatUnrelatedStreamsScriptsAndTotals(bool parentFirst)
    {
        byte[] orig = AddOpaqueStorage(LoadFixture("SharedInvoices.rpt"));
        var doc0 = ReportDocument.Open(orig);
        var pTitle = doc0.Layout.Scripts.Single(s => s.Name == "LblTitle");
        var cAcc = doc0.Layout.Subreports[0].Layout.Scripts.Single(s => s.Name == "SharedAccumulate");
        var subObj = doc0.Layout.Sections[2].Objects.Single(o => o.Name == "Subreport1");
        var subLink = Assert.Single(subObj.SubreportLinks!);
        var t1 = new DateTime(2026, 12, 19, 10, 15, 0, DateTimeKind.Unspecified);
        var t2 = new DateTime(2026, 12, 19, 10, 20, 0, DateTimeKind.Unspecified);

        // Exact no-op checks across design, scripts (LF/CRLF), link, format, and clocks.
        Assert.Equal(orig, doc0.SaveDesign(new()));
        Assert.Equal(orig, doc0.SetScript(new("", pTitle.Name, pTitle.Syntax, pTitle.ResultType, pTitle.Text.Replace("\r\n", "\n")) { Ordinal = pTitle.Ordinal }));
        Assert.Equal(orig, doc0.SetScript(new("/1", cAcc.Name, cAcc.Syntax, cAcc.ResultType, cAcc.Text.Replace("\r\n", "\n")) { Ordinal = cAcc.Ordinal }));
        Assert.Equal(orig, doc0.SetSubreportLink(new(subObj.Id, subLink.Parameter, subLink.Source)));
        Assert.Equal(orig, doc0.WithModificationClocks(orig, t1));

        byte[] mainEnv = EnvelopeHeader(orig, "Contents");
        byte[] childEnv = EnvelopeHeader(orig, "Subdocument 1/Contents");

        byte[] EditParent1(byte[] bytes)
        {
            var d = ReportDocument.Open(bytes);
            var script = d.Layout.Scripts.Single(s => s.Name == "LblTitle");
            byte[] next = d.SetScript(new("", script.Name, "Crystal", "String", "\"INVOICE SUMMARY VERIFIED\"") { Ordinal = script.Ordinal });
            next = ReportDocument.Open(next).InsertControl(new("", 4, "Text", "FooterTag", new(0, 20, 3200, 220), "Verified Footer"));
            var dSwap = ReportDocument.Open(next);
            var detName = dSwap.Layout.Sections[2].Objects.Single(o => o.Name == "DetName");
            var detAcct = dSwap.Layout.Sections[2].Objects.Single(o => o.Name == "DetAccount");
            next = dSwap.SaveDesign(new DesignChanges { Bindings = { [detName.Id] = "customer.account_code", [detAcct.Id] = "customer.name" } });
            var dRestore = ReportDocument.Open(next);
            var detName2 = dRestore.Layout.Sections[2].Objects.Single(o => o.Name == "DetName");
            var detAcct2 = dRestore.Layout.Sections[2].Objects.Single(o => o.Name == "DetAccount");
            next = dRestore.SaveDesign(new DesignChanges { Bindings = { [detName2.Id] = "customer.name", [detAcct2.Id] = "customer.account_code" } });
            return ReportDocument.Open(next).SetParameter(new("", "Create", Definition: new()
            {
                Name = "RunLabel", Type = "String", PromptText = "Run label", DefaultValue = "Batch-1"
            }));
        }

        byte[] EditChild1(byte[] bytes)
        {
            byte[] next = ReportDocument.Open(bytes).InsertControl(new("/1", 0, "Text", "ChildNote", new(100, 20, 3000, 200), "Child Note v1"));
            var dFmt = ReportDocument.Open(next);
            var subAmt = dFmt.Layout.Subreports[0].Layout.Sections[2].Objects.Single(o => o.Name == "SubAmount");
            next = dFmt.SetObjectFormat(new(new("/1", subAmt.FormatIndex!.Value), [new("DecimalPlaces", "2")]));
            return ReportDocument.Open(next).SetParameter(new("/1", "Create", Definition: new()
            {
                Name = "ChildTag", Type = "String", PromptText = "Child tag", DefaultValue = "C-1"
            }));
        }

        byte[] step1Raw = parentFirst ? EditParent1(orig) : EditChild1(orig);
        if (parentFirst)
            AssertOnlyStreamsChanged(orig, step1Raw, "Contents", "PromptManager");
        else
            AssertOnlyStreamsChanged(orig, step1Raw, "Subdocument 1/Contents", "Subdocument 1/PromptManager");

        byte[] step1 = ReportDocument.Open(step1Raw).WithModificationClocks(orig, t1);
        AssertReopenAndNoOp(step1);

        byte[] step2Raw = parentFirst ? EditChild1(step1) : EditParent1(step1);
        if (parentFirst)
            AssertOnlyStreamsChanged(step1, step2Raw, "Subdocument 1/Contents", "Subdocument 1/PromptManager");
        else
            AssertOnlyStreamsChanged(step1, step2Raw, "Contents", "PromptManager");

        byte[] step2 = ReportDocument.Open(step2Raw).WithModificationClocks(step1, t2);
        AssertReopenAndNoOp(step2);

        // Second round of child + parent edits after reopen.
        var doc2 = ReportDocument.Open(step2);
        var childNote = doc2.Layout.Subreports[0].Layout.Sections[0].Objects.Single(o => o.Name == "ChildNote");
        byte[] step3 = doc2.SaveDesign(new DesignChanges { Labels = { [childNote.Id] = "Child Note v2" } });
        AssertOnlyStreamsChanged(step2, step3, "Subdocument 1/Contents");
        var doc3 = ReportDocument.Open(step3);
        var footerTag = doc3.Layout.Sections[4].Objects.Single(o => o.Name == "FooterTag");
        byte[] finalBytes = doc3.SaveDesign(new DesignChanges { Labels = { [footerTag.Id] = "Verified Footer v2" } });
        AssertOnlyStreamsChanged(step3, finalBytes, "Contents");
        AssertReopenAndNoOp(finalBytes);

        // Original envelope headers, opaque storage, and unrelated scripts survive both orders.
        Assert.Equal(mainEnv, EnvelopeHeader(finalBytes, "Contents"));
        Assert.Equal(childEnv, EnvelopeHeader(finalBytes, "Subdocument 1/Contents"));
        AssertOpaqueStorageEqual(orig, finalBytes);
        Assert.Equal(StreamBytes(orig, "QESession"), StreamBytes(finalBytes, "QESession"));
        Assert.Equal(StreamBytes(orig, "ReportInfo"), StreamBytes(finalBytes, "ReportInfo"));
        Assert.Equal(StreamBytes(orig, "\u0005SummaryInformation"), StreamBytes(finalBytes, "\u0005SummaryInformation"));
        Assert.Equal(StreamBytes(orig, "Subdocument 1/QESession"), StreamBytes(finalBytes, "Subdocument 1/QESession"));

        var finalDoc = ReportDocument.Open(finalBytes);
        foreach (var s in doc0.Layout.Scripts.Where(s => s.Name != "LblTitle"))
            Assert.Equal(s, finalDoc.Layout.Scripts.Single(x => x.Ordinal == s.Ordinal));
        foreach (var s in doc0.Layout.Subreports[0].Layout.Scripts)
            Assert.Equal(s, finalDoc.Layout.Subreports[0].Layout.Scripts.Single(x => x.Ordinal == s.Ordinal));

        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")))!.AsObject();
        data["parameters"] = new JsonObject { ["RunLabel"] = "Batch-1" };
        data["subreportParameters"] = new JsonObject { ["Subreport1"] = new JsonObject { ["ChildTag"] = "C-1" } };
        string text = await RenderAllPagesTextAsync(finalBytes, JsonSerializer.SerializeToElement(data));
        Assert.Contains("INVOICE SUMMARY VERIFIED", text);
        Assert.Contains("Verified Footer v2", text);
        Assert.Contains("Child Note v2", text);
        Assert.Contains("Alder Workshop", text);
        Assert.Contains("AL-1", text);
        Assert.Contains("Birch Workshop", text);
        Assert.Contains("BI-2", text);
        Assert.Contains("87.00", text);
        Assert.DoesNotContain("Filtered Workshop", text);
    }

    [Fact]
    public async Task DuplicateObjectNamesAndTwoIndependentlyLinkedChildrenEditOnlyTargetedPlacementsAndPrintTotals()
    {
        byte[] baseInv = AddOpaqueStorage(LoadFixture("SharedInvoices.rpt"));
        byte[] auditChild = ReportDocument.CreateBlank();
        auditChild = ReportDocument.Open(auditChild).InsertControl(new("", 0, "Text", "AuditHdr", new(0, 0, 3000, 220), "Audit Detail"));
        auditChild = ReportDocument.Open(auditChild).SetParameter(new("", "Create", Definition: new()
        {
            Name = "AcctKey", Type = "String", PromptText = "Account key", DefaultValue = "NONE"
        }));
        auditChild = ReportDocument.Open(auditChild).InsertControl(new("", 2, "Field", "AuditKeyFld", new(0, 0, 2600, 220))
            { BindingKind = "Parameter", Binding = "?AcctKey" });

        byte[] report = ReportDocument.Open(baseInv).InsertControl(new("", 4, "Text", "DupLabelA", new(0, 20, 2400, 220), "Main Dup First"));
        report = ReportDocument.Open(report).InsertControl(new("", 4, "Text", "DupLabelB", new(2600, 20, 2400, 220), "Main Dup Second"));
        report = ReportDocument.Open(report).InsertControl(new("", 2, "Field", "DetTmp2", new(3200, 260, 1600, 220)) { Binding = "customer.account_code" });
        report = ReportDocument.Open(report).InsertControl(new("/1", 0, "Text", "DupLabelA", new(0, 10, 2400, 200), "Child Dup First"));
        report = ReportDocument.Open(report).InsertControl(new("/1", 0, "Text", "DupLabelB", new(2600, 10, 2400, 200), "Child Dup Second"));
        report = ReportDocument.Open(report).InsertControl(new("", 2, "Subreport", "AuditSub", new(0, 300, 3000, 320))
            { Report = auditChild, ReportName = "AuditSub.rpt" });
        var preLink = ReportDocument.Open(report);
        report = preLink.SetSubreportLink(new(preLink.Layout.Sections[2].Objects.Single(o => o.Name == "AuditSub").Id, "AcctKey", "customer.account_code", "Add"));

        // Introduce duplicate object names in both parent and child /1.
        report = PatchSameLengthObjectName(report, "Contents", 165, "DupLabelB", "DupLabelA");
        report = PatchSameLengthObjectName(report, "Contents", 159, "DetTmp2", "DetName");
        report = PatchSameLengthObjectName(report, "Subdocument 1/Contents", 165, "DupLabelB", "DupLabelA");
        AssertReopenAndNoOp(report);

        var doc0 = ReportDocument.Open(report);
        var mainDups = doc0.Layout.Sections[4].Objects.Where(o => o.Name == "DupLabelA").ToArray();
        var fieldDups = doc0.Layout.Sections[2].Objects.Where(o => o.Name == "DetName").ToArray();
        Assert.Equal(2, mainDups.Length);
        Assert.Equal(2, fieldDups.Length);
        Assert.Throws<ArgumentException>(() => doc0.SaveCopy(new Dictionary<string, string> { ["DupLabelA"] = "Ambiguous" }));

        // Edit only the first duplicate label and rebind only the second duplicate field.
        byte[] step1 = doc0.SaveDesign(new DesignChanges
        {
            Labels = { [mainDups[0].Id] = "Main Dup First Edited" },
            Bindings = { [fieldDups[1].Id] = "customer.name" }
        });
        AssertOnlyStreamsChanged(report, step1, "Contents");
        AssertReopenAndNoOp(step1);

        var doc1 = ReportDocument.Open(step1);
        var mainDups1 = doc1.Layout.Sections[4].Objects.Where(o => o.Name == "DupLabelA").ToArray();
        Assert.Equal(["Main Dup First Edited", "Main Dup Second"], mainDups1.Select(o => o.Text));
        Assert.Equal(["customer.name", "customer.name"], doc1.Layout.Sections[2].Objects.Where(o => o.Name == "DetName").Select(o => o.Binding));

        // Format only the second duplicate label via FormatIndex, leaving the first untouched.
        byte[] step2 = doc1.SetObjectFormat(new(new("", mainDups1[1].FormatIndex!.Value), [new("BackColor", "#FFEECC")]));
        AssertOnlyStreamsChanged(step1, step2, "Contents");
        var doc2 = ReportDocument.Open(step2);
        var mainDups2 = doc2.Layout.Sections[4].Objects.Where(o => o.Name == "DupLabelA").ToArray();
        Assert.Null(mainDups2[0].Background);
        Assert.Equal("#FFEECC", mainDups2[1].Background);

        // Edit only the second duplicate label in child /1 -> parent & child /2 byte-identical.
        var child1Dups = doc2.Layout.Subreports.Single(s => s.Id == "/1").Layout.Sections[0].Objects.Where(o => o.Name == "DupLabelA").ToArray();
        byte[] step3 = doc2.SaveDesign(new DesignChanges { Labels = { [child1Dups[1].Id] = "Child Dup Second Edited" } });
        AssertOnlyStreamsChanged(step2, step3, "Subdocument 1/Contents");

        // Edit child /2 and change its link -> child /1 stays byte-identical.
        var doc3 = ReportDocument.Open(step3);
        var child2Hdr = doc3.Layout.Subreports.Single(s => s.Id == "/2").Layout.Sections[0].Objects.Single(o => o.Name == "AuditHdr");
        byte[] step4 = doc3.SaveDesign(new DesignChanges { Labels = { [child2Hdr.Id] = "Audit Detail Revised" } });
        AssertOnlyStreamsChanged(step3, step4, "Subdocument 2/Contents");
        var doc4 = ReportDocument.Open(step4);
        byte[] step5 = doc4.SetSubreportLink(new(doc4.Layout.Sections[2].Objects.Single(o => o.Name == "AuditSub").Id, "AcctKey", "customer.name"));
        AssertOnlyStreamsChanged(step4, step5, "Contents");
        AssertReopenAndNoOp(step5);
        AssertOpaqueStorageEqual(baseInv, step5);

        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")))!.AsObject();
        data["subreports"]!["/2"] = JsonNode.Parse("[{}]");
        string text = await RenderAllPagesTextAsync(step5, JsonSerializer.SerializeToElement(data));
        Assert.Contains("Main Dup First Edited", text);
        Assert.Contains("Main Dup Second", text);
        Assert.Contains("Child Dup First", text);
        Assert.Contains("Child Dup Second Edited", text);
        Assert.Contains("Audit Detail Revised", text);
        Assert.Contains("87.00", text);
    }

    // A name identifies an object only within its own report. The editors address these two
    // labels by scope and record, so each edit must stay in the report where it was made.
    [Fact]
    public async Task OneObjectNameInAnInvoiceAndItsChildKeepsEachEditInItsOwnReport()
    {
        byte[] start = ReportDocument.Open(LoadFixture("CustomerStatement.rpt"))
            .InsertControl(new("", 3, "Text", "SharedNote", new(2100, 40, 4600, 380), "Shared caption"));
        start = ReportDocument.Open(start)
            .InsertControl(new("/1", 1, "Text", "SharedNote", new(1400, 20, 1500, 220), "Shared caption"));

        static byte[] SetParentFont(byte[] bytes)
        {
            var doc = ReportDocument.Open(bytes);
            var note = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SharedNote");
            return doc.SaveDesign(new DesignChanges { Fonts = { [note.Id] = note.Font! with { Family = "Arial", Size = 14 } } });
        }
        static byte[] SetChildCaption(byte[] bytes)
        {
            var doc = ReportDocument.Open(bytes);
            var note = doc.Layout.Subreports[0].Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SharedNote");
            return doc.SaveDesign(new DesignChanges { Labels = { [note.Id] = "Child caption only" } });
        }
        static byte[] AddAccount(byte[] bytes) => ReportDocument.Open(bytes)
            .InsertControl(new("", 3, "Field", "AccountCode", new(3000, 700, 2400, 240)) { Binding = "customer.account_code" });

        byte[] parentEdited = SetParentFont(start);
        AssertOnlyStreamsChanged(start, parentEdited, "Contents");
        byte[] childEdited = SetChildCaption(start);
        AssertOnlyStreamsChanged(start, childEdited, "Subdocument 1/Contents");
        byte[] both = SetChildCaption(parentEdited);
        AssertOnlyStreamsChanged(parentEdited, both, "Subdocument 1/Contents");
        AssertOnlyStreamsChanged(both, SetParentFont(childEdited)); // The order of the two edits leaves no trace.
        byte[] saved = AddAccount(both);
        AssertOnlyStreamsChanged(both, saved, "Contents");
        AssertReopenAndNoOp(saved);

        // Read both reports with the parser. It has its own object model and does not use the editor's layout.
        var before = ReadNotes(start);
        var after = ReadNotes(saved);
        Assert.Equal(("Shared caption", "Arial", 10d), Describe(before.Parent));
        Assert.Equal(("Shared caption", "Arial", 10d), Describe(before.Child));
        Assert.Equal(("Shared caption", "Arial", 14d), Describe(after.Parent));
        Assert.Equal(("Child caption only", "Arial", 10d), Describe(after.Child));
        Assert.Equal(before.Parent.Bounds, after.Parent.Bounds);
        Assert.Equal(before.Child.Bounds, after.Child.Bounds);
        var account = Assert.IsType<FieldObject>(Assert.Single(
            after.Main.Sections.Single(s => s.Objects.Contains(after.Parent)).Objects, o => o.Name == "AccountCode"));
        Assert.Equal("account_code", account.FieldName); // The parser keeps the table elsewhere.
        Assert.Equal("customer.account_code", ReportDocument.Open(saved).Layout.Sections[3].Objects.Single(o => o.Name == "AccountCode").Binding);
        Assert.DoesNotContain(after.Inner.Sections.SelectMany(s => s.Objects), o => o.Name == "AccountCode");

        // An empty invoice, the two-row invoice and one that breaks across pages.
        var invoice = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "InvoiceHandoff.json")))!.AsObject();
        foreach (int count in new[] { 0, 2, 120 })
        {
            var data = JsonSerializer.SerializeToElement(WithInvoices(invoice, count));
            string[] original = await PageTextsAsync(start, data);
            string[] edited = await PageTextsAsync(both, data);
            Assert.Equal(count switch { 0 => 2, 2 => 3, _ => 7 }, original.Length);
            Assert.Equal(original.Length, edited.Length);
            Assert.Equal(Occurrences(original, "Shared caption"), Occurrences(edited, "Shared caption") + Occurrences(edited, "Child caption only"));
            Assert.NotEqual(0, Occurrences(edited, "Shared caption"));
            Assert.NotEqual(0, Occurrences(edited, "Child caption only"));
            for (int page = 0; page < original.Length; page++)
                if (!edited[page].Contains("Child caption only") && !edited[page].Contains("Shared caption"))
                    Assert.Equal(original[page], edited[page]);
            if (count == 0) continue;
            string total = count == 2 ? "$174.75" : "$8,340.00";
            Assert.Contains(total, original[^1]);
            Assert.Contains(total, edited[^1]);
        }

        static (string, string?, double?) Describe(TextObject note) => (note.Text, note.Format.FontName, note.Format.FontSize);
        static int Occurrences(string[] pages, string text) => pages.Sum(p => Regex.Matches(p, Regex.Escape(text)).Count);
        static (ReportDefinition Main, ReportDefinition Inner, TextObject Parent, TextObject Child) ReadNotes(byte[] file)
        {
            var main = RptParser.Parse(new MemoryStream(file, writable: false)).Report!;
            var inner = Assert.Single(main.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()).Report!;
            TextObject Note(ReportDefinition report) =>
                Assert.IsType<TextObject>(Assert.Single(report.Sections.SelectMany(s => s.Objects), o => o.Name == "SharedNote"));
            return (main, inner, Note(main), Note(inner));
        }
        static JsonObject WithInvoices(JsonObject source, int count)
        {
            var data = source.DeepClone().AsObject();
            if (count == 2) return data;
            foreach (var rows in new[] { data["rows"]!.AsArray(), data["subreports"]!["/1"]!.AsArray() })
            {
                var row = rows[0]!.DeepClone();
                rows.Clear();
                for (int i = 0; i < count; i++)
                {
                    var next = row.DeepClone();
                    next["invoice.invoice_id"] = 1000 + i;
                    next["invoice.amount_gross"] = 10 + i;
                    rows.Add(next);
                }
            }
            return data;
        }
        static async Task<string[]> PageTextsAsync(byte[] report, JsonElement data)
        {
            var printed = await PrintedReport.RenderAsync(report, data);
            Assert.Empty(printed.Warnings);
            var first = PrintedReport.ReadPage(printed.Pdf, 1);
            return Enumerable.Range(1, first.Count).Select(n => n == 1 ? first.Text : PrintedReport.ReadPage(printed.Pdf, n).Text).ToArray();
        }
    }

    [Fact]
    public async Task TwoInstancesOfSharedChildPreserveUntouchedPlacementAndPrintCountsAfterRepeatedSaves()
    {
        byte[] orig = LoadFixture("LinkedSubreport.rpt");
        var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")));

        var d0 = ReportDocument.Open(orig);
        var byName = d0.Layout.Sections[2].Objects.Single(o => o.Name == "ByName");
        var txt1 = d0.Layout.Sections[0].Objects.Single(o => o.Name == "Text1");
        var emailFld = d0.Layout.Sections[2].Objects.Single(o => o.Name == "CustomerEmail1");
        var countryFld = d0.Layout.Sections[2].Objects.Single(o => o.Name == "CustomerCountry1");
        byte[] s1 = d0.SaveDesign(new DesignChanges
        {
            Labels = { [txt1.Id] = "Orders Summary" },
            Bounds = { [byName.Id] = byName.Bounds with { Left = 60 } },
            Bindings = { [emailFld.Id] = "CReport_Models_Customer.CustomerCountry", [countryFld.Id] = "CReport_Models_Customer.CustomerEmail" }
        });
        AssertOnlyStreamsChanged(orig, s1, "Contents");
        AssertReopenAndNoOp(s1);

        var d1 = ReportDocument.Open(s1);
        var childTxt1 = d1.Layout.Subreports[0].Layout.Sections[0].Objects.Single(o => o.Name == "Text1");
        byte[] s2 = d1.SaveDesign(new DesignChanges { Labels = { [childTxt1.Id] = "Shared Lines" } });
        s2 = ReportDocument.Open(s2).InsertControl(new("/7", 3, "Text", "ChildFoot", new(2800, 0, 2000, 240), "Lines Total"));
        AssertOnlyStreamsChanged(s1, s2, "Subdocument 7/Contents");
        AssertReopenAndNoOp(s2);

        var d2 = ReportDocument.Open(s2);
        var byName2 = d2.Layout.Sections[2].Objects.Single(o => o.Name == "ByName");
        var lk = Assert.Single(byName2.SubreportLinks!);
        byte[] s3 = d2.SetSubreportLink(new(byName2.Id, lk.Parameter, lk.Source) { SelectData = true, SelectionField = "CReport_Models_Customer.CustomerCity" });
        AssertOnlyStreamsChanged(s2, s3, "Contents", "Subdocument 7/Contents");
        var d3 = ReportDocument.Open(s3);
        Assert.True(d3.Layout.Sections[2].Objects.Single(o => o.Name == "ByName").SubreportLinks!.Single().SelectData);
        Assert.True(d3.Layout.Sections[2].Objects.Single(o => o.Name == "ByCity").SubreportLinks!.Single().SelectData);

        var email3 = d3.Layout.Sections[2].Objects.Single(o => o.Name == "CustomerEmail1");
        var country3 = d3.Layout.Sections[2].Objects.Single(o => o.Name == "CustomerCountry1");
        byte[] s4 = d3.SaveDesign(new DesignChanges
        {
            Bindings = { [email3.Id] = "CReport_Models_Customer.CustomerEmail", [country3.Id] = "CReport_Models_Customer.CustomerCountry" }
        });
        AssertOnlyStreamsChanged(s3, s4, "Contents");
        AssertReopenAndNoOp(s4);

        string text = await RenderAllPagesTextAsync(s4, data);
        Assert.Contains("Orders Summary", text);
        Assert.Contains("Shared Lines", text);
        var counts = Regex.Matches(text, @"(?m)^[ \t]*(\d+)[ \t]+Lines Total[ \t]*\r?$").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(["2", "1", "0", "0"], counts);

        // Duplicate subreport placement names sharing Subdocument 7 remain independently editable and deletable.
        byte[] dupSub = PatchSameLengthObjectName(orig, "Contents", 163, "ByCity", "ByName");
        var dd0 = ReportDocument.Open(dupSub);
        var subs = dd0.Layout.Sections[2].Objects.Where(o => o.Kind == "Subreport" && o.Name == "ByName").ToArray();
        Assert.Equal(2, subs.Length);
        byte[] dd1 = dd0.SetSubreportLink(new(subs[1].Id, "Child key", "CReport_Models_Customer.CustomerCountry"));
        var dd1Doc = ReportDocument.Open(dd1);
        var subs1 = dd1Doc.Layout.Sections[2].Objects.Where(o => o.Kind == "Subreport").ToArray();
        Assert.Equal(["CReport_Models_Customer.CustomerName", "CReport_Models_Customer.CustomerCountry"],
            subs1.Select(s => Assert.Single(s.SubreportLinks!).Source));
        byte[] dd2 = dd1Doc.DeleteControl(subs1[0].Id);
        var dd2Doc = ReportDocument.Open(dd2);
        var kept = Assert.Single(dd2Doc.Layout.Sections[2].Objects, o => o.Kind == "Subreport");
        Assert.Equal("CReport_Models_Customer.CustomerCountry", Assert.Single(kept.SubreportLinks!).Source);
        Assert.Single(dd2Doc.Layout.Subreports);
        AssertReopenAndNoOp(dd2);
    }

    [Fact]
    public void PromptManagerOnlyParameterEditUpdatesModificationClocksForExistingAndNewChildren()
    {
        var tCreate = new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Unspecified);
        var t1 = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Unspecified);
        var t2 = new DateTime(2026, 12, 19, 11, 30, 0, DateTimeKind.Unspecified);

        // Build a report with a blank child holding a string parameter.
        byte[] blank = ReportDocument.CreateBlank();
        byte[] withChild = ReportDocument.Open(blank).InsertControl(
            new("", 0, "Subreport", "Sub1", new(0, 0, 4000, 500)) { CreateSubreport = true, ReportName = "Sub1" });
        byte[] withParam = ReportDocument.Open(withChild).SetParameter(new("/1", "Create", Definition: new()
        {
            Name = "ChildCode", Type = "String", PromptText = "Child code", DefaultValue = "K7P2-R9T1"
        }));

        // Find a replacement DefaultValue that leaves Subdocument 1/Contents byte-identical (same compressed PromptManager slot length).
        static byte[] EditDefaultWithIdenticalContents(byte[] baseline, string scope, string paramName)
        {
            string contentsPath = scope.Length == 0 ? "Contents" : "Subdocument 1/Contents";
            string promptPath = scope.Length == 0 ? "PromptManager" : "Subdocument 1/PromptManager";
            byte[] baseContents = StreamBytes(baseline, contentsPath);
            byte[] basePrompt = StreamBytes(baseline, promptPath);
            var doc = ReportDocument.Open(baseline);
            var layout = scope.Length == 0 ? doc.Layout : doc.Layout.Subreports[0].Layout;
            var def = layout.ParameterDefinitions!.Single(p => p.Definition.Name == paramName).Definition;
            for (int i = 0; i < 256; i++)
            {
                string candidate = $"K7P2-R{(char)('A' + (i / 10) % 26)}{(char)('A' + (i / 26) % 26)}{i % 10}";
                if (candidate == def.DefaultValue) continue;
                byte[] edited = doc.SetParameter(new(scope, "Edit", Name: paramName, Definition: def with { DefaultValue = candidate }));
                if (baseContents.AsSpan().SequenceEqual(StreamBytes(edited, contentsPath)) &&
                    !basePrompt.AsSpan().SequenceEqual(StreamBytes(edited, promptPath)))
                    return edited;
            }
            throw new InvalidOperationException("Could not find a same-compressed-length PromptManager edit.");
        }

        // Case 1: Existing saved child receives a PromptManager-only edit -> both child and parent clocks advance.
        byte[] saved1 = ReportDocument.Open(withParam).WithModificationClocks(blank, t1);
        byte[] childPromptEdit = EditDefaultWithIdenticalContents(saved1, "/1", "ChildCode");
        byte[] saved2 = ReportDocument.Open(childPromptEdit).WithModificationClocks(saved1, t2);
        var expectedT2 = new SavedReportClock(DateOnly.FromDateTime(t2).DayNumber + 1_721_425, (int)t2.TimeOfDay.TotalSeconds);
        Assert.Equal(expectedT2, ModificationClock(saved2, "Contents"));
        Assert.Equal(expectedT2, ModificationClock(saved2, "Subdocument 1/Contents"));
        Assert.Equal(saved2, ReportDocument.Open(saved2).WithModificationClocks(saved2, t2.AddMinutes(5)));

        // Case 2: Newly created child tracked by NewSubreportClock receives a PromptManager-only edit -> clock advances to save time.
        var originDoc = ReportDocument.Open(withParam);
        var origin = originDoc.CaptureNewSubreportClock("/1", tCreate)!;
        byte[] newChildPromptEdit = EditDefaultWithIdenticalContents(withParam, "/1", "ChildCode");
        byte[] savedNew = ReportDocument.Open(newChildPromptEdit).WithModificationClocks(blank, t2, [origin]);
        Assert.Equal(expectedT2, ModificationClock(savedNew, "Contents"));
        Assert.Equal(expectedT2, ModificationClock(savedNew, "Subdocument 1/Contents"));
    }

    [Fact]
    public void SubreportLinkedFormulaRefusesResultTypeChangeWhileAllowingSameTypeBodyEdit()
    {
        // Parent formula used as subreport link source.
        byte[] report = ReportDocument.CreateBlank();
        report = ReportDocument.Open(report).SetScript(new("", "LinkVal", "Crystal", "String", "\"ABC\""));
        report = ReportDocument.Open(report).InsertControl(new("", 0, "Subreport", "Sub1", new(0, 0, 4000, 500)) { CreateSubreport = true, ReportName = "Sub1" });
        report = ReportDocument.Open(report).SetParameter(new("/1", "Create", Definition: new() { Name = "ChildP", Type = "String" }));
        var d0 = ReportDocument.Open(report);
        var sub = d0.Layout.Sections[0].Objects.Single(o => o.Name == "Sub1");
        report = d0.SetSubreportLink(new(sub.Id, "ChildP", "@LinkVal", "Add"));

        var linkedDoc = ReportDocument.Open(report);
        var formula = linkedDoc.Layout.Scripts.Single(s => s.Name == "LinkVal");
        var typeChange = new ScriptChange("", formula.Name, "Crystal", "Number", "123") { Ordinal = formula.Ordinal };
        Assert.Contains("subreport link", Assert.Throws<ArgumentException>(() => linkedDoc.CheckScript(typeChange)).Message);
        Assert.Contains("subreport link", Assert.Throws<ArgumentException>(() => linkedDoc.SetScript(typeChange)).Message);
        Assert.Equal(report, linkedDoc.SaveDesign(new()));

        // Same-type body edit succeeds and preserves removable link.
        byte[] bodyEdited = linkedDoc.SetScript(new("", formula.Name, "Crystal", "String", "\"XYZ\"") { Ordinal = formula.Ordinal });
        var reopened = ReportDocument.Open(bodyEdited);
        Assert.True(Assert.Single(reopened.Layout.Sections[0].Objects.Single(o => o.Name == "Sub1").SubreportLinks!).CanRemove);

        // Removing the link allows changing the formula result type.
        var sub2 = reopened.Layout.Sections[0].Objects.Single(o => o.Name == "Sub1");
        byte[] unlinked = reopened.SetSubreportLink(new(sub2.Id, "ChildP", null, "Remove"));
        byte[] nowNumber = ReportDocument.Open(unlinked).SetScript(typeChange);
        Assert.Equal("Number", ReportDocument.Open(nowNumber).Layout.Scripts.Single(s => s.Name == "LinkVal").ResultType);

        // Child formula used as SelectionField in a filtered subreport link also refuses ResultType change.
        byte[] shared = LoadFixture("LinkedSubreport.rpt");
        shared = ReportDocument.Open(shared).SetScript(new("/7", "ChildCityExpr", "Crystal", "String", "{CReport_Models_Customer.CustomerCity}"));
        var sDoc = ReportDocument.Open(shared);
        var byName = sDoc.Layout.Sections[2].Objects.Single(o => o.Name == "ByName");
        var lk = Assert.Single(byName.SubreportLinks!);
        byte[] filtered = sDoc.SetSubreportLink(new(byName.Id, lk.Parameter, lk.Source) { SelectData = true, SelectionField = "@ChildCityExpr" });
        var fDoc = ReportDocument.Open(filtered);
        var childFormula = fDoc.Layout.Subreports[0].Layout.Scripts.Single(s => s.Name == "ChildCityExpr");
        var childTypeChange = new ScriptChange("/7", childFormula.Name, "Crystal", "Number", "42") { Ordinal = childFormula.Ordinal };
        Assert.Contains("subreport link", Assert.Throws<ArgumentException>(() => fDoc.CheckScript(childTypeChange)).Message);
        Assert.Contains("subreport link", Assert.Throws<ArgumentException>(() => fDoc.SetScript(childTypeChange)).Message);
        var withoutFilter = ReportDocument.Open(sDoc.SetScript(childTypeChange));
        Assert.Equal("Number", withoutFilter.Layout.Subreports[0].Layout.Scripts.Single(s => s.Name == childFormula.Name).ResultType);
        byte[] childSameType = fDoc.SetScript(new("/7", childFormula.Name, "Crystal", "String", "Trim({CReport_Models_Customer.CustomerCity})") { Ordinal = childFormula.Ordinal });
        AssertReopenAndNoOp(childSameType);
    }

    [Fact]
    public void FailedSavesLeaveOriginalBytesAndDocumentIntact()
    {
        byte[] orig = LoadFixture("SharedInvoices.rpt");
        byte[] snapshot = (byte[])orig.Clone();
        var doc = ReportDocument.Open(orig);
        string rev = doc.Layout.Revision!;
        var detName = doc.Layout.Sections[2].Objects.Single(o => o.Name == "DetName");
        var titleLbl = doc.Layout.Sections[0].Objects.Single(o => o.Name == "TitleLbl");

        Assert.Throws<InvalidDataException>(() => new NativeEdit("DEADBEEF", new DesignChanges { Bounds = { [detName.Id] = detName.Bounds with { Left = 50 } } }).Apply(doc));
        Assert.Throws<ArgumentException>(() => doc.InsertControl(new("", 99, "Text", "BadSec", new(0, 0, 1000, 200), "x")));
        Assert.Throws<ArgumentException>(() => doc.InsertControl(new("", 0, "Text", "TitleLbl", new(0, 0, 1000, 200), "x")));
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new DesignChanges { Bindings = { [detName.Id] = "customer.customer_id" } }));
        Assert.Throws<ArgumentException>(() => doc.SetScript(new("", "BadFormula", "Crystal", "Number", "1 + * 2")));
        var init = doc.Layout.Scripts.Single(s => s.Name == "SharedInit");
        var cycle = new ScriptChange("", init.Name, "Crystal", init.ResultType, "{@SharedInit}") { Ordinal = init.Ordinal };
        Assert.Contains("Circular formula", Assert.Throws<ArgumentException>(() => doc.SetScript(cycle)).Message);
        Assert.Throws<ArgumentException>(() => doc.SetParameter(new("/1", "Delete", Name: "Pm-customer.customer_id")));
        Assert.Throws<ArgumentException>(() => doc.InsertControl(new("/1", 0, "Subreport", "Nested", new(0, 0, 2000, 300)) { CreateSubreport = true }));
        Assert.Throws<ArgumentException>(() => new NativeEdit(rev,
            Changes: new DesignChanges { Bounds = { [titleLbl.Id] = titleLbl.Bounds with { Left = 150 } } },
            Insert: new NewControl("", -1, "Text", "FailInsert", new(0, 0, 1000, 200), "bad")).Apply(doc));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(new("", detName.FormatIndex!.Value), [new("ObjectName", "TitleLbl")])));

        // Rebinding the sole placement of a field removes it from the placed donor pool; rebinding back without a donor is rejected cleanly.
        var detAcct = doc.Layout.Sections[2].Objects.Single(o => o.Name == "DetAccount");
        byte[] oneWay = doc.SaveDesign(new DesignChanges { Bindings = { [detAcct.Id] = "customer.name" } });
        var oneWayDoc = ReportDocument.Open(oneWay);
        var detAcct2 = oneWayDoc.Layout.Sections[2].Objects.Single(o => o.Name == "DetAccount");
        Assert.Throws<ArgumentException>(() => oneWayDoc.SaveDesign(new DesignChanges { Bindings = { [detAcct2.Id] = "customer.account_code" } }));
        Assert.Equal(oneWay, oneWayDoc.SaveDesign(new()));

        Assert.Equal(snapshot, orig);
        Assert.Equal(snapshot, doc.SaveDesign(new()));
    }

    [Fact]
    public async Task NewlyAuthoredReportParameterLinksSurviveSlotDeletionUndoRedoAndReopen()
    {
        var undoStack = new Stack<byte[]>();
        var redoStack = new Stack<byte[]>();
        byte[] current = ReportDocument.CreateBlank();

        void Apply(Func<byte[], byte[]> edit)
        {
            undoStack.Push(current);
            redoStack.Clear();
            current = edit(current);
        }
        void Undo() { redoStack.Push(current); current = undoStack.Pop(); }
        void Redo() { undoStack.Push(current); current = redoStack.Pop(); }

        Apply(b => ReportDocument.Open(b).InsertControl(new("", 0, "Text", "DocTitle", new(0, 0, 4800, 260), "Authored Invoice")));
        Apply(b => ReportDocument.Open(b).SetParameter(new("", "Create", Definition: new() { Name = "DraftUnused", Type = "String", PromptText = "Temp", DefaultValue = "X" })));
        Apply(b => ReportDocument.Open(b).SetParameter(new("", "Create", Definition: new() { Name = "InvoiceCode", Type = "String", PromptText = "Invoice code", DefaultValue = "INV-100" })));
        Apply(b => ReportDocument.Open(b).SetScript(new("", "DisplayCode", "Crystal", "String", "\"Ref: \" & {?InvoiceCode}")));
        Apply(b => ReportDocument.Open(b).InsertControl(new("", 2, "Field", "CodeField", new(0, 0, 3600, 240)) { BindingKind = "Formula", Binding = "@DisplayCode" }));
        Apply(b => ReportDocument.Open(b).InsertControl(new("", 2, "Subreport", "ChildLines", new(0, 300, 6400, 600)) { CreateSubreport = true, ReportName = "ChildLines" }));
        Apply(b => ReportDocument.Open(b).SetParameter(new("/1", "Create", Definition: new() { Name = "LineCode", Type = "String", PromptText = "Line code", DefaultValue = "UNLINKED" })));
        Apply(b => ReportDocument.Open(b).InsertControl(new("/1", 0, "Text", "ChildTitle", new(0, 0, 3600, 240), "Line Details")));
        Apply(b => ReportDocument.Open(b).InsertControl(new("/1", 2, "Field", "LineCodeField", new(0, 0, 3600, 240)) { BindingKind = "Parameter", Binding = "?LineCode" }));

        Apply(b =>
        {
            var d = ReportDocument.Open(b);
            var sub = d.Layout.Sections[2].Objects.Single(o => o.Name == "ChildLines");
            return d.SetSubreportLink(new(sub.Id, "LineCode", "?InvoiceCode", "Add"));
        });
        byte[] afterLink = current;

        // Deleting slot 0 (DraftUnused) must renumber the parent tag-262 slot for ?InvoiceCode (1 -> 0).
        Apply(b => ReportDocument.Open(b).SetParameter(new("", "Delete", Name: "DraftUnused")));
        Apply(b =>
        {
            var d = ReportDocument.Open(b);
            var ct = d.Layout.Subreports[0].Layout.Sections[0].Objects.Single(o => o.Name == "ChildTitle");
            return d.SaveDesign(new DesignChanges { Labels = { [ct.Id] = "Line Details v2" } });
        });
        Apply(b =>
        {
            var d = ReportDocument.Open(b);
            var pt = d.Layout.Sections[0].Objects.Single(o => o.Name == "DocTitle");
            return d.SaveDesign(new DesignChanges { Labels = { [pt.Id] = "Authored Invoice Final" } });
        });
        byte[] finalBeforeUndo = current;

        Undo(); Undo(); Undo();
        Assert.Equal(afterLink, current);
        Assert.Equal("?InvoiceCode", Assert.Single(ReportDocument.Open(current).Layout.Sections[2].Objects.Single(o => o.Name == "ChildLines").SubreportLinks!).Source);

        Undo();
        Assert.Null(ReportDocument.Open(current).Layout.Sections[2].Objects.Single(o => o.Name == "ChildLines").SubreportLinks);

        Redo(); Redo(); Redo(); Redo();
        Assert.Equal(finalBeforeUndo, current);

        byte[] saved = ReportDocument.Open(current).WithModificationClocks(ReportDocument.CreateBlank(), new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Unspecified));
        AssertReopenAndNoOp(saved);
        var reopened = ReportDocument.Open(saved);
        var link = Assert.Single(reopened.Layout.Sections[2].Objects.Single(o => o.Name == "ChildLines").SubreportLinks!);
        Assert.Equal(("LineCode", "?InvoiceCode"), (link.Parameter, link.Source));

        var input = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new { } },
            parameters = new { InvoiceCode = "INV-2026-99" },
            subreports = new Dictionary<string, object> { ["/1"] = new[] { new { } } }
        });
        string text = await RenderAllPagesTextAsync(saved, input);
        Assert.Contains("Authored Invoice Final", text);
        Assert.Contains("Ref: INV-2026-99", text);
        Assert.Contains("Line Details v2", text);
        Assert.Contains("INV-2026-99", text);
        Assert.DoesNotContain("UNLINKED", text);
    }
}
