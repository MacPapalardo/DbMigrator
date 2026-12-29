using System.Text;
using DbMigrator.Core.Models;
using Microsoft.SqlServer.TransactSql.ScriptDom;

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

        // Проверяем наличие неподдерживаемых конструкций через AST-визитор
        var analyzer = new UnsupportedConstructsVisitor();
        viewStmt.Accept(analyzer);

        var pgSchema = _typeMapper.FormatSchema(viewStmt.SchemaObjectName.SchemaIdentifier?.Value ?? obj.SchemaName, options);
        var pgViewName = _typeMapper.FormatIdentifier(viewStmt.SchemaObjectName.BaseIdentifier.Value, options);

        var selectBody = rewriter.RenderNode(viewStmt.SelectStatement);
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
        }).Where(e => !string.IsNullOrEmpty(e));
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

        var analyzer = new UnsupportedConstructsVisitor { IgnoreSelfJoinInserted = rewriter.UpgradeTriggerToBefore };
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

        // Парсим параметры процедуры через AST
        var pgParams = new List<string>();
        foreach (var param in procStmt.Parameters)
        {
            var pName = rewriter.NormalizeVariableName(param.VariableName.Value);
            var pType = rewriter.MapDataTypeReference(param.DataType);
            var dir = param.Modifier == ParameterModifier.Output ? "INOUT " : "";
            var defVal = param.Value != null ? $" DEFAULT {rewriter.RenderNode(param.Value)}" : "";
            pgParams.Add($"{dir}{pName} {pType}{defVal}");
        }

        var analyzer = new UnsupportedConstructsVisitor();
        procStmt.StatementList?.Accept(analyzer);

        bool createAsFunction = analyzer.HasResultSetSelect && obj.ResultColumns.Count > 0;
        if (createAsFunction)
        {
            rewriter.WrapSelectsInReturnQuery = true;
            rewriter.ResultColumns = obj.ResultColumns;
        }

        var bodySql = procStmt.StatementList != null
            ? rewriter.RenderStatementList(procStmt.StatementList)
            : "";

        var sb = new StringBuilder();
        if (createAsFunction)
        {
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
        }
        else
        {
            sb.AppendLine($"CREATE OR REPLACE PROCEDURE {pgSchema}.{pgProcName}({string.Join(", ", pgParams)})");
        }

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

        string? warning = null;
        if (analyzer.HasResultSetSelect && obj.ResultColumns.Count == 0)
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
                    return string.Empty; // Убираем SET NOCOUNT ON/OFF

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
                        return $"_res.\"{c.Name.ToLowerInvariant()}\"::{mappedType}";
                    });
                    return $"RETURN QUERY\nSELECT {string.Join(", ", castCols)}\nFROM (\n    {innerSelect}\n) AS _res;";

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

            // Ищем JOIN с виртуальной таблицей inserted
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

            // Применяем непересекающиеся замены от конца фрагмента к началу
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
                    var p0 = sqlType.Parameters[0];
                    if (p0.LiteralType == LiteralType.Max) maxLen = -1;
                    else if (int.TryParse(p0.Value, out int parsed)) maxLen = parsed;
                }
                if (sqlType.Parameters.Count >= 2 && byte.TryParse(sqlType.Parameters[1].Value, out byte parsedScale))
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
                    (!string.IsNullOrEmpty(_insertedAlias) && prefix.Equals(_insertedAlias, StringComparison.OrdinalIgnoreCase))))
                {
                    Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"NEW.{col}"));
                    return;
                }
                if (_isTrigger && prefix.Equals("deleted", StringComparison.OrdinalIgnoreCase))
                {
                    Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"OLD.{col}"));
                    return;
                }
            }

            if (ids != null && ids.Count == 1 && ids.First().QuoteType == QuoteType.SquareBracket)
            {
                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, _mapper.FormatIdentifier(ids.First().Value, _options)));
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
                // Убираем префикс N перед строкой (N'text' -> 'text') без повторного вызова RenderNode
                var content = node.Value.Replace("'", "''");
                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"'{content}'"));
            }
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            var fnName = node.FunctionName.Value.ToUpperInvariant();
            var p = node.Parameters;

            string? mapped = fnName switch
            {
                "GETDATE" or "SYSDATETIME" => "CURRENT_TIMESTAMP",
                "GETUTCDATE" or "SYSUTCDATETIME" => "(CURRENT_TIMESTAMP AT TIME ZONE 'UTC')",
                "NEWID" => "gen_random_uuid()",
                "SCOPE_IDENTITY" => "lastval()",
                "ISNULL" when p.Count == 2 =>
                    $"COALESCE({_rewriter.RenderNode(p.ElementAt(0))}, {_rewriter.RenderNode(p.ElementAt(1))})",
                "LEN" when p.Count == 1 =>
                    $"LENGTH({_rewriter.RenderNode(p.ElementAt(0))})",
                "DATEADD" when p.Count == 3 =>
                    $"({_rewriter.RenderNode(p.ElementAt(2))} + INTERVAL '{_rewriter.RenderNode(p.ElementAt(0))} {_rewriter.RenderNode(p.ElementAt(1))}')",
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
        public override void Visit(UnqualifiedJoin node)
        {
            if (node.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply)
            {
                HasUnsupportedViewFeatures = true;
                Reason = "Содержит CROSS APPLY / OUTER APPLY.";
            }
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
            else if (name.StartsWith('#'))
            {
                HasUnsupportedProcFeatures = true;
                Reason = "Использует временные таблицы (#temp).";
            }
        }
        public override void Visit(CursorStatement node)
        {
            HasUnsupportedProcFeatures = true;
            Reason = "Использует курсоры (CURSOR).";
        }
        public override void Visit(TryCatchStatement node)
        {
            HasUnsupportedProcFeatures = true;
            Reason = "Использует блок TRY...CATCH.";
        }
        public override void Visit(MergeStatement node)
        {
            HasUnsupportedProcFeatures = true;
            Reason = "Использует оператор MERGE.";
        }
    }
}