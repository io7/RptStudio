using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

// The fixtures under fixtures/parameters are synthetic reports that SP40 (VM 116) created and saved through RAS (R-004 probes).
public sealed partial class ParameterAuthoringTests
{
    internal static byte[] Load(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "parameters", name + ".rpt"));

    internal static byte[] Payload(byte[] file, string scope = "") => ContentsCodec.Decode(NativeReportFixture.StreamBytes(file, scope));

    internal static List<TslvRecord> Records(byte[] file, string scope = "") => TslvReader.ReadAll(Payload(file, scope));

    internal static List<byte[]> Parameters(byte[] file, string scope = "") => Records(file, scope).Where(r => r.Tag == 122).Select(r => r.Data).ToList();

    internal static int Census(byte[] file, string scope = "")
    {
        var manager = Records(file, scope).Single(r => r.Tag == 111);
        return BinaryPrimitives.ReadUInt16BigEndian(manager.Data.AsSpan(8 + 12)) ^ 0x6e6e;
    }

    /// <summary>The four PromptManager slots as text (null when absent), read through the tag-365 table.</summary>
    internal static string?[] Slots(byte[] file, string scope = "")
    {
        var table = Records(file, scope).Single(r => r.Tag == 365);
        var slots = new string?[4];
        byte[]? stream = null;
        for (int slot = 0; slot < 4; slot++)
        {
            int offset = table.ReadInt32BE(slot * 8), length = table.ReadInt32BE(slot * 8 + 4);
            if (length == 0) continue;
            stream ??= NativeReportFixture.StreamBytes(file, scope, "PromptManager");
            int budget = ContentsCodec.MaxPayloadSize;
            slots[slot] = Encoding.UTF8.GetString(ContentsCodec.DecodeSegment(stream.AsSpan(offset, length), ref budget));
        }
        return slots;
    }

    internal static bool HasPromptManager(byte[] file, string scope = "")
    {
        try { NativeReportFixture.StreamBytes(file, scope, "PromptManager"); return true; }
        catch (Exception) { return false; }
    }

    [GeneratedRegex(@"crobj://\{[0-9A-F-]{36}\}")]
    private static partial Regex CrystalObject();

    // GUIDs are new for every parameter; number them in order of appearance.
    internal static string Normalize(string? xml)
    {
        if (xml == null) return "";
        var seen = new Dictionary<string, int>();
        return CrystalObject().Replace(xml, m => "crobj://" + (seen.TryGetValue(m.Value, out int n) ? n : seen[m.Value] = seen.Count));
    }

    // The parameter number and the crobj GUID differ between two authored copies of one definition.
    internal static byte[] Comparable(byte[] data)
    {
        var copy = (byte[])data.Clone();
        int at = 8 + BinaryPrimitives.ReadInt32BigEndian(copy.AsSpan(4));
        copy[at] = copy[at + 1] = 0;
        string text = Encoding.Latin1.GetString(copy);
        foreach (Match m in CrystalObject().Matches(text)) copy.AsSpan(m.Index, m.Length).Fill((byte)'G');
        return copy;
    }

    private static LayoutParameterDefinition Only(byte[] file, string scope = "") =>
        Assert.Single(Layout(ReportDocument.Open(file), scope).ParameterDefinitions!);

    private static ReportLayout Layout(ReportDocument doc, string scope) =>
        scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout;

    private static byte[] Apply(byte[] file, ParameterChange change)
    {
        var doc = ReportDocument.Open(file);
        return new NativeEdit(doc.Layout.Revision!, SetParameter: change).Apply(doc);
    }

    [Fact]
    public void ReadsEveryTypeAndOptionFromSapFiles()
    {
        var number = Only(Load("t_number"));
        Assert.True(number.CanEdit);
        Assert.Null(number.ReadOnlyReason);
        Assert.Equal(new ParameterDefinition
        {
            Name = "TNumber", Type = "Number", PromptText = "Pick number", Values = [new("1.5", "One and a half"), new("2")],
            DefaultValue = "2", MinValue = "0", MaxValue = "100"
        }, number.Definition with { Values = number.Definition.Values.ToArray() }, DefinitionComparer.Instance);
        var date = Only(Load("t_date")).Definition;
        Assert.Equal(("Date", "2024-01-01", "2024-12-31", "2024-02-01"), (date.Type, date.MinValue, date.MaxValue, date.DefaultValue));
        Assert.Equal(new[] { "2024-01-15", "2024-02-01" }, date.Values.Select(v => v.Value));
        var time = Only(Load("t_time")).Definition;
        Assert.Equal(("06:00:00", "22:00:00", "17:00:00"), (time.MinValue, time.MaxValue, time.DefaultValue));
        var moment = Only(Load("t_datetime")).Definition;
        Assert.Equal(("2024-01-01T00:00:00", "2024-12-31T23:59:59", "2024-02-01T17:00:00"), (moment.MinValue, moment.MaxValue, moment.DefaultValue));
        var flag = Only(Load("t_bool")).Definition;
        Assert.Equal(("Boolean", "true"), (flag.Type, flag.DefaultValue));
        Assert.Equal(new[] { new ParameterListValue("true", "Yes"), new("false", "No") }, flag.Values);
        var currency = Only(Load("t_currency")).Definition;
        Assert.Equal(("Currency", "1", "1000", "20"), (currency.Type, currency.MinValue, currency.MaxValue, currency.DefaultValue));
        Assert.Equal("10.25", currency.Values[0].Value);
        Assert.Equal("AAA-000", Only(Load("s_mask")).Definition.EditMask);
        var lengths = Only(Load("s_minmax")).Definition;
        Assert.Equal((2, 10), (lengths.MinLength, lengths.MaxLength));
        Assert.Equal("Editable", Only(Load("s_shown")).Definition.ShowOnPanel);
        Assert.Equal("ReadOnly", Only(Load("s_shown_ro")).Definition.ShowOnPanel);
        Assert.Equal(("DiscreteAndRange", true), (Only(Load("s_multi_both")).Definition.ValueKind, Only(Load("s_multi_both")).Definition.AllowMultipleValues));
        Assert.Equal("Range", Only(Load("s_multi_range")).Definition.ValueKind);
        Assert.True(Only(Load("s_opt")).Definition.Optional);
        Assert.False(Only(Load("s_nocustom")).Definition.AllowCustomValues);
        Assert.Equal("", Only(Load("s_noprompt")).Definition.PromptText);
        var two = ReportDocument.Open(Load("t_two")).Layout.ParameterDefinitions!;
        Assert.Equal(new[] { "First", "Second" }, two.Select(p => p.Definition.Name));
        Assert.True(two[1].Definition.Optional);
        Assert.True(ReportDocument.Open(Load("none")).Layout.CanCreateParameter);
        Assert.Empty(ReportDocument.Open(Load("none")).Layout.ParameterDefinitions!);
    }

    public static TheoryData<string> SapFiles => new()
    {
        "t_number", "t_currency", "t_bool", "t_date", "t_time", "t_datetime", "t_two", "t_multi_initial", "t_number_range",
        "t_date_norange", "t_number_nolimit", "s_base", "s_opt", "s_nocustom", "s_noprompt", "s_mask", "s_minmax", "s_shown",
        "s_shown_ro", "s_multi_both", "s_multi_range", "s_nullable", "usage_base"
    };

    [Theory]
    [MemberData(nameof(SapFiles))]
    public void UnchangedEditKeepsTheFileByteForByte(string name)
    {
        byte[] file = Load(name);
        var doc = ReportDocument.Open(file);
        foreach (var parameter in doc.Layout.ParameterDefinitions!)
        {
            Assert.True(parameter.CanEdit, parameter.ReadOnlyReason);
            Assert.Equal(file, doc.SetParameter(new("", "Edit", parameter.Definition.Name, parameter.Definition)));
            Assert.Equal(file, doc.SetParameter(new("", "Rename", parameter.Definition.Name, NewName: parameter.Definition.Name)));
        }
    }

    public static TheoryData<string> SapSingles => new()
    {
        "t_number", "t_currency", "t_bool", "t_date", "t_time", "t_datetime", "t_date_norange", "t_number_nolimit", "s_base",
        "s_opt", "s_nocustom", "s_noprompt", "s_mask", "s_minmax", "s_shown", "s_shown_ro", "s_multi_both", "s_multi_range"
    };

    // A parameter created by RptStudio from the dialog values stores the same tag-122 record and PromptManager text as SP40,
    // apart from its number and GUIDs.
    [Theory]
    [MemberData(nameof(SapSingles))]
    public void CreatedParameterMatchesSapBytes(string name)
    {
        byte[] sap = Load(name);
        var definition = Only(sap).Definition;
        byte[] created = Apply(Load("none"), new("", "Create", Definition: definition));
        Assert.Equal(Comparable(Assert.Single(Parameters(sap))), Comparable(Assert.Single(Parameters(created))));
        var expected = Slots(sap);
        var actual = Slots(created);
        for (int slot = 0; slot < 4; slot++) Assert.Equal(Normalize(expected[slot]), Normalize(actual[slot]));
        Assert.Equal(1, Census(created));
        Assert.Equal(definition, Only(created).Definition, DefinitionComparer.Instance);
    }

    // SP40 sizes each String list value in UTF-16 code units + 1, before the value's own UTF-8 string
    // (evidence/review-138-ee95b91/sap-parity/out/uni_sap.rpt: Tromsø 7, Bærum 6, 日本 3). RptStudio writes that form
    // and reads it back as an editable list.
    [Fact]
    public void NonAsciiListValuesUseSapSizes()
    {
        var definition = new ParameterDefinition { Name = "PTown", Type = "String", PromptText = "Town", Values = [new("Tromsø"), new("Bærum"), new("日本")] };
        byte[] created = Apply(Load("none"), new("", "Create", Definition: definition));
        byte[] record = Assert.Single(Parameters(created));
        foreach (var (value, size) in new[] { ("Tromsø", 7), ("Bærum", 6), ("日本", 3) })
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            var stored = new byte[8 + utf8.Length + 1];
            BinaryPrimitives.WriteInt32BigEndian(stored, size);
            BinaryPrimitives.WriteInt32BigEndian(stored.AsSpan(4), utf8.Length + 1);
            utf8.CopyTo(stored, 8);
            Assert.True(record.AsSpan().IndexOf(stored) >= 0, $"{value} is stored with size {size}");
        }
        var reopened = Only(created);
        Assert.True(reopened.CanEdit, reopened.ReadOnlyReason);
        Assert.Equal(new[] { "Tromsø", "Bærum", "日本" }, reopened.Definition.Values.Select(v => v.Value));
    }

    // SP40 stores CR and LF in the PromptManager as &#xD; and &#xA; (evidence/review-138-ee95b91/native-format/p4/rb_sap_SapCrlf.rpt).
    // Raw, an XML reader turns CR LF into LF, so the CR was lost (R-004 review B2).
    [Fact]
    public void LineBreaksAreStoredAsCharacterReferences()
    {
        var definition = new ParameterDefinition
        {
            Name = "PNote", Type = "String", PromptText = "First line\r\nSecond line", Values = [new("A\r\nB", "Two\nlines")], DefaultValue = "A\r\nB"
        };
        byte[] created = Apply(Load("none"), new("", "Create", Definition: definition));
        string slots = string.Concat(Slots(created));
        Assert.Contains("First line&#xD;&#xA;Second line", slots);
        Assert.Contains("A&#xD;&#xA;B", slots);
        Assert.Contains("Two&#xA;lines", slots);
        var reopened = Only(created);
        Assert.True(reopened.CanEdit, reopened.ReadOnlyReason);
        Assert.Equal(definition with { Values = definition.Values.ToArray() }, reopened.Definition with { Values = reopened.Definition.Values.ToArray() },
            DefinitionComparer.Instance);
        byte[] edited = Apply(created, new("", "Edit", "PNote", reopened.Definition with { PromptText = "One\rTwo\nThree" }));
        Assert.Contains("One&#xD;Two&#xA;Three", string.Concat(Slots(edited)));
        Assert.Equal("One\rTwo\nThree", Only(edited).Definition.PromptText);
    }

    // Opening a report reads every parameter's PromptManager entry. Parsing the slots again for each parameter made that
    // quadratic (R-004 review B5: 3 s at 200 parameters); each slot is now parsed once. The 120 parameters are made by RptStudio.
    [Fact]
    public void OpenIsLinearInTheNumberOfParameters()
    {
        byte[] file = Load("none"), quarter = file;
        for (int n = 0; n < 120; n++)
        {
            file = Apply(file, new("", "Create", Definition: new ParameterDefinition
            {
                Name = $"P{n:000}", Type = "String", PromptText = $"Prompt {n}", Values = [.. Enumerable.Range(1, 5).Select(v => new ParameterListValue($"Value {v}", $"Row {v}"))]
            }));
            if (n == 29) quarter = file;
        }
        static double Open(byte[] bytes, int count)
        {
            double best = double.MaxValue;
            for (int i = 0; i < 5; i++)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.Equal(count, ReportDocument.Open(bytes).Layout.ParameterDefinitions!.Count(p => p.CanEdit));
                best = Math.Min(best, watch.Elapsed.TotalMilliseconds);
            }
            return best;
        }
        double small = Open(quarter, 30), large = Open(file, 120);
        // Four times the parameters: about 3 times the time with one parse per slot, about 15 times with a parse per parameter.
        Assert.True(large < 7 * small, $"Opening 120 parameters took {large:F1} ms, 30 took {small:F1} ms.");
    }

    // A damaged PromptManager directory entry (R-004 review RS-2: evidence/review-138-ee95b91/verify-RS2/rs2-summary.tsv) must not stop
    // the open, as on main: the parameters become read-only. SP40 loads the size-4095 and +64 variants; main opens all four.
    [Theory]
    [InlineData("badstart")]
    [InlineData("size4095")]
    [InlineData("plus64")]
    [InlineData("huge")]
    public void DamagedPromptManagerEntryDoesNotStopOpen(string damage)
    {
        byte[] file = Load("usage_base");
        byte[] name = Encoding.Unicode.GetBytes("PromptManager");
        int damaged = 0;
        for (int at = 0; at + 128 <= file.Length; at += 128)
        {
            if (!file.AsSpan(at, name.Length).SequenceEqual(name) || BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(at + 64)) != name.Length + 2)
                continue;
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(at + 0x78));
            switch (damage)
            {
                case "badstart": BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(at + 0x74), 0xFFFFFFFE); break;
                case "size4095": BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(at + 0x78), 4095); break;
                case "plus64": BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(at + 0x78), size + 64); break;
                default: BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(at + 0x78), 0x7FFFFFFF); break;
            }
            damaged++;
        }
        Assert.True(damaged > 0);
        var layout = ReportDocument.Open(file).Layout;
        Assert.Equal(ReportDocument.Open(Load("usage_base")).Layout.Sections.Count, layout.Sections.Count);
        Assert.False(layout.CanCreateParameter);
    }

    // SP40 cannot load a report whose prompt text, edit mask or default value holds another control character
    // (evidence/review-138-ee95b91/native-format/p4/readback_result.json), and XML 1.0 cannot hold one. RptStudio refuses them.
    [Fact]
    public void ControlCharactersThatSapCannotLoadAreRefused()
    {
        var doc = ReportDocument.Open(Load("none"));
        void Refused(ParameterDefinition d, string what) =>
            Assert.Contains($"from the {what}.", Assert.Throws<ArgumentException>(() => doc.SetParameter(new("", "Create", Definition: d))).Message);
        Refused(new() { Name = "A", Type = "String", PromptText = "Pick\vone" }, "prompt text");
        Refused(new() { Name = "A", Type = "String", EditMask = "AA\u0001" }, "edit mask");
        Refused(new() { Name = "A", Type = "String", DefaultValue = "x\fy" }, "default value");
        Refused(new() { Name = "A", Type = "String", Values = [new("a", "d\u001Fe")] }, "description");
        Refused(new() { Name = "A", Type = "String", Values = [new("a￿")] }, "list value");
        byte[] created = Apply(Load("none"), new("", "Create", Definition: new ParameterDefinition { Name = "PEdit", Type = "String", PromptText = "Fine" }));
        var definition = Only(created).Definition;
        Assert.Contains("from the prompt text.", Assert.Throws<ArgumentException>(() =>
            ReportDocument.Open(created).SetParameter(new("", "Edit", "PEdit", definition with { PromptText = "Bad\vtext" }))).Message);
    }

    [Fact]
    public void DeleteOfUnusedParameterMatchesSap()
    {
        byte[] deleted = Apply(Load("usage_base"), new("", "Delete", "PDate"));
        byte[] sap = Load("usage_del_unused");
        Assert.Equal(Parameters(sap), Parameters(deleted));
        Assert.Equal(Census(sap), Census(deleted));
        Assert.Equal(Slots(sap), Slots(deleted));
        // The formula records equal SP40's. No parameter after PDate has a stored reference in usage_base, so this test does
        // not cover how Delete renumbers later parameters (R-004 B6, backlog).
        Assert.Equal(Records(sap).Where(r => r.Tag == 119).Select(r => r.Data), Records(deleted).Where(r => r.Tag == 119).Select(r => r.Data));
    }

    [Fact]
    public void DeleteOfPlacedParameterRemovesItsFieldLikeSap()
    {
        byte[] base_ = Load("usage_base");
        var placed = ReportDocument.Open(base_).Layout.ParameterDefinitions!.Single(p => p.Definition.Name == "PBool");
        Assert.True(placed.CanDelete);
        Assert.Equal(1, placed.PlacedCount);
        byte[] deleted = Apply(base_, new("", "Delete", "PBool"));
        byte[] sap = Load("usage_del_placed");
        Assert.Equal(Parameters(sap), Parameters(deleted));
        Assert.Equal(Census(sap), Census(deleted));
        Assert.Equal(Slots(sap), Slots(deleted));
        Assert.DoesNotContain(ReportDocument.Open(deleted).Layout.Sections.SelectMany(s => s.Objects), o => o.Binding == "?PBool");
    }

    [Theory]
    [InlineData("PString", "Formula @UsesString")]
    [InlineData("PNumber", "Record selection formula")]
    [InlineData("PCurrency", "Group selection formula")]
    [InlineData("PTime", "Formula @UsesTime")]
    public void DeleteOfUsedParameterIsRefused(string name, string use)
    {
        var doc = ReportDocument.Open(Load("usage_base"));
        var parameter = doc.Layout.ParameterDefinitions!.Single(p => p.Definition.Name == name);
        Assert.False(parameter.CanDelete);
        Assert.Contains(use, parameter.Uses);
        var error = Assert.Throws<ArgumentException>(() => doc.SetParameter(new("", "Delete", name)));
        Assert.StartsWith("Field is in use.", error.Message);
        Assert.Contains(use, error.Message);
    }

    [Fact]
    public void DeletingTheLastParameterRemovesThePromptManagerLikeSap()
    {
        byte[] deleted = Apply(Load("s_base"), new("", "Delete", "P"));
        Assert.False(HasPromptManager(deleted));
        Assert.Equal(new string?[4], Slots(deleted));
        Assert.Empty(Parameters(deleted));
        Assert.Equal(0, Census(deleted));
        Assert.Equal(Records(Load("none")).Single(r => r.Tag == 365).Data, Records(deleted).Single(r => r.Tag == 365).Data);
    }

    [Fact]
    public void RenameRewritesFormulasSelectionAndPlacements()
    {
        byte[] file = Load("usage_base");
        foreach (var (name, newName) in new[] { ("PString", "Customer name"), ("PNumber", "Minimum"), ("PBool", "Show everything") })
        {
            file = Apply(file, new("", "Rename", name, NewName: newName));
            var doc = ReportDocument.Open(file);
            Assert.Contains(doc.Layout.ParameterDefinitions!, p => p.Definition.Name == newName && p.CanEdit);
            Assert.Empty(NativeFieldPool.FindStrings(Payload(file), "?" + name));
            Assert.DoesNotContain(Slots(file), s => s?.Contains(">" + name + "<") == true);
        }
        var layout = ReportDocument.Open(file).Layout;
        Assert.Equal("{?Customer name} & \"!\"", layout.Formulas["UsesString"].Text);
        Assert.Contains(layout.Sections.SelectMany(s => s.Objects), o => o.Binding == "?Show everything");
        Assert.Equal(8, layout.ParameterDefinitions!.Count);
    }

    [Theory]
    [InlineData("", "There is no field name defined for parameter field.")]
    [InlineData("pstring", "The parameter field already exists.")]
    [InlineData("P{x}", "A parameter name cannot contain { or }.")]
    public void RenameAndCreateUseSapNameRules(string name, string message)
    {
        var doc = ReportDocument.Open(Load("usage_base"));
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.SetParameter(new("", "Rename", "PDate", NewName: name))).Message);
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => doc.SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = name, Type = "String" }))).Message);
    }

    [Fact]
    public void DialogRulesFollowSap()
    {
        var doc = ReportDocument.Open(Load("none"));
        void Refused(ParameterDefinition d, string text) =>
            Assert.Contains(text, Assert.Throws<ArgumentException>(() => doc.SetParameter(new("", "Create", Definition: d))).Message);
        Refused(new() { Name = "A", Type = "String", ValueKind = "DiscreteAndRange" }, "Allow multiple values");
        Refused(new() { Name = "A", Type = "String", EditMask = "000", MinLength = 1, MaxLength = 3 }, "edit mask");
        Refused(new() { Name = "A", Type = "Number", MinValue = "5", MaxValue = "1" }, "minimum value");
        Refused(new() { Name = "A", Type = "Date", Values = [new("2024-02-30")] }, "date");
        Refused(new() { Name = "A", Type = "Number", AllowCustomValues = false }, "list of values");
        Refused(new() { Name = "A", Type = "String", Values = [new("x"), new("x")] }, "twice");
        Refused(new() { Name = "A", Type = "Boolean", ValueKind = "Range" }, "discrete");
    }

    public static TheoryData<ParameterDefinition> Definitions => new()
    {
        new() { Name = "Text", Type = "String", PromptText = "Code & name <x>", Values = [new("AB", "Alpha Beta"), new("CD")], DefaultValue = "CD", MinLength = 1, MaxLength = 5 },
        new() { Name = "Masked", Type = "String", EditMask = ">LL", Optional = true, DescriptionOnly = true, ShowOnPanel = "Editable" },
        new() { Name = "Amount", Type = "Number", Values = [new("1.15"), new("-2", "Minus two")], DefaultValue = "1.15", MinValue = "-10", MaxValue = "10.5" },
        new() { Name = "Money", Type = "Currency", AllowMultipleValues = true, ValueKind = "DiscreteAndRange", ShowOnPanel = "ReadOnly" },
        new() { Name = "Flag", Type = "Boolean", Values = [new("false", "No")], DefaultValue = "false", AllowCustomValues = false },
        new() { Name = "Day", Type = "Date", ValueKind = "Range", MinValue = "2000-02-29", MaxValue = "2099-12-31" },
        new() { Name = "Clock", Type = "Time", Values = [new("00:00:00", "Midnight")], DefaultValue = "00:00:00", MinValue = "00:00:00", MaxValue = "23:59:59" },
        new() { Name = "Moment", Type = "DateTime", AllowMultipleValues = true, Values = [new("2024-02-29T23:59:59")], DefaultValue = "2024-02-29T23:59:59" }
    };

    [Theory]
    [MemberData(nameof(Definitions))]
    public void CreatedDefinitionsReadBackAndEditInPlace(ParameterDefinition definition)
    {
        byte[] before = Load("t_two");
        byte[] created = Apply(before, new("", "Create", Definition: definition));
        var shown = ReportDocument.Open(created).Layout.ParameterDefinitions!;
        Assert.Equal(3, shown.Count);
        Assert.Equal(definition, shown[2].Definition, DefinitionComparer.Instance);
        Assert.Equal(3, Census(created));
        // The other parameters keep their records and PromptManager text.
        Assert.Equal(Parameters(before), Parameters(created).Take(2));
        Assert.Equal(created, ReportDocument.Open(created).SetParameter(new("", "Edit", definition.Name, shown[2].Definition)));
        // Every parameter number differs; the new one follows the highest.
        var ids = Parameters(created).Select(d => BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(8 + BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(4))))).ToArray();
        Assert.Equal(ids.Max(), ids[2]);
        Assert.Equal(3, ids.Distinct().Count());
        var edited = Apply(created, new("", "Edit", definition.Name, definition with { PromptText = "Changed", Optional = !definition.Optional }));
        var again = ReportDocument.Open(edited).Layout.ParameterDefinitions![2].Definition;
        Assert.Equal(definition with { PromptText = "Changed", Optional = !definition.Optional }, again, DefinitionComparer.Instance);
        Assert.Equal(Parameters(created).Take(2), Parameters(edited).Take(2));
    }

    [Fact]
    public void EditKeepsUnknownDefaultsAndNullable()
    {
        byte[] file = Load("t_multi_initial");
        var parameter = Only(file).Definition;
        Assert.Null(parameter.DefaultValue);
        byte[] edited = Apply(file, new("", "Edit", parameter.Name, parameter with { PromptText = "Pick several" }));
        Assert.Contains("<Value>A</Value></Value><Value xsi:type=\"DiscreteValue\" id=\"5\"><IsNull>false</IsNull><Description/><Value>C</Value>", Slots(edited)[0]);
        Assert.Equal(Slots(file)[0], Slots(edited)[0]);
        byte[] nullable = Load("s_nullable");
        var p = Only(nullable).Definition;
        byte[] changed = Apply(nullable, new("", "Edit", p.Name, p with { PromptText = "Other" }));
        Assert.Contains("<Nullable>true</Nullable>", Slots(changed)[3]);
        Assert.True(NativeParameterRecord.Read(Records(changed).Single(r => r.Tag == 122))!.Nullable);
    }

    [Fact]
    public void SubreportParametersAreAuthoredInTheirOwnScope()
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedCountedChild.rpt"));
        const string storage = "Subdocument 1";
        var doc = ReportDocument.Open(file);
        var child = Assert.Single(doc.Layout.Subreports);
        var link = Assert.Single(child.Layout.ParameterDefinitions!);
        Assert.False(link.CanEdit || link.CanRename || link.CanDelete);
        Assert.Equal("This parameter receives its value from a subreport link.", link.ReadOnlyReason);
        Assert.Throws<ArgumentException>(() => doc.SetParameter(new(child.Id, "Delete", link.Definition.Name)));
        var definition = new ParameterDefinition
        {
            Name = "Child filter", Type = "Number", Values = [new("1"), new("2", "Two")], DefaultValue = "2", AllowMultipleValues = true
        };
        byte[] created = doc.SetParameter(new(child.Id, "Create", Definition: definition));
        var reopened = ReportDocument.Open(created);
        var shown = reopened.Layout.Subreports.Single(s => s.Id == child.Id).Layout.ParameterDefinitions!;
        Assert.Equal(2, shown.Count);
        Assert.Equal(definition, shown[1].Definition, DefinitionComparer.Instance);
        Assert.Equal(Payload(file), Payload(created));
        Assert.Equal(2, Census(created, storage));
        // Parameter numbers are unique across the main report and every subreport.
        var ids = new[] { "", storage }.SelectMany(s => Parameters(created, s))
            .Select(d => BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(8 + BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(4))))).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        byte[] renamed = reopened.SetParameter(new(child.Id, "Rename", "Child filter", NewName: "Child pick"));
        Assert.Equal("Child pick", ReportDocument.Open(renamed).Layout.Subreports.Single().Layout.ParameterDefinitions![1].Definition.Name);
        byte[] deleted = ReportDocument.Open(renamed).SetParameter(new(child.Id, "Delete", "Child pick"));
        Assert.Equal(Parameters(file, storage), Parameters(deleted, storage));
        Assert.Equal(Slots(file, storage).Select(Normalize), Slots(deleted, storage).Select(Normalize));
        Assert.Equal(1, Census(deleted, storage));
    }

    // Preview prompts read the authored record the same way as an SP40 record.
    [Fact]
    public void PreviewPromptsForAuthoredParameters()
    {
        byte[] file = Load("none");
        foreach (var d in new ParameterDefinition[]
        {
            new() { Name = "Many", Type = "String", AllowMultipleValues = true, Values = [new("A"), new("B")] },
            new() { Name = "Window", Type = "Date", ValueKind = "Range", Optional = true },
            new() { Name = "Mixed", Type = "Currency", AllowMultipleValues = true, ValueKind = "DiscreteAndRange" },
            new() { Name = "Moment", Type = "DateTime", DefaultValue = "2024-02-29T23:59:59" }
        })
            file = Apply(file, new("", "Create", Definition: d));
        var prompts = ReportDocument.Open(file).Layout.Inputs!.Prompts;
        Assert.Equal((11, true, true, false, false), Shape(prompts["Many"]));
        Assert.Equal((9, false, false, true, true), Shape(prompts["Window"]));
        Assert.Equal((7, true, true, true, false), Shape(prompts["Mixed"]));
        Assert.Equal((15, false, true, false, false), Shape(prompts["Moment"]));
        Assert.Equal(["Many", "Window", "Mixed", "Moment"], ReportDocument.Open(file).Layout.Parameters.Select(p => p.Name));

        static (byte, bool, bool, bool, bool) Shape(NativeParameterPrompt p) => (p.NativeType, p.Multiple, p.Discrete, p.Range, p.Optional);
    }

    private sealed class DefinitionComparer : IEqualityComparer<ParameterDefinition>
    {
        internal static readonly DefinitionComparer Instance = new();
        public bool Equals(ParameterDefinition? x, ParameterDefinition? y) => x != null && y != null && x.SameAs(y);
        public int GetHashCode(ParameterDefinition obj) => obj.Name.GetHashCode();
    }
}
