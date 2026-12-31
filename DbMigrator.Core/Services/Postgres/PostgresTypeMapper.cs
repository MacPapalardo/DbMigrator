using System.Text;
using DbMigrator.Core.Models;
using NpgsqlTypes;

namespace DbMigrator.Core.Services.Postgres;

public record MappedColumnInfo(string PostgresType, NpgsqlDbType NpgsqlType);

public class PostgresTypeMapper
{
    public MappedColumnInfo MapColumn(ColumnMetadata col)
    {
        var type = col.SqlDataType.ToLowerInvariant();

        return type switch
        {
            "bit" or "boolean" or "bool" => new MappedColumnInfo("boolean", NpgsqlDbType.Boolean),
            "tinyint" or "smallint" or "year" => new MappedColumnInfo("smallint", NpgsqlDbType.Smallint),
            "int" or "integer" or "mediumint" => new MappedColumnInfo("integer", NpgsqlDbType.Integer),
            "bigint" => new MappedColumnInfo("bigint", NpgsqlDbType.Bigint),
            "decimal" or "numeric" => col.Precision > 0
                ? new MappedColumnInfo($"numeric({col.Precision},{col.Scale})", NpgsqlDbType.Numeric)
                : new MappedColumnInfo("numeric", NpgsqlDbType.Numeric),
            "money" or "smallmoney" => new MappedColumnInfo("numeric(19,4)", NpgsqlDbType.Numeric),
            "float" or "double" => new MappedColumnInfo("double precision", NpgsqlDbType.Double),
            "real" => new MappedColumnInfo("real", NpgsqlDbType.Real),
            "char" or "nchar" => col.MaxLength > 0
                ? new MappedColumnInfo($"char({col.MaxLength})", NpgsqlDbType.Char)
                : new MappedColumnInfo("char(1)", NpgsqlDbType.Char),
            "varchar" or "nvarchar" => col.MaxLength > 0
                ? new MappedColumnInfo($"varchar({col.MaxLength})", NpgsqlDbType.Varchar)
                : new MappedColumnInfo("text", NpgsqlDbType.Text),
            "text" or "ntext" or "tinytext" or "mediumtext" or "longtext" or "enum" or "set" => new MappedColumnInfo("text", NpgsqlDbType.Text),
            "date" => new MappedColumnInfo("date", NpgsqlDbType.Date),
            "time" => new MappedColumnInfo("time", NpgsqlDbType.Time),
            "datetime" or "datetime2" or "smalldatetime" or "timestamp" => new MappedColumnInfo("timestamp without time zone", NpgsqlDbType.Timestamp),
            "datetimeoffset" => new MappedColumnInfo("timestamp with time zone", NpgsqlDbType.TimestampTz),
            "binary" or "varbinary" or "image" or "tinyblob" or "blob" or "mediumblob" or "longblob" => new MappedColumnInfo("bytea", NpgsqlDbType.Bytea),
            "uniqueidentifier" => new MappedColumnInfo("uuid", NpgsqlDbType.Uuid),
            "xml" => new MappedColumnInfo("xml", NpgsqlDbType.Xml),
            _ => new MappedColumnInfo("text", NpgsqlDbType.Text)
        };
    }

    public string FormatIdentifier(string identifier, MigrationOptions options)
    {
        if (!options.ConvertIdentifiersToSnakeCase)
            return $"\"{identifier}\"";

        var snake = ToSnakeCase(identifier);
        return $"\"{snake}\"";
    }

    public string FormatSchema(string sourceSchema, MigrationOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.TargetSchemaOverride))
            return FormatIdentifier(options.TargetSchemaOverride, options);

        var schema = sourceSchema.Equals("dbo", StringComparison.OrdinalIgnoreCase)
            ? "public"
            : sourceSchema;

        return FormatIdentifier(schema, options);
    }

    public static string ToSnakeCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;

        var sb = new StringBuilder();
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && input[i - 1] != '_' && !char.IsUpper(input[i - 1]))
                {
                    sb.Append('_');
                }
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
