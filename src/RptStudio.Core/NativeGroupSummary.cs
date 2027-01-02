using System.Buffers.Binary;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>A summary for the footer of one group. <see cref="Parameter"/> is the N of a ranked calculation or the P
/// of a percentile. With <see cref="WholeReport"/> the report footer receives the total over every record instead; the
/// group then only names the report or subreport. <see cref="PercentageOf"/> shows the value as a percentage of the same
/// calculation for a group outside this one, by its identifier, or for the whole report, by <see cref="Report"/>.
/// <see cref="SecondaryField"/> is the weight field of a weighted average.</summary>
public sealed record NewGroupSummary(string GroupId, string Field, string Function, int? Parameter = null, bool WholeReport = false,
    string? PercentageOf = null, string? SecondaryField = null)
{
    public const string Report = "Report";
}
public sealed record SummarySource(string Source, bool Numeric)
{
    /// <summary>Whether a group can show its first and last value: a text, date or date-time field.</summary>
    public bool TextOrDate { get; init; }
    internal NativeSummaryDefinition.Reference? Formula { get; init; }
    public bool RankedOnly => Formula != null;
}

public sealed record GroupSummaryFunction(string Name, string Label, bool NumericOnly, string? Argument = null)
{
    internal byte Operation { get; init; }
    internal string Prefix { get; init; } = Name;
    /// <summary>Whether a group can show it as a percentage of a larger group or the report. Every percentage in the
    /// reports that Crystal saved is one of a sum.</summary>
    public bool CanBePercentage { get; init; }
    /// <summary>Whether it also takes a text, date or date-time field.</summary>
    public bool TextAndDates { get; init; }
    public bool Ranked => Operation is >= 13 and <= 18;
    internal bool Takes(SummarySource source) => source.RankedOnly ? Ranked : source.Numeric || !NumericOnly || TextAndDates && source.TextOrDate;

    internal static readonly GroupSummaryFunction Sum = new("Sum", "Sum", true) { CanBePercentage = true };
    internal static readonly GroupSummaryFunction[] All = [
        Sum,
        new("Average", "Average", true) { Operation = 1, Prefix = "Avg" },
        new("Count", "Count", false) { Operation = 6 },
        new("Minimum", "Minimum", true) { Operation = 5, Prefix = "Min", TextAndDates = true },
        new("Maximum", "Maximum", true) { Operation = 4, Prefix = "Max", TextAndDates = true },
        new("DistinctCount", "Distinct count", false) { Operation = 9 },
        new("StandardDeviation", "Sample standard deviation", true) { Operation = 3, Prefix = "StdDev" },
        new("Variance", "Sample variance", true) { Operation = 2 },
        new("PopulationStandardDeviation", "Population standard deviation", true) { Operation = 8, Prefix = "PopStdDev" },
        new("PopulationVariance", "Population variance", true) { Operation = 7, Prefix = "PopVar" },
        // The legacy converter names these operations by their prefix; their stored captions come from Caption.
        new("Median", "Median", true) { Operation = 13 },
        new("Percentile", "Percentile", true, "Percentile") { Operation = 14 },
        new("NthLargest", "Nth largest", true, "Rank") { Operation = 15, Prefix = "Nth Largest" },
        new("NthSmallest", "Nth smallest", true, "Rank") { Operation = 16, Prefix = "Nth Smallest" },
        new("Mode", "Mode", true) { Operation = 17 },
        new("NthMostFrequent", "Nth most frequent", true, "Rank") { Operation = 18, Prefix = "Nth Most Frequent" },
        new("WeightedAverage", "Weighted average", true, "Weight") { Operation = 12, Prefix = "Weighted avg" }
    ];

    // Crystal ends a cross-tab's Nth largest caption with a space. The parser reads that space into the field name
    // and then leaves the number without its format, so a group summary is written without it.
    internal string Caption(string source, int parameter, string? weight = null) =>
        weight != null ? $"{Prefix} of {source} with {weight}" :
        Operation >= 13 ? CrossTabCalculation.Find(Operation)!.Caption(source, parameter).TrimEnd() : Prefix + " of " + source;

    internal int Check(int? parameter) => Argument switch
    {
        "Percentile" => parameter is >= 0 and <= 100 ? parameter.Value : throw new ArgumentException("Enter a percentile from 0 to 100."),
        "Rank" => parameter is >= 1 and <= ushort.MaxValue ? parameter.Value : throw new ArgumentException("Enter a rank from 1 to 65535."),
        _ => parameter == null ? 0 : throw new ArgumentException("Only a rank or a percentile takes a number.")
    };
}

// Native groups refer to summary definitions through field pool 2. Append new
// definitions after its final slot to preserve every existing field reference.
internal sealed class NativeGroupSummary(int countOffset, int appendOffset, TslvRecord[] definitions, SummarySource[] sources)
{
    internal SummarySource[] Sources { get; } = sources;
    internal GroupSummaryFunction[] Functions { get; } = GroupSummaryFunction.All
        .Where(f => sources.Any(f.Takes)).ToArray();

    internal static NativeGroupSummary? Read(ReportDefinitionPart part, ReportDefinition report)
    {
        var records = part.Records;
        int at = records.FindIndex(r => r.Tag == 111);
        if (at < 0 || records.Count(r => r.Tag == 111) != 1) return null;
        var manager = records[at];
        if (manager.Schema != 0x700 || part.Payload[manager.StreamOffset] != 0xf8 ||
            !NativeDatabaseFields.Nested(manager.Data, 110, out var census) || census.Length != 20) return null;
        int Word(int offset) => BinaryPrimitives.ReadUInt16BigEndian(census.AsSpan(offset));
        int first = at + 1;
        foreach (var (tag, count) in new[] { (115, Word(2)), (119, Word(4)), (120, Word(6)) })
        {
            if (first + count >= records.Count || records.GetRange(first, count).Any(r => r.Tag != tag)) return null;
            first += count;
        }
        int countSummaries = Word(8), end = first + countSummaries;
        if (end >= records.Count) return null;
        var definitions = records.GetRange(first, countSummaries).ToArray();
        int managerEnd = records.FindIndex(end, r => r.Tag == 112);
        if (managerEnd < 0 || definitions.Any(r => r.Tag != 127 || r.Schema != 0x700 || part.Payload[r.StreamOffset] != 0xf8) ||
            records.GetRange(end, managerEnd - end).Any(r => r.Tag == 127)) return null;
        var sources = part.DatabaseFields.Declared.Where(f => f.Source.IndexOfAny(['{', '}', '\r', '\n']) < 0)
            .Select(f => new SummarySource(f.Source, f.NativeType is { Type: 4, Width: 4, ByteLength: 4 } or { Type: 6, Width: 8, ByteLength: 8 })
                { TextOrDate = f.NativeType is { IsTextOrDate: true } })
            .OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase)
            .Concat(FormulaSources()).ToArray();
        return sources.Length == 0 ? null : new(manager.StreamOffset + 24, records[end].StreamOffset, definitions, sources);

        IEnumerable<SummarySource> FormulaSources()
        {
            // Use the same record-time Number formulas as group keys, with the local field-manager slot.
            // Print also needs the name to identify just one formula after punctuation becomes underscores.
            if (Word(4) == 0 || records.GetRange(end, managerEnd - end).Any(r => r.Tag == 119)) return [];
            var fields = part.GroupInsertion?.FormulaFields ??
                NativeGroupInsertion.FormulaGroups(part, report, at + 1 + Word(2), Word(4));
            var names = report.Fields.OfType<FormulaField>().ToLookup(f => NativeCrossTabLayout.PrintName(f.Name.TrimStart('@')),
                StringComparer.OrdinalIgnoreCase);
            return fields.Where(f => PrintedSummary.PrintReads(f.Source) && TextRecord.IsSupported(f.Source) &&
                    names[NativeCrossTabLayout.PrintName(f.Source[1..])].Count() == 1)
                .OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase)
                .Select(f => new SummarySource(f.Source, true) { Formula = new(f.Source, f.Pool, f.Slot) });
        }
    }

    internal bool CanPlace(NativeSection section) => appendOffset < section.Header;

    /// <summary>Add a summary to a footer. <paramref name="shareOf"/> is the number of the group whose total a
    /// percentage divides by, 0 the whole report.</summary>
    internal byte[] Insert(ReportDefinitionPart part, ReportLayout layout, (int Level, int FooterSection) group, NewGroupSummary request, int? shareOf)
    {
        var function = GroupSummaryFunction.All.FirstOrDefault(f => f.Name == request.Function);
        if (function == null && CrossTabCalculation.TwoFieldName(request.Function) is { } missing)
            throw new ArgumentException($"RptStudio cannot add {missing} to a group or report footer: no report saved by Crystal has one placed there. Use a running total instead.");
        var source = Sources.SingleOrDefault(s => s.Source == request.Field);
        if (function is { TextAndDates: true } && source is { RankedOnly: false } && !function.Takes(source))
            throw new ArgumentException($"RptStudio adds a {function.Name.ToLowerInvariant()} only for a number, text, date or date-time field: no report saved by Crystal shows how a group stores one of {source.Source}'s type.");
        if (function == null || source == null || !function.Takes(source))
            throw new ArgumentException("Choose a supported summary function and a compatible report field.");
        if (shareOf != null && !function.CanBePercentage)
            throw new ArgumentException($"RptStudio adds a percentage only of a sum: no report saved by Crystal shows how a percentage of the {function.Label.ToLowerInvariant()} is stored.");
        var weight = Sources.SingleOrDefault(s => s.Source == request.SecondaryField);
        if (function.Argument == "Weight" ? weight is not { Numeric: true, RankedOnly: false } : request.SecondaryField != null)
            throw new ArgumentException(function.Argument == "Weight" ? "Choose a number field for the weight." : "Only a weighted average takes a second field.");
        if (shareOf != null || weight != null || !source.Numeric && function.TextAndDates)
            foreach (string used in new[] { source, weight }.OfType<SummarySource>().Select(s => s.Source))
            {
                string kind = shareOf != null ? "percentage" : weight != null ? "weighted average" : function.Name.ToLowerInvariant();
                if (!PrintedSummary.PrintReads(used))
                    throw new ArgumentException($"RptStudio cannot calculate this {kind}: it does not print a field name such as {used}.");
                // Print can read "Net-Amount" and "Net_Amount" as the same field.
                string column = used[(used.IndexOf('.') + 1)..], printed = NativeCrossTabLayout.PrintName(column);
                if (part.DatabaseFields.Columns.FirstOrDefault(c => !c.Equals(column, StringComparison.OrdinalIgnoreCase) &&
                    NativeCrossTabLayout.PrintName(c).Equals(printed, StringComparison.OrdinalIgnoreCase)) is { } twin)
                    throw new ArgumentException($"RptStudio cannot calculate this {kind}: {used} and the column {twin} print under the same name.");
            }
        int parameter = function.Check(request.Parameter);
        var added = new List<byte[]>();
        int slot;
        if (source.Formula is { } formula)
            slot = Slot(NativeGroupRecords.Summary(formula, group.Level, function, parameter));
        else
        {
            var measure = part.DatabaseFields.Resolve(source.Source);
            // Crystal stores the total that a percentage divides by as a summary of its own, before the percentage.
            if (shareOf is int divisor) Slot(NativeGroupRecords.Summary(measure, divisor - 1, function));
            slot = Slot(NativeGroupRecords.Summary(measure, group.Level, function, parameter, shareOf,
                weight == null ? null : part.DatabaseFields.Resolve(weight.Source)));
        }
        var footer = layout.Sections[group.FooterSection];
        var section = part.WritableSections[footer.FileIndex];
        var objects = footer.Objects.Where(o => o.GridId == null).ToArray();
        long top = objects.Length == 0 ? 0 : objects.Max(o => (long)o.Bounds.Top + o.Bounds.Height) + 60;
        if (top > short.MaxValue) throw new ArgumentException("Move a control upwards to make room for the summary in this footer.");
        var names = layout.Sections.SelectMany(s => s.Objects).Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int n = 1;
        string name;
        do { name = FormattableString.Invariant($"GroupSummary{n++}"); } while (names.Contains(name));
        var placement = new NewControl(part.Scope, group.FooterSection, "Field", name,
            new(0, (int)top, Math.Clamp(layout.WidthTwips, 1, 3600), 240));
        string caption = (shareOf == null ? "" : "Percentage of ") + function.Caption(source.Source, parameter, weight?.Source);
        var bytes = section.InsertPayload(part, placement, new(caption, slot), 2, percentage: shareOf != null);
        if (added.Count > 0)
        {
            if (bytes.Length + added.Sum(d => (long)d.Length) > ContentsCodec.MaxPayloadSize)
                throw new InvalidDataException("The summary exceeds the report design size limit.");
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(countOffset), (ushort)((definitions.Length + added.Count) ^ 0x0101));
            bytes = [..bytes.AsSpan(0, appendOffset), ..added.SelectMany(d => d), ..bytes.AsSpan(appendOffset)];
        }
        TextRecord.ValidateFrames(bytes);
        return ContentsCodec.Encode(bytes, part.Envelope);

        // The slot of an equal definition that the report already has, or of a new one after the last.
        int Slot(byte[] definition)
        {
            int existing = Array.FindIndex(definitions, r => part.Payload.AsSpan(r.StreamOffset, 8 + r.Data.Length).SequenceEqual(definition));
            if (existing >= 0) return existing;
            if (definitions.Length + added.Count >= ushort.MaxValue) throw new ArgumentException("The summary field pool is full.");
            added.Add(definition);
            return definitions.Length + added.Count - 1;
        }
    }
}
