using System.Data;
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
    private readonly PostgresTypeMapper _mapper = new();
    private readonly PostgresDdlGenerator _ddlGenerator = new();

    public async Task<MigrationResult> MigrateAsync(
        string msSqlConnectionString,
        string postgresConnectionString,
        IReadOnlyList<TableMetadata> tablesToMigrate,
        IReadOnlyList<ConvertedProgrammableObject> selectedAutoObjects,
        IReadOnlyList<ConvertedProgrammableObject> skippedManualObjects,
        MigrationOptions options,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var logs = new List<string>();
        var manualObjects = new List<ConvertedProgrammableObject>(skippedManualObjects);
        int totalTables = tablesToMigrate.Count;
        int completedTables = 0;

        // 1. ФАЗА 1: Создание схем, таблиц и первичных ключей
        progress?.Report(new MigrationProgress
        {
            CurrentPhase = "Фаза 1: Структура",
            TotalTables = totalTables,
            Message = "Создаем схемы, таблицы и первичные ключи в PostgreSQL..."
        });

        var preDataSql = _ddlGenerator.GeneratePreDataScript(tablesToMigrate, options);
        if (!string.IsNullOrWhiteSpace(preDataSql))
        {
            await ExecuteNonQueryPostgresAsync(postgresConnectionString, preDataSql, ct);
            logs.Add($"Создано таблиц: {totalTables}");
        }

        // 2. ФАЗА 2: Перенос данных (если не выбрано "Только структура")
        if (!options.SchemaOnly && totalTables > 0)
        {
            using var semaphore = new SemaphoreSlim(Math.Max(1, options.MaxParallelTables));
            var transferTasks = tablesToMigrate.Select(async table =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    long rows = await TransferTableDataAsync(
                        msSqlConnectionString,
                        postgresConnectionString,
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

        var postDataSql = _ddlGenerator.GeneratePostDataScript(tablesToMigrate, options);
        if (!string.IsNullOrWhiteSpace(postDataSql))
        {
            await ExecuteNonQueryPostgresAsync(postgresConnectionString, postDataSql, ct);
            logs.Add("Вторичные индексы и внешние ключи успешно созданы.");
        }

        if (!options.SchemaOnly)
        {
            await SyncIdentitySequencesAsync(postgresConnectionString, tablesToMigrate, options, ct);
            logs.Add("Последовательности IDENTITY синхронизированы.");
        }

        // 4. ФАЗА 4: Автоматический перенос выбранных Views, процедур и триггеров
        int deployedCount = 0;
        if (selectedAutoObjects.Count > 0)
        {
            progress?.Report(new MigrationProgress
            {
                CurrentPhase = "Фаза 4: Views и код",
                CompletedTables = totalTables,
                TotalTables = totalTables,
                Message = $"Создаем Views, триггеры и процедуры ({selectedAutoObjects.Count})..."
            });

            var ordered = selectedAutoObjects
                .OrderBy(o => o.ObjectType == "FUNCTION" ? 0 : (o.ObjectType == "VIEW" ? 1 : 2))
                .ToList();

            foreach (var obj in ordered)
            {
                try
                {
                    await ExecuteNonQueryPostgresAsync(postgresConnectionString, obj.PostgresSql, ct);
                    deployedCount++;
                    logs.Add($"[{obj.ObjectType}] {obj.OriginalName}: успешно создан в PostgreSQL.");
                }
                catch (Exception ex)
                {
                    logs.Add($"[{obj.ObjectType}] {obj.OriginalName}: ошибка выполнения -> {ex.Message}");
                    manualObjects.Add(obj with
                    {
                        IsSupportedForAutoDeploy = false,
                        WarningMessage = $"Ошибка выполнения в PostgreSQL: {ex.Message}"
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

    private async Task<long> TransferTableDataAsync(
        string msSqlConnStr,
        string pgConnStr,
        TableMetadata table,
        MigrationOptions options,
        Action<long> onBatchProgress,
        CancellationToken ct)
    {
        var orderedCols = table.Columns.Where(c => !c.IsComputed).OrderBy(c => c.OrdinalPosition).ToList();
        if (orderedCols.Count == 0) return 0;

        var msColNames = string.Join(", ", orderedCols.Select(c => $"[{c.Name}]"));
        var selectSql = $"SELECT {msColNames} FROM [{table.SchemaName}].[{table.TableName}]";

        var pgSchema = _mapper.FormatSchema(table.SchemaName, options);
        var pgTable = _mapper.FormatIdentifier(table.TableName, options);
        var pgCols = string.Join(", ", orderedCols.Select(c => _mapper.FormatIdentifier(c.Name, options)));
        var copyCommand = $"COPY {pgSchema}.{pgTable} ({pgCols}) FROM STDIN (FORMAT BINARY)";

        var mappedColumns = orderedCols.Select(c => _mapper.MapColumn(c)).ToList();

        await using var msConn = new SqlConnection(msSqlConnStr);
        await msConn.OpenAsync(ct);

        await using var msCmd = new SqlCommand(selectSql, msConn) { CommandTimeout = 0 };
        await using var reader = await msCmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);

        await using var pgConn = new NpgsqlConnection(pgConnStr);
        await pgConn.OpenAsync(ct);

        await using var writer = await pgConn.BeginBinaryImportAsync(copyCommand, ct);

        long rowsCopied = 0;
        try
        {
            while (await reader.ReadAsync(ct))
            {
                await writer.StartRowAsync(ct);

                for (int i = 0; i < orderedCols.Count; i++)
                {
                    if (await reader.IsDBNullAsync(i, ct))
                    {
                        await writer.WriteNullAsync(ct);
                        continue;
                    }

                    var rawValue = reader.GetValue(i);
                    var convertedValue = NormalizeValueForPostgres(rawValue);

                    try
                    {
                        await writer.WriteAsync(convertedValue, mappedColumns[i].NpgsqlType, ct);
                    }
                    catch (Exception colEx)
                    {
                        throw new InvalidOperationException(
                            $"Ошибка записи в таблицу [{table.FullName}], колонка [{orderedCols[i].Name}] " +
                            $"(MS SQL: {orderedCols[i].SqlDataType} -> PG: {mappedColumns[i].PostgresType}, " +
                            $"C# тип: {convertedValue.GetType().Name}): {colEx.InnerException?.Message ?? colEx.Message}",
                            colEx);
                    }
                }

                rowsCopied++;
                if (rowsCopied % 5000 == 0)
                {
                    onBatchProgress(rowsCopied);
                }
            }

            await writer.CompleteAsync(ct);
        }
        catch (Exception ex)
        {
            var details = ex.InnerException != null ? $" | Детали: {ex.InnerException.Message}" : "";
            throw new InvalidOperationException($"Сбой переноса таблицы [{table.FullName}] на строке {rowsCopied + 1}: {ex.Message}{details}", ex);
        }

        return rowsCopied;
    }

    private static object NormalizeValueForPostgres(object value)
    {
        return value switch
        {
            DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Unspecified),
            DateTimeOffset dto => dto.ToUniversalTime(),
            byte b => (short)b,
            _ => value
        };
    }

    private async Task SyncIdentitySequencesAsync(
        string pgConnStr,
        IEnumerable<TableMetadata> tables,
        MigrationOptions options,
        CancellationToken ct)
    {
        await using var pgConn = new NpgsqlConnection(pgConnStr);
        await pgConn.OpenAsync(ct);

        foreach (var table in tables)
        {
            var identityCol = table.Columns.FirstOrDefault(c => c.IsIdentity);
            if (identityCol == null) continue;

            var pgSchema = _mapper.FormatSchema(table.SchemaName, options);
            var pgTable = _mapper.FormatIdentifier(table.TableName, options);
            var pgCol = _mapper.FormatIdentifier(identityCol.Name, options);
            var syncSql = $"""
                SELECT setval(
                pg_get_serial_sequence('{pgSchema}.{pgTable}', '{identityCol.Name.ToLowerInvariant()}'),
                COALESCE((SELECT MAX({pgCol}) FROM {pgSchema}.{pgTable}), {identityCol.IdentitySeed}),
                (SELECT EXISTS (SELECT 1 FROM {pgSchema}.{pgTable}))
                );
                """;

            try
            {
                await using var cmd = new NpgsqlCommand(syncSql, pgConn);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch { }
        }
    }
    private static async Task ExecuteNonQueryPostgresAsync(string pgConnStr, string sql, CancellationToken ct)
    {
        await using var pgConn = new NpgsqlConnection(pgConnStr);
        await pgConn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, pgConn) { CommandTimeout = 0 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}