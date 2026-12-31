using System.Data;
using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace DbMigrator.Core.Services.MsSql;

public class MsSqlBulkDataTransfer : IDataBulkTransfer
{
    private readonly MsSqlTypeMapper _mapper = new();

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

        var msSchema = _mapper.FormatSchema(table.SchemaName, options);
        var msTable = _mapper.FormatIdentifier(table.TableName, options);
        var fullTargetTable = $"{msSchema}.{msTable}";

        System.Data.Common.DbConnection sourceConn;
        System.Data.Common.DbDataReader sourceReader;

        if (sourceEngine == DatabaseEngineType.MySql)
        {
            var myCols = string.Join(", ", orderedCols.Select(c => $"`{c.Name.Replace("`", "``")}`"));
            var selectSql = $"SELECT {myCols} FROM `{table.TableName.Replace("`", "``")}`";

            var myConn = new MySqlConnector.MySqlConnection(sourceConnectionString);
            await myConn.OpenAsync(ct);

            var myCmd = new MySqlConnector.MySqlCommand(selectSql, myConn) { CommandTimeout = 0 };
            sourceReader = await myCmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            sourceConn = myConn;
        }
        else
        {
            var pgCols = string.Join(", ", orderedCols.Select(c => $"\"{c.Name.Replace("\"", "\"\"")}\""));
            var selectSql = $"SELECT {pgCols} FROM \"{table.SchemaName}\".\"{table.TableName}\"";

            var pgConn = new NpgsqlConnection(sourceConnectionString);
            await pgConn.OpenAsync(ct);

            var pgCmd = new NpgsqlCommand(selectSql, pgConn) { CommandTimeout = 0 };
            sourceReader = await pgCmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            sourceConn = pgConn;
        }

        await using (sourceConn)
        await using (sourceReader)
        {
            using var normalizedReader = new SourceToMsSqlDataReader(sourceReader, orderedCols);

            await using var msConn = new SqlConnection(targetConnectionString);
            await msConn.OpenAsync(ct);

            var copyOptions = SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.TableLock;
            using var bulkCopy = new SqlBulkCopy(msConn, copyOptions, null)
            {
                DestinationTableName = fullTargetTable,
                BatchSize = 10000,
                BulkCopyTimeout = 0,
                EnableStreaming = true,
                NotifyAfter = 5000
            };

            bulkCopy.SqlRowsCopied += (_, args) => onBatchProgress(args.RowsCopied);

            for (int i = 0; i != orderedCols.Count; i++)
            {
                var targetColName = _mapper.FormatIdentifier(orderedCols[i].Name, options).Trim('[', ']');
                bulkCopy.ColumnMappings.Add(orderedCols[i].Name, targetColName);
            }

            await bulkCopy.WriteToServerAsync(normalizedReader, ct);
            onBatchProgress(normalizedReader.RowsRead);

            return normalizedReader.RowsRead;
        }
    }

    public async Task SyncIdentityAsync(
        string targetConnectionString,
        IReadOnlyList<TableMetadata> tables,
        MigrationOptions options,
        CancellationToken ct = default)
    {
        await using var msConn = new SqlConnection(targetConnectionString);
        await msConn.OpenAsync(ct);

        foreach (var table in tables)
        {
            if (!table.Columns.Any(c => c.IsIdentity)) continue;

            var msSchema = _mapper.FormatSchema(table.SchemaName, options);
            var msTable = _mapper.FormatIdentifier(table.TableName, options);
            var fullTableName = $"{msSchema}.{msTable}";

            var sql = $"DBCC CHECKIDENT ('{fullTableName}', RESEED);";
            try
            {
                await using var cmd = new SqlCommand(sql, msConn);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch { }
        }
    }

    private sealed class SourceToMsSqlDataReader : IDataReader
    {
        private readonly System.Data.Common.DbDataReader _inner;
        private readonly List<ColumnMetadata> _columns;
        public long RowsRead { get; private set; }

        public SourceToMsSqlDataReader(System.Data.Common.DbDataReader inner, List<ColumnMetadata> columns)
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

        public object GetValue(int i)
        {
            if (_inner.IsDBNull(i)) return DBNull.Value;
            var val = _inner.GetValue(i);

            return val switch
            {
                DateOnly d => d.ToDateTime(TimeOnly.MinValue),
                TimeOnly t => t.ToTimeSpan(),
                Array arr when val is not byte[] => System.Text.Json.JsonSerializer.Serialize(arr),
                _ => val
            };
        }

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
