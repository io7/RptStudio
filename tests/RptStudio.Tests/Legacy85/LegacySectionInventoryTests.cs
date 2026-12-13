using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenMcdf;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class LegacySectionInventoryTests
{
    private static readonly string CorpusDirectory = Path.Combine(AppContext.BaseDirectory, "legacy85");

    // Ordered section-inventory digests (Id|Label|Objects|HeightTwips per line)
    // derived independently from the archived Crystal SP40 inspections of the 23 MIT reports.
    private static readonly IReadOnlyDictionary<string, (int Sections, int Objects, string Digest)> ExpectedCorpus =
        new Dictionary<string, (int, int, string)>(StringComparer.Ordinal)
        {
            ["GR01"] = (7, 12, "1fa75d4b9d0e1e633c81b0a2bc07da2289148f037604c495baca93da06e00c03"),
            ["GR02"] = (7, 12, "cc6a562d3701ae6ac37ddd0eef6a23a2e23c88ee8728c77c3a8f56ca99d668e4"),
            ["GR03"] = (7, 12, "0f8db4a2a04258f3b85ecb360570f7c6ba940fadc3957bc5d25dde136a45dee6"),
            ["IN01"] = (7, 24, "984fde897f5c1c410995dd3fbfb9dba98f83e7ec5c9a79f41ccbfd43714fd024"),
            ["NF01"] = (5, 30, "c9aea3d05f03ea06e0800958a9c3638300cc6c90be9ffc4174cb6a3288d02c22"),
            ["NF02"] = (7, 30, "0c976d51a6b6c557e685322db2a852908b65a65009f34f57aea6c2681d6167ff"),
            ["NF03"] = (5, 27, "378af6898c7e91f963253328a8b0d8e2e57d17d9c7c8adbd8eb97b6f5adc48a2"),
            ["NF04"] = (5, 15, "dfc146e41312723c87dd2c802685b56ef7cfc715c22c056d4994fc69aabc460f"),
            ["OR07"] = (9, 29, "14c08f099ad3aaffd91ac9f0dbb5ffde72a00b062ddc4fc73295529847a85ef1"),
            ["OR08"] = (9, 28, "150883105fff76a91c2b6acc43c6590d7f032adcb7695e7339a8768515595c04"),
            ["OR09"] = (11, 25, "e754eb2b42048dd17bf88e0570dca28482fcfe75e4bda8c24229898a10d60c71"),
            ["OC01"] = (7, 32, "d5881cb1f67792a54bc91cbf7a24aa5982032324ffa5e0a305d7ba8bf34abf13"),
            ["OE01"] = (7, 32, "d5881cb1f67792a54bc91cbf7a24aa5982032324ffa5e0a305d7ba8bf34abf13"),
            ["OE02"] = (11, 55, "64c9159b7766d7b562d4086cd057cf2a3777383ab48e73e52ac55a91405cb90c"),
            ["OE03"] = (11, 53, "c3e7ad9f7c369429144744f3b1ed379ac494d8195578b77bc55e3992d24b091e"),
            ["OE04"] = (9, 47, "d540dbc0f685dd4828d9edfabde4464561fc127b9cfc57d2f2910cffd3da9f01"),
            ["OE05"] = (9, 45, "3d361a001386419c7d71695fc6e9db8bc0ff98aaf9bcc348b71c1f1207c909fb"),
            ["OE06"] = (9, 46, "a9d81ced67ebad9c367fb45a3838e3a05579fdd7b4b7cd2dc7ae3895b6acf916"),
            ["OE07"] = (9, 44, "f6cc0087164505373462b1a616fa53bae58d4bc7874d1fe976fbb7cd965cc690"),
            ["PE07"] = (9, 29, "77408ea715fb75d2ac361b46b8739196947690135cfe069a081998564317860a"),
            ["PE08"] = (9, 28, "150883105fff76a91c2b6acc43c6590d7f032adcb7695e7339a8768515595c04"),
            ["PE09"] = (11, 25, "e754eb2b42048dd17bf88e0570dca28482fcfe75e4bda8c24229898a10d60c71"),
            ["PR01"] = (9, 23, "7be69f336a9c0b9a9813f41c6f92f7e027cff17ec45e434416fbd31decc545e9")
        };

    private static readonly string[] AllowedSectionKeys = ["id", "label", "objects", "heightTwips"];

    private static JsonElement InspectLayoutJson(byte[] bytes, JsonSerializerOptions options)
    {
        var doc = ReportDocument.Open(bytes);
        var root = JsonSerializer.SerializeToElement(doc.Layout, options);
        string archiveKey = options == JsonSerializerOptions.Web ? "legacyArchive" : "LegacyArchive";
        string layoutKey = options == JsonSerializerOptions.Web ? "layout" : "Layout";
        return root.GetProperty(archiveKey).GetProperty(layoutKey);
    }

    [Fact]
    public void CorpusReportsExposeVerifiedOrderedSectionInventory()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(CorpusDirectory, "manifest.json")));
        int totalSections = 0, totalObjects = 0, emptySections = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in manifest.RootElement.GetProperty("reports").EnumerateArray())
        {
            string id = entry.GetProperty("id").GetString()!;
            string file = Path.Combine(CorpusDirectory, id + ".rpt");
            Assert.True(File.Exists(file), "Run node tools/get-legacy85-fixtures.cjs before building the tests.");
            byte[] bytes = File.ReadAllBytes(file);
            Assert.Equal(entry.GetProperty("sha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Assert.True(seen.Add(id));
            var expected = ExpectedCorpus[id];

            var doc = ReportDocument.Open(bytes);
            Assert.Equal(bytes, doc.SaveDesign(new()));
            Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { Labels = { [":0"] = "Edit" } }));

            var webLayout = InspectLayoutJson(bytes, JsonSerializerOptions.Web);
            Assert.True(webLayout.TryGetProperty("sectionList", out var list), $"{id} is missing sectionList.");
            Assert.Equal(JsonValueKind.Array, list.ValueKind);
            Assert.Equal(expected.Sections, list.GetArrayLength());

            var lines = new List<string>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            int reportObjects = 0;
            foreach (var item in list.EnumerateArray())
            {
                var keys = item.EnumerateObject().Select(p => p.Name).ToArray();
                Assert.All(keys, k => Assert.Contains(k, AllowedSectionKeys));
                string sectionId = item.GetProperty("id").GetString()!;
                string label = item.GetProperty("label").GetString()!;
                int objects = item.GetProperty("objects").GetInt32();
                int height = item.GetProperty("heightTwips").GetInt32();
                Assert.True(ids.Add(sectionId), $"{id} produced duplicate section id {sectionId}.");
                Assert.True(height >= 0);
                reportObjects += objects;
                if (objects == 0) emptySections++;
                lines.Add(string.Join('|', sectionId, label,
                    objects.ToString(CultureInfo.InvariantCulture),
                    height.ToString(CultureInfo.InvariantCulture)));
            }
            Assert.Equal(expected.Objects, reportObjects);
            if (id == "NF04")
            {
                // Cross-tab in Report Footer must be counted once, excluding its 10 internal cell objects.
                var rf = list.EnumerateArray().Single(s => s.GetProperty("id").GetString() == "RF");
                Assert.Equal(1, rf.GetProperty("objects").GetInt32());
            }
            string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
            Assert.Equal(expected.Digest, digest);
            totalSections += lines.Count;
            totalObjects += reportObjects;
        }
        Assert.Equal(ExpectedCorpus.Count, seen.Count);
        Assert.Equal((189, 703, 17), (totalSections, totalObjects, emptySections));
    }

    [Fact]
    public void InventedGroupedFixtureListsSectionsInStoredOrderWithEmptyAndNonEmptyCounts()
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Legacy85Layout.rpt"));
        var webLayout = InspectLayoutJson(bytes, JsonSerializerOptions.Web);
        Assert.True(webLayout.TryGetProperty("sectionList", out var list));
        var rows = list.EnumerateArray().Select(s => (
            Id: s.GetProperty("id").GetString(),
            Label: s.GetProperty("label").GetString(),
            Objects: s.GetProperty("objects").GetInt32(),
            Height: s.GetProperty("heightTwips").GetInt32())).ToArray();

        Assert.Equal(new (string?, string?, int, int)[]
        {
            ("PH", "Page header", 2, 300),
            ("PF", "Page footer", 0, 300),
            ("RH", "Report header", 1, 420),
            ("RF", "Report footer", 1, 300),
            ("GH1", "Group header 1", 1, 300),
            ("GF1", "Group footer 1", 1, 300),
            ("D", "Details", 2, 300)
        }, rows);

        var vsLayout = InspectLayoutJson(bytes, JsonSerializerOptions.Default);
        Assert.True(vsLayout.TryGetProperty("SectionList", out var vsList));
        Assert.Equal(7, vsList.GetArrayLength());
        Assert.Equal("PF", vsList[1].GetProperty("Id").GetString());
        Assert.Equal(0, vsList[1].GetProperty("Objects").GetInt32());
        Assert.Equal(420, vsList[2].GetProperty("HeightTwips").GetInt32());
    }

    [Fact]
    public void InventedMultiSectionAndUnprovenGroupArchivesKeepUnambiguousIds()
    {
        byte[] multiSection = BuildCustomArchive(extraDetailSection: true, unexpectedPageGroup: false);
        var multiLayout = InspectLayoutJson(multiSection, JsonSerializerOptions.Web);
        Assert.True(multiLayout.TryGetProperty("sectionList", out var multiList));
        var multiRows = multiList.EnumerateArray().Select(s => (
            Id: s.GetProperty("id").GetString(),
            Label: s.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null,
            Objects: s.GetProperty("objects").GetInt32(),
            Height: s.GetProperty("heightTwips").GetInt32())).ToArray();
        Assert.Equal(new (string?, string?, int, int)[]
        {
            ("PH", "Page header", 0, 300),
            ("PF", "Page footer", 0, 300),
            ("RH", "Report header", 1, 420),
            ("RF", "Report footer", 0, 300),
            ("D.1", "Details", 1, 300),
            ("D.2", "Details", 0, 180)
        }, multiRows);

        byte[] unproven = BuildCustomArchive(extraDetailSection: false, unexpectedPageGroup: true);
        var unprovenLayout = InspectLayoutJson(unproven, JsonSerializerOptions.Web);
        Assert.True(unprovenLayout.TryGetProperty("sectionList", out var unprovenList));
        // Page pair has unexpected non-zero group word (2): no friendly label should be guessed.
        Assert.Equal("S1", unprovenList[0].GetProperty("id").GetString());
        Assert.False(unprovenList[0].TryGetProperty("label", out var firstLabel) && firstLabel.ValueKind == JsonValueKind.String);
        Assert.Equal("S2", unprovenList[1].GetProperty("id").GetString());
        Assert.False(unprovenList[1].TryGetProperty("label", out var secondLabel) && secondLabel.ValueKind == JsonValueKind.String);
        Assert.Equal("RH", unprovenList[2].GetProperty("id").GetString());
        Assert.Equal("Report header", unprovenList[2].GetProperty("label").GetString());
    }

    [Fact]
    public void UnsupportedPartialAndExtraStreamArchivesDoNotInventSectionLists()
    {
        var cases = new[]
        {
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LegacyFields.rpt")),
            LegacyArchiveTests.CreateArchive(),
            new LegacyArchiveWriter().Report(extraData: true)
        };
        foreach (byte[] bytes in cases)
        {
            var doc = ReportDocument.Open(bytes);
            Assert.NotNull(doc.Layout.LegacyArchive!.Layout!.Problem);
            Assert.Null(doc.Layout.LegacyArchive.Layout.SectionList);
            Assert.Equal(bytes, doc.SaveDesign(new()));
            var webLayout = InspectLayoutJson(bytes, JsonSerializerOptions.Web);
            Assert.False(webLayout.TryGetProperty("sectionList", out var list) && list.ValueKind != JsonValueKind.Null);
        }

        // Corrupted record inside an otherwise valid archive must keep the safe fallback without a partial list.
        var writer = new LegacyArchiveWriter();
        byte[] corrupted = NativeReportFixture.ReplaceContents(writer.Report(), "", data =>
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(writer.Positions["DetailSection"] + 16), 2);
            return data;
        });
        var brokenDoc = ReportDocument.Open(corrupted);
        Assert.NotNull(brokenDoc.Layout.LegacyArchive!.Layout!.Problem);
        Assert.Equal(corrupted, brokenDoc.SaveDesign(new()));
        var brokenJson = InspectLayoutJson(corrupted, JsonSerializerOptions.Web);
        Assert.False(brokenJson.TryGetProperty("sectionList", out var brokenList) && brokenList.ValueKind != JsonValueKind.Null);
    }

    private static byte[] BuildCustomArchive(bool extraDetailSection, bool unexpectedPageGroup)
    {
        var classes = new Dictionary<string, int>();
        var ids = new Dictionary<string, int>();
        var sections = new List<int>();
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data, Encoding.ASCII, leaveOpen: true);
        int next = 1;

        void Word(int v) => writer.Write((ushort)v);
        void Int(int v) => writer.Write(v);
        void Zero(int n) => writer.Write(new byte[n]);
        void Version(int v = 0) => Word(0x500 + v);
        void Text(string s) { var b = Encoding.ASCII.GetBytes(s); writer.Write((byte)b.Length); writer.Write(b); }
        void Index(int id, bool isClass = false) => Word(id | (isClass ? 0x8000 : 0));
        void Ref(string name) => Index(ids[name]);
        void Begin(string type, string? label = null, int revision = 0)
        {
            if (classes.TryGetValue(type, out int idx)) Index(idx, isClass: true);
            else
            {
                Word(0xffff); Word(0); Word(type.Length);
                writer.Write(Encoding.ASCII.GetBytes(type));
                classes.Add(type, next++);
            }
            if (label != null) ids.Add(label, next);
            next++;
            Version(revision);
        }
        void BandFormat(int kind, bool header, bool section)
        {
            Version(1); Word(kind);
            Word(header ? 1 : 0); Word(section ? 1 : 0); Word(1); Word(1);
            Word(0); Word(0); Word(section ? 1 : 0); Word(0); Word(0); Word(0); Word(0);
            Int(-1); Word(1); Version(); Zero(20);
        }
        void Label(string section, string name, string text)
        {
            Begin("RDTextObject", name);
            Begin("RDSectionContainerRef", name + " b");
            Ref(section); Int(120); Int(20); Int(0); Int(0); Int(1200); Int(240); Zero(16);
            Begin("RDReportObjectFormat", name + " f");
            Version(); Word(1); Word(0); Word(6); Word(1); Word(0); Word(0); Version(); Zero(12);
            Begin("RDAdornmentType", name + " a");
            Zero(18); Int(-1); Int(20); Word(1); Word(1); Word(0); Version(); Zero(22);
            Version(1); Int(1);
            Begin("RDParagraph", name + " p");
            Ref(name); Int(1);
            Begin("RDTextElement");
            Ref(name + " p");
            Begin("RDFontColour", name + " fn");
            Version(1); Text("Arial"); Word(0); writer.Write((byte)34); Int(0); Int(200); Int(15); Int(0); Int(400); Int(0); Version(); Word(0);
            Version(); Text(text); Zero(16); Word(1); Word(1); Zero(6);
        }
        void WriteSection(string areaLabel, string className, string sectionLabel, int kind, int group, bool header, int number, int height, string? text)
        {
            Begin(className, sectionLabel);
            sections.Add(ids[sectionLabel]);
            Ref(areaLabel); Version(); Word(kind); Word(group);
            Version(); Word(header ? 1 : 0); Version(); Word(number);
            Int(height); Word(0); Version(); BandFormat(kind, header, true);
            if (text != null) { Int(1); Label(sectionLabel, sectionLabel + "_lbl", text); }
            else Int(0);
            Version();
        }
        void WritePair(string name, int kind, int group)
        {
            Begin("RD" + name + (kind == 4 ? "Area" : "AreaPair"), name);
            Ref("report"); Version(); Word(kind); Word(group);
            for (int side = 1; side >= 0; side--)
            {
                bool header = side == 1;
                string areaLabel = name + (header ? "A" : "B");
                Begin("RDArea", areaLabel);
                Version(); BandFormat(kind, header, false);
                Ref(name); Version(); Word(kind); Word(group); Version(); Word(side);
                if (kind == 4 && !header) { Int(0); Int(0); continue; }
                if (kind == 4 && extraDetailSection)
                {
                    Int(2);
                    WriteSection(areaLabel, "RDDetailSection", "Detail0", kind, group, true, 0, 300, "Row");
                    WriteSection(areaLabel, "RDDetailSection", "Detail1", kind, group, true, 1, 180, null);
                }
                else
                {
                    Int(1);
                    string secClass = kind == 4 ? "RDDetailSection" : "RD" + name + (header ? "HeaderSection" : "FooterSection");
                    string? caption = (kind == 2 && header) ? "Title" : (kind == 4 ? "Row" : null);
                    int height = (kind == 2 && header) ? 420 : 300;
                    WriteSection(areaLabel, secClass, areaLabel + "Sec", kind, group, header, 0, height, caption);
                }
                Int(0);
            }
            if (kind != 4) Version();
        }

        Version(1); Word(5); Zero(5);
        Begin("RDReportDefinition", "report", 1);
        Zero(6); Version(1); Zero(18); Int(1);
        Begin("DefaultPrinter", "printer"); Word(0); Version();
        Begin("FontManager"); Ref("printer"); Int(0);
        Begin("RDPaigeManager"); Ref("report");
        Begin("RDFieldManager", "fields"); Version(); Ref("report");
        for (int pool = 0; pool < 6; pool++) Int(0);
        for (int sel = 0; sel < 4; sel++)
        {
            Begin("RDFormulaFieldDefinition", "sel" + sel);
            Text("S" + sel); Word(8); Word(2); Ref("fields"); Text(""); Version();
            Text(""); Word(sel + 1); Zero(12); Int(0); Version();
        }
        Version();
        for (int i = 0; i < 4; i++) Int(360);
        Int(0); Int(0);
        Int(3);
        WritePair("Page", 1, unexpectedPageGroup ? 2 : 0);
        WritePair("Report", 2, 0);
        WritePair("Detail", 4, 0);
        Version(1); Word(1);
        Begin("RDHorizontalRulerDefinition", "ruler"); Int(0); Version(); Ref("report");
        Int(sections.Count);
        foreach (int id in sections) Index(id);
        Int(0); Int(0); Int(-1); Int(-1); Word(0);
        Begin("RDReportFormulaInterface"); Ref("report"); Ref("fields"); Version();
        Begin("FLFormulaVariableManager", "vars"); Int(0);
        Version(); Int(2461380); Int(36000); Zero(14);

        using var file = new MemoryStream();
        using (var storage = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            using var stream = storage.CreateStream("Contents");
            stream.Write(data.ToArray());
            storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
        }
        return file.ToArray();
    }
}
