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
