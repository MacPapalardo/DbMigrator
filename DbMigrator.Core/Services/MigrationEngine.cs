using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.Postgres;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using MySqlConnector;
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
        IReadOnlyList<TableMetadata> selectedTables,
        IReadOnlyList<ConvertedProgrammableObject> autoDeployObjects,
        IReadOnlyList<ConvertedProgrammableObject> initialManualReviewObjects,
        MigrationOptions options,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var pipeline = MigrationProviderFactory.CreatePipeline(sourceEngine, targetEngine);
        var manualReviewList = new List<ConvertedProgrammableObject>(initialManualReviewObjects);
        var logs = new List<string>();
        int totalTables = selectedTables.Count;
        int completedTables = 0;

        void AddLog(string msg)
        {
            lock (logs)
            {
                logs.Add($"[{DateTime.Now:HH:mm:ss}] {msg}");
            }
        }

        AddLog($"Запуск миграции {sourceEngine} ➔ {targetEngine}. Таблиц: {totalTables}, объектов: {autoDeployObjects.Count}.");

        // =========================================================================
        // ФАЗА 1: Схемы, таблицы, IDENTITY, вычисляемые колонки и PRIMARY KEY
        // =========================================================================
        progress?.Report(new MigrationProgress
        {
            CurrentPhase = "Фаза 1/4: Создание структуры таблиц",
            TotalTables = totalTables,
            CompletedTables = 0,
            Message = $"Генерация и выполнение Pre-Data DDL в {targetEngine}..."
        });

        var preDataSql = pipeline.TargetDdlGenerator.GeneratePreDataScript(selectedTables, options);
        await ExecuteTargetScriptAsync(targetEngine, targetConnectionString, preDataSql, ct);
        AddLog("Фаза 1/4 завершена: схемы, таблицы и Primary Keys успешно созданы.");

        // =========================================================================
        // ФАЗА 2: Потоковая загрузка данных (пропускается при SchemaOnly)
        // =========================================================================
        if (!options.SchemaOnly && totalTables > 0)
        {
            progress?.Report(new MigrationProgress
            {
                CurrentPhase = "Фаза 2/4: Копирование данных",
                TotalTables = totalTables,
                CompletedTables = 0,
                Message = $"Запуск потоковой загрузки ({options.MaxParallelTables} потоков)..."
            });

            using var semaphore = new SemaphoreSlim(Math.Max(1, options.MaxParallelTables));
            var transferTasks = selectedTables.Select(async table =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();

                    progress?.Report(new MigrationProgress
                    {
                        CurrentPhase = "Фаза 2/4: Копирование данных",
                        CurrentTable = table.FullName,
                        CompletedTables = completedTables,
                        TotalTables = totalTables,
                        CurrentTableEstimatedRows = table.EstimatedRowCount,
                        Message = $"Копируется {table.FullName} (~{table.EstimatedRowCount:N0} строк)..."
                    });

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
                                CurrentPhase = "Фаза 2/4: Копирование данных",
                                CurrentTable = table.FullName,
                                CompletedTables = completedTables,
                                TotalTables = totalTables,
                                CurrentTableRowsCopied = rowsCopied,
                                CurrentTableEstimatedRows = table.EstimatedRowCount,
                                Message = $"{table.FullName}: загружено {rowsCopied:N0} строк..."
                            });
                        },
                        ct);

                    int done = Interlocked.Increment(ref completedTables);
                    AddLog($"Таблица {table.FullName}: перенесено {rows:N0} строк.");

                    progress?.Report(new MigrationProgress
                    {
                        CurrentPhase = "Фаза 2/4: Копирование данных",
                        CurrentTable = table.FullName,
                        CompletedTables = done,
                        TotalTables = totalTables,
                        CurrentTableRowsCopied = rows,
                        CurrentTableEstimatedRows = rows,
                        Message = $"Завершена таблица {table.FullName} ({rows:N0} строк)."
                    });
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(transferTasks);
            AddLog("Фаза 2/4 завершена: копирование данных выполнено.");
        }
        else if (options.SchemaOnly)
        {
            AddLog("Фаза 2/4 пропущена (выбран режим «Только структура»).");
            progress?.Report(new MigrationProgress
            {
                CurrentPhase = "Фаза 2/4: Копирование данных",
                TotalTables = totalTables,
                CompletedTables = totalTables,
                Message = "Режим «Только структура»: перенос данных пропущен."
            });
        }
        // =========================================================================
        // ФАЗА 3: Индексы, внешние ключи и выравнивание автоинкрементов
        // =========================================================================
        progress?.Report(new MigrationProgress
        {
            CurrentPhase = "Фаза 3/4: Индексы, FK и последовательности",
            TotalTables = totalTables,
            CompletedTables = totalTables,
            Message = "Построение индексов, связей и синхронизация автоинкрементов..."
        });

        var postDataSql = pipeline.TargetDdlGenerator.GeneratePostDataScript(selectedTables, options);
        await ExecuteTargetScriptAsync(targetEngine, targetConnectionString, postDataSql, ct);
        AddLog("Фаза 3/4: вторичные индексы и внешние ключи построены.");

        if (!options.SchemaOnly && totalTables > 0)
        {
            await pipeline.BulkTransfer.SyncIdentityAsync(targetConnectionString, selectedTables, options, ct);
            AddLog("Фаза 3/4: счётчики автоинкрементов синхронизированы.");
        }

        // =========================================================================
        // ФАЗА 4: AST-валидация и авто-накатка программных объектов
        // =========================================================================
        int deployedCount = 0;
        if (autoDeployObjects.Count > 0)
        {
            progress?.Report(new MigrationProgress
            {
                CurrentPhase = "Фаза 4/4: Представления, функции и процедуры",
                TotalTables = totalTables,
                CompletedTables = totalTables,
                Message = $"AST-валидация и развёртывание объектов ({autoDeployObjects.Count} шт.)..."
            });

            var orderedObjects = autoDeployObjects
                .OrderBy(o => o.ObjectType.StartsWith("FUNCTION", StringComparison.OrdinalIgnoreCase) ? 0
                            : o.ObjectType.Equals("VIEW", StringComparison.OrdinalIgnoreCase) ? 1
                            : 2)
                .ToList();

            foreach (var obj in orderedObjects)
            {
                ct.ThrowIfCancellationRequested();

                var (isAstValid, astError) = ValidateGeneratedCode(targetEngine, obj.PostgresSql);
                if (!isAstValid)
                {
                    AddLog($"[AST-ПРЕДУПРЕЖДЕНИЕ] {obj.OriginalName}: не прошёл предварительную проверку ({astError}).");
                    manualReviewList.Add(obj with
                    {
                        IsSupportedForAutoDeploy = false,
                        WarningMessage = astError
                    });
                    continue;
                }

                try
                {
                    await ExecuteTargetScriptAsync(targetEngine, targetConnectionString, obj.PostgresSql, ct);
                    deployedCount++;
                    AddLog($"[OK] [{obj.ObjectType}] {obj.OriginalName} развёрнут в {targetEngine}.");
                }
                catch (Exception ex)
                {
                    AddLog($"[ОШИБКА] [{obj.ObjectType}] {obj.OriginalName}: {ex.Message}");
                    manualReviewList.Add(obj with
                    {
                        IsSupportedForAutoDeploy = false,
                        WarningMessage = $"Ошибка выполнения в {targetEngine}: {ex.Message}"
                    });
                }
            }
        }

        AddLog($"Миграция завершена. Таблиц: {totalTables}, объектов развёрнуто: {deployedCount}, на ручную проверку: {manualReviewList.Count}.");

        progress?.Report(new MigrationProgress
        {
            CurrentPhase = "Завершено",
            TotalTables = totalTables,
            CompletedTables = totalTables,
            Message = $"Миграция в {targetEngine} успешно завершена!"
        });

        return new MigrationResult(totalTables, deployedCount, manualReviewList, logs);
    }

    private static (bool IsValid, string? ErrorMessage) ValidateGeneratedCode(DatabaseEngineType targetEngine, string sql)
    {
        if (targetEngine == DatabaseEngineType.PostgreSql)
        {
            var (isValid, err) = PgNativeSyntaxValidator.ValidateSql(sql);
            if (!isValid)
                return (false, $"Проверка нативным парсером PostgreSQL (libpg_query): {err}");
        }
        else if (targetEngine == DatabaseEngineType.MsSql)
        {
            var parser = new TSql160Parser(initialQuotedIdentifiers: true);
            using var reader = new StringReader(sql);
            parser.Parse(reader, out var errors);
            if (errors != null && errors.Count != 0)
            {
                var errText = string.Join("; ", errors.Select(e => $"Line {e.Line}: {e.Message}"));
                return (false, $"Проверка парсером MS SQL (ScriptDom): {errText}");
            }
        }

        return (true, null);
    }

    private static async Task ExecuteTargetScriptAsync(
        DatabaseEngineType targetEngine,
        string connStr,
        string sql,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sql)) return;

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

            var batches = System.Text.RegularExpressions.Regex.Split(
                sql,
                @"^\s*GO\s*$",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            foreach (var batch in batches)
            {
                if (string.IsNullOrWhiteSpace(batch)) continue;
                await using var cmd = new SqlCommand(batch, conn) { CommandTimeout = 0 };
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
        else if (targetEngine == DatabaseEngineType.MySql)
        {
            await using var conn = new MySqlConnection(connStr);
            await conn.OpenAsync(ct);
            await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = 0 };
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
