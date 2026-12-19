using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class PromptDocumentTests
{
    private static NativePromptManager Open(string fixture = "none")
    {
        byte[] file = ParameterAuthoringTests.Load(fixture);
        byte[]? stream = ParameterAuthoringTests.HasPromptManager(file)
            ? NativeReportFixture.StreamBytes(file, "", "PromptManager") : null;
        var manager = NativePromptManager.Read(ParameterAuthoringTests.Payload(file), ParameterAuthoringTests.Records(file), stream, out string? error);
        Assert.Null(error);
        Assert.NotNull(manager);
        return manager;
    }

    private static ParameterDefinition Choice(string name) => new()
    {
        Name = name, Type = "String", PromptText = "Choose " + name,
        Values = [new("A", "First"), new("B", "Second")], DefaultValue = "A"
    };

    [Fact]
    public void EditingOnePromptRefreshesAllThreeLookupsWithoutMovingItsNeighbour()
    {
        var manager = Open();
        var first = Choice("City");
        manager.Add(first, "one", "cities");
        var original = manager.Find("one")!;
        Assert.Null(original.Problem);
        Assert.Equal("Choose City", original.Prompt["Desc"]);
        Assert.Null(manager.Find("two"));
        manager.Add(Choice("Country"), "two", "countries");
        Assert.Equal("Choose Country", manager.Find("two")!.Prompt["Desc"]);

        var next = first with { PromptText = "Town & district", Values = [new("C", "Third")], DefaultValue = "C", ShowOnPanel = "Editable" };
        manager.Update(original, first, next);
        var changed = manager.Find("one")!;
        Assert.Null(changed.Problem);
        Assert.Equal("Town & district", changed.Prompt["Desc"]);
        Assert.Equal("C", changed.DefaultValue("String"));
        Assert.Equal("Editable", changed.ShowOnPanel);
        Assert.Equal(("C", "Third"), Assert.Single(changed.Rows!));
        Assert.Equal("Choose Country", manager.Find("two")!.Prompt["Desc"]);

        manager.Remove("one", "cities");
        Assert.Null(manager.Find("one"));
        Assert.NotNull(manager.Write(out _));
        Assert.Equal("A", manager.Find("two")!.DefaultValue("String"));
        manager.Remove("two", "countries");
        Assert.Null(manager.Find("two"));
        Assert.Null(manager.Write(out var table));
        Assert.Equal(new byte[32], table);
    }

    [Fact]
    public void ReusingAnIdentifierAfterRemovalCannotReturnTheOldGroup()
    {
        var manager = Open();
        manager.Add(Choice("City"), "same", "old");
        Assert.Equal("old", manager.Find("same")!.GroupId);
        manager.Remove("same", "old");
        manager.Add(Choice("Country"), "same", "new");
        var current = manager.Find("same")!;
        Assert.Equal("new", current.GroupId);
        Assert.Equal("Choose Country", current.Prompt["Desc"]);
    }

    [Fact]
    public void MissingPromptIdCannotBeUsedToRemoveAnUnrelatedDefinition()
    {
        var file = ParameterAuthoringTests.Load("none");
        var records = ParameterAuthoringTests.Records(file);
        var table = records.Single(r => r.Tag == NativePromptManager.TableTag);
        string xml = NativePromptManager.RootStart + "<MetaObject><Object/></MetaObject></CRMetaObjects>";
        byte[] segment = ContentsCodec.EncodeSegment(System.Text.Encoding.UTF8.GetBytes(xml));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(table.Data.AsSpan(4), segment.Length);
        var manager = NativePromptManager.Read(ParameterAuthoringTests.Payload(file), records, segment, out var error);
        Assert.Null(error);
        Assert.NotNull(manager);
        Assert.Throws<InvalidDataException>(() => manager.Remove("\0", "unused"));
        Assert.Null(manager.Find("\0"));
        Assert.False(manager.Changed);
        Assert.Equal(segment, manager.Write(out _));
    }

    [Fact]
    public void DuplicateKeysRemainAmbiguousAfterTheFirstLookup()
    {
        var manager = Open();
        manager.Add(Choice("City"), "one", "cities");
        Assert.Null(manager.Find("one")!.Problem);
        manager.Add(Choice("City"), "one", "other");
        Assert.Contains("more than one", manager.Find("one")!.Problem);
        Assert.Throws<InvalidDataException>(() => manager.Remove("one", "cities"));
    }

    [Fact]
    public void RevertingAStoredPromptRestoresTheOriginalEncodedStream()
    {
        var file = ParameterAuthoringTests.Load("t_number");
        var record = ParameterAuthoringTests.Records(file).Single(r => r.Tag == NativeParameterRecord.Tag);
        var id = NativeParameterRecord.Read(record)!.Link;
        var definition = Assert.Single(ReportDocument.Open(file).Layout.ParameterDefinitions!).Definition;
        var manager = Open("t_number");

        var updated = definition with { PromptText = "Enter a number" };
        manager.Update(manager.Find(id)!, definition, updated);
        Assert.True(manager.Changed);
        Assert.Equal(updated.PromptText, manager.Find(id)!.Prompt["Desc"]);
        var changed = manager.Write(out _);
        var original = NativeReportFixture.StreamBytes(file, "", "PromptManager");
        Assert.NotEqual(original, changed);

        manager.Update(manager.Find(id)!, updated, definition);
        Assert.Equal(definition.PromptText, manager.Find(id)!.Prompt["Desc"]);
        Assert.False(manager.Changed);
        Assert.Equal(original, manager.Write(out var table));
        Assert.Equal(manager.Table.Data, table);
    }

    [Fact]
    public void AReadOnlyLookupKeepsTheStoredStreamAndDirectory()
    {
        byte[] file = ParameterAuthoringTests.Load("t_number");
        var manager = Open("t_number");
        Assert.Null(manager.Find("not-a-stored-id"));
        Assert.False(manager.Changed);
        var stream = manager.Write(out var table);
        Assert.NotNull(stream);
        Assert.Equal(NativeReportFixture.StreamBytes(file, "", "PromptManager"), stream);
        Assert.Equal(manager.Table.Data, table);
    }

    [Fact]
    public void SlotTwoBytesSurviveAddingAndRemovingPrompts()
    {
        var file = ParameterAuthoringTests.Load("none");
        var records = ParameterAuthoringTests.Records(file);
        var table = records.Single(r => r.Tag == NativePromptManager.TableTag);
        string slot2Xml = NativePromptManager.RootStart + "<MetaObject id=\"77\"><ID>reserved</ID></MetaObject></CRMetaObjects>";
        byte[] slot2 = ContentsCodec.EncodeSegment(System.Text.Encoding.UTF8.GetBytes(slot2Xml));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(table.Data.AsSpan(16), 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(table.Data.AsSpan(20), slot2.Length);

        var manager = NativePromptManager.Read(ParameterAuthoringTests.Payload(file), records, slot2, out var error);
        Assert.Null(error);
        Assert.NotNull(manager);

        manager.Add(Choice("City"), "one", "cities");
        byte[]? withAdded = manager.Write(out byte[] addedTable);
        Assert.NotNull(withAdded);
        int addedSlot2Offset = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(addedTable.AsSpan(16));
        int addedSlot2Length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(addedTable.AsSpan(20));
        Assert.Equal(slot2, withAdded.AsSpan(addedSlot2Offset, addedSlot2Length).ToArray());

        manager.Remove("one", "cities");
        byte[]? afterRemoved = manager.Write(out byte[] removedTable);
        Assert.NotNull(afterRemoved);
        int removedSlot2Offset = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(removedTable.AsSpan(16));
        int removedSlot2Length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(removedTable.AsSpan(20));
        Assert.Equal(slot2, afterRemoved.AsSpan(removedSlot2Offset, removedSlot2Length).ToArray());
    }

    [Fact]
    public void NoOpUpdatePreservesNonSequentialXmlIdsAndOriginalBytes()
    {
        var file = ParameterAuthoringTests.Load("t_number");
        var record = ParameterAuthoringTests.Records(file).Single(r => r.Tag == NativeParameterRecord.Tag);
        var id = NativeParameterRecord.Read(record)!.Link;
        var definition = Assert.Single(ReportDocument.Open(file).Layout.ParameterDefinitions!).Definition;
        var records = ParameterAuthoringTests.Records(file);
        var table = records.Single(r => r.Tag == NativePromptManager.TableTag);
        var originalStream = NativeReportFixture.StreamBytes(file, "", "PromptManager");

        // Re-encode slot 0 with a non-sequential XML id attribute so Renumber would alter it if called.
        int offset0 = table.ReadInt32BE(0), length0 = table.ReadInt32BE(4);
        int budget = ContentsCodec.MaxPayloadSize;
        string xml0 = System.Text.Encoding.UTF8.GetString(ContentsCodec.DecodeSegment(originalStream.AsSpan(offset0, length0), ref budget));
        string alteredXml0 = xml0.Replace("id=\"1\"", "id=\"99\"", StringComparison.Ordinal);
        Assert.NotEqual(xml0, alteredXml0);
        byte[] newSlot0 = ContentsCodec.EncodeSegment(System.Text.Encoding.UTF8.GetBytes(alteredXml0));

        using var rebuilt = new MemoryStream();
        var newTable = (byte[])table.Data.Clone();
        for (int slot = 0; slot < 4; slot++)
        {
            int off = table.ReadInt32BE(slot * 8), len = table.ReadInt32BE(slot * 8 + 4);
            byte[] seg = slot == 0 ? newSlot0 : len == 0 ? [] : originalStream.AsSpan(off, len).ToArray();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(newTable.AsSpan(slot * 8), seg.Length == 0 ? 0 : (int)rebuilt.Position);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(newTable.AsSpan(slot * 8 + 4), seg.Length);
            rebuilt.Write(seg);
        }
        newTable.CopyTo(table.Data, 0);
        byte[] seededStream = rebuilt.ToArray();

        var manager = NativePromptManager.Read(ParameterAuthoringTests.Payload(file), records, seededStream, out var error);
        Assert.Null(error);
        Assert.NotNull(manager);

        manager.Update(manager.Find(id)!, definition, definition);
        Assert.False(manager.Changed);
        Assert.Equal(seededStream, manager.Write(out byte[] outTable));
        Assert.Equal(newTable, outTable);
    }

    [Fact]
    public void MissingGroupInSecondarySlotRejectsRemoval()
    {
        var manager = Open();
        manager.Add(Choice("City"), "one", "cities");
        Assert.Throws<InvalidDataException>(() => manager.Remove("one", "missing-group"));
    }
}
