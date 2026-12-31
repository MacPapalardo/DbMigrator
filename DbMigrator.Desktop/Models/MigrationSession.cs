using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.Postgres;

namespace DbMigrator.Desktop.Models;

public class SavedProfilesData
{
    public ConnectionSettings Source { get; set; } = new() { EngineType = DatabaseEngineType.MsSql, Host = "localhost", Port = 1433, Username = "sa", UseWindowsAuth = true };
    public ConnectionSettings Target { get; set; } = new() { EngineType = DatabaseEngineType.PostgreSql, Host = "localhost", Port = 5432, Database = "postgres", Username = "postgres" };
}

public class MigrationSession
{
    private static readonly string ConfigPath = Path.Combine(AppContext.BaseDirectory, "connection_profiles.json");

    public ConnectionSettings SourceConnection { get; set; } = new() { EngineType = DatabaseEngineType.MsSql, Host = "localhost", Port = 1433, Username = "sa", UseWindowsAuth = true };
    public ConnectionSettings TargetConnection { get; set; } = new() { EngineType = DatabaseEngineType.PostgreSql, Host = "localhost", Port = 5432, Database = "postgres", Username = "postgres" };

    public DatabaseSchema? LoadedSchema { get; set; }
    public List<TableMetadata> SelectedTables { get; set; } = new();
    public List<ConvertedProgrammableObject> AllConvertedObjects { get; set; } = new();
    public List<ConvertedProgrammableObject> SelectedAutoObjects { get; set; } = new();
    public List<ConvertedProgrammableObject> ManualObjects { get; set; } = new();

    public MigrationOptions Options { get; set; } = new();

    public MigrationSession()
    {
        LoadProfiles();
    }

    public void SaveProfiles()
    {
        try
        {
            var data = new SavedProfilesData
            {
                Source = SourceConnection,
                Target = TargetConnection
            };
            var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigPath, json);
        }
        catch { }
    }

    private void LoadProfiles()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return;
            var json = File.ReadAllText(ConfigPath);
            var data = JsonSerializer.Deserialize<SavedProfilesData>(json);
            if (data != null)
            {
                SourceConnection = data.Source;
                TargetConnection = data.Target;
            }
        }
        catch { }
    }
}
