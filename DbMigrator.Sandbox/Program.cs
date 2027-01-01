using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services;
using DbMigrator.Core.Services.Postgres;
using Microsoft.SqlServer.TransactSql.ScriptDom;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

var inputPath = Path.Combine(AppContext.BaseDirectory, "input.sql");
var reportPath = Path.Combine(AppContext.BaseDirectory, "manual_review_objects.sql");

if (!File.Exists(inputPath))
{
    await File.WriteAllTextAsync(inputPath, """
        -- Вставьте сюда SQL-код (VIEW, FUNCTION, PROCEDURE, TRIGGER или просто SELECT) и сохраните файл.
        -- Несколько объектов можно разделять строкой GO (для MS SQL) или DELIMITER // (для MySQL)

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
}

while (true)
{
    Console.Clear();
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("=== DbMigrator.Sandbox: Тестер SQL-трансляторов и AST ===");
    Console.ResetColor();
    Console.WriteLine($"Входной файл: {inputPath}");
    Console.WriteLine();

    var sourceEngine = AskEngine("Из какой СУБД конвертируем? (0 - MS SQL, 1 - PostgreSQL, 2 - MySQL): ");
    var targetEngine = AskEngine("В какую СУБД конвертируем?  (0 - MS SQL, 1 - PostgreSQL, 2 - MySQL): ");

    if (sourceEngine == targetEngine)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("\nИсходная и целевая СУБД совпадают! Нажмите Enter для повтора...");
        Console.ResetColor();
        Console.ReadLine();
        continue;
    }

    var rawSql = await File.ReadAllTextAsync(inputPath, Encoding.UTF8);
    var objects = ParseInputObjects(rawSql, sourceEngine);

    if (objects.Count == 0)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("\nФайл input.sql пуст или содержит только комментарии. Заполните его и нажмите Enter...");
        Console.ResetColor();
        Console.ReadLine();
        continue;
    }

    var options = new MigrationOptions
    {
        ConvertIdentifiersToSnakeCase = true,
        TargetSchemaOverride = "public"
    };

    var translator = MigrationProviderFactory.CreateTranslator(sourceEngine, targetEngine);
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

    Console.WriteLine($"\n=== Итог ({sourceEngine} ➔ {targetEngine}): Успешно: {okObjects.Count} | Требуют правки: {failedObjects.Count} ===\n");

    // 1. Успешные объекты выводим прямо в консоль
    foreach (var ok in okObjects)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[OK] [{ok.ObjectType}] {ok.OriginalName}");
        Console.ResetColor();
        Console.WriteLine(ok.PostgresSql);
        Console.WriteLine(new string('-', 60));
    }

    // 2. Если есть ошибки — сохраняем отчёт в точности как в UI и открываем файл
    if (failedObjects.Count > 0)
    {
        var reportSql = translator.FormatSqlDocument(
            failedObjects,
            $"ОБЪЕКТЫ, ТРЕБУЮЩИЕ РУЧНОЙ АДАПТАЦИИ В {targetEngine}");

        await File.WriteAllTextAsync(reportPath, reportSql, Encoding.UTF8);

        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"\nОбнаружены объекты с ошибками ({failedObjects.Count} шт.). Открываю отчёт: {reportPath}");
        Console.ResetColor();

        OpenFileInDefaultEditor(reportPath);
    }

    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("\nОтредактируйте input.sql и нажмите Enter для нового прогона...");
    Console.ResetColor();
    Console.ReadLine();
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

static DatabaseEngineType AskEngine(string prompt)
{
    while (true)
    {
        Console.Write(prompt);
        var key = Console.ReadLine()?.Trim();
        switch (key)
        {
            case "0": return DatabaseEngineType.MsSql;
            case "1": return DatabaseEngineType.PostgreSql;
            case "2": return DatabaseEngineType.MySql;
            default:
                Console.WriteLine("Введите 0, 1 или 2.");
                break;
        }
    }
}

static List<ProgrammableObject> ParseInputObjects(string rawSql, DatabaseEngineType source)
{
    var list = new List<ProgrammableObject>();
    var defaultSchema = source == DatabaseEngineType.PostgreSql ? "public" : "dbo";

    // Разделяем по GO, DELIMITER или перед каждым новым CREATE VIEW/FUNCTION/PROCEDURE/TRIGGER
    var blocks = Regex.Split(
        rawSql,
        @"(?:^\s*(?:GO|DELIMITER\s+//|DELIMITER\s+;)\s*$|(?=(?:^|\r?\n)\s*CREATE\s+(?:OR\s+(?:ALTER|REPLACE)\s+)?(?:DEFINER\s*=\s*[^\s]+\s+)?(?:VIEW|FUNCTION|PROCEDURE|TRIGGER)\b))",
        RegexOptions.Multiline | RegexOptions.IgnoreCase);

    int index = 1;
    foreach (var rawBlock in blocks)
    {
        var clean = Regex.Replace(rawBlock, @"^\s*--.*$", "", RegexOptions.Multiline).Trim();
        if (string.IsNullOrWhiteSpace(clean)) continue;


        var typeMatch = Regex.Match(clean,
            @"CREATE\s+(?:OR\s+(?:ALTER|REPLACE)\s+)?(?:DEFINER\s*=\s*[^\s]+\s+)?(VIEW|FUNCTION|PROCEDURE|TRIGGER)\s+(?:(?:""?(\w+)""?|\[(\w+)\]|`(\w+)`)\.)?(?:""?(\w+)""?|\[(\w+)\]|`(\w+)`)",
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
