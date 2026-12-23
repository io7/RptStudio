using System.Buffers.Binary;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class SectionAreaPagingTests
{
    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".rpt"));

    private static FormatProperty? FindProperty(ReportDocument doc, FormatTarget target, string key) =>
        doc.InspectFormat(target).Properties.FirstOrDefault(p => p.Key == key);

    internal static byte[] WithAreaNewPage(byte[] report, string scope, int sectionTag, bool? before = null, bool? after = null, int duplicateSectionCount = 1)
    {
        return ReplaceContents(report, scope, envelope =>
        {
            byte[] payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            int areaStart = -1, areaEnd = -1, areaPropsIdx = -1, secStartIdx = -1, secEndIdx = -1;
            for (int i = 0; i < records.Count; i++)
            {
                if (records[i].Tag != 138) continue;
                int j = i + 1;
                if (j < records.Count && records[j].Tag == 156) j++;
                int props = j < records.Count && records[j].Tag == 255 ? j : -1;
                if (props >= 0) j++;
                int firstSec = -1, firstSecEnd = -1;
                int end = j;
                while (end < records.Count && records[end].Tag != 139)
                {
                    if (records[end].Tag == sectionTag && firstSec < 0)
                    {
                        firstSec = end;
                        int k = end + 1;
                        while (k < records.Count && records[k].Tag != sectionTag + 1) k++;
                        firstSecEnd = k;
                    }
                    end++;
                }
                if (firstSec >= 0)
                {
                    areaStart = i;
                    areaEnd = end;
                    areaPropsIdx = props;
                    secStartIdx = firstSec;
                    secEndIdx = firstSecEnd;
                    break;
                }
            }
            Assert.True(areaStart >= 0 && areaPropsIdx >= 0 && secStartIdx >= 0 && secEndIdx > secStartIdx);

            // Rewrite area header section count when duplicating a section.
            byte[] areaHeaderBytes = (byte[])records[areaStart].Data.Clone();
            if (duplicateSectionCount > 1)
                BinaryPrimitives.WriteUInt16BigEndian(areaHeaderBytes.AsSpan(4), (ushort)duplicateSectionCount);
            byte[] newAreaHeader = NativeControlWriter.Frame(138, areaHeaderBytes);

            // Rewrite area tag-255 inner tag-254 NewPageBefore (bytes 9..10) and NewPageAfter (bytes 11..12).
            var areaProps = records[areaPropsIdx];
            var inner = areaProps.ParseChildren().First(c => c.Tag == 254);
            byte[] innerData = (byte[])inner.Data.Clone();
            Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(innerData.AsSpan(3))); // area-level (mQ == 0)
            if (before.HasValue) BinaryPrimitives.WriteUInt16BigEndian(innerData.AsSpan(9), (ushort)(before.Value ? 1 : 0));
            if (after.HasValue) BinaryPrimitives.WriteUInt16BigEndian(innerData.AsSpan(11), (ushort)(after.Value ? 1 : 0));
            int prefixLen = 8 + inner.Data.Length;
            byte[] newAreaProps = NativeControlWriter.Frame(255, [.. NativeControlWriter.Frame(254, innerData), .. areaProps.Data.AsSpan(prefixLen)]);

            // Build raw bytes for one section slice (from secStartIdx through secEndIdx inclusive).
            int FrameEnd(int idx) => idx + 1 < records.Count ? records[idx + 1].StreamOffset : payload.Length;
            int secSliceStart = records[secStartIdx].StreamOffset;
            int secSliceEnd = FrameEnd(secEndIdx);
            byte[] secSlice = payload[secSliceStart..secSliceEnd];

            using var output = new MemoryStream();
            output.Write(payload.AsSpan(0, records[areaStart].StreamOffset));
            output.Write(newAreaHeader);
            int afterHeader = FrameEnd(areaStart);
            output.Write(payload.AsSpan(afterHeader, records[areaPropsIdx].StreamOffset - afterHeader));
            output.Write(newAreaProps);
            int afterProps = FrameEnd(areaPropsIdx);
            output.Write(payload.AsSpan(afterProps, secSliceStart - afterProps));
            for (int n = 0; n < duplicateSectionCount; n++)
                output.Write(secSlice);
            output.Write(payload.AsSpan(secSliceEnd));
            return ContentsCodec.Encode(output.ToArray(), envelope);
        });
    }

    [Fact]
    public void AreaBreaksUseTheSameFileIndexAsLocalFormatsEvenAfterAnUnwrappedSection()
    {
        // Only the second Details section is inside an area. Include its optional tag 156.
        static byte[] Frame(int tag) => NativeControlWriter.Frame(tag, []);
        byte[] area = new byte[13];
        area[10] = area[12] = 1;
        byte[] flags = NativeControlWriter.Frame(255, NativeControlWriter.Frame(254, area));
        var records = TslvReader.ReadAll([
            .. Frame(149), .. Frame(255), .. Frame(150),
            .. Frame(134), .. Frame(138), .. Frame(156), .. flags,
            .. Frame(149), .. Frame(255), .. Frame(150), .. Frame(139), .. Frame(135)
        ]);

        var (formats, paging) = NativeConditions.SectionFormats(records);
        Assert.Same(records[1], formats[0]);
        Assert.Same(records[8], formats[1]);
        var inherited = Assert.Single(paging);
        Assert.Equal(1, inherited.Key);
        Assert.Equal(new NativeConditions.AreaPagingFlags(true, true), inherited.Value);
    }

    [Fact]
    public void BlankAndOrdinaryLocalOnlyReportsShowNoInheritedAreaPaging()
    {
        var blankBytes = ReportDocument.CreateBlank();
        var blank = ReportDocument.Open(blankBytes);
        var blankPages = blank.InspectFormat(new("", Section: 0) { IncludeSections = true }).Sections!;
        Assert.All(blankPages, page =>
        {
            Assert.DoesNotContain(page.Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
        });

        // Ordinary local-only New Page Before and After on Details must not show inherited area indicators.
        int details = blank.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var localOnlyBytes = blank.SetObjectFormat(new(new("", Section: details), [
            new("NewPageBefore", "true"),
            new("NewPageAfter", "true")
        ]));
        var localOnly = ReportDocument.Open(localOnlyBytes);
        var detailSheet = localOnly.InspectFormat(new("", Section: details));
        Assert.Equal("true", detailSheet.Properties.Single(p => p.Key == "NewPageBefore").Value);
        Assert.Equal("true", detailSheet.Properties.Single(p => p.Key == "NewPageAfter").Value);
        Assert.DoesNotContain(detailSheet.Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
    }

    [Fact]
    public void MultiSectionAreaShowsInheritedBeforeOnlyOnFirstAndAfterOnlyOnLast()
    {
        var bytes = WithAreaNewPage(ReportDocument.CreateBlank(), "", sectionTag: 149, before: true, after: true, duplicateSectionCount: 3);
        var doc = ReportDocument.Open(bytes);
        var parsed = RptParser.Parse(new MemoryStream(bytes)).Report!;
        var detailModels = parsed.Sections.Where(s => s.Type == Majorsilence.Crystal.Model.SectionType.Details).ToArray();
        Assert.Equal(new[] { true, false, false }, detailModels.Select(s => s.NewPageBefore));
        Assert.Equal(new[] { false, false, true }, detailModels.Select(s => s.NewPageAfter));

        var sheet = doc.InspectFormat(new("", Section: 0) { IncludeSections = true });
        var sections = sheet.Sections!;
        var detailA = sections.Single(s => s.Name == "Details a");
        var detailB = sections.Single(s => s.Name == "Details b");
        var detailC = sections.Single(s => s.Name == "Details c");

        // First section gets inherited New Page Before only; local switch remains false and editable.
        Assert.Equal("false", detailA.Properties.Single(p => p.Key == "NewPageBefore").Value);
        Assert.Equal("boolean", detailA.Properties.Single(p => p.Key == "NewPageBefore").Input);
        var beforeNote = Assert.Single(detailA.Properties, p => p.Key == "AreaNewPageBefore");
        Assert.Equal("Paging", beforeNote.Tab);
        Assert.Equal("readonly", beforeNote.Input);
        Assert.Contains("area", beforeNote.Value!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("formula", beforeNote.Value!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(detailA.Properties, p => p.Key == "AreaNewPageAfter");

        // Middle section gets neither.
        Assert.DoesNotContain(detailB.Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");

        // Last section gets inherited New Page After only; local switch remains false and editable.
        Assert.Equal("false", detailC.Properties.Single(p => p.Key == "NewPageAfter").Value);
        Assert.Equal("boolean", detailC.Properties.Single(p => p.Key == "NewPageAfter").Input);
        var afterNote = Assert.Single(detailC.Properties, p => p.Key == "AreaNewPageAfter");
        Assert.Equal("Paging", afterNote.Tab);
        Assert.Equal("readonly", afterNote.Input);
        Assert.Contains("area", afterNote.Value!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("formula", afterNote.Value!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(detailC.Properties, p => p.Key == "AreaNewPageBefore");

        // Crystal's built-in defaults on Report header, Report footer, and Page footer do not show indicators.
        foreach (var name in new[] { "Report header", "Page header", "Report footer", "Page footer" })
            Assert.DoesNotContain(sections.Single(s => s.Name == name).Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
    }

    [Fact]
    public void SingleSectionAreaWithBothFlagsAndCoverOrFooterBreaksShowExpectedIndicators()
    {
        var singleBoth = WithAreaNewPage(ReportDocument.CreateBlank(), "", sectionTag: 149, before: true, after: true, duplicateSectionCount: 1);
        var singleDoc = ReportDocument.Open(singleBoth);
        int detailIdx = singleDoc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var detailSheet = singleDoc.InspectFormat(new("", Section: detailIdx));
        Assert.Single(detailSheet.Properties, p => p.Key == "AreaNewPageBefore");
        Assert.Single(detailSheet.Properties, p => p.Key == "AreaNewPageAfter");

        // Report header NewPageAfter (cover page) applies to last Report header section; default NewPageBefore is ignored.
        var cover = WithAreaNewPage(ReportDocument.CreateBlank(), "", sectionTag: 141, after: true, duplicateSectionCount: 2);
        var coverPages = ReportDocument.Open(cover).InspectFormat(new("", Section: 0) { IncludeSections = true }).Sections!;
        Assert.DoesNotContain(coverPages.Single(s => s.Name == "Report header a").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
        Assert.Single(coverPages.Single(s => s.Name == "Report header b").Properties, p => p.Key == "AreaNewPageAfter");
        Assert.DoesNotContain(coverPages.Single(s => s.Name == "Report header b").Properties, p => p.Key == "AreaNewPageBefore");

        // Report footer NewPageBefore applies to first Report footer section; default NewPageAfter is ignored.
        var footerBreak = WithAreaNewPage(ReportDocument.CreateBlank(), "", sectionTag: 143, before: true, duplicateSectionCount: 2);
        var footerPages = ReportDocument.Open(footerBreak).InspectFormat(new("", Section: 0) { IncludeSections = true }).Sections!;
        Assert.Single(footerPages.Single(s => s.Name == "Report footer a").Properties, p => p.Key == "AreaNewPageBefore");
        Assert.DoesNotContain(footerPages.Single(s => s.Name == "Report footer a").Properties, p => p.Key == "AreaNewPageAfter");
        Assert.DoesNotContain(footerPages.Single(s => s.Name == "Report footer b").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");

        // Page header and Page footer area flags do not produce report page-break indicators.
        var pageFlags = WithAreaNewPage(WithAreaNewPage(ReportDocument.CreateBlank(), "", sectionTag: 145, before: true, after: true), "", sectionTag: 147, before: true, after: true);
        var pageSections = ReportDocument.Open(pageFlags).InspectFormat(new("", Section: 0) { IncludeSections = true }).Sections!;
        Assert.DoesNotContain(pageSections.Single(s => s.Name == "Page header").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
        Assert.DoesNotContain(pageSections.Single(s => s.Name == "Page footer").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
    }

    [Fact]
    public void SyntheticCustomerStatementShowsInheritedGroupHeaderBeforeOnlyOnFirstSubsection()
    {
        var doc = ReportDocument.Open(Read("CustomerStatement"));
        var sections = doc.InspectFormat(new("", Section: 0) { IncludeSections = true }).Sections!;
        var ghA = sections.Single(s => s.Name == "Group header 0 a");
        var ghB = sections.Single(s => s.Name == "Group header 0 b");
        var ghC = sections.Single(s => s.Name == "Group header 0 c");

        Assert.Equal("false", ghA.Properties.Single(p => p.Key == "NewPageBefore").Value);
        Assert.Single(ghA.Properties, p => p.Key == "AreaNewPageBefore" && p.Tab == "Paging" && p.Input == "readonly");
        Assert.DoesNotContain(ghA.Properties, p => p.Key == "AreaNewPageAfter");
        Assert.DoesNotContain(ghB.Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
        Assert.DoesNotContain(ghC.Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
        Assert.DoesNotContain(sections.Single(s => s.Name == "Report header").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
        Assert.DoesNotContain(sections.Single(s => s.Name == "Report footer").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
        Assert.DoesNotContain(sections.Single(s => s.Name == "Page footer").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
    }

    [Fact]
    public void ChildSubreportScopeIsolatesInheritedAreaPagingFromParent()
    {
        var child = WithAreaNewPage(ReportDocument.CreateBlank(), "", sectionTag: 149, before: true, after: true, duplicateSectionCount: 2);
        var combinedChildPaged = ControlTests.CreateSavedSubreport(ReportDocument.CreateBlank(), child, slot: 7);
        var doc = ReportDocument.Open(combinedChildPaged);
        var sub = Assert.Single(doc.Layout.Subreports);

        // Parent has no inherited area paging.
        var parentPages = doc.InspectFormat(new("", Section: 0) { IncludeSections = true }).Sections!;
        Assert.All(parentPages, page => Assert.DoesNotContain(page.Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter"));

        // Child shows inherited Before on Details a and inherited After on Details b, and none on headers/footers.
        var childPages = doc.InspectFormat(new(sub.Id, Section: 0) { IncludeSections = true }).Sections!;
        Assert.Single(childPages.Single(s => s.Name == "Details a").Properties, p => p.Key == "AreaNewPageBefore");
        Assert.DoesNotContain(childPages.Single(s => s.Name == "Details a").Properties, p => p.Key == "AreaNewPageAfter");
        Assert.Single(childPages.Single(s => s.Name == "Details b").Properties, p => p.Key == "AreaNewPageAfter");
        Assert.DoesNotContain(childPages.Single(s => s.Name == "Details b").Properties, p => p.Key == "AreaNewPageBefore");
        Assert.DoesNotContain(childPages.Single(s => s.Name == "Report header").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");

        // Reverse direction: parent has area paging while child does not.
        var parentPaged = WithAreaNewPage(ReportDocument.CreateBlank(), "", sectionTag: 149, before: true);
        var combinedParentPaged = ControlTests.CreateSavedSubreport(parentPaged, ReportDocument.CreateBlank(), slot: 7);
        var reverseDoc = ReportDocument.Open(combinedParentPaged);
        var reverseSub = Assert.Single(reverseDoc.Layout.Subreports);
        int parentDetail = reverseDoc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        Assert.NotNull(FindProperty(reverseDoc, new("", Section: parentDetail), "AreaNewPageBefore"));
        var reverseChildPages = reverseDoc.InspectFormat(new(reverseSub.Id, Section: 0) { IncludeSections = true }).Sections!;
        Assert.All(reverseChildPages, page => Assert.DoesNotContain(page.Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter"));
    }

    [Fact]
    public void NoOpSaveAndLocalEditsPreserveBytesAndRejectInheritedWrites()
    {
        var original = WithAreaNewPage(ReportDocument.CreateBlank(), "", sectionTag: 149, before: true, duplicateSectionCount: 2);
        var doc = ReportDocument.Open(original);
        int detailA = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var target = new FormatTarget("", Section: detailA);

        // No-op save keeps exact bytes.
        Assert.Equal(original, doc.SaveDesign(new()));

        // Local edits (checkbox + formula + suppression) stay enabled and separated from inherited area setting.
        var editedBytes = doc.SetObjectFormat(new(target, [
            new("NewPageBefore", "true", Formula: "Not OnFirstRecord", Syntax: "Crystal"),
            new("SectionSuppress", "true")
        ]));
        var edited = ReportDocument.Open(editedBytes);
        var editedSheet = edited.InspectFormat(target);
        Assert.Equal("true", editedSheet.Properties.Single(p => p.Key == "NewPageBefore").Value);
        Assert.Equal("Not OnFirstRecord", editedSheet.Properties.Single(p => p.Key == "NewPageBefore").Formula);
        Assert.Equal("true", editedSheet.Properties.Single(p => p.Key == "SectionSuppress").Value);
        var areaProp = Assert.Single(editedSheet.Properties, p => p.Key == "AreaNewPageBefore");
        Assert.Equal("readonly", areaProp.Input);
        Assert.Contains("suppression", areaProp.Value!, StringComparison.OrdinalIgnoreCase);

        // Restoring local properties restores the original section flag while leaving area paging intact.
        var restoredBytes = edited.SetObjectFormat(new(target, [
            new("NewPageBefore", "false", Formula: ""),
            new("SectionSuppress", "false")
        ]));
        var restored = ReportDocument.Open(restoredBytes);
        Assert.Equal("false", FindProperty(restored, target, "NewPageBefore")!.Value);
        Assert.Null(FindProperty(restored, target, "NewPageBefore")!.Formula);
        Assert.NotNull(FindProperty(restored, target, "AreaNewPageBefore"));

        // Toggling only the local checkbox and reverting produces identical payload bytes.
        var toggled = doc.SetObjectFormat(new(target, [new("NewPageBefore", "true")]));
        var reverted = ReportDocument.Open(toggled).SetObjectFormat(new(target, [new("NewPageBefore", "false")]));
        Assert.Equal(Payload(original), Payload(reverted));

        // Inherited keys are strictly read-only and rejected on write.
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("AreaNewPageBefore", "false")])));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new("AreaNewPageAfter", "false")])));
    }

    [Fact]
    public void CodeBuiltMultiSectionGroupAreasApplyBeforeToFirstHeaderAndAfterToLastFooter()
    {
        var grouped = ReportDocument.Open(Read("BasicSyntax")).InsertGroup(new("", "customer.tier", "Ascending"));
        var withGh = WithAreaNewPage(grouped, "", sectionTag: 151, before: true, duplicateSectionCount: 3);
        var withBoth = WithAreaNewPage(withGh, "", sectionTag: 153, after: true, duplicateSectionCount: 3);
        var doc = ReportDocument.Open(withBoth);
        var pages = doc.InspectFormat(new("", Section: 0) { IncludeSections = true }).Sections!;

        Assert.Single(pages.Single(s => s.Name == "Group header 0 a").Properties, p => p.Key == "AreaNewPageBefore");
        Assert.DoesNotContain(pages.Single(s => s.Name == "Group header 0 b").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
        Assert.DoesNotContain(pages.Single(s => s.Name == "Group header 0 c").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");

        Assert.DoesNotContain(pages.Single(s => s.Name == "Group footer 0 a").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
        Assert.DoesNotContain(pages.Single(s => s.Name == "Group footer 0 b").Properties, p => p.Key is "AreaNewPageBefore" or "AreaNewPageAfter");
        Assert.Single(pages.Single(s => s.Name == "Group footer 0 c").Properties, p => p.Key == "AreaNewPageAfter");
    }
}
