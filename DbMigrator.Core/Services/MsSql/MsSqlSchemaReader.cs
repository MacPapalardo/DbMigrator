using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using Microsoft.Data.SqlClient;

namespace DbMigrator.Core.Services.MsSql;

public class MsSqlSchemaReader : ISchemaReader
{
    private readonly string _connectionString;

    public MsSqlSchemaReader() => _connectionString = string.Empty;
    public MsSqlSchemaReader(string connectionString) => _connectionString = connectionString;

    public async Task TestConnectionAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
    }

    public async Task<DatabaseSchema> ReadSchemaAsync(string connectionString, CancellationToken ct = default)
    {
        // Вызывает твою существующую логику чтения с переданным connectionString
        var reader = new MsSqlSchemaReader(connectionString);
        return await reader.ReadSchemaAsync(ct);
    }

    public async Task<DatabaseSchema> ReadSchemaAsync(CancellationToken ct = default)
    {
        var schema = new DatabaseSchema();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct);

        schema.Tables = await ReadTablesAsync(connection, ct);

        foreach (var table in schema.Tables)
        {
            table.Columns = await ReadColumnsAsync(connection, table.SchemaName, table.TableName, ct);
            table.Indexes = await ReadIndexesAsync(connection, table.SchemaName, table.TableName, ct);
            table.ForeignKeys = await ReadForeignKeysAsync(connection, table.SchemaName, table.TableName, ct);
        }

        schema.ProgrammableObjects = await ReadProgrammableObjectsAsync(connection, ct);

        return schema;
    }

    private async Task<List<TableMetadata>> ReadTablesAsync(SqlConnection conn, CancellationToken ct)
    {
        const string sql = """
            SELECT 
                s.name AS SchemaName,
                t.name AS TableName,
                ISNULL(SUM(p.rows), 0) AS RowCountEstimate
            FROM sys.tables t
            INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
            LEFT JOIN sys.partitions p ON t.object_id = p.object_id AND p.index_id IN (0, 1)
            WHERE t.is_ms_shipped = 0
            GROUP BY s.name, t.name
            ORDER BY s.name, t.name;
            """;

        var result = new List<TableMetadata>();
        await using var cmd = new SqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            result.Add(new TableMetadata
            {
                SchemaName = reader.GetString(0),
                TableName = reader.GetString(1),
                EstimatedRowCount = reader.GetInt64(2)
            });
        }

        return result;
    }

    private async Task<List<ColumnMetadata>> ReadColumnsAsync(SqlConnection conn, string schemaName, string tableName, CancellationToken ct)
    {
        const string sql = """
            SELECT 
                c.name AS ColumnName,
                c.column_id AS OrdinalPosition,
                tp.name AS DataType,
                c.max_length,
                c.precision,
                c.scale,
                c.is_nullable,
                c.is_identity,
                ISNULL(CAST(ic.seed_value AS BIGINT), 1) AS SeedValue,
                ISNULL(CAST(ic.increment_value AS BIGINT), 1) AS IncrementValue,
                dc.definition AS DefaultDefinition,
                CASE WHEN pk.column_id IS NOT NULL THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS IsPrimaryKey,
                c.is_computed,
                cc.definition AS ComputedDefinition
            FROM sys.columns c
            INNER JOIN sys.tables t ON c.object_id = t.object_id
            INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
            INNER JOIN sys.types tp ON c.user_type_id = tp.user_type_id
            LEFT JOIN sys.identity_columns ic ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            LEFT JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
            LEFT JOIN sys.computed_columns cc ON c.object_id = cc.object_id AND c.column_id = cc.column_id
            LEFT JOIN (
                SELECT ic_pk.object_id, ic_pk.column_id
                FROM sys.indexes i
                INNER JOIN sys.index_columns ic_pk ON i.object_id = ic_pk.object_id AND i.index_id = ic_pk.index_id
                WHERE i.is_primary_key = 1
            ) pk ON c.object_id = pk.object_id AND c.column_id = pk.column_id
            WHERE s.name = @SchemaName AND t.name = @TableName
            ORDER BY c.column_id;
            """;

        var columns = new List<ColumnMetadata>();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@SchemaName", schemaName);
        cmd.Parameters.AddWithValue("@TableName", tableName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var dataType = reader.GetString(2).ToLowerInvariant();
            var rawMaxLength = reader.GetInt16(3);
            int actualLength = rawMaxLength > 0 && (dataType == "nvarchar" || dataType == "nchar") ? rawMaxLength / 2 : rawMaxLength;

            columns.Add(new ColumnMetadata
            {
                Name = reader.GetString(0),
                OrdinalPosition = reader.GetInt32(1),
                SqlDataType = dataType,
                MaxLength = actualLength,
                Precision = reader.GetByte(4),
                Scale = reader.GetByte(5),
                IsNullable = reader.GetBoolean(6),
                IsIdentity = reader.GetBoolean(7),
                IdentitySeed = reader.GetInt64(8),
                IdentityIncrement = reader.GetInt64(9),
                DefaultDefinition = reader.IsDBNull(10) ? null : reader.GetString(10),
                IsPrimaryKey = reader.GetBoolean(11),
                IsComputed = reader.GetBoolean(12),
                ComputedDefinition = reader.IsDBNull(13) ? null : reader.GetString(13)
            });
        }

        return columns;
    }

    private async Task<List<IndexMetadata>> ReadIndexesAsync(SqlConnection conn, string schemaName, string tableName, CancellationToken ct)
    {
        const string sql = """
            SELECT 
                i.name AS IndexName,
                i.is_unique,
                i.is_primary_key,
                c.name AS ColumnName
            FROM sys.indexes i
            INNER JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id
            INNER JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
            INNER JOIN sys.tables t ON i.object_id = t.object_id
            INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
            WHERE s.name = @SchemaName AND t.name = @TableName AND i.type > 0 AND ic.is_included_column = 0
            ORDER BY i.name, ic.key_ordinal;
            """;

        var indexMap = new Dictionary<string, IndexMetadata>();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@SchemaName", schemaName);
        cmd.Parameters.AddWithValue("@TableName", tableName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var indexName = reader.GetString(0);
            if (!indexMap.TryGetValue(indexName, out var index))
            {
                index = new IndexMetadata
                {
                    IndexName = indexName,
                    IsUnique = reader.GetBoolean(1),
                    IsPrimaryKey = reader.GetBoolean(2)
                };
                indexMap[indexName] = index;
            }
            index.Columns.Add(reader.GetString(3));
        }

        return indexMap.Values.ToList();
    }

    private async Task<List<ForeignKeyMetadata>> ReadForeignKeysAsync(SqlConnection conn, string schemaName, string tableName, CancellationToken ct)
    {
        const string sql = """
            SELECT 
                fk.name AS ConstraintName,
                c1.name AS ColumnName,
                s2.name AS ReferencedSchema,
                t2.name AS ReferencedTable,
                c2.name AS ReferencedColumn,
                fk.delete_referential_action_desc,
                fk.update_referential_action_desc
            FROM sys.foreign_keys fk
            INNER JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
            INNER JOIN sys.tables t1 ON fk.parent_object_id = t1.object_id
            INNER JOIN sys.schemas s1 ON t1.schema_id = s1.schema_id
            INNER JOIN sys.columns c1 ON fkc.parent_object_id = c1.object_id AND fkc.parent_column_id = c1.column_id
            INNER JOIN sys.tables t2 ON fk.referenced_object_id = t2.object_id
            INNER JOIN sys.schemas s2 ON t2.schema_id = s2.schema_id
            INNER JOIN sys.columns c2 ON fkc.referenced_object_id = c2.object_id AND fkc.referenced_column_id = c2.column_id
            WHERE s1.name = @SchemaName AND t1.name = @TableName
            ORDER BY fk.name, fkc.constraint_column_id;
            """;

        var list = new List<ForeignKeyMetadata>();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@SchemaName", schemaName);
        cmd.Parameters.AddWithValue("@TableName", tableName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new ForeignKeyMetadata
            {
                ConstraintName = reader.GetString(0),
                ColumnName = reader.GetString(1),
                ReferencedSchema = reader.GetString(2),
                ReferencedTable = reader.GetString(3),
                ReferencedColumn = reader.GetString(4),
                DeleteAction = reader.GetString(5),
                UpdateAction = reader.GetString(6)
            });
        }

        return list;
    }

    private async Task<List<ProgrammableObject>> ReadProgrammableObjectsAsync(SqlConnection conn, CancellationToken ct)
    {
        const string sql = """
            SELECT 
                s.name AS SchemaName,
                o.name AS ObjectName,
                o.type_desc AS ObjectType,
                m.definition AS Definition
            FROM sys.objects o
            INNER JOIN sys.schemas s ON o.schema_id = s.schema_id
            INNER JOIN sys.sql_modules m ON o.object_id = m.object_id
            WHERE o.type IN ('V', 'P', 'TR', 'FN', 'IF', 'TF') AND o.is_ms_shipped = 0
            ORDER BY o.type, s.name, o.name;
            """;

        var list = new List<ProgrammableObject>();
        await using (var cmd = new SqlCommand(sql, conn))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(3)) continue;

                list.Add(new ProgrammableObject
                {
                    SchemaName = reader.GetString(0),
                    Name = reader.GetString(1),
                    ObjectType = reader.GetString(2),
                    Definition = reader.GetString(3)
                });
            }
        }

        // Для хранимых процедур пытаемся определить схему возвращаемого набора данных
        foreach (var obj in list.Where(o => o.ObjectType.Contains("PROCEDURE", StringComparison.OrdinalIgnoreCase)))
        {
            obj.ResultColumns = await ReadProcedureResultColumnsAsync(conn, obj.SchemaName, obj.Name, ct);
        }

        return list;
    }

    private async Task<List<ColumnMetadata>> ReadProcedureResultColumnsAsync(SqlConnection conn, string schemaName, string procName, CancellationToken ct)
    {
        const string sql = """
            SELECT 
                name,
                column_ordinal,
                system_type_name,
                max_length,
                precision,
                scale,
                is_nullable
            FROM sys.dm_exec_describe_first_result_set_for_object(
                OBJECT_ID(@FullName),
                NULL
            )
            WHERE is_hidden = 0 AND name IS NOT NULL
            ORDER BY column_ordinal;
            """;

        var cols = new List<ColumnMetadata>();
        try
        {
            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@FullName", $"[{schemaName}].[{procName}]");

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var rawType = reader.IsDBNull(2) ? "text" : reader.GetString(2).ToLowerInvariant();
                // Убираем размер из строки вида "nvarchar(50)" -> "nvarchar"
                int parenIdx = rawType.IndexOf('(');
                var baseType = parenIdx > 0 ? rawType[..parenIdx] : rawType;

                var rawLen = reader.IsDBNull(3) ? (short)0 : reader.GetInt16(3);
                int actualLen = rawLen > 0 && (baseType == "nvarchar" || baseType == "nchar") ? rawLen / 2 : rawLen;

                cols.Add(new ColumnMetadata
                {
                    Name = reader.GetString(0),
                    OrdinalPosition = reader.GetInt32(1),
                    SqlDataType = baseType,
                    MaxLength = actualLen,
                    Precision = reader.IsDBNull(4) ? (byte)18 : reader.GetByte(4),
                    Scale = reader.IsDBNull(5) ? (byte)0 : reader.GetByte(5),
                    IsNullable = reader.IsDBNull(6) || reader.GetBoolean(6)
                });
            }
        }
        catch
        {
            // Если процедура использует динамический SQL или временные таблицы, MS SQL может не вывести метаданные
        }

        return cols;
    }
}