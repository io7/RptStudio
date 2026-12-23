using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

// Database field references use a zero-based slot in the scope's field manager. Its declarations
// carry a different ID from the saved query session. Never resolve a slot by bare column name.
internal sealed class NativeDatabaseFields
{
    internal sealed record StorageType(byte Type, ushort Width, int ByteLength)
    {
        public bool Scalar => Type is <= 11 or 15;
    }
    private sealed record Declaration(int Id, string Name, StorageType Storage, int Suffix);
    internal sealed record NewDeclaration(SchemaColumn Column, StorageType Type, int Suffix);
    internal sealed record Field(string Source, int Slot, NewDeclaration? Declaration = null)
    {
        public StorageType? NativeType { get; init; }
        // The declared column name, which can itself contain a period.
        internal string? Column { get; init; }
    }
    public IEnumerable<Field> Declared => fields.Values.Where(f => f.NativeType != null);

    private readonly Dictionary<string, Field> fields = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Field> pictures = new(StringComparer.OrdinalIgnoreCase);
    internal IEnumerable<ReportFieldChoice> Pictures => pictures.Keys.Order(StringComparer.OrdinalIgnoreCase)
        .Select(source => new ReportFieldChoice(NativeDatabasePicture.FieldKind, source));
    internal Field ResolvePicture(string? source) => source != null && pictures.TryGetValue(source, out var picture)
        ? picture : throw new ArgumentException("Choose a database picture field from the current report.");
    internal bool IsDeclaredPicture(NativeDatabasePicture picture) =>
        pictures.TryGetValue(picture.Source, out var field) && field.Declaration == null && field.Slot == picture.Slot;

    private int countOffset, appendOffset;
    private string[] columns = [];
    // The column name of every declaration and of every schema column without one: the names that print
    // can turn into dataset fields, also for the declarations that no editor list offers.
    internal IReadOnlyList<string> Columns => columns;
    public string[] Sources => fields.Values.Select(f => f.Source).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    internal Field? FindForFormula(string source, bool allowPicture) =>
        fields.GetValueOrDefault(source) ?? (allowPicture ? pictures.GetValueOrDefault(source) : null);

    public Field Resolve(string? source) => source != null && fields.TryGetValue(source, out var field)
        ? field : throw new ArgumentException("Choose a scalar database field from the current report.");

    public Field? FindDeclared(string? source) => source != null && fields.TryGetValue(source, out var field)
        && field.NativeType != null ? field : null;

    public static NativeDatabaseFields Read(byte[] payload, List<TslvRecord> records, List<ControlRecord> controls, List<SchemaColumn> schema)
    {
        var catalog = new NativeDatabaseFields();
        int manager = records.FindIndex(r => r.Tag == 111);
        if (manager < 0 || records.FindIndex(manager + 1, r => r.Tag == 111) >= 0) return catalog;
        var head = records[manager];
        if (payload[head.StreamOffset] != 0xf8 || head.Schema != 0x0700 ||
            !Nested(head.Data, 110, out var counts) || counts.Length < 4) return catalog;
        int count = BinaryPrimitives.ReadUInt16BigEndian(counts.AsSpan(2));
        int next = manager + 1 + count;
        if (next >= records.Count || records[next].Tag == 115 ||
            records.FindIndex(next, r => r.Tag == 112) < 0) return catalog;
        var pool = new List<Declaration>(count);
        for (int i = manager + 1; i < next; i++)
        {
            var r = records[i];
            if (r.Tag != 115 || r.Schema != 0x0700 || payload[r.StreamOffset] != 0xf8 ||
                ReadDeclaration(r.Data) is not { } declaration) return catalog;
            pool.Add(declaration);
        }
        catalog.countOffset = head.StreamOffset + 18;
        catalog.appendOffset = records[next].StreamOffset;
        var byId = schema.ToLookup(c => c.Id);
        var bySource = schema.ToLookup(c => c.Source, StringComparer.OrdinalIgnoreCase);
        var slots = pool.ToLookup(d => d.Id);
        catalog.columns = pool.Select(d => d.Name).Concat(schema.Where(c => !slots.Contains(c.Id)).Select(c => c.Name)).ToArray();
        var placements = controls.Where(c => c.BindingTailAt >= 0)
            .Select(c => (Source: c.Reference!, Slot: PlacedSlot(records[c.Start].Data)))
            .Where(p => p.Slot >= 0)
            .Concat(controls.Select(c => c.DatabasePicture).OfType<NativeDatabasePicture>()
                .Where(p => p.Slot < pool.Count && pool[p.Slot].Storage.Type == 14).Select(p => (p.Source, p.Slot))).ToArray();
        var placed = placements.ToLookup(p => p.Slot, p => p.Source);
        var placedSlots = placements.ToLookup(p => p.Source, p => p.Slot, StringComparer.OrdinalIgnoreCase);
        var candidates = new List<Field>();
        var storage = new List<(SchemaColumn Column, StorageType Storage)>();
        for (int i = 0; i < pool.Count; i++)
        {
            var d = pool[i];
            bool picture = d.Storage.Type == 14;
            if (d.Name.Length == 0 || !(d.Storage.Scalar || picture && d.Suffix >= 0) || slots[d.Id].Count() != 1) continue;
            string? source;
            if (byId.Contains(d.Id))
            {
                if (byId[d.Id].Count() != 1) continue;
                var column = byId[d.Id].First();
                if ((column.Type == 14) != picture || !SameName(d.Name, column.Name) || !Valid(column) || bySource[column.Source].Count() != 1) continue;
                source = column.Source;
                if (placed[i].Any(name => !SameName(name, source)) || placedSlots[source].Any(slot => slot != i)) continue;
                storage.Add((column, d.Storage));
            }
            else
            {
                // A child design can omit QESession. A placed reference provides both the
                // qualification and the slot, even when two tables have columns named "name".
                var names = placed[i].Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
                if (names.Length != 1 || names[0].Length <= d.Name.Length + 1 || !names[0].EndsWith("." + d.Name, StringComparison.OrdinalIgnoreCase)
                    || !TextRecord.IsSupported(names[0]) || bySource.Contains(names[0]) || placedSlots[names[0]].Any(slot => slot != i)) continue;
                source = names[0];
            }
            candidates.Add(new(source, i) { NativeType = d.Suffix >= 0 ? d.Storage : null, Column = d.Name });
        }

        var suffixes = pool.Select(d => d.Suffix).Distinct().ToArray();
        if (count < ushort.MaxValue && suffixes is [2 or 6])
        {
            var types = storage.ToLookup(p => (p.Column.Type, p.Column.Length), p => p.Storage);
            bool wideStrings = storage.Any(p => p.Column.Type == 11) && storage.Where(p => p.Column.Type == 11)
                .All(p => WideString(p.Column) == p.Storage);
            foreach (var column in schema)
            {
                if (slots.Contains(column.Id) || placedSlots.Contains(column.Source) || !Valid(column) || byId[column.Id].Count() != 1 || bySource[column.Source].Count() != 1) continue;
                var matching = types[(column.Type, column.Length)].Distinct().Take(2).ToArray();
                var descriptor = matching.Length switch
                {
                    1 => matching[0],
                    0 when column is { Type: 7, Length: 8 } => new StorageType(7, 8, 8),
                    0 when column is { Type: 14, Length: -1 } => new StorageType(14, 255, -1),
                    0 when wideStrings => WideString(column),
                    _ => null
                };
                if (descriptor == null) continue;
                candidates.Add(new(column.Source, count, new(column, descriptor, suffixes[0])));
            }
        }
        foreach (var group in candidates.GroupBy(f => f.Source, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() != 1) continue;
            var field = group.First();
            var target = (field.NativeType ?? field.Declaration?.Type)?.Type == 14 ? catalog.pictures : catalog.fields;
            target.Add(group.Key, field);
        }
        return catalog;
    }

    private static bool Valid(SchemaColumn column) => column.Id >= 0 && column.Type is (>= 0 and <= 11) or 14 or 15 or 16
        && column.Name.Length > 0 && column.Table.Length > 0 && TextRecord.IsSupported(column.Source);

    private static StorageType? WideString(SchemaColumn column) =>
        column.Type == 11 && column.Length is > 0 and <= 131070 && column.Length % 2 == 0
            ? new(11, (ushort)Math.Min(255, column.Length / 2), column.Length) : null;

    private static bool SameName(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static int PlacedSlot(byte[] data)
    {
        var tail = data.AsSpan(data.Length - 12);
        int slot = BinaryPrimitives.ReadUInt16BigEndian(tail[1..]);
        return tail[0] == 0 && tail[11] == 0 && slot == BinaryPrimitives.ReadUInt16BigEndian(tail[9..]) ? slot : -1;
    }

    /// <summary>A tag-115 declaration's column name and stored value type.</summary>
    internal static (string Name, byte Type)? StoredType(byte[] data) =>
        ReadDeclaration(data) is { } declaration ? (declaration.Name, declaration.Storage.Type) : null;

    private static Declaration? ReadDeclaration(byte[] outer)
    {
        if (!Nested(outer, 114, out var middle) || !Nested(middle, 113, out var body) || middle.Length != body.Length + 8) return null;
        var tail = outer.AsSpan(8 + middle.Length);
        if (tail.Length < 4) return null;
        if (body.Length < 4) return null;
        int nameBytes = BinaryPrimitives.ReadInt32BigEndian(body);
        if (nameBytes < 1 || nameBytes > body.Length - 4 || body[3 + nameBytes] != 0) return null;
        var record = new TslvRecord { Data = body };
        string? name = record.ReadMutf8String(0, out int size);
        if (name is null || size < 5 || body.Length - size < 12) return null;
        var detail = body.AsSpan(size);
        var type = new StorageType(detail[0], BinaryPrimitives.ReadUInt16BigEndian(detail[1..]), BinaryPrimitives.ReadInt32BigEndian(detail[^4..]));
        bool standard = detail.Length == 12 && detail.Slice(3, 5).SequenceEqual(new byte[] { 0, 0, 0, 1, 0 })
            && !tail[4..].ContainsAnyExcept((byte)0);
        return new(BinaryPrimitives.ReadInt32BigEndian(tail), name, type, standard ? tail.Length - 4 : -1);
    }

    internal static bool Nested(byte[] outer, byte tag, out byte[] body)
    {
        body = [];
        if (outer.Length < 8 || outer[0] != 0xf8 || outer[1] != tag || outer[2] != 7 || outer[3] != 0) return false;
        int size = BinaryPrimitives.ReadInt32BigEndian(outer.AsSpan(4));
        if ((uint)size > (uint)(outer.Length - 8)) return false;
        body = outer.AsSpan(8, size).ToArray();
        for (int i = 0; i < body.Length; i++) body[i] ^= tag;
        return true;
    }

    public byte[] AppendDeclaration(byte[] payload, int slot, byte[] definition, int sectionHeader)
    {
        if (appendOffset > sectionHeader || countOffset + 2 > appendOffset)
            throw new ArgumentException("This field manager cannot be extended.");
        byte[] result = new byte[checked(payload.Length + definition.Length)];
        payload.AsSpan(0, appendOffset).CopyTo(result);
        definition.CopyTo(result, appendOffset);
        payload.AsSpan(appendOffset).CopyTo(result.AsSpan(appendOffset + definition.Length));
        // The outer manager (111) and nested counts (110) apply both XOR masks.
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(countOffset), (ushort)((slot + 1) ^ 0x0101));
        return result;
    }
}
