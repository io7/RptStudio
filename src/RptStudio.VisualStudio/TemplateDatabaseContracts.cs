using System.Runtime.Serialization;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class SqliteSchema
{
    [DataMember] public DatabaseTable[] Tables { get; set; } = [];
    [DataMember] public int Skipped { get; set; }
}

[DataContract]
internal sealed class DatabaseTable
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public DatabaseColumn[] Columns { get; set; } = [];
    [DataMember] public int Skipped { get; set; }
    [DataMember] public int Id { get; set; }
    [DataMember] public string? Schema { get; set; }
    [DataMember] public bool IsView { get; set; }
    public string Label => Schema == null ? Name : Schema + "." + Name + (IsView ? "  ·  View" : "  ·  Table");
}

[DataContract]
internal sealed class DatabaseColumn
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Type { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? SqlType { get; set; }
    public string Label => Name + "  ·  " + (SqlType == null ? Type : SqlType + " → " + Type);
}

[DataContract]
internal sealed class SqliteCreation
{
    [DataMember] public string Database { get; set; } = "";
    [DataMember] public string Table { get; set; } = "";
    [DataMember] public DatabaseColumn[] Columns { get; set; } = [];
    [DataMember] public string Target { get; set; } = "";
}

[DataContract]
internal sealed class SqlServerDatabase
{
    [DataMember] public string Server { get; set; } = "";
    [DataMember] public string Database { get; set; } = "";
}

[DataContract]
internal sealed class SqlServerSelection
{
    [DataMember] public SqlServerDatabase Connection { get; set; } = new();
    [DataMember] public DatabaseTable Table { get; set; } = new();
    [DataMember] public string? OrderBy { get; set; }
}

[DataContract]
internal sealed class SqlServerCreation
{
    [DataMember] public SqlServerSelection Selection { get; set; } = new();
    [DataMember] public string Target { get; set; } = "";
}
