using DbMigrator.Core.Models;
using DbMigrator.Core.Services.Postgres;

namespace DbMigrator.Core.Services.MySql;

public class MySqlTypeMapper
{
    public string MapColumnType(ColumnMetadata col, bool isIndexedOrKey = false)
    {
        var sqlType = col.SqlDataType.ToLowerInvariant();

        if (sqlType.StartsWith('_'))
            return "LONGTEXT";

        return sqlType switch
        {
            "bit" or "bool" or "boolean" => "TINYINT(1)",
            "tinyint" => "TINYINT UNSIGNED",
            "smallint" or "int2" => "SMALLINT",
            "int" or "integer" or "int4" or "serial" => "INT",
            "bigint" or "int8" or "bigserial" => "BIGINT",

            "decimal" or "numeric" => col.Precision > 0
                ? $"DECIMAL({Math.Min((int)col.Precision, 65)},{col.Scale})"
                : "DECIMAL(18,4)",
            "money" => "DECIMAL(19,4)",
            "smallmoney" => "DECIMAL(10,4)",
            "float" or "float8" or "double precision" => "DOUBLE",
            "real" or "float4" => "FLOAT",

            "char" or "nchar" or "bpchar" or "character" => col.MaxLength is > 0 and <= 255
                ? $"CHAR({col.MaxLength})"
                : (col.MaxLength > 255 ? $"VARCHAR({Math.Min(col.MaxLength, 4000)})" : "CHAR(1)"),

            "varchar" or "nvarchar" or "character varying" => MapVarchar(col.MaxLength, isIndexedOrKey),

            "text" or "ntext" or "xml" or "json" or "jsonb" or "citext" or "inet" => isIndexedOrKey ? "VARCHAR(512)" : "LONGTEXT",

            "date" => "DATE",
            "time" or "timetz" => "TIME(6)",
            "datetime" or "smalldatetime" => "DATETIME(3)",
            "datetime2" or "timestamp" or "timestamptz" => col.Scale > 0 ? $"DATETIME({Math.Min((int)col.Scale, 6)})" : "DATETIME(6)",
            "datetimeoffset" => "DATETIME(6)",

            "binary" or "varbinary" or "image" or "bytea" => col.MaxLength is > 0 and <= 65535
                ? $"VARBINARY({col.MaxLength})"
                : "LONGBLOB",

            "uniqueidentifier" or "uuid" => "CHAR(36)",
            "rowversion" => "BINARY(8)",

            _ => isIndexedOrKey ? "VARCHAR(512)" : "LONGTEXT"
        };
    }

    private static string MapVarchar(int maxLength, bool isIndexedOrKey)
    {
        if (maxLength == -1 || maxLength == 0 || maxLength > 16000)
            return isIndexedOrKey ? "VARCHAR(512)" : "LONGTEXT";

        // В MySQL с кодировкой utf8mb4 индекс на всю колонку работает до 768 символов
        if (isIndexedOrKey && maxLength > 768)
            return "VARCHAR(512)";

        return $"VARCHAR({maxLength})";
    }

    public string FormatIdentifier(string identifier, MigrationOptions options)
    {
        var name = options.ConvertIdentifiersToSnakeCase
            ? PostgresTypeMapper.ToSnakeCase(identifier)
            : identifier;

        return $"`{name.Replace("`", "``")}`";
    }
}
