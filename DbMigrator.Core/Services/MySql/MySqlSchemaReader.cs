using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using MySqlConnector;

namespace DbMigrator.Core.Services.MySql;

public class MySqlSchemaReader : ISchemaReader
{
    public async Task TestConnectionAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct);
    }

    public async Task<DatabaseSchema> ReadSchemaAsync(string connectionString, CancellationToken ct = default)
    {
        var schema = new DatabaseSchema();

        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct);

        var dbName = conn.Database;
        schema.Tables = await ReadTablesAsync(conn, dbName, ct);

        foreach (var table in schema.Tables)
        {
            table.Columns = await ReadColumnsAsync(conn, dbName, table.TableName, ct);
            table.Indexes = await ReadIndexesAsync(conn, dbName, table.TableName, ct);
            table.ForeignKeys = await ReadForeignKeysAsync(conn, dbName, table.TableName, ct);
        }

        schema.ProgrammableObjects = await ReadProgrammableObjectsAsync(conn, dbName, ct);

        return schema;
    }

    private static async Task<List<TableMetadata>> ReadTablesAsync(MySqlConnection conn, string dbName, CancellationToken ct)
    {
        const string sql = """
            SELECT TABLE_NAME, COALESCE(TABLE_ROWS, 0)
            FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = @db AND TABLE_TYPE = 'BASE TABLE'
            ORDER BY TABLE_NAME;
            """;

        var list = new List<TableMetadata>();
        await using var cmd = new MySqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@db", dbName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new TableMetadata
            {
                SchemaName = "dbo",
                TableName = reader.GetString(0),
                EstimatedRowCount = reader.GetInt64(1)
            });
        }

        return list;
    }

    private static async Task<List<ColumnMetadata>> ReadColumnsAsync(MySqlConnection conn, string dbName, string tableName, CancellationToken ct)
    {
        const string sql = """
            SELECT 
                COLUMN_NAME,
                ORDINAL_POSITION,
                DATA_TYPE,
                COLUMN_TYPE,
                COALESCE(CHARACTER_MAXIMUM_LENGTH, 0),
                COALESCE(NUMERIC_PRECISION, 0),
                COALESCE(NUMERIC_SCALE, 0),
                (IS_NULLABLE = 'YES'),
                EXTRA,
                COLUMN_DEFAULT,
                GENERATION_EXPRESSION
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @table
            ORDER BY ORDINAL_POSITION;
            """;

        var list = new List<ColumnMetadata>();
        await using var cmd = new MySqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@db", dbName);
        cmd.Parameters.AddWithValue("@table", tableName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var dataType = reader.GetString(2).ToLowerInvariant();
            var colType = reader.GetString(3).ToLowerInvariant();
            var extra = reader.IsDBNull(8) ? "" : reader.GetString(8).ToLowerInvariant();

            if (colType == "tinyint(1)") dataType = "boolean";

            bool isIdentity = extra.Contains("auto_increment");
            bool isComputed = extra.Contains("generated");

            list.Add(new ColumnMetadata
            {
                Name = reader.GetString(0),
                OrdinalPosition = reader.GetInt32(1),
                SqlDataType = dataType,
                MaxLength = (int)Math.Min(reader.GetInt64(4), int.MaxValue),
                Precision = (byte)Math.Min(reader.GetInt64(5), 38),
                Scale = (byte)Math.Min(reader.GetInt64(6), 38),
                IsNullable = reader.GetBoolean(7),
                IsIdentity = isIdentity,
                IdentitySeed = 1,
                IdentityIncrement = 1,
                DefaultDefinition = (isIdentity || isComputed || reader.IsDBNull(9)) ? null : reader.GetString(9),
                IsComputed = isComputed,
                ComputedDefinition = reader.IsDBNull(10) ? null : reader.GetString(10)
            });
        }

        return list;
    }
    private static async Task<List<IndexMetadata>> ReadIndexesAsync(MySqlConnection conn, string dbName, string tableName, CancellationToken ct)
    {
        const string sql = """
            SELECT INDEX_NAME, (NON_UNIQUE = 0), COLUMN_NAME
            FROM information_schema.STATISTICS
            WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @table
            ORDER BY INDEX_NAME, SEQ_IN_INDEX;
            """;

        var map = new Dictionary<string, IndexMetadata>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new MySqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@db", dbName);
        cmd.Parameters.AddWithValue("@table", tableName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var rawIdxName = reader.GetString(0);
            bool isPk = rawIdxName.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase);

            var uniqueIdxName = isPk
                ? $"pk_{tableName}"
                : (rawIdxName.StartsWith($"{tableName}_", StringComparison.OrdinalIgnoreCase)
                    ? rawIdxName
                    : $"{tableName}_{rawIdxName}");

            if (!map.TryGetValue(uniqueIdxName, out var idx))
            {
                idx = new IndexMetadata
                {
                    IndexName = uniqueIdxName,
                    IsUnique = reader.GetBoolean(1),
                    IsPrimaryKey = isPk
                };
                map[uniqueIdxName] = idx;
            }
            idx.Columns.Add(reader.GetString(2));
        }

        return map.Values.ToList();
    }

    private static async Task<List<ForeignKeyMetadata>> ReadForeignKeysAsync(MySqlConnection conn, string dbName, string tableName, CancellationToken ct)
    {
        const string sql = """
            SELECT 
                kcu.CONSTRAINT_NAME,
                kcu.COLUMN_NAME,
                kcu.REFERENCED_TABLE_NAME,
                kcu.REFERENCED_COLUMN_NAME,
                rc.DELETE_RULE,
                rc.UPDATE_RULE
            FROM information_schema.KEY_COLUMN_USAGE kcu
            INNER JOIN information_schema.REFERENTIAL_CONSTRAINTS rc
                ON kcu.CONSTRAINT_SCHEMA = rc.CONSTRAINT_SCHEMA AND kcu.CONSTRAINT_NAME = rc.CONSTRAINT_NAME
            WHERE kcu.TABLE_SCHEMA = @db AND kcu.TABLE_NAME = @table AND kcu.REFERENCED_TABLE_NAME IS NOT NULL
            ORDER BY kcu.CONSTRAINT_NAME, kcu.ORDINAL_POSITION;
            """;

        var list = new List<ForeignKeyMetadata>();
        await using var cmd = new MySqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@db", dbName);
        cmd.Parameters.AddWithValue("@table", tableName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new ForeignKeyMetadata
            {
                ConstraintName = reader.GetString(0),
                ColumnName = reader.GetString(1),
                ReferencedSchema = "dbo",
                ReferencedTable = reader.GetString(2),
                ReferencedColumn = reader.GetString(3),
                DeleteAction = reader.GetString(4).Replace(' ', '_'),
                UpdateAction = reader.GetString(5).Replace(' ', '_')
            });
        }

        return list;
    }

    private static async Task<List<ProgrammableObject>> ReadProgrammableObjectsAsync(MySqlConnection conn, string dbName, CancellationToken ct)
    {
        var list = new List<ProgrammableObject>();

        const string viewsSql = "SELECT TABLE_NAME, VIEW_DEFINITION FROM information_schema.VIEWS WHERE TABLE_SCHEMA = @db ORDER BY TABLE_NAME;";
        await using (var cmd = new MySqlCommand(viewsSql, conn))
        {
            cmd.Parameters.AddWithValue("@db", dbName);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(1)) continue;
                var name = reader.GetString(0);
                list.Add(new ProgrammableObject
                {
                    SchemaName = "dbo",
                    Name = name,
                    ObjectType = "VIEW",
                    Definition = $"CREATE VIEW `{name}` AS\n{reader.GetString(1)}"
                });
            }
        }

        const string routinesSql = """
            SELECT ROUTINE_NAME, ROUTINE_TYPE
            FROM information_schema.ROUTINES
            WHERE ROUTINE_SCHEMA = @db
            ORDER BY ROUTINE_TYPE, ROUTINE_NAME;
            """;

        var routinesMeta = new List<(string Name, string Type)>();
        await using (var cmd = new MySqlCommand(routinesSql, conn))
        {
            cmd.Parameters.AddWithValue("@db", dbName);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                routinesMeta.Add((reader.GetString(0), reader.GetString(1).ToUpperInvariant()));
            }
        }

        foreach (var (name, type) in routinesMeta)
        {
            try
            {
                await using var showCmd = new MySqlCommand($"SHOW CREATE {type} `{name}`;", conn);
                await using var r = await showCmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct) && !r.IsDBNull(2))
                {
                    list.Add(new ProgrammableObject
                    {
                        SchemaName = "dbo",
                        Name = name,
                        ObjectType = type,
                        Definition = r.GetString(2)
                    });
                }
            }
            catch { }
        }

        const string trgSql = """
            SELECT TRIGGER_NAME, EVENT_MANIPULATION, ACTION_TIMING, EVENT_OBJECT_TABLE, ACTION_STATEMENT
            FROM information_schema.TRIGGERS
            WHERE TRIGGER_SCHEMA = @db
            ORDER BY TRIGGER_NAME;
            """;

        await using (var cmd = new MySqlCommand(trgSql, conn))
        {
            cmd.Parameters.AddWithValue("@db", dbName);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var trgName = reader.GetString(0);
                var ev = reader.GetString(1);
                var timing = reader.GetString(2);
                var tbl = reader.GetString(3);
                var body = reader.GetString(4);

                list.Add(new ProgrammableObject
                {
                    SchemaName = "dbo",
                    Name = trgName,
                    ObjectType = "TRIGGER",
                    Definition = $"CREATE TRIGGER `{trgName}` {timing} {ev} ON `{tbl}` FOR EACH ROW\n{body}"
                });
            }
        }

        return list;
    }
}
