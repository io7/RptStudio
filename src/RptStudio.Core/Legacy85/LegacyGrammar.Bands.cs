using static RptStudio.Core.Legacy85.MfcArchive;
using static RptStudio.Core.Legacy85.MfcClass;

namespace RptStudio.Core.Legacy85;

internal sealed partial class LegacyGrammar
{
    private static bool IsPair(MfcClass type) => type is RDPageAreaPair or RDReportAreaPair or RDGroupAreaPair or RDDetailArea;
    private static bool IsSection(MfcClass type) => type is RDPageHeaderSection or RDPageFooterSection
        or RDReportHeaderSection or RDReportFooterSection or RDGroupHeaderSection or RDGroupFooterSection or RDDetailSection;

    private void Pair(MfcClass type)
    {
        input.Version();
        Back(root);
        input.Version();
        int kind = type switch
        {
            RDPageAreaPair => 1, RDReportAreaPair => 2, RDGroupAreaPair => 3, RDDetailArea => 4,
            _ => throw Invalid()
        };
        input.Expect(kind);
        int group = input.Word();
        int header = Read(RDArea), footer = Read(RDArea);
        pairs.Add(owner, (kind, group, header, footer));
        if (type == RDDetailArea) return;
        input.Version();
        if (type != RDGroupAreaPair) return;
        Unknown(4);
        input.Version();
        int field = Read(IsField), condition = input.Word();
        int dir1 = input.Word(), dir2 = input.Word();
        Back(owner);
        Unknown(2);
        input.CString();
        Unknown(4);
        input.CString();
        int name = Read(RDGroupNameFieldDefinition);
        int formula = Read(RDFormulaFieldDefinition);
        model.Groups.Add(owner, new(group, field, condition, name, formula, dir1, dir2));
    }

    private LegacyBandFormat BandFormat()
    {
        input.Version(1);
        int kind = input.Word();
        int[] options = input.Words(11);
        Check(options.All(value => value is 0 or 1));
        uint color = unchecked((uint)input.Int());
        Unknown(2);
        input.Version();
        input.CheckZero(20);
        return new(kind, options, color);
    }

    private void Area()
    {
        input.Version();
        input.Version();
        var format = BandFormat();
        int pair = Read(IsPair);
        input.Version();
        input.Expect(format.Kind);
        int group = input.Word();
        input.Version();
        int side = input.Word();
        Check(side is 0 or 1);
        int[] sections = ListOf(IsSection);
        input.CheckZero(4);
        model.Areas.Add(new(owner, pair, format.Kind, group, side == 1, format, sections));
    }

    private void Section(MfcClass type)
    {
        input.Version();
        int area = Read(RDArea);
        input.Version();
        int kind = input.Word(), group = input.Word();
        input.Version();
        bool header = type is RDPageHeaderSection or RDReportHeaderSection or RDGroupHeaderSection or RDDetailSection;
        input.Expect(header ? 1 : 0);
        Check(kind == (type switch
        {
            RDPageHeaderSection or RDPageFooterSection => 1,
            RDReportHeaderSection or RDReportFooterSection => 2,
            RDGroupHeaderSection or RDGroupFooterSection => 3,
            RDDetailSection => 4,
            _ => throw Invalid()
        }));
        input.Version();
        int number = input.Word(), height = input.Int();
        Check(height >= 0);
        Unknown(2);
        input.Version();
        var format = BandFormat();
        Check(format.Kind == kind);
        int[] objects = ListOf(IsObject);
        input.Version();
        model.Sections.Add(new(owner, area, kind, group, header, number, height, format, objects));
    }

    private static void Unique(IEnumerable<int> ids, IEnumerable<int> expected)
    {
        var missing = new HashSet<int>(expected);
        foreach (int id in ids) Check(missing.Remove(id));
        Check(missing.Count == 0);
    }

    // Validate in both directions once all inline references are complete.
    // A cross-tab can introduce its own report footer from inside a summary.
    private void Validate()
    {
        foreach (int kind in new[] { 1, 2, 4 }) Check(pairs.Values.Count(p => p.Kind == kind) == 1);
        Check(model.Sections.Any(s => s.Kind == 4));
        var areas = model.Areas.ToDictionary(a => a.Id);
        var sections = model.Sections.ToDictionary(s => s.Id);
        var objects = model.Objects.ToDictionary(o => o.Id);
        Unique(pairs.Values.SelectMany(p => new[] { p.Header, p.Footer }), areas.Keys);
        Unique(model.SectionOrder, sections.Keys);
        Unique(model.Areas.SelectMany(a => a.Sections), sections.Keys);
        Unique(model.Sections.SelectMany(s => s.Objects), objects.Keys);
        foreach (var area in model.Areas)
        {
            var pair = pairs[area.Pair];
            Check(area.Group == pair.Group && area.Kind == pair.Kind);
            Check((area.Header ? pair.Header : pair.Footer) == area.Id);
            for (int i = 0; i < area.Sections.Length; i++)
            {
                var section = sections[area.Sections[i]];
                Check(section.Area == area.Id && section.Group == area.Group && section.Kind == area.Kind &&
                    section.Header == area.Header && section.Number == i);
                foreach (int id in section.Objects) Check(objects[id].Placement.Section == section.Id);
            }
        }
        // The unused second half of the detail pair has no visible Crystal area.
        model.Areas.RemoveAll(a => a.Kind == 4 && !a.Header && a.Sections.Length == 0);
    }
}
