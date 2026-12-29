using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>
/// Adds, replaces and removes the records of one field-manager pool, including parameters
/// and running totals. The pools sit between tag 111 and tag 112 in a fixed order. The census (tag 110, nested
/// in 111) counts each pool; a stored census word is count ^ 0x0101 (the masks of 111 and 110). Other records refer to a
/// pool entry as <c>String(name)</c>, the pool byte and a u16 slot, so removing an entry renumbers later slots
/// (<see cref="FindReferences"/>, <see cref="Renumber"/>).
/// <para>
/// Use (see <see cref="NativeParameterAuthoring"/>): <c>Locate(part.Payload, part.Records)</c>, refuse the edit unless
/// <c>Consistent(kind)</c>, then <c>Append(kind, Frame(tag, schema, data))</c>, <c>Replace(entry, frame)</c> or
/// <c>Remove(kind, slot)</c>. Each returns a new payload and leaves every other byte as it was. After a Remove, call
/// <c>FindReferences(newPayload, name, pool, oldSlot)</c> for each later entry, in slot order, and <c>Renumber</c> the hits
/// to <c>oldSlot - 1</c>; renumbering does not change record lengths. <c>FindStrings</c> and <c>FindText</c> serve as a
/// safety net that finds copies of a name that no known record type explains.
/// </para>
/// </summary>
internal sealed class NativeFieldPool
{
    internal sealed record Kind(int Tag, int CensusOffset, byte Pool);
    internal static readonly Kind Database = new(115, 2, 0), Formula = new(119, 4, 1), Special = new(120, 6, 3),
        Summary = new(127, 8, 2), GroupName = new(121, 10, 4), Parameter = new(122, 12, 5), RunningTotal = new(128, 14, 9);
    private static readonly int[] Order = [115, 119, 120, 127, 121, 122, 128, 335];
    private const int ManagerTag = 111, CensusTag = 110, EndTag = 112;

    private readonly byte[] payload;
    private readonly List<TslvRecord> records;
    private readonly int manager, end, census;

    private NativeFieldPool(byte[] payload, List<TslvRecord> records, int manager, int end, int census) =>
        (this.payload, this.records, this.manager, this.end, this.census) = (payload, records, manager, end, census);

    /// <summary>
    /// Find the field manager of a payload. The records must have been read from a payload with the same record offsets,
    /// such as the payload itself or a copy whose bytes changed in place.
    /// </summary>
    internal static NativeFieldPool? Locate(byte[] payload, List<TslvRecord> records)
    {
        int start = records.FindIndex(r => r.Tag == ManagerTag);
        if (start < 0 || records.Count(r => r.Tag == ManagerTag) != 1 || records.Count(r => r.Tag == EndTag) != 1) return null;
        int stop = records.FindIndex(start + 1, r => r.Tag == EndTag);
        var head = records[start];
        // Manager and census both use the 8-byte header with a 32-bit length; the census holds ten u16 words.
        if (stop < 0 || head.Schema != 0x700 || payload[head.StreamOffset] != 0xf8 || head.Data.Length < 28 ||
            head.Data[0] != 0xf8 || head.Data[1] != CensusTag || BinaryPrimitives.ReadInt32BigEndian(head.Data.AsSpan(4)) != 20) return null;
        int rank = -1;
        for (int i = start + 1; i < stop; i++)
        {
            int next = Array.IndexOf(Order, records[i].Tag);
            if (next < 0 || next < rank) return null;
            rank = next;
        }
        return new NativeFieldPool(payload, records, start, stop, head.StreamOffset + 16);
    }

    internal int Count(Kind kind) => BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(census + kind.CensusOffset)) ^ 0x0101;

    internal List<TslvRecord> Entries(Kind kind) => records.GetRange(manager + 1, end - manager - 1).Where(r => r.Tag == kind.Tag).ToList();

    /// <summary>True when the census agrees with the number of stored entries of this kind.</summary>
    internal bool Consistent(Kind kind) => Entries(kind).Count == Count(kind);

    internal static int EndOf(List<TslvRecord> records, TslvRecord record) => records[records.IndexOf(record) + 1].StreamOffset;

    /// <summary>Append a framed record as the last entry of its pool and count it in the census.</summary>
    internal byte[] Append(Kind kind, byte[] frame)
    {
        int rank = Array.IndexOf(Order, kind.Tag);
        int after = manager;
        for (int i = manager + 1; i < end; i++)
            if (Array.IndexOf(Order, records[i].Tag) <= rank) after = i;
        int at = records[after + 1].StreamOffset;
        byte[] result = [.. payload.AsSpan(0, at), .. frame, .. payload.AsSpan(at)];
        WriteCount(result, kind, Count(kind) + 1);
        return Checked(result);
    }

    /// <summary>
    /// Replace or remove entries by slot (a null frame removes) and append framed entries, in one pass, and correct the
    /// census. References to later slots are not renumbered: remove only entries that no later entry follows.
    /// </summary>
    internal byte[] Edit(IEnumerable<(Kind Kind, int Slot, byte[]? Frame)> changes, IEnumerable<(Kind Kind, byte[] Frame)> appends)
    {
        var edits = new List<(int Start, int End, byte[] Bytes)>();
        var counts = new Dictionary<Kind, int>();
        foreach (var (kind, slot, frame) in changes)
        {
            var entries = Entries(kind);
            if ((uint)slot >= entries.Count) throw new ArgumentException("A field-pool slot is out of range.");
            var entry = entries[slot];
            edits.Add((entry.StreamOffset, EndOf(records, entry), frame ?? []));
            if (frame == null) counts[kind] = counts.GetValueOrDefault(kind) - 1;
        }
        foreach (var kind in appends.Select(a => a.Kind).Distinct())
        {
            int rank = Array.IndexOf(Order, kind.Tag), after = manager;
            for (int i = manager + 1; i < end; i++)
                if (Array.IndexOf(Order, records[i].Tag) <= rank) after = i;
            var frames = appends.Where(a => a.Kind == kind).ToArray();
            int at = records[after + 1].StreamOffset;
            edits.Add((at, at, frames.SelectMany(a => a.Frame).ToArray()));
            counts[kind] = counts.GetValueOrDefault(kind) + frames.Length;
        }
        // Appends at one offset keep the pool order: OrderBy is stable and the kinds were added in pool order.
        byte[] result = Splice(payload, edits.OrderBy(e => e.Start).ThenBy(e => e.End));
        foreach (var (kind, delta) in counts) WriteCount(result, kind, Count(kind) + delta);
        return result;
    }

    internal byte[] Replace(TslvRecord record, byte[] frame) =>
        Checked([.. payload.AsSpan(0, record.StreamOffset), .. frame, .. payload.AsSpan(EndOf(records, record))]);

    /// <summary>Remove the entry at a slot and count it out of the census. References are renumbered separately.</summary>
    internal byte[] Remove(Kind kind, int slot)
    {
        var entry = Entries(kind)[slot];
        byte[] result = [.. payload.AsSpan(0, entry.StreamOffset), .. payload.AsSpan(EndOf(records, entry))];
        WriteCount(result, kind, Count(kind) - 1);
        return Checked(result);
    }

    /// <summary>
    /// Remove entries and move each later entry of their pools down, with every stored reference to it. Null when a
    /// removed entry is still in use, or when a text that is not a name of the entry it would point at
    /// (<paramref name="names"/>) is stored like a reference to one that moves: neither can be renumbered safely.
    /// </summary>
    internal byte[]? Retire(IReadOnlyDictionary<Kind, int[]> removed, Func<Kind, int, string, bool> names)
    {
        var kinds = removed.Where(r => r.Value.Length > 0).ToDictionary(r => r.Key.Pool, r => (Kind: r.Key, Slots: r.Value, Count: Count(r.Key)));
        byte[] result = (byte[])payload.Clone(), masks = Masks();
        // A formula's text is a string too, and its purpose and options follow it like a pool and a slot.
        var texts = NativeFormula.Read(payload, records).Concat(NativeFormula.Read(payload, records, 335)).OfType<NativeFormula>()
            .Select(f => f.TextStart - 4).ToHashSet();
        foreach (var (reference, pool, slot, name) in AllReferences(payload))
        {
            if (texts.Contains(reference.At) || !kinds.TryGetValue(pool, out var entry) || slot >= entry.Count || slot < entry.Slots.Min()) continue;
            bool named = names(entry.Kind, slot, name);
            // Plain text can read as a reference under the mask of another record. It must not change.
            if (masks.AsSpan(reference.At, reference.SlotAt + 2 - reference.At).IndexOfAnyExcept(reference.Mask) >= 0)
            {
                if (named) return null;
                continue;
            }
            if (entry.Slots.Contains(slot))
            {
                if (named) return null;
                continue;
            }
            if (!named) return null;
            Renumber(result, [reference], slot - entry.Slots.Count(s => s < slot));
        }
        // The references are renumbered in place, so the records keep their offsets.
        return new NativeFieldPool(result, records, manager, end, census)
            .Edit(kinds.Values.SelectMany(k => k.Slots.Select(slot => (k.Kind, slot, (byte[]?)null))), []);
    }

    // The XOR mask of each byte: a record's data has its tag's low byte, and the data of a record nested in it both.
    private byte[] Masks()
    {
        var masks = new byte[payload.Length];
        for (int i = 0; i < records.Count; i++)
        {
            int stop = i + 1 < records.Count ? records[i + 1].StreamOffset : payload.Length;
            Fill(stop - records[i].Data.Length, stop, (byte)records[i].Tag);
        }
        return masks;

        void Fill(int from, int to, byte mask)
        {
            while (from < to)
            {
                int length = -1;
                if (to - from >= 8 && ((payload[from] ^ mask) & 0xf8) == 0xf8 && payload[from + 2] == (0x07 ^ mask) && payload[from + 3] == mask)
                    length = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(from + 4)) ^ mask * 0x01010101;
                if (length >= 0 && length <= to - from - 8)
                {
                    masks.AsSpan(from, 8).Fill(mask);
                    // The stored tag is already under this mask, so it is the mask of the data inside.
                    Fill(from + 8, from + 8 + length, payload[from + 1]);
                    from += 8 + length;
                }
                else masks[from++] = mask;
            }
        }
    }

    // Every stored String(name) + pool byte + u16 slot, whatever the name. The length's first bytes are zero, so they show
    // the XOR mask. A value descriptor (tag 113) stores a name and then its type and width, which can look the same.
    private static IEnumerable<(Reference Reference, byte Pool, int Slot, string Name)> AllReferences(byte[] payload)
    {
        for (int at = 0; at + 9 <= payload.Length; at++)
        {
            byte mask = payload[at];
            if (payload[at + 1] != mask) continue;
            int length = (payload[at + 2] ^ mask) << 8 | (payload[at + 3] ^ mask), nul = at + 3 + length, slotAt = nul + 2;
            if (length < 2 || slotAt + 2 > payload.Length || payload[nul] != mask ||
                at >= 8 && payload[at - 7] == mask && (payload[at - 8] ^ 0xf8 ^ 113) == mask) continue;
            var text = new byte[length - 1];
            for (int i = 0; i < text.Length; i++) text[i] = (byte)(payload[at + 4 + i] ^ mask);
            if (text.Any(b => b < 0x20)) continue;
            int slot = (payload[slotAt] ^ mask) << 8 | (payload[slotAt + 1] ^ mask);
            yield return (PlacementReference(payload, at, slotAt, mask), (byte)(payload[nul + 1] ^ mask), slot, Encoding.UTF8.GetString(text));
        }
    }

    /// <summary>True when something names an entry by its slot, with a caption that holds this text.</summary>
    internal static bool HasReference(byte[] payload, byte pool, int slot, string text) =>
        AllReferences(payload).Any(r => r.Pool == pool && r.Slot == slot && r.Name.Contains(text, StringComparison.OrdinalIgnoreCase));

    private void WriteCount(byte[] target, Kind kind, int count)
    {
        if (count is < 0 or > ushort.MaxValue) throw new ArgumentException("The field list cannot hold another field of this kind.");
        BinaryPrimitives.WriteUInt16BigEndian(target.AsSpan(census + kind.CensusOffset), (ushort)(count ^ 0x0101));
    }

    private static byte[] Checked(byte[] result)
    {
        if (result.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The edit exceeds the report design size limit.");
        TextRecord.ValidateFrames(result);
        return result;
    }

    /// <summary>Replace [Start, End) byte ranges of top-level records; the ranges must not overlap.</summary>
    internal static byte[] Splice(byte[] payload, IEnumerable<(int Start, int End, byte[] Bytes)> edits)
    {
        using var output = new MemoryStream(payload.Length + 256);
        int position = 0;
        foreach (var (start, stop, bytes) in edits.OrderBy(e => e.Start))
        {
            if (start < position) throw new InvalidOperationException("Overlapping record edits.");
            output.Write(payload, position, start - position);
            output.Write(bytes);
            position = stop;
        }
        output.Write(payload, position, payload.Length - position);
        return Checked(output.ToArray());
    }

    /// <summary>
    /// Every stored <c>String(text)</c> (Int32 length with the NUL, UTF-8 bytes, NUL) under any of the 256 XOR masks, so
    /// no knowledge of the enclosing records is needed. ASCII letters compare without regard to case. Returns the offsets
    /// of the length fields.
    /// </summary>
    internal static List<int> FindStrings(byte[] payload, string text) => Find(payload, text, null, -1).Select(r => r.At).ToList();

    /// <summary>A stored reference: the slot's offset, its XOR mask, and the second slot copy that a placement stores.</summary>
    internal sealed record Reference(int At, int SlotAt, byte Mask, int? TwinAt);

    // A placed field repeats the slot after six zero bytes. In text (196), the name starts the record
    // and the gap is ten bytes, or six in older 8.5 conversions. Read the length to distinguish slot zero
    // from padding, then check the repeated slot and pool under the same mask.
    private static Reference PlacementReference(byte[] payload, int at, int slotAt, byte mask)
    {
        int gap = 6;
        if (at >= 8 && payload[at - 7] == mask && (payload[at - 8] ^ mask) == (0xf8 ^ 196))
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(at - 4)) ^ (mask ^ 196) * 0x01010101;
            int tail = length - (slotAt - 1 - at);
            if (tail is not (12 or 16)) return new(at, slotAt, mask, null);
            gap = tail - 6;
        }
        int twin = slotAt + 2 + gap;
        bool repeated = twin + 3 <= payload.Length && payload[twin + 2] == payload[slotAt - 1] &&
            payload.AsSpan(slotAt + 2, gap).IndexOfAnyExcept(mask) < 0 && payload.AsSpan(twin, 2).SequenceEqual(payload.AsSpan(slotAt, 2));
        return new(at, slotAt, mask, repeated ? twin : null);
    }

    /// <summary>Every reference <c>String(name)</c> + pool byte + u16 slot under any XOR mask.</summary>
    internal static List<Reference> FindReferences(byte[] payload, string name, byte pool, int slot) => Find(payload, name, pool, slot);

    private static List<Reference> Find(byte[] payload, string name, byte? pool, int slot)
    {
        var found = new List<Reference>();
        byte[] text = Encoding.UTF8.GetBytes(name);
        if (text.Length == 0) return found;
        int length = text.Length + 1;
        Span<byte> needle = stackalloc byte[2];
        for (int m = 0; m < 256; m++)
        {
            byte mask = (byte)m;
            // Search the low length byte and the first character together; check the rest at each hit.
            needle[0] = (byte)((length & 0xff) ^ mask);
            needle[1] = (byte)(AsciiLower(text[0]) ^ mask);
            int from = 3;
            while (from < payload.Length)
            {
                int hit = IndexOfCaseless(payload.AsSpan(from), needle, mask, text[0]);
                if (hit < 0) break;
                int lengthAt = from + hit - 3;
                from += hit + 1;
                if (((payload[lengthAt] ^ mask) << 24 | (payload[lengthAt + 1] ^ mask) << 16 | (payload[lengthAt + 2] ^ mask) << 8 |
                     (payload[lengthAt + 3] ^ mask)) != length) continue;
                int textAt = lengthAt + 4, nul = textAt + text.Length;
                if (nul >= payload.Length || (payload[nul] ^ mask) != 0) continue;
                bool same = true;
                for (int i = 0; i < text.Length && same; i++)
                    same = AsciiLower((byte)(payload[textAt + i] ^ mask)) == AsciiLower(text[i]);
                if (!same) continue;
                if (pool is not byte expected)
                {
                    found.Add(new(lengthAt, -1, mask, null));
                    continue;
                }
                int slotAt = nul + 2;
                if (slotAt + 2 > payload.Length || (payload[nul + 1] ^ mask) != expected ||
                    ((payload[slotAt] ^ mask) << 8 | (payload[slotAt + 1] ^ mask)) != slot) continue;
                found.Add(PlacementReference(payload, lengthAt, slotAt, mask));
            }
        }
        return found;
    }

    /// <summary>Every stored copy of a text inside any string, under any XOR mask; ASCII letters compare without case.</summary>
    internal static List<int> FindText(byte[] payload, string text)
    {
        var found = new List<int>();
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length < 2) throw new ArgumentException("Search for two or more bytes.");
        for (int m = 0; m < 256; m++)
        {
            byte mask = (byte)m;
            Span<byte> needle = [(byte)(AsciiLower(bytes[0]) ^ mask), (byte)(AsciiLower(bytes[1]) ^ mask)];
            int from = 0;
            while (from < payload.Length)
            {
                int hit = IndexOfCaseless(payload.AsSpan(from), needle, mask, bytes[1], AsciiLower(bytes[0]) != AsciiUpper(bytes[0]));
                if (hit < 0) break;
                int at = from + hit;
                from = at + 1;
                if (at + bytes.Length > payload.Length) continue;
                bool same = true;
                for (int i = 0; i < bytes.Length && same; i++) same = AsciiLower((byte)(payload[at + i] ^ mask)) == AsciiLower(bytes[i]);
                if (same) found.Add(at);
            }
        }
        return found;
    }

    // Find a two-byte needle whose second byte (and, when asked, the first) may be either ASCII case.
    private static int IndexOfCaseless(ReadOnlySpan<byte> span, ReadOnlySpan<byte> lower, byte mask, byte second, bool firstHasCase = false)
    {
        byte upper = (byte)(AsciiUpper(second) ^ mask);
        Span<byte> variants = stackalloc byte[8];
        int count = 0;
        foreach (byte head in firstHasCase ? new[] { lower[0], (byte)(AsciiUpper((byte)(lower[0] ^ mask)) ^ mask) } : [lower[0]])
            foreach (byte tail in upper == lower[1] ? new[] { lower[1] } : [lower[1], upper])
            {
                variants[count++] = head;
                variants[count++] = tail;
            }
        int best = -1;
        for (int i = 0; i < count; i += 2)
        {
            int hit = span.IndexOf(variants.Slice(i, 2));
            if (hit >= 0 && (best < 0 || hit < best)) best = hit;
        }
        return best;
    }

    private static byte AsciiLower(byte b) => b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b | 0x20) : b;
    private static byte AsciiUpper(byte b) => b is >= (byte)'a' and <= (byte)'z' ? (byte)(b & 0xdf) : b;

    /// <summary>Point references at a new slot in place; record lengths do not change.</summary>
    internal static void Renumber(byte[] payload, IEnumerable<Reference> references, int slot)
    {
        foreach (var reference in references)
            foreach (int at in reference.TwinAt is int twin ? [reference.SlotAt, twin] : new[] { reference.SlotAt })
            {
                payload[at] = (byte)((slot >> 8) ^ reference.Mask);
                payload[at + 1] = (byte)((slot & 0xff) ^ reference.Mask);
            }
    }

    /// <summary>A record frame with a 32-bit length: flags, tag, schema, length, then the data under the tag's mask.</summary>
    internal static byte[] Frame(int tag, int schema, ReadOnlySpan<byte> data)
    {
        var frame = new byte[8 + data.Length];
        frame[0] = (byte)(0xf8 | (tag >> 8));
        frame[1] = (byte)tag;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)schema);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), data.Length);
        byte mask = (byte)tag;
        for (int i = 0; i < data.Length; i++) frame[8 + i] = (byte)(data[i] ^ mask);
        return frame;
    }

    /// <summary>Build a tag-111 field manager header with a tag-110 census from explicit pool counts.</summary>
    internal static byte[] BuildHead(int database, int formula, int special, int summary, int groupName, int parameter,
        int runningTotal = 0, int function = 0)
    {
        var counts = new byte[20];
        void Put(int offset, int count)
        {
            if (count is < 0 or > ushort.MaxValue)
                throw new ArgumentException("A field pool count is out of range.");
            BinaryPrimitives.WriteUInt16BigEndian(counts.AsSpan(offset), (ushort)count);
        }
        Put(Database.CensusOffset, database);
        Put(Formula.CensusOffset, formula);
        Put(Special.CensusOffset, special);
        Put(Summary.CensusOffset, summary);
        Put(GroupName.CensusOffset, groupName);
        Put(Parameter.CensusOffset, parameter);
        Put(RunningTotal.CensusOffset, runningTotal);
        Put(18, function);
        // Inner census tag 110 is XORed with 110 (0x6e); outer tag 111 XORs its body with 111 (0x6f),
        // yielding the combined 0x0101 mask read by Count().
        byte[] inner = Frame(CensusTag, 0x0700, counts);
        byte[] body = [.. inner, 0, 0, 0, 0, 0, 0];
        return Frame(ManagerTag, 0x0700, body);
    }
}
