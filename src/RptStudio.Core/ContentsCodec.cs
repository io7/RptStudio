using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace RptStudio.Core;

// The fixed-key Contents envelope used by modern Crystal reports. The word order of
// the AES primitive is documented by Majorsilence.Crystal (see THIRD-PARTY-NOTICES).
internal static class ContentsCodec
{
    internal const int HeaderSize = 34;
    internal const int MaxPayloadSize = 32 * 1024 * 1024;
    private static ReadOnlySpan<byte> Key =>
        [0x11, 0xdd, 0x18, 0x96, 0xbd, 0x4a, 0x15, 0xcd, 0xbf, 0xf2, 0x54, 0x35, 0x03, 0xe6, 0x76, 0x0f];

    internal static bool SupportsHeader(ReadOnlySpan<byte> stream)
    {
        // 0xffff envelope, 24 bytes of metadata, encryption on, version 1.0, fixed key.
        ReadOnlySpan<byte> prefix = [0xfc, 0, 0xff, 0xff, 7, 0, 0, 0, 0, 24, 0xff, 0xfe, 0xfe, 0xff, 0xff, 0xfe];
        return stream.Length > HeaderSize && stream.StartsWith(prefix) && stream[32] == 0xff && stream[33] == 0xfe;
    }

    internal static byte[] Decode(byte[] stream)
    {
        int budget = MaxPayloadSize;
        return Decode(stream, ref budget);
    }

    internal static byte[] Decode(byte[] stream, ref int budget)
    {
        if (!SupportsHeader(stream))
            throw new InvalidDataException("This report uses an unsupported Crystal Contents header.");

        var compressed = Transform(stream.AsSpan(HeaderSize), Key, ContentsIv(stream), encrypt: false);
        return Inflate(compressed, ref budget);
    }

    private static ReadOnlySpan<byte> QueryKey => [0x2a,0xbc,0xdf,0x1f,0xd6,0xf8,0xac,0x6c,0x0a,0x50,0x0c,0x65,0x20,0x47,0xba,0xdc];

    internal static byte[] DecodeQuerySession(byte[] stream, ref int budget)
    {
        if (stream.Length <= 38 || !stream.AsSpan().StartsWith("QENG"u8))
            throw new InvalidDataException("Unsupported saved database schema.");
        // QESession has its own key, and its IV is stored directly after the 22-byte header.
        return Inflate(Transform(stream.AsSpan(38), QueryKey, stream.AsSpan(22, 16).ToArray(), encrypt: false), ref budget);
    }

    internal static byte[] EncodeQuerySession(byte[] payload, byte[] original)
    {
        Span<byte> iv = stackalloc byte[16];
        RandomNumberGenerator.Fill(iv);
        return EncodeQuerySession(payload, original, iv);
    }

    internal static byte[] EncodeQuerySession(byte[] payload, byte[] original, ReadOnlySpan<byte> iv)
    {
        if (original.Length < 38 || !original.AsSpan().StartsWith("QENG"u8))
            throw new InvalidDataException("The blank report has no saved database schema.");
        if (iv.Length != 16)
            throw new ArgumentException("A query session IV must be 16 bytes.");
        var header = original.AsSpan(0, 38).ToArray();
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(14), payload.Length);
        iv.CopyTo(header.AsSpan(22));
        using var compressed = new MemoryStream();
        using (var deflater = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            deflater.Write(payload);
        var body = Transform(compressed.GetBuffer().AsSpan(0, (int)compressed.Length), QueryKey,
            header.AsSpan(22).ToArray(), encrypt: true);
        return [.. header, .. body];
    }

    private static byte[] Inflate(byte[] compressed, ref int budget)
    {
        using var input = new SingleMemberInput(compressed);
        using var inflater = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[32768];
        int count;
        while ((count = inflater.Read(buffer)) != 0)
        {
            if (count > budget)
            {
                budget = 0;
                throw new InvalidDataException("The expanded report stream exceeds the size limit.");
            }
            budget -= count;
            output.Write(buffer, 0, count);
        }
        if (input.Position != input.Length)
            throw new InvalidDataException("The compressed layout contains an unsupported trailing payload.");
        return output.ToArray();
    }

    // Keep the final byte out of the inflater's read-ahead buffer until it asks for
    // it. This lets us detect both a trailing payload and a missing zlib trailer
    // before offering a save that would silently discard bytes.
    private sealed class SingleMemberInput(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            long left = Length - Position;
            if (left == 0) throw new InvalidDataException("The compressed layout is incomplete.");
            int available = left > 1 ? (int)(left - 1) : 1;
            return base.Read(buffer, offset, Math.Min(count, available));
        }
    }

    internal static byte[] Encode(byte[] payload, byte[] original)
    {
        using var compressed = new MemoryStream();
        using (var deflater = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            deflater.Write(payload);

        var encrypted = Transform(compressed.GetBuffer().AsSpan(0, (int)compressed.Length), Key, ContentsIv(original), encrypt: true);
        var result = new byte[HeaderSize + encrypted.Length];
        original.AsSpan(0, HeaderSize).CopyTo(result);
        encrypted.CopyTo(result, HeaderSize);
        return result;
    }

    internal static byte[] Mint(byte[] payload, byte[] headerTemplate, ReadOnlySpan<byte> iv)
    {
        if (!SupportsHeader(headerTemplate))
            throw new InvalidDataException("The template uses an unsupported Crystal Contents header.");
        if (iv.Length != 16 || iv.IndexOfAnyExcept((byte)0xff) < 0 || iv.IndexOfAnyExcept((byte)0x00) < 0)
            throw new ArgumentException("A minted Contents IV must be 16 bytes and cannot be all 0x00 or all 0xff.");
        var header = headerTemplate.AsSpan(0, HeaderSize).ToArray();
        // Stored header bytes 16..32 are XORed with 0xff to produce the cipher feedback IV.
        for (int i = 0; i < 16; i++) header[16 + i] = (byte)(iv[i] ^ 0xff);
        return Encode(payload, header);
    }

    // A PromptManager slot is compressed and encrypted on its own like Contents, with a zero IV and no header.
    internal static byte[] DecodeSegment(ReadOnlySpan<byte> segment, ref int budget) =>
        Inflate(Transform(segment, Key, new byte[16], encrypt: false), ref budget);

    internal static byte[] EncodeSegment(byte[] payload)
    {
        using var compressed = new MemoryStream();
        using (var deflater = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            deflater.Write(payload);
        return Transform(compressed.GetBuffer().AsSpan(0, (int)compressed.Length), Key, new byte[16], encrypt: true);
    }

    private static byte[] ContentsIv(byte[] header)
    {
        var iv = header.AsSpan(16, 16).ToArray();
        for (int i = 0; i < iv.Length; i++) iv[i] ^= 0xff;
        return iv;
    }

    private static byte[] Transform(ReadOnlySpan<byte> source, ReadOnlySpan<byte> storedKey, byte[] feedback, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        var key = storedKey.ToArray();
        ReverseWords(key);
        aes.Key = key;
        using var cipher = aes.CreateEncryptor();

        var result = new byte[source.Length];
        var keystream = new byte[16];
        for (var offset = 0; offset < source.Length; offset += 16)
        {
            ReverseWords(feedback);
            cipher.TransformBlock(feedback, 0, 16, keystream, 0);
            ReverseWords(keystream);
            int count = Math.Min(16, source.Length - offset);
            for (var i = 0; i < count; i++)
            {
                result[offset + i] = (byte)(source[offset + i] ^ keystream[i]);
                feedback[i] = encrypt ? result[offset + i] : source[offset + i];
            }
        }
        return result;
    }

    private static void ReverseWords(Span<byte> block)
    {
        for (var i = 0; i < block.Length; i += 4)
        {
            var word = block[i..];
            BinaryPrimitives.WriteUInt32LittleEndian(word, BinaryPrimitives.ReadUInt32BigEndian(word));
        }
    }
}
