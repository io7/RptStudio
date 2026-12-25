using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;

namespace Majorsilence.Crystal.Parser;

// The parser finds the field that a placement, a cross-tab cell or a chart shows by looking for a text of
// printable ASCII, and splits it at its first period. So a formula named "Beløp" or "Avg. price" lost its
// placement, and a chart of the column "beløp" was left out or showed its next value. A table and a column with
// less than five characters, the period included, are too short for it as well, such as "a.no". A formula field named
// "Font_Size" passes for the condition of a format, and an object that shows it lost the format of its number.
//
// Read such a section once more from records that spell those names in ASCII, with the parser's own code,
// so that the format, the font and the alignment follow the field's type as they do for any other name.
// Take the objects that come out differently, and give them the stored names.
public sealed partial class RptParser
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);
    private static readonly Regex Spelled = new("~([0-9A-F]{4})~", RegexOptions.CultureInvariant);

    /// <summary>Puts back the objects of a report whose field the parser could not read, and returns them.
    /// The others keep their order; a picture that the parser left out goes back between them and a chart after them.</summary>
    /// <param name="records">The records of the report's own Contents stream.</param>
    public static IReadOnlyList<ReportObject> RestoreReferences(ReportDefinition report, List<TslvRecord> records)
    {
        List<TslvRecord>? spelled = null;
        bool chart = false;
        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (record.Tag is TagChartObjectStart or TagChartObjectEnd) chart = record.Tag == TagChartObjectStart;
            if (record.Tag switch
                {
                    TagFieldObjectStart or TagBlobFieldObjectStart => Unread(PlacedReference(record.Data)),
                    TagCrossTabCellStart => record.ParseChildren().FirstOrDefault(c => c.Tag == TagFieldObjectStart) is { } cell && Unread(PlacedReference(cell.Data)),
                    TagChartSeriesFieldRecord or TagChartDetailFieldDef or TagChartDefinitionRecord => chart,
                    _ => false
                } && Spell(record.Data) is { } data && !data.AsSpan().SequenceEqual(record.Data))
                (spelled ??= [.. records])[i] = new TslvRecord { Tag = record.Tag, Schema = record.Schema, Data = data, StreamOffset = record.StreamOffset };
        }
        if (spelled == null) return [];

        var again = new ReportBuilder();
        ExtractFields(records, again);
        ExtractSqlExpressions(records, again);
        ExpandCustomFunctionCalls(records, again);
        BackfillTableNamesFromFormulas(again);
        ExtractGroups(records, again);
        ExtractSortFields(records, again);
        ExtractPercentageBases(records, again);
        again.Fields.AddRange(again.Fields.Concat(report.Fields.OfType<FormulaField>().Where(f => Reserved(f.Name.TrimStart('@'))))
            .Select(SpelledCopy).OfType<ReportField>().ToArray());
        for (int i = 0; i < spelled.Count;)
            i = spelled[i].Tag is TagReportAreaStart or TagPageAreaStart or TagDetailAreaStart or TagGroupAreaStart
                ? ParseAreaPair(spelled, i, again, []) : i + 1;
        var sections = again.ToModel().Sections;
        if (sections.Count != report.Sections.Count) return [];

        ForgetFormulaTables(report, again);
        var restored = new List<ReportObject>();
        for (int s = 0; s < sections.Count; s++)
        {
            var objects = report.Sections[s].Objects;
            var late = new List<ReportObject>();
            int at = 0;
            foreach (var found in sections[s].Objects)
            {
                if (at < objects.Count && objects[at].GetType() == found.GetType() && objects[at].Name == found.Name && objects[at].Bounds == found.Bounds
                    // A picture of a column has no name here, and two of them can have one place.
                    && (found is not ImageObject image || ((ImageObject)objects[at]).FieldName == Stored(image.FieldName)))
                {
                    if (Named(found) is { } named && Differs(objects[at], named)) restored.Add(objects[at] = named);
                    at++;
                }
                else if (found is ImageObject && Named(found) is { } picture)
                {
                    // It can lie under the object that follows it.
                    objects.Insert(at++, picture);
                    restored.Add(picture);
                    // Suppress Blank Section suppressed a band in which the parser saw only suppressed objects.
                    if (!sections[s].Suppress) Suppress(report.Sections[s]) = false;
                }
                else if (found is ChartObject && Named(found) is { } missing) late.Add(missing);
            }
            objects.AddRange(late);
            restored.AddRange(late);
        }
        return restored;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Suppress>k__BackingField")]
    private static extern ref bool Suppress(Section section);

    /// <summary>Gives restored charts the text sizes and colours of their drawing templates.</summary>
    /// <param name="scope">The storage of the report in the file, empty for the main report.</param>
    public static void ApplyChartTemplates(byte[] file, string scope, IEnumerable<ChartObject> charts)
    {
        using var stream = new MemoryStream(file, writable: false);
        using var ole = OleStorage.OleReader.Open(stream);
        ChartTemplateReader.Apply(ole, scope.Length == 0 ? "" : scope.Trim('/') + "/", charts, []);
    }

    /// <summary>Writes the report's own functions out in a formula field, as the parser does in each one that it reads.</summary>
    public static void ExpandCustomFunctions(FormulaField field, List<TslvRecord> records)
    {
        var report = new ReportBuilder();
        report.Fields.Add(field);
        ExpandCustomFunctionCalls(records, report);
    }

    // The parser takes a formula with one of these names for a selection or a condition, and gives the report no field for it.
    private static bool Reserved(string name) => name is "Record Selection" or "Group Selection" || name.Contains("_Visibility", StringComparison.Ordinal) ||
        name.StartsWith("Group #", StringComparison.Ordinal) || ObjectFormatHookNames.Contains(name);

    // The reference follows the object's header, which is a record of its own: 158, or 174 for a picture.
    private static string? PlacedReference(byte[] data) =>
        data.Length >= 8 && data[0] == 0xF8 && (data[1] is 158 or 174) && BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(4)) is >= 0 and var size && size <= data.Length - 8
            ? new TslvRecord { Data = data }.ReadMutf8String(8 + size, out _) : null;

    // A column whose name looks spelled goes along, so that it comes back as it was.
    private static bool Unread(string? reference) => reference != null &&
        (Short(reference) || (Marked(Summarized(reference)) ? SpellText(reference) != reference : Spelled.IsMatch(reference)));

    // A column that the parser takes for something else than a reference.
    private static bool Short(string reference) =>
        reference is { Length: < 5 } and [not ('@' or '?' or '#' or '%'), ..] && reference.IndexOf('.') is > 0 and var dot && dot < reference.Length - 1;

    private static string Summarized(string reference) => ParseSummaryPrefix(reference) is (not null, var rest) ? rest : reference;

    // A formula, a parameter or an SQL expression. The layout finds a running total by its place in the field list.
    private static bool Marked(string reference) => reference is ['@' or '?' or '%', _, ..];

    private static bool Plain(char c) => c is >= ' ' and < '\x7F';

    // The mark of a formula stays, and a period in its name is no longer one between a table and a column.
    private static string SpellText(string text)
    {
        string name = Summarized(text);
        bool period = Marked(name) && name.Contains('.'), reserved = name is ['@', .. var formula] && Reserved(formula);
        // A name that already has such a group of characters must come back as it was too.
        bool brief = Short(text);
        if (!period && !reserved && !brief && text.All(Plain) && !Spelled.IsMatch(text)) return text;
        var result = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
            if (!Plain(text[i]) || text[i] == '~' || brief && i == 0 || period && text[i] == '.' && i >= text.Length - name.Length || reserved && i == text.Length - name.Length + 1)
                result.Append('~').Append(((int)text[i]).ToString("X4", CultureInfo.InvariantCulture)).Append('~');
            else result.Append(text[i]);
        return result.ToString();
    }

    private static string Stored(string text) =>
        Spelled.Replace(text, m => ((char)int.Parse(m.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());

    // Spells the texts of a record and of the records in it. An object's own header keeps its name.
    private static byte[] Spell(byte[] data)
    {
        using var result = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        for (int at = 0; at < data.Length;)
        {
            int size = at + 8 <= data.Length && data[at] == 0xF8 ? BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at + 4)) : -1;
            if (size >= 0 && size <= data.Length - at - 8)
            {
                byte tag = data[at + 1];
                byte[] body = data[(at + 8)..(at + 8 + size)];
                if (tag != 158)
                {
                    for (int i = 0; i < body.Length; i++) body[i] ^= tag;
                    body = Spell(body);
                    for (int i = 0; i < body.Length; i++) body[i] ^= tag;
                }
                result.Write(data, at, 4);
                BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
                result.Write(length);
                result.Write(body);
                at += 8 + size;
            }
            else if (Text(at, out int used) is { } text)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(SpellText(text));
                BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length + 1);
                result.Write(length);
                result.Write(bytes);
                result.WriteByte(0);
                at += used;
            }
            else result.WriteByte(data[at++]);
        }
        return result.ToArray();

        string? Text(int at, out int used)
        {
            used = 0;
            if (at + 6 > data.Length || BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at)) is not (>= 2 and var n) || n > data.Length - at - 4) return null;
            var bytes = data.AsSpan(at + 4, n - 1);
            if (data[at + 3 + n] != 0 || bytes.ContainsAnyInRange<byte>(0, 0x1F)) return null;
            used = 4 + n;
            try { return StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException) { return null; }
        }
    }

    // The parser looks up the type of the field that an object shows.
    private static ReportField? SpelledCopy(ReportField field)
    {
        switch (field)
        {
            case FormulaField formula when Mark(formula.Name, '@') is var name && name != formula.Name:
                return new FormulaField { Name = name, FormulaText = formula.FormulaText, Syntax = formula.Syntax, ResultType = formula.ResultType,
                    DateOnly = formula.DateOnly, DefaultValuesForNulls = formula.DefaultValuesForNulls };
            case ParameterField parameter when Mark(parameter.Name, '?') is var name && name != parameter.Name:
                return new ParameterField { Name = name, DataType = parameter.DataType, DateOnly = parameter.DateOnly, Currency = parameter.Currency,
                    AllowMultipleValues = parameter.AllowMultipleValues };
            case DatabaseField column when SpellText(column.TableName) != column.TableName || SpellText(column.ColumnName) != column.ColumnName:
                return new DatabaseField { Name = SpellText(column.Name), ColumnName = SpellText(column.ColumnName), TableName = SpellText(column.TableName),
                    DataType = column.DataType, DateOnly = column.DateOnly, TimeOnly = column.TimeOnly, Currency = column.Currency };
            default: return null;
        }
        static string Mark(string name, char mark) => Marked(name) ? SpellText(name) : SpellText(mark + name)[1..];
    }

    // An object with the stored names of its fields, or null for one that shows no field.
    private static ReportObject? Named(ReportObject found)
    {
        static List<string> Names(List<string> names) => names.Select(Stored).ToList();
        switch (found)
        {
            case FieldObject field:
                return new FieldObject { Name = field.Name, FieldName = Stored(field.FieldName), SummaryFunction = field.SummaryFunction, PercentageOfGroupLevel = field.PercentageOfGroupLevel,
                    Bounds = field.Bounds, Format = field.Format, SuppressFormula = field.SuppressFormula, SuppressOverride = field.SuppressOverride };
            case ImageObject { Source: ImageSourceKind.Database } picture:
                return new ImageObject { Name = picture.Name, Source = picture.Source, FieldName = Stored(picture.FieldName), Bounds = picture.Bounds, Format = picture.Format,
                    SuppressFormula = picture.SuppressFormula, SuppressOverride = picture.SuppressOverride };
            case CrossTabObject grid:
                for (int i = 0; i < grid.Cells.Count; i++) grid.Cells[i] = grid.Cells[i] with { FieldName = Stored(grid.Cells[i].FieldName) };
                return grid;
            case ChartObject chart:
                return new ChartObject
                {
                    Name = chart.Name, Bounds = chart.Bounds, Format = chart.Format, SuppressFormula = chart.SuppressFormula, SuppressOverride = chart.SuppressOverride,
                    Title = Stored(chart.Title), Kind = chart.Kind, Stacking = chart.Stacking, CategoryFields = Names(chart.CategoryFields), CategoryConditions = chart.CategoryConditions,
                    SeriesField = Stored(chart.SeriesField), SeriesFunction = chart.SeriesFunction, CategoryAxisTitle = Stored(chart.CategoryAxisTitle), ValueAxisTitle = Stored(chart.ValueAxisTitle),
                    ShowLegend = chart.ShowLegend, LegendPosition = chart.LegendPosition, ValueAxisGridLines = chart.ValueAxisGridLines, CategoryAxisGridLines = chart.CategoryAxisGridLines,
                    TitleFont = chart.TitleFont, CategoryAxisTitleFont = chart.CategoryAxisTitleFont, ValueAxisTitleFont = chart.ValueAxisTitleFont, LegendFont = chart.LegendFont,
                    CategoryLabelFont = chart.CategoryLabelFont, ValueLabelFont = chart.ValueLabelFont, ChartIndex = chart.ChartIndex
                };
            default: return null;
        }
    }

    private static bool Differs(ReportObject before, ReportObject after) => (before, after) switch
    {
        (FieldObject a, FieldObject b) => a.FieldName != b.FieldName || a.SummaryFunction != b.SummaryFunction || b.FieldName is ['@', .. var formula] && Reserved(formula),
        (CrossTabObject a, CrossTabObject b) => !a.Cells.SequenceEqual(b.Cells),
        (ChartObject a, ChartObject b) => a.SeriesField != b.SeriesField || a.SeriesFunction != b.SeriesFunction || !a.CategoryFields.SequenceEqual(b.CategoryFields),
        _ => false
    };

    // Splitting "@Avg. price" made "@Avg" the table of a column named " price".
    private static void ForgetFormulaTables(ReportDefinition report, ReportBuilder again)
    {
        foreach (var column in report.Fields.OfType<DatabaseField>().Where(f => Marked(Summarized(f.TableName))))
        {
            var tables = report.DataSources.SelectMany(s => s.Tables).Where(t => t.Columns.Any(c => c.Name.Equals(column.ColumnName, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
            column.TableName = again.Fields.OfType<DatabaseField>().FirstOrDefault(f => f.ColumnName == column.ColumnName && f.TableName.Length > 0)?.TableName
                ?? (tables is [var table] ? table.Alias : "");
        }
    }
}
