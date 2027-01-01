using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.MsSql;
using DbMigrator.Core.Services.MySql;
using DbMigrator.Core.Services.Postgres;
using SqlParser;
using SqlParser.Ast;
using SqlParser.Dialects;

namespace DbMigrator.Core.Services;

public static class SqlAstQueryRewriter
{
    public static bool TryRewriteSelectQuery(
        string rawSelectSql,
        DatabaseEngineType sourceEngine,
        DatabaseEngineType targetEngine,
        MigrationOptions options,
        out string rewrittenSql)
    {
        rewrittenSql = rawSelectSql;
        if (string.IsNullOrWhiteSpace(rawSelectSql)) return false;

        try
        {
            Dialect dialect = sourceEngine switch
            {
                DatabaseEngineType.PostgreSql => new PostgreSqlDialect(),
                DatabaseEngineType.MySql => new MySqlDialect(),
                DatabaseEngineType.MsSql => new MsSqlDialect(),
                _ => new GenericDialect()
            };

            var statements = new Parser().ParseSql(rawSelectSql.Trim().TrimEnd(';'), dialect);
            if (statements.Count != 1 || statements.ElementAt(0) is not Statement.Select selectStmt)
                return false;

            var ctx = new AstRenderContext(sourceEngine, targetEngine, options);
            rewrittenSql = RenderQuery(selectStmt.Query, ctx);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class AstRenderContext
    {
        public DatabaseEngineType Source { get; }
        public DatabaseEngineType Target { get; }
        public MigrationOptions Options { get; }

        private readonly MsSqlTypeMapper _msMapper = new();
        private readonly PostgresTypeMapper _pgMapper = new();
        private readonly MySqlTypeMapper _myMapper = new();

        public AstRenderContext(DatabaseEngineType source, DatabaseEngineType target, MigrationOptions options)
        {
            Source = source;
            Target = target;
            Options = options;
        }

        public string FormatId(string rawIdent)
        {
            var clean = rawIdent.Trim('"', '\u0060', '[', ']');
            if (clean.Equals("public", StringComparison.OrdinalIgnoreCase) ||
                clean.Equals("dbo", StringComparison.OrdinalIgnoreCase))
            {
                return Target switch
                {
                    DatabaseEngineType.MsSql => "[dbo]",
                    DatabaseEngineType.PostgreSql => "\"public\"",
                    DatabaseEngineType.MySql => "",
                    _ => clean
                };
            }

            if (clean.Equals("NEW", StringComparison.OrdinalIgnoreCase))
                return Target == DatabaseEngineType.MsSql ? "inserted" : "NEW";
            if (clean.Equals("OLD", StringComparison.OrdinalIgnoreCase))
                return Target == DatabaseEngineType.MsSql ? "deleted" : "OLD";

            return Target switch
            {
                DatabaseEngineType.MsSql => _msMapper.FormatIdentifier(clean, Options),
                DatabaseEngineType.PostgreSql => _pgMapper.FormatIdentifier(clean, Options),
                DatabaseEngineType.MySql => _myMapper.FormatIdentifier(clean, Options),
                _ => clean
            };
        }

        public string FormatObjectName(ObjectName objName)
        {
            var parts = objName.Values.Select(v => v.Value).ToList();
            if (parts.Count == 2)
            {
                var schema = parts.ElementAt(0).Trim('"', '\u0060', '[', ']');
                var name = parts.ElementAt(1).Trim('"', '\u0060', '[', ']');
                bool isDefaultSchema = schema.Equals("public", StringComparison.OrdinalIgnoreCase) ||
                                       schema.Equals("dbo", StringComparison.OrdinalIgnoreCase);

                if (Target == DatabaseEngineType.MySql)
                    return FormatId(isDefaultSchema ? name : $"{schema}_{name}");

                var targetSchema = isDefaultSchema
                    ? (Target == DatabaseEngineType.MsSql ? "[dbo]" : "\"public\"")
                    : FormatId(schema);

                return $"{targetSchema}.{FormatId(name)}";
            }

            return string.Join(".", parts.Select(FormatId));
        }
    }

    private static string RenderQuery(Query query, AstRenderContext ctx)
    {
        var sb = new StringBuilder();

        if (query.With != null)
        {
            var ctes = new List<string>();
            foreach (var cte in query.With.CteTables)
            {
                var cteName = ctx.FormatId(cte.Alias.Name.Value);
                var colsList = cte.Alias.Columns?.Select(c => ctx.FormatId(c.Value)).ToList() ?? new List<string>();
                var cols = colsList.Count != 0 ? $"({string.Join(", ", colsList)})" : "";
                ctes.Add($"{cteName}{cols} AS (\n{RenderQuery(cte.Query, ctx)}\n)");
            }

            sb.Append("WITH ");
            if (query.With.Recursive && ctx.Target != DatabaseEngineType.MsSql)
                sb.Append("RECURSIVE ");
            sb.AppendLine(string.Join(",\n", ctes));
        }

        string? limitExpr = query.Limit != null ? RenderNode(query.Limit, ctx) : null;
        object? offsetObj = GetProp(query, "Offset");
        object? offsetVal = offsetObj != null ? GetProp(offsetObj, "Value") ?? offsetObj : null;
        string? offsetExpr = offsetVal != null ? RenderNode(offsetVal, ctx) : null;

        object? orderByObj = GetProp(query, "OrderBy");
        var orderExprs = GetEnumerable(orderByObj != null ? GetProp(orderByObj, "Expressions") : null).ToList();

        bool isSetOp = query.Body != null && query.Body.GetType().Name.Contains("SetOperation");

        // Если в MS SQL есть ORDER BY без LIMIT/OFFSET и это UNION ALL -> заворачиваем в SELECT TOP 100 PERCENT * FROM (...) AS _u
        if (ctx.Target == DatabaseEngineType.MsSql && isSetOp && limitExpr == null && offsetExpr == null && orderExprs.Count != 0)
        {
            var unionBody = RenderSetExpr(query.Body, ctx, null);
            var orders = orderExprs.Select(o =>
            {
                var expr = GetProp(o, "Expr") ?? GetProp(o, "Expression");
                var asc = GetProp(o, "Asc") as bool?;
                var dir = asc == false ? " DESC" : (asc == true ? " ASC" : "");
                return $"{RenderNode(expr, ctx)}{dir}";
            });
            sb.Append($"SELECT TOP 100 PERCENT *\nFROM (\n{unionBody}\n) AS _u\nORDER BY {string.Join(", ", orders)}");
            return sb.ToString();
        }

        string? effectiveTop = limitExpr;
        if (ctx.Target == DatabaseEngineType.MsSql && effectiveTop == null && offsetExpr == null && orderExprs.Count != 0)
        {
            effectiveTop = "100 PERCENT";
        }

        sb.Append(RenderSetExpr(query.Body, ctx, effectiveTop));

        if (orderExprs.Count != 0)
        {
            var orders = orderExprs.Select(o =>
            {
                var expr = GetProp(o, "Expr") ?? GetProp(o, "Expression");
                var asc = GetProp(o, "Asc") as bool?;
                var dir = asc == false ? " DESC" : (asc == true ? " ASC" : "");
                return $"{RenderNode(expr, ctx)}{dir}";
            });
            sb.Append($"\nORDER BY {string.Join(", ", orders)}");
        }

        if (ctx.Target != DatabaseEngineType.MsSql)
        {
            if (limitExpr != null) sb.Append($"\nLIMIT {limitExpr}");
            if (offsetExpr != null) sb.Append($"\nOFFSET {offsetExpr}");
        }
        else if (offsetExpr != null)
        {
            if (orderExprs.Count == 0)
                sb.Append("\nORDER BY (SELECT NULL)");
            sb.Append($"\nOFFSET {offsetExpr} ROWS");
            if (limitExpr != null) sb.Append($" FETCH NEXT {limitExpr} ROWS ONLY");
        }

        return sb.ToString();
    }

    private static string RenderSetExpr(object? body, AstRenderContext ctx, string? topLimitForMsSql)
    {
        if (body == null) return string.Empty;
        var typeName = body.GetType().Name;

        if (typeName.Contains("Select"))
        {
            var sel = GetProp(body, "Select") ?? body;
            return RenderSelect(sel, ctx, topLimitForMsSql);
        }

        if (typeName.Contains("Query"))
        {
            if (GetProp(body, "Query") is Query subQ)
                return $"(\n{RenderQuery(subQ, ctx)}\n)";
        }

        if (typeName.Contains("SetOperation"))
        {
            var left = GetProp(body, "Left");
            var right = GetProp(body, "Right");
            var op = GetProp(body, "Op")?.ToString() ?? "Union";
            var quant = GetProp(body, "SetQuantifier")?.ToString() ?? "";

            var opSql = op switch
            {
                "Union" => quant.Equals("All", StringComparison.OrdinalIgnoreCase) ? "UNION ALL" : "UNION",
                "Intersect" => "INTERSECT",
                "Except" => "EXCEPT",
                _ => "UNION"
            };
            return $"{RenderSetExpr(left, ctx, null)}\n{opSql}\n{RenderSetExpr(right, ctx, null)}";
        }

        return CallToSql(body);
    }

    private static string RenderSelect(object sel, AstRenderContext ctx, string? topLimitForMsSql)
    {
        var sb = new StringBuilder("SELECT ");

        var distinct = GetProp(sel, "Distinct");
        if (distinct != null && distinct.GetType().Name.Contains("Distinct"))
            sb.Append("DISTINCT ");

        if (ctx.Target == DatabaseEngineType.MsSql && topLimitForMsSql != null)
        {
            var cleanTop = topLimitForMsSql.Trim('(', ')').Trim();
            sb.Append(cleanTop.Equals("100 PERCENT", StringComparison.OrdinalIgnoreCase)
                ? "TOP 100 PERCENT "
                : $"TOP ({cleanTop}) ");
        }
        else
        {
            var topObj = GetProp(sel, "Top");
            var topQty = topObj != null ? GetProp(topObj, "Quantity") : null;
            var topExpr = topQty != null ? (GetProp(topQty, "Expr") ?? GetProp(topQty, "Expression") ?? topQty) : null;
            if (topExpr != null && ctx.Target == DatabaseEngineType.MsSql)
                sb.Append($"TOP ({RenderNode(topExpr, ctx)}) ");
        }

        var projections = new List<string>();
        foreach (var p in GetEnumerable(GetProp(sel, "Projection")))
        {
            var pType = p.GetType().Name;
            if (pType.Contains("UnnamedExpression"))
            {
                projections.Add(RenderNode(GetProp(p, "Expression"), ctx));
            }
            else if (pType.Contains("ExpressionWithAlias"))
            {
                var expr = RenderNode(GetProp(p, "Expression"), ctx);
                var alias = (GetProp(p, "Alias") as Ident)?.Value ?? CallToSql(GetProp(p, "Alias"));
                projections.Add($"{expr} AS {ctx.FormatId(alias)}");
            }
            else if (pType.Contains("QualifiedWildcard"))
            {
                if (GetProp(p, "Name") is ObjectName on)
                    projections.Add($"{ctx.FormatObjectName(on)}.*");
                else
                    projections.Add(CallToSql(p));
            }
            else if (pType.Contains("Wildcard"))
            {
                projections.Add("*");
            }
            else
            {
                projections.Add(CallToSql(p));
            }
        }
        sb.Append(string.Join(",\n    ", projections));

        var fromList = GetEnumerable(GetProp(sel, "From")).ToList();
        if (fromList.Count != 0)
        {
            sb.Append($"\nFROM {string.Join(", ", fromList.Select(t => RenderTableWithJoins(t, ctx)))}");
        }

        var selection = GetProp(sel, "Selection");
        if (selection != null)
            sb.Append($"\nWHERE {RenderNode(selection, ctx)}");

        var groupBy = GetProp(sel, "GroupBy");
        if (groupBy != null)
        {
            var grpExprs = GetEnumerable(GetProp(groupBy, "Expressions") ?? groupBy).Select(e => RenderNode(e, ctx)).ToList();
            bool hasRollup = GetProp(groupBy, "WithRollup") is true;

            if (grpExprs.Count != 0)
            {
                if (hasRollup && ctx.Target != DatabaseEngineType.MySql)
                    sb.Append($"\nGROUP BY ROLLUP({string.Join(", ", grpExprs)})");
                else
                    sb.Append($"\nGROUP BY {string.Join(", ", grpExprs)}{(hasRollup ? " WITH ROLLUP" : "")}");
            }
        }

        var having = GetProp(sel, "Having");
        if (having != null)
            sb.Append($"\nHAVING {RenderNode(having, ctx)}");

        return sb.ToString();
    }


    private static string RenderTableWithJoins(object twj, AstRenderContext ctx)
    {
        var sb = new StringBuilder(RenderTableFactor(GetProp(twj, "Relation"), ctx));

        foreach (var join in GetEnumerable(GetProp(twj, "Joins")))
        {
            var rel = RenderTableFactor(GetProp(join, "Relation"), ctx);
            var joinOp = GetProp(join, "JoinOperator");
            var opName = joinOp?.GetType().Name ?? "";
            var constraintObj = joinOp != null ? GetProp(joinOp, "JoinConstraint") : null;
            var constraintSql = RenderJoinConstraint(constraintObj, ctx);

            var (joinKw, extraOn) = opName switch
            {
                "Inner" => ("INNER JOIN", constraintSql),
                "LeftOuter" => ("LEFT JOIN", constraintSql),
                "RightOuter" => ("RIGHT JOIN", constraintSql),
                "FullOuter" => ("FULL OUTER JOIN", constraintSql),
                "CrossJoin" => ("CROSS JOIN", ""),
                "CrossApply" => (ctx.Target == DatabaseEngineType.MsSql ? "CROSS APPLY" : "CROSS JOIN LATERAL", ""),
                "OuterApply" => (ctx.Target == DatabaseEngineType.MsSql ? "OUTER APPLY" : "LEFT JOIN LATERAL", ctx.Target == DatabaseEngineType.MsSql ? "" : " ON TRUE"),
                _ => ("JOIN", constraintSql)
            };

            sb.Append($"\n    {joinKw} {rel}{extraOn}");
        }

        return sb.ToString();
    }

    private static string RenderJoinConstraint(object? jc, AstRenderContext ctx)
    {
        if (jc == null) return string.Empty;
        var tName = jc.GetType().Name;
        if (tName.Contains("On"))
        {
            var onSql = RenderNode(GetProp(jc, "Expression"), ctx);
            if (ctx.Target == DatabaseEngineType.MsSql && (onSql == "1" || onSql.Equals("TRUE", StringComparison.OrdinalIgnoreCase)))
                onSql = "1 = 1";
            return $" ON {onSql}";
        }
        if (tName.Contains("Using"))
        {
            var ids = GetEnumerable(GetProp(jc, "Identifiers") ?? GetProp(jc, "Columns"))
                .Select(i => ctx.FormatId((i as Ident)?.Value ?? CallToSql(i)));
            return $" USING ({string.Join(", ", ids)})";
        }
        return string.Empty;
    }

    private static string RenderTableFactor(object? tf, AstRenderContext ctx)
    {
        if (tf == null) return string.Empty;
        var tName = tf.GetType().Name;

        if (tName == "Table")
        {
            var objName = GetProp(tf, "Name") as ObjectName;
            var formattedName = objName != null ? ctx.FormatObjectName(objName) : CallToSql(tf);
            var aliasObj = GetProp(tf, "Alias");
            var aliasIdent = aliasObj != null ? GetProp(aliasObj, "Name") as Ident : null;
            var aliasSql = aliasIdent != null ? $" AS {ctx.FormatId(aliasIdent.Value)}" : "";
            return $"{formattedName}{aliasSql}";
        }

        if (tName == "Derived")
        {
            bool isLateral = GetProp(tf, "Lateral") is true;
            var latPrefix = isLateral && ctx.Target != DatabaseEngineType.MsSql ? "LATERAL " : "";
            var subQ = GetProp(tf, "SubQuery") as Query;
            var subSql = subQ != null ? RenderQuery(subQ, ctx) : CallToSql(tf);

            var aliasObj = GetProp(tf, "Alias");
            var aliasIdent = aliasObj != null ? GetProp(aliasObj, "Name") as Ident : null;
            var aliasCols = aliasObj != null
                ? GetEnumerable(GetProp(aliasObj, "Columns")).Select(c => ctx.FormatId((c as Ident)?.Value ?? CallToSql(c))).ToList()
                : new List<string>();

            var colsSuffix = aliasCols.Count != 0 && ctx.Target != DatabaseEngineType.MySql
                ? $"({string.Join(", ", aliasCols)})"
                : "";
            var aliasSql = aliasIdent != null ? $" AS {ctx.FormatId(aliasIdent.Value)}{colsSuffix}" : "";

            return $"{latPrefix}(\n{subSql}\n){aliasSql}";
        }

        return CallToSql(tf);
    }

    private static string RenderNode(object? node, AstRenderContext ctx)
    {
        if (node == null) return string.Empty;
        var tName = node.GetType().Name;

        if (tName == "Identifier")
        {
            var id = GetProp(node, "Ident") as Ident;
            return id != null ? ctx.FormatId(id.Value) : CallToSql(node);
        }

        if (tName == "CompoundIdentifier")
        {
            var identsObj = GetProp(node, "Idents") ?? GetProp(node, "Identifiers");
            var parts = GetEnumerable(identsObj).Select(i => (i as Ident)?.Value ?? CallToSql(i)).ToList();
            return parts.Count != 0 ? string.Join(".", parts.Select(ctx.FormatId)) : CallToSql(node);
        }

        if (tName == "GroupConcat")
        {
            var expr = RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx);
            var sepObj = GetProp(node, "Separator");
            var sepSql = sepObj != null ? RenderNode(sepObj, ctx) : "','";
            var orderList = GetEnumerable(GetProp(node, "OrderBy")).ToList();

            string orderSuffix = "";
            if (orderList.Count != 0)
            {
                var orders = orderList.Select(o =>
                {
                    var e = GetProp(o, "Expression") ?? GetProp(o, "Expr") ?? o;
                    var asc = GetProp(o, "Asc") as bool?;
                    return $"{RenderNode(e, ctx)}{(asc == false ? " DESC" : (asc == true ? " ASC" : ""))}";
                });
                orderSuffix = ctx.Target == DatabaseEngineType.MsSql
                    ? $" WITHIN GROUP (ORDER BY {string.Join(", ", orders)})"
                    : $" ORDER BY {string.Join(", ", orders)}";
            }

            if (ctx.Target == DatabaseEngineType.MsSql)
                return $"STRING_AGG({expr}, {sepSql}){orderSuffix}";
            if (ctx.Target == DatabaseEngineType.PostgreSql)
                return $"STRING_AGG({expr}::text, {sepSql}{orderSuffix})";
        }

        if (tName == "LiteralValue")
        {
            var valObj = GetProp(node, "Value");
            if (valObj != null)
            {
                var vType = valObj.GetType().Name;
                if (vType.Contains("SingleQuotedString"))
                {
                    var str = GetProp(valObj, "Value")?.ToString() ?? "";
                    var escaped = str.Replace("'", "''");
                    return ctx.Target == DatabaseEngineType.MsSql && str.Any(c => c > 127) ? $"N'{escaped}'" : $"'{escaped}'";
                }
                if (vType.Contains("Boolean"))
                {
                    bool b = GetProp(valObj, "Value") is true;
                    return ctx.Target == DatabaseEngineType.MsSql ? (b ? "1" : "0") : (b ? "TRUE" : "FALSE");
                }
            }
            return CallToSql(node);
        }

        if (tName == "BinaryOp")
        {
            var left = RenderNode(GetProp(node, "Left"), ctx);
            var right = RenderNode(GetProp(node, "Right"), ctx);
            var opName = GetProp(node, "Op")?.ToString() ?? "";

            if (opName == "StringConcat")
            {
                return ctx.Target switch
                {
                    DatabaseEngineType.MsSql => $"CONCAT({left}, {right})",
                    DatabaseEngineType.MySql => $"CONCAT({left}, {right})",
                    _ => $"{left} || {right}"
                };
            }

            if (opName is "Plus" or "Minus" && ctx.Target == DatabaseEngineType.MsSql)
            {
                var intMatch = Regex.Match(right, @"INTERVAL\s+'(\d+)\s+([a-zA-Z]+?)s?'", RegexOptions.IgnoreCase);
                if (intMatch.Success)
                {
                    var amount = opName == "Minus" ? $"-{intMatch.Groups[1].Value}" : intMatch.Groups[1].Value;
                    var unit = intMatch.Groups[2].Value.ToUpperInvariant();
                    return $"DATEADD({unit}, {amount}, {left})";
                }
            }

            var opSymbol = opName switch
            {
                "Plus" => "+",
                "Minus" => "-",
                "Multiply" => "*",
                "Divide" => "/",
                "Modulo" => "%",
                "Eq" => "=",
                "NotEq" => "<>",
                "Lt" => "<",
                "LtEq" => "<=",
                "Gt" => ">",
                "GtEq" => ">=",
                "And" => "AND",
                "Or" => "OR",
                _ => null
            };

            return opSymbol != null ? $"{left} {opSymbol} {right}" : CallToSql(node);
        }

        if (tName == "UnaryOp")
        {
            var opName = GetProp(node, "Op")?.ToString() ?? "";
            var inner = RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx);
            return opName switch
            {
                "Not" => $"NOT {inner}",
                "Minus" => $"-{inner}",
                "Plus" => $"+{inner}",
                _ => CallToSql(node)
            };
        }

        if (tName == "Nested")
            return $"({RenderNode(GetProp(node, "Expression") ?? GetProp(node, "Expr"), ctx)})";

        if (tName == "IsNull")
            return $"{RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx)} IS NULL";

        if (tName == "IsNotNull")
            return $"{RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx)} IS NOT NULL";
        if (tName == "InList")
        {
            var expr = RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx);
            bool neg = GetProp(node, "Negated") is true;
            var items = GetEnumerable(GetProp(node, "List")).Select(i => RenderNode(i, ctx));
            return $"{expr} {(neg ? "NOT " : "")}IN ({string.Join(", ", items)})";
        }

        if (tName == "InSubquery")
        {
            var expr = RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx);
            bool neg = GetProp(node, "Negated") is true;
            var subQ = GetProp(node, "SubQuery") as Query;
            return $"{expr} {(neg ? "NOT " : "")}IN (\n{(subQ != null ? RenderQuery(subQ, ctx) : CallToSql(node))}\n)";
        }

        if (tName == "Between")
        {
            var expr = RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx);
            var low = RenderNode(GetProp(node, "Low"), ctx);
            var high = RenderNode(GetProp(node, "High"), ctx);
            bool neg = GetProp(node, "Negated") is true;
            return $"{expr} {(neg ? "NOT " : "")}BETWEEN {low} AND {high}";
        }

        if (tName is "Like" or "ILike")
        {
            var expr = RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx);
            var pat = RenderNode(GetProp(node, "Pattern"), ctx);
            bool neg = GetProp(node, "Negated") is true;
            var kw = tName == "ILike" && ctx.Target == DatabaseEngineType.PostgreSql ? "ILIKE" : "LIKE";
            return $"{expr} {(neg ? "NOT " : "")}{kw} {pat}";
        }

        if (tName == "Case")
        {
            var sb = new StringBuilder("CASE");
            var op = GetProp(node, "Operand");
            if (op != null) sb.Append($" {RenderNode(op, ctx)}");

            var conds = GetEnumerable(GetProp(node, "Conditions")).ToList();
            var results = GetEnumerable(GetProp(node, "Results")).ToList();

            if (conds.Count != 0 && results.Count == conds.Count)
            {
                for (int i = 0; i < conds.Count; i++)
                {
                    sb.Append($" WHEN {RenderNode(conds[i], ctx)} THEN {RenderNode(results[i], ctx)}");
                }
            }
            else
            {
                foreach (var branch in conds)
                {
                    var c = RenderNode(GetProp(branch, "Condition") ?? GetProp(branch, "When"), ctx);
                    var r = RenderNode(GetProp(branch, "Result") ?? GetProp(branch, "Then"), ctx);
                    sb.Append($" WHEN {c} THEN {r}");
                }
            }

            var elseRes = GetProp(node, "ElseResult");
            if (elseRes != null) sb.Append($" ELSE {RenderNode(elseRes, ctx)}");
            sb.Append(" END");
            return sb.ToString();
        }

        if (tName == "Position")
        {
            var sub = RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx);
            var targetStr = RenderNode(GetProp(node, "In"), ctx);
            return ctx.Target switch
            {
                DatabaseEngineType.MsSql => $"CHARINDEX({sub}, {targetStr})",
                DatabaseEngineType.MySql => $"LOCATE({sub}, {targetStr})",
                _ => $"POSITION({sub} IN {targetStr})"
            };
        }

        if (tName is "Floor" or "Ceil")
        {
            var inner = RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx);
            var fn = tName == "Ceil" && ctx.Target == DatabaseEngineType.MsSql ? "CEILING" : tName.ToUpperInvariant();
            return $"{fn}({inner})";
        }

        if (tName == "Cast")
        {
            var inner = RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx);
            var dt = GetProp(node, "DataType");
            var mappedType = MapDataType(dt != null ? CallToSql(dt) : "TEXT", ctx);
            return $"CAST({inner} AS {mappedType})";
        }

        if (tName == "Subquery")
        {
            var subQ = GetProp(node, "Query") as Query;
            return $"(\n{(subQ != null ? RenderQuery(subQ, ctx) : CallToSql(node))}\n)";
        }

        if (tName == "Exists")
        {
            bool neg = GetProp(node, "Negated") is true;
            var subQ = GetProp(node, "SubQuery") as Query;
            return $"{(neg ? "NOT " : "")}EXISTS (\n{(subQ != null ? RenderQuery(subQ, ctx) : CallToSql(node))}\n)";
        }

        if (tName == "Extract")
        {
            var field = CallToSql(GetProp(node, "Field"));
            var expr = RenderNode(GetProp(node, "Expr") ?? GetProp(node, "Expression"), ctx);
            return ctx.Target == DatabaseEngineType.MsSql
                ? $"DATEPART({field}, {expr})"
                : $"EXTRACT({field} FROM {expr})";
        }

        if (tName == "Function")
            return RenderFunctionNode(node, ctx);

        if (tName == "Array")
        {
            var elems = GetEnumerable(GetProp(node, "Elem") ?? GetProp(node, "Elements")).Select(e => RenderNode(e, ctx)).ToList();
            if (ctx.Target == DatabaseEngineType.MsSql && elems.Count == 1)
                return $"CAST(CONCAT('/', {elems.ElementAt(0)}, '/') AS NVARCHAR(MAX))";
            return CallToSql(node);
        }

        return CallToSql(node);
    }

    private static string RenderFunctionNode(object fnNode, AstRenderContext ctx)
    {
        var objName = GetProp(fnNode, "Name") as ObjectName;
        var nameParts = objName != null ? objName.Values.Select(v => v.Value).ToList() : new List<string> { "FUNC" };
        var rawName = nameParts.Last().Trim('"', '\u0060', '[', ']');
        var upper = rawName.ToUpperInvariant();

        var args = new List<string>();
        var argsProp = GetProp(fnNode, "Args");
        if (argsProp != null)
        {
            var argListObj = GetProp(argsProp, "ArgumentList") ?? argsProp;
            var rawArgs = GetEnumerable(GetProp(argListObj, "Args") ?? argListObj);
            foreach (var a in rawArgs)
            {
                var innerArg = GetProp(a, "FunctionArgExpression") ?? GetProp(a, "Arg") ?? a;
                if (innerArg.GetType().Name.Contains("Wildcard"))
                {
                    args.Add("*");
                }
                else
                {
                    var innerExpr = GetProp(innerArg, "Expression") ?? GetProp(innerArg, "Expr");
                    args.Add(innerExpr != null ? RenderNode(innerExpr, ctx) : CallToSql(innerArg));
                }
            }
        }

        var filterObj = GetProp(fnNode, "Filter");
        string? filterCondSql = filterObj != null ? RenderNode(filterObj, ctx) : null;

        var overObj = GetProp(fnNode, "Over");
        string overSuffix = overObj != null ? $" OVER ({RenderWindowSpec(overObj, ctx)})" : "";

        var withinGroup = GetEnumerable(GetProp(fnNode, "WithinGroup")).ToList();
        string withinSuffix = withinGroup.Count != 0
            ? $" WITHIN GROUP (ORDER BY {string.Join(", ", withinGroup.Select(w => { var e = GetProp(w, "Expression") ?? GetProp(w, "Expr") ?? w; var asc = GetProp(w, "Asc") as bool?; return $"{RenderNode(e, ctx)}{(asc == false ? " DESC" : "")}"; }))})"
            : "";

        if (!string.IsNullOrEmpty(filterCondSql))
        {
            if (upper == "COUNT" && (args.Count == 0 || args.ElementAt(0) == "*"))
                return $"COUNT(CASE WHEN {filterCondSql} THEN 1 END){overSuffix}";

            if (args.Count >= 1)
                return $"{upper}(CASE WHEN {filterCondSql} THEN {args.ElementAt(0)} END){overSuffix}";
        }

        switch (upper)
        {
            case "NOW" or "CURRENT_TIMESTAMP" or "GETDATE" or "SYSDATETIME":
                return ctx.Target switch
                {
                    DatabaseEngineType.MsSql => "SYSDATETIME()",
                    DatabaseEngineType.PostgreSql => "CURRENT_TIMESTAMP",
                    DatabaseEngineType.MySql => "NOW()",
                    _ => "CURRENT_TIMESTAMP"
                };

            case "CURRENT_DATE" or "CURDATE":
                return ctx.Target switch
                {
                    DatabaseEngineType.MsSql => "CAST(SYSDATETIME() AS DATE)",
                    DatabaseEngineType.MySql => "CURDATE()",
                    _ => "CURRENT_DATE"
                };

            case "UTC_TIMESTAMP" or "GETUTCDATE" or "SYSUTCDATETIME":
                return ctx.Target switch
                {
                    DatabaseEngineType.MsSql => "SYSUTCDATETIME()",
                    DatabaseEngineType.PostgreSql => "(CURRENT_TIMESTAMP AT TIME ZONE 'UTC')",
                    DatabaseEngineType.MySql => "UTC_TIMESTAMP()",
                    _ => "CURRENT_TIMESTAMP"
                };

            case "GEN_RANDOM_UUID" or "UUID" or "NEWID":
                return ctx.Target switch
                {
                    DatabaseEngineType.MsSql => "NEWID()",
                    DatabaseEngineType.PostgreSql => "gen_random_uuid()",
                    DatabaseEngineType.MySql => "UUID()",
                    _ => "UUID()"
                };

            case "GROUP_CONCAT" when args.Count >= 1:
                var rawArg = args.ElementAt(0);
                var sepMatch = Regex.Match(rawArg, @"^([\s\S]+?)(?:\s+ORDER\s+BY\s+([\s\S]+?))?(?:\s+SEPARATOR\s+('[^']*'))?$", RegexOptions.IgnoreCase);
                if (sepMatch.Success && ctx.Target != DatabaseEngineType.MySql)
                {
                    var targetExpr = sepMatch.Groups[1].Value.Trim();
                    var ordExpr = sepMatch.Groups[2].Success ? sepMatch.Groups[2].Value.Trim() : "";
                    var sepVal = sepMatch.Groups[3].Success ? sepMatch.Groups[3].Value : "','";

                    if (ctx.Target == DatabaseEngineType.MsSql)
                    {
                        var within = !string.IsNullOrEmpty(ordExpr) ? $" WITHIN GROUP (ORDER BY {ordExpr})" : "";
                        return $"STRING_AGG({targetExpr}, {sepVal}){within}";
                    }
                    if (ctx.Target == DatabaseEngineType.PostgreSql)
                    {
                        var ord = !string.IsNullOrEmpty(ordExpr) ? $" ORDER BY {ordExpr}" : "";
                        return $"STRING_AGG(({targetExpr})::text, {sepVal}{ord})";
                    }
                }
                return $"GROUP_CONCAT({string.Join(", ", args)})";

            case "DATE_ADD" or "DATE_SUB" when args.Count == 2:
                var intMatch = Regex.Match(args.ElementAt(1), @"INTERVAL\s+([^\s]+)\s+([a-zA-Z]+)", RegexOptions.IgnoreCase);
                if (intMatch.Success)
                {
                    var amount = intMatch.Groups[1].Value;
                    var unit = intMatch.Groups[2].Value.ToUpperInvariant();
                    var signedAmount = upper == "DATE_SUB" ? $"-{amount}" : amount;

                    if (ctx.Target == DatabaseEngineType.MsSql)
                        return $"DATEADD({unit}, {signedAmount}, {args.ElementAt(0)})";

                    if (ctx.Target == DatabaseEngineType.PostgreSql)
                    {
                        var signOp = upper == "DATE_SUB" ? "-" : "+";
                        return $"({args.ElementAt(0)} {signOp} INTERVAL '{amount} {unit.ToLowerInvariant()}')";
                    }
                }
                return $"{upper}({args.ElementAt(0)}, {args.ElementAt(1)})";

            case "TIMESTAMPDIFF" when args.Count == 3:
                var diffUnit = args.ElementAt(0).Trim('[', ']', '"', '\u0060').ToUpperInvariant();
                if (ctx.Target == DatabaseEngineType.MsSql)
                    return $"DATEDIFF({diffUnit}, {args.ElementAt(1)}, {args.ElementAt(2)})";
                if (ctx.Target == DatabaseEngineType.PostgreSql)
                    return $"EXTRACT(EPOCH FROM ({args.ElementAt(2)} - {args.ElementAt(1)}))";
                return $"TIMESTAMPDIFF({diffUnit}, {args.ElementAt(1)}, {args.ElementAt(2)})";

            case "DATE_FORMAT" when args.Count == 2:
                var fmt = args.ElementAt(1)
                    .Replace("%Y", "yyyy")
                    .Replace("%y", "yy")
                    .Replace("%m", "MM")
                    .Replace("%d", "dd")
                    .Replace("%H", "HH")
                    .Replace("%i", "mm")
                    .Replace("%s", "ss");
                if (ctx.Target == DatabaseEngineType.MsSql)
                    return $"FORMAT({args.ElementAt(0)}, {fmt})";
                if (ctx.Target == DatabaseEngineType.PostgreSql)
                    return $"TO_CHAR({args.ElementAt(0)}, {fmt})";
                return $"DATE_FORMAT({args.ElementAt(0)}, {args.ElementAt(1)})";
            case "DATE_TRUNC" when args.Count == 2:
                var partClean = args.ElementAt(0).Trim('\'', '"');
                if (ctx.Target == DatabaseEngineType.MsSql)
                    return $"DATETRUNC({partClean}, {args.ElementAt(1)})";
                if (ctx.Target == DatabaseEngineType.MySql && partClean.Equals("year", StringComparison.OrdinalIgnoreCase))
                    return $"MAKEDATE(YEAR({args.ElementAt(1)}), 1)";
                return $"DATE_TRUNC({args.ElementAt(0)}, {args.ElementAt(1)})";

            case "EXTRACT" when args.Count == 1:
                var extMatch = Regex.Match(args.ElementAt(0), @"^([a-zA-Z_]+)\s+FROM\s+([\s\S]+)$", RegexOptions.IgnoreCase);
                if (extMatch.Success && ctx.Target == DatabaseEngineType.MsSql)
                    return $"DATEPART({extMatch.Groups[1].Value}, {extMatch.Groups[2].Value})";
                return $"EXTRACT({args.ElementAt(0)})";

            case "COALESCE" or "ISNULL" or "IFNULL" when args.Count == 2:
                return ctx.Target switch
                {
                    DatabaseEngineType.MsSql => $"ISNULL({args.ElementAt(0)}, {args.ElementAt(1)})",
                    DatabaseEngineType.PostgreSql => $"COALESCE({args.ElementAt(0)}, {args.ElementAt(1)})",
                    DatabaseEngineType.MySql => $"IFNULL({args.ElementAt(0)}, {args.ElementAt(1)})",
                    _ => $"COALESCE({args.ElementAt(0)}, {args.ElementAt(1)})"
                };

            case "LENGTH" or "CHAR_LENGTH" or "LEN" when args.Count == 1:
                return ctx.Target switch
                {
                    DatabaseEngineType.MsSql => $"LEN({args.ElementAt(0)})",
                    DatabaseEngineType.PostgreSql => $"LENGTH({args.ElementAt(0)})",
                    DatabaseEngineType.MySql => $"CHAR_LENGTH({args.ElementAt(0)})",
                    _ => $"LENGTH({args.ElementAt(0)})"
                };

            case "STRPOS" when args.Count == 2:
                return ctx.Target switch
                {
                    DatabaseEngineType.MsSql => $"CHARINDEX({args.ElementAt(1)}, {args.ElementAt(0)})",
                    DatabaseEngineType.MySql => $"LOCATE({args.ElementAt(1)}, {args.ElementAt(0)})",
                    _ => $"STRPOS({args.ElementAt(0)}, {args.ElementAt(1)})"
                };

            case "CHARINDEX" or "LOCATE" when args.Count == 2:
                return ctx.Target switch
                {
                    DatabaseEngineType.MsSql => $"CHARINDEX({args.ElementAt(0)}, {args.ElementAt(1)})",
                    DatabaseEngineType.PostgreSql => $"STRPOS({args.ElementAt(1)}, {args.ElementAt(0)})",
                    DatabaseEngineType.MySql => $"LOCATE({args.ElementAt(0)}, {args.ElementAt(1)})",
                    _ => $"{upper}({args.ElementAt(0)}, {args.ElementAt(1)})"
                };

            case "IF" or "IIF" when args.Count == 3:
                return ctx.Target switch
                {
                    DatabaseEngineType.MsSql => $"IIF({args.ElementAt(0)}, {args.ElementAt(1)}, {args.ElementAt(2)})",
                    DatabaseEngineType.PostgreSql => $"CASE WHEN {args.ElementAt(0)} THEN {args.ElementAt(1)} ELSE {args.ElementAt(2)} END",
                    DatabaseEngineType.MySql => $"IF({args.ElementAt(0)}, {args.ElementAt(1)}, {args.ElementAt(2)})",
                    _ => $"CASE WHEN {args.ElementAt(0)} THEN {args.ElementAt(1)} ELSE {args.ElementAt(2)} END"
                };

            case "REPEAT" or "REPLICATE" when args.Count == 2:
                return ctx.Target == DatabaseEngineType.MsSql
                    ? $"REPLICATE({args.ElementAt(0)}, {args.ElementAt(1)})"
                    : $"REPEAT({args.ElementAt(0)}, {args.ElementAt(1)})";

            case "QUARTER" when args.Count == 1:
                return ctx.Target == DatabaseEngineType.MsSql
                    ? $"DATEPART(QUARTER, {args.ElementAt(0)})"
                    : $"QUARTER({args.ElementAt(0)})";
        }

        if (BuiltInFunctions.Contains(upper))
        {
            return $"{upper}({string.Join(", ", args)}){withinSuffix}{overSuffix}";
        }

        var formattedFn = ctx.FormatId(rawName);
        if (ctx.Target == DatabaseEngineType.MsSql) formattedFn = $"[dbo].{formattedFn}";
        else if (ctx.Target == DatabaseEngineType.PostgreSql) formattedFn = $"\"public\".{formattedFn}";

        return $"{formattedFn}({string.Join(", ", args)}){overSuffix}";
    }

    private static string RenderWindowSpec(object overObj, AstRenderContext ctx)
    {
        var spec = GetProp(overObj, "Spec") ?? GetProp(overObj, "WindowSpec") ?? overObj;
        var parts = new List<string>();

        var partBy = GetEnumerable(GetProp(spec, "PartitionBy")).ToList();
        if (partBy.Count != 0)
            parts.Add($"PARTITION BY {string.Join(", ", partBy.Select(p => RenderNode(p, ctx)))}");

        var orderBy = GetEnumerable(GetProp(spec, "OrderBy")).ToList();
        if (orderBy.Count != 0)
        {
            var orders = orderBy.Select(o =>
            {
                var e = GetProp(o, "Expression") ?? GetProp(o, "Expr");
                var asc = GetProp(o, "Asc") as bool?;
                return $"{RenderNode(e, ctx)}{(asc == false ? " DESC" : (asc == true ? " ASC" : ""))}";
            });
            parts.Add($"ORDER BY {string.Join(", ", orders)}");
        }

        var frame = GetProp(spec, "WindowFrame");
        if (frame != null)
        {
            var units = GetProp(frame, "Units")?.ToString()?.ToUpperInvariant() ?? "ROWS";
            var startBound = FormatWindowBound(GetProp(frame, "StartBound"), ctx);
            var endBound = FormatWindowBound(GetProp(frame, "EndBound"), ctx);
            parts.Add(!string.IsNullOrEmpty(endBound)
                ? $"{units} BETWEEN {startBound} AND {endBound}"
                : $"{units} {startBound}");
        }

        return parts.Count != 0 ? string.Join(" ", parts) : CallToSql(overObj).Trim('(', ')');
    }

    private static string FormatWindowBound(object? bound, AstRenderContext ctx)
    {
        if (bound == null) return string.Empty;
        var bType = bound.GetType().Name;
        if (bType.Contains("CurrentRow")) return "CURRENT ROW";
        var expr = GetProp(bound, "Expression") ?? GetProp(bound, "Expr");
        var valStr = expr != null ? RenderNode(expr, ctx) : "UNBOUNDED";
        if (string.IsNullOrWhiteSpace(valStr)) valStr = "UNBOUNDED";
        if (bType.Contains("Preceding")) return $"{valStr} PRECEDING";
        if (bType.Contains("Following")) return $"{valStr} FOLLOWING";
        return CallToSql(bound);
    }

    private static string MapDataType(string rawTypeSql, AstRenderContext ctx)
    {
        var up = rawTypeSql.ToUpperInvariant();
        if (ctx.Target == DatabaseEngineType.MsSql)
        {
            if (up.Contains("CHAR") || up.Contains("TEXT")) return "NVARCHAR(MAX)";
            if (up.Contains("INT")) return "INT";
            if (up.Contains("DEC") || up.Contains("NUM")) return up.Replace("NUMERIC", "DECIMAL");
            if (up.Contains("DATE") || up.Contains("TIME")) return "DATETIME2";
            return up;
        }
        if (ctx.Target == DatabaseEngineType.MySql)
        {
            if (up.Contains("CHAR") || up.Contains("TEXT")) return "CHAR";
            if (up.Contains("INT")) return "SIGNED";
            return up;
        }
        if (up.Contains("CHAR") || up.Contains("TEXT")) return "text";
        if (up.Contains("INT")) return "integer";
        return rawTypeSql.ToLowerInvariant();
    }

    private static readonly HashSet<string> BuiltInFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "SUM", "AVG", "MIN", "MAX", "SUBSTRING", "SUBSTR", "CONCAT", "CONCAT_WS",
        "LOWER", "UPPER", "TRIM", "LTRIM", "RTRIM", "ROUND", "CEIL", "CEILING", "FLOOR", "ABS",
        "POWER", "SQRT", "REPLACE", "LEFT", "RIGHT", "REVERSE", "NULLIF",
        "ROW_NUMBER", "RANK", "DENSE_RANK", "NTILE", "LAG", "LEAD", "FIRST_VALUE", "LAST_VALUE",
        "NTH_VALUE", "PERCENTILE_CONT", "PERCENTILE_DISC", "PERCENT_RANK", "CUME_DIST",
        "STDDEV", "STDDEV_POP", "STDDEV_SAMP", "VARIANCE", "VAR_POP", "VAR_SAMP",
        "STRING_AGG", "ARRAY_AGG", "GROUP_CONCAT", "JSON_VALUE", "JSON_QUERY"
    };

    private static object? GetProp(object? obj, string propName)
    {
        if (obj == null) return null;
        return obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj);
    }

    private static IEnumerable<object> GetEnumerable(object? obj)
    {
        if (obj is IEnumerable en && obj is not string)
        {
            foreach (var item in en)
            {
                if (item != null) yield return item;
            }
        }
    }

    private static string CallToSql(object? obj)
    {
        if (obj == null) return string.Empty;
        if (obj is SqlParser.IWriteSql writable) return writable.ToSql();
        return obj.ToString() ?? string.Empty;
    }
}
