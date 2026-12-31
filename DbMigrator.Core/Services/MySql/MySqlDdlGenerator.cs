using System.Text;
using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.Postgres;

namespace DbMigrator.Core.Services.MySql;

public class MySqlDdlGenerator : IDdlGenerator
{
    private readonly MySqlTypeMapper _mapper = new();
    private readonly TSqlToPostgresTranslator _exprHelper = new();

    public string FormatTableName(TableMetadata table, MigrationOptions options, HashSet<string>? usedNames = null)
    {
        var rawName = table.SchemaName.Equals("dbo", StringComparison.OrdinalIgnoreCase)
            ? table.TableName
            : $"{table.SchemaName}_{table.TableName}";

        var formatted = _mapper.FormatIdentifier(rawName, options);

        if (usedNames != null && !usedNames.Add(formatted))
        {
            int suffix = 2;
            string candidate;
            do
            {
                candidate = _mapper.FormatIdentifier($"{rawName}_{suffix++}", options);
            } while (!usedNames.Add(candidate));
            return candidate;
        }

        return formatted;
    }

    public string GeneratePreDataScript(IEnumerable<TableMetadata> tables, MigrationOptions options)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- ==========================================");
        sb.AppendLine("-- ФАЗА 1 (MySQL): Таблицы и Primary Keys");
        sb.AppendLine("-- ==========================================");
        sb.AppendLine();

        var usedTableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var table in tables)
        {
            var fullTableName = FormatTableName(table, options, usedTableNames);

            if (options.DropTablesIfExists)
            {
                sb.AppendLine($"DROP TABLE IF EXISTS {fullTableName};");
            }

            // Собираем все колонки, участвующие в PK, индексах или FK (чтобы не назначить им LONGTEXT)
            var indexedCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var idx in table.Indexes)
                foreach (var c in idx.Columns) indexedCols.Add(c);
            foreach (var fk in table.ForeignKeys)
                indexedCols.Add(fk.ColumnName);

            sb.AppendLine($"CREATE TABLE {fullTableName} (");
            var lines = new List<string>();
            ColumnMetadata? autoIncCol = null;

            foreach (var col in table.Columns.OrderBy(c => c.OrdinalPosition))
            {
                var colName = _mapper.FormatIdentifier(col.Name, options);
                bool isKeyCol = indexedCols.Contains(col.Name);
                var mySqlType = _mapper.MapColumnType(col, isKeyCol);

                if (col.IsComputed && !string.IsNullOrWhiteSpace(col.ComputedDefinition))
                {
                    var expr = TranslateComputedForMySql(col.ComputedDefinition, options);
                    lines.Add($"    {colName} {mySqlType} GENERATED ALWAYS AS ({expr}) STORED");
                    continue;
                }

                var colDef = new StringBuilder($"    {colName} {mySqlType}");
                colDef.Append(col.IsNullable ? " NULL" : " NOT NULL");

                if (col.IsIdentity)
                {
                    colDef.Append(" AUTO_INCREMENT");
                    autoIncCol = col;
                }
                else if (!string.IsNullOrWhiteSpace(col.DefaultDefinition))
                {
                    var defVal = ConvertDefaultExpression(col.DefaultDefinition, mySqlType);
                    if (defVal != null)
                    {
                        colDef.Append($" DEFAULT {defVal}");
                    }
                }

                lines.Add(colDef.ToString());
            }

            var pk = table.Indexes.FirstOrDefault(i => i.IsPrimaryKey);
            if (pk != null && pk.Columns.Count > 0)
            {
                var pkCols = string.Join(", ", pk.Columns.Select(c => _mapper.FormatIdentifier(c, options)));
                lines.Add($"    PRIMARY KEY ({pkCols})");
            }
            else if (autoIncCol != null)
            {
                // В MySQL AUTO_INCREMENT колонка обязательно должна быть ключом
                var aiColName = _mapper.FormatIdentifier(autoIncCol.Name, options);
                lines.Add($"    KEY `ix_auto_{autoIncCol.Name}` ({aiColName})");
            }

            sb.AppendLine(string.Join(",\n", lines));

            var seedSuffix = autoIncCol != null && autoIncCol.IdentitySeed > 1
                ? $" AUTO_INCREMENT={autoIncCol.IdentitySeed}"
                : "";

            sb.AppendLine($") ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci{seedSuffix};");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public string GeneratePostDataScript(IEnumerable<TableMetadata> tables, MigrationOptions options)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- ==========================================");
        sb.AppendLine("-- ФАЗА 2 (MySQL): Индексы и внешние ключи");
        sb.AppendLine("-- ==========================================");
        sb.AppendLine();

        var tableList = tables.ToList();
        var tableLookup = tableList.ToDictionary(
            t => $"{t.SchemaName}.{t.TableName}",
            t => t,
            StringComparer.OrdinalIgnoreCase);

        // 1. Вторичные индексы
        foreach (var table in tableList)
        {
            var fullTableName = FormatTableName(table, options);

            foreach (var idx in table.Indexes.Where(i => !i.IsPrimaryKey))
            {
                var unique = idx.IsUnique ? "UNIQUE " : "";
                // В MySQL имена индексов должны быть уникальны в пределах таблицы (добавляем имя таблицы во избежание дублей)
                var idxName = _mapper.FormatIdentifier($"{table.TableName}_{idx.IndexName}", options);
                var cols = string.Join(", ", idx.Columns.Select(c => _mapper.FormatIdentifier(c, options)));

                sb.AppendLine($"CREATE {unique}INDEX {idxName} ON {fullTableName} ({cols});");
            }
        }

        sb.AppendLine();

        // 2. Внешние ключи
        foreach (var table in tableList)
        {
            var fullTableName = FormatTableName(table, options);
            var fkGroups = table.ForeignKeys.GroupBy(fk => fk.ConstraintName);

            foreach (var group in fkGroups)
            {
                var first = group.First();
                var fkName = _mapper.FormatIdentifier($"{table.TableName}_{first.ConstraintName}", options);
                var srcCols = string.Join(", ", group.Select(g => _mapper.FormatIdentifier(g.ColumnName, options)));

                var refKey = $"{first.ReferencedSchema}.{first.ReferencedTable}";
                var refTableFormatted = tableLookup.TryGetValue(refKey, out var refTblMeta)
                    ? FormatTableName(refTblMeta, options)
                    : _mapper.FormatIdentifier(
                        first.ReferencedSchema.Equals("dbo", StringComparison.OrdinalIgnoreCase)
                            ? first.ReferencedTable
                            : $"{first.ReferencedSchema}_{first.ReferencedTable}",
                        options);

                var refCols = string.Join(", ", group.Select(g => _mapper.FormatIdentifier(g.ReferencedColumn, options)));

                var onDelete = first.DeleteAction.ToUpperInvariant() switch
                {
                    "CASCADE" => " ON DELETE CASCADE",
                    "SET_NULL" => " ON DELETE SET NULL",
                    _ => " ON DELETE NO ACTION"
                };

                sb.AppendLine($"ALTER TABLE {fullTableName} ADD CONSTRAINT {fkName} " +
                              $"FOREIGN KEY ({srcCols}) REFERENCES {refTableFormatted} ({refCols}){onDelete};");
            }
        }

        return sb.ToString();
    }

    private string TranslateComputedForMySql(string tsqlExpr, MigrationOptions options)
    {
        // Используем транслятор выражений и меняем двойные кавычки "..." на обратные `...`
        var pgStyle = _exprHelper.TranslateStandaloneExpression(tsqlExpr, options);
        return pgStyle.Replace("\"", "`");
    }

    private static string? ConvertDefaultExpression(string sqlDefault, string mySqlType)
    {
        var clean = sqlDefault.Trim();
        while (clean.StartsWith('(') && clean.EndsWith(')'))
        {
            clean = clean[1..^1].Trim();
        }

        if (clean.Equals("getdate()", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("sysdatetime()", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("getutcdate()", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("sysutcdatetime()", StringComparison.OrdinalIgnoreCase))
        {
            return mySqlType.StartsWith("DATETIME") ? "CURRENT_TIMESTAMP(3)" : "CURRENT_TIMESTAMP";
        }

        if (clean.Equals("newid()", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("newsequentialid()", StringComparison.OrdinalIgnoreCase))
        {
            return "(UUID())";
        }

        if (mySqlType == "TINYINT(1)")
        {
            if (clean == "1" || clean.Equals("true", StringComparison.OrdinalIgnoreCase)) return "1";
            if (clean == "0" || clean.Equals("false", StringComparison.OrdinalIgnoreCase)) return "0";
        }

        if (decimal.TryParse(clean, out _))
            return clean;

        if (clean.StartsWith("N'", StringComparison.OrdinalIgnoreCase) && clean.EndsWith('\''))
            return clean[1..];

        if (clean.StartsWith('\'') && clean.EndsWith('\''))
            return clean;

        return null;
    }
}
