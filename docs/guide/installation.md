# Installing Chetah in a .NET project

> **Status:** delivered · packages, the `chetah` tool, dependency resolution, a project outside this
> repository from zero, local feeds, versioning. Related: [`postgresql.md`](postgresql.md) ·
> [`sqlite.md`](sqlite.md) · [`cli.md`](../reference/cli.md)

Chetah ships as four NuGet packages with one shared version. Requires the .NET 10 SDK.

| Package | Kind | Contains | Depends on |
|---|---|---|---|
| `Chetah.Postgres` | library | `PostgresDb`, the PostgreSQL compiler and provider | `Chetah.Core` (same version), `Npgsql` |
| `Chetah.Sqlite` | library | `SqliteDb`, the SQLite compiler and provider | `Chetah.Core` (same version), `Microsoft.Data.Sqlite` |
| `Chetah.Core` | library | query builders, SQL compiler base, schema model and `SchemaParser` (`Chetah.Schemas`), runtime | — |
| `Chetah.Cli` | .NET tool `chetah` | migrations, generator, TUI; both providers bundled | — |

## Install a provider

```sh
dotnet add package Chetah.Postgres     # PostgreSQL
dotnet add package Chetah.Sqlite       # SQLite
```

Install one (or both, if the app talks to both). Do not add `Chetah.Core` yourself: the provider
declares it as a dependency pinned to its own version (`[0.1.0]`), so NuGet restores exactly the
Core it was built with. The resulting project file holds a single reference:

```xml
<ItemGroup>
  <PackageReference Include="Chetah.Sqlite" Version="0.1.0" />
</ItemGroup>
```

Reference `Chetah.Core` directly only for code that must not depend on a provider (for example a
library that parses schema files with `SchemaParser`); keep it at the providers' version.

There is no migration package. The migration engine is part of `Chetah.Core` and runs through the
`chetah` tool, which carries its own copy of Core and both providers.

## Install the tool

Once per machine:

```sh
dotnet tool install --global Chetah.Cli
chetah --help
dotnet tool update --global Chetah.Cli     # later
```

Or pinned per repository, so CI and every developer run the same version:

```sh
dotnet new tool-manifest                   # once: .config/dotnet-tools.json
dotnet tool install Chetah.Cli
dotnet chetah migrate diff                 # same as: dotnet tool run chetah migrate diff
```

The tool does not load anything from your project: it bundles both providers and selects one from
`"provider"` in `chetah/chetah.json`, `--provider`, or the connection string. One global install
serves PostgreSQL and SQLite projects alike.

### macOS with Homebrew's .NET

A global tool started as `chetah` is a native launcher (apphost) that has to find the .NET runtime.
It looks at `DOTNET_ROOT`, then at the location registered in `/etc/dotnet/install_location_<arch>`,
then at `/usr/local/share/dotnet`. Homebrew installs .NET elsewhere and its `dotnet` command is a
script that sets `DOTNET_ROOT` only for itself, so the launcher fails with
*You must install .NET to run this application*. This is the machine's setup, not the package:
every framework-dependent tool behaves the same. Point `DOTNET_ROOT` at Homebrew's `libexec`
folder (not `bin`) in the shell profile:

```sh
# ~/.zshrc — opt/ survives Homebrew upgrades; adjust dotnet@10 to the formula you installed
export DOTNET_ROOT="$(brew --prefix dotnet@10)/libexec"
export PATH="$PATH:$HOME/.dotnet/tools"
```

A stale `/etc/dotnet/install_location_arm64` left by an earlier official installer does not help:
it names `/usr/local/share/dotnet`, which no longer exists. A local tool (`dotnet tool run
chetah`) runs through the `dotnet` command and needs neither setting.

## A new project from zero

```sh
dotnet new console -n MyApp && cd MyApp
dotnet add package Chetah.Sqlite           # or Chetah.Postgres

chetah init --provider sqlite              # chetah/chetah.json, chetah/schema.json, JSON Schemas
echo 'CHETAH_CONNECTION_STRING="Data Source=app.db"' > .env   # keep .env out of git
```

In a terminal, a bare `chetah init` asks for the provider and the connection string and offers
to run the `dotnet add package` step for you; the commands above are its scriptable equivalent.

Edit `chetah/schema.json` (see [`writing-a-schema.md`](writing-a-schema.md)), then:

```sh
chetah migrate diff        # preview the DDL; writes the "$id" members into schema.json
chetah migrate apply       # apply it; the journal goes to chetah/migrations/
chetah generate            # typed models into chetah/Generated/, namespace Chetah.Generated
```

The generated files sit inside the project folder, so the SDK compiles them with no further
setup; they reference only types from `Chetah.Core`, which the provider brought in:

```csharp
using Chetah.Generated;
using Chetah.Sqlite;

await using var db = new SqliteDb(
    Environment.GetEnvironmentVariable("CHETAH_CONNECTION_STRING")!, ChetahSchema.Bindings);

await db.Insert<User>().Values(new { Name = "Ada" }).ExecuteAsync();
var users = await db.Select<User>().OrderBy(u => u.Name).ToListAsync();
```

The application does not read `.env`; set `CHETAH_CONNECTION_STRING` in its environment (or pass
the string from your own configuration). Commit `chetah/` — configuration, schema, migrations and
generated models; the connection string is never written there. The rest of the workflow
(`--check` in CI, destructive changes, repair) is in [`cli.md`](../reference/cli.md) and
[`schema-tooling.md`](../reference/schema-tooling.md).

## Packages built from source

To try unreleased changes, pack the repository into a folder and use it as a feed:

```sh
dotnet pack Chetah.slnx -c Release -o ~/chetah-feed          # in the Chetah repository
dotnet tool install --global Chetah.Cli --add-source ~/chetah-feed --version 0.1.0
dotnet add package Chetah.Sqlite --source ~/chetah-feed --version 0.1.0   # in your project
```

NuGet caches packages by id and version in `~/.nuget/packages`; after repacking the same version,
remove `~/.nuget/packages/chetah.*` or the old files are used.

## Versions

All four packages share one version, set once in `Directory.Build.props` (`<Version>`). Pre-1.0,
the API, `chetah.json` and the CLI's JSON output may change between minor versions: pin the version
you tested and keep the tool and the provider on the same one, because generated code and
migrations are produced by the tool and run by the provider.
