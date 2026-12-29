namespace DbMigrator.Core.Models;

public class MigrationOptions
{
    /// <summary>
    /// Переводить имена схем, таблиц и колонок в нижний регистр (snake_case)
    /// </summary>
    public bool ConvertIdentifiersToSnakeCase { get; set; } = true;

    /// <summary>
    /// Целевая схема в PostgreSQL (если null — сохраняется исходная, но dbo заменяется на public)
    /// </summary>
    public string? TargetSchemaOverride { get; set; } = "public";

    /// <summary>
    /// Добавлять DROP TABLE IF EXISTS перед созданием таблицы
    /// </summary>
    public bool DropTablesIfExists { get; set; } = false;

    /// <summary>
    /// Количество одновременно переносимых таблиц (1 - последовательно, 2-4 - параллельно)
    /// </summary>
    public int MaxParallelTables { get; set; } = 2;

    /// <summary>
    /// Переносить только схему
    /// </summary>
    public bool SchemaOnly { get; set; } = false;
}
