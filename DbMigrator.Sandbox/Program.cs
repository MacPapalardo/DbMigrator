using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services;
using DbMigrator.Core.Services.Postgres;
using Microsoft.SqlServer.TransactSql.ScriptDom;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

var testCasesDir = Path.Combine(AppContext.BaseDirectory, "TestCases");
var resultsDir = Path.Combine(AppContext.BaseDirectory, "Results");
var summaryReportPath = Path.Combine(AppContext.BaseDirectory, "manual_review_objects.sql");

Directory.CreateDirectory(testCasesDir);
Directory.CreateDirectory(resultsDir);

// Создаём стартовые примеры файлов, если папка TestCases пуста
if (!Directory.EnumerateFiles(testCasesDir, "*.sql").Any())
{
    await File.WriteAllTextAsync(Path.Combine(testCasesDir, "mssql_sample.sql"), """
        CREATE VIEW dbo.vw_SampleReport AS
        WITH RankedOrders AS (
            SELECT 
                CustomerId,
                TotalAmount,
                ROW_NUMBER() OVER (PARTITION BY CustomerId ORDER BY CreatedAt DESC) AS rn
            FROM dbo.Orders WITH (NOLOCK)
            WHERE IsDeleted = 0
        )
        SELECT TOP 10
            CustomerId,
            ISNULL(TotalAmount, 0) AS LastOrderTotal,
            GETDATE() AS CheckedAt
        FROM RankedOrders
        WHERE rn = 1;
        """, Encoding.UTF8);

    await File.WriteAllTextAsync(Path.Combine(testCasesDir, "pg_sample.sql"), """
        CREATE VIEW public.vw_pg_orders_summary AS
        SELECT 
            user_id,
            COUNT(*) AS total_orders,
            COUNT(*) FILTER (WHERE status = 'Completed') AS completed_orders,
            SUM(total_amount) FILTER (WHERE order_date >= DATE_TRUNC('year', CURRENT_DATE)) AS ytd_revenue
        FROM public.orders
        GROUP BY user_id;
        """, Encoding.UTF8);

    await File.WriteAllTextAsync(Path.Combine(testCasesDir, "mysql_sample.sql"), """
        CREATE FUNCTION fn_calculate_discount_price(p_base_price DECIMAL(10,2), p_discount_percent INT)
        RETURNS DECIMAL(10,2)
        DETERMINISTIC
        BEGIN
            DECLARE v_final_price DECIMAL(10,2);
            IF p_discount_percent IS NULL OR p_discount_percent <= 0 THEN
                SET v_final_price = p_base_price;
            ELSEIF p_discount_percent >= 100 THEN
                SET v_final_price = 0.00;
            ELSE
                SET v_final_price = p_base_price - (p_base_price * p_discount_percent / 100);
            END IF;
            RETURN v_final_price;
        END;
        """, Encoding.UTF8);
}

var allEngines = new[] { DatabaseEngineType.MsSql, DatabaseEngineType.PostgreSql, DatabaseEngineType.MySql };

while (true)
{
    Console.Clear();
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("=== DbMigrator.Sandbox: Пакетный тестер SQL-трансляторов ===");
    Console.ResetColor();
    Console.WriteLine($"Папка с тестами: {testCasesDir}");
    Console.WriteLine("Правило именования файлов: mssql_*.sql | pg_*.sql | mysql_*.sql (или '-- dialect: mssql' в 1-й строке)");
    Console.WriteLine();

    var files = Directory.GetFiles(testCasesDir, "*.sql").OrderBy(f => f).ToList();
    if (files.Count == 0)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("В папке TestCases нет .sql файлов. Добавьте файлы и нажмите Enter...");
        Console.ResetColor();
        Console.ReadLine();
        continue;
    }

    // Очищаем прошлые файлы результатов
    foreach (var oldFile in Directory.GetFiles(resultsDir, "*.sql"))
        File.Delete(oldFile);

    var options = new MigrationOptions
    {
        ConvertIdentifiersToSnakeCase = true,
        TargetSchemaOverride = "public"
    };

    int totalOk = 0;
    int totalWarn = 0;
    var globalManualReport = new StringBuilder();

    foreach (var file in files)
    {
        var fileName = Path.GetFileName(file);
        var rawSql = await File.ReadAllTextAsync(file, Encoding.UTF8);
        var sourceEngine = DetectSourceEngine(fileName, rawSql);

        if (sourceEngine == null)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[SKIP] {fileName} — не удалось определить исходную СУБД (добавьте префикс mssql_, pg_ или mysql_).");
            Console.ResetColor();
            continue;
        }

        var objects = ParseInputObjects(rawSql, sourceEngine.Value);
        if (objects.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"[EMPTY] {fileName} — SQL-объекты не найдены.");
            Console.ResetColor();
            continue;
        }

        foreach (var targetEngine in allEngines.Where(e => e != sourceEngine.Value))
        {
            var translator = MigrationProviderFactory.CreateTranslator(sourceEngine.Value, targetEngine);
            var convertedList = translator.ConvertBatch(objects, options);

            var okObjects = new List<ConvertedProgrammableObject>();
            var failedObjects = new List<ConvertedProgrammableObject>();

            foreach (var item in convertedList)
            {
                var (isValid, valError) = ValidateTargetSql(targetEngine, item.PostgresSql);

                if (item.IsSupportedForAutoDeploy && isValid)
                {
                    okObjects.Add(item);
                }
                else
                {
                    var reason = !item.IsSupportedForAutoDeploy
                        ? item.WarningMessage
                        : $"Ошибка AST-валидатора {targetEngine}: {valError}";

                    failedObjects.Add(item with
                    {
                        IsSupportedForAutoDeploy = false,
                        WarningMessage = reason
                    });
                }
            }

            totalOk += okObjects.Count;
            totalWarn += failedObjects.Count;

            if (failedObjects.Count == 0)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[OK]   {fileName,-28} ({sourceEngine} ➔ {targetEngine,-10}) | Объектов: {okObjects.Count}/{objects.Count}");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[WARN] {fileName,-28} ({sourceEngine} ➔ {targetEngine,-10}) | OK: {okObjects.Count}, Ошибок/ручных: {failedObjects.Count}");
                Console.ResetColor();

                var reportDoc = translator.FormatSqlDocument(
                    failedObjects,
                    $"ФАЙЛ: {fileName} ({sourceEngine} ➔ {targetEngine})");

                globalManualReport.AppendLine(reportDoc);
            }

            // Сохраняем сгенерированный SQL для каждого файла и направления в папку Results/
            var outFileName = $"{Path.GetFileNameWithoutExtension(fileName)}_to_{targetEngine}.sql";
            var fullOutput = translator.FormatSqlDocument(convertedList, $"{fileName}: {sourceEngine} ➔ {targetEngine}");
            await File.WriteAllTextAsync(Path.Combine(resultsDir, outFileName), fullOutput, Encoding.UTF8);
        }
    }

    Console.WriteLine();
    Console.WriteLine(new string('=', 75));
    Console.WriteLine($"ИТОГО ПО ВСЕМ ФАЙЛАМ: Успешно (AST OK): {totalOk} | Требуют проверки/адаптации: {totalWarn}");
    Console.WriteLine($"Все сгенерированные SQL-файлы сохранены в: {resultsDir}");
    Console.WriteLine(new string('=', 75));

    if (totalWarn > 0)
    {
        await File.WriteAllTextAsync(summaryReportPath, globalManualReport.ToString(), Encoding.UTF8);
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"\nОткрываю сводный отчёт по проблемным объектам: {summaryReportPath}");
        Console.ResetColor();
        OpenFileInDefaultEditor(summaryReportPath);
    }

    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\nДобавьте или измените файлы в папке TestCases и нажмите Enter для повторного прогона...");
    Console.ResetColor();
    Console.ReadLine();
}
static DatabaseEngineType? DetectSourceEngine(string fileName, string rawSql)
{
    var lowerName = fileName.ToLowerInvariant();
    if (lowerName.StartsWith("mssql_") || lowerName.StartsWith("tsql_") || lowerName.StartsWith("sqlserver_"))
        return DatabaseEngineType.MsSql;
    if (lowerName.StartsWith("pg_") || lowerName.StartsWith("postgres_") || lowerName.StartsWith("postgresql_"))
        return DatabaseEngineType.PostgreSql;
    if (lowerName.StartsWith("mysql_") || lowerName.StartsWith("mariadb_"))
        return DatabaseEngineType.MySql;

    var headerMatch = Regex.Match(rawSql, @"--\s*dialect\s*:\s*(mssql|tsql|pg|postgres|postgresql|mysql)", RegexOptions.IgnoreCase);
    if (headerMatch.Success)
    {
        return headerMatch.Groups[1].Value.ToLowerInvariant() switch
        {
            "mssql" or "tsql" => DatabaseEngineType.MsSql,
            "pg" or "postgres" or "postgresql" => DatabaseEngineType.PostgreSql,
            "mysql" => DatabaseEngineType.MySql,
            _ => null
        };
    }

    return null;
}

static void OpenFileInDefaultEditor(string filePath)
{
    try
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = filePath,
            UseShellExecute = true
        });
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Не удалось автоматически открыть файл отчёта: {ex.Message}");
    }
}

static List<ProgrammableObject> ParseInputObjects(string rawSql, DatabaseEngineType source)
{
    var list = new List<ProgrammableObject>();
    var defaultSchema = source == DatabaseEngineType.PostgreSql ? "public" : "dbo";

    // Убираем строки DELIMITER // и DELIMITER ; до разбиения
    rawSql = Regex.Replace(rawSql, @"^\s*DELIMITER\s+\S+\s*$", "", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    var blocks = Regex.Split(
        rawSql,
        @"(?:^\s*GO\s*$|(?=(?:^|\r?\n)\s*CREATE\s+(?:OR\s+(?:ALTER|REPLACE)\s+)?(?:ALGORITHM\s*=\s*\w+\s+)?(?:DEFINER\s*=\s*\S+\s+)?(?:SQL\s+SECURITY\s+\w+\s+)?(?:VIEW|FUNCTION|PROCEDURE|TRIGGER)\b))",
        RegexOptions.Multiline | RegexOptions.IgnoreCase);

    int index = 1;
    foreach (var rawBlock in blocks)
    {
        var clean = Regex.Replace(rawBlock, @"^\s*--.*$", "", RegexOptions.Multiline).Trim();
        if (source == DatabaseEngineType.MySql)
        {
            clean = Regex.Replace(clean, @"(?://|\$\$)\s*$", ";").Trim();
            clean = Regex.Replace(clean, @";\s*;", ";");
        }
        if (string.IsNullOrWhiteSpace(clean)) continue;

        var typeMatch = Regex.Match(clean,
            @"CREATE\s+(?:OR\s+(?:ALTER|REPLACE)\s+)?(?:[\s\S]*?\b(VIEW|FUNCTION|PROCEDURE|TRIGGER)\b)\s+(?:(?:""?(\w+)""?|\[(\w+)\]|`(\w+)`)\.)?(?:""?(\w+)""?|\[(\w+)\]|`(\w+)`)",
            RegexOptions.IgnoreCase);

        if (typeMatch.Success)
        {
            var objType = typeMatch.Groups[1].Value.ToUpperInvariant();
            var schema = new[] { typeMatch.Groups[2].Value, typeMatch.Groups[3].Value, typeMatch.Groups[4].Value }
                .FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? defaultSchema;
            var name = new[] { typeMatch.Groups[5].Value, typeMatch.Groups[6].Value, typeMatch.Groups[7].Value }
                .FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? $"object_{index}";

            list.Add(new ProgrammableObject
            {
                SchemaName = schema,
                Name = name,
                ObjectType = objType,
                Definition = clean
            });
        }
        else if (Regex.IsMatch(clean, @"^\s*(?:WITH|SELECT|INSERT|UPDATE|DELETE)\b", RegexOptions.IgnoreCase))
        {
            bool isDml = Regex.IsMatch(clean, @"^\s*(?:INSERT|UPDATE|DELETE)\b", RegexOptions.IgnoreCase) ||
                         Regex.IsMatch(clean, @"\)\s*(?:INSERT|UPDATE|DELETE)\b", RegexOptions.IgnoreCase);

            if (source == DatabaseEngineType.PostgreSql)
            {
                var def = isDml
                    ? $"CREATE PROCEDURE public.usp_test_query_{index}() LANGUAGE plpgsql AS $$\nBEGIN\n    {clean.TrimEnd(';')};\nEND;\n$$;"
                    : $"CREATE VIEW public.vw_test_query_{index} AS\n{clean.TrimEnd(';')};";

                list.Add(new ProgrammableObject
                {
                    SchemaName = defaultSchema,
                    Name = isDml ? $"usp_test_query_{index}" : $"vw_test_query_{index}",
                    ObjectType = isDml ? "PROCEDURE" : "VIEW",
                    Definition = def
                });
            }
            else if (source == DatabaseEngineType.MySql)
            {
                var def = isDml
                    ? $"CREATE PROCEDURE usp_test_query_{index}()\nBEGIN\n    {clean.TrimEnd(';')};\nEND;"
                    : $"CREATE VIEW vw_test_query_{index} AS\n{clean.TrimEnd(';')};";

                list.Add(new ProgrammableObject
                {
                    SchemaName = defaultSchema,
                    Name = isDml ? $"usp_test_query_{index}" : $"vw_test_query_{index}",
                    ObjectType = isDml ? "PROCEDURE" : "VIEW",
                    Definition = def
                });
            }
            else
            {
                list.Add(new ProgrammableObject
                {
                    SchemaName = defaultSchema,
                    Name = $"usp_TestQuery_{index}",
                    ObjectType = "PROCEDURE",
                    Definition = $"CREATE PROCEDURE [dbo].[usp_TestQuery_{index}] AS\nBEGIN\n    SET NOCOUNT ON;\n    {clean.TrimEnd(';')};\nEND;"
                });
            }
        }

        index++;
    }

    return list;
}

static (bool IsValid, string? Error) ValidateTargetSql(DatabaseEngineType target, string sql)
{
    if (target == DatabaseEngineType.PostgreSql)
        return PgNativeSyntaxValidator.ValidateSql(sql);

    if (target == DatabaseEngineType.MsSql)
    {
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(sql);
        parser.Parse(reader, out var errors);
        if (errors != null && errors.Count != 0)
            return (false, string.Join("; ", errors.Select(e => $"Line {e.Line}: {e.Message}")));
    }

    return (true, null);
}
