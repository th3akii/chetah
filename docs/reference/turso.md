# Turso / libSQL

> **Status:** not implemented — architecture ready. A future `Chetah.Turso` package is a connection-source swap over
> `Chetah.Sqlite`: same compiler, same parameter binder, same reader normalization, no second SQL dialect.

Turso is SQLite served over the network (Hrana `/v2/pipeline`). `Chetah.Sqlite` already takes connections from a
factory, so nothing in the query stack is SQLite-local — only the driver changes.

## Why Microsoft.Data.Sqlite cannot do this

Not a configuration problem: `Microsoft.Data.Sqlite` is a local-file wrapper, and `Data Source` is parsed as a *path*
(<https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/connection-strings>). SQLite itself has no wire
protocol to speak (<https://www.sqlite.org/whentouse.html>). Verified with `Microsoft.Data.Sqlite` 11.0.0 on .NET 10:

```text
Data Source=libsql://example-org.turso.io   -> SqliteException: SQLite Error 14: 'unable to open database file'.
Data Source=https://example-org.turso.io    -> SqliteException: SQLite Error 14: 'unable to open database file'.
Auth Token=eyJ;Data Source=libsql://…       -> ArgumentException: Connection string keyword 'auth token' is not supported.
```

Error 14 is `SQLITE_CANTOPEN` — the URL became a relative file path. `Microsoft.Data.Sqlite` stays correct for
`Chetah.Sqlite` (local files, shared in-memory) and cannot back a remote provider.

## Drivers

| Package | Version | ADO.NET (`DbConnection`/`DbCommand`/`DbDataReader`/`DbParameter`/`DbTransaction`) | Remote `libsql://`/`https://` | Notes |
|---|---|---|---|---|
| `Turso.Data.Sqlite.Provider` | 0.8.3 | yes — all five, `SqliteFactory : DbProviderFactory` | yes, `Auth Token`, Hrana `/v2/pipeline`, `ws`/`wss`, `Tls=False` | Turso-authored, official repo, pre-1.0; `Turso.Data.Native` is 160 MB even for remote-only use |
| `Nelknet.LibSQL.Data` | 0.2.13 | yes | yes (`Data Source=https://…;Auth Token=…`) | Fallback; natives only `linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64` (no `osx-x64`, no `win-arm64`) |
| `TursoSync` | 1.9.3 | yes | sync/push-pull only, not a query protocol | Complementary to the above, not a replacement |
| `Libsql.Client` | 0.5.1 | **no** (own object model) | yes, but no transactions, positional params only | Stale (2025-08), still named by Turso's docs |
| `Turso.Serverless.Client` | 0.8.3 | **no** (`TursoServerlessConnection : Object`) | yes, `/v3/pipeline` | Would need a ~600–900 line ADO.NET shim — rejected |
| `EfTurso.Data` | 0.0.7-alpha | claims yes | yes | Alpha, one author — not a dependency |

- <https://www.nuget.org/packages/Turso.Data.Sqlite.Provider> · <https://github.com/tursodatabase/turso/blob/main/bindings/dotnet/Readme.md>
- <https://www.nuget.org/packages/Nelknet.LibSQL.Data> · <https://github.com/nelknet/Nelknet.LibSQL>
- <https://www.nuget.org/packages/TursoSync> · <https://www.nuget.org/packages/Libsql.Client> ·
  <https://www.nuget.org/packages/Turso.Serverless.Client> · <https://www.nuget.org/packages/EfTurso.Data>
- Protocol references (only if a driver ever had to be written — it must not): [HTTP v2](https://github.com/tursodatabase/libsql/blob/main/docs/HTTP_V2_SPEC.md) ·
  [Hrana 3](https://github.com/tursodatabase/libsql/blob/main/docs/HRANA_3_SPEC.md) · [Turso HTTP pipeline](https://docs.turso.tech/sdk/http/reference)

Pick the first one unless it churns; pin an exact version (NuGet lags the repo by a patch release).

## How a future `Chetah.Turso` plugs in

`Chetah.Turso` would reference `Chetah.Core`, `Chetah.Sqlite` and `Turso.Data.Sqlite.Provider`, and contain a
`DatabaseProvider` subclass plus its own `ChetahDb` — nothing else:

```csharp
// Chetah.Turso, sketch
var provider = new SqliteProvider(async ct =>
{
    var connection = new Turso.Data.Sqlite.SqliteConnection(
        $"Data Source={url};Auth Token={token}");   // or libsql://127.0.0.1:8080;Tls=False locally
    await connection.OpenAsync(ct);
    await using var pragma = connection.CreateCommand();
    pragma.CommandText = "PRAGMA foreign_keys = ON";
    await pragma.ExecuteNonQueryAsync(ct);
    return connection;                              // opened, configured; SqliteProvider just hands it out
});
await using var db = new TursoDb(provider, ChetahSchema.Bindings);
```

What is reused unchanged:

| Piece | Why it already works |
|---|---|
| `SqliteSqlCompiler` (via `SqliteProvider.Compiler`) | SQLite SQL is the same on the server; `Capabilities` (`SupportsReturning`, `SupportsUpdateFrom`, no `SupportsDeleteUsing`) are server facts, not driver ones |
| `SqliteProvider.ResolveParameters` | binds only `DbType.Int64`/`DbType.String`, so all SQLite storage conventions hold |
| `SqliteProvider.BindParameters` | builds parameters with `command.CreateParameter()` — the driver's own `DbParameter` type |
| `SqliteProvider.WrapReader` → `SqliteReader` | reads through `DbDataReader` only, including `GetDataTypeName` for the `timestamptz` Kind |
| `Chetah.Sqlite` refuses nothing extra | private in-memory is refused in the connection-string constructor, which the factory constructor does not use |

A `TursoDb : ChetahDb` is needed only because `SqliteDb`'s provider-taking constructor is private; `ChetahDb`'s
`protected ChetahDb(DatabaseProvider, IReadOnlyDictionary<Type, ITableBinding>?)` is directly usable.

## Constraints that keep it possible

- **Binder and reader stay on `DbParameter` / `DbDataReader`.** A cast to `Microsoft.Data.Sqlite.SqliteParameter` or
  `SqliteDataReader` would throw on the Turso types (different assembly, different type). This is a hard blocker, not
  style.
- **`Guid`, `DateTime` and `decimal` are bound as TEXT explicitly**, never left to a driver's `DateTimeKind`,
  `DateTimeFormat` or `BinaryGUID` options (Turso's defaults are `Unspecified` and empty; `BinaryGUID=True` would make
  a `Guid` a BLOB).
- **The factory constructor bypasses the shared in-memory keep-alive.** `SqliteProvider(Func<CancellationToken,
  ValueTask<DbConnection>>)` sets neither a connection string nor a keep-alive, so a remote provider inherits no local
  lifetime logic; the factory owns opening and configuration (foreign keys on).
- **`OpenConnectionAsync` stays the only connection seam.** No provider ever builds the connection string for a
  custom factory.
- **Remote transport failures arrive as `HttpRequestException`, not `DbException`** (verified: `OpenAsync` succeeds
  lazily against an unreachable host; the first command throws). Chetah does not translate provider exceptions today —
  document it, do not wrap it.

## Open questions for a live server

| Question | Why it matters | How to check |
|---|---|---|
| Remote transactions | `SqliteTransaction` routes to `Turso.TursoTransaction` over a Hrana baton; multi-connection behaviour untested | `BeginTransaction` + two statements, rollback, savepoints |
| `RETURNING` | Chetah's inserts/updates/deletes rely on it; the SQL text runs on the server engine (<https://docs.turso.tech/sql-reference/statements/insert>) | `INSERT … RETURNING`, `UPDATE … RETURNING`, multi-row |
| `PRAGMA` / `sqlite_schema` for migrations | The `Chetah.Sqlite` migration catalog reads `sqlite_schema`, `PRAGMA table_info`/`foreign_key_list`/`index_list` and rebuilds tables | run `diff --check` against a `turso dev` server |
| Declared types for `timestamptz` | `SqliteReader` decides `DateTimeKind` from `GetDataTypeName`; if Turso returns no decltype, instants read back `Unspecified` | create a `timestamptz`-declared column, read `GetDataTypeName` |
| `DbBatch` | `CanCreateBatch` was `False` on `:memory:` ([inference] remote-only) — irrelevant unless Chetah adopts batches | n/a today |

Compatibility notes per statement: <https://docs.turso.tech/sql-reference/compatibility> (from
<https://github.com/tursodatabase/turso/blob/main/COMPAT.md>).

## Test plan

- `turso dev` serves a local libSQL server on `http://127.0.0.1:8080`
  (<https://docs.turso.tech/local-development>); reach it with `Data Source=libsql://127.0.0.1:8080;Tls=False` and no
  token, because a token only requires HTTPS on non-loopback hosts.
- Gate every live test on `CHETAH_TURSO_URL` / `CHETAH_TURSO_TOKEN` and `Skip` when absent, the same way
  `MigrationServiceTests` gates on `CHETAH_CONNECTION_STRING`.
- Cases: a round trip per storage convention (`bool`, `int`, `long`, `string`, `Guid`, both `DateTime` kinds,
  `decimal` precision), `Select`/`Insert`/`Update`/`Delete` with `RETURNING`, one transaction rolled back, and a
  catalog read through the `Chetah.Sqlite` migration catalog. Assert that an unreachable host surfaces as `HttpRequestException`.
- Do not add a package dependency until the migration question above is answered — the tests can live behind the
  environment gate in `Chetah.Sqlite.Tests` only once `Chetah.Turso` exists.
