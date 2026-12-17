using System.Collections.Immutable;
using System.Globalization;
using static RptStudio.Core.NativeControlWriter;
using Reference = RptStudio.Core.NativeSummaryDefinition.Reference;
using StorageType = RptStudio.Core.NativeDatabaseFields.StorageType;

namespace RptStudio.Core;

/// <summary>Change of a database field or of a group (1 is the outermost). Omit for every record or no reset.</summary>
public sealed record RunningTotalWhen(string? Field = null, int? Group = null);

public sealed record NewRunningTotal(string Scope, string Name, string Field, string Function,
    int? Parameter = null, string? SecondaryField = null, RunningTotalWhen? Evaluate = null, RunningTotalWhen? Reset = null);

public sealed record RunningTotalFunction(string Name, string Label, bool NumericOnly, string? Argument = null)
{
    internal byte Operation { get; init; }
}

public sealed record RunningTotalOptions(IReadOnlyList<SummarySource> Sources, IReadOnlyList<RunningTotalFunction> Functions)
{
    // These numbers are the native summary operations, independent of the order in the menu.
    private static readonly ImmutableArray<RunningTotalFunction> All = [
        new("Sum", "Sum", true) { Operation = 0 },
        new("Average", "Average", true) { Operation = 1 },
        new("Count", "Count", false) { Operation = 6 },
        new("DistinctCount", "Distinct count", false) { Operation = 9 },
        new("Minimum", "Minimum", false) { Operation = 5 },
        new("Maximum", "Maximum", false) { Operation = 4 },
        new("Median", "Median", true) { Operation = 13 },
        new("Mode", "Mode", false) { Operation = 17 },
        new("Percentile", "Percentile", true, "Percentile") { Operation = 14 },
        new("NthLargest", "Nth largest", false, "Rank") { Operation = 15 },
        new("NthSmallest", "Nth smallest", false, "Rank") { Operation = 16 },
        new("NthMostFrequent", "Nth most frequent", false, "Rank") { Operation = 18 },
        new("WeightedAverage", "Weighted average", true, "Weight") { Operation = 12 },
        new("Correlation", "Correlation", true, "SecondField") { Operation = 10 },
        new("Covariance", "Covariance", true, "SecondField") { Operation = 11 },
        new("Variance", "Sample variance", true) { Operation = 2 },
        new("StandardDeviation", "Sample standard deviation", true) { Operation = 3 },
        new("PopulationVariance", "Population variance", true) { Operation = 7 },
        new("PopulationStandardDeviation", "Population standard deviation", true) { Operation = 8 }
    ];

    internal static RunningTotalOptions? For(ReportDefinitionPart part, IReadOnlyList<NativeRunningTotal> totals,
        IReadOnlyList<LayoutRunningTotal> described)
    {
        // Adding a definition must leave every old slot intact. Only advertise sources that
        // already have a unique native slot. The scope of the archived print checks is the main report.
        if (part.Scope.Length != 0 || NativeFieldPool.Locate(part.Payload, part.Records) is not { } pool ||
            !pool.Consistent(NativeFieldPool.Database) || !pool.Consistent(NativeFieldPool.RunningTotal) ||
            pool.Count(NativeFieldPool.RunningTotal) != totals.Count || totals.Count >= ushort.MaxValue ||
            described.Count != totals.Count) return null;
        var names = totals.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count != totals.Count || !names.SetEquals(described.Select(t => t.Name))) return null;
        var sources = part.DatabaseFields.Declared
            .Where(f => f.NativeType!.Type is <= 11 or 15 &&
                !f.Source.StartsWith('@') && f.Source.IndexOfAny(['{', '}']) < 0 &&
                TextRecord.IsSupported(f.Source) && !f.Source.Any(char.IsControl))
            .OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase)
            .Select(f => new SummarySource(f.Source, f.NativeType!.Type <= 7)).ToImmutableArray();
        return sources.Length == 0 ? null : new(sources, All);
    }

    internal static string ValidateName(ReportLayout layout, string? rawName, string? ignoreName = null)
    {
        string name = rawName?.Trim() ?? "";
        if (name.Length is 0 or > 255 || name.StartsWith('#') || name.IndexOfAny(['{', '}']) >= 0 ||
            !TextRecord.IsSupported(name) || name.Any(char.IsControl))
            throw new ArgumentException("Enter a running total name of 1 to 255 characters without a leading #, braces or control characters.");
        if (layout.RunningTotals.Any(t => !t.Name.Equals(ignoreName, StringComparison.OrdinalIgnoreCase) &&
            t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"A running total named {name} already exists.");
        // The renderer puts totals, formulas and columns in one dataset. Two names can
        // share a print field even though they identify different native definitions.
        string key = PrintName(name);
        var conflict = layout.RunningTotals.Where(t => !t.Name.Equals(ignoreName, StringComparison.OrdinalIgnoreCase)).Select(t => t.Name)
            .Concat(layout.Formulas.Keys)
            .Concat(layout.DatabaseFields.Select(f => f[(f.LastIndexOf('.') + 1)..]))
            .FirstOrDefault(value => PrintName(value).Equals(key, StringComparison.OrdinalIgnoreCase));
        if (conflict != null)
            throw new ArgumentException($"The report already uses {conflict} as a print field. Choose a different running total name.");
        return name;
    }

    internal byte[] Encode(ReportDefinitionPart part, ReportLayout layout, NewRunningTotal request, bool skipNameCheck, out StorageType resultType)
    {
        string name = skipNameCheck ? request.Name.Trim() : ValidateName(layout, request.Name);
        var source = Sources.SingleOrDefault(s => s.Source == request.Field);
        var function = Functions.SingleOrDefault(f => f.Name == request.Function);
        if (source == null || function == null || function.NumericOnly && !source.Numeric)
            throw new ArgumentException("Choose a running total function and a compatible database field.");
        switch (function.Argument)
        {
            case "Percentile":
                if (request.Parameter is not (>= 0 and <= 100)) throw new ArgumentException("Enter a percentile from 0 to 100.");
                break;
            case "Rank":
                if (request.Parameter is not (>= 1 and <= ushort.MaxValue)) throw new ArgumentException("Enter a rank from 1 to 65535.");
                break;
            default:
                if (request.Parameter != null) throw new ArgumentException("Only a rank or a percentile takes a number.");
                break;
        }
        var field = part.DatabaseFields.Resolve(source.Source);
        var first = Reference.Database(field);
        // For one-field running totals the second reference repeats the first.
        var second = first;
        if (function.Argument is "Weight" or "SecondField")
        {
            if (!Sources.Any(s => s.Numeric && s.Source == request.SecondaryField))
                throw new ArgumentException("Choose a numeric database field for the second input.");
            second = Reference.Database(part.DatabaseFields.Resolve(request.SecondaryField));
        }
        else if (request.SecondaryField != null) throw new ArgumentException("This running total uses one field.");
        var summary = new NativeSummaryDefinition(name, function.Operation, request.Parameter ?? 0, first, second);
        resultType = ResultType(function.Operation, field.NativeType!);
        byte[] definition = summary.Encode(resultType);
        return Frame(128, [..definition, ..Trigger(request.Reset), ..Trigger(request.Evaluate), 0, 0]);

        byte[] Trigger(RunningTotalWhen? when)
        {
            if (when == null) return [0];
            if (when is { Group: null, Field: { } value } && Sources.Any(s => s.Source == value))
                return [1, ..Reference.Database(part.DatabaseFields.Resolve(value)).Encode()];
            if (when is { Field: null, Group: int group } && group is > 0 and <= ushort.MaxValue &&
                group <= layout.Groups.Count && layout.Groups[group - 1].Id == ":g" + (group - 1).ToString(CultureInfo.InvariantCulture))
                return [2, ..UInt16(group)];
            throw new ArgumentException("Choose one field or group from this report for each change condition.");
        }
    }

    internal byte[] Append(ReportDefinitionPart part, ReportLayout layout, NewRunningTotal request)
    {
        byte[] frame = Encode(part, layout, request, skipNameCheck: false, out _);
        return NativeFieldPool.Locate(part.Payload, part.Records)!.Append(NativeFieldPool.RunningTotal, frame);
    }

    // Match the converter's dataset identifier without introducing a dependency on the printing project.
    private static string PrintName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Item1";
        string key = new(name.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());
        return char.IsAsciiDigit(key[0]) ? "_" + key : key;
    }

    // Use the value type saved after printing. Crystal promotes database integers to
    // Number before calculating a running total. Only counts have an integer result.
    private static StorageType ResultType(byte operation, StorageType field) => operation switch
    {
        6 or 9 => new(4, 4, 4),
        4 or 5 or 15 or 16 or 17 or 18 when field.Type > 5 => field,
        0 or 1 or 3 or 8 or 12 or 13 or 14 when field.Type == 7 => new(7, 8, 8),
        _ => new(6, 8, 8)
    };
}

public sealed partial class ReportDocument
{
    public byte[] InsertRunningTotal(NewRunningTotal request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (part, layout) = WritableScope(request.Scope);
        var options = layout.RunningTotalOptions ??
            throw new ArgumentException("Choose a writable main report with declared database fields and supported running totals.");
        return WriteContents(part, ContentsCodec.Encode(options.Append(part, layout, request), part.Envelope));
    }

    /// <summary>Create, edit, rename or delete a running total field. An edit that changes nothing returns the original bytes.</summary>
    public byte[] SetRunningTotal(RunningTotalChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (part, layout) = WritableScope(change.Scope);
        var authoring = NativeRunningTotalAuthoring.Read(part, layout, layout.RunningTotalOptions,
            layout.RunningTotalDefinitions, layout.RunningTotals, layout.Groups);
        switch (change.Action)
        {
            case "Create":
                return InsertRunningTotal((change.Definition ?? throw new ArgumentException("Enter the running total definition.")) with { Scope = change.Scope });
            case "Edit":
                return authoring.Edit(change.Name ?? "", change.Definition ?? throw new ArgumentException("Enter the running total definition.")) is { } edited
                    ? WriteContents(part, ContentsCodec.Encode(edited, part.Envelope)) : (byte[])original.Clone();
            case "Rename":
                return authoring.Rename(change.Name ?? "", change.NewName ?? "") is { } renamed
                    ? WriteContents(part, ContentsCodec.Encode(renamed, part.Envelope)) : (byte[])original.Clone();
            case "Delete":
                return DeleteRunningTotal(part, layout, authoring, change);
            default:
                throw new ArgumentException("Choose Create, Edit, Rename or Delete for the running total field.");
        }
    }

    // Placed fields of an otherwise unused running total are deleted with it, matching parameters. Any formula/link use refuses with "Field is in use."
    private byte[] DeleteRunningTotal(ReportDefinitionPart part, ReportLayout layout, NativeRunningTotalAuthoring authoring, RunningTotalChange change)
    {
        string name = change.Name ?? "";
        if (authoring.Problem != null) throw new ArgumentException(authoring.Problem);
        if (!authoring.Items.Any(i => i.Native.Name.Equals(name, StringComparison.Ordinal)))
            throw new ArgumentException("Choose a running total field of this report.");
        var others = authoring.Uses(name).Where(u => !u.Placement).Select(u => u.Text).Distinct().ToArray();
        if (others.Length > 0) throw new ArgumentException("Field is in use. Used by: " + string.Join(", ", others) + ".");
        var placed = part.Controls.Where(c => ("#" + name).Equals(c.Reference, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (placed.Length == 0) return WriteContents(part, ContentsCodec.Encode(authoring.Delete(name), part.Envelope));
        if (placed.Any(c => !controls.TryGetValue(c.Id, out var obj) || !obj.CanDelete))
            throw new ArgumentException("RptStudio cannot delete a placed field of this running total. Delete it in SAP Crystal Reports first.");
        var current = this;
        foreach (var control in placed.OrderByDescending(c => c.Start))
            current = Open(current.DeleteControl(control.Id));
        var (remaining, remainingLayout) = current.WritableScope(change.Scope);
        var hooks = NativeConditions.CountUses(placed.SelectMany(c => c.FormatRecords(part.Records)).ToList());
        var kept = NativeConditions.CountUses(remaining.Records);
        var updated = NativeRunningTotalAuthoring.Read(remaining, remainingLayout, remainingLayout.RunningTotalOptions,
            remainingLayout.RunningTotalDefinitions, remainingLayout.RunningTotals, remainingLayout.Groups);
        return current.WriteContents(remaining, ContentsCodec.Encode(updated.Delete(name, hooks.Keys.Except(kept.Keys)), remaining.Envelope));
    }
}
