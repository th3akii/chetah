using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Chetah.Schemas;

namespace Chetah.Db;

/// <summary>The SQLite storage conventions the migration engine writes and reads back. The catalog
/// vocabulary (<see cref="ColumnState.Type"/>) is deliberately coarser than PostgreSQL's: SQLite has
/// no distinct integer widths, string lengths or timestamp precisions, so the schema's types collapse
/// onto what the database can actually tell apart, on both sides of a diff.
///
/// | schema type                | declared SQLite type  | catalog type          |
/// |----------------------------|-----------------------|-----------------------|
/// | bool                       | BOOLEAN_INT           | boolean               |
/// | int2, int4, int8           | INTEGER               | integer               |
/// | float4, float8             | REAL                  | real                  |
/// | numeric, numeric(p, s)     | NUMERIC_TEXT(p,s)     | numeric(p, s)         |
/// | text, varchar(n), bpchar(n)| TEXT                  | text                  |
/// | uuid                       | UUID_TEXT             | uuid                  |
/// | timestamp(p)               | timestamp             | timestamp             |
/// | timestamptz(p)             | timestamptz           | timestamptz           |
/// | bytea                      | BLOB                  | blob                  |
/// | declared enum              | TEXT + CHECK (… IN …) | enum('a', 'b')        |</summary>
internal static class SqliteTypes
{
    public const string Integer = "integer";

    public const string Boolean = "boolean";

    public const string Real = "real";

    public const string Text = "text";

    public const string Uuid = "uuid";

    public const string Timestamp = "timestamp";

    public const string TimestampTz = "timestamptz";

    public const string Blob = "blob";

    public const string Supported =
        "bool, int2, int4, int8, float4, float8, numeric, text, varchar, bpchar, uuid, timestamp, timestamptz, bytea, and declared enums";

    /// <summary>The catalog type a schema type becomes, or null when SQLite has no storage convention for it.</summary>
    public static string? FromSchema(string sqlType, Schema schema)
    {
        if (schema.Enums?.FirstOrDefault(type => type.Name == sqlType || $"{type.Schema}.{type.Name}" == sqlType) is { } enumType)
            return Enum(enumType.Values);

        var open = sqlType.IndexOf('(');
        var name = open < 0 ? sqlType : sqlType[..open];
        return name switch
        {
            "bool" => Boolean,
            "int2" or "int4" or "int8" => Integer,
            "float4" or "float8" => Real,
            "numeric" => sqlType,
            "text" or "varchar" or "bpchar" => Text,
            "uuid" => Uuid,
            "timestamp" => Timestamp,
            "timestamptz" => TimestampTz,
            "bytea" => Blob,
            _ => null,
        };
    }

    public static string Enum(IEnumerable<string> values) => "enum(" + string.Join(", ", values.Select(Literal)) + ")";

    /// <summary>The labels of an enum catalog type, or null for any other type.</summary>
    public static IReadOnlyList<string>? EnumValues(string catalogType) =>
        catalogType.StartsWith("enum(", StringComparison.Ordinal)
            ? Regex.Matches(catalogType, "'((?:[^']|'')*)'").Select(match => match.Groups[1].Value.Replace("''", "'")).ToArray()
            : null;

    public static string Literal(string value) => "'" + value.Replace("'", "''") + "'";

    /// <summary>The declared column type DDL writes for a catalog type.</summary>
    public static string Declared(string catalogType)
    {
        if (EnumValues(catalogType) is not null)
            return "TEXT";

        if (catalogType.StartsWith("numeric", StringComparison.Ordinal))
            return "NUMERIC_TEXT" + catalogType["numeric".Length..].Replace(" ", "");

        return catalogType switch
        {
            Boolean => "BOOLEAN_INT",
            Integer => "INTEGER",
            Real => "REAL",
            Text => "TEXT",
            Uuid => "UUID_TEXT",
            Timestamp => "timestamp",
            TimestampTz => "timestamptz",
            Blob => "BLOB",
            _ => throw new InvalidOperationException($"No SQLite declaration for the catalog type '{catalogType}'."),
        };
    }

    /// <summary>The catalog type of a declared SQLite type: this tool's own spellings first, then SQLite's
    /// affinity rules, so a database created elsewhere reads in the same vocabulary. A type that matches
    /// neither (<c>DATETIME</c>, <c>DECIMAL(10,2)</c>) keeps its own name and therefore differs from every
    /// declaration, which is how a column outside the storage conventions surfaces in a diff.</summary>
    public static string FromDeclared(string declared)
    {
        var compact = Regex.Replace(declared.Trim().ToUpperInvariant(), @"\s*([(),])\s*", "$1");
        compact = Regex.Replace(compact, @"\s+", " ");
        var open = compact.IndexOf('(');
        var name = open < 0 ? compact : compact[..open];
        var arguments = open < 0 ? null : compact[(open + 1)..].TrimEnd(')');

        switch (name)
        {
            case "BOOLEAN_INT" or "BOOLEAN" or "BOOL":
                return Boolean;
            case "UUID_TEXT" or "UUID":
                return Uuid;
            case "TIMESTAMP" or "TIMESTAMP WITHOUT TIME ZONE":
                return Timestamp;
            case "TIMESTAMPTZ" or "TIMESTAMP WITH TIME ZONE":
                return TimestampTz;
            case "NUMERIC_TEXT":
                return arguments is null ? "numeric" : $"numeric({string.Join(", ", arguments.Split(','))})";
        }

        if (name.Contains("INT", StringComparison.Ordinal))
            return Integer;
        if (name.Contains("CHAR", StringComparison.Ordinal)
            || name.Contains("CLOB", StringComparison.Ordinal)
            || name.Contains("TEXT", StringComparison.Ordinal))
            return Text;
        if (name.Length == 0 || name.Contains("BLOB", StringComparison.Ordinal))
            return Blob;
        if (name.Contains("REAL", StringComparison.Ordinal)
            || name.Contains("FLOA", StringComparison.Ordinal)
            || name.Contains("DOUB", StringComparison.Ordinal))
            return Real;

        return declared.Trim().ToLowerInvariant();
    }

    /// <summary>Widening that never changes a stored value: a numeric with more room, an enum that gained labels.</summary>
    public static bool IsWidening(string live, string declared)
    {
        if (EnumValues(live) is { } liveValues && EnumValues(declared) is { } declaredValues)
            return liveValues.All(declaredValues.Contains);

        var liveNumeric = Numeric(live);
        var declaredNumeric = Numeric(declared);
        if (liveNumeric is null || declaredNumeric is null)
            return false;

        return declaredNumeric.Value.Precision is null
            || (liveNumeric.Value.Precision is { } from
                && declaredNumeric.Value.Precision >= from
                && declaredNumeric.Value.Scale == liveNumeric.Value.Scale);
    }

    private static (int? Precision, int? Scale)? Numeric(string type)
    {
        if (!type.StartsWith("numeric", StringComparison.Ordinal))
            return null;

        var open = type.IndexOf('(');
        if (open < 0)
            return (null, null);

        var parts = type[(open + 1)..].TrimEnd(')').Split(',', StringSplitOptions.TrimEntries);
        return (int.Parse(parts[0], CultureInfo.InvariantCulture), parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0);
    }
}

/// <summary>PostgreSQL defaults the schema format allows, mapped to the SQLite default that stores the
/// same value in the storage format the runtime reads. Anything without an exact equivalent is
/// reported, never approximated.</summary>
internal static partial class SqliteDefaults
{
    public const string CurrentTimestamp = "CURRENT_TIMESTAMP";

    /// <summary>A random version-4 UUID in lowercase <c>D</c> format, as <c>gen_random_uuid()</c> returns.</summary>
    private const string RandomUuid =
        "(lower(hex(randomblob(4))) || '-' || lower(hex(randomblob(2))) || '-4' || substr(lower(hex(randomblob(2))), 2) "
        + "|| '-' || substr('89ab', abs(random()) % 4 + 1, 1) || substr(lower(hex(randomblob(2))), 2) "
        + "|| '-' || lower(hex(randomblob(6))))";

    [GeneratedRegex(@"^(?<v>'(?:[^']|'')*'|-?\d+(?:\.\d+)?|true|false|null)(?:::[a-z_ ]+(?:\(\d+(?:\s*,\s*\d+)?\))?)?$", RegexOptions.IgnoreCase)]
    private static partial Regex LiteralPattern();

    [GeneratedRegex(@"^'(\d{4}-\d{2}-\d{2})[ T](\d{2}:\d{2}:\d{2})(\.\d+)?(?:Z|\+00(?::?00)?)?'$")]
    private static partial Regex TimestampPattern();

    [GeneratedRegex(@"^(now\(\)|current_timestamp(\(\d\))?|transaction_timestamp\(\)|statement_timestamp\(\)|clock_timestamp\(\)|localtimestamp(\(\d\))?|\(?now\(\) at time zone 'utc'\)?|timezone\('utc', ?now\(\)\))$")]
    private static partial Regex NowPattern();

    /// <summary>The SQLite default SQL for a declared PostgreSQL default on a column of
    /// <paramref name="catalogType"/>, or null with <paramref name="problem"/> set.</summary>
    public static string? Map(string sql, string catalogType, out string? problem)
    {
        problem = null;
        var text = Regex.Replace(sql.Trim(), @"\s+", " ");
        var literal = LiteralPattern().Match(text);

        if (literal.Success)
        {
            var value = literal.Groups["v"].Value;
            if (value.Equals("null", StringComparison.OrdinalIgnoreCase))
                return "NULL";

            var quoted = value.StartsWith('\'');
            var inner = quoted ? value[1..^1].Replace("''", "'") : value;
            var mapped = MapLiteral(value, inner, quoted, catalogType);
            if (mapped is not null)
                return mapped;

            problem = $"default {sql.Trim()} is not a valid {catalogType} value on SQLite";
            return null;
        }

        var lower = text.ToLowerInvariant();
        if (catalogType is SqliteTypes.Timestamp or SqliteTypes.TimestampTz && NowPattern().IsMatch(lower))
            return CurrentTimestamp;

        if (catalogType == SqliteTypes.Uuid && lower is "gen_random_uuid()" or "uuid_generate_v4()")
            return RandomUuid;

        problem = $"default {sql.Trim()} has no exact SQLite equivalent for a {catalogType} column";
        return null;
    }

    private static string? MapLiteral(string value, string inner, bool quoted, string catalogType)
    {
        switch (catalogType)
        {
            case SqliteTypes.Boolean:
                return inner.ToLowerInvariant() switch
                {
                    "true" or "t" or "1" or "yes" or "on" => "1",
                    "false" or "f" or "0" or "no" or "off" => "0",
                    _ => null,
                };
            case SqliteTypes.Integer:
                return long.TryParse(inner, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)
                    ? integer.ToString(CultureInfo.InvariantCulture)
                    : null;
            case SqliteTypes.Real:
                return double.TryParse(inner, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? inner : null;
            case SqliteTypes.Uuid:
                return Guid.TryParseExact(inner, "D", out var guid) ? SqliteTypes.Literal(guid.ToString("D")) : null;
            case SqliteTypes.Timestamp or SqliteTypes.TimestampTz:
            {
                var match = TimestampPattern().Match(value);
                return match.Success ? $"'{match.Groups[1].Value} {match.Groups[2].Value}{match.Groups[3].Value}'" : null;
            }

            case SqliteTypes.Blob:
                return null;
            default:
                // Numeric is stored as text, so a number is declared as the text it prints as.
                if (catalogType.StartsWith("numeric", StringComparison.Ordinal))
                    return decimal.TryParse(inner, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)
                        ? SqliteTypes.Literal(inner)
                        : null;

                // text and enum labels
                return quoted ? value : SqliteTypes.Literal(inner);
        }
    }

    /// <summary>What an expression default is declared as: parenthesized, unless it is a bare keyword.</summary>
    public static bool IsExpression(string emitted) => emitted.StartsWith('(') || emitted == CurrentTimestamp;

    /// <summary>The comparison form of a default: outer parentheses dropped (SQLite reports an
    /// expression default without them) and whitespace collapsed outside literals.</summary>
    public static string? Normalize(string? expression)
    {
        if (expression is null)
            return null;

        var text = expression.Trim();
        while (text.StartsWith('(') && text.EndsWith(')') && MatchingClose(text) == text.Length - 1)
            text = text[1..^1].Trim();

        var builder = new StringBuilder(text.Length);
        var quote = '\0';
        foreach (var character in text)
        {
            if (quote != '\0')
            {
                builder.Append(character);
                if (character == quote)
                    quote = '\0';
                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
                builder.Append(character);
            }
            else if (!char.IsWhiteSpace(character))
                builder.Append(character);
            else if (builder.Length > 0 && builder[^1] != ' ')
                builder.Append(' ');
        }

        return builder.ToString().TrimEnd();
    }

    private static int MatchingClose(string text)
    {
        var depth = 0;
        var quote = '\0';
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quote != '\0')
            {
                if (character == quote)
                    quote = '\0';
                continue;
            }

            if (character is '\'' or '"')
                quote = character;
            else if (character == '(')
                depth++;
            else if (character == ')' && --depth == 0)
                return index;
        }

        return -1;
    }
}
