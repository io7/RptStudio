using System.Globalization;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;

namespace RptStudio.Printing;

// A Date field on the machine's formats prints the printing machine's short date. The report engine
// formats it with the pattern MachineFormats reads, so on Windows the regional settings decide it, as
// they decide Crystal's, and an invariant culture prints en-US's. A Time or DateTime field on the
// machine's formats is composed by TemporalDisplay instead: Crystal pads a one-digit hour with a space,
// which no pattern can say.
internal static class PrintTemporalShapes
{
    internal static void Apply(ReportDefinition report, ReportLayout layout)
    {
        string shortDate = MachineFormats.Current.ShortDatePattern;
        foreach (var band in layout.Sections.Where(s => s.FileIndex >= 0 && s.FileIndex < report.Sections.Count))
        {
            var objects = report.Sections[band.FileIndex].Objects;
            foreach (var placed in band.Objects)
            {
                if (placed.TemporalDisplay is not { SystemDefaults: true, FieldType: 9 } display ||
                    display.NeedsFormatting || placed.PlacedFunction != null) continue;
                if (objects.Where(o => o.Name == placed.Name && o.Bounds == placed.Bounds).Take(2).ToArray() is
                    [FieldObject { SummaryFunction: null, Format.FormatString: null or "d" } field])
                    field.Format = field.Format with { FormatString = shortDate };
            }
        }
        foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
            if (sub.Report != null && layout.Subreports.FirstOrDefault(s => s.Id.Split('/')[^1] ==
                sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture)) is { } child) Apply(sub.Report, child.Layout);
    }
}
