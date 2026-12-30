using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services;

namespace DbMigrator.Desktop.ViewModels.Steps;

public partial class Step5ExecutionViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    private readonly MigrationEngine _migrationEngine = new();
    private CancellationTokenSource? _cts;
    private string? _lastExportDirectory;

    [ObservableProperty] private string _finalSummaryText = "";
    [ObservableProperty] private int _progressPercent;
    [ObservableProperty] private bool _hasExportedManualSql;

    public bool CanStartMigration => !_main.IsBusy && !_main.IsMigrationCompleted;
    public bool IsBusy => _main.IsBusy;
    public bool IsMigrationCompleted => _main.IsMigrationCompleted;

    public ObservableCollection<string> MigrationLogs { get; } = new();

    public Step5ExecutionViewModel(MainViewModel main)
    {
        _main = main;
        BuildSummary();
    }

    private void BuildSummary()
    {
        var session = _main.Session;
        var opts = session.Options;
        var totalTables = session.LoadedSchema?.Tables.Count ?? 0;

        FinalSummaryText =
            $"• Направление: {session.SourceConnection.EngineType}  ➔  {session.TargetConnection.EngineType}\n" +
            $"• Выбрано таблиц: {session.SelectedTables.Count} из {totalTables}\n" +
            $"• Режим переноса: {(opts.SchemaOnly ? "ТОЛЬКО СТРУКТУРА (без копирования строк)" : $"Структура + Данные (прибл. {session.SelectedTables.Sum(t => t.EstimatedRowCount):N0} строк)")}\n" +
            $"• Преобразование регистра: {(opts.ConvertIdentifiersToSnakeCase ? "Включено (snake_case / PascalCase)" : "Сохранять исходный регистр")}\n" +
            $"• Пересоздание таблиц: {(opts.DropTablesIfExists ? "Да (DROP TABLE IF EXISTS)" : "Нет")}\n" +
            $"• Параллельных потоков: {opts.MaxParallelTables}\n" +
            $"• Views / Процедуры / Функции (автоперенос): {session.SelectedAutoObjects.Count}\n" +
            $"• Объектов для выгрузки в .SQL (ручная проверка): {session.ManualObjects.Count}";
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(CanStartMigration));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsMigrationCompleted));
    }

    [RelayCommand]
    private async Task StartMigrationAsync()
    {
        if (!CanStartMigration) return;

        var session = _main.Session;
        if (session.SelectedTables.Count == 0 && session.SelectedAutoObjects.Count == 0 && session.ManualObjects.Count == 0)
        {
            _main.StatusMessage = "Не выбрано ни одного объекта для переноса!";
            return;
        }

        _main.IsBusy = true;
        ProgressPercent = 0;
        HasExportedManualSql = false;
        MigrationLogs.Clear();
        NotifyStateChanged();

        _cts = new CancellationTokenSource();

        var progress = new Progress<MigrationProgress>(p =>
        {
            _main.StatusMessage = $"[{p.CurrentPhase}] {p.Message}";
            if (p.TotalTables > 0)
            {
                ProgressPercent = (int)((double)p.CompletedTables / p.TotalTables * 100);
            }
        });

        try
        {
            var srcEngine = session.SourceConnection.EngineType;
            var dstEngine = session.TargetConnection.EngineType;

            var result = await _migrationEngine.MigrateAsync(
                srcEngine,
                session.SourceConnection.BuildConnectionString(),
                dstEngine,
                session.TargetConnection.BuildConnectionString(),
                session.SelectedTables,
                session.SelectedAutoObjects,
                session.ManualObjects,
                session.Options,
                progress,
                _cts.Token);

            foreach (var log in result.Logs)
            {
                MigrationLogs.Add(log);
            }

            if (result.ManualReviewObjects.Count > 0)
            {
                _lastExportDirectory = Path.Combine(AppContext.BaseDirectory, $"MigrationReport_{DateTime.Now:yyyyMMdd_HHmmss}");
                Directory.CreateDirectory(_lastExportDirectory);

                var translator = MigrationProviderFactory.CreateTranslator(srcEngine, dstEngine);
                var sqlFile = Path.Combine(_lastExportDirectory, "manual_review_objects.sql");
                var content = translator.FormatSqlDocument(
                    result.ManualReviewObjects,
                    $"ОБЪЕКТЫ, ТРЕБУЮЩИЕ РУЧНОЙ АДАПТАЦИИ В {dstEngine}");

                await File.WriteAllTextAsync(sqlFile, content);
                HasExportedManualSql = true;
                MigrationLogs.Add($"Сохранен файл для ручной проверки ({result.ManualReviewObjects.Count} шт.): {sqlFile}");
            }

            ProgressPercent = 100;
            _main.IsMigrationCompleted = true;
            _main.StatusMessage = $"Готово! Таблиц: {result.TablesMigrated}, Авто-объектов: {result.AutoObjectsDeployed}, В .SQL файле: {result.ManualReviewObjects.Count}.";
        }
        catch (OperationCanceledException)
        {
            _main.StatusMessage = "Миграция остановлена пользователем.";
            MigrationLogs.Add("Операция прервана.");
        }
        catch (Exception ex)
        {
            _main.StatusMessage = $"Ошибка миграции: {ex.Message}";
            MigrationLogs.Add($"КРИТИЧЕСКАЯ ОШИБКА: {ex.Message}");
        }
        finally
        {
            _main.IsBusy = false;
            _cts?.Dispose();
            _cts = null;
            NotifyStateChanged();
        }
    }

    [RelayCommand]
    private void CancelMigration() => _cts?.Cancel();

    [RelayCommand]
    private void OpenExportFolder()
    {
        if (!string.IsNullOrEmpty(_lastExportDirectory) && Directory.Exists(_lastExportDirectory))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _lastExportDirectory,
                UseShellExecute = true
            });
        }
    }

    [RelayCommand]
    private void ResetToStart() => _main.ResetWizard();
}
