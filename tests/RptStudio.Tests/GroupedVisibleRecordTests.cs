using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class GroupedVisibleRecordTests
{
    private static byte[] SetPaging(byte[] source, short limit, int? repeatHeader, int? keepGroup = null, string scope = "") => NativeReportFixture.ReplaceContents(source, scope, envelope =>
    {
        var payload = ContentsCodec.Decode(envelope);
        var records = TslvReader.ReadAll(payload);
        var area = records.TakeWhile(r => r.Tag != 149).Last(r => r.Tag == 255);
        var flags = area.ParseChildren().Single(r => r.Tag == 254);
        // The details area's VisibleRecordNumberPerPage is a big-endian Int16 in
        // its nested format record. Both eight-byte TSLV headers precede the data.
        int offset = area.StreamOffset + 8 + flags.StreamOffset + 8 + 49;
        BinaryPrimitives.WriteInt16BigEndian(payload.AsSpan(offset), (short)(limit ^ 0x0101));
        if (repeatHeader is int level)
        {
            var group = records.Where(r => r.Tag == 136).ElementAt(level);
            Assert.Equal(0, group.ReadInt16BE(0));
            payload[group.StreamOffset + 9] ^= 1; // the group area's first Int16 enables Repeat Group Header
        }
        if (keepGroup is int keep)
        {
            var group = records.Where(r => r.Tag == 136).ElementAt(keep);
            Assert.Equal(0, group.ReadInt16BE(2));
            payload[group.StreamOffset + 11] ^= 1; // Keep Group Together is the following Int16
        }
        return ContentsCodec.Encode(payload, envelope);
    });

    private static ReportDocument Label(ReportDocument doc, string sectionName, string caption, int top = 0)
    {
        int section = doc.Layout.Sections.ToList().FindIndex(s => s.Name == sectionName);
        return ReportDocument.Open(doc.InsertControl(new("", section, "Text", caption, new(2200, top, 1800, 220), caption)));
    }

    private static async Task<string> Pages(short limit, string tiers, string variant)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
        doc = Label(Label(doc, "Group header 0", "GroupHead"), "Group footer 0", "GroupEnd");
        if (variant is "nested" or "nestedInnerRepeat" or "nestedCaption" or "nestedKeep" or "nestedKeptInner" or "nestedKeptOuter" or "naturalOuter")
        {
            doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.account_code", "Ascending")));
            doc = Label(Label(doc, "Group header 1", "InnerHead"), "Group footer 1", "InnerEnd");
        }
        if (variant is "tall" or "keepNatural") doc = Label(doc, "Details", "Spacer", 3400);
        if (variant == "nestedKeep") doc = Label(doc, "Details", "Spacer", 2600);
        if (variant == "naturalOuter") doc = Label(doc, "Details", "Spacer", 4600);
        if (variant == "naturalCount") doc = Label(doc, "Details", "Spacer", 3250);
        if (variant == "fullNaturalPage") doc = Label(doc, "Details", "Spacer", 4000);
        if (variant == "groupFormat")
        {
            int detail = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: detail),
                [new("SectionSuppress", Formula: "GroupNumber = 2", Syntax: "Crystal")])));
        }
        if (variant == "groupSelection")
        {
            var selection = doc.Layout.Scripts.Single(s => s.Kind == "Group selection");
            doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean",
                """GroupName({customer.tier}) <> "TierB" """) { Kind = selection.Kind, Ordinal = selection.Ordinal }));
        }
        if (variant == "nestedCaption")
        {
            var caption = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
            doc = ReportDocument.Open(doc.SetScript(new("", caption.Name, "Crystal", "String",
                """WhilePrintingRecords; NumberVar n; n := n + 1; "Key" & GroupName({customer.account_code})""")
                { Kind = caption.Kind, Ordinal = caption.Ordinal }));
        }

        if (variant == "reset")
        {
            doc = Label(doc, "Report footer", "LastBand");
            int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: footer),
                [new("NewPageAfter", "true"), new("ResetPageNumberAfter", "true")])));
        }
        if (variant is "hide" or "hiddenOpening" or "hiddenGroup" or "before" or "after")
        {
            int detail = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            string property = variant switch { "before" => "NewPageBefore", "after" => "NewPageAfter", _ => "SectionSuppress" };
            string formula = variant switch
            {
                "hiddenGroup" => "{customer.tier} = \"TierB\"",
                "before" or "hiddenOpening" => "{customer.name} = \"LineC\"",
                _ => "{customer.name} = \"LineB\""
            };
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: detail),
                [new(property, Formula: formula, Syntax: "Crystal")])));
        }
        var input = JsonSerializer.SerializeToElement(new { rows = tiers.Select((tier, index) =>
            new Dictionary<string, object> { ["customer.name"] = "Line" + (char)('A' + index),
                ["customer.tier"] = "Tier" + tier, ["customer.account_code"] = "Sub" + (char)('A' + index / 2 % 2) }) });
        int? repeat = variant switch
        {
            "repeat" or "groupFormat" or "groupSelection" or "keepNatural" or "keptCount" or "naturalCount" or "fullNaturalPage" => 0,
            "nestedInnerRepeat" or "nestedCaption" or "nestedKeep" or "nestedKeptInner" or "nestedKeptOuter" or "naturalOuter" => 1,
            _ => null
        };
        int? keep = variant switch
        {
            "keepNatural" or "nestedKeep" or "keptCount" or "keptPlain" or "nestedKeptOuter" or "naturalCount" or "fullNaturalPage" => 0,
            "nestedKeptInner" => 1,
            _ => null
        };
        var report = SetPaging(doc.SaveDesign(new()), limit, repeat, keep);
        var result = await PrintedReport.RenderAsync(report, input);
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        return string.Join("|", Enumerable.Range(1, first.Count).Select(i => string.Join(" ",
            Regex.Matches((i == 1 ? first : PrintedReport.ReadPage(result.Pdf, i)).Text, "GroupHead|GroupEnd|InnerHead|InnerEnd|LastBand|Line[A-Z]|KeySub[A-Z]")
                .Select(m => m.Value))));
    }

    [Theory]
    [InlineData(2, "CBABCA", "", "GroupHead LineC LineF GroupEnd|GroupHead LineB LineD GroupEnd|GroupHead LineA LineE GroupEnd")]
    [InlineData(2, "AAABBBB", "", "GroupHead LineA LineB|LineC GroupEnd GroupHead LineD|LineE LineF|LineG GroupEnd")]
    [InlineData(1, "AAABB", "", "GroupHead LineA|LineB|LineC GroupEnd|GroupHead LineD|LineE GroupEnd")]
    [InlineData(2, "", "", "GroupHead GroupEnd")]
    [InlineData(2, "AA", "", "GroupHead LineA LineB GroupEnd")]
    [InlineData(2, "AAAABBBB", "nested", "GroupHead InnerHead LineA LineB InnerEnd|InnerHead LineC LineD InnerEnd GroupEnd|GroupHead InnerHead LineE LineF InnerEnd|InnerHead LineG LineH InnerEnd GroupEnd")]
    [InlineData(2, "AAAABBBB", "nestedInnerRepeat", "GroupHead InnerHead LineA LineB InnerEnd|InnerHead LineC LineD InnerEnd GroupEnd|GroupHead InnerHead LineE LineF InnerEnd|InnerHead LineG LineH InnerEnd GroupEnd")]
    [InlineData(2, "AAABBBC", "hide", "GroupHead LineA LineC GroupEnd|GroupHead LineD LineE|LineF GroupEnd GroupHead LineG GroupEnd")]
    [InlineData(2, "AABB", "hiddenOpening", "GroupHead LineA LineB GroupEnd|GroupHead LineD GroupEnd")]
    [InlineData(2, "AAA", "hiddenOpening", "GroupHead LineA LineB GroupEnd")]
    [InlineData(2, "AABBCC", "hiddenGroup", "GroupHead LineA LineB GroupEnd|GroupHead GroupEnd GroupHead LineE LineF GroupEnd")]
    [InlineData(2, "AABBCC", "repeat", "GroupHead LineA LineB GroupEnd|GroupHead LineC LineD GroupEnd|GroupHead LineE LineF GroupEnd")]
    [InlineData(1, "AAABB", "repeat", "GroupHead LineA|GroupHead LineB|GroupHead LineC GroupEnd|GroupHead LineD|GroupHead LineE GroupEnd")]
    [InlineData(3, "AAABBBBCCC", "before", "GroupHead LineA LineB|LineC GroupEnd GroupHead LineD LineE|LineF LineG GroupEnd GroupHead LineH|LineI LineJ GroupEnd")]
    [InlineData(3, "AAABBBBCCC", "after", "GroupHead LineA LineB|LineC GroupEnd GroupHead LineD LineE|LineF LineG GroupEnd GroupHead LineH|LineI LineJ GroupEnd")]
    [InlineData(5, "AAAABBBCCCC", "tall", "GroupHead LineA LineB LineC|LineD GroupEnd GroupHead LineE LineF|LineG GroupEnd GroupHead LineH LineI|LineJ LineK GroupEnd")]
    [InlineData(3, "ABBBBCCCCC", "reset", "GroupHead LineA GroupEnd|GroupHead LineB LineC LineD|LineE GroupEnd|GroupHead LineF LineG LineH|LineI LineJ GroupEnd|LastBand")]
    [InlineData(2, "AABBCC", "groupFormat", "GroupHead LineA LineB GroupEnd|GroupHead GroupEnd GroupHead LineE LineF GroupEnd")]
    [InlineData(2, "AABBCC", "groupSelection", "GroupHead LineA LineB GroupEnd|GroupHead LineE LineF GroupEnd")]
    [InlineData(2, "AAAABBBB", "nestedCaption", "GroupHead InnerHead LineA KeySubA LineB KeySubA InnerEnd|InnerHead LineC KeySubB LineD KeySubB InnerEnd GroupEnd|GroupHead InnerHead LineE KeySubA LineF KeySubA InnerEnd|InnerHead LineG KeySubB LineH KeySubB InnerEnd GroupEnd")]
    [InlineData(50, "AABBCC", "keepNatural", "GroupHead LineA LineB GroupEnd|GroupHead LineC LineD GroupEnd|GroupHead LineE LineF GroupEnd")]
    [InlineData(50, "AAAABBBBCC", "nestedKeep", "GroupHead InnerHead LineA LineB InnerEnd InnerHead LineC LineD InnerEnd GroupEnd|GroupHead InnerHead LineE LineF InnerEnd InnerHead LineG LineH InnerEnd GroupEnd|GroupHead InnerHead LineI LineJ InnerEnd GroupEnd")]
    [InlineData(3, "AABBBCC", "keptCount", "GroupHead LineA LineB GroupEnd GroupHead LineC|GroupHead LineD LineE GroupEnd|GroupHead LineF LineG GroupEnd")]
    [InlineData(3, "AABBBCC", "keptPlain", "GroupHead LineA LineB GroupEnd GroupHead LineC|LineD LineE GroupEnd|GroupHead LineF LineG GroupEnd")]
    [InlineData(2, "ABBBBCCCCC", "keptCount", "GroupHead LineA GroupEnd GroupHead LineB|GroupHead LineC LineD|GroupHead LineE GroupEnd|GroupHead LineF LineG|GroupHead LineH LineI|GroupHead LineJ GroupEnd")]
    [InlineData(3, "AAAABBBBCC", "nestedKeptInner", "GroupHead InnerHead LineA LineB InnerEnd InnerHead LineC|InnerHead LineD InnerEnd GroupEnd GroupHead InnerHead LineE LineF InnerEnd|InnerHead LineG LineH InnerEnd GroupEnd GroupHead|InnerHead LineI LineJ InnerEnd GroupEnd")]
    [InlineData(3, "AAAABBBBCC", "nestedKeptOuter", "GroupHead InnerHead LineA LineB InnerEnd InnerHead LineC|InnerHead LineD InnerEnd GroupEnd|GroupHead InnerHead LineE LineF InnerEnd InnerHead LineG|InnerHead LineH InnerEnd GroupEnd GroupHead InnerHead LineI LineJ InnerEnd GroupEnd")]
    [InlineData(3, "AABBCCDD", "naturalCount", "GroupHead LineA LineB GroupEnd|GroupHead LineC LineD GroupEnd|GroupHead LineE LineF GroupEnd|GroupHead LineG LineH GroupEnd")]
    [InlineData(3, "ABBBCCDD", "fullNaturalPage", "GroupHead LineA GroupEnd GroupHead LineB LineC|GroupHead LineD GroupEnd GroupHead LineE LineF GroupEnd|GroupHead LineG LineH GroupEnd")]
    [InlineData(40, "AABBCC", "naturalOuter", "GroupHead InnerHead LineA LineB InnerEnd GroupEnd GroupHead InnerHead|InnerHead LineC LineD InnerEnd GroupEnd GroupHead InnerHead|InnerHead LineE LineF InnerEnd GroupEnd")]
    public async Task VisibleRecordLimitKeepsEachHeadingAndFooterWithItsRecords(short limit, string tiers, string variant, string expected)
    {
        Assert.Equal(expected, await Pages(limit, tiers, variant));
    }

    // A stored New Page Before belongs to the group opening. SP40 leaves the title on
    // page one and prints the report footer with the final group, even with a row limit.
    [Theory]
    [InlineData(0, "ABBBBCCCCC", "Title|Customer LineA|Customer LineB LineC LineD LineE|Customer LineF LineG LineH LineI LineJ FinalBand")]
    [InlineData(3, "ABBBBCCCCC", "Title|Customer LineA|Customer LineB LineC LineD|Customer LineE|Customer LineF LineG LineH|Customer LineI LineJ FinalBand")]
    [InlineData(3, "A", "Title|Customer LineA FinalBand")]
    [InlineData(3, "", "Title Customer FinalBand")]
    public async Task GroupBreakBeforeSeparatesTheTitleFromTheFirstRecord(short limit, string tiers, string expected)
    {
        var doc = TitledGroup();
        int group = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group header 0");
        var report = doc.SetObjectFormat(new(new("", Section: group), [new("NewPageBefore", "true")]));
        var rows = tiers.Select((t, i) => new Dictionary<string, object>
            { ["customer.name"] = "Line" + (char)('A' + i), ["customer.tier"] = "Tier" + t });
        var result = await PrintedReport.RenderAsync(SetPaging(report, limit, null), JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(result.Warnings);
        Assert.Equal(expected, PageWords(result.Pdf, "Title|Customer|Line[A-Z]|FinalBand"));
    }

    private static ReportDocument TitledGroup()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
        doc = Label(Label(doc, "Report header", "Title"), "Report footer", "FinalBand");
        return Label(Label(doc, "Group header 0", "GroupHead"), "Group footer 0", "GroupEnd");
    }

    // The no-data pass prints the group once. The stored break on its footer still
    // starts the next page, with a page header, before the report footer.
    [Theory]
    [InlineData(false, false, "Title Customer GroupHead GroupEnd FinalBand")]
    [InlineData(true, false, "Title Customer GroupHead GroupEnd|Customer FinalBand")]
    [InlineData(true, true, "Title Customer GroupHead GroupEnd|Customer FinalBand")]
    public async Task EmptyGroupStillHonorsItsFooterBreak(bool after, bool before, string expected)
    {
        var doc = TitledGroup();
        int Section(string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);
        if (after)
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: Section("Group footer 0")), [new("NewPageAfter", "true")])));
        if (before)
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: Section("Report footer")), [new("NewPageBefore", "true")])));
        var result = await PrintedReport.RenderAsync(SetPaging(doc.SaveDesign(new()), 2, null), JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>() }));
        Assert.Empty(result.Warnings);
        Assert.Equal(expected, PageWords(result.Pdf, "Title|Customer|GroupHead|GroupEnd|FinalBand"));
    }

    private static string PageWords(byte[] pdf, string pattern)
    {
        var first = PrintedReport.ReadPage(pdf, 1);
        return string.Join("|", Enumerable.Range(1, first.Count).Select(i => string.Join(" ",
            Regex.Matches((i == 1 ? first : PrintedReport.ReadPage(pdf, i)).Text, pattern).Select(m => m.Value))));
    }

    [Theory]
    [InlineData(false, null, null, null)]
    [InlineData(true, null, null, "MainA|ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor MainB|ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor")]
    [InlineData(true, "NewPageAfter", "Not OnLastRecord", "MainA|ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|MainB ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor")]
    [InlineData(true, "NewPageBefore", "Not OnFirstRecord", "MainA|ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|MainB ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor")]
    [InlineData(true, "NewPageAfter", "OnLastRecord", "MainA|ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor MainB|ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|")]
    [InlineData(true, "NewPageAfter", "True", "MainA|ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|MainB ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|")]
    // Four parent records, as in review-139-5264b2a/print-regression/pdf/
    // sap-sp40_parent-breaks_ChildStaticAfter.pdf and sap-sp40_parent-breaks_ChildStaticBefore.pdf.
    [InlineData(true, "NewPageAfter", null, "MainA|ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|" +
        "MainB ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|" +
        "MainC ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|" +
        "MainD ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|")]
    [InlineData(true, "NewPageBefore", null, "|MainA ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|" +
        "MainB ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|" +
        "MainC ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor|" +
        "MainD ReportStart LineA LineB|LineC LineD|LineE LineF FooterAnchor")]
    public async Task OnlyGrowingSubreportPlacementsStartMoreParentPages(bool grow, string? property, string? formula, string? expected)
    {
        Assert.Equal(expected, await ChildPages(grow, property, formula, "AABBCC", keep: false, hideDetails: false));
    }

    // The child echoes the parent's name in its header. The page boundaries
    // are the same as for the unlinked placements above.
    private const string ChildA = "ReportStart MainA LineA LineB|LineC LineD|LineE LineF FooterAnchor";
    private const string ChildB = "ReportStart MainB LineA LineB|LineC LineD|LineE LineF FooterAnchor";
    private const string ChildC = "ReportStart MainC LineA LineB|LineC LineD|LineE LineF FooterAnchor";
    private const string ChildD = "ReportStart MainD LineA LineB|LineC LineD|LineE LineF FooterAnchor";

    [Theory]
    [InlineData("NewPageBefore", null, "|MainA " + ChildA + "|MainB " + ChildB + "|MainC " + ChildC + "|MainD " + ChildD)]
    [InlineData("NewPageAfter", null, "MainA|" + ChildA + "|MainB " + ChildB + "|MainC " + ChildC + "|MainD " + ChildD + "|")]
    [InlineData("NewPageBefore", "Not OnFirstRecord", "MainA|" + ChildA + "|MainB " + ChildB)]
    [InlineData("NewPageAfter", "Not OnLastRecord", "MainA|" + ChildA + "|MainB " + ChildB)]
    [InlineData("NewPageAfter", "True", "MainA|" + ChildA + "|MainB " + ChildB + "|")]
    public async Task EachGrowingChildPrintsItsParentParameterAcrossDetailBreaks(string property, string? formula, string expected)
    {
        Assert.Equal(expected, await ChildPages(true, property, formula, "AABBCC", keep: false, hideDetails: false, linked: true));
    }

    [Theory]
    [InlineData(false, "AAABBBCCC", "MainA|ReportStart LineA LineB LineC LineD|LineE LineF|LineG LineH LineI FooterAnchor MainB|ReportStart LineA LineB LineC LineD|LineE LineF|LineG LineH LineI FooterAnchor")]
    [InlineData(true, "AAAABBBCCCC", "MainA|ReportStart LineA LineC LineD LineE|LineF LineG|LineH LineJ LineK FooterAnchor MainB|ReportStart LineA LineC LineD LineE|LineF LineG|LineH LineJ LineK FooterAnchor")]
    public async Task KeptGroupsCountTheVisibleRecordsOfEachGrowingChild(bool hideDetails, string tiers, string expected)
    {
        Assert.Equal(expected, await ChildPages(true, null, null, tiers, keep: true, hideDetails));
    }

    private static async Task<string?> ChildPages(bool grow, string? property, string? formula, string tiers, bool keep, bool hideDetails, bool linked = false)
    {
        var parent = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var child = ReportDocument.Open(parent.InsertGroup(new("", "customer.tier", "Ascending")));
        child = Label(Label(child, "Report header", "ReportStart"), "Report footer", "FooterAnchor");
        child = Label(Label(child, "Group header 0", "GroupHead"), "Group footer 0", "GroupEnd");
        int detail = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        if (hideDetails)
        {
            int childDetail = child.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            child = ReportDocument.Open(child.SetObjectFormat(new(new("", Section: childDetail),
                [new("SectionSuppress", Formula: "{customer.name} = \"LineB\" Or {customer.name} = \"LineI\"", Syntax: "Crystal")])));
        }
        if (linked)
        {
            child = CrewReport.Parameter(child, new() { Name = "Pick", Type = "String" });
            child = CrewReport.Place(child, "Report header", "ParentName", "?Pick", "Parameter", 5200);
        }
        var report = parent.InsertControl(new("", detail, "Subreport", "GroupedChild", new(0, 380, 9800, 3200))
            { Report = SetPaging(child.SaveDesign(new()), keep ? (short)4 : (short)2, 0, keep ? 0 : null), ReportName = "GroupedChild.rpt" });
        if (linked)
        {
            var document = ReportDocument.Open(report);
            var placement = document.Layout.Sections[detail].Objects.Single(o => o.Name == "GroupedChild");
            report = document.SetSubreportLink(new(placement.Id, "Pick", "customer.name", "Add"));
        }
        bool checkbox = property != null && formula == null;
        if (property != null)
            report = ReportDocument.Open(report).SetObjectFormat(new(new("", Section: detail),
                [checkbox ? new(property, "true") : new(property, Formula: formula, Syntax: "Crystal")]));
        // An inserted placement can grow. Turn Can Grow off for a fixed placement.
        if (!grow)
            report = NativeReportFixture.ReplaceContents(report, "", envelope =>
            {
                var bytes = ContentsCodec.Decode(envelope);
                var records = TslvReader.ReadAll(bytes);
                var format = records.Skip(records.FindIndex(r => r.Tag == 163) + 1).TakeWhile(r => r.Tag != 164).Single(r => r.Tag == 253);
                var flags = format.ParseChildren().Single(r => r.Tag == 252);
                Assert.Equal(1, flags.Data[9]);
                bytes[format.StreamOffset + 8 + flags.StreamOffset + 8 + 9] ^= 1;
                return ContentsCodec.Encode(bytes, envelope);
            });
        Assert.Equal(grow, ReportDocument.Open(report).Layout.Sections[detail].Objects.Single(o => o.Kind == "Subreport").SubreportFormat!.CanGrow);
        static Dictionary<string, object>[] Rows(string tiers, string prefix) => tiers.Select((tier, i) => new Dictionary<string, object>
        {
            ["customer.name"] = prefix + (char)('A' + i), ["customer.tier"] = "Tier" + tier,
            ["customer.account_code"] = "Sub" + (char)('A' + i / 2 % 2), ["customer.credit_limit"] = 1
        }).ToArray();
        var data = JsonSerializer.SerializeToElement(new { rows = Rows(checkbox ? "ABAB" : "AA", "Main"),
            subreports = new Dictionary<string, Dictionary<string, object>[]> { ["/1"] = Rows(tiers, "Line") } });
        var result = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        if (!grow)
        {
            Assert.Equal(1, first.Count);
            Assert.Contains("MainA", first.Text);
            Assert.Contains("MainB", first.Text);
            return null;
        }
        if (checkbox && property == "NewPageBefore") Assert.Empty(first.Text.Trim());
        if (checkbox && property == "NewPageAfter") Assert.Contains("Customer", PrintedReport.ReadPage(result.Pdf, first.Count).Text);
        const string pattern = "Main[A-Z]|ReportStart|Line[A-Z]|FooterAnchor";
        var pages = Enumerable.Range(1, first.Count).Select(i => string.Join(" ",
            Regex.Matches((i == 1 ? first : PrintedReport.ReadPage(result.Pdf, i)).Text, pattern).Select(m => m.Value)));
        return string.Join("|", pages);
    }

    private static ReportDocument GrowingGroupedReport(bool suppressGroupFooter = false, bool suppressReportHeader = false)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
        doc = Label(Label(doc, "Group header 0", "GroupHead"), "Group footer 0", "GroupEnd");
        int detName = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetName").FormatIndex!.Value;
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", detName), [new("CanGrow", "true")])));
        if (suppressGroupFooter)
        {
            int gf = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: gf), [new("SectionSuppress", "true")])));
        }
        if (suppressReportHeader)
        {
            int rh = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header");
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", Section: rh), [new("SectionSuppress", "true")])));
        }
        return doc;
    }

    private static string GrowingText(string label, int extraLines) =>
        extraLines <= 0 ? label : label + string.Concat(Enumerable.Range(1, extraLines).Select(i => $"\nBody{i:D2}"));

    [Theory]
    [InlineData(5, 20, "GroupHead LineA LineB LineC LineD LineE|GroupHead LineF LineG GroupEnd GroupHead LineH LineI LineJ GroupEnd|FinalBand")]
    [InlineData(5, 22, "GroupHead LineA LineB LineC LineD LineE|GroupHead LineF LineG GroupEnd|GroupHead LineH LineI LineJ GroupEnd|FinalBand")]
    [InlineData(5, 24, "GroupHead LineA LineB LineC LineD LineE|GroupHead LineF LineG GroupEnd|GroupHead LineH LineI|GroupHead LineJ GroupEnd FinalBand")]
    [InlineData(0, 24, "GroupHead LineA LineB LineC LineD LineE LineF LineG GroupEnd GroupHead LineH LineI|GroupHead LineJ GroupEnd FinalBand")]
    // Control for a shorter group which fits on an empty page.
    [InlineData(0, 20, "GroupHead LineA LineB LineC LineD LineE LineF LineG GroupEnd|GroupHead LineH LineI LineJ GroupEnd FinalBand")]
    public async Task GroupHeadingRepeatsForContinuedRowsButNotAfterTheGroupEnds(short limit, int lines, string expected) =>
        Assert.Equal(expected, await GrowingAccounts(limit, lines));

    [Fact]
    public async Task AnOversizedGroupDoesNotDisableKeepTogetherForTheNextGroup()
    {
        Assert.Equal("GroupHead LineA LineB LineC LineD LineE LineF LineG GroupEnd GroupHead LineH LineI|" +
            "GroupHead LineJ GroupEnd|GroupHead LineK LineL LineM GroupEnd FinalBand", await GrowingAccounts(0, 24, 20));
    }

    private static async Task<string> GrowingAccounts(short limit, int lines, int? following = null)
    {
        var doc = TitledGroup();
        int account = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetAccount").FormatIndex!.Value;
        var report = doc.SetObjectFormat(new(new("", account), [new("CanGrow", "true")]));
        var rows = Enumerable.Range(0, following == null ? 10 : 13).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = "Line" + (char)('A' + i),
            ["customer.account_code"] = i < 7 ? "x" : string.Join("\r\n", Enumerable.Repeat("x", i < 10 ? lines : following!.Value)),
            ["customer.tier"] = i < 7 ? "TierA" : i < 10 ? "TierB" : "TierC",
            ["customer.credit_limit"] = 1
        });
        var result = await PrintedReport.RenderAsync(SetPaging(report, limit, 0, 0), JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(result.Warnings);
        return PageWords(result.Pdf, "GroupHead|GroupEnd|Line[A-Z]|FinalBand");
    }

    // The print marks a group that is kept together. The first has seven records, the others have three.
    [Fact]
    public async Task ASelectionLeavesOutGroupsOnAFormulaThatAreKeptTogether()
    {
        var doc = ReportDocument.Open(ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")))
            .SetScript(new("", "Band", "Crystal", "Number", "{customer.credit_limit} * 2")));
        doc = Label(ReportDocument.Open(doc.InsertGroup(new("", "@Band", "Ascending"))), "Group header 0", "GroupHead");
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Group selection");
        doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "Count({customer.name}, {@Band}) > 5") { Kind = selection.Kind, Ordinal = selection.Ordinal }));
        int account = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetAccount").FormatIndex!.Value;
        var report = SetPaging(doc.SetObjectFormat(new(new("", account), [new("CanGrow", "true")])), 0, 0, 0);
        var rows = Enumerable.Range(0, 13).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = "Line" + (char)('A' + i), ["customer.account_code"] = "x",
            ["customer.tier"] = "x", ["customer.credit_limit"] = i < 7 ? 1 : i < 10 ? 2 : 3
        });
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(result.Warnings);
        Assert.Equal("GroupHead LineA LineB LineC LineD LineE LineF LineG", PageWords(result.Pdf, "GroupHead|Line[A-Z]"));
    }

    [Fact]
    public async Task ATopNLeavesOutGroupsThatAreKeptTogether()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        doc = Label(ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending", "customer.credit_limit"))), "Group header 0", "GroupHead");
        int account = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetAccount").FormatIndex!.Value;
        var report = TopNPrintTests.Rank(SetPaging(doc.SetObjectFormat(new(new("", account), [new("CanGrow", "true")])), 0, 0, 0), 1, field: "customer.credit_limit");
        var rows = Enumerable.Range(0, 5).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = "Line" + (char)('A' + i), ["customer.account_code"] = "x",
            ["customer.tier"] = i < 3 ? "TierA" : "TierB", ["customer.credit_limit"] = i < 3 ? 10 : 90
        });
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(result.Warnings);
        Assert.Equal("GroupHead LineD LineE", PageWords(result.Pdf, "GroupHead|Line[A-Z]"));
    }

    [Fact]
    public async Task OuterFooterCanContinueWithoutReopeningItsLastInnerGroup()
    {
        var doc = ReportDocument.Open(TitledGroup().InsertGroup(new("", "customer.account_code", "Ascending")));
        doc = Label(Label(doc, "Group header 1", "InnerHead"), "Group footer 1", "InnerEnd");
        doc = Label(doc, "Details", "HeightWitness", 3880);
        var rows = Enumerable.Range(0, 9).Select(i => new Dictionary<string, object>
        {
            ["customer.name"] = "Line" + (char)('A' + i),
            ["customer.account_code"] = "Sub" + (char)('A' + i / 2 % 2),
            ["customer.tier"] = "Tier" + (char)('A' + i / 3),
            ["customer.credit_limit"] = 1
        });
        var report = SetPaging(doc.SaveDesign(new()), 40, 1);
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(result.Warnings);
        Assert.Equal("GroupHead InnerHead LineA LineB InnerEnd InnerHead LineC InnerEnd|" +
            "GroupEnd GroupHead InnerHead LineE LineF InnerEnd InnerHead LineD InnerEnd GroupEnd GroupHead|" +
            "InnerHead LineI InnerEnd InnerHead LineG LineH InnerEnd GroupEnd FinalBand",
            PageWords(result.Pdf, "GroupHead|GroupEnd|InnerHead|InnerEnd|Line[A-Z]|FinalBand"));
    }

    [Theory]
    [InlineData(20, "GroupHead LineA LineB LineC LineD LineE|GroupHead LineF LineG GroupEnd|GroupHead LineH LineI LineJ GroupEnd")]
    [InlineData(26, "GroupHead LineA LineB LineC LineD LineE|GroupHead LineF LineG GroupEnd|GroupHead LineH LineI|GroupHead LineJ GroupEnd")]
    public async Task MixedHeightKeptGroupMovesOffLaterPageEvenWhenSlotsRemain(int tierBLines, string expected)
    {
        var doc = GrowingGroupedReport();
        var rows = Enumerable.Range(0, 7).Select(i => new Dictionary<string, object>
            { ["customer.name"] = "Line" + (char)('A' + i), ["customer.tier"] = "TierA", ["customer.account_code"] = "SubA" })
            .Concat(Enumerable.Range(0, 3).Select(i => new Dictionary<string, object>
            { ["customer.name"] = GrowingText("Line" + (char)('H' + i), tierBLines), ["customer.tier"] = "TierB", ["customer.account_code"] = "SubB" }))
            .ToArray();
        var report = SetPaging(doc.SaveDesign(new()), limit: 5, repeatHeader: 0, keepGroup: 0);
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        var actual = string.Join("|", Enumerable.Range(1, first.Count).Select(i => string.Join(" ",
            Regex.Matches((i == 1 ? first : PrintedReport.ReadPage(result.Pdf, i)).Text, "GroupHead|GroupEnd|Line[A-Z]").Select(m => m.Value))));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task MixedHeightKeptGroupWithoutGroupFooterMovesWhenSingleTallDetailOverflows()
    {
        var doc = GrowingGroupedReport(suppressGroupFooter: true);
        var rows = Enumerable.Range(0, 8).Select(i => new Dictionary<string, object>
            { ["customer.name"] = GrowingText("Line" + (char)('A' + i), i < 5 ? 0 : 12), ["customer.tier"] = "TierA", ["customer.account_code"] = "SubA" })
            .Append(new Dictionary<string, object>
            { ["customer.name"] = GrowingText("LineI", 28), ["customer.tier"] = "TierB", ["customer.account_code"] = "SubB" })
            .ToArray();
        var report = SetPaging(doc.SaveDesign(new()), limit: 5, repeatHeader: 0, keepGroup: 0);
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        var pages = Enumerable.Range(1, first.Count).Select(i => string.Join(" ",
            Regex.Matches((i == 1 ? first : PrintedReport.ReadPage(result.Pdf, i)).Text, "GroupHead|Line[A-Z]|Tier[AB]").Select(m => m.Value))).ToArray();
        Assert.Equal(3, pages.Length);
        Assert.DoesNotContain("TierB", pages[1]);
        Assert.Contains("TierB GroupHead LineI", pages[2]);
    }

    [Fact]
    public async Task TallFirstGroupAtTopOfPageDoesNotLeaveBlankFirstPage()
    {
        var doc = GrowingGroupedReport(suppressReportHeader: true);
        var rows = Enumerable.Range(0, 3).Select(i => new Dictionary<string, object>
            { ["customer.name"] = GrowingText("Line" + (char)('A' + i), 26), ["customer.tier"] = "TierA", ["customer.account_code"] = "SubA" })
            .Concat(Enumerable.Range(0, 6).Select(i => new Dictionary<string, object>
            { ["customer.name"] = "Line" + (char)('D' + i), ["customer.tier"] = "TierB", ["customer.account_code"] = "SubB" }))
            .ToArray();
        var report = SetPaging(doc.SaveDesign(new()), limit: 5, repeatHeader: 0, keepGroup: 0);
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Contains("LineA", first.Text);
    }

    [Fact]
    public async Task GrowingChildPreservesPhysicalKeepAcrossMultipleInvocations()
    {
        var parent = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var child = GrowingGroupedReport();
        int detail = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var report = parent.InsertControl(new("", detail, "Subreport", "GroupedChild", new(0, 380, 9800, 3200))
            { Report = SetPaging(child.SaveDesign(new()), limit: 5, repeatHeader: 0, keepGroup: 0), ReportName = "GroupedChild.rpt" });
        Assert.True(ReportDocument.Open(report).Layout.Sections[detail].Objects.Single(o => o.Kind == "Subreport").SubreportFormat!.CanGrow);
        var childRows = Enumerable.Range(0, 7).Select(i => new Dictionary<string, object>
            { ["customer.name"] = "Line" + (char)('A' + i), ["customer.tier"] = "TierA", ["customer.account_code"] = "SubA", ["customer.credit_limit"] = 1 })
            .Concat(Enumerable.Range(0, 3).Select(i => new Dictionary<string, object>
            { ["customer.name"] = GrowingText("Line" + (char)('H' + i), 20), ["customer.tier"] = "TierB", ["customer.account_code"] = "SubB", ["customer.credit_limit"] = 1 }))
            .ToArray();
        var parentRows = new[]
        {
            new Dictionary<string, object> { ["customer.name"] = "MainA", ["customer.tier"] = "TierA", ["customer.account_code"] = "SubA", ["customer.credit_limit"] = 1 },
            new Dictionary<string, object> { ["customer.name"] = "MainB", ["customer.tier"] = "TierA", ["customer.account_code"] = "SubB", ["customer.credit_limit"] = 1 }
        };
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = parentRows,
            subreports = new Dictionary<string, Dictionary<string, object>[]> { ["/1"] = childRows }
        });
        var result = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        var pages = Enumerable.Range(1, first.Count).Select(i => string.Join(" ",
            Regex.Matches((i == 1 ? first : PrintedReport.ReadPage(result.Pdf, i)).Text, "Main[A-Z]|GroupHead|GroupEnd|Line[A-Z]").Select(m => m.Value))).ToArray();
        int[] pagesOfH = Enumerable.Range(0, pages.Length).Where(i => pages[i].Contains("LineH")).ToArray();
        int[] pagesOfJ = Enumerable.Range(0, pages.Length).Where(i => pages[i].Contains("LineJ")).ToArray();
        int[] pagesOfG = Enumerable.Range(0, pages.Length).Where(i => pages[i].Contains("LineG")).ToArray();
        Assert.Equal(2, pagesOfH.Length);
        Assert.Equal(pagesOfH, pagesOfJ);
        for (int k = 0; k < 2; k++)
            Assert.True(pagesOfH[k] > pagesOfG[k], $"Expected TierB invocation {k + 1} (LineH..LineJ) to move off LineG's page; pages: {string.Join(" | ", pages)}");
    }

    [Fact]
    public async Task LinkedChildSecondInvocationWithoutNumericLimitKeepsGroupPhysicallyTogether()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedCountedChild.rpt")));
        int detName = doc.Layout.Subreports.Single().Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetName").FormatIndex!.Value;
        byte[] report = doc.SetObjectFormat(new(new("/1", detName), [new("CanGrow", "true")]));
        // LinkA has 7 short rows (hits limit 4 -> marks child scope numeric).
        // LinkB has only 3 rows total (never hits limit 4): TierA (LineH) prints on Page 4,
        // and kept TierB (LineI, LineJ) moves cleanly together onto Page 5.
        var childRows = Enumerable.Range(0, 7).Select(i => new Dictionary<string, object>
            { ["customer.name"] = "Line" + (char)('A' + i), ["customer.tier"] = "TierA", ["customer.account_code"] = "LinkA", ["customer.credit_limit"] = 1 })
            .Concat(new[]
            {
                new Dictionary<string, object> { ["customer.name"] = GrowingText("LineH", 25), ["customer.tier"] = "TierA", ["customer.account_code"] = "LinkB", ["customer.credit_limit"] = 1 },
                new Dictionary<string, object> { ["customer.name"] = GrowingText("LineI", 22), ["customer.tier"] = "TierB", ["customer.account_code"] = "LinkB", ["customer.credit_limit"] = 1 },
                new Dictionary<string, object> { ["customer.name"] = GrowingText("LineJ", 22), ["customer.tier"] = "TierB", ["customer.account_code"] = "LinkB", ["customer.credit_limit"] = 1 }
            }).ToArray();
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[]
            {
                new Dictionary<string, object> { ["customer.name"] = "MainA", ["customer.tier"] = "TierA", ["customer.account_code"] = "LinkA", ["customer.credit_limit"] = 1 },
                new Dictionary<string, object> { ["customer.name"] = "MainB", ["customer.tier"] = "TierA", ["customer.account_code"] = "LinkB", ["customer.credit_limit"] = 1 }
            },
            subreports = new Dictionary<string, Dictionary<string, object>[]> { ["/1"] = childRows }
        });
        var result = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        var pages = Enumerable.Range(1, first.Count).Select(i => string.Join(" ",
            Regex.Matches((i == 1 ? first : PrintedReport.ReadPage(result.Pdf, i)).Text, "Main[A-Z]|GroupHead|GroupEnd|Line[A-Z]|Tier[AB]").Select(m => m.Value))).ToArray();
        int pageH = Array.FindIndex(pages, p => p.Contains("LineH"));
        int pageI = Array.FindIndex(pages, p => p.Contains("LineI"));
        int pageJ = Array.FindIndex(pages, p => p.Contains("LineJ"));
        Assert.True(pageI > pageH, $"Expected LinkB's kept TierB (LineI, LineJ) to move off LineH's page; pages: {string.Join(" | ", pages)}");
        Assert.Equal(pageI, pageJ);
    }

    [Fact]
    public async Task OuterKeptGroupMovesWhenInnerNonKeptGroupFooterOverflows()
    {
        // Outer group (tier) is kept with a suppressed outer footer; inner group (account_code) is NOT kept,
        // and its tall footer is the only part of TierB that overflows Page 2. Ancestor footer observation must move TierB.
        var doc = GrowingGroupedReport(suppressGroupFooter: true);
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.account_code", "Ascending")));
        doc = Label(doc, "Group header 1", "InnerHead");
        doc = Label(doc, "Group footer 1", "InnerEnd", top: 6200);
        var rows = Enumerable.Range(0, 7).Select(i => new Dictionary<string, object>
            { ["customer.name"] = "Line" + (char)('A' + i), ["customer.tier"] = "TierA", ["customer.account_code"] = "SubA" })
            .Append(new Dictionary<string, object>
            { ["customer.name"] = GrowingText("LineH", 12), ["customer.tier"] = "TierB", ["customer.account_code"] = "SubB" })
            .ToArray();
        var report = SetPaging(doc.SaveDesign(new()), limit: 5, repeatHeader: 0, keepGroup: 0);
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        var pages = Enumerable.Range(1, first.Count).Select(i => string.Join(" ",
            Regex.Matches((i == 1 ? first : PrintedReport.ReadPage(result.Pdf, i)).Text, "GroupHead|InnerHead|InnerEnd|Line[A-Z]|Tier[AB]").Select(m => m.Value))).ToArray();
        int pageG = Array.FindIndex(pages, p => p.Contains("LineG"));
        int pageH = Array.FindIndex(pages, p => p.Contains("LineH"));
        int pageInnerEnd = Array.FindLastIndex(pages, p => p.Contains("InnerEnd"));
        Assert.True(pageH > pageG, $"Expected outer kept TierB to move off LineG's page when inner footer overflows; pages: {string.Join(" | ", pages)}");
        Assert.Equal(pageH, pageInnerEnd);
    }
}
