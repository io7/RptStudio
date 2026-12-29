using System.Text.Json;
using System.Text.RegularExpressions;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class SavedRowsTests
{
    private static byte[] Report(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    [Fact]
    public void SavedRowReaderPreservesItsDiagnosticWhenChildRowsUsedTheBudget()
    {
        int remaining = 1;
        ulong fuel = 500_000_000;
        var blank = ReportDocument.CreateBlank();
        var error = Assert.Throws<InvalidDataException>(() => SavedPreviewData.ReadRows(blank, ref fuel, ref remaining));
        Assert.Contains("no saved rows", error.Message);
        Assert.Equal(1, remaining);
    }

    [SavedOrdersTest(child: true)]
    public void OnlySuccessfulSavedRowArraysConsumeTheSharedByteBudget()
    {
        var child = Report("SavedChildLines.rpt");
        int budget = PrintData.MaxJsonBytes;
        ulong fuel = 500_000_000;
        using var rows = SavedPreviewData.ReadRows(child, ref fuel, ref budget);
        int bytes = System.Text.Encoding.UTF8.GetByteCount(rows.RootElement.GetRawText());
        Assert.Equal(PrintData.MaxJsonBytes - bytes, budget);
        budget = bytes - 1;
        var error = Assert.Throws<InvalidDataException>(() => SavedPreviewData.ReadRows(child, ref fuel, ref budget));
        Assert.Contains("8 MiB", error.Message);
        Assert.Equal(bytes - 1, budget);
        budget = bytes;
        using var exact = SavedPreviewData.ReadRows(child, ref fuel, ref budget);
        Assert.Equal(0, budget);
        Assert.Equal(rows.RootElement.GetRawText(), exact.RootElement.GetRawText());
    }

    [Fact]
    public async Task ReportWithoutRowsAndUnreadableCacheHaveDifferentOutcomes()
    {
        using var data = JsonDocument.Parse("[]");
        var empty = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(ReportDocument.CreateBlank(), data.RootElement, useSavedRows: true));
        var incomplete = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(Report("ProductCatalog.rpt"), data.RootElement, useSavedRows: true));
        Assert.Contains("no saved rows", empty.Message);
        Assert.Contains("complete saved row set is unavailable", incomplete.Message);
    }

    [Theory]
    [InlineData(true, "row data is missing")]
    [InlineData(false, "saved data could not be read")]
    public async Task MissingAndTruncatedRowsExplainWhyThePreviewCannotRefresh(bool missing, string diagnostic)
    {
        const string stream = "SavedRecordsStream 4l";
        using var copy = new MemoryStream();
        copy.Write(Report("HeaderDetailSections.rpt"));
        copy.Position = 0;
        using (var root = RootStorage.Open(copy, StorageModeFlags.LeaveOpen))
        {
            if (missing) root.Delete(stream);
            else
            {
                using var rows = root.OpenStream(stream);
                rows.SetLength(1);
            }
        }

        var previous = JsonSerializer.SerializeToElement(new { rows = new[] { new { name = "Previous" } } });
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrintedReport.RenderAsync(copy.ToArray(), previous, useSavedRows: true));
        Assert.Contains(diagnostic, failure.Message);
    }

    [Fact]
    public async Task RefusesAPartialPreviewForDataBoundSubreports()
    {
        using var data = JsonDocument.Parse("[]");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(Report("LinkedSubreport.rpt"), data.RootElement, useSavedRows: true));
        Assert.Contains("data-bound subreports", error.Message);
    }

    [SavedOrdersTest(child: true), InvariantCulture]
    public async Task ParentAndChildReadTheirOwnNativeCachesAndReplayTheSixMonthlyPages()
    {
        var original = ControlTests.CreateSavedSubreport(Report("SavedOrders.rpt"), Report("SavedChildLines.rpt"));
        var previous = JsonSerializer.Deserialize<JsonElement>("""
            {"rows":[{"old":1}],"subreports":{"old":[]},"tables":{"old":[]},"reportDate":"2026-02-10",
             "reportTime":"15:23:11","parameters":{},"subreportParameters":{"/7":{}},"server":"discard"}
            """);
        var result = await PrintedReport.RenderAsync(original, previous, useSavedRows: true);
        Assert.Equal(30, result.SavedRowCount);
        Assert.Equal(new SavedSubreportCounts(1, 3), result.SavedSubreports);
        Assert.Equal("Loaded 30 main rows and 3 rows from 1 subreport.", result.SavedRowsMessage);
        using var data = JsonDocument.Parse(result.RefreshedData!);
        var input = data.RootElement;
        Assert.Equal("2026-02-10", input.GetProperty("reportDate").GetString());
        Assert.Equal(["reportDate", "reportTime", "parameters", "subreportParameters", "dataDate", "dataTime", "subreports", "rows"],
            input.EnumerateObject().Select(p => p.Name));
        // The report does not say when Crystal read them.
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (input.GetProperty("dataDate").ValueKind, input.GetProperty("dataTime").ValueKind));
        Assert.Empty(input.GetProperty("subreportParameters").GetProperty("/7").EnumerateObject());
        Assert.Equal("15:23:11", input.GetProperty("reportTime").GetString());
        Assert.Empty(input.GetProperty("parameters").EnumerateObject());
        Assert.Equal(Enumerable.Range(1,30), input.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("orders.id").GetInt32()));
        var childRows = Assert.Single(input.GetProperty("subreports").EnumerateObject());
        Assert.Equal("/7", childRows.Name);
        Assert.Equal(["R1", "R2", "R3"], childRows.Value.EnumerateArray().Select(row => row.GetProperty("underlay_probe1.row_label").GetString()));
        var replay = await PrintedReport.RenderAsync(original, input);
        for (int i = 1; i <= 6; i++)
        {
            var page = PrintedReport.ReadPage(result.Pdf, i);
            Assert.Equal(6, page.Count);
            Assert.Equal(page.Text, PrintedReport.ReadPage(replay.Pdf, i).Text);
            Assert.Contains($"{i}/2024", page.Text);
            if (i == 6) Assert.Matches(@"(?s)R1.*R2.*R3", page.Text);
        }
        Assert.Equal(original, ReportDocument.Open(original).SaveCopy(new Dictionary<string,string>()));
    }

    [SavedOrdersTest(child: true)]
    public async Task DataFreeParentReadsNestedSavedReportsWithMatchingFieldNames()
    {
        var lines = Report("SavedChildLines.rpt");
        var nested = ControlTests.CreateSavedSubreport(lines, lines, 8);
        var cover = ControlTests.CreateSavedSubreport(ReportDocument.CreateBlank(), nested);
        var print = await PrintedReport.RenderAsync(cover, default, useSavedRows: true);
        Assert.Equal(0, print.SavedRowCount);
        Assert.Equal(new SavedSubreportCounts(2, 6), print.SavedSubreports);
        using var data = JsonDocument.Parse(print.RefreshedData!);
        var children = data.RootElement.GetProperty("subreports");
        Assert.Equal(3, children.GetProperty("/7").GetArrayLength());
        Assert.Equal(3, children.GetProperty("/7/8").GetArrayLength());
    }

    [SavedOrdersTest(child: true)]
    public async Task TwoPlacementsCountOneSavedCacheAndPrintItTwice()
    {
        var file = ControlTests.CreateSavedSubreport(ReportDocument.CreateBlank(), Report("SavedChildLines.rpt"), repeat: true);
        var print = await PrintedReport.RenderAsync(file, default, useSavedRows: true);
        Assert.Equal(new SavedSubreportCounts(1, 3), print.SavedSubreports);
        using var data = JsonDocument.Parse(print.RefreshedData!);
        Assert.Single(data.RootElement.GetProperty("subreports").EnumerateObject());
        var first = PrintedReport.ReadPage(print.Pdf, 1);
        string text = string.Join("\n", Enumerable.Range(1, first.Count).Select(i => PrintedReport.ReadPage(print.Pdf, i).Text));
        Assert.Equal(3, text.Split("REPORTFTR").Length);
        Assert.Equal(3, text.Split("R3").Length);
    }

    [SavedOrdersTest(child: true)]
    public async Task DistinctStoragesWithTheSameReportAndPlacementNamePrintTheirOwnRows()
    {
        var lines = Report("SavedChildLines.rpt");
        var first = ControlTests.CreateSavedSubreport(ReportDocument.CreateBlank(), lines);
        var both = ControlTests.CreateSavedSubreport(first, lines, 8);
        var data = JsonSerializer.Deserialize<JsonElement>("""
            {"rows":[],"subreports":{
              "/7":[{"underlay_probe1.batch":"A","underlay_probe1.row_label":"First"}],
              "/8":[{"underlay_probe1.batch":"B","underlay_probe1.row_label":"Second"}]}}
            """);
        var print = await PrintedReport.RenderAsync(both, data);
        var page = PrintedReport.ReadPage(print.Pdf, 1);
        string text = string.Join("\n", Enumerable.Range(1, page.Count).Select(i => PrintedReport.ReadPage(print.Pdf, i).Text));
        Assert.Equal(2, text.Split("First").Length);
        Assert.Equal(2, text.Split("Second").Length);
    }

    [Fact]
    public async Task UnreadableChildDesignKeepsTheOfflineLoadFromSucceedingPartway()
    {
        var bytes = NativeReportFixture.ReplaceContents(ControlTests.Fixture(), "Subdocument 7", data => { data[0] = 37; return data; });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PrintedReport.RenderAsync(bytes, default, useSavedRows: true));
        Assert.Contains("/7", error.Message);
    }

    [SavedOrdersTest, InvariantCulture]
    public async Task ReopensThirtyNativeSavedRowsOfflineAndStartsEachMonthOnItsOwnPage()
    {
        var original = Report("SavedOrders.rpt");
        using var previous = JsonDocument.Parse("""{"reportDate":"2026-01-02","parameters":{},"rows":[]}""");
        var result = await PrintedReport.RenderAsync(original, previous.RootElement, useSavedRows: true);
        Assert.Equal(30, result.SavedRowCount);
        using var data = JsonDocument.Parse(result.RefreshedData!);
        Assert.Equal("2026-01-02", data.RootElement.GetProperty("reportDate").GetString());
        Assert.Equal("{}", data.RootElement.GetProperty("parameters").GetRawText());
        var rows = data.RootElement.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(Enumerable.Range(1,30), rows.Select(row => row.GetProperty("orders.id").GetInt32()));
        Assert.Equal(new DateTime(2024, 1, 3), rows[0].GetProperty("orders.created_at").GetDateTime());
        Assert.Equal(new DateTime(2024, 6, 29), rows[^1].GetProperty("orders.created_at").GetDateTime());
        var replay = await PrintedReport.RenderAsync(original, data.RootElement);
        for (int page = 1; page <= 6; page++)
        {
            var printed = PrintedReport.ReadPage(result.Pdf, page);
            Assert.Equal(6, printed.Count);
            // The first page carries the legend and category labels before the group heading.
            string[] dates = Enumerable.Range(1, 6).Select(n => $"{n}/2024").ToArray();
            string[] expected = page == 1 ? [.. dates, .. dates, dates[0]] : [dates[page - 1]];
            Assert.Equal(expected, Regex.Matches(printed.Text, @"\b\d{1,2}/2024\b").Select(m => m.Value));
            Assert.DoesNotContain($"2024-{page:00}", printed.Text);
            Assert.Equal(printed.Text, PrintedReport.ReadPage(replay.Pdf, page).Text);
        }
        Assert.Equal(original, ReportDocument.Open(original).SaveCopy(new Dictionary<string,string>()));
    }

    [Fact]
    public async Task EmptyPromptCacheIncompleteCacheAndLegacyArchiveKeepDistinctRefusals()
    {
        using var data = JsonDocument.Parse("[]");
        var promptNoFields = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrintedReport.RenderAsync(Report("MixedValuePrompt.rpt"), data.RootElement, useSavedRows: true));
        var incomplete = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrintedReport.RenderAsync(Report("ProductCatalog.rpt"), data.RootElement, useSavedRows: true));
        var legacy = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrintedReport.RenderAsync(LegacyArchiveTests.CreateArchive(), data.RootElement, useSavedRows: true));
        Assert.Contains("no saved rows", promptNoFields.Message);
        Assert.Contains("complete saved row set is unavailable", incomplete.Message);
        Assert.Contains("saved rows could not be read", legacy.Message);
    }

    [Fact, InvariantCulture]
    public async Task LinkedInvoiceSavedCacheRefusesCorruptedMainAndIncompleteChildWhilePreservingBytesAfterEdit()
    {
        var original = Report("EmbeddedPrintCounter.rpt");
        var snapshot = (byte[])original.Clone();
        ulong fuel = 500_000_000;
        int budget = PrintData.MaxJsonBytes;
        var mainRefused = Assert.Throws<InvalidDataException>(() => SavedPreviewData.ReadRows(original, ref fuel, ref budget));
        Assert.Contains("packed record layout", mainRefused.Message);
        Assert.Equal(PrintData.MaxJsonBytes, budget);

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrintedReport.RenderAsync(original, default, useSavedRows: true));
        Assert.Contains("data-bound subreports are incomplete", refused.Message);
        Assert.Contains("InvoiceAccSub (/1)", refused.Message);
        Assert.Contains("complete saved row set is unavailable", refused.Message);

        Assert.Equal(snapshot, ReportDocument.Open(original).SaveCopy(new Dictionary<string, string>()));
        var doc = ReportDocument.Open(original);
        var moved = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.CanSetBounds);
        var shifted = moved.Bounds with { Left = moved.Bounds.Left >= 15 ? moved.Bounds.Left - 15 : moved.Bounds.Left + 15 };
        var edited = doc.SaveDesign(new DesignChanges { Bounds = { [moved.Id] = shifted } });
        Assert.Equal(snapshot, original);
        Assert.NotEqual(snapshot, edited);
        var reopened = ReportDocument.Open(edited);
        Assert.Equal(shifted, reopened.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Id == moved.Id).Bounds);
        Assert.Equal(StreamBytes(original, "SavedRecordsStream 19l"), StreamBytes(edited, "SavedRecordsStream 19l"));
        Assert.Equal(StreamBytes(original, "Subdocument 1", "SavedRecordsStream 17l"), StreamBytes(edited, "Subdocument 1", "SavedRecordsStream 17l"));

        fuel = 500_000_000;
        budget = PrintData.MaxJsonBytes;
        var mainAfterEditRefused = Assert.Throws<InvalidDataException>(() => SavedPreviewData.ReadRows(edited, ref fuel, ref budget));
        Assert.Contains("packed record layout", mainAfterEditRefused.Message);
        Assert.Equal(PrintData.MaxJsonBytes, budget);
        var refusedAfterEdit = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrintedReport.RenderAsync(edited, default, useSavedRows: true));
        Assert.Contains("InvoiceAccSub (/1)", refusedAfterEdit.Message);
        Assert.Contains("complete saved row set is unavailable", refusedAfterEdit.Message);
    }

    [Fact, InvariantCulture]
    public async Task SingleTableOddPrefixPackedStringIsRefusedInsteadOfPrintingCorruptedName()
    {
        var original = Report("EmbeddedPrintCounter.rpt");
        var doc = ReportDocument.Open(original);
        var sub = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Subreport");
        var single = doc.DeleteControl(sub.Id);
        var singleDoc = ReportDocument.Open(single);
        if (!singleDoc.Layout.Sections.SelectMany(s => s.Objects).Any(o => o.Binding == "customer.name"))
        {
            int details = singleDoc.Layout.Sections.Select((s, i) => (s, i)).First(x => x.s.Name == "Details").i;
            single = singleDoc.InsertControl(new("", details, "Field", "CustomerNameProbe", new(2000, 0, 4000, 240))
            {
                Binding = "customer.name"
            });
        }

        ulong fuel = 500_000_000;
        int budget = PrintData.MaxJsonBytes;
        var directRefused = Assert.Throws<InvalidDataException>(() => SavedPreviewData.ReadRows(single, ref fuel, ref budget));
        Assert.Contains("packed record layout", directRefused.Message);
        Assert.Equal(PrintData.MaxJsonBytes, budget);

        var renderRefused = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrintedReport.RenderAsync(single, default, useSavedRows: true));
        Assert.Contains("packed record layout", renderRefused.Message);

        var singleSnapshot = (byte[])single.Clone();
        var reopened = ReportDocument.Open(single);
        var moved = reopened.Layout.Sections.SelectMany(s => s.Objects).First(o => o.CanSetBounds);
        var shifted = moved.Bounds with { Left = moved.Bounds.Left >= 15 ? moved.Bounds.Left - 15 : moved.Bounds.Left + 15 };
        var editedSingle = reopened.SaveDesign(new DesignChanges { Bounds = { [moved.Id] = shifted } });
        Assert.Equal(singleSnapshot, single);
        Assert.Equal(StreamBytes(single, "SavedRecordsStream 19l"), StreamBytes(editedSingle, "SavedRecordsStream 19l"));

        var afterEditRefused = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrintedReport.RenderAsync(editedSingle, default, useSavedRows: true));
        Assert.Contains("packed record layout", afterEditRefused.Message);

        var explicitRows = JsonSerializer.SerializeToElement(new[]
        {
            new Dictionary<string, object>
            {
                ["customer.customer_id"] = 1,
                ["customer.name"] = "One01\r\nOne02\r\nOne03\r\nOne04",
                ["customer.account_code"] = "AL-1",
            },
            new Dictionary<string, object>
            {
                ["customer.customer_id"] = 2,
                ["customer.name"] = "Two01\r\nTwo02\r\nTwo03\r\nTwo04",
                ["customer.account_code"] = "BI-2",
            },
        });
        var printed = await PrintedReport.RenderAsync(editedSingle, explicitRows);
        Assert.Empty(printed.Warnings);
        string text = AllPageText(printed.Pdf);
        Assert.Contains("One01", text);
        Assert.Contains("AL-1", text);
        Assert.Contains("Two01", text);
        Assert.Contains("BI-2", text);
        Assert.DoesNotContain("\u4f00", text);
        Assert.DoesNotContain("\u5000", text);
    }

    [Fact, InvariantCulture]
    public async Task ExplicitEmptyChildMissingChildAndValidSavedChildStayDistinctOnLinkedInvoice()
    {
        var original = Report("EmbeddedPrintCounter.rpt");
        var doc = ReportDocument.Open(original);
        var moved = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.CanSetBounds);
        var edited = doc.SaveDesign(new DesignChanges { Bounds = { [moved.Id] = moved.Bounds with { Left = moved.Bounds.Left >= 15 ? moved.Bounds.Left - 15 : moved.Bounds.Left + 15 } } });

        var mainRows = new[]
        {
            new Dictionary<string, object>
            {
                ["customer.customer_id"] = 1,
                ["customer.name"] = "One01\r\nOne02\r\nOne03\r\nOne04",
                ["customer.account_code"] = "AL-1",
            },
            new Dictionary<string, object>
            {
                ["customer.customer_id"] = 2,
                ["customer.name"] = "Two01\r\nTwo02\r\nTwo03\r\nTwo04",
                ["customer.account_code"] = "BI-2",
            },
        };
        var validChild = new[]
        {
            new Dictionary<string, object> { ["invoice.invoice_id"] = 11, ["invoice.customer_id"] = 1, ["invoice.amount_gross"] = 17m },
            new Dictionary<string, object> { ["invoice.invoice_id"] = 12, ["invoice.customer_id"] = 1, ["invoice.amount_gross"] = 29m },
            new Dictionary<string, object> { ["invoice.invoice_id"] = 21, ["invoice.customer_id"] = 2, ["invoice.amount_gross"] = 41m },
        };

        var withChild = await PrintedReport.RenderAsync(edited, JsonSerializer.SerializeToElement(new
        {
            rows = mainRows,
            subreports = new Dictionary<string, object> { ["/1"] = validChild }
        }));
        var withEmpty = await PrintedReport.RenderAsync(edited, JsonSerializer.SerializeToElement(new
        {
            rows = mainRows,
            subreports = new Dictionary<string, object> { ["/1"] = Array.Empty<object>() }
        }));
        var withMissing = await PrintedReport.RenderAsync(edited, JsonSerializer.SerializeToElement(new
        {
            rows = mainRows
        }));

        Assert.Empty(withChild.Warnings);
        Assert.Empty(withEmpty.Warnings);
        var warning = Assert.Single(withMissing.Warnings);
        Assert.Contains("Subreport1", warning);
        Assert.Contains("/1", warning);
        Assert.Contains("[]", warning);

        string childText = AllPageText(withChild.Pdf);
        string emptyText = AllPageText(withEmpty.Pdf);
        string missingText = AllPageText(withMissing.Pdf);
        Assert.Contains("One01", childText);
        Assert.Contains("Two01", childText);
        Assert.Contains("AL-1", childText);
        Assert.Contains("BI-2", childText);
        Assert.Matches(@"(?s)11\s+17\.00.*12\s+29\.00.*AL-1.*21\s+41\.00.*BI-2", childText);
        Assert.Contains("One01", emptyText);
        Assert.Contains("Two01", emptyText);
        Assert.Contains("AL-1", emptyText);
        Assert.Contains("BI-2", emptyText);
        Assert.DoesNotContain("17.00", emptyText);
        Assert.DoesNotContain("29.00", emptyText);
        Assert.DoesNotContain("41.00", emptyText);
        Assert.Equal(emptyText, missingText);
    }

    [SavedOrdersTest(child: true), InvariantCulture]
    public async Task NativeSavedDataDistinguishesMissingChildCacheFromValidChildAndPreservesRowsAfterEdit()
    {
        var orders = Report("SavedOrders.rpt");
        var missingChildReport = ControlTests.CreateSavedSubreport(orders, Report("ReportCustomer.rpt"));
        var missingError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrintedReport.RenderAsync(missingChildReport, default, useSavedRows: true));
        Assert.Contains("data-bound subreports are incomplete", missingError.Message);
        Assert.Contains("(/7)", missingError.Message);
        Assert.Contains("no saved rows", missingError.Message);

        var original = ControlTests.CreateSavedSubreport(orders, Report("SavedChildLines.rpt"));
        var snapshot = (byte[])original.Clone();
        var baseline = await PrintedReport.RenderAsync(original, default, useSavedRows: true);
        using (var baseJson = JsonDocument.Parse(baseline.RefreshedData!))
        {
            var baseChild = baseJson.RootElement.GetProperty("subreports").GetProperty("/7").EnumerateArray().ToArray();
            Assert.Equal(["BATCH-A", "BATCH-A", "BATCH-A"], baseChild.Select(r => r.GetProperty("underlay_probe1.batch").GetString()));
            Assert.Equal(["R1", "R2", "R3"], baseChild.Select(r => r.GetProperty("underlay_probe1.row_label").GetString()));
        }
        var doc = ReportDocument.Open(original);
        var moved = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.CanSetBounds);
        var shifted = moved.Bounds with { Left = moved.Bounds.Left >= 15 ? moved.Bounds.Left - 15 : moved.Bounds.Left + 15 };
        var edited = doc.SaveDesign(new DesignChanges { Bounds = { [moved.Id] = shifted } });
        edited = ReportDocument.Open(edited).WithModificationClocks(original, new DateTime(2026, 6, 15, 12, 0, 0));
        Assert.Equal(new SavedReportClock(2_461_206, 43_200), NativeReportFixture.Clock(edited));
        Assert.Equal(NativeReportFixture.Clock(original, "Subdocument 7"), NativeReportFixture.Clock(edited, "Subdocument 7"));
        Assert.Equal(snapshot, original);
        Assert.NotEqual(snapshot, edited);

        var reopened = ReportDocument.Open(edited);
        Assert.Equal(StreamBytes(original, "SavedRecordsStream 19l"), StreamBytes(edited, "SavedRecordsStream 19l"));
        Assert.Equal(StreamBytes(original, "Subdocument 7", "SavedRecordsStream 4l"),
            StreamBytes(edited, "Subdocument 7", "SavedRecordsStream 4l"));
        Assert.Equal(shifted, reopened.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Id == moved.Id).Bounds);
        var afterEdit = await PrintedReport.RenderAsync(edited, default, useSavedRows: true);
        Assert.Empty(afterEdit.Warnings);
        Assert.Equal(30, afterEdit.SavedRowCount);
        Assert.Equal(new SavedSubreportCounts(1, 3), afterEdit.SavedSubreports);
        Assert.Equal(baseline.RefreshedData, afterEdit.RefreshedData);
        using (var afterJson = JsonDocument.Parse(afterEdit.RefreshedData!))
        {
            var afterChild = afterJson.RootElement.GetProperty("subreports").GetProperty("/7").EnumerateArray().ToArray();
            Assert.Equal(["BATCH-A", "BATCH-A", "BATCH-A"], afterChild.Select(r => r.GetProperty("underlay_probe1.batch").GetString()));
            Assert.Equal(["R1", "R2", "R3"], afterChild.Select(r => r.GetProperty("underlay_probe1.row_label").GetString()));
        }
        for (int page = 1; page <= 6; page++)
        {
            var printed = PrintedReport.ReadPage(afterEdit.Pdf, page);
            Assert.Equal(6, printed.Count);
            Assert.Contains($"{page}/2024", printed.Text);
            if (page == 6) Assert.Matches(@"(?s)R1.*R2.*R3", printed.Text);
        }
    }

    [Fact, InvariantCulture]
    public async Task HeaderDetailSectionsReopens121SavedRowsAndPreservesCacheAfterUnrelatedEdit()
    {
        var original = Report("HeaderDetailSections.rpt");
        var snapshot = (byte[])original.Clone();
        var baseline = await PrintedReport.RenderAsync(original, default, useSavedRows: true);
        Assert.Empty(baseline.Warnings);
        Assert.Equal(121, baseline.SavedRowCount);
        Assert.Null(baseline.SavedSubreports);
        using var data = JsonDocument.Parse(baseline.RefreshedData!);
        var rows = data.RootElement.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(121, rows.Length);
        var expectedNames = Enumerable.Range(1, 121).Select(i => $"Row{i:000}").ToArray();
        Assert.Equal(expectedNames, rows.Select(r => r.GetProperty("customer.name").GetString()));
        Assert.Equal(2m, rows[0].GetProperty("customer.credit_limit").GetDecimal());
        Assert.Equal(122m, rows[^1].GetProperty("customer.credit_limit").GetDecimal());
        var replay = await PrintedReport.RenderAsync(original, data.RootElement);
        var first = PrintedReport.ReadPage(baseline.Pdf, 1);
        Assert.Equal(5, first.Count);
        Assert.Contains("Head0", first.Text);
        Assert.Contains("Row001", first.Text);
        Assert.Contains("Write1", first.Text);
        var last = PrintedReport.ReadPage(baseline.Pdf, 5);
        Assert.Contains("Row121", last.Text);
        Assert.Contains("122.00", last.Text);
        Assert.Contains("Write121", last.Text);
        Assert.Contains("Read121", last.Text);
        for (int p = 1; p <= first.Count; p++)
            Assert.Equal(PrintedReport.ReadPage(baseline.Pdf, p).Text, PrintedReport.ReadPage(replay.Pdf, p).Text);

        Assert.Equal(snapshot, ReportDocument.Open(original).SaveCopy(new Dictionary<string, string>()));
        var doc = ReportDocument.Open(original);
        var moved = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.CanSetBounds);
        var shifted = moved.Bounds with { Left = moved.Bounds.Left >= 15 ? moved.Bounds.Left - 15 : moved.Bounds.Left + 15 };
        var edited = doc.SaveDesign(new DesignChanges { Bounds = { [moved.Id] = shifted } });
        edited = ReportDocument.Open(edited).WithModificationClocks(original, new DateTime(2026, 6, 15, 12, 0, 0));
        Assert.Equal(new SavedReportClock(2_461_206, 43_200), NativeReportFixture.Clock(edited));
        Assert.Equal(snapshot, original);
        Assert.NotEqual(snapshot, edited);
        Assert.Equal(shifted, ReportDocument.Open(edited).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Id == moved.Id).Bounds);
        Assert.Equal(StreamBytes(original, "SavedRecordsStream 4l"), StreamBytes(edited, "SavedRecordsStream 4l"));
        var afterEdit = await PrintedReport.RenderAsync(edited, default, useSavedRows: true);
        Assert.Empty(afterEdit.Warnings);
        Assert.Equal(121, afterEdit.SavedRowCount);
        Assert.Equal(baseline.RefreshedData, afterEdit.RefreshedData);
        using var afterData = JsonDocument.Parse(afterEdit.RefreshedData!);
        Assert.Equal(expectedNames, afterData.RootElement.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("customer.name").GetString()));
        Assert.Contains("Row001", PrintedReport.ReadPage(afterEdit.Pdf, 1).Text);
        Assert.Contains("Row121", PrintedReport.ReadPage(afterEdit.Pdf, 5).Text);
    }

    private static string AllPageText(byte[] pdf)
    {
        var first = PrintedReport.ReadPage(pdf, 1);
        return string.Join("\n", Enumerable.Range(1, first.Count).Select(p => p == 1 ? first.Text : PrintedReport.ReadPage(pdf, p).Text));
    }

    private static byte[] StreamBytes(byte[] file, params string[] path)
    {
        using var root = RootStorage.Open(new MemoryStream(file, writable: false));
        Storage current = root;
        for (int i = 0; i < path.Length - 1; i++) current = current.OpenStorage(path[i]);
        using var stream = current.OpenStream(path[^1]);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}

// The public synthetic upstream report is a test input. CI stages it from its pinned digest.
public sealed class SavedOrdersTestAttribute : FactAttribute
{
    public SavedOrdersTestAttribute(bool child = false)
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "SavedOrders.rpt")) ||
            child && !File.Exists(Path.Combine(AppContext.BaseDirectory, "SavedChildLines.rpt")))
            Skip = "Run node tools/get-saved-rows-fixture.cjs --inputs once, then rebuild the tests.";
    }
}
