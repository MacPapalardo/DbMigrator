using DbMigrator.Core.Abstractions;
using DbMigrator.Core.Models;
using DbMigrator.Core.Services.MsSql;
using DbMigrator.Core.Services.MySql;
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
               (source == DatabaseEngineType.PostgreSql && target == DatabaseEngineType.MsSql) ||
               (source == DatabaseEngineType.MsSql && target == DatabaseEngineType.MySql) ||
               (source == DatabaseEngineType.MySql && target == DatabaseEngineType.MsSql) || 
               (source == DatabaseEngineType.PostgreSql && target == DatabaseEngineType.MySql) ||
               (source == DatabaseEngineType.MySql && target == DatabaseEngineType.PostgreSql);
    }

    public static ISchemaReader CreateSchemaReader(DatabaseEngineType engine) => engine switch
    {
        DatabaseEngineType.MsSql => new MsSqlSchemaReader(),
        DatabaseEngineType.PostgreSql => new PostgresSchemaReader(),
        DatabaseEngineType.MySql => new MySqlSchemaReader(),
        _ => throw new NotSupportedException($"Чтение схемы для {engine} пока не поддерживается.")
    };

    public static IDdlGenerator CreateDdlGenerator(DatabaseEngineType targetEngine) => targetEngine switch
    {
        DatabaseEngineType.PostgreSql => new PostgresDdlGenerator(),
        DatabaseEngineType.MsSql => new MsSqlDdlGenerator(),
        DatabaseEngineType.MySql => new MySqlDdlGenerator(),
        _ => throw new NotSupportedException($"Генерация DDL для {targetEngine} пока не поддерживается.")
    };

    public static IProgrammabilityTranslator CreateTranslator(DatabaseEngineType source, DatabaseEngineType target)
    {
        if (source == DatabaseEngineType.MsSql && target == DatabaseEngineType.PostgreSql)
            return new TSqlToPostgresTranslator();

        if (source == DatabaseEngineType.PostgreSql && target == DatabaseEngineType.MsSql)
            return new PlPgSqlToTSqlTranslator();

        if (source == DatabaseEngineType.MsSql && target == DatabaseEngineType.MySql)
            return new TSqlToMySqlTranslator();

        if (source == DatabaseEngineType.MySql && target == DatabaseEngineType.MsSql)
            return new MySqlToTSqlTranslator();

        if (source == DatabaseEngineType.PostgreSql && target == DatabaseEngineType.MySql)
            return new PlPgSqlToMySqlTranslator();

        if (source == DatabaseEngineType.MySql && target == DatabaseEngineType.PostgreSql)
            return new MySqlToPostgresTranslator();

        throw new NotSupportedException($"Трансляция объектов {source} -> {target} не поддерживается.");
    }

    public static MigrationPipeline CreatePipeline(DatabaseEngineType source, DatabaseEngineType target)
    {
        if (!IsPairSupported(source, target))
            throw new NotSupportedException($"Направление {source} -> {target} пока не поддерживается.");

        IDataBulkTransfer bulkTransfer = target switch
        {
            DatabaseEngineType.PostgreSql => new PostgresBulkDataTransfer(),
            DatabaseEngineType.MsSql => new MsSqlBulkDataTransfer(),
            DatabaseEngineType.MySql => new MySqlBulkDataTransfer(),
            _ => throw new NotSupportedException()
        };

        return new MigrationPipeline(
            CreateSchemaReader(source),
            CreateDdlGenerator(target),
            bulkTransfer,
            CreateTranslator(source, target));
    }
}

