using System.Xml.Linq;

namespace RptStudio.Printing;

internal static class PrintItemMarks
{
    // Append the new mark to the existing tooltip. The object flow recognizes
    // the variable pass by the start of its expression. Read marks in reverse order.
    internal static void Append(XElement item, string mark)
    {
        XNamespace ns = item.Name.Namespace;
        if (item.Element(ns + "ToolTip") is not { } tooltip)
        {
            item.Add(new XElement(ns + "ToolTip", "=" + mark));
            return;
        }
        string value = tooltip.Value;
        string original = !value.StartsWith('=') ? "\"" + value.Replace("\"", "\"\"") + "\""
            : PrintVariables.IsMarked(value) ? value[1..] : "(" + value[1..] + ")";
        tooltip.Value = "=" + original + " & " + mark;
    }
}
