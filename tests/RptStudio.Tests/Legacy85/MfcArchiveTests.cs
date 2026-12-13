using System.Buffers.Binary;
using System.Text;
using RptStudio.Core.Legacy85;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class MfcArchiveTests
{
    private static readonly byte[] Declaration = [255, 255, 0, 0, 6, 0, .. "RDArea"u8];

    [Fact]
    public void TheClassAndItsFirstObjectTakeTwoEntries()
    {
        var r = new MfcArchive([.. Declaration, 2, 0, 1, 128, 255, 127, 1, 0, 0, 128,
            255, 127, 4, 0, 0, 0, 0, 0], Encoding.ASCII);
        Assert.Equal(new MfcArchive.Reference(2, MfcClass.RDArea, true), r.ReadReference());
        Assert.Equal(new MfcArchive.Reference(2, MfcClass.RDArea, false), r.ReadReference());
        Assert.Equal(new MfcArchive.Reference(3, MfcClass.RDArea, true), r.ReadReference());
        Assert.Equal(new MfcArchive.Reference(4, MfcClass.RDArea, true), r.ReadReference());
        Assert.Equal(new MfcArchive.Reference(4, MfcClass.RDArea, false), r.ReadReference());
        Assert.Equal(0, r.ReadReference().Id);
        Assert.True(r.AtEnd);
    }

    [Theory]
    [InlineData("0100")] // class as object
    [InlineData("0280")] // object as class
    [InlineData("0300")] // forward reference
    [InlineData("FF7F02000080")]
    [InlineData("FF7F0000")]
    [InlineData("FFFF01000600524441726561")]
    [InlineData("FFFF00000600524441726561")] // repeated declaration
    [InlineData("FFFF00000600524441726558")] // unknown class
    [InlineData("FFFF0000FFFF")]
    public void RejectUnresolvedOrDuplicateReferences(string hex)
    {
        var input = new MfcArchive([.. Declaration, .. Convert.FromHexString(hex)], Encoding.ASCII);
        input.ReadReference();
        Assert.Throws<InvalidDataException>(() => input.ReadReference());
    }

    [Fact]
    public void ClassAndObjectNumbersHaveABudget()
    {
        byte[] bytes = new byte[Declaration.Length + 2 * 65535];
        Declaration.CopyTo(bytes, 0);
        for (int i = Declaration.Length; i < bytes.Length; i += 2)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i), 0x8001);
        var reader = new MfcArchive(bytes, Encoding.ASCII);
        for (int i = 2; i <= 65536; i++) Assert.Equal(i, reader.ReadReference().Id);
        Assert.Throws<InvalidDataException>(() => reader.ReadReference());
    }

    [Fact]
    public void NamesUseTheArchiveCodePageAndCountedLengths()
    {
        var input = new MfcArchive([1, 0x80, 255, 2, 0, 65, 66, 255, 255, 255, 2, 0, 0, 0, 67, 68],
            CodePagesEncodingProvider.Instance.GetEncoding(1252)!);
        Assert.Equal("€", input.CString());
        Assert.Equal("AB", input.CString());
        Assert.Equal("CD", input.CString());
        Assert.True(input.AtEnd);
    }

    [Theory]
    [InlineData("FFFEFF")]
    [InlineData("FFFFFFFFFFFFFF")]
    [InlineData("FFFFFF01000100")]
    [InlineData("FF020041")]
    [InlineData("01FF")]
    public void RejectBadLengthsOrUnrepresentableStrings(string hex)
    {
        var reader = new MfcArchive(Convert.FromHexString(hex),
            Encoding.GetEncoding(20127, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback));
        Assert.Throws<InvalidDataException>(() => reader.CString());
    }
}
