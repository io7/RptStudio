using System.Collections;
using System.Data;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;

namespace RptStudio.Printing;

internal static class PrintBlankSections
{
    internal sealed record Band(string Parent, string Column, string[] Children, IDictionary? Parameters);

    internal static List<Band> Prepare(ReportDefinition report, DataTable? root, IReadOnlyDictionary<string, DataTable> children, long cells)
    {
        var bands = new List<Band>();
        Visit(report, "Report", root, null, true);
        return bands;

        static bool CanCollapse(ReportDefinition parent) => parent.Sections.Any(s => s.SuppressBlank &&
            s.Objects.Any(o => o is SubreportObject { SuppressBlank: true }));

        void Visit(ReportDefinition parent, string stem, DataTable? rows, IDictionary? parameters, bool knownParameters)
        {
            string ChildName(SubreportObject sub) => RdlConverter.SubreportRdlName(stem + "_", sub.SubreportName);
            for (int index = 0; index < parent.Sections.Count; index++)
            {
                var section = parent.Sections[index];
                if (!section.SuppressBlank || section.Suppress && section.SuppressFormula == null) continue;
                var visible = section.Objects.Where(o => o.SuppressOverride != true || o.SuppressFormula != null).ToArray();
                if (visible.Length == 0 || !visible.All(o => o is SubreportObject { SuppressBlank: true, OnDemand: false, Report: { } child }
                    && PrintData.TableAliases(child).Length > 0)) continue;
                var candidates = visible.Cast<SubreportObject>().Where(s => children.GetValueOrDefault(ChildName(s))?.Rows.Count > 0).ToArray();
                if (candidates.Length == 0)
                {
                    PrintConditionalFormats.ReplaceSection(parent, index, true, null, section.BackColorFormula);
                    continue;
                }
                if (rows is not { Rows.Count: > 0 } || !knownParameters || PrintData.TableAliases(parent).Length == 0) continue;
                if (candidates.Any(s => string.IsNullOrWhiteSpace(s.Report!.RecordSelectionFormula) &&
                    string.IsNullOrWhiteSpace(s.Report.GroupSelectionFormula) && !s.Report.Groups.Any(g => g.TopN != null))) continue;

                string column = "RptStudioBlankSection" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                while (rows.Columns.Contains(column) || parent.Fields.Any(f => f.Name.Equals(column, StringComparison.OrdinalIgnoreCase)))
                    column += "_";
                if ((cells -= rows.Rows.Count) < 0) throw new ArgumentException("Use fewer preview rows for conditional sections.");
                parent.Fields.Add(new DatabaseField { Name = column, ColumnName = column, DataType = "Boolean" });
                string hide = "{" + column + "}";
                if (!string.IsNullOrWhiteSpace(section.SuppressFormula)) hide = "(" + section.SuppressFormula + ") Or " + hide;
                PrintConditionalFormats.ReplaceSection(parent, index, section.Suppress, hide, section.BackColorFormula);
                bands.Add(new(stem, column, candidates.Select(ChildName).ToArray(), parameters));
            }
            foreach (var sub in parent.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
            {
                if (sub.OnDemand || sub.Report is not { } child) continue;
                string name = ChildName(sub);
                var supplied = sub.ParameterValueOverrides;
                var complete = CanCollapse(child) && child.Fields.OfType<ParameterField>().All(p => supplied.ContainsKey(p.Name));
                Visit(child, name, children.GetValueOrDefault(name), complete && supplied.Count > 0
                    ? ParameterCoercion.Coerce(child, supplied).Values : null, complete);
            }
        }
    }

    internal static async Task BindAsync(List<Band> bands, DataTable? root, IReadOnlyDictionary<string, DataTable> children,
        string mainRdl, IReadOnlyDictionary<string, string> rdls, IDictionary? rootParameters, string directory,
        IReadOnlyDictionary<string, PrintGroupSelection.Linked> linkedSelections)
    {
        foreach (var band in bands)
        {
            var rows = band.Parent == "Report" ? root : children.GetValueOrDefault(band.Parent);
            if (rows == null) continue;
            var hidden = Enumerable.Repeat(true, rows.Rows.Count).ToArray();
            var parent = XElement.Parse(band.Parent == "Report" ? mainRdl : rdls[band.Parent]);
            XNamespace ns = parent.Name.Namespace;
            foreach (string stem in band.Children)
            {
                if (children[stem].Rows.Count == 0) continue;
                var sub = parent.Descendants(ns + "Subreport").FirstOrDefault(s => (string?)s.Element(ns + "ReportName") == stem);
                if (sub == null || !rdls.TryGetValue(stem, out var rdl)) { Array.Fill(hidden, false); break; }
                var child = XElement.Parse(rdl);
                var data = child.Element(ns + "DataSets")?.Elements(ns + "DataSet").FirstOrDefault(d => (string?)d.Attribute("Name") == "DataSet1");
                var selection = linkedSelections.GetValueOrDefault(stem);
                if (selection == null && data?.Element(ns + "Filters") == null) { Array.Fill(hidden, false); break; }
                var present = await SubreportPresence.ReadAsync(parent, sub, child, rows, children[stem],
                    band.Parent == "Report" ? rootParameters : band.Parameters, Path.Combine(directory, "presence"), selection);
                for (int i = 0; i < rows.Rows.Count; i++) hidden[i] &= !present[i];
            }
            var column = rows.Columns.Add(band.Column, typeof(bool));
            for (int i = 0; i < rows.Rows.Count; i++) rows.Rows[i][column] = hidden[i];
        }
    }
}
