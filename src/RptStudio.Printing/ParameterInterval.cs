using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;

namespace RptStudio.Printing;

public sealed record ParameterInterval(string? Lower, string? Upper, bool IncludeLower = true, bool IncludeUpper = true)
{
    internal static string Kind(ParameterField field) => field.DataType switch
    {
        "String" => "String",
        "DateTime" when field.DateOnly => "Date",
        "DateTime" => "DateTime",
        "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Decimal" or "Currency" => "Number",
        _ => throw new ArgumentException($"Preview does not support {field.DataType} ranges for '{field.Name}'.")
    };

    // The model has one type for a time and for a date and time. Only a time has a bound without a date.
    private static bool IsTime(ParameterField field, string bound) => field.DataType == "DateTime" && !field.DateOnly && bound.Length == 8 && bound[2] == ':';

    internal bool HasTime(ParameterField field) => Lower != null && IsTime(field, Lower) || Upper != null && IsTime(field, Upper);

    internal string KindOf(ParameterField field) => (Lower ?? Upper) is { } bound && IsTime(field, bound) ? "Time" : Kind(field);

    internal static ParameterInterval FromNative(ParameterField field, XElement value, bool caseInsensitive)
    {
        (string? Value, bool Inclusive) Bound(string element)
        {
            string? text = (string?)value.Element(value.Name.Namespace + element);
            string? kind = (string?)value.Element(value.Name.Namespace + (element + "Type"));
            return kind switch
            {
                "Unbounded" => (null, false),
                "Inclusive" or "Exclusive" when text != null =>
                    (Normalize(field, text, true), kind == "Inclusive"),
                _ => throw new InvalidDataException($"The saved range of '{field.Name}' has an unreadable {element}.")
            };
        }
        var lower = Bound("LBound");
        var upper = Bound("UBound");
        return new ParameterInterval(lower.Value, upper.Value, lower.Inclusive, upper.Inclusive).Validate(field, caseInsensitive);
    }

    internal static ParameterInterval NativePoint(ParameterField field, string value)
    {
        string point = Normalize(field, value, true);
        return new ParameterInterval(point, point);
    }

    internal static ParameterInterval JsonPoint(ParameterField field, JsonElement value, bool caseInsensitive) =>
        FromJson(field, JsonSerializer.SerializeToElement(new { lower = value, upper = value }), caseInsensitive);

    internal static ParameterInterval FromJson(ParameterField field, JsonElement input, bool caseInsensitive)
    {
        string? lower = null, upper = null;
        bool includeLower = true, includeUpper = true;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in input.EnumerateObject())
        {
            if (!seen.Add(prop.Name)) throw new ArgumentException($"Duplicate '{prop.Name}' for '{field.Name}'.");
            switch (prop.Name.ToLowerInvariant())
            {
                case "lower": lower = End(prop.Value); break;
                case "upper": upper = End(prop.Value); break;
                case "includelower" when prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    includeLower = prop.Value.GetBoolean(); break;
                case "includeupper" when prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    includeUpper = prop.Value.GetBoolean(); break;
                default: throw new ArgumentException($"Unknown or invalid range property '{prop.Name}' for '{field.Name}'.");
            }
        }
        if (!seen.Contains("lower") && !seen.Contains("upper"))
            throw new ArgumentException($"Supply a lower or upper bound for '{field.Name}'. Use null for an open end.");
        return new ParameterInterval(lower, upper, includeLower, includeUpper).Validate(field, caseInsensitive);

        string? End(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => Normalize(field, e.GetString()!, false),
            JsonValueKind.Number when Kind(field) == "Number" => Normalize(field, e.ToString(), false),
            _ => throw new ArgumentException($"Invalid bound for '{field.Name}'.")
        };
    }

    private static string Normalize(ParameterField field, string text, bool native)
    {
        var culture = CultureInfo.InvariantCulture;
        string kind = Kind(field);
        if (kind == "String") return text;
        if (kind == "Number" && decimal.TryParse(text, NumberStyles.Float, culture, out var number))
        {
            // The formula parser needs a plain decimal literal. G29 can emit an
            // exponent. Keep integer zeroes when removing the fractional padding.
            string literal = number.ToString(culture);
            if (literal.Contains('.')) literal = literal.TrimEnd('0').TrimEnd('.');
            // TryParse can round a boundary, including a nonzero value to zero.
            // An exact conversion keeps the significant digits of the mantissa.
            if (SignificantDigits(text) != SignificantDigits(literal))
                throw new ArgumentException($"The bound '{text}' for '{field.Name}' needs more precision than a decimal can store.");
            return literal;
        }
        if (kind == "Date")
        {
            if (native && DateOnly.TryParseExact(text, "'Date('yyyy','MM','dd')'", culture, DateTimeStyles.None, out var date) ||
                DateOnly.TryParseExact(text, "yyyy-MM-dd", culture, DateTimeStyles.None, out date))
                return date.ToString("yyyy-MM-dd", culture);
        }
        if (kind == "DateTime")
        {
            if (TimeOnly.TryParseExact(text, native ? ["'Time('HH','mm','ss')'", "HH:mm:ss"] : ["HH:mm:ss"], culture, DateTimeStyles.None, out var time))
                return time.ToString("HH:mm:ss", culture);
            string[] formats = native ? ["'DateTime('yyyy','MM','dd','HH','mm','ss')'", "yyyy-MM-ddTHH:mm:ss"] : ["yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm"];
            if (DateTime.TryParseExact(text, formats, culture, DateTimeStyles.None, out var stamp))
                return stamp.ToString("yyyy-MM-ddTHH:mm:ss", culture);
        }
        throw new ArgumentException($"Invalid {kind} bound '{text}' for '{field.Name}'.");
    }

    private static string SignificantDigits(string value)
    {
        int exponent = value.IndexOfAny(['e', 'E']);
        if (exponent >= 0) value = value[..exponent];
        return value.Trim().TrimStart('+', '-').Replace(".", "", StringComparison.Ordinal).Trim('0');
    }

    private ParameterInterval Validate(ParameterField field, bool caseInsensitive)
    {
        if (Lower != null && Upper != null)
        {
            int order = Kind(field) switch
            {
                "Number" => decimal.Parse(Lower, NumberStyles.Float, CultureInfo.InvariantCulture)
                    .CompareTo(decimal.Parse(Upper, NumberStyles.Float, CultureInfo.InvariantCulture)),
                "String" => CompareText(Lower, Upper, caseInsensitive),
                _ => string.CompareOrdinal(Lower, Upper)
            };
            if (order > 0) throw new ArgumentException($"The lower bound of '{field.Name}' exceeds its upper bound.");
        }
        return this;
    }

    private static int CompareText(string left, string right, bool ignoreCase) => FormulaEngine.CompareText(left, right, ignoreCase);

    internal bool ContainsText(string value, bool ignoreCase)
    {
        if (Lower != null)
        {
            int lower = CompareText(value, Lower, ignoreCase);
            if (lower < 0 || lower == 0 && !IncludeLower) return false;
        }
        if (Upper == null) return true;
        int upper = CompareText(value, Upper, ignoreCase);
        return upper < 0 || upper == 0 && IncludeUpper;
    }

    internal object FormulaValue(ParameterField field)
    {
        object? Bound(string? value) => value == null ? null : field.DataType switch
        {
            "Currency" => new { currency = decimal.Parse(value, CultureInfo.InvariantCulture) },
            "DateTime" => new { date = value.Replace('T', ' ') },
            "String" => value,
            _ => decimal.Parse(value, CultureInfo.InvariantCulture)
        };
        return new { lower = Bound(Lower), upper = Bound(Upper), includeLower = IncludeLower, includeUpper = IncludeUpper };
    }

    internal string Contains(string operand, ParameterField field)
    {
        var parts = new List<string>();
        if (Lower != null) parts.Add(operand + (IncludeLower ? " >= " : " > ") + Literal(field, Lower));
        if (Upper != null) parts.Add(operand + (IncludeUpper ? " <= " : " < ") + Literal(field, Upper));
        return parts.Count == 0 ? "(Not IsNull(" + operand + "))" : "(" + string.Join(" And ", parts) + ")";
    }

    internal static string Literal(ParameterField field, string value) => IsTime(field, value) ? "Time(" + value.Replace(':', ',') + ")" : Kind(field) switch
    {
        "String" => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"",
        "Date" => "Date(" + value.Replace('-', ',') + ")",
        "DateTime" => "DateTime(" + value.Replace('-', ',').Replace('T', ',').Replace(':', ',') + ")",
        _ => DecimalLiteral(value)
    };

    // A plain formula literal can pass through Double and round a bound onto
    // an adjacent row. The converter maps CCur to a decimal conversion. Supply
    // integer digits only so parsing never depends on the local decimal separator.
    private static string DecimalLiteral(string value)
    {
        if (value.Length <= 15) return value;
        int point = value.IndexOf('.');
        string digits = value.Replace(".", "", StringComparison.Ordinal).TrimStart('-');
        string number = $"CCur(\"{digits}\")";
        if (point >= 0)
        {
            string scale = "1" + new string('0', value.Length - point - 1);
            number = $"({number} / CCur(\"{scale}\"))";
        }
        return value[0] == '-' ? $"(CCur(\"0\") - {number})" : number;
    }
}

public sealed record RangePrompt(string Name, string Prompt, string Type, IReadOnlyList<ParameterInterval> Values)
{
    // The prompt panels add and remove entries of a multiple-value parameter.
    public bool Multiple { get; init; }
    // A parameter can also take single values, stored here as a range from the value to itself.
    public bool Discrete { get; init; }
}
