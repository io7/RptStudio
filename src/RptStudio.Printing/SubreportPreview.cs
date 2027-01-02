using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using OpenMcdf;
using RptStudio.Core;

namespace RptStudio.Printing;

public static class SubreportPreview
{
    public static async Task<PrintedReport> RenderAsync(byte[] template, JsonElement data, IReadOnlyList<SubreportTarget> path, bool savedSelection = false)
    {
        if (path is not { Count: >= 1 and <= 16 }) throw new ArgumentException("Choose a subreport in the printed preview.");
        PrintData.CheckInputSize(data);
        // A drill-down renders a child storage on its own. Its inherited clock must come
        // from the original main report, including when the user opens a tab later.
        var startedAt = path[0]?.StartedAtUnixSeconds;
        var layout = ReportDocument.OpenForPrint(template);
        var started = startedAt.HasValue ? DateTimeOffset.FromUnixTimeSeconds(startedAt.Value).LocalDateTime : DateTime.Now;
        var clock = PrintClock.Read(data, layout.FixedPrintClock, started);
        // The main print read this child's rows with its own.
        var read = DataClock.Read(data, started);
        string scope = "";
        foreach (var target in path)
        {
            if (target is null || target.Section < 0 || target.Placement < 0)
                throw new ArgumentException("Choose a subreport in the printed preview.");
            using var file = new MemoryStream(template, writable: false);
            var parsed = RptParser.Parse(file);
            if (parsed.Report != null) PrintStoredReferences.Restore(parsed.Report, layout, template);
            var sub = parsed.Report?.Sections.ElementAtOrDefault(target.Section)?.Objects.OfType<SubreportObject>().ElementAtOrDefault(target.Placement);
            if (sub is not { OnDemand: true, Report: not null } || target.Parameters == null)
                throw new ArgumentException("The selected on-demand subreport is unavailable. Refresh the main report.");
            scope = PrintData.ChildScope(scope, sub);
            // Two placements of the same child can have different links. Read the
            // placement before descending into the shared child layout.
            var design = PrintReportFooterBreaks.Placements(parsed.Report!, layout, includeOnDemand: true)
                .FirstOrDefault(p => ReferenceEquals(p.Placement, sub)).Design;
            var unlinked = design?.SubreportId == scope ? design.LinkTable?.UnlinkedParameters : null;
            layout = layout.Subreports.FirstOrDefault(s => s.Id == scope)?.Layout
                ?? throw new ArgumentException("The selected on-demand subreport is unavailable. Refresh the main report.");
            file.Position = 0;
            using var source = RootStorage.Open(file, StorageModeFlags.LeaveOpen);
            using var output = new MemoryStream();
            var child = source.OpenStorage(FormattableString.Invariant($"Subdocument {sub.SubdocumentIndex}"));
            using (var root = RootStorage.Create(output, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
                NativeSubreport.CopyStorage(child, root);
            ReportDocument.CheckFileSize(output.Length);
            template = output.ToArray();
            bool hasAnswers = child.EnumerateEntries().Any(e => e.Name.StartsWith("ReportParametersStream ", StringComparison.Ordinal));
            data = ChildData(parsed.Report!, sub, data, target, layout, unlinked, savedSelection, hasAnswers ? template : null);
        }
        return await PrintedReport.RenderCoreAsync(template, data, clock, applySavedSelection: savedSelection, mainReport: false, dataRead: read);
    }

    private static JsonElement ChildData(ReportDefinition parent, SubreportObject sub, JsonElement input, SubreportTarget target,
        ReportLayout layout, IReadOnlyList<string>? unlinked, bool savedSelection, byte[]? childWithAnswers)
    {
        string scope = PrintData.ChildScope("", sub);
        var result = new Dictionary<string, object?>();
        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var declared = sub.Report!.Fields.OfType<ParameterField>().Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in target.Parameters)
        {
            if (!declared.Contains(key)) throw new ArgumentException($"Unknown subreport parameter '{key}'.");
            // Without a link, this is the main report's answer to a parameter with the same name. It can be of another kind, and the
            // caption has no text for a list or a range.
            var prompt = layout.Inputs?.Prompts.GetValueOrDefault(key);
            bool linked = sub.Links.ContainsKey(key);
            if (!linked && prompt is ({ Multiple: true } or { Range: true }) && Answer(key) is { } given && SubreportAnswers.Takes(prompt, given)) parameters.Add(key, given);
            else if (SubreportAnswers.Carried(prompt, value, out var carried) || linked) parameters.Add(key, carried);
        }
        if (input.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in PrintData.PreviewProperties(input))
            {
                if (property.Name == "subreports")
                    Select(property.Name, PrintData.SubreportInputs(property.Value, parent).Select(pair => pair.Entry), isData: true);
                else if (property.Name == "subreportParameters")
                {
                    // Validate names, shapes and parent-link conflicts on this parse of the parent.
                    // The child is opened from its own storage with only its projected values.
                    PrintSubreportParameters.Read(parent, property.Value);
                    Select(property.Name, property.Value.EnumerateObject(), isData: false);
                }
            }
        }
        // The extracted child owns its saved answers. Its prompt IDs can overlap
        // with the parent's. Keep these values out of the explicit print overrides.
        var selectionValues = parameters;
        if (childWithAnswers != null)
        {
            var prompts = ReportDocument.OpenForPrint(childWithAnswers).Inputs?.Prompts;
            var saved = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var ranges = SavedParameterRanges.Read(childWithAnswers, sub.Report, prompts, saved);
            foreach (var (name, intervals) in ranges) saved[name] = intervals;
            selectionValues = new(parameters, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in saved)
                if (!PrintSubreportParameters.IsParentLink(sub, name, unlinked))
                    selectionValues.TryAdd(name, value);
        }
        if (!PrintSubreportParameters.HasDrillSelectionValues(sub, layout, selectionValues, savedSelection, unlinked))
        {
            result.Remove("tables");
            result["rows"] = Array.Empty<object>();
        }
        if (!result.ContainsKey("tables") && !result.ContainsKey("rows")) result["rows"] = Array.Empty<object>();
        if (parameters.Count > 0) result["parameters"] = parameters;
        return JsonSerializer.SerializeToElement(result);

        JsonElement? Answer(string name) => input.ValueKind == JsonValueKind.Object && input.TryGetProperty("parameters", out var answers) && answers.ValueKind == JsonValueKind.Object
            ? answers.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => (JsonElement?)p.Value).FirstOrDefault() : null;

        void Select(string category, IEnumerable<JsonProperty> entries, bool isData)
        {
            var nested = new Dictionary<string, JsonElement>();
            foreach (var entry in entries)
            {
                if (PrintData.Matches(sub, scope, entry.Name))
                {
                    if (isData && entry.Value.ValueKind == JsonValueKind.Array) result["rows"] = entry.Value;
                    else if (isData) result["tables"] = entry.Value.GetProperty("tables");
                    else foreach (var p in entry.Value.EnumerateObject()) parameters.Add(p.Name, p.Value);
                }
                if (entry.Name.StartsWith(scope + "/", StringComparison.Ordinal))
                    nested.Add(entry.Name[scope.Length..], entry.Value);
                else if (!PrintData.IsScope(entry.Name) && PrintData.ScopedSubreports(sub.Report!).Any(c => c.Placement.IsNamed(entry.Name)))
                    nested.Add(entry.Name, entry.Value);
            }
            if (nested.Count > 0) result[category] = nested;
        }
    }
}
