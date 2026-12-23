using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

// Record 102 holds a report's four page margins. A report left on the default margins
// stores 0x80000000 in all four, and Crystal then takes the margins of the device it
// formats for. The parser gives such a report 360 twips when it is set for No Printer
// (record 5) and 240 twips otherwise. A report that stores neither a printer (record 3)
// nor No Printer is formatted like a No Printer report: all 26 archived SP40 prints of
// such reports start 18 pt from the sheet edge, and none starts at 12 pt. RptStudio's
// blank template is one of these reports.
internal static class DefaultPageMargins
{
    private const int PrinterTag = 3, NoPrinterTag = 5, MarginsTag = 102, ScreenMargin = 360;

    internal static void Apply(ParseResult parsed)
    {
        if (parsed.Report is not { } report || !FollowsScreen(parsed.RawChunks)) return;
        var page = report.Page;
        report.Page = new PageLayout
        {
            WidthTwips = page.WidthTwips,
            HeightTwips = page.HeightTwips,
            Orientation = page.Orientation,
            PaperFromPrinter = page.PaperFromPrinter,
            LeftMarginTwips = ScreenMargin,
            RightMarginTwips = ScreenMargin,
            TopMarginTwips = ScreenMargin,
            BottomMarginTwips = ScreenMargin,
        };
    }

    internal static bool FollowsScreen(IReadOnlyList<TslvRecord> records) =>
        !records.Any(r => r.Tag is PrinterTag or NoPrinterTag) &&
        records.FirstOrDefault(r => r.Tag == MarginsTag) is { Data.Length: >= 19 } margins &&
        new[] { 3, 7, 11, 15 }.All(offset => margins.ReadInt32BE(offset) == int.MinValue);
}
