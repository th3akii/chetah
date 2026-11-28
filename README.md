<img src="https://raw.githubusercontent.com/th3akii/chetah/main/icons/chetah-logo-128.png" alt="Chetah logo" width="96" align="right">

# Chetah

A schema-first .NET ORM for PostgreSQL and SQLite. One JSON file declares the tables; the
`chetah` tool migrates the database to match it and generates typed C# models; the query
builders compile LINQ-style expressions to parameterized SQL.

Pre-1.0: pin the versions you tested. Requires .NET 10.

## Packages

| Package | Install when | Brings in |
|---|---|---|
| `Chetah.Postgres` | your app talks to PostgreSQL | `Chetah.Core`, `Npgsql` |
| `Chetah.Sqlite` | your app talks to SQLite | `Chetah.Core`, `Microsoft.Data.Sqlite` |
| `Chetah.Core` | you reference only the provider-independent API (query model, schema parser) | — |
| `Chetah.Cli` | once per machine: the `chetah` .NET tool | — (both providers are bundled) |

Install one provider; NuGet resolves the matching `Chetah.Core` (pinned to the same version).
Migrations run through the `chetah` tool, so there is no separate migration package.

```sh
dotnet tool install --global Chetah.Cli
dotnet add package Chetah.Postgres     # or: dotnet add package Chetah.Sqlite
```

## Quick start

```sh
chetah init --provider sqlite          # or postgres: writes chetah/chetah.json and chetah/schema.json
export CHETAH_CONNECTION_STRING="Data Source=app.db"
chetah migrate diff                    # print the DDL the database needs
chetah migrate apply                   # apply it
chetah generate                        # write typed models to chetah/Generated/
chetah                                 # no arguments on a terminal: the interactive menu
```

```csharp
using Chetah.Generated;
using Chetah.Sqlite;                   // Chetah.Postgres → PostgresDb

await using var db = new SqliteDb(
    Environment.GetEnvironmentVariable("CHETAH_CONNECTION_STRING")!, ChetahSchema.Bindings);

var adults = await db.Select<User>()
    .Where(u => u.Age >= 18)
    .OrderBy(u => u.Name)
    .ToListAsync();
```

## Documentation

- [Installing the packages and the tool](docs/guide/installation.md) — Core resolution, local tools, macOS/Homebrew, a project from zero
- [Getting started on PostgreSQL](docs/guide/postgresql.md) · [on SQLite](docs/guide/sqlite.md)
- [The `chetah` CLI and TUI](docs/reference/cli.md) — commands, `chetah.json`, exit codes, CI
- [Writing a schema](docs/guide/writing-a-schema.md)
- [All documentation](docs/README.md)
