using System.Data;
using System.Data.Common;
using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using NpgsqlTypes;

namespace DbMigrator.Core.Services.Postgres;

public class PostgresBulkDataTransfer : IDataBulkTransfer
{
    private readonly PostgresTypeMapper _mapper = new();

    public async Task<long> TransferTableAsync(
        DatabaseEngineType sourceEngine,
        string sourceConnectionString,
        string targetConnectionString,
        TableMetadata table,
        MigrationOptions options,
        Action<long> onBatchProgress,
        CancellationToken ct = default)
    {
        var orderedCols = table.Columns
            .Where(c => !c.IsComputed)
            .OrderBy(c => c.OrdinalPosition)
            .ToList();

        if (orderedCols.Count == 0) return 0;

        var pgSchema = _mapper.FormatSchema(table.SchemaName, options);
        var pgTable = _mapper.FormatIdentifier(table.TableName, options);
        var pgCols = string.Join(", ", orderedCols.Select(c => _mapper.FormatIdentifier(c.Name, options)));
        var copyCommand = $"COPY {pgSchema}.{pgTable} ({pgCols}) FROM STDIN (FORMAT BINARY)";

        var mappedColumns = orderedCols.Select(c => _mapper.MapColumn(c)).ToList();

        DbConnection sourceConn;
        DbDataReader reader;

        if (sourceEngine == DatabaseEngineType.MySql)
        {
            var myCols = string.Join(", ", orderedCols.Select(c => $"`{c.Name.Replace("`", "``")}`"));
            var selectSql = $"SELECT {myCols} FROM `{table.TableName.Replace("`", "``")}`";

            var myConn = new MySqlConnection(sourceConnectionString);
            await myConn.OpenAsync(ct);

            var myCmd = new MySqlCommand(selectSql, myConn) { CommandTimeout = 0 };
            reader = await myCmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            sourceConn = myConn;
        }
        else
        {
            var msColNames = string.Join(", ", orderedCols.Select(c => $"[{c.Name}]"));
            var selectSql = $"SELECT {msColNames} FROM [{table.SchemaName}].[{table.TableName}]";

            var msConn = new SqlConnection(sourceConnectionString);
            await msConn.OpenAsync(ct);

            var msCmd = new SqlCommand(selectSql, msConn) { CommandTimeout = 0 };
            reader = await msCmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            sourceConn = msConn;
        }

        long rowsCopied = 0;
        await using (sourceConn)
        await using (reader)
        {
            await using var pgConn = new NpgsqlConnection(targetConnectionString);
            await pgConn.OpenAsync(ct);

            await using var writer = await pgConn.BeginBinaryImportAsync(copyCommand, ct);

            while (await reader.ReadAsync(ct))
            {
                await writer.StartRowAsync(ct);

                for (int i = 0; i != orderedCols.Count; i++)
                {
                    if (await reader.IsDBNullAsync(i, ct))
                    {
                        await writer.WriteNullAsync(ct);
                        continue;
                    }

                    var rawValue = reader.GetValue(i);
                    var convertedValue = NormalizeValueForPostgres(rawValue, mappedColumns[i].NpgsqlType);
                    await writer.WriteAsync(convertedValue, mappedColumns[i].NpgsqlType, ct);
                }

                rowsCopied++;
                if (rowsCopied % 5000 == 0)
                {
                    onBatchProgress(rowsCopied);
                }
            }

            await writer.CompleteAsync(ct);
        }

        onBatchProgress(rowsCopied);
        return rowsCopied;
    }

    public async Task SyncIdentityAsync(
        string targetConnectionString,
        IReadOnlyList<TableMetadata> tables,
        MigrationOptions options,
        CancellationToken ct = default)
    {
        await using var pgConn = new NpgsqlConnection(targetConnectionString);
        await pgConn.OpenAsync(ct);

        foreach (var table in tables)
        {
            var identityCol = table.Columns.FirstOrDefault(c => c.IsIdentity);
            if (identityCol == null) continue;

            var pgSchema = _mapper.FormatSchema(table.SchemaName, options);
            var pgTable = _mapper.FormatIdentifier(table.TableName, options);
            var pgCol = _mapper.FormatIdentifier(identityCol.Name, options);
            var rawColName = options.ConvertIdentifiersToSnakeCase
                ? PostgresTypeMapper.ToSnakeCase(identityCol.Name)
                : identityCol.Name.ToLowerInvariant();

            var syncSql = $"""
                SELECT setval(
                    pg_get_serial_sequence('{pgSchema}.{pgTable}', '{rawColName}'),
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

    private static object NormalizeValueForPostgres(object value, NpgsqlDbType targetType)
    {
        return value switch
        {
            DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Unspecified),
            DateTimeOffset dto => dto.ToUniversalTime(),
            byte b => targetType == NpgsqlDbType.Boolean ? b != 0 : (short)b,
            sbyte sb => targetType == NpgsqlDbType.Boolean ? sb != 0 : (short)sb,
            string s when targetType == NpgsqlDbType.Uuid && Guid.TryParse(s, out var parsedGuid) => parsedGuid,
            string s => s.Contains('\0') ? s.Replace("\0", string.Empty) : s,
            _ => value
        };
    }
}
