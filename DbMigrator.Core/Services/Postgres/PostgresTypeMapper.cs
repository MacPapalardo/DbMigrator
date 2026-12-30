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
            // Целые числа
            "bit" => new("boolean", NpgsqlDbType.Boolean),
            "tinyint" => new("smallint", NpgsqlDbType.Smallint), // В MS SQL tinyint (0..255), в PG нет unsigned, берем smallint
            "smallint" => new("smallint", NpgsqlDbType.Smallint),
            "int" => new("integer", NpgsqlDbType.Integer),
            "bigint" => new("bigint", NpgsqlDbType.Bigint),

            // Дробные и денежные
            "decimal" or "numeric" => new($"numeric({col.Precision},{col.Scale})", NpgsqlDbType.Numeric),
            "money" => new("numeric(19,4)", NpgsqlDbType.Numeric),
            "smallmoney" => new("numeric(10,4)", NpgsqlDbType.Numeric),
            "float" => new("double precision", NpgsqlDbType.Double),
            "real" => new("real", NpgsqlDbType.Real),

            // Строки
            "char" or "nchar" => col.MaxLength > 0
                ? new($"char({col.MaxLength})", NpgsqlDbType.Char)
                : new("text", NpgsqlDbType.Text),

            "varchar" or "nvarchar" => col.MaxLength > 0
                ? new($"varchar({col.MaxLength})", NpgsqlDbType.Varchar)
                : new("text", NpgsqlDbType.Text), // max_length == -1 (MAX)

            "text" or "ntext" => new("text", NpgsqlDbType.Text),
            "xml" => new("xml", NpgsqlDbType.Xml),

            // Дата и время
            "date" => new("date", NpgsqlDbType.Date),
            "time" => new("time", NpgsqlDbType.Time),
            "datetime" or "smalldatetime" or "datetime2" => new("timestamp", NpgsqlDbType.Timestamp),
            "datetimeoffset" => new("timestamptz", NpgsqlDbType.TimestampTz),

            // Бинарные и прочие
            "binary" or "varbinary" or "image" or "rowversion" or "timestamp" => new("bytea", NpgsqlDbType.Bytea),
            "uniqueidentifier" => new("uuid", NpgsqlDbType.Uuid),

            // Fallback для редких типов (hierarchyid, geography и т.д.)
            _ => new("text", NpgsqlDbType.Text)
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
