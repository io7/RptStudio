using System.Text;
using static RptStudio.Core.Legacy85.MfcArchive;
using static RptStudio.Core.Legacy85.MfcClass;

namespace RptStudio.Core.Legacy85;

// Follow references at the point where they are written. A field can introduce
// its group, its section, or even the whole report header before its own tail.
internal sealed partial class LegacyGrammar
{
    private readonly MfcArchive input;
    private readonly LegacyModel model = new();
    private readonly Dictionary<int, object> values = [];
    private readonly Dictionary<int, (int Kind, int Group, int Header, int Footer)> pairs = [];
    private int depth, owner, root, manager;

    private LegacyGrammar(byte[] data, Encoding encoding) => input = new(data, encoding);

    internal static LegacyModel Read(byte[] data, Encoding encoding)
    {
        var reader = new LegacyGrammar(data, encoding);
        reader.input.Version(1);
        reader.input.Expect(5);
        reader.input.CheckZero(5);
        reader.Read(RDReportDefinition);
        Check(reader.input.AtEnd);
        reader.Validate();
        reader.model.EndOffset = reader.input.Offset;
        return reader.model;
    }

    private int Read(MfcClass type) => Read(t => t == type);

    private int Read(Func<MfcClass, bool> accepts, bool optional = false)
    {
        var reference = input.ReadReference();
        if (optional && reference.Id == 0) return 0;
        Check(reference.Id != 0 && accepts(reference.Type));
        if (reference.Inline)
        {
            if (++depth > MaxDepth) throw new InvalidDataException("The Crystal 8.5 layout is nested too deeply.");
            int parent = owner;
            owner = reference.Id;
            ReadBody(reference.Type);
            owner = parent;
            depth--;
        }
        return reference.Id;
    }

    private T Get<T>(MfcClass type)
    {
        int id = Read(type);
        return values.TryGetValue(id, out var result) && result is T item ? item : throw Invalid();
    }

    private void Back(int id)
    {
        var reference = input.ReadReference();
        Check(!reference.Inline && id > 0 && reference.Id == id);
    }

    private int[] ListOf(MfcClass type) => ListOf(t => t == type);

    private int[] ListOf(Func<MfcClass, bool> accepts)
    {
        int count = input.Count();
        int[] result = new int[count];
        for (int i = 0; i < count; i++) result[i] = Read(accepts);
        return result;
    }

    private void Unknown(int size)
    {
        model.Unmapped.Add(new(owner, input.Offset, size));
        input.Take(size);
    }

    private void ReadBody(MfcClass type)
    {
        switch (type)
        {
            case RDReportDefinition:
                Report();
                break;
            case DefaultPrinter:
                input.Version();
                int present = input.Word();
                Check(present <= 1);
                if (present == 1) model.Printer = input.Words(7);
                break;
            case FontManager:
                input.Version();
                Read(DefaultPrinter);
                ListOf(TypeFace);
                break;
            case TypeFace:
                input.Version();
                input.CString();
                Unknown(8);
                ListOf(LogicalFont);
                break;
            case LogicalFont:
                input.Version();
                Read(TypeFace);
                Unknown(10);
                break;
            case RDPaigeManager:
                input.Version();
                Back(root);
                break;
            case RDFieldManager:
                FieldManager();
                break;
            case RDSortField:
                input.Version();
                model.Sorts.Add(new(Read(IsField), input.Word()));
                break;
            case RDReportFormulaInterface:
                input.Version();
                Back(root);
                Back(manager);
                break;
            case FLFormulaVariableManager:
                input.Version();
                ListOf(FLFormulaVariable);
                break;
            case FLFormulaVariable:
                input.Version();
                Read(FLFormulaVariableManager);
                model.Variables.Add(new(input.CString(), input.Word()));
                break;
            case RDArea:
                Area();
                break;
            default:
                if (IsField(type)) Field(type);
                else if (IsPair(type)) Pair(type);
                else if (IsSection(type)) Section(type);
                else if (IsObject(type) || type is RDFieldObjectInCrossTab or RDTextObjectInCrossTab) PlacedObject(type);
                else ObjectPart(type);
                break;
        }
    }

    private void Report()
    {
        Check(root == 0 && depth == 1);
        root = owner;
        input.Version(1);
        Unknown(6);
        input.Version(1);
        Unknown(22);
        Read(DefaultPrinter);
        input.Version();
        Read(FontManager);
        Read(RDPaigeManager);
        Read(RDFieldManager);
        input.Version();
        model.Margins = [input.Int(), input.Int(), input.Int(), input.Int()];
        ListOf(RDSortField);
        input.CheckZero(4);
        int[] bands = ListOf(IsPair);
        input.Version(1);
        input.Expect(1);
        Read(RDHorizontalRulerDefinition);
        model.SectionOrder = ListOf(IsSection);
        input.CheckZero(4);
        int[] crossTabs = ListOf(RDCrossTabObject);
        Unknown(10);
        Read(RDReportFormulaInterface);
        input.Version();
        Read(FLFormulaVariableManager);
        input.Version();
        Unknown(22);
        Unique(bands, pairs.Keys);
        Unique(crossTabs, model.Objects.Where(o => o.Kind == 8).Select(o => o.Id));
    }

    private static bool IsField(MfcClass type) => type is RDDatabaseFieldDefinition or RDFormulaFieldDefinition
        or RDSpecialVarFieldDefinition or RDSummaryFieldDefinition or RDGroupNameFieldDefinition or RDPromptingVarFieldDefinition;

    private void FieldManager()
    {
        Check(manager == 0);
        manager = owner;
        input.Version();
        input.Version();
        Back(root);
        var kinds = new[] { RDDatabaseFieldDefinition, RDFormulaFieldDefinition, RDSpecialVarFieldDefinition,
            RDSummaryFieldDefinition, RDGroupNameFieldDefinition, RDPromptingVarFieldDefinition };
        var pools = new int[kinds.Length][];
        for (int i = 0; i < kinds.Length; i++) pools[i] = ListOf(kinds[i]);
        model.FieldPools = pools;
        model.SelectionFormulas = [Read(RDFormulaFieldDefinition), Read(RDFormulaFieldDefinition),
            Read(RDFormulaFieldDefinition), Read(RDFormulaFieldDefinition)];
    }

    private void Field(MfcClass kind)
    {
        input.Version();
        string name = input.CString();
        int type = input.Word(), width = input.Word();
        Back(manager);
        string alias = input.CString();
        input.Version();
        var field = new LegacyField(kind, name, type, width, alias);
        switch (kind)
        {
            case RDDatabaseFieldDefinition:
                input.Version();
                input.Expect(0x1008);
                string source = input.Text(input.Word());
                Check(name.Length > 0 && source.EndsWith('\0') &&
                    source[..^1].EndsWith("." + name, StringComparison.OrdinalIgnoreCase));
                field = field with { Source = source[..^1] };
                break;
            case RDFormulaFieldDefinition:
                string expression = input.CString();
                int usage = input.Word();
                byte[] flags = input.Take(12).ToArray();
                field = field with { Source = expression, References = ListOf(IsField), Operation = usage, FormulaFlags = flags };
                input.Version();
                break;
            case RDSpecialVarFieldDefinition:
                field = field with { Operation = input.Word() };
                break;
            case RDSummaryFieldDefinition:
                int pair = Read(t => t is RDGroupAreaPair or RDReportAreaPair, optional: true);
                int grid = Read(t => t is RDCrossTabObject, optional: true);
                Check((pair == 0) != (grid == 0));
                field = field with { References = [pair, grid, Read(IsField)], Operation = input.Word() };
                Unknown(2);
                break;
            case RDGroupNameFieldDefinition:
                field = field with { Operation = input.Int(), Source = input.CString() };
                break;
            case RDPromptingVarFieldDefinition:
                int paramId = input.Word();
                Unknown(5);
                input.Expect(type);
                int valueLength = input.Word();
                string? defaultValue = ReadPromptDefault(type, valueLength, out bool unsupportedDefault);
                field = field with { Operation = paramId, DefaultValue = defaultValue, HasUnsupportedDefault = unsupportedDefault };
                break;
            default:
                throw Invalid();
        }
        model.Fields.Add(owner, field);
    }

    private const int JulianDayOffset = 1_721_425;

    private string? ReadPromptDefault(int type, int length, out bool unsupported)
    {
        unsupported = false;
        if (length == 0) return null;
        int start = input.Offset;
        byte[] raw = input.Take(length).ToArray();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        switch (type)
        {
            case 6 or 7 when length == 8:
            {
                double stored = System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(raw);
                if (!double.IsFinite(stored))
                {
                    model.Unmapped.Add(new(owner, start, length));
                    unsupported = true;
                    return null;
                }
                double value = stored / 100d;
                for (int digits = 1; digits <= 17; digits++)
                {
                    double shown = double.Parse(value.ToString("G" + digits.ToString(inv), inv), inv);
                    if (shown * 100d == stored) return shown.ToString("R", inv);
                }
                return value.ToString("R", inv);
            }
            case 8 when length == 2:
                return System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(raw) != 0 ? "true" : "false";
            case 9 when length == 4:
                if (TryDecodeCrystalDay(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(raw), out string? dateText))
                    return dateText;
                break;
            case 10 when length == 4:
                if (TryDecodeCrystalSeconds(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(raw), out string? timeText))
                    return timeText;
                break;
            case 15 when length == 8:
                if (TryDecodeCrystalDay(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(0, 4)), out string? dtDate) &&
                    TryDecodeCrystalSeconds(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(4, 4)), out string? dtTime))
                    return dtDate + "T" + dtTime;
                break;
            case 11:
            {
                if (TryDecodeCString(raw, out string? text))
                    return text;
                break;
            }
        }
        model.Unmapped.Add(new(owner, start, length));
        unsupported = true;
        return null;
    }

    private bool TryDecodeCString(byte[] raw, out string? text)
    {
        text = null;
        if (raw.Length < 1) return false;
        int pos = 1;
        int size = raw[0];
        if (size == 255)
        {
            if (raw.Length < 3) return false;
            size = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(1, 2));
            pos = 3;
            if (size == 0xfffe) return false;
            if (size == 0xffff)
            {
                if (raw.Length < 7) return false;
                size = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(3, 4));
                pos = 7;
            }
        }
        // PromptManager requires a nonempty discrete value and XML-safe text.
        if (size <= 0 || size != raw.Length - pos) return false;
        try
        {
            text = System.Xml.XmlConvert.VerifyXmlChars(input.DecodeText(raw.AsSpan(pos, size)));
            return true;
        }
        catch (System.Xml.XmlException)
        {
            return false;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryDecodeCrystalDay(int day, out string? text)
    {
        int dayNumber = day - JulianDayOffset;
        if (dayNumber < DateOnly.MinValue.DayNumber || dayNumber > DateOnly.MaxValue.DayNumber)
        {
            text = null;
            return false;
        }
        text = DateOnly.FromDayNumber(dayNumber).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    private static bool TryDecodeCrystalSeconds(int seconds, out string? text)
    {
        if (seconds is < 0 or >= 86_400)
        {
            text = null;
            return false;
        }
        text = TimeOnly.FromTimeSpan(TimeSpan.FromSeconds(seconds)).ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }
}
