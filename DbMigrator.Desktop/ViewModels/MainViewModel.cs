/*using System;
using System.Collections.Generic;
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
using Npgsql;

namespace DbMigrator.Desktop.ViewModels;

public partial class TableSelectionItem : ObservableObject
{
    public TableMetadata Metadata { get; }

    [ObservableProperty]
    private bool _isSelected = true;

    public string SchemaName => Metadata.SchemaName;
    public string TableName => Metadata.TableName;
    public long EstimatedRowCount => Metadata.EstimatedRowCount;
    public int ColumnsCount => Metadata.Columns.Count;
    public int IndexesCount => Metadata.Indexes.Count;

    public TableSelectionItem(TableMetadata metadata)
    {
        Metadata = metadata;
    }
}

public partial class ProgrammableSelectionItem : ObservableObject
{
    public ConvertedProgrammableObject Converted { get; set; }

    [ObservableProperty]
    private bool _isSelected;

    public string OriginalName => Converted.OriginalName;
    public string ObjectType => Converted.ObjectType;
    public bool CanAutoConvert => Converted.IsSupportedForAutoDeploy;
    public string StatusBadge => CanAutoConvert ? "Авто-перенос" : "Ручная правка (.sql)";
    public string StatusColor => CanAutoConvert ? "#2E7D32" : "#757575";
    public double ItemOpacity => CanAutoConvert ? 1.0 : 0.55;
    public string WarningText => Converted.WarningMessage ?? "Полностью готово к автоматическому созданию в PostgreSQL.";

    public ProgrammableSelectionItem(ConvertedProgrammableObject converted)
    {
        Converted = converted;
        _isSelected = converted.IsSupportedForAutoDeploy;
    }
}

public partial class MainViewModel : ViewModelBase
{
    private readonly PostgresDdlGenerator _ddlGenerator = new();
    private readonly ProgrammabilityConverter _progConverter = new();
    private readonly MigrationEngine _migrationEngine = new();
    private CancellationTokenSource? _cts;

    private List<TableSelectionItem> _allTables = new();
    private List<ProgrammableObject> _rawProgrammableObjects = new();
    private string? _lastExportDirectory;

    // --- Навигация по шагам (1..5) ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStep1))]
    [NotifyPropertyChangedFor(nameof(IsStep2))]
    [NotifyPropertyChangedFor(nameof(IsStep3))]
    [NotifyPropertyChangedFor(nameof(IsStep4))]
    [NotifyPropertyChangedFor(nameof(IsStep5))]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanGoNext))]
    [NotifyPropertyChangedFor(nameof(StepTitle))]
    private int _currentStep = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanStartMigration))]
    private bool _isMigrationCompleted;

    public bool IsStep1 => CurrentStep == 1;
    public bool IsStep2 => CurrentStep == 2;
    public bool IsStep3 => CurrentStep == 3;
    public bool IsStep4 => CurrentStep == 4;
    public bool IsStep5 => CurrentStep == 5;

    // Нельзя вернуться назад, если идет процесс ИЛИ миграция уже завершена
    public bool CanGoBack => CurrentStep > 1 && !IsBusy && !IsMigrationCompleted;
    public bool CanGoNext => CurrentStep is >= 2 and <= 4 && !IsBusy;
    public bool CanStartMigration => !IsBusy && !IsMigrationCompleted;

    public string StepTitle => CurrentStep switch
    {
        1 => "Шаг 1 из 5: Настройка подключений к базам данных",
        2 => "Шаг 2 из 5: Проверка соединений и обзор структуры исходной БД",
        3 => "Шаг 3 из 5: Выбор таблиц и параметров переноса данных",
        4 => "Шаг 4 из 5: Views, хранимые процедуры и триггеры",
        5 => "Шаг 5 из 5: Сводка параметров и запуск миграции",
        _ => ""
    };

    // --- Шаг 1: Адаптивные параметры подключений ---
    public List<DatabaseEngineType> AvailableEngines { get; } = new()
    {
        DatabaseEngineType.MsSql,
        DatabaseEngineType.PostgreSql,
        DatabaseEngineType.Oracle,
        DatabaseEngineType.MySql
    };

    // Источник
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSrcMsSql))]
    [NotifyPropertyChangedFor(nameof(IsSrcOracle))]
    [NotifyPropertyChangedFor(nameof(IsSrcStandardDb))]
    [NotifyPropertyChangedFor(nameof(IsSrcCredentialsVisible))]
    [NotifyPropertyChangedFor(nameof(DirectionHeader))]
    private DatabaseEngineType _selectedSourceEngine = DatabaseEngineType.MsSql;

    [ObservableProperty] private string _srcHost = "localhost";
    [ObservableProperty] private int _srcPort = 1433;
    [ObservableProperty] private string _srcDatabase = "";
    [ObservableProperty] private string _srcServiceName = "ORCL";
    [ObservableProperty] private string _srcUsername = "sa";
    [ObservableProperty] private string _srcPassword = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSrcCredentialsVisible))]
    private bool _srcWindowsAuth = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSrcFieldsMode))]
    private bool _srcUseRawString;

    [ObservableProperty] private string _srcRawConnectionString = "";

    public bool IsSrcMsSql => SelectedSourceEngine == DatabaseEngineType.MsSql;
    public bool IsSrcOracle => SelectedSourceEngine == DatabaseEngineType.Oracle;
    public bool IsSrcStandardDb => !IsSrcOracle;
    public bool IsSrcCredentialsVisible => !IsSrcMsSql || !SrcWindowsAuth;
    public bool IsSrcFieldsMode => !SrcUseRawString;

    // Приемник
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDstMsSql))]
    [NotifyPropertyChangedFor(nameof(IsDstOracle))]
    [NotifyPropertyChangedFor(nameof(IsDstStandardDb))]
    [NotifyPropertyChangedFor(nameof(IsDstCredentialsVisible))]
    [NotifyPropertyChangedFor(nameof(DirectionHeader))]
    private DatabaseEngineType _selectedTargetEngine = DatabaseEngineType.PostgreSql;

    [ObservableProperty] private string _dstHost = "localhost";
    [ObservableProperty] private int _dstPort = 5432;
    [ObservableProperty] private string _dstDatabase = "postgres";
    [ObservableProperty] private string _dstServiceName = "ORCL";
    [ObservableProperty] private string _dstUsername = "postgres";
    [ObservableProperty] private string _dstPassword = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDstCredentialsVisible))]
    private bool _dstWindowsAuth = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDstFieldsMode))]
    private bool _dstUseRawString;

    [ObservableProperty] private string _dstRawConnectionString = "";

    public bool IsDstMsSql => SelectedTargetEngine == DatabaseEngineType.MsSql;
    public bool IsDstOracle => SelectedTargetEngine == DatabaseEngineType.Oracle;
    public bool IsDstStandardDb => !IsDstOracle;
    public bool IsDstCredentialsVisible => !IsDstMsSql || !DstWindowsAuth;
    public bool IsDstFieldsMode => !DstUseRawString;

    public string DirectionHeader => $"{SelectedSourceEngine}  ➔  {SelectedTargetEngine}";

    partial void OnSelectedSourceEngineChanged(DatabaseEngineType value)
    {
        SrcPort = value switch
        {
            DatabaseEngineType.MsSql => 1433,
            DatabaseEngineType.PostgreSql => 5432,
            DatabaseEngineType.Oracle => 1521,
            DatabaseEngineType.MySql => 3306,
            _ => 1433
        };
        if (value != DatabaseEngineType.MsSql) SrcWindowsAuth = false;
    }

    partial void OnSelectedTargetEngineChanged(DatabaseEngineType value)
    {
        DstPort = value switch
        {
            DatabaseEngineType.MsSql => 1433,
            DatabaseEngineType.PostgreSql => 5432,
            DatabaseEngineType.Oracle => 1521,
            DatabaseEngineType.MySql => 3306,
            _ => 5432
        };
        if (value != DatabaseEngineType.MsSql) DstWindowsAuth = false;
    }

    partial void OnSrcUseRawStringChanged(bool value)
    {
        if (value && string.IsNullOrWhiteSpace(SrcRawConnectionString))
        {
            SrcRawConnectionString = BuildSourceSettings(false).BuildConnectionString();
        }
    }

    partial void OnDstUseRawStringChanged(bool value)
    {
        if (value && string.IsNullOrWhiteSpace(DstRawConnectionString))
        {
            DstRawConnectionString = BuildTargetSettings(false).BuildConnectionString();
        }
    }

    // --- Шаг 2: Сводка схемы ---
    [ObservableProperty] private string _connectionSummaryText = "";
    [ObservableProperty] private int _totalTablesCount;
    [ObservableProperty] private long _totalRowsEstimate;
    [ObservableProperty] private int _viewsCount;
    [ObservableProperty] private int _proceduresCount;
    [ObservableProperty] private int _triggersCount;

    // --- Шаг 3: Таблицы и опции ---
    [ObservableProperty] private string _tableSearchFilter = "";
    [ObservableProperty] private bool _schemaOnly = false;
    [ObservableProperty] private bool _useSnakeCase = true;
    [ObservableProperty] private bool _dropTablesIfExists = true;
    [ObservableProperty] private int _parallelThreads = 2;
    [ObservableProperty] private TableSelectionItem? _selectedTableItem;
    [ObservableProperty] private string _selectedTableDdlPreview = "";

    public ObservableCollection<TableSelectionItem> FilteredTables { get; } = new();

    // --- Шаг 4: Программные объекты ---
    [ObservableProperty] private ProgrammableSelectionItem? _selectedProgrammableItem;
    [ObservableProperty] private string _selectedProgrammableSqlPreview = "";

    public ObservableCollection<ProgrammableSelectionItem> ProgrammableItems { get; } = new();

    // --- Шаг 5: Сводка и запуск ---
    [ObservableProperty] private string _finalSummaryText = "";
    [ObservableProperty] private int _progressPercent;
    [ObservableProperty] private bool _hasExportedManualSql;
    public ObservableCollection<string> MigrationLogs { get; } = new();
    // --- Общее состояние ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanGoNext))]
    [NotifyPropertyChangedFor(nameof(CanStartMigration))]
    private bool _isBusy;
    [ObservableProperty]
    private string _statusMessage = "Заполните параметры подключения к базам данных.";
    partial void OnTableSearchFilterChanged(string value) => ApplyTableFilter();
    partial void OnSelectedTableItemChanged(TableSelectionItem? value) => UpdateTableDdlPreview();
    partial void OnSelectedProgrammableItemChanged(ProgrammableSelectionItem? value)
    {
        SelectedProgrammableSqlPreview = value?.Converted.PostgresSql ?? "-- Выберите объект слева для просмотра сгенерированного кода";
    }
    partial void OnUseSnakeCaseChanged(bool value)
    {
        UpdateTableDdlPreview();
        RebuildProgrammableObjects();
    }
    partial void OnDropTablesIfExistsChanged(bool value) => UpdateTableDdlPreview();
    private ConnectionSettings BuildSourceSettings(bool includeRaw = true) => new()
    {
        EngineType = SelectedSourceEngine,
        Host = SrcHost,
        Port = SrcPort,
        Database = SrcDatabase,
        ServiceName = SrcServiceName,
        Username = SrcUsername,
        Password = SrcPassword,
        UseWindowsAuth = SrcWindowsAuth,
        UseRawConnectionString = includeRaw && SrcUseRawString,
        RawConnectionString = SrcRawConnectionString
    };
    private ConnectionSettings BuildTargetSettings(bool includeRaw = true) => new()
    {
        EngineType = SelectedTargetEngine,
        Host = DstHost,
        Port = DstPort,
        Database = DstDatabase,
        ServiceName = DstServiceName,
        Username = DstUsername,
        Password = DstPassword,
        UseWindowsAuth = DstWindowsAuth,
        UseRawConnectionString = includeRaw && DstUseRawString,
        RawConnectionString = DstRawConnectionString
    };
    private MigrationOptions BuildOptions() => new()
    {
        ConvertIdentifiersToSnakeCase = UseSnakeCase,
        DropTablesIfExists = DropTablesIfExists,
        SchemaOnly = SchemaOnly,
        MaxParallelTables = Math.Clamp(ParallelThreads, 1, 8)
    };
    [RelayCommand]
    private async Task ConnectAndLoadSchemaAsync()
    {
        if (IsBusy) return;
        if (SelectedSourceEngine != DatabaseEngineType.MsSql || SelectedTargetEngine != DatabaseEngineType.PostgreSql)
        {
            StatusMessage = $"Направление {SelectedSourceEngine} -> {SelectedTargetEngine} в разработке. Сейчас поддерживается MsSql -> PostgreSql.";
            return;
        }
        if (!SrcUseRawString && string.IsNullOrWhiteSpace(SrcDatabase))
        {
            StatusMessage = "Укажите имя исходной базы данных!";
            return;
        }
        if (!DstUseRawString && string.IsNullOrWhiteSpace(DstDatabase))
        {
            StatusMessage = "Укажите имя целевой базы данных!";
            return;
        }
        IsBusy = true;
        StatusMessage = "Проверяем соединение с MS SQL и PostgreSQL...";
        try
        {
            var msConnStr = BuildSourceSettings().BuildConnectionString();
            var pgConnStr = BuildTargetSettings().BuildConnectionString();
            await using (var pgConn = new NpgsqlConnection(pgConnStr))
            {
                await pgConn.OpenAsync();
            }
            StatusMessage = "Подключения успешны! Читаем структуру MS SQL...";
            var reader = new MsSqlSchemaReader(msConnStr);
            var schema = await reader.ReadSchemaAsync();
            _allTables = schema.Tables.Select(t => new TableSelectionItem(t)).ToList();
            _rawProgrammableObjects = schema.ProgrammableObjects;
            TotalTablesCount = _allTables.Count;
            TotalRowsEstimate = _allTables.Sum(t => t.EstimatedRowCount);
            ViewsCount = _rawProgrammableObjects.Count(o => o.ObjectType.Contains("VIEW", StringComparison.OrdinalIgnoreCase));
            ProceduresCount = _rawProgrammableObjects.Count(o => o.ObjectType.Contains("PROCEDURE", StringComparison.OrdinalIgnoreCase));
            TriggersCount = _rawProgrammableObjects.Count(o => o.ObjectType.Contains("TRIGGER", StringComparison.OrdinalIgnoreCase));
            var srcLabel = SrcUseRawString ? "Custom Connection String" : $"{SrcHost} / {SrcDatabase}";
            var dstLabel = DstUseRawString ? "Custom Connection String" : $"{DstHost}:{DstPort} / {DstDatabase}";
            ConnectionSummaryText = $"Источник: {SelectedSourceEngine} ({srcLabel})  --->  Приемник: {SelectedTargetEngine} ({dstLabel})";
            ApplyTableFilter();
            RebuildProgrammableObjects();
            if (FilteredTables.Count > 0) SelectedTableItem = FilteredTables[0];
            if (ProgrammableItems.Count > 0) SelectedProgrammableItem = ProgrammableItems[0];
            IsMigrationCompleted = false;
            CurrentStep = 2;
            StatusMessage = "Соединение проверено, схема успешно загружена.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка подключения: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
    [RelayCommand]
    private void GoNext()
    {
        if (CurrentStep < 5)
        {
            CurrentStep++;
            if (CurrentStep == 5)
            {
                PrepareFinalSummary();
            }
        }
    }
    [RelayCommand]
    private void GoBack()
    {
        if (CanGoBack)
        {
            CurrentStep--;
        }
    }
    [RelayCommand]
    private void ResetToStart()
    {
        IsMigrationCompleted = false;
        ProgressPercent = 0;
        HasExportedManualSql = false;
        MigrationLogs.Clear();
        _allTables.Clear();
        FilteredTables.Clear();
        ProgrammableItems.Clear();
        CurrentStep = 1;
        StatusMessage = "Готово к настройке новой миграции.";
    }
    [RelayCommand]
    private void SelectAllTables()
    {
        foreach (var t in FilteredTables) t.IsSelected = true;
    }
    [RelayCommand]
    private void DeselectAllTables()
    {
        foreach (var t in FilteredTables) t.IsSelected = false;
    }
    [RelayCommand]
    private void SelectAllAutoProgrammables()
    {
        foreach (var p in ProgrammableItems.Where(x => x.CanAutoConvert)) p.IsSelected = true;
    }
    [RelayCommand]
    private void DeselectAllProgrammables()
    {
        foreach (var p in ProgrammableItems) p.IsSelected = false;
    }
    private void ApplyTableFilter()
    {
        FilteredTables.Clear();
        var query = string.IsNullOrWhiteSpace(TableSearchFilter)
        ? _allTables
        : _allTables.Where(t => t.TableName.Contains(TableSearchFilter, StringComparison.OrdinalIgnoreCase) ||
        t.SchemaName.Contains(TableSearchFilter, StringComparison.OrdinalIgnoreCase));
        foreach (var item in query) FilteredTables.Add(item);
    }
    private void UpdateTableDdlPreview()
    {
        if (SelectedTableItem == null)
        {
            SelectedTableDdlPreview = "-- Выберите таблицу в списке";
            return;
        }
        var opts = BuildOptions();
        SelectedTableDdlPreview = _ddlGenerator.GeneratePreDataScript(new[] { SelectedTableItem.Metadata }, opts)

        + "\n" +
        _ddlGenerator.GeneratePostDataScript(new[] { SelectedTableItem.Metadata }, opts);
    }
    private void RebuildProgrammableObjects()
    {
        ProgrammableItems.Clear();
        var converted = _progConverter.ConvertBatch(_rawProgrammableObjects, BuildOptions());
        foreach (var item in converted)
        {
            ProgrammableItems.Add(new ProgrammableSelectionItem(item));
        }
    }
    private void PrepareFinalSummary()
    {
        var selectedTables = _allTables.Where(t => t.IsSelected).ToList();
        var autoObjs = ProgrammableItems.Where(p => p.CanAutoConvert && p.IsSelected).ToList();
        var manualObjs = ProgrammableItems.Where(p => !p.CanAutoConvert || !p.IsSelected).ToList();
        FinalSummaryText =
        $"• Направление: {SelectedSourceEngine} ➔ {SelectedTargetEngine}\n" +
        $"• Выбрано таблиц: {selectedTables.Count} из {_allTables.Count}\n" +
        $"• Режим переноса: {(SchemaOnly ? "ТОЛЬКО СТРУКТУРА (без копирования строк)" : $"Структура + Данные (прибл. {selectedTables.Sum(t => t.EstimatedRowCount):N0} строк)")}\n" +
        $"• Регистр идентификаторов: {(UseSnakeCase ? "Приводить к snake_case" : "Сохранять исходный регистр")}\n" +
        $"• Пересоздание таблиц: {(DropTablesIfExists ? "Да (DROP TABLE IF EXISTS)" : "Нет")}\n" +
        $"• Параллельных потоков: {ParallelThreads}\n" +
        $"• Views / Процедуры / Триггеры (автоперенос): {autoObjs.Count}\n" +
        $"• Объектов для выгрузки в .SQL (ручная проверка): {manualObjs.Count}";
    }
    [RelayCommand]
    private async Task StartMigrationAsync()
    {
        if (!CanStartMigration) return;
        var selectedTables = _allTables.Where(t => t.IsSelected).Select(t => t.Metadata).ToList();
        var autoObjects = ProgrammableItems.Where(p => p.CanAutoConvert && p.IsSelected).Select(p => p.Converted).ToList();
        var manualObjects = ProgrammableItems.Where(p => !p.CanAutoConvert || !p.IsSelected).Select(p => p.Converted).ToList();
        if (selectedTables.Count == 0 && autoObjects.Count == 0 && manualObjects.Count == 0)
        {
            StatusMessage = "Не выбрано ни одного объекта для переноса!";
            return;
        }
        IsBusy = true;
        ProgressPercent = 0;
        HasExportedManualSql = false;
        MigrationLogs.Clear();
        _cts = new CancellationTokenSource();
        var progress = new Progress<MigrationProgress>(p =>
        {
            StatusMessage = $"[{p.CurrentPhase}] {p.Message}";
            if (p.TotalTables > 0)
            {
                ProgressPercent = (int)((double)p.CompletedTables / p.TotalTables * 100);
            }
        });
        try
        {
            var result = await _migrationEngine.MigrateAsync(
            BuildSourceSettings().BuildConnectionString(),
            BuildTargetSettings().BuildConnectionString(),
            selectedTables,
            autoObjects,
            manualObjects,
            BuildOptions(),
            progress,
            _cts.Token);
            foreach (var log in result.Logs)
            {
                MigrationLogs.Add(log);
            }
            if (result.ManualReviewObjects.Count > 0)
            {
                _lastExportDirectory = Path.Combine(AppContext.BaseDirectory, $"MigrationReport{DateTime.Now:yyyyMMdd_HHmmss}");
                Directory.CreateDirectory(_lastExportDirectory);
                var sqlFile = Path.Combine(_lastExportDirectory, "manual_review_objects.sql");
                var content = _progConverter.FormatSqlDocument(
                result.ManualReviewObjects,
                "ОБЪЕКТЫ, ТРЕБУЮЩИЕ РУЧНОЙ АДАПТАЦИИ В POSTGRESQL");
                await File.WriteAllTextAsync(sqlFile, content);
                HasExportedManualSql = true;
                MigrationLogs.Add($"Сохранен файл для ручной проверки ({result.ManualReviewObjects.Count} шт.): {sqlFile}");
            }
            ProgressPercent = 100;
            IsMigrationCompleted = true;
            StatusMessage = $"Готово! Таблиц: {result.TablesMigrated}, Авто-объектов: {result.AutoObjectsDeployed}, В .SQL файле: {result.ManualReviewObjects.Count}.";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Миграция остановлена пользователем.";
            MigrationLogs.Add("Операция прервана.");
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка миграции: {ex.Message}";
            MigrationLogs.Add($"КРИТИЧЕСКАЯ ОШИБКА: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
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
}*/

using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DbMigrator.Desktop.Models;
using DbMigrator.Desktop.ViewModels.Steps;

namespace DbMigrator.Desktop.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    public MigrationSession Session { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStep1))]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanGoNext))]
    [NotifyPropertyChangedFor(nameof(IsNextVisible))]
    [NotifyPropertyChangedFor(nameof(IsFinishVisible))]
    [NotifyPropertyChangedFor(nameof(StepTitle))]
    private int _currentStep = 1;

    [ObservableProperty]
    private ViewModelBase _currentPage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanGoNext))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(IsNextVisible))]
    [NotifyPropertyChangedFor(nameof(IsFinishVisible))]
    private bool _isMigrationCompleted;

    [ObservableProperty]
    private string _statusMessage = "Заполните параметры подключения к базам данных.";

    [ObservableProperty]
    private string _directionHeader = "MsSql  ➔  PostgreSql";

    public bool IsStep1 => CurrentStep == 1;
    public bool CanGoBack => CurrentStep > 1 && !IsBusy && !IsMigrationCompleted;
    public bool CanGoNext => CurrentStep is >= 2 and <= 4 && !IsBusy;

    // Кнопка "Далее" видна до шага 5 или пока миграция не завершена
    public bool IsNextVisible => !IsFinishVisible;
    // Кнопка "Завершить" появляется на 5 шаге после завершения миграции
    public bool IsFinishVisible => CurrentStep == 5 && IsMigrationCompleted;

    public string StepTitle => CurrentStep switch
    {
        1 => "Шаг 1 из 5: Настройка подключений",
        2 => "Шаг 2 из 5: Обзор структуры исходной БД",
        3 => "Шаг 3 из 5: Выбор таблиц и параметров",
        4 => "Шаг 4 из 5: Views, процедуры и триггеры",
        5 => "Шаг 5 из 5: Сводка и запуск миграции",
        _ => ""
    };

    public MainViewModel()
    {
        _currentPage = new Step1ConnectionsViewModel(this);
    }

    public void NavigateToStep(int step)
    {
        CurrentStep = step;
        DirectionHeader = $"{Session.SourceConnection.EngineType}  ➔  {Session.TargetConnection.EngineType}";

        CurrentPage = step switch
        {
            1 => new Step1ConnectionsViewModel(this),
            2 => new Step2OverviewViewModel(this),
            3 => new Step3TablesViewModel(this),
            4 => new Step4ProgrammablesViewModel(this),
            5 => new Step5ExecutionViewModel(this),
            _ => CurrentPage
        };
    }

    [RelayCommand]
    private void GoNext()
    {
        if (CanGoNext && CurrentStep < 5)
        {
            NavigateToStep(CurrentStep + 1);
        }
    }

    [RelayCommand]
    private void GoBack()
    {
        if (CanGoBack && CurrentStep > 1)
        {
            NavigateToStep(CurrentStep - 1);
        }
    }

    [RelayCommand]
    private void FinishAndClose()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
    }

    public void ResetWizard()
    {
        IsMigrationCompleted = false;
        Session.LoadedSchema = null;
        Session.SelectedTables.Clear();
        Session.AllConvertedObjects.Clear();
        Session.SelectedAutoObjects.Clear();
        Session.ManualObjects.Clear();
        NavigateToStep(1);
        StatusMessage = "Готово к настройке новой миграции.";
    }
}

