using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RptStudio.Core;

/// <summary>One named group of a specified order. A record goes to the first group in the list whose condition it meets.</summary>
/// <param name="Operator">One of <see cref="NamedGroupConditions.TextOperators"/>. "Formula" holds the condition itself in Value.</param>
/// <param name="Value">What the group field is compared with. "OneOf" separates its values with semicolons.</param>
public sealed record NamedGroup(string Name, string Operator, string Value)
{
    /// <summary>The last value of a "Between" condition.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? To { get; init; }
}

/// <summary>The additional settings for specified order, a formula or an existing Top or Bottom N.</summary>
public sealed record GroupOrderDetails
{
    /// <summary>How many groups to keep in an existing Top or Bottom N.</summary>
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RankCount { get; init; }
    /// <summary>The named groups in the order they print. Null for a group whose order is a formula.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NamedGroup>? Named { get; init; }
    /// <summary>The records of no named group: "Together" in one last group, "Separate" in the groups of their own values, or "Discard".</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Others { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OthersName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Formula { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Syntax { get; init; }

    // The stored condition of each named group, which the print evaluates.
    internal IReadOnlyList<string>? Conditions { get; init; }
}

/// <summary>Choose Ascending, Descending, Specified or Formula, or revise an existing ranking with Top or Bottom.</summary>
public sealed record GroupOrderChange(string Scope, string Group, string Order, GroupOrderDetails? Details = null);

/// <summary>The condition of a named group as the editors show it, and as the formula text a report stores.</summary>
internal static partial class NamedGroupConditions
{
    // LayoutGroup is a record and compares this list by reference.
    internal static readonly IReadOnlyList<string> TextOperators = Array.AsReadOnly<string>(["Equal", "NotEqual", "OneOf", "Less", "LessOrEqual", "Greater",
        "GreaterOrEqual", "Between", "StartsWith", "Like", "Formula"]);
    internal static readonly IReadOnlyList<string> NumberOperators = Array.AsReadOnly<string>(["Equal", "NotEqual", "OneOf", "Less", "LessOrEqual", "Greater",
        "GreaterOrEqual", "Between", "Formula"]);

    private static readonly (string Name, string Sign)[] Signs = [("NotEqual", "<>"), ("LessOrEqual", "<="), ("GreaterOrEqual", ">="),
        ("Equal", "="), ("Less", "<"), ("Greater", ">"), ("StartsWith", "startswith"), ("Like", "like")];

    /// <summary>The stored type decides how a value is written: a text in quotes, a currency with its sign and a whole number without decimals.</summary>
    internal enum ValueKind { Text, Whole, Number, Currency }

    internal static ValueKind? Kind(byte nativeType) => ReportScripts.ResultKind(nativeType) switch
    {
        7 => ValueKind.Text, 2 => ValueKind.Currency, 1 => nativeType < 6 ? ValueKind.Whole : ValueKind.Number, _ => null
    };

    /// <summary>A stored condition as the editors show it. One that they have no operator for keeps its formula.</summary>
    // A value on several lines fits none of the editors' text boxes.
    internal static NamedGroup Describe(string name, string condition, string field, ValueKind? kind)
    {
        var formula = new NamedGroup(name, "Formula", condition);
        if (kind == null || Comparison().Match(condition) is not { Success: true } match ||
            !match.Groups["field"].Value.Equals(field, StringComparison.OrdinalIgnoreCase)) return formula;
        string sign = match.Groups["sign"].Value.ToLowerInvariant();
        string[] values = match.Groups["value"].Captures.Select(c => Text(c.Value, kind.Value)).OfType<string>().ToArray();
        if (values.Length != match.Groups["value"].Captures.Count || values.Any(v => v.Any(char.IsControl))) return formula;
        if (match.Groups["list"].Success)
            // Semicolons separate the values in the editors, so a value that holds one stays in the formula.
            return sign == "in" && !values.Any(v => v.Contains(';') || v.Length == 0 || v != v.Trim()) ? new(name, "OneOf", string.Join("; ", values)) : formula;
        if (match.Groups["to"].Success) return sign == "in" ? new(name, "Between", values[0]) { To = values[1] } : formula;
        string? named = Signs.FirstOrDefault(s => s.Sign == sign).Name;
        return named == null || named is "StartsWith" or "Like" && kind != ValueKind.Text ? formula : new(name, named, values[0]);
    }

    private static string? Text(string literal, ValueKind kind) => kind == ValueKind.Text
        ? literal[0] == '"' ? literal[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : null
        : literal[0] == '"' || literal.Contains('$') != (kind == ValueKind.Currency) ? null : literal.Replace("$", "", StringComparison.Ordinal);

    /// <summary>The formula text of a condition that an editor sends.</summary>
    internal static string Format(NamedGroup group, string field, ValueKind kind)
    {
        string reference = "{" + field + "}";
        var operators = kind == ValueKind.Text ? TextOperators : NumberOperators;
        if (!operators.Contains(group.Operator)) throw new ArgumentException($"Choose how the group \"{group.Name}\" compares its field.");
        if (group.Operator == "Formula")
            return string.IsNullOrWhiteSpace(group.Value) ? throw new ArgumentException($"Enter the formula of the group \"{group.Name}\".")
                : NativeFormula.NormalizeLineBreaks(group.Value.Trim());
        if (group.Operator == "OneOf")
        {
            var values = group.Value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (values.Length == 0) throw new ArgumentException($"Enter the values of the group \"{group.Name}\", with a semicolon between them.");
            return $"{reference} in [{string.Join(", ", values.Select(v => Literal(v, group.Name, kind)))}]";
        }
        if (group.Operator == "Between")
        {
            string from = Literal(group.Value, group.Name, kind), to = Literal(group.To ?? "", group.Name, kind);
            if (kind != ValueKind.Text && Number(group.Value) > Number(group.To!))
                throw new ArgumentException($"The first value of the group \"{group.Name}\" is larger than its last value.");
            return $"{reference} in {from} to {to}";
        }
        return $"{reference} {Signs.First(s => s.Name == group.Operator).Sign} {Literal(group.Value, group.Name, kind)}";
    }

    private static decimal? Number(string value) => decimal.TryParse(value.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
        CultureInfo.InvariantCulture, out var number) ? number : null;

    private static string Literal(string value, string name, ValueKind kind)
    {
        if (kind == ValueKind.Text)
        {
            if (value.Length == 0) throw new ArgumentException($"Enter a value for the group \"{name}\".");
            if (value.Any(char.IsControl)) throw new ArgumentException($"The value of the group \"{name}\" cannot hold a line break or another control character.");
            return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }
        var number = Number(value) ?? throw new ArgumentException($"Enter a number for the group \"{name}\", for example 1250.50.");
        string digits = Math.Abs(number).ToString(kind == ValueKind.Whole ? "0.############################" : "0.00##########################", CultureInfo.InvariantCulture);
        return (number < 0 ? "-" : "") + (kind == ValueKind.Currency ? "$" : "") + digits;
    }

    [GeneratedRegex(@"^\s*\{(?<field>[^{}]+)\}\s*(?<sign><>|<=|>=|=|<|>|\bin\b|\bstartswith\b|\blike\b)\s*(?:(?<list>\[)\s*(?<value>" + Constant +
        @")(?:\s*,\s*(?<value>" + Constant + @"))*\s*\]|(?<value>" + Constant + @")(?:\s+(?<to>to)\s+(?<value>" + Constant + @"))?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Comparison();
    private const string Constant = @"""(?:[^""]|"""")*""|-?\$?\d+(?:\.\d+)?";
}
