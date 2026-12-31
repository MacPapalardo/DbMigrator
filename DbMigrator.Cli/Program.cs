using System.Text.Json;
using System.Text.Json.Serialization;
using DbMigrator.Cli;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services;
using DbMigrator.Core.Services.Postgres;
using Spectre.Console;

var jsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    Converters = { new JsonStringEnumConverter() }
};

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.InputEncoding = System.Text.Encoding.UTF8;

AnsiConsole.Write(new FigletText("DbMigrator").Color(Color.DeepSkyBlue1));
AnsiConsole.MarkupLine("[grey]Кроссплатформенный CLI-инструмент миграции баз данных (MS SQL <-> PostgreSQL)[/]\n");

// 1. Обработка флага --init (создание шаблона конфигурации)
if (args.Contains("--init", StringComparer.OrdinalIgnoreCase))
{
    var samplePath = Path.GetFullPath("migration.json");
    var sampleConfig = new CliMigrationConfig();
    await File.WriteAllTextAsync(samplePath, JsonSerializer.Serialize(sampleConfig, jsonOptions));
    AnsiConsole.MarkupLine($"[green]Создан шаблон конфигурации:[/] [white]{samplePath}[/]");
    AnsiConsole.MarkupLine("Заполните параметры подключения и запустите: [yellow]DbMigrator.Cli --config migration.json[/]");
    return 0;
}

// 2. Определяем путь к файлу конфигурации
string configPath = GetConfigPathFromArgs(args);
if (string.IsNullOrWhiteSpace(configPath))
{
    if (File.Exists("migration.json"))
    {
        configPath = "migration.json";
    }
    else
    {
        configPath = AnsiConsole.Ask<string>("Укажите путь к JSON-файлу конфигурации (или запустите с флагом [yellow]--init[/]):");
    }
}

if (!File.Exists(configPath))
{
    AnsiConsole.MarkupLine($"[red]Файл конфигурации не найден:[/] {configPath}");
    return 1;
}

CliMigrationConfig config;
try
{
    var rawJson = await File.ReadAllTextAsync(configPath);
    config = JsonSerializer.Deserialize<CliMigrationConfig>(rawJson, jsonOptions)
             ?? throw new InvalidOperationException("Пустой файл конфигурации.");
}
catch (Exception ex)
{
    AnsiConsole.MarkupLine($"[red]Ошибка чтения JSON-конфигурации:[/] {ex.Message}");
    return 1;
}

if (!MigrationProviderFactory.IsPairSupported(config.Source.EngineType, config.Target.EngineType))
{
    AnsiConsole.MarkupLine($"[red]Направление {config.Source.EngineType} -> {config.Target.EngineType} не поддерживается.[/]");
    return 1;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    AnsiConsole.MarkupLine("\n[yellow]Получен сигнал остановки (Ctrl+C). Завершаем текущие операции...[/]");
    cts.Cancel();
};

try
{
    var srcConnStr = config.Source.BuildConnectionString();
    var dstConnStr = config.Target.BuildConnectionString();

    var srcReader = MigrationProviderFactory.CreateSchemaReader(config.Source.EngineType);
    var dstReader = MigrationProviderFactory.CreateSchemaReader(config.Target.EngineType);

    DatabaseSchema schema = null!;

    // 3. Проверка подключений и чтение схемы со спиннером
    await AnsiConsole.Status()
        .Spinner(Spinner.Known.Ascii)
        .StartAsync("Проверяем соединения и читаем схему исходной БД...", async ctx =>
        {
            await dstReader.TestConnectionAsync(dstConnStr, cts.Token);
            ctx.Status($"Читаем метаданные из {config.Source.EngineType}...");
            schema = await srcReader.ReadSchemaAsync(srcConnStr, cts.Token);
        });

    // 4. Фильтрация таблиц по IncludeTables / ExcludeTables
    var selectedTables = FilterTables(schema.Tables, config.IncludeTables, config.ExcludeTables);

    // 5. Анализ программных объектов (Views, функции, процедуры, триггеры)
    var translator = MigrationProviderFactory.CreateTranslator(config.Source.EngineType, config.Target.EngineType);
    var convertedObjects = translator.ConvertBatch(schema.ProgrammableObjects, config.Options);

    var autoObjects = config.MigrateProgrammables
        ? convertedObjects.Where(o => o.IsSupportedForAutoDeploy).ToList()
        : new List<ConvertedProgrammableObject>();

    var manualObjects = config.MigrateProgrammables
        ? convertedObjects.Where(o => !o.IsSupportedForAutoDeploy).ToList()
        : convertedObjects;

    // 6. Вывод красивой сводной таблицы
    var summaryTable = new Table()
        .Border(TableBorder.Rounded)
        .AddColumn("Параметр")
        .AddColumn("Значение");

    summaryTable.AddRow("Направление", $"[cyan]{config.Source.EngineType}[/] -> [green]{config.Target.EngineType}[/]");
    summaryTable.AddRow("Таблиц к переносу", $"{selectedTables.Count} из {schema.Tables.Count}");
    summaryTable.AddRow("Режим данных", config.Options.SchemaOnly
        ? "[yellow]Только структура (DDL)[/]"
        : $"Структура + Данные (~{selectedTables.Sum(t => t.EstimatedRowCount):N0} строк)");
    summaryTable.AddRow("Потоков", config.Options.MaxParallelTables.ToString());
    summaryTable.AddRow("Авто-объектов (Views/Код)", autoObjects.Count.ToString());
    summaryTable.AddRow("Объектов в .SQL отчёт", manualObjects.Count.ToString());

    AnsiConsole.Write(summaryTable);
    AnsiConsole.WriteLine();

    // 7. Запуск миграции с живым ProgressBar
    MigrationResult result = null!;
    var engine = new MigrationEngine();

    await AnsiConsole.Progress()
        .AutoClear(false)
        .Columns(
            new TaskDescriptionColumn(),
            new ProgressBarColumn(),
            new PercentageColumn(),
            new SpinnerColumn())
        .StartAsync(async ctx =>
        {
            var task = ctx.AddTask("[green]Подготовка к миграции...[/]", maxValue: Math.Max(1, selectedTables.Count));

            var progress = new Progress<MigrationProgress>(p =>
            {
                task.Description = $"[cyan]{p.CurrentPhase}[/]: {Markup.Escape(p.Message)}";
                if (p.TotalTables > 0)
                {
                    task.MaxValue = p.TotalTables;
                    task.Value = p.CompletedTables;
                }
            });

            result = await engine.MigrateAsync(
                config.Source.EngineType,
                srcConnStr,
                config.Target.EngineType,
                dstConnStr,
                selectedTables,
                autoObjects,
                manualObjects,
                config.Options,
                progress,
                cts.Token);

            task.Value = task.MaxValue;
            task.Description = "[green]Миграция завершена![/]";
        });

    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine($"[green]Перенесено таблиц:[/] {result.TablesMigrated}");
    AnsiConsole.MarkupLine($"[green]Создано Views / функций / процедур:[/] {result.AutoObjectsDeployed}");

    // 8. Сохранение ручных объектов в .sql
    if (result.ManualReviewObjects.Count > 0)
    {
        var reportDir = Path.Combine(config.OutputReportDirectory, $"Report_{DateTime.Now:yyyyMMdd_HHmmss}");
        Directory.CreateDirectory(reportDir);

        var sqlPath = Path.GetFullPath(Path.Combine(reportDir, "manual_review_objects.sql"));
        var sqlText = translator.FormatSqlDocument(
            result.ManualReviewObjects,
            $"ОБЪЕКТЫ, ТРЕБУЮЩИЕ РУЧНОЙ АДАПТАЦИИ В {config.Target.EngineType}");

        await File.WriteAllTextAsync(sqlPath, sqlText);
        AnsiConsole.MarkupLine($"[yellow]Объектов для ручной проверки ({result.ManualReviewObjects.Count} шт.) сохранено в:[/]\n  [white]{sqlPath}[/]");
    }

    return 0;
}
catch (OperationCanceledException)
{
    AnsiConsole.MarkupLine("[yellow]Миграция отменена пользователем.[/]");
    return 2;
}
catch (Exception ex)
{
    AnsiConsole.MarkupLine($"[red]Критическая ошибка миграции:[/] {Markup.Escape(ex.Message)}");
    return 1;
}

static string GetConfigPathFromArgs(string[] args)
{
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (args[i] is "--config" or "-c")
            return args[i + 1];
    }
    return string.Empty;
}

static List<TableMetadata> FilterTables(List<TableMetadata> all, List<string> include, List<string> exclude)
{
    IEnumerable<TableMetadata> query = all;

    if (include.Count > 0)
    {
        var incSet = new HashSet<string>(include, StringComparer.OrdinalIgnoreCase);
        query = query.Where(t => incSet.Contains(t.TableName) || incSet.Contains(t.FullName));
    }

    if (exclude.Count > 0)
    {
        var excSet = new HashSet<string>(exclude, StringComparer.OrdinalIgnoreCase);
        query = query.Where(t => !excSet.Contains(t.TableName) && !excSet.Contains(t.FullName));
    }

    return query.ToList();
}
