using System.Text;
using Majorsilence.Crystal.Model;
using OpenMcdf;

namespace RptStudio.Tests.Legacy85;

// Fictional orders. Write individual records from scratch so malformed
// variants are independent of the external files and the production reader.
internal sealed class LegacyArchiveWriter(bool grouped = false, bool secondSource = false, bool wide = false,
    bool groupOrder = false, string recordSearch = "", string groupSearch = "")
{
    private readonly Dictionary<string, int> classes = [];
    private readonly Dictionary<string, int> ids = [];
    private readonly List<int> sections = [];
    private readonly MemoryStream data = new();
    private BinaryWriter writer = null!;
    private int next = 1;

    internal Dictionary<string, int> Positions { get; } = [];
    internal string? PromptDefault { get; init; }
    // A number prompt "Minimum" with this stored default, which RecordSelection may use as {?Minimum}.
    internal double? PromptMinimum { get; init; }
    internal string RecordSelection { get; init; } = "{Orders.Customer} > 0";
    internal SectionType? RecordNumberSection { get; init; }
    internal bool SumGross { get; init; }
    // The field that SumGross summarizes: the Gross formula or the Amount column.
    internal string SummaryTarget { get; init; } = "total";
    // Store Customers ahead of Orders, although the link still runs from Orders.
    internal bool CustomersFirst { get; init; }
    // Read Customers from the same server as Orders. Crystal shows a link across servers as a left outer join.
    internal bool OneServer { get; init; }
    // The field that the record sort names, and a group selection with the fields it uses.
    internal string SortField { get; init; } = "key";
    internal string GroupSelection { get; init; } = "";
    internal string[] GroupSelectionUses { get; init; } = [];
    // Show the report footer total inside a text object ("Total " and the field) and not as a field object.
    internal bool TotalInText { get; init; }
    internal (int Width, int Height)? HeaderLine { get; init; }
    internal int TitleLeft { get; init; } = 120;
    internal ushort FieldId(string name) => checked((ushort)ids[name]);
    private void Mark(string label) => Positions.Add(label, (int)data.Position);
    private void Word(int value) => writer.Write((ushort)value);
    private void Int(int value) => writer.Write(value);
    private void Zero(int count) => writer.Write(new byte[count]);
    private void Version(int v = 0) => Word(0x500 + v);
    private void Text(string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        if (bytes.Length >= 255) { writer.Write((byte)255); Word(bytes.Length); }
        else writer.Write((byte)bytes.Length);
        writer.Write(bytes);
    }

    private void Index(int id, bool isClass = false)
    {
        if (wide) { Word(0x7fff); Int(id | (isClass ? int.MinValue : 0)); }
        else Word(id | (isClass ? 0x8000 : 0));
    }

    private void Ref(string name) => Index(ids[name]);

    private void Begin(string type, string? label = null, int revision = 0)
    {
        if (classes.TryGetValue(type, out int index)) Index(index, isClass: true);
        else
        {
            Word(0xffff);
            Word(0);
            Word(type.Length);
            writer.Write(Encoding.ASCII.GetBytes(type));
            classes.Add(type, next++);
        }
        if (label != null)
        {
            ids.Add(label, next);
            Mark(label);
        }
        next++;
        Version(revision);
    }

    internal byte[] Contents()
    {
        if (data.Length > 0) return data.ToArray();
        writer = new BinaryWriter(data, Encoding.ASCII, leaveOpen: true);
        Version(1);
        Word(5);
        Zero(5);
        Begin("RDReportDefinition", "report", 1);
        Zero(6);
        Version(1);
        Zero(18);
        Int(1);
        Begin("DefaultPrinter", "printer");
        Word(0);
        Version();
        Begin("FontManager");
        Ref("printer");
        Int(1);
        Begin("TypeFace", "face");
        Text("Arial");
        Word(32); Word(2); Int(0);
        Int(1);
        Begin("LogicalFont", "logical");
        Ref("face");
        Zero(6); Word(400); Word(10);
        Begin("RDPaigeManager");
        Ref("report");
        Fields();
        Version();
        Mark("margins");
        for (int i = 0; i < 4; i++) Int(360);
        Int(1);
        Begin("RDSortField");
        Ref(SortField); Mark("sort order"); Word(0);
        Int(0);
        Int(grouped ? 4 : 3);
        Pair("Page", 1);
        if (SumGross) Ref("Report"); else Pair("Report", 2);
        if (grouped) Pair("Group", 3);
        Pair("Detail", 4);
        Version(1); Word(1);
        Begin("RDHorizontalRulerDefinition", "ruler");
        Int(1);
        Begin("RDVerticalGuideline", "guide");
        Ref("ruler"); Int(120); Int(0); Version();
        Version(); Ref("report");
        Mark("section index");
        Int(sections.Count);
        foreach (int id in sections) Index(id);
        Int(0); Int(0);
        Int(-1); Int(-1); Word(0);
        Begin("RDReportFormulaInterface");
        Ref("report"); Ref("fields");
        Version();
        Begin("FLFormulaVariableManager", "variables");
        Int(1);
        Begin("FLFormulaVariable");
        Ref("variables");
        Text("OrderCount"); Word(1);
        Version(); Int(2461380); Int(36000); Zero(14);
        return data.ToArray();
    }

    private void Definition(string kind, string id, string name, int type, int width)
    {
        Begin("RD" + kind + "FieldDefinition", id);
        Text(name); Word(type); Word(width); Ref("fields"); Text(""); Version();
    }

    private void Fields()
    {
        Begin("RDFieldManager", "fields");
        Version(); Ref("report");
        void Column(string id, string source, string name, int type, int width)
        {
            Definition("Database", id, name, type, width);
            string column = source + "." + name;
            Version(); Word(0x1008); Word(column.Length + 1);
            writer.Write(Encoding.ASCII.GetBytes(column));
            writer.Write((byte)0);
        }
        void Formula(string id, string name, string expression, int use, params string[] dependencies)
        {
            Definition("Formula", id, name, use is 0 or 5 ? 6 : 8, use is 0 or 5 ? 8 : 2);
            Text(expression);
            Word(use);
            Zero(12);
            Int(dependencies.Length);
            foreach (string dependency in dependencies) Ref(dependency);
            Version();
        }

        Mark("column count");
        Int(secondSource ? 4 : 2);
        Column("key", "Orders", "Customer", 4, 4);
        Column("amount", "Orders", "Amount", 6, 8);
        if (secondSource)
        {
            Column("otherKey", "Customers", "Customer", 4, 4);
            Column("rating", "Customers", "Rating", 4, 4);
        }
        Int(groupOrder ? 2 : 1);
        Formula("total", "Gross", "{Orders.Amount} * 1.25", 0, "amount");
        if (groupOrder)
            Formula("order", "Group #1 Order", "if IsNull ({Orders.Customer}) then 2 else 2", 5, "key");
        Int(RecordNumberSection != null ? 2 : 1);
        Definition("SpecialVar", "page", "", 5, 4);
        Word(8);
        if (RecordNumberSection != null)
        {
            Definition("SpecialVar", "recordNumber", "", 5, 4);
            Word(6);
        }
        Int(SumGross ? 1 : 0);
        if (SumGross)
        {
            Definition("Summary", "grossSum", "", 6, 8);
            Pair("Report", 2);
            Word(0); Ref(SummaryTarget); Mark("summary operation"); Word(0); Zero(2);
        }
        Int(grouped ? 1 : 0);
        if (grouped)
        {
            Definition("GroupName", "groupName", "", 11, 255);
            Int(0); Text("");
        }
        Int((PromptDefault == null ? 0 : 1) + (PromptMinimum == null ? 0 : 1));
        if (PromptDefault != null)
        {
            Definition("PromptingVar", "region", "Region", 11, 255);
            Word(1); Zero(5); Word(11);
            Word(PromptDefault.Length + 1); Text(PromptDefault);
        }
        if (PromptMinimum is double minimum)
        {
            Definition("PromptingVar", "minimum", "Minimum", 6, 8);
            Word(PromptDefault == null ? 1 : 2); Zero(5); Word(6);
            Word(8); writer.Write(minimum * 100);
        }
        Formula("record", "Record Selection", RecordSelection, 1, PromptMinimum == null ? ["key"] : ["key", "minimum"]);
        Formula("condition", "Group Selection", GroupSelection, 2, GroupSelectionUses);
        Formula("find", "Record Search", recordSearch, 3);
        Formula("findGroup", "Group Search", groupSearch, 4);
    }

    private void Pair(string name, int kind)
    {
        Begin("RD" + name + (kind == 4 ? "Area" : "AreaPair"), name);
        Ref("report"); Version(); Word(kind); Word(0);
        Area(name, kind, true);
        Area(name, kind, false);
        if (kind == 4) return;
        Version();
        if (kind != 3) return;
        Int(0); Version(); Ref("key"); Mark("group condition"); Zero(6); Ref(name);
        Word(0); Text("Other"); Int(0); Text("Other");
        Ref("groupName"); Ref(groupOrder ? "order" : "condition");
    }

    private void BandFormat(int kind, bool header, bool section)
    {
        Version(1); Word(kind);
        Word(header ? 1 : 0); Word(section ? 1 : 0); Word(1); Word(1);
        Word(0); Word(0); Word(section ? 1 : 0); Word(0); Word(0); Word(0); Word(0);
        Int(-1); Word(1); Version(); Zero(20);
    }

    private void Area(string pair, int kind, bool header)
    {
        string band = kind == 4 ? "Detail" : pair + (header ? "Header" : "Footer");
        string label = pair + (header ? "A" : "B");
        Begin("RDArea", label);
        Version(); BandFormat(kind, header, false);
        Ref(pair); Version(); Word(kind); Word(0); Version(); Word(header ? 1 : 0);
        if (kind == 4 && !header) { Int(0); Int(0); return; }
        Int(1);
        string section = band + "Section";
        Begin("RD" + section, section);
        sections.Add(ids[section]);
        Ref(label);
        Version(); Word(kind); Word(0);
        Version(); Word(header ? 1 : 0); Version(); Word(0);
        Int(band == "ReportHeader" ? 420 : 300);
        Word(0); Version(); BandFormat(kind, header, true);
        switch (band)
        {
            case "ReportHeader":
                Int(HeaderLine == null ? 1 : 2);
                Label(section, "title", TitleLeft, "Open orders");
                if (HeaderLine is { } line)
                {
                    Place(section, "line", 120, false, line);
                    Ref(section); Zero(10); Version(); Zero(2);
                }
                break;
            case "PageHeader":
                Int(2); Label(section, "customer", 120, "Customer"); Label(section, "price", 2080, "Price");
                break;
            case "Detail":
                Int(2 + (secondSource ? 1 : 0) + (RecordNumberSection == SectionType.Details ? 1 : 0));
                Field(section, "number", 120, "key");
                Field(section, "value", 2080, "amount");
                if (secondSource) Field(section, "grade", 4020, "rating");
                if (RecordNumberSection == SectionType.Details) Field(section, "sequence", 6000, "recordNumber");
                break;
            case "GroupHeader":
                Int(RecordNumberSection == SectionType.GroupHeader ? 2 : 1);
                Field(section, "groupLabel", 120, "groupName");
                if (RecordNumberSection == SectionType.GroupHeader) Field(section, "sequence", 6000, "recordNumber");
                break;
            case "GroupFooter":
                Int(1); Label(section, "end", 120, "End of customer");
                break;
            case "ReportFooter":
                Int(1);
                if (TotalInText) TextWithField(section, "grossText", 2080, "Total ", SumGross ? "grossSum" : "total");
                else Field(section, "grossPrice", 2080, SumGross ? "grossSum" : "total");
                break;
            default:
                Int(0);
                break;
        }
        Version();
        Int(0);
    }

    private void Place(string section, string name, int x, bool text, (int Width, int Height)? line = null)
    {
        Begin(line != null ? "RDLineObject" : text ? "RDTextObject" : "RDFieldObject", name);
        Begin("RDSectionContainerRef", name + " bounds");
        Ref(section); Int(x); Int(20); Int(0); Int(0);
        Int(line?.Width ?? 1800); Int(line?.Height ?? 245); Zero(16);
        Begin("RDReportObjectFormat", name + " format");
        Version(); Word(1); Word(text ? 0 : 1); Word(6); Word(1); Word(0); Word(0);
        Version(); Zero(12);
        Begin("RDAdornmentType", name + " border");
        Zero(18); Int(-1); Int(20); Word(1); Word(1); Word(0); Version(); Zero(22);
        Version(text ? 1 : 0);
    }

    private void Font(string name)
    {
        Begin("RDFontColour", name + " font");
        Version(1); Text("Arial"); Word(0); writer.Write((byte)34); Int(0);
        Int(200); Int(15); Int(0); Int(400); Mark(name + " colour"); Int(0); Version(); Word(0);
    }

    private void Label(string section, string name, int x, string text)
    {
        Place(section, name, x, true);
        Int(1);
        Begin("RDParagraph", name + " paragraph");
        Ref(name); Int(1);
        Begin("RDTextElement");
        Ref(name + " paragraph"); Font(name);
        Version(); Text(text);
        Zero(16); Word(1); Word(1); Zero(6);
    }

    private void TextWithField(string section, string name, int x, string text, string reference)
    {
        Place(section, name, x, true);
        Int(1);
        Begin("RDParagraph", name + " paragraph");
        Ref(name); Int(2);
        Begin("RDTextElement");
        Ref(name + " paragraph"); Font(name);
        Version(); Text(text);
        Begin("RDFieldElement");
        Ref(name + " paragraph"); Font(name + " value");
        Version(); Ref(reference); Display(name + " value");
        Zero(16); Word(1); Word(1); Zero(6);
    }

    private void Field(string section, string name, int x, string reference)
    {
        Place(section, name, x, false);
        Ref(reference); Font(name);
        Display(name);
    }

    private void Display(string name)
    {
        Begin("RDFieldFormat", name + " display");
        for (int i = 0; i < 4; i++) Version();
        Word(0); Word(1); Zero(26);
        Text(","); Text("."); Text("$");
        Mark(name + " numeric settings");
        Zero(52);
        Text(","); Text("."); Text("$");
        Zero(56);
        Text("/"); Text("/"); Text(""); Zero(34);
        Text(" AM"); Text(" PM"); Text(":"); Text(":"); Zero(26);
        Text("  "); Zero(38);
    }

    internal byte[] Database()
    {
        using var stream = new MemoryStream();
        using var db = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        void Tag(int tag, byte[] bytes)
        {
            db.Write((ushort)(0x2000 + tag)); db.Write((ushort)bytes.Length); db.Write(bytes);
        }
        void Words(int tag, params ushort[] words)
        {
            db.Write((ushort)(0x2000 + tag)); db.Write((ushort)(2 * words.Length));
            foreach (var word in words) db.Write(word);
        }
        void Name(int tag, string value) => Tag(tag, Encoding.ASCII.GetBytes(value + '\0'));
        void Table(string name, string server, string second, ushort type, ushort size)
        {
            Name(6, "pdsodbc.dll"); Name(4, "sample." + name); Tag(5, [0]); Name(0x11, name);
            Words(0x12, 1, (ushort)(4 + size), 0, 1, 0, 1);
            Words(0x39, 0);
            Name(0x19, "ODBC - " + server); Name(0x1a, server); Name(0x1b, "Sample");
            Name(0x1c, "Reader"); Tag(0x21, [0]); Name(0x22, name); Words(7, 2);
            Name(8, "Customer"); Words(9, 4, 4, 1, 0, 1, 4, 0, 4, 0);
            Words(0x3c, 0, 0, 0, 0, 0, 0, 0, 0, 1);
            Name(8, second); Words(9, type, size, 1, 0, 1, size, 4, size, 0);
            Words(0x3c, 0, 0, 0, 0, 0, 0, 0, 0, 1);
            Words(0x2a, 0); Words(10, 2);
            for (ushort i = 0; i < 2; i++)
            {
                Words(11, 0, 1, 1, 1, 0, 1, 1); Words(12, i);
            }
            Words(0x2f, 0);
        }
        Tag(0x44, [5, 0, 0, 0, (byte)'b']); Tag(0, [0, 0, 1, 0, 0, 0, (byte)'T']);
        Tag(0x23, new byte[12]); Words(3, (ushort)(secondSource ? 2 : 1), 0);
        if (secondSource && CustomersFirst) Table("Customers", OneServer ? "Store" : "Directory", "Rating", 4, 4);
        Table("Orders", "Store", "Amount", 6, 8);
        if (secondSource && !CustomersFirst) Table("Customers", OneServer ? "Store" : "Directory", "Rating", 4, 4);
        Words(13, (ushort)(secondSource ? 1 : 0));
        if (secondSource)
        {
            Name(14, "Orders"); Words(0x13, 1); Name(15, "Customer"); Name(14, "Customers");
            Words(16, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 3, 0);
        }
        Tag(0x36, new byte[90]);
        return stream.ToArray();
    }

    internal byte[] Report(bool extraData = false)
    {
        using var file = new MemoryStream();
        using (var storage = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            void Store(string name, byte[] bytes)
            {
                using var stream = storage.CreateStream(name);
                stream.Write(bytes);
            }
            Store("Contents", Contents());
            Store("Contents SS 1282l", new byte[12]);
            Store("Contents SS 1292l", [0, extraData ? (byte)1 : (byte)0]);
            Store("Database (TLV)", Database());
            storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
        }
        return file.ToArray();
    }
}
