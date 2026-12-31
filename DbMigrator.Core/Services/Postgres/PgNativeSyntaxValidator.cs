using Npgquery;

namespace DbMigrator.Core.Services.Postgres;

public static class PgNativeSyntaxValidator
{
    public static (bool IsValid, string? ErrorMessage) ValidateSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return (true, null);

        try
        {
            using var parser = new Parser();
            var result = parser.Parse(sql);

            if (!string.IsNullOrWhiteSpace(result.Error))
                return (false, result.Error);

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static (bool IsValid, string? ErrorMessage) ValidatePlPgSqlFunction(string fullCreateFunctionSql)
    {
        // Сначала проверяем внешний DDL (CREATE FUNCTION ... AS $$ ... $$) через нативный SQL-парсер
        var outerCheck = ValidateSql(fullCreateFunctionSql);
        if (!outerCheck.IsValid)
            return outerCheck;

        // Затем проверяем тело внутри $$ ... $$ через нативный парсер PL/pgSQL
        try
        {
            using var parser = new Parser();
            var plResult = parser.ParsePlpgsql(fullCreateFunctionSql);
            if (!string.IsNullOrWhiteSpace(plResult.Error))
                return (false, plResult.Error);

            return (true, null);
        }
        catch
        {
            // Если версия libpg_query не поддерживает конкретную обёртку — полагаемся на outerCheck
            return (true, null);
        }
    }
}