using System.Text;
using System.Text.RegularExpressions;
using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.Postgres;

namespace DbMigrator.Core.Services.MsSql;

public class PlPgSqlToTSqlTranslator : IProgrammabilityTranslator
{
    private readonly MsSqlTypeMapper _mapper = new();

    private static readonly HashSet<string> SqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "IN", "IS", "NULL", "AS", "ON",
        "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "JOIN", "GROUP", "BY",
        "ORDER", "ASC", "DESC", "HAVING", "DISTINCT", "TOP", "UNION", "ALL", "EXCEPT",
        "INTERSECT", "CASE", "WHEN", "THEN", "ELSE", "END", "BETWEEN", "LIKE", "EXISTS",
        "CAST", "ISNULL", "LEN", "SYSDATETIME", "SYSUTCDATETIME", "NEWID", "COALESCE",
        "COUNT", "SUM", "AVG", "MIN", "MAX", "CREATE", "ALTER", "VIEW", "GO", "TRUE",
        "FALSE", "APPLY", "LATERAL", "SUBSTRING", "CHARINDEX", "REPLICATE", "CONCAT",
        "BEGIN", "DECLARE", "SET", "IF", "WHILE", "RETURN", "RETURNS", "TABLE", "INTO",
        "INSERT", "VALUES", "UPDATE", "DELETE", "DROP", "TRY", "CATCH", "ERROR_MESSAGE"
    };

    public List<ConvertedProgrammableObject> ConvertBatch(IEnumerable<ProgrammableObject> objects, MigrationOptions options)
    {
        var list = objects.ToList();
        // Собираем карту триггерных функций (имя функции -> её исходный код), чтобы привязать к CREATE TRIGGER
        var triggerFuncs = new Dictionary<string, ProgrammableObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var obj in list.Where(o => o.ObjectType.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase)))
        {
            if (Regex.IsMatch(obj.Definition, @"\bRETURNS\s+trigger\b", RegexOptions.IgnoreCase))
            {
                triggerFuncs[obj.Name] = obj;
                triggerFuncs[$"{obj.SchemaName}.{obj.Name}"] = obj;
            }
        }

        var results = new List<ConvertedProgrammableObject>();
        foreach (var obj in list)
        {
            // Пропускаем отдельные триггерные функции — они встроятся внутрь своих CREATE TRIGGER
            if (obj.ObjectType.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase) &&
                Regex.IsMatch(obj.Definition, @"\bRETURNS\s+trigger\b", RegexOptions.IgnoreCase))
            {
                continue;
            }

            results.Add(ConvertSingle(obj, options, triggerFuncs));
        }

        return results;
    }

    private static string ReplacePositionalGroupBy(string viewSql)
    {
        return Regex.Replace(viewSql,
            @"\bSELECT\s+([\s\S]+?)\s+FROM\b([\s\S]+?)\bGROUP\s+BY\s+([^\r\n;]+)",
            m =>
            {
                var selectPart = m.Groups[1].Value;
                var middlePart = m.Groups[2].Value;
                var groupByPart = m.Groups[3].Value;

                if (!Regex.IsMatch(groupByPart, @"\b\d+\b"))
                    return m.Value;

                var selectExprs = SplitTopLevelCommas(selectPart)
                    .Select(s => Regex.Replace(s.Trim(), @"\s+AS\s+(?:\[[^\]]+\]|""[^""]+""|\w+)\s*$", "", RegexOptions.IgnoreCase).Trim())
                    .ToList();

                var newGroups = SplitTopLevelCommas(groupByPart).Select(g =>
                {
                    var trimmed = g.Trim();
                    if (int.TryParse(trimmed, out int pos) && pos >= 1 && pos <= selectExprs.Count)
                        return selectExprs[pos - 1];
                    return trimmed;
                });

                return $"SELECT {selectPart} FROM{middlePart}GROUP BY {string.Join(", ", newGroups)}";
            },
            RegexOptions.IgnoreCase);
    }

    public string FormatSqlDocument(IEnumerable<ConvertedProgrammableObject> items, string headerTitle)
    {
        var list = items.ToList();
        if (list.Count == 0)
            return $"-- {headerTitle}: объектов нет.";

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

    private ConvertedProgrammableObject ConvertSingle(
        ProgrammableObject obj,
        MigrationOptions options,
        Dictionary<string, ProgrammableObject> triggerFuncs)
    {
        var type = obj.ObjectType.ToUpperInvariant();

        var cleanDef = obj.Definition.TrimStart('\uFEFF', '\u200B').Trim();
        if (type is "PROCEDURE" or "TRIGGER")
        {
            var reason = DetectUnsupportedPgFeature(cleanDef);
            if (reason != null)
            {
                return new ConvertedProgrammableObject(
                    $"{obj.SchemaName}.{obj.Name}",
                    type,
                    $"/* Требуется ручная адаптация под T-SQL:\n{cleanDef}\n*/",
                    false,
                    reason);
            }
        }

        if (type == "VIEW")
            return ConvertView(obj, options);

        if (type == "FUNCTION")
            return ConvertFunction(obj, options);

        if (type == "PROCEDURE")
            return ConvertProcedure(obj, options);

        if (type == "TRIGGER")
            return ConvertTrigger(obj, options, triggerFuncs);

        return new ConvertedProgrammableObject(
            $"{obj.SchemaName}.{obj.Name}",
            obj.ObjectType,
            $"/*\n{obj.Definition}\n*/",
            false,
            "Неподдерживаемый тип объекта.");
    }

    private ConvertedProgrammableObject ConvertView(ProgrammableObject obj, MigrationOptions options)
    {
        if (Regex.IsMatch(obj.Definition, @"(?:->>|->|@>|jsonb_array_elements|json_array_elements)", RegexOptions.IgnoreCase))
        {
            return new ConvertedProgrammableObject(
                $"{obj.SchemaName}.{obj.Name}",
                "VIEW",
                $"/* Требуется ручная адаптация JSONB в OPENJSON / JSON_VALUE:\n{obj.Definition}\n*/",
                false,
                "Содержит специфичные операторы/функции PostgreSQL JSONB (->, ->>, @>, jsonb_array_elements), требующие переписывания на OPENJSON / JSON_VALUE в T-SQL.");
        }

        var msSchema = _mapper.FormatSchema(obj.SchemaName, options);
        var msView = _mapper.FormatIdentifier(obj.Name, options);

        var asIdx = obj.Definition.IndexOf(" AS", StringComparison.OrdinalIgnoreCase);
        if (asIdx > 0)
        {
            var rawSelect = obj.Definition[(asIdx + 3)..].Trim().TrimEnd(';');
            if (SqlAstQueryRewriter.TryRewriteSelectQuery(
                    rawSelect,
                    DatabaseEngineType.PostgreSql,
                    DatabaseEngineType.MsSql,
                    options,
                    out var astSelect))
            {
                astSelect = ReplacePositionalGroupBy(astSelect);
                astSelect = Regex.Replace(astSelect, @"\bWITH\s+(?:LOCAL|CASCADED)\s+CHECK\s+OPTION\b", "WITH CHECK OPTION", RegexOptions.IgnoreCase);
                astSelect = Regex.Replace(astSelect, @"\bTOP\s*\(\s*100\s+PERCENT\s*\)", "TOP 100 PERCENT", RegexOptions.IgnoreCase);

                if (Regex.IsMatch(astSelect, @"\bORDER\s+BY\b", RegexOptions.IgnoreCase) &&
                    !Regex.IsMatch(astSelect, @"\bSELECT\s+TOP\b", RegexOptions.IgnoreCase))
                {
                    if (Regex.IsMatch(astSelect, @"^\s*WITH\b", RegexOptions.IgnoreCase))
                        astSelect = Regex.Replace(astSelect, @"(\)\s*SELECT\b)(?!\s+TOP\b)", "$1 TOP 100 PERCENT", RegexOptions.IgnoreCase);
                    else
                        astSelect = Regex.Replace(astSelect, @"^(\s*SELECT\b)(?!\s+TOP\b)", "$1 TOP 100 PERCENT", RegexOptions.IgnoreCase);
                }

                return new ConvertedProgrammableObject(
                    $"{obj.SchemaName}.{obj.Name}",
                    "VIEW",
                    $"CREATE OR ALTER VIEW {msSchema}.{msView} AS\n{astSelect}",
                    true);
            }
        }

        // Резервный регулярный перевод
        var sql = Regex.Replace(obj.Definition,
            @"CREATE\s+(?:OR\s+REPLACE\s+)?VIEW\s+(?:""?\w+""?\.)?""?\w+""?\s+AS",
            $"CREATE OR ALTER VIEW {msSchema}.{msView} AS",
            RegexOptions.IgnoreCase);

        sql = TranslateSqlExpressions(sql, options);
        sql = Regex.Replace(sql, @"\bWITH\s+(?:LOCAL|CASCADED)\s+CHECK\s+OPTION\b", "WITH CHECK OPTION", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bSELECT\b([\s\S]*?)\bLIMIT\s+(\d+)\s*;?\s*$", "SELECT TOP ($2)$1", RegexOptions.IgnoreCase);
        sql = ReplacePositionalGroupBy(sql);
        sql = sql.Trim().TrimEnd(';');

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "VIEW", sql, true);
    }

    private ConvertedProgrammableObject ConvertFunction(ProgrammableObject obj, MigrationOptions options)
    {
        var raw = obj.Definition;
        var headerMatch = Regex.Match(raw,
            @"CREATE\s+(?:OR\s+REPLACE\s+)?FUNCTION\s+(?:""?(\w+)""?\.)?""?(\w+)""?\s*\(([\s\S]*)\)\s*RETURNS\s+(TABLE\s*\([\s\S]*?\)|[^\r\n]+)",
            RegexOptions.IgnoreCase);

        var bodyMatch = Regex.Match(raw, @"AS\s+\$([^$]*)\$([\s\S]*?)\$\1\$", RegexOptions.IgnoreCase);

        if (!headerMatch.Success || !bodyMatch.Success)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "FUNCTION",
                $"/* Не удалось разобрать заголовок функции PL/pgSQL:\n{raw}\n*/", false,
                "Сложный или нестандартный синтаксис CREATE FUNCTION.");
        }

        var msSchema = _mapper.FormatSchema(obj.SchemaName, options);
        var msFunc = _mapper.FormatIdentifier(obj.Name, options);
        var rawParamsStr = headerMatch.Groups[3].Value;
        var msParams = ParsePgParameters(rawParamsStr, options);
        var rawParamNames = ExtractPgParamNames(rawParamsStr);
        var returnClause = headerMatch.Groups[4].Value.Trim();
        var bodyRaw = Regex.Replace(bodyMatch.Groups[2].Value, @"(?m)^\s*#variable_conflict\s+\w+\s*$", "", RegexOptions.IgnoreCase);

        if (returnClause.StartsWith("TABLE", StringComparison.OrdinalIgnoreCase))
        {
            var inlineMatch = Regex.Match(bodyRaw, @"^\s*BEGIN\s+RETURN\s+QUERY\s+([\s\S]+?)\s*;\s*END\s*;?\s*$", RegexOptions.IgnoreCase);
            if (inlineMatch.Success && !Regex.IsMatch(inlineMatch.Groups[1].Value, @"\b(?:IF|WHILE|LOOP|DECLARE|EXCEPTION|CREATE\s+TEMP)\b", RegexOptions.IgnoreCase))
            {
                var rawSelect = inlineMatch.Groups[1].Value.Trim();
                if (!SqlAstQueryRewriter.TryRewriteSelectQuery(rawSelect, DatabaseEngineType.PostgreSql, DatabaseEngineType.MsSql, options, out var selectSql))
                {
                    selectSql = TranslateSqlExpressions(rawSelect, options);
                }

                var sb = new StringBuilder();
                sb.AppendLine($"CREATE OR ALTER FUNCTION {msSchema}.{msFunc}({string.Join(", ", msParams)})");
                sb.AppendLine("RETURNS TABLE");
                sb.AppendLine("AS");
                sb.AppendLine("RETURN (");
                sb.AppendLine(Indent(selectSql));
                sb.AppendLine(");");

                return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "FUNCTION (TVF)", sb.ToString(), true);
            }
            else
            {
                if (!PlPgSqlNativeAstTranslator.TryTranslateRoutine(raw, DatabaseEngineType.MsSql, options, rawParamNames, out _, out _, out var procBody))
                {
                    procBody = TranslatePlPgSqlBlock(bodyRaw, options, isTableFunction: true);
                }

                var sb = new StringBuilder();
                sb.AppendLine($"CREATE OR ALTER PROCEDURE {msSchema}.{msFunc}");
                if (msParams.Count != 0)
                    sb.AppendLine(Indent(string.Join(",\n", msParams)));
                sb.AppendLine("AS");
                sb.AppendLine("BEGIN");
                sb.AppendLine("    SET NOCOUNT ON;");
                sb.AppendLine(Indent(procBody));
                sb.AppendLine("END;");

                return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "PROCEDURE (из TVF)", sb.ToString(), true);
            }
        }

        var msReturnType = MapPgTypeToMsSql(returnClause);
        if (!PlPgSqlNativeAstTranslator.TryTranslateRoutine(raw, DatabaseEngineType.MsSql, options, rawParamNames, out _, out _, out var scalarBody))
        {
            scalarBody = TranslatePlPgSqlBlock(bodyRaw, options, isTableFunction: false);
        }

        var scalarSb = new StringBuilder();
        scalarSb.AppendLine($"CREATE OR ALTER FUNCTION {msSchema}.{msFunc}({string.Join(", ", msParams)})");
        scalarSb.AppendLine($"RETURNS {msReturnType}");
        scalarSb.AppendLine("AS");
        scalarSb.AppendLine("BEGIN");
        scalarSb.AppendLine(Indent(scalarBody));
        scalarSb.AppendLine("END;");

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "FUNCTION", scalarSb.ToString(), true);
    }

    private ConvertedProgrammableObject ConvertProcedure(ProgrammableObject obj, MigrationOptions options)
    {
        var raw = obj.Definition;
        var headerMatch = Regex.Match(raw,
            @"CREATE\s+(?:OR\s+REPLACE\s+)?PROCEDURE\s+(?:""?(\w+)""?\.)?""?(\w+)""?\s*\(([\s\S]*)\)\s*(?:LANGUAGE|SECURITY|SET|AS\b)",
            RegexOptions.IgnoreCase);

        var bodyMatch = Regex.Match(raw, @"AS\s+\$([^$]*)\$([\s\S]*?)\$\1\$", RegexOptions.IgnoreCase);

        if (!headerMatch.Success || !bodyMatch.Success)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "PROCEDURE",
                $"/* Не удалось разобрать процедуру PL/pgSQL:\n{raw}\n*/", false,
                "Сложный или нестандартный синтаксис CREATE PROCEDURE.");
        }

        var msSchema = _mapper.FormatSchema(obj.SchemaName, options);
        var msProc = _mapper.FormatIdentifier(obj.Name, options);
        var rawParamsStr = headerMatch.Groups[3].Value;
        var msParams = ParsePgParameters(rawParamsStr, options);
        var rawParamNames = ExtractPgParamNames(rawParamsStr);

        if (!PlPgSqlNativeAstTranslator.TryTranslateRoutine(raw, DatabaseEngineType.MsSql, options, rawParamNames, out _, out _, out var procBody))
        {
            procBody = TranslatePlPgSqlBlock(bodyMatch.Groups[2].Value, options, isTableFunction: false);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE OR ALTER PROCEDURE {msSchema}.{msProc}");
        if (msParams.Count != 0)
            sb.AppendLine(Indent(string.Join(",\n", msParams)));
        sb.AppendLine("AS");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    SET NOCOUNT ON;");
        sb.AppendLine(Indent(procBody));
        sb.AppendLine("END;");

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "PROCEDURE", sb.ToString(), true);
    }

    private ConvertedProgrammableObject ConvertTrigger(
        ProgrammableObject obj,
        MigrationOptions options,
        Dictionary<string, ProgrammableObject> triggerFuncs)
    {
        var raw = obj.Definition;
        var m = Regex.Match(raw,
            @"CREATE\s+TRIGGER\s+""?(\w+)""?\s+(BEFORE|AFTER|INSTEAD\s+OF)\s+([\w\sOR,]+?)\s+ON\s+(?:""?(\w+)""?\.)?""?(\w+)""?[\s\S]*?EXECUTE\s+(?:FUNCTION|PROCEDURE)\s+(?:""?(\w+)""?\.)?""?(\w+)""?\s*\(",
            RegexOptions.IgnoreCase);

        if (!m.Success)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER",
                $"/* Не удалось разобрать CREATE TRIGGER:\n{raw}\n*/", false,
                "Нестандартное определение триггера PostgreSQL.");
        }

        var trgName = _mapper.FormatIdentifier(m.Groups[1].Value, options);
        var timingRaw = m.Groups[2].Value.ToUpperInvariant();
        var eventsRaw = m.Groups[3].Value.ToUpperInvariant();
        var tblSchema = _mapper.FormatSchema(string.IsNullOrWhiteSpace(m.Groups[4].Value) ? obj.SchemaName : m.Groups[4].Value, options);
        var tblName = _mapper.FormatIdentifier(m.Groups[5].Value, options);
        var funcSchema = m.Groups[6].Value;
        var funcName = m.Groups[7].Value;

        var newTableMatch = Regex.Match(raw, @"\bREFERENCING\s+[\s\S]*?\bNEW\s+TABLE\s+(?:AS\s+)?""?(\w+)""?", RegexOptions.IgnoreCase);
        var oldTableMatch = Regex.Match(raw, @"\bREFERENCING\s+[\s\S]*?\bOLD\s+TABLE\s+(?:AS\s+)?""?(\w+)""?", RegexOptions.IgnoreCase);
        var whenMatch = Regex.Match(raw, @"\bWHEN\s*\(([\s\S]+?)\)\s*EXECUTE\b", RegexOptions.IgnoreCase);

        ProgrammableObject? fnObj = null;
        if (!string.IsNullOrWhiteSpace(funcSchema))
            triggerFuncs.TryGetValue($"{funcSchema}.{funcName}", out fnObj);
        fnObj ??= triggerFuncs.GetValueOrDefault(funcName);

        if (fnObj == null)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER",
                $"/* Не найдена триггерная функция {funcName} для триггера {obj.Name}:\n{raw}\n*/", false,
                $"Триггерная функция '{funcName}' не найдена в списке объектов.");
        }

        // Проверяем динамические системные переменные/JSON-функции PostgreSQL, не имеющие прямого аналога в T-SQL
        if (Regex.IsMatch(fnObj.Definition, @"\b(?:to_jsonb|row_to_json|TG_OP|TG_ARGV|TG_TABLE_NAME|TG_TABLE_SCHEMA|TG_NARGS)\b", RegexOptions.IgnoreCase))
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER",
                $"/* Динамический триггер аудита PostgreSQL (требует переписывания на FOR JSON PATH в T-SQL):\n{raw}\n\n{fnObj.Definition}\n*/",
                false,
                "Использует динамические мета-переменные/функции PostgreSQL (to_jsonb, TG_OP, TG_ARGV, TG_TABLE_NAME), требующие переписывания на FOR JSON PATH в MS SQL.");
        }

        var fnReason = DetectUnsupportedPgFeature(fnObj.Definition);
        if (fnReason != null)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER",
                $"/* Требуется ручная адаптация под T-SQL:\n{raw}\n\n{fnObj.Definition}\n*/",
                false, fnReason);
        }

        var bodyMatch = Regex.Match(fnObj.Definition, @"AS\s+\$([^$]*)\$([\s\S]*?)\$\1\$", RegexOptions.IgnoreCase);
        if (!bodyMatch.Success)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER",
                $"/* Не удалось извлечь тело функции {funcName}:\n{fnObj.Definition}\n*/", false,
                "Не удалось прочитать тело триггерной функции.");
        }

        bool isSoftDeleteCancel = Regex.IsMatch(fnObj.Definition, @"\bRETURN\s+NULL\s*;", RegexOptions.IgnoreCase)
                                  && eventsRaw.Contains("DELETE", StringComparison.OrdinalIgnoreCase);

        if (!PlPgSqlNativeAstTranslator.TryTranslateRoutine(fnObj.Definition, DatabaseEngineType.MsSql, options, Array.Empty<string>(), out _, out _, out var translatedBody))
        {
            var fnBody = Regex.Replace(bodyMatch.Groups[2].Value, @"\bRETURN\s+(?:COALESCE\s*\(\s*NEW\s*,\s*OLD\s*\)|NEW|OLD|NULL)\s*;", "", RegexOptions.IgnoreCase);
            translatedBody = TranslatePlPgSqlBlock(fnBody, options, isTableFunction: false);
        }

        if (newTableMatch.Success)
        {
            var rawNewAlias = newTableMatch.Groups[1].Value;
            var formattedNewAlias = _mapper.FormatIdentifier(rawNewAlias, options);
            translatedBody = translatedBody.Replace(formattedNewAlias, "inserted");
            translatedBody = Regex.Replace(translatedBody, $@"\b{Regex.Escape(rawNewAlias)}\b", "inserted", RegexOptions.IgnoreCase);
        }
        if (oldTableMatch.Success)
        {
            var rawOldAlias = oldTableMatch.Groups[1].Value;
            var formattedOldAlias = _mapper.FormatIdentifier(rawOldAlias, options);
            translatedBody = translatedBody.Replace(formattedOldAlias, "deleted");
            translatedBody = Regex.Replace(translatedBody, $@"\b{Regex.Escape(rawOldAlias)}\b", "deleted", RegexOptions.IgnoreCase);
        }

        translatedBody = Regex.Replace(translatedBody, @"\bRETURN\s+NULL\s*;", "", RegexOptions.IgnoreCase);
        translatedBody = Regex.Replace(translatedBody, @"\bTRUE\b", "1", RegexOptions.IgnoreCase);
        translatedBody = Regex.Replace(translatedBody, @"\bFALSE\b", "0", RegexOptions.IgnoreCase);
        translatedBody = Regex.Replace(translatedBody, @"(?:\[dbo\]\.)?\[?PgTriggerDepth\]?\s*\(\s*\)", "TRIGGER_NESTLEVEL()", RegexOptions.IgnoreCase);

        var newAssignments = new List<string>();
        translatedBody = Regex.Replace(translatedBody,
            @"SET\s+inserted\.(\[[^\]]+\])\s*=\s*([^;]+);",
            match =>
            {
                newAssignments.Add($"t.{match.Groups[1].Value} = {match.Groups[2].Value.Trim()}");
                return string.Empty;
            },
            RegexOptions.IgnoreCase);

        if (newAssignments.Count != 0)
        {
            var pkCol = _mapper.FormatIdentifier("id", options);
            var updateStmt = $"UPDATE t\nSET {string.Join(", ", newAssignments)}\nFROM {tblSchema}.{tblName} t\nINNER JOIN inserted i ON t.{pkCol} = i.{pkCol};";
            translatedBody = $"{updateStmt}\n{translatedBody}".Trim();
        }

        bool hasNewRef = Regex.IsMatch(translatedBody, @"\bNEW\.", RegexOptions.IgnoreCase);
        bool hasOldRef = Regex.IsMatch(translatedBody, @"\bOLD\.", RegexOptions.IgnoreCase);

        if (hasNewRef || hasOldRef)
        {
            translatedBody = Regex.Replace(translatedBody, @"\bNEW\.", "i.", RegexOptions.IgnoreCase);
            translatedBody = Regex.Replace(translatedBody, @"\bOLD\.", "d.", RegexOptions.IgnoreCase);
            translatedBody = Regex.Replace(translatedBody, @"\binserted\.", "i.", RegexOptions.IgnoreCase);
            translatedBody = Regex.Replace(translatedBody, @"\bdeleted\.", "d.", RegexOptions.IgnoreCase);

            if (Regex.IsMatch(translatedBody, @"\bFROM\s*\(\s*VALUES\b", RegexOptions.IgnoreCase))
            {
                var pkGuess = Regex.Match(translatedBody, @"\bi\.(\[[^\]]*Id\])", RegexOptions.IgnoreCase);
                string joinClause = hasNewRef && hasOldRef
                    ? (pkGuess.Success
                        ? $"FROM inserted AS i INNER JOIN deleted AS d ON i.{pkGuess.Groups[1].Value} = d.{pkGuess.Groups[1].Value} CROSS APPLY ("
                        : "FROM inserted AS i CROSS JOIN deleted AS d CROSS APPLY (")
                    : (hasNewRef ? "FROM inserted AS i CROSS APPLY (" : "FROM deleted AS d CROSS APPLY (");

                translatedBody = Regex.Replace(translatedBody, @"\bFROM\s*\(\s*VALUES\b", $"{joinClause}\n            VALUES", RegexOptions.IgnoreCase);
            }
        }

        if (whenMatch.Success)
        {
            var rawWhen = whenMatch.Groups[1].Value.Trim();
            if (!rawWhen.Contains("*", StringComparison.Ordinal))
            {
                var translatedWhen = TranslateSqlExpressions(rawWhen, options);
                translatedBody = $"IF ({translatedWhen})\nBEGIN\n{Indent(translatedBody.Trim())}\nEND;";
            }
        }

        string msTiming = (timingRaw.Contains("INSTEAD") || isSoftDeleteCancel) ? "INSTEAD OF" : "AFTER";
        var cleanEventsRaw = Regex.Replace(eventsRaw, @"\bOF\s+[\s\S]+$", "", RegexOptions.IgnoreCase);
        var eventsList = Regex.Split(cleanEventsRaw, @"\bOR\b", RegexOptions.IgnoreCase)
            .Select(e => e.Trim().ToUpperInvariant())
            .Where(e => e is "INSERT" or "UPDATE" or "DELETE");

        translatedBody = Regex.Replace(translatedBody, @"\bBEGIN\s*END\s*;", "BEGIN\n    RETURN;\nEND;", RegexOptions.IgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE OR ALTER TRIGGER {tblSchema}.{trgName}");
        sb.AppendLine($"ON {tblSchema}.{tblName}");
        sb.AppendLine($"{msTiming} {string.Join(", ", eventsList)}");
        sb.AppendLine("AS");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    SET NOCOUNT ON;");
        sb.AppendLine(Indent(translatedBody.Trim()));
        sb.AppendLine("END;");

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER", sb.ToString(), true);
    }

    private static List<string> ExtractPgParamNames(string rawParams)
    {
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(rawParams)) return names;

        foreach (var part in SplitTopLevelCommas(rawParams))
        {
            var m = Regex.Match(part.Trim(), @"^(?:(?:INOUT|OUT|IN|VARIADIC)\s+)?([a-zA-Z_]\w*)\s+", RegexOptions.IgnoreCase);
            if (m.Success)
                names.Add(m.Groups[1].Value);
        }
        return names;
    }

    private static List<string> SplitTopLevelCommas(string input)
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i != input.Length; i++)
        {
            if (input[i] == '(') depth++;
            else if (input[i] == ')') depth--;
            else if (input[i] == ',' && depth == 0)
            {
                parts.Add(input[start..i]);
                start = i + 1;
            }
        }
        parts.Add(input[start..]);
        return parts;
    }

    private string TranslatePlPgSqlBlock(string rawBody, MigrationOptions options, bool isTableFunction = false)
    {
        var text = rawBody.Trim();
        var result = new StringBuilder();
        var varsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1. Блок DECLARE -> DECLARE @Var Type = Default;
        var declareMatch = Regex.Match(text, @"^\s*DECLARE\b([\s\S]*?)\bBEGIN\b", RegexOptions.IgnoreCase);
        if (declareMatch.Success)
        {
            var declLines = declareMatch.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in declLines)
            {
                var m = Regex.Match(line.Trim(), @"^([a-zA-Z_]\w*)\s+([a-zA-Z0-9_\s\(\),]+?)(?:\s*:=\s*(.+))?$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    var pgVar = m.Groups[1].Value;
                    var tsVar = NormalizePgVarToTSql(pgVar, options);
                    varsMap[pgVar] = tsVar;
                    var tsType = MapPgTypeToMsSql(m.Groups[2].Value.Trim());
                    var defVal = m.Groups[3].Success ? $" = {TranslateSqlExpressions(m.Groups[3].Value.Trim(), options, varsMap)}" : "";
                    result.AppendLine($"DECLARE {tsVar} {tsType}{defVal};");
                }
            }
            text = text[declareMatch.Length..];
        }
        else
        {
            text = Regex.Replace(text, @"^\s*BEGIN\b", "", RegexOptions.IgnoreCase);
        }

        text = Regex.Replace(text, @"\bEND\s*;?\s*$", "", RegexOptions.IgnoreCase).Trim();

        // 2. Обработка исключений BEGIN ... EXCEPTION WHEN OTHERS THEN ... END; -> TRY ... CATCH
        if (Regex.IsMatch(text, @"\bEXCEPTION\s+WHEN\s+OTHERS\s+THEN\b", RegexOptions.IgnoreCase))
        {
            text = Regex.Replace(text,
                @"\bBEGIN\b([\s\S]*?)\bEXCEPTION\s+WHEN\s+OTHERS\s+THEN\b([\s\S]*?)\bEND\s*;",
                m => $"BEGIN TRY\n{m.Groups[1].Value.Trim()}\nEND TRY\nBEGIN CATCH\n{m.Groups[2].Value.Trim()}\nEND CATCH;",
                RegexOptions.IgnoreCase);
        }

        // 3. Временные таблицы CREATE TEMP TABLE tmp (...) ON COMMIT DROP; -> CREATE TABLE #Tmp (...);
        text = Regex.Replace(text,
            @"CREATE\s+(?:TEMP|TEMPORARY)\s+TABLE\s+""?(\w+)""?\s*\(([\s\S]*?)\)\s*(?:ON\s+COMMIT\s+DROP)?\s*;",
            m =>
            {
                var tmpName = $"#{MsSqlTypeMapper.ToPascalCase(m.Groups[1].Value)}";
                var cols = TranslateTempTableColumns(m.Groups[2].Value, options);
                return $"CREATE TABLE {tmpName} ({cols});";
            },
            RegexOptions.IgnoreCase);

        text = Regex.Replace(text, @"DROP\s+TABLE\s+IF\s+EXISTS\s+""?(\w+)""?\s*;",
            m => $"DROP TABLE IF EXISTS #{MsSqlTypeMapper.ToPascalCase(m.Groups[1].Value)};", RegexOptions.IgnoreCase);

        // 4. Присваивания var := expr; -> SET @Var = expr;
        text = Regex.Replace(text, @"(?m)^(\s*)([a-zA-Z_]\w*)\s*:=\s*([^;]+);", m =>
        {
            var indent = m.Groups[1].Value;
            var vName = m.Groups[2].Value;
            var tsVar = varsMap.TryGetValue(vName, out var mapped) ? mapped : NormalizePgVarToTSql(vName, options);
            var expr = TranslateSqlExpressions(m.Groups[3].Value.Trim(), options, varsMap);
            return $"{indent}SET {tsVar} = {expr};";
        });

        // 5. Циклы WHILE cond LOOP ... END LOOP; -> WHILE cond BEGIN ... END;
        text = Regex.Replace(text, @"\bWHILE\s+(.+?)\s+LOOP\b", m =>
            $"WHILE {TranslateSqlExpressions(m.Groups[1].Value, options, varsMap)}\nBEGIN", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bEND\s+LOOP\s*;", "END;", RegexOptions.IgnoreCase);

        // 6. Ветвления IF / ELSEIF / ELSIF / ELSE / END IF; (не трогая ELSE внутри CASE ... END!)
        text = Regex.Replace(text, @"\bELS(?:E\s*)?IF\s+([\s\S]+?)\s+THEN\b", m =>
            $"END\nELSE IF {TranslateSqlExpressions(m.Groups[1].Value, options, varsMap)}\nBEGIN", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bIF\s+([\s\S]+?)\s+THEN\b", m =>
            $"IF {TranslateSqlExpressions(m.Groups[1].Value, options, varsMap)}\nBEGIN", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bEND\s+IF\s*;", "END;", RegexOptions.IgnoreCase);

        var blockStack = new Stack<string>();
        text = Regex.Replace(text, @"\b(CASE|ELSE(?!\s+IF)|END)\b", match =>
        {
            var token = match.Groups[1].Value;
            var upper = token.ToUpperInvariant();

            if (upper == "CASE")
            {
                blockStack.Push("CASE");
                return token;
            }
            if (upper == "ELSE")
            {
                if (blockStack.Count > 0 && blockStack.Peek() == "CASE")
                    return token;
                return "END\nELSE\nBEGIN";
            }
            if (upper == "END")
            {
                if (blockStack.Count > 0 && blockStack.Peek() == "CASE")
                    blockStack.Pop();
                return token;
            }
            return token;
        }, RegexOptions.IgnoreCase);

        // 7. Разворачиваем RETURN QUERY SELECT ... с приоритетом AST-реврайтера
        text = Regex.Replace(text,
            @"RETURN\s+QUERY\s+(?:SELECT\s+[\s\S]+?\s+FROM\s*\(\s*([\s\S]+?)\s*\)\s+AS\s+_res|([\s\S]+?))\s*;",
            m =>
            {
                var rawQuery = m.Groups[1].Success ? m.Groups[1].Value.Trim() : m.Groups[2].Value.Trim();
                if (SqlAstQueryRewriter.TryRewriteSelectQuery(rawQuery, DatabaseEngineType.PostgreSql, DatabaseEngineType.MsSql, options, out var astQuery))
                    return astQuery + ";";
                return TranslateSqlExpressions(rawQuery, options, varsMap) + ";";
            },
            RegexOptions.IgnoreCase);

        // 8. Оставшиеся SQL-выражения и запросы
        text = TranslateSqlExpressions(text, options, varsMap);

        result.Append(text);
        return result.ToString().Trim();
    }

    private string TranslateSqlExpressions(string sql, MigrationOptions options, Dictionary<string, string>? varsMap = null)
    {
        // 1. Убираем приведения типов Postgres (::text, ::numeric, ::character varying)
        sql = Regex.Replace(sql, @"::[a-zA-Z0-9_]+(?:\s+varying)?(?:\s*\([^)]*\))?", "", RegexOptions.IgnoreCase);

        // 2. CROSS JOIN LATERAL / LEFT JOIN LATERAL -> CROSS APPLY / OUTER APPLY + убираем алиасы колонок b(c1, c2)
        sql = Regex.Replace(sql, @"\bCROSS\s+JOIN\s+LATERAL\b", "CROSS APPLY", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bLEFT\s+(?:OUTER\s+)?JOIN\s+LATERAL\s+([\s\S]+?)\s+ON\s+TRUE\b", "OUTER APPLY $1", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"(\b(?:CROSS|OUTER)\s+APPLY\s+[^\s(]+\([^)]*\)\s+\w+)\s*\([^)]+\)", "$1", RegexOptions.IgnoreCase);

        // 3. Вызовы функций со схемой: "public"."fn_name"(...) или public.fn_name(...) -> [dbo].[FnName](...)
        sql = Regex.Replace(sql, @"(?:""?public""?|""?dbo""?)\.""?([a-zA-Z_][a-zA-Z0-9_]*)""?\s*\(", m =>
        {
            var fn = _mapper.FormatIdentifier(m.Groups[1].Value, options);
            return $"[dbo].{fn}(";
        }, RegexOptions.IgnoreCase);

        // 4. Функции и булевы литералы Postgres -> T-SQL
        sql = Regex.Replace(sql, @"\(\s*CURRENT_TIMESTAMP\s+AT\s+TIME\s+ZONE\s+'UTC'\s*\)", "SYSUTCDATETIME()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bCURRENT_TIMESTAMP\b", "SYSDATETIME()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bNOW\s*\(\s*\)", "SYSDATETIME()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bCOALESCE\s*\(", "ISNULL(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bLENGTH\s*\(", "LEN(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bgen_random_uuid\s*\(\s*\)", "NEWID()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bSQLERRM\b", "ERROR_MESSAGE()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bSQLSTATE\b", "ERROR_NUMBER()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bILIKE\b", "LIKE", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bREPEAT\s*\(", "REPLICATE(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bSTRPOS\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "CHARINDEX($2, $1)", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bTRUE\b", "1", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bFALSE\b", "0", RegexOptions.IgnoreCase);

        // 5. Заменяем двойные кавычки "..." -> [PascalCase]
        sql = Regex.Replace(sql, @"""([^""]+)""", m =>
        {
            var id = m.Groups[1].Value;
            if (id.Equals("public", StringComparison.OrdinalIgnoreCase) || id.Equals("dbo", StringComparison.OrdinalIgnoreCase))
                return "[dbo]";
            return _mapper.FormatIdentifier(id, options);
        });

        // 6. Заменяем переменные p_param -> @Param и неэкранированные идентификаторы snake_case -> [PascalCase]
        sql = Regex.Replace(sql, @"('[^']*')|(\[[^\]]+\])|\b(p_[a-z0-9_]+)\b|\b([a-z_][a-z0-9_]*)\b(\s*\()?", m =>
        {
            if (m.Groups[1].Success) return m.Groups[1].Value;
            if (m.Groups[2].Success) return m.Groups[2].Value;

            if (m.Groups[3].Success)
            {
                var pgVar = m.Groups[3].Value;
                if (varsMap != null && varsMap.TryGetValue(pgVar, out var mappedVar))
                    return mappedVar;
                return NormalizePgVarToTSql(pgVar, options);
            }

            var word = m.Groups[4].Value;
            bool isFuncCall = m.Groups[5].Success;

            if (SqlKeywords.Contains(word))
                return word + (isFuncCall ? m.Groups[5].Value : "");

            if (varsMap != null && varsMap.TryGetValue(word, out var localVar))
                return localVar;

            var formatted = options.ConvertIdentifiersToSnakeCase
                ? _mapper.FormatIdentifier(word, options)
                : word;

            // Проверяем, не стоит ли перед словом ключевое слово AS (например, AS v(col1, col2))
            var prefix = sql[..m.Index].TrimEnd();
            bool isAliasAfterAs = Regex.IsMatch(prefix, @"\bAS$", RegexOptions.IgnoreCase);

            if (isFuncCall && !isAliasAfterAs)
                return $"[dbo].{formatted}(";

            return formatted + (isFuncCall ? "(" : "");
        });

        // 7. Переводим PostgreSQL DELETE FROM tbl alias USING other_tbl other_alias WHERE cond -> DELETE alias FROM tbl alias INNER JOIN other_tbl other_alias ON cond
        sql = Regex.Replace(sql,
            @"\bDELETE\s+FROM\s+(\[[^\]]+\]\.\[[^\]]+\])\s+(?:AS\s+)?(\[[^\]]+\])\s+USING\s+(\[[^\]]+\](?:\.\[[^\]]+\])?)\s+(?:AS\s+)?(\[[^\]]+\])\s+WHERE\s+([\s\S]+?)(?=;|$)",
            "DELETE $2 FROM $1 AS $2 INNER JOIN $3 AS $4 ON $5",
            RegexOptions.IgnoreCase);

        // 8. Переводим RAISE EXCEPTION 'msg' [USING ...]; -> THROW 50000, N'msg', 1;
        sql = Regex.Replace(sql,
            @"\bRAISE\s+EXCEPTION\s+'([^']*)'(?:\s+USING\s+[^;]+)?\s*;",
            "THROW 50000, N'$1', 1;",
            RegexOptions.IgnoreCase);

        // 9. Исправляем случайный префикс [Public]. на [dbo].
        sql = Regex.Replace(sql, @"\[Public\]\.", "[dbo].", RegexOptions.IgnoreCase);

        // 10. Переводим PostgreSQL UPDATE [dbo].[Table] AS [Alias] SET ... WHERE ... -> UPDATE [Alias] SET ... FROM [dbo].[Table] AS [Alias] WHERE ...
        sql = Regex.Replace(sql,
            @"\bUPDATE\s+(\[[^\]]+\]\.\[[^\]]+\])\s+AS\s+(\[[^\]]+\])\s+SET\s+([\s\S]+)\s+WHERE\s+([^;]+?)\s*(?=;|$)",
            "UPDATE $2 SET $3 FROM $1 AS $2 WHERE $4",
            RegexOptions.IgnoreCase);

        return sql;
    }

    private List<string> ParsePgParameters(string paramsBlock, MigrationOptions options)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(paramsBlock)) return result;

        var parts = SplitTopLevelCommas(paramsBlock);
        foreach (var part in parts)
        {
            var clean = part.Trim();
            if (string.IsNullOrEmpty(clean)) continue;

            // Формат PG: [IN|OUT|INOUT] p_name type [DEFAULT val]
            var m = Regex.Match(clean, @"^(?:(INOUT|OUT|IN)\s+)?([a-zA-Z_]\w*)\s+([a-zA-Z0-9_\s\(\),]+?)(?:\s+DEFAULT\s+(.+))?$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var dir = m.Groups[1].Value.ToUpperInvariant() is "OUT" or "INOUT" ? " OUTPUT" : "";
                var pName = NormalizePgVarToTSql(m.Groups[2].Value, options);
                var pType = MapPgTypeToMsSql(m.Groups[3].Value.Trim());
                var defVal = m.Groups[4].Success ? $" = {TranslateSqlExpressions(m.Groups[4].Value.Trim(), options)}" : "";

                result.Add($"{pName} {pType}{defVal}{dir}");
            }
        }

        return result;
    }

    private string TranslateTempTableColumns(string colsBlock, MigrationOptions options)
    {
        var parts = Regex.Split(colsBlock, @",(?![^(]*\))");
        var res = new List<string>();
        foreach (var part in parts)
        {
            var m = Regex.Match(part.Trim(), @"^""?(\w+)""?\s+(.+)$");
            if (m.Success)
            {
                var colName = _mapper.FormatIdentifier(m.Groups[1].Value, options);
                var colType = MapPgTypeToMsSql(m.Groups[2].Value.Trim());
                res.Add($"{colName} {colType}");
            }
        }
        return string.Join(", ", res);
    }

    private string MapPgTypeToMsSql(string pgTypeRaw)
    {
        var clean = pgTypeRaw.Trim().ToLowerInvariant();
        int parenIdx = clean.IndexOf('(');
        var baseType = parenIdx > 0 ? clean[..parenIdx].Trim() : clean;
        var args = parenIdx > 0 ? clean[parenIdx..] : "";
        return baseType switch
        {
            "integer" or "int4" or "int" => "INT",
            "bigint" or "int8" => "BIGINT",
            "smallint" or "int2" => "SMALLINT",
            "boolean" or "bool" => "BIT",
            "numeric" or "decimal" => string.IsNullOrEmpty(args) ? "DECIMAL(18,2)" : $"DECIMAL{args}",
            "real" or "float4" => "REAL",
            "double precision" or "float8" => "FLOAT",
            "character varying" or "varchar" => string.IsNullOrEmpty(args) ? "NVARCHAR(MAX)" : $"NVARCHAR{args}",
            "character" or "char" => string.IsNullOrEmpty(args) ? "NCHAR(1)" : $"NCHAR{args}",
            "text" => "NVARCHAR(MAX)",
            "timestamp without time zone" or "timestamp" => "DATETIME2",
            "timestamp with time zone" or "timestamptz" => "DATETIMEOFFSET",
            "date" => "DATE",
            "time without time zone" or "time" => "TIME",
            "uuid" => "UNIQUEIDENTIFIER",
            "bytea" => "VARBINARY(MAX)",
            _ => "NVARCHAR(MAX)"
        };
    }
    private static string NormalizePgVarToTSql(string pgVar, MigrationOptions options)
    {
        var name = pgVar.StartsWith("p_", StringComparison.OrdinalIgnoreCase)
        ? pgVar[2..]
        : pgVar.TrimStart('@');
        var formatted = options.ConvertIdentifiersToSnakeCase
        ? MsSqlTypeMapper.ToPascalCase(name)
        : name;
        return $"@{formatted}";
    }

    private static string? DetectUnsupportedPgFeature(string sql)
    {
        if (Regex.IsMatch(sql, @"(?:->>|->|@>|\bjsonb_to_recordset\b|\bjsonb_typeof\b|\bjsonb_array_elements\b)", RegexOptions.IgnoreCase))
            return "Использует специфичные JSONB-функции и операторы PostgreSQL (jsonb_to_recordset, jsonb_typeof, ->>), требующие переписывания на OPENJSON / ISJSON в MS SQL.";

        if (Regex.IsMatch(sql, @"\bCREATE\s+(?:TEMP|TEMPORARY)\s+TABLE\b[\s\S]+?\bAS\s+SELECT\b", RegexOptions.IgnoreCase))
            return "Использует создание временной таблицы через CREATE TEMP TABLE ... AS SELECT, требующее переписывания на SELECT ... INTO #TempTable в MS SQL.";

        if (Regex.IsMatch(sql, @"\bINSERT\s+INTO\b[\s\S]+?\bSELECT\b[\s\S]+?\bON\s+CONFLICT\b", RegexOptions.IgnoreCase))
            return "Использует массовый UPSERT из выборки (INSERT ... SELECT ... ON CONFLICT), требующий переписывания на оператор MERGE INTO ... USING (SELECT ...) в MS SQL.";

        if (Regex.IsMatch(sql, @"\bRETURNING\b", RegexOptions.IgnoreCase) &&
            Regex.IsMatch(sql, @"\bEXCEPTION\s+WHEN\b", RegexOptions.IgnoreCase))
            return "Использует транзакционную логику PL/pgSQL с RETURNING и блоками EXCEPTION (аналог SAVEPOINT), требующую адаптации под OUTPUT и SAVE TRANSACTION в MS SQL.";

        if (Regex.IsMatch(sql, @"\bSELECT\b[\s\S]+?\bINTO\b[\s\S]+?\bFROM\b", RegexOptions.IgnoreCase) &&
            Regex.IsMatch(sql, @"\bCREATE\s+(?:OR\s+REPLACE\s+)?FUNCTION\b[\s\S]+?\bRETURNS\s+TRIGGER\b", RegexOptions.IgnoreCase))
            return "Использует построчную выборку SELECT ... INTO var и генерацию исключений RAISE EXCEPTION в триггере, требующую переписывания под табличные inserted/deleted в MS SQL.";

        return null;
    }

    private static string Indent(string text)
    {
        return string.Join("\n", text.Split('\n').Select(line => "    " + line.TrimEnd()));
    }
}