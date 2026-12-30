using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using Npgsql;

namespace DbMigrator.Core.Services.Postgres;

public class PostgresSchemaReader : ISchemaReader
{
    public async Task TestConnectionAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
    }

    public async Task<DatabaseSchema> ReadSchemaAsync(string connectionString, CancellationToken ct = default)
    {
        var schema = new DatabaseSchema();

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        schema.Tables = await ReadTablesAsync(conn, ct);

        foreach (var table in schema.Tables)
        {
            table.Columns = await ReadColumnsAsync(conn, table.SchemaName, table.TableName, ct);
            table.Indexes = await ReadIndexesAsync(conn, table.SchemaName, table.TableName, ct);
            table.ForeignKeys = await ReadForeignKeysAsync(conn, table.SchemaName, table.TableName, ct);
        }

        schema.ProgrammableObjects = await ReadProgrammableObjectsAsync(conn, ct);

        return schema;
    }

    private async Task<List<TableMetadata>> ReadTablesAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        const string sql = """
            SELECT 
                n.nspname AS schema_name,
                c.relname AS table_name,
                GREATEST(c.reltuples::bigint, 0) AS row_estimate
            FROM pg_class c
            INNER JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind = 'r'
              AND n.nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast')
            ORDER BY n.nspname, c.relname;
            """;

        var list = new List<TableMetadata>();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            list.Add(new TableMetadata
            {
                SchemaName = reader.GetString(0),
                TableName = reader.GetString(1),
                EstimatedRowCount = reader.GetInt64(2)
            });
        }

        return list;
    }

    private async Task<List<ColumnMetadata>> ReadColumnsAsync(NpgsqlConnection conn, string schemaName, string tableName, CancellationToken ct)
    {
        const string sql = """
            SELECT 
                c.column_name,
                c.ordinal_position,
                c.udt_name,
                COALESCE(c.character_maximum_length, 0) AS max_length,
                COALESCE(c.numeric_precision, 0) AS numeric_precision,
                COALESCE(c.numeric_scale, 0) AS numeric_scale,
                (c.is_nullable = 'YES') AS is_nullable,
                COALESCE(c.is_identity = 'YES' OR c.column_default LIKE 'nextval(%', false) AS is_identity,
                COALESCE(c.identity_start::bigint, 1) AS identity_seed,
                COALESCE(c.identity_increment::bigint, 1) AS identity_increment,
                c.column_default,
                (c.is_generated = 'ALWAYS') AS is_computed,
                c.generation_expression
            FROM information_schema.columns c
            WHERE c.table_schema = @schema AND c.table_name = @table
            ORDER BY c.ordinal_position;
            """;

        var list = new List<ColumnMetadata>();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("schema", schemaName);
        cmd.Parameters.AddWithValue("table", tableName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            bool isIdentity = reader.GetBoolean(7);
            bool isComputed = reader.GetBoolean(11);
            string? defaultDef = reader.IsDBNull(10) ? null : reader.GetString(10);

            if (isIdentity && defaultDef != null && defaultDef.StartsWith("nextval(", StringComparison.OrdinalIgnoreCase))
            {
                defaultDef = null;
            }

            list.Add(new ColumnMetadata
            {
                Name = reader.GetString(0),
                OrdinalPosition = reader.GetInt32(1),
                SqlDataType = reader.GetString(2).ToLowerInvariant(),
                MaxLength = reader.GetInt32(3),
                Precision = (byte)reader.GetInt32(4),
                Scale = (byte)reader.GetInt32(5),
                IsNullable = reader.GetBoolean(6),
                IsIdentity = isIdentity,
                IdentitySeed = reader.GetInt64(8),
                IdentityIncrement = reader.GetInt64(9),
                DefaultDefinition = defaultDef,
                IsComputed = isComputed,
                ComputedDefinition = reader.IsDBNull(12) ? null : reader.GetString(12)
            });
        }

        return list;
    }
    private async Task<List<IndexMetadata>> ReadIndexesAsync(NpgsqlConnection conn, string schemaName, string tableName, CancellationToken ct)
    {
        const string sql = """
            SELECT
                i.relname AS index_name,
                ix.indisunique AS is_unique,
                ix.indisprimary AS is_primary,
                a.attname AS column_name
            FROM pg_class t
            INNER JOIN pg_namespace n ON n.oid = t.relnamespace
            INNER JOIN pg_index ix ON t.oid = ix.indrelid
            INNER JOIN pg_class i ON i.oid = ix.indexrelid
            INNER JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord) ON true
            INNER JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
            WHERE n.nspname = @schema AND t.relname = @table
            ORDER BY i.relname, k.ord;
            """;

        var map = new Dictionary<string, IndexMetadata>();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("schema", schemaName);
        cmd.Parameters.AddWithValue("table", tableName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var idxName = reader.GetString(0);
            if (!map.TryGetValue(idxName, out var idx))
            {
                idx = new IndexMetadata
                {
                    IndexName = idxName,
                    IsUnique = reader.GetBoolean(1),
                    IsPrimaryKey = reader.GetBoolean(2)
                };
                map[idxName] = idx;
            }
            idx.Columns.Add(reader.GetString(3));
        }

        return map.Values.ToList();
    }

    private async Task<List<ForeignKeyMetadata>> ReadForeignKeysAsync(NpgsqlConnection conn, string schemaName, string tableName, CancellationToken ct)
    {
        const string sql = """
            SELECT
                con.conname AS constraint_name,
                att1.attname AS column_name,
                ns2.nspname AS ref_schema,
                cl2.relname AS ref_table,
                att2.attname AS ref_column,
                CASE con.confdeltype
                    WHEN 'c' THEN 'CASCADE'
                    WHEN 'n' THEN 'SET_NULL'
                    WHEN 'd' THEN 'SET_DEFAULT'
                    ELSE 'NO_ACTION'
                END AS delete_action,
                CASE con.confupdtype
                    WHEN 'c' THEN 'CASCADE'
                    WHEN 'n' THEN 'SET_NULL'
                    WHEN 'd' THEN 'SET_DEFAULT'
                    ELSE 'NO_ACTION'
                END AS update_action
            FROM pg_constraint con
            INNER JOIN pg_class cl1 ON cl1.oid = con.conrelid
            INNER JOIN pg_namespace ns1 ON ns1.oid = cl1.relnamespace
            INNER JOIN pg_class cl2 ON cl2.oid = con.confrelid
            INNER JOIN pg_namespace ns2 ON ns2.oid = cl2.relnamespace
            INNER JOIN LATERAL unnest(con.conkey, con.confkey) WITH ORDINALITY AS cols(col1, col2, ord) ON true
            INNER JOIN pg_attribute att1 ON att1.attrelid = cl1.oid AND att1.attnum = cols.col1
            INNER JOIN pg_attribute att2 ON att2.attrelid = cl2.oid AND att2.attnum = cols.col2
            WHERE con.contype = 'f' AND ns1.nspname = @schema AND cl1.relname = @table
            ORDER BY con.conname, cols.ord;
            """;

        var list = new List<ForeignKeyMetadata>();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("schema", schemaName);
        cmd.Parameters.AddWithValue("table", tableName);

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

    private async Task<List<ProgrammableObject>> ReadProgrammableObjectsAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var list = new List<ProgrammableObject>();

        // 1. Views
        const string viewsSql = """
            SELECT table_schema, table_name, view_definition
            FROM information_schema.views
            WHERE table_schema NOT IN ('pg_catalog', 'information_schema')
            ORDER BY table_schema, table_name;
            """;

        await using (var cmd = new NpgsqlCommand(viewsSql, conn))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(2)) continue;
                var sch = reader.GetString(0);
                var tbl = reader.GetString(1);
                var def = reader.GetString(2);

                list.Add(new ProgrammableObject
                {
                    SchemaName = sch,
                    Name = tbl,
                    ObjectType = "VIEW",
                    Definition = $"CREATE VIEW \"{sch}\".\"{tbl}\" AS\n{def}"
                });
            }
        }

        // 2. Functions & Procedures
        const string funcsSql = """
            SELECT 
                n.nspname,
                p.proname,
                CASE p.prokind WHEN 'p' THEN 'PROCEDURE' ELSE 'FUNCTION' END AS obj_type,
                pg_get_functiondef(p.oid) AS definition
            FROM pg_proc p
            INNER JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname NOT IN ('pg_catalog', 'information_schema')
              AND p.prokind IN ('f', 'p')
            ORDER BY obj_type, n.nspname, p.proname;
            """;

        await using (var cmd = new NpgsqlCommand(funcsSql, conn))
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

        // 3. Triggers
        const string triggersSql = """
            SELECT 
                n.nspname,
                t.tgname,
                pg_get_triggerdef(t.oid) AS definition
            FROM pg_trigger t
            INNER JOIN pg_class c ON c.oid = t.tgrelid
            INNER JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE NOT t.tgisinternal
              AND n.nspname NOT IN ('pg_catalog', 'information_schema')
            ORDER BY n.nspname, t.tgname;
            """;

        await using (var cmd = new NpgsqlCommand(triggersSql, conn))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(2)) continue;
                list.Add(new ProgrammableObject
                {
                    SchemaName = reader.GetString(0),
                    Name = reader.GetString(1),
                    ObjectType = "TRIGGER",
                    Definition = reader.GetString(2)
                });
            }
        }

        return list;
    }
}
