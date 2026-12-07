using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

// The Visual Studio designer writes and reads the engine's JSON with DataContractJsonSerializer.
// Its parameter commands must pass the engine's strict edit-v1 options (no null text, no extra
// members), and the PascalCase layout of "inspect" must fill its parameter list.
public sealed class ParameterContractTests
{
    private static string Write<T>(T value)
    {
        using var stream = new MemoryStream();
        new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static T Read<T>(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream)!;
    }

    private static byte[] Apply(byte[] file, TemplateParameterChange change)
    {
        var doc = ReportDocument.Open(file);
        string json = "{\"Revision\":" + JsonSerializer.Serialize(doc.Layout.Revision) + ",\"SetParameter\":" + Write(change) + "}";
        return JsonSerializer.Deserialize<NativeEdit>(json, NativeEdit.JsonOptions(true))!.Apply(doc);
    }

    private static TemplateParameterInfo[] Shown(byte[] file) =>
        Read<TemplateParameterInfo[]>(JsonSerializer.Serialize(ReportDocument.Open(file).Layout.ParameterDefinitions, JsonSerializerOptions.Default));

    [Fact]
    public void Visual_Studio_parameter_commands_pass_the_engine_contract_and_read_back()
    {
        var definition = new TemplateParameterDefinition
        {
            Name = "Region", PromptText = "Choose a region", AllowCustomValues = false, AllowMultipleValues = true,
            Values = [new() { Value = "N", Description = "North" }, new() { Value = "S" }],
            DefaultValue = "N", MinLength = 1, MaxLength = 5, ShowOnPanel = "Editable"
        };
        var created = Apply(ParameterAuthoringTests.Load("none"), new() { Action = "Create", Definition = definition });
        var region = Assert.Single(Shown(created));
        Assert.True(region.CanEdit && region.CanRename && region.CanDelete);
        Assert.Equal(0, region.PlacedCount);
        Assert.Empty(region.Uses!);
        Assert.True(region.Definition.SameAs(definition));
        Assert.Null(region.Definition.Values[1].Description);

        // The definition the designer read back is an unchanged edit: the engine returns the same file.
        Assert.Equal(created, Apply(created, new() { Action = "Edit", Name = "Region", Definition = region.Definition }));

        var number = new TemplateParameterDefinition { Name = "Amount", Type = "Number", ValueKind = "Range", MinValue = "0", MaxValue = "1e3", Optional = true };
        var two = Apply(created, new() { Action = "Create", Definition = number });
        var amount = Shown(two)[1].Definition;
        Assert.Equal(("Range", "0", "1000", true), (amount.ValueKind, amount.MinValue, amount.MaxValue, amount.Optional));

        var renamed = Apply(two, new() { Action = "Rename", Name = "Region", NewName = "Sales region" });
        Assert.Equal(["Sales region", "Amount"], Shown(renamed).Select(p => p.Definition.Name));
        var deleted = Apply(renamed, new() { Action = "Delete", Name = "Amount" });
        Assert.Equal("Sales region", Assert.Single(Shown(deleted)).Definition.Name);

        // The engine's message reaches the dialog that sent the change.
        var duplicate = Assert.Throws<ArgumentException>(() => Apply(deleted, new() { Action = "Create", Definition = new() { Name = "sales REGION" } }));
        Assert.Equal("The parameter field already exists.", duplicate.Message);
    }
}
