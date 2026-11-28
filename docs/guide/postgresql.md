# PostgreSQL with Chetah — a guide

> **Status:** delivered · end to end: packages, project folder, connection string, first
> table, migrations, generation, reads and writes, transactions, PostgreSQL-specific behaviour.
> Related: [`writing-a-schema.md`](writing-a-schema.md) (the full schema language) ·
> operations [`select.md`](select.md), [`insert.md`](insert.md), [`update.md`](update.md),
> [`delete.md`](delete.md) · reference [`cli.md`](../reference/cli.md),
> [`schema-tooling.md`](../reference/schema-tooling.md), [`typed-models.md`](../reference/typed-models.md),
> [`basic-select.md`](../reference/basic-select.md) · other provider: [`sqlite.md`](sqlite.md)

`Chetah.Postgres` (`PostgresDb`) runs the query builders, generated models and migration tool
against PostgreSQL through Npgsql. Validation baseline: PostgreSQL 16, .NET 10.

## Install

```sh
dotnet add package Chetah.Postgres     # brings in Chetah.Core, pinned to the same version
dotnet tool install --global Chetah.Cli
```

The packages are pre-1.0: pin the versions you tested. `Chetah.Core` arrives as a dependency; do
not add it yourself. The tool is `chetah`; [`installation.md`](installation.md) covers local tool
manifests, macOS/Homebrew setup and packages built from source.

## Create the project folder

```sh
chetah init --provider postgres
```

```text
chetah/
  chetah.json                 # configuration
  schema.json                 # starter schema: one table, edit it
  chetah.schema.json          # JSON Schema (the PostgreSQL contract) for schema.json
  chetah.config.schema.json   # JSON Schema for chetah.json
```

`chetah init` also writes `"provider": "postgres"` into `chetah.json`. Rerunning it refreshes
`chetah.schema.json` and never overwrites `schema.json` or `chetah.json` without `--force`.

## Put the connection string in `.env`

```sh
# .env, in the directory that holds chetah/ — keep it out of git
CHETAH_CONNECTION_STRING="Host=localhost;Port=5432;Database=app;Username=app;Password=secret"
```

`chetah` loads `.env` before resolving the connection string. `KEY=VALUE` lines, `#` comments and
an optional `export ` prefix are understood; a variable already set in the process environment
wins, and `--connection` overrides both for one run. The string is never stored in `chetah.json`.

## Write the first table

`chetah/schema.json` — tables keyed by their PostgreSQL name, columns by their column name:

```jsonc
{
  "$schema": "./chetah.schema.json",
  "tables": {
    "users": {
      "model": "User",
      "columns": {
        "id": { "type": "bigint", "primaryKey": true, "identity": true },
        "name": { "type": "text", "nullable": false },
        "age": { "type": "integer" }
      }
    }
  }
}
```

`type` takes a PostgreSQL type expression (`text`, `timestamptz`, `numeric(12, 2)`, `text[]`, an
enum declared in the same file, and so on). The migration engine executes `int4`, `int8`, `text`,
`varchar`, `bool`, `uuid` and `timestamp` with modifiers; every other declaration is checked by
the schema and then refused by path rather than approximated.

## Create the table

```sh
chetah migrate diff     # print the DDL and write missing "$id" members; never writes the database
chetah migrate apply    # replay pending migrations and apply the new one — writes
chetah migrate diff --check   # CI gate: 0 in sync, 3 pending, 1 failed/refused
```

`diff` prints `CREATE TABLE "users" (…)`. Destructive statements need `--allow-destructive` when
nobody can answer the prompt. Identities, the journal, snapshots and repair are described in
[`schema-tooling.md`](../reference/schema-tooling.md).

## Generate the models

```sh
chetah generate
```

The default `split` layout writes `chetah/Generated/Tables/User.g.cs` and the registry
`ChetahSchema.Bindings` that maps `User` to `"users"`. Regenerate after every schema change;
`--layout single` keeps one file. Details: [`typed-models.md`](../reference/typed-models.md).

## Open the database

```csharp
using Chetah.Postgres;

var connectionString =
    Environment.GetEnvironmentVariable("CHETAH_CONNECTION_STRING")
    ?? throw new InvalidOperationException("CHETAH_CONNECTION_STRING is not set.");

var db = new PostgresDb(connectionString, ChetahSchema.Bindings);
```

Bindings are what let `Select<T>` resolve a model to its table; without them only
`QueryAsync` with an explicit query works. `PostgresDb` is cheap to reuse and opens one
connection per statement.

## First queries

```csharp
// INSERT — RETURNING gives the generated id back
var user = await db.Insert<User>()
    .Values(new { Name = "Ada", Age = 36 })
    .ReturningAll()
    .SingleAsync();

// SELECT
var adults = await db.Select<User>()
    .Where(u => u.Age >= 18)
    .OrderBy(u => u.Name)
    .Limit(20)
    .ToListAsync();

// UPDATE
var updated = await db.Update<User>()
    .Set(u => u.Age, u => u.Age + 1)
    .Where(u => u.Id == user.Id)
    .ExecuteAsync();                    // affected-row count

// DELETE
var deleted = await db.Delete<User>()
    .Where(u => u.Id == user.Id)
    .ExecuteAsync();
```

Values are parameters, identifiers are quoted by the compiler, and every statement is compiled
before a connection opens. Assignment rules, conflict handling, `RETURNING` shapes, joins and the
rest are in the operation guides listed above.

## Transactions

```csharp
await using var tx = await db.BeginTransactionAsync();   // optional IsolationLevel overload

await tx.Insert<Order>()
    .Values(new { Sku = "A-1", Quantity = 2 })
    .ExecuteAsync();

await tx.Update<Stock>()
    .Set(s => s.Reserved, s => s.Reserved + 2)
    .Where(s => s.Sku == "A-1")
    .ExecuteAsync();

await tx.CommitAsync();
```

- Builders started from `tx` run on its connection inside the transaction; builders started from
  `db` do not.
- `CommitAsync` publishes the work. Disposing without committing (`await using`, an exception, an
  early return) rolls back and closes the connection; `RollbackAsync` does it explicitly.
- `BeginTransactionAsync(IsolationLevel.Serializable)` (or another `System.Data` level) selects the
  isolation level. Starting a second transaction from an existing one throws — use it instead.

## DateTime and `timestamptz`

Both `timestamp` and `timestamptz` map to `DateTime`; the column (`StoreType`) decides how `Kind`
is honoured. No value is reinterpreted through the server session's `TimeZone`.

| Column | `Kind = Utc` | `Kind = Local` | `Kind = Unspecified` |
|---|---|---|---|
| `timestamptz` | stored as that instant | converted to UTC, then stored | **refused** before the connection opens |
| `timestamp` | its UTC wall clock, unshifted | converted to UTC, then that wall clock | stored as written |

A value tied to a column — written, compared, or reached through `??`/`?:` — follows that column.
Pass `DateTime.UtcNow` or `DateTime.SpecifyKind(value, DateTimeKind.Utc)` for instants; the
exception names the column and the rule. Full rules: [`writing-a-schema.md`](writing-a-schema.md#datetime-values).

The migration engine does not create `timestamptz` columns yet (only `timestamp`); the runtime
rules above apply to `timestamptz` columns that already exist.

## PostgreSQL-specific features

| Feature | Runtime | Migrations |
|---|---|---|
| enums (`"enums": { … }`) | generated as `string` plus a label-list type (`UserStatus.Values`) | validated, not created yet |
| arrays (`T[]`) | generated as `T[]` properties; parameters are scalar only, so array values cannot be bound | refused (`… is not supported by the migration engine`) |
| sequences | no runtime API | validated, not created yet |
| views / materialized views | no runtime API; query them with `QueryAsync` | validated, not created yet |
| `json` / `jsonb` | generated as `string` | refused by the migration engine |
| identity options | `"identity": true` behaves as `GENERATED BY DEFAULT AS IDENTITY` | only the shorthand; `ALWAYS`, `start`, `increment` refused |
| generated columns | generated as model properties, read-only | validated, not created yet |
| `UPDATE … FROM` | supported, `InnerJoin`/`LeftJoin`, one update per target row ([`update.md`](update.md#update-from-other-tables-update--from)) | — |
| `DELETE … USING` | supported, joined sources and `RETURNING` ([`delete.md`](delete.md#delete-using-other-tables-delete--using)) | — |
| `LIKE` matching | `Contains`/`StartsWith`/`EndsWith` compile to case-sensitive `LIKE … ESCAPE '\'` with the pattern bound as a parameter | — |
| schemas | only `public` generates and migrates | non-public refused |

Database errors — `CHECK`, `UNIQUE` without a conflict clause, foreign keys, `NOT NULL` — surface
as `PostgresException`; nothing is swallowed.

## Further reading

- SQL behaviour of every clause: [`select.md`](select.md), [`insert.md`](insert.md),
  [`update.md`](update.md), [`delete.md`](delete.md).
- Schema language (`enums`, `sequences`, `views`, identity): [`writing-a-schema.md`](writing-a-schema.md).
- Why some declarations are refused: [`migration-limitations.md`](../notes/migration-limitations.md).
- Running the same code on SQLite: [`sqlite.md`](sqlite.md).
