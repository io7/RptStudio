using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintDateAndTimeTests
{
    private static byte[] SharedReport() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt"));

    [Fact]
    public void ReopenedSettingChangesOnlyTheTenNativePrintClockBytes()
    {
        byte[] original = SharedReport();
        var before = NativeReportFixture.Payload(original);
        var header = TslvReader.ReadAll(before)[0];
        int frame = header.Data.AsSpan().IndexOf(new byte[] { 0xf8, 0, 7, 0 });
        Assert.InRange(frame, 16, header.Data.Length - 26);
        int clock = header.StreamOffset + 8 + frame - 16;
        var child = NativeReportFixture.StreamBytes(original, "Subdocument 1");
        var doc = ReportDocument.Open(original);
        Assert.Null(doc.Layout.Subreports.Single().Layout.PrintDateAndTime);
        Assert.Equal(original, doc.SetPrintDateAndTime(doc.Layout.PrintDateAndTime!));
        foreach (var setting in new[] { new PrintDateAndTime(false, "2004-02-29", "23:59:59"),
            new(false, "1601-01-01", "00:00:00"), new(false, "9999-12-31", "00:00:07"), new(true) })
        {
            var saved = new NativeEdit(doc.Layout.Revision!, SetPrintDateAndTime: setting).Apply(doc);
            doc = ReportDocument.Open(saved);
            Assert.Equal(setting, doc.Layout.PrintDateAndTime);
            Assert.Equal(saved, doc.SetPrintDateAndTime(setting));
            var updated = NativeReportFixture.Payload(saved);
            Assert.Equal(before[..clock], updated[..clock]);
            Assert.Equal(before[(clock+10)..], updated[(clock+10)..]);
            Assert.Equal(child, NativeReportFixture.StreamBytes(saved, "Subdocument 1"));
            if (setting.Current)
                Assert.Equal(new byte[] {255,255,255,255,255,255,255,255,0,0}, TslvReader.ReadAll(updated)[0].Data[(frame-16)..(frame-6)]);
        }
    }

    [Theory]
    [InlineData(null, "00:00:00")]
    [InlineData("1600-12-31", "00:00:00")]
    [InlineData("2003-02-29", "00:00:00")]
    [InlineData("2004-02-29", "24:00:00")]
    [InlineData("2004-02-29", "23:59:60")]
    [InlineData("2004-02-29", null)]
    public void RejectsInvalidOtherValues(string? date, string? time)
    {
        var doc = ReportDocument.Open(SharedReport());
        Assert.Throws<ArgumentException>(() => doc.SetPrintDateAndTime(new(false, date, time)));
    }

    [Fact]
    public void RevisionAndStructuralChecksCoverPrintDateChanges()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt")));
        var setting = new PrintDateAndTime(false, "2000-02-29", "01:02:03");
        Assert.Throws<InvalidDataException>(() => new NativeEdit("stale", SetPrintDateAndTime: setting).Apply(doc));
        var label = doc.Layout.Sections.SelectMany(s => s.Objects).First(o => o.Kind == "Text" && o.Editable);
        Assert.Throws<ArgumentException>(() => new NativeEdit(doc.Layout.Revision!, DeleteControl: label.Id, SetPrintDateAndTime: setting).Apply(doc));
        var edits = new DesignChanges { Labels = { [label.Id] = "Revised caption" } };
        var saved = ReportDocument.Open(new NativeEdit(doc.Layout.Revision!, edits, SetPrintDateAndTime: setting).Apply(doc));
        Assert.Equal(setting, saved.Layout.PrintDateAndTime);
        Assert.Contains(saved.Layout.Sections.SelectMany(s => s.Objects), o => o.Text == "Revised caption");
    }
}
