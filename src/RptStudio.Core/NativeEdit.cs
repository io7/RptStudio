using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Majorsilence.Crystal.Model;

namespace RptStudio.Core;

/// <summary>A mutation from the layout of one exact native report revision.</summary>
public sealed record NativeEdit(string Revision, DesignChanges? Changes = null, NewControl? Insert = null, NewGroup? InsertGroup = null,
    string? DeleteControl = null, DrawingDestination? SetDrawingDestination = null, NewGroupSummary? InsertSummary = null,
    SubreportLinkChange? SetSubreportLink = null, DatabasePictureBinding? SetDatabasePictureField = null,
    ScriptChange? SetScript = null, ObjectFormatChange? SetObjectFormat = null, IReadOnlyList<SubreportLinkChange>? SetSubreportLinks = null,
    PrintDateAndTime? SetPrintDateAndTime = null, ParameterChange? SetParameter = null, NewRunningTotal? InsertRunningTotal = null, RunningTotalChange? SetRunningTotal = null,
    NewCrossTab? InsertCrossTab = null, GroupOrderChange? SetGroupOrder = null, TextContentChange? SetTextContent = null,
    RecordSortChange? SetRecordSort = null)
{
    public const int Version = 1;
    private static readonly JsonSerializerOptions Current = WriteOptions(true);
    private static readonly JsonSerializerOptions Legacy = WriteOptions(false);

    // WPF uses PascalCase and VS Code uses camelCase for the same write contract.
    public static JsonSerializerOptions JsonOptions(bool versioned) => versioned ? Current : Legacy;

    private static JsonSerializerOptions WriteOptions(bool versioned)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        if (versioned) resolver.Modifiers.Add(type =>
        {
            // The inspection model also exposes positions in inches. Native writes take twips.
            if (type.Type != typeof(ObjectBounds)) return;
            for (int i = type.Properties.Count - 1; i >= 0; i--)
                if (type.Properties[i].Set == null) type.Properties.RemoveAt(i);
        });
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = resolver,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            RespectRequiredConstructorParameters = versioned,
            RespectNullableAnnotations = versioned
        };
        options.MakeReadOnly();
        return options;
    }

    public byte[] Apply(ReportDocument document)
    {
        if (!string.Equals(Revision, document.Layout.Revision, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The edit belongs to a different report revision. Reopen the report and select the control again.");
        int structural = (Insert != null ? 1 : 0) + (InsertGroup != null ? 1 : 0) +
            (DeleteControl != null ? 1 : 0) + (SetDrawingDestination != null ? 1 : 0) + (InsertSummary != null ? 1 : 0) +
            (SetSubreportLink != null ? 1 : 0) + (SetSubreportLinks != null ? 1 : 0) + (SetDatabasePictureField != null ? 1 : 0) + (SetScript != null ? 1 : 0) + (SetObjectFormat != null ? 1 : 0) +
            (SetPrintDateAndTime != null ? 1 : 0) + (SetParameter != null ? 1 : 0) + (InsertRunningTotal != null ? 1 : 0) + (SetRunningTotal != null ? 1 : 0) +
            (InsertCrossTab != null ? 1 : 0) + (SetGroupOrder != null ? 1 : 0) + (SetTextContent != null ? 1 : 0) +
            (SetRecordSort != null ? 1 : 0);
        if (structural > 1)
            throw new ArgumentException("Choose one structural edit per save.");
        if (Changes == null && structural == 0) throw new InvalidDataException("Missing report edits.");
        // Apply pending edits against their original IDs before inserting or deleting controls.
        DesignChanges? pending = Changes;
        if (pending != null && DeleteControl != null)
            pending = StripDeleted(pending, DeleteControl);
        byte[]? edited = pending == null ? null : document.SaveDesign(pending);
        if (structural == 0) return edited!;
        var current = edited == null ? document : ReportDocument.Open(edited);
        string Placement(string id) => document.ResolveAfterDesignEdit(id, current);
        SubreportLinkChange Link(SubreportLinkChange change) => change == null
            ? throw new ArgumentException("Choose a subreport link.") : change with { Id = Placement(change.Id) };
        if (Insert != null) return current.InsertControl(Insert);
        if (InsertGroup != null) return current.InsertGroup(InsertGroup);
        if (SetGroupOrder != null) return current.SetGroupOrder(SetGroupOrder);
        if (SetRecordSort != null) return current.SetRecordSort(SetRecordSort);
        if (InsertCrossTab != null) return current.InsertCrossTab(InsertCrossTab);
        if (SetDrawingDestination != null) return current.SetDrawingDestination(SetDrawingDestination with { Id = Placement(SetDrawingDestination.Id) });
        if (InsertSummary != null) return current.InsertGroupSummary(InsertSummary);
        if (InsertRunningTotal != null) return current.InsertRunningTotal(InsertRunningTotal);
        if (SetRunningTotal != null) return current.SetRunningTotal(SetRunningTotal);
        if (SetSubreportLink != null) return current.SetSubreportLink(Link(SetSubreportLink));
        if (SetSubreportLinks != null) return current.SetSubreportLinks(SetSubreportLinks.Select(Link).ToArray());
        if (SetDatabasePictureField != null) return current.SetDatabasePictureField(SetDatabasePictureField);
        if (SetScript != null) return current.SetScript(SetScript);
        if (SetObjectFormat != null) return current.SetObjectFormat(SetObjectFormat);
        if (SetTextContent != null) return current.SetTextContent(SetTextContent);
        if (SetPrintDateAndTime != null) return current.SetPrintDateAndTime(SetPrintDateAndTime);
        if (SetParameter != null) return current.SetParameter(SetParameter);
        return current.DeleteControl(Placement(DeleteControl!));
    }

    private static DesignChanges StripDeleted(DesignChanges source, string id)
    {
        string rulePrefix = id + "#";
        return new DesignChanges
        {
            AllowDiagonalLines = source.AllowDiagonalLines,
            Labels = source.Labels.Where(p => p.Key != id).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            Bindings = source.Bindings.Where(p => p.Key != id).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            Bounds = source.Bounds.Where(p => p.Key != id).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            Grids = source.Grids.Where(p => p.Key != id).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            DrawingStyles = source.DrawingStyles.Where(p => p.Key != id).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            GroupOrders = new Dictionary<string, string>(source.GroupOrders, StringComparer.Ordinal),
            GroupIntervals = new Dictionary<string, string>(source.GroupIntervals, StringComparer.Ordinal),
            RecordSortOrders = new Dictionary<string, string>(source.RecordSortOrders, StringComparer.Ordinal),
            Fonts = source.Fonts.Where(p => p.Key != id).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            SuppressFormulas = source.SuppressFormulas.Where(p => p.Key != id).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            FormatFormulas = source.FormatFormulas.Where(p => !p.Key.StartsWith(rulePrefix, StringComparison.Ordinal)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
        };
    }
}
