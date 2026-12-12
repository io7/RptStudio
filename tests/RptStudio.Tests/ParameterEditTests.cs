using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ParameterAuthoringTests
{
    private static byte[] Create(params string[] names) => names.Aggregate(ReportDocument.CreateBlank(), (file, name) =>
        Apply(file, new("", "Create", Definition: new() { Name = name, Type = "String" })));

    private static byte[] Place(byte[] file, string name) => ReportDocument.Open(file).InsertControl(
        new("", 0, "Field", "Caption", new(0, 0, 2000, 240)) { BindingKind = "Parameter", Binding = "?" + name });

    [Fact]
    public void DeleteRenumbersStoredReferences()
    {
        byte[] file = Create("Spare", "Zone", "Port", "Route");
        var doc = ReportDocument.Open(file);
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        file = doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "{?Zone} <> \"\"") { Ordinal = selection.Ordinal });
        file = ReportDocument.Open(file).SetScript(new("", "Title", "Crystal", "String", "{?Route} & \"!\""));
        file = Place(file, "Port");

        // Check the actual reference bytes in each wrapper. The formula header (118) has its own XOR mask.
        static void Check(byte[] report, string name, int slot, bool placement = false)
        {
            byte[] entry = [.. NativeParameterRecord.String("?" + name), 5, 0, (byte)slot];
            if (placement) entry = [.. entry, .. new byte[6], 0, (byte)slot];
            else for (int i = 0; i < entry.Length; i++) entry[i] ^= 118;
            Assert.Single(Records(report), r => r.Tag == (placement ? 159 : 119) && r.Data.AsSpan().IndexOf(entry) >= 0);
        }
        Check(file, "Zone", 1);
        Check(file, "Port", 2, placement: true);
        Check(file, "Route", 3);
        byte[] deleted = Apply(file, new("", "Delete", "Spare"));
        Assert.Equal(3, Census(deleted));
        Assert.Equal(Parameters(file).Skip(1), Parameters(deleted));
        Check(deleted, "Zone", 0);
        Check(deleted, "Port", 1, placement: true);
        Check(deleted, "Route", 2);
    }

    [Fact]
    public void EditUpdatesAllThreePromptSlots()
    {
        var before = new ParameterDefinition { Name = "Tide", Type = "String", Values = [new("Low")], DefaultValue = "Low" };
        var after = new ParameterDefinition
        {
            Name = "Tide", Type = "Number", Values = [new("3", "Rising"), new("8", "High")], DefaultValue = "8",
            ShowOnPanel = "ReadOnly", MinValue = "1", MaxValue = "9"
        };
        byte[] file = Apply(ReportDocument.CreateBlank(), new("", "Create", Definition: before));
        byte[] edited = Apply(file, new("", "Edit", before.Name, after));
        var slots = Slots(edited);
        Assert.Contains("<ValueType>Number</ValueType>", slots[0]);
        Assert.Contains("<Name>Int_ShowOnViewerPanel</Name><Value VariantType=\"Integer\">2</Value>", slots[0]);
        Assert.Contains("<Value>8</Value>", slots[0]);
        Assert.Contains("<Name>Value</Name><ValueType>Number</ValueType>", slots[1]);
        Assert.Contains("<Value>3</Value><Value>Rising</Value>", slots[1]);
        Assert.Contains("<Value>8</Value><Value>High</Value>", slots[1]);
        foreach (int slot in new[] { 1, 3 })
        {
            Assert.Contains("<ValueType>Number</ValueType>", slots[slot]);
            Assert.Contains("<HasRangeLimit>true</HasRangeLimit><Min>1</Min><Max>9</Max>", slots[slot]);
        }
        var reopened = Only(edited);
        Assert.True(reopened.CanEdit, reopened.ReadOnlyReason);
        Assert.Equal(after, reopened.Definition, DefinitionComparer.Instance);
    }

    [Theory]
    [InlineData(false, "cannot change the type")]
    [InlineData(true, "Delete the placed parameter fields")]
    public void EditRefusesTypeChangeWhenUsed(bool placed, string reason)
    {
        byte[] file = Create("Berth");
        file = placed ? Place(file, "Berth") :
            ReportDocument.Open(file).SetScript(new("", "Label", "Crystal", "String", "{?Berth} & \"!\""));
        var changed = Only(file).Definition with { Type = "Number" };
        Assert.Contains(reason, Assert.Throws<ArgumentException>(() => Apply(file, new("", "Edit", "Berth", changed))).Message);
    }

    [Fact]
    public void PromptOnlyEditPreservesInactiveLimitBytes()
    {
        var definition = new ParameterDefinition { Name = "Harbor", Type = "String", PromptText = "Pick harbor" };
        byte[] file = Apply(ReportDocument.CreateBlank(), new("", "Create", Definition: definition));
        var record = Records(file).Single(r => r.Tag == 122);
        int prompt = record.Data.AsSpan().IndexOf("Pick harbor"u8);
        Assert.True(prompt > 0);
        // After the prompt come the fixed bytes, empty source, type, empty list and "no limits" flag.
        int maximum = prompt + "Pick harbor".Length + 1 + 2 + 8 + 1 + 2 + 2;
        BinaryPrimitives.WriteDoubleBigEndian(record.Data.AsSpan(maximum), 317);
        file = NativeReportFixture.ReplaceContents(file, "", envelope =>
        {
            byte[] payload = ContentsCodec.Decode(envelope);
            NativeFieldPool.Frame(122, record.Schema, record.Data).CopyTo(payload, record.StreamOffset);
            return ContentsCodec.Encode(payload, envelope);
        });
        Assert.True(Only(file).CanEdit);
        byte[] edited = Apply(file, new("", "Edit", "Harbor", definition with { PromptText = "Name harbor" }));
        Encoding.UTF8.GetBytes("Name harbor").CopyTo(record.Data, prompt);
        Assert.Equal(record.Data, Assert.Single(Parameters(edited)));
    }
}
