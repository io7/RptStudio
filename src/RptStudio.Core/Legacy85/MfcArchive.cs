using System.Buffers.Binary;
using System.Text;

namespace RptStudio.Core.Legacy85;

// On disk every class in this subset has schema 0. Examples of other schemas
// must supply their own grammar before the reader can use them.
internal enum MfcClass
{
    RDReportDefinition, DefaultPrinter, FontManager, TypeFace, LogicalFont, RDPaigeManager,
    RDFieldManager, RDDatabaseFieldDefinition, RDFormulaFieldDefinition, RDSpecialVarFieldDefinition,
    RDSummaryFieldDefinition, RDGroupNameFieldDefinition, RDPromptingVarFieldDefinition, RDSortField,
    RDPageAreaPair, RDReportAreaPair, RDGroupAreaPair, RDDetailArea, RDArea,
    RDPageHeaderSection, RDReportHeaderSection, RDGroupHeaderSection, RDDetailSection,
    RDGroupFooterSection, RDPageFooterSection, RDReportFooterSection,
    RDFieldObject, RDTextObject, RDLineObject, RDBoxObject, RDChartObject, RDCrossTabObject,
    RDSectionContainerRef, RDGuidelineConnection, RDVerticalGuideline, RDHorizontalRulerDefinition,
    RDReportObjectFormat, RDAdornmentType, RDFontColour, RDFieldFormat, RDParagraph,
    RDTextElement, RDFieldElement, RDChartDefinition, RDCrossTabCell, RDCrossTabRow, RDCrossTabColumn,
    RDFieldObjectInCrossTab, RDTextObjectInCrossTab, RDReportFormulaInterface,
    FLFormulaVariableManager, FLFormulaVariable
}

/// <summary>The class map and the object map share one monotonically increasing index.</summary>
internal sealed class MfcArchive
{
    internal const int MaxList = 4096, MaxDepth = 64;
    private const int MaxEntries = 65536;
    private static readonly Dictionary<string, MfcClass> Types =
        Enum.GetValues<MfcClass>().ToDictionary(x => x.ToString(), StringComparer.Ordinal);
    private readonly Dictionary<int, MfcClass> classes = [];
    private readonly HashSet<MfcClass> declared = [];
    private readonly Dictionary<int, MfcClass> objects = [];
    private readonly byte[] data;
    private readonly Encoding encoding;
    private int next = 1;
    private int remainingReferences = 262144;
    internal int Offset { get; private set; }
    internal bool AtEnd => Offset == data.Length;

    internal MfcArchive(byte[] data, Encoding encoding)
    {
        Check(data.Length <= ReportDocument.MaxFileSize);
        this.data = data;
        this.encoding = encoding;
    }

    internal static InvalidDataException Invalid() => new("Unsupported or incomplete Crystal 8.5 layout.");
    internal static void Check(bool valid)
    {
        if (!valid) throw Invalid();
    }

    internal ReadOnlySpan<byte> Take(int length)
    {
        if ((uint)length > (uint)(data.Length - Offset)) throw Invalid();
        int at = Offset;
        Offset += length;
        return data.AsSpan(at, length);
    }

    internal int Word() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    internal int PeekWord() => data.Length - Offset >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(Offset)) : 0;
    internal int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    internal bool Flag()
    {
        int value = Word();
        Check(value <= 1);
        return value == 1;
    }
    internal void Expect(int value) => Check(Word() == value);
    internal void Version(int revision = 0) => Expect(0x500 + revision);
    internal void CheckZero(int size) => Check(Take(size).IndexOfAnyExcept((byte)0) < 0);

    internal int[] Words(int count)
    {
        int[] words = new int[count];
        for (int i = 0; i < count; i++) words[i] = Word();
        return words;
    }

    internal int Count()
    {
        int n = Int();
        Check(n is >= 0 and <= MaxList);
        return n;
    }

    internal string DecodeText(ReadOnlySpan<byte> bytes) => encoding.GetString(bytes);

    internal string Text(int size)
    {
        Check(size <= 65536);
        try { return encoding.GetString(Take(size)); }
        catch (DecoderFallbackException) { throw Invalid(); }
    }

    internal string CString()
    {
        int size = Take(1)[0];
        if (size == 255)
        {
            size = Word();
            Check(size != 0xfffe); // Unicode marker in an ANSI archive.
            if (size == 0xffff) size = Int();
        }
        return Text(size);
    }

    internal readonly record struct Reference(int Id, MfcClass Type, bool Inline);

    internal Reference ReadReference()
    {
        Check(--remainingReferences >= 0);
        int tag = Word();
        MfcClass type;
        if (tag == 0xffff)
        {
            Expect(0);
            int length = Word();
            Check(length is > 0 and <= 64);
            string name = Encoding.ASCII.GetString(Take(length));
            Check(Types.TryGetValue(name, out type) && declared.Add(type));
            classes.Add(Allocate(), type);
        }
        else
        {
            // A 7FFF tag extends the following index to 31 bits. Its top bit
            // distinguishes a known class (new object) from an old object.
            bool wide = tag == 0x7fff;
            int value = wide ? Int() : tag;
            int bit = wide ? int.MinValue : 0x8000;
            int index = value & ~bit;
            if ((value & bit) == 0)
            {
                if (index == 0) return default;
                Check(objects.TryGetValue(index, out type));
                return new(index, type, false);
            }
            Check(classes.TryGetValue(index, out type));
        }

        int id = Allocate();
        // Children can refer to their owner before its body ends.
        objects.Add(id, type);
        return new(id, type, true);
    }

    private int Allocate()
    {
        Check(next <= MaxEntries);
        return next++;
    }
}
