namespace DbMigrator.Core.Models;

public class DatabaseSchema
{
    public List<TableMetadata> Tables { get; set; } = new();
    public List<ProgrammableObject> ProgrammableObjects { get; set; } = new();
}

public class TableMetadata
{
    public bool IsSelected { get; set; } = true;
    public string SchemaName { get; set; } = "dbo";
    public string TableName { get; set; } = string.Empty;
    public long EstimatedRowCount { get; set; }
    public List<ColumnMetadata> Columns { get; set; } = new();
    public List<IndexMetadata> Indexes { get; set; } = new();
    public List<ForeignKeyMetadata> ForeignKeys { get; set; } = new();

    public string FullName => $"{SchemaName}.{TableName}";
}

public class ColumnMetadata
{
    public string Name { get; set; } = string.Empty;
    public int OrdinalPosition { get; set; }
    public string SqlDataType { get; set; } = string.Empty;
    public int MaxLength { get; set; }
    public byte Precision { get; set; }
    public byte Scale { get; set; }
    public bool IsNullable { get; set; }
    public bool IsIdentity { get; set; }
    public long IdentitySeed { get; set; }
    public long IdentityIncrement { get; set; }
    public string? DefaultDefinition { get; set; }
    public bool IsPrimaryKey { get; set; }
    public bool IsComputed { get; set; }
    public string? ComputedDefinition { get; set; }
}

public class IndexMetadata
{
    public string IndexName { get; set; } = string.Empty;
    public bool IsUnique { get; set; }
    public bool IsPrimaryKey { get; set; }
    public List<string> Columns { get; set; } = new();
}

public class ForeignKeyMetadata
{
    public string ConstraintName { get; set; } = string.Empty;
    public string ColumnName { get; set; } = string.Empty;
    public string ReferencedSchema { get; set; } = string.Empty;
    public string ReferencedTable { get; set; } = string.Empty;
    public string ReferencedColumn { get; set; } = string.Empty;
    public string DeleteAction { get; set; } = "NO_ACTION";
    public string UpdateAction { get; set; } = "NO_ACTION";
}

public class ProgrammableObject
{
    public string SchemaName { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ObjectType { get; set; } = string.Empty; // VIEW, PROCEDURE, TRIGGER
    public string Definition { get; set; } = string.Empty;
    public List<ColumnMetadata> ResultColumns { get; set; } = new();
}

