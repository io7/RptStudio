using System.Globalization;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;

namespace RptStudio.Printing;

// The layout restores the objects whose field the parser cannot read, such as a formula named "Beløp" (see
// RptParser.RestoreReferences). The print reads the report a second time, so it restores them as well.
internal static class PrintStoredReferences
{
    internal static void Restore(ReportDefinition report, ReportLayout layout, byte[] file) => Restore(report, layout, file, "", "");

    private static void Restore(ReportDefinition report, ReportLayout layout, byte[] file, string id, string storage)
    {
        layout.RestoreFormulas?.Invoke(report);
        if (layout.RestoreReferences?.Invoke(report).OfType<ChartObject>().ToArray() is { Length: > 0 } charts)
            RptParser.ApplyChartTemplates(file, storage, charts);
        foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Where(s => s.Report != null))
        {
            string number = sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture);
            if (layout.Subreports.FirstOrDefault(s => s.Id == id + "/" + number) is { } child)
                Restore(sub.Report!, child.Layout, file, id + "/" + number, storage + "Subdocument " + number + "/");
        }
    }
}
