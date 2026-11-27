using System.Text;
using Microsoft.Data.Sqlite;

namespace Chetah.Db;

internal enum SqlTokenKind
{
    Word,
    Name,
    String,
    Number,
    Punctuation,
}

internal readonly record struct SqlToken(SqlTokenKind Kind, string Text)
{
    public bool IsWord(string word) => Kind == SqlTokenKind.Word && Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    public bool IsPunctuation(char character) => Kind == SqlTokenKind.Punctuation && Text[0] == character;
}

/// <summary>What the PRAGMAs cannot tell about a table, read from its <c>CREATE TABLE</c> text.</summary>
/// <param name="Problems">Features the catalog cannot represent, so a rebuild would silently drop them.</param>
/// <param name="Autoincrement">The table declares <c>AUTOINCREMENT</c>.</param>
/// <param name="Enums">Columns whose only constraint is <c>CHECK (col IN ('a', 'b'))</c>, by lowercase name.</param>
internal sealed record TableFeatures(
    IReadOnlyList<string> Problems,
    bool Autoincrement,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Enums);

internal static class SqlTableParser
{
    public static List<SqlToken> Tokenize(string sql)
    {
        var tokens = new List<SqlToken>();
        var index = 0;
        while (index < sql.Length)
        {
            var character = sql[index];
            if (char.IsWhiteSpace(character))
            {
                index++;
            }
            else if (character == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            {
                while (index < sql.Length && sql[index] != '\n')
                    index++;
            }
            else if (character == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                var end = sql.IndexOf("*/", index + 2, StringComparison.Ordinal);
                index = end < 0 ? sql.Length : end + 2;
            }
            else if (character is '\'' or '"' or '`')
            {
                tokens.Add(new SqlToken(character == '\'' ? SqlTokenKind.String : SqlTokenKind.Name, Quoted(sql, ref index, character)));
            }
            else if (character == '[')
            {
                var end = sql.IndexOf(']', index);
                end = end < 0 ? sql.Length : end;
                tokens.Add(new SqlToken(SqlTokenKind.Name, sql[(index + 1)..end]));
                index = Math.Min(end + 1, sql.Length);
            }
            else if (char.IsLetter(character) || character == '_' || character > 127)
            {
                var start = index;
                while (index < sql.Length && (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$' || sql[index] > 127))
                    index++;
                tokens.Add(new SqlToken(SqlTokenKind.Word, sql[start..index]));
            }
            else if (char.IsDigit(character))
            {
                var start = index;
                while (index < sql.Length && (char.IsLetterOrDigit(sql[index]) || sql[index] == '.'))
                    index++;
                tokens.Add(new SqlToken(SqlTokenKind.Number, sql[start..index]));
            }
            else
            {
                tokens.Add(new SqlToken(SqlTokenKind.Punctuation, character.ToString()));
                index++;
            }
        }

        return tokens;
    }

    private static string Quoted(string sql, ref int index, char quote)
    {
        var builder = new StringBuilder();
        index++;
        while (index < sql.Length)
        {
            if (sql[index] == quote)
            {
                if (index + 1 < sql.Length && sql[index + 1] == quote)
                {
                    builder.Append(quote);
                    index += 2;
                    continue;
                }

                index++;
                break;
            }

            builder.Append(sql[index++]);
        }

        return builder.ToString();
    }

    public static TableFeatures Analyze(string sql)
    {
        var tokens = Tokenize(sql);
        var problems = new SortedSet<string>(StringComparer.Ordinal);
        var enums = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var autoincrement = false;

        var open = tokens.FindIndex(token => token.IsPunctuation('('));
        if (open < 0)
            return new TableFeatures(problems.ToArray(), false, enums);

        // The body, split at the commas that are not inside parentheses.
        var items = new List<List<SqlToken>> { new() };
        var depth = 0;
        for (var index = open + 1; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.IsPunctuation('('))
                depth++;
            else if (token.IsPunctuation(')') && depth-- == 0)
                break;

            if (depth == 0 && token.IsPunctuation(','))
                items.Add([]);
            else
                items[^1].Add(token);
        }

        foreach (var item in items.Where(item => item.Count > 0))
        {
            var start = item[0].IsWord("CONSTRAINT") && item.Count > 2 ? 2 : 0;
            var tableLevel = item[start].Kind == SqlTokenKind.Word
                && item[start].Text.ToUpperInvariant() is "PRIMARY" or "UNIQUE" or "CHECK" or "FOREIGN";
            var column = tableLevel ? null : item[start].Text;

            depth = 0;
            for (var index = start; index < item.Count; index++)
            {
                var token = item[index];
                if (token.IsPunctuation('('))
                {
                    depth++;
                    continue;
                }

                if (token.IsPunctuation(')'))
                {
                    depth--;
                    continue;
                }

                if (depth > 0 || token.Kind != SqlTokenKind.Word)
                    continue;

                var previous = index > 0 ? item[index - 1] : default;
                switch (token.Text.ToUpperInvariant())
                {
                    case "CHECK":
                        var inner = Parenthesized(item, index + 1);
                        if (column is not null && EnumValues(inner, column) is { } values)
                            enums[column] = values;
                        else
                            problems.Add("CHECK constraints");
                        break;
                    case "COLLATE":
                        problems.Add("COLLATE clauses");
                        break;
                    case "CONFLICT" when previous.IsWord("ON"):
                        problems.Add("ON CONFLICT clauses");
                        break;
                    case "DEFERRABLE" when !previous.IsWord("NOT"):
                        problems.Add("DEFERRABLE foreign keys");
                        break;
                    case "AUTOINCREMENT":
                        autoincrement = true;
                        break;
                }
            }
        }

        return new TableFeatures(problems.ToArray(), autoincrement, enums);
    }

    /// <summary>The tokens between the parenthesis at <paramref name="index"/> and its partner.</summary>
    private static List<SqlToken> Parenthesized(List<SqlToken> tokens, int index)
    {
        var inner = new List<SqlToken>();
        if (index >= tokens.Count || !tokens[index].IsPunctuation('('))
            return inner;

        var depth = 0;
        for (; index < tokens.Count; index++)
        {
            if (tokens[index].IsPunctuation('(') && ++depth == 1)
                continue;
            if (tokens[index].IsPunctuation(')') && --depth == 0)
                break;

            inner.Add(tokens[index]);
        }

        return inner;
    }

    /// <summary><c>col IN ('a', 'b')</c> for exactly <paramref name="column"/>, else null.</summary>
    private static IReadOnlyList<string>? EnumValues(List<SqlToken> tokens, string column)
    {
        if (tokens.Count < 5
            || tokens[0].Kind is not (SqlTokenKind.Word or SqlTokenKind.Name)
            || !tokens[0].Text.Equals(column, StringComparison.OrdinalIgnoreCase)
            || !tokens[1].IsWord("IN")
            || !tokens[2].IsPunctuation('('))
            return null;

        var values = new List<string>();
        for (var index = 3; index < tokens.Count; index += 2)
        {
            if (tokens[index].Kind != SqlTokenKind.String
                || index + 1 >= tokens.Count
                || !(tokens[index + 1].IsPunctuation(',') || (tokens[index + 1].IsPunctuation(')') && index + 2 == tokens.Count)))
                return null;

            values.Add(tokens[index].Text);
        }

        return values;
    }
}

/// <summary>Reads the live SQLite schema through <c>sqlite_schema</c> and the table/index PRAGMAs into the
/// provider-neutral catalog. Everything the schema file cannot express and a rebuild would lose —
/// <c>WITHOUT ROWID</c>/<c>STRICT</c> tables, virtual and shadow tables, views, generated columns,
/// CHECK constraints other than an enum, collations, conflict clauses, deferrable foreign keys — makes the relation
/// <see cref="UnexpressibleRelation"/>: never diffed, never dropped, and refused when declared.</summary>
internal static class SqliteCatalog
{
    /// <summary>Metadata and rebuild scratch tables carry this prefix and are invisible to the catalog.</summary>
    public const string InternalPrefix = "__chetah_";

    public const string MigrationsTable = "__chetah_migrations";

    public const string ObjectsTable = "__chetah_objects";

    public static async Task<CatalogState> ReadAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var relations = await QueryAsync(
            connection,
            "SELECT name, type, wr, \"strict\" FROM pragma_table_list WHERE schema = 'main' ORDER BY name",
            [],
            row => (Name: row.GetString(0), Type: row.GetString(1), WithoutRowid: row.GetInt64(2) != 0, Strict: row.GetInt64(3) != 0),
            cancellationToken);
        var sqlByName = (await QueryAsync(
                connection,
                "SELECT name, sql FROM sqlite_schema WHERE type = 'table'",
                [],
                row => (Name: row.GetString(0), Sql: row.IsDBNull(1) ? "" : row.GetString(1)),
                cancellationToken))
            .ToDictionary(row => row.Name, row => row.Sql, StringComparer.Ordinal);

        var tables = new List<TableState>();
        var unexpressible = new List<UnexpressibleRelation>();
        var foreign = new List<ForeignObject>();
        var constraints = new List<ConstraintState>();
        var indexes = new List<IndexState>();
        var keys = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var unresolved = new List<(ConstraintState Constraint, string Parent)>();

        foreach (var relation in relations.Where(relation => !IsInternal(relation.Name)))
        {
            if (relation.Type != "table")
            {
                unexpressible.Add(new UnexpressibleRelation(relation.Name, relation.Type switch
                {
                    "view" => "view",
                    "virtual" => "virtual table",
                    "shadow" => "shadow table",
                    var other => other,
                }));
                continue;
            }

            var features = SqlTableParser.Analyze(sqlByName.GetValueOrDefault(relation.Name, ""));
            var columns = await QueryAsync(
                connection,
                "SELECT name, type, \"notnull\", dflt_value, pk, hidden FROM pragma_table_xinfo($table) ORDER BY cid",
                [("$table", relation.Name)],
                row => (
                    Name: row.GetString(0),
                    Type: row.GetString(1),
                    NotNull: row.GetInt64(2) != 0,
                    Default: row.IsDBNull(3) ? null : row.GetString(3),
                    Pk: (int)row.GetInt64(4),
                    Hidden: row.GetInt64(5)),
                cancellationToken);

            var problems = new List<string>();
            if (relation.WithoutRowid)
                problems.Add("WITHOUT ROWID table");
            if (relation.Strict)
                problems.Add("STRICT table");
            if (columns.Any(column => column.Hidden >= 2))
                problems.Add("table with generated columns");
            problems.AddRange(features.Problems.Select(problem => "table with " + problem));
            if (problems.Count > 0)
            {
                unexpressible.Add(new UnexpressibleRelation(relation.Name, problems[0]));
                continue;
            }

            var primaryKey = columns.Where(column => column.Pk > 0).OrderBy(column => column.Pk).Select(column => column.Name).ToArray();
            var rowidAlias = primaryKey.Length == 1
                && columns.First(column => column.Pk > 0).Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase);

            tables.Add(new TableState(
                relation.Name,
                columns.Select(column =>
                {
                    var type = SqliteTypes.FromDeclared(column.Type);
                    if (type == SqliteTypes.Text && features.Enums.TryGetValue(column.Name, out var labels))
                        type = SqliteTypes.Enum(labels);

                    var identity = rowidAlias && features.Autoincrement && column.Pk > 0;
                    return new ColumnState(
                        column.Name,
                        type,
                        column.NotNull || (rowidAlias && column.Pk > 0),
                        SqliteDefaults.Normalize(column.Default),
                        identity);
                }).ToArray()));

            if (primaryKey.Length > 0)
            {
                keys[relation.Name] = primaryKey;
                constraints.Add(new ConstraintState($"{relation.Name}_pkey", "p", relation.Name, primaryKey));
            }

            await ReadIndexesAsync(connection, relation.Name, constraints, indexes, foreign, cancellationToken);

            foreach (var group in (await QueryAsync(
                    connection,
                    "SELECT id, seq, \"table\", \"from\", \"to\", on_update, on_delete FROM pragma_foreign_key_list($table) ORDER BY id, seq",
                    [("$table", relation.Name)],
                    row => (
                        Id: row.GetInt64(0),
                        Parent: row.GetString(2),
                        From: row.GetString(3),
                        To: row.IsDBNull(4) ? null : row.GetString(4),
                        OnUpdate: row.GetString(5).ToLowerInvariant(),
                        OnDelete: row.GetString(6).ToLowerInvariant()),
                    cancellationToken)).GroupBy(row => row.Id))
            {
                var first = group.First();
                var from = group.Select(row => row.From).ToArray();
                var constraint = new ConstraintState(
                    $"{relation.Name}_{string.Join("_", from)}_fkey",
                    "f",
                    relation.Name,
                    from,
                    first.Parent,
                    first.To is null ? null : group.Select(row => row.To!).ToArray(),
                    first.OnDelete,
                    first.OnUpdate);

                // An omitted referenced column list means the parent's primary key.
                if (first.To is null)
                    unresolved.Add((constraint, first.Parent));
                else
                    constraints.Add(constraint);
            }
        }

        foreach (var (constraint, parent) in unresolved)
            constraints.Add(constraint with { RefColumns = keys.GetValueOrDefault(parent) ?? [] });

        foreach (var trigger in await QueryAsync(
            connection,
            "SELECT name, tbl_name FROM sqlite_schema WHERE type = 'trigger' ORDER BY name",
            [],
            row => new ForeignObject(row.GetString(1), null, "trigger", row.GetString(0)),
            cancellationToken))
            foreign.Add(trigger);

        return new CatalogState(
            tables.OrderBy(table => table.Name, StringComparer.Ordinal).ToArray(),
            foreign.OrderBy(item => item.Table, StringComparer.Ordinal).ThenBy(item => item.Name, StringComparer.Ordinal).ToArray(),
            constraints.OrderBy(item => item.Table, StringComparer.Ordinal).ThenBy(item => item.Name, StringComparer.Ordinal).ToArray(),
            indexes.OrderBy(item => item.Table, StringComparer.Ordinal).ThenBy(item => item.Name, StringComparer.Ordinal).ToArray())
        {
            Unexpressible = unexpressible,
        };
    }

    public static bool IsInternal(string name) =>
        name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(InternalPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Unique constraints (<c>origin = 'u'</c>) and plain indexes (<c>'c'</c>). A partial,
    /// expression, descending or collated index cannot be described by columns, so it is foreign: it
    /// blocks a drop and a rebuild instead of being lost.</summary>
    private static async Task ReadIndexesAsync(
        SqliteConnection connection,
        string table,
        List<ConstraintState> constraints,
        List<IndexState> indexes,
        List<ForeignObject> foreign,
        CancellationToken cancellationToken)
    {
        foreach (var index in await QueryAsync(
            connection,
            "SELECT name, \"unique\", origin, partial FROM pragma_index_list($table) ORDER BY name",
            [("$table", table)],
            row => (Name: row.GetString(0), Unique: row.GetInt64(1) != 0, Origin: row.GetString(2), Partial: row.GetInt64(3) != 0),
            cancellationToken))
        {
            if (index.Origin == "pk")
                continue;

            var keys = await QueryAsync(
                connection,
                "SELECT name, \"desc\", coll FROM pragma_index_xinfo($index) WHERE key = 1 ORDER BY seqno",
                [("$index", index.Name)],
                row => (Name: row.IsDBNull(0) ? null : row.GetString(0), Desc: row.GetInt64(1) != 0, Collation: row.GetString(2)),
                cancellationToken);

            if (index.Partial || keys.Any(key => key.Name is null || key.Desc || !key.Collation.Equals("BINARY", StringComparison.OrdinalIgnoreCase)))
            {
                foreign.Add(new ForeignObject(table, null, "index", index.Name));
                continue;
            }

            var columns = keys.Select(key => key.Name!).ToArray();
            if (index.Origin == "u")
                constraints.Add(new ConstraintState($"{table}_{string.Join("_", columns)}_key", "u", table, columns));
            else
                indexes.Add(new IndexState(index.Name, table, columns, index.Unique));
        }
    }

    internal static async Task<List<T>> QueryAsync<T>(
        SqliteConnection connection,
        string sql,
        IReadOnlyList<(string Name, object Value)> parameters,
        Func<SqliteDataReader, T> map,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<T>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(map(reader));
        return rows;
    }
}
