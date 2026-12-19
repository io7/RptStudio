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
}
