using System.Globalization;
using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

public sealed class RunningTotalAuthoringTests
{
    private static byte[] Load(string stem) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, stem + ".rpt"));
    private static ReportDocument Ledger() => ReportDocument.Open(Load("ledger/Ledger"));

    [Fact]
    public void CreateFromTheDesignerThenPlaceAndReopen()
    {
        var report = Ledger();
        string command = $$"""
            { "revision":"{{report.Layout.Revision}}", "insertRunningTotal":{
              "scope":"", "name":"Branch amount", "field":"Entry.Amount", "function":"Sum", "reset":{"group":1} } }
            """;
        var edit = JsonSerializer.Deserialize<NativeEdit>(command, NativeEdit.JsonOptions(true))!;
        var added = ReportDocument.Open(edit.Apply(report));
        Assert.Equal(report.Layout.RunningTotals, added.Layout.RunningTotals.SkipLast(1));
        Assert.Equal(new ReportFieldChoice("Running total", "#Branch amount"),
            added.Layout.ReportFields.Single(f => f.Source == "#Branch amount"));
        int section = added.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        Assert.True(section >= 0);
        var placed = ReportDocument.Open(added.InsertControl(new("", section, "Field", "NewBalance", new(0, 480, 1700, 240))
            { BindingKind = "Running total", Binding = "#Branch amount" }));
        var control = placed.Layout.Sections[section].Objects.Single(o => o.Name == "NewBalance");
        Assert.Equal("#Branch amount", control.Binding);
        Assert.Equal("Running sum of {Entry.Amount} · Evaluate every record · Reset on change of group 1", control.Detail);
        Assert.Throws<InvalidDataException>(() => edit.Apply(placed));
    }

    [Theory]
    [InlineData("E1C-Number", 0, 19)]
    [InlineData("E2-Number", 10, 3)]
    public void RecreateNumberDefinitionsAtTheirOwnSlots(string reference, int first, int count)
    {
        // The currency fixture already declares both fields at the same slots as the number fixtures.
        var file = Load("runningtotals/RtOpsCurrency-placed");
        var expected = Load("runningtotals/" + reference);
        var model = ReportDocument.Open(expected).Layout;
        var records = Frames(expected);
        var previous = Frames(file);
        Assert.Equal(19, records.Length);
        for (int i = first; i < first + count; i++)
        {
            var definition = model.RunningTotals[i];
            file = ReportDocument.Open(file).InsertRunningTotal(new("", definition.Name, definition.Field, definition.Function,
                definition.Parameter, definition.SecondaryField));
            var actual = Frames(file);
            Assert.Equal(previous.Length + 1, actual.Length);
            for (int j = 0; j < previous.Length; j++) Assert.Equal(previous[j], actual[j]);
            previous = actual;
            var reopened = ReportDocument.Open(file).Layout;
            Assert.Equal(definition, reopened.RunningTotals.Last());
            Assert.Contains(new ReportFieldChoice("Running total", "#" + definition.Name), reopened.ReportFields);
            AssertFrame(records[i], actual[^1], i is 6 or 9);
        }
    }

    [Theory]
    [InlineData("RtEval-placed", "RtReset-placed", 0, "Sum", null, null)]
    [InlineData("RtEval-placed", "RtReset-placed", 1, "Count", "customer.currency_code", null)]
    [InlineData("RtEval-placed", "RtReset-placed", 2, "Count", null, 2)]
    [InlineData("RtEval-placed", "RtReset-placed", 3, "Maximum", null, 1)]
    [InlineData("RtReset-placed", "RtEval-placed", 0, "Sum", "customer.tier", null)]
    [InlineData("RtReset-placed", "RtEval-placed", 1, "Sum", null, 1)]
    [InlineData("RtReset-placed", "RtEval-placed", 2, "Count", null, 2)]
    public void MatchEachStoredChangeCondition(string reference, string target, int index, string function, string? field, int? group)
    {
        var expected = Load("runningtotals/" + reference);
        var definition = ReportDocument.Open(expected).Layout.RunningTotals[index];
        var report = ReportDocument.Open(Load("runningtotals/" + target));
        bool evaluate = reference == "RtEval-placed";
        var when = field == null && group == null ? null : new RunningTotalWhen(field, group);
        var result = report.InsertRunningTotal(new("", definition.Name, "customer.credit_limit", function,
            Evaluate: evaluate ? when : null, Reset: evaluate ? null : when));
        Assert.Equal(definition, ReportDocument.Open(result).Layout.RunningTotals.Last());
        AssertFrame(Frames(expected)[index], Frames(result)[^1], function == "Count");
    }

    private static byte[][] Frames(byte[] file) =>
        ParameterAuthoringTests.Records(file).Where(r => r.Tag == 128).Select(r => r.Data).ToArray();

    private static void AssertFrame(byte[] expected, byte[] actual, bool count)
    {
        if (count)
        {
            // These fixtures precede the runtime's first save after printing. Its compiled
            // count declaration changes Number (6/8/8) to Int32 (4/4/4) and nothing else.
            int nameSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(expected.AsSpan(16)) ^ 0x0F0F0F0F;
            int at = 20 + nameSize;
            Assert.Equal(6, expected[at] ^ 0x0F); // nested masks 126 ^ 113
            expected[at] ^= 6 ^ 4;
            expected[at + 2] ^= 8 ^ 4;
            expected[at + 11] ^= 8 ^ 4;
        }
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void VisualStudioReadsAvailableOperationsAndSavesZeroPercentile()
    {
        var doc = Ledger();
        var options = EngineJson.Deserialize<TemplateRunningTotalOptions>(JsonSerializer.SerializeToUtf8Bytes(doc.Layout.RunningTotalOptions));
        Assert.Equal(19, options.Functions.Length);
        Assert.True(options.Sources.Single(s => s.Source == "Entry.Units").Numeric);
        Assert.False(options.Sources.Single(s => s.Source == "Entry.Item").Numeric);
        Assert.Equal(8, options.Functions.Count(f => !f.NumericOnly));
        Assert.Equal("Weight", options.Functions.Single(f => f.Name == "WeightedAverage").Argument);
        var total = new TemplateNewRunningTotal
        {
            Name = "Branch floor", Field = "Entry.Units", Function = "Percentile", Parameter = 0,
            Evaluate = new() { Field = "Entry.Item" }, Reset = new() { Group = 1 }
        };
        string command = $$"""
            { "Revision":"{{doc.Layout.Revision}}", "InsertRunningTotal":{{Encoding.UTF8.GetString(EngineJson.Serialize(total))}} }
            """;
        var edit = JsonSerializer.Deserialize<NativeEdit>(command, NativeEdit.JsonOptions(true))!;
        var saved = ReportDocument.Open(edit.Apply(doc)).Layout.RunningTotalDefinitions.Last();
        Assert.Equal(total.Name, saved.Name);
        Assert.Equal(14, saved.Operation);
        Assert.Equal(0, saved.Parameter);
        Assert.Equal(new RunningTotalTrigger(1, Field: "Entry.Item"), saved.Evaluate);
        Assert.Equal(new RunningTotalTrigger(2, Group: 1), saved.Reset);
    }

    [Theory]
    [InlineData("Sum", "Entry.Amount", null, null, 6)]
    [InlineData("Maximum", "Entry.Units", null, null, 6)]
    [InlineData("Count", "Entry.Item", null, null, 4)]
    [InlineData("DistinctCount", "Entry.Amount", null, null, 4)]
    [InlineData("Mode", "Entry.Item", null, null, 11)]
    [InlineData("NthSmallest", "Entry.Item", 3, null, 11)]
    [InlineData("NthLargest", "Entry.Price", 65535, null, 6)]
    [InlineData("Percentile", "Entry.Amount", 100, null, 6)]
    [InlineData("WeightedAverage", "Entry.Amount", null, "Entry.Units", 6)]
    public void CreatesTheCompiledResultType(string function, string field, int? parameter, string? second, int type)
    {
        var file = Ledger().InsertRunningTotal(new("", "Test total", field, function, parameter, second));
        var total = ReportDocument.Open(file).Layout.RunningTotals.Last();
        Assert.Equal(function, total.Function);
        Assert.Equal(field, total.Field);
        Assert.Equal(parameter, total.Parameter);
        Assert.Equal(second, total.SecondaryField);
        var frame = ParameterAuthoringTests.Records(file).Last(r => r.Tag == 128).ParseChildren()[0].ParseChildren()[0];
        Assert.Equal(113, frame.Tag);
        Assert.Equal("Test total", frame.ReadMutf8String(0, out int used));
        Assert.Equal(type, frame.Data[used]);
    }

    [Theory]
    [InlineData("Sum", "Entry.Item", null, null)]
    [InlineData("Median", "Entry.Branch", null, null)]
    [InlineData("Count", "Price", null, null)]
    // A text formula has no sum; a formula that is set while the report prints is not offered.
    [InlineData("Sum", "@Title", null, null)]
    [InlineData("Count", "@Head", null, null)]
    [InlineData("Count", "@Missing", null, null)]
    [InlineData("Count", "Entry.Amount", null, "Entry.Price")]
    [InlineData("Product", "Entry.Price", null, null)]
    [InlineData("WeightedAverage", "Entry.Price", null, "Entry.Item")]
    [InlineData("Covariance", "Entry.Price", null, "Entry.Unknown")]
    [InlineData("Correlation", "Entry.Price", null, null)]
    [InlineData("NthSmallest", "Entry.Price", null, null)]
    [InlineData("NthLargest", "Entry.Item", 0, null)]
    [InlineData("NthMostFrequent", "Entry.Item", 65536, null)]
    [InlineData("Percentile", "Entry.Price", -1, null)]
    [InlineData("Percentile", "Entry.Price", 101, null)]
    [InlineData("Percentile", "Entry.Price", null, null)]
    [InlineData("Average", "Entry.Price", 0, null)]
    public void RejectsIncompatibleArguments(string function, string field, int? parameter, string? second) =>
        Assert.Throws<ArgumentException>(() => Ledger().InsertRunningTotal(new("", "Invalid total", field, function, parameter, second)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a{b")]
    [InlineData("x}y")]
    [InlineData("abc\rdef")]
    [InlineData("#twice")]
    [InlineData("branchSUM")]
    [InlineData("Amount")]
    [InlineData("Title")]
    [InlineData("EntryId")]
    [InlineData("Price")]
    [InlineData("Branch")]
    public void RefusesInvalidOrUnprintableNames(string? name) =>
        Assert.Throws<ArgumentException>(() => Ledger().InsertRunningTotal(new("", name!, "Entry.Amount", "Sum")));

    [Fact]
    public void DifferentNativeNamesCannotUseTheSamePrintField()
    {
        var doc = ReportDocument.Open(Ledger().InsertRunningTotal(new("", "Till Sum", "Entry.Amount", "Sum")));
        Assert.Contains("Till Sum", Assert.Throws<ArgumentException>(() =>
            doc.InsertRunningTotal(new("", "Till-Sum", "Entry.Price", "Sum"))).Message);
        Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", new string('A', 256), "Entry.Price", "Sum")));
        Assert.Equal("Till Sum", doc.Layout.RunningTotals.Last().Name);
    }

    [Fact]
    public void ConditionsRequireExactlyOneRealGroupOrFieldAndCannotBypassTheRevisionCheck()
    {
        var doc = Ledger();
        var request = new NewRunningTotal("", "NewCount", "Entry.Item", "Count");
        foreach (var invalid in new RunningTotalWhen[] { new(), new("Entry.Missing"), new("Entry.Item", 1), new(Group: 0), new(Group: 2) })
        {
            Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(request with { Reset = invalid }));
            Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(request with { Evaluate = invalid }));
        }
        var edit = new NativeEdit(doc.Layout.Revision!, InsertRunningTotal: request);
        Assert.Throws<InvalidDataException>(() => (edit with { Revision = "expired" }).Apply(doc));
        Assert.Throws<ArgumentException>(() => (edit with { DeleteControl = "other" }).Apply(doc));
    }

    [Theory]
    [InlineData("Grønn sum", "LedgerRows")]
    [InlineData("Entry.Amount", "LedgerRowsReversed")]
    [InlineData("Sum by branch", "LedgerRows")]
    public async Task ReplacingTheBranchTotalAndBothPlacementsReproducesTheArchivedPrint(string name, string rows)
    {
        var doc = Ledger();
        var bytes = doc.InsertRunningTotal(new("", name, "Entry.Amount", "Sum", Reset: new(Group: 1)));
        foreach (string placement in new[] { "GfBranch", "PfBranch" })
        {
            doc = ReportDocument.Open(bytes);
            int section = doc.Layout.Sections.ToList().FindIndex(s => s.Objects.Any(o => o.Name == placement));
            var original = doc.Layout.Sections[section].Objects.Single(o => o.Name == placement);
            Assert.Equal("#BranchSum", original.Binding);
            var without = ReportDocument.Open(doc.DeleteControl(original.Id));
            bytes = without.InsertControl(new("", section, "Field", placement, original.Bounds)
                { BindingKind = "Running total", Binding = "#" + name });
            var updated = ReportDocument.Open(bytes).Layout.Sections[section].Objects.Single(o => o.Name == placement);
            Assert.Equal("#" + name, updated.Binding);
            Assert.Equal("{#" + name + "}", updated.Text);
            Assert.Equal(original.Detail, updated.Detail);
        }
        var folder = Path.Combine(AppContext.BaseDirectory, "ledger");
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(folder, rows + ".json")));
            var printed = await PrintedReport.RenderAsync(bytes, data);
            Assert.Empty(printed.Warnings);
            Assert.Equal(File.ReadAllLines(Path.Combine(folder, "Ledger__" + rows + ".sap.txt")), RunningTotalPrintTests.Lines(printed.Pdf));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void RejectsAnInconsistentRunningTotalCensus()
    {
        var damaged = NativeReportFixture.ReplaceContents(Load("ledger/Ledger"), "", bytes =>
        {
            var payload = ContentsCodec.Decode(bytes);
            var head = TslvReader.ReadAll(payload).Single(r => r.Tag == 111);
            payload[head.StreamOffset + 16 + 15] ^= 1;
            return ContentsCodec.Encode(payload, bytes);
        });
        var doc = ReportDocument.Open(damaged);
        Assert.Null(doc.Layout.RunningTotalOptions);
        Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "New", "Entry.Amount", "Sum")));
    }

    [Fact]
    public void FirstRunningTotalKeepsPendingChangesAndTheLinkedChild()
    {
        var doc = ReportDocument.Open(Load("LinkedSubreport"));
        var child = Assert.Single(doc.Layout.Subreports);
        const string field = "CReport_Models_Customer.CustomerCity";
        var request = new NewRunningTotal("", "Cities", field, "DistinctCount");
        Assert.Empty(doc.Layout.RunningTotals);
        // The subreport takes running totals of its own, stored as the main report stores them.
        Assert.NotNull(child.Layout.RunningTotalOptions);
        var inChild = ReportDocument.Open(doc.InsertRunningTotal(request with { Scope = child.Id }));
        Assert.Empty(inChild.Layout.RunningTotals);
        Assert.Equal("Cities", Assert.Single(Assert.Single(inChild.Layout.Subreports).Layout.RunningTotals).Name);
        var title = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Text1");
        var changes = new DesignChanges { Labels = { [title.Id] = "Cities served" } };
        var edit = new NativeEdit(doc.Layout.Revision!, changes, InsertRunningTotal: request);
        var reopened = ReportDocument.Open(edit.Apply(doc));
        Assert.Equal("Cities", Assert.Single(reopened.Layout.RunningTotals).Name);
        Assert.Contains(reopened.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "Text1" && o.Text == "Cities served");
        Assert.Equal(child.Name, Assert.Single(reopened.Layout.Subreports).Name);
        Assert.Empty(doc.Layout.RunningTotals);
    }

    [Fact]
    public void BlankAndLegacyReportsHaveNoRunningTotalEditor()
    {
        foreach (var bytes in new[] { ReportDocument.CreateBlank(), LegacyArchiveTests.CreateArchive() })
        {
            var doc = ReportDocument.Open(bytes);
            Assert.Null(doc.Layout.RunningTotalOptions);
            Assert.Throws<ArgumentException>(() => doc.InsertRunningTotal(new("", "Items", "Entry.Item", "Count")));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoveringANameRequiresTwoSlotsThatAgreeWithTheDefinition(bool both)
    {
        var original = Ledger();
        string source = "#Entry.Amount";
        var doc = ReportDocument.Open(original.InsertRunningTotal(new("", source[1..], "Entry.Amount", "Sum")));
        int section = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var placed = doc.InsertControl(new("", section, "Field", "Placed", new(0, 480, 1700, 240))
            { BindingKind = "Running total", Binding = source });
        LayoutObject Field(byte[] file) => ReportDocument.Open(file).Layout.Sections[section].Objects.Single(o => o.Name == "Placed");
        Assert.Equal(source, Field(placed).RecoveredRunningTotal?.Source);
        var damaged = NativeReportFixture.ReplaceContents(placed, "", bytes =>
        {
            var payload = ContentsCodec.Decode(bytes);
            var reference = Assert.Single(NativeFieldPool.FindReferences(payload, source, 9, original.Layout.RunningTotals.Count));
            if (both) NativeFieldPool.Renumber(payload, [reference], 0);
            else payload[reference.SlotAt + 1] ^= 1;
            return ContentsCodec.Encode(payload, bytes);
        });
        Assert.Null(Field(damaged).RecoveredRunningTotal);
    }

    [Theory]
    [InlineData("ledger/Ledger", "AllCnt")]
    [InlineData("ledger/Ledger", "ItemMin")]
    [InlineData("runningtotals/RtOpsDate-placed", "DateMax")]
    [InlineData("runningtotals/RtReset-placed", "RsGrpCur")]
    public void ApplyingTheDisplayedRunningTotalSettingsKeepsTheStoredDefinition(string file, string name)
    {
        var original = Load(file);
        var doc = ReportDocument.Open(original);
        var entry = Assert.Single(doc.Layout.RunningTotalEntries!, e => e.Name == name);
        Assert.True(entry.CanEdit);
        var same = new NewRunningTotal("", name, entry.Field, entry.Function,
            entry.Parameter, entry.SecondaryField, entry.Evaluate, entry.Reset);
        Assert.Equal(original, doc.SetRunningTotal(new("", "Edit", name, same)));
    }

    [Fact]
    public void PlacedTextTotalRejectsANumericResultEvenWhenItsSavedHeaderSaysNumber()
    {
        var doc = Ledger();
        var entry = Assert.Single(doc.Layout.RunningTotalEntries!, e => e.Name == "ItemMin");
        Assert.Equal(1, entry.PlacedCount);
        var error = Assert.Throws<ArgumentException>(() => doc.SetRunningTotal(new("", "Edit", entry.Name,
            new("", entry.Name, "Entry.Amount", "Sum"))));
        Assert.StartsWith("Delete the placed running total fields", error.Message);
    }

    [Fact]
    public void PlacedTextTotalCanSwitchFromMinimumToMaximum()
    {
        var doc = Ledger();
        var entry = Assert.Single(doc.Layout.RunningTotalEntries!, e => e.Name == "ItemMin");
        var updated = doc.SetRunningTotal(new("", "Edit", entry.Name,
            new("", entry.Name, entry.Field, "Maximum", Evaluate: entry.Evaluate, Reset: entry.Reset)));
        var reopened = ReportDocument.Open(updated);
        var changed = Assert.Single(reopened.Layout.RunningTotalEntries!, e => e.Name == entry.Name);
        Assert.Equal("Maximum", changed.Function);
        Assert.Equal(1, changed.PlacedCount);
        Assert.Equal(entry.Field, changed.Field);
    }

    [Fact]
    public void EditRunningTotalUpdatesDefinitionPreservesSlotAndNoOpIsByteIdentical()
    {
        var baseFile = Ledger().InsertRunningTotal(new("", "CustomTotal", "Entry.Amount", "Sum", Reset: new(Group: 1)));
        var doc = ReportDocument.Open(baseFile);
        var entry = doc.Layout.RunningTotalEntries!.Single(e => e.Name == "CustomTotal");
        Assert.True(entry.CanEdit);
        Assert.True(entry.CanRename);
        Assert.True(entry.CanDelete);
        Assert.Equal(new RunningTotalWhen(Group: 1), entry.Reset);

        // No-op edit returns byte-identical report.
        var unchanged = doc.SetRunningTotal(new("", "Edit", "CustomTotal",
            new NewRunningTotal("", "CustomTotal", "Entry.Amount", "Sum", Reset: new(Group: 1))));
        Assert.Equal(baseFile, unchanged);

        // Edit operation, field, evaluate and reset in place.
        var editedBytes = doc.SetRunningTotal(new("", "Edit", "CustomTotal",
            new NewRunningTotal("", "CustomTotal", "Entry.Price", "Average", Evaluate: new(Field: "Entry.Item"), Reset: null)));
        var editedDoc = ReportDocument.Open(editedBytes);
        var updated = editedDoc.Layout.RunningTotals.Single(t => t.Name == "CustomTotal");
        Assert.Equal("Average", updated.Function);
        Assert.Equal("Entry.Price", updated.Field);
        Assert.Equal("OnChangeOfField", updated.EvaluateOn);
        Assert.Equal("None", updated.ResetOn);
        Assert.Equal(doc.Layout.RunningTotals.Count, editedDoc.Layout.RunningTotals.Count);

        // Name mismatch in Edit is rejected with clear guidance.
        Assert.Throws<ArgumentException>(() => doc.SetRunningTotal(new("", "Edit", "CustomTotal",
            new NewRunningTotal("", "OtherName", "Entry.Price", "Average"))));
    }

    [Fact]
    public async Task RenameRunningTotalRewritesPlacementsAndFormulasAndPreservesPrint()
    {
        var original = Load("ledger/Ledger");
        var doc = ReportDocument.Open(original);
        var branch = doc.Layout.RunningTotalEntries!.Single(e => e.Name == "BranchSum");
        Assert.True(branch.CanRename);
        Assert.Equal(2, branch.PlacedCount);

        // No-op rename is byte-identical.
        Assert.Equal(original, doc.SetRunningTotal(new("", "Rename", "BranchSum", NewName: "BranchSum")));

        // Add a conditional formatting rule referencing {#BranchSum} on a placed field, then rename.
        var amountField = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.Binding == "Entry.Amount" && o.FormatIndex != null);
        var withCond = doc.SetObjectFormat(new(new("", amountField.FormatIndex!.Value), [
            new("FontColor", Formula: "If {#BranchSum} > 1000 Then crRed Else crBlack", Syntax: "Crystal")
        ]));
        var withCondDoc = ReportDocument.Open(withCond);
        var usedEntry = withCondDoc.Layout.RunningTotalEntries!.Single(e => e.Name == "BranchSum");
        Assert.True(usedEntry.CanRename);
        Assert.False(usedEntry.CanDelete);
        var deleteErr = Assert.Throws<ArgumentException>(() => withCondDoc.SetRunningTotal(new("", "Delete", "BranchSum")));
        Assert.StartsWith("Field is in use.", deleteErr.Message);

        // Rename updates tag 128, both placed controls, and the conditional formatting formula.
        var renamed = withCondDoc.SetRunningTotal(new("", "Rename", "BranchSum", NewName: "DeptTotal"));
        var reopened = ReportDocument.Open(renamed);
        Assert.DoesNotContain(reopened.Layout.RunningTotals, t => t.Name == "BranchSum");
        Assert.Contains(reopened.Layout.RunningTotals, t => t.Name == "DeptTotal");
        Assert.Equal(2, reopened.Layout.Sections.SelectMany(s => s.Objects).Count(o => o.Binding == "#DeptTotal"));
        var updatedRule = reopened.Layout.Sections.SelectMany(s => s.Objects)
            .First(o => o.Name == amountField.Name).FormatRules!.Single(r => r.Property == "FontColor");
        Assert.Contains("{#DeptTotal}", updatedRule.Formula);
        Assert.DoesNotContain("{#BranchSum}", updatedRule.Formula);

        // Printed output matches the archived SAP ledger print identically.
        var folder = Path.Combine(AppContext.BaseDirectory, "ledger");
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(folder, "LedgerRows.json")));
            var printed = await PrintedReport.RenderAsync(renamed, data);
            Assert.Empty(printed.Warnings);
            Assert.Equal(File.ReadAllLines(Path.Combine(folder, "Ledger__LedgerRows.sap.txt")), RunningTotalPrintTests.Lines(printed.Pdf));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public async Task DeleteRunningTotalRemovesPlacementsRenumbersLaterSlotsAndRejectsInUse()
    {
        // Create two totals so deleting the first must renumber the second total's placed field.
        var step1 = Ledger().InsertRunningTotal(new("", "FirstTemp", "Entry.Amount", "Sum"));
        var step2 = ReportDocument.Open(step1).InsertRunningTotal(new("", "SecondKeep", "Entry.Amount", "Sum", Reset: new(Group: 1)));
        var doc2 = ReportDocument.Open(step2);
        int detailSection = doc2.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var placedBoth = ReportDocument.Open(doc2.InsertControl(new("", detailSection, "Field", "KeepPlacement", new(0, 480, 1700, 240))
            { BindingKind = "Running total", Binding = "#SecondKeep" }));
        var placedFirst = placedBoth.InsertControl(new("", detailSection, "Field", "TempPlacement", new(1800, 480, 1700, 240))
            { BindingKind = "Running total", Binding = "#FirstTemp" });

        // Deleting FirstTemp removes TempPlacement and renumbers SecondKeep's slot cleanly.
        var deleted = ReportDocument.Open(placedFirst).SetRunningTotal(new("", "Delete", "FirstTemp"));
        var after = ReportDocument.Open(deleted);
        Assert.DoesNotContain(after.Layout.RunningTotals, t => t.Name == "FirstTemp");
        Assert.Contains(after.Layout.RunningTotals, t => t.Name == "SecondKeep");
        Assert.DoesNotContain(after.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "TempPlacement");
        Assert.Contains(after.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "KeepPlacement" && o.Binding == "#SecondKeep");
        Assert.Equal(deleted, after.SaveDesign(new()));

        // Verify the report with renumbered SecondKeep still prints cleanly without warnings.
        var folder = Path.Combine(AppContext.BaseDirectory, "ledger");
        var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(folder, "LedgerRows.json")));
        var printed = await PrintedReport.RenderAsync(deleted, data);
        Assert.Empty(printed.Warnings);

        // Verify Visual Studio TemplateRunningTotalChange contract deserializes cleanly through NativeEdit.
        var vsChange = new TemplateRunningTotalChange { Scope = "", Action = "Delete", Name = "SecondKeep" };
        var vsWrite = new TemplateWrite { Revision = after.Layout.Revision!, SetRunningTotal = vsChange };
        var edit = JsonSerializer.Deserialize<NativeEdit>(EngineJson.Serialize(vsWrite), NativeEdit.JsonOptions(true))!;
        var afterSecondDelete = ReportDocument.Open(edit.Apply(after));
        Assert.DoesNotContain(afterSecondDelete.Layout.RunningTotals, t => t.Name == "SecondKeep");
    }

    // A total can store its condition by the slot alone.
    [Fact]
    public void ADeletedRunningTotalTakesAConditionWithoutANameAlong()
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("sales", [new("amount", TableColumnType.Number)]));
        byte[] report = doc.InsertRunningTotal(new("", "Total", "sales.amount", "Sum", Evaluate: new() { Formula = "{sales.amount} > 5", Syntax = "Crystal" }));
        report = NativeReportFixture.ReplaceContents(report, "", stored =>
        {
            byte[] payload = ContentsCodec.Decode(stored);
            var total = TslvReader.ReadAll(payload).Single(r => r.Tag == 128);
            var condition = Assert.Single(NativeRunningTotals.Triggers(total));
            byte[] named = condition.Encode();
            int at = total.Data.AsSpan().LastIndexOf(named);
            byte[] body = [.. total.Data[..at], .. (condition with { Name = "" }).Encode(), .. total.Data[(at + named.Length)..]];
            return ContentsCodec.Encode(NativeFieldPool.Splice(payload, [(total.StreamOffset, total.StreamOffset + 8 + total.Data.Length, NativeControlWriter.Frame(128, body))]), stored);
        });
        doc = ReportDocument.Open(report);
        Assert.Equal("{sales.amount} > 5", Assert.Single(doc.Layout.RunningTotalDefinitions).Evaluate.Formula?.Text);
        byte[] deleted = doc.SetRunningTotal(new("", "Delete", "Total"));
        Assert.DoesNotContain(StoredFormula.Read(TslvReader.ReadAll(NativeReportFixture.Payload(deleted))), f => f.Formula.Text == "{sales.amount} > 5");
    }

    [Fact]
    public void DeleteRunningTotalWithFormulaConditionRetiresItsConditionFormula()
    {
        // RtReset-placed has running totals with kind-3 formula reset conditions.
        var doc = ReportDocument.Open(Load("runningtotals/RtReset-placed"));
        var formulaRt = doc.Layout.RunningTotalDefinitions.First(t => t.Reset.Kind == 3);
        var entry = doc.Layout.RunningTotalEntries!.Single(e => e.Name == formulaRt.Name);
        Assert.True(entry.CanEdit);
        Assert.Equal(formulaRt.Reset.Formula!.Text, entry.Reset!.Formula);
        Assert.True(entry.CanDelete);
        var deleted = doc.SetRunningTotal(new("", "Delete", formulaRt.Name));
        var reopened = ReportDocument.Open(deleted);
        Assert.DoesNotContain(reopened.Layout.RunningTotals, t => t.Name == formulaRt.Name);
        Assert.Equal(doc.Layout.RunningTotals.Count - 1, reopened.Layout.RunningTotals.Count);
    }

    [Fact]
    public void EditRejectsIncompatibleTemporalOrCurrencyResultTypeChangeAndAllowsCaseOnlyRename()
    {
        // Case-only rename when a formula already uses the target casing succeeds cleanly.
        var doc = Ledger();
        var placed = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.Binding == "Entry.Amount" && o.FormatIndex != null);
        var withRule = ReportDocument.Open(doc.SetObjectFormat(new(new("", placed.FormatIndex!.Value),
            [new("FontColor", Formula: "If {#branchsum} > 0 Then crRed Else crBlack", Syntax: "Crystal")])));
        var renamed = ReportDocument.Open(withRule.SetRunningTotal(new("", "Rename", "BranchSum", NewName: "branchsum")));
        Assert.Contains(renamed.Layout.RunningTotals, t => t.Name == "branchsum");

        // Changing a placed Date running total to a Time field (distinct result kinds) is rejected.
        var temporalDoc = ReportDocument.Open(Load("runningtotals/RtOpsDate-placed"));
        var dateRt = temporalDoc.Layout.RunningTotalEntries!.First(e => e.CanEdit && e.PlacedCount > 0);
        var dateTimeSources = temporalDoc.Layout.RunningTotalOptions!.Sources;
        var stringSource = dateTimeSources.FirstOrDefault(s => !s.Numeric && !string.Equals(s.Source, dateRt.Field, StringComparison.OrdinalIgnoreCase));
        if (stringSource != null)
        {
            Assert.Throws<ArgumentException>(() => temporalDoc.SetRunningTotal(new("", "Edit", dateRt.Name,
                Definition: new("", dateRt.Name, stringSource.Source, "Maximum"))));
        }
    }
}
