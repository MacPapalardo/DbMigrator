using System.Text;
using System.Text.RegularExpressions;
using DbMigrator.Core.Models;

namespace DbMigrator.Core.Services;

public record ConvertedProgrammableObject(
    string OriginalName,
    string ObjectType,
    string PostgresSql,
    bool IsSupportedForAutoDeploy,
    string? WarningMessage = null);

public class ProgrammabilityConverter
{
    private readonly PostgresTypeMapper _typeMapper = new();

    public List<ConvertedProgrammableObject> ConvertBatch(IEnumerable<ProgrammableObject> objects, MigrationOptions options)
    {
        return objects.Select(obj => ConvertObject(obj, options)).ToList();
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
            {
                sb.AppendLine($"-- ПРИЧИНА / ПРЕДУПРЕЖДЕНИЕ: {item.WarningMessage}");
            }
            sb.AppendLine(item.PostgresSql);
            sb.AppendLine();
            sb.AppendLine("-- --------------------------------------------------------------------");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public ConvertedProgrammableObject ConvertObject(ProgrammableObject obj, MigrationOptions options)
    {
        var type = obj.ObjectType.ToUpperInvariant();

        if (type.Contains("VIEW"))
            return ConvertView(obj, options);

        if (type.Contains("TRIGGER"))
            return ConvertTrigger(obj, options);

        if (type.Contains("PROCEDURE"))
            return ConvertProcedure(obj, options);

        return new ConvertedProgrammableObject(
            $"{obj.SchemaName}.{obj.Name}",
            obj.ObjectType,
            $"/*\n{obj.Definition}\n*/",
            false,
            "Неподдерживаемый тип объекта.");
    }

    private ConvertedProgrammableObject ConvertView(ProgrammableObject obj, MigrationOptions options)
    {
        string sql = TranslateCommonTSql(obj.Definition, options);
        sql = Regex.Replace(sql, @"CREATE\s+(?:OR\s+ALTER\s+)?VIEW\b", "CREATE OR REPLACE VIEW", RegexOptions.IgnoreCase);
        sql = ConvertTopToLimit(sql);
        sql = EnsureSemicolon(sql);

        bool hasUnsupported = Regex.IsMatch(sql, @"\b(?:CROSS\s+APPLY|OUTER\s+APPLY|PIVOT|UNPIVOT|OPENQUERY)\b", RegexOptions.IgnoreCase);

        return new ConvertedProgrammableObject(
            $"{obj.SchemaName}.{obj.Name}",
            "VIEW",
            sql,
            !hasUnsupported,
            hasUnsupported ? "Содержит APPLY / PIVOT / OPENQUERY — требуется ручная правка." : null);
    }

    private ConvertedProgrammableObject ConvertTrigger(ProgrammableObject obj, MigrationOptions options)
    {
        var raw = obj.Definition;

        var headerMatch = Regex.Match(raw,
            @"CREATE\s+(?:OR\s+ALTER\s+)?TRIGGER\s+(?:\[?(\w+)\]?\.)?\[?(\w+)\]?\s+ON\s+(?:\[?(\w+)\]?\.)?\[?(\w+)\]?\s+(AFTER|FOR|INSTEAD\s+OF)\s+([\w\s,]+?)\s+AS\b",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        if (!headerMatch.Success)
        {
            var fallback = TranslateCommonTSql(raw, options);
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER",
                $"/*\n{fallback}\n*/",
                false, "Не удалось автоматически разобрать заголовок триггера.");
        }

        var trgNameRaw = headerMatch.Groups[2].Value;
        var tableSchemaRaw = string.IsNullOrWhiteSpace(headerMatch.Groups[3].Value) ? obj.SchemaName : headerMatch.Groups[3].Value;
        var tableNameRaw = headerMatch.Groups[4].Value;
        var timingRaw = headerMatch.Groups[5].Value.ToUpperInvariant();
        var eventsRaw = headerMatch.Groups[6].Value.ToUpperInvariant();

        var pgSchema = _typeMapper.FormatSchema(tableSchemaRaw, options);
        var pgTable = _typeMapper.FormatIdentifier(tableNameRaw, options);
        var pgTrgName = _typeMapper.FormatIdentifier(trgNameRaw, options);
        var pgFuncName = _typeMapper.FormatIdentifier($"{trgNameRaw}_fn", options);

        string pgTiming = timingRaw.Contains("INSTEAD") ? "INSTEAD OF" : "AFTER";
        var events = eventsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                              .Select(e => e.ToUpperInvariant())
                              .Where(e => e is "INSERT" or "UPDATE" or "DELETE");
        string pgEvents = string.Join(" OR ", events);

        string body = raw[(headerMatch.Index + headerMatch.Length)..].Trim();
        body = StripOuterBeginEnd(body);
        body = TranslatePlPgSqlBody(body, options, wrapLastSelectInReturnQuery: false);

        // Распознаем паттерн самообновления текущей таблицы:
        // UPDATE t SET Col = Expr FROM "public"."table" t INNER JOIN inserted i ON t.Id = i.Id;
        var selfUpdateRegex = new Regex(
            @"UPDATE\s+(\w+)\s+SET\s+(.*?)\s+FROM\s+(?:""?\w+""?\.)?""?" + Regex.Escape(options.ConvertIdentifiersToSnakeCase ? PostgresTypeMapper.ToSnakeCase(tableNameRaw) : tableNameRaw) + @"""?\s+\1\s+(?:INNER\s+)?JOIN\s+inserted\s+(\w+)\s+ON\s+\1\.\w+\s*=\s*\3\.\w+\s*;?",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        if (selfUpdateRegex.IsMatch(body))
        {
            pgTiming = "BEFORE"; // В PostgreSQL менять значения NEW можно только в BEFORE-триггере
            body = selfUpdateRegex.Replace(body, match =>
            {
                var targetAlias = match.Groups[1].Value;
                var setClause = match.Groups[2].Value.Trim();
                var insAlias = match.Groups[3].Value;

                // Разбираем присваивания внутри SET (например: CreatedAt = (CURRENT_TIMESTAMP ...), UpdatedBy = i.User)
                var assignments = setClause.Split(',', StringSplitOptions.RemoveEmptyEntries);
                var pgLines = new List<string>();

                foreach (var assign in assignments)
                {
                    var eqIdx = assign.IndexOf('=');
                    if (eqIdx <= 0) continue;

                    var colRaw = assign[..eqIdx].Trim();
                    // Убираем префикс алиаса таблицы (t.CreatedAt -> CreatedAt)
                    if (colRaw.StartsWith(targetAlias + ".", StringComparison.OrdinalIgnoreCase))
                        colRaw = colRaw[(targetAlias.Length + 1)..];

                    var exprRaw = assign[(eqIdx + 1)..].Trim();
                    // Заменяем обращения к алиасу inserted (i.Col -> NEW."col")
                    exprRaw = Regex.Replace(exprRaw, $@"\b{Regex.Escape(insAlias)}\.(\w+)", m =>
                    {
                        var refCol = _typeMapper.FormatIdentifier(m.Groups[1].Value, options);
                        return $"NEW.{refCol}";
                    }, RegexOptions.IgnoreCase);

                    var pgCol = _typeMapper.FormatIdentifier(colRaw, options);
                    pgLines.Add($"NEW.{pgCol} := {exprRaw};");
                }

                return string.Join("\n", pgLines);
            });
        }

        // Обычные обращения INSERTED.Col / DELETED.Col
        body = Regex.Replace(body, @"\bINSERTED\.(\w+)", m => $"NEW.{_typeMapper.FormatIdentifier(m.Groups[1].Value, options)}", RegexOptions.IgnoreCase);
        body = Regex.Replace(body, @"\bDELETED\.(\w+)", m => $"OLD.{_typeMapper.FormatIdentifier(m.Groups[1].Value, options)}", RegexOptions.IgnoreCase);

        bool usesInsertedTable = Regex.IsMatch(body, @"\b(?:FROM|JOIN)\s+""?(?:inserted|deleted)""?\b", RegexOptions.IgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE OR REPLACE FUNCTION {pgSchema}.{pgFuncName}()");
        sb.AppendLine("RETURNS TRIGGER AS $$");
        sb.AppendLine("BEGIN");
        sb.AppendLine(Indent(body));
        sb.AppendLine("    RETURN COALESCE(NEW, OLD);");
        sb.AppendLine("END;");
        sb.AppendLine("$$ LANGUAGE plpgsql;");
        sb.AppendLine();
        sb.AppendLine($"DROP TRIGGER IF EXISTS {pgTrgName} ON {pgSchema}.{pgTable};");
        sb.AppendLine($"CREATE TRIGGER {pgTrgName}");
        sb.AppendLine($"    {pgTiming} {pgEvents} ON {pgSchema}.{pgTable}");
        sb.AppendLine($"    FOR EACH ROW EXECUTE FUNCTION {pgSchema}.{pgFuncName}();");

        return new ConvertedProgrammableObject(
            $"{obj.SchemaName}.{obj.Name}",
            "TRIGGER",
            sb.ToString(),
            !usesInsertedTable,
            usesInsertedTable ? "Использует сложный JOIN с INSERTED/DELETED (в PG доступны только построчные NEW/OLD)." : null);
    }
    private ConvertedProgrammableObject ConvertProcedure(ProgrammableObject obj, MigrationOptions options)
    {
        var raw = obj.Definition;

        var asMatch = Regex.Match(raw,
            @"CREATE\s+(?:OR\s+ALTER\s+)?PROC(?:EDURE)?\s+(?:\[?(\w+)\]?\.)?\[?(\w+)\]?(.*?)\bAS\b",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        if (!asMatch.Success)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "PROCEDURE",
                $"/*\n{TranslateCommonTSql(raw, options)}\n*/",
                false, "Не удалось распознать заголовок процедуры.");
        }

        var procNameRaw = asMatch.Groups[2].Value;
        var paramsBlock = asMatch.Groups[3].Value.Trim();
        var bodyRaw = raw[(asMatch.Index + asMatch.Length)..].Trim();

        var pgSchema = _typeMapper.FormatSchema(obj.SchemaName, options);
        var pgProcName = _typeMapper.FormatIdentifier(procNameRaw, options);

        var pgParams = ParseProcedureParameters(paramsBlock, options);

        bool returnsResultSet = Regex.IsMatch(bodyRaw, @"(?<!INSERT\s+INTO\s+\S+\s+)\bSELECT\b(?![^;]*\bINTO\b)", RegexOptions.IgnoreCase);
        bool hasKnownResultSchema = obj.ResultColumns.Count > 0;
        bool hasComplexConstructs = Regex.IsMatch(bodyRaw, @"(?:#\w+|\bCURSOR\b|\bMERGE\b|\bEXEC\b|\bTRY\b)", RegexOptions.IgnoreCase);

        bodyRaw = StripOuterBeginEnd(bodyRaw);

        var localVars = new List<string>();
        bodyRaw = Regex.Replace(bodyRaw, @"DECLARE\s+(@\w+)\s+([a-zA-Z0-9_]+(?:\s*\(\s*\d+(?:\s*,\s*\d+)?\s*\))?)\s*(?:=\s*([^;\r\n]+))?;?", match =>
        {
            var varName = NormalizeVarName(match.Groups[1].Value, options);
            var pgType = MapInlineSqlType(match.Groups[2].Value);
            var defaultVal = match.Groups[3].Success ? $" := {TranslateCommonTSql(match.Groups[3].Value.Trim(), options)}" : "";
            localVars.Add($"    {varName} {pgType}{defaultVal};");
            return string.Empty;
        }, RegexOptions.IgnoreCase);

        bool createAsFunction = returnsResultSet && hasKnownResultSchema;
        var translatedBody = TranslatePlPgSqlBody(bodyRaw, options, wrapLastSelectInReturnQuery: createAsFunction);

        var sb = new StringBuilder();
        if (createAsFunction)
        {
            // Для возвращаемых таблиц в PG используем text вместо varchar(N), чтобы избежать ошибок несовпадения длины
            var returnCols = obj.ResultColumns.Select(c =>
            {
                var cName = _typeMapper.FormatIdentifier(c.Name, options);
                var mappedType = _typeMapper.MapColumn(c).PostgresType;
                if (mappedType.StartsWith("varchar") || mappedType.StartsWith("char"))
                    mappedType = "text";

                return $"{cName} {mappedType}";
            });

            sb.AppendLine($"CREATE OR REPLACE FUNCTION {pgSchema}.{pgProcName}({string.Join(", ", pgParams)})");
            sb.AppendLine($"RETURNS TABLE({string.Join(", ", returnCols)})");

            // Оборачиваем финальный SELECT в подзапрос с явным приведением типов под RETURNS TABLE
            var castSelects = obj.ResultColumns.Select(c =>
            {
                var mappedType = _typeMapper.MapColumn(c).PostgresType;
                if (mappedType.StartsWith("varchar") || mappedType.StartsWith("char"))
                    mappedType = "text";

                var aliasName = c.Name.ToLowerInvariant();
                return $"_res.\"{aliasName}\"::{mappedType}";
            });

            var rqIndex = translatedBody.IndexOf("RETURN QUERY\n", StringComparison.Ordinal);
            if (rqIndex >= 0)
            {
                var before = translatedBody[..rqIndex];
                var innerSelect = translatedBody[(rqIndex + "RETURN QUERY\n".Length)..].TrimEnd(';');
                translatedBody = $"{before}RETURN QUERY\nSELECT {string.Join(", ", castSelects)}\nFROM (\n{innerSelect}\n) AS _res;";
            }
        }
        else
        {
            sb.AppendLine($"CREATE OR REPLACE PROCEDURE {pgSchema}.{pgProcName}({string.Join(", ", pgParams)})");
        }

        sb.AppendLine("LANGUAGE plpgsql");
        sb.AppendLine("AS $$");
        if (localVars.Count > 0)
        {
            sb.AppendLine("DECLARE");
            foreach (var v in localVars) sb.AppendLine(v);
        }
        sb.AppendLine("BEGIN");
        sb.AppendLine(Indent(translatedBody));
        sb.AppendLine("END;");
        sb.AppendLine("$$;");

        string? warning = null;
        if (returnsResultSet && !hasKnownResultSchema)
            warning = "Процедура возвращает динамический SELECT (не удалось автоматически вывести колонки для RETURNS TABLE).";
        else if (hasComplexConstructs)
            warning = "Содержит временные таблицы (#temp), курсоры, MERGE или TRY/CATCH.";

        return new ConvertedProgrammableObject(
            $"{obj.SchemaName}.{obj.Name}",
            createAsFunction ? "FUNCTION (из PROC)" : "PROCEDURE",
            sb.ToString(),
            warning == null,
            warning);
    }


    private List<string> ParseProcedureParameters(string paramsBlock, MigrationOptions options)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(paramsBlock)) return result;

        if (paramsBlock.StartsWith('(') && paramsBlock.EndsWith(')'))
            paramsBlock = paramsBlock[1..^1].Trim();

        var parts = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < paramsBlock.Length; i++)
        {
            if (paramsBlock[i] == '(') depth++;
            else if (paramsBlock[i] == ')') depth--;
            else if (paramsBlock[i] == ',' && depth == 0)
            {
                parts.Add(paramsBlock[start..i]);
                start = i + 1;
            }
        }
        parts.Add(paramsBlock[start..]);

        foreach (var part in parts)
        {
            var clean = part.Trim();
            if (string.IsNullOrEmpty(clean)) continue;

            var m = Regex.Match(clean, @"^(@\w+)\s+([a-zA-Z0-9_]+(?:\s*\([^)]+\))?)(?:\s+(OUT(?:PUT)?))?(?:\s*=\s*(.+))?$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var pName = NormalizeVarName(m.Groups[1].Value, options);
                var pType = MapInlineSqlType(m.Groups[2].Value);
                var direction = m.Groups[3].Success ? "INOUT " : "";
                var defVal = m.Groups[4].Success ? $" DEFAULT {TranslateCommonTSql(m.Groups[4].Value.Trim(), options)}" : "";

                result.Add($"{direction}{pName} {pType}{defVal}");
            }
        }

        return result;
    }
    private string TranslatePlPgSqlBody(string body, MigrationOptions options, bool wrapLastSelectInReturnQuery)
    {
        var sql = TranslateCommonTSql(body, options);

        sql = Regex.Replace(sql, @"\bSET\s+(@\w+)\s*=", m => $"{NormalizeVarName(m.Groups[1].Value, options)} :=", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"@(\w+)", m => NormalizeVarName(m.Value, options));

        sql = Regex.Replace(sql, @"\bIF\s+(.+?)\s+BEGIN\b", "IF $1 THEN", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bEND\s+ELSE\s+BEGIN\b", "ELSE", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bEND\b(?!\s*;|\s+IF|\s+LOOP|\s+CASE)", "END IF;", RegexOptions.IgnoreCase);

        if (wrapLastSelectInReturnQuery)
        {
            var lastSelectMatch = Regex.Match(sql, @"\bSELECT\b", RegexOptions.IgnoreCase | RegexOptions.RightToLeft);
            if (lastSelectMatch.Success)
            {
                sql = sql.Insert(lastSelectMatch.Index, "RETURN QUERY\n");
            }
        }

        sql = EnsureSemicolon(sql);
        return sql;
    }

    private string TranslateCommonTSql(string sql, MigrationOptions options)
    {
        sql = Regex.Replace(sql, @"\bSET\s+NOCOUNT\s+(?:ON|OFF)\s*;?", "", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"(?m)^\s*GO\s*$", "", RegexOptions.IgnoreCase);

        var sb = new StringBuilder();
        int idx = 0;
        while (idx < sql.Length)
        {
            int open = sql.IndexOf('[', idx);
            if (open == -1)
            {
                sb.Append(sql, idx, sql.Length - idx);
                break;
            }
            int close = sql.IndexOf(']', open + 1);
            if (close == -1)
            {
                sb.Append(sql, idx, sql.Length - idx);
                break;
            }

            sb.Append(sql, idx, open - idx);
            var rawName = sql.Substring(open + 1, close - open - 1);

            if (rawName.Equals("dbo", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(options.TargetSchemaOverride))
            {
                sb.Append($"\"{options.TargetSchemaOverride}\"");
            }
            else
            {
                var formatted = options.ConvertIdentifiersToSnakeCase
                    ? PostgresTypeMapper.ToSnakeCase(rawName)
                    : rawName;
                sb.Append($"\"{formatted}\"");
            }

            idx = close + 1;
        }
        sql = sb.ToString();

        var targetSchema = string.IsNullOrWhiteSpace(options.TargetSchemaOverride) ? "public" : options.TargetSchemaOverride;
        sql = Regex.Replace(sql, @"\bdbo\.([a-zA-Z_][a-zA-Z0-9_]*)", match =>
        {
            var tbl = match.Groups[1].Value;
            var formattedTbl = options.ConvertIdentifiersToSnakeCase ? PostgresTypeMapper.ToSnakeCase(tbl) : tbl;
            return $"\"{targetSchema}\".\"{formattedTbl}\"";
        }, RegexOptions.IgnoreCase);

        sql = Regex.Replace(sql, @"\bN'", "'");

        sql = Regex.Replace(sql, @"\bGETDATE\s*\(\s*\)", "CURRENT_TIMESTAMP", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bSYSDATETIME\s*\(\s*\)", "CURRENT_TIMESTAMP", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bGETUTCDATE\s*\(\s*\)", "(CURRENT_TIMESTAMP AT TIME ZONE 'UTC')", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bSYSUTCDATETIME\s*\(\s*\)", "(CURRENT_TIMESTAMP AT TIME ZONE 'UTC')", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bNEWID\s*\(\s*\)", "gen_random_uuid()", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bISNULL\s*\(", "COALESCE(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bLEN\s*\(", "LENGTH(", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bSCOPE_IDENTITY\s*\(\s*\)", "lastval()", RegexOptions.IgnoreCase);

        sql = Regex.Replace(sql, @"\bDATEADD\s*\(\s*(\w+)\s*,\s*(-?\d+)\s*,\s*([^)]+)\)",
            "($3 + INTERVAL '$2 $1')", RegexOptions.IgnoreCase);

        sql = Regex.Replace(sql, @"\bNVARCHAR\s*\(\s*MAX\s*\)", "TEXT", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bVARCHAR\s*\(\s*MAX\s*\)", "TEXT", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bNVARCHAR\b", "VARCHAR", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bDATETIME2?\b", "TIMESTAMP", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bUNIQUEIDENTIFIER\b", "UUID", RegexOptions.IgnoreCase);
        sql = Regex.Replace(sql, @"\bBIT\b", "BOOLEAN", RegexOptions.IgnoreCase);

        sql = Regex.Replace(sql, @"\bWITH\s*\(\s*NOLOCK\s*\)", "", RegexOptions.IgnoreCase);

        return sql.Trim();
    }

    private static string ConvertTopToLimit(string sql)
    {
        return Regex.Replace(sql,
            @"\bSELECT\s+TOP\s*\(?\s*(\d+)\s*\)?\s+(.*?)(?=\s*(?:;|$|\bUNION\b))",
            "SELECT $2 LIMIT $1",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
    }

    private string MapInlineSqlType(string rawType)
    {
        var clean = rawType.Trim();
        var match = Regex.Match(clean, @"^([a-zA-Z0-9_]+)(?:\s*\(\s*(\d+|MAX)(?:\s*,\s*(\d+))?\s*\))?$", RegexOptions.IgnoreCase);
        if (!match.Success) return clean.ToLowerInvariant();

        var baseType = match.Groups[1].Value.ToLowerInvariant();
        int maxLen = 0;
        byte prec = 18, scale = 0;

        if (match.Groups[2].Success)
        {
            if (match.Groups[2].Value.Equals("MAX", StringComparison.OrdinalIgnoreCase))
                maxLen = -1;
            else if (int.TryParse(match.Groups[2].Value, out int parsed))
                maxLen = parsed;
        }
        if (match.Groups[3].Success && byte.TryParse(match.Groups[3].Value, out byte parsedScale))
        {
            prec = (byte)maxLen;
            scale = parsedScale;
        }

        var dummyCol = new ColumnMetadata
        {
            SqlDataType = baseType,
            MaxLength = maxLen,
            Precision = prec,
            Scale = scale
        };

        return _typeMapper.MapColumn(dummyCol).PostgresType;
    }

    private static string NormalizeVarName(string atVar, MigrationOptions options)
    {
        var name = atVar.TrimStart('@');
        var formatted = options.ConvertIdentifiersToSnakeCase
            ? PostgresTypeMapper.ToSnakeCase(name)
            : name;
        return $"p_{formatted}";
    }

    private static string StripOuterBeginEnd(string body)
    {
        var trimmed = body.Trim();
        if (trimmed.EndsWith(';'))
            trimmed = trimmed[..^1].Trim();

        if (trimmed.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) &&
            trimmed.EndsWith("END", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[5..^3].Trim();
        }
        return trimmed;
    }

    private static string EnsureSemicolon(string sql)
    {
        sql = sql.Trim();
        return sql.EndsWith(';') ? sql : sql + ";";
    }

    private static string Indent(string text)
    {
        return string.Join("\n", text.Split('\n').Select(line => "    " + line.TrimEnd()));
    }
}
