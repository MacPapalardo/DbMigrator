using System.Data;
using System.Data.Common;
using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace DbMigrator.Core.Services.MySql;

public class MySqlBulkDataTransfer : IDataBulkTransfer
{
    private readonly MySqlTypeMapper _mapper = new();
    private readonly MySqlDdlGenerator _ddlHelper = new();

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

        var targetTableFormatted = _ddlHelper.FormatTableName(table, options);

        await using var mySqlConn = new MySqlConnection(targetConnectionString);
        await mySqlConn.OpenAsync(ct);

        await using (var prepCmd = new MySqlCommand("SET SESSION foreign_key_checks = 0; SET SESSION unique_checks = 0;", mySqlConn))
        {
            await prepCmd.ExecuteNonQueryAsync(ct);
        }

        bool canUseBulkCopy = await EnsureLocalInfileEnabledAsync(mySqlConn, ct);

        DbConnection sourceConn;
        DbDataReader sourceReader;

        if (sourceEngine == DatabaseEngineType.PostgreSql)
        {
            var pgCols = string.Join(", ", orderedCols.Select(c => $"\"{c.Name.Replace("\"", "\"\"")}\""));
            var selectSql = $"SELECT {pgCols} FROM \"{table.SchemaName}\".\"{table.TableName}\"";

            var pgConn = new NpgsqlConnection(sourceConnectionString);
            await pgConn.OpenAsync(ct);

            var pgCmd = new NpgsqlCommand(selectSql, pgConn) { CommandTimeout = 0 };
            sourceReader = await pgCmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            sourceConn = pgConn;
        }
        else
        {
            var msCols = string.Join(", ", orderedCols.Select(c => $"[{c.Name}]"));
            var selectSql = $"SELECT {msCols} FROM [{table.SchemaName}].[{table.TableName}]";

            var msConn = new SqlConnection(sourceConnectionString);
            await msConn.OpenAsync(ct);

            var msCmd = new SqlCommand(selectSql, msConn) { CommandTimeout = 0 };
            sourceReader = await msCmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            sourceConn = msConn;
        }

        long totalRows;
        await using (sourceConn)
        await using (sourceReader)
        {
            if (canUseBulkCopy)
            {
                using var adapterReader = new SourceToMySqlDataReader(sourceReader, orderedCols);
                var bulkCopy = new MySqlBulkCopy(mySqlConn)
                {
                    DestinationTableName = targetTableFormatted,
                    BulkCopyTimeout = 0,
                    NotifyAfter = 5000
                };

                bulkCopy.MySqlRowsCopied += (_, args) => onBatchProgress(args.RowsCopied);

                for (int i = 0; i != orderedCols.Count; i++)
                {
                    var targetColName = _mapper.FormatIdentifier(orderedCols[i].Name, options).Trim('`');
                    bulkCopy.ColumnMappings.Add(new MySqlBulkCopyColumnMapping(i, targetColName));
                }

                var result = await bulkCopy.WriteToServerAsync(adapterReader, ct);
                totalRows = result.RowsInserted;
                onBatchProgress(totalRows);
            }
            else
            {
                totalRows = await TransferViaBatchInsertAsync(sourceReader, mySqlConn, targetTableFormatted, orderedCols, options, onBatchProgress, ct);
            }
        }

        await using (var restoreCmd = new MySqlCommand("SET SESSION foreign_key_checks = 1; SET SESSION unique_checks = 1;", mySqlConn))
        {
            await restoreCmd.ExecuteNonQueryAsync(ct);
        }

        return totalRows;
    }

    public async Task SyncIdentityAsync(
        string targetConnectionString,
        IReadOnlyList<TableMetadata> tables,
        MigrationOptions options,
        CancellationToken ct = default)
    {
        await using var mySqlConn = new MySqlConnection(targetConnectionString);
        await mySqlConn.OpenAsync(ct);

        foreach (var table in tables)
        {
            var idCol = table.Columns.FirstOrDefault(c => c.IsIdentity);
            if (idCol == null) continue;

            var tblName = _ddlHelper.FormatTableName(table, options);
            var colName = _mapper.FormatIdentifier(idCol.Name, options);

            try
            {
                await using var maxCmd = new MySqlCommand($"SELECT COALESCE(MAX({colName}), 0) + 1 FROM {tblName};", mySqlConn);
                var nextVal = Convert.ToInt64(await maxCmd.ExecuteScalarAsync(ct));
                if (nextVal != 1)
                {
                    await using var alterCmd = new MySqlCommand($"ALTER TABLE {tblName} AUTO_INCREMENT = {nextVal};", mySqlConn);
                    await alterCmd.ExecuteNonQueryAsync(ct);
                }
            }
            catch { }
        }
    }
    private static async Task<bool> EnsureLocalInfileEnabledAsync(MySqlConnection conn, CancellationToken ct)
    {
        try
        {
            await using var checkCmd = new MySqlCommand("SELECT @@GLOBAL.local_infile;", conn);
            var val = Convert.ToInt32(await checkCmd.ExecuteScalarAsync(ct));
            if (val == 1) return true;

            await using var enableCmd = new MySqlCommand("SET GLOBAL local_infile = 1;", conn);
            await enableCmd.ExecuteNonQueryAsync(ct);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<long> TransferViaBatchInsertAsync(
        DbDataReader reader,
        MySqlConnection mySqlConn,
        string targetTableFormatted,
        List<ColumnMetadata> orderedCols,
        MigrationOptions options,
        Action<long> onBatchProgress,
        CancellationToken ct)
    {
        var colNames = string.Join(", ", orderedCols.Select(c => _mapper.FormatIdentifier(c.Name, options)));
        int batchSize = Math.Max(1, Math.Min(1000, 10000 / Math.Max(1, orderedCols.Count)));

        long totalRows = 0;
        var batchRows = new List<object[]>(batchSize);

        while (await reader.ReadAsync(ct))
        {
            var row = new object[orderedCols.Count];
            for (int i = 0; i != orderedCols.Count; i++)
            {
                row[i] = await reader.IsDBNullAsync(i, ct)
                    ? DBNull.Value
                    : NormalizeValue(reader.GetValue(i));
            }

            batchRows.Add(row);

            if (batchRows.Count == batchSize)
            {
                await FlushBatchAsync(mySqlConn, targetTableFormatted, colNames, batchRows, ct);
                totalRows += batchRows.Count;
                batchRows.Clear();
                onBatchProgress(totalRows);
            }
        }

        if (batchRows.Count != 0)
        {
            await FlushBatchAsync(mySqlConn, targetTableFormatted, colNames, batchRows, ct);
            totalRows += batchRows.Count;
            onBatchProgress(totalRows);
        }

        return totalRows;
    }

    private static async Task FlushBatchAsync(
        MySqlConnection conn,
        string targetTable,
        string colNames,
        List<object[]> rows,
        CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder($"INSERT INTO {targetTable} ({colNames}) VALUES ");
        await using var cmd = new MySqlCommand { Connection = conn, CommandTimeout = 0 };

        int paramIdx = 0;
        for (int r = 0; r != rows.Count; r++)
        {
            if (r != 0) sb.Append(',');
            sb.Append('(');
            var row = rows[r];
            for (int c = 0; c != row.Length; c++)
            {
                if (c != 0) sb.Append(',');
                var pName = $"@p{paramIdx++}";
                sb.Append(pName);
                cmd.Parameters.AddWithValue(pName, row[c]);
            }
            sb.Append(')');
        }

        cmd.CommandText = sb.ToString();
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static object NormalizeValue(object val)
    {
        return val switch
        {
            Guid g => g.ToString("D"),
            DateTimeOffset dto => dto.UtcDateTime,
            DateOnly d => d.ToDateTime(TimeOnly.MinValue),
            TimeOnly t => t.ToTimeSpan(),
            bool b => b ? (sbyte)1 : (sbyte)0,
            Array arr when val is not byte[] => System.Text.Json.JsonSerializer.Serialize(arr),
            string s => s.Contains('\0') ? s.Replace("\0", string.Empty) : s,
            _ => val
        };
    }

    private sealed class SourceToMySqlDataReader : IDataReader
    {
        private readonly DbDataReader _inner;
        private readonly List<ColumnMetadata> _columns;
        public long RowsRead { get; private set; }

        public SourceToMySqlDataReader(DbDataReader inner, List<ColumnMetadata> columns)
        {
            _inner = inner;
            _columns = columns;
        }

        public bool Read()
        {
            if (!_inner.Read()) return false;
            RowsRead++;
            return true;
        }

        public object GetValue(int i) => _inner.IsDBNull(i) ? DBNull.Value : NormalizeValue(_inner.GetValue(i));
        public int FieldCount => _columns.Count;
        public bool IsDBNull(int i) => _inner.IsDBNull(i);
        public string GetName(int i) => _columns[i].Name;
        public int GetOrdinal(string name) => _inner.GetOrdinal(name);
        public Type GetFieldType(int i) => _inner.GetFieldType(i);
        public string GetDataTypeName(int i) => _inner.GetDataTypeName(i);
        public object this[int i] => GetValue(i);
        public object this[string name] => GetValue(GetOrdinal(name));
        public int Depth => _inner.Depth;
        public bool IsClosed => _inner.IsClosed;
        public int RecordsAffected => _inner.RecordsAffected;
        public void Close() => _inner.Close();
        public void Dispose() => _inner.Dispose();
        public DataTable? GetSchemaTable() => _inner.GetSchemaTable();
        public bool NextResult() => _inner.NextResult();
        public bool GetBoolean(int i) => _inner.GetBoolean(i);
        public byte GetByte(int i) => _inner.GetByte(i);
        public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length) => _inner.GetBytes(i, fieldOffset, buffer, bufferoffset, length);
        public char GetChar(int i) => _inner.GetChar(i);
        public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length) => _inner.GetChars(i, fieldoffset, buffer, bufferoffset, length);
        public IDataReader GetData(int i) => _inner.GetData(i);
        public DateTime GetDateTime(int i) => _inner.GetDateTime(i);
        public decimal GetDecimal(int i) => _inner.GetDecimal(i);
        public double GetDouble(int i) => _inner.GetDouble(i);
        public float GetFloat(int i) => _inner.GetFloat(i);
        public Guid GetGuid(int i) => _inner.GetGuid(i);
        public short GetInt16(int i) => _inner.GetInt16(i);
        public int GetInt32(int i) => _inner.GetInt32(i);
        public long GetInt64(int i) => _inner.GetInt64(i);
        public string GetString(int i) => _inner.GetString(i);
        public int GetValues(object[] values)
        {
            int count = Math.Min(values.Length, FieldCount);
            for (int i = 0; i != count; i++) values[i] = GetValue(i);
            return count;
        }
    }
}
