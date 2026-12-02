using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace RptStudio.Core;

// The fixed-key Contents envelope used by modern Crystal reports. The word order of
// the AES primitive is documented by Majorsilence.Crystal (see THIRD-PARTY-NOTICES).
internal static class ContentsCodec
{
    private const int HeaderSize = 34;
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
        if (!SupportsHeader(stream))
            throw new InvalidDataException("This report uses an unsupported Crystal Contents header.");

        var compressed = Transform(stream.AsSpan(HeaderSize), stream, encrypt: false);
        using var input = new SingleMemberInput(compressed);
        using var inflater = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[32768];
        int count;
        while ((count = inflater.Read(buffer)) != 0)
        {
            if (output.Length + count > MaxPayloadSize)
                throw new InvalidDataException("The expanded report layout exceeds 32 MiB.");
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

        var encrypted = Transform(compressed.GetBuffer().AsSpan(0, (int)compressed.Length), original, encrypt: true);
        var result = new byte[HeaderSize + encrypted.Length];
        original.AsSpan(0, HeaderSize).CopyTo(result);
        encrypted.CopyTo(result, HeaderSize);
        return result;
    }

    private static byte[] Transform(ReadOnlySpan<byte> source, byte[] header, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        var key = Key.ToArray();
        ReverseWords(key);
        aes.Key = key;
        using var cipher = aes.CreateEncryptor();
        var feedback = header.AsSpan(16, 16).ToArray();
        for (var i = 0; i < feedback.Length; i++)
            feedback[i] ^= 0xff;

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
