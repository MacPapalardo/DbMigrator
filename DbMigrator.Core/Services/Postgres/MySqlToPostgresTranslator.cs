using System.Text;
using System.Text.RegularExpressions;
using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;

namespace DbMigrator.Core.Services.Postgres;

public class MySqlToPostgresTranslator : IProgrammabilityTranslator
{
    private readonly PostgresTypeMapper _mapper = new();

    private static readonly HashSet<string> SqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "IN", "IS", "NULL", "AS", "ON",
        "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "JOIN", "GROUP", "BY",
        "ORDER", "ASC", "DESC", "HAVING", "DISTINCT", "LIMIT", "UNION", "ALL", "CASE",
        "WHEN", "THEN", "ELSE", "END", "BETWEEN", "LIKE", "EXISTS", "CAST", "COALESCE",
        "LENGTH", "CURRENT_TIMESTAMP", "UTC_TIMESTAMP", "UUID", "COUNT", "SUM", "AVG",
        "MIN", "MAX", "LOCATE", "REPEAT", "LATERAL", "SUBSTRING", "CONCAT", "TRUE", "FALSE"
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
            sb.AppendLine();
            sb.AppendLine("-- --------------------------------------------------------------------");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private ConvertedProgrammableObject ConvertSingle(ProgrammableObject obj, MigrationOptions options)
    {
        var type = obj.ObjectType.ToUpperInvariant();
        return type switch
        {
            "VIEW" => ConvertView(obj, options),
            "FUNCTION" => ConvertFunction(obj, options),
            "PROCEDURE" => ConvertProcedure(obj, options),
            "TRIGGER" => ConvertTrigger(obj, options),
            _ => new ConvertedProgrammableObject(obj.Name, obj.ObjectType, $"/*\n{obj.Definition}\n*/", false, "Неподдерживаемый тип объекта.")
        };
    }

    private ConvertedProgrammableObject ConvertView(ProgrammableObject obj, MigrationOptions options)
    {
        if (Regex.IsMatch(obj.Definition, @"(?:->>|\bJSON_TABLE\b|\bJSON_EXTRACT\b|\bJSON_UNQUOTE\b)", RegexOptions.IgnoreCase))
        {
            return new ConvertedProgrammableObject(
                obj.Name,
                "VIEW",
                $"/* Требуется ручная адаптация MySQL JSON в jsonb_to_recordset / jsonb_array_elements:\n{obj.Definition}\n*/",
                false,
                "Содержит специфичные операторы/функции MySQL JSON (->>, JSON_TABLE, JSON_EXTRACT), требующие переписывания на jsonb_to_recordset / jsonb_array_elements / #>> в PostgreSQL.");
        }

        var pgSchema = _mapper.FormatSchema("public", options);
        var pgView = _mapper.FormatIdentifier(obj.Name, options);

        var asIdx = obj.Definition.IndexOf(" AS", StringComparison.OrdinalIgnoreCase);
        if (asIdx > 0)
        {
            var rawSelect = obj.Definition[(asIdx + 3)..].Trim().TrimEnd(';');
            if (SqlAstQueryRewriter.TryRewriteSelectQuery(
                    rawSelect,
                    DatabaseEngineType.MySql,
                    DatabaseEngineType.PostgreSql,
                    options,
                    out var astSelect))
            {
                return new ConvertedProgrammableObject(
                    obj.Name,
                    "VIEW",
                    $"CREATE OR REPLACE VIEW {pgSchema}.{pgView} AS\n{astSelect};",
                    true);
            }
        }

        // Резервный регулярный перевод
        var sql = Regex.Replace(obj.Definition,
            @"CREATE\s+(?:OR\s+REPLACE\s+)?VIEW\s+`?[^`\s]+`?\s+AS",
            $"CREATE OR REPLACE VIEW {pgSchema}.{pgView} AS",
            RegexOptions.IgnoreCase);

        sql = TranslateMySqlExpressions(sql, options).Trim().TrimEnd(';') + ";";

        return new ConvertedProgrammableObject(obj.Name, "VIEW", sql, true);
    }

    private ConvertedProgrammableObject ConvertFunction(ProgrammableObject obj, MigrationOptions options)
    {
        var m = Regex.Match(obj.Definition,
            @"CREATE\s+[\s\S]*?FUNCTION\s+`?(\w+)`?\s*\(([\s\S]*?)\)\s*RETURNS\s+([a-zA-Z0-9_]+(?:\s*\([^)]*\))?)",
            RegexOptions.IgnoreCase);

        var bodyIdx = obj.Definition.IndexOf("BEGIN", StringComparison.OrdinalIgnoreCase);
        if (!m.Success || bodyIdx < 0)
            return new ConvertedProgrammableObject(obj.Name, "FUNCTION", $"/*\n{obj.Definition}\n*/", false, "Не удалось разобрать функцию MySQL.");

        var pgSchema = _mapper.FormatSchema("public", options);
        var pgFunc = _mapper.FormatIdentifier(m.Groups[1].Value, options);
        var pgParams = ParseMySqlParams(m.Groups[2].Value, options);
        var retType = MapMySqlTypeToPg(m.Groups[3].Value.Trim());
        var (decls, body) = TranslateRoutineBody(obj.Definition[(bodyIdx + 5)..], options);

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE OR REPLACE FUNCTION {pgSchema}.{pgFunc}({string.Join(", ", pgParams)})");
        sb.AppendLine($"RETURNS {retType}");
        sb.AppendLine("LANGUAGE plpgsql");
        sb.AppendLine("AS $$");
        if (decls.Count > 0)
        {
            sb.AppendLine("DECLARE");
            foreach (var d in decls) sb.AppendLine($"    {d}");
        }
        sb.AppendLine("BEGIN");
        sb.AppendLine(Indent(body));
        sb.AppendLine("END;");
        sb.AppendLine("$$;");

        return new ConvertedProgrammableObject(obj.Name, "FUNCTION", sb.ToString(), true);
    }
    private ConvertedProgrammableObject ConvertProcedure(ProgrammableObject obj, MigrationOptions options)
    {
        var m = Regex.Match(obj.Definition,
            @"CREATE\s+[\s\S]*?PROCEDURE\s+`?(\w+)`?\s*\(([\s\S]*?)\)\s*(?:COMMENT|LANGUAGE|DETERMINISTIC|NOT\s+DETERMINISTIC|CONTAINS\s+SQL|NO\s+SQL|READS\s+SQL|MODIFIES\s+SQL|SQL\s+SECURITY|BEGIN)",
            RegexOptions.IgnoreCase);

        var bodyIdx = obj.Definition.IndexOf("BEGIN", StringComparison.OrdinalIgnoreCase);
        if (!m.Success || bodyIdx < 0)
            return new ConvertedProgrammableObject(obj.Name, "PROCEDURE", $"/*\n{obj.Definition}\n*/", false, "Не удалось разобрать процедуру MySQL.");

        var pgSchema = _mapper.FormatSchema("public", options);
        var pgProc = _mapper.FormatIdentifier(m.Groups[1].Value, options);
        var pgParams = ParseMySqlParams(m.Groups[2].Value, options);
        bool hasOutParams = pgParams.Any(p => p.StartsWith("INOUT ", StringComparison.OrdinalIgnoreCase) || p.StartsWith("OUT ", StringComparison.OrdinalIgnoreCase));
        var (decls, body) = TranslateRoutineBody(obj.Definition[(bodyIdx + 5)..], options);

        body = Regex.Replace(body, @"""public""\.""?(varchar|numeric|integer|bigint|text|boolean|date|timestamp)""?", "$1", RegexOptions.IgnoreCase);
        body = Regex.Replace(body, @"""v_err_msg""", "SQLERRM", RegexOptions.IgnoreCase);

        bool hasResultSelect = Regex.IsMatch(body, @"(?m)^\s*SELECT\b(?![\s\S]*?\bINTO\b)", RegexOptions.IgnoreCase);

        if (hasResultSelect)
        {
            var returnCols = ExtractReturnColumnsFromBody(body, options);

            var funcBody = Regex.Replace(body,
                @"(?m)^(\s*)(SELECT\b[\s\S]*?;)",
                match =>
                {
                    var prefixText = body[..match.Index];
                    int lastSemicolon = prefixText.LastIndexOf(';');
                    var currentStatementStart = lastSemicolon >= 0 ? prefixText[(lastSemicolon + 1)..] : prefixText;
                    if (Regex.IsMatch(currentStatementStart, @"\bINSERT\s+INTO\b", RegexOptions.IgnoreCase))
                        return match.Value;

                    var indent = match.Groups[1].Value;
                    var selectStmt = match.Groups[2].Value;
                    if (Regex.IsMatch(selectStmt, @"\bINTO\b", RegexOptions.IgnoreCase))
                        return match.Value;

                    var innerMatch = Regex.Match(selectStmt,
                        @"^SELECT\s+[\s\S]+?\s+FROM\s*\(\s*([\s\S]+?)\s*\)\s+AS\s+""_res""\s*;$",
                        RegexOptions.IgnoreCase);
                    if (innerMatch.Success)
                        selectStmt = innerMatch.Groups[1].Value.Trim() + ";";

                    var trimmedSelect = selectStmt.Trim().TrimEnd(';').Trim();
                    while (trimmedSelect.StartsWith('(') && trimmedSelect.EndsWith(')'))
                    {
                        trimmedSelect = trimmedSelect[1..^1].Trim();
                    }

                    if (SqlAstQueryRewriter.TryRewriteSelectQuery(
                            trimmedSelect,
                            DatabaseEngineType.MySql,
                            DatabaseEngineType.PostgreSql,
                            options,
                            out var astSelect))
                    {
                        trimmedSelect = astSelect;
                    }

                    var selectWithCasts = AddTextCastsToSelect(trimmedSelect);
                    return $"{indent}RETURN QUERY {selectWithCasts};";
                },
                RegexOptions.IgnoreCase);

            var fnSb = new StringBuilder();
            fnSb.AppendLine($"CREATE OR REPLACE FUNCTION {pgSchema}.{pgProc}({string.Join(", ", pgParams)})");
            fnSb.AppendLine($"RETURNS TABLE({string.Join(", ", returnCols.Select(c => $"{c} text"))})");
            fnSb.AppendLine("LANGUAGE plpgsql");
            fnSb.AppendLine("AS $$");
            fnSb.AppendLine("#variable_conflict use_column");
            if (decls.Count > 0)
            {
                fnSb.AppendLine("DECLARE");
                foreach (var d in decls) fnSb.AppendLine($"    {d}");
            }
            fnSb.AppendLine("BEGIN");
            fnSb.AppendLine(Indent(funcBody));
            fnSb.AppendLine("END;");
            fnSb.AppendLine("$$;");

            string? warning = hasOutParams
                ? "Процедура одновременно использует OUT/INOUT параметры и возвращает выборку (ResultSet). PostgreSQL запрещает OUT/INOUT параметры в функциях RETURNS TABLE — перепишите на PROCEDURE с REFCURSOR или уберите OUT-параметры."
                : null;

            return new ConvertedProgrammableObject(obj.Name, "FUNCTION (из PROC)", fnSb.ToString(), warning == null, warning);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE OR REPLACE PROCEDURE {pgSchema}.{pgProc}({string.Join(", ", pgParams)})");
        sb.AppendLine("LANGUAGE plpgsql");
        sb.AppendLine("AS $$");
        if (decls.Count > 0)
        {
            sb.AppendLine("DECLARE");
            foreach (var d in decls) sb.AppendLine($"    {d}");
        }
        sb.AppendLine("BEGIN");
        sb.AppendLine(Indent(body));
        sb.AppendLine("END;");
        sb.AppendLine("$$;");

        return new ConvertedProgrammableObject(obj.Name, "PROCEDURE", sb.ToString(), true);
    }

    private List<string> ExtractReturnColumnsFromBody(string body, MigrationOptions options)
    {
        // Ищем последний SELECT ... FROM
        var matches = Regex.Matches(body, @"\bSELECT\s+([\s\S]+?)\s+FROM\b", RegexOptions.IgnoreCase);
        if (matches.Count > 0)
        {
            var selectList = matches[^1].Groups[1].Value;
            var cols = new List<string>();
            int pos = 1;

            foreach (var item in SplitTopLevelCommas(selectList))
            {
                var clean = item.Trim();
                var asMatch = Regex.Match(clean, @"\bAS\s+""?(\w+)""?\s*$", RegexOptions.IgnoreCase);
                if (asMatch.Success)
                {
                    cols.Add(_mapper.FormatIdentifier(asMatch.Groups[1].Value, options));
                }
                else
                {
                    var lastIdent = Regex.Match(clean, @"""?(\w+)""?\s*$");
                    cols.Add(lastIdent.Success
                        ? _mapper.FormatIdentifier(lastIdent.Groups[1].Value, options)
                        : $"\"col_{pos}\"");
                }
                pos++;
            }

            if (cols.Count > 0) return cols;
        }

        return new List<string> { "\"result\"" };
    }

    private static string AddTextCastsToSelect(string selectSql)
    {
        var m = Regex.Match(selectSql, @"^\s*SELECT\s+([\s\S]+?)(\bFROM\b[\s\S]*|$)", RegexOptions.IgnoreCase);
        if (!m.Success) return selectSql;

        var colsPart = m.Groups[1].Value;
        var restPart = m.Groups[2].Value;

        var castedCols = SplitTopLevelCommas(colsPart).Select(colExpr =>
        {
            var clean = colExpr.Trim();
            var asMatch = Regex.Match(clean, @"^([\s\S]+?)\s+AS\s+(""?\w+""?)$", RegexOptions.IgnoreCase);
            if (asMatch.Success)
                return $"({asMatch.Groups[1].Value.Trim()})::text AS {asMatch.Groups[2].Value}";

            return $"({clean})::text";
        });

        return $"SELECT {string.Join(", ", castedCols)} {restPart}".Trim();
    }

    private ConvertedProgrammableObject ConvertTrigger(ProgrammableObject obj, MigrationOptions options)
    {
        var m = Regex.Match(obj.Definition,
            @"CREATE\s+TRIGGER\s+`?(\w+)`?\s+(BEFORE|AFTER)\s+(INSERT|UPDATE|DELETE)\s+ON\s+`?(\w+)`?\s+FOR\s+EACH\s+ROW\s+BEGIN([\s\S]*?)END\s*;?\s*$",
            RegexOptions.IgnoreCase);

        if (!m.Success)
            return new ConvertedProgrammableObject(obj.Name, "TRIGGER", $"/*\n{obj.Definition}\n*/", false, "Не удалось разобрать триггер MySQL.");

        var pgSchema = _mapper.FormatSchema("public", options);
        var pgTrg = _mapper.FormatIdentifier(m.Groups[1].Value, options);
        var pgFunc = _mapper.FormatIdentifier($"{m.Groups[1].Value}_fn", options);
        var timing = m.Groups[2].Value.ToUpperInvariant();
        var ev = m.Groups[3].Value.ToUpperInvariant();
        var pgTbl = _mapper.FormatIdentifier(m.Groups[4].Value, options);
        var (decls, body) = TranslateRoutineBody(m.Groups[5].Value, options);

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE OR REPLACE FUNCTION {pgSchema}.{pgFunc}()");
        sb.AppendLine("RETURNS TRIGGER AS $$");
        if (decls.Count > 0)
        {
            sb.AppendLine("DECLARE");
            foreach (var d in decls) sb.AppendLine($"    {d}");
        }
        sb.AppendLine("BEGIN");
        sb.AppendLine(Indent(body));
        sb.AppendLine("    RETURN COALESCE(NEW, OLD);");
        sb.AppendLine("END;");
        sb.AppendLine("$$ LANGUAGE plpgsql;");
        sb.AppendLine();
        sb.AppendLine($"DROP TRIGGER IF EXISTS {pgTrg} ON {pgSchema}.{pgTbl};");
        sb.AppendLine($"CREATE TRIGGER {pgTrg}");
        sb.AppendLine($"    {timing} {ev} ON {pgSchema}.{pgTbl}");
        sb.AppendLine($"    FOR EACH ROW EXECUTE FUNCTION {pgSchema}.{pgFunc}();");

        return new ConvertedProgrammableObject(obj.Name, "TRIGGER", sb.ToString(), true);
    }

    private (List<string> Decls, string Body) TranslateRoutineBody(string rawBody, MigrationOptions options)
    {
        var text = Regex.Replace(rawBody.Trim(), @"\bEND\s*;?\s*$", "", RegexOptions.IgnoreCase).Trim();
        var decls = new List<string>();
        var varsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1. Обработчик исключений DECLARE EXIT HANDLER FOR SQLEXCEPTION -> EXCEPTION WHEN OTHERS THEN
        string? catchSql = null;
        text = Regex.Replace(text,
            @"DECLARE\s+(?:EXIT|CONTINUE)\s+HANDLER\s+FOR\s+SQLEXCEPTION\s+BEGIN\s*(?:GET\s+DIAGNOSTICS\s+CONDITION\s+1\s+\w+\s*=\s*MESSAGE_TEXT\s*;)?([\s\S]*?)\bEND\s*;",
            m =>
            {
                catchSql = m.Groups[1].Value.Trim();
                return string.Empty;
            },
            RegexOptions.IgnoreCase);

        // 2. Локальные переменные DECLARE v_var type DEFAULT val;
        text = Regex.Replace(text, @"\bDECLARE\s+(v_\w+)\s+([a-zA-Z0-9_\(\),\s]+?)(?:\s+DEFAULT\s+([^;]+))?;", m =>
        {
            var myVar = m.Groups[1].Value;
            var pgVar = NormalizeVar(myVar, options);
            varsMap[myVar] = pgVar;

            if (!myVar.Equals("v_err_msg", StringComparison.OrdinalIgnoreCase))
            {
                var pgType = MapMySqlTypeToPg(m.Groups[2].Value.Trim());
                var def = m.Groups[3].Success ? $" := {TranslateMySqlExpressions(m.Groups[3].Value.Trim(), options, varsMap)}" : "";
                decls.Add($"{pgVar} {pgType}{def};");
            }
            return string.Empty;
        }, RegexOptions.IgnoreCase);

        // 3. Временные таблицы CREATE/DROP TEMPORARY TABLE
        text = Regex.Replace(text,
            @"CREATE\s+TEMPORARY\s+TABLE\s+`?(\w+)`?\s*\(([\s\S]*?)\)\s*;",
            m => $"CREATE TEMP TABLE {_mapper.FormatIdentifier(m.Groups[1].Value, options)} ({TranslateTempCols(m.Groups[2].Value, options)}) ON COMMIT DROP;",
            RegexOptions.IgnoreCase);

        text = Regex.Replace(text, @"DROP\s+TEMPORARY\s+TABLE\s+IF\s+EXISTS\s+`?(\w+)`?\s*;",
            m => $"DROP TABLE IF EXISTS {_mapper.FormatIdentifier(m.Groups[1].Value, options)};", RegexOptions.IgnoreCase);

        // 4. Перевод выражений и присваиваний SET var = expr -> var := expr
        text = TranslateMySqlExpressions(text, options, varsMap);
        text = Regex.Replace(text, @"(?m)^(\s*)SET\s+(p_[a-zA-Z0-9_]+|NEW\.""[^""]+"")\s*=\s*([^;]+);", "$1$2 := $3;", RegexOptions.IgnoreCase);

        // 5. Циклы WHILE cond DO ... END WHILE; -> WHILE cond LOOP ... END LOOP;
        text = Regex.Replace(text, @"\bWHILE\s+(.+?)\s+DO\b", "WHILE $1 LOOP", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bEND\s+WHILE\s*;", "END LOOP;", RegexOptions.IgnoreCase);

        // 6. Ветвления ELSEIF -> ELSIF
        text = Regex.Replace(text, @"\bELSEIF\b", "ELSIF", RegexOptions.IgnoreCase);

        if (catchSql != null)
        {
            catchSql = TranslateMySqlExpressions(catchSql, options, varsMap);
            catchSql = Regex.Replace(catchSql, @"\bp_err_msg\b", "SQLERRM", RegexOptions.IgnoreCase);
            text = $"BEGIN\n{Indent(text.Trim())}\nEXCEPTION WHEN OTHERS THEN\n{Indent(catchSql)}\nEND;";
        }

        return (decls, text.Trim());
    }

    private string TranslateMySqlExpressions(string sql, MigrationOptions options, Dictionary<string, string>? varsMap = null)
    {
        // Убираем префикс имени БД `lims`.`table` -> `table`
        sql = Regex.Replace(sql, @"`[^`]+`\.`([^`]+)`", "`$1`");

        sql = Regex.Replace(sql, @"\bNOW\s*\(\s*\)", "CURRENT_TIMESTAMP", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bUTC_TIMESTAMP\s*\(\s*\)", "(CURRENT_TIMESTAMP AT TIME ZONE 'UTC')", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bUUID\s*\(\s*\)", "gen_random_uuid()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bLAST_INSERT_ID\s*\(\s*\)", "lastval()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bIFNULL\s*\(", "COALESCE(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bCHAR_LENGTH\s*\(", "LENGTH(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bLOCATE\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "STRPOS($2, $1)", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bIF\s*\(\s*([^,]+?)\s*,\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "CASE WHEN $1 THEN $2 ELSE $3 END", RegexOptions.IgnoreCase);

        sql = Regex.Replace(sql, @"`([^`]+)`", m => _mapper.FormatIdentifier(m.Groups[1].Value, options));

        sql = Regex.Replace(sql, @"('[^']*')|(""[^""]+"")|\b(v_[a-z0-9_]+)\b|\b([a-z_][a-z0-9_]*)\b(\s*\()?", m =>
        {
            if (m.Groups[1].Success) return m.Groups[1].Value;
            if (m.Groups[2].Success) return m.Groups[2].Value;
            if (m.Groups[3].Success)
            {
                var myVar = m.Groups[3].Value;
                return (varsMap != null && varsMap.TryGetValue(myVar, out var pv)) ? pv : NormalizeVar(myVar, options);
            }

            var word = m.Groups[4].Value;
            bool isCall = m.Groups[5].Success;
            if (SqlKeywords.Contains(word)) return word + (isCall ? "(" : "");
            if (varsMap != null && varsMap.TryGetValue(word, out var lv)) return lv;

            var fmt = options.ConvertIdentifiersToSnakeCase ? _mapper.FormatIdentifier(word, options) : word;
            return isCall ? $"\"public\".{fmt}(" : fmt;
        });

        // Переводим GROUP_CONCAT(expr [ORDER BY ord] [SEPARATOR 'sep']) -> STRING_AGG((expr)::text, 'sep' [ORDER BY ord])
        sql = Regex.Replace(sql,
            @"\bGROUP_CONCAT\s*\(\s*([\s\S]+?)(?:\s+ORDER\s+BY\s+([\s\S]+?))?(?:\s+SEPARATOR\s+('[^']*'))?\s*\)",
            m =>
            {
                var expr = m.Groups[1].Value.Trim();
                var ord = m.Groups[2].Success ? $" ORDER BY {m.Groups[2].Value.Trim()}" : "";
                var sep = m.Groups[3].Success ? m.Groups[3].Value : "','";
                return $"STRING_AGG(({expr})::text, {sep}{ord})";
            },
            RegexOptions.IgnoreCase);

        // Переводим GROUP BY col1, col2 WITH ROLLUP -> GROUP BY ROLLUP(col1, col2)
        sql = Regex.Replace(sql,
            @"\bGROUP\s+BY\s+([^\r\n;]+?)\s+WITH\s+ROLLUP\b",
            "GROUP BY ROLLUP($1)",
            RegexOptions.IgnoreCase);

        return sql;
    }

    private List<string> ParseMySqlParams(string raw, MigrationOptions options)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;

        var parts = SplitTopLevelCommas(raw);
        foreach (var part in parts)
        {
            var clean = Regex.Replace(part.Trim(), @"\s+", " ");
            var m = Regex.Match(clean, @"^(?:(INOUT|OUT|IN)\s+)?`?(\w+)`?\s+([a-zA-Z0-9_]+(?:\s*\([^)]*\))?)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var dir = m.Groups[1].Value.ToUpperInvariant() is "OUT" or "INOUT" ? "INOUT " : "";
                var name = NormalizeVar(m.Groups[2].Value, options);
                var type = MapMySqlTypeToPg(m.Groups[3].Value.Trim());
                list.Add($"{dir}{name} {type}");
            }
        }
        return list;
    }

    private string TranslateTempCols(string colsBlock, MigrationOptions options)
    {
        var res = new List<string>();
        foreach (var part in SplitTopLevelCommas(colsBlock))
        {
            var m = Regex.Match(part.Trim(), @"^`?(\w+)`?\s+(.+)$");
            if (m.Success)
                res.Add($"{_mapper.FormatIdentifier(m.Groups[1].Value, options)} {MapMySqlTypeToPg(m.Groups[2].Value.Trim())}");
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

    private static string MapMySqlTypeToPg(string myType)
    {
        var clean = myType.ToLowerInvariant().Trim();
        int idx = clean.IndexOf('(');
        var baseT = idx > 0 ? clean[..idx].Trim() : clean;
        var args = idx > 0 ? clean[idx..] : "";

        if (clean == "tinyint(1)") return "boolean";

        return baseT switch
        {
            "int" or "integer" or "mediumint" => "integer",
            "bigint" => "bigint",
            "smallint" or "tinyint" => "smallint",
            "decimal" or "numeric" => string.IsNullOrEmpty(args) ? "numeric" : $"numeric{args}",
            "double" => "double precision",
            "float" => "real",
            "varchar" => string.IsNullOrEmpty(args) ? "text" : $"varchar{args}",
            "char" => string.IsNullOrEmpty(args) ? "char(1)" : $"char{args}",
            "text" or "tinytext" or "mediumtext" or "longtext" => "text",
            "datetime" or "timestamp" => "timestamp without time zone",
            "date" => "date",
            "time" => "time",
            "blob" or "longblob" or "varbinary" => "bytea",
            _ => "text"
        };
    }

    private static string NormalizeVar(string v, MigrationOptions options)
    {
        var name = v.StartsWith("v_", StringComparison.OrdinalIgnoreCase) ? v[2..] : v.TrimStart('@');
        return "p_" + (options.ConvertIdentifiersToSnakeCase ? PostgresTypeMapper.ToSnakeCase(name) : name);
    }

    private static string Indent(string text)
    {
        return string.Join("\n", text.Split('\n').Select(line => "    " + line.TrimEnd()));
    }
}
