using System.Globalization;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;

namespace RptStudio.Printing;

// A Time or DateTime field on the machine's formats prints in the shape Crystal gives it: a Time
// its time alone, a DateTime its date and time in the order and with the separator of its
// date-time record. The date and the time keep the printing machine's short date and long time.
internal static class PrintTemporalShapes
{
    internal static void Apply(ReportDefinition report, ReportLayout layout)
    {
        var machine = CultureInfo.CurrentCulture.DateTimeFormat;
        foreach (var band in layout.Sections.Where(s => s.FileIndex >= 0 && s.FileIndex < report.Sections.Count))
        {
            var objects = report.Sections[band.FileIndex].Objects;
            foreach (var placed in band.Objects)
            {
                if (placed.TemporalDisplay is not { SystemDefaults: true, FieldType: 10 or 15 } display ||
                    display.NeedsFormatting || placed.PlacedClock != null) continue;
                if (objects.Where(o => o.Name == placed.Name && o.Bounds == placed.Bounds).Take(2).ToArray() is not
                    [FieldObject { SummaryFunction: null, Format.FormatString: null } field]) continue;
                if (RptParser.MachineTemporalFormat(display.FieldType, display.Join?.Order ?? 0, display.Join?.Separator ?? " ",
                        machine.ShortDatePattern, machine.LongTimePattern) is { } pattern)
                    field.Format = field.Format with { FormatString = pattern };
            }
        }
        foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
            if (sub.Report != null && layout.Subreports.FirstOrDefault(s => s.Id.Split('/')[^1] ==
                sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture)) is { } child) Apply(sub.Report, child.Layout);
    }
}
