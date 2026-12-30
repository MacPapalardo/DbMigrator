using System.Text.Json.Serialization;
using DbMigrator.Core.Models;

namespace DbMigrator.Cli;

public class CliMigrationConfig
{
    public ConnectionSettings Source { get; set; } = new()
    {
        EngineType = DatabaseEngineType.MsSql,
        Host = "localhost",
        Port = 1433,
        Database = "SourceDb",
        Username = "sa",
        Password = "YourStrongPassword!",
        UseWindowsAuth = false
    };

    public ConnectionSettings Target { get; set; } = new()
    {
        EngineType = DatabaseEngineType.PostgreSql,
        Host = "localhost",
        Port = 5432,
        Database = "target_db",
        Username = "postgres",
        Password = "YourPostgresPassword!"
    };

    public MigrationOptions Options { get; set; } = new()
    {
        SchemaOnly = false,
        ConvertIdentifiersToSnakeCase = true,
        DropTablesIfExists = true,
        MaxParallelTables = 4
    };

    /// <summary>
    /// Если список пуст — переносятся все таблицы. Иначе — только указанные (например: ["dbo.Orders", "Users"]).
    /// </summary>
    public List<string> IncludeTables { get; set; } = new();

    /// <summary>
    /// Таблицы, которые нужно пропустить при миграции.
    /// </summary>
    public List<string> ExcludeTables { get; set; } = new();

    /// <summary>
    /// Переносить ли автоматически поддерживаемые Views, функции, процедуры и триггеры.
    /// </summary>
    public bool MigrateProgrammables { get; set; } = true;

    /// <summary>
    /// Папка для сохранения отчета manual_review_objects.sql (по умолчанию — текущая директория).
    /// </summary>
    public string OutputReportDirectory { get; set; } = "./MigrationReports";
}
