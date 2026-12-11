using System.Globalization;
using System.Text;

namespace RptStudio.Core;

/// <summary>
/// A minimal element tree over XML text that records where each element starts and ends, so an edit can replace the
/// text of one element and keep every other byte. It reads elements, attributes, text and entity references; a
/// document type, CDATA section or comment inside an element is not supported.
/// </summary>
internal sealed class XmlSpans
{
    internal sealed class Node
    {
        public required string Name { get; init; }
        public int Start { get; init; }
        public int OpenEnd { get; set; }
        public int CloseStart { get; set; }
        public int End { get; set; }
        public bool Empty { get; set; }
        public List<Node> Children { get; } = [];
        public List<(string Name, int ValueStart, int ValueEnd)> Attributes { get; } = [];

        public Node? Child(string name) => Children.FirstOrDefault(c => c.Name == name);
        public IEnumerable<Node> All(string name) => Children.Where(c => c.Name == name);
    }

    public string Text { get; }
    public Node Root { get; }

    private XmlSpans(string text, Node root) => (Text, Root) = (text, root);

    internal static XmlSpans? Parse(string xml)
    {
        Node? root = null;
        var open = new Stack<Node>();
        int i = 0;
        while (i < xml.Length)
        {
            int lt = xml.IndexOf('<', i);
            if (lt < 0)
            {
                if (open.Count > 0 || !string.IsNullOrWhiteSpace(xml[i..])) return null;
                break;
            }
            if (open.Count == 0 && !string.IsNullOrWhiteSpace(xml[i..lt])) return null;
            if (string.CompareOrdinal(xml, lt, "<?", 0, 2) == 0 || string.CompareOrdinal(xml, lt, "<!--", 0, 4) == 0)
            {
                if (open.Count > 0) return null;
                bool instruction = xml[lt + 1] == '?';
                int close = xml.IndexOf(instruction ? "?>" : "-->", lt + 2, StringComparison.Ordinal);
                if (close < 0) return null;
                i = close + (instruction ? 2 : 3);
                continue;
            }
            if (lt + 1 < xml.Length && xml[lt + 1] == '!') return null;
            if (lt + 1 < xml.Length && xml[lt + 1] == '/')
            {
                int gt = xml.IndexOf('>', lt);
                if (gt < 0 || open.Count == 0) return null;
                var node = open.Pop();
                if (xml[(lt + 2)..gt].TrimEnd() != node.Name) return null;
                node.CloseStart = lt;
                node.End = gt + 1;
                i = gt + 1;
                continue;
            }
            int p = lt + 1;
            while (p < xml.Length && !char.IsWhiteSpace(xml[p]) && xml[p] is not ('>' or '/')) p++;
            var element = new Node { Name = xml[(lt + 1)..p], Start = lt };
            if (element.Name.Length == 0) return null;
            while (true)
            {
                while (p < xml.Length && char.IsWhiteSpace(xml[p])) p++;
                if (p >= xml.Length) return null;
                if (xml[p] == '>') { element.OpenEnd = p + 1; break; }
                if (xml[p] == '/')
                {
                    if (p + 1 >= xml.Length || xml[p + 1] != '>') return null;
                    element.OpenEnd = p + 2;
                    element.Empty = true;
                    break;
                }
                int equals = xml.IndexOf('=', p);
                if (equals < 0) return null;
                string name = xml[p..equals].Trim();
                int q = equals + 1;
                while (q < xml.Length && char.IsWhiteSpace(xml[q])) q++;
                if (name.Length == 0 || q >= xml.Length || xml[q] is not ('"' or '\'')) return null;
                int end = xml.IndexOf(xml[q], q + 1);
                if (end < 0) return null;
                element.Attributes.Add((name, q + 1, end));
                p = end + 1;
            }
            if (open.Count > 0) open.Peek().Children.Add(element);
            else if (root == null) root = element;
            else return null;
            if (element.Empty) element.CloseStart = element.End = element.OpenEnd;
            else open.Push(element);
            i = element.OpenEnd;
        }
        return open.Count == 0 && root != null ? new XmlSpans(xml, root) : null;
    }

    internal string? Attribute(Node node, string name)
    {
        foreach (var attribute in node.Attributes)
            if (attribute.Name == name) return Decode(Text[attribute.ValueStart..attribute.ValueEnd]);
        return null;
    }

    /// <summary>The decoded text of an element without child elements, or null.</summary>
    internal string? Value(Node? node) =>
        node == null || node.Children.Count > 0 ? null : Decode(Text[node.OpenEnd..node.CloseStart]);

    internal static string? Decode(string text)
    {
        if (text.IndexOf('&') < 0) return text.Contains('<') ? null : text;
        var result = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '<') return null;
            if (c != '&') { result.Append(c); continue; }
            int semicolon = text.IndexOf(';', i);
            if (semicolon < 0) return null;
            string entity = text[(i + 1)..semicolon];
            switch (entity)
            {
                case "amp": result.Append('&'); break;
                case "lt": result.Append('<'); break;
                case "gt": result.Append('>'); break;
                case "quot": result.Append('"'); break;
                case "apos": result.Append('\''); break;
                default:
                    bool hex = entity.StartsWith("#x", StringComparison.OrdinalIgnoreCase);
                    if (!entity.StartsWith('#') || !int.TryParse(entity.AsSpan(hex ? 2 : 1), hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                        CultureInfo.InvariantCulture, out int code) || code is <= 0 or > 0xFFFF || char.IsSurrogate((char)code)) return null;
                    result.Append((char)code);
                    break;
            }
            i = semicolon;
        }
        return result.ToString();
    }

    // CR and LF as character references, as SP40 writes them (evidence/review-138-ee95b91/native-format/p4/rb_sap_SapCrlf.rpt):
    // a raw CR LF reads back as LF only.
    internal static string Escape(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\r", "&#xD;").Replace("\n", "&#xA;");

    /// <summary>An element with text content, or the self-closing form for empty text.</summary>
    internal static string Element(string name, string text) => text.Length == 0 ? $"<{name}/>" : $"<{name}>{Escape(text)}</{name}>";

    /// <summary>Apply replacements of [Start, End) spans; the spans must not overlap.</summary>
    internal static string Splice(string text, IEnumerable<(int Start, int End, string Replacement)> edits)
    {
        var result = new StringBuilder(text.Length);
        int position = 0;
        foreach (var (start, end, replacement) in edits.OrderBy(e => e.Start))
        {
            if (start < position) throw new InvalidOperationException("Overlapping XML edits.");
            result.Append(text, position, start - position).Append(replacement);
            position = end;
        }
        return result.Append(text, position, text.Length - position).ToString();
    }

    /// <summary>Number every <c>id</c> attribute from 1 in document order, as SP40 writes them.</summary>
    internal static string Renumber(string text)
    {
        var parsed = Parse(text) ?? throw new InvalidDataException("The PromptManager XML is no longer well formed.");
        var edits = new List<(int, int, string)>();
        int next = 1;
        void Walk(Node node)
        {
            foreach (var attribute in node.Attributes.Where(a => a.Name == "id"))
                edits.Add((attribute.ValueStart, attribute.ValueEnd, (next++).ToString(CultureInfo.InvariantCulture)));
            foreach (var child in node.Children) Walk(child);
        }
        Walk(parsed.Root);
        return Splice(text, edits);
    }
}
