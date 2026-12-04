using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class DatabasePictures
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private sealed record Placement(List<ReportObject> Objects, int Index, ImageObject Image, LayoutObject Native);

    private static bool BoundPicture(LayoutObject item) => item.Kind == "BLOB field" && item.Binding != null;
    private static IEnumerable<string> Fields(ReportLayout layout) => layout.Sections.SelectMany(s => s.Objects)
        .Where(BoundPicture).Select(o => o.Binding!).Distinct(Names);

    internal static Dictionary<ReportDefinition, HashSet<string>> Sources(ReportDefinition report, ReportLayout layout) =>
        PrintData.Scopes(report, layout, new RuntimeOverrides())
            .ToDictionary(entry => entry.Key, entry => Fields(entry.Value.Layout).ToHashSet(Names));

    internal static void Apply(ReportDefinition report, ReportLayout layout, RuntimeOverrides data)
    {
        long cells = PrintData.AvailableCells(data);
        long pixels = 32 * 1024 * 1024;
        var cache = new Dictionary<string, (byte[] Bytes, int Pixels)>(StringComparer.Ordinal);
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, data))
        {
            if (scope.Tables.Count == 0 || !Fields(scope.Layout).Any()) continue;
            var declared = FormulaInputs.Columns(definition).ToArray();
            var taken = definition.Fields.Select(f => f.Name.TrimStart('@', '#', '?'))
                .Concat(declared.Select(c => c.Column))
                .Concat(scope.Tables.SelectMany(t => t.Columns.Cast<DataColumn>().Select(c => c.ColumnName))).ToHashSet(Names);
            var columns = declared.ToLookup(c => c.Column, c => c.Table, Names);
            int next = 0;
            var placements = Placements(definition, scope.Layout).ToLookup(p => p.Native.Binding!, Names);
            foreach (var group in scope.Layout.Sections.SelectMany(s => s.Objects).Where(BoundPicture).GroupBy(o => o.Binding!, Names))
            {
                string source = group.Key, bare = source[(source.LastIndexOf('.') + 1)..];
                bool ambiguous = columns[bare].Where(alias => alias.Length > 0).Distinct(Names).Skip(1).Any();
                var sources = new Dictionary<DataTable, DataColumn?>();
                foreach (var table in scope.Tables)
                {
                    var from = table.Columns[source];
                    if (from == null && table.Columns[bare] is { } unqualified)
                    {
                        if (ambiguous && table.Rows.Cast<DataRow>().Any(r => !r.IsNull(unqualified)))
                            throw new ArgumentException($"Qualify the picture field '{source}' in the preview rows.");
                        from = unqualified;
                    }
                    sources.Add(table, from);
                }
                if (!sources.Any(s => s.Value != null && s.Key.Rows.Cast<DataRow>().Any(r => !r.IsNull(s.Value)))) continue;

                var targets = placements[source].ToArray();
                if (targets.Length != group.Count())
                    throw new InvalidDataException($"The report has an unresolved picture placement for '{source}'.");

                // Give the renderer a binary column of its own. Scalar formulas can still use their input,
                // and two tables with a field called Photo have independent pictures.
                string name;
                do { name = "RptStudioPicture" + ++next; } while (!taken.Add(name));
                foreach (var (table, from) in sources)
                {
                    cells -= table.Rows.Count;
                    if (cells < 0) throw new ArgumentException("Choose fewer rows or pictures. Print preview can contain up to two million cells.");
                    var target = table.Columns.Add(name, typeof(byte[]));
                    if (from == null) continue;
                    foreach (DataRow row in table.Rows)
                    {
                        if (row.IsNull(from)) continue;
                        if (row[from] is not string encoded) throw new ArgumentException($"Supply a base64 image or null for '{source}'.");
                        if (encoded.Length == 0) continue;
                        if (!cache.TryGetValue(encoded, out var picture))
                        {
                            picture = Decode(source, encoded);
                            cache.Add(encoded, picture);
                        }
                        pixels -= (long)picture.Pixels * targets.Length;
                        if (pixels < 0) throw new ArgumentException("Choose smaller pictures or fewer rows. Print preview allows up to 33,554,432 picture pixels.");
                        row[target] = picture.Bytes;
                    }
                }
                definition.Fields.Add(new DatabaseField { Name = name, ColumnName = name, DataType = "Object" });
                foreach (var p in targets)
                    p.Objects[p.Index] = new ImageObject { Source = ImageSourceKind.Database, FieldName = name,
                        Name = p.Native.Name, Bounds = p.Native.Bounds, Format = p.Image.Format,
                        SuppressOverride = p.Image.SuppressOverride, SuppressFormula = p.Image.SuppressFormula };
            }
        }
    }

    private static (byte[] Bytes, int Pixels) Decode(string field, string encoded)
    {
        try
        {
            if (encoded.Length > (NativePicture.MaxSource + 2) / 3 * 4)
                throw new ArgumentException("Choose a picture of 4 MiB or less.");
            byte[] bytes = Convert.FromBase64String(encoded);
            using var image = NativePicture.Decode(bytes, out _);
            return (bytes, checked(image.Width * image.Height));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidDataException)
        {
            throw new ArgumentException($"Invalid picture for '{field}'. Supply a base64 PNG, JPEG or BMP. {ex.Message}", ex);
        }
    }

    private static IEnumerable<Placement> Placements(ReportDefinition report, ReportLayout layout)
    {
        foreach (var section in layout.Sections)
        {
            var objects = report.Sections[section.FileIndex].Objects;
            var pictures = objects.Select((obj, index) => (obj, index))
                .Where(p => p.obj is ImageObject { Source: ImageSourceKind.Database })
                .Select(p => (Image: (ImageObject)p.obj, p.index))
                .ToLookup(p => (p.Image.Bounds.Left, p.Image.Bounds.Top));
            foreach (var group in section.Objects.Where(BoundPicture).GroupBy(o => (o.Bounds.Left, o.Bounds.Top)))
            {
                var atOrigin = pictures[group.Key].ToArray();
                // Both readers enumerate the band's pictures in their stored drawing order.
                // Repeated uses of the same source can be stacked exactly on top of each other.
                var natives = group.ToArray();
                if (natives.Length > 1 && atOrigin.Length == natives.Length && natives.Select(n => n.Binding).Distinct(Names).Count() == 1 &&
                    atOrigin.All(p => p.Image.Name.Length == 0 && Matches(p.Image, natives[0])))
                {
                    for (int i = 0; i < natives.Length; i++)
                        yield return new(objects, atOrigin[i].index, atOrigin[i].Image, natives[i]);
                    continue;
                }
                foreach (var native in natives)
                {
                    var matches = atOrigin.Where(p => Matches(p.Image, native)).ToArray();
                    if (matches.Length != 1) continue;
                    var (image, index) = matches[0];
                    if (group.Count(o => Matches(image, o)) == 1)
                        yield return new(objects, index, image, native);
                }
            }
        }
    }

    private static bool Matches(ImageObject image, LayoutObject native) =>
        (Names.Equals(native.Binding, image.FieldName) || native.Binding!.EndsWith("." + image.FieldName, StringComparison.OrdinalIgnoreCase))
        && (image.Name.Length == 0 || Names.Equals(image.Name, native.Name));
}
