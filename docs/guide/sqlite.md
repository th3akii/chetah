# SQLite with Chetah — a guide

> **Status:** delivered · end to end: packages, project folder, database files, first table,
> migrations, generation, reads and writes, storage conventions, and what differs from PostgreSQL.
> Related: [`writing-a-schema.md`](writing-a-schema.md) (the full schema language) ·
> operations [`select.md`](select.md), [`insert.md`](insert.md), [`update.md`](update.md),
> [`delete.md`](delete.md) · reference [`sqlite.md`](../reference/sqlite.md) (the complete tables),
> [`cli.md`](../reference/cli.md), [`schema-tooling.md`](../reference/schema-tooling.md) ·
> other provider: [`postgresql.md`](postgresql.md)

`Chetah.Sqlite` (`SqliteDb`) runs the same query builders, generated models and migration tool as
PostgreSQL against SQLite through Microsoft.Data.Sqlite. The schema file stays a PostgreSQL
schema; the provider maps what has an exact SQLite equivalent and refuses the rest by path.

## Install

```sh
dotnet add package Chetah.Sqlite       # brings in Chetah.Core, pinned to the same version
dotnet tool install --global Chetah.Cli
```

Pre-1.0: pin the versions you tested. `Chetah.Core` arrives as a dependency; see
[`installation.md`](installation.md) for the tool on macOS/Homebrew and local feeds. SQLite 3.35+ is required for `RETURNING`;
Microsoft.Data.Sqlite bundles a newer engine.

## Create the project folder

```sh
chetah init --provider sqlite
```

```text
chetah/
  chetah.json                 # "provider": "sqlite"
  schema.json                 # starter schema, "$schema": "./chetah.schema.json"
  chetah.schema.json          # JSON Schema narrowed to what SQLite executes
  chetah.config.schema.json   # JSON Schema for chetah.json
```

An existing project is switched with `chetah config set provider sqlite`, which rewrites
`chetah/chetah.schema.json` when that file exists.

## Put the connection string in `.env`

```sh
# .env, in the directory that holds chetah/ — keep it out of git
CHETAH_CONNECTION_STRING="Data Source=app.db"
```

The string is never stored in `chetah.json`. Without `"provider"` in the configuration, the CLI
infers SQLite from the connection string: `Data Source=`, `DataSource=`, `Filename=`, or a bare
`*.db` / `*.sqlite` / `*.sqlite3` / `*.db3` path.

## Which database you get

| `Data Source` | Behaviour |
|---|---|
| `Data Source=app.db` | a file, created on first use |
| `Data Source=existing.db` | an existing file, adopted and migrated like a PostgreSQL database |
| `Data Source=name;Mode=Memory;Cache=Shared` | a named shared in-memory database — supported; rows persist while one connection stays open |
| `:memory:`, `Mode=Memory` without `Cache=Shared`, or no data source | **refused** (`NotSupportedException`) |

A private in-memory database is a new empty database on every connection, and Chetah opens one
connection per statement — so it would silently return empty results. It is rejected instead. A
named shared in-memory database is kept alive by `SqliteDb`'s own connection until the instance is
disposed. Shared-cache mode locks per table: a second connection reading a table that an open
transaction wrote gets `SQLITE_LOCKED`, so use a file database for concurrent access.

Every connection Chetah opens has `Foreign Keys=True` unless the connection string sets it
explicitly; migrations run with them off for rebuilds and check `PRAGMA foreign_key_check` before
committing. A connection factory (a libSQL/Turso adapter) reuses the same compiler, binder and
reader; see [`../reference/turso.md`](../reference/turso.md).

## Write the first table

Same file and same rules as PostgreSQL — `chetah/schema.json`:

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

Only the SQLite subset is accepted: the column types in the storage table below, plus `bytea`,
enums, identity as the shorthand, primary/unique/foreign keys and indexes. Arrays, `json`/`jsonb`,
`date`, `time`, `interval`, domains, generated columns, `CHECK` constraints, sequences, views,
non-`public` schemas and advanced index/identity options are refused — the
[not-supported table](../reference/sqlite.md#not-supported--refused-with-the-path-of-each-declaration)
lists each one with its reason. The bundled `chetah.schema.json` marks these while you type, so the
editor shows the problem before a migration does.

## Create the table

```sh
chetah migrate diff     # print the DDL and write missing "$id" members
chetah migrate apply
chetah migrate diff --check   # exit 0 in sync, 3 pending, 1 unsafe
```

`"identity": true` becomes `INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT` and is allowed only when
the column is the table's sole integer primary key. A plain integer primary key is a `rowid` alias,
so SQLite fills it when the insert omits it.

## Generate the models

```sh
chetah generate
```

Identical to PostgreSQL — same generated models, same `ChetahSchema.Bindings` registry in the same
layout. Only the provider package and `PostgresDb` → `SqliteDb` change.

## Open and dispose the database

```csharp
using Chetah.Sqlite;

await using var db = new SqliteDb(
    Environment.GetEnvironmentVariable("CHETAH_CONNECTION_STRING")!,
    ChetahSchema.Bindings);
```

`SqliteDb` implements `IDisposable` and `IAsyncDisposable`. Dispose it to close the keep-alive
connection of a shared in-memory database and release pooled file handles. Queries are unchanged:

```csharp
var user = await db.Insert<User>()
    .Values(new { Name = "Ada", Age = 36 })
    .ReturningAll()
    .SingleAsync();

var adults = await db.Select<User>()
    .Where(u => u.Age >= 18)
    .OrderBy(u => u.Name)
    .ToListAsync();

await db.Update<User>()
    .Set(u => u.Age, u => u.Age + 1)
    .Where(u => u.Id == user.Id)
    .ExecuteAsync();

await db.Delete<User>()
    .Where(u => u.Id == user.Id)
    .ExecuteAsync();
```

Transactions work the same way: `await using var tx = await db.BeginTransactionAsync();`, builders
from `tx`, then `tx.CommitAsync()`; disposing without committing rolls back.

## How values are stored

| CLR / schema type | Stored as | Notes |
|---|---|---|
| `bool` | INTEGER 0/1 | |
| `int`, `long` | INTEGER | |
| `string` | TEXT | |
| `Guid` | TEXT, lowercase `D` format | read back from any case |
| `DateTime`, `timestamptz` | TEXT `yyyy-MM-dd HH:mm:ss.FFFFFFF`, UTC | `Unspecified` refused, read back `Kind=Utc` |
| `DateTime`, `timestamp` | same text, wall clock | read back `Kind=Unspecified` |
| `decimal` | TEXT, canonical invariant form | `12.50` stores as `12.5`; precision kept |

Parameters are `$p1`, `$p2`, … bound only as INTEGER or TEXT. A value that cannot be stored (an
`Unspecified` `DateTime` for `timestamptz`) is refused before a connection opens. Declare decimals
as `numeric(p, s)` / `decimal` (stored `NUMERIC_TEXT`) and timestamps as `timestamp` /
`timestamptz` — the declared type is how the reader recovers the `DateTime.Kind`. The full table is
in [`../reference/sqlite.md#storage-conventions`](../reference/sqlite.md#storage-conventions).

## Query differences from PostgreSQL

Everything the builders express still compiles, but some constructs are refused because SQLite
cannot mean the same thing. Grouped by guide:

- **SELECT** — `Contains`/`StartsWith`/`EndsWith` compile to `instr`/`substr`, not `LIKE`: matching
  is exact and **case-sensitive**, and `%`/`_` are ordinary characters. `ORDER BY` is emitted with
  explicit `NULLS LAST` / `NULLS FIRST` (SQLite sorts NULL smallest, PostgreSQL largest). Decimal
  ordering, range comparison, arithmetic and casts to `int`/`long` are refused (storage is TEXT);
  equality and `IN` work, as do `Sum`/`Average` of `int`/`long`. `Sum(int)` reads `long?`,
  `Sum(long)` and `Average` read `decimal?`, `Sum(long)` overflows with an error instead of
  widening, and string ordering/`Min`/`Max` use SQLite's binary collation. A `timestamptz` written
  through `MIN`/`MAX` comes back `Unspecified` because the result column loses its declared type.
- **INSERT** — there is no `DEFAULT` keyword: a column whose value is `DefaultValue` in every row is
  omitted instead, and a row set that would need `DEFAULT` in some rows but not others is refused.
  Upsert and `RETURNING` work, but `RETURNING` reads the written table's columns only.
- **UPDATE** — `SetDefault` is refused, and `UPDATE … FROM` works; `RETURNING` cannot include a
  joined source's columns, only the target's own.
- **DELETE** — a joined delete compiles to
  `DELETE FROM t WHERE rowid IN (SELECT …)`, so it is refused for `WITHOUT ROWID` tables (and for a
  table whose columns occupy `rowid`, `_rowid_`, `oid`); each target row is deleted once;
  `RETURNING` again returns target columns only.
- **All statements** — SQLite's default limit is 32,766 bound parameters per statement, so very
  large `IN` lists and multi-row inserts fail.

The exhaustive per-construct table is
[`../reference/sqlite.md#how-each-construct-compiles`](../reference/sqlite.md#how-each-construct-compiles).

## Migrations on SQLite

- **Provider detection.** `chetah migrate …` picks SQLite when the connection string names a file;
  the file is created on first use. The schema file, `$id` identities, journal, snapshots and
  recovery (`--retry-failed`, `repair`) work as on PostgreSQL.
- **Rebuilds.** SQLite cannot `ALTER` a type, nullability, default, key or identity in place, so
  those changes rebuild the table: create `__chetah_new_<table>`, `INSERT … SELECT`, drop, rename,
  recreate indexes. All changes to one table in a plan become one rebuild, with the reason left as
  a comment in the journal. Renames run natively first. Rows are copied by affinity, so a
  destructive type change can store values the new type would not accept, and a `UNIQUE`
  violation fails and rolls back.
- **Locking.** Every `diff` (except `--check`), `apply` and `repair` takes the write lock with
  `BEGIN IMMEDIATE` for the whole run. A second migrator waits for the busy timeout (30 s by
  default) and then fails with *Another migration run holds the migration lock*; readers and
  `--check` runs are not blocked. Each migration is a `SAVEPOINT`; a failure rolls that migration
  back and marks it failed.
- **Consistency.** Foreign keys are off during the run so dropping a rebuilt table cannot cascade;
  `PRAGMA foreign_key_check` runs before commit and a violation rolls the migration back. Metadata
  lives in `__chetah_migrations` and `__chetah_objects`; `sqlite_` and `__chetah_` names are reserved.
- **Existing databases.** A file created elsewhere is read through `sqlite_schema` and its PRAGMAs
  and adopted without DDL. Views, virtual tables, `WITHOUT ROWID`/`STRICT` tables, generated
  columns and tables using `CHECK`, `COLLATE`, `ON CONFLICT` or deferrable foreign keys are
  *unexpressible*: never altered or dropped, and refused when the schema declares them. Foreign
  triggers and indexes (partial, expression, descending, collated) block a rebuild or drop and must
  be handled by hand.
- **Defaults and types.** Only defaults with an exact SQLite equivalent are mapped (`CURRENT_TIMESTAMP`,
  `gen_random_uuid()`, literals); the rest are refused. Widths and precisions collapse: `integer` →
  `bigint` or `varchar(50)` → `varchar(100)` is not a change on SQLite, and lengths are not enforced.
- **Editor validation.** `chetah/chetah.schema.json` is the SQLite contract; it is a preview, not
  the authority — the migration run still refuses what the static schema cannot see (it cannot tell
  a domain from a declared enum). A drift test asserts the contract accepts exactly what the parser
  and dialect do.

Full behaviour: [`../reference/sqlite.md#migrations`](../reference/sqlite.md#migrations).

## Moving between PostgreSQL and SQLite

- The schema file, the generated models and the query code are the same; the change is the package
  (`Chetah.Postgres` ↔ `Chetah.Sqlite`) and the class (`PostgresDb` ↔ `SqliteDb`).
- Check the schema against the SQLite subset first — a PostgreSQL-only declaration (`jsonb`, an
  array, a view, a `CHECK`) makes SQLite migrations refuse the file. `chetah.schema.json` for the
  target provider flags most of it while you edit.
- Code that orders, range-compares or arithmetics a `decimal`, or calls `SetDefault` on SQLite,
  throws `NotSupportedException` at compile time (`Compile()`); keep such logic on PostgreSQL or
  restructure the query.
- `DateTime` behaviour matches by column type, but SQLite reads computed timestamps without their
  declared type; a `MIN`/`MAX` result loses its `Kind`.
- There is no built-in data copy between providers. Migrate the data with your own export/import;
  adoption only reads an existing file and records a baseline.

## Further reading

- Every difference in detail: [`../reference/sqlite.md`](../reference/sqlite.md).
- Remote libSQL/Turso: [`../reference/turso.md`](../reference/turso.md).
- PostgreSQL flow: [`postgresql.md`](postgresql.md).
- Query and write semantics shared by both providers: [`select.md`](select.md), [`insert.md`](insert.md),
  [`update.md`](update.md), [`delete.md`](delete.md).
