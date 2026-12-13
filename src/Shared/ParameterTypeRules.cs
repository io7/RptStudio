using System.Collections.Generic;
using System.Linq;

namespace RptStudio;

// The editor and the native validator use the same capabilities. Each owns its messages and state.
internal static class ParameterTypeRules
{
    internal static IReadOnlyList<string> Types { get; } =
        ["String", "Number", "Currency", "Boolean", "Date", "Time", "DateTime"];

    internal static bool IsKnownType(string? type) => type != null && Types.Contains(type);

    internal static bool AllowsRange(string? type) => type != "Boolean" && IsKnownType(type);

    internal static bool AllowsLengthLimits(string? type) => type == "String";

    internal static bool AllowsEditMask(string? type) => type == "String";

    internal static bool AllowsValueBounds(string? type) => type is not ("String" or "Boolean") && IsKnownType(type);
}
