using System.Text;
using System.Text.RegularExpressions;
using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.Postgres;

namespace DbMigrator.Core.Services.MsSql;

public class MySqlToTSqlTranslator : IProgrammabilityTranslator
{
    private readonly MsSqlTypeMapper _mapper = new();

    private static readonly HashSet<string> SqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "IN", "IS", "NULL", "AS", "ON",
        "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "JOIN", "GROUP", "BY",
        "ORDER", "ASC", "DESC", "HAVING", "DISTINCT", "TOP", "UNION", "ALL", "CASE",
        "WHEN", "THEN", "ELSE", "END", "BETWEEN", "LIKE", "EXISTS", "CAST", "ISNULL",
        "LEN", "SYSDATETIME", "SYSUTCDATETIME", "NEWID", "COUNT", "SUM", "AVG", "MIN", "MAX",
        "IIF", "CHARINDEX", "REPLICATE", "SCOPE_IDENTITY", "DECLARE", "SET", "IF", "ELSE",
        "BEGIN", "WHILE", "RETURN", "RETURNS", "INTO", "INSERT", "VALUES", "UPDATE", "DELETE", "DROP"
    };

    public List<ConvertedProgrammableObject> ConvertBatch(IEnumerable<ProgrammableObject> objects, MigrationOptions options)
    {
        return objects.Select(o => ConvertSingle(o, options)).ToList();
    }

    public string FormatSqlDocument(IEnumerable<ConvertedProgrammableObject> items, string headerTitle)
    {
        var list = items.ToList();
        if (list.Count == 0) return $"-- {headerTitle}: объектов нет.";

        var sb = new StringBuilder();
        sb.AppendLine("-- ====================================================================");
        sb.AppendLine($"-- {headerTitle}");
        sb.AppendLine("-- ====================================================================");
        sb.AppendLine();

        foreach (var item in list)
        {
            sb.AppendLine($"-- [{item.ObjectType}] {item.OriginalName}");
            if (!string.IsNullOrEmpty(item.WarningMessage))
                sb.AppendLine($"-- ПРИЧИНА / ПРЕДУПРЕЖДЕНИЕ: {item.WarningMessage}");
            sb.AppendLine(item.PostgresSql);
            sb.AppendLine("GO");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private ConvertedProgrammableObject ConvertSingle(ProgrammableObject obj, MigrationOptions options)
    {
        var type = obj.ObjectType.ToUpperInvariant();
        if (type == "VIEW")
        {
            var msView = _mapper.FormatIdentifier(obj.Name, options);

            var asIdx = obj.Definition.IndexOf(" AS", StringComparison.OrdinalIgnoreCase);
            if (asIdx > 0)
            {
                var rawSelect = obj.Definition[(asIdx + 3)..].Trim().TrimEnd(';');
                if (SqlAstQueryRewriter.TryRewriteSelectQuery(
                        rawSelect,
                        DatabaseEngineType.MySql,
                        DatabaseEngineType.MsSql,
                        options,
                        out var astSelect))
                {
                    return new ConvertedProgrammableObject(
                        obj.Name,
                        "VIEW",
                        $"CREATE OR ALTER VIEW [dbo].{msView} AS\n{astSelect}",
                        true);
                }
            }

            // Резервный регулярный перевод
            var sql = Regex.Replace(obj.Definition,
                @"CREATE\s+(?:OR\s+REPLACE\s+)?VIEW\s+`?[^`\s]+`?\s+AS",
                $"CREATE OR ALTER VIEW [dbo].{msView} AS",
                RegexOptions.IgnoreCase);

            sql = TranslateMySqlExpressions(sql, options);
            sql = Regex.Replace(sql, @"\bSELECT\b([\s\S]*?)\bLIMIT\s+(\d+)\s*;?\s*$", "SELECT TOP ($2)$1", RegexOptions.IgnoreCase);
            sql = sql.Trim().TrimEnd(';');

            return new ConvertedProgrammableObject(obj.Name, "VIEW", sql, true);
        }

        if (type == "FUNCTION")
        {
            var m = Regex.Match(obj.Definition,
                @"CREATE\s+[\s\S]*?FUNCTION\s+`?(\w+)`?\s*\(([\s\S]*?)\)\s*RETURNS\s+([a-zA-Z0-9_]+(?:\s*\([^)]*\))?)",
                RegexOptions.IgnoreCase);

            var bodyIdx = obj.Definition.IndexOf("BEGIN", StringComparison.OrdinalIgnoreCase);
            if (!m.Success || bodyIdx < 0)
                return new ConvertedProgrammableObject(obj.Name, "FUNCTION", $"/*\n{obj.Definition}\n*/", false, "Не удалось разобрать функцию MySQL.");

            var msFunc = _mapper.FormatIdentifier(m.Groups[1].Value, options);
            var msParams = ParseMySqlParams(m.Groups[2].Value, options);
            var retType = MapMySqlType(m.Groups[3].Value.Trim());
            var body = TranslateRoutineBody(obj.Definition[(bodyIdx + 5)..], options);

            var sb = new StringBuilder();
            sb.AppendLine($"CREATE OR ALTER FUNCTION [dbo].{msFunc}({string.Join(", ", msParams)})");
            sb.AppendLine($"RETURNS {retType}");
            sb.AppendLine("AS");
            sb.AppendLine("BEGIN");
            sb.AppendLine(Indent(body));
            sb.AppendLine("END;");

            return new ConvertedProgrammableObject(obj.Name, "FUNCTION", sb.ToString(), true);
        }

        if (type == "PROCEDURE")
        {
            // Ищем заголовок PROCEDURE `name`( ... ) до начала тела (DETERMINISTIC / COMMENT / SQL SECURITY / BEGIN)
            var m = Regex.Match(obj.Definition,
                @"CREATE\s+[\s\S]*?PROCEDURE\s+`?(\w+)`?\s*\(([\s\S]*?)\)\s*(?:COMMENT|LANGUAGE|DETERMINISTIC|NOT\s+DETERMINISTIC|CONTAINS\s+SQL|NO\s+SQL|READS\s+SQL|MODIFIES\s+SQL|SQL\s+SECURITY|BEGIN)",
                RegexOptions.IgnoreCase);

            var bodyIdx = obj.Definition.IndexOf("BEGIN", StringComparison.OrdinalIgnoreCase);
            if (!m.Success || bodyIdx < 0)
                return new ConvertedProgrammableObject(obj.Name, "PROCEDURE", $"/*\n{obj.Definition}\n*/", false, "Не удалось разобрать процедуру MySQL.");

            var msProc = _mapper.FormatIdentifier(m.Groups[1].Value, options);
            var msParams = ParseMySqlParams(m.Groups[2].Value, options);
            var body = TranslateRoutineBody(obj.Definition[(bodyIdx + 5)..], options);

            var sb = new StringBuilder();
            sb.AppendLine($"CREATE OR ALTER PROCEDURE [dbo].{msProc}");
            if (msParams.Count > 0) sb.AppendLine(Indent(string.Join(",\n", msParams)));
            sb.AppendLine("AS");
            sb.AppendLine("BEGIN");
            sb.AppendLine("    SET NOCOUNT ON;");
            sb.AppendLine(Indent(body));
            sb.AppendLine("END;");

            return new ConvertedProgrammableObject(obj.Name, "PROCEDURE", sb.ToString(), true);
        }

        if (type == "TRIGGER")
        {
            var m = Regex.Match(obj.Definition,
                @"CREATE\s+TRIGGER\s+`?(\w+)`?\s+(BEFORE|AFTER)\s+(INSERT|UPDATE|DELETE)\s+ON\s+`?(\w+)`?\s+FOR\s+EACH\s+ROW\s+BEGIN([\s\S]*?)END\s*;?\s*$",
                RegexOptions.IgnoreCase);

            if (!m.Success)
                return new ConvertedProgrammableObject(obj.Name, "TRIGGER", $"/*\n{obj.Definition}\n*/", false, "Не удалось разобрать триггер MySQL.");

            var msTrg = _mapper.FormatIdentifier(m.Groups[1].Value, options);
            var ev = m.Groups[3].Value.ToUpperInvariant();
            var msTbl = _mapper.FormatIdentifier(m.Groups[4].Value, options);
            var body = TranslateRoutineBody(m.Groups[5].Value, options);

            var newSets = new List<string>();
            body = Regex.Replace(body, @"SET\s+NEW\.(\[[^\]]+\])\s*=\s*([^;]+);", match =>
            {
                newSets.Add($"t.{match.Groups[1].Value} = {match.Groups[2].Value.Trim()}");
                return string.Empty;
            }, RegexOptions.IgnoreCase);

            if (newSets.Count > 0)
            {
                var pk = _mapper.FormatIdentifier("id", options);
                body = $"UPDATE t\nSET {string.Join(", ", newSets)}\nFROM [dbo].{msTbl} t\nINNER JOIN inserted i ON t.{pk} = i.{pk};\n{body}".Trim();
            }

            body = Regex.Replace(body, @"\bNEW\.", "inserted.", RegexOptions.IgnoreCase);
            body = Regex.Replace(body, @"\bOLD\.", "deleted.", RegexOptions.IgnoreCase);

            var sb = new StringBuilder();
            sb.AppendLine($"CREATE OR ALTER TRIGGER [dbo].{msTrg}");
            sb.AppendLine($"ON [dbo].{msTbl}");
            sb.AppendLine($"AFTER {ev}");
            sb.AppendLine("AS");
            sb.AppendLine("BEGIN");
            sb.AppendLine("    SET NOCOUNT ON;");
            sb.AppendLine(Indent(body));
            sb.AppendLine("END;");

            return new ConvertedProgrammableObject(obj.Name, "TRIGGER", sb.ToString(), true);
        }

        return new ConvertedProgrammableObject(obj.Name, obj.ObjectType, $"/*\n{obj.Definition}\n*/", false, "Неподдерживаемый тип объекта.");
    }
    private string TranslateRoutineBody(string rawBody, MigrationOptions options)
    {
        var text = Regex.Replace(rawBody.Trim(), @"\bEND\s*;?\s*$", "", RegexOptions.IgnoreCase).Trim();

        // 1. Запоминаем имена временных таблиц и переводим CREATE/DROP TEMPORARY TABLE
        var tempTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        text = Regex.Replace(text,
            @"CREATE\s+TEMPORARY\s+TABLE\s+`?(\w+)`?\s*\(([\s\S]*?)\)\s*;",
            m =>
            {
                var rawTmp = m.Groups[1].Value;
                tempTables.Add(rawTmp);
                var pascalTmp = MsSqlTypeMapper.ToPascalCase(rawTmp);
                tempTables.Add(pascalTmp);
                return $"CREATE TABLE #{pascalTmp} ({TranslateMySqlExpressions(m.Groups[2].Value, options)});";
            },
            RegexOptions.IgnoreCase);

        text = Regex.Replace(text, @"DROP\s+TEMPORARY\s+TABLE\s+IF\s+EXISTS\s+`?(\w+)`?\s*;",
            m => $"DROP TABLE IF EXISTS #{MsSqlTypeMapper.ToPascalCase(m.Groups[1].Value)};", RegexOptions.IgnoreCase);

        // 2. Объявляем локальные переменные DECLARE v_var type DEFAULT val;
        text = Regex.Replace(text, @"\bDECLARE\s+(v_\w+)\s+([a-zA-Z0-9_\(\),\s]+?)(?:\s+DEFAULT\s+([^;]+))?;", m =>
        {
            var v = NormalizeVar(m.Groups[1].Value, options);
            var t = MapMySqlType(m.Groups[2].Value.Trim());
            var d = m.Groups[3].Success ? $" = {TranslateMySqlExpressions(m.Groups[3].Value.Trim(), options)}" : "";
            return $"DECLARE {v} {t}{d};";
        }, RegexOptions.IgnoreCase);

        // 3. Обработчик исключений MySQL (DECLARE EXIT HANDLER FOR SQLEXCEPTION) -> TRY...CATCH
        string? catchBlockSql = null;
        text = Regex.Replace(text,
            @"DECLARE\s+(?:EXIT|CONTINUE)\s+HANDLER\s+FOR\s+SQLEXCEPTION\s+BEGIN\s*(?:GET\s+DIAGNOSTICS\s+CONDITION\s+1\s+\w+\s*=\s*MESSAGE_TEXT\s*;)?([\s\S]*?)\bEND\s*;",
            m =>
            {
                catchBlockSql = m.Groups[1].Value.Trim();
                return string.Empty;
            },
            RegexOptions.IgnoreCase);

        // 4. Прогоняем одиночные SELECT-запросы внутри процедуры через AST-реврайтер SqlParserCS
        text = Regex.Replace(text,
            @"(?m)^(\s*)(SELECT\b[\s\S]*?;)",
            match =>
            {
                var prefixText = text[..match.Index];
                int lastSemicolon = prefixText.LastIndexOf(';');
                var currentStatementStart = lastSemicolon >= 0 ? prefixText[(lastSemicolon + 1)..] : prefixText;
                if (Regex.IsMatch(currentStatementStart, @"\bINSERT\s+INTO\b", RegexOptions.IgnoreCase))
                    return match.Value;

                var indent = match.Groups[1].Value;
                var selectStmt = match.Groups[2].Value;
                if (Regex.IsMatch(selectStmt, @"\bINTO\b", RegexOptions.IgnoreCase))
                    return match.Value;

                if (SqlAstQueryRewriter.TryRewriteSelectQuery(
                        selectStmt,
                        DatabaseEngineType.MySql,
                        DatabaseEngineType.MsSql,
                        options,
                        out var astSelect))
                {
                    return $"{indent}{astSelect};";
                }

                return match.Value;
            },
            RegexOptions.IgnoreCase);

        // 5. Переводим оставшиеся выражения и заменяем @ErrMsg на ERROR_MESSAGE()
        text = TranslateMySqlExpressions(text, options);
        if (catchBlockSql != null)
        {
            catchBlockSql = TranslateMySqlExpressions(catchBlockSql, options);
            catchBlockSql = Regex.Replace(catchBlockSql, @"@ErrMsg\b", "ERROR_MESSAGE()", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"(?m)^\s*DECLARE\s+@ErrMsg\b[^;]*;\s*", "", RegexOptions.IgnoreCase);
        }

        // Подставляем '#' перед обращениями к временным таблицам в INSERT / SELECT / UPDATE / DELETE
        foreach (var tmp in tempTables)
        {
            text = Regex.Replace(text, $@"(?<!#)\[{Regex.Escape(tmp)}\]", $"#{tmp}", RegexOptions.IgnoreCase);
        }

        // 6. Циклы WHILE
        text = Regex.Replace(text, @"\bWHILE\s+(.+?)\s+DO\b", "WHILE $1\nBEGIN", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bEND\s+WHILE\s*;", "END;", RegexOptions.IgnoreCase);

        // 7. Ветвления IF / ELSEIF / ELSE / END IF; (не трогая ELSE внутри CASE ... END!)
        text = Regex.Replace(text, @"\bELSEIF\s+([\s\S]+?)\s+THEN\b", "END\nELSE IF $1\nBEGIN", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bIF\s+([\s\S]+?)\s+THEN\b", "IF $1\nBEGIN", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bEND\s+IF\s*;", "END;", RegexOptions.IgnoreCase);

        var blockStack = new Stack<string>();
        text = Regex.Replace(text, @"\b(CASE|ELSE(?!\s+IF)|END)\b", match =>
        {
            var token = match.Groups[1].Value;
            var upper = token.ToUpperInvariant();
            if (upper == "CASE") { blockStack.Push("CASE"); return token; }
            if (upper == "ELSE")
            {
                if (blockStack.Count > 0 && blockStack.Peek() == "CASE") return token;
                return "END\nELSE\nBEGIN";
            }
            if (upper == "END")
            {
                if (blockStack.Count > 0 && blockStack.Peek() == "CASE") blockStack.Pop();
                return token;
            }
            return token;
        }, RegexOptions.IgnoreCase);

        if (catchBlockSql != null)
        {
            text = $"BEGIN TRY\n{Indent(text.Trim())}\nEND TRY\nBEGIN CATCH\n{Indent(catchBlockSql)}\nEND CATCH;";
        }

        return text.Trim();
    }

    private string TranslateMySqlExpressions(string sql, MigrationOptions options)
    {
        // Убираем префикс имени БД `lims`.`table` -> `table`
        sql = Regex.Replace(sql, @"`[^`]+`\.`([^`]+)`", "`$1`");

        sql = Regex.Replace(sql, @"\bNOW\s*\(\s*\)", "SYSDATETIME()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bUTC_TIMESTAMP\s*\(\s*\)", "SYSUTCDATETIME()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bUUID\s*\(\s*\)", "NEWID()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bLAST_INSERT_ID\s*\(\s*\)", "SCOPE_IDENTITY()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bIFNULL\s*\(", "ISNULL(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bCHAR_LENGTH\s*\(", "LEN(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bREPEAT\s*\(", "REPLICATE(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bLOCATE\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "CHARINDEX($1, $2)", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bIF\s*\(\s*([^,]+?)\s*,\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "IIF($1, $2, $3)", RegexOptions.IgnoreCase);

        sql = Regex.Replace(sql, @"`([^`]+)`", m => _mapper.FormatIdentifier(m.Groups[1].Value, options));

        sql = Regex.Replace(sql, @"('[^']*')|(\[[^\]]+\])|\b(v_[a-z0-9_]+)\b|\b([a-z_][a-z0-9_]*)\b(\s*\()?", m =>
        {
            if (m.Groups[1].Success) return m.Groups[1].Value;
            if (m.Groups[2].Success) return m.Groups[2].Value;
            if (m.Groups[3].Success) return NormalizeVar(m.Groups[3].Value, options);

            var word = m.Groups[4].Value;
            bool isCall = m.Groups[5].Success;
            if (SqlKeywords.Contains(word)) return word + (isCall ? "(" : "");

            var fmt = options.ConvertIdentifiersToSnakeCase ? _mapper.FormatIdentifier(word, options) : word;
            return isCall ? $"[dbo].{fmt}(" : fmt;
        });

        return sql;
    }

    private List<string> ParseMySqlParams(string raw, MigrationOptions options)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;

        // Разбиваем по запятым только на верхнем уровне скобок (depth == 0)
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i != raw.Length; i++)
        {
            if (raw[i] == '(') depth++;
            else if (raw[i] == ')') depth--;
            else if (raw[i] == ',' && depth == 0)
            {
                parts.Add(raw[start..i]);
                start = i + 1;
            }
        }
        parts.Add(raw[start..]);

        foreach (var part in parts)
        {
            var clean = Regex.Replace(part.Trim(), @"\s+", " ");
            var m = Regex.Match(clean, @"^(?:(INOUT|OUT|IN)\s+)?`?(\w+)`?\s+([a-zA-Z0-9_]+(?:\s*\([^)]*\))?)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var dir = m.Groups[1].Value.ToUpperInvariant() is "OUT" or "INOUT" ? " OUTPUT" : "";
                var name = NormalizeVar(m.Groups[2].Value, options);
                var type = MapMySqlType(m.Groups[3].Value.Trim());
                list.Add($"{name} {type}{dir}");
            }
        }
        return list;
    }

    private static string MapMySqlType(string myType)
    {
        var clean = myType.ToLowerInvariant().Trim();
        int idx = clean.IndexOf('(');
        var baseT = idx > 0 ? clean[..idx].Trim() : clean;
        var args = idx > 0 ? clean[idx..] : "";

        if (clean == "tinyint(1)") return "BIT";

        return baseT switch
        {
            "int" or "integer" or "mediumint" => "INT",
            "bigint" => "BIGINT",
            "smallint" => "SMALLINT",
            "tinyint" => "TINYINT",
            "decimal" or "numeric" => string.IsNullOrEmpty(args) ? "DECIMAL(18,2)" : $"DECIMAL{args}",
            "double" => "FLOAT",
            "float" => "REAL",
            "varchar" => string.IsNullOrEmpty(args) ? "NVARCHAR(MAX)" : $"NVARCHAR{args}",
            "char" => string.IsNullOrEmpty(args) ? "NCHAR(1)" : $"NCHAR{args}",
            "text" or "tinytext" or "mediumtext" or "longtext" => "NVARCHAR(MAX)",
            "datetime" or "timestamp" => "DATETIME2",
            "date" => "DATE",
            "time" => "TIME",
            "blob" or "longblob" or "varbinary" => "VARBINARY(MAX)",
            _ => "NVARCHAR(MAX)"
        };
    }

    private static string NormalizeVar(string v, MigrationOptions options)
    {
        var name = v.StartsWith("v_", StringComparison.OrdinalIgnoreCase) ? v[2..] : v.TrimStart('@');
        return "@" + (options.ConvertIdentifiersToSnakeCase ? MsSqlTypeMapper.ToPascalCase(name) : name);
    }

    private static string Indent(string text)
    {
        return string.Join("\n", text.Split('\n').Select(line => "    " + line.TrimEnd()));
    }
}
