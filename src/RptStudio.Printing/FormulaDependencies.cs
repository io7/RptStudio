using RptStudio.Core;

namespace RptStudio.Printing;

// Read-time ordering, formatting and the print pass all ask these questions. The
// answer comes from one formula. Following references depends on the report scope.
internal static class FormulaDependencies
{
    // Parsed identifiers are already lower-case. Group fields and adjacent values
    // are separate parser outputs, so they cannot be inferred from identifiers.
    private static bool IsPageIdentifier(string id) => id is "pagenumber" or "totalpagecount" or "pagenofm";

    internal static bool IsRecordIdentifier(string id) =>
        id is "recordnumber" or "onfirstrecord" or "onlastrecord" or "groupnumber";

    internal static bool RequiresPrintPass(string id) => id == "whileprintingrecords" || IsPageIdentifier(id);

    internal static bool UsesPage(FormulaEngine.Check check) => check.Identifiers.Any(IsPageIdentifier);

    internal static bool UsesRecord(FormulaEngine.Check check) =>
        check.Groups.Count != 0 || check.Adjacent.Count != 0 || check.Identifiers.Any(IsRecordIdentifier);

    internal static bool UsesSelectionText(FormulaEngine.Check check) =>
        check.Identifiers.Any(id => id is "recordselection" or "groupselection");

    // These quick scans also see words inside comments, literals and field names.
    // A match identifies a candidate for further inspection.
    internal static bool MayUseSelectionText(string source) =>
        source.Contains("recordselection", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("groupselection", StringComparison.OrdinalIgnoreCase);

    internal static bool MayUsePrintState(string source)
    {
        bool Mentions(string name) => source.Contains(name, StringComparison.OrdinalIgnoreCase);
        return Mentions("whileprintingrecords") || Mentions("pagenumber") || Mentions("groupname") ||
            Mentions("groupnumber") || Mentions("previous") || Mentions("next") || Mentions("recordnumber") ||
            Mentions("onfirstrecord") || Mentions("onlastrecord") || Mentions("totalpagecount") ||
            Mentions("pagenofm") || Mentions("var") || Mentions("global") || Mentions("shared") ||
            Mentions("evaluateafter") || Mentions("beforereadingrecords") || MayUseSelectionText(source);
    }
}
