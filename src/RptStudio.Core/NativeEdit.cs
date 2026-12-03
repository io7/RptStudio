using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Majorsilence.Crystal.Model;

namespace RptStudio.Core;

/// <summary>A mutation from the layout of one exact native report revision.</summary>
public sealed record NativeEdit(string Revision, DesignChanges? Changes = null, NewControl? Insert = null, NewGroup? InsertGroup = null)
{
    public const int Version = 1;
    private static readonly JsonSerializerOptions Current = WriteOptions(true);
    private static readonly JsonSerializerOptions Legacy = WriteOptions(false);

    // WPF uses PascalCase and VS Code uses camelCase for the same write contract.
    public static JsonSerializerOptions JsonOptions(bool versioned) => versioned ? Current : Legacy;

    private static JsonSerializerOptions WriteOptions(bool versioned)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        if (versioned) resolver.Modifiers.Add(type =>
        {
            // The inspection model also exposes positions in inches. Native writes take twips.
            if (type.Type != typeof(ObjectBounds)) return;
            for (int i = type.Properties.Count - 1; i >= 0; i--)
                if (type.Properties[i].Set == null) type.Properties.RemoveAt(i);
        });
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = resolver,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            RespectRequiredConstructorParameters = versioned,
            RespectNullableAnnotations = versioned
        };
        options.MakeReadOnly();
        return options;
    }

    public byte[] Apply(ReportDocument document)
    {
        if (!string.Equals(Revision, document.Layout.Revision, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The edit belongs to a different report revision. Reopen the report and select the control again.");
        if (Insert != null && InsertGroup != null)
            throw new ArgumentException("Choose one insertion per edit.");
        if (Changes == null && Insert == null && InsertGroup == null) throw new InvalidDataException("Missing report edits.");
        // Apply pending edits against their original IDs before inserting new sections or controls.
        byte[]? edited = Changes == null ? null : document.SaveDesign(Changes);
        if (Insert == null && InsertGroup == null) return edited!;
        var current = edited == null ? document : ReportDocument.Open(edited);
        return Insert != null ? current.InsertControl(Insert) : current.InsertGroup(InsertGroup!);
    }
}
