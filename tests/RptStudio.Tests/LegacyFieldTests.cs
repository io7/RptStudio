using System.Buffers.Binary;
using System.Text;
using OpenMcdf;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class LegacyFieldTests
{
    private static byte[] Fixture => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LegacyFields.rpt"));

    [Fact]
    public void TypedFieldsAnsiFormulaSourceAndLongStringsSurviveAnUnchangedSave()
    {
        var original = Fixture;
        var doc = ReportDocument.Open(original);
        var archive = Assert.IsType<LegacyArchive>(doc.Layout.LegacyArchive);
        var fields = Assert.IsType<LegacyFieldDefinitions>(archive.Fields);
        Assert.Equal(["RDTextObject"], archive.DeclaredControls);
        Assert.Equal([new("orders.total", "Number", 8), new("orders.day", "Date", 4)], fields.Database);
        var formulas = Assert.IsAssignableFrom<IReadOnlyList<LegacyFormulaField>>(fields.Formulas);
        Assert.Equal(new("Gross", "Number", "// Café €\r\n{orders.total} * 1.25"), formulas[0]);
        Assert.Equal(new("Title", "String", "// " + new string('x', 250) + "\r\n\"Café\""), formulas[1]);
        Assert.Equal(original, doc.SaveDesign(new()));
        Assert.Empty(doc.Layout.Sections);
    }

    [Theory]
    [InlineData("qualified name", false)]
    [InlineData("database class reference", false)]
    [InlineData("database count", false)]
    [InlineData("formula count", true)]
    [InlineData("dependency", true)]
    [InlineData("long length", true)]
    [InlineData("duplicate manager", false)]
    public void UnsupportedRecordsLeaveTheCompleteEarlierPoolAndOriginalAvailable(string change, bool databaseReadable)
    {
        var bytes = ReplaceContents(Fixture, "", b =>
        {
            int At(string text) => b.AsSpan().IndexOf(Encoding.ASCII.GetBytes(text));
            switch (change)
            {
                case "qualified name": b[At("orders.total") + 7] = (byte)'x'; break;
                case "database class reference": b[At("orders.total") + "orders.total".Length + 1]++; break;
                case "database count": BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(At("RDDatabaseFieldDefinition") - 10), int.MaxValue); break;
                case "formula count": b[At("RDFormulaFieldDefinition") - 10] = 3; break;
                case "dependency": b[At("{orders.total} * 1.25") + "{orders.total} * 1.25".Length + 19] = 0x80; break;
                case "long length": b[At("// xxxxx") - 1] = 0xff; break;
                case "duplicate manager": return [..b, 255, 255, 0, 0, 14, 0, .. "RDFieldManager"u8];
            }
            return b;
        });
        var doc = ReportDocument.Open(bytes);
        var archive = Assert.IsType<LegacyArchive>(doc.Layout.LegacyArchive);
        Assert.Contains("RDTextObject", archive.DeclaredControls);
        if (databaseReadable)
        {
            Assert.Equal(2, archive.Fields!.Database.Count);
            Assert.Null(archive.Fields.Formulas);
        }
        else Assert.Null(archive.Fields);
        Assert.Equal(bytes, doc.SaveDesign(new()));
    }

    [Theory]
    [InlineData(24, true)]
    [InlineData(25, false)]
    public void FirstReferenceToAnInlineNumericPromptChecksOwnershipAndResumesAtTheNextFormula(byte owner, bool supported)
    {
        var bytes = ReplaceContents(Fixture, "", b =>
        {
            ReadOnlySpan<byte> endOfSource = "{orders.total} * 1.25"u8;
            int at = b.AsSpan().IndexOf(endOfSource) + endOfSource.Length + 18;
            byte[] prompt = [255, 255, 0, 0, 29, 0, .. "RDPromptingVarFieldDefinition"u8,
                0, 5, 5, .. "Limit"u8, 6, 0, 8, 0, owner, 0, 0, 0, 5,
                102, 0, 0, 0, 0, 0, 0, 6, 0, 8, 0, .. BitConverter.GetBytes(125.5)];
            return [..b.AsSpan(0, at), ..prompt, ..b.AsSpan(at + 2)];
        });
        var fields = ReportDocument.Open(bytes).Layout.LegacyArchive!.Fields!;
        Assert.Equal(2, fields.Database.Count);
        if (supported) Assert.Equal(["Gross", "Title"], fields.Formulas!.Select(f => f.Name));
        else Assert.Null(fields.Formulas);
    }

    [Fact]
    public void UnknownCodePageStillReadsAsciiFieldsAndDuplicateFormulaNamesRetainBothBodies()
    {
        using var stream = new MemoryStream(Fixture);
        using (var root = RootStorage.Open(stream, StorageModeFlags.LeaveOpen))
        using (var summary = root.OpenStream("\u0005SummaryInformation"))
        {
            summary.Position = 68;
            summary.Write([0xff, 0x7f]);
        }
        var fields = ReportDocument.Open(stream.ToArray()).Layout.LegacyArchive!.Fields!;
        Assert.Equal(2, fields.Database.Count);
        Assert.Null(fields.Formulas);
        var repeated = ReplaceContents(Fixture, "", b =>
        {
            int name = b.AsSpan().IndexOf("Title"u8);
            "Gross"u8.CopyTo(b.AsSpan(name));
            return b;
        });
        var formulas = ReportDocument.Open(repeated).Layout.LegacyArchive!.Fields!.Formulas!;
        Assert.Equal(["Gross", "Gross"], formulas.Select(f => f.Name));
        Assert.NotEqual(formulas[0].Text, formulas[1].Text);
    }
}
