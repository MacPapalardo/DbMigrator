using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.MsSql;
using DbMigrator.Core.Services.MySql;
using Npgquery;

namespace DbMigrator.Core.Services.Postgres;

public static class PlPgSqlNativeAstTranslator
{
    private static readonly HashSet<string> SystemVars = new(StringComparer.OrdinalIgnoreCase)
    {
        "found", "new", "old", "sqlstate", "sqlerrm", "tg_name", "tg_when", "tg_level",
        "tg_op", "tg_relid", "tg_relname", "tg_table_name", "tg_table_schema", "tg_nargs", "tg_argv"
    };

    public static bool TryTranslateRoutine(
        string fullCreateRoutineSql,
        DatabaseEngineType targetEngine,
        MigrationOptions options,
        IEnumerable<string> paramNames,
        out List<string> targetDeclarations,
        out List<string> targetHandlers,
        out string targetBodySql)
    {
        targetDeclarations = new List<string>();
        targetHandlers = new List<string>();
        targetBodySql = string.Empty;

        try
        {
            using var parser = new Parser();
            var parseResult = parser.ParsePlpgsql(fullCreateRoutineSql);
            if (!string.IsNullOrWhiteSpace(parseResult.Error) || string.IsNullOrWhiteSpace(parseResult.ParseTree))
                return false;

            using var doc = JsonDocument.Parse(parseResult.ParseTree);
            var root = doc.RootElement;

            JsonElement funcNode;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() != 0)
            {
                var first = root.EnumerateArray().First();
                if (!first.TryGetProperty("PLpgSQL_function", out funcNode))
                    return false;
            }
            else if (!root.TryGetProperty("PLpgSQL_function", out funcNode))
            {
                return false;
            }

            var ctx = new AstCtx(targetEngine, options);
            foreach (var p in paramNames)
            {
                var cleanP = p.Trim();
                if (!string.IsNullOrEmpty(cleanP))
                {
                    ctx.KnownVars[cleanP] = ctx.NormalizeVar(cleanP);
                    ctx.ParameterNames.Add(cleanP);
                }
            }

            // Собираем имена выходных колонок из RETURNS TABLE(...), чтобы не объявлять их как локальные DECLARE
            var returnTableCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var retTableMatch = Regex.Match(fullCreateRoutineSql, @"\bRETURNS\s+TABLE\s*\(([\s\S]*?)\)\s*(?:LANGUAGE|AS\b)", RegexOptions.IgnoreCase);
            if (retTableMatch.Success)
            {
                foreach (var colDef in retTableMatch.Groups[1].Value.Split(','))
                {
                    var colMatch = Regex.Match(colDef.Trim(), @"^""?([a-zA-Z_]\w*)""?\s+");
                    if (colMatch.Success)
                        returnTableCols.Add(colMatch.Groups[1].Value);
                }
            }

            if (funcNode.TryGetProperty("datums", out var datumsArr) && datumsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in datumsArr.EnumerateArray())
                {
                    if (!item.TryGetProperty("PLpgSQL_var", out var varNode)) continue;

                    var refName = varNode.TryGetProperty("refname", out var rn) ? rn.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(refName) || refName.StartsWith('$') || SystemVars.Contains(refName))
                        continue;

                    // Если имя совпадает с входным параметром — оставляем его в KnownVars, но не создаём DECLARE
                    if (ctx.ParameterNames.Contains(refName))
                    {
                        ctx.KnownVars[refName] = ctx.NormalizeVar(refName);
                        continue;
                    }

                    // Если это выходная колонка RETURNS TABLE (не являющаяся входным параметром) — пропускаем DECLARE
                    if (returnTableCols.Contains(refName))
                        continue;

                    var targetVar = ctx.NormalizeVar(refName);
                    ctx.KnownVars[refName] = targetVar;

                    var pgType = ExtractDataType(varNode);
                    var mappedType = ctx.MapDataType(pgType);
                    string? defaultExpr = null;

                    if (varNode.TryGetProperty("default_val", out var defNode) &&
                        defNode.TryGetProperty("PLpgSQL_expr", out var defExprNode) &&
                        defExprNode.TryGetProperty("query", out var defQuery))
                    {
                        var rawDef = defQuery.GetString() ?? "";
                        rawDef = Regex.Replace(rawDef, @"^\s*SELECT\s+", "", RegexOptions.IgnoreCase).Trim();
                        defaultExpr = ctx.TranslateExpression(rawDef);
                    }

                    if (targetEngine == DatabaseEngineType.MsSql)
                    {
                        var defSuffix = defaultExpr != null ? $" = {defaultExpr}" : "";
                        targetDeclarations.Add($"DECLARE {targetVar} {mappedType}{defSuffix};");
                    }
                    else if (targetEngine == DatabaseEngineType.MySql)
                    {
                        var defSuffix = defaultExpr != null ? $" DEFAULT {defaultExpr}" : "";
                        targetDeclarations.Add($"DECLARE {targetVar} {mappedType}{defSuffix};");
                    }
                }
            }

            if (!funcNode.TryGetProperty("action", out var actionNode) ||
                !actionNode.TryGetProperty("PLpgSQL_stmt_block", out var rootBlock))
            {
                return false;
            }

            var bodySb = new StringBuilder();
            if (targetEngine == DatabaseEngineType.MsSql)
            {
                foreach (var d in targetDeclarations)
                    bodySb.AppendLine(d);
            }

            var rendered = RenderBlock(rootBlock, ctx);
            bodySb.Append(rendered);

            if (targetEngine == DatabaseEngineType.MySql && ctx.MySqlHandlers.Count != 0)
            {
                targetDeclarations.Insert(0, "DECLARE v_err_msg TEXT DEFAULT '';");
            }

            targetHandlers.AddRange(ctx.MySqlHandlers);
            targetBodySql = bodySb.ToString().Trim();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ExtractDataType(JsonElement varNode)
    {
        if (varNode.TryGetProperty("datatype", out var dtOuter) &&
            dtOuter.TryGetProperty("PLpgSQL_type", out var dtInner) &&
            dtInner.TryGetProperty("typname", out var tn))
        {
            return tn.GetString() ?? "text";
        }
        return "text";
    }
    private static string RenderBlock(JsonElement blockNode, AstCtx ctx)
    {
        var tryBodySb = new StringBuilder();
        if (blockNode.TryGetProperty("body", out var bodyArr) && bodyArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var stmtWrapper in bodyArr.EnumerateArray())
            {
                var line = RenderStatement(stmtWrapper, ctx);
                if (!string.IsNullOrWhiteSpace(line))
                    tryBodySb.AppendLine(line);
            }
        }

        var tryCode = tryBodySb.ToString().Trim();

        if (blockNode.TryGetProperty("exceptions", out var excOuter) &&
            excOuter.TryGetProperty("PLpgSQL_exception_block", out var excBlock) &&
            excBlock.TryGetProperty("exc_list", out var excList) &&
            excList.ValueKind == JsonValueKind.Array &&
            excList.GetArrayLength() != 0)
        {
            var catchSb = new StringBuilder();
            foreach (var excItem in excList.EnumerateArray())
            {
                if (excItem.TryGetProperty("PLpgSQL_exception", out var excNode) &&
                    excNode.TryGetProperty("action", out var excActions) &&
                    excActions.ValueKind == JsonValueKind.Array)
                {
                    foreach (var act in excActions.EnumerateArray())
                    {
                        var line = RenderStatement(act, ctx);
                        if (!string.IsNullOrWhiteSpace(line))
                            catchSb.AppendLine(line);
                    }
                }
            }

            var catchCode = catchSb.ToString().Trim();

            if (ctx.Target == DatabaseEngineType.MsSql)
            {
                return $"BEGIN TRY\n{Indent(tryCode)}\nEND TRY\nBEGIN CATCH\n{Indent(catchCode)}\nEND CATCH;";
            }

            if (ctx.Target == DatabaseEngineType.MySql)
            {
                var cleanCatch = Regex.Replace(catchCode, @"\u0060?sqlerrm\u0060?", "v_err_msg", RegexOptions.IgnoreCase);
                ctx.MySqlHandlers.Add($"DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN GET DIAGNOSTICS CONDITION 1 v_err_msg = MESSAGE_TEXT; {cleanCatch.Replace("\n", " ")} END;");
                return tryCode;
            }
        }

        return tryCode;
    }

    private static string RenderStatement(JsonElement stmtWrapper, AstCtx ctx)
    {
        if (stmtWrapper.ValueKind != JsonValueKind.Object) return string.Empty;

        foreach (var prop in stmtWrapper.EnumerateObject())
        {
            var node = prop.Value;
            switch (prop.Name)
            {
                case "PLpgSQL_stmt_block":
                    return RenderBlock(node, ctx);

                case "PLpgSQL_stmt_assign":
                    return RenderAssign(node, ctx);

                case "PLpgSQL_stmt_if":
                    return RenderIf(node, ctx);

                case "PLpgSQL_stmt_while":
                    return RenderWhile(node, ctx);

                case "PLpgSQL_stmt_fori":
                    return RenderForI(node, ctx);

                case "PLpgSQL_stmt_return":
                    return RenderReturn(node, ctx);

                case "PLpgSQL_stmt_return_query":
                    return RenderReturnQuery(node, ctx);

                case "PLpgSQL_stmt_execsql":
                    return RenderExecSql(node, ctx);

                case "PLpgSQL_stmt_perform":
                    return RenderPerform(node, ctx);

                case "PLpgSQL_stmt_raise":
                    return RenderRaise(node, ctx);

                case "PLpgSQL_stmt_exit":
                    return ctx.Target == DatabaseEngineType.MsSql ? "BREAK;" : "LEAVE main_loop;";
            }
        }

        return string.Empty;
    }
    private static string RenderAssign(JsonElement node, AstCtx ctx)
    {
        var rawExpr = ExtractExprQuery(node, "expr");
        var match = Regex.Match(rawExpr, @"^([a-zA-Z_][a-zA-Z0-9_.]*)\s*:=\s*([\s\S]+)$");
        if (match.Success)
        {
            var leftRaw = match.Groups[1].Value;
            var rightTranslated = ctx.TranslateExpression(match.Groups[2].Value.Trim());

            if (leftRaw.StartsWith("NEW.", StringComparison.OrdinalIgnoreCase))
            {
                var col = ctx.FormatIdentifier(leftRaw[4..]);
                return ctx.Target == DatabaseEngineType.MsSql
                    ? $"SET inserted.{col} = {rightTranslated};"
                    : $"SET NEW.{col} = {rightTranslated};";
            }

            var targetVar = ctx.KnownVars.TryGetValue(leftRaw, out var mapped) ? mapped : ctx.NormalizeVar(leftRaw);
            return $"SET {targetVar} = {rightTranslated};";
        }

        return ctx.TranslateExpression(rawExpr) + ";";
    }

    private static string RenderIf(JsonElement node, AstCtx ctx)
    {
        var cond = ctx.TranslateExpression(ExtractExprQuery(node, "cond"));
        var thenSb = new StringBuilder();
        if (node.TryGetProperty("then_body", out var thenArr) && thenArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in thenArr.EnumerateArray())
            {
                var line = RenderStatement(s, ctx);
                if (!string.IsNullOrWhiteSpace(line)) thenSb.AppendLine(line);
            }
        }

        var sb = new StringBuilder();
        if (ctx.Target == DatabaseEngineType.MsSql)
        {
            sb.AppendLine($"IF {cond}");
            sb.AppendLine("BEGIN");
            sb.AppendLine(Indent(thenSb.ToString().Trim()));
            sb.Append("END");

            if (node.TryGetProperty("elsif_list", out var elsifArr) && elsifArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in elsifArr.EnumerateArray())
                {
                    if (!item.TryGetProperty("PLpgSQL_if_elsif", out var elsifNode)) continue;
                    var eCond = ctx.TranslateExpression(ExtractExprQuery(elsifNode, "cond"));
                    var eBody = new StringBuilder();
                    if (elsifNode.TryGetProperty("stmts", out var eStmts) && eStmts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var s in eStmts.EnumerateArray())
                        {
                            var l = RenderStatement(s, ctx);
                            if (!string.IsNullOrWhiteSpace(l)) eBody.AppendLine(l);
                        }
                    }
                    sb.AppendLine();
                    sb.AppendLine($"ELSE IF {eCond}");
                    sb.AppendLine("BEGIN");
                    sb.AppendLine(Indent(eBody.ToString().Trim()));
                    sb.Append("END");
                }
            }

            if (node.TryGetProperty("else_body", out var elseArr) && elseArr.ValueKind == JsonValueKind.Array && elseArr.GetArrayLength() != 0)
            {
                var elseSb = new StringBuilder();
                foreach (var s in elseArr.EnumerateArray())
                {
                    var l = RenderStatement(s, ctx);
                    if (!string.IsNullOrWhiteSpace(l)) elseSb.AppendLine(l);
                }
                sb.AppendLine();
                sb.AppendLine("ELSE");
                sb.AppendLine("BEGIN");
                sb.AppendLine(Indent(elseSb.ToString().Trim()));
                sb.Append("END");
            }
            sb.Append(';');
        }
        else
        {
            sb.AppendLine($"IF {cond} THEN");
            sb.AppendLine(Indent(thenSb.ToString().Trim()));

            if (node.TryGetProperty("elsif_list", out var elsifArr) && elsifArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in elsifArr.EnumerateArray())
                {
                    if (!item.TryGetProperty("PLpgSQL_if_elsif", out var elsifNode)) continue;
                    var eCond = ctx.TranslateExpression(ExtractExprQuery(elsifNode, "cond"));
                    var eBody = new StringBuilder();
                    if (elsifNode.TryGetProperty("stmts", out var eStmts) && eStmts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var s in eStmts.EnumerateArray())
                        {
                            var l = RenderStatement(s, ctx);
                            if (!string.IsNullOrWhiteSpace(l)) eBody.AppendLine(l);
                        }
                    }
                    sb.AppendLine($"ELSEIF {eCond} THEN");
                    sb.AppendLine(Indent(eBody.ToString().Trim()));
                }
            }

            if (node.TryGetProperty("else_body", out var elseArr) && elseArr.ValueKind == JsonValueKind.Array && elseArr.GetArrayLength() != 0)
            {
                var elseSb = new StringBuilder();
                foreach (var s in elseArr.EnumerateArray())
                {
                    var l = RenderStatement(s, ctx);
                    if (!string.IsNullOrWhiteSpace(l)) elseSb.AppendLine(l);
                }
                sb.AppendLine("ELSE");
                sb.AppendLine(Indent(elseSb.ToString().Trim()));
            }
            sb.Append("END IF;");
        }

        return sb.ToString();
    }

    private static string RenderWhile(JsonElement node, AstCtx ctx)
    {
        var cond = ctx.TranslateExpression(ExtractExprQuery(node, "cond"));
        var bodySb = new StringBuilder();
        if (node.TryGetProperty("body", out var bodyArr) && bodyArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in bodyArr.EnumerateArray())
            {
                var l = RenderStatement(s, ctx);
                if (!string.IsNullOrWhiteSpace(l)) bodySb.AppendLine(l);
            }
        }

        return ctx.Target == DatabaseEngineType.MsSql
            ? $"WHILE {cond}\nBEGIN\n{Indent(bodySb.ToString().Trim())}\nEND;"
            : $"WHILE {cond} DO\n{Indent(bodySb.ToString().Trim())}\nEND WHILE;";
    }

    private static string RenderForI(JsonElement node, AstCtx ctx)
    {
        var lower = ctx.TranslateExpression(ExtractExprQuery(node, "lower"));
        var upper = ctx.TranslateExpression(ExtractExprQuery(node, "upper"));
        var varName = "i";
        if (node.TryGetProperty("var", out var vNode) &&
            vNode.TryGetProperty("PLpgSQL_var", out var vInner) &&
            vInner.TryGetProperty("refname", out var rn))
        {
            varName = rn.GetString() ?? "i";
        }

        var targetVar = ctx.KnownVars.TryGetValue(varName, out var mapped) ? mapped : ctx.NormalizeVar(varName);

        var bodySb = new StringBuilder();
        if (node.TryGetProperty("body", out var bodyArr) && bodyArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in bodyArr.EnumerateArray())
            {
                var l = RenderStatement(s, ctx);
                if (!string.IsNullOrWhiteSpace(l)) bodySb.AppendLine(l);
            }
        }

        return ctx.Target == DatabaseEngineType.MsSql
            ? $"SET {targetVar} = {lower};\nWHILE {targetVar} <= {upper}\nBEGIN\n{Indent(bodySb.ToString().Trim())}\n    SET {targetVar} = {targetVar} + 1;\nEND;"
            : $"SET {targetVar} = {lower};\nWHILE {targetVar} <= {upper} DO\n{Indent(bodySb.ToString().Trim())}\n    SET {targetVar} = {targetVar} + 1;\nEND WHILE;";
    }
    private static string RenderReturn(JsonElement node, AstCtx ctx)
    {
        var raw = ExtractExprQuery(node, "expr");
        if (string.IsNullOrWhiteSpace(raw) || Regex.IsMatch(raw, @"^(?:COALESCE\s*\(\s*NEW\s*,\s*OLD\s*\)|NEW|OLD)$", RegexOptions.IgnoreCase))
            return string.Empty;

        return $"RETURN {ctx.TranslateExpression(raw)};";
    }

    private static string RenderReturnQuery(JsonElement node, AstCtx ctx)
    {
        var rawQuery = ExtractExprQuery(node, "query");
        var innerMatch = Regex.Match(rawQuery, @"^\s*SELECT\s+[\s\S]+?\s+FROM\s*\(\s*([\s\S]+?)\s*\)\s+AS\s+_res\s*$", RegexOptions.IgnoreCase);
        if (innerMatch.Success)
            rawQuery = innerMatch.Groups[1].Value.Trim();

        // Проверяем, не ссылается ли запрос на локальные переменные PL/pgSQL или временные таблицы
        bool usesLocalVarsOrTemp = ctx.KnownVars.Keys.Any(v => Regex.IsMatch(rawQuery, $@"\b{Regex.Escape(v)}\b", RegexOptions.IgnoreCase)) ||
                                   ctx.TempTables.Any(t => Regex.IsMatch(rawQuery, $@"\b{Regex.Escape(t)}\b", RegexOptions.IgnoreCase));

        if (!usesLocalVarsOrTemp &&
            SqlAstQueryRewriter.TryRewriteSelectQuery(rawQuery, DatabaseEngineType.PostgreSql, ctx.Target, ctx.Options, out var astSql))
        {
            return astSql + ";";
        }

        return ctx.TranslateExpression(rawQuery) + ";";
    }

    private static string RenderExecSql(JsonElement node, AstCtx ctx)
    {
        var rawSql = ExtractExprQuery(node, "sqlstmt");
        if (string.IsNullOrWhiteSpace(rawSql)) return string.Empty;

        var tmpCreate = Regex.Match(rawSql,
            @"^\s*CREATE\s+(?:TEMP|TEMPORARY)\s+TABLE\s+""?(\w+)""?\s*\(([\s\S]*?)\)\s*(?:ON\s+COMMIT\s+DROP)?\s*$",
            RegexOptions.IgnoreCase);
        if (tmpCreate.Success)
        {
            var rawName = tmpCreate.Groups[1].Value;
            ctx.TempTables.Add(rawName);
            var cols = TranslateTempCols(tmpCreate.Groups[2].Value, ctx);

            if (ctx.Target == DatabaseEngineType.MsSql)
            {
                var msTmp = $"#{MsSqlTypeMapper.ToPascalCase(rawName)}";
                ctx.TempTables.Add(MsSqlTypeMapper.ToPascalCase(rawName));
                return $"CREATE TABLE {msTmp} ({cols});";
            }
            return $"CREATE TEMPORARY TABLE {ctx.FormatIdentifier(rawName)} ({cols});";
        }

        var tmpDrop = Regex.Match(rawSql, @"^\s*DROP\s+TABLE\s+IF\s+EXISTS\s+""?(\w+)""?\s*$", RegexOptions.IgnoreCase);
        if (tmpDrop.Success && ctx.TempTables.Contains(tmpDrop.Groups[1].Value))
        {
            var rawName = tmpDrop.Groups[1].Value;
            return ctx.Target == DatabaseEngineType.MsSql
                ? $"DROP TABLE IF EXISTS #{MsSqlTypeMapper.ToPascalCase(rawName)};"
                : $"DROP TEMPORARY TABLE IF EXISTS {ctx.FormatIdentifier(rawName)};";
        }

        bool usesLocalVarsOrTemp = ctx.KnownVars.Keys.Any(v => Regex.IsMatch(rawSql, $@"\b{Regex.Escape(v)}\b", RegexOptions.IgnoreCase)) ||
                                   ctx.TempTables.Any(t => Regex.IsMatch(rawSql, $@"\b{Regex.Escape(t)}\b", RegexOptions.IgnoreCase));

        if (!usesLocalVarsOrTemp &&
            SqlAstQueryRewriter.TryRewriteSelectQuery(rawSql, DatabaseEngineType.PostgreSql, ctx.Target, ctx.Options, out var astSelect))
        {
            return astSelect + ";";
        }

        return ctx.TranslateExpression(rawSql) + ";";
    }



    private static string RenderPerform(JsonElement node, AstCtx ctx)
    {
        var raw = ExtractExprQuery(node, "expr");
        raw = Regex.Replace(raw, @"^\s*SELECT\s+", "", RegexOptions.IgnoreCase).Trim();
        var translated = ctx.TranslateExpression(raw);
        return ctx.Target == DatabaseEngineType.MsSql ? $"EXEC {translated};" : $"CALL {translated};";
    }

    private static string RenderRaise(JsonElement node, AstCtx ctx)
    {
        var msg = node.TryGetProperty("message", out var mProp) ? mProp.GetString() ?? "Error" : "Error";
        var safeMsg = msg.Replace("'", "''");
        return ctx.Target == DatabaseEngineType.MsSql
            ? $"THROW 50000, N'{safeMsg}', 1;"
            : $"SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '{safeMsg}';";
    }

    private static string ExtractExprQuery(JsonElement parent, string propName)
    {
        if (parent.TryGetProperty(propName, out var exprOuter) &&
            exprOuter.TryGetProperty("PLpgSQL_expr", out var exprInner) &&
            exprInner.TryGetProperty("query", out var qProp))
        {
            return qProp.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static string TranslateTempCols(string colsRaw, AstCtx ctx)
    {
        var list = new List<string>();
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i != colsRaw.Length; i++)
        {
            if (colsRaw[i] == '(') depth++;
            else if (colsRaw[i] == ')') depth--;
            else if (colsRaw[i] == ',' && depth == 0)
            {
                parts.Add(colsRaw[start..i]);
                start = i + 1;
            }
        }
        parts.Add(colsRaw[start..]);

        foreach (var part in parts)
        {
            var m = Regex.Match(part.Trim(), @"^""?(\w+)""?\s+(.+)$");
            if (m.Success)
            {
                var col = ctx.FormatIdentifier(m.Groups[1].Value);
                var t = ctx.MapDataType(m.Groups[2].Value.Trim());
                list.Add($"{col} {t}");
            }
        }
        return string.Join(", ", list);
    }

    private static string Indent(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return string.Join("\n", text.Split('\n').Select(l => "    " + l.TrimEnd()));
    }
    private sealed class AstCtx
    {
        public DatabaseEngineType Target { get; }
        public MigrationOptions Options { get; }
        public Dictionary<string, string> KnownVars { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ParameterNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> TempTables { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> MySqlHandlers { get; } = new();

        private readonly MsSqlTypeMapper _msMapper = new();
        private readonly MySqlTypeMapper _myMapper = new();

        public AstCtx(DatabaseEngineType target, MigrationOptions options)
        {
            Target = target;
            Options = options;
        }

        public string NormalizeVar(string pgVar)
        {
            var clean = pgVar.StartsWith("p_", StringComparison.OrdinalIgnoreCase) ? pgVar[2..] : pgVar;
            if (Target == DatabaseEngineType.MsSql)
                return "@" + (Options.ConvertIdentifiersToSnakeCase ? MsSqlTypeMapper.ToPascalCase(clean) : clean);

            return "v_" + (Options.ConvertIdentifiersToSnakeCase ? PostgresTypeMapper.ToSnakeCase(clean) : clean);
        }

        public string FormatIdentifier(string raw)
        {
            var clean = raw.Trim('"', '\u0060', '[', ']');
            return Target == DatabaseEngineType.MsSql
                ? _msMapper.FormatIdentifier(clean, Options)
                : _myMapper.FormatIdentifier(clean, Options);
        }

        public string MapDataType(string pgType)
        {
            var clean = pgType.Trim().ToLowerInvariant();
            int idx = clean.IndexOf('(');
            var baseT = idx > 0 ? clean[..idx].Trim() : clean;
            var args = idx > 0 ? clean[idx..] : "";

            if (Target == DatabaseEngineType.MsSql)
            {
                return baseT switch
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
                    "timestamp without time zone" or "timestamp" or "timestamp with time zone" or "timestamptz" => "DATETIME2",
                    "date" => "DATE",
                    "uuid" => "UNIQUEIDENTIFIER",
                    "bytea" => "VARBINARY(MAX)",
                    _ => "NVARCHAR(MAX)"
                };
            }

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
                "uuid" => "CHAR(36)",
                "bytea" => "LONGBLOB",
                _ => "TEXT"
            };
        }

        public string TranslateExpression(string sql)
        {
            sql = Regex.Replace(sql, @"::[a-zA-Z0-9_]+(?:\s+varying)?(?:\s*\([^)]*\))?", "", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"(?:""?public""?|""?dbo""?)\.""?([a-zA-Z_][a-zA-Z0-9_]*)""?\s*\(", m =>
                Target == DatabaseEngineType.MsSql
                    ? $"[dbo].{FormatIdentifier(m.Groups[1].Value)}("
                    : $"{FormatIdentifier(m.Groups[1].Value)}(", RegexOptions.IgnoreCase);
            sql = Regex.Replace(sql, @"(?:""?public""?|""?dbo""?)\.", Target == DatabaseEngineType.MsSql ? "[dbo]." : "", RegexOptions.IgnoreCase);

            if (Target == DatabaseEngineType.MsSql)
            {
                sql = Regex.Replace(sql, @"\(?\s*CURRENT_TIMESTAMP\s+AT\s+TIME\s+ZONE\s+'UTC'\s*\)?", "SYSUTCDATETIME()", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\btimezone\s*\(\s*'UTC'\s*,\s*CURRENT_TIMESTAMP\s*\)", "SYSUTCDATETIME()", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bCURRENT_TIMESTAMP\b", "SYSDATETIME()", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bCURRENT_DATE\s*-\s*INTERVAL\s*'(\d+)\s+(year|month|day|hour|minute|second)s?'", "DATEADD($2, -$1, CAST(SYSDATETIME() AS DATE))", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bCURRENT_DATE\b", "CAST(SYSDATETIME() AS DATE)", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bCOALESCE\s*\(", "ISNULL(", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bLENGTH\s*\(", "LEN(", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"""?\bSQLERRM\b""?", "ERROR_MESSAGE()", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bSTRPOS\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "CHARINDEX($2, $1)", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bTRUE\b", "1", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bFALSE\b", "0", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bNEW\.", "inserted.", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bOLD\.", "deleted.", RegexOptions.IgnoreCase);

                // 1. PostgreSQL UPSERT: INSERT INTO tbl (cols) VALUES (vals) ON CONFLICT (keys) DO UPDATE SET ... [WHERE ...] [RETURNING ...] -> MERGE
                sql = Regex.Replace(sql,
                    @"\bINSERT\s+INTO\s+((?:\[[^\]]+\]|[a-zA-Z0-9_]+)(?:\.(?:\[[^\]]+\]|[a-zA-Z0-9_]+))?)\s*\(([^)]+)\)\s*VALUES\s*\(([\s\S]+?)\)\s*ON\s+CONFLICT\s*\(([^)]+)\)\s*DO\s+UPDATE\s+SET\s+([\s\S]+?)(?:\s+WHERE\s+([\s\S]+?))?(?:\s+RETURNING\s+([\s\S]+?))?(?=;|$)",
                    m =>
                    {
                        var targetTbl = m.Groups[1].Value.Trim();
                        var cols = m.Groups[2].Value.Split(',').Select(c => c.Trim()).ToList();
                        var vals = m.Groups[3].Value.Trim();
                        var conflictKeys = m.Groups[4].Value.Split(',').Select(k => k.Trim()).ToList();
                        var setClause = m.Groups[5].Value.Trim();
                        var whereClause = m.Groups[6].Success ? m.Groups[6].Value.Trim() : null;
                        var returningClause = m.Groups[7].Success ? m.Groups[7].Value.Trim() : null;

                        var onCond = string.Join(" AND ", conflictKeys.Select(k => $"target.{k} = source.{k}"));

                        // Заменяем EXCLUDED.col -> source.col и ссылки на целевую таблицу -> target.col
                        var rawTblShort = targetTbl.Contains('.') ? targetTbl[(targetTbl.LastIndexOf('.') + 1)..].Trim('[', ']') : targetTbl.Trim('[', ']');
                        var snakeTblShort = PostgresTypeMapper.ToSnakeCase(rawTblShort);

                        string RewriteRefs(string expr)
                        {
                            var r = Regex.Replace(expr, @"\bEXCLUDED\.", "source.", RegexOptions.IgnoreCase);
                            r = Regex.Replace(r, $@"(?:\[dbo\]\.)?(?:\[{Regex.Escape(rawTblShort)}\]|{Regex.Escape(rawTblShort)}|{Regex.Escape(snakeTblShort)})\.", "target.", RegexOptions.IgnoreCase);
                            return r;
                        }

                        var rewrittenSet = RewriteRefs(setClause);
                        var matchedHeader = !string.IsNullOrEmpty(whereClause)
                            ? $"WHEN MATCHED AND ({RewriteRefs(whereClause)}) THEN"
                            : "WHEN MATCHED THEN";

                        var msb = new StringBuilder();
                        msb.AppendLine($"MERGE INTO {targetTbl} AS target");
                        msb.AppendLine($"USING (VALUES ({vals})) AS source ({string.Join(", ", cols)})");
                        msb.AppendLine($"ON {onCond}");
                        msb.AppendLine(matchedHeader);
                        msb.AppendLine($"    UPDATE SET {rewrittenSet}");
                        msb.AppendLine("WHEN NOT MATCHED THEN");
                        msb.Append($"    INSERT ({string.Join(", ", cols)}) VALUES ({string.Join(", ", cols.Select(c => $"source.{c}"))})");

                        if (!string.IsNullOrEmpty(returningClause))
                        {
                            var outExpr = returningClause;
                            outExpr = Regex.Replace(outExpr, @"\(\s*xmax\s*=\s*0\s*\)", "CASE WHEN $action = 'INSERT' THEN 1 ELSE 0 END", RegexOptions.IgnoreCase);
                            foreach (var c in cols)
                            {
                                outExpr = Regex.Replace(outExpr, $@"(?<!inserted\.)\b{Regex.Escape(c)}\b", $"inserted.{c}", RegexOptions.IgnoreCase);
                            }
                            msb.AppendLine();
                            msb.Append($"OUTPUT {outExpr}");
                        }

                        return msb.ToString();
                    },
                    RegexOptions.IgnoreCase);

                // 2. PostgreSQL WITH cte AS (DELETE FROM src WHERE cond RETURNING c1, c2) INSERT INTO dst ... -> DELETE FROM src OUTPUT deleted... INTO dst
                sql = Regex.Replace(sql,
                    @"\bWITH\s+[a-zA-Z_]\w*\s+AS\s*\(\s*DELETE\s+FROM\s+((?:\[[^\]]+\]|[a-zA-Z0-9_]+)(?:\.(?:\[[^\]]+\]|[a-zA-Z0-9_]+))?)\s+WHERE\s+([\s\S]+?)\s+RETURNING\s+([\s\S]+?)\)\s*INSERT\s+INTO\s+((?:\[[^\]]+\]|[a-zA-Z0-9_]+)(?:\.(?:\[[^\]]+\]|[a-zA-Z0-9_]+))?)\s*\(([^)]+)\)\s*SELECT\s+([\s\S]+?)\s+FROM\s+[a-zA-Z_]\w*\s*(?=;|$)",
                    m =>
                    {
                        var srcTbl = m.Groups[1].Value.Trim();
                        var whereCond = m.Groups[2].Value.Trim();
                        var dstTbl = m.Groups[4].Value.Trim();
                        var dstCols = m.Groups[5].Value.Trim();
                        var selectItems = m.Groups[6].Value.Trim();

                        var retCols = m.Groups[3].Value.Split(',').Select(c => c.Trim()).Where(c => !string.IsNullOrEmpty(c)).ToList();
                        var outputCols = selectItems;
                        foreach (var rc in retCols)
                        {
                            outputCols = Regex.Replace(outputCols, $@"\b{Regex.Escape(rc)}\b", $"deleted.{rc}", RegexOptions.IgnoreCase);
                        }

                        return $"DELETE FROM {srcTbl}\n    OUTPUT {outputCols}\n    INTO {dstTbl} ({dstCols})\n    WHERE {whereCond}";
                    },
                    RegexOptions.IgnoreCase);

                // 3. PostgreSQL DELETE FROM tbl [AS] alias USING other [AS] other_alias WHERE cond -> DELETE alias FROM tbl AS alias INNER JOIN other AS other_alias ON cond
                sql = Regex.Replace(sql,
                    @"\bDELETE\s+FROM\s+((?:\[[^\]]+\]|[a-zA-Z0-9_]+)(?:\.(?:\[[^\]]+\]|[a-zA-Z0-9_]+))?)\s+(?:AS\s+)?(\[[^\]]+\]|[a-zA-Z0-9_]+)\s+USING\s+((?:\[[^\]]+\]|[a-zA-Z0-9_]+)(?:\.(?:\[[^\]]+\]|[a-zA-Z0-9_]+))?)\s+(?:AS\s+)?(\[[^\]]+\]|[a-zA-Z0-9_]+)\s+WHERE\s+([\s\S]+?)(?=;|$)",
                    "DELETE $2 FROM $1 AS $2 INNER JOIN $3 AS $4 ON $5",
                    RegexOptions.IgnoreCase);
            }
            else
            {
                sql = Regex.Replace(sql, @"\(?\s*CURRENT_TIMESTAMP\s+AT\s+TIME\s+ZONE\s+'UTC'\s*\)?", "UTC_TIMESTAMP()", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\btimezone\s*\(\s*'UTC'\s*,\s*CURRENT_TIMESTAMP\s*\)", "UTC_TIMESTAMP()", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bCURRENT_TIMESTAMP\b", "NOW()", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bCOALESCE\s*\(", "IFNULL(", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bLENGTH\s*\(", "CHAR_LENGTH(", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"""?\bSQLERRM\b""?", "v_err_msg", RegexOptions.IgnoreCase);
                sql = Regex.Replace(sql, @"\bSTRPOS\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)", "LOCATE($2, $1)", RegexOptions.IgnoreCase);
            }

            sql = Regex.Replace(sql, @"""([^""]+)""", m => FormatIdentifier(m.Groups[1].Value));

            sql = Regex.Replace(sql, @"('[^']*')|(\[[^\]]+\]|\u0060[^\u0060]+\u0060)|\b([a-zA-Z_][a-zA-Z0-9_]*)\b(\s*\()?", m =>
            {
                if (m.Groups[1].Success) return m.Groups[1].Value;
                if (m.Groups[2].Success) return m.Groups[2].Value;

                var word = m.Groups[3].Value;
                bool isCall = m.Groups[4].Success;

                if (!isCall && KnownVars.TryGetValue(word, out var mappedVar))
                    return mappedVar;

                if (!isCall && TempTables.Contains(word))
                    return Target == DatabaseEngineType.MsSql
                        ? $"#{MsSqlTypeMapper.ToPascalCase(word)}"
                        : FormatIdentifier(word);

                return word + (isCall ? "(" : "");
            });

            return sql;
        }
    }
}
