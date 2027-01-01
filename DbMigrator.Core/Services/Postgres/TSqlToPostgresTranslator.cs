using System.Text;
using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace DbMigrator.Core.Services.Postgres;

public record ConvertedProgrammableObject(
    string OriginalName,
    string ObjectType,
    string PostgresSql,
    bool IsSupportedForAutoDeploy,
    string? WarningMessage = null);

public class TSqlToPostgresTranslator : IProgrammabilityTranslator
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
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(obj.Definition);
        var fragment = parser.Parse(reader, out var errors);

        if (errors != null && errors.Count > 0)
        {
            var errText = string.Join("; ", errors.Select(e => $"Line {e.Line}: {e.Message}"));
            return new ConvertedProgrammableObject(
                $"{obj.SchemaName}.{obj.Name}",
                obj.ObjectType,
                $"/* Ошибка парсинга T-SQL: {errText}\n{obj.Definition}\n*/",
                false,
                $"Синтаксическая ошибка T-SQL: {errText}");
        }

        var script = fragment as TSqlScript;
        var batch = script?.Batches.FirstOrDefault(b => b.Statements.Count > 0);
        var mainStmt = batch?.Statements.FirstOrDefault(s => s is not SetOnOffStatement);

        return mainStmt switch
        {
            ViewStatementBody viewStmt => ConvertViewAst(obj, viewStmt, options),
            TriggerStatementBody trgStmt => ConvertTriggerAst(obj, trgStmt, options),
            ProcedureStatementBody procStmt => ConvertProcedureAst(obj, procStmt, options),
            FunctionStatementBody funcStmt => ConvertFunctionAst(obj, funcStmt, options),
            _ => new ConvertedProgrammableObject(
                $"{obj.SchemaName}.{obj.Name}",
                obj.ObjectType,
                $"/*\n{obj.Definition}\n*/",
                false,
                "Неподдерживаемый тип корневого оператора T-SQL.")
        };
    }

    private ConvertedProgrammableObject ConvertViewAst(ProgrammableObject obj, ViewStatementBody viewStmt, MigrationOptions options)
    {
        var rewriter = new TSqlAstRewriter(obj.Definition, options, _typeMapper);

        var analyzer = new UnsupportedConstructsVisitor();
        viewStmt.Accept(analyzer);

        var pgSchema = _typeMapper.FormatSchema(viewStmt.SchemaObjectName.SchemaIdentifier?.Value ?? obj.SchemaName, options);
        var pgViewName = _typeMapper.FormatIdentifier(viewStmt.SchemaObjectName.BaseIdentifier.Value, options);

        var selectBody = rewriter.RenderNode(viewStmt.SelectStatement);
        selectBody = System.Text.RegularExpressions.Regex.Replace(selectBody, @"\s*\bWITH\s*\(\s*\)", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        var sql = $"CREATE OR REPLACE VIEW {pgSchema}.{pgViewName} AS\n{selectBody.TrimEnd(';')};";

        return new ConvertedProgrammableObject(
            $"{obj.SchemaName}.{obj.Name}",
            "VIEW",
            sql,
            !analyzer.HasUnsupportedViewFeatures,
            analyzer.HasUnsupportedViewFeatures ? analyzer.Reason : null);
    }

    private ConvertedProgrammableObject ConvertTriggerAst(ProgrammableObject obj, TriggerStatementBody trgStmt, MigrationOptions options)
    {
        var rawTableName = trgStmt.TriggerObject.Name.BaseIdentifier.Value;
        var rawTableSchema = trgStmt.TriggerObject.Name.SchemaIdentifier?.Value ?? obj.SchemaName;
        var rawTrgName = trgStmt.Name.BaseIdentifier.Value;

        var pgSchema = _typeMapper.FormatSchema(rawTableSchema, options);
        var pgTable = _typeMapper.FormatIdentifier(rawTableName, options);
        var pgTrgName = _typeMapper.FormatIdentifier(rawTrgName, options);
        var pgFuncName = _typeMapper.FormatIdentifier($"{rawTrgName}_fn", options);

        string pgTiming = trgStmt.TriggerType == TriggerType.InsteadOf ? "INSTEAD OF" : "AFTER";
        var events = trgStmt.TriggerActions.Select(a => a.TriggerActionType switch
        {
            TriggerActionType.Insert => "INSERT",
            TriggerActionType.Update => "UPDATE",
            TriggerActionType.Delete => "DELETE",
            _ => ""
        }).Where(e => !string.IsNullOrEmpty(e)).ToList();
        string pgEvents = string.Join(" OR ", events);

        var rewriter = new TSqlAstRewriter(obj.Definition, options, _typeMapper)
        {
            IsTriggerContext = true,
            TriggerTargetTableRaw = rawTableName
        };

        var bodySql = rewriter.RenderStatementList(trgStmt.StatementList);
        if (rewriter.UpgradeTriggerToBefore)
        {
            pgTiming = "BEFORE";
        }

        // 1. Переводим IF UPDATE(ColName) -> IF (TG_OP = 'INSERT' OR OLD."col" IS DISTINCT FROM NEW."col")
        bodySql = System.Text.RegularExpressions.Regex.Replace(bodySql,
            @"\bIF\s+UPDATE\s*\(\s*""?(\w+)""?\s*\)\s*THEN",
            m =>
            {
                var col = _typeMapper.FormatIdentifier(m.Groups[1].Value, options);
                return $"IF (TG_OP = 'INSERT' OR OLD.{col} IS DISTINCT FROM NEW.{col}) THEN";
            },
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // 2. Авто-адаптация аудитных триггеров: SELECT ... FROM inserted i LEFT JOIN deleted d ON ...
        bool hasAuditJoin = System.Text.RegularExpressions.Regex.IsMatch(bodySql,
            @"\bFROM\s+(?:inserted|deleted)\b[\s\S]*?\bJOIN\s+(?:inserted|deleted)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (hasAuditJoin)
        {
            var insAliasMatch = System.Text.RegularExpressions.Regex.Match(bodySql, @"\bFROM\s+inserted(?:\s+(?:AS\s+)?""?(\w+)""?)?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var delAliasMatch = System.Text.RegularExpressions.Regex.Match(bodySql, @"\bJOIN\s+deleted(?:\s+(?:AS\s+)?""?(\w+)""?)?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            var insAlias = insAliasMatch.Success && !string.IsNullOrEmpty(insAliasMatch.Groups[1].Value)
                ? insAliasMatch.Groups[1].Value : "inserted";
            var delAlias = delAliasMatch.Success && !string.IsNullOrEmpty(delAliasMatch.Groups[1].Value)
                ? delAliasMatch.Groups[1].Value : "deleted";

            bodySql = System.Text.RegularExpressions.Regex.Replace(bodySql,
                @"\bFROM\s+inserted(?:\s+(?:AS\s+)?""?\w+""?)?\s+(?:LEFT\s+(?:OUTER\s+)?|INNER\s+)?JOIN\s+deleted(?:\s+(?:AS\s+)?""?\w+""?)?\s+ON\s+[\s\S]+?(?=\s*(?:\bCROSS\b|\bLEFT\b|\bINNER\b|\bWHERE\b|;|$))",
                "FROM ",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            bodySql = System.Text.RegularExpressions.Regex.Replace(bodySql,
                @"\bFROM\s+CROSS\s+JOIN\s+LATERAL\b",
                "FROM LATERAL",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            bodySql = System.Text.RegularExpressions.Regex.Replace(bodySql,
                @"\bFROM\s*(?=\bWHERE\b|;|$)",
                "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            bodySql = System.Text.RegularExpressions.Regex.Replace(bodySql, $@"\b{System.Text.RegularExpressions.Regex.Escape(insAlias)}\.", "NEW.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            bodySql = System.Text.RegularExpressions.Regex.Replace(bodySql, $@"\b{System.Text.RegularExpressions.Regex.Escape(delAlias)}\.", "OLD.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            bodySql = System.Text.RegularExpressions.Regex.Replace(bodySql, @"\binserted\.", "NEW.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            bodySql = System.Text.RegularExpressions.Regex.Replace(bodySql, @"\bdeleted\.", "OLD.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        // 2б. Одиночный INSERT INTO ... SELECT cols FROM inserted (без JOIN)
        bodySql = System.Text.RegularExpressions.Regex.Replace(bodySql,
            @"(INSERT\s+INTO\s+""[^""]+""\.""[^""]+""\s*\([^)]+\)\s*SELECT\s+)([\s\S]+?)\s+\bFROM\s+inserted(?:\s+(?:AS\s+)?""?(\w+)""?)?\s*(?=\bWHERE\b|;|$)",
            m =>
            {
                var prefix = m.Groups[1].Value;
                var selectCols = m.Groups[2].Value;
                var alias = m.Groups[3].Success ? m.Groups[3].Value : null;

                if (!string.IsNullOrEmpty(alias))
                    selectCols = System.Text.RegularExpressions.Regex.Replace(selectCols, $@"\b{System.Text.RegularExpressions.Regex.Escape(alias)}\.", "NEW.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                else
                    selectCols = System.Text.RegularExpressions.Regex.Replace(selectCols, @"(?<!\.)(""[^""]+"")", "NEW.$1");

                return $"{prefix}{selectCols}";
            },
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // 3. Авто-адаптация Soft-Delete триггера: INSTEAD OF DELETE + UPDATE t SET ... FROM tbl t INNER JOIN deleted d ON t.pk = d.pk [WHERE ...]
        var softDeleteMatch = System.Text.RegularExpressions.Regex.Match(bodySql,
            @"UPDATE\s+(?:""?\w+""?)\s+SET\s+([\s\S]+?)\s+FROM\s+(""[^""]+""\.""[^""]+"")\s+(?:AS\s+)?""?(\w+)""?\s+(?:INNER\s+)?JOIN\s+deleted\s+(?:AS\s+)?""?(\w+)""?\s+ON\s+""?\3""?\.(""[^""]+"")\s*=\s*""?\4""?\.(""[^""]+"")(?:\s+WHERE\s+([\s\S]+?))?\s*;",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        string returnStatement = "RETURN COALESCE(NEW, OLD);";
        if (softDeleteMatch.Success)
        {
            var rawSet = softDeleteMatch.Groups[1].Value;
            var targetTbl = softDeleteMatch.Groups[2].Value;
            var tblAlias = softDeleteMatch.Groups[3].Value;
            var delAlias = softDeleteMatch.Groups[4].Value;
            var tblPkCol = softDeleteMatch.Groups[5].Value;
            var delPkCol = softDeleteMatch.Groups[6].Value;
            var extraWhere = softDeleteMatch.Groups[7].Success ? softDeleteMatch.Groups[7].Value.Trim() : null;

            var cleanSet = System.Text.RegularExpressions.Regex.Replace(rawSet, $@"\b{System.Text.RegularExpressions.Regex.Escape(tblAlias)}\.", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            cleanSet = System.Text.RegularExpressions.Regex.Replace(cleanSet, $@"\b{System.Text.RegularExpressions.Regex.Escape(delAlias)}\.", "OLD.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            var whereClause = $"{tblPkCol} = OLD.{delPkCol}";
            if (!string.IsNullOrEmpty(extraWhere))
            {
                var cleanExtra = System.Text.RegularExpressions.Regex.Replace(extraWhere, $@"\b{System.Text.RegularExpressions.Regex.Escape(tblAlias)}\.", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                cleanExtra = System.Text.RegularExpressions.Regex.Replace(cleanExtra, $@"\b{System.Text.RegularExpressions.Regex.Escape(delAlias)}\.", "OLD.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                whereClause += $" AND ({cleanExtra})";
            }

            var rewrittenUpdate = $"UPDATE {targetTbl}\nSET\n{Indent(cleanSet.Trim())}\nWHERE {whereClause};";
            bodySql = bodySql.Replace(softDeleteMatch.Value, rewrittenUpdate);

            if (pgTiming == "INSTEAD OF" && events.Contains("DELETE"))
            {
                pgTiming = "BEFORE";
                returnStatement = "RETURN NULL;";
            }
        }
        // 4. Авто-адаптация валидации через JOIN inserted
        bodySql = System.Text.RegularExpressions.Regex.Replace(bodySql,
            @"\bIF\s+(?:EXISTS\s*)?\(\s*SELECT\s+1\s+FROM\s+(""[^""]+""\.""[^""]+"")\s+(?:AS\s+)?""?(\w+)""?\s+(?:INNER\s+)?JOIN\s+inserted\s+(?:AS\s+)?""?(\w+)""?\s+ON\s+([^\r\n]+?)\s+WHERE\s+([\s\S]+?)\)\s*THEN",
            m =>
            {
                var checkTbl = m.Groups[1].Value;
                var checkAlias = m.Groups[2].Value;
                var insAlias = m.Groups[3].Value;
                var onCond = System.Text.RegularExpressions.Regex.Replace(m.Groups[4].Value, $@"\b{System.Text.RegularExpressions.Regex.Escape(insAlias)}\.", "NEW.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var whereCond = System.Text.RegularExpressions.Regex.Replace(m.Groups[5].Value, $@"\b{System.Text.RegularExpressions.Regex.Escape(insAlias)}\.", "NEW.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                return $"IF TG_OP IN ('INSERT', 'UPDATE') AND EXISTS (\n        SELECT 1\n        FROM {checkTbl} AS {checkAlias}\n        WHERE {onCond.Trim()} AND ({whereCond.Trim()})\n    ) THEN";
            },
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // 5. Авто-адаптация пересчёта агрегатов: UPDATE o SET ... FROM orders AS o WHERE o.fk IN (SELECT fk FROM inserted UNION SELECT fk FROM deleted)
        bodySql = System.Text.RegularExpressions.Regex.Replace(bodySql,
            @"UPDATE\s+""?(\w+)""?\s+SET\s+([\s\S]+?)\s+FROM\s+(""[^""]+""\.""[^""]+"")\s+(?:AS\s+)?""?\1""?\s+WHERE\s+""?\1""?\.(""[^""]+"")\s+IN\s*\(\s*SELECT\s+(""[^""]+"")\s+FROM\s+inserted\s+UNION(?:\s+ALL)?\s+SELECT\s+\5\s+FROM\s+deleted\s*\)\s*;",
            m =>
            {
                var alias = m.Groups[1].Value;
                var setClause = m.Groups[2].Value.Trim();
                var parentTbl = m.Groups[3].Value;
                var parentKey = m.Groups[4].Value;
                var childKey = m.Groups[5].Value;
                return $"UPDATE {parentTbl} AS {alias}\n    SET {setClause}\n    WHERE {alias}.{parentKey} = COALESCE(NEW.{childKey}, OLD.{childKey});";
            },
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        bool remainingInsertedDeleted = System.Text.RegularExpressions.Regex.IsMatch(bodySql, @"\b(?:FROM|JOIN)\s+(?:inserted|deleted)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        var analyzer = new UnsupportedConstructsVisitor
        {
            IgnoreSelfJoinInserted = rewriter.UpgradeTriggerToBefore || !remainingInsertedDeleted
        };
        trgStmt.StatementList.Accept(analyzer);

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE OR REPLACE FUNCTION {pgSchema}.{pgFuncName}()");
        sb.AppendLine("RETURNS TRIGGER AS $$");
        if (rewriter.DeclaredVariables.Count > 0)
        {
            sb.AppendLine("DECLARE");
            foreach (var v in rewriter.DeclaredVariables) sb.AppendLine($"    {v}");
        }
        sb.AppendLine("BEGIN");
        sb.AppendLine(Indent(bodySql));
        sb.AppendLine($"    {returnStatement}");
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
            !analyzer.HasUnsupportedTriggerFeatures,
            analyzer.HasUnsupportedTriggerFeatures ? analyzer.Reason : null);
    }


    private ConvertedProgrammableObject ConvertProcedureAst(ProgrammableObject obj, ProcedureStatementBody procStmt, MigrationOptions options)
    {
        var rawProcName = procStmt.ProcedureReference.Name.BaseIdentifier.Value;
        var rawSchema = procStmt.ProcedureReference.Name.SchemaIdentifier?.Value ?? obj.SchemaName;

        var pgSchema = _typeMapper.FormatSchema(rawSchema, options);
        var pgProcName = _typeMapper.FormatIdentifier(rawProcName, options);

        var rewriter = new TSqlAstRewriter(obj.Definition, options, _typeMapper);

        var pgParams = new List<string>();
        bool hasOutParams = false;
        foreach (var param in procStmt.Parameters)
        {
            var pName = rewriter.NormalizeVariableName(param.VariableName.Value);
            var pType = rewriter.MapDataTypeReference(param.DataType);
            if (param.Modifier == ParameterModifier.Output)
                hasOutParams = true;
            var dir = param.Modifier == ParameterModifier.Output ? "INOUT " : "";
            var defVal = param.Value != null ? $" DEFAULT {rewriter.RenderNode(param.Value)}" : "";
            pgParams.Add($"{dir}{pName} {pType}{defVal}");
        }

        var analyzer = new UnsupportedConstructsVisitor();
        procStmt.StatementList?.Accept(analyzer);

        var effectiveResultCols = obj.ResultColumns.Count > 0
            ? obj.ResultColumns
            : InferResultColumnsFromAst(procStmt);

        bool createAsFunction = analyzer.HasResultSetSelect && effectiveResultCols.Count > 0;
        if (createAsFunction)
        {
            rewriter.WrapSelectsInReturnQuery = true;
            rewriter.ResultColumns = effectiveResultCols;
        }

        var bodySql = procStmt.StatementList != null
            ? rewriter.RenderStatementList(procStmt.StatementList)
            : "";

        var sb = new StringBuilder();
        if (createAsFunction)
        {
            var returnCols = effectiveResultCols.Select(c =>
            {
                var cName = _typeMapper.FormatIdentifier(c.Name, options);
                var mappedType = _typeMapper.MapColumn(c).PostgresType;
                if (mappedType.StartsWith("varchar") || mappedType.StartsWith("char"))
                    mappedType = "text";
                return $"{cName} {mappedType}";
            });

            sb.AppendLine($"CREATE OR REPLACE FUNCTION {pgSchema}.{pgProcName}({string.Join(", ", pgParams)})");
            sb.AppendLine($"RETURNS TABLE({string.Join(", ", returnCols)})");
        }
        else
        {
            sb.AppendLine($"CREATE OR REPLACE PROCEDURE {pgSchema}.{pgProcName}({string.Join(", ", pgParams)})");
        }

        sb.AppendLine("LANGUAGE plpgsql");
        sb.AppendLine("AS $$");
        if (createAsFunction)
        {
            sb.AppendLine("#variable_conflict use_column");
        }
        if (rewriter.DeclaredVariables.Count > 0)
        {
            sb.AppendLine("DECLARE");
            foreach (var v in rewriter.DeclaredVariables) sb.AppendLine($"    {v}");
        }
        sb.AppendLine("BEGIN");
        sb.AppendLine(Indent(bodySql));
        sb.AppendLine("END;");
        sb.AppendLine("$$;");

        string? warning = null;
        if (createAsFunction && hasOutParams)
            warning = "Процедура одновременно использует OUT/INOUT параметры и возвращает выборку (ResultSet). PostgreSQL запрещает OUT/INOUT параметры в функциях RETURNS TABLE — перепишите на PROCEDURE с REFCURSOR или уберите OUT-параметры.";
        else if (analyzer.HasResultSetSelect && effectiveResultCols.Count == 0)
            warning = "Процедура возвращает динамический SELECT (не удалось вывести колонки для RETURNS TABLE).";
        else if (analyzer.HasUnsupportedProcFeatures)
            warning = analyzer.Reason;

        return new ConvertedProgrammableObject(
            $"{obj.SchemaName}.{obj.Name}",
            createAsFunction ? "FUNCTION (из PROC)" : "PROCEDURE",
            sb.ToString(),
            warning == null,
            warning);
    }

    public string TranslateStandaloneExpression(string tsqlExpr, MigrationOptions options)
    {
        var wrapped = $"SELECT {tsqlExpr};";
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(wrapped);
        var fragment = parser.Parse(reader, out var errors);

        if (errors != null && errors.Count > 0)
            return tsqlExpr.Trim('(', ')');

        var rewriter = new TSqlAstRewriter(wrapped, options, _typeMapper);
        var rendered = rewriter.RenderNode(fragment).Trim();
        if (rendered.StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase))
            rendered = rendered[7..].TrimEnd(';').Trim();

        return rendered;
    }

    private ConvertedProgrammableObject ConvertFunctionAst(ProgrammableObject obj, FunctionStatementBody funcStmt, MigrationOptions options)
    {
        var rawFuncName = funcStmt.Name.BaseIdentifier.Value;
        var rawSchema = funcStmt.Name.SchemaIdentifier?.Value ?? obj.SchemaName;

        var pgSchema = _typeMapper.FormatSchema(rawSchema, options);
        var pgFuncName = _typeMapper.FormatIdentifier(rawFuncName, options);

        var rewriter = new TSqlAstRewriter(obj.Definition, options, _typeMapper);

        var pgParams = new List<string>();
        foreach (var param in funcStmt.Parameters)
        {
            var pName = rewriter.NormalizeVariableName(param.VariableName.Value);
            var pType = rewriter.MapDataTypeReference(param.DataType);
            var defVal = param.Value != null ? $" DEFAULT {rewriter.RenderNode(param.Value)}" : "";
            pgParams.Add($"{pName} {pType}{defVal}");
        }

        // Вариант 1: Скалярная функция (RETURNS INT / NVARCHAR / DECIMAL...)
        if (funcStmt.ReturnType is ScalarFunctionReturnType scalarReturn)
        {
            var pgReturnType = rewriter.MapDataTypeReference(scalarReturn.DataType);
            if (pgReturnType.StartsWith("varchar") || pgReturnType.StartsWith("char"))
                pgReturnType = "text";

            var analyzer = new UnsupportedConstructsVisitor();
            funcStmt.StatementList?.Accept(analyzer);

            var bodySql = funcStmt.StatementList != null
                ? rewriter.RenderStatementList(funcStmt.StatementList)
                : "";

            var sb = new StringBuilder();
            sb.AppendLine($"CREATE OR REPLACE FUNCTION {pgSchema}.{pgFuncName}({string.Join(", ", pgParams)})");
            sb.AppendLine($"RETURNS {pgReturnType}");
            sb.AppendLine("LANGUAGE plpgsql");
            sb.AppendLine("AS $$");
            if (rewriter.DeclaredVariables.Count > 0)
            {
                sb.AppendLine("DECLARE");
                foreach (var v in rewriter.DeclaredVariables) sb.AppendLine($"    {v}");
            }
            sb.AppendLine("BEGIN");
            sb.AppendLine(Indent(bodySql));
            sb.AppendLine("END;");
            sb.AppendLine("$$;");

            return new ConvertedProgrammableObject(
                $"{obj.SchemaName}.{obj.Name}",
                "FUNCTION",
                sb.ToString(),
                !analyzer.HasUnsupportedProcFeatures,
                analyzer.HasUnsupportedProcFeatures ? analyzer.Reason : null);
        }

        // Вариант 2: Inline табличная функция (RETURNS TABLE AS RETURN (SELECT ...))
        if (funcStmt.ReturnType is SelectFunctionReturnType selectReturn)
        {
            var analyzer = new UnsupportedConstructsVisitor();
            selectReturn.SelectStatement.Accept(analyzer);

            // Разворачиваем скобки вокруг SELECT: RETURN (SELECT ...) -> QuerySpecification
            var queryExpr = selectReturn.SelectStatement.QueryExpression;
            while (queryExpr is QueryParenthesisExpression paren)
            {
                queryExpr = paren.QueryExpression;
            }

            var querySpec = queryExpr as QuerySpecification;
            var cols = new List<ColumnMetadata>();
            if (querySpec != null)
            {
                int pos = 1;
                foreach (var elem in querySpec.SelectElements)
                {
                    if (elem is SelectScalarExpression scalar)
                    {
                        var alias = scalar.ColumnName?.Value
                            ?? (scalar.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers.Last().Value
                            ?? $"col_{pos}";

                        string pgTypeOverride = scalar.Expression switch
                        {
                            IntegerLiteral => "integer",
                            NumericLiteral => "numeric",
                            StringLiteral => "text",
                            CastCall castCall => rewriter.MapDataTypeReference(castCall.DataType),
                            VariableReference varRef => funcStmt.Parameters
                                .FirstOrDefault(p => p.VariableName.Value.Equals(varRef.Name, StringComparison.OrdinalIgnoreCase)) is { } matchedParam
                                    ? rewriter.MapDataTypeReference(matchedParam.DataType)
                                    : "text",
                            _ => "text"
                        };

                        if (pgTypeOverride.StartsWith("varchar") || pgTypeOverride.StartsWith("char"))
                            pgTypeOverride = "text";

                        cols.Add(new ColumnMetadata
                        {
                            Name = alias,
                            OrdinalPosition = pos++,
                            SqlDataType = pgTypeOverride // Используем уже готовый PG-тип
                        });
                    }
                }
            }

            if (cols.Count == 0)
            {
                return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "FUNCTION (TVF)",
                    $"/*\n{obj.Definition}\n*/", false, "Не удалось вывести колонки табличной функции (например, SELECT *).");
            }

            // Здесь SqlDataType уже содержит точный PG-тип (numeric(10,2), text и т.д.)
            var returnCols = cols.Select(c => $"{_typeMapper.FormatIdentifier(c.Name, options)} {c.SqlDataType}");
            var castCols = cols.Select(c => $"_res.{_typeMapper.FormatIdentifier(c.Name, options)}::{c.SqlDataType}");
            var innerSelect = rewriter.RenderNode(selectReturn.SelectStatement).TrimEnd(';');

            var sb = new StringBuilder();
            sb.AppendLine($"CREATE OR REPLACE FUNCTION {pgSchema}.{pgFuncName}({string.Join(", ", pgParams)})");
            sb.AppendLine($"RETURNS TABLE({string.Join(", ", returnCols)})");
            sb.AppendLine("LANGUAGE plpgsql");
            sb.AppendLine("AS $$");
            sb.AppendLine("#variable_conflict use_column");
            sb.AppendLine("BEGIN");
            sb.AppendLine("    RETURN QUERY");
            sb.AppendLine($"    SELECT {string.Join(", ", castCols)}");
            sb.AppendLine($"    FROM (\n        {innerSelect}\n    ) AS _res;");
            sb.AppendLine("END;");
            sb.AppendLine("$$;");

            return new ConvertedProgrammableObject(
                $"{obj.SchemaName}.{obj.Name}",
                "FUNCTION",
                sb.ToString(),
                !analyzer.HasUnsupportedViewFeatures,
                analyzer.HasUnsupportedViewFeatures ? analyzer.Reason : null);
        }

        return new ConvertedProgrammableObject(
            $"{obj.SchemaName}.{obj.Name}",
            "FUNCTION (Multi-TVF)",
            $"/*\n{obj.Definition}\n*/",
            false,
            "Multi-statement табличные функции требуют ручной адаптации.");
    }

    private static List<ColumnMetadata> InferResultColumnsFromAst(ProcedureStatementBody procStmt)
    {
        var finder = new FirstSelectColumnsFinder();
        procStmt.StatementList?.Accept(finder);
        return finder.Columns;
    }

    private class FirstSelectColumnsFinder : TSqlFragmentVisitor
    {
        public List<ColumnMetadata> Columns { get; private set; } = new();

        public override void ExplicitVisit(InsertStatement node)
        {
            // Пропускаем INSERT INTO ... SELECT ..., так как он заполняет таблицу, а не возвращает результат наружу
        }

        public override void Visit(QuerySpecification node)
        {
            var foundCols = new List<ColumnMetadata>();
            int pos = 1;

            foreach (var elem in node.SelectElements)
            {
                if (elem is SelectScalarExpression scalar)
                {
                    var alias = scalar.ColumnName?.Value
                        ?? (scalar.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers.Last().Value
                        ?? $"col_{pos}";

                    string sqlType = scalar.Expression switch
                    {
                        IntegerLiteral => "int",
                        NumericLiteral => "decimal",
                        StringLiteral => "nvarchar",
                        FunctionCall fn when fn.FunctionName.Value.Equals("ERROR_MESSAGE", StringComparison.OrdinalIgnoreCase) => "nvarchar",
                        _ => "text"
                    };

                    foundCols.Add(new ColumnMetadata
                    {
                        Name = alias,
                        OrdinalPosition = pos++,
                        SqlDataType = sqlType,
                        MaxLength = -1
                    });
                }
            }

            if (foundCols.Count > 0)
            {
                Columns = foundCols; // Перезаписываем, чтобы в итоге остался последний SELECT
            }
        }
    }

    private static string Indent(string text)
    {
        return string.Join("\n", text.Split('\n').Select(line => "    " + line.TrimEnd()));
    }
    private class TSqlAstRewriter
    {
        private readonly string _source;
        private readonly MigrationOptions _options;
        private readonly PostgresTypeMapper _mapper;

        public List<string> DeclaredVariables { get; } = new();
        public bool IsTriggerContext { get; set; }
        public string? TriggerTargetTableRaw { get; set; }
        public bool UpgradeTriggerToBefore { get; set; }
        public bool WrapSelectsInReturnQuery { get; set; }
        public List<ColumnMetadata> ResultColumns { get; set; } = new();

        public TSqlAstRewriter(string source, MigrationOptions options, PostgresTypeMapper mapper)
        {
            _source = source;
            _options = options;
            _mapper = mapper;
        }

        public string RenderStatementList(StatementList list)
        {
            var rendered = new List<string>();
            foreach (var stmt in list.Statements)
            {
                var text = RenderStatement(stmt).Trim();
                if (!string.IsNullOrEmpty(text))
                {
                    rendered.Add(text);
                }
            }
            return string.Join("\n", rendered);
        }

        private string RenderStatement(TSqlStatement stmt)
        {
            switch (stmt)
            {
                case SetOnOffStatement:
                    return string.Empty;

                case DeclareVariableStatement declStmt:
                    foreach (var d in declStmt.Declarations)
                    {
                        var vName = NormalizeVariableName(d.VariableName.Value);
                        var vType = MapDataTypeReference(d.DataType);
                        var defVal = d.Value != null ? $" := {RenderNode(d.Value)}" : "";
                        DeclaredVariables.Add($"{vName} {vType}{defVal};");
                    }
                    return string.Empty;

                case SetVariableStatement setVar:
                    var targetVar = NormalizeVariableName(setVar.Variable.Name);
                    var expr = RenderNode(setVar.Expression);
                    return $"{targetVar} := {expr};";

                case BeginEndBlockStatement block:
                    return RenderStatementList(block.StatementList);

                case IfStatement ifStmt:
                    return RenderIfStatement(ifStmt);

                case WhileStatement whileStmt:
                    var cond = RenderNode(whileStmt.Predicate);
                    var loopBody = RenderStatement(whileStmt.Statement);
                    return $"WHILE {cond} LOOP\n{Indent(loopBody)}\nEND LOOP;";

                case TryCatchStatement tryCatch:
                    var tryBody = RenderStatementList(tryCatch.TryStatements);
                    var catchBody = RenderStatementList(tryCatch.CatchStatements);
                    return $"BEGIN\n{Indent(tryBody)}\nEXCEPTION WHEN OTHERS THEN\n{Indent(catchBody)}\nEND;";

                case UpdateStatement updStmt when IsTriggerContext && TryRewriteTriggerSelfUpdate(updStmt, out var beforeAssignments):
                    UpgradeTriggerToBefore = true;
                    return beforeAssignments;

                case SelectStatement selStmt when WrapSelectsInReturnQuery && selStmt.Into == null:
                    var innerSelect = RenderNode(selStmt).TrimEnd(';');
                    var castCols = ResultColumns.Select(c =>
                    {
                        var mappedType = _mapper.MapColumn(c).PostgresType;
                        if (mappedType.StartsWith("varchar") || mappedType.StartsWith("char"))
                            mappedType = "text";

                        var colName = _options.ConvertIdentifiersToSnakeCase
                            ? PostgresTypeMapper.ToSnakeCase(c.Name)
                            : c.Name.ToLowerInvariant();

                        return $"_res.\"{colName}\"::{mappedType}";
                    });
                    return $"RETURN QUERY\nSELECT {string.Join(", ", castCols)}\nFROM (\n    {innerSelect}\n) AS _res;";

                case ReturnStatement retStmt:
                    return retStmt.Expression != null
                        ? $"RETURN {RenderNode(retStmt.Expression)};"
                        : "RETURN;";

                case CreateTableStatement createTbl when createTbl.SchemaObjectName.BaseIdentifier.Value.StartsWith('#'):
                    var tmpName = _mapper.FormatIdentifier(createTbl.SchemaObjectName.BaseIdentifier.Value.TrimStart('#'), _options);
                    var tmpCols = createTbl.Definition.ColumnDefinitions.Select(c =>
                    {
                        var cName = _mapper.FormatIdentifier(c.ColumnIdentifier.Value, _options);
                        var cType = c.DataType != null ? MapDataTypeReference(c.DataType) : "text";
                        return $"{cName} {cType}";
                    });
                    return $"CREATE TEMP TABLE {tmpName} ({string.Join(", ", tmpCols)}) ON COMMIT DROP;";

                case DropTableStatement dropTbl when dropTbl.Objects.Any(o => o.BaseIdentifier.Value.StartsWith('#')):
                    var droppedNames = dropTbl.Objects.Select(o => _mapper.FormatIdentifier(o.BaseIdentifier.Value.TrimStart('#'), _options));
                    return $"DROP TABLE IF EXISTS {string.Join(", ", droppedNames)};";

                case SelectStatement selStmt when selStmt.Into != null && selStmt.Into.BaseIdentifier.Value.StartsWith('#'):
                    var intoName = _mapper.FormatIdentifier(selStmt.Into.BaseIdentifier.Value.TrimStart('#'), _options);
                    var fullSelect = RenderNode(selStmt).TrimEnd(';');
                    // Вырезаем секцию INTO "temp_name" из SELECT и оборачиваем в CREATE TEMP TABLE ... AS SELECT
                    var cleanedSelect = System.Text.RegularExpressions.Regex.Replace(
                        fullSelect,
                        $@"\bINTO\s+{System.Text.RegularExpressions.Regex.Escape(intoName)}\b",
                        "",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    return $"CREATE TEMP TABLE {intoName} ON COMMIT DROP AS\n{cleanedSelect};";

                case ThrowStatement throwStmt:
                    var msg = throwStmt.Message != null ? RenderNode(throwStmt.Message) : "'Error'";
                    return $"RAISE EXCEPTION {msg};";

                default:
                    var sql = RenderNode(stmt).Trim();
                    return sql.EndsWith(';') ? sql : sql + ";";
            }
        }

        private string RenderIfStatement(IfStatement ifStmt)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"IF {RenderNode(ifStmt.Predicate)} THEN");
            sb.AppendLine(Indent(RenderStatement(ifStmt.ThenStatement)));

            var currentElse = ifStmt.ElseStatement;
            while (currentElse != null)
            {
                if (currentElse is IfStatement elseIf)
                {
                    sb.AppendLine($"ELSIF {RenderNode(elseIf.Predicate)} THEN");
                    sb.AppendLine(Indent(RenderStatement(elseIf.ThenStatement)));
                    currentElse = elseIf.ElseStatement;
                }
                else
                {
                    sb.AppendLine("ELSE");
                    sb.AppendLine(Indent(RenderStatement(currentElse)));
                    currentElse = null;
                }
            }

            sb.Append("END IF;");
            return sb.ToString();
        }

        private bool TryRewriteTriggerSelfUpdate(UpdateStatement updStmt, out string resultAssignments)
        {
            resultAssignments = string.Empty;
            var spec = updStmt.UpdateSpecification;
            if (spec.FromClause == null || string.IsNullOrEmpty(TriggerTargetTableRaw))
                return false;

            var joinVisitor = new InsertedJoinFinder();
            spec.FromClause.Accept(joinVisitor);
            if (!joinVisitor.HasInsertedJoin)
                return false;

            var lines = new List<string>();
            foreach (var setClause in spec.SetClauses)
            {
                if (setClause is AssignmentSetClause assign)
                {
                    var colRaw = assign.Column.MultiPartIdentifier.Identifiers.Last().Value;
                    var pgCol = _mapper.FormatIdentifier(colRaw, _options);
                    var valExpr = RenderNode(assign.NewValue, insertedAlias: joinVisitor.InsertedAlias);
                    lines.Add($"NEW.{pgCol} := {valExpr};");
                }
            }

            resultAssignments = string.Join("\n", lines);
            return lines.Count > 0;
        }

        public string RenderNode(TSqlFragment root, string? insertedAlias = null)
        {
            var collector = new InlineEditsVisitor(this, _options, _mapper, IsTriggerContext, insertedAlias);
            root.Accept(collector);

            var orderedEdits = collector.Edits
                .OrderByDescending(e => e.StartOffset)
                .ToList();

            var sb = new StringBuilder(_source.Substring(root.StartOffset, root.FragmentLength));
            int lastStart = int.MaxValue;

            foreach (var edit in orderedEdits)
            {
                int relStart = edit.StartOffset - root.StartOffset;
                if (relStart < 0 || relStart + edit.Length > sb.Length || relStart + edit.Length > lastStart)
                    continue;

                sb.Remove(relStart, edit.Length);
                sb.Insert(relStart, edit.Replacement);
                lastStart = relStart;
            }

            return sb.ToString();
        }

        public string NormalizeVariableName(string atVar)
        {
            var name = atVar.TrimStart('@');
            var formatted = _options.ConvertIdentifiersToSnakeCase
                ? PostgresTypeMapper.ToSnakeCase(name)
                : name;
            return $"p_{formatted}";
        }

        public string MapDataTypeReference(DataTypeReference dataType)
        {
            if (dataType is SqlDataTypeReference sqlType)
            {
                var baseName = sqlType.SqlDataTypeOption.ToString().ToLowerInvariant();
                int maxLen = 0;
                byte prec = 18, scale = 0;

                if (sqlType.Parameters.Count >= 1)
                {
                    var p0 = sqlType.Parameters.First();
                    if (p0.LiteralType == LiteralType.Max) maxLen = -1;
                    else if (int.TryParse(p0.Value, out int parsed)) maxLen = parsed;
                }
                if (sqlType.Parameters.Count >= 2 && byte.TryParse(sqlType.Parameters.ElementAt(1).Value, out byte parsedScale))
                {
                    prec = (byte)maxLen;
                    scale = parsedScale;
                }

                var col = new ColumnMetadata
                {
                    SqlDataType = baseName,
                    MaxLength = maxLen,
                    Precision = prec,
                    Scale = scale
                };
                return _mapper.MapColumn(col).PostgresType;
            }
            return dataType.Name.BaseIdentifier.Value.ToLowerInvariant();
        }
    }

    private record TextEdit(int StartOffset, int Length, string Replacement);

    private class InlineEditsVisitor : TSqlFragmentVisitor
    {
        private readonly TSqlAstRewriter _rewriter;
        private readonly MigrationOptions _options;
        private readonly PostgresTypeMapper _mapper;
        private readonly bool _isTrigger;
        private readonly string? _insertedAlias;

        public List<TextEdit> Edits { get; } = new();

        public InlineEditsVisitor(TSqlAstRewriter rewriter, MigrationOptions options, PostgresTypeMapper mapper, bool isTrigger, string? insertedAlias)
        {
            _rewriter = rewriter;
            _options = options;
            _mapper = mapper;
            _isTrigger = isTrigger;
            _insertedAlias = insertedAlias;
        }

        public override void ExplicitVisit(SchemaObjectName node)
        {
            // 1. Временные таблицы (#TempTable -> "temp_table")
            if (node.BaseIdentifier.Value.StartsWith('#'))
            {
                var cleanTemp = _mapper.FormatIdentifier(node.BaseIdentifier.Value.TrimStart('#'), _options);
                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, cleanTemp));
                return;
            }

            // 2. Обычные таблицы со схемой или в квадратных скобках ([dbo].[TableName] -> "public"."table_name")
            if (node.SchemaIdentifier != null || node.BaseIdentifier.QuoteType == QuoteType.SquareBracket)
            {
                var rawSchema = node.SchemaIdentifier?.Value;
                var pgTable = _mapper.FormatIdentifier(node.BaseIdentifier.Value, _options);

                string replacement = rawSchema != null
                    ? $"{_mapper.FormatSchema(rawSchema, _options)}.{pgTable}"
                    : pgTable;

                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, replacement));
                return;
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SelectScalarExpression node)
        {
            if (node.ColumnName != null)
            {
                var formattedAlias = _mapper.FormatIdentifier(node.ColumnName.Value, _options);
                Edits.Add(new TextEdit(node.ColumnName.StartOffset, node.ColumnName.FragmentLength, formattedAlias));
            }
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            var ids = node.MultiPartIdentifier?.Identifiers;
            if (ids != null && ids.Count == 2)
            {
                var firstId = ids.First();
                var secondId = ids.Last();
                var prefix = firstId.Value;
                var col = _mapper.FormatIdentifier(secondId.Value, _options);

                if (_isTrigger && (prefix.Equals("inserted", StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrEmpty(_insertedAlias) && prefix.Equals(_insertedAlias, StringComparison.OrdinalIgnoreCase)))
                {
                    Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"NEW.{col}"));
                    return;
                }
                if (_isTrigger && prefix.Equals("deleted", StringComparison.OrdinalIgnoreCase))
                {
                    Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"OLD.{col}"));
                    return;
                }

                // Для обычных алиасов таблиц (t.ProductName -> t."product_name")
                if (_options.ConvertIdentifiersToSnakeCase || secondId.QuoteType == QuoteType.SquareBracket)
                {
                    Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"{prefix}.{col}"));
                    return;
                }
            }

            if (ids != null && ids.Count == 1)
            {
                var colId = ids.First();
                if (_options.ConvertIdentifiersToSnakeCase || colId.QuoteType == QuoteType.SquareBracket)
                {
                    Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, _mapper.FormatIdentifier(colId.Value, _options)));
                    return;
                }
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(IIfCall node)
        {
            var cond = _rewriter.RenderNode(node.Predicate);
            var thenExpr = _rewriter.RenderNode(node.ThenExpression);
            var elseExpr = _rewriter.RenderNode(node.ElseExpression);
            Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"CASE WHEN {cond} THEN {thenExpr} ELSE {elseExpr} END"));
        }

        public override void ExplicitVisit(ConvertCall node)
        {
            var targetType = _rewriter.MapDataTypeReference(node.DataType);
            var expr = _rewriter.RenderNode(node.Parameter);
            Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"CAST({expr} AS {targetType})"));
        }

        public override void ExplicitVisit(CastCall node)
        {
            var targetType = _rewriter.MapDataTypeReference(node.DataType);
            var expr = _rewriter.RenderNode(node.Parameter);
            Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"CAST({expr} AS {targetType})"));
        }

        public override void ExplicitVisit(InlineDerivedTable node)
        {
            if (node.Columns != null && node.Columns.Count > 0)
            {
                foreach (var col in node.Columns)
                {
                    var formatted = _mapper.FormatIdentifier(col.Value, _options);
                    Edits.Add(new TextEdit(col.StartOffset, col.FragmentLength, formatted));
                }
            }
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(UnqualifiedJoin node)
        {
            if (node.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply)
            {
                var left = _rewriter.RenderNode(node.FirstTableReference);
                var right = _rewriter.RenderNode(node.SecondTableReference);
                var replacement = node.UnqualifiedJoinType == UnqualifiedJoinType.CrossApply
                    ? $"{left} CROSS JOIN LATERAL {right}"
                    : $"{left} LEFT JOIN LATERAL {right} ON TRUE";

                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, replacement));
                return;
            }
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(VariableReference node)
        {
            Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, _rewriter.NormalizeVariableName(node.Name)));
        }
        public override void ExplicitVisit(StringLiteral node)
        {
            if (node.IsNational)
            {
                var content = node.Value.Replace("'", "''");
                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"'{content}'"));
            }
        }
        public override void ExplicitVisit(FunctionCall node)
        {
            // Если функция вызвана с префиксом схемы: dbo.fn_GetEmailDomain(...) -> "public"."fn_get_email_domain"(...)
            if (node.CallTarget is MultiPartIdentifierCallTarget target && target.MultiPartIdentifier.Identifiers.Count > 0)
            {
                var rawSchema = target.MultiPartIdentifier.Identifiers.Last().Value;
                var pgSchema = _mapper.FormatSchema(rawSchema, _options);
                var pgFunc = _mapper.FormatIdentifier(node.FunctionName.Value, _options);

                var renderedArgs = string.Join(", ", node.Parameters.Select(arg => _rewriter.RenderNode(arg)));
                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"{pgSchema}.{pgFunc}({renderedArgs})"));
                return;
            }

            var fnName = node.FunctionName.Value.ToUpperInvariant();
            var p = node.Parameters;
            string? mapped = fnName switch
            {
                "GETDATE" or "SYSDATETIME" => "CURRENT_TIMESTAMP",
                "GETUTCDATE" or "SYSUTCDATETIME" => "(CURRENT_TIMESTAMP AT TIME ZONE 'UTC')",
                "NEWID" => "gen_random_uuid()",
                "SCOPE_IDENTITY" => "lastval()",
                "ERROR_MESSAGE" => "SQLERRM",
                "ERROR_NUMBER" => "SQLSTATE",
                "ISNULL" when p.Count == 2 =>
                $"COALESCE({_rewriter.RenderNode(p.ElementAt(0))}, {_rewriter.RenderNode(p.ElementAt(1))})",
                "LEN" when p.Count == 1 =>
                $"LENGTH({_rewriter.RenderNode(p.ElementAt(0))})",
                "DATEADD" when p.Count == 3 =>
                $"({_rewriter.RenderNode(p.ElementAt(2))} + INTERVAL '{_rewriter.RenderNode(p.ElementAt(0))} {_rewriter.RenderNode(p.ElementAt(1))}')",
                "CHARINDEX" when p.Count == 2 =>
                    $"STRPOS({_rewriter.RenderNode(p.ElementAt(1))}, {_rewriter.RenderNode(p.ElementAt(0))})",
                "REPLICATE" when p.Count == 2 =>
                    $"REPEAT({_rewriter.RenderNode(p.ElementAt(0))}, {_rewriter.RenderNode(p.ElementAt(1))})",
                _ => null
            };
            if (mapped != null)
            {
                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, mapped));
                return;
            }
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(QuerySpecification node)
        {
            if (node.TopRowFilter != null)
            {
                var topExpr = _rewriter.RenderNode(node.TopRowFilter.Expression).Trim('(', ')');
                Edits.Add(new TextEdit(node.TopRowFilter.StartOffset, node.TopRowFilter.FragmentLength, ""));
                int endOffset = node.StartOffset + node.FragmentLength;
                Edits.Add(new TextEdit(endOffset, 0, $" LIMIT {topExpr}"));
            }
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(TableHint node)
        {
            if (node.HintKind == TableHintKind.NoLock)
            {
                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, ""));
            }
        }
    }
    private class InsertedJoinFinder : TSqlFragmentVisitor
    {
        public bool HasInsertedJoin { get; private set; }
        public string? InsertedAlias { get; private set; }
        public override void Visit(NamedTableReference node)
        {
            var name = node.SchemaObject.BaseIdentifier.Value;
            if (name.Equals("inserted", StringComparison.OrdinalIgnoreCase))
            {
                HasInsertedJoin = true;
                InsertedAlias = node.Alias?.Value ?? "inserted";
            }
        }
    }
    private class UnsupportedConstructsVisitor : TSqlFragmentVisitor
    {
        public bool HasResultSetSelect { get; private set; }
        public bool HasUnsupportedViewFeatures { get; private set; }
        public bool HasUnsupportedTriggerFeatures { get; private set; }
        public bool HasUnsupportedProcFeatures { get; private set; }
        public bool IgnoreSelfJoinInserted { get; set; }
        public string? Reason { get; private set; }
        public override void Visit(SelectStatement node)
        {
            if (node.Into == null)
            {
                HasResultSetSelect = true;
            }
            base.Visit(node);
        }

        public override void Visit(NamedTableReference node)
        {
            var name = node.SchemaObject.BaseIdentifier.Value;
            if (!IgnoreSelfJoinInserted &&
            (name.Equals("inserted", StringComparison.OrdinalIgnoreCase) || name.Equals("deleted", StringComparison.OrdinalIgnoreCase)))
            {
                HasUnsupportedTriggerFeatures = true;
                Reason = "Использует табличный JOIN с INSERTED/DELETED.";
            }
            /*else if (name.StartsWith('#'))
            {
                HasUnsupportedProcFeatures = true;
                Reason = "Использует временные таблицы (#temp).";
            }*/
        }
        public override void Visit(CursorStatement node)
        {
            HasUnsupportedProcFeatures = true;
            Reason = "Использует курсоры (CURSOR).";
        }
        public override void Visit(MergeStatement node)
        {
            HasUnsupportedProcFeatures = true;
            Reason = "Использует оператор MERGE.";
        }
    }
}