using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;

namespace RptStudio.Tests;

// One invented report with a field, a text object and a picture, in the main report and in the
// subreport that it places twice on each record. Each test sets the properties it prints.
internal sealed class ObjectLookReport
{
    internal const string Name = "CReport_Models_Customer.CustomerName", City = "CReport_Models_Customer.CustomerCity", Number = "CReport_Models_Customer.CustomerID";
    // The objects, in twips from the top left corner of their Details section.
    internal static readonly (int X, int Y, int Width, int Height) FieldBox = (3700, 240, 1000, 1200), TextBox = (4900, 240, 900, 1200), PictureBox = (5950, 240, 900, 450);

    private byte[] bytes = Read("LinkedSubreport.rpt");
    internal byte[] Bytes => bytes;
    internal string Child => ReportDocument.Open(bytes).Layout.Subreports.Single().Id;
    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    internal static ObjectLookReport Create(string? heading = "Heading")
    {
        var report = new ObjectLookReport();
        // The record's own fields print in the same places, so move the twice-placed subreport below the new objects.
        foreach (string scope in new[] { report.Child, "" })
        {
            string at = scope;
            var layout = report.Layout(at);
            if (at.Length == 0)
            {
                foreach (var (name, top) in new[] { ("ByCity", 5100), ("ByName", 1600) })
                {
                    var sub = report.Find("", name);
                    report.bytes = ReportDocument.Open(report.bytes).SaveDesign(new DesignChanges { Bounds = { [sub.Id] = sub.Bounds with { Top = top } } });
                }
            }
            report.Add(at, "Field", "LookField", FieldBox, binding: Name);
            if (heading != null) report.Add(at, "Text", "LookText", TextBox, heading);
            report.Add(at, "Picture", "LookPicture", PictureBox);
        }
        return report;
    }

    /// <summary>Every property at once, with a fixed value or a formula: tests/fixtures/ObjectLooks.rpt.</summary>
    internal static ObjectLookReport Example()
    {
        PropertyEdit[] box = [new("TopLine", "1"), new("BottomLine", "1"), new("LeftLine", "1"), new("RightLine", "1")];
        PropertyEdit Rule(string key, string yes, string no) => new(key, Formula: $"If {{{Name}}} = \"North\" Then {yes} Else {no}", Syntax: "Crystal");
        var report = Create();
        foreach (string scope in new[] { report.Child, "" }) report.Add(scope, "Field", "LookTurned", (3300, 240, 300, 1200), binding: Name);
        return report.Set("LookTurned", [new("Rotation", "90"), new("LeftIndent", "120"), ..box])
            .Set("LookField", [new("VerticalAlignment", "8"), new("LeftIndent", "60"), new("FirstIndent", "120"), new("RightIndent", "40"), ..box])
            .Set("LookText", [new("Rotation", "270"), Rule("VerticalAlignment", "crCenteredVertically", "crBottomAligned"), ..box])
            .Set("LookPicture", [..box, new("BackColor", "#FFFF00"), new("DropShadow", "true")]).Set("LookPicture", Rule("BorderColor", "crRed", "crBlue"));
    }

    private ReportLayout Layout(string scope)
    {
        var layout = ReportDocument.Open(bytes).Layout;
        return scope.Length == 0 ? layout : layout.Subreports.Single(s => s.Id == scope).Layout;
    }

    internal LayoutObject Find(string scope, string name) => Layout(scope).Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);

    internal void Add(string scope, string kind, string name, (int X, int Y, int Width, int Height) box, string? text = null, string? binding = null, string section = "Details", string? source = null)
    {
        int band = Layout(scope).Sections.ToList().FindIndex(s => s.Name == section);
        bytes = ReportDocument.Open(bytes).InsertControl(new(scope, band, kind, name, new(box.X, box.Y, box.Width, box.Height), text)
            { Binding = binding, BindingKind = source, Image = kind == "Picture" ? Read("PictureMark.png") : null });
    }

    internal void Calculate(string name, string formula) => bytes = ReportDocument.Open(bytes).SetScript(new("", name, "Crystal", "String", formula));

    /// <summary>Changes the object in both reports.</summary>
    internal ObjectLookReport Set(string name, params PropertyEdit[] edits)
    {
        foreach (string scope in new[] { Child, "" }) SetIn(scope, name, edits);
        return this;
    }

    internal ObjectLookReport SetIn(string scope, string name, params PropertyEdit[] edits)
    {
        bytes = ReportDocument.Open(bytes).SetObjectFormat(new(new(scope, Find(scope, name).FormatIndex!.Value), edits));
        return this;
    }

    internal void Suppress(string name, string section, string property)
    {
        int band = Layout("").Sections.ToList().FindIndex(s => s.Name == section);
        bytes = ReportDocument.Open(bytes).SetObjectFormat(new(property == "Suppress" ? new("", Find("", name).FormatIndex!.Value) : new("", Section: band), [new(property, "true")]));
    }

    internal static object Row(int id, string name, string city) => new { CustomerID = id, CustomerName = name, CustomerCity = city, CustomerBalance = id };

    /// <summary>Two records, which print on a page each. Each has one line in its subreport "ByName" and one in "ByCity".</summary>
    internal static readonly JsonElement Data = Rows(("North", "Oslo"), ("South", "Voss"));

    internal static JsonElement Rows(params (string Name, string City)[] rows) => JsonSerializer.SerializeToElement(new
    {
        rows = rows.Select((r, i) => Row(i + 1, r.Name, r.City)).ToArray(),
        subreports = new { OrderLines = rows.SelectMany((r, i) => new[] { Row(10 * i + 11, "A" + r.Name, r.Name), Row(10 * i + 12, "A" + r.City, r.City) }).ToArray() }
    });

    internal async Task<byte[]> PrintAsync(JsonElement? data = null)
    {
        var printed = await PrintedReport.RenderAsync(bytes, data ?? Data);
        Xunit.Assert.Empty(printed.Warnings);
        return printed.Pdf;
    }
}
