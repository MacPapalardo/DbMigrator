using Microsoft.Data.SqlClient;
using Npgsql;

namespace DbMigrator.Core.Models;

public enum DatabaseEngineType
{
    MsSql,
    PostgreSql,
    Oracle,
    MySql
}

public class ConnectionSettings
{
    public DatabaseEngineType EngineType { get; set; }
    public string Host { get; set; } = "localhost";
    public int Port { get; set; }
    public string Database { get; set; } = string.Empty;
    public string ServiceName { get; set; } = "ORCL"; // Для Oracle
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public bool UseWindowsAuth { get; set; }
    public bool TrustServerCertificate { get; set; } = true;

    public bool UseRawConnectionString { get; set; }
    public string RawConnectionString { get; set; } = string.Empty;

    public string BuildConnectionString()
    {
        if (UseRawConnectionString && !string.IsNullOrWhiteSpace(RawConnectionString))
            return RawConnectionString;

        return EngineType switch
        {
            DatabaseEngineType.MsSql => BuildMsSql(),
            DatabaseEngineType.PostgreSql => BuildPostgres(),
            DatabaseEngineType.Oracle => $"Data Source=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST={Host})(PORT={Port}))(CONNECT_DATA=(SERVICE_NAME={ServiceName})));User Id={Username};Password={Password};",
            DatabaseEngineType.MySql => $"Server={Host};Port={Port};Database={Database};Uid={Username};Pwd={Password};",
            _ => string.Empty
        };
    }

    private string BuildMsSql()
    {
        var server = Port > 0 && Port != 1433 ? $"{Host},{Port}" : Host;
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = Database,
            TrustServerCertificate = TrustServerCertificate,
            ConnectTimeout = 15
        };

        if (UseWindowsAuth)
            builder.IntegratedSecurity = true;
        else
        {
            builder.UserID = Username;
            builder.Password = Password;
        }

        return builder.ConnectionString;
    }

    private string BuildPostgres()
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = Host,
            Port = Port > 0 ? Port : 5432,
            Database = Database,
            Username = Username,
            Password = Password,
            Timeout = 15
        };

        return builder.ConnectionString;
    }
}