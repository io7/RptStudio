using System.Buffers.Binary;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;

namespace RptStudio.Tests;

// An invented A4 report for print jobs, in portrait and landscape: a frame of lines and a text in every corner,
// 5 mm from the paper's edge on all four sides, on every page. Each row takes a page, and the report footer the last one.
internal static class PaperEdgeReport
{
    private const int Short = 11906, Long = 16838, Margin = 284; // twips: A4 and 5 mm

    internal static byte[] Fixture(bool landscape) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, landscape ? "PaperEdgeLandscape.rpt" : "PaperEdgePortrait.rpt"));

    internal static async Task<byte[]> Print(bool landscape, int rows = 3) =>
        (await PrintedReport.RenderAsync(Fixture(landscape), Rows(rows))).Pdf;
    internal static JsonElement Rows(int count) =>
        JsonSerializer.SerializeToElement(Enumerable.Range(1, count).Select(i => new Dictionary<string, object> { ["Number"] = i }));

    internal static byte[] Create(bool landscape)
    {
        int width = landscape ? Long : Short, height = landscape ? Short : Long, body = width - 2 * Margin;
        byte[] source = ReportDocument.CreateFromTable("Sheet", [new("Number", TableColumnType.Integer)]);
        var payload = NativeReportFixture.Payload(source);
        foreach (var record in TslvReader.ReadAll(payload).Where(r => r.Tag is 102 or 398))
        {
            // Record 398 starts with the page's width and height. Record 102 has the margins at 3, 7, 11 and 15.
            var values = record.Tag == 398 ? new[] { (0, width), (4, height) } : new[] { 3, 7, 11, 15 }.Select(at => (at, Margin));
            foreach (var (at, value) in values) BinaryPrimitives.WriteInt32BigEndian(record.Data.AsSpan(at), value);
            NativeFieldPool.Frame(record.Tag, record.Schema, record.Data).CopyTo(payload, record.StreamOffset);
        }
        var report = NativeReportFixture.ReplaceContents(source, "", stream => ContentsCodec.Encode(payload, stream));
        void Insert(int section, string kind, string name, ObjectBounds bounds, string? text = null) =>
            report = ReportDocument.Open(report).InsertControl(new("", section, kind, name, bounds, text));
        const int text = 1500, line = 220;
        int foot = ReportDocument.Open(report).Layout.Sections[4].HeightTwips;
        Insert(1, "Line", "TopEdge", new(0, 0, body, 0));
        Insert(1, "Text", "TopLeft", new(20, 30, text, line), "TOP LEFT");
        Insert(1, "Text", "TopRight", new(body - text, 30, text, line), "TOP RIGHT");
        Insert(2, "Text", "Detail", new(600, 600, 1500, 300), "Page of row");
        report = ReportDocument.Open(report).InsertControl(new("", 2, "Field", "Number1", new(2200, 600, 900, 300)) { Binding = "Sheet.Number" });
        Insert(3, "Text", "End", new(600, 600, 4000, 300), "Last page");
        Insert(4, "Text", "BottomLeft", new(20, foot - 250, text, line), "BOTTOM LEFT");
        Insert(4, "Text", "BottomRight", new(body - text, foot - 250, text, line), "BOTTOM RIGHT");
        Insert(4, "Line", "BottomEdge", new(0, foot, body, 0));
        report = ReportDocument.Open(report).SetObjectFormat(new(new("", Section: 0), [new("SectionSuppress", "true")]));
        return ReportDocument.Open(report).SetObjectFormat(new(new("", Section: 2), [new("NewPageAfter", "true")]));
    }
}
