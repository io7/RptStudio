using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ParameterAuthoringTests
{
    // SP40 leaves the texts alone on Delete (review-138-ee95b91/native-format/p4/build_result.json, comment_sapdel).
    [Theory]
    [InlineData("Delete")]
    [InlineData("Rename")]
    public void CommentAndLiteralMentionsAreNotUses(string action)
    {
        byte[] file = Create("Pier");
        file = ReportDocument.Open(file).SetScript(new("", "Note", "Crystal", "String",
            "// 𝄞 was {?Pier}\r\n\"old \"\"{?Pier}\"\"\" & 'literal {?Pier}'"));
        file = ReportDocument.Open(file).SetScript(new("", "Memo", "Basic", "String",
            "' was {?Pier}\r\nFormula = \"{?Pier}\""));
        var shown = Only(file);
        Assert.Empty(shown.Uses);
        Assert.True(shown.CanRename && shown.CanDelete);
        var changed = Apply(file, new("", action, "Pier", NewName: action == "Rename" ? "Dock" : null));
        Assert.Equal(Records(file).Where(r => r.Tag == 119).Select(r => r.Data),
            Records(changed).Where(r => r.Tag == 119).Select(r => r.Data));
        if (action == "Rename") Assert.Equal("Dock", Only(changed).Definition.Name);
        else
        {
            Assert.Empty(Parameters(changed));
            Assert.Empty(ReportDocument.Open(changed).Layout.ParameterDefinitions!);
        }
    }

    [Fact]
    public void OnlyKnownFormulaTextIsExemptFromTheReferenceGuard()
    {
        byte[] file = Create("Pier");
        file = ReportDocument.Open(file).SetScript(new("", "Note", "Crystal", "String", "\"{?Pier}\""));
        file = Apply(file, new("", "Create", Definition: new() { Name = "Bay", Type = "String", PromptText = "{?Pier}" }));
        Assert.Contains("Another report object", Assert.Throws<ArgumentException>(() => Apply(file, new("", "Delete", "Pier"))).Message);
        Assert.Throws<ArgumentException>(() => Apply(file, new("", "Rename", "Pier", NewName: "Dock")));
    }

    [Fact]
    public void DanglingFormulaParameterAppearsReadOnly()
    {
        byte[] file = ReportDocument.Open(Create("Lagoon")).SetScript(new("", "Map", "Crystal", "String", "{?Lagoon} & \"!\""));
        file = NativeReportFixture.ReplaceContents(file, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var pool = NativeFieldPool.Locate(payload, TslvReader.ReadAll(payload))!;
            return ContentsCodec.Encode(pool.Remove(NativeFieldPool.Parameter, 0), envelope);
        });
        var shown = Only(file);
        Assert.Equal("Lagoon", shown.Definition.Name);
        Assert.False(shown.CanEdit || shown.CanDelete || shown.CanRename);
        Assert.Contains("no definition", shown.ReadOnlyReason);
        Assert.Equal("Formula @Map", Assert.Single(shown.Uses));
    }

    private static byte[] WithFieldCondition()
    {
        var doc = ReportDocument.Open(Place(Create("Port", "Weather"), "Port"));
        var field = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects));
        return doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("Suppress", Formula: "{?Weather} = \"Fog\"")]));
    }

    [Fact]
    public void LinkUseNamesThePlacementAndExplainsBothCommands()
    {
        byte[] file = ReportDocument.Open(Create("Current")).InsertControl(new("", 0, "Subreport", "Chart", new(0, 0, 4000, 400))
            { CreateSubreport = true, ReportName = "Chart detail" });
        file = Apply(file, new("/1", "Create", Definition: new() { Name = "Speed", Type = "String" }));
        var doc = ReportDocument.Open(file);
        var child = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects));
        file = doc.SetSubreportLink(new(child.Id, "Speed", "?Current", "Add"));
        var shown = Only(file);
        Assert.Equal("Subreport link to Chart", Assert.Single(shown.Uses));
        Assert.False(shown.CanRename || shown.CanDelete);
        Assert.Contains("Rename and Delete", shown.Restriction);
        Assert.Contains("Chart", Assert.Throws<ArgumentException>(() => Apply(file, new("", "Rename", "Current", NewName: "Flow"))).Message);
    }

    [Fact]
    public void ConditionUseNamesTheFieldOnce()
    {
        var doc = ReportDocument.Open(WithFieldCondition());
        var condition = doc.Layout.ParameterDefinitions!.Single(p => p.Definition.Name == "Weather");
        Assert.Equal("Suppress formula of Caption", Assert.Single(condition.Uses));
        Assert.False(condition.CanRename);
        Assert.False(condition.CanDelete);
        Assert.Contains("Rename", condition.Restriction);
        Assert.Contains("Caption", Assert.Throws<ArgumentException>(() => doc.SetParameter(new("", "Delete", "Weather"))).Message);
    }

    // SP40 removes the placed field's condition and counts it out of tag 111 (native-format/p4/records_run2.txt).
    [Fact]
    public void DeleteDropsOnlyTheRemovedFieldsCondition()
    {
        byte[] file = WithFieldCondition();
        file = ReportDocument.Open(file).SetScript(new("", "Later", "Crystal", "String", "\"Unrelated\""));
        file = ReportDocument.Open(file).InsertControl(new("", 0, "Field", "Survivor", new(3000, 0, 2000, 240))
            { BindingKind = "Formula", Binding = "@Later" });
        static int PoolSize(byte[] bytes) => Records(bytes).SkipWhile(r => r.Tag != 111).TakeWhile(r => r.Tag != 112).Count(r => r.Tag == 119);
        int before = PoolSize(file);
        byte[] deleted = Apply(file, new("", "Delete", "Port"));
        Assert.Equal(before - 1, PoolSize(deleted));
        Assert.Equal(before - 1, Records(deleted).Single(r => r.Tag == 111).ReadInt16BE(12) ^ 0x6e6e);
        Assert.Empty(Only(deleted).Uses);
        var layout = ReportDocument.Open(deleted).Layout;
        var later = layout.Scripts.Single(s => s.Name == "Later");
        Assert.Equal(later.Ordinal, Assert.Single(layout.Sections.SelectMany(s => s.Objects)).FormulaOrdinal);
    }

    [Fact]
    public void PrintingSkipsAuthoringButKeepsPrompts()
    {
        byte[] file = ReportDocument.Open(Create("Wave")).InsertControl(new("", 0, "Subreport", "Child", new(0, 0, 4000, 400))
            { Report = Create("Wind"), ReportName = "Forecast.rpt" });
        var edit = ReportDocument.Open(file).Layout;
        var print = ReportDocument.OpenForPrint(file);
        Check(edit, print);
        Check(Assert.Single(edit.Subreports).Layout, Assert.Single(print.Subreports).Layout);

        static void Check(ReportLayout edit, ReportLayout print)
        {
            Assert.Single(edit.ParameterDefinitions!);
            Assert.Null(print.ParameterDefinitions);
            Assert.False(print.CanCreateParameter);
            Assert.Equal(Assert.Single(edit.Parameters), Assert.Single(print.Parameters));
        }
    }

    [Fact]
    public void PairedSurrogatesUseUtf8AndCountTwoUnits()
    {
        // review-138-ee95b91/sap-parity/out/s7_unicode.md, U_Astral
        var d = new ParameterDefinition { Type = "String", Name = "Tune", Values = [new("𝄞x", "clef")] };
        byte[] file = Apply(ReportDocument.CreateBlank(), new("", "Create", Definition: d));
        byte[] expected = [0, 0, 0, 4, 0, 0, 0, 6, 0xf0, 0x9d, 0x84, 0x9e, 0x78, 0];
        Assert.True(Assert.Single(Parameters(file)).AsSpan().IndexOf(expected) >= 0);
        Assert.Equal(d.Values, Only(file).Definition.Values);
        foreach (string invalid in new[] { "\ud834x", "x\udd1e" })
            Assert.Throws<ArgumentException>(() => Apply(file, new("", "Edit", "Tune", d with { PromptText = invalid })));
    }

    // Slot 0 in sap-parity/out/s6_bytes.md, M_Time and M_DT.
    [Theory]
    [InlineData("Time", "00:00:00", "11/30/1999")]
    [InlineData("DateTime", "2024-01-15T00:00:00", "1/15/2024")]
    public void MidnightDefaultStoresDateOnly(string type, string value, string date)
    {
        var d = new ParameterDefinition { Name = "Departure", Type = type, DefaultValue = value };
        byte[] file = Apply(ReportDocument.CreateBlank(), new("", "Create", Definition: d));
        Assert.Contains($"<Value>{date}</Value>", Slots(file)[0]);
        Assert.Equal(value, Only(file).Definition.DefaultValue);
    }

    // verify-tests-F6-refute/decode-key-files.log (usage_base) and scan-limits-and-desconly.log (p1_sapsaved).
    [Theory]
    [InlineData("Time", "FFFFFFFFFFFFFFFF0000000000000000FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF")]
    [InlineData("DateTime", "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF0024D9AA000000000024D9AA00000000")]
    public void UnlimitedBoundsAndDescriptionOnlyMatchStoredFields(string type, string bounds)
    {
        var d = new ParameterDefinition { Name = "Sailing", Type = type, DescriptionOnly = true };
        byte[] file = Apply(ReportDocument.CreateBlank(), new("", "Create", Definition: d));
        byte[] data = Assert.Single(Parameters(file));
        // No list values or mask. The bounds precede a kind byte, eight flags, the name and the option words.
        int name = data.AsSpan().LastIndexOf("Sailing"u8);
        Assert.Equal(bounds, Convert.ToHexString(data.AsSpan(name - 4 - 17 - 32, 32)));
        Assert.Equal("0000000001000000", Convert.ToHexString(data.AsSpan(name + d.Name.Length + 1, 8)));
        Assert.True(Only(file).Definition.DescriptionOnly);
    }

    [Fact]
    public void UnknownTrailingBytesMakeAParameterReadOnly()
    {
        byte[] file = NativeReportFixture.ReplaceContents(Create("Beacon"), "", envelope =>
        {
            byte[] payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var parameter = records.Single(r => r.Tag == 122);
            var extra = NativeFieldPool.Frame(122, parameter.Schema, [.. parameter.Data, 42]);
            return ContentsCodec.Encode(NativeFieldPool.Locate(payload, records)!.Replace(parameter, extra), envelope);
        });
        Assert.False(Only(file).CanEdit);
    }

    [Fact]
    public void EditWarnsAboutHiddenDefaultsAndKeepsThemOnPromptChange()
    {
        var d = new ParameterDefinition { Name = "Islands", Type = "String", AllowMultipleValues = true, DefaultValue = "East" };
        byte[] file = Apply(ReportDocument.CreateBlank(), new("", "Create", Definition: d));
        // Add a second discrete default, which the single-value dialog cannot represent.
        var slots = Slots(file);
        var xml = slots[0]!;
        int start = xml.IndexOf("<Value xsi:type=\"DiscreteValue\"", StringComparison.Ordinal);
        int end = xml.IndexOf("</DefaultValues>", StringComparison.Ordinal);
        slots[0] = XmlSpans.Renumber(xml.Insert(end, xml[start..end].Replace("East", "West")));
        var table = Records(file).Single(r => r.Tag == 365);
        using var stream = new MemoryStream();
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i] is not string text) continue;
            byte[] segment = ContentsCodec.EncodeSegment(Encoding.UTF8.GetBytes(text));
            BinaryPrimitives.WriteInt32BigEndian(table.Data.AsSpan(i * 8), (int)stream.Length);
            BinaryPrimitives.WriteInt32BigEndian(table.Data.AsSpan(i * 8 + 4), segment.Length);
            stream.Write(segment);
        }
        file = NativeReportFixture.ReplaceContents(file, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            NativeFieldPool.Frame(365, table.Schema, table.Data).CopyTo(payload, table.StreamOffset);
            return ContentsCodec.Encode(payload, envelope);
        });
        using var copy = new MemoryStream();
        copy.Write(file);
        copy.Position = 0;
        using (var root = RootStorage.Open(copy, StorageModeFlags.LeaveOpen))
        using (var prompts = root.OpenStream("PromptManager"))
        {
            prompts.SetLength(stream.Length);
            prompts.Write(stream.ToArray());
        }
        file = copy.ToArray();
        var shown = Only(file);
        Assert.Contains("East, West", shown.StoredDefaultsNotice);
        Assert.Null(shown.Definition.DefaultValue);
        var edited = Apply(file, new("", "Edit", d.Name, shown.Definition with { PromptText = "Pick islands" }));
        Assert.Equal(slots[0], Slots(edited)[0]);
    }
}
