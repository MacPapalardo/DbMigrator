using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services;

namespace DbMigrator.Desktop.ViewModels.Steps;

public partial class TableSelectionItem : ObservableObject
{
    public TableMetadata Metadata { get; }

    [ObservableProperty]
    private bool _isSelected;

    public string SchemaName => Metadata.SchemaName;
    public string TableName => Metadata.TableName;
    public long EstimatedRowCount => Metadata.EstimatedRowCount;

    public TableSelectionItem(TableMetadata metadata, bool isSelected)
    {
        Metadata = metadata;
        _isSelected = isSelected;
    }
}

public partial class Step3TablesViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    private readonly List<TableSelectionItem> _allItems;

    [ObservableProperty] private string _tableSearchFilter = "";
    [ObservableProperty] private bool _schemaOnly;
    [ObservableProperty] private bool _useSnakeCase;
    [ObservableProperty] private bool _dropTablesIfExists;
    [ObservableProperty] private int _parallelThreads;
    [ObservableProperty] private TableSelectionItem? _selectedTableItem;
    [ObservableProperty] private string _selectedTableDdlPreview = "-- Выберите таблицу в списке";

    public ObservableCollection<TableSelectionItem> FilteredTables { get; } = new();

    public Step3TablesViewModel(MainViewModel main)
    {
        _main = main;
        var opts = _main.Session.Options;

        _schemaOnly = opts.SchemaOnly;
        _useSnakeCase = opts.ConvertIdentifiersToSnakeCase;
        _dropTablesIfExists = opts.DropTablesIfExists;
        _parallelThreads = opts.MaxParallelTables;

        var allTables = _main.Session.LoadedSchema?.Tables ?? new List<TableMetadata>();
        var selectedSet = new HashSet<TableMetadata>(_main.Session.SelectedTables);

        _allItems = allTables.Select(t =>
        {
            var item = new TableSelectionItem(t, selectedSet.Contains(t));
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TableSelectionItem.IsSelected))
                {
                    SyncSelectedTablesToSession();
                }
            };
            return item;
        }).ToList();

        ApplyFilter();
        if (FilteredTables.Count > 0)
        {
            SelectedTableItem = FilteredTables[0];
        }
    }

    partial void OnTableSearchFilterChanged(string value) => ApplyFilter();
    partial void OnSelectedTableItemChanged(TableSelectionItem? value) => UpdatePreview();

    partial void OnSchemaOnlyChanged(bool value) => SaveOptionsToSession();
    partial void OnUseSnakeCaseChanged(bool value)
    {
        SaveOptionsToSession();
        UpdatePreview();
    }
    partial void OnDropTablesIfExistsChanged(bool value)
    {
        SaveOptionsToSession();
        UpdatePreview();
    }
    partial void OnParallelThreadsChanged(int value) => SaveOptionsToSession();

    private void SaveOptionsToSession()
    {
        _main.Session.Options.SchemaOnly = SchemaOnly;
        _main.Session.Options.ConvertIdentifiersToSnakeCase = UseSnakeCase;
        _main.Session.Options.DropTablesIfExists = DropTablesIfExists;
        _main.Session.Options.MaxParallelTables = Math.Clamp(ParallelThreads, 1, 8);
    }

    private void SyncSelectedTablesToSession()
    {
        _main.Session.SelectedTables = _allItems
            .Where(i => i.IsSelected)
            .Select(i => i.Metadata)
            .ToList();
    }

    private void ApplyFilter()
    {
        FilteredTables.Clear();
        var query = string.IsNullOrWhiteSpace(TableSearchFilter)
            ? _allItems
            : _allItems.Where(t => t.TableName.Contains(TableSearchFilter, StringComparison.OrdinalIgnoreCase) ||
                                   t.SchemaName.Contains(TableSearchFilter, StringComparison.OrdinalIgnoreCase));

        foreach (var item in query)
        {
            FilteredTables.Add(item);
        }
    }

    private void UpdatePreview()
    {
        if (SelectedTableItem == null)
        {
            SelectedTableDdlPreview = "-- Выберите таблицу в списке";
            return;
        }

        var opts = _main.Session.Options;
        var targetEngine = _main.Session.TargetConnection.EngineType;
        var ddlGen = MigrationProviderFactory.CreateDdlGenerator(targetEngine);

        SelectedTableDdlPreview = ddlGen.GeneratePreDataScript(new[] { SelectedTableItem.Metadata }, opts)
                                  + "\n" +
                                  ddlGen.GeneratePostDataScript(new[] { SelectedTableItem.Metadata }, opts);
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
}
