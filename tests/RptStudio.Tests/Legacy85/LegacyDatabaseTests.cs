using System.Buffers.Binary;
using System.Text;
using RptStudio.Core.Legacy85;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class LegacyDatabaseTests
{
    private static byte[] Input() => new LegacyArchiveWriter(grouped: true, secondSource: true).Database();
    private static LegacyDatabase Read(byte[] data) => LegacyDatabaseReader.Read(data, Encoding.ASCII);

    [Fact]
    public void SourcesRemainDistinctEvenWhenTheDatabaseAndUserAreTheSame()
    {
        var db = Read(Input());
        Assert.Equal(2, db.SourceCount);
        Assert.Equal(2, db.Tables.Length);
        Assert.Equal("Store", db.Tables[0].Source.Server);
        Assert.Equal("Directory", db.Tables[1].Source.Server);
        Assert.All(db.Tables, table =>
        {
            Assert.Equal("Sample", table.Source.Database);
            Assert.Equal("Reader", table.Source.User);
            Assert.Equal("Customer", table.Columns[0].Name);
            Assert.Equal(new[] {0, 1}, table.FieldIndexes);
        });
        var link = Assert.Single(db.Links);
        Assert.Equal("Orders", link.From);
        Assert.Equal("Customers", link.To);
        Assert.Equal(new LegacyKey("Customer", "Customer", false), Assert.Single(link.Keys));
        Assert.True(link.AcrossSources);
        Assert.True(link.AppearsLeftOuter);
    }

    [Fact]
    public void EveryTagIsRequiredAtItsOwnOffsetWithItsOwnLength()
    {
        var bytes = Input();
        var tags = Read(bytes).Tags;
        Assert.Equal(31, tags.Select(t => t.Number).Distinct().Count());
        int offset = 0;
        foreach (var t in tags)
        {
            Assert.Equal(offset + 4, t.Offset);
            byte[] changed = bytes.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(changed.AsSpan(offset), 0x20ff);
            Assert.Throws<InvalidDataException>(() => Read(changed));
            changed = bytes.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(changed.AsSpan(offset + 2), ushort.MaxValue);
            Assert.Throws<InvalidDataException>(() => Read(changed));
            Assert.Throws<InvalidDataException>(() => Read(bytes[..(t.Offset + t.Length - 1)]));
            offset = t.Offset + t.Length;
        }
        Assert.Equal(bytes.Length, offset);
        Assert.Throws<InvalidDataException>(() => Read([.. bytes, 0]));
    }

    [Theory]
    [InlineData(0x2003, 0, 257)]
    [InlineData(0x2007, 0, 4097)]
    [InlineData(0x2009, 4, 0)]
    [InlineData(0x200a, 0, 3)]
    [InlineData(0x200c, 0, 2)]
    [InlineData(0x200c, 0, 1)]
    [InlineData(0x200d, 0, 65535)]
    [InlineData(0x2013, 0, 0)]
    [InlineData(0x2013, 0, 65)]
    [InlineData(0x2010, 26, 2)]
    [InlineData(0x2010, 28, 5)]
    [InlineData(0x203c, 16, 0)]
    public void RejectBadCountsIndexesAndFlags(int number, int relative, int word)
    {
        var data = Input();
        var t = Read(data).Tags.First(t => t.Number == number);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(t.Offset + relative), (ushort)word);
        Assert.Throws<InvalidDataException>(() => Read(data));
    }

    [Theory]
    [InlineData(0x2004)]
    [InlineData(0x2006)]
    [InlineData(0x2008)]
    [InlineData(0x200e)]
    [InlineData(0x200f)]
    [InlineData(0x2011)]
    [InlineData(0x2019)]
    [InlineData(0x201a)]
    [InlineData(0x201b)]
    [InlineData(0x201c)]
    [InlineData(0x2022)]
    public void NamesRequireOneTerminator(int number)
    {
        var data = Input();
        var t = Read(data).Tags.First(t => t.Number == number);
        data[t.Offset + t.Length - 1] = 65;
        Assert.Throws<InvalidDataException>(() => Read(data));
        data[t.Offset + t.Length - 1] = 0;
        data[t.Offset + 1] = 0;
        Assert.Throws<InvalidDataException>(() => Read(data));
    }

    [Fact]
    public void AnIndexBasedLinkMustBeMarkedAndHaveCompatibleFieldTypes()
    {
        var data = Input();
        var db = Read(data);
        var key = db.Tags.Where(t => t.Number == 0x2008).ElementAt(2);
        data[key.Offset] = (byte)'X';
        Assert.Equal(new LegacyKey("Customer", "Xustomer", true), Assert.Single(Assert.Single(Read(data).Links).Keys));
        var type = db.Tags.Where(t => t.Number == 0x2009).ElementAt(2);
        data[type.Offset] = 6;
        Assert.Throws<InvalidDataException>(() => Read(data));
    }
}
