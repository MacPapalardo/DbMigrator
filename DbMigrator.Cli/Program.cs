using DbMigrator.Core.Services;
using Spectre.Console;

var connectionString = "Server=localhost;Database=ТВОЯ_БАЗА;User Id=sa;Password=ТВОЙ_ПАРОЛЬ;TrustServerCertificate=True;";

var reader = new MsSqlSchemaReader(connectionString);

try
{
    var schema = await AnsiConsole.Status()
        .StartAsync("Читаем схему MS SQL...", async ctx => await reader.ReadSchemaAsync());

    var table = new Table().AddColumns("Схема", "Таблица", "Строк (прибл.)", "Колонок", "Индексов", "FK");

    foreach (var t in schema.Tables)
    {
        table.AddRow(
            t.SchemaName,
            t.TableName,
            t.EstimatedRowCount.ToString("N0"),
            t.Columns.Count.ToString(),
            t.Indexes.Count.ToString(),
            t.ForeignKeys.Count.ToString()
        );
    }

    AnsiConsole.Write(table);
    AnsiConsole.MarkupLine($"[green]Найдено программных объектов (Views/Procs/Triggers): {schema.ProgrammableObjects.Count}[/]");
}
catch (Exception ex)
{
    AnsiConsole.WriteException(ex);
}