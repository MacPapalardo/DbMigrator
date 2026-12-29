using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services;
using Npgsql;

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
        if (value != DatabaseEngineType.MsSql) SrcWindowsAuth = false;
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
        if (value != DatabaseEngineType.MsSql) DstWindowsAuth = false;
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

        if (SelectedSourceEngine != DatabaseEngineType.MsSql || SelectedTargetEngine != DatabaseEngineType.PostgreSql)
        {
            _main.StatusMessage = $"Направление {SelectedSourceEngine} -> {SelectedTargetEngine} в разработке. Сейчас поддерживается MsSql -> PostgreSql.";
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
        _main.StatusMessage = "Проверяем соединение с MS SQL и PostgreSQL...";

        try
        {
            SyncToSession();
            _main.Session.SaveProfiles();

            var msConnStr = _main.Session.SourceConnection.BuildConnectionString();
            var pgConnStr = _main.Session.TargetConnection.BuildConnectionString();

            await using (var pgConn = new NpgsqlConnection(pgConnStr))
            {
                await pgConn.OpenAsync();
            }

            _main.StatusMessage = "Подключения успешны! Читаем структуру MS SQL...";
            var reader = new MsSqlSchemaReader(msConnStr);
            var schema = await reader.ReadSchemaAsync();

            _main.Session.LoadedSchema = schema;
            _main.Session.SelectedTables = new List<TableMetadata>(schema.Tables);

            var converter = new ProgrammabilityConverter();
            _main.Session.AllConvertedObjects = converter.ConvertBatch(schema.ProgrammableObjects, _main.Session.Options);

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
}
