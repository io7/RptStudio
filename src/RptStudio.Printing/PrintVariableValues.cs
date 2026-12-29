using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// Pure value parsing, duplicate comparison, tag decoding, page numbering and display formatting
// shared by print-time formula evaluation.
internal static class PrintVariableValues
{
    // The same logical page range drives the renderer's Page N of M fields.
    // A group footer with Reset Page Number After starts a new range.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LogicalTotalPages")]
    private static extern int LogicalTotalPages(Pages pages, Page page);

    internal static FormulaEngine.PrintPosition[] NumberPages(Pages pages)
    {
        var result = new FormulaEngine.PrintPosition[pages.Count];
        for (int start = 0; start < pages.Count;)
        {
            int count = LogicalTotalPages(pages, pages[start]);
            if (count < 1 || count > pages.Count - start) throw new FormatException("The print engine returned an invalid page range.");
            for (int n = 0; n < count; n++) result[start + n] = new(n + 1, count);
            start += count;
        }
        return result;
    }

    internal static object? DuplicateValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
        JsonValueKind.Null => null,
        _ => value.GetRawText()
    };

    internal static bool SameDuplicateValue(object? previous, object? current) =>
        previous is string a && current is string b
            ? a.AsSpan().TrimEnd().Equals(b.AsSpan().TrimEnd(), StringComparison.OrdinalIgnoreCase)
            : Equals(previous, current);

    internal static int ReadNumber(ref ReadOnlySpan<char> tag, string name, int minimum)
    {
        int end = tag.IndexOf('|');
        if (end < 0 || !int.TryParse(tag[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number < minimum)
            throw new FormatException($"The renderer could not identify the {name} at this placement.");
        tag = tag[(end + 1)..];
        return number;
    }

    // A currency amount, as the formula engine reads it.
    internal sealed record CurrencyInput([property: System.Text.Json.Serialization.JsonPropertyName("currency")] decimal Amount);

    internal static object Scalar(string value, string type) => type switch
    {
        "Byte" or "Int16" or "Int32" or "Int64" or "Integer" or "Single" or "Double" or "Float" =>
            double.Parse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture),
        "Decimal" => decimal.Parse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture),
        "Currency" => new CurrencyInput(decimal.Parse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture)),
        "Boolean" => value == "1" ? true : value == "0" ? false : bool.Parse(value),
        "Date" or "DateTime" or "Time" => new PrintDisplayFormats.DateInput(value.Replace('T', ' ')),
        "String" => value,
        _ => throw new FormatException($"Unsupported print formula input type {type}.")
    };

    internal static string Format(JsonElement value, string? format, string? language)
    {
        var culture = string.IsNullOrWhiteSpace(language) ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(language);
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble().ToString(format, culture),
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Object when value.TryGetProperty("iso", out var iso) => string.IsNullOrEmpty(format) ?
                value.GetProperty("display").GetString()! : DateTime.ParseExact(iso.GetString()!, "yyyy-MM-ddTHH:mm:ss",
                    CultureInfo.InvariantCulture).ToString(format, culture),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            JsonValueKind.Null => "",
            _ => throw new FormatException("The placed print formula must return a scalar value.")
        };
    }
}
