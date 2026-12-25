using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Sections;
using OpenMcdf;

namespace RptStudio.Core;

/// <summary>What the report file's summary information says about the file itself. A text that is damaged is null.</summary>
internal sealed record SummaryInformation(string? Title, string? Author, string? Comments, DateTime? Created)
{
    /// <summary>The properties of a report, or null for a file without them.</summary>
    internal static SummaryInformation? Read(Storage root) => SummaryInfoParser.Read(root) switch
    {
        null => new(null, null, null, null),
        [] => null,
        var data => new(SummaryInfoParser.Text(data, SummaryInfoParser.Title), SummaryInfoParser.Text(data, SummaryInfoParser.Author),
            SummaryInfoParser.Text(data, SummaryInfoParser.Comments), CreationTime(data))
    };

    // Property 12 is the creation time in UTC. Zero means that nothing set it. Crystal shows the local date.
    private static DateTime? CreationTime(ReadOnlySpan<byte> data)
    {
        if (SummaryInfoParser.Property(data, 12, 64, 8) is not { Length: 8 } value) return null; // VT_FILETIME
        long ticks = BinaryPrimitives.ReadInt64LittleEndian(value);
        return ticks <= 0 || ticks > DateTime.MaxValue.ToFileTimeUtc() ? null : DateTime.FromFileTimeUtc(ticks).ToLocalTime();
    }
}
