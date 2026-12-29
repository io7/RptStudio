using System.Collections;
using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// Run the actual child dataset and placement bindings together. The probe emits one
// count per parent row, including a zero for links that match no child records.
internal static class SubreportPresence
{
    internal static async Task<bool[]> ReadAsync(XElement parent, XElement sub, XElement child, DataTable parentRows,
        DataTable childRows, IDictionary? parameters, string directory, PrintGroupSelection.Linked? selection)
    {
        XNamespace ns = parent.Name.Namespace;
        var parentSet = new XElement(parent.Element(ns + "DataSets")!.Elements(ns + "DataSet")
            .Single(e => (string?)e.Attribute("Name") == "DataSet1"));
        parentSet.Element(ns + "Filters")?.Remove();
        var fields = parentSet.Element(ns + "Fields")!;
        var childParameters = new XElement(child.Element(ns + "ReportParameters") ?? new XElement(ns + "ReportParameters"));
        var names = fields.Elements().Concat(childParameters.Elements()).Select(e => (string?)e.Attribute("Name"))
            .Concat(parentRows.Columns.Cast<DataColumn>().Select(c => c.ColumnName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string row = "RptStudioParentRow";
        while (names.Contains(row)) row += "_";
        fields.Add(new XElement(ns + "Field", new XAttribute("Name", row), new XElement(ns + "DataField", row),
            new XElement(ns + "TypeName", "Int32")));
        childParameters.Add(new XElement(ns + "ReportParameter", new XAttribute("Name", row), new XElement(ns + "DataType", "Integer")));
        var bindings = new XElement(sub.Element(ns + "Parameters") ?? new XElement(ns + "Parameters"));
        bindings.Add(new XElement(ns + "Parameter", new XAttribute("Name", row), new XElement(ns + "Value", $"=Fields!{row}.Value")));

        XElement Report(XElement source, XElement datasets, XElement? args, XElement item) =>
            new(ns + "Report", source.Element(ns + "DataSources"), datasets, args, new XElement(ns + "Width", "2in"),
                new XElement(ns + "Body", new XElement(ns + "Height", "8pt"), new XElement(ns + "ReportItems", item)));
        string companion = "RptStudioPresence";
        var count = new XElement(ns + "Textbox", new XAttribute("Name", "CountForParent"), new XElement(ns + "Width", "2in"),
            new XElement(ns + "Height", "8pt"), new XElement(ns + "Value", $"=CStr(Parameters!{row}.Value) & \"|\" & CStr(CountRows(\"DataSet1\"))"));
        Directory.CreateDirectory(directory);
        var childProbe = Report(child, child.Element(ns + "DataSets")!, childParameters, count);
        File.WriteAllText(Path.Combine(directory, companion + ".rdl"), SubreportCompilation.ForEngine(childProbe.ToString(SaveOptions.DisableFormatting)));
        var instance = new XElement(ns + "Subreport", new XAttribute("Name", "LinkedChild"), new XElement(ns + "Width", "2in"),
            new XElement(ns + "Height", "8pt"), new XElement(ns + "ReportName", companion), bindings);
        var table = new XElement(ns + "Table", new XAttribute("Name", "ParentRows"), new XElement(ns + "DataSetName", "DataSet1"),
            new XElement(ns + "TableColumns", new XElement(ns + "TableColumn", new XElement(ns + "Width", "2in"))),
            new XElement(ns + "Details", new XElement(ns + "TableRows", new XElement(ns + "TableRow", new XElement(ns + "Height", "8pt"),
                new XElement(ns + "TableCells", new XElement(ns + "TableCell", new XElement(ns + "ReportItems", instance)))))));
        var parentProbe = Report(parent, new XElement(ns + "DataSets", parentSet), parent.Element(ns + "ReportParameters"), table);
        var failing = new List<SubreportCompilation.Failure>();
        using var report = await SubreportCompilation.ParseAsync(parentProbe.ToString(), directory, [companion], failing);
        // A child the engine cannot compile has no count to give. Take every row as having records
        // and let the print itself decide: it prints the child, or names what does not compile.
        if (failing.Count > 0) return Enumerable.Repeat(true, parentRows.Rows.Count).ToArray();
        using var indexed = parentRows.Copy();
        var id = indexed.Columns.Add(row, typeof(int));
        for (int i = 0; i < indexed.Rows.Count; i++) indexed.Rows[i][id] = i;
        await report.DataSets["DataSet1"].SetData(indexed);
        using var sentinel = new DataTable();
        sentinel.Columns.Add("Row", typeof(int));
        sentinel.Rows.Add(1);
        // This also counts the records of children that do not print, so a problem here stops nothing. A child with one is not
        // blank: the print opens it, if its parent record prints, and reports the problem.
        bool failed = false;
        var problems = new HashSet<int>();
        var instances = selection == null ? null : selection with { Warnings = null, RecordError = _ => failed = true, RunningTotals = null, Counts = null };
        report.SubreportDataRetrieval += (_, args) =>
        {
            args.Report.DataSets?[RdlConverter.RowSentinelDataSetName]?.SetData(sentinel).GetAwaiter().GetResult();
            failed = false;
            var selected = instances == null ? childRows : instances.RowsAsync(args.Report, 0).GetAwaiter().GetResult();
            if (failed && args.Report.UserReportParameters.Cast<UserReportParameter>().FirstOrDefault(p => p.Name == row) is { } parentRow)
                problems.Add(Convert.ToInt32(parentRow.GetValueAsync().GetAwaiter().GetResult(), CultureInfo.InvariantCulture));
            args.Report.DataSets!["DataSet1"].SetData(selected).GetAwaiter().GetResult();
        };
        await report.RunGetData(parameters ?? new Hashtable());
        using var pages = await report.BuildPages();
        var result = Enumerable.Repeat(true, indexed.Rows.Count).ToArray();
        for (int p = 0; p < pages.Count; p++)
            foreach (var cell in pages[p].Cast<PageItem>().OfType<PageText>())
            {
                var parts = cell.Text.Split('|');
                if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                    && (uint)index < result.Length && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int records))
                    result[index] = records > 0;
            }
        foreach (int problem in problems.Where(p => (uint)p < result.Length)) result[problem] = true;
        return result;
    }
}
