using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services;

namespace DbMigrator.Desktop.ViewModels.Steps;

public partial class Step1ConnectionsViewModel : ViewModelBase
{
    private readonly MainViewModel _main;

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
    private DatabaseEngineType _selectedSourceEngine;

    [ObservableProperty] private string _srcHost;
    [ObservableProperty] private int _srcPort;
    [ObservableProperty] private string _srcDatabase;
    [ObservableProperty] private string _srcServiceName;
    [ObservableProperty] private string _srcUsername;
    [ObservableProperty] private string _srcPassword;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSrcCredentialsVisible))]
    private bool _srcWindowsAuth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSrcFieldsMode))]
    private bool _srcUseRawString;

    [ObservableProperty] private string _srcRawConnectionString;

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
    private DatabaseEngineType _selectedTargetEngine;

    [ObservableProperty] private string _dstHost;
    [ObservableProperty] private int _dstPort;
    [ObservableProperty] private string _dstDatabase;
    [ObservableProperty] private string _dstServiceName;
    [ObservableProperty] private string _dstUsername;
    [ObservableProperty] private string _dstPassword;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDstCredentialsVisible))]
    private bool _dstWindowsAuth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDstFieldsMode))]
    private bool _dstUseRawString;

    [ObservableProperty] private string _dstRawConnectionString;

    public bool IsDstMsSql => SelectedTargetEngine == DatabaseEngineType.MsSql;
    public bool IsDstOracle => SelectedTargetEngine == DatabaseEngineType.Oracle;
    public bool IsDstStandardDb => !IsDstOracle;
    public bool IsDstCredentialsVisible => !IsDstMsSql || !DstWindowsAuth;
    public bool IsDstFieldsMode => !DstUseRawString;

    public bool IsNotBusy => !_main.IsBusy;

    public Step1ConnectionsViewModel(MainViewModel main)
    {
        _main = main;
        var src = _main.Session.SourceConnection;
        var dst = _main.Session.TargetConnection;

        _selectedSourceEngine = src.EngineType;
        _srcHost = src.Host;
        _srcPort = src.Port;
        _srcDatabase = src.Database;
        _srcServiceName = src.ServiceName;
        _srcUsername = src.Username;
        _srcPassword = src.Password;
        _srcWindowsAuth = src.UseWindowsAuth;
        _srcUseRawString = src.UseRawConnectionString;
        _srcRawConnectionString = src.RawConnectionString;

        _selectedTargetEngine = dst.EngineType;
        _dstHost = dst.Host;
        _dstPort = dst.Port;
        _dstDatabase = dst.Database;
        _dstServiceName = dst.ServiceName;
        _dstUsername = dst.Username;
        _dstPassword = dst.Password;
        _dstWindowsAuth = dst.UseWindowsAuth;
        _dstUseRawString = dst.UseRawConnectionString;
        _dstRawConnectionString = dst.RawConnectionString;
    }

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

        // Если в логине или базе висели дефолтные значения от другой СУБД — обновляем под выбранную
        if (SrcUsername is "sa" or "postgres" or "root" or "system" or "")
        {
            SrcUsername = value switch
            {
                DatabaseEngineType.MsSql => "sa",
                DatabaseEngineType.PostgreSql => "postgres",
                DatabaseEngineType.MySql => "root",
                DatabaseEngineType.Oracle => "system",
                _ => SrcUsername
            };
        }

        if (SrcDatabase is "postgres" or "master" or "mysql")
            SrcDatabase = value == DatabaseEngineType.PostgreSql ? "postgres" : "";

        if (value != DatabaseEngineType.MsSql) SrcWindowsAuth = false;

        SrcRawConnectionString = string.Empty;
        if (SrcUseRawString)
        {
            SyncToSession(includeRaw: false);
            SrcRawConnectionString = _main.Session.SourceConnection.BuildConnectionString();
        }

        _main.DirectionHeader = $"{SelectedSourceEngine}  ➔  {SelectedTargetEngine}";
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

        if (DstUsername is "sa" or "postgres" or "root" or "system" or "")
        {
            DstUsername = value switch
            {
                DatabaseEngineType.MsSql => "sa",
                DatabaseEngineType.PostgreSql => "postgres",
                DatabaseEngineType.MySql => "root",
                DatabaseEngineType.Oracle => "system",
                _ => DstUsername
            };
        }

        if (DstDatabase is "postgres" or "master" or "mysql")
            DstDatabase = value == DatabaseEngineType.PostgreSql ? "postgres" : "";

        if (value != DatabaseEngineType.MsSql) DstWindowsAuth = false;

        DstRawConnectionString = string.Empty;
        if (DstUseRawString)
        {
            SyncToSession(includeRaw: false);
            DstRawConnectionString = _main.Session.TargetConnection.BuildConnectionString();
        }

        _main.DirectionHeader = $"{SelectedSourceEngine}  ➔  {SelectedTargetEngine}";
    }

    partial void OnSrcUseRawStringChanged(bool value)
    {
        if (value && string.IsNullOrWhiteSpace(SrcRawConnectionString))
        {
            SyncToSession(includeRaw: false);
            SrcRawConnectionString = _main.Session.SourceConnection.BuildConnectionString();
        }
    }

    partial void OnDstUseRawStringChanged(bool value)
    {
        if (value && string.IsNullOrWhiteSpace(DstRawConnectionString))
        {
            SyncToSession(includeRaw: false);
            DstRawConnectionString = _main.Session.TargetConnection.BuildConnectionString();
        }
    }

    private void SyncToSession(bool includeRaw = true)
    {
        _main.Session.SourceConnection = new ConnectionSettings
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

        _main.Session.TargetConnection = new ConnectionSettings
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
    }

    [RelayCommand]
    private async Task ConnectAndLoadSchemaAsync()
    {
        if (_main.IsBusy) return;

        if (!MigrationProviderFactory.IsPairSupported(SelectedSourceEngine, SelectedTargetEngine))
        {
            _main.StatusMessage = $"Направление {SelectedSourceEngine} -> {SelectedTargetEngine} пока не поддерживается.";
            return;
        }

        if (!SrcUseRawString && string.IsNullOrWhiteSpace(SrcDatabase))
        {
            _main.StatusMessage = "Укажите имя исходной базы данных!";
            return;
        }

        if (!DstUseRawString && string.IsNullOrWhiteSpace(DstDatabase))
        {
            _main.StatusMessage = "Укажите имя целевой базы данных!";
            return;
        }

        _main.IsBusy = true;
        OnPropertyChanged(nameof(IsNotBusy));
        _main.StatusMessage = $"Проверяем соединение с {SelectedSourceEngine} и {SelectedTargetEngine}...";

        try
        {
            SyncToSession();
            _main.Session.SaveProfiles();

            var srcConnStr = _main.Session.SourceConnection.BuildConnectionString();
            var dstConnStr = _main.Session.TargetConnection.BuildConnectionString();

            var srcReader = MigrationProviderFactory.CreateSchemaReader(SelectedSourceEngine);
            var dstReader = MigrationProviderFactory.CreateSchemaReader(SelectedTargetEngine);

            await dstReader.TestConnectionAsync(dstConnStr);

            _main.StatusMessage = $"Подключения успешны! Читаем структуру {SelectedSourceEngine}...";
            var schema = await srcReader.ReadSchemaAsync(srcConnStr);

            _main.Session.LoadedSchema = schema;
            _main.Session.SelectedTables = new List<TableMetadata>(schema.Tables);

            var translator = MigrationProviderFactory.CreateTranslator(SelectedSourceEngine, SelectedTargetEngine);
            _main.Session.AllConvertedObjects = translator.ConvertBatch(schema.ProgrammableObjects, _main.Session.Options);

            _main.StatusMessage = "Соединение проверено, схема успешно загружена.";
            _main.NavigateToStep(2);
        }
        catch (Exception ex)
        {
            _main.StatusMessage = $"Ошибка подключения: {ex.Message}";
        }
        finally
        {
            _main.IsBusy = false;
            OnPropertyChanged(nameof(IsNotBusy));
        }
    }

    [RelayCommand]
    private void SwapConnections()
    {
        var tmpEngine = SelectedSourceEngine;
        var tmpHost = SrcHost;
        var tmpPort = SrcPort;
        var tmpDb = SrcDatabase;
        var tmpService = SrcServiceName;
        var tmpUser = SrcUsername;
        var tmpPass = SrcPassword;
        var tmpWinAuth = SrcWindowsAuth;
        var tmpUseRaw = SrcUseRawString;
        var tmpRawStr = SrcRawConnectionString;

        var dstEngine = SelectedTargetEngine;
        var dstHost = DstHost;
        var dstPort = DstPort;
        var dstDb = DstDatabase;
        var dstService = DstServiceName;
        var dstUser = DstUsername;
        var dstPass = DstPassword;
        var dstWinAuth = DstWindowsAuth;
        var dstUseRaw = DstUseRawString;
        var dstRawStr = DstRawConnectionString;

        // 1. Сначала меняем типы СУБД (они могут сбросить порты/логины)
        SelectedSourceEngine = dstEngine;
        SelectedTargetEngine = tmpEngine;

        // 2. Поверх возвращаем точные значения всех полей
        SrcHost = dstHost;
        SrcPort = dstPort;
        SrcDatabase = dstDb;
        SrcServiceName = dstService;
        SrcUsername = dstUser;
        SrcPassword = dstPass;
        SrcWindowsAuth = dstWinAuth;
        SrcUseRawString = dstUseRaw;
        SrcRawConnectionString = dstRawStr;

        DstHost = tmpHost;
        DstPort = tmpPort;
        DstDatabase = tmpDb;
        DstServiceName = tmpService;
        DstUsername = tmpUser;
        DstPassword = tmpPass;
        DstWindowsAuth = tmpWinAuth;
        DstUseRawString = tmpUseRaw;
        DstRawConnectionString = tmpRawStr;

        _main.DirectionHeader = $"{SelectedSourceEngine}  ➔  {SelectedTargetEngine}";
        _main.StatusMessage = "Параметры источника и приёмника поменялись местами.";
    }
}
