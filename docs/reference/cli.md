# The `chetah` CLI and TUI

> **Status:** Delivered 2026-11-12 in `src/Chetah.Cli` (`chetah`), version **0.1.0**; moved to the
> single-project layout in decision [D015](../project/decisions.md). `chetah` is the only executable:
> migrations (`chetah migrate …`) and the C# generator (`chetah generate`) live here. Pre-1.0, so
> commands, `chetah.json` and the JSON envelope may still change. The migration behaviour behind
> `migrate diff/apply/repair` is described in [`schema-tooling.md`](schema-tooling.md); this page
> covers the command line, configuration, output and exit codes.

`chetah` is one executable with two faces over the same operations:

- **CLI** — `chetah <command> [options]`: deterministic, scriptable, `--json` for
  machines, safe defaults when nobody can answer a prompt.
- **TUI** — `chetah` with no arguments on an interactive terminal: a small
  keyboard menu to configure the project, preview, apply or repair migrations and
  generate models.

## Running it

```sh
dotnet tool install --global Chetah.Cli    # once per machine; or a local tool manifest
chetah --help

# inside this repository, without installing
dotnet run --project src/Chetah.Cli -- <command> [options]
```

The tool bundles both providers and does not load anything from the project it runs in. Installing
it from a local feed, per-repository tool manifests and the macOS/Homebrew `DOTNET_ROOT` setting
are in [`installation.md`](../guide/installation.md).

## Commands

| Command | What it does | Touches the database |
|---|---|---|
| `chetah init` | Creates `chetah/chetah.json`, `chetah/schema.json`, and the two bundled JSON Schemas; refreshes the schemas on later runs. In a terminal without `--provider` it asks instead (see below) | no |
| `chetah config list` | Shows every setting | no |
| `chetah config get <key>` | Prints one setting | no |
| `chetah config set <key> <value>` | Validates and saves one setting (creates `chetah.json` if needed) | no |
| `chetah migrate` | Runs `migrate diff` and then prints its subcommands | reads |
| `chetah migrate diff` | Prints the DDL the database needs; writes missing `"$id"` members | reads |
| `chetah migrate diff --check` | Read-only: no file write, no lock, no internal table. Exit 3 when changes are pending | reads |
| `chetah migrate apply` | Replays pending migrations, records and applies a new one | **writes** |
| `chetah migrate repair` | Replaces the single failed migration with a fresh plan and applies it | **writes** |
| `chetah generate` | Generates the typed C# models | no |

Global options, accepted by every command:

| Option | Meaning |
|---|---|
| `--json` | Print one JSON object on stdout and nothing else. Implies no prompts. |
| `--config <path>` | Use this `chetah.json` (or its directory) instead of the discovered one. |
| `--no-input` | Never prompt, even on a terminal. |

Migration options (`migrate diff`, `migrate apply`, `migrate repair`):
`--schema <path>`, `--migrations <dir>`, `--connection <string>`,
`--provider postgres|sqlite`, `--drop-add <table|table.column>` (repeatable).
`migrate diff` also takes `--check`; `apply` takes `--retry-failed`;
`apply`/`repair` take `--allow-destructive`; `repair` takes `--yes`.
`generate` takes `--schema`, `--out <dir>`, `--namespace <name>`,
`--layout split|single`. Options override `chetah.json`; their paths are relative
to the current directory.

## The project folder

`chetah init` writes:

```text
chetah/
  chetah.json                 # configuration
  schema.json                 # starter schema: one table, edit it
  chetah.schema.json          # JSON Schema for schema.json (completion + validation)
  chetah.config.schema.json   # JSON Schema for chetah.json
```

`chetah init [--provider postgres|sqlite]` (default `postgres`) writes the matching
provider's JSON Schema as `chetah/chetah.schema.json` and `"provider"` into
`chetah.json`; `chetah/schema.json` always points at `./chetah.schema.json`.
The two contracts live in [`schemas/`](../../schemas) —
[`postgres.schema.json`](../../schemas/postgres.schema.json) and
[`sqlite.schema.json`](../../schemas/sqlite.schema.json) — and are embedded in the
tool, so a project gets a copy rather than a path into the package. The SQLite
contract narrows the language to what the SQLite provider executes (see
[`sqlite.md`](sqlite.md#ide-validation-while-typing)); the configuration schema is
`src/Chetah.Cli/Schemas/chetah.config.schema.json`.

Rerunning `chetah init` refreshes `chetah/chetah.schema.json` for the project's
configured provider (an existing `chetah.json` wins over the option); `config set
provider` also rewrites it, when that file exists. Neither overwrites `chetah.json`
or `schema.json` unless `--force` (which rewrites `chetah.json` only).

Discovery, in order:

1. `--config <path>`, which must exist;
2. `chetah/chetah.json` in the current directory or the nearest parent;
3. `../chetah.json` in the current directory, for projects created before the
   folder layout.

### Interactive `init`

`chetah init` without `--provider`, on a terminal (stdin and stdout not redirected,
`CI` unset, no `--json`/`--no-input`), asks:

1. the provider, `postgres` or `sqlite` (default `postgres`); when `chetah.json`
   exists it first asks whether to overwrite it (default no) and, if kept, uses
   the file's provider without asking;
2. a connection string, appended to `.env` at the project root as
   `<connectionEnv>=<value>`; skipped when empty or when `.env` already defines
   the variable (masked for PostgreSQL);
3. whether to add the provider's package (`Chetah.Postgres` or `Chetah.Sqlite`,
   same version as the tool) with `dotnet add <project> package`. Offered only
   when the init directory holds exactly one `*.csproj`; with none or several,
   or when declined, it prints the command to run. A failed `dotnet add` exits 1
   after the project files were written.

With `--provider`, or anywhere prompts are impossible, `init` never asks and
behaves as described above. The TUI's "Initialize project" ends with the same
package step.

## Configuration: `chetah/chetah.json`

```json
{
  "$schema": "./chetah.config.schema.json",
  "provider": "sqlite",
  "schema": "schema.json",
  "migrations": "migrations",
  "connectionEnv": "CHETAH_CONNECTION_STRING",
  "generate": {
    "out": "Generated",
    "namespace": "Chetah.Generated",
    "layout": "split"
  }
}
```

- Paths are relative to the directory that holds `chetah.json` (`chetah/`), so
  the defaults above mean `chetah/schema.json`, `chetah/migrations/` and
  `chetah/Generated/`.
- `"$schema"` is optional: with it, VS Code and other editors offer completion,
  hover descriptions and validation without an extension.
- **The connection string is never stored.** `connectionEnv` names the environment
  variable that holds it, so the file is safe to commit. A `"connection"` key is
  rejected when the file loads.
- `provider` is `postgres` or `sqlite`. When it is absent the provider is inferred
  from the connection string: `Data Source=`/`DataSource=`/`Filename=` or a bare
  `*.db`, `*.sqlite`, `*.sqlite3`, `*.db3` path → SQLite; `Host=`, `Server=`,
  `postgres://`, `postgresql://` → PostgreSQL. A string that names neither is a
  usage error asking for `provider` or `--provider`.
- Unknown keys and invalid values (provider, layout, namespace, variable name)
  are rejected when the file is loaded and when a value is set, with exit code 2.
- `config set` rewrites the file; it is plain JSON, without comments.
- Without any `chetah.json`, the defaults apply, except that migrations live in
  `migrations/` beside the schema file.

## `.env`

Before resolving the connection string, `chetah` loads `.env` from the project
root — the directory holding the `chetah/` folder, or the directory holding
`chetah.json` in the fallback layout:

```sh
# .env — keep it out of git
export CHETAH_CONNECTION_STRING="Host=localhost;Database=app;Username=me"
```

`KEY=VALUE` lines, `#` comments, an optional `export ` prefix and single- or
double-quoted values are understood. A variable already set in the process
environment wins, and a missing file is ignored. `--connection` still overrides
both for one run.

## Safety without a terminal

Every safety gate is the migration engine's own (see
[`schema-tooling.md`](schema-tooling.md)); the CLI only decides who answers it.
On an interactive terminal, `chetah` asks: destructive statements and a repair
replacement need a typed `yes`; a previously failed migration offers Retry,
Repair or Cancel. A run is **non-interactive** when input or output is
redirected, `CI` is set, `--json` or `--no-input` is given. Then the answers come
only from flags, and a missing flag is a refusal:

| Situation | Without the flag | Flag |
|---|---|---|
| Plan contains destructive statements (drops, narrowing, recorded destructive replay) | refuse, exit 1, nothing written | `--allow-destructive` |
| A pending migration failed before | refuse, exit 1, names both flags | `migrate apply --retry-failed` replays it unchanged; `migrate repair --yes` replaces it |
| Repair replacement | refuse, exit 1, nothing modified | `migrate repair --yes` |

Blocked statements (objects the schema file cannot express, a `NOT NULL` column
without a default added to a table that has rows, `SET NOT NULL` on a column
holding NULLs) and history conflicts are refused regardless of flags.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success. `migrate diff --check`: the database matches the schema. |
| 1 | The command ran and failed or refused: database error, rolled-back migration, unconfirmed destructive change, invalid schema, history conflict. |
| 2 | Usage or configuration error: bad arguments, invalid `chetah.json`, unknown provider, missing schema file or connection string. Nothing was run. |
| 3 | `migrate diff --check` found pending changes. |
| 130 | Canceled with Ctrl+C. An open migration transaction is rolled back. |

## JSON output

With `--json`, stdout carries exactly one JSON object — no colors, prompts or
progress — and the exit code is the same as without it:

```json
{
  "command": "migrate diff",
  "ok": false,
  "exitCode": 3,
  "error": null,
  "messages": [
    "Read-only: 3 missing \"$id\" member(s) would be written to /work/chetah/schema.json: users, users.id, users.name.",
    "-- safe",
    "CREATE TABLE \"users\" (...);",
    "",
    "1 statement(s); nothing was written."
  ],
  "data": {
    "provider": "postgres",
    "schema": "/work/chetah/schema.json",
    "migrations": "/work/chetah/migrations",
    "changesPending": true,
    "statements": [
      { "sql": "CREATE TABLE \"users\" (...)", "destructive": false, "reason": null, "refusal": null }
    ],
    "applied": []
  }
}
```

- `messages` is the human log, line by line, without colors.
- `data` per command: migrations as above (`provider` is the resolved provider;
  `applied` lists committed migration ids in order); `generate` →
  `outputDirectory`, `namespace`, `layout`, `written`, `deleted`, `preserved`;
  `init` → `configPath`, `created`; `config list` → `configPath`, `exists`,
  `values`; `config get` → `key`, `value`; `config set` → `configPath`, `key`,
  `value`.
- `error` is set for usage errors and exceptions (e.g. `Database error: …`);
  `data` may be null then. Argument errors produce the same envelope with exit 2.
- `chetah migrate` with `--json` is `migrate diff` with `--json`: the help text is
  omitted so stdout stays one object.

## CI recipes

```sh
# Gate a pull request on schema drift (exit 3 = migration pending)
chetah migrate diff --check --json > drift.json

# Deploy: apply, accepting destructive changes that were reviewed in the PR
CHETAH_CONNECTION_STRING=... chetah migrate apply --no-input --allow-destructive

# Regenerate models and fail when the checked-in ones are stale
chetah generate && git diff --exit-code chetah/Generated/
```

## The TUI

`chetah` with no arguments on an interactive terminal opens a menu (arrow keys,
Enter):

- **Preview migration** — read-only `migrate diff --check` behind a spinner,
  shown as a count of safe, destructive and refused statements, then one colored
  block per statement with its reason.
- **Apply migrations** — the preview, a confirmation naming the target
  (`host:port/database`, never the password), then `migrate apply` with the
  interactive gates; the run's log follows, closed by a green or red verdict line
  naming the applied migrations.
- **Repair failed migration** — `migrate repair` with the interactive gates.
- **Generate models** — shows schema, output directory, namespace and layout,
  then generates and lists each file written, removed or kept.
- **Configure project** / **Initialize project** — edit `chetah/chetah.json` key
  by key with the same validation as `config set`, or create the project folder.

Each action starts on a fresh screen under a header panel — configuration file,
provider, schema (flagged when missing), migrations directory with the number of
recorded and failed migrations (read from the journal, without connecting), and
the database target or the unset connection variable — and ends with
*Press Enter to return to the menu*. Ctrl+C exits with 130. Redirected or dumb
terminals never get the TUI: `chetah` without arguments then prints help and
exits 2. Colors follow the terminal; `NO_COLOR` disables them.
