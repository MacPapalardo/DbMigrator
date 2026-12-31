using System.Text;
using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;

namespace DbMigrator.Core.Services.MsSql;

public class MsSqlDdlGenerator : IDdlGenerator
{
    private readonly MsSqlTypeMapper _mapper = new();

    public string GeneratePreDataScript(IEnumerable<TableMetadata> tables, MigrationOptions options)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- ==========================================");
        sb.AppendLine("-- ФАЗА 1 (MS SQL): Схемы, таблицы и PK");
        sb.AppendLine("-- ==========================================");
        sb.AppendLine();

        var schemas = tables
            .Select(t => t.SchemaName.Equals("public", StringComparison.OrdinalIgnoreCase) ? "dbo" : t.SchemaName)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var rawSchema in schemas)
        {
            if (rawSchema.Equals("dbo", StringComparison.OrdinalIgnoreCase)) continue;
            var formatted = _mapper.FormatIdentifier(rawSchema, options);
            sb.AppendLine($"IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = N'{rawSchema.Replace("'", "''")}')");
            sb.AppendLine($"    EXEC('CREATE SCHEMA {formatted}');");
        }
        sb.AppendLine();

        foreach (var table in tables)
        {
            var schemaName = _mapper.FormatSchema(table.SchemaName, options);
            var tableName = _mapper.FormatIdentifier(table.TableName, options);
            var fullTableName = $"{schemaName}.{tableName}";

            if (options.DropTablesIfExists)
            {
                sb.AppendLine($"DROP TABLE IF EXISTS {fullTableName};");
            }

            // Собираем все колонки, участвующие в PK, индексах или FK (в MS SQL их нельзя делать NVARCHAR(MAX))
            var indexedCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var idx in table.Indexes)
                foreach (var c in idx.Columns) indexedCols.Add(c);
            foreach (var fk in table.ForeignKeys)
                indexedCols.Add(fk.ColumnName);

            sb.AppendLine($"CREATE TABLE {fullTableName} (");
            var lines = new List<string>();

            foreach (var col in table.Columns.OrderBy(c => c.OrdinalPosition))
            {
                var colName = _mapper.FormatIdentifier(col.Name, options);

                if (col.IsComputed && !string.IsNullOrWhiteSpace(col.ComputedDefinition))
                {
                    var cleanExpr = CleanPostgresExpression(col.ComputedDefinition, options);
                    lines.Add($"    {colName} AS ({cleanExpr}) PERSISTED");
                    continue;
                }

                var msType = _mapper.MapColumnType(col);
                if (indexedCols.Contains(col.Name) && msType.Equals("NVARCHAR(MAX)", StringComparison.OrdinalIgnoreCase))
                {
                    msType = "NVARCHAR(450)";
                }

                var colDef = new StringBuilder($"    {colName} {msType}");

                if (col.IsIdentity)
                {
                    if (msType is not ("INT" or "BIGINT" or "SMALLINT" or "TINYINT"))
                        msType = "BIGINT";

                    colDef = new StringBuilder($"    {colName} {msType} IDENTITY({col.IdentitySeed},{col.IdentityIncrement}) NOT NULL");
                }
                else
                {
                    colDef.Append(col.IsNullable ? " NULL" : " NOT NULL");

                    if (!string.IsNullOrWhiteSpace(col.DefaultDefinition))
                    {
                        var msDefault = ConvertDefaultExpression(col.DefaultDefinition, msType);
                        if (msDefault != null)
                        {
                            colDef.Append($" DEFAULT ({msDefault})");
                        }
                    }
                }

                lines.Add(colDef.ToString());
            }

            var pk = table.Indexes.FirstOrDefault(i => i.IsPrimaryKey);
            if (pk != null && pk.Columns.Count > 0)
            {
                var pkName = _mapper.FormatIdentifier($"{table.TableName}_{pk.IndexName}", options);
                var pkCols = string.Join(", ", pk.Columns.Select(c => _mapper.FormatIdentifier(c, options)));
                lines.Add($"    CONSTRAINT {pkName} PRIMARY KEY ({pkCols})");
            }

            sb.AppendLine(string.Join(",\n", lines));
            sb.AppendLine(");");
            sb.AppendLine();
        }

        return sb.ToString();
    }


    public string GeneratePostDataScript(IEnumerable<TableMetadata> tables, MigrationOptions options)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- ==========================================");
        sb.AppendLine("-- ФАЗА 2 (MS SQL): Индексы и внешние ключи");
        sb.AppendLine("-- ==========================================");
        sb.AppendLine();

        var tableList = tables.ToList();

        // 1. Вторичные индексы
        foreach (var table in tableList)
        {
            var schemaName = _mapper.FormatSchema(table.SchemaName, options);
            var tableName = _mapper.FormatIdentifier(table.TableName, options);
            var fullTableName = $"{schemaName}.{tableName}";

            foreach (var idx in table.Indexes.Where(i => !i.IsPrimaryKey))
            {
                var unique = idx.IsUnique ? "UNIQUE " : "";
                var idxName = _mapper.FormatIdentifier(idx.IndexName, options);
                var cols = string.Join(", ", idx.Columns.Select(c => _mapper.FormatIdentifier(c, options)));

                sb.AppendLine($"CREATE {unique}INDEX {idxName} ON {fullTableName} ({cols});");
            }
        }

        sb.AppendLine();

        // 2. Внешние ключи
        foreach (var table in tableList)
        {
            var schemaName = _mapper.FormatSchema(table.SchemaName, options);
            var tableName = _mapper.FormatIdentifier(table.TableName, options);
            var fullTableName = $"{schemaName}.{tableName}";

            var fkGroups = table.ForeignKeys.GroupBy(fk => fk.ConstraintName);

            foreach (var group in fkGroups)
            {
                var first = group.First();
                var fkName = _mapper.FormatIdentifier(first.ConstraintName, options);
                var srcCols = string.Join(", ", group.Select(g => _mapper.FormatIdentifier(g.ColumnName, options)));

                var refSchema = _mapper.FormatSchema(first.ReferencedSchema, options);
                var refTable = _mapper.FormatIdentifier(first.ReferencedTable, options);
                var refCols = string.Join(", ", group.Select(g => _mapper.FormatIdentifier(g.ReferencedColumn, options)));

                var onDelete = first.DeleteAction.ToUpperInvariant() switch
                {
                    "CASCADE" => " ON DELETE CASCADE",
                    "SET_NULL" => " ON DELETE SET NULL",
                    "SET_DEFAULT" => " ON DELETE SET DEFAULT",
                    _ => ""
                };

                sb.AppendLine($"ALTER TABLE {fullTableName} ADD CONSTRAINT {fkName} " +
                              $"FOREIGN KEY ({srcCols}) REFERENCES {refSchema}.{refTable} ({refCols}){onDelete};");
            }
        }

        return sb.ToString();
    }

    private string CleanPostgresExpression(string expr, MigrationOptions options)
    {
        // 1. Убираем приведения типов PostgreSQL (::numeric, ::character varying и т.д.)
        var clean = System.Text.RegularExpressions.Regex.Replace(
            expr,
            @"::[a-zA-Z0-9_]+(?:\s+varying)?(?:\s*\([^)]*\))?",
            "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // 2. Переводим имена колонок в обратных кавычках MySQL `price` -> [Price]
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"`([^`]+)`", m =>
            _mapper.FormatIdentifier(m.Groups[1].Value, options));

        // 3. Переводим имена колонок в двойных кавычках PostgreSQL "price" -> [Price]
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"""([^""]+)""", m =>
            _mapper.FormatIdentifier(m.Groups[1].Value, options));

        return clean.Trim();
    }

    private static string? ConvertDefaultExpression(string pgDefault, string msType)
    {
        // Убираем все приведения типов PostgreSQL вроде 'abc'::character varying или ((0)::numeric)
        var clean = System.Text.RegularExpressions.Regex.Replace(
            pgDefault.Trim(),
            @"::[a-zA-Z0-9_]+(?:\s+varying)?(?:\s*\([^)]*\))?",
            "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();

        while (clean.StartsWith('(') && clean.EndsWith(')'))
        {
            clean = clean[1..^1].Trim();
        }

        if (clean.Equals("NULL", StringComparison.OrdinalIgnoreCase))
            return null;

        if (clean.Equals("CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("now()", StringComparison.OrdinalIgnoreCase))
        {
            return "SYSDATETIME()";
        }

        if (clean.Equals("gen_random_uuid()", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("uuid_generate_v4()", StringComparison.OrdinalIgnoreCase))
        {
            return "NEWID()";
        }

        if (msType == "BIT")
        {
            if (clean.Equals("true", StringComparison.OrdinalIgnoreCase) || clean == "1") return "1";
            if (clean.Equals("false", StringComparison.OrdinalIgnoreCase) || clean == "0") return "0";
        }

        if (decimal.TryParse(clean, out _))
            return clean;

        if (clean.StartsWith('\'') && clean.EndsWith('\''))
            return "N" + clean;

        return null;
    }
}