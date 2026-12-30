using System;
using System.Collections.Generic;
using System.Linq;
using DbMigrator.Core.Models;

namespace DbMigrator.Desktop.ViewModels.Steps;

public class Step2OverviewViewModel : ViewModelBase
{
    public string ConnectionSummaryText { get; }
    public int TotalTablesCount { get; }
    public long TotalRowsEstimate { get; }
    public int ViewsCount { get; }
    public int ProceduresCount { get; }
    public int TriggersCount { get; }
    public int FunctionsCount { get; }
    public List<TableMetadata> Tables { get; }

    public Step2OverviewViewModel(MainViewModel main)
    {
        var session = main.Session;
        var schema = session.LoadedSchema ?? new DatabaseSchema();

        Tables = schema.Tables;
        TotalTablesCount = Tables.Count;
        TotalRowsEstimate = Tables.Sum(t => t.EstimatedRowCount);

        ViewsCount = schema.ProgrammableObjects.Count(o => o.ObjectType.Contains("VIEW", StringComparison.OrdinalIgnoreCase));
        ProceduresCount = schema.ProgrammableObjects.Count(o =>
            (o.ObjectType.Contains("PROCEDURE", StringComparison.OrdinalIgnoreCase) ||
             o.ObjectType.Contains("FUNCTION", StringComparison.OrdinalIgnoreCase)) &&
            !o.Definition.Contains("RETURNS trigger", StringComparison.OrdinalIgnoreCase));
        TriggersCount = schema.ProgrammableObjects.Count(o => o.ObjectType.Contains("TRIGGER", StringComparison.OrdinalIgnoreCase));
        FunctionsCount = schema.ProgrammableObjects.Count(o => o.ObjectType.Contains("FUNCTION", StringComparison.OrdinalIgnoreCase));

        var src = session.SourceConnection;
        var dst = session.TargetConnection;
        var srcLabel = src.UseRawConnectionString ? "Custom Connection String" : $"{src.Host} / {src.Database}";
        var dstLabel = dst.UseRawConnectionString ? "Custom Connection String" : $"{dst.Host}:{dst.Port} / {dst.Database}";

        ConnectionSummaryText = $"Источник: {src.EngineType} ({srcLabel})   ➔   Приемник: {dst.EngineType} ({dstLabel})";
    }
}
