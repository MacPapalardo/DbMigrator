using System.Text;
using DbMigrator.Core.Models;

namespace DbMigrator.Core.Services.MsSql;

public class MsSqlTypeMapper
{
    public string MapColumnType(ColumnMetadata col)
    {
        var udt = col.SqlDataType.ToLowerInvariant()
        .Replace("unsigned", "")
        .Replace("zerofill", "")
        .Trim();

        // Массивы PostgreSQL (начинаются с символа '_') переводим в JSON-строку NVARCHAR(MAX)
        if (udt.StartsWith('_'))
            return "NVARCHAR(MAX)";

        return udt switch
        {
            "bool" or "boolean" => "BIT",
            "int2" or "smallint" => "SMALLINT",
            "int4" or "integer" or "serial" => "INT",
            "int8" or "bigint" or "bigserial" => "BIGINT",

            "numeric" or "decimal" => col.Precision > 0
                ? $"DECIMAL({Math.Min((int)col.Precision, 38)},{col.Scale})"
                : "DECIMAL(18,4)",
            "money" => "MONEY",
            "float4" or "real" => "REAL",
            "float8" or "double precision" => "FLOAT",

            "bpchar" or "char" or "character" => col.MaxLength is > 0 and <= 4000
                ? $"NCHAR({col.MaxLength})"
                : "NVARCHAR(MAX)",

            "varchar" or "character varying" => col.MaxLength is > 0 and <= 4000
                ? $"NVARCHAR({col.MaxLength})"
                : "NVARCHAR(MAX)",

            "text" or "citext" or "json" or "jsonb" or "inet" or "cidr" or "macaddr" => "NVARCHAR(MAX)",
            "xml" => "XML",

            "date" => "DATE",
            "time" or "timetz" => "TIME",
            "timestamp" => "DATETIME2",
            "timestamptz" => "DATETIMEOFFSET",

            "bytea" => "VARBINARY(MAX)",
            "uuid" => "UNIQUEIDENTIFIER",

            _ => "NVARCHAR(MAX)"
        };
    }

    public string FormatIdentifier(string identifier, MigrationOptions options)
    {
        // Если включена опция преобразования регистра для MS SQL, переводим snake_case в PascalCase
        var name = options.ConvertIdentifiersToSnakeCase
            ? ToPascalCase(identifier)
            : identifier;

        return $"[{name.Replace("]", "]]")}]";
    }

    public string FormatSchema(string sourceSchema, MigrationOptions options)
    {
        if (sourceSchema.Equals("public", StringComparison.OrdinalIgnoreCase))
            return "[dbo]";

        return FormatIdentifier(sourceSchema, options);
    }

    public static string ToPascalCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        if (!input.Contains('_'))
            return char.ToUpperInvariant(input[0]) + input[1..];

        var parts = input.Split('_', StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            sb.Append(char.ToUpperInvariant(part[0]));
            if (part.Length > 1) sb.Append(part[1..]);
        }
        return sb.ToString();
    }
}