using System.Buffers.Binary;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class QuerySessionTests
{
    private static readonly string DirectoryName = Path.Combine(AppContext.BaseDirectory, "legacy85");

    [Fact]
    public void EveryCorpusReportBuildsValidQuerySessionAndConnector351()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(DirectoryName, "manifest.json")));
        int checkedReports = 0;
        foreach (var entry in manifest.RootElement.GetProperty("reports").EnumerateArray())
        {
            string id = entry.GetProperty("id").GetString()!;
            byte[] bytes = File.ReadAllBytes(Path.Combine(DirectoryName, id + ".rpt"));
            using var stream = new MemoryStream(bytes, writable: false);
            using var root = RootStorage.Open(stream);
            var encoding = LegacyArchive.ArchiveEncoding(root);
            var db = Assert.IsType<LegacyDatabase>(LegacyLayoutReader.Database(root, encoding));

            var qe = QuerySessionWriter.Build(db);
            Assert.Equal(db.Tables.Length, qe.TableIds.Count);
            Assert.Equal(db.Links.Sum(l => l.Keys.Length), qe.LinkIds.Count);
            Assert.Equal(db.Tables.Sum(t => t.Columns.Length), qe.Fields.Count);

            // Round-trip through SavedDatabaseSchema.Read via the converted report.
            var converted = LegacyConverter.Convert(bytes, LegacyConvertMode.Display);
            using var outStream = new MemoryStream(converted.Bytes, writable: false);
            using var outRoot = RootStorage.Open(outStream);
            using var qeStream = outRoot.OpenStream("QESession");
            var qeBytes = new byte[qeStream.Length];
            qeStream.ReadExactly(qeBytes);

            int budget = ContentsCodec.MaxPayloadSize;
            byte[] decodedQe = ContentsCodec.DecodeQuerySession(qeBytes, ref budget);
            Assert.Equal(qe.Payload, decodedQe);

            int schemaBudget = ContentsCodec.MaxPayloadSize;
            var schema = SavedDatabaseSchema.Read(outRoot, converted.Bytes.Length, ref schemaBudget);
            Assert.Equal(db.Tables.Length, schema.Select(c => c.Table).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(db.Tables.Sum(t => t.Columns.Length), schema.Count);

            // Verify tag 351 matches allocator table and link IDs.
            using var contentsStream = outRoot.OpenStream("Contents");
            var contentsBytes = new byte[contentsStream.Length];
            contentsStream.ReadExactly(contentsBytes);
            byte[] payload = ContentsCodec.Decode(contentsBytes);
            var records = TslvReader.ReadAll(payload);
            var tag351 = Assert.Single(records, r => r.Tag == 351);

            int pos = 0;
            int tCount = BinaryPrimitives.ReadUInt16BigEndian(tag351.Data.AsSpan(pos));
            pos += 2;
            Assert.Equal(qe.TableIds.Count, tCount);
            for (int i = 0; i < tCount; i++)
            {
                Assert.Equal(qe.TableIds[i], BinaryPrimitives.ReadInt32BigEndian(tag351.Data.AsSpan(pos)));
                pos += 4;
            }
            int lCount = BinaryPrimitives.ReadUInt16BigEndian(tag351.Data.AsSpan(pos));
            pos += 2;
            Assert.Equal(qe.LinkIds.Count, lCount);
            for (int i = 0; i < lCount; i++)
            {
                Assert.Equal(qe.LinkIds[i], BinaryPrimitives.ReadInt32BigEndian(tag351.Data.AsSpan(pos)));
                pos += 4;
            }
            Assert.Equal(47, tag351.Data.Length - pos);

            // Every tag-115 field ID must resolve once in SavedDatabaseSchema.
            var colById = schema.ToLookup(c => c.Id);
            foreach (var r115 in records.Where(r => r.Tag == 115))
            {
                Assert.True(NativeDatabaseFields.Nested(r115.Data, 114, out var middle));
                int fieldId = BinaryPrimitives.ReadInt32BigEndian(r115.Data.AsSpan(8 + middle.Length));
                Assert.Single(colById[fieldId]);
            }

            checkedReports++;
        }
        Assert.Equal(23, checkedReports);
    }

    [Fact]
    public void RejectsUnsupportedDatabaseDriver()
    {
        var source = new LegacySource("pdsbtrv.dll", "Btrieve", "srv", "db", "usr");
        var col = new LegacyColumn("ID", 4, 4, 0, 4, 0);
        var table = new LegacyTable("T", "T", "T", source, 4, [col], [0]);
        var db = new LegacyDatabase([table], [], []);
        Assert.Throws<InvalidDataException>(() => QuerySessionWriter.Build(db));
    }
}
