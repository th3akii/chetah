# SQLite

`Chetah.Sqlite` runs the same query builders and generated bindings as PostgreSQL against SQLite through
Microsoft.Data.Sqlite. Construct a database with `SqliteDb` instead of `PostgresDb`:

```csharp
using Chetah.Sqlite;

await using var db = new SqliteDb("Data Source=app.db", ChetahSchema.Bindings);
var adults = await db.Select<User>().Where(u => u.Age >= 18).OrderBy(u => u.Name).ToListAsync();
```

## Queries

### Connections

- `Data Source=app.db` (a file, created on first use) and an existing database file both work. Every connection Chetah
  opens has `Foreign Keys=True` unless the connection string sets it explicitly.
- A **named shared in-memory database** — `Data Source=name;Mode=Memory;Cache=Shared` — is supported. The database
  exists only while a connection is open, so `SqliteDb` keeps one open until you dispose it (`using` /
  `await using`). Shared-cache mode locks per table: a second connection reading a table that an open transaction has
  written gets `SQLITE_LOCKED`; use a file database for concurrent access.
- A **private in-memory database** (`:memory:`, `Mode=Memory` without `Cache=Shared`, or no data source) is a new empty
  database on every connection, and Chetah opens one connection per statement, so it is **rejected**
  (`NotSupportedException`) rather than silently giving empty results.
- `SqliteProvider` also takes a `Func<CancellationToken, ValueTask<DbConnection>>`. A libSQL/Turso adapter returns its own
  opened connection (foreign keys on) and reuses the compiler, parameter binder and reader normalization unchanged;
  binding and reading use only `DbParameter`/`DbDataReader` APIs.
- Needs SQLite 3.35+ (`RETURNING`); Microsoft.Data.Sqlite bundles a newer engine.

### Storage conventions

| CLR / schema type | Stored as | Notes |
|---|---|---|
| `bool` | INTEGER 0/1 | |
| `int`, `long` | INTEGER | |
| `string` | TEXT | |
| `Guid` | TEXT, lowercase `D` format | read back from any case |
| `DateTime`, `timestamptz` | TEXT `yyyy-MM-dd HH:mm:ss.FFFFFFF`, UTC | `Utc` as is, `Local` converted to UTC, `Unspecified` refused (as on PostgreSQL); read back `Kind=Utc` |
| `DateTime`, `timestamp` | same text, wall clock | `Utc`/`Local` give their UTC reading, `Unspecified` kept; read back `Kind=Unspecified` |
| `decimal` | TEXT, canonical invariant form | `12.50` is stored `12.5`; full precision (`12345678901234567.89`) is kept |

The format sorts and compares correctly as text, so `DateTime` comparisons and `ORDER BY` work. The reader decides the
`Kind` from the result column's **declared type** (`timestamptz` → `Utc`); a value computed by an expression that loses
the declaration — `MIN(taken)` — comes back `Unspecified`. Declare columns `timestamptz` / `timestamp` /
`NUMERIC_TEXT(p,s)` (decimal needs TEXT affinity: a plain `NUMERIC` column would turn the value into a binary
float).

Parameters are named `$p1`, `$p2`, … and bound only as INTEGER or TEXT. A value that cannot be stored (an `Unspecified`
`DateTime` for a `timestamptz` column) is refused before a connection opens.

### How each construct compiles

| Construct | SQLite SQL | Differs from PostgreSQL |
|---|---|---|
| Identifiers | `"name"` | — |
| `x == y`, `x != y` with a nullable side | `x IS y`, `x IS NOT y` | `IS NOT DISTINCT FROM` |
| `Contains` / `StartsWith` / `EndsWith` | `instr(x,p) > 0`, `substr(x,1,length(p)) = p`, `substr(x, length(x)-length(p)+1) = p` | SQLite `LIKE` ignores ASCII case, so it is not used; matching is exact and case-sensitive, and `%`/`_` are ordinary characters |
| `ORDER BY` | `ASC NULLS LAST` / `DESC NULLS FIRST` | made explicit: SQLite sorts NULL smallest, PostgreSQL largest |
| `Limit`, `Offset` | `LIMIT n OFFSET m`; offset alone is `LIMIT -1 OFFSET m` | — |
| `DEFAULT` in an `INSERT` | the column is **omitted** when it is `DefaultValue` in every row; all columns omitted → `DEFAULT VALUES` | no `DEFAULT` keyword |
| Upsert | `ON CONFLICT (k) DO UPDATE SET c = EXCLUDED."c"` / `DO NOTHING` | same syntax |
| `RETURNING` | `RETURNING "col" AS "c0"` | reads the written table's columns only, bare (see below) |
| `UPDATE … FROM` | `UPDATE t AS t0 SET … FROM src AS t1 WHERE …` | — |
| Joined `DELETE` | `DELETE FROM t WHERE rowid IN (SELECT t0.rowid FROM t AS t0, src AS t1 WHERE …)` | no `USING`; each target row is deleted once |
| `Cast` | `CAST(x AS INTEGER)` for `int`/`long`, `CAST(x AS NUMERIC)` for `decimal` | |
| `bool` literals | `TRUE` / `FALSE` (1/0) | |
| `Count`, `Sum`, `Average`, `Min`, `Max` | plain SQL aggregates | `Sum(int)` is `long?`; `Sum(long)` and `Average` read as `decimal?` (SQLite computes INTEGER / REAL) |

### Unsupported — throws `NotSupportedException`

- **`decimal` ordering, range comparison and arithmetic.** A decimal is TEXT, so `<`, `<=`, `>`, `>=`, `ORDER BY`,
  `+ - * /`, unary `-`, `IN` against a computed number, and a cast to `int`/`long` (SQLite truncates, PostgreSQL
  rounds) are refused. Equality, inequality, `IN` and `IS NULL` work. `Sum`/`Average` of `int`/`long` produce plain numbers
  and are unaffected. (`SUM`/`AVG`/`MIN`/`MAX` over a decimal column are already refused by the shared validation.)
- **`DEFAULT` that cannot be omitted:** `SetDefault` in an `UPDATE` or `ON CONFLICT … DO UPDATE`, or `DefaultValue` in some
  rows of a multi-row `INSERT` but not others; several rows that are all `DEFAULT`.
- **`RETURNING` a joined source's column** from `UPDATE … FROM` or a joined `DELETE`: SQLite's `RETURNING` sees only the
  written table (verified: it rejects both the table alias and `FROM` columns). Return the target's own columns.
- **Joined `DELETE` on a `WITHOUT ROWID` table** (SQLite reports `no such column: rowid`), and on a table whose columns
  occupy `rowid`, `_rowid_` and `oid`.
- Private in-memory databases (see Connections).

### Behaviour to know

- `Sum(long)` overflows with an error instead of widening (SQLite integer arithmetic).
- `string` ordering and `Min`/`Max` use SQLite's binary collation, not PostgreSQL's locale collation.
- SQLite's default limit is 32,766 bound parameters per statement; `IN` lists and multi-row inserts beyond that fail.
- Generated columns are readable and `RETURNING` includes them; inserting or updating them is refused as on PostgreSQL.
- `GENERATED ALWAYS AS IDENTITY` has no SQLite counterpart: an `INTEGER PRIMARY KEY` column is filled by SQLite when omitted.

## Migrations

`chetah migrate diff|apply|repair` pick SQLite when the connection string names a database file: `Data Source=…`,
`DataSource=…`, `Filename=…`, or a bare `*.db` / `*.sqlite` / `*.sqlite3` / `*.db3` path. The file is created on
first use. The schema file, `$id` identities, the journal, snapshots and recovery (`--retry-failed`, `repair`)
work exactly as on PostgreSQL; only the catalog, the DDL, the metadata storage, the lock and the transaction
strategy are SQLite's. A schema is written for PostgreSQL (the schema format is PostgreSQL's), so the SQLite
provider maps what has an exact equivalent and **refuses everything else** by path, before anything is written.

### IDE validation while typing

`schemas/sqlite.schema.json` is the editor contract for SQLite: it narrows the PostgreSQL schema language to exactly
what this provider accepts — the column types above, no arrays/json/jsonb/date/time/timetz/interval or domains, no
generated columns, CHECK constraints, sequences, views, materialized views or non-public schemas, no
identity `ALWAYS`/start/increment, no deferrable or `MATCH FULL`/`PARTIAL` foreign keys, no `NULLS NOT DISTINCT`, no
expression/partial/covering/non-btree/descending/opclass indexes, and no `sqlite_`/`__chetah_` names:

```sh
chetah init --provider sqlite   # chetah/chetah.json gets "provider": "sqlite"
                                # chetah/chetah.schema.json is the SQLite contract;
                                # chetah/schema.json points at it with "$schema": "./chetah.schema.json"
chetah config set provider sqlite   # switches the bundled contract of an existing project
```

Rerunning `chetah init` refreshes `chetah/chetah.schema.json` for the configured provider. A bare type name the
format does not know (a domain) is indistinguishable from a declared enum in a static schema; the migration tool
still refuses it with the type named, so the editor is a preview, not the authority. The drift guard in
`tests/Chetah.Sqlite.Tests/SqliteSchemaContractTests.cs` asserts the file accepts a declaration exactly when the
parser and the SQLite dialect do.

### Type mapping

SQLite has no distinct integer widths, string lengths or timestamp precisions, so the catalog vocabulary is
coarser than PostgreSQL's, on both sides of a diff. The declared type gives the intended affinity and reads back
as the logical type, so a re-diff after `apply` is empty.

| Schema type | Declared in DDL | Storage | Catalog type |
|---|---|---|---|
| `boolean` | `BOOLEAN_INT` | INTEGER 0/1 | `boolean` |
| `smallint`, `integer`, `bigint` | `INTEGER` | INTEGER | `integer` |
| `real`, `double precision` | `REAL` | REAL | `real` |
| `numeric`, `numeric(p,s)`, `decimal` | `NUMERIC_TEXT(p,s)` | TEXT, invariant culture | `numeric(p, s)` |
| `text`, `varchar(n)`, `char(n)` | `TEXT` | TEXT (length **not** enforced) | `text` |
| `uuid` | `UUID_TEXT` | TEXT, lowercase `D` format | `uuid` |
| `timestamp`, `timestamp(p)` | `timestamp` | TEXT `yyyy-MM-dd HH:mm:ss[.FFFFFFF]`, wall clock | `timestamp` |
| `timestamptz`, `timestamptz(p)` | `timestamptz` | TEXT, same format, UTC | `timestamptz` |
| `bytea` | `BLOB` | BLOB | `blob` |
| declared enum | `TEXT` + `CHECK ("col" IN ('a', 'b'))` | TEXT | `enum('a', 'b')` |

Notes:

- `NUMERIC_TEXT` carries TEXT affinity: a `NUMERIC` column would coerce to REAL and lose decimal precision. The
  runtime must not order, range-compare, add or aggregate decimals in SQL (text comparison is wrong).
- `timestamp` / `timestamptz` keep the PostgreSQL names because the SQLite runtime reads a column's `DateTime`
  kind from its declared type (`timestamptz` → UTC, `timestamp` → unspecified). Their affinity is NUMERIC, which
  leaves the stored text untouched because a timestamp is never a well-formed number.
- Widths and precisions collapse: changing `integer` to `bigint`, `varchar(50)` to `varchar(100)` or `timestamp(3)`
  to `timestamp(6)` is not a change on SQLite, and no length `CHECK` is emitted.
- A type in a database made elsewhere that matches none of the spellings above and no affinity rule
  (`DATETIME`, `DECIMAL(10,2)`) keeps its own name and so differs from every declaration: it shows up as a
  *destructive* type change (`datetime → timestamptz can lose data`) that must be confirmed.
- Widening that needs no confirmation: a `numeric` with more precision and the same scale, and an enum that
  gained labels. Removing an enum label is a gated change; rows holding it make the rebuild fail and roll back.
- Enums are TEXT plus a column-level `CHECK`; the enum's own name is not stored. Two enums with the same labels
  are the same type on SQLite.

### Identity

`"identity": true` becomes `INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT` (never reuses an id, like a PostgreSQL
identity). It is only available where SQLite's semantics match: an integer column that is the table's **sole**
primary key. `ALWAYS`, `start` and `increment` are refused. A plain `integer` primary key is an
`INTEGER PRIMARY KEY` rowid alias (SQLite assigns a value when none is given). The `sqlite_sequence` high-water mark
survives a rebuild.

### Defaults

| PostgreSQL default | SQLite default |
|---|---|
| number, `true`/`false`, string literal, `NULL` (with or without `::type`) | the literal, converted to the column's storage (`true` → `1`, `0` on a numeric → `'0'`) |
| `now()`, `current_timestamp`, `transaction_timestamp()`, `statement_timestamp()`, `clock_timestamp()`, `localtimestamp`, `now() at time zone 'utc'` on a `timestamp`/`timestamptz` column | `CURRENT_TIMESTAMP` (`yyyy-MM-dd HH:mm:ss`, UTC, whole seconds) |
| `gen_random_uuid()`, `uuid_generate_v4()` on a `uuid` column | a random version-4 UUID expression in lowercase `D` format |
| a timestamp literal without an offset or with `Z`/`+00` | the literal in storage format |

Every other default is refused (`default random() has no exact SQLite equivalent for a real column`).

### What a migration does

- **In place:** `CREATE TABLE` (primary key, unique constraints and foreign keys inline), `DROP TABLE`,
  `ALTER TABLE … RENAME TO`, `RENAME COLUMN`, `ADD COLUMN` (nullable, or `NOT NULL` with a constant default), `DROP COLUMN`,
  `CREATE INDEX`, `DROP INDEX`.
- **Rebuilt:** a type, nullability or default change, adding or dropping a primary key / unique constraint / foreign
  key, adding or removing identity, and an `ADD COLUMN` SQLite cannot do in place (`NOT NULL` without a default on an
  empty table, an expression default such as `now()`). SQLite cannot do these with `ALTER TABLE`, so Chetah follows the
  [official procedure](https://www.sqlite.org/lang_altertable.html#otheralter). All the changes of one table in a plan
  are coalesced into **one** rebuild:

  ```sql
  -- rebuild "users": change column "balance" to type numeric(12, 2)   -- why (comment, not executed)
  PRAGMA legacy_alter_table = ON
  CREATE TABLE "__chetah_new_users" (…)                                 -- the declared table
  INSERT INTO "__chetah_new_users" (…) SELECT … FROM "users"            -- every column both sides have
  DROP TABLE "users"
  ALTER TABLE "__chetah_new_users" RENAME TO "users"
  CREATE INDEX …                                                        -- every declared index of the table
  PRAGMA legacy_alter_table = OFF
  ```

  The `-- rebuild` comments keep the change (and its destructive reason) in the journal and the diff; the executed
  statements follow them. Renames in the same plan run natively first; columns are copied by their new names.
  Foreign keys are **off** for the run, so dropping the old table never cascades into child rows or violates
  references from other tables. `legacy_alter_table` keeps views and triggers elsewhere that mention the table valid
  across the drop.
- **Checked before commit:** `PRAGMA foreign_key_check` runs before each migration is released. A violation (a rebuild
  that orphaned rows, a new foreign key the data does not satisfy) rolls the migration back. The whole database must be
  foreign-key consistent for a migration to commit; one that already has violations (written with enforcement off) must be
  repaired first. Foreign keys are on again after the run, and on every connection the provider opens.
- Metadata lives in `__chetah_migrations` and `__chetah_objects` (the identity registry). Tables starting with
  `__chetah_` or `sqlite_` are reserved and never read as application tables.

### Locking and transactions

Every `diff` (except `--check`), `apply` and `repair` takes SQLite's write lock with `BEGIN IMMEDIATE` and holds it
for the whole run. A second migrator waits for the connection's busy timeout (`Default Timeout`, 30 s by default) and
then fails with *Another migration run holds the migration lock*; readers and `--check` runs are not blocked.
Each migration is a `SAVEPOINT` inside that transaction: a failing statement, or a foreign-key violation, rolls that
migration back (the database, the applied-state row and the identity registry together), leaves the failure marker, and
the next `apply` offers `--retry-failed` / `repair` exactly as on PostgreSQL. Migrations that already succeeded in the
same run are kept; a crash rolls the whole run back. DDL is transactional in SQLite.

### Existing databases

A file created elsewhere is read through `sqlite_schema` and the `table_xinfo`, `index_list`, `index_xinfo` and
`foreign_key_list` PRAGMAs, plus a parse of each table's `CREATE TABLE` text for what the PRAGMAs cannot tell. Adoption
records a baseline and runs no DDL.

A relation that a rebuild could not reproduce is an *unexpressible relation*: never diffed, never altered or dropped, and
refused (`"audit" exists as a table with CHECK constraints, which the schema file cannot express`) when the schema declares
its name. These are: views, virtual tables and their shadow tables, `WITHOUT ROWID` and `STRICT` tables, tables with
generated columns, and tables using `CHECK` (other than an enum's), `COLLATE`, `ON CONFLICT` or `DEFERRABLE` foreign keys.

Triggers and indexes the schema cannot describe (partial, expression, descending or collated) are *foreign objects*:
they block dropping their table or column, and they block a rebuild of their table (`must be rebuilt, which would
silently drop trigger "x"`): drop or recreate them by hand. Views and triggers on other tables survive a rebuild.

### Not supported — refused with the path of each declaration

| Declaration | Why |
|---|---|
| arrays, `json`, `jsonb`, `date`, `time`, `timetz`, `interval`, domains, composite and other user-defined types | no storage convention (`has no SQLite storage convention`) |
| generated columns | the expression is PostgreSQL SQL and is not translated |
| `CHECK` constraints | the expression is PostgreSQL SQL and is not translated or managed (an enum's `CHECK` is generated) |
| sequences, materialized views | SQLite has neither |
| views | the query is PostgreSQL SQL and is not translated |
| non-default schemas (tables, enums, references) | SQLite has no schemas |
| identity `ALWAYS` / `start` / `increment`; identity that is not the sole integer primary key | SQLite semantics differ |
| a default without an exact equivalent | see Defaults |
| `MATCH FULL` / `PARTIAL` foreign keys | parsed but not enforced by SQLite |
| deferrable foreign keys | not recoverable from SQLite's catalog |
| `NULLS NOT DISTINCT` (unique, index) | SQLite does not have it |
| expression, partial, covering, non-btree, descending or operator-class indexes | the catalog cannot read them back |
| table or column names starting with `sqlite_` or `__chetah_` | reserved |

### Known limits

- Rebuilds copy rows with `INSERT … SELECT` and rely on column affinity: a lossy type change (confirmed as
  destructive) can store values the new type would not accept, and a `CHECK` or `UNIQUE` violation fails and rolls back.
- Rowids of tables without an `INTEGER PRIMARY KEY` are renumbered by a rebuild.
- A view that mentions a column a migration renamed or dropped is not rewritten; it breaks when queried.
- The in-place `ADD COLUMN` of a `NOT NULL` column with `DEFAULT NULL` is not detected and fails at apply (rolled back).
