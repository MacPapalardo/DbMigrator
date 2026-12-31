using System.Text;
using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.MySql;
using DbMigrator.Core.Services.Postgres;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace DbMigrator.Core.Services;

public class TSqlToMySqlTranslator : IProgrammabilityTranslator
{
    private readonly MySqlTypeMapper _mapper = new();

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
                sb.AppendLine($"-- ПРИЧИНА / ПРЕДУПРЕЖДЕНИЕ: {item.WarningMessage}");
            sb.AppendLine(item.PostgresSql);
            sb.AppendLine();
            sb.AppendLine("-- --------------------------------------------------------------------");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private ConvertedProgrammableObject ConvertObject(ProgrammableObject obj, MigrationOptions options)
    {
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(obj.Definition);
        var fragment = parser.Parse(reader, out var errors);

        if (errors != null && errors.Count > 0)
        {
            var errText = string.Join("; ", errors.Select(e => $"Line {e.Line}: {e.Message}"));
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", obj.ObjectType,
                $"/* Ошибка парсинга T-SQL: {errText}\n{obj.Definition}\n*/", false, errText);
        }

        var script = fragment as TSqlScript;
        var batch = script?.Batches.FirstOrDefault(b => b.Statements.Count > 0);
        var mainStmt = batch?.Statements.FirstOrDefault(s => s is not SetOnOffStatement);

        return mainStmt switch
        {
            ViewStatementBody viewStmt => ConvertView(obj, viewStmt, options),
            FunctionStatementBody funcStmt => ConvertFunction(obj, funcStmt, options),
            ProcedureStatementBody procStmt => ConvertProcedure(obj, procStmt, options),
            TriggerStatementBody trgStmt => ConvertTrigger(obj, trgStmt, options),
            _ => new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", obj.ObjectType,
                $"/*\n{obj.Definition}\n*/", false, "Неподдерживаемый оператор T-SQL.")
        };
    }

    private string FormatObjName(string schema, string name, MigrationOptions options)
    {
        var raw = schema.Equals("dbo", StringComparison.OrdinalIgnoreCase) ? name : $"{schema}_{name}";
        return _mapper.FormatIdentifier(raw, options);
    }

    private ConvertedProgrammableObject ConvertView(ProgrammableObject obj, ViewStatementBody viewStmt, MigrationOptions options)
    {
        var rewriter = new MySqlAstRewriter(obj.Definition, options, _mapper);
        var myViewName = FormatObjName(viewStmt.SchemaObjectName.SchemaIdentifier?.Value ?? obj.SchemaName,
                                       viewStmt.SchemaObjectName.BaseIdentifier.Value, options);

        var selectBody = rewriter.RenderNode(viewStmt.SelectStatement).TrimEnd(';');
        var sql = $"CREATE OR REPLACE VIEW {myViewName} AS\n{selectBody};";

        bool hasUnsupported = System.Text.RegularExpressions.Regex.IsMatch(
            sql, @"\b(?:PIVOT|UNPIVOT|OPENQUERY|LATERAL\s+`?\w+`?\s*\()\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "VIEW", sql, !hasUnsupported,
            hasUnsupported ? "Содержит APPLY / PIVOT — требуется ручная правка для MySQL." : null);
    }
    private ConvertedProgrammableObject ConvertFunction(ProgrammableObject obj, FunctionStatementBody funcStmt, MigrationOptions options)
    {
        var myFuncName = FormatObjName(funcStmt.Name.SchemaIdentifier?.Value ?? obj.SchemaName,
                                       funcStmt.Name.BaseIdentifier.Value, options);

        if (funcStmt.ReturnType is not ScalarFunctionReturnType scalarReturn)
        {
            return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "FUNCTION (TVF)",
                $"/* Табличные функции (RETURNS TABLE) не поддерживаются в MySQL:\n{obj.Definition}\n*/",
                false, "MySQL не поддерживает функции, возвращающие TABLE (нужно переписать в PROCEDURE или VIEW).");
        }

        var rewriter = new MySqlAstRewriter(obj.Definition, options, _mapper);
        var myParams = funcStmt.Parameters.Select(p =>
        {
            var pName = rewriter.NormalizeVar(p.VariableName.Value);
            var pType = rewriter.MapDataType(p.DataType);
            return $"{pName} {pType}";
        });

        var retType = rewriter.MapDataType(scalarReturn.DataType);
        var bodySql = funcStmt.StatementList != null ? rewriter.RenderStatementList(funcStmt.StatementList) : "";

        var sb = new StringBuilder();
        sb.AppendLine($"DROP FUNCTION IF EXISTS {myFuncName};");
        sb.AppendLine($"CREATE FUNCTION {myFuncName}({string.Join(", ", myParams)})");
        sb.AppendLine($"RETURNS {retType}");
        sb.AppendLine("DETERMINISTIC");
        sb.AppendLine("BEGIN");
        foreach (var d in rewriter.Declarations) sb.AppendLine($"    {d}");
        sb.AppendLine(Indent(bodySql));
        sb.AppendLine("END;");

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "FUNCTION", sb.ToString(), true);
    }

    private ConvertedProgrammableObject ConvertProcedure(ProgrammableObject obj, ProcedureStatementBody procStmt, MigrationOptions options)
    {
        var myProcName = FormatObjName(procStmt.ProcedureReference.Name.SchemaIdentifier?.Value ?? obj.SchemaName,
                                       procStmt.ProcedureReference.Name.BaseIdentifier.Value, options);

        var rewriter = new MySqlAstRewriter(obj.Definition, options, _mapper);
        var myParams = procStmt.Parameters.Select(p =>
        {
            var dir = p.Modifier == ParameterModifier.Output ? "INOUT " : "IN ";
            var pName = rewriter.NormalizeVar(p.VariableName.Value);
            var pType = rewriter.MapDataType(p.DataType);
            return $"{dir}{pName} {pType}";
        });

        var bodySql = procStmt.StatementList != null ? rewriter.RenderStatementList(procStmt.StatementList) : "";

        var sb = new StringBuilder();
        sb.AppendLine($"DROP PROCEDURE IF EXISTS {myProcName};");
        sb.AppendLine($"CREATE PROCEDURE {myProcName}({string.Join(", ", myParams)})");
        sb.AppendLine("BEGIN");
        foreach (var d in rewriter.Declarations) sb.AppendLine($"    {d}");
        foreach (var h in rewriter.Handlers) sb.AppendLine($"    {h}");
        sb.AppendLine(Indent(bodySql));
        sb.AppendLine("END;");

        bool hasUnsupported = System.Text.RegularExpressions.Regex.IsMatch(
            bodySql, @"\b(?:CURSOR|MERGE|TRY|CATCH)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "PROCEDURE", sb.ToString(), !hasUnsupported,
            hasUnsupported ? "Содержит TRY/CATCH, курсоры или MERGE — требуется проверка синтаксиса MySQL." : null);
    }

    private ConvertedProgrammableObject ConvertTrigger(ProgrammableObject obj, TriggerStatementBody trgStmt, MigrationOptions options)
    {
        var rawTable = trgStmt.TriggerObject.Name.BaseIdentifier.Value;
        var rawSchema = trgStmt.TriggerObject.Name.SchemaIdentifier?.Value ?? obj.SchemaName;
        var myTableName = FormatObjName(rawSchema, rawTable, options);
        var myTrgName = FormatObjName(obj.SchemaName, trgStmt.Name.BaseIdentifier.Value, options);

        string timing = trgStmt.TriggerType == TriggerType.InsteadOf ? "BEFORE" : "AFTER";
        var events = trgStmt.TriggerActions.Select(a => a.TriggerActionType.ToString().ToUpperInvariant()).ToList();

        var rewriter = new MySqlAstRewriter(obj.Definition, options, _mapper)
        {
            IsTriggerContext = true,
            TriggerTargetTableRaw = rawTable
        };

        var bodySql = rewriter.RenderStatementList(trgStmt.StatementList);
        if (rewriter.UpgradeToBefore) timing = "BEFORE";

        var sb = new StringBuilder();
        foreach (var ev in events)
        {
            var evTrgName = events.Count > 1
                ? _mapper.FormatIdentifier($"{trgStmt.Name.BaseIdentifier.Value}_{ev.ToLowerInvariant()}", options)
                : myTrgName;

            sb.AppendLine($"DROP TRIGGER IF EXISTS {evTrgName};");
            sb.AppendLine($"CREATE TRIGGER {evTrgName}");
            sb.AppendLine($"{timing} {ev} ON {myTableName}");
            sb.AppendLine("FOR EACH ROW");
            sb.AppendLine("BEGIN");
            foreach (var d in rewriter.Declarations) sb.AppendLine($"    {d}");
            sb.AppendLine(Indent(bodySql));
            sb.AppendLine("END;");
            sb.AppendLine();
        }

        return new ConvertedProgrammableObject($"{obj.SchemaName}.{obj.Name}", "TRIGGER", sb.ToString().Trim(), true);
    }

    private static string Indent(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return string.Join("\n", text.Split('\n').Select(line => "    " + line.TrimEnd()));
    }
    private class MySqlAstRewriter
    {
        private readonly string _source;
        private readonly MigrationOptions _options;
        private readonly MySqlTypeMapper _mapper;

        public List<string> Declarations { get; } = new();
        public bool IsTriggerContext { get; set; }
        public string? TriggerTargetTableRaw { get; set; }
        public bool UpgradeToBefore { get; set; }
        public List<string> Handlers { get; } = new();

        public MySqlAstRewriter(string source, MigrationOptions options, MySqlTypeMapper mapper)
        {
            _source = source;
            _options = options;
            _mapper = mapper;
        }

        public string RenderStatementList(StatementList list)
        {
            var items = new List<string>();
            foreach (var s in list.Statements)
            {
                var t = RenderStatement(s).Trim();
                if (!string.IsNullOrEmpty(t)) items.Add(t);
            }
            return string.Join("\n", items);
        }

        private string RenderStatement(TSqlStatement stmt)
        {
            switch (stmt)
            {
                case SetOnOffStatement:
                    return string.Empty;

                case DeclareVariableStatement decl:
                    foreach (var d in decl.Declarations)
                    {
                        var vName = NormalizeVar(d.VariableName.Value);
                        var vType = MapDataType(d.DataType);
                        var def = d.Value != null ? $" DEFAULT {RenderNode(d.Value)}" : "";
                        Declarations.Add($"DECLARE {vName} {vType}{def};");
                    }
                    return string.Empty;

                case SetVariableStatement setVar:
                    return $"SET {NormalizeVar(setVar.Variable.Name)} = {RenderNode(setVar.Expression)};";

                case BeginEndBlockStatement block:
                    return RenderStatementList(block.StatementList);

                case IfStatement ifStmt:
                    var sb = new StringBuilder();
                    sb.AppendLine($"IF {RenderNode(ifStmt.Predicate)} THEN");
                    sb.AppendLine(Indent(RenderStatement(ifStmt.ThenStatement)));
                    var cur = ifStmt.ElseStatement;
                    while (cur != null)
                    {
                        if (cur is IfStatement elseIf)
                        {
                            sb.AppendLine($"ELSEIF {RenderNode(elseIf.Predicate)} THEN");
                            sb.AppendLine(Indent(RenderStatement(elseIf.ThenStatement)));
                            cur = elseIf.ElseStatement;
                        }
                        else
                        {
                            sb.AppendLine("ELSE");
                            sb.AppendLine(Indent(RenderStatement(cur)));
                            cur = null;
                        }
                    }
                    sb.Append("END IF;");
                    return sb.ToString();

                case WhileStatement whileStmt:
                    return $"WHILE {RenderNode(whileStmt.Predicate)} DO\n{Indent(RenderStatement(whileStmt.Statement))}\nEND WHILE;";

                case CreateTableStatement createTbl when createTbl.SchemaObjectName.BaseIdentifier.Value.StartsWith('#'):
                    var tmpName = _mapper.FormatIdentifier(createTbl.SchemaObjectName.BaseIdentifier.Value.TrimStart('#'), _options);
                    var cols = createTbl.Definition.ColumnDefinitions.Select(c =>
                        $"{_mapper.FormatIdentifier(c.ColumnIdentifier.Value, _options)} {(c.DataType != null ? MapDataType(c.DataType) : "TEXT")}");
                    return $"CREATE TEMPORARY TABLE {tmpName} ({string.Join(", ", cols)});";

                case DropTableStatement dropTbl when dropTbl.Objects.Any(o => o.BaseIdentifier.Value.StartsWith('#')):
                    var names = dropTbl.Objects.Select(o => _mapper.FormatIdentifier(o.BaseIdentifier.Value.TrimStart('#'), _options));
                    return $"DROP TEMPORARY TABLE IF EXISTS {string.Join(", ", names)};";

                case UpdateStatement updStmt when IsTriggerContext && TryRewriteTriggerUpdate(updStmt, out var sets):
                    UpgradeToBefore = true;
                    return sets;

                case TryCatchStatement tryCatch:
                    Declarations.Add("DECLARE v_err_msg TEXT DEFAULT '';");
                    Handlers.Add("DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN GET DIAGNOSTICS CONDITION 1 v_err_msg = MESSAGE_TEXT; " +
                                 RenderStatementList(tryCatch.CatchStatements).Replace("\n", " ") + " END;");
                    return RenderStatementList(tryCatch.TryStatements);

                default:
                    var sql = RenderNode(stmt).Trim();
                    return sql.EndsWith(';') ? sql : sql + ";";
            }
        }

        private bool TryRewriteTriggerUpdate(UpdateStatement updStmt, out string result)
        {
            result = string.Empty;
            var spec = updStmt.UpdateSpecification;
            if (spec.FromClause == null) return false;

            var lines = new List<string>();
            foreach (var clause in spec.SetClauses)
            {
                if (clause is AssignmentSetClause assign)
                {
                    var col = _mapper.FormatIdentifier(assign.Column.MultiPartIdentifier.Identifiers.Last().Value, _options);
                    var val = RenderNode(assign.NewValue);
                    lines.Add($"SET NEW.{col} = {val};");
                }
            }
            result = string.Join("\n", lines);
            return lines.Count > 0;
        }

        public string RenderNode(TSqlFragment root)
        {
            var visitor = new MySqlInlineVisitor(this, _options, _mapper, IsTriggerContext);
            root.Accept(visitor);

            var edits = visitor.Edits.OrderByDescending(e => e.StartOffset).ToList();
            var sb = new StringBuilder(_source.Substring(root.StartOffset, root.FragmentLength));
            int lastStart = int.MaxValue;

            foreach (var edit in edits)
            {
                int rel = edit.StartOffset - root.StartOffset;
                if (rel < 0 || rel + edit.Length > sb.Length || rel + edit.Length > lastStart) continue;
                sb.Remove(rel, edit.Length);
                sb.Insert(rel, edit.Replacement);
                lastStart = rel;
            }
            return sb.ToString();
        }

        public string NormalizeVar(string atVar)
        {
            var name = atVar.TrimStart('@');
            var formatted = _options.ConvertIdentifiersToSnakeCase
                ? PostgresTypeMapper.ToSnakeCase(name)
                : name;
            return $"v_{formatted}";
        }

        public string MapDataType(DataTypeReference dataType)
        {
            if (dataType is SqlDataTypeReference sqlType)
            {
                var baseName = sqlType.SqlDataTypeOption.ToString().ToLowerInvariant();
                int len = 0;
                byte prec = 18, scale = 0;

                if (sqlType.Parameters.Count >= 1)
                {
                    var p0 = sqlType.Parameters.First();
                    if (p0.LiteralType == LiteralType.Max) len = -1;
                    else if (int.TryParse(p0.Value, out int parsed)) len = parsed;
                }
                if (sqlType.Parameters.Count >= 2 && byte.TryParse(sqlType.Parameters.ElementAt(1).Value, out byte parsedScale))
                {
                    prec = (byte)len;
                    scale = parsedScale;
                }

                return _mapper.MapColumnType(new ColumnMetadata
                {
                    SqlDataType = baseName,
                    MaxLength = len,
                    Precision = prec,
                    Scale = scale
                });
            }
            return "TEXT";
        }
    }
    private record TextEdit(int StartOffset, int Length, string Replacement);

    private class MySqlInlineVisitor : TSqlFragmentVisitor
    {
        private readonly MySqlAstRewriter _rewriter;
        private readonly MigrationOptions _options;
        private readonly MySqlTypeMapper _mapper;
        private readonly bool _isTrigger;

        public List<TextEdit> Edits { get; } = new();

        public MySqlInlineVisitor(MySqlAstRewriter rewriter, MigrationOptions options, MySqlTypeMapper mapper, bool isTrigger)
        {
            _rewriter = rewriter;
            _options = options;
            _mapper = mapper;
            _isTrigger = isTrigger;
        }

        public override void ExplicitVisit(SchemaObjectName node)
        {
            var baseName = node.BaseIdentifier.Value.TrimStart('#');
            var schema = node.SchemaIdentifier?.Value;
            var raw = (schema != null && !schema.Equals("dbo", StringComparison.OrdinalIgnoreCase))
                ? $"{schema}_{baseName}"
                : baseName;

            Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, _mapper.FormatIdentifier(raw, _options)));
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            var ids = node.MultiPartIdentifier?.Identifiers;
            if (ids != null && ids.Count == 2)
            {
                var prefix = ids.First().Value;
                var col = _mapper.FormatIdentifier(ids.Last().Value, _options);

                if (_isTrigger && prefix.Equals("inserted", StringComparison.OrdinalIgnoreCase))
                {
                    Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"NEW.{col}"));
                    return;
                }
                if (_isTrigger && prefix.Equals("deleted", StringComparison.OrdinalIgnoreCase))
                {
                    Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"OLD.{col}"));
                    return;
                }
                if (_options.ConvertIdentifiersToSnakeCase || ids.Last().QuoteType == QuoteType.SquareBracket)
                {
                    Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"{prefix}.{col}"));
                    return;
                }
            }
            if (ids != null && ids.Count == 1 && (_options.ConvertIdentifiersToSnakeCase || ids.First().QuoteType == QuoteType.SquareBracket))
            {
                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, _mapper.FormatIdentifier(ids.First().Value, _options)));
                return;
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
            Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, _rewriter.NormalizeVar(node.Name)));
        }

        public override void ExplicitVisit(StringLiteral node)
        {
            if (node.IsNational)
            {
                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"'{node.Value.Replace("'", "''")}'"));
            }
        }

        public override void ExplicitVisit(IIfCall node)
        {
            Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength,
                $"IF({_rewriter.RenderNode(node.Predicate)}, {_rewriter.RenderNode(node.ThenExpression)}, {_rewriter.RenderNode(node.ElseExpression)})"));
        }

        public override void ExplicitVisit(ConvertCall node)
        {
            var t = _rewriter.MapDataType(node.DataType);
            if (t.StartsWith("VARCHAR") || t.Contains("TEXT")) t = "CHAR";
            else if (t.Contains("INT")) t = "SIGNED";
            Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"CAST({_rewriter.RenderNode(node.Parameter)} AS {t})"));
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.CallTarget is MultiPartIdentifierCallTarget)
            {
                var fn = _mapper.FormatIdentifier(node.FunctionName.Value, _options);
                var args = string.Join(", ", node.Parameters.Select(a => _rewriter.RenderNode(a)));
                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, $"{fn}({args})"));
                return;
            }

            var name = node.FunctionName.Value.ToUpperInvariant();
            var p = node.Parameters;
            string? mapped = name switch
            {
                "GETDATE" or "SYSDATETIME" => "NOW()",
                "GETUTCDATE" or "SYSUTCDATETIME" => "UTC_TIMESTAMP()",
                "NEWID" => "UUID()",
                "SCOPE_IDENTITY" => "LAST_INSERT_ID()",
                "ISNULL" when p.Count == 2 => $"IFNULL({_rewriter.RenderNode(p.ElementAt(0))}, {_rewriter.RenderNode(p.ElementAt(1))})",
                "LEN" when p.Count == 1 => $"CHAR_LENGTH({_rewriter.RenderNode(p.ElementAt(0))})",
                "CHARINDEX" when p.Count == 2 => $"LOCATE({_rewriter.RenderNode(p.ElementAt(0))}, {_rewriter.RenderNode(p.ElementAt(1))})",
                "REPLICATE" when p.Count == 2 => $"REPEAT({_rewriter.RenderNode(p.ElementAt(0))}, {_rewriter.RenderNode(p.ElementAt(1))})",
                "DATEADD" when p.Count == 3 => $"DATE_ADD({_rewriter.RenderNode(p.ElementAt(2))}, INTERVAL {_rewriter.RenderNode(p.ElementAt(1))} {_rewriter.RenderNode(p.ElementAt(0))})",
                "ERROR_MESSAGE" => "v_err_msg",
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
                Edits.Add(new TextEdit(node.StartOffset + node.FragmentLength, 0, $" LIMIT {topExpr}"));
            }
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(TableHint node)
        {
            if (node.HintKind == TableHintKind.NoLock)
                Edits.Add(new TextEdit(node.StartOffset, node.FragmentLength, ""));
        }
    }
}