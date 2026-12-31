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
        var rawSql = obj.Definition;
        bool hasUnsupported = Regex.IsMatch(rawSql, @"\b(?:UNNEST|ARRAY|JSONB?|GENERATE_SERIES)\b", RegexOptions.IgnoreCase);

        var msSchema = _mapper.FormatSchema(obj.SchemaName, options);
        var msView = _mapper.FormatIdentifier(obj.Name, options);

        var sql = Regex.Replace(rawSql,
            @"CREATE\s+(?:OR\s+REPLACE\s+)?VIEW\s+(?:""?\w+""?\.)?""?\w+""?\s+AS",
            $"CREATE OR ALTER VIEW {msSchema}.{msView} AS",
            RegexOptions.IgnoreCase);

        sql = TranslateSqlExpressions(sql, options);

        // LIMIT N -> TOP (N) в SELECT
        sql = Regex.Replace(sql,
            @"\bSELECT\b([\s\S]*?)\bLIMIT\s+(\d+)\s*;?\s*$",
            "SELECT TOP ($2)$1",
            RegexOptions.IgnoreCase);

        sql = sql.Trim().TrimEnd(';');

        return new ConvertedProgrammableObject(
            $"{obj.SchemaName}.{obj.Name}",
            "VIEW",
            sql,
            !hasUnsupported,
            hasUnsupported ? "Использует массивы или JSONB PostgreSQL — требуется ручная адаптация." : null);
    }
    private ConvertedProgrammableObject ConvertFunction(ProgrammableObject obj, MigrationOptions options)
    {
        var raw = obj.Definition;

        var headerMatch = Regex.Match(raw,
            @"CREATE\s+(?:OR\s+REPLACE\s+)?FUNCTION\s+(?:""?(\w+)""?\.)?""?(\w+)""?\s*\(([\s\S]*?)\)\s*RETURNS\s+(TABLE\s*\([\s\S]*?\)|[^\r\n]+)",
            RegexOptions.IgnoreCase);

        var bodyMatch = Regex.Match(raw, @"AS\s+\$([^$]*)\$([\s\S]*?)\$\1\$", RegexOptions.IgnoreCase);

        if (!headerMatch.Success || !bodyMatch.Success)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "FUNCTION",
                $"/*\n{raw}\n*/", false, "Не удалось разобрать заголовок или тело функции PL/pgSQL.");
        }

        var msSchema = _mapper.FormatSchema(obj.SchemaName, options);
        var msFuncName = _mapper.FormatIdentifier(obj.Name, options);
        var msParams = ParsePgParameters(headerMatch.Groups[3].Value, options);
        var returnClause = headerMatch.Groups[4].Value.Trim();
        var bodyRaw = bodyMatch.Groups[2].Value;

        bodyRaw = Regex.Replace(bodyRaw, @"(?m)^\s*#variable_conflict\s+\w+\s*$", "", RegexOptions.IgnoreCase);

        // Если функция возвращает таблицу (RETURNS TABLE)
        if (returnClause.StartsWith("TABLE", StringComparison.OrdinalIgnoreCase))
        {
            // Проверяем, состоит ли она из одного простого RETURN QUERY SELECT ... -> делаем Inline TVF
            var singleQueryMatch = Regex.Match(bodyRaw,
                @"^\s*BEGIN\s+RETURN\s+QUERY\s+([\s\S]+?);\s*END\s*;?\s*$",
                RegexOptions.IgnoreCase);

            if (singleQueryMatch.Success && !Regex.IsMatch(bodyRaw, @"\b(?:IF|WHILE|LOOP|TEMP|EXCEPTION)\b", RegexOptions.IgnoreCase))
            {
                var selectSql = singleQueryMatch.Groups[1].Value.Trim();
                var wrapperMatch = Regex.Match(selectSql,
                    @"^SELECT\s+[\s\S]+?\s+FROM\s*\(\s*([\s\S]+?)\s*\)\s+AS\s+_res$",
                    RegexOptions.IgnoreCase);
                if (wrapperMatch.Success)
                    selectSql = wrapperMatch.Groups[1].Value.Trim();

                selectSql = TranslateSqlExpressions(selectSql, options);

                var sb = new StringBuilder();
                sb.AppendLine($"CREATE OR ALTER FUNCTION {msSchema}.{msFuncName}({string.Join(", ", msParams)})");
                sb.AppendLine("RETURNS TABLE");
                sb.AppendLine("AS");
                sb.AppendLine("RETURN (");
                sb.AppendLine(Indent(selectSql));
                sb.AppendLine(");");

                return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "FUNCTION", sb.ToString(), true);
            }

            // Многострочная табличная функция (с IF, WHILE, TRY/CATCH, #temp) -> в MS SQL это PROCEDURE!
            var procBody = TranslatePlPgSqlBlock(bodyRaw, options, isTableFunction: true);
            var procSb = new StringBuilder();
            procSb.AppendLine($"CREATE OR ALTER PROCEDURE {msSchema}.{msFuncName}");
            if (msParams.Count > 0)
            {
                procSb.AppendLine(Indent(string.Join(",\n", msParams)));
            }
            procSb.AppendLine("AS");
            procSb.AppendLine("BEGIN");
            procSb.AppendLine("    SET NOCOUNT ON;");
            procSb.AppendLine(Indent(procBody));
            procSb.AppendLine("END;");

            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "PROCEDURE (из FUNC)", procSb.ToString(), true);
        }

        // Скалярная функция
        var msReturnType = MapPgTypeToMsSql(returnClause);
        var translatedBody = TranslatePlPgSqlBlock(bodyRaw, options, isTableFunction: false);

        var scalarSb = new StringBuilder();
        scalarSb.AppendLine($"CREATE OR ALTER FUNCTION {msSchema}.{msFuncName}({string.Join(", ", msParams)})");
        scalarSb.AppendLine($"RETURNS {msReturnType}");
        scalarSb.AppendLine("AS");
        scalarSb.AppendLine("BEGIN");
        scalarSb.AppendLine(Indent(translatedBody));
        scalarSb.AppendLine("END;");

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "FUNCTION", scalarSb.ToString(), true);
    }

    private ConvertedProgrammableObject ConvertProcedure(ProgrammableObject obj, MigrationOptions options)
    {
        var raw = obj.Definition;

        var headerMatch = Regex.Match(raw,
            @"CREATE\s+(?:OR\s+REPLACE\s+)?PROCEDURE\s+(?:""?(\w+)""?\.)?""?(\w+)""?\s*\(([\s\S]*?)\)",
            RegexOptions.IgnoreCase);

        var bodyMatch = Regex.Match(raw, @"AS\s+\$([^$]*)\$([\s\S]*?)\$\1\$", RegexOptions.IgnoreCase);

        if (!headerMatch.Success || !bodyMatch.Success)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "PROCEDURE",
                $"/*\n{raw}\n*/", false, "Не удалось разобрать заголовок или тело процедуры PL/pgSQL.");
        }

        var msSchema = _mapper.FormatSchema(obj.SchemaName, options);
        var msProcName = _mapper.FormatIdentifier(obj.Name, options);
        var msParams = ParsePgParameters(headerMatch.Groups[3].Value, options);
        var translatedBody = TranslatePlPgSqlBlock(bodyMatch.Groups[2].Value, options, isTableFunction: false);

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE OR ALTER PROCEDURE {msSchema}.{msProcName}");
        if (msParams.Count > 0)
        {
            sb.AppendLine(Indent(string.Join(",\n", msParams)));
        }
        sb.AppendLine("AS");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    SET NOCOUNT ON;");
        sb.AppendLine(Indent(translatedBody));
        sb.AppendLine("END;");

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "PROCEDURE", sb.ToString(), true);
    }

    private ConvertedProgrammableObject ConvertTrigger(
        ProgrammableObject obj,
        MigrationOptions options,
        Dictionary<string, ProgrammableObject> triggerFuncs)
    {
        // Парсим pg_get_triggerdef: CREATE TRIGGER name BEFORE/AFTER INSERT ON schema.table FOR EACH ROW EXECUTE FUNCTION schema.fn()
        var m = Regex.Match(obj.Definition,
            @"CREATE\s+TRIGGER\s+""?(\w+)""?\s+(BEFORE|AFTER|INSTEAD\s+OF)\s+([\w\sOR]+?)\s+ON\s+(?:""?(\w+)""?\.)?""?(\w+)""?[\s\S]*?EXECUTE\s+(?:FUNCTION|PROCEDURE)\s+(?:""?(\w+)""?\.)?""?(\w+)""?\s*\(",
            RegexOptions.IgnoreCase);

        if (!m.Success)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER",
                $"/*\n{obj.Definition}\n*/", false, "Не удалось разобрать определение триггера PostgreSQL.");
        }

        var trgName = m.Groups[1].Value;
        var timing = m.Groups[2].Value.ToUpperInvariant().Contains("INSTEAD") ? "INSTEAD OF" : "AFTER";
        var eventsRaw = m.Groups[3].Value;
        var tableSchema = string.IsNullOrWhiteSpace(m.Groups[4].Value) ? obj.SchemaName : m.Groups[4].Value;
        var tableName = m.Groups[5].Value;
        var funcSchema = string.IsNullOrWhiteSpace(m.Groups[6].Value) ? obj.SchemaName : m.Groups[6].Value;
        var funcName = m.Groups[7].Value;

        var msSchema = _mapper.FormatSchema(tableSchema, options);
        var msTable = _mapper.FormatIdentifier(tableName, options);
        var msTrgName = _mapper.FormatIdentifier(trgName, options);

        var events = Regex.Split(eventsRaw, @"\bOR\b", RegexOptions.IgnoreCase)
            .Select(e => e.Trim().ToUpperInvariant())
            .Where(e => e is "INSERT" or "UPDATE" or "DELETE");

        triggerFuncs.TryGetValue($"{funcSchema}.{funcName}", out var fnObj);
        fnObj ??= triggerFuncs.GetValueOrDefault(funcName);

        if (fnObj == null)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER",
                $"/*\n{obj.Definition}\n*/", false, $"Не найдена триггерная функция {funcName}.");
        }

        var bodyMatch = Regex.Match(fnObj.Definition, @"AS\s+\$([^$]*)\$([\s\S]*?)\$\1\$", RegexOptions.IgnoreCase);
        var rawBody = bodyMatch.Success ? bodyMatch.Groups[2].Value : "";

        // Убираем RETURN COALESCE(NEW, OLD); / RETURN NEW;
        rawBody = Regex.Replace(rawBody, @"\bRETURN\s+(?:COALESCE\s*\(\s*NEW\s*,\s*OLD\s*\)|NEW|OLD)\s*;", "", RegexOptions.IgnoreCase);

        var translatedBody = TranslatePlPgSqlBlock(rawBody, options, isTableFunction: false);

        // Переводим присваивания NEW.[Col] := expr; в UPDATE t SET [Col] = expr FROM [dbo].[Table] t INNER JOIN inserted i ON t.[Id] = i.[Id];
        var newAssignments = new List<string>();
        translatedBody = Regex.Replace(translatedBody,
            @"SET\s+NEW\.(\[[^\]]+\])\s*=\s*([^;]+);",
            match =>
            {
                var col = match.Groups[1].Value;
                var val = match.Groups[2].Value.Trim();
                newAssignments.Add($"t.{col} = {val}");
                return string.Empty;
            },
            RegexOptions.IgnoreCase);

        if (newAssignments.Count > 0)
        {
            var pkCol = _mapper.FormatIdentifier("id", options);
            var updateStmt = $"UPDATE t\nSET {string.Join(", ", newAssignments)}\nFROM {msSchema}.{msTable} t\nINNER JOIN inserted i ON t.{pkCol} = i.{pkCol};";
            translatedBody = (updateStmt + "\n" + translatedBody).Trim();
        }

        translatedBody = Regex.Replace(translatedBody, @"\bNEW\.", "inserted.", RegexOptions.IgnoreCase);
        translatedBody = Regex.Replace(translatedBody, @"\bOLD\.", "deleted.", RegexOptions.IgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE OR ALTER TRIGGER {msSchema}.{msTrgName}");
        sb.AppendLine($"ON {msSchema}.{msTable}");
        sb.AppendLine($"{timing} {string.Join(", ", events)}");
        sb.AppendLine("AS");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    SET NOCOUNT ON;");
        sb.AppendLine(Indent(translatedBody));
        sb.AppendLine("END;");

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER", sb.ToString(), true);
    }
    private string TranslatePlPgSqlBlock(string rawBody, MigrationOptions options, bool isTableFunction)
    {
        var text = rawBody.Trim();
        var varsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var declareMatch = Regex.Match(text, @"^\s*DECLARE\b([\s\S]*?)\bBEGIN\b", RegexOptions.IgnoreCase);
        var tsqlDecls = new List<string>();

        if (declareMatch.Success)
        {
            var declSection = declareMatch.Groups[1].Value;
            foreach (var line in declSection.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var clean = line.Trim();
                if (string.IsNullOrEmpty(clean)) continue;

                var m = Regex.Match(clean, @"^([a-zA-Z_]\w*)\s+([a-zA-Z0-9_\s\(\),]+?)(?:\s*:=\s*(.+))?$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    var pgVar = m.Groups[1].Value;
                    var tsVar = NormalizePgVarToTSql(pgVar, options);
                    varsMap[pgVar] = tsVar;

                    var tsType = MapPgTypeToMsSql(m.Groups[2].Value.Trim());
                    var defVal = m.Groups[3].Success ? $" = {TranslateSqlExpressions(m.Groups[3].Value.Trim(), options, varsMap)}" : "";
                    tsqlDecls.Add($"DECLARE {tsVar} {tsType}{defVal};");
                }
            }
            text = text[declareMatch.Length..];
        }
        else
        {
            text = Regex.Replace(text, @"^\s*BEGIN\b", "", RegexOptions.IgnoreCase);
        }

        text = Regex.Replace(text, @"\bEND\s*;?\s*$", "", RegexOptions.IgnoreCase).Trim();

        // 1. Временные таблицы CREATE TEMP TABLE (до общего перевода выражений, чтобы не портить типы колонок)
        text = Regex.Replace(text,
            @"CREATE\s+(?:TEMP|TEMPORARY)\s+TABLE\s+""?(\w+)""?\s*\(([\s\S]*?)\)\s*(?:ON\s+COMMIT\s+DROP)?\s*;",
            m =>
            {
                var tmpName = "#" + MsSqlTypeMapper.ToPascalCase(m.Groups[1].Value);
                var cols = TranslateTempTableColumns(m.Groups[2].Value, options);
                return $"CREATE TABLE {tmpName} ({cols});";
            },
            RegexOptions.IgnoreCase);

        // 2. Переводим выражения и функции
        text = TranslateSqlExpressions(text, options, varsMap);

        // 3. Присваивания var := expr -> SET @Var = expr
        text = Regex.Replace(text, @"(?m)^(\s*)(@[a-zA-Z_]\w*|NEW\.\[[^\]]+\])\s*:=\s*([^;]+);", "$1SET $2 = $3;");

        // 4. Циклы WHILE
        text = Regex.Replace(text, @"\bWHILE\s+(.+?)\s+LOOP\b", "WHILE $1\nBEGIN", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bEND\s+LOOP\s*;", "END;", RegexOptions.IgnoreCase);

        // 5. Сначала обрабатываем EXCEPTION WHEN OTHERS THEN -> BEGIN TRY ... END TRY BEGIN CATCH ... END CATCH
        // (снимая внутреннюю обёртку BEGIN ... END;, которую Postgres ставит вокруг блока с EXCEPTION)
        if (Regex.IsMatch(text, @"\bEXCEPTION\s+WHEN\s+OTHERS\s+THEN\b", RegexOptions.IgnoreCase))
        {
            text = Regex.Replace(text,
                @"\bBEGIN\b([\s\S]*?)\bEXCEPTION\s+WHEN\s+OTHERS\s+THEN\b([\s\S]*?)\bEND\s*;",
                m =>
                {
                    var tryPart = Indent(m.Groups[1].Value.Trim());
                    var catchPart = Indent(m.Groups[2].Value.Trim());
                    return $"BEGIN TRY\n{tryPart}\nEND TRY\nBEGIN CATCH\n{catchPart}\nEND CATCH;";
                },
                RegexOptions.IgnoreCase);
        }

        // 6. Ветвления IF / ELSEIF / ELSIF / ELSE / END IF; (не трогая ELSE внутри CASE ... END!)
        text = Regex.Replace(text, @"\bELS(?:E\s*)?IF\s+([\s\S]+?)\s+THEN\b", "END\nELSE IF $1\nBEGIN", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bIF\s+([\s\S]+?)\s+THEN\b", "IF $1\nBEGIN", RegexOptions.IgnoreCase);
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
                    return token; // ELSE внутри CASE оставляем как ELSE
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

        // 7. Разворачиваем RETURN QUERY SELECT _res.col FROM (INNER_SELECT) AS _res; -> INNER_SELECT;
        text = Regex.Replace(text,
            @"RETURN\s+QUERY\s+SELECT\s+[\s\S]+?\s+FROM\s*\(\s*([\s\S]+?)\s*\)\s+AS\s+_res\s*;",
            "$1;",
            RegexOptions.IgnoreCase);

        text = Regex.Replace(text, @"\bRETURN\s+QUERY\s+", "", RegexOptions.IgnoreCase);

        var result = new StringBuilder();
        if (tsqlDecls.Count > 0)
        {
            foreach (var d in tsqlDecls) result.AppendLine(d);
        }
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

        // 4. Функции Postgres -> T-SQL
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

        // 5. Заменяем двойные кавычки "..." -> [PascalCase]
        sql = Regex.Replace(sql, @"""([^""]+)""", m =>
        {
            var id = m.Groups[1].Value;
            if (id.Equals("public", StringComparison.OrdinalIgnoreCase) || id.Equals("dbo", StringComparison.OrdinalIgnoreCase))
                return "[dbo]";
            return _mapper.FormatIdentifier(id, options);
        });

        // 6. Заменяем переменные p_param -> @Param и неэкранированные идентификаторы snake_case -> [PascalCase]
        // Игнорируем строки '...', уже экранированные [Ident] и вызовы функций без схемы (добавляя [dbo].)
        sql = Regex.Replace(sql, @"('[^']*')|(\[[^\]]+\])|\b(p_[a-z0-9_]+)\b|\b([a-z_][a-z0-9_]*)\b(\s*\()?", m =>
        {
            if (m.Groups[1].Success) return m.Groups[1].Value;
            if (m.Groups[2].Success) return m.Groups[2].Value; // Уже в квадратных скобках [dbo] — не трогаем!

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

            // В MS SQL вызов скалярной пользовательской функции требует префикса [dbo].
            if (isFuncCall)
                return $"[dbo].{formatted}(";

            return formatted;
        });

        return sql;
    }

    private List<string> ParsePgParameters(string paramsBlock, MigrationOptions options)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(paramsBlock)) return result;

        var parts = Regex.Split(paramsBlock, @",(?![^(]*\))");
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
    private static string Indent(string text)
    {
        return string.Join("\n", text.Split('\n').Select(line => "    " + line.TrimEnd()));
    }
}