using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Printing;

// The converter writes a group header or footer as a row of cells in the columns of Details when it finds a cell for each
// object, and a report footer without a field as one joined text at the left margin. Both lose the stored places. It also
// has a way that keeps them, for bands that hold a line or a field. A hidden object of that kind in every such band sends
// them all that way. The converter does not write the hidden object itself. Some parts of the print convert the report a
// second time and find an object by the name it got the first time, so every conversion of a whole report has these objects.
internal sealed partial class PrintBandPlaces : IDisposable
{
    private readonly List<(Section Band, ReportObject Item)> added = [];
    private readonly List<(ReportObject Item, string Name)> renamed = [];
    // The names of the renamed objects in the last conversion. Some steps put a copy in the place of a text while the
    // converter runs, so the stored name and place find it.
    private static readonly ConditionalWeakTable<ReportDefinition, Dictionary<(string, ObjectBounds), string>> printed = new();

    private static readonly ConditionalWeakTable<Section, object> measured = new();
    internal static void MeasureCells(Section section) => measured.GetOrCreateValue(section);

    internal PrintBandPlaces(ReportDefinition report)
    {
        foreach (var definition in PrintData.Descendants(report).Select(s => s.Report).OfType<ReportDefinition>().Prepend(report).Distinct())
        {
            // A report that reads no table has no table for its bands. They stand at their places already.
            if (!definition.Fields.OfType<DatabaseField>().Any()) continue;
            var bands = new List<Section>();
            string mark = Mark(definition);
            foreach (var (index, band) in definition.Sections.Index())
            {
                // Nothing in a suppressed band prints. A placed one can still move the page's end, with Print at Bottom of Page.
                if (NeverPrints(band)) continue;
                bool room = KeepsRoom(definition, band);
                if (band.Objects.Count == 0 && !room) continue;
                // The hidden object starts where the first one does: the table begins at the leftmost object of its bands.
                var corner = new ObjectBounds((room ? definition.Sections.SelectMany(s => s.Objects) : band.Objects).Min(o => o.Bounds.Left), 0, 0, 0);
                ReportObject? marker = band.Type switch
                {
                    SectionType.Details when OverlappingColumns(band, definition) => new LineObject { Bounds = corner, SuppressOverride = true },
                    SectionType.GroupHeader or SectionType.GroupFooter => new LineObject { Bounds = corner, SuppressOverride = true },
                    SectionType.ReportFooter => new FieldObject { FieldName = "Page Number", Bounds = corner, SuppressOverride = true },
                    _ => null
                };
                if (marker == null) continue;
                bands.Add(band);
                // A placed band in which nothing is written stops the print. For a band with suppressed objects alone the
                // converter writes boxes with names that it counts, and a formula that prints in one conversion only would
                // change the names of all later objects. An empty text with a name of its own keeps such bands. The frame of a
                // subreport can cut the other objects off, so one that is not written is reason enough.
                if (band.Objects.All(o => o.SuppressOverride == true) || band.Objects.Any(o => o.SuppressOverride != true && NotWritten(o)))
                    Add(band, new TextObject { Name = mark + index, Bounds = corner with { Width = 1, Height = 1 } });
                Add(band, marker);
            }
            NameApart(definition, bands);
        }
    }

    private static bool NeverPrints(Section band) => band.Suppress && band.SuppressFormula == null;

    // A column ends at the next field's left edge. A fixed one-line field in a single
    // Details section can extend past it. A growing field or one in a grid shared by
    // several sections wraps and aligns within that shortened width.
    private static bool OverlappingColumns(Section band, ReportDefinition report)
    {
        if (band.Objects.Count < 2 || measured.TryGetValue(band, out _) ||
            !band.Objects.All(o => o is FieldObject { SuppressOverride: null })) return false;
        // Without section Keep Together a positioned row can grow past the bottom
        // of the sheet. The grid measures its cells before placing the record.
        if (!band.KeepTogether && band.Objects.Any(o => o.Format.CanGrow)) return false;
        bool shared = report.Sections.Any(s => s.Type == SectionType.Details && s != band);
        int right = int.MinValue;
        foreach (var field in band.Objects.OrderBy(o => o.Bounds.Left))
        {
            if (field.Bounds.Left < right) return true;
            if (shared || field.Format.CanGrow) right = field.Bounds.Left + field.Bounds.Width;
        }
        return false;
    }

    /// <summary>The name of the empty text in a band. A print definition with this name has a row for the band.</summary>
    internal static string EmptyText(ReportDefinition definition, Section band) => Mark(definition) + definition.Sections.IndexOf(band);

    // No object of the report has a name that starts like this.
    private static string Mark(ReportDefinition definition)
    {
        string mark = "RptStudioBand";
        while (definition.Sections.SelectMany(s => s.Objects).Any(o => RdlConverter.SubreportRdlName("", o.Name).StartsWith(mark, StringComparison.OrdinalIgnoreCase))) mark += "_";
        return mark;
    }

    // The converter leaves an empty report footer out, and the footers below it with objects would print too high.
    // SubreportCompanions adds the room of the empty footers below them in a subreport.
    private static bool KeepsRoom(ReportDefinition definition, Section band) =>
        band is { Type: SectionType.ReportFooter, Objects.Count: 0, HeightTwips: > 0, SuppressBlank: false, Underlay: false, PrintAtBottomOfPage: false } &&
        !NeverPrints(band) && definition.Fields.OfType<DatabaseField>().Any() &&
        definition.Sections.SkipWhile(s => s != band).Any(s => s.Type == SectionType.ReportFooter && s.Objects.Count > 0 && !NeverPrints(s));

    // The converter leaves out a picture or subreport that could not be read, and a grid without a row or column field.
    // It does write a grid without a row field that stacks its summaries. An empty text beside that one changes nothing.
    private static bool NotWritten(ReportObject item) => item is ImageObject { Source: ImageSourceKind.Embedded, ImageData: null }
        or SubreportObject { Report: null } or CrossTabObject { Cells.Count: 0 } or CrossTabObject { ColumnGroupFields.Count: 0 }
        or CrossTabObject { RowGroupFields.Count: 0 };

    private void Add(Section band, ReportObject item)
    {
        band.Objects.Add(item);
        added.Add((band, item));
    }

    // A cell gets a name from the converter, a placed object keeps its own. "Total-A" and "Total_A" become one name, and a
    // formula could print in both. And the names of the converter have a meaning: "_NoRows" is the copy of an object for a
    // print without records. Only fields and texts get another name: later steps find a picture, chart or grid by its own.
    // The steps that find a text ask for its name here.
    private void NameApart(ReportDefinition definition, List<Section> bands)
    {
        static string Key(string name) => RdlConverter.SubreportRdlName("", name);
        var objects = definition.Sections.SelectMany(s => s.Objects).Where(o => o.Name.Length > 0).ToArray();
        var free = bands.SelectMany(b => b.Objects).Where(o => o is FieldObject or TextObject && o.Name.Length > 0).ToArray();
        var all = objects.Select(o => Key(o.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var taken = objects.Except(free).Select(o => Key(o.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = printed.GetOrCreateValue(definition);
        names.Clear();
        foreach (var item in free)
        {
            string key = Key(item.Name);
            if (!ConverterName().IsMatch(key) && taken.Add(key)) continue;
            string name;
            int n = 1;
            // The converter adds to the name for each line of a text in several fonts.
            do name = $"{key}_Placed{++n}"; while (all.Any(k => k.StartsWith(name, StringComparison.OrdinalIgnoreCase)));
            all.Add(name);
            renamed.Add((item, item.Name));
            names[(item.Name, item.Bounds)] = name;
            Name(item) = name;
        }
    }

    /// <summary>The name of an object in the print definition of the last conversion.</summary>
    internal static string PrintName(ReportDefinition definition, string stored, ObjectBounds bounds) =>
        printed.TryGetValue(definition, out var names) && names.TryGetValue((stored, bounds), out var name) ? name : RdlConverter.SubreportRdlName("", stored);

    [GeneratedRegex(@"_NoRows$|^(Textbox|Rectangle)_\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConverterName();

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Name>k__BackingField")]
    private static extern ref string Name(ReportObject item);

    public void Dispose()
    {
        foreach (var (band, item) in added) band.Objects.Remove(item);
        foreach (var (item, name) in renamed) Name(item) = name;
    }
}
