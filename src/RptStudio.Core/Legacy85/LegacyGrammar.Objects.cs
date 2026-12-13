using static RptStudio.Core.Legacy85.MfcArchive;
using static RptStudio.Core.Legacy85.MfcClass;

namespace RptStudio.Core.Legacy85;

internal sealed partial class LegacyGrammar
{
    private static bool IsObject(MfcClass type) => type is RDFieldObject or RDTextObject or RDLineObject
        or RDBoxObject or RDChartObject or RDCrossTabObject;

    private void PlacedObject(MfcClass type)
    {
        input.Version();
        var placement = Get<LegacyPlacement>(RDSectionContainerRef);
        var format = Get<LegacyObjectFormat>(RDReportObjectFormat);
        var border = Get<LegacyBorder>(RDAdornmentType);
        input.Version(type is RDTextObject or RDTextObjectInCrossTab ? 1 : 0);

        int kind, field = 0;
        LegacyFont? font = null;
        LegacyFieldFormat? fieldFormat = null;
        LegacyParagraph[] paragraphs = [];
        string? title = null;
        switch (type)
        {
            case RDFieldObject:
            case RDFieldObjectInCrossTab:
                kind = 1;
                field = Read(IsField);
                font = Get<LegacyFont>(RDFontColour);
                fieldFormat = Get<LegacyFieldFormat>(RDFieldFormat);
                break;
            case RDTextObject:
            case RDTextObjectInCrossTab:
                kind = 2;
                paragraphs = new LegacyParagraph[input.Count()];
                for (int i = 0; i < paragraphs.Length; i++) paragraphs[i] = Get<LegacyParagraph>(RDParagraph);
                break;
            case RDLineObject:
            case RDBoxObject:
                kind = type == RDLineObject ? 3 : 4;
                Read(IsSection);
                Unknown(10);
                input.Version();
                Unknown(2);
                break;
            case RDChartObject:
                kind = 7;
                input.Version();
                Unknown(24);
                input.Version();
                title = Get<string>(RDChartDefinition);
                Unknown(15);
                break;
            case RDCrossTabObject:
                kind = 8;
                Unknown(24);
                ListOf(RDCrossTabCell);
                ListOf(RDCrossTabRow);
                ListOf(RDCrossTabColumn);
                break;
            default:
                throw Invalid();
        }
        var obj = new LegacyObject(owner, kind, placement, format, border, field, font, fieldFormat, paragraphs, title);
        if (type is RDFieldObjectInCrossTab or RDTextObjectInCrossTab)
        {
            input.Version();
            Read(RDCrossTabObject);
            model.CellObjects.Add(obj);
        }
        else model.Objects.Add(obj);
    }

    private void ObjectPart(MfcClass type)
    {
        input.Version(type == RDGuidelineConnection ? 1 : 0);
        switch (type)
        {
            case RDSectionContainerRef:
                int section = Read(IsSection), left = input.Int(), top = input.Int();
                int[] first = ListOf(RDGuidelineConnection), second = ListOf(RDGuidelineConnection);
                values.Add(owner, new LegacyPlacement(section, left, top, input.Int(), input.Int(), first, second));
                input.CheckZero(16);
                break;
            case RDGuidelineConnection:
                input.Version();
                int edge = input.Word();
                Unknown(10);
                input.Version();
                model.Connections.Add(new(owner, edge, Read(RDVerticalGuideline)));
                break;
            case RDVerticalGuideline:
                Read(RDHorizontalRulerDefinition);
                model.Guides.Add(new(owner, input.Int(), ListOf(RDGuidelineConnection)));
                input.Version();
                break;
            case RDHorizontalRulerDefinition:
                ListOf(RDVerticalGuideline);
                input.Version();
                Back(root);
                break;
            case RDReportObjectFormat:
                input.Version();
                values.Add(owner, new LegacyObjectFormat(!input.Flag(), input.Word(), input.Word(),
                    input.Flag(), !input.Flag(), input.Flag()));
                input.Version();
                input.CheckZero(12);
                break;
            case RDAdornmentType:
                int l = input.Word(), r = input.Word(), t = input.Word(), b = input.Word();
                bool tight = input.Int() != 0, shadow = input.Int() != 0;
                Unknown(2);
                values.Add(owner, new LegacyBorder(l, r, t, b, tight, shadow, unchecked((uint)input.Int()), input.Int()));
                Unknown(6);
                input.Version();
                input.CheckZero(22);
                break;
            case RDFontColour:
                input.Version(1);
                string face = input.CString();
                Unknown(2);
                byte pitch = input.Take(1)[0];
                Unknown(4);
                int twips = input.Int();
                Unknown(4);
                bool underline = (input.Take(1)[0] & 4) != 0;
                Unknown(3);
                values.Add(owner, new LegacyFont(face, pitch, twips, underline, input.Int()));
                Unknown(4);
                input.Version();
                Unknown(2);
                break;
            case RDFieldFormat:
                FieldFormat();
                break;
            case RDParagraph:
                Read(t => t is RDTextObject or RDTextObjectInCrossTab);
                var elements = new LegacyElement[input.Count()];
                for (int i = 0; i < elements.Length; i++)
                {
                    int id = Read(t => t is RDTextElement or RDFieldElement);
                    if (!values.TryGetValue(id, out var value) || value is not LegacyElement element) throw Invalid();
                    elements[i] = element;
                }
                Unknown(16);
                values.Add(owner, new LegacyParagraph(input.Word(), input.Word(), elements));
                Unknown(6);
                break;
            case RDTextElement:
            case RDFieldElement:
                Read(RDParagraph);
                var font = Get<LegacyFont>(RDFontColour);
                input.Version();
                values.Add(owner, type == RDTextElement
                    ? new LegacyElement(font, input.CString(), 0, null)
                    : new LegacyElement(font, null, Read(IsField), Get<LegacyFieldFormat>(RDFieldFormat)));
                break;
            case RDChartDefinition:
                Read(t => IsField(t) || IsPair(t));
                Unknown(26);
                Read(RDSummaryFieldDefinition);
                values.Add(owner, input.CString());
                break;
            case RDCrossTabCell:
                Unknown(26);
                input.Version();
                Unknown(16);
                Read(RDFieldObjectInCrossTab);
                Read(RDCrossTabObject);
                break;
            case RDCrossTabRow:
            case RDCrossTabColumn:
                Unknown(20);
                ListOf(RDCrossTabCell);
                Read(t => t == RDFieldObjectInCrossTab, optional: true);
                input.Version();
                Read(IsField, optional: true);
                Unknown(10);
                input.CString();
                Unknown(4);
                input.CString();
                Read(t => t == RDGroupNameFieldDefinition, optional: true);
                Unknown(2);
                Read(RDTextObjectInCrossTab);
                Read(RDCrossTabObject);
                break;
            default:
                throw Invalid();
        }
    }

    private void FieldFormat()
    {
        // The two sets of number separators and both time labels are CStrings.
        // A fixed-size skip here would read into the next object on some reports.
        for (int i = 0; i < 4; i++) input.Version();
        Unknown(2);
        bool system = input.Flag();
        Unknown(26);
        var text = new string[14];
        for (int i = 0; i < 3; i++) text[i] = input.CString();
        Unknown(46);
        int currency = input.Word();
        Unknown(4);
        for (int i = 3; i < 6; i++) text[i] = input.CString();
        Unknown(56);
        for (int i = 6; i < 9; i++) text[i] = input.CString();
        Unknown(34);
        for (int i = 9; i < 13; i++) text[i] = input.CString();
        Unknown(26);
        text[13] = input.CString();
        Unknown(38);
        values.Add(owner, new LegacyFieldFormat(system, currency, text));
    }
}
