using System.Buffers.Binary;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// The function wrapper stores repository metadata followed by one description per argument.
// A new report-local function has empty metadata. Preserve the metadata of an existing function.
internal static class NativeFunction
{
    internal static byte[] Options(NativeFormula? original, int parameters)
    {
        byte[] tail;
        if (original == null)
        {
            return [..String(""), 0, 0, 0, 0, 0, 1, 0, 0, ..String(""), ..String(""), ..String(""), ..String(""), ..String(""),
                ..UInt16(parameters), ..Enumerable.Range(0, parameters).SelectMany(_ => String("")), 0, 1, 0, 0, 0, 0, 0, 0];
        }
        var wrapper = original.Wrapper.Data;
        tail = wrapper[(8 + BinaryPrimitives.ReadInt32BigEndian(wrapper.AsSpan(4)))..];
        int at = 0;
        int EndOfString(int start)
        {
            if (start < 0 || start > tail.Length - 4) return -1;
            int length = BinaryPrimitives.ReadInt32BigEndian(tail.AsSpan(start));
            return length >= 0 && length <= tail.Length - start - 4 ? start + 4 + length : -1;
        }
        at = EndOfString(at);
        if (at >= 0 && at <= tail.Length - 8) at += 8; else at = -1;
        for (int n = 0; n < 5; n++) at = EndOfString(at);
        if (at < 0 || at > tail.Length - 2) throw new ArgumentException("This custom function has unrecognized parameter metadata.");
        int count = BinaryPrimitives.ReadUInt16BigEndian(tail.AsSpan(at));
        if (count == parameters) return tail;
        using var output = new MemoryStream();
        output.Write(tail.AsSpan(0, at));
        output.Write(UInt16(parameters));
        at += 2;
        for (int i = 0; i < count; i++)
        {
            int end = EndOfString(at);
            if (end < 0) throw new ArgumentException("This custom function has incomplete parameter descriptions.");
            if (i < parameters) output.Write(tail.AsSpan(at, end - at));
            at = end;
        }
        for (int i = count; i < parameters; i++) output.Write(String(""));
        output.Write(tail.AsSpan(at));
        return output.ToArray();
    }
}
