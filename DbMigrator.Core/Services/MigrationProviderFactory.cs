using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.MsSql;
using DbMigrator.Core.Services.Postgres;

namespace DbMigrator.Core.Services;

public record MigrationPipeline(
    ISchemaReader SourceReader,
    IDdlGenerator TargetDdlGenerator,
    IDataBulkTransfer BulkTransfer,
    IProgrammabilityTranslator ProgrammabilityTranslator);

public static class MigrationProviderFactory
{
    public static bool IsPairSupported(DatabaseEngineType source, DatabaseEngineType target)
    {
        return (source == DatabaseEngineType.MsSql && target == DatabaseEngineType.PostgreSql) ||
               (source == DatabaseEngineType.PostgreSql && target == DatabaseEngineType.MsSql);
    }

    public static ISchemaReader CreateSchemaReader(DatabaseEngineType engine) => engine switch
    {
        DatabaseEngineType.MsSql => new MsSqlSchemaReader(),
        DatabaseEngineType.PostgreSql => new PostgresSchemaReader(),
        _ => throw new NotSupportedException($"Чтение схемы для {engine} пока не поддерживается.")
    };

    public static IDdlGenerator CreateDdlGenerator(DatabaseEngineType targetEngine) => targetEngine switch
    {
        DatabaseEngineType.PostgreSql => new PostgresDdlGenerator(),
        DatabaseEngineType.MsSql => new MsSqlDdlGenerator(),
        _ => throw new NotSupportedException($"Генерация DDL для {targetEngine} пока не поддерживается.")
    };

    public static IProgrammabilityTranslator CreateTranslator(DatabaseEngineType source, DatabaseEngineType target)
    {
        if (source == DatabaseEngineType.MsSql && target == DatabaseEngineType.PostgreSql)
            return new ProgrammabilityConverter();

        if (source == DatabaseEngineType.PostgreSql && target == DatabaseEngineType.MsSql)
            return new PlPgSqlToTSqlTranslator();

        throw new NotSupportedException($"Трансляция объектов {source} -> {target} не поддерживается.");
    }

    public static MigrationPipeline CreatePipeline(DatabaseEngineType source, DatabaseEngineType target)
    {
        if (!IsPairSupported(source, target))
            throw new NotSupportedException($"Направление {source} -> {target} пока не поддерживается.");

        return new MigrationPipeline(
            CreateSchemaReader(source),
            CreateDdlGenerator(target),
            target == DatabaseEngineType.PostgreSql ? new PostgresBulkDataTransfer() : new MsSqlBulkDataTransfer(),
            CreateTranslator(source, target));
    }
}
