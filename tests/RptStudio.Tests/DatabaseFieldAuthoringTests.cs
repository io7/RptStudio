using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class DatabaseFieldAuthoringTests
{
    private static byte[] Catalog() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
    private static NewControl Insert(string source, string name = "NewField") =>
        new("", 0, "Field", name, new(60, 100, 1200, 220)) { Binding = source };

    [Theory]
    [InlineData("product.name", 0)]
    [InlineData("supplier.name", 12)]
    public void JoinedTablesWithSameColumnKeepTheirOwnPoolSlots(string source, int slot)
    {
        byte[] original = Catalog();
        var document = ReportDocument.Open(original);
        var saved = document.InsertControl(Insert(source));
        var before = Records(original);
        var after = Records(saved);
        Assert.Equal(Definitions(before).Select(Convert.ToHexString), Definitions(after).Select(Convert.ToHexString));
        AssertField(after, "NewField", source, slot);
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(document.Layout.DatabaseFields, reopened.Layout.DatabaseFields);
        var band = reopened.Layout.Sections[0];
        var field = Assert.Single(band.Objects, o => o.Name == "NewField");
        Assert.Equal(source, field.Binding);
        Assert.Equal("Arial", field.Font!.Family);
        var preview = reopened.PreviewRow("", """{"product.name":"Coffee beans","supplier.name":"The Roastery"}""");
        int index = band.Objects.ToList().IndexOf(field);
        Assert.Equal(slot == 0 ? "Coffee beans" : "The Roastery", preview.Sections[0].Objects[index].Text);
        var edits = new DesignChanges { Bounds = { [field.Id] = field.Bounds with { Left = 310 } } };
        var moved = Assert.Single(ReportDocument.Open(reopened.SaveDesign(edits)).Layout.Sections[0].Objects, o => o.Name == "NewField");
        Assert.Equal((source, 310), (moved.Binding, moved.Bounds.Left));
    }

    [Theory]
    [InlineData("product.category_id", "category_id", 51, 4, 4, 4)]
    [InlineData("product.hs_code", "hs_code", 61, 11, 25, 50)]
    [InlineData("product.volume_m3", "volume_m3", 60, 6, 8, 8)]
    public void FirstPlacementAddsOneNativeDeclarationAndSecondPlacementReusesIt(
        string source, string column, int columnId, byte type, int width, int bytes)
    {
        byte[] original = Catalog();
        var report = ReportDocument.Open(original);
        Assert.Contains(source, report.Layout.DatabaseFields);
        Assert.DoesNotContain(report.Layout.Sections.SelectMany(s => s.Objects), o => o.Binding == source);
        var saved = report.InsertControl(Insert(source));
        var second = ReportDocument.Open(saved).InsertControl(Insert(source, "Second"));
        var before = Records(original);
        var after = Records(second);
        var oldPool = Definitions(before);
        var pool = Definitions(after);
        Assert.Equal(oldPool.Length + 1, pool.Length);
        Assert.Equal(oldPool.Select(Convert.ToHexString), pool.Take(oldPool.Length).Select(Convert.ToHexString));
        Assert.Equal(pool.Length, after.Single(r => r.Tag == 111).ParseChildren()[0].ReadInt16BE(2));
        var outer = after.Last(r => r.Tag == 115);
        var middle = outer.ParseChildren()[0];
        var descriptor = middle.ParseChildren()[0];
        Assert.Equal(columnId, outer.ReadInt32BE(8 + middle.Data.Length));
        Assert.Equal(column, descriptor.ReadMutf8String(0, out int prefix));
        Assert.Equal(type, descriptor.Data[prefix]);
        Assert.Equal(width, descriptor.ReadInt16BE(prefix + 1));
        Assert.Equal(bytes, descriptor.ReadInt32BE(descriptor.Data.Length - 4));
        AssertField(after, "NewField", source, oldPool.Length);
        AssertField(after, "Second", source, oldPool.Length);
        Assert.Equal(ReadStream(original, "", "QESession"), ReadStream(second, "", "QESession"));
        Assert.Equal(original, report.SaveDesign(new()));
    }

    [Fact]
    public void EmbeddedReportWithoutQuerySessionUsesOnlyItsOwnPlacedReferences()
    {
        byte[] original = ControlTests.Fixture();
        var report = ReportDocument.Open(original);
        var child = Assert.Single(report.Layout.Subreports);
        string source = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "CustomerCity1").Binding!;
        Assert.Contains(source, child.Layout.DatabaseFields);
        var request = Insert(source) with { Scope = child.Id };
        var edited = report.InsertControl(request);
        Assert.Equal(ReadStream(original, "", "Contents"), ReadStream(edited, "", "Contents"));
        var added = Assert.Single(Assert.Single(ReportDocument.Open(edited).Layout.Subreports).Layout.Sections[0].Objects, o => o.Name == "NewField");
        Assert.Equal(("Field", source), (added.Kind, added.Binding));
        Assert.Throws<ArgumentException>(() => report.InsertControl(request with { Binding = "product.name" }));
    }

    [Fact]
    public void UnreadableSavedSchemaStillAllowsVerifiedPlacementsAndUnrelatedEdits()
    {
        using var copy = new MemoryStream();
        copy.Write(Catalog());
        copy.Position = 0;
        using (var root = RootStorage.Open(copy, StorageModeFlags.LeaveOpen))
        using (var query = root.OpenStream("QESession")) { query.SetLength(80); query.Position = 0; query.Write("QENG"u8); }
        var report = ReportDocument.Open(copy.ToArray());
        Assert.Contains("supplier.name", report.Layout.DatabaseFields);
        Assert.DoesNotContain("product.hs_code", report.Layout.DatabaseFields);
        var saved = report.InsertControl(Insert("supplier.name"));
        AssertField(Records(saved), "NewField", "supplier.name", 12);
        Assert.NotEmpty(report.InsertControl(new("", 0, "Text", "Caption", new(0, 0, 200, 100))));
    }

    [Fact]
    public void RejectsMissingAmbiguousNonScalarAndNonDatabaseSources()
    {
        var report = ReportDocument.Open(Catalog());
        Assert.DoesNotContain("product.image", report.Layout.DatabaseFields);
        foreach (string? invalid in new[] { null, "", "name", "product.image", "product.missing", "@MyFormula", "?Parameter" })
            Assert.Throws<ArgumentException>(() => report.InsertControl(Insert("product.name") with { Binding = invalid }));
        Assert.Throws<ArgumentException>(() => report.InsertControl(Insert("product.name") with { Kind = "Text" }));
        Assert.Throws<ArgumentException>(() => report.InsertControl(Insert("product.name") with { Text = "caption" }));
    }

    [Fact]
    public void ReadsCountedDescriptionsAndSkipsOpaqueLogonProperties()
    {
        byte[] Int(int n) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, n); return b; }
        byte[] Str(string text) { byte[] b = Encoding.UTF8.GetBytes(text); return [..Int(b.Length + 1), ..b, 0]; }
        byte[] Frame(byte tag, byte[] data) => [0xf8, tag, 9, 2, ..Int(data.Length), ..data.Select(b => (byte)(b ^ tag))];
        var column = Frame(4, [..Int(17), ..Str("Précis"), ..Str("A variable length field description"), ..Int(11), ..Int(82)]);
        var table = Frame(3, [..Int(8), ..Str("Items"), ..Str("A table description"), ..Str("schema.Items"),
            ..Int(1), ..Str("schema"), ..Int(0), ..Str("Stock"), ..Int(0), ..Int(1), ..column]);
        var source = Frame(2, [..Int(7), ..Str("driver"), ..Str("type"), ..Str("test"), ..Int(1),
            ..Frame(9, table), ..Int(0), ..Int(1), ..table]);
        byte[] graph = Frame(1, [..Int(1), ..Int(1), ..source]);
        Assert.Throws<InvalidDataException>(() => SavedDatabaseSchema.Parse(graph[..^1]));
        Assert.Equal(new SchemaColumn(17, "Stock", "Précis", 11, 82), Assert.Single(SavedDatabaseSchema.Parse(graph)));
    }

    [Fact]
    public void DuplicateSchemaIdsOrCaseInsensitiveSourcesAreUnavailable()
    {
        byte[] payload = ContentsCodec.Decode(ReadStream(Catalog(), "", "Contents"));
        var records = TslvReader.ReadAll(payload);
        var controls = ControlRecord.Read(payload, records, "");
        var name = new SchemaColumn(55, "product", "name", 11, 322);
        var sameName = name with { Table = "PRODUCT", Id = 1000 };
        var sameId = name with { Table = "unrelated" };
        foreach (var duplicate in new[] { sameName, sameId })
        {
            var catalog = NativeDatabaseFields.Read(payload, records, controls, [name, duplicate]);
            Assert.DoesNotContain("product.name", catalog.Sources);
            Assert.Throws<ArgumentException>(() => catalog.Resolve("product.name"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaleSchemaCannotRetargetOrRedeclareAPlacedSource(bool changedId)
    {
        byte[] payload = ContentsCodec.Decode(ReadStream(Catalog(), "", "Contents"));
        var records = TslvReader.ReadAll(payload);
        var controls = ControlRecord.Read(payload, records, "");
        var product = new SchemaColumn(55, "product", "name", 11, 322);
        var supplier = product with { Table = "supplier", Id = changedId ? 9999 : 55 };
        List<SchemaColumn> schema = changedId ? [product, supplier] : [supplier];
        var fields = NativeDatabaseFields.Read(payload, records, controls, schema);
        Assert.DoesNotContain("supplier.name", fields.Sources);
        Assert.Throws<ArgumentException>(() => fields.Resolve("supplier.name"));
        if (changedId) Assert.Equal(0, fields.Resolve("product.name").Slot);
    }

    [Theory]
    [InlineData(".name", "name")]
    [InlineData("product.", "")]
    public void PlacedFallbackNeedsBothATableAndAColumn(string source, string column)
    {
        byte[] original = ContentsCodec.Decode(ReadStream(Catalog(), "", "Contents"));
        var records = TslvReader.ReadAll(original);
        using var file = new MemoryStream();
        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            if (r.Tag == 159 && r.ReadMutf8String(8 + r.ParseChildren()[0].Data.Length, out _) == "product.name")
            {
                var raw = NativeControlWriter.Write(Insert(source), new(source, 0));
                file.Write(raw, 0, 8 + BinaryPrimitives.ReadInt32BigEndian(raw.AsSpan(4)));
            }
            else if (r.Tag == 115 && r.ReadInt32BE(8 + r.ParseChildren()[0].Data.Length) == 55)
            {
                var storage = new NativeDatabaseFields.StorageType(11, 161, 322);
                file.Write(NativeControlWriter.DatabaseDeclaration(new(new(55, "product", column, 11, 322), storage, 6)));
            }
            else
            {
                int end = i + 1 < records.Count ? records[i + 1].StreamOffset : original.Length;
                file.Write(original, r.StreamOffset, end - r.StreamOffset);
            }
        }
        var payload = file.ToArray();
        var chunks = TslvReader.ReadAll(payload);
        var fields = NativeDatabaseFields.Read(payload, chunks, ControlRecord.Read(payload, chunks, ""), []);
        Assert.DoesNotContain(source, fields.Sources);
        Assert.Contains("supplier.name", fields.Sources);
    }

    private static byte[][] Definitions(List<TslvRecord> records) => records.Where(r => r.Tag == 115).Select(r => r.Data).ToArray();
    private static List<TslvRecord> Records(byte[] file) => TslvReader.ReadAll(ContentsCodec.Decode(ReadStream(file, "", "Contents")));

    private static void AssertField(List<TslvRecord> records, string name, string source, int slot)
    {
        var field = Assert.Single(records.Where(r => r.Tag == 159), r => r.ParseChildren()[0].ReadMutf8String(16, out _) == name);
        int offset = 8 + field.ParseChildren()[0].Data.Length;
        Assert.Equal(source, field.ReadMutf8String(offset, out int length));
        byte[] tail = field.Data[(offset + length)..];
        Assert.Equal(12, tail.Length);
        Assert.Equal(0, tail[0]);
        Assert.Equal(0, tail[11]);
        Assert.Equal(slot, BinaryPrimitives.ReadUInt16BigEndian(tail.AsSpan(1)));
        Assert.Equal(slot, BinaryPrimitives.ReadUInt16BigEndian(tail.AsSpan(9)));
    }

    private static byte[] ReadStream(byte[] file, string storage, string name)
    {
        using var root = RootStorage.Open(new MemoryStream(file));
        using var stream = (storage.Length == 0 ? (Storage)root : root.OpenStorage(storage)).OpenStream(name);
        byte[] data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        return data;
    }
}
