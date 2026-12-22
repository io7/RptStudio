namespace RptStudio.Core.Legacy85;

// Expands the PKWARE Data Compression Library format that Crystal 8.5 uses for a
// chart's drawing template. Byte 0 says whether literals are Huffman coded and
// byte 1 gives the dictionary bits (4..6). The rest is read from the low bit up.
// Only plain literals occur in these streams, so coded literals are refused.
internal static class LegacyChartImplode
{
    private const int MaxBits = 13, EndLength = 519;
    private static readonly int[] LengthBase = [3, 2, 4, 5, 6, 7, 8, 9, 10, 12, 16, 24, 40, 72, 136, 264];
    private static readonly int[] LengthExtra = [0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8];
    // Each byte is a run: the low nibble is a code length, the high nibble the repeat count less one.
    private static readonly Huffman Lengths = new([2, 35, 36, 53, 38, 23]);
    private static readonly Huffman Distances = new([2, 20, 53, 230, 247, 151, 248]);

    internal static byte[] Expand(ReadOnlySpan<byte> source, int limit)
    {
        if (source.Length < 4 || source[0] != 0 || source[1] is < 4 or > 6)
            throw new InvalidDataException("Unsupported chart template compression.");
        int dictionary = source[1];
        var input = new Bits(source[2..]);
        var output = new List<byte>(Math.Min(limit, source.Length * 3));
        while (true)
        {
            if (input.Take(1) == 0)
            {
                Room(1);
                output.Add((byte)input.Take(8));
                continue;
            }
            int symbol = Lengths.Decode(ref input);
            int length = LengthBase[symbol] + input.Take(LengthExtra[symbol]);
            if (length == EndLength) return output.ToArray();
            int low = length == 2 ? 2 : dictionary;
            int distance = (Distances.Decode(ref input) << low) + input.Take(low) + 1;
            if (distance > output.Count) throw Truncated();
            Room(length);
            // A copy may overlap the bytes it is adding.
            for (int i = 0; i < length; i++) output.Add(output[output.Count - distance]);
        }

        void Room(int count)
        {
            if (output.Count > limit - count) throw new InvalidDataException("The chart template is too large.");
        }
    }

    private static InvalidDataException Truncated() => new("The chart template is incomplete.");

    private ref struct Bits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> data = data;
        private int position;

        internal int Take(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++, position++)
            {
                if (position >> 3 >= data.Length) throw Truncated();
                value |= (data[position >> 3] >> (position & 7) & 1) << i;
            }
            return value;
        }
    }

    // Canonical codes, stored with their bits inverted.
    private sealed class Huffman
    {
        private readonly int[] counts = new int[MaxBits + 1];
        private readonly int[] symbols;

        internal Huffman(byte[] runs)
        {
            var lengths = new List<int>();
            foreach (byte run in runs)
                for (int i = 0; i <= run >> 4; i++) lengths.Add(run & 15);
            foreach (int length in lengths) counts[length]++;
            symbols = Enumerable.Range(0, lengths.Count).Where(s => lengths[s] != 0)
                .OrderBy(s => lengths[s]).ThenBy(s => s).ToArray();
        }

        internal int Decode(ref Bits input)
        {
            int code = 0, first = 0, index = 0;
            for (int length = 1; length <= MaxBits; length++)
            {
                code |= input.Take(1) ^ 1;
                int count = counts[length];
                if (code - first < count) return symbols[index + code - first];
                index += count;
                first = first + count << 1;
                code <<= 1;
            }
            throw Truncated();
        }
    }
}
