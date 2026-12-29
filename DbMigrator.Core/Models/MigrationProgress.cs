namespace DbMigrator.Core.Models;

public class MigrationProgress
{
    public string CurrentPhase { get; set; } = string.Empty;
    public string CurrentTable { get; set; } = string.Empty;
    public int CompletedTables { get; set; }
    public int TotalTables { get; set; }
    public long CurrentTableRowsCopied { get; set; }
    public long CurrentTableEstimatedRows { get; set; }
    public string Message { get; set; } = string.Empty;
}
