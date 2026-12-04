using System.Data;
using System.Text.Json;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintSubreportParameters
{
    internal static void Read(ReportDefinition report, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("Supply subreportParameters as an object keyed by placement or report name.");
        var children = PrintData.ScopedSubreports(report).ToArray();
        foreach (var entry in input.EnumerateObject())
        {
            var matches = children.Where(child => PrintData.Matches(child.Placement, child.Scope, entry.Name)).ToArray();
            if (matches.Length == 0) throw new ArgumentException($"No subreport is named '{entry.Name}'.");
            if (entry.Value.ValueKind != JsonValueKind.Object) throw new ArgumentException($"Supply an object of parameter values for '{entry.Name}'.");
            foreach (var (sub, _) in matches)
                SetValues(sub, entry.Value);
        }
    }

    private static void SetValues(SubreportObject sub, JsonElement values)
    {
        var fields = sub.Report!.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var property in values.EnumerateObject())
        {
            if (!fields.TryGetValue(property.Name, out var field)) throw new ArgumentException($"Unknown parameter '{property.Name}' in '{sub.SubreportName}'.");
            if (sub.Links.ContainsKey(field.Name)) throw new ArgumentException($"'{field.Name}' in '{sub.SubreportName}' already takes its value from a parent link.");
            if (field.AllowMultipleValues) throw new ArgumentException($"'{field.Name}' in '{sub.SubreportName}' accepts multiple values. Preview supports one scalar value.");
            object value = property.Value.ValueKind switch {
                JsonValueKind.String => property.Value.GetString()!,
                JsonValueKind.Number when property.Value.TryGetDecimal(out var number) => number,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ArgumentException($"Supply one scalar value for '{field.Name}' in '{sub.SubreportName}'.")
            };
            var (typed, warnings) = ParameterCoercion.Coerce(new ReportDefinition { Fields = [field] },
                new Dictionary<string, object?> { [field.Name] = value });
            if (warnings.Count != 0) throw new ArgumentException($"The preview value for '{field.Name}' in '{sub.SubreportName}' must have type {field.DataType}.");
            if (!sub.ParameterValueOverrides.TryAdd(field.Name, typed![RdlConverter.ParameterRdlName(field)]))
                throw new ArgumentException($"Duplicate preview value for '{field.Name}' in '{sub.SubreportName}'.");
        }
    }

    // An unanswered record-selection parameter makes the converter's entire filter pass.
    // Check the emitted placement bindings because a report can inherit a parent parameter by name.
    internal static IEnumerable<(string Stem, SubreportObject Placement)> DataPlacements(ReportDefinition parent, string parentRdl, IReadOnlyDictionary<string, string> childRdls,
        IReadOnlyDictionary<string, DataTable> data, SubreportCompanions? companions, string parentStem = "Report")
    {
        XDocument? document = null;
        foreach (var sub in parent.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
        {
            if (sub.OnDemand || sub.Report is not { } child) continue;
            string stem = RdlConverter.SubreportRdlName(parentStem + "_", sub.SubreportName);
            if (!childRdls.TryGetValue(stem, out var childRdl)) continue;
            if (data.TryGetValue(stem, out var table))
            {
                if (table.Rows.Count > 0 && MissingBinding(sub, stem) is { } missing)
                    throw new ArgumentException($"The record selection for '{companions?.PlacementName(stem) ?? sub.SubreportName}' needs '{missing}'. Add a parent link or supply its value in subreportParameters.");
                yield return (stem, sub);
            }
            foreach (var nested in DataPlacements(child, childRdl, childRdls, data, companions, stem))
                yield return nested;
        }

        string? MissingBinding(SubreportObject sub, string stem)
        {
            var child = sub.Report!;
            if (child.RecordSelectionFormula is not { } formula || !formula.Contains("{?", StringComparison.Ordinal)) return null;
            var fields = child.Fields.OfType<ParameterField>().Where(p => string.IsNullOrEmpty(p.DefaultValue) &&
                !sub.Links.ContainsKey(p.Name) && !sub.ParameterValueOverrides.ContainsKey(p.Name)).ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            if (fields.Count == 0) return null;
            document ??= XDocument.Parse(parentRdl);
            XNamespace ns = document.Root!.Name.Namespace;
            var placement = document.Descendants(ns + "Subreport").FirstOrDefault(p => (string?)p.Element(ns + "ReportName") == stem);
            if (placement == null) return null;
            var bound = (placement.Element(ns + "Parameters")?.Elements(ns + "Parameter") ?? [])
                .Select(p => (string?)p.Attribute("Name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var token in CrystalExpressions.Parse(formula).Tokens)
                if (token.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm && token.Text.StartsWith("{?", StringComparison.Ordinal) &&
                    fields.TryGetValue(token.Text[2..^1], out var field) && !bound.Contains(RdlConverter.ParameterRdlName(field)))
                    return field.Name;
            return null;
        }
    }
}
