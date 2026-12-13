using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class Legacy85CorpusTests
{
    private static readonly string DirectoryName = Path.Combine(AppContext.BaseDirectory, "legacy85");

    // Captured independently by Crystal Reports for Visual Studio SP40.
    // evidence/R-011/sap/dumps/*-orig.json supplies the expected observations.
    // Regenerate with node tools/legacy85-expectations.cjs <inspection-directory>.
    [Fact]
    public void EveryOriginalMatchesTheArchivedCrystalInspection()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(DirectoryName, "manifest.json")));
        using var facts = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(DirectoryName, "expected.json")));
        var expected = facts.RootElement.EnumerateArray().ToDictionary(x => x.GetProperty("id").GetString()!);
        Assert.Equal(23, expected.Count);
        int areas = 0, sections = 0, objects = 0, cells = 0, sources = 0, tables = 0, columns = 0;
        int indexes = 0, links = 0, keys = 0, inferred = 0, acrossSources = 0;
        foreach (var entry in manifest.RootElement.GetProperty("reports").EnumerateArray())
        {
            string id = entry.GetProperty("id").GetString()!;
            string file = Path.Combine(DirectoryName, id + ".rpt");
            Assert.True(File.Exists(file), "Run node tools/get-legacy85-fixtures.cjs before building the tests.");
            var bytes = File.ReadAllBytes(file);
            Assert.Equal(entry.GetProperty("sha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Assert.True(expected.Remove(id, out var reference));
            using var stream = new MemoryStream(bytes, writable: false);
            using var root = RootStorage.Open(stream);
            using var contents = root.OpenStream("Contents");
            byte[] archive = new byte[contents.Length];
            contents.ReadExactly(archive);
            var encoding = LegacyArchive.ArchiveEncoding(root);
            var layout = LegacyGrammar.Read(archive, encoding);
            Assert.Equal(archive.Length, layout.EndOffset);
            Assert.True(LegacyLayoutReader.EmptySectionStreams(root));
            var db = Assert.IsType<LegacyDatabase>(LegacyLayoutReader.Database(root, encoding));
            Assert.Equal(31, db.Tags.Select(t => t.Number).Distinct().Count());
            VerifyFacts(reference, layout, db);

            var document = ReportDocument.Open(bytes);
            var summary = Assert.IsType<LegacyLayout>(document.Layout.LegacyArchive?.Layout);
            Assert.Null(summary.Problem);
            Assert.Equal((reference.GetProperty("areas").GetInt32(),
                reference.GetProperty("sections").GetInt32(), reference.GetProperty("objects").GetInt32()),
                (summary.Areas, summary.Sections, summary.Objects));
            Assert.Empty(document.Layout.Sections);
            Assert.Equal(bytes, document.SaveDesign(new()));
            Assert.Throws<ArgumentException>(() => document.SaveDesign(new() { Labels = { [":0"] = "Edit" } }));

            areas += summary.Areas;
            sections += summary.Sections;
            objects += summary.Objects;
            cells += layout.CellObjects.Count;
            sources += db.SourceCount;
            tables += db.Tables.Length;
            columns += db.Tables.Sum(t => t.Columns.Length);
            indexes += db.Tables.Sum(t => t.FieldIndexes.Length);
            links += db.Links.Length;
            keys += db.Links.Sum(l => l.Keys.Length);
            inferred += db.Links.Sum(l => l.Keys.Count(k => k.Inferred));
            acrossSources += db.Links.Count(l => l.AcrossSources);
        }
        Assert.Empty(expected);
        Assert.Equal((189, 189, 703, 10), (areas, sections, objects, cells));
        Assert.Equal((34, 83, 3301, 3187), (sources, tables, columns, indexes));
        Assert.Equal((60, 65, 2, 17), (links, keys, inferred, acrossSources));
    }

    private static void VerifyFacts(JsonElement expected, LegacyModel m, LegacyDatabase db)
    {
        void Match(string key, string value) => Assert.True(expected.GetProperty(key).GetString() == value,
            expected.GetProperty("id").GetString() + " differs from Crystal in " + key);
        var bands = new List<string>();
        var heights = new List<string>();
        var objects = new List<string>();
        foreach (var a in m.Areas)
        {
            int kind = (a.Kind, a.Header) switch
            {
                (2, true) => 1, (1, true) => 2, (3, true) => 3, (4, true) => 4,
                (3, false) => 5, (1, false) => 7, (2, false) => 8, _ => throw new InvalidDataException()
            };
            // Crystal numbers group footers from the innermost group out.
            int number = kind == 5 ? m.Groups.Count - a.Group : a.Group + 1;
            string area = kind + "." + number;
            bands.Add(Line(area, Band(a.Format), Flags(a.Format.Options[3] == 0)));
            foreach (int sectionId in a.Sections)
            {
                var s = m.Sections.Single(x => x.Id == sectionId);
                string section = area + "." + s.Number;
                heights.Add(Line(section, s.Height, Band(s.Format), Flags(s.Format.Options[7] != 0, s.Format.Options[10] != 0),
                    s.Format.Background));
                foreach (int id in s.Objects) objects.Add(ObjectLine(section, m.Objects.Single(o => o.Id == id)));
            }
        }
        Match("bands", Digest(bands));
        Match("heights", Digest(heights));
        Match("placements", Digest(objects));
        Match("tables", Digest(db.Tables.Select(t => Line(Hash(t.Alias), Hash(t.Name)))));
        Match("columns", Digest(db.Tables.SelectMany(t => t.Columns.Select(c =>
            Line(Hash(t.Alias), Hash(c.Name), c.Type, c.Type == 13 ? -1 : c.ByteLength)))));
        Match("links", Digest(db.Links.Select(l => Line(Hash(l.From), Hash(l.To),
            l.AppearsLeftOuter ? "LeftOuter" : "Equal", string.Join('|', l.Keys.Select(k => Hash(k.From) + "=" + Hash(k.To)))))));
        Match("formulas", Digest(m.Fields.Values.Where(f => f.Kind == MfcClass.RDFormulaFieldDefinition && f.Operation == 0)
            .Select(f => Line(Hash(f.Name), Hash(f.Source!)))));
        Match("parameters", Digest(m.Fields.Values.Where(f => f.Kind == MfcClass.RDPromptingVarFieldDefinition)
            .Select(f => Hash(f.Name))));
        string Field(int id) => Hash("{" + m.Fields[id].Source + "}");
        Match("groups", Digest(m.Groups.Values.Select(g => Line(g.Index, Field(g.Field), g.Order))));
        Match("sorts", Digest(m.Groups.Values.Select(g => Field(g.Field)).Concat(m.Sorts.Select(s => Field(s.Field)))));
        Match("recordSelection", Selection(m.Fields[m.SelectionFormulas[0]].Source!));
        Match("groupSelection", Hash(m.Fields[m.SelectionFormulas[1]].Source!));
    }

    private static string ObjectLine(string section, LegacyObject o)
    {
        var p = o.Placement;
        var f = o.DisplayFormat;
        var b = o.Border;
        string line = Line(section, o.Kind, p.Left, p.Top, p.Width, p.Height, f.Alignment, f.VerticalAlignment,
            Flags(f.Suppressed, f.KeepTogether, f.CloseAtPageBreak, f.Grow),
            b.Left, b.Right, b.Top, b.Bottom, Flags(b.Tight, b.Shadow), b.Background);
        if (o.FieldFormat is { } format)
            line += "|" + Line(Flags(format.SystemDefaults), format.Currency);
        foreach (var paragraph in o.Paragraphs)
        {
            line += "|P|" + paragraph.Alignment;
            foreach (var item in paragraph.Elements) line += "|" + (item.Text == null ? "F" : Hash(item.Text));
        }
        return line;
    }

    private static string Band(LegacyBandFormat f) => Flags(f.Suppressed, f.NewPageBefore,
        f.NewPageAfter, f.KeepTogether, f.ResetPageNumber, f.PrintAtBottom);
    private static string Flags(params bool[] flags) => string.Concat(flags.Select(b => b ? "1" : "0"));
    private static string Line(params object[] values) =>
        string.Join('|', values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string Digest(IEnumerable<string> lines) => Hash(string.Join('\n', lines.Order(StringComparer.Ordinal)));

    private static string Selection(string source)
    {
        // For a conjunction of field equalities compare all operands in order.
        // Other formulas must match literally.
        var text = source.Replace("(", "").Replace(")", "").Trim();
        if (!Regex.IsMatch(text, @"^\{[^{}()]+\}\s*=\s*\{[^{}()]+\}(?:\s+and\s+\{[^{}()]+\}\s*=\s*\{[^{}()]+\})+$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
            return Hash(source);
        return Hash("and:" + string.Concat(Regex.Matches(text, @"\{[^{}()]+\}").Select(m => m.Value)));
    }
}
