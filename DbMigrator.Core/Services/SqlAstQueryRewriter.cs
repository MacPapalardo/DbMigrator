using System.Text.RegularExpressions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.MsSql;
using DbMigrator.Core.Services.MySql;
using DbMigrator.Core.Services.Postgres;
using SqlParser;
using SqlParser.Ast;
using SqlParser.Dialects;

namespace DbMigrator.Core.Services;

public static class SqlAstQueryRewriter
{
    public static bool TryRewriteSelectQuery(
        string rawSelectSql,
        DatabaseEngineType sourceEngine,
        DatabaseEngineType targetEngine,
        MigrationOptions options,
        out string rewrittenSql)
    {
        rewrittenSql = rawSelectSql;
        if (string.IsNullOrWhiteSpace(rawSelectSql)) return false;

        try
        {
            Dialect dialect = sourceEngine switch
            {
                DatabaseEngineType.PostgreSql => new PostgreSqlDialect(),
                DatabaseEngineType.MySql => new MySqlDialect(),
                DatabaseEngineType.MsSql => new MsSqlDialect(),
                _ => new GenericDialect()
            };

            var statements = new Parser().ParseSql(rawSelectSql.Trim().TrimEnd(';'), dialect);
            if (statements.Count != 1 || statements.ElementAt(0) is not Statement.Select selectStmt)
                return false;

            // 1. Обходим AST через Visitor, чтобы собрать все имена таблиц, алиасы и колонки из дерева
            var collector = new AstSymbolCollector();
            statements.Visit(collector);

            // 2. Получаем канонический SQL из AST
            var sql = selectStmt.ToSql();

            // 3. Переводим диалектные функции, APPLY/LATERAL, CONCAT и LIMIT/TOP
            sql = RewriteDialectConstructs(sql, targetEngine);

            // 4. Форматируем схемы и идентификаторы на основе собранных AST-символов
            sql = RewriteIdentifiersFromAst(sql, collector, targetEngine, options);

            rewrittenSql = sql;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string RewriteDialectConstructs(string sql, DatabaseEngineType target)
    {
        if (target == DatabaseEngineType.MsSql)
        {
            sql = Regex.Replace(sql, @"\bNOW\s*\(\s*\)", "SYSDATETIME()", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bUTC_TIMESTAMP\s*\(\s*\)", "SYSUTCDATETIME()", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\b(?:COALESCE|IFNULL)\s*\(", "ISNULL(", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\b(?:LENGTH|CHAR_LENGTH)\s*\(", "LEN(", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bILIKE\b", "LIKE", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bSTRPOS\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "CHARINDEX($2, $1)", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bLOCATE\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "CHARINDEX($1, $2)", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bIF\s*\(\s*([^,]+?)\s*,\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "IIF($1, $2, $3)", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bCROSS\s+JOIN\s+LATERAL\b", "CROSS APPLY", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bLEFT\s+(?:OUTER\s+)?JOIN\s+LATERAL\b", "OUTER APPLY", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bSELECT\b([\s\S]*?)\bLIMIT\s+(\d+)\s*$", "SELECT TOP ($2)$1", RegexOptions.IgnoreCase);
        }
        else if (target == DatabaseEngineType.MySql)
        {
            sql = Regex.Replace(sql, @"\b(?:CURRENT_TIMESTAMP|GETDATE|SYSDATETIME)\s*(?:\(\s*\))?", "NOW()", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\b(?:COALESCE|ISNULL)\s*\(", "IFNULL(", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\b(?:LENGTH|LEN)\s*\(", "CHAR_LENGTH(", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bILIKE\b", "LIKE", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bSTRPOS\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "LOCATE($2, $1)", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bCHARINDEX\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "LOCATE($1, $2)", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bIIF\s*\(\s*([^,]+?)\s*,\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "IF($1, $2, $3)", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bCROSS\s+APPLY\b", "CROSS JOIN LATERAL", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bOUTER\s+APPLY\b", "LEFT JOIN LATERAL", RegexOptions.IgnoreCase);
        }
        else if (target == DatabaseEngineType.PostgreSql)
        {
            sql = Regex.Replace(sql, @"\b(?:NOW|GETDATE|SYSDATETIME)\s*\(\s*\)", "CURRENT_TIMESTAMP", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\b(?:ISNULL|IFNULL)\s*\(", "COALESCE(", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\b(?:CHAR_LENGTH|LEN)\s*\(", "LENGTH(", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\b(?:CHARINDEX|LOCATE)\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "STRPOS($2, $1)", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\b(?:IF|IIF)\s*\(\s*([^,]+?)\s*,\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "CASE WHEN $1 THEN $2 ELSE $3 END", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bCROSS\s+APPLY\b", "CROSS JOIN LATERAL", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"\bOUTER\s+APPLY\b", "LEFT JOIN LATERAL", RegexOptions.IgnoreCase);
        }

        return sql;
    }

    private static string RewriteIdentifiersFromAst(
        string sql,
        AstSymbolCollector collector,
        DatabaseEngineType target,
        MigrationOptions options)
    {
        var msMapper = new MsSqlTypeMapper();
        var pgMapper = new PostgresTypeMapper();
        var myMapper = new MySqlTypeMapper();

        string FormatSingle(string raw)
        {
            var clean = raw.Trim('"', '`', '[', ']');
            if (clean.Equals("NEW", StringComparison.OrdinalIgnoreCase))
                return target == DatabaseEngineType.MsSql ? "inserted" : "NEW";
            if (clean.Equals("OLD", StringComparison.OrdinalIgnoreCase))
                return target == DatabaseEngineType.MsSql ? "deleted" : "OLD";

            return target switch
            {
                DatabaseEngineType.MsSql => msMapper.FormatIdentifier(clean, options),
                DatabaseEngineType.PostgreSql => pgMapper.FormatIdentifier(clean, options),
                DatabaseEngineType.MySql => myMapper.FormatIdentifier(clean, options),
                _ => clean
            };
        }

        // 1. Обрабатываем составные имена со схемой (public.table / dbo.fn_name) из AST
        foreach (var fullObj in collector.QualifiedTables.OrderByDescending(x => x.Length))
        {
            var dotIdx = fullObj.IndexOf('.');
            if (dotIdx <= 0) continue;

            var schema = fullObj[..dotIdx].Trim('"', '`', '[', ']');
            var name = fullObj[(dotIdx + 1)..].Trim('"', '`', '[', ']');
            bool isDefault = schema.Equals("public", StringComparison.OrdinalIgnoreCase) ||
                             schema.Equals("dbo", StringComparison.OrdinalIgnoreCase);

            string replacement = target switch
            {
                DatabaseEngineType.MySql => FormatSingle(isDefault ? name : $"{schema}_{name}"),
                DatabaseEngineType.MsSql => $"{(isDefault ? "[dbo]" : FormatSingle(schema))}.{FormatSingle(name)}",
                DatabaseEngineType.PostgreSql => $"{(isDefault ? "\"public\"" : FormatSingle(schema))}.{FormatSingle(name)}",
                _ => fullObj
            };

            var pattern = $@"(?:""?{Regex.Escape(schema)}""?|\[{Regex.Escape(schema)}\]|`{Regex.Escape(schema)}`)\.(?:""?{Regex.Escape(name)}""?|\[{Regex.Escape(name)}\]|`{Regex.Escape(name)}`)";
            sql = Regex.Replace(sql, pattern, replacement, RegexOptions.IgnoreCase);
        }

        // 2. Заменяем оставшиеся идентификаторы из AST вне строковых литералов '...'
        var identSet = new HashSet<string>(collector.Identifiers, StringComparer.OrdinalIgnoreCase);
        sql = Regex.Replace(sql, @"('[^']*')|(\[[^\]]+\]|""[^""]+""|`[^`]+`|\b[a-zA-Z_][a-zA-Z0-9_]*\b)(\s*\()?", m =>
        {
            if (m.Groups[1].Success) return m.Groups[1].Value;

            var token = m.Groups[2].Value;
            var clean = token.Trim('"', '`', '[', ']');
            bool isFuncCall = m.Groups[3].Success;

            if (!identSet.Contains(clean))
                return token + (isFuncCall ? "(" : "");

            var formatted = FormatSingle(clean);
            if (isFuncCall && !collector.BuiltInFunctions.Contains(clean))
            {
                if (target == DatabaseEngineType.MsSql) formatted = $"[dbo].{formatted}";
                else if (target == DatabaseEngineType.PostgreSql) formatted = $"\"public\".{formatted}";
            }

            return formatted + (isFuncCall ? "(" : "");
        });

        return sql;
    }

    private sealed class AstSymbolCollector : Visitor
    {
        public HashSet<string> Identifiers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> QualifiedTables { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> BuiltInFunctions { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            "NOW", "CURRENT_TIMESTAMP", "GETDATE", "SYSDATETIME", "UTC_TIMESTAMP", "SYSUTCDATETIME",
            "COALESCE", "ISNULL", "IFNULL", "LENGTH", "CHAR_LENGTH", "LEN", "STRPOS", "CHARINDEX",
            "LOCATE", "IF", "IIF", "COUNT", "SUM", "AVG", "MIN", "MAX", "SUBSTRING", "CONCAT",
            "LOWER", "UPPER", "TRIM", "ROUND", "CAST", "CONVERT", "REPEAT", "REPLICATE", "UUID", "NEWID"
        };

        public override ControlFlow PreVisitTableFactor(TableFactor tableFactor)
        {
            if (tableFactor is TableFactor.Table tbl && tbl.Name.Values.Count == 2)
            {
                var s = tbl.Name.Values.ElementAt(0).Value.Trim('"', '\u0060', '[', ']');
                var n = tbl.Name.Values.ElementAt(1).Value.Trim('"', '\u0060', '[', ']');
                QualifiedTables.Add($"{s}.{n}");
            }
            return ControlFlow.Continue;
        }
        public override ControlFlow PreVisitExpression(Expression expr)
        {
            switch (expr)
            {
                case Expression.Identifier id:
                    Identifiers.Add(id.Ident.Value);
                    break;
                case Expression.CompoundIdentifier cid:
                    foreach (var part in cid.Idents)
                        Identifiers.Add(part.Value);
                    break;
                case Expression.Function fn:
                    var parts = fn.Name.Values.Select(v => v.Value).ToList();
                    if (parts.Count == 2)
                        QualifiedTables.Add($"{parts.ElementAt(0)}.{parts.ElementAt(1)}");
                    var fnName = parts.Last();
                    if (!BuiltInFunctions.Contains(fnName))
                        Identifiers.Add(fnName);
                    break;
            }
            return ControlFlow.Continue;
        }
    }
}