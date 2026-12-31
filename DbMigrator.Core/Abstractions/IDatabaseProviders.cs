using DbMigrator.Core.Models;
using DbMigrator.Core.Services.Postgres;

namespace DbMigrator.Core.Abstractions;

public interface ISchemaReader
{
    Task TestConnectionAsync(string connectionString, CancellationToken ct = default);
    Task<DatabaseSchema> ReadSchemaAsync(string connectionString, CancellationToken ct = default);
}

public interface IDdlGenerator
{
    string GeneratePreDataScript(IEnumerable<TableMetadata> tables, MigrationOptions options);
    string GeneratePostDataScript(IEnumerable<TableMetadata> tables, MigrationOptions options);
}

public interface IDataBulkTransfer
{
    Task<long> TransferTableAsync(
        DatabaseEngineType sourceEngine,
        string sourceConnectionString,
        string targetConnectionString,
        TableMetadata table,
        MigrationOptions options,
        Action<long> onBatchProgress,
        CancellationToken ct = default);

    Task SyncIdentityAsync(
        string targetConnectionString,
        IReadOnlyList<TableMetadata> tables,
        MigrationOptions options,
        CancellationToken ct = default);
}

public interface IProgrammabilityTranslator
{
    List<ConvertedProgrammableObject> ConvertBatch(IEnumerable<ProgrammableObject> objects, MigrationOptions options);
    string FormatSqlDocument(IEnumerable<ConvertedProgrammableObject> items, string headerTitle);
}
