using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;

namespace RptStudio.Tests;

// An invented report over one table. Units are powers of two, so that a sum names the records it adds. Low takes zero.
internal static class CrewReport
{
    internal static readonly string[] Names = ["Ada", "Bea", "Cia", "Dag", "Eva", "iris  "];

    private static readonly Lazy<ReportDocument> Plain = new(() =>
    {
        var doc = Open(ReportDocument.CreateFromTable("Crew", [new("Name", TableColumnType.Text), new("Key", TableColumnType.Text),
            new("Units", TableColumnType.Number), new("Low", TableColumnType.Number)]));
        doc = Parameter(Parameter(doc, new() { Name = "One", Type = "String" }), new() { Name = "List", Type = "String", AllowMultipleValues = true });
        doc = Parameter(Parameter(doc, new() { Name = "Range", Type = "String", ValueKind = "Range" }),
            new() { Name = "Mix", Type = "String", AllowMultipleValues = true, ValueKind = "DiscreteAndRange" });
        return Place(doc, "Details", "KeyField", "Crew.Key", null, 9000);
    });

    internal static ReportDocument New => Plain.Value;

    internal static ReportDocument Open(byte[] file) => ReportDocument.Open(file);

    internal static int Section(ReportDocument doc, string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);

    internal static ReportDocument Parameter(ReportDocument doc, ParameterDefinition definition) =>
        Open(doc.SetParameter(new("", "Create") { Definition = definition }));

    internal static ReportDocument Place(ReportDocument doc, string section, string name, string binding, string? kind, int left) =>
        Open(doc.InsertControl(new("", Section(doc, section), "Field", name, new(left, 0, 1900, 240)) { Binding = binding, BindingKind = kind }));

    internal static ReportDocument Select(ReportDocument doc, string formula, string kind = "Record selection")
    {
        var slot = doc.Layout.Scripts.Single(s => s.Kind == kind);
        return Open(doc.SetScript(new("", slot.Name, "Crystal", "Boolean", formula) { Kind = slot.Kind, Ordinal = slot.Ordinal }));
    }

    /// <summary>A report that stores a selection which the editors refuse, as another program can have written it.</summary>
    internal static ReportDocument Stored(ReportDocument doc, string formula)
    {
        const string header = "InRepeatedGroupHeader", accepted = "(1 = 1              )";
        var saved = Select(doc, formula.Replace(header, accepted).Replace("Rnd(1)", "Abs(1)"));
        return Open(formula.Contains(header) ? NativeReportFixture.ReplaceText(saved.SaveDesign(new()), accepted, header)
            : formula.Contains("Rnd(1)") ? NativeReportFixture.ReplaceText(saved.SaveDesign(new()), "Abs(1)", "Rnd(1)") : saved.SaveDesign(new()));
    }

    internal static ReportDocument Formula(ReportDocument doc, string type, string text, string syntax = "Crystal", string section = "Details") =>
        Place(Open(doc.SetScript(new("", "Answer", syntax, type, text))), section, "AnswerField", "@Answer", "Formula", 6000);

    // The report option Database Server is Case-Insensitive, switched off in the file.
    internal static byte[] HeedingCase(byte[] file) => NativeReportFixture.ReplaceContents(file, "", contents =>
    {
        var raw = ContentsCodec.Decode(contents);
        var records = TslvReader.ReadAll(raw);
        int index = records.FindIndex(r => r.Tag == 352);
        raw[records[index + 1].StreamOffset - records[index].Data.Length + 12] = 1;
        return ContentsCodec.Encode(raw, contents);
    });

    internal static IEnumerable<Dictionary<string, object?>> Rows(IEnumerable<string?>? names = null) => (names ?? Names).Select((name, i) =>
        new Dictionary<string, object?> { ["Crew.Name"] = name, ["Crew.Key"] = "K" + i, ["Crew.Units"] = 1 << i, ["Crew.Low"] = i % 3 - 1 });

    internal static readonly object Answers = new
    {
        One = "IRIS", List = new[] { "IRIS", "ADA" }, Range = new { lower = "bea", upper = "CIA" },
        Mix = new object[] { new { lower = "bea", upper = "CIA" }, "IRIS", "ADA" }
    };

    internal static JsonElement Data(object? parameters = null, IEnumerable<Dictionary<string, object?>>? rows = null) =>
        JsonSerializer.SerializeToElement(new { rows = rows ?? Rows(), parameters = parameters ?? Answers });

    internal static async Task<(string Text, IReadOnlyList<string> Warnings)> PrintAsync(byte[] file, JsonElement data)
    {
        var print = await PrintedReport.RenderAsync(file, data);
        using var pdf = PdfDocument.Open(print.Pdf);
        // One text line for each printed line, from left to right.
        return (string.Join("\n", pdf.GetPages().SelectMany(p => p.GetWords().GroupBy(w => Math.Round(w.BoundingBox.Bottom / 3)).OrderByDescending(g => g.Key)
            .Select(g => string.Join(" ", g.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text))))), print.Warnings);
    }

    internal static Task<(string Text, IReadOnlyList<string> Warnings)> PrintAsync(ReportDocument doc, object? parameters = null, IEnumerable<Dictionary<string, object?>>? rows = null) =>
        PrintAsync(doc.SaveDesign(new()), Data(parameters, rows));

    // The records whose mark is in the text, as the sum of their units.
    internal static int Marked(string text, string mark = "K") =>
        Enumerable.Range(0, Names.Length).Where(i => text.Contains(mark + i, StringComparison.Ordinal)).Sum(i => 1 << i);
}
