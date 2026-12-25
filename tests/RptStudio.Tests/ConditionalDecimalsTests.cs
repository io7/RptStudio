using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ConditionalDecimalsTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static readonly byte[] SharedInvoices = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt"));
    private static readonly string SharedInvoicesData = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json"));
    private const string Rows = """
        [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
         {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-243.3218,"customer.account_code":"D2"}]
        """;
    private const string Crystal = "If CurrentFieldValue < 0 Then 3 Else 1";
    private const string Basic = "If CurrentFieldValue < 0 Then\n Formula = 3\nElse\n Formula = 1\nEnd If";

    private static FormatTarget Target(ReportDocument doc, string name, string scope = "") => new(scope,
        (scope == "" ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout)
            .Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);
    private static FormatTarget SectionTarget(ReportDocument doc, string name) => new("",
        Section: doc.Layout.Sections.Select((section, index) => (section, index)).Single(x => x.section.Name == name).index);
    private static FormatProperty Digits(ReportDocument doc, FormatTarget target) =>
        doc.InspectFormat(target).Properties.Single(p => p.Key == "DecimalPlaces");
    private static async Task<string> Print(byte[] report, JsonElement data)
    {
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        return PrintedReport.ReadPage(printed.Pdf, 1).Text;
    }

    [Theory]
    [InlineData("DetCreditLimit", "Crystal", Crystal)]
    [InlineData("DetBasicDoubleFn", "Basic", Basic)]
    public async Task NumericAndCurrencyFieldsReopenAndPrintTheNativeConditionalPrecision(string name, string syntax, string source)
    {
        var original = ReportDocument.Open(Sample);
        var target = Target(original, name);
        var changed = original.SetObjectFormat(new(target, [new("SystemDefaults", "false"), new("DecimalPlaces", Formula: source, Syntax: syntax)]));
        var doc = ReportDocument.Open(changed);
        var rule = Digits(doc, target);
        Assert.Equal(syntax, rule.Syntax);
        Assert.Equal(source, rule.Formula!.ReplaceLineEndings("\n"));
        var records = TslvReader.ReadAll(NativeReportFixture.Payload(changed));
        var slot = Assert.Single(records.Where(r => r.Tag == 249).SelectMany(r =>
            NativeConditions.Hooks(r, 248, formulaPoolOnly: true)), h => h.Name == "N_Decimal_Places");
        Assert.Equal(4, slot.Entry);
        Assert.Equal(changed, doc.SetObjectFormat(new(target, [new("DecimalPlaces", Formula: source, Syntax: syntax)])));

        using var input = JsonDocument.Parse(Rows);
        var (band, index) = doc.Layout.Sections.SelectMany((s, band) => s.Objects.Select((o, index) => (o, band, index)))
            .Where(x => x.o.Name == name).Select(x => (x.band, x.index)).Single();
        var amounts = input.RootElement.EnumerateArray().Select(r => Assert.IsType<string>(doc.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text)).ToArray();
        Assert.Equal(["124.3", "-243.320"], amounts);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("124.3", printed);
        Assert.Contains("-243.320", printed);
        var cleared = ReportDocument.Open(doc.SetObjectFormat(new(target, [new("DecimalPlaces", Formula: "")])));
        Assert.Null(Digits(cleared, target).Formula);
        Assert.DoesNotContain("-243.320", await Print(cleared.SaveDesign(new()), input.RootElement));
    }

    [Theory]
    [InlineData("0", "124")]
    [InlineData("10", "124.3500000000")]
    public async Task DisplayedPrecisionAndRoundingAreIndependent(string formula, string expected)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [new("DecimalPlaces", Formula: formula)]));
        using var input = JsonDocument.Parse(Rows);
        Assert.Contains(expected, await Print(changed, input.RootElement));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("11")]
    [InlineData("2.7")]
    public async Task InvalidPrintedPrecisionRejectsExport(string formula)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var changed = doc.SetObjectFormat(new(target, [new("DecimalPlaces", Formula: formula)]));
        using var input = JsonDocument.Parse(Rows);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
        Assert.Contains("N_Decimal_Places", error.Message);
    }

    [Theory]
    [InlineData("DetCreditLimit", "true", null, "Crystal", "11")]
    [InlineData("DetBasicDoubleFn", "true", null, "Crystal", "If CurrentFieldValue < 0 Then 11 Else 3")]
    [InlineData("DetCreditLimit", "false", "{customer.tier} = \"A\"", "Crystal", "If {customer.tier} = \"A\" Then 11 Else 3")]
    [InlineData("DetCreditLimit", "false", "Formula = {customer.tier} = \"A\"", "Basic", "If {customer.tier} = \"A\" Then 11 Else 3")]
    [InlineData("DetCreditLimit", "false", "OnFirstRecord", "Crystal", "If {customer.tier} = \"A\" Then 11 Else 3")]
    public async Task SuppressedNumericFieldsStillRejectInvalidConditionalPrecision(string name, string staticSuppress, string? suppressFormula, string suppressSyntax, string decimalFormula)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, name);
        var edits = new List<PropertyEdit>
        {
            new("Suppress", Value: staticSuppress, Formula: suppressFormula, Syntax: suppressFormula == null ? null : suppressSyntax),
            new("DecimalPlaces", Formula: decimalFormula, Syntax: "Crystal")
        };
        if (suppressFormula == "OnFirstRecord") edits.Add(new("CanGrow", Value: "true"));
        var changed = doc.SetObjectFormat(new(target, edits));
        using var input = JsonDocument.Parse(Rows);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
        Assert.Contains("N_Decimal_Places", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuppressedNumericFieldsStayHiddenWhenConditionalPrecisionIsValid(bool staticSuppress)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        var suppressEdit = staticSuppress
            ? new PropertyEdit("Suppress", Value: "true")
            : new PropertyEdit("Suppress", Value: "false", Formula: "{customer.tier} = \"A\"", Syntax: "Crystal");
        var changed = doc.SetObjectFormat(new(target, [
            suppressEdit,
            new("DecimalPlaces", Formula: "If {customer.tier} = \"A\" Then 4 Else 3", Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(changed, input.RootElement);
        Assert.Contains("Aster", printed);
        Assert.Contains("Birch", printed);
        Assert.DoesNotContain("124.3500", printed);
        Assert.Single(Regex.Matches(printed, @"124\.35(?!\d)")); // DetBasicDoubleFn only
        if (staticSuppress) Assert.DoesNotContain("-243.320", printed);
        else Assert.Contains("-243.320", printed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SuppressedSectionDoesNotEvaluateConditionalPrecisionForSkippedRows(bool staticSection, bool hideObject)
    {
        var doc = ReportDocument.Open(Sample);
        var section = SectionTarget(doc, "Details");
        var sectionEdit = staticSection
            ? new PropertyEdit("SectionSuppress", Value: "true")
            : new PropertyEdit("SectionSuppress", Value: "false", Formula: "{customer.tier} = \"A\"", Syntax: "Crystal");
        var bytes = doc.SetObjectFormat(new(section, [sectionEdit]));
        var reopened = ReportDocument.Open(bytes);
        var field = Target(reopened, "DetCreditLimit");
        var edits = new List<PropertyEdit>
        {
            new("DecimalPlaces", Formula: staticSection ? "11" : "If {customer.tier} = \"A\" Then 11 Else 3", Syntax: "Crystal")
        };
        if (hideObject) edits.Add(new("Suppress", Value: "true"));
        bytes = reopened.SetObjectFormat(new(field, edits));
        using var input = JsonDocument.Parse(Rows);
        string printed = await Print(bytes, input.RootElement);
        Assert.DoesNotContain("Aster", printed);
        if (staticSection) Assert.DoesNotContain("Birch", printed);
        else
        {
            Assert.Contains("Birch", printed);
            if (hideObject) Assert.DoesNotContain("-243.320", printed);
            else Assert.Contains("-243.320", printed);
        }
    }

    private static byte[] ChangeScript(byte[] report, string name, string syntax, string type, string text)
    {
        var doc = ReportDocument.Open(report);
        var script = doc.Layout.Scripts.Single(s => s.Name == name);
        return doc.SetScript(new("", name, syntax, type, text) { Ordinal = script.Ordinal });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task HiddenStatefulFormulaEvaluatesOnceInFieldOrderBeforeItsConditionalPrecision(bool staticSuppress, bool invalidOnFirstRow)
    {
        var bytes = ChangeScript(Sample, "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; Shared NumberVar n; \"Before\" & ToText(n, 0)");
        bytes = ChangeScript(bytes, "BasicDoubleFn", "Crystal", "Number",
            "WhilePrintingRecords; Shared NumberVar n; n := n + 1; n + 0.1234");
        var doc = ReportDocument.Open(bytes);
        var target = Target(doc, "DetBasicDoubleFn");
        var suppressEdit = staticSuppress
            ? new PropertyEdit("Suppress", Value: "true")
            : new PropertyEdit("Suppress", Value: "false", Formula: "{customer.tier} = \"A\"", Syntax: "Crystal");
        string decimalFormula = invalidOnFirstRow
            ? "If CurrentFieldValue < 2 Then 11 Else 3"
            : "If CurrentFieldValue < 2 Then 1 Else 3";
        bytes = doc.SetObjectFormat(new(target, [suppressEdit, new("DecimalPlaces", Formula: decimalFormula, Syntax: "Crystal")]));

        using var input = JsonDocument.Parse("""
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":10,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":20,"customer.account_code":"D2"},
             {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":30,"customer.account_code":"D3"}]
            """);
        if (invalidOnFirstRow)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(bytes, input.RootElement));
            Assert.Contains("N_Decimal_Places", error.Message);
            return;
        }
        string printed = await Print(bytes, input.RootElement);
        Assert.Equal(["Before0", "Before1", "Before2"], Regex.Matches(printed, @"Before\d+").Select(m => m.Value));
        Assert.DoesNotContain("1.1", printed);
        if (staticSuppress)
        {
            Assert.DoesNotContain("2.120", printed);
            Assert.DoesNotContain("3.120", printed);
        }
        else
        {
            Assert.Contains("2.120", printed);
            Assert.Contains("3.120", printed);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateSuppressedNumericFieldEvaluatesConditionalPrecisionAndPreservesSuppression(bool invalidDuplicate)
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        string decimalFormula = invalidDuplicate
            ? "If {customer.tier} = \"B\" Then 11 Else 3"
            : "If {customer.tier} = \"B\" Then 4 Else 3";
        var changed = doc.SetObjectFormat(new(target, [
            new("SuppressDuplicate", Value: "true"),
            new("DecimalPlaces", Formula: decimalFormula, Syntax: "Crystal")
        ]));
        using var input = JsonDocument.Parse("""
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":124.3489,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":124.3489,"customer.account_code":"D2"},
             {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":-243.3218,"customer.account_code":"D3"}]
            """);
        if (invalidDuplicate)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
            Assert.Contains("N_Decimal_Places", error.Message);
            return;
        }
        string printed = await Print(changed, input.RootElement);
        Assert.Single(Regex.Matches(printed, @"124\.350(?!\d)"));
        Assert.DoesNotContain("124.3500", printed);
        Assert.Contains("-243.320", printed);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task SubreportHiddenNumericFieldEvaluatesOnlyPrintedChildRows(bool staticSuppress, bool invalidPrintedRow)
    {
        var doc = ReportDocument.Open(SharedInvoices);
        var target = Target(doc, "SubAmount", "/1");
        var suppressEdit = staticSuppress
            ? new PropertyEdit("Suppress", Value: "true")
            : new PropertyEdit("Suppress", Value: "false", Formula: "{invoice.invoice_id} = 11", Syntax: "Crystal");
        string decimalFormula = invalidPrintedRow
            ? "If {invoice.invoice_id} = 11 Then 11 Else 3"
            : "If {invoice.invoice_id} = 99 Then 11 Else 3";
        var changed = doc.SetObjectFormat(new(target, [suppressEdit, new("DecimalPlaces", Formula: decimalFormula, Syntax: "Crystal")]));
        using var input = JsonDocument.Parse(SharedInvoicesData);
        if (invalidPrintedRow)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(changed, input.RootElement));
            Assert.Contains("N_Decimal_Places", error.Message);
            return;
        }
        string printed = await Print(changed, input.RootElement);
        Assert.DoesNotContain("17.000", printed);
        if (staticSuppress)
        {
            Assert.DoesNotContain("29.000", printed);
            Assert.DoesNotContain("41.000", printed);
        }
        else
        {
            Assert.Contains("29.000", printed);
            Assert.Contains("41.000", printed);
        }
    }

    internal static byte[] WithCurrencyFormulas(byte[] report, int formatIndex, string? symbolFormula, string? typeFormula,
        string syntax = "Crystal", string storedSymbol = "$", byte symbolType = 2, byte position = 0, byte negative = 1)
    {
        return NativeReportFixture.ReplaceContents(report, "", envelope =>
        {
            static ReportDefinitionPart ReadPart(byte[] fileBytes)
            {
                using var input = new MemoryStream(fileBytes, writable: false);
                using var sourceRoot = RootStorage.Open(input, StorageModeFlags.LeaveOpen);
                using var scratch = new MemoryStream();
                using var projection = RootStorage.Create(scratch, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen);
                int expanded = 0, parts = 0, schemaBudget = ReportDocument.MaxFileSize, pictureBudget = 32 * 1024 * 1024;
                var part = ReportDefinitionPart.Read(sourceRoot, projection, "", 0, ReportDocument.MaxFileSize,
                    ref expanded, ref parts, ref schemaBudget, ref pictureBudget);
                using var parseStream = new MemoryStream(fileBytes, writable: false);
                part.ReadFieldsAndFormatRules(Majorsilence.Crystal.Parser.RptParser.Parse(parseStream).Report!);
                return part;
            }

            static TslvRecord ActiveNumeric(ReportDefinitionPart part, int index)
            {
                var control = part.Controls[index];
                var numericRecords = control.FormatRecords(part.Records).Where(r => r.Tag == 249).ToArray();
                return NumberDisplay.Select(numericRecords, part.FieldType(control)!.Value)!;
            }

            var initialPart = ReadPart(report);
            byte[] payload = initialPart.Payload;
            var targetRecord = ActiveNumeric(initialPart, formatIndex);
            var existingBlock = FormatProperties.Block.Read(targetRecord, targetRecord.StreamOffset, 8 + targetRecord.Data.Length)!;
            var inner = targetRecord.ParseChildren().Single(r => r.Tag == 248);
            var data = (byte[])inner.Data.Clone();
            data[2] = negative;
            data[4] = 1;
            data[6] = 1;
            data[10] = symbolType;
            data[13] = position;
            string thousands = inner.ReadMutf8String(14, out int tLen) ?? ",";
            string decSep = inner.ReadMutf8String(14 + tLen, out int dLen) ?? ".";
            _ = inner.ReadMutf8String(14 + tLen + dLen, out int cLen);
            byte[] rebuiltInner = [.. data.AsSpan(0, 14), .. FormulaString.Native(thousands), .. FormulaString.Native(decSep),
                .. FormulaString.Native(storedSymbol), .. data.AsSpan(14 + tLen + dLen + cLen)];
            byte[] rebuiltBlock = NativeControlWriter.Frame(249, [.. NativeControlWriter.Frame(248, rebuiltInner),
                .. targetRecord.Data.AsSpan(existingBlock.Prefix)]);
            payload = [.. payload.AsSpan(0, targetRecord.StreamOffset), .. rebuiltBlock,
                .. payload.AsSpan(targetRecord.StreamOffset + 8 + targetRecord.Data.Length)];
            byte[] encoded = ContentsCodec.Encode(payload, envelope);

            byte[] Attach(byte[] currentEnvelope, int slot, string hookName, string resultType, string source)
            {
                byte[] candidate = NativeReportFixture.ReplaceContents(report, "", _ => currentEnvelope);
                var part = ReadPart(candidate);
                int ordinal = ReportScripts.Pool(part)!.Count;
                var script = new ScriptChange("", hookName, syntax, resultType, source) { Kind = "Formatting" };
                byte[] withFormula = ReportScripts.Write(part, script, formatProperty: true);
                byte[] nextCandidate = NativeReportFixture.ReplaceContents(report, "", _ => withFormula);
                var nextPart = ReadPart(nextCandidate);
                var nextTarget = ActiveNumeric(nextPart, formatIndex);
                var block = FormatProperties.Block.Read(nextTarget, nextTarget.StreamOffset, 8 + nextTarget.Data.Length)!;
                byte[] hooked = block.SetHook(slot, hookName, ordinal);
                byte[] finalPayload = [.. nextPart.Payload.AsSpan(0, block.Offset), .. hooked,
                    .. nextPart.Payload.AsSpan(block.Offset + block.StoredLength)];
                return ContentsCodec.Encode(finalPayload, withFormula);
            }

            if (symbolFormula != null) encoded = Attach(encoded, 11, "Currency_Symbol", "String", symbolFormula);
            if (typeFormula != null) encoded = Attach(encoded, 6, "Currency_Symbol_Type", "Number", typeFormula);
            return encoded;
        });
    }

    internal static string[] PrintedCreditLimitLines(byte[] pdfBytes)
    {
        // Extract the exact rendered DetCreditLimit cell from each detail row (between Tier and BasicHello).
        string text = PrintedReport.ReadPage(pdfBytes, 1).Text.ReplaceLineEndings("\n");
        return Regex.Matches(text, @"\b[A-E]\s+(.+?)Hello from Basic syntax")
            .Select(m => m.Groups[1].Value.Trim())
            .ToArray();
    }

    [Theory]
    [InlineData("Crystal",
        "If {customer.tier} = \"A\" Then 0 Else If {customer.tier} = \"B\" Then DefaultAttribute Else 3",
        "If {customer.tier} = \"A\" Then \"¥\" Else If {customer.tier} = \"C\" Then DefaultAttribute Else \"kr \"",
        "If {customer.tier} = \"D\" Then crNoCurrencySymbol Else If {customer.tier} = \"C\" Then DefaultAttribute Else If CurrentFieldValue < 0 Then crFixedCurrencySymbol Else crFloatingCurrencySymbol")]
    [InlineData("Basic",
        "If {customer.tier} = \"A\" Then\nFormula = 0\nElseIf {customer.tier} = \"B\" Then\nFormula = DefaultAttribute\nElse\nFormula = 3\nEnd If",
        "If {customer.tier} = \"A\" Then\nFormula = \"¥\"\nElseIf {customer.tier} = \"C\" Then\nFormula = DefaultAttribute\nElse\nFormula = \"kr \"\nEnd If",
        "If {customer.tier} = \"D\" Then\nFormula = crNoCurrencySymbol\nElseIf {customer.tier} = \"C\" Then\nFormula = DefaultAttribute\nElseIf CurrentFieldValue < 0 Then\nFormula = crFixedCurrencySymbol\nElse\nFormula = crFloatingCurrencySymbol\nEnd If")]
    public async Task ConditionalDecimalsPreservesDynamicCurrencySymbolTypeAndDefaultAttributeInScalarPrintAndPreview(
        string syntax, string decimalFormula, string symbolFormula, string typeFormula)
    {
        var original = ReportDocument.Open(Sample);
        var target = Target(original, "DetCreditLimit");
        byte[] withCurrency = WithCurrencyFormulas(Sample, target.Index, symbolFormula, typeFormula, syntax);
        var withCurrencyDoc = ReportDocument.Open(withCurrency);
        // Native data is preserved byte-for-byte on an unmodified save, and Format Editor exposes both currency formula slots.
        Assert.Equal(withCurrency, withCurrencyDoc.SaveDesign(new()));
        Assert.Equal("String", withCurrencyDoc.InspectFormat(target).Properties.Single(p => p.Key == "CurrencySymbol").ResultType);
        Assert.Equal("Number", withCurrencyDoc.InspectFormat(target).Properties.Single(p => p.Key == "CurrencySymbolType").ResultType);

        byte[] combined = withCurrencyDoc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2", decimalFormula, syntax)
        ]));
        var doc = ReportDocument.Open(combined);
        Assert.Equal(combined, doc.SaveDesign(new()));

        const string rows = """
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":1234.567,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-1234.567,"customer.account_code":"D2"},
             {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":99.9999,"customer.account_code":"D3"},
             {"customer.name":"Dove","customer.tier":"D","customer.credit_limit":0,"customer.account_code":"D4"},
             {"customer.name":"Elder","customer.tier":"E","customer.credit_limit":10.124,"customer.account_code":"D5"}]
            """;
        string[] expected = ["¥1,235", "kr -1,234.57", "$100.000", "0.000", "kr 10.120"];

        using var input = JsonDocument.Parse(rows);
        var (band, index) = doc.Layout.Sections.SelectMany((s, b) => s.Objects.Select((o, i) => (o, b, i)))
            .Where(x => x.o.Name == "DetCreditLimit").Select(x => (x.b, x.i)).Single();
        var previewed = input.RootElement.EnumerateArray().Select(r =>
        {
            var preview = doc.PreviewRow("", r.GetRawText());
            Assert.Empty(preview.Diagnostics);
            return Assert.IsType<string>(preview.Sections[band].Objects[index].Text);
        }).ToArray();
        Assert.Equal(expected, previewed);

        var printed = await PrintedReport.RenderAsync(combined, input.RootElement);
        Assert.Empty(printed.Warnings);
        // The fixed symbol in the second row gets an extra space in the printed field.
        Assert.Equal(new[] { "¥1,235", "kr  -1,234.57", "$100.000", "0.000", "kr 10.120" },
            PrintedCreditLimitLines(printed.Pdf));
    }

    [Fact]
    public async Task ConditionalDecimalsPreservesTrailingCurrencySymbolPlacementAndParentheses()
    {
        var original = ReportDocument.Open(Sample);
        var target = Target(original, "DetCreditLimit");
        // SAP SP40 PDF export rejects out-of-range Currency_Symbol_Type values (such as 99) with RDFDBadEnumFormulaResult;
        // DefaultAttribute selects the stored symbol type.
        byte[] withCurrency = WithCurrencyFormulas(Sample, target.Index,
            "If {customer.tier} = \"A\" Then \"¥\" Else \" kr\"",
            "If {customer.tier} = \"C\" Then 0 Else DefaultAttribute",
            storedSymbol: "$", symbolType: 2, position: 2, negative: 3);
        byte[] combined = ReportDocument.Open(withCurrency).SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2", "If {customer.tier} = \"A\" Then 0 Else 3", "Crystal")
        ]));
        var doc = ReportDocument.Open(combined);
        const string rows = """
            [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":-1234.567,"customer.account_code":"D1"},
             {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":-1234.567,"customer.account_code":"D2"},
             {"customer.name":"Cedar","customer.tier":"C","customer.credit_limit":-1234.567,"customer.account_code":"D3"}]
            """;
        string[] expected = ["(1,235)¥", "(1,234.570) kr", "(1,234.570)"];

        using var input = JsonDocument.Parse(rows);
        var (band, index) = doc.Layout.Sections.SelectMany((s, b) => s.Objects.Select((o, i) => (o, b, i)))
            .Where(x => x.o.Name == "DetCreditLimit").Select(x => (x.b, x.i)).Single();
        var previewed = input.RootElement.EnumerateArray()
            .Select(r => doc.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text).ToArray();
        Assert.Equal(expected, previewed);

        var printed = await PrintedReport.RenderAsync(combined, input.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Equal(expected, PrintedCreditLimitLines(printed.Pdf));
    }

    [Fact]
    public async Task UnsupportedCurrencySymbolFormulaWarnsWithoutDroppingUnrelatedPrintVariables()
    {
        var bytes = ChangeScript(Sample, "BasicHello", "Crystal", "String",
            "WhilePrintingRecords; Shared NumberVar n; n := n + 1; \"Var\" & ToText(n, 0)");
        var doc = ReportDocument.Open(bytes);
        var target = Target(doc, "DetCreditLimit");
        byte[] withUnsupported = WithCurrencyFormulas(bytes, target.Index,
            "If Sum({customer.credit_limit}, {customer.account_code}) > 0 Then \"¥\" Else \"kr \"", null);
        byte[] combined = ReportDocument.Open(withUnsupported).SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DecimalPlaces", "2", "If {customer.tier} = \"A\" Then 0 Else 3", "Crystal")
        ]));

        using var input = JsonDocument.Parse(Rows);
        var printed = await PrintedReport.RenderAsync(combined, input.RootElement);
        Assert.Contains(printed.Warnings, w => w.Contains("CurrencySymbol", StringComparison.Ordinal));
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Equal(["Var1", "Var2"], Regex.Matches(text, @"Var\d+").Select(m => m.Value));
        string[] currencyCells = Regex.Matches(text, @"\b[AB]\s+(.+?)Var[12]\b")
            .Select(match => match.Groups[1].Value.Trim()).ToArray();
        // The symbol stays as stored, and the rule beside it still works.
        Assert.Equal(["$124", "$-243.320"], currencyCells);
    }
}
