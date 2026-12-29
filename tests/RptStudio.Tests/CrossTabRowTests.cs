using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class CrossTabRowTests
{
    private static readonly byte[] Invoice = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
    private static readonly byte[] GroupFooter = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAgingGroupFooter.rpt"));
    private static readonly byte[] RecordSort = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAgingRecordSort.rpt"));
    private static readonly byte[] ReportFooter = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAgingReportFooter.rpt"));
    private static readonly byte[] Gallery = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ComponentGallery.rpt"));

    private static FormatTarget Target(ReportDocument doc)
    {
        var obj = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        return new("", obj.FormatIndex!.Value) { CrossTabExpert = true };
    }

    private static FormatProperty Row(ReportDocument doc) =>
        doc.InspectFormat(Target(doc)).Properties.Single(p => p.Key == "RowFields");

    private static FormatProperty Column(ReportDocument doc) =>
        doc.InspectFormat(Target(doc)).Properties.Single(p => p.Key == "ColumnFields");

    private static byte[] Change(ReportDocument doc, string field, params PropertyEdit[] more) =>
        doc.SetObjectFormat(new(Target(doc), [new("RowFields", field), ..more]));

    private static byte[] PlaceFields(byte[] sourceBytes, params string[] fields)
    {
        byte[] bytes = sourceBytes;
        int top = 0;
        foreach (string source in fields)
        {
            var doc = ReportDocument.Open(bytes);
            int details = doc.Layout.Sections.Select((s, i) => (s, i))
                .First(p => p.s.Name.StartsWith("Details", StringComparison.OrdinalIgnoreCase)).i;
            string name = "RowChoice_" + source.Replace('.', '_');
            bytes = doc.InsertControl(new("", details, "Field", name, new(0, top, 1200, 240)) { Binding = source });
            top += 260;
        }
        return bytes;
    }

    // Standard designer path: start from a supplied template, place any extra text fields
    // via InsertControl, then switch the row via SetObjectFormat.
    private static byte[] EditableRowReport(bool withAlias = false, params string[] extraFields)
    {
        byte[] bytes = withAlias ? GroupFooter : Invoice;
        string[] toAdd = extraFields.Length > 0 ? extraFields :
            withAlias ? ["customer.tier"] : ["invoice.currency_code", "customer.tier"];
        bytes = PlaceFields(bytes, toAdd);
        return Change(ReportDocument.Open(bytes), "invoice.currency_code");
    }

    private static byte[] WithRowField(byte[] sourceBytes, string rowSource, string? bandAlias = null)
    {
        return NativeReportFixture.ReplaceContents(sourceBytes, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var gridStart = records.Single(r => r.Tag == 185);
            int gridEnd = records.FindIndex(records.IndexOf(gridStart) + 1, r => r.Tag == 186);
            var frame = gridStart.ParseChildren().First(r => r.Tag == 184);
            var outer = frame.ParseChildren().First(r => r.Tag == 158);
            int id = BinaryPrimitives.ReadUInt16BigEndian(frame.Data.AsSpan(8 + outer.Data.Length + 20));
            string orderName = FormattableString.Invariant($"Row #{id + 1} Order");

            var mgr = records.FindIndex(r => r.Tag == 111);
            var mgrEnd = records.FindIndex(mgr + 1, r => r.Tag == 112);
            var dbRecords = records.GetRange(mgr + 1, mgrEnd - mgr - 1).Where(r => r.Tag == 115).ToList();
            string bare = rowSource[(rowSource.LastIndexOf('.') + 1)..];
            int dbSlot = -1;
            int width = 255, byteLength = 131070;
            for (int i = 0; i < dbRecords.Count; i++)
            {
                var body = dbRecords[i].ParseChildren().First(r => r.Tag == 114).ParseChildren().First(r => r.Tag == 113);
                if (body.ReadMutf8String(0, out int after) is { } name && name.Equals(bare, StringComparison.OrdinalIgnoreCase))
                {
                    dbSlot = i;
                    byte type = body.Data[after];
                    width = type == 11 ? BinaryPrimitives.ReadUInt16BigEndian(body.Data.AsSpan(after + 1)) : 64;
                    byteLength = type == 11 ? BinaryPrimitives.ReadInt32BigEndian(body.Data.AsSpan(^4)) : 128;
                    break;
                }
            }
            if (dbSlot < 0) throw new InvalidOperationException($"Field '{rowSource}' is not declared.");

            var rowBands = records.GetRange(records.IndexOf(gridStart), gridEnd - records.IndexOf(gridStart))
                .Where(r => r.Tag is 210 or 211).ToArray();
            var band = rowBands[2];
            int a = records.IndexOf(band), b = records.IndexOf(rowBands[3]);
            var axis = records.GetRange(a, b - a).Single(r => r.Tag == 229);
            axis.ReadMutf8String(0, out int used);
            byte[] newAxis = NativeControlWriter.Frame(229, [..NativeControlWriter.String(rowSource), 0, ..NativeControlWriter.UInt16(dbSlot), ..axis.Data[(used + 3)..]]);

            var inner = band.ParseChildren().First(r => r.Tag == 205);
            var header = inner.ParseChildren().First(r => r.Tag == 203);
            string alias = bandAlias ?? (header.Data.Length == 32 ? "" : rowSource);
            byte[] newBand = NativeControlWriter.Frame(210, [..NativeControlWriter.Frame(205,
                NativeControlWriter.Frame(203, [..header.Data[..27], ..NativeControlWriter.String(alias)])), 0, 0]);

            var field = new NativeGroupField(rowSource, 0, dbSlot, width, byteLength);
            var order = records.GetRange(mgr + 1, mgrEnd - mgr - 1).Where(r => r.Tag == 119).ElementAt(1);
            var groupName = records.GetRange(mgr + 1, mgrEnd - mgr - 1).Where(r => r.Tag == 121).ElementAt(0);
            byte[] newOrder = NativeGroupRecords.OrderFormula(field, orderName);
            byte[] newName = NativeGroupRecords.NameField(field, id, 2);

            var edits = new SortedDictionary<int, (int Size, byte[] Data)>
            {
                [axis.StreamOffset] = (8 + axis.Data.Length, newAxis),
                [band.StreamOffset] = (8 + band.Data.Length, newBand),
                [order.StreamOffset] = (8 + order.Data.Length, newOrder),
                [groupName.StreamOffset] = (8 + groupName.Data.Length, newName)
            };
            using var output = new MemoryStream();
            int pos = 0;
            foreach (var (start, edit) in edits)
            {
                output.Write(payload.AsSpan(pos, start - pos));
                output.Write(edit.Data);
                pos = start + edit.Size;
            }
            output.Write(payload.AsSpan(pos));
            return ContentsCodec.Encode(output.ToArray(), envelope);
        });
    }

    [Fact]
    public async Task SwitchSuppliedInvoiceAgingGroupFooterFromFormulaRowToDatabaseAndBackExactBytes()
    {
        // Unmodified supplied Crystal-saved template: Row = @AgingBucket, DB text fields = invoice.currency_code, region.name.
        var doc = ReportDocument.Open(GroupFooter);
        var row = Row(doc);
        Assert.Equal("@AgingBucket", row.Value);
        Assert.Equal("choice", row.Input);
        Assert.Equal(new[] { "@AgingBucket", "invoice.currency_code", "region.name" },
            row.Choices!.Select(c => c.Value));
        Assert.Equal(GroupFooter, Change(doc, "@AgingBucket"));

        // Fictional rows designed so @AgingBucket groups differ completely from invoice.currency_code groups.
        var rows = JsonSerializer.SerializeToElement(new
        {
            reportDate = "2026-03-01",
            rows = new[]
            {
                new { due_date = "2026-03-10", currency_code = "USD", name = "East", amount_gross = 100.00, amount_net = 100, invoice_id = 1 },
                new { due_date = "2026-01-15", currency_code = "USD", name = "East", amount_gross = 25.00, amount_net = 25, invoice_id = 2 },
                new { due_date = "2026-03-05", currency_code = "EUR", name = "West", amount_gross = 40.00, amount_net = 40, invoice_id = 3 },
                new { due_date = "2026-01-10", currency_code = "EUR", name = "West", amount_gross = 15.00, amount_net = 15, invoice_id = 4 }
            }
        });

        // Baseline @AgingBucket preview: 31-60 (25 / 15 / 40) and Current (100 / 40 / 140).
        var beforeObj = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var beforePreview = doc.PreviewCrossTab(beforeObj.Id, rows.GetRawText(), 0);
        Assert.Equal(new[] { "@AgingBucket", "East", "West", "Total" }, beforePreview.Headers);
        Assert.Collection(beforePreview.Rows,
            r => Assert.Equal(new[] { "31-60", "25.00", "15.00", "40.0000" }, r),
            r => Assert.Equal(new[] { "Current", "100.00", "40.00", "140.0000" }, r),
            r => Assert.Equal(new[] { "Total", "125.00", "55.00", "180.00" }, r));

        // Change @AgingBucket -> invoice.currency_code.
        var changed = Change(doc, "invoice.currency_code");
        var beforeRecords = TslvReader.ReadAll(NativeReportFixture.Payload(GroupFooter));
        var afterRecords = TslvReader.ReadAll(NativeReportFixture.Payload(changed));
        Assert.Equal(beforeRecords.Count, afterRecords.Count);
        Assert.Equal(new[] { 119, 121, 210, 229 }, beforeRecords.Zip(afterRecords)
            .Where(pair => !pair.First.Data.SequenceEqual(pair.Second.Data))
            .Select(pair => (int)pair.First.Tag));
        // The user formula @AgingBucket (first tag 119) is preserved byte-for-byte.
        Assert.Equal(beforeRecords.First(r => r.Tag == 119).Data, afterRecords.First(r => r.Tag == 119).Data);

        var reopened = ReportDocument.Open(changed);
        Assert.Equal("invoice.currency_code", Row(reopened).Value);
        Assert.Equal("choice", Row(reopened).Input);
        Assert.Equal(new[] { "@AgingBucket", "invoice.currency_code", "region.name" },
            Row(reopened).Choices!.Select(c => c.Value));

        // New group memberships and sums: EUR (0 / 55 / 55) and USD (125 / 0 / 125).
        var afterObj = reopened.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var afterPreview = reopened.PreviewCrossTab(afterObj.Id, rows.GetRawText(), 0);
        Assert.Equal(new[] { "invoice.currency_code", "East", "West", "Total" }, afterPreview.Headers);
        Assert.Collection(afterPreview.Rows,
            r => Assert.Equal(new[] { "EUR", "0.00", "55.00", "55.0000" }, r),
            r => Assert.Equal(new[] { "USD", "125.00", "0.00", "125.0000" }, r),
            r => Assert.Equal(new[] { "Total", "125.00", "55.00", "180.00" }, r));

        var printed = await PrintedReport.RenderAsync(changed, rows);
        Assert.Empty(printed.Warnings);
        var pdfText = Regex.Replace(PrintedReport.ReadPage(printed.Pdf, 1).Text, @"\s+", " ");
        Assert.Contains("EUR 55.00 55.0000", pdfText);
        Assert.Contains("USD 125.00 125.0000", pdfText);
        Assert.DoesNotContain("31-60", pdfText);

        // Reverse back to @AgingBucket: exact byte-for-byte payload match with unmodified InvoiceAgingGroupFooter.rpt.
        var reversed = Change(reopened, "@AgingBucket");
        Assert.Equal(NativeReportFixture.Payload(GroupFooter), NativeReportFixture.Payload(reversed));
        var revDoc = ReportDocument.Open(reversed);
        Assert.Equal("@AgingBucket", Row(revDoc).Value);
        var revObj = revDoc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        Assert.Equal(beforePreview.Rows, revDoc.PreviewCrossTab(revObj.Id, rows.GetRawText(), 0).Rows);
    }

    [Fact]
    public async Task AStoredColumnPercentageSurvivesChangesToBothAxes()
    {
        byte[] file = CrossTabLevelTests.ColumnPercentage(PlaceFields(Invoice, "customer.tier"));
        var changed = Change(ReportDocument.Open(file), "customer.tier", new PropertyEdit("ColumnFields", "invoice.due_date"));
        var reopened = ReportDocument.Open(changed);
        Assert.Equal("customer.tier", Row(reopened).Value);
        Assert.Equal("invoice.due_date", Column(reopened).Value);
        var grid = reopened.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var rows = JsonSerializer.SerializeToElement(new[] {
            new { due_date = "2026-03-10", tier = "Gold", amount_gross = 10, invoice_id = 1 },
            new { due_date = "2026-03-10", tier = "Silver", amount_gross = 30, invoice_id = 2 }
        });
        var preview = reopened.PreviewCrossTab(grid.Id, rows.GetRawText(), 0);
        Assert.Equal(["Gold", "25.00", "25.00"], preview.Rows[0]);
        var printed = await PrintedReport.RenderAsync(changed, rows);
        Assert.Contains("Gold 25.00 25.00", PrintedReport.ReadPage(printed.Pdf, 1).Text);
        var restored = Change(reopened, "@AgingBucket", new PropertyEdit("ColumnFields", "region.name"));
        static byte[] StoredSum(byte[] report) => TslvReader.ReadAll(NativeReportFixture.Payload(report)).First(r => r.Tag == 127).Data;
        Assert.Equal(StoredSum(file), StoredSum(changed));
        Assert.Equal(StoredSum(file), StoredSum(restored));
        Assert.Equal("@AgingBucket", Row(ReportDocument.Open(restored)).Value);
        Assert.Equal("region.name", Column(ReportDocument.Open(restored)).Value);
    }

    [Fact]
    public async Task NormalDesignerPathOnInvoiceAgingSwitchesFormulaRowToPlacedTextFieldAndBack()
    {
        // Unmodified InvoiceAging.rpt already exposes @AgingBucket and region.name.
        var initial = ReportDocument.Open(Invoice);
        Assert.Equal("choice", Row(initial).Input);
        Assert.Equal(new[] { "@AgingBucket", "region.name" }, Row(initial).Choices!.Select(c => c.Value));
        Assert.Equal("choice", Row(ReportDocument.Open(RecordSort)).Input);
        Assert.Equal("choice", Row(ReportDocument.Open(ReportFooter)).Input);

        // Designer inserts a text field (customer.tier) using the normal editor command, then switches the row.
        var withTier = PlaceFields(Invoice, "customer.tier");
        var doc = ReportDocument.Open(withTier);
        Assert.Equal(new[] { "@AgingBucket", "customer.tier", "region.name" }, Row(doc).Choices!.Select(c => c.Value));

        var changed = Change(doc, "customer.tier");
        var reopened = ReportDocument.Open(changed);
        Assert.Equal("customer.tier", Row(reopened).Value);
        var obj = reopened.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var rows = JsonSerializer.SerializeToElement(new
        {
            reportDate = "2026-03-01",
            rows = new[]
            {
                new { due_date = "2026-03-10", tier = "Gold", name = "East", amount_gross = 80.00, invoice_id = 1 },
                new { due_date = "2026-01-15", tier = "Gold", name = "West", amount_gross = 20.00, invoice_id = 2 },
                new { due_date = "2026-03-05", tier = "Silver", name = "West", amount_gross = 50.00, invoice_id = 3 }
            }
        });
        var preview = reopened.PreviewCrossTab(obj.Id, rows.GetRawText(), 0);
        Assert.Equal(new[] { "customer.tier", "East", "West", "Total" }, preview.Headers);
        Assert.Collection(preview.Rows,
            r => Assert.Equal(new[] { "Gold", "80.00", "20.00", "100.00" }, r),
            r => Assert.Equal(new[] { "Silver", "0.00", "50.00", "50.00" }, r),
            r => Assert.Equal(new[] { "Total", "80.00", "70.00", "150.00" }, r));

        var printed = await PrintedReport.RenderAsync(changed, rows);
        Assert.Empty(printed.Warnings);
        var page = PrintedReport.ReadPage(printed.Pdf, 1);
        Assert.Contains("Gold 80.00 20.00 100.00", page.Text);
        Assert.Contains("Silver 0.00 50.00 50.00", page.Text);
        Assert.Contains("Total 80.00 70.00 150.00", page.Text);

        // Reverse back to @AgingBucket and verify regrouping returns to aging buckets.
        var reversed = Change(reopened, "@AgingBucket");
        var revDoc = ReportDocument.Open(reversed);
        Assert.Equal("@AgingBucket", Row(revDoc).Value);
        var revObj = revDoc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        Assert.Equal(new[] { "31-60", "Current", "Total" }, revDoc.PreviewCrossTab(revObj.Id, rows.GetRawText(), 0).Rows.Select(r => r[0]));
        // Second round-trip is exact byte-for-byte once the template width is normalized to Crystal's saved 16/32.
        Assert.Equal(NativeReportFixture.Payload(reversed),
            NativeReportFixture.Payload(Change(ReportDocument.Open(Change(revDoc, "customer.tier")), "@AgingBucket")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectAnExistingTextFieldWithoutChangingTheColumnOrSummaries(bool withAlias)
    {
        var original = EditableRowReport(withAlias);
        var doc = ReportDocument.Open(original);
        var row = Row(doc);
        Assert.Equal("invoice.currency_code", row.Value);
        Assert.Equal("choice", row.Input);
        Assert.Equal(new[] { "@AgingBucket", "customer.tier", "invoice.currency_code", "region.name" },
            row.Choices!.Select(o => o.Value));
        // No-op returns exact original bytes.
        Assert.Equal(original, Change(doc, "invoice.currency_code"));

        var changed = Change(doc, "customer.tier");
        var reopened = ReportDocument.Open(changed);
        Assert.Equal("customer.tier", Row(reopened).Value);
        Assert.Equal("choice", Row(reopened).Input);

        CrossTabDefinition Grid(ReportDocument d) => d.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null).CrossTab!;
        var beforeGrid = Grid(doc);
        var afterGrid = Grid(reopened);
        Assert.Equal([new CrossTabAxis("customer.tier", null)], afterGrid.Rows);
        Assert.Equal(beforeGrid.Columns, afterGrid.Columns);
        Assert.Equal(beforeGrid.Measures, afterGrid.Measures);
        Assert.Equal(beforeGrid.Options, afterGrid.Options);
        Assert.Equal(beforeGrid.CellLayouts.Select(c => (c.RowLevel, c.ColumnLevel, c.Box, c.MarginLeftTwips, c.MarginTopTwips)),
            afterGrid.CellLayouts.Select(c => (c.RowLevel, c.ColumnLevel, c.Box, c.MarginLeftTwips, c.MarginTopTwips)));
        for (int i = 0; i < beforeGrid.CellLayouts.Count; i++)
            Assert.Equal(beforeGrid.CellLayouts[i].SummaryFormats, afterGrid.CellLayouts[i].SummaryFormats);

        var beforeRecords = TslvReader.ReadAll(NativeReportFixture.Payload(original));
        var afterRecords = TslvReader.ReadAll(NativeReportFixture.Payload(changed));
        Assert.Equal(beforeRecords.Count, afterRecords.Count);
        // InvoiceAgingGroupFooter stores 255/131070 for both text fields, so tag 121 bytes stay identical there;
        // InvoiceAging stores distinct column widths, so tag 121 changes too.
        int[] expectedTags = withAlias ? [119, 210, 229] : [119, 121, 229];
        Assert.Equal(expectedTags, beforeRecords.Zip(afterRecords)
            .Where(pair => !pair.First.Data.SequenceEqual(pair.Second.Data))
            .Select(pair => (int)pair.First.Tag));

        // No-op on changed report and exact byte-level reversal back to original.
        Assert.Equal(changed, Change(reopened, "customer.tier"));
        var reversed = Change(reopened, "invoice.currency_code");
        Assert.Equal(NativeReportFixture.Payload(original), NativeReportFixture.Payload(reversed));
        Assert.Equal(beforeGrid.Rows, Grid(ReportDocument.Open(reversed)).Rows);
    }

    [Fact]
    public async Task RegroupFictionalRowsInPreviewAndPdf()
    {
        var original = EditableRowReport(withAlias: false);
        var changed = Change(ReportDocument.Open(original), "customer.tier");
        var doc = ReportDocument.Open(changed);
        var obj = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var rows = JsonSerializer.SerializeToElement(new
        {
            reportDate = "2026-03-01",
            rows = new[]
            {
                new { currency_code = "USD", tier = "Gold", name = "East", amount_gross = 120.50, invoice_id = 1 },
                new { currency_code = "EUR", tier = "Silver", name = "West", amount_gross = 40.00, invoice_id = 2 },
                new { currency_code = "USD", tier = "Gold", name = "West", amount_gross = 30.25, invoice_id = 3 },
                new { currency_code = "EUR", tier = "Silver", name = "East", amount_gross = 10.00, invoice_id = 4 }
            }
        });

        var preview = doc.PreviewCrossTab(obj.Id, rows.GetRawText(), 0);
        Assert.Equal(new[] { "customer.tier", "East", "West", "Total" }, preview.Headers);
        Assert.Collection(preview.Rows,
            r => Assert.Equal(new[] { "Gold", "120.50", "30.25", "150.75" }, r),
            r => Assert.Equal(new[] { "Silver", "10.00", "40.00", "50.00" }, r),
            r => Assert.Equal(new[] { "Total", "130.50", "70.25", "200.75" }, r));

        var printed = await PrintedReport.RenderAsync(changed, rows);
        Assert.Empty(printed.Warnings);
        var page = PrintedReport.ReadPage(printed.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Contains("East West Total", page.Text);
        Assert.Contains("Gold 120.50 30.25 150.75", page.Text);
        Assert.Contains("Silver 10.00 40.00 50.00", page.Text);
        Assert.Contains("Total 130.50 70.25 200.75", page.Text);
        Assert.DoesNotContain("USD 120.50", page.Text);

        var reversed = Change(doc, "invoice.currency_code");
        var revDoc = ReportDocument.Open(reversed);
        var revObj = revDoc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var revPreview = revDoc.PreviewCrossTab(revObj.Id, rows.GetRawText(), 0);
        Assert.Equal(new[] { "invoice.currency_code", "East", "West", "Total" }, revPreview.Headers);
        Assert.Collection(revPreview.Rows,
            r => Assert.Equal(new[] { "EUR", "10.00", "40.00", "50.00" }, r),
            r => Assert.Equal(new[] { "USD", "120.50", "30.25", "150.75" }, r),
            r => Assert.Equal(new[] { "Total", "130.50", "70.25", "200.75" }, r));
        var revPrinted = await PrintedReport.RenderAsync(reversed, rows);
        Assert.Empty(revPrinted.Warnings);
        var revPage = PrintedReport.ReadPage(revPrinted.Pdf, 1);
        Assert.Contains("EUR 10.00 40.00 50.00", revPage.Text);
        Assert.Contains("USD 120.50 30.25 150.75", revPage.Text);
        Assert.Contains("Total 130.50 70.25 200.75", revPage.Text);
        Assert.DoesNotContain("Gold 120.50", revPage.Text);
    }

    [Fact]
    public void ApplyRowColumnCalculationAndStyleAsOneEdit()
    {
        var original = EditableRowReport(withAlias: false);
        var doc = ReportDocument.Open(original);
        var saved = Change(doc, "customer.tier",
            new("ColumnFields", "invoice.due_date"),
            new("SummaryOperation0", "Average"),
            new("ShowGrid", "false"),
            new("SuppressRowGrandTotals", "true"));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("customer.tier", Row(reopened).Value);
        Assert.Equal("invoice.due_date", Column(reopened).Value);
        var grid = reopened.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null).CrossTab!;
        Assert.Equal("Average", grid.Measures[0].Function);
        Assert.Equal("DistinctCount", grid.Measures[1].Function);
        Assert.False(grid.Options.ShowGrid);
        Assert.False(grid.Options.RowGrandTotals);
        Assert.True(grid.Options.ColumnGrandTotals);
        Assert.Equal("invoice.currency_code", Row(doc).Value);
        Assert.Throws<ArgumentException>(() => Change(doc, "customer.tier", new PropertyEdit("ShowGrid", "invalid")));
    }

    [Fact]
    public void TheNewRowBelongsOnlyToTheChild()
    {
        var file = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "Lines", new(0, 0, 9000, 1200)) { Report = GroupFooter, ReportName = "Lines.rpt" });
        var parent = ReportDocument.Open(file);
        var child = parent.Layout.Subreports.Single();
        var grid = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var target = new FormatTarget(child.Id, grid.FormatIndex!.Value) { CrossTabExpert = true };

        var saved = parent.SetObjectFormat(new(target, [new("RowFields", "invoice.currency_code")]));
        Assert.Equal(NativeReportFixture.StreamBytes(file), NativeReportFixture.StreamBytes(saved));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("invoice.currency_code", reopened.InspectFormat(target).Properties.Single(p => p.Key == "RowFields").Value);

        var restored = reopened.SetObjectFormat(new(target, [new("RowFields", "@AgingBucket")]));
        Assert.Equal(NativeReportFixture.StreamBytes(file), NativeReportFixture.StreamBytes(restored));
        Assert.Equal("@AgingBucket", ReportDocument.Open(restored).InspectFormat(target).Properties.Single(p => p.Key == "RowFields").Value);
    }

    [Theory]
    [InlineData("invoice.currency_code", "choice")]
    [InlineData("Currency bucket", "readonly")]
    public void PreserveACustomAliasAndUpdateOnlyTheDefaultAlias(string alias, string input)
    {
        var file = WithRowField(EditableRowReport(withAlias: false), "invoice.currency_code", alias);
        var doc = ReportDocument.Open(file);
        Assert.Equal(input, Row(doc).Input);
        if (input == "readonly")
        {
            Assert.Throws<ArgumentException>(() => Change(doc, "customer.tier"));
            return;
        }
        var saved = Change(doc, "customer.tier");
        var before = TslvReader.ReadAll(NativeReportFixture.Payload(file));
        var after = TslvReader.ReadAll(NativeReportFixture.Payload(saved));
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(new[] { 119, 121, 210, 229 }, before.Zip(after)
            .Where(pair => !pair.First.Data.SequenceEqual(pair.Second.Data))
            .Select(pair => (int)pair.First.Tag));
        Assert.Equal("choice", Row(ReportDocument.Open(saved)).Input);
    }

    [Fact]
    public void UnsupportedLayoutsAndUnsupportedFormulasStayReadOnly()
    {
        // Legacy/incomplete cross-tab stays read-only.
        var galleryDoc = ReportDocument.Open(Gallery);
        Assert.Equal("readonly", Row(galleryDoc).Input);
        Assert.Throws<ArgumentException>(() => Change(galleryDoc, "CReport_Models_Customer.CustomerName"));

        // Date row stays read-only (no date grouping extended).
        var dateRow = WithRowField(EditableRowReport(withAlias: false), "invoice.due_date", "");
        var dateDoc = ReportDocument.Open(dateRow);
        Assert.Equal("readonly", Row(dateDoc).Input);
        Assert.Throws<ArgumentException>(() => Change(dateDoc, "customer.tier"));

        // Basic-syntax formula row stays read-only.
        var baseDoc = ReportDocument.Open(GroupFooter);
        var bucket = baseDoc.Layout.Scripts.Single(s => s.Name == "AgingBucket");
        var basicFormula = baseDoc.SetScript(new("", bucket.Name, "Basic", "String", "Formula = {region.name}") { Ordinal = bucket.Ordinal });
        var basicDoc = ReportDocument.Open(basicFormula);
        Assert.Equal("readonly", Row(basicDoc).Input);
        Assert.Throws<ArgumentException>(() => Change(basicDoc, "invoice.currency_code"));

        // Print-time identifier (PageNumber) in formula row stays read-only.
        var pageFormula = baseDoc.SetScript(new("", bucket.Name, "Crystal", "String", """ToText(PageNumber) & {region.name}""") { Ordinal = bucket.Ordinal });
        var pageDoc = ReportDocument.Open(pageFormula);
        Assert.Equal("readonly", Row(pageDoc).Input);
        Assert.Throws<ArgumentException>(() => Change(pageDoc, "invoice.currency_code"));

        // Summary function in formula row stays read-only.
        var summaryFormula = baseDoc.SetScript(new("", bucket.Name, "Crystal", "String", """ToText(Sum({invoice.amount_gross}))""") { Ordinal = bucket.Ordinal });
        var summaryDoc = ReportDocument.Open(summaryFormula);
        Assert.Equal("readonly", Row(summaryDoc).Input);
        Assert.Throws<ArgumentException>(() => Change(summaryDoc, "invoice.currency_code"));

        // Non-text formula (Number) stays read-only.
        var numberFormula = baseDoc.SetScript(new("", bucket.Name, "Crystal", "Number", "{invoice.amount_gross}") { Ordinal = bucket.Ordinal });
        var numberDoc = ReportDocument.Open(numberFormula);
        Assert.Equal("readonly", Row(numberDoc).Input);
        Assert.Throws<ArgumentException>(() => Change(numberDoc, "invoice.currency_code"));

        // Extra row band (multi-level row layout) stays read-only.
        var multiLevel = NativeReportFixture.ReplaceContents(GroupFooter, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var lastRowEnd = records.Last(r => r.Tag == 211);
            int at = NativeFieldPool.EndOf(records, lastRowEnd);
            byte[] extraBand = [..NativeControlWriter.Frame(210, []), ..NativeControlWriter.Frame(211, [])];
            return ContentsCodec.Encode([..payload[..at], ..extraBand, ..payload[at..]], envelope);
        });
        var multiDoc = ReportDocument.Open(multiLevel);
        Assert.Equal("readonly", Row(multiDoc).Input);
        Assert.Throws<ArgumentException>(() => Change(multiDoc, "invoice.currency_code"));
    }

    [Fact]
    public void DuplicateBareColumnNamesAndDuplicateFormulaNamesAreRefused()
    {
        // customer.name and region.name share bare column name "name".
        var withCollision = EditableRowReport(withAlias: false, "invoice.currency_code", "customer.tier", "customer.name");
        var doc = ReportDocument.Open(withCollision);
        var row = Row(doc);
        Assert.Equal("choice", row.Input);
        Assert.Equal(new[] { "@AgingBucket", "customer.tier", "invoice.currency_code" }, row.Choices!.Select(c => c.Value));
        Assert.Throws<ArgumentException>(() => Change(doc, "region.name"));
        Assert.Throws<ArgumentException>(() => Change(doc, "customer.name"));

        // If the current row itself has a colliding bare column name, the row stays read-only.
        var collidingCurrent = WithRowField(withCollision, "region.name", "");
        var collidingDoc = ReportDocument.Open(collidingCurrent);
        Assert.Equal("readonly", Row(collidingDoc).Input);
        Assert.Throws<ArgumentException>(() => Change(collidingDoc, "customer.tier"));

        // Duplicate AgingBucket formula name in pool 1 keeps @AgingBucket out of choices (read-only).
        var dupFormula = NativeReportFixture.ReplaceContents(GroupFooter, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var pool = NativeFieldPool.Locate(payload, records)!;
            var aging = pool.Entries(NativeFieldPool.Formula)[0];
            byte[] clone = payload.AsSpan(aging.StreamOffset, 8 + aging.Data.Length).ToArray();
            return ContentsCodec.Encode(pool.Append(NativeFieldPool.Formula, clone), envelope);
        });
        var dupDoc = ReportDocument.Open(dupFormula);
        Assert.Equal("readonly", Row(dupDoc).Input);
        Assert.Throws<ArgumentException>(() => Change(dupDoc, "invoice.currency_code"));
    }

    [Theory]
    [InlineData("row slot")]
    [InlineData("custom sort order")]
    [InlineData("row alias")]
    [InlineData("group slot")]
    [InlineData("group name")]
    [InlineData("order slot")]
    [InlineData("order expression")]
    [InlineData("order label")]
    [InlineData("trailing extension")]
    [InlineData("duplicate order formula")]
    [InlineData("shared order slot")]
    [InlineData("shared group name")]
    public void UnknownBindingsCustomOrderAndSharedReferencesStayReadOnly(string variation)
    {
        var baseReport = EditableRowReport(withAlias: true);
        var bytes = NativeReportFixture.ReplaceContents(baseReport, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var gridStart = records.IndexOf(records.Single(r => r.Tag == 185));
            int gridEnd = records.FindIndex(gridStart + 1, r => r.Tag == 186);
            var rowBands = records.GetRange(gridStart, gridEnd - gridStart).Where(r => r.Tag is 210 or 211).ToArray();
            var band = rowBands[2];
            int a = records.IndexOf(band), b = records.IndexOf(rowBands[3]);
            var axis = records.GetRange(a, b - a).Single(r => r.Tag == 229);
            axis.ReadMutf8String(0, out int start);
            int after = axis.StreamOffset + 8 + start;
            var order = records.Single(r => r.Tag == 119 && r.ParseChildren().Any(c => c.Tag == 118 &&
                c.ParseChildren().Any(v => v.Tag == 113 && v.ReadMutf8String(0, out _) == "Row #30465 Order")));
            var group = records.First(r => r.Tag == 121);
            if (variation == "trailing extension")
            {
                byte[] extended = NativeControlWriter.Frame(229, [..axis.Data, 0]);
                payload = [..payload[..axis.StreamOffset], ..extended, ..payload[(axis.StreamOffset + 8 + axis.Data.Length)..]];
            }
            else if (variation == "duplicate order formula")
            {
                var pool = NativeFieldPool.Locate(payload, records)!;
                var duplicate = NativeGroupRecords.OrderFormula(new NativeGroupField("customer.tier", 0, 6, 64, 128), "Row #30465 Order");
                payload = pool.Append(NativeFieldPool.Formula, duplicate);
            }
            else if (variation == "shared order slot")
            {
                // Point the column axis's order formula slot to the row's order slot (slot 1).
                var colAxis = records.Single(r => r.Tag == 229 && r.ReadMutf8String(0, out _) == "region.name");
                int ordSlotPos = colAxis.StreamOffset + 8 + colAxis.Data.Length - 82 - 2;
                payload[ordSlotPos + 1] = (byte)(1 ^ 229);
            }
            else if (variation == "shared group name")
            {
                // Point a non-grid placed field (tag 159) at the row's group-name pool slot (4, 0).
                var placed = records.Last(r => r.Tag == 159);
                int tailAt = placed.StreamOffset + 8 + placed.Data.Length - 12;
                payload[tailAt] = (byte)(4 ^ 159);
                payload[tailAt + 1] = (byte)(0 ^ 159);
                payload[tailAt + 2] = (byte)(0 ^ 159);
                payload[tailAt + 9] = (byte)(0 ^ 159);
                payload[tailAt + 10] = (byte)(0 ^ 159);
                payload[tailAt + 11] = (byte)(4 ^ 159);
            }
            else
            {
                int position = variation switch
                {
                    "row slot" => after + 2,
                    "custom sort order" => after + 4,
                    "row alias" => band.StreamOffset + 8 + band.Data.Length - 3,
                    "group slot" => after + 50,
                    "group name" => group.StreamOffset + 8 + group.Data.Length - 6,
                    "order slot" => after + 75,
                    "order expression" => order.StreamOffset + 8 + order.Data.Length - 30,
                    "order label" => after + 57,
                    _ => throw new InvalidOperationException()
                };
                payload[position] ^= 1;
            }
            return ContentsCodec.Encode(payload, envelope);
        });
        var doc = ReportDocument.Open(bytes);
        Assert.Equal("readonly", Row(doc).Input);
        Assert.Throws<ArgumentException>(() => Change(doc, "customer.tier"));
        var style = doc.SetObjectFormat(new(Target(doc), [new("ShowGrid", "false")]));
        Assert.Equal("readonly", Row(ReportDocument.Open(style)).Input);
    }

    [Theory]
    [InlineData("invoice.invoice_id")]
    [InlineData("invoice.amount_gross")]
    [InlineData("invoice.due_date")]
    [InlineData("Customer.Tier")]
    [InlineData("tier")]
    [InlineData("country.name")]
    [InlineData("@MissingFormula")]
    [InlineData("@Font_Color")]
    [InlineData("")]
    public void RejectUnknownOrIneligibleDirectEdits(string source)
    {
        var original = EditableRowReport(withAlias: false);
        var doc = ReportDocument.Open(original);
        Assert.Throws<ArgumentException>(() => Change(doc, source));
        Assert.Equal(original, Change(doc, "invoice.currency_code"));
    }

    [Fact]
    public void RejectDuplicateFormulaAndNonExpertRowEdits()
    {
        var original = EditableRowReport(withAlias: false);
        var doc = ReportDocument.Open(original);
        var property = new PropertyEdit("RowFields", "customer.tier");
        Assert.Throws<ArgumentException>(() => Change(doc, "customer.tier", property));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(Target(doc), [property with { Formula = "true" }])));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(Target(doc) with { CrossTabExpert = false }, [property])));
        Assert.Equal(original, Change(doc, "invoice.currency_code"));
    }

    [Fact]
    public void EditorPropertyResponseUsesCommonChoiceShapeForBothEditors()
    {
        var doc = ReportDocument.Open(GroupFooter);
        var sheet = doc.InspectFormat(Target(doc));
        var json = JsonSerializer.SerializeToElement(sheet, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var prop = json.GetProperty("properties").EnumerateArray()
            .Single(p => p.GetProperty("key").GetString() == "RowFields");
        Assert.Equal("Cross-Tab", prop.GetProperty("tab").GetString());
        Assert.Equal("Rows", prop.GetProperty("label").GetString());
        Assert.Equal("choice", prop.GetProperty("input").GetString());
        Assert.Equal("@AgingBucket", prop.GetProperty("value").GetString());
        var choices = prop.GetProperty("choices").EnumerateArray()
            .Select(c => (c.GetProperty("value").GetString(), c.GetProperty("label").GetString())).ToArray();
        Assert.Equal(new (string?, string?)[]
        {
            ("@AgingBucket", "@AgingBucket"),
            ("invoice.currency_code", "invoice.currency_code"),
            ("region.name", "region.name")
        }, choices);
    }
}
