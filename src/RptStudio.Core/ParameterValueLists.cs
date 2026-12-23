using System.Globalization;
using System.Text;

namespace RptStudio.Core;

/// <summary>A row that a fetch or an import offers for a list of values. <c>Where</c> names it in a message, as "line 3" or "row 3".</summary>
public sealed record ParameterListRow(string? Value, string? Description, string Where);

/// <summary>The dialog's minimum and maximum value and length, which each fetched or imported value must meet, as OK checks.</summary>
public sealed record ParameterListLimits(string? MinValue, string? MaxValue, int? MinLength, int? MaxLength);

/// <summary>The list of values after a fetch or an import, and a sentence that says what changed.</summary>
public sealed record ParameterListResult(IReadOnlyList<ParameterListValue> Values, string Message);

/// <summary>
/// Fills a parameter's static list of values from rows that a data source or a file supplies. The value is the key that
/// the report compares and keeps its type; the description is only its label. A refused attempt throws, so the caller keeps
/// the list it had. Nothing here is stored: the result goes back to the dialog, and OK saves it as any edited list.
/// </summary>
public static class ParameterValueLists
{
    /// <summary>The most values a list may hold after a fetch or an import.</summary>
    public const int MaxValues = 10_000;
    /// <summary>The largest file that Import reads.</summary>
    public const int MaxFileBytes = 1024 * 1024;

    /// <summary>The most text, values and labels together, that a list may hold after a fetch or an import.</summary>
    public const int MaxListBytes = 1024 * 1024;

    public static ParameterListResult Merge(string type, IReadOnlyList<ParameterListValue>? current, IEnumerable<ParameterListRow> incoming,
        bool replace, string source, string? defaultValue = null, ParameterListLimits? limits = null)
    {
        if (!ParameterTypeRules.IsKnownType(type ?? ""))
            throw new ArgumentException("Choose a parameter type: String, Number, Currency, Boolean, Date, Time or DateTime.");
        var shape = new ParameterDefinition
        {
            Name = "List", Type = type!, MinValue = Label(limits?.MinValue), MaxValue = Label(limits?.MaxValue),
            MinLength = limits?.MinLength, MaxLength = limits?.MaxLength
        };

        // The dialog drops a row with neither a value nor a description, as OK does. Replace drops every row, so a row
        // that OK would refuse, as after a change of type, leaves the list with the others.
        var list = new List<ParameterListValue>();
        var listed = new Dictionary<string, int>(StringComparer.Ordinal);
        var dropped = new List<string>();
        int number = 0;
        foreach (var row in current ?? [])
        {
            number++;
            if (row is null || string.IsNullOrEmpty(row.Value) && string.IsNullOrEmpty(row.Description)) continue;
            if (string.IsNullOrEmpty(row.Value))
            {
                if (replace) continue;
                throw new ArgumentException($"Enter a value in row {number} of the list before you add more values.");
            }
            string value;
            try
            {
                value = shape.Canonical(row.Value, $"value in row {number} of the list");
                if (type is "Number" or "Currency") Exact(row.Value, value, $"row {number} of the list");
            }
            catch (ArgumentException) when (replace)
            {
                dropped.Add(row.Value);
                continue;
            }
            if (!listed.TryAdd(Key(type!, value), list.Count))
            {
                if (replace) continue;
                throw new ArgumentException($"The list of values has {ParameterDefinition.Show(value)} twice. Remove one before you add more values.");
            }
            list.Add(new(value, Label(row.Description)));
        }

        var offered = new List<ParameterListValue>();
        var first = new Dictionary<string, (int Index, string Where)>(StringComparer.Ordinal);
        int merged = 0;
        bool blank = false;
        foreach (var row in incoming)
        {
            string? label = Label(row.Description);
            // A file row with a label needs its value. A database null has no value to offer.
            if (string.IsNullOrEmpty(row.Value))
            {
                if (row.Value == "" && label != null) throw new ArgumentException($"There is a label but no value on {row.Where}.");
                blank = true;
                continue;
            }
            string value = shape.Canonical(row.Value, "value on " + row.Where);
            if (type is "Number" or "Currency") Exact(row.Value, value, row.Where);
            shape.CheckLimits(value, row.Where);
            if (label != null) ParameterDefinition.CheckText(label, "label on " + row.Where);
            string key = Key(type!, value);
            if (first.TryGetValue(key, out var earlier))
            {
                string? before = offered[earlier.Index].Description;
                if (before == label) { merged++; continue; }
                throw new ArgumentException($"The value {ParameterDefinition.Show(value)} has two labels: {ParameterDefinition.Show(before ?? "")} on {earlier.Where} " +
                    $"and {ParameterDefinition.Show(label ?? "")} on {row.Where}. Give each value one label.");
            }
            if (offered.Count >= MaxValues) throw TooMany();
            first.Add(key, (offered.Count, row.Where));
            offered.Add(new(value, label));
        }
        if (offered.Count == 0) throw new ArgumentException($"{source} has no values. The list is unchanged.");

        var message = new StringBuilder();
        List<ParameterListValue> result;
        if (replace)
        {
            result = offered;
            var removed = list.Where(v => !first.ContainsKey(Key(type!, v.Value))).Select(v => v.Value).Concat(dropped).ToArray();
            message.Append($"Replaced the list with {Count(offered.Count, "value")} from {source}.");
            if (removed.Length > 0)
                message.Append(" Removed: ").Append(string.Join(", ", removed.Take(5).Select(ParameterDefinition.Show)))
                    .Append(removed.Length > 5 ? $" and {removed.Length - 5} more." : ".");
        }
        else
        {
            result = [.. list];
            int added = 0, present = 0, kept = 0;
            foreach (var value in offered)
            {
                if (listed.TryGetValue(Key(type!, value.Value), out int index))
                {
                    if (result[index].Description == value.Description) present++;
                    else kept++;
                    continue;
                }
                if (result.Count >= MaxValues) throw TooMany();
                result.Add(value);
                added++;
            }
            if (added == 0) message.Append($"Every value from {source} is in the list already. The list is unchanged.");
            else message.Append($"Added {Count(added, "value")} from {source}.");
            if (added > 0 && present > 0) message.Append($" {Count(present, "value")} {(present == 1 ? "was" : "were")} in the list already.");
            if (kept > 0)
                message.Append($" {Count(kept, "value")} in the list already {(kept == 1 ? "keeps its" : "keep their")} current label. Use Replace the list to take the new labels.");
        }
        // The dialog sends the list back with every later request and with OK, so it stays well inside their limits.
        if (result.Sum(v => (long)Encoding.UTF8.GetByteCount(v.Value) + Encoding.UTF8.GetByteCount(v.Description ?? "")) > MaxListBytes)
            throw new ArgumentException($"A list of values can hold up to {MaxListBytes / (1024 * 1024)} MiB of values and labels. The list is unchanged.");
        if (merged > 0) message.Append($" {Count(merged, "repeated row")} with the same value and label {(merged == 1 ? "was" : "were")} added once.");
        if (blank) message.Append(" Rows without a value were left out.");
        if (!string.IsNullOrEmpty(defaultValue))
        {
            string? fallback = null;
            try { fallback = shape.Canonical(defaultValue, "default value"); }
            catch (ArgumentException) { }
            if (fallback != null && !result.Any(v => Key(type!, v.Value) == Key(type!, fallback)))
                message.Append($" The default value {ParameterDefinition.Show(fallback)} is not in the list.");
        }
        return new(result, message.ToString());

        static ArgumentException TooMany() =>
            new($"A list of values can hold up to {MaxValues.ToString("N0", CultureInfo.InvariantCulture)} values. The list is unchanged.");
    }

    // A number parameter keeps a double, and the report stores it times 100. A key that would change on the way, and two
    // keys that would become one, are refused. "1.50" and "100.0000" keep their value and pass.
    private static void Exact(string given, string canonical, string where)
    {
        // A text that the type check reads but that is not plain decimal digits (a trailing NUL character) is refused too.
        string? exact = DecimalForm(given), kept = DecimalForm(canonical);
        if (exact == null || kept == null || exact != kept || NativeParameterRecord.StoredNumber(canonical) != canonical)
            throw new ArgumentException($"The value {ParameterDefinition.Show(given.Trim())} on {where} has more digits than a number parameter keeps. " +
                "Use a String parameter for this column.");
    }

    private static readonly System.Text.RegularExpressions.Regex DecimalText =
        new(@"\A([+-]?)(\d*)(?:\.(\d*))?(?:[eE]([+-]?)(\d+))?\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The exact decimal value of a number's text, as sign, significant digits and exponent, so that "1.50", "15e-1" and
    /// "1.5" match and no range limits the comparison. Null for text that is not a decimal number. An exponent too large
    /// for any double gives a form that matches no other text.
    /// </summary>
    internal static string? DecimalForm(string text)
    {
        var match = DecimalText.Match(text.Trim());
        string whole = match.Groups[2].Value, fraction = match.Groups[3].Value;
        if (!match.Success || whole.Length + fraction.Length == 0) return null;
        string digits = (whole + fraction).TrimStart('0');
        if (digits.Length == 0) return "0";
        string power = match.Groups[5].Value.TrimStart('0');
        if (power.Length > 9) return "~" + text.Trim();
        long exponent = 0;
        if (power.Length > 0) exponent = long.Parse(power, CultureInfo.InvariantCulture);
        if (match.Groups[4].Value == "-") exponent = -exponent;
        exponent -= fraction.Length;
        int zeros = digits.Length - digits.TrimEnd('0').Length;
        string sign = match.Groups[1].Value == "-" ? "-" : "";
        return sign + digits[..^zeros] + "e" + (exponent + zeros).ToString(CultureInfo.InvariantCulture);
    }

    // The two spellings of zero are one value, as the dialog's own check compares them.
    private static string Key(string type, string canonical) =>
        type is "Number" or "Currency" && double.Parse(canonical, CultureInfo.InvariantCulture) == 0 ? "0" : canonical;

    private static string? Label(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static string Count(int count, string noun) =>
        count.ToString("N0", CultureInfo.InvariantCulture) + " " + noun + (count == 1 ? "" : "s");

    /// <summary>
    /// Read a CSV file of a value and an optional label per line (RFC 4180). A first line of "Value" or "Value,Description"
    /// is a heading. A file whose first line has a semicolon and no comma is read with semicolons, as a spreadsheet saves
    /// it in a language that writes decimal commas.
    /// </summary>
    public static IReadOnlyList<ParameterListRow> ReadCsv(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        var records = Records(text, Separator(text)).ToList();
        if (records.Count > 0 && IsHeading(records[0].Fields)) records.RemoveAt(0);
        var rows = new List<ParameterListRow>();
        foreach (var (line, fields) in records)
        {
            if (fields.Count == 1 && fields[0].Length == 0) continue;
            string where = "line " + line.ToString(CultureInfo.InvariantCulture);
            if (fields.Count > 2)
                throw new ArgumentException($"There are {fields.Count} columns on {where}. Use a value and an optional label on each line.");
            if (rows.Count > MaxValues * 2) throw new ArgumentException("The file has too many lines. The list is unchanged.");
            rows.Add(new(fields[0], fields.Count > 1 ? fields[1] : null, where));
        }
        return rows;
    }

    private static bool IsHeading(List<string> fields) =>
        fields.Count is 1 or 2 && fields[0].Trim().Equals("Value", StringComparison.OrdinalIgnoreCase) &&
        (fields.Count == 1 || fields[1].Trim().Equals("Description", StringComparison.OrdinalIgnoreCase));

    private static char Separator(string text)
    {
        bool quoted = false, semicolon = false;
        foreach (char c in text)
        {
            if (c == '"') quoted = !quoted;
            else if (quoted) continue;
            else if (c == ',') return ',';
            else if (c == ';') semicolon = true;
            else if (c is '\r' or '\n') break;
        }
        return semicolon ? ';' : ',';
    }

    private static IEnumerable<(int Line, List<string> Fields)> Records(string text, char separator)
    {
        int i = 0, line = 1;
        while (i < text.Length)
        {
            int start = line;
            var fields = new List<string>();
            var field = new StringBuilder();
            while (true)
            {
                if (i < text.Length && text[i] == '"')
                {
                    i++;
                    while (true)
                    {
                        if (i >= text.Length) throw new ArgumentException($"A quoted value that starts on line {start} has no closing quote.");
                        char c = text[i++];
                        if (c == '"')
                        {
                            if (i < text.Length && text[i] == '"') { field.Append('"'); i++; continue; }
                            break;
                        }
                        if (c == '\n') line++;
                        field.Append(c);
                    }
                    if (i < text.Length && text[i] != separator && text[i] is not ('\r' or '\n'))
                        throw new ArgumentException($"There is text after a closing quote on line {line}. Put the whole value in quotes.");
                }
                else
                {
                    while (i < text.Length && text[i] != separator && text[i] is not ('\r' or '\n'))
                    {
                        if (text[i] == '"') throw new ArgumentException($"There is a quote inside a value on line {line}. Put the whole value in quotes and double the quote.");
                        field.Append(text[i++]);
                    }
                }
                fields.Add(field.ToString());
                field.Clear();
                if (i < text.Length && text[i] == separator) { i++; continue; }
                break;
            }
            if (i < text.Length && text[i] == '\r') i++;
            if (i < text.Length && text[i] == '\n') i++;
            line++;
            yield return (start, fields);
        }
    }
}
