using DbMigrator.Core.Models;
using DbMigrator.Core.Services.Postgres;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace DbMigrator.Core.Services;

public record MigrationResult(
    int TablesMigrated,
    int AutoObjectsDeployed,
    List<ConvertedProgrammableObject> ManualReviewObjects,
    List<string> Logs);

public class MigrationEngine
{
    public async Task<MigrationResult> MigrateAsync(
        DatabaseEngineType sourceEngine,
        string sourceConnectionString,
        DatabaseEngineType targetEngine,
        string targetConnectionString,
        IReadOnlyList<TableMetadata> tablesToMigrate,
        IReadOnlyList<ConvertedProgrammableObject> selectedAutoObjects,
        IReadOnlyList<ConvertedProgrammableObject> skippedManualObjects,
        MigrationOptions options,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var pipeline = MigrationProviderFactory.CreatePipeline(sourceEngine, targetEngine);
        var logs = new List<string>();
        var manualObjects = new List<ConvertedProgrammableObject>(skippedManualObjects);
        int totalTables = tablesToMigrate.Count;
        int completedTables = 0;

        // 1. ФАЗА 1: Создание схем, таблиц и PK
        progress?.Report(new MigrationProgress
        {
            CurrentPhase = "Фаза 1: Структура",
            TotalTables = totalTables,
            Message = $"Создаем схемы, таблицы и первичные ключи в {targetEngine}..."
        });

        var preDataSql = pipeline.TargetDdlGenerator.GeneratePreDataScript(tablesToMigrate, options);
        if (!string.IsNullOrWhiteSpace(preDataSql))
        {
            await ExecuteTargetScriptAsync(targetEngine, targetConnectionString, preDataSql, ct);
            logs.Add($"Создано таблиц: {totalTables}");
        }

        // 2. ФАЗА 2: Перенос данных
        if (!options.SchemaOnly && totalTables > 0)
        {
            using var semaphore = new SemaphoreSlim(Math.Max(1, options.MaxParallelTables));
            var transferTasks = tablesToMigrate.Select(async table =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    long rows = await pipeline.BulkTransfer.TransferTableAsync(
                        sourceEngine,
                        sourceConnectionString,
                        targetConnectionString,
                        table,
                        options,
                        rowsCopied =>
                        {
                            progress?.Report(new MigrationProgress
                            {
                                CurrentPhase = "Фаза 2: Данные",
                                CurrentTable = table.FullName,
                                CompletedTables = Volatile.Read(ref completedTables),
                                TotalTables = totalTables,
                                CurrentTableRowsCopied = rowsCopied,
                                CurrentTableEstimatedRows = table.EstimatedRowCount,
                                Message = $"[{table.FullName}] Скопировано строк: {rowsCopied:N0}..."
                            });
                        },
                        ct);

                    int done = Interlocked.Increment(ref completedTables);
                    lock (logs) logs.Add($"Таблица {table.FullName}: перенесено {rows:N0} строк.");

                    progress?.Report(new MigrationProgress
                    {
                        CurrentPhase = "Фаза 2: Данные",
                        CurrentTable = table.FullName,
                        CompletedTables = done,
                        TotalTables = totalTables,
                        Message = $"Завершена таблица {table.FullName} ({done}/{totalTables})"
                    });
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(transferTasks);
        }
        else if (options.SchemaOnly)
        {
            logs.Add("Перенос данных пропущен (выбран режим «Только структура»).");
        }

        // 3. ФАЗА 3: Индексы, внешние ключи и синхронизация IDENTITY
        progress?.Report(new MigrationProgress
        {
            CurrentPhase = "Фаза 3: Индексы и FK",
            CompletedTables = totalTables,
            TotalTables = totalTables,
            Message = "Создаем вторичные индексы и внешние ключи..."
        });

        var postDataSql = pipeline.TargetDdlGenerator.GeneratePostDataScript(tablesToMigrate, options);
        if (!string.IsNullOrWhiteSpace(postDataSql))
        {
            await ExecuteTargetScriptAsync(targetEngine, targetConnectionString, postDataSql, ct);
            logs.Add("Вторичные индексы и внешние ключи успешно созданы.");
        }

        if (!options.SchemaOnly)
        {
            await pipeline.BulkTransfer.SyncIdentityAsync(targetConnectionString, tablesToMigrate, options, ct);
            logs.Add("Счетчики автоинкремента (IDENTITY / SEQUENCE) синхронизированы.");
        }

        // 4. ФАЗА 4: Автоматический перенос выбранных Views, процедур и функций
        int deployedCount = 0;
        if (selectedAutoObjects.Count > 0)
        {
            progress?.Report(new MigrationProgress
            {
                CurrentPhase = "Фаза 4: Views и код",
                CompletedTables = totalTables,
                TotalTables = totalTables,
                Message = $"Создаем программные объекты ({selectedAutoObjects.Count})..."
            });

            var ordered = selectedAutoObjects
                .OrderBy(o => o.ObjectType == "FUNCTION" ? 0 : (o.ObjectType == "VIEW" ? 1 : 2))
                .ToList();

            foreach (var obj in ordered)
            {
                try
                {
                    await ExecuteTargetScriptAsync(targetEngine, targetConnectionString, obj.PostgresSql, ct);
                    deployedCount++;
                    logs.Add($"[{obj.ObjectType}] {obj.OriginalName}: успешно создан в {targetEngine}.");
                }
                catch (Exception ex)
                {
                    logs.Add($"[{obj.ObjectType}] {obj.OriginalName}: ошибка выполнения -> {ex.Message}");
                    manualObjects.Add(obj with
                    {
                        IsSupportedForAutoDeploy = false,
                        WarningMessage = $"Ошибка выполнения в {targetEngine}: {ex.Message}"
                    });
                }
            }
        }

        progress?.Report(new MigrationProgress
        {
            CurrentPhase = "Готово",
            CompletedTables = totalTables,
            TotalTables = totalTables,
            Message = "Миграция завершена!"
        });

        return new MigrationResult(totalTables, deployedCount, manualObjects, logs);
    }

    private static async Task ExecuteTargetScriptAsync(DatabaseEngineType targetEngine, string connStr, string sql, CancellationToken ct)
    {
        if (targetEngine == DatabaseEngineType.PostgreSql)
        {
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 0 };
            await cmd.ExecuteNonQueryAsync(ct);
        }
        else if (targetEngine == DatabaseEngineType.MsSql)
        {
            await using var conn = new SqlConnection(connStr);
            await conn.OpenAsync(ct);

            // Разбиваем скрипт по разделителю пакетов GO, если он встречается
            var batches = System.Text.RegularExpressions.Regex.Split(sql, @"(?m)^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            foreach (var batch in batches)
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                await using var cmd = new SqlCommand(batch, conn) { CommandTimeout = 0 };
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
        else if (targetEngine == DatabaseEngineType.MySql)
        {
            await using var conn = new MySqlConnector.MySqlConnection(connStr);
            await conn.OpenAsync(ct);
            await using var cmd = new MySqlConnector.MySqlCommand(sql, conn) { CommandTimeout = 0 };
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
