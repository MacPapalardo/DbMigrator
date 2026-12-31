using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services;
using DbMigrator.Core.Services.Postgres;

namespace DbMigrator.Desktop.ViewModels.Steps;

public partial class ProgrammableSelectionItem : ObservableObject
{
    public ConvertedProgrammableObject Converted { get; }

    [ObservableProperty]
    private bool _isSelected;

    public string OriginalName => Converted.OriginalName;
    public string ObjectType => Converted.ObjectType;
    public bool CanAutoConvert => Converted.IsSupportedForAutoDeploy;
    public string StatusBadge => CanAutoConvert ? "Авто-перенос" : "Ручная правка (.sql)";
    public string StatusColor => CanAutoConvert ? "#2E7D32" : "#757575";
    public double ItemOpacity => CanAutoConvert ? 1.0 : 0.55;
    public string WarningText => Converted.WarningMessage ?? "Полностью готово к автоматическому созданию в целевой БД.";

    public ProgrammableSelectionItem(ConvertedProgrammableObject converted, bool isSelected)
    {
        Converted = converted;
        _isSelected = isSelected;
    }
}

public partial class Step4ProgrammablesViewModel : ViewModelBase
{
    private readonly MainViewModel _main;

    [ObservableProperty] private ProgrammableSelectionItem? _selectedProgrammableItem;
    [ObservableProperty] private string _selectedProgrammableSqlPreview = "-- Выберите объект слева для просмотра кода";

    public ObservableCollection<ProgrammableSelectionItem> ProgrammableItems { get; } = new();

    public Step4ProgrammablesViewModel(MainViewModel main)
    {
        _main = main;

        var translator = MigrationProviderFactory.CreateTranslator(
            _main.Session.SourceConnection.EngineType,
            _main.Session.TargetConnection.EngineType);

        var rawObjects = _main.Session.LoadedSchema?.ProgrammableObjects ?? new List<ProgrammableObject>();
        var converted = translator.ConvertBatch(rawObjects, _main.Session.Options);
        _main.Session.AllConvertedObjects = converted;

        foreach (var obj in converted)
        {
            var item = new ProgrammableSelectionItem(obj, obj.IsSupportedForAutoDeploy);
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ProgrammableSelectionItem.IsSelected))
                {
                    SyncToSession();
                }
            };
            ProgrammableItems.Add(item);
        }

        SyncToSession();

        if (ProgrammableItems.Count > 0)
        {
            SelectedProgrammableItem = ProgrammableItems[0];
        }
    }

    partial void OnSelectedProgrammableItemChanged(ProgrammableSelectionItem? value)
    {
        SelectedProgrammableSqlPreview = value?.Converted.PostgresSql ?? "-- Выберите объект слева для просмотра кода";
    }

    private void SyncToSession()
    {
        _main.Session.SelectedAutoObjects = ProgrammableItems
            .Where(p => p.CanAutoConvert && p.IsSelected)
            .Select(p => p.Converted)
            .ToList();

        _main.Session.ManualObjects = ProgrammableItems
            .Where(p => !p.CanAutoConvert || !p.IsSelected)
            .Select(p => p.Converted)
            .ToList();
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
}
