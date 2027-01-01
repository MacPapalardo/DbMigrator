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
        "ORDER", "ASC", "DESC", "HAVING", "DISTINCT", "TOP", "PERCENT", "UNION", "ALL", "CASE",
        "WHEN", "THEN", "ELSE", "ELSEIF", "END", "BETWEEN", "LIKE", "EXISTS", "CAST", "ISNULL",
        "LEN", "SYSDATETIME", "SYSUTCDATETIME", "NEWID", "COUNT", "SUM", "AVG", "MIN", "MAX",
        "IIF", "CHARINDEX", "REPLICATE", "SCOPE_IDENTITY", "DECLARE", "SET", "IF",
        "BEGIN", "WHILE", "RETURN", "RETURNS", "INTO", "INSERT", "VALUES", "UPDATE", "DELETE", "DROP",
        "CURSOR", "LOCAL", "FAST_FORWARD", "FOR", "OPEN", "FETCH", "NEXT", "CLOSE", "DEALLOCATE",
        "TRANSACTION", "COMMIT", "ROLLBACK", "THROW", "TRY", "CATCH", "TRANCOUNT", "FETCH_STATUS",
        "NEW", "OLD", "WITH", "YEAR", "MONTH", "DAY", "DATEPART", "QUARTER", "ROW_NUMBER", "OVER", "PARTITION"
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

        // Убираем невидимый BOM-символ, если файл сохранён в UTF-8 with BOM
        var cleanDef = obj.Definition.TrimStart('\uFEFF', '\u200B').Trim();
        obj = new ProgrammableObject
        {
            SchemaName = obj.SchemaName,
            Name = obj.Name,
            ObjectType = obj.ObjectType,
            Definition = cleanDef
        };

        // Понятная диагностика несовместимых конструкций MySQL -> T-SQL
        if (type is "PROCEDURE" or "TRIGGER")
        {
            var reason = DetectUnsupportedMySqlFeature(cleanDef);
            if (reason != null)
            {
                return new ConvertedProgrammableObject(
                    obj.Name,
                    type,
                    $"/* Требуется ручная адаптация под T-SQL:\n{cleanDef}\n*/",
                    false,
                    reason);
            }
        }

        if (type == "VIEW")
        {
            if (Regex.IsMatch(obj.Definition, @"(?:->>|\bJSON_TABLE\b|\bJSON_EXTRACT\b|\bJSON_UNQUOTE\b)", RegexOptions.IgnoreCase))
            {
                return new ConvertedProgrammableObject(
                    obj.Name,
                    "VIEW",
                    $"/* Требуется ручная адаптация MySQL JSON в OPENJSON / JSON_VALUE:\n{obj.Definition}\n*/",
                    false,
                    "Содержит специфичные операторы/функции MySQL JSON (->>, JSON_TABLE, JSON_EXTRACT), требующие переписывания на OPENJSON / JSON_VALUE в T-SQL.");
            }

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
                    astSelect = Regex.Replace(astSelect, @"\bWITH\s+(?:CASCADED|LOCAL)\s+CHECK\s+OPTION\b", "WITH CHECK OPTION", RegexOptions.IgnoreCase);
                    return new ConvertedProgrammableObject(
                        obj.Name,
                        "VIEW",
                        $"CREATE OR ALTER VIEW [dbo].{msView} AS\n{astSelect}",
                        true);
                }
            }

            // Резервный регулярный перевод (с поддержкой любых модификаторов и переносов строк)
            var sql = Regex.Replace(obj.Definition,
                @"CREATE\s+(?:OR\s+REPLACE\s+)?[\s\S]*?\bVIEW\b\s+(?:\u0060?[^\u0060\s.]+\u0060?\.)?\u0060?[^\u0060\s]+\u0060?\s+AS\b",
                $"CREATE OR ALTER VIEW [dbo].{msView} AS",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            sql = TranslateMySqlExpressions(sql, options);
            sql = Regex.Replace(sql, @"\bWITH\s+(?:CASCADED|LOCAL)\s+CHECK\s+OPTION\b", "WITH CHECK OPTION", RegexOptions.IgnoreCase);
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
            var msParams = ParseMySqlParams(m.Groups[2].Value, options, out var paramVars);
            var retType = MapMySqlType(m.Groups[3].Value.Trim());
            var body = TranslateRoutineBody(obj.Definition[(bodyIdx + 5)..], options, paramVars);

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
            var m = Regex.Match(obj.Definition,
                @"CREATE\s+[\s\S]*?PROCEDURE\s+`?(\w+)`?\s*\(([\s\S]*?)\)\s*(?:COMMENT|LANGUAGE|DETERMINISTIC|NOT\s+DETERMINISTIC|CONTAINS\s+SQL|NO\s+SQL|READS\s+SQL|MODIFIES\s+SQL|SQL\s+SECURITY|BEGIN)",
                RegexOptions.IgnoreCase);

            var bodyIdx = obj.Definition.IndexOf("BEGIN", StringComparison.OrdinalIgnoreCase);
            if (!m.Success || bodyIdx < 0)
                return new ConvertedProgrammableObject(obj.Name, "PROCEDURE", $"/*\n{obj.Definition}\n*/", false, "Не удалось разобрать процедуру MySQL.");

            var msProc = _mapper.FormatIdentifier(m.Groups[1].Value, options);
            var msParams = ParseMySqlParams(m.Groups[2].Value, options, out var paramVars);
            var body = TranslateRoutineBody(obj.Definition[(bodyIdx + 5)..], options, paramVars);

            var sb = new StringBuilder();
            sb.AppendLine($"CREATE OR ALTER PROCEDURE [dbo].{msProc}");
            if (msParams.Count != 0) sb.AppendLine(Indent(string.Join(",\n", msParams)));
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

            if (newSets.Count != 0)
            {
                var pk = _mapper.FormatIdentifier("id", options);
                body = $"UPDATE t\nSET {string.Join(", ", newSets)}\nFROM [dbo].{msTbl} t\nINNER JOIN inserted i ON t.{pk} = i.{pk};\n{body}".Trim();
            }

            body = Regex.Replace(body, @"\bNEW\.", "inserted.", RegexOptions.IgnoreCase);
            body = Regex.Replace(body, @"\bOLD\.", "deleted.", RegexOptions.IgnoreCase);

            // Адаптируем строковые проверки IF inserted.[Col] < 0 -> IF EXISTS (SELECT 1 FROM inserted WHERE [Col] < 0)
            body = Regex.Replace(body,
                @"\bIF\s+inserted\.(\[[^\]]+\])\s*([^\r\n]+?)\s*\r?\nBEGIN",
                "IF EXISTS (SELECT 1 FROM inserted WHERE $1 $2)\nBEGIN",
                RegexOptions.IgnoreCase);

            // Адаптируем строковый аудит IF deleted.[Col] IS DISTINCT FROM inserted.[Col] BEGIN INSERT INTO tbl (...) VALUES (...); END;
            body = Regex.Replace(body,
                @"\bIF\s+deleted\.(\[[^\]]+\])\s+IS\s+DISTINCT\s+FROM\s+inserted\.\1\s*\r?\nBEGIN\s*\r?\n\s*INSERT\s+INTO\s+(\[[^\]]+\])\s*\(([^)]+)\)\s*\r?\n\s*VALUES\s*\(([^;]+)\)\s*;\s*\r?\n\s*END\s*;",
                match =>
                {
                    var diffCol = match.Groups[1].Value;
                    var histTbl = match.Groups[2].Value;
                    var histCols = match.Groups[3].Value.Trim();
                    var valsRaw = match.Groups[4].Value.Trim();

                    var pkMatch = Regex.Match(valsRaw, @"inserted\.(\[[^\]]*Id\])", RegexOptions.IgnoreCase);
                    var pkCol = pkMatch.Success ? pkMatch.Groups[1].Value : _mapper.FormatIdentifier("id", options);

                    var selectExprs = valsRaw
                        .Replace("inserted.", "i.", StringComparison.OrdinalIgnoreCase)
                        .Replace("deleted.", "d.", StringComparison.OrdinalIgnoreCase);

                    return $"INSERT INTO [dbo].{histTbl} ({histCols})\nSELECT {selectExprs}\nFROM inserted AS i\nINNER JOIN deleted AS d ON i.{pkCol} = d.{pkCol}\nWHERE d.{diffCol} IS DISTINCT FROM i.{diffCol};";
                },
                RegexOptions.IgnoreCase);

            body = Regex.Replace(body, @"\bBEGIN\s*END\s*;", "BEGIN\n    RETURN;\nEND;", RegexOptions.IgnoreCase);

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

    private string TranslateRoutineBody(string rawBody, MigrationOptions options, Dictionary<string, string>? initialVars = null)
    {
        var text = Regex.Replace(rawBody.Trim(), @"\bEND\s*;?\s*$", "", RegexOptions.IgnoreCase).Trim();
        var knownVars = initialVars != null
            ? new Dictionary<string, string>(initialVars, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1. Временные таблицы CREATE/DROP TEMPORARY TABLE
        var tempTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        text = Regex.Replace(text,
            @"CREATE\s+TEMPORARY\s+TABLE\s+`?(\w+)`?\s*\(([\s\S]*?)\)\s*;",
            m =>
            {
                var rawTmp = m.Groups[1].Value;
                tempTables.Add(rawTmp);
                var pascalTmp = MsSqlTypeMapper.ToPascalCase(rawTmp);
                tempTables.Add(pascalTmp);
                return $"CREATE TABLE #{pascalTmp} ({TranslateMySqlExpressions(m.Groups[2].Value, options, knownVars)});";
            },
            RegexOptions.IgnoreCase);

        text = Regex.Replace(text, @"DROP\s+TEMPORARY\s+TABLE\s+IF\s+EXISTS\s+`?(\w+)`?\s*;",
            m => $"DROP TABLE IF EXISTS #{MsSqlTypeMapper.ToPascalCase(m.Groups[1].Value)};", RegexOptions.IgnoreCase);

        // 2. Извлекаем курсоры MySQL (в T-SQL имя курсора пишется БЕЗ '@')
        var cursors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var declarations = new List<string>();
        text = Regex.Replace(text, @"\bDECLARE\s+`?([a-zA-Z_]\w*)`?\s+CURSOR\s+FOR\s+([\s\S]+?);", m =>
        {
            var rawCur = m.Groups[1].Value;
            var msCur = options.ConvertIdentifiersToSnakeCase ? MsSqlTypeMapper.ToPascalCase(rawCur) : rawCur;
            cursors[rawCur] = msCur;

            var selectSql = TranslateMySqlExpressions(m.Groups[2].Value.Trim(), options, knownVars);
            foreach (var kv in knownVars)
            {
                selectSql = selectSql.Replace(_mapper.FormatIdentifier(kv.Key, options), kv.Value, StringComparison.OrdinalIgnoreCase);
            }
            selectSql = Regex.Replace(selectSql, @"\bSELECT\b([\s\S]*?)\[?LIMIT\]?\s+(@?\w+|\d+)\s*$", "SELECT TOP ($2)$1", RegexOptions.IgnoreCase);
            declarations.Add($"DECLARE {msCur} CURSOR LOCAL FAST_FORWARD FOR {selectSql};");
            return string.Empty;
        }, RegexOptions.IgnoreCase);

        string? doneVarRaw = null;
        text = Regex.Replace(text,
            @"\bDECLARE\s+CONTINUE\s+HANDLER\s+FOR\s+NOT\s+FOUND\s+SET\s+`?([a-zA-Z_]\w*)`?\s*=\s*(?:1|TRUE)\s*;",
            m =>
            {
                doneVarRaw = m.Groups[1].Value;
                return string.Empty;
            },
            RegexOptions.IgnoreCase);

        // 3. Извлекаем DECLARE var type [DEFAULT val];
        text = Regex.Replace(text, @"\bDECLARE\s+`?([a-zA-Z_]\w*)`?\s+([a-zA-Z0-9_\(\),\s]+?)(?:\s+DEFAULT\s+([^;]+))?;", m =>
        {
            var rawVar = m.Groups[1].Value;
            if (rawVar.Equals("EXIT", StringComparison.OrdinalIgnoreCase) || rawVar.Equals("CONTINUE", StringComparison.OrdinalIgnoreCase))
                return m.Value;

            if (doneVarRaw != null && rawVar.Equals(doneVarRaw, StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            var msVar = NormalizeVar(rawVar, options);
            knownVars[rawVar] = msVar;
            var msType = MapMySqlType(m.Groups[2].Value.Trim());
            var defVal = m.Groups[3].Success ? $" = {TranslateMySqlExpressions(m.Groups[3].Value.Trim(), options, knownVars)}" : "";
            declarations.Add($"DECLARE {msVar} {msType}{defVal};");
            return string.Empty;
        }, RegexOptions.IgnoreCase);

        // 4. Обработчик исключений MySQL (DECLARE EXIT HANDLER FOR SQLEXCEPTION) -> TRY...CATCH
        string? catchBlockSql = null;
        text = Regex.Replace(text,
            @"DECLARE\s+(?:EXIT|CONTINUE)\s+HANDLER\s+FOR\s+SQLEXCEPTION\s+BEGIN\s*(?:GET\s+DIAGNOSTICS\s+CONDITION\s+1\s+\w+\s*=\s*MESSAGE_TEXT\s*;)?([\s\S]*?)\bEND\s*;",
            m =>
            {
                catchBlockSql = m.Groups[1].Value.Trim();
                return string.Empty;
            },
            RegexOptions.IgnoreCase);

        // 5. Прогоняем одиночные SELECT-запросы внутри процедуры через AST-реврайтер SqlParserCS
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

                bool usesVars = knownVars.Keys.Any(v => Regex.IsMatch(selectStmt, $@"\b{Regex.Escape(v)}\b", RegexOptions.IgnoreCase));
                if (!usesVars && SqlAstQueryRewriter.TryRewriteSelectQuery(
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
        // 6. Транзакции и повторный выброс исключения: START TRANSACTION, COMMIT, ROLLBACK, RESIGNAL
        text = Regex.Replace(text, @"\bSTART\s+TRANSACTION\s*;", "BEGIN TRANSACTION;", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bCOMMIT\s*;", "COMMIT TRANSACTION;", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bROLLBACK\s*;", "ROLLBACK TRANSACTION;", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bRESIGNAL\s*;", "THROW;", RegexOptions.IgnoreCase);

        // 7. Курсорные циклы MySQL -> WHILE @@FETCH_STATUS = 0
        foreach (var cur in cursors)
        {
            var rawCur = cur.Key;
            var msCur = cur.Value;

            text = Regex.Replace(text, $@"\bOPEN\s+`?{Regex.Escape(rawCur)}`?\s*;", $"OPEN {msCur};", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, $@"\bCLOSE\s+`?{Regex.Escape(rawCur)}`?\s*;", $"CLOSE {msCur};\nDEALLOCATE {msCur};", RegexOptions.IgnoreCase);

            text = Regex.Replace(text,
                $@"(?:`?([a-zA-Z_]\w*)`?\s*:\s*)?LOOP\s+FETCH\s+`?{Regex.Escape(rawCur)}`?\s+INTO\s+([^;]+);\s*IF\s+[^\r\n]+?\s+THEN\s+LEAVE\s+`?[a-zA-Z_]\w*`?\s*;\s*END\s+IF\s*;([\s\S]*?)\bEND\s+LOOP(?:\s+`?[a-zA-Z_]\w*`?)?\s*;",
                m =>
                {
                    var fetchTargets = m.Groups[2].Value.Trim();
                    var loopInner = m.Groups[3].Value.Trim();
                    return $"FETCH NEXT FROM {msCur} INTO {fetchTargets};\nWHILE @@FETCH_STATUS = 0\nBEGIN\n{Indent(loopInner)}\n    FETCH NEXT FROM {msCur} INTO {fetchTargets};\nEND;";
                },
                RegexOptions.IgnoreCase);
        }

        // 8. Обычные циклы WHILE и ветвления IF / ELSEIF / ELSE / END IF;
        text = Regex.Replace(text, @"\bWHILE\s+(.+?)\s+DO\b", "WHILE $1\nBEGIN", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bEND\s+WHILE\s*;", "END;", RegexOptions.IgnoreCase);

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
                if (blockStack.Count != 0 && blockStack.Peek() == "CASE") return token;
                return "END\nELSE\nBEGIN";
            }
            if (upper == "END")
            {
                if (blockStack.Count != 0 && blockStack.Peek() == "CASE") blockStack.Pop();
                return token;
            }
            return token;
        }, RegexOptions.IgnoreCase);

        // 9. Переводим выражения, переменные и параметры
        text = TranslateMySqlExpressions(text, options, knownVars);

        foreach (var kv in knownVars)
        {
            var bracketed = _mapper.FormatIdentifier(kv.Key, options);
            text = text.Replace(bracketed, kv.Value, StringComparison.OrdinalIgnoreCase);
            text = Regex.Replace(text, $@"\b{Regex.Escape(kv.Key)}\b", kv.Value, RegexOptions.IgnoreCase);
        }

        foreach (var msCur in cursors.Values)
        {
            text = text.Replace($"[{msCur}]", msCur, StringComparison.OrdinalIgnoreCase);
        }

        if (catchBlockSql != null)
        {
            catchBlockSql = Regex.Replace(catchBlockSql, @"\bROLLBACK\s*;", "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;", RegexOptions.IgnoreCase);
            catchBlockSql = Regex.Replace(catchBlockSql, @"\bRESIGNAL\s*;", "THROW;", RegexOptions.IgnoreCase);
            catchBlockSql = TranslateMySqlExpressions(catchBlockSql, options, knownVars);
            foreach (var kv in knownVars)
            {
                var bracketed = _mapper.FormatIdentifier(kv.Key, options);
                catchBlockSql = catchBlockSql.Replace(bracketed, kv.Value, StringComparison.OrdinalIgnoreCase);
            }
            catchBlockSql = Regex.Replace(catchBlockSql, @"@ErrMsg\b", "ERROR_MESSAGE()", RegexOptions.IgnoreCase);
            declarations.RemoveAll(d => d.StartsWith("DECLARE @ErrMsg ", StringComparison.OrdinalIgnoreCase));
        }

        foreach (var tmp in tempTables)
        {
            text = Regex.Replace(text, $@"(?<!#)\[{Regex.Escape(tmp)}\]", $"#{tmp}", RegexOptions.IgnoreCase);
        }

        if (catchBlockSql != null)
        {
            text = $"BEGIN TRY\n{Indent(text.Trim())}\nEND TRY\nBEGIN CATCH\n{Indent(catchBlockSql)}\nEND CATCH;";
        }

        var resultSb = new StringBuilder();
        foreach (var decl in declarations)
            resultSb.AppendLine(decl);
        resultSb.Append(text.Trim());

        return resultSb.ToString().Trim();
    }

    private string TranslateMySqlExpressions(string sql, MigrationOptions options, Dictionary<string, string>? knownVars = null)
    {
        sql = Regex.Replace(sql, @"`[^`]+`\.`([^`]+)`", "`$1`");

        // SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'msg'; -> THROW 50000, N'msg', 1;
        sql = Regex.Replace(sql,
            @"\bSIGNAL\s+SQLSTATE\s+'[^']*'\s+SET\s+MESSAGE_TEXT\s*=\s*'([^']*)'\s*;",
            "THROW 50000, N'$1', 1;",
            RegexOptions.IgnoreCase);

        // Null-safe сравнение MySQL: NOT (a <=> b) -> a IS DISTINCT FROM b, (a <=> b) -> a IS NOT DISTINCT FROM b
        sql = Regex.Replace(sql,
            @"\bNOT\s*\(\s*([^()<>=]+?)\s*<=>\s*([^()]+?)\s*\)",
            "$1 IS DISTINCT FROM $2",
            RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql,
            @"([^\s()<>=]+)\s*<=>\s*([^\s()]+)",
            "$1 IS NOT DISTINCT FROM $2",
            RegexOptions.IgnoreCase);

        // DATE_ADD(expr, INTERVAL n unit) / DATE_SUB(expr, INTERVAL n unit) -> DATEADD(unit, +/-n, expr)
        sql = Regex.Replace(sql,
            @"\bDATE_(ADD|SUB)\s*\(\s*([^,]+?)\s*,\s*INTERVAL\s+([^\s]+)\s+([a-zA-Z]+)\s*\)",
            m =>
            {
                var isSub = m.Groups[1].Value.Equals("SUB", StringComparison.OrdinalIgnoreCase);
                var expr = m.Groups[2].Value.Trim();
                var amt = isSub ? $"-{m.Groups[3].Value.Trim()}" : m.Groups[3].Value.Trim();
                var unit = m.Groups[4].Value.ToUpperInvariant();
                return $"DATEADD({unit}, {amt}, {expr})";
            },
            RegexOptions.IgnoreCase);

        sql = Regex.Replace(sql, @"\bQUARTER\s*\(\s*([^)]+?)\s*\)", "DATEPART(QUARTER, $1)", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bNOW\s*\(\s*\)", "SYSDATETIME()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bUTC_TIMESTAMP\s*\(\s*\)", "SYSUTCDATETIME()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bUUID\s*\(\s*\)", "NEWID()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bLAST_INSERT_ID\s*\(\s*\)", "SCOPE_IDENTITY()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bIFNULL\s*\(", "ISNULL(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bCHAR_LENGTH\s*\(", "LEN(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bREPEAT\s*\(", "REPLICATE(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bLOCATE\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "CHARINDEX($1, $2)", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bIF\s*\(\s*([^,]+?)\s*,\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "IIF($1, $2, $3)", RegexOptions.IgnoreCase);

        // 1. Обрабатываем MySQL UPSERT
        sql = Regex.Replace(sql,
            @"\bINSERT\s+INTO\s+`?([a-zA-Z0-9_]+)`?\s*\(([^)]+)\)\s*VALUES\s*\(([\s\S]+?)\)\s*(?:AS\s+`?([a-zA-Z0-9_]+)`?\s*)?ON\s+DUPLICATE\s+KEY\s+UPDATE\s+([\s\S]+?)(?=;|$)",
            m =>
            {
                var rawTbl = m.Groups[1].Value.Trim();
                var targetTbl = $"[dbo].{_mapper.FormatIdentifier(rawTbl, options)}";
                var rawCols = m.Groups[2].Value.Split(',').Select(c => c.Trim().Trim('`')).ToList();
                var msCols = rawCols.Select(c => _mapper.FormatIdentifier(c, options)).ToList();
                var vals = m.Groups[3].Value.Trim();
                var rowAlias = m.Groups[4].Success ? m.Groups[4].Value.Trim() : null;
                var setClause = m.Groups[5].Value.Trim();

                var keyCol = msCols.First();

                var rewrittenSet = Regex.Replace(setClause, @"\bVALUES\s*\(\s*`?([a-zA-Z0-9_]+)`?\s*\)",
                    vm => $"[Source].{_mapper.FormatIdentifier(vm.Groups[1].Value, options)}", RegexOptions.IgnoreCase);

                if (!string.IsNullOrEmpty(rowAlias))
                {
                    rewrittenSet = Regex.Replace(rewrittenSet, $@"`?{Regex.Escape(rowAlias)}`?\.`?([a-zA-Z0-9_]+)`?",
                        am => $"[Source].{_mapper.FormatIdentifier(am.Groups[1].Value, options)}", RegexOptions.IgnoreCase);
                }

                rewrittenSet = Regex.Replace(rewrittenSet, $@"`?{Regex.Escape(rawTbl)}`?\.`?([a-zA-Z0-9_]+)`?",
                    tm => $"[Target].{_mapper.FormatIdentifier(tm.Groups[1].Value, options)}", RegexOptions.IgnoreCase);

                rewrittenSet = Regex.Replace(rewrittenSet, @"`([^`]+)`", cm => _mapper.FormatIdentifier(cm.Groups[1].Value, options));

                var msb = new StringBuilder();
                msb.AppendLine($"MERGE INTO {targetTbl} AS [Target]");
                msb.AppendLine($"USING (VALUES ({vals})) AS [Source] ({string.Join(", ", msCols)})");
                msb.AppendLine($"ON [Target].{keyCol} = [Source].{keyCol}");
                msb.AppendLine("WHEN MATCHED THEN");
                msb.AppendLine($"    UPDATE SET {rewrittenSet}");
                msb.AppendLine("WHEN NOT MATCHED THEN");
                msb.Append($"    INSERT ({string.Join(", ", msCols)}) VALUES ({string.Join(", ", msCols.Select(c => $"[Source].{c}"))})");

                return msb.ToString();
            },
            RegexOptions.IgnoreCase);

        sql = Regex.Replace(sql, @"`([^`]+)`", m => _mapper.FormatIdentifier(m.Groups[1].Value, options));

        sql = Regex.Replace(sql, @"(N?'[^']*')|(\[[^\]]+\])|\b([a-zA-Z_][a-zA-Z0-9_]*)\b(\s*\()?", m =>
        {
            if (m.Groups[1].Success) return m.Groups[1].Value;
            if (m.Groups[2].Success) return m.Groups[2].Value;

            var word = m.Groups[3].Value;
            bool isCall = m.Groups[4].Success;

            if (!isCall && knownVars != null && knownVars.TryGetValue(word, out var mappedVar))
                return mappedVar;

            if (!isCall && word.StartsWith("v_", StringComparison.OrdinalIgnoreCase))
                return NormalizeVar(word, options);

            if (SqlKeywords.Contains(word)) return word + (isCall ? "(" : "");

            var fmt = options.ConvertIdentifiersToSnakeCase ? _mapper.FormatIdentifier(word, options) : word;

            var prefix = sql[..m.Index].TrimEnd();
            bool isAliasAfterAs = Regex.IsMatch(prefix, @"\bAS$", RegexOptions.IgnoreCase);

            return (isCall && !isAliasAfterAs) ? $"[dbo].{fmt}(" : (fmt + (isCall ? "(" : ""));
        });

        // 2. Переводим MySQL UPDATE [Tbl] [AS] [Alias] JOIN ... SET ... [WHERE ...]
        sql = Regex.Replace(sql,
            @"\bUPDATE\s+(\[[^\]]+\])\s+(?:AS\s+)?(\[[^\]]+\])\s+((?:INNER\s+|LEFT\s+|RIGHT\s+)?JOIN\s+[\s\S]+?)\s+SET\s+([\s\S]+?)(?:\s+WHERE\s+([\s\S]+?))?(?=;|$)",
            m =>
            {
                var tbl = m.Groups[1].Value;
                var alias = m.Groups[2].Value;
                var joins = m.Groups[3].Value.Trim();
                var setPart = m.Groups[4].Value.Trim();
                var wherePart = m.Groups[5].Success ? $"\nWHERE {m.Groups[5].Value.Trim()}" : "";

                return $"UPDATE {alias}\nSET {setPart}\nFROM [dbo].{tbl} AS {alias}\n{joins}{wherePart}";
            },
            RegexOptions.IgnoreCase);

        // 3. Переводим GROUP_CONCAT -> STRING_AGG
        sql = Regex.Replace(sql,
            @"\bGROUP_CONCAT\s*\(\s*([\s\S]+?)(?:\s+ORDER\s+BY\s+([\s\S]+?))?(?:\s+SEPARATOR\s+('[^']*'))?\s*\)",
            m =>
            {
                var expr = m.Groups[1].Value.Trim();
                var ord = m.Groups[2].Success ? $" WITHIN GROUP (ORDER BY {m.Groups[2].Value.Trim()})" : "";
                var sep = m.Groups[3].Success ? m.Groups[3].Value : "','";
                return $"STRING_AGG({expr}, {sep}){ord}";
            },
            RegexOptions.IgnoreCase);

        // 4. Переводим GROUP BY col1, col2 WITH ROLLUP -> GROUP BY ROLLUP(col1, col2)
        sql = Regex.Replace(sql,
            @"\bGROUP\s+BY\s+([^\r\n;]+?)\s+WITH\s+ROLLUP\b",
            "GROUP BY ROLLUP($1)",
            RegexOptions.IgnoreCase);

        // 5. Убираем лишний префикс схемы перед нативными функциями дат T-SQL
        sql = Regex.Replace(sql, @"\[dbo\]\.\[(YEAR|MONTH|DAY|ROW_NUMBER)\]\s*\(", "$1(", RegexOptions.IgnoreCase);

        return sql;
    }

    private List<string> ParseMySqlParams(string raw, MigrationOptions options, out Dictionary<string, string> paramVars)
    {
        var list = new List<string>();
        paramVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return list;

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
                var rawName = m.Groups[2].Value;
                var msName = NormalizeVar(rawName, options);
                paramVars[rawName] = msName;
                var type = MapMySqlType(m.Groups[3].Value.Trim());
                list.Add($"{msName} {type}{dir}");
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

    private static string? DetectUnsupportedMySqlFeature(string sql)
    {
        if (Regex.IsMatch(sql, @"\b(?:JSON_TABLE|JSON_TYPE|JSON_EXTRACT|JSON_UNQUOTE)\b", RegexOptions.IgnoreCase))
            return "Использует специфичные JSON-функции MySQL (JSON_TABLE, JSON_TYPE, JSON_EXTRACT), требующие переписывания на OPENJSON / ISJSON / JSON_VALUE в MS SQL.";

        if (Regex.IsMatch(sql, @"\b(?:PREPARE|DEALLOCATE\s+PREPARE)\b", RegexOptions.IgnoreCase))
            return "Использует динамический SQL MySQL (PREPARE / EXECUTE ... USING), требующий переписывания на системную процедуру sp_executesql в MS SQL.";

        if (Regex.IsMatch(sql, @"\bSAVEPOINT\b", RegexOptions.IgnoreCase))
            return "Использует точки сохранения (SAVEPOINT / ROLLBACK TO SAVEPOINT), требующие переписывания на SAVE TRANSACTION в MS SQL.";

        if (Regex.IsMatch(sql, @"\bDECLARE\s+(?:CONTINUE|EXIT)\s+HANDLER\s+FOR\s+\d+", RegexOptions.IgnoreCase))
            return "Использует обработчик конкретных кодов ошибок MySQL (DECLARE HANDLER FOR <errno>), требующий переписывания на блок TRY...CATCH с проверкой ERROR_NUMBER() в MS SQL.";

        if (Regex.IsMatch(sql, @"\bCREATE\s+(?:TEMPORARY\s+)?TABLE\b[\s\S]+?\bAS\s+SELECT\b", RegexOptions.IgnoreCase))
            return "Использует создание временной таблицы через CREATE TEMPORARY TABLE ... AS SELECT, требующее переписывания на SELECT ... INTO #TempTable в MS SQL.";

        if (Regex.IsMatch(sql, @"\bINSERT\s+INTO\b[\s\S]+?\bSELECT\b[\s\S]+?\bON\s+DUPLICATE\s+KEY\s+UPDATE\b", RegexOptions.IgnoreCase))
            return "Использует массовый UPSERT из выборки (INSERT ... SELECT ... ON DUPLICATE KEY UPDATE), требующий переписывания на оператор MERGE INTO ... USING (SELECT ...) в MS SQL.";

        if (Regex.IsMatch(sql, @"\bSELECT\b[\s\S]+?\bINTO\s+@?\u0060?[a-zA-Z_]\w*\u0060?\s+FROM\b", RegexOptions.IgnoreCase))
            return "Использует синтаксис присваивания SELECT ... INTO @var из MySQL (и/или строковый триггер), требующий переписывания на SELECT @Var = col FROM ... в MS SQL.";

        if (Regex.IsMatch(sql, @"@[a-zA-Z_]\w+", RegexOptions.IgnoreCase) &&
            Regex.IsMatch(sql, @"\bCREATE\s+TRIGGER\b", RegexOptions.IgnoreCase))
            return "Использует пользовательские сессионные переменные MySQL (@session_var) внутри триггера, требующие переписывания на SESSION_CONTEXT() в MS SQL.";

        return null;
    }

    private static string Indent(string text)
    {
        return string.Join("\n", text.Split('\n').Select(line => "    " + line.TrimEnd()));
    }
}
