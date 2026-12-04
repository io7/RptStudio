using System.Buffers.Binary;
using System.Text;

namespace RptStudio.Core;

public sealed record LegacyDatabaseField(string Source, string Type, int Width);
public sealed record LegacyFormulaField(string Name, string Type, string Text);
public sealed record LegacyFieldDefinitions(IReadOnlyList<LegacyDatabaseField> Database, IReadOnlyList<LegacyFormulaField>? Formulas);

// The Crystal 8.5 MFC field manager stores an object count for each pool. A class
// descriptor introduces its first instance; later instances use the archive's class ID.
internal ref struct LegacyFieldReader(ReadOnlySpan<byte> bytes, Encoding encoding)
{
    private const int MaxFields = 4096;
    private ReadOnlySpan<byte> remaining = bytes;

    internal static LegacyFieldDefinitions? Read(ReadOnlySpan<byte> archive, Encoding encoding)
    {
        ReadOnlySpan<byte> marker = [255, 255, 0, 0, 14, 0, .. "RDFieldManager"u8];
        int manager = archive.IndexOf(marker);
        if (manager < 0) return null;
        var after = archive[(manager + marker.Length)..];
        if (after.IndexOf(marker) >= 0) return null;
        var reader = new LegacyFieldReader(after, encoding);
        try { return reader.ReadPools(); }
        catch (InvalidDataException) { return null; }
        catch (DecoderFallbackException) { return null; }
    }

    private LegacyFieldDefinitions ReadPools()
    {
        Expect([0, 5, 0, 5, 2, 0]);
        int count = Count();
        if (count == 0) throw Unsupported();
        NewClass("RDDatabaseFieldDefinition"u8);
        var fields = new List<LegacyDatabaseField>(count);
        int owner = 0;
        for (int i = 0; i < count; i++)
        {
            if (i > 0) OldClass(owner + 1);
            var value = Definition();
            if (i == 0) owner = value.Owner;
            if (value.Owner != owner || owner + count + 2 >= 0x7fff) throw Unsupported();
            Expect([0, 5, 8, 16]);
            var name = Take(Word());
            if (name.Length < 2 || name[^1] != 0) throw Unsupported();
            string source = Text(name[..^1], multiline: false);
            if (!source.EndsWith("." + value.Name, StringComparison.OrdinalIgnoreCase)) throw Unsupported();
            fields.Add(new(source, TypeName(value.Type), value.Width));
        }

        // Keep a complete database pool readable if a later formula contains an unknown
        // serialized dependency. Never offer part of that formula pool as the complete list.
        try { return new(fields, ReadFormulas(owner, owner + count + 2)); }
        catch (InvalidDataException) { return new(fields, null); }
        catch (DecoderFallbackException) { return new(fields, null); }
    }

    private List<LegacyFormulaField> ReadFormulas(int owner, int classId)
    {
        int count = Count();
        var formulas = new List<LegacyFormulaField>(count);
        if (count > 0) NewClass("RDFormulaFieldDefinition"u8);
        for (int i = 0; i < count; i++)
        {
            if (i > 0) OldClass(classId);
            var value = Definition();
            if (value.Owner != owner) throw Unsupported();
            string source = CString(multiline: true);
            Take(14); // Seven option words precede the serialized dependencies.
            int dependencies = Count();
            for (int j = 0; j < dependencies; j++) ReadDependency(owner);
            Expect([0, 5]);
            formulas.Add(new(value.Name, TypeName(value.Type), source));
        }
        if (Count() == 0) throw Unsupported();
        NewClass("RDSpecialVarFieldDefinition"u8);
        return formulas;
    }

    private void ReadDependency(int owner)
    {
        int tag = Word();
        if (tag is > 0 and < 0x7fff) return; // A previously serialized object.
        if (tag != 0xffff) throw Unsupported();
        ClassBody("RDPromptingVarFieldDefinition"u8);
        var field = Definition();
        if (field.Owner != owner || field.Type != 6 || field.Width != 8) throw Unsupported();
        Take(2); // Prompt identifier.
        Expect([0, 0, 0, 0, 0, 6, 0, 8, 0]);
        Take(8); // One stored Number default.
    }

    private (string Name, int Type, int Width, int Owner) Definition()
    {
        Expect([0, 5]);
        string name = CString(multiline: false);
        int type = Word(), width = Word(), owner = Word();
        if (owner is 0 or >= 0x7fff) throw Unsupported();
        Expect([0, 0, 5]);
        return (name, type, width, owner);
    }

    private string CString(bool multiline)
    {
        int size = Take(1)[0];
        if (size == 255)
        {
            size = Word();
            if (size == 0xfffe) throw Unsupported(); // Unicode marker in an ANSI archive.
            if (size == 0xffff) size = BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        }
        if (size < 0 || size > (multiline ? 65536 : 1024)) throw Unsupported();
        return Text(Take(size), multiline);
    }

    private string Text(ReadOnlySpan<byte> value, bool multiline)
    {
        string result = encoding.GetString(value);
        if ((!multiline && result.Length == 0) ||
            result.Any(c => char.IsControl(c) && !(multiline && c is '\t' or '\r' or '\n'))) throw Unsupported();
        return result;
    }

    private static string TypeName(int type) => type switch
    {
        4 => "Int32", 6 => "Number", 9 => "Date", 11 => "String", 13 => "Memo",
        _ => FormattableString.Invariant($"Native type {type}")
    };

    private void NewClass(ReadOnlySpan<byte> name) { Expect([255, 255]); ClassBody(name); }
    private void ClassBody(ReadOnlySpan<byte> name)
    {
        if (Word() != 0 || Word() != name.Length) throw Unsupported();
        Expect(name);
    }
    private void OldClass(int id) { if (Word() != (0x8000 | id)) throw Unsupported(); }
    private int Word() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    private int Count()
    {
        int count = BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        return count is >= 0 and <= MaxFields ? count : throw Unsupported();
    }
    private void Expect(scoped ReadOnlySpan<byte> value)
    {
        if (!Take(value.Length).SequenceEqual(value)) throw Unsupported();
    }
    private ReadOnlySpan<byte> Take(int length)
    {
        if ((uint)length > (uint)remaining.Length) throw Unsupported();
        var result = remaining[..length];
        remaining = remaining[length..];
        return result;
    }
    private static InvalidDataException Unsupported() => new("Unrecognized Crystal 8.5 field record.");
}
