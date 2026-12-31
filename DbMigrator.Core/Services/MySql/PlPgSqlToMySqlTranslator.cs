using System.Text;
using System.Text.RegularExpressions;
using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.Postgres;

namespace DbMigrator.Core.Services.MySql;

public class PlPgSqlToMySqlTranslator : IProgrammabilityTranslator
{
    private readonly MySqlTypeMapper _mapper = new();

    private static readonly HashSet<string> SqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "IN", "IS", "NULL", "AS", "ON",
        "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "JOIN", "GROUP", "BY",
        "ORDER", "ASC", "DESC", "HAVING", "DISTINCT", "LIMIT", "UNION", "ALL", "CASE",
        "WHEN", "THEN", "ELSE", "END", "BETWEEN", "LIKE", "EXISTS", "CAST", "IFNULL",
        "CHAR_LENGTH", "NOW", "UTC_TIMESTAMP", "UUID", "COUNT", "SUM", "AVG", "MIN", "MAX",
        "IF", "LOCATE", "REPEAT", "LATERAL", "SUBSTRING", "CONCAT"
    };

    public List<ConvertedProgrammableObject> ConvertBatch(IEnumerable<ProgrammableObject> objects, MigrationOptions options)
    {
        var list = objects.ToList();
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
            sb.AppendLine();
            sb.AppendLine("-- --------------------------------------------------------------------");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private string FormatObjName(string schema, string name, MigrationOptions options)
    {
        bool isDefault = schema.Equals("public", StringComparison.OrdinalIgnoreCase) ||
                         schema.Equals("dbo", StringComparison.OrdinalIgnoreCase);
        var raw = isDefault ? name : $"{schema}_{name}";
        return _mapper.FormatIdentifier(raw, options);
    }

    private ConvertedProgrammableObject ConvertSingle(
        ProgrammableObject obj,
        MigrationOptions options,
        Dictionary<string, ProgrammableObject> triggerFuncs)
    {
        var type = obj.ObjectType.ToUpperInvariant();
        return type switch
        {
            "VIEW" => ConvertView(obj, options),
            "FUNCTION" => ConvertFunction(obj, options),
            "PROCEDURE" => ConvertProcedure(obj, options),
            "TRIGGER" => ConvertTrigger(obj, options, triggerFuncs),
            _ => new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", obj.ObjectType,
                $"/*\n{obj.Definition}\n*/", false, "Неподдерживаемый тип объекта.")
        };
    }

    private ConvertedProgrammableObject ConvertView(ProgrammableObject obj, MigrationOptions options)
    {
        var raw = obj.Definition;
        bool hasUnsupported = Regex.IsMatch(
            raw,
            @"\b(?:UNNEST|ARRAY|JSONB?|GENERATE_SERIES|LATERAL\s+(?:""?\w+""?\.)?""?\w+""?\s*\()\b",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        var myView = FormatObjName(obj.SchemaName, obj.Name, options);

        var asIdx = raw.IndexOf(" AS", StringComparison.OrdinalIgnoreCase);
        if (!hasUnsupported && asIdx > 0)
        {
            var rawSelect = raw[(asIdx + 3)..].Trim().TrimEnd(';');
            if (SqlAstQueryRewriter.TryRewriteSelectQuery(
                    rawSelect,
                    DatabaseEngineType.PostgreSql,
                    DatabaseEngineType.MySql,
                    options,
                    out var astSelect))
            {
                return new ConvertedProgrammableObject(
                    $"{obj.SchemaName}.{obj.Name}",
                    "VIEW",
                    $"CREATE OR REPLACE VIEW {myView} AS\n{astSelect};",
                    true);
            }
        }

        // Резервный регулярный перевод
        var sql = Regex.Replace(raw,
            @"CREATE\s+(?:OR\s+REPLACE\s+)?VIEW\s+(?:""?\w+""?\.)?""?\w+""?\s+AS",
            $"CREATE OR REPLACE VIEW {myView} AS",
            RegexOptions.IgnoreCase);

        sql = TranslatePgExpressions(sql, options).Trim().TrimEnd(';') + ";";

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "VIEW", sql, !hasUnsupported,
            hasUnsupported ? "Содержит массивы, JSONB или вызов табличной функции в LATERAL (не поддерживается в MySQL)." : null);
    }

    private ConvertedProgrammableObject ConvertFunction(ProgrammableObject obj, MigrationOptions options)
    {
        var raw = obj.Definition;
        var headerMatch = Regex.Match(raw,
            @"CREATE\s+(?:OR\s+REPLACE\s+)?FUNCTION\s+(?:""?(\w+)""?\.)?""?(\w+)""?\s*\(([\s\S]*?)\)\s*RETURNS\s+(TABLE\s*\([\s\S]*?\)|[^\r\n]+)",
            RegexOptions.IgnoreCase);

        var bodyMatch = Regex.Match(raw, @"AS\s+\$([^$]*)\$([\s\S]*?)\$\1\$", RegexOptions.IgnoreCase);

        if (!headerMatch.Success || !bodyMatch.Success)
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "FUNCTION", $"/*\n{raw}\n*/", false, "Не удалось разобрать функцию PL/pgSQL.");

        var myFunc = FormatObjName(obj.SchemaName, obj.Name, options);
        var rawParamsStr = headerMatch.Groups[3].Value;
        var myParams = ParsePgParams(rawParamsStr, options, includeDirection: false);
        var rawParamNames = ExtractPgParamNames(rawParamsStr);
        var retClause = headerMatch.Groups[4].Value.Trim();
        var bodyRaw = Regex.Replace(bodyMatch.Groups[2].Value, @"(?m)^\s*#variable_conflict\s+\w+\s*$", "", RegexOptions.IgnoreCase);

        if (retClause.StartsWith("TABLE", StringComparison.OrdinalIgnoreCase))
        {
            var procParams = ParsePgParams(rawParamsStr, options, includeDirection: true);
            if (!PlPgSqlNativeAstTranslator.TryTranslateRoutine(raw, DatabaseEngineType.MySql, options, rawParamNames, out var decls, out var handlers, out var bodySql))
            {
                (decls, handlers, bodySql) = TranslatePlPgSqlBlock(bodyRaw, options);
            }

            var sb = new StringBuilder();
            sb.AppendLine($"DROP PROCEDURE IF EXISTS {myFunc};");
            sb.AppendLine($"CREATE PROCEDURE {myFunc}({string.Join(", ", procParams)})");
            sb.AppendLine("BEGIN");
            foreach (var d in decls) sb.AppendLine($"    {d}");
            foreach (var h in handlers) sb.AppendLine($"    {h}");
            sb.AppendLine(Indent(bodySql));
            sb.AppendLine("END;");

            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "PROCEDURE (из FUNC)", sb.ToString(), true);
        }

        var retType = MapPgTypeToMySql(retClause);
        if (!PlPgSqlNativeAstTranslator.TryTranslateRoutine(raw, DatabaseEngineType.MySql, options, rawParamNames, out var sDecls, out var sHandlers, out var sBody))
        {
            (sDecls, sHandlers, sBody) = TranslatePlPgSqlBlock(bodyRaw, options);
        }

        var scalarSb = new StringBuilder();
        scalarSb.AppendLine($"DROP FUNCTION IF EXISTS {myFunc};");
        scalarSb.AppendLine($"CREATE FUNCTION {myFunc}({string.Join(", ", myParams)})");
        scalarSb.AppendLine($"RETURNS {retType}");
        scalarSb.AppendLine("DETERMINISTIC");
        scalarSb.AppendLine("BEGIN");
        foreach (var d in sDecls) scalarSb.AppendLine($"    {d}");
        foreach (var h in sHandlers) scalarSb.AppendLine($"    {h}");
        scalarSb.AppendLine(Indent(sBody));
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
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "PROCEDURE", $"/*\n{raw}\n*/", false, "Не удалось разобрать процедуру PL/pgSQL.");

        var myProc = FormatObjName(obj.SchemaName, obj.Name, options);
        var rawParamsStr = headerMatch.Groups[3].Value;
        var myParams = ParsePgParams(rawParamsStr, options, includeDirection: true);
        var rawParamNames = ExtractPgParamNames(rawParamsStr);

        if (!PlPgSqlNativeAstTranslator.TryTranslateRoutine(raw, DatabaseEngineType.MySql, options, rawParamNames, out var decls, out var handlers, out var bodySql))
        {
            (decls, handlers, bodySql) = TranslatePlPgSqlBlock(bodyMatch.Groups[2].Value, options);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"DROP PROCEDURE IF EXISTS {myProc};");
        sb.AppendLine($"CREATE PROCEDURE {myProc}({string.Join(", ", myParams)})");
        sb.AppendLine("BEGIN");
        foreach (var d in decls) sb.AppendLine($"    {d}");
        foreach (var h in handlers) sb.AppendLine($"    {h}");
        sb.AppendLine(Indent(bodySql));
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
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER", $"/*\n{raw}\n*/", false, "Не удалось разобрать триггер PostgreSQL.");

        var timing = m.Groups[2].Value.ToUpperInvariant().Contains("INSTEAD") ? "BEFORE" : m.Groups[2].Value.ToUpperInvariant();
        var cleanEventsRaw = Regex.Replace(m.Groups[3].Value, @"\bOF\s+[\s\S]+$", "", RegexOptions.IgnoreCase);
        var events = Regex.Split(cleanEventsRaw, @"\bOR\b", RegexOptions.IgnoreCase)
            .Select(e => e.Trim().ToUpperInvariant())
            .Where(e => e is "INSERT" or "UPDATE" or "DELETE").ToList();

        var myTable = FormatObjName(string.IsNullOrWhiteSpace(m.Groups[4].Value) ? obj.SchemaName : m.Groups[4].Value, m.Groups[5].Value, options);
        var funcSchema = m.Groups[6].Value;
        var funcName = m.Groups[7].Value;

        var whenMatch = Regex.Match(raw, @"\bWHEN\s*\(([\s\S]+?)\)\s*EXECUTE\b", RegexOptions.IgnoreCase);

        ProgrammableObject? fnObj = null;
        if (!string.IsNullOrWhiteSpace(funcSchema))
            triggerFuncs.TryGetValue($"{funcSchema}.{funcName}", out fnObj);
        fnObj ??= triggerFuncs.GetValueOrDefault(funcName);

        if (fnObj == null)
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER", $"/*\n{raw}\n*/", false, $"Не найдена функция триггера {funcName}.");

        if (!PlPgSqlNativeAstTranslator.TryTranslateRoutine(fnObj.Definition, DatabaseEngineType.MySql, options, Array.Empty<string>(), out var decls, out var handlers, out var bodySql))
        {
            var bodyMatch = Regex.Match(fnObj.Definition, @"AS\s+\$([^$]*)\$([\s\S]*?)\$\1\$", RegexOptions.IgnoreCase);
            var rawBody = bodyMatch.Success ? bodyMatch.Groups[2].Value : "";
            rawBody = Regex.Replace(rawBody, @"\bRETURN\s+(?:COALESCE\s*\(\s*NEW\s*,\s*OLD\s*\)|NEW|OLD|NULL)\s*;", "", RegexOptions.IgnoreCase);
            (decls, handlers, bodySql) = TranslatePlPgSqlBlock(rawBody, options);
        }

        // Адаптируем LATERAL (VALUES (...), (...)) AS v(c1, c2, c3) -> JOIN (SELECT ... AS c1, ... UNION ALL SELECT ...) AS v ON 1=1 для MySQL
        bodySql = Regex.Replace(bodySql,
            @"(?:CROSS\s+JOIN\s+LATERAL|LEFT\s+JOIN\s+LATERAL)\s*\(\s*VALUES\s*([\s\S]+?)\)\s*(?:AS\s+)?\u0060?(\w+)\u0060?\s*\(([^)]+)\)(?:\s+ON\s+TRUE)?",
            match =>
            {
                var valuesRaw = match.Groups[1].Value.Trim();
                var alias = _mapper.FormatIdentifier(match.Groups[2].Value, options);
                var colNames = SplitTopLevelCommas(match.Groups[3].Value)
                    .Select(c => _mapper.FormatIdentifier(c.Trim().Trim('\u0060', '"'), options))
                    .ToList();

                // Разбиваем строки VALUES (...), (...) на отдельные кортежи
                var tuples = Regex.Matches(valuesRaw, @"\(([^()]+(?:\([^()]*\)[^()]*)*)\)");
                var selectBranches = new List<string>();
                for (int i = 0; i < tuples.Count; i++)
                {
                    var items = SplitTopLevelCommas(tuples[i].Groups[1].Value);
                    if (i == 0 && items.Count == colNames.Count)
                    {
                        var aliased = items.Select((val, idx) => $"{val.Trim()} AS {colNames[idx]}");
                        selectBranches.Add($"SELECT {string.Join(", ", aliased)}");
                    }
                    else
                    {
                        selectBranches.Add($"SELECT {string.Join(", ", items.Select(x => x.Trim()))}");
                    }
                }

                return $"INNER JOIN (\n        {string.Join("\n        UNION ALL\n        ", selectBranches)}\n    ) AS {alias} ON 1 = 1";
            },
            RegexOptions.IgnoreCase);

        // Заменяем IS DISTINCT FROM на null-safe сравнение MySQL: NOT (a <=> b)
        bodySql = Regex.Replace(bodySql,
            @"(\u0060?[\w.]+\u0060?)\s+IS\s+DISTINCT\s+FROM\s+(\u0060?[\w.]+\u0060?)",
            "NOT ($1 <=> $2)",
            RegexOptions.IgnoreCase);

        if (whenMatch.Success)
        {
            var rawWhen = whenMatch.Groups[1].Value.Trim();
            if (!rawWhen.Contains("*", StringComparison.Ordinal))
            {
                var translatedWhen = TranslatePgExpressions(rawWhen, options);
                bodySql = $"IF ({translatedWhen}) THEN\n{Indent(bodySql.Trim())}\nEND IF;";
            }
        }

        var sb = new StringBuilder();
        foreach (var ev in events)
        {
            var myTrg = events.Count != 1
                ? _mapper.FormatIdentifier($"{m.Groups[1].Value}_{ev.ToLowerInvariant()}", options)
                : FormatObjName(obj.SchemaName, m.Groups[1].Value, options);

            sb.AppendLine($"DROP TRIGGER IF EXISTS {myTrg};");
            sb.AppendLine($"CREATE TRIGGER {myTrg}");
            sb.AppendLine($"{timing} {ev} ON {myTable}");
            sb.AppendLine("FOR EACH ROW");
            sb.AppendLine("BEGIN");
            foreach (var d in decls) sb.AppendLine($"    {d}");
            foreach (var h in handlers) sb.AppendLine($"    {h}");
            sb.AppendLine(Indent(bodySql));
            sb.AppendLine("END;");
            sb.AppendLine();
        }

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER", sb.ToString().Trim(), true);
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

    private (List<string> Decls, List<string> Handlers, string Body) TranslatePlPgSqlBlock(string rawBody, MigrationOptions options)
    {
        var text = rawBody.Trim();
        var decls = new List<string>();
        var handlers = new List<string>();
        var varsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var declareMatch = Regex.Match(text, @"^\s*DECLARE\b([\s\S]*?)\bBEGIN\b", RegexOptions.IgnoreCase);
        if (declareMatch.Success)
        {
            foreach (var line in declareMatch.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var m = Regex.Match(line.Trim(), @"^([a-zA-Z_]\w*)\s+([a-zA-Z0-9_\s\(\),]+?)(?:\s*:=\s*(.+))?$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    var pgVar = m.Groups[1].Value;
                    var myVar = NormalizeVar(pgVar, options);
                    varsMap[pgVar] = myVar;
                    var myType = MapPgTypeToMySql(m.Groups[2].Value.Trim());
                    var defVal = m.Groups[3].Success ? $" DEFAULT {TranslatePgExpressions(m.Groups[3].Value.Trim(), options, varsMap)}" : "";
                    decls.Add($"DECLARE {myVar} {myType}{defVal};");
                }
            }
            text = text[declareMatch.Length..];
        }
        else
        {
            text = Regex.Replace(text, @"^\s*BEGIN\b", "", RegexOptions.IgnoreCase);
        }

        text = Regex.Replace(text, @"\bEND\s*;?\s*$", "", RegexOptions.IgnoreCase).Trim();

        // EXCEPTION WHEN OTHERS THEN -> DECLARE EXIT HANDLER FOR SQLEXCEPTION
        if (Regex.IsMatch(text, @"\bEXCEPTION\s+WHEN\s+OTHERS\s+THEN\b", RegexOptions.IgnoreCase))
        {
            text = Regex.Replace(text,
                @"\bBEGIN\b([\s\S]*?)\bEXCEPTION\s+WHEN\s+OTHERS\s+THEN\b([\s\S]*?)\bEND\s*;",
                m =>
                {
                    decls.Add("DECLARE v_err_msg TEXT DEFAULT '';");
                    var catchSql = TranslatePgExpressions(m.Groups[2].Value.Trim(), options, varsMap);
                    catchSql = Regex.Replace(catchSql, @"\bRETURN\s+QUERY\s+SELECT\s+[\s\S]+?\s+FROM\s*\(\s*([\s\S]+?)\s*\)\s+AS\s+_res\s*;", "$1;", RegexOptions.IgnoreCase);
                    catchSql = Regex.Replace(catchSql, @"\bRETURN\s+QUERY\s+", "", RegexOptions.IgnoreCase);
                    handlers.Add($"DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN GET DIAGNOSTICS CONDITION 1 v_err_msg = MESSAGE_TEXT; {catchSql.Replace("\n", " ")} END;");
                    return m.Groups[1].Value.Trim();
                },
                RegexOptions.IgnoreCase);
        }

        text = Regex.Replace(text,
            @"CREATE\s+(?:TEMP|TEMPORARY)\s+TABLE\s+""?(\w+)""?\s*\(([\s\S]*?)\)\s*(?:ON\s+COMMIT\s+DROP)?\s*;",
            m => $"CREATE TEMPORARY TABLE {_mapper.FormatIdentifier(m.Groups[1].Value, options)} ({TranslateTempCols(m.Groups[2].Value, options)});",
            RegexOptions.IgnoreCase);

        // Разворачиваем RETURN QUERY SELECT ... с приоритетом AST-реврайтера
        text = Regex.Replace(text,
            @"RETURN\s+QUERY\s+(?:SELECT\s+[\s\S]+?\s+FROM\s*\(\s*([\s\S]+?)\s*\)\s+AS\s+_res|([\s\S]+?))\s*;",
            m =>
            {
                var rawQuery = m.Groups[1].Success ? m.Groups[1].Value.Trim() : m.Groups[2].Value.Trim();
                if (SqlAstQueryRewriter.TryRewriteSelectQuery(rawQuery, DatabaseEngineType.PostgreSql, DatabaseEngineType.MySql, options, out var astQuery))
                    return astQuery + ";";
                return TranslatePgExpressions(rawQuery, options, varsMap) + ";";
            },
            RegexOptions.IgnoreCase);

        text = TranslatePgExpressions(text, options, varsMap);

        text = Regex.Replace(text, @"(?m)^(\s*)(v_[a-zA-Z0-9_]+|NEW\.`[^`]+`)\s*:=\s*([^;]+);", "$1SET $2 = $3;");
        text = Regex.Replace(text, @"\bWHILE\s+(.+?)\s+LOOP\b", "WHILE $1 DO", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bEND\s+LOOP\s*;", "END WHILE;", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bELS(?:E\s*)?IF\s+([\s\S]+?)\s+THEN\b", "ELSEIF $1 THEN", RegexOptions.IgnoreCase);

        return (decls, handlers, text.Trim());
    }


    private string TranslatePgExpressions(string sql, MigrationOptions options, Dictionary<string, string>? varsMap = null)
    {
        sql = Regex.Replace(sql, @"::[a-zA-Z0-9_]+(?:\s+varying)?(?:\s*\([^)]*\))?", "", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bCROSS\s+JOIN\s+LATERAL\b", "CROSS JOIN LATERAL", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bLEFT\s+(?:OUTER\s+)?JOIN\s+LATERAL\b", "LEFT JOIN LATERAL", RegexOptions.IgnoreCase);

        // 1. Вызовы функций со схемой: "public"."fn_name"(...) -> `fn_name`(...)
        sql = Regex.Replace(sql, @"(?:""?public""?|""?dbo""?)\.""?([a-zA-Z_][a-zA-Z0-9_]*)""?\s*\(", m =>
            $"{_mapper.FormatIdentifier(m.Groups[1].Value, options)}(", RegexOptions.IgnoreCase);

        // 2. Таблицы со схемой: "public"."table_name" -> "table_name" (убираем "public". вместе с точкой)
        sql = Regex.Replace(sql, @"(?:""?public""?|""?dbo""?)\.", "", RegexOptions.IgnoreCase);

        sql = Regex.Replace(sql, @"\(\s*CURRENT_TIMESTAMP\s+AT\s+TIME\s+ZONE\s+'UTC'\s*\)", "UTC_TIMESTAMP()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bCURRENT_TIMESTAMP\b", "NOW()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bCOALESCE\s*\(", "IFNULL(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bLENGTH\s*\(", "CHAR_LENGTH(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bgen_random_uuid\s*\(\s*\)", "UUID()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"""?\bSQLERRM\b""?", "v_err_msg", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bILIKE\b", "LIKE", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bSTRPOS\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "LOCATE($2, $1)", RegexOptions.IgnoreCase);

        sql = Regex.Replace(sql, @"""([^""]+)""", m =>
        {
            var id = m.Groups[1].Value;
            if (id.Equals("public", StringComparison.OrdinalIgnoreCase) || id.Equals("dbo", StringComparison.OrdinalIgnoreCase))
                return "";
            return _mapper.FormatIdentifier(id, options);
        });

        sql = Regex.Replace(sql, @"('[^']*')|(`[^`]+`)|\b(p_[a-z0-9_]+)\b|\b([a-z_][a-z0-9_]*)\b(\s*\()?", m =>
        {
            if (m.Groups[1].Success) return m.Groups[1].Value;
            if (m.Groups[2].Success) return m.Groups[2].Value;
            if (m.Groups[3].Success)
            {
                var pgVar = m.Groups[3].Value;
                return (varsMap != null && varsMap.TryGetValue(pgVar, out var mv)) ? mv : NormalizeVar(pgVar, options);
            }

            var word = m.Groups[4].Value;
            bool isCall = m.Groups[5].Success;
            if (SqlKeywords.Contains(word)) return word + (isCall ? "(" : "");
            if (varsMap != null && varsMap.TryGetValue(word, out var lv)) return lv;

            var fmt = options.ConvertIdentifiersToSnakeCase ? _mapper.FormatIdentifier(word, options) : word;
            return isCall ? $"{fmt}(" : fmt;
        });

        return sql;
    }

    private List<string> ParsePgParams(string raw, MigrationOptions options, bool includeDirection)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;

        var parts = SplitTopLevelCommas(raw);
        foreach (var part in parts)
        {
            var m = Regex.Match(part.Trim(), @"^(?:(INOUT|OUT|IN)\s+)?([a-zA-Z_]\w*)\s+([a-zA-Z0-9_\s\(\),]+?)(?:\s+DEFAULT\s+(.+))?$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var dir = includeDirection
                    ? (m.Groups[1].Value.ToUpperInvariant() is "OUT" or "INOUT" ? "INOUT " : "IN ")
                    : "";
                var name = NormalizeVar(m.Groups[2].Value, options);
                var type = MapPgTypeToMySql(m.Groups[3].Value.Trim());
                list.Add($"{dir}{name} {type}");
            }
        }
        return list;
    }

    private string TranslateTempCols(string colsBlock, MigrationOptions options)
    {
        var res = new List<string>();
        var parts = SplitTopLevelCommas(colsBlock);
        foreach (var part in parts)
        {
            var m = Regex.Match(part.Trim(), @"^""?(\w+)""?\s+(.+)$");
            if (m.Success)
            {
                res.Add($"{_mapper.FormatIdentifier(m.Groups[1].Value, options)} {MapPgTypeToMySql(m.Groups[2].Value.Trim())}");
            }
        }
        return string.Join(", ", res);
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

    private static string MapPgTypeToMySql(string pgType)
    {
        var clean = pgType.Trim().ToLowerInvariant();
        int idx = clean.IndexOf('(');
        var baseT = idx > 0 ? clean[..idx].Trim() : clean;
        var args = idx > 0 ? clean[idx..] : "";

        return baseT switch
        {
            "integer" or "int4" or "int" => "INT",
            "bigint" or "int8" => "BIGINT",
            "smallint" or "int2" => "SMALLINT",
            "boolean" or "bool" => "TINYINT(1)",
            "numeric" or "decimal" => string.IsNullOrEmpty(args) ? "DECIMAL(18,2)" : $"DECIMAL{args}",
            "real" or "float4" => "FLOAT",
            "double precision" or "float8" => "DOUBLE",
            "character varying" or "varchar" => string.IsNullOrEmpty(args) ? "VARCHAR(512)" : $"VARCHAR{args}",
            "character" or "char" => string.IsNullOrEmpty(args) ? "CHAR(1)" : $"CHAR{args}",
            "text" => "TEXT",
            "timestamp without time zone" or "timestamp" or "timestamp with time zone" or "timestamptz" => "DATETIME(6)",
            "date" => "DATE",
            "time without time zone" or "time" => "TIME(6)",
            "uuid" => "CHAR(36)",
            "bytea" => "LONGBLOB",
            _ => "TEXT"
        };
    }

    private static string NormalizeVar(string pgVar, MigrationOptions options)
    {
        var name = pgVar.StartsWith("p_", StringComparison.OrdinalIgnoreCase) ? pgVar[2..] : pgVar.TrimStart('@');
        return "v_" + (options.ConvertIdentifiersToSnakeCase ? PostgresTypeMapper.ToSnakeCase(name) : name);
    }

    private static string Indent(string text)
    {
        return string.Join("\n", text.Split('\n').Select(line => "    " + line.TrimEnd()));
    }
}
