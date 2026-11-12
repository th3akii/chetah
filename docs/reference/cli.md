# The `chetah` CLI and TUI

> **Status:** Delivered 2026-11-12 in `src/Chetah.Cli` (`chetah`), version **0.1.0**: pre-1.0, so
> commands, `chetah.json` and the JSON envelope may still change. Decision record:
> [`decisions.md`](../project/decisions.md) D014. The migration behaviour behind
> `diff`/`apply`/`repair` is described in [`schema-tooling.md`](schema-tooling.md);
> this page covers the command line, configuration, output and exit codes.

`chetah` is one executable with two faces over the same operations:

- **CLI** — `chetah <command> [options]`: deterministic, scriptable, `--json` for
  machines, safe defaults when nobody can answer a prompt.
- **TUI** — `chetah` with no arguments on an interactive terminal: a small
  keyboard menu to configure the project, preview, apply or repair migrations and
  generate models.

The older `chetah-db` and `Chetah.CodeGen` executables still work unchanged.

## Running it

```sh
dotnet run --project src/Chetah.Cli -- <command> [options]

# or as a .NET tool
dotnet pack src/Chetah.Cli -o ./nupkg
dotnet tool install --global --add-source ./nupkg Chetah.Cli --version 0.1.0
chetah --help
```

## Commands

| Command | What it does | Touches the database |
|---|---|---|
| `chetah init` | Writes `chetah.json` and, if missing, a starter schema file | no |
| `chetah config list` | Shows every setting | no |
| `chetah config get <key>` | Prints one setting | no |
| `chetah config set <key> <value>` | Validates and saves one setting (creates `chetah.json` if needed) | no |
| `chetah diff` | Prints the DDL the database needs; writes missing `"$id"` members | reads |
| `chetah diff --check` | Read-only: no file write, no lock, no internal table. Exit 3 when changes are pending | reads |
| `chetah apply` | Replays pending migrations, records and applies a new one | **writes** |
| `chetah repair` | Replaces the single failed migration with a fresh plan and applies it | **writes** |
| `chetah generate` | Generates the typed C# models | no |

Global options, accepted by every command:

| Option | Meaning |
|---|---|
| `--json` | Print one JSON object on stdout and nothing else. Implies no prompts. |
| `--config <path>` | Use this `chetah.json` instead of the one in the current directory. |
| `--no-input` | Never prompt, even on a terminal. |

Migration options (`diff`, `apply`, `repair`): `--schema <path>`,
`--migrations <dir>`, `--connection <string>`, `--drop-add <table|table.column>`
(repeatable). `generate`: `--schema`, `--out <dir>`, `--namespace <name>`,
`--layout split|single`. Options override `chetah.json`; their paths are relative
to the current directory.

## Configuration: `chetah.json`

```json
{
  "schema": "chetah-schema.json",
  "migrations": "migrations",
  "connectionEnv": "CHETAH_CONNECTION_STRING",
  "generate": {
    "out": "Generated",
    "namespace": "Chetah.Generated",
    "layout": "split"
  }
}
```

- Paths are relative to the directory that holds `chetah.json`.
- **The connection string is never stored.** `connectionEnv` names the environment
  variable that holds it, so the file is safe to commit. `--connection` overrides
  it for one run.
- Unknown keys and invalid values (layout, namespace, variable name) are rejected
  when the file is loaded and when a value is set, with exit code 2.
- Without a `chetah.json`, the defaults above apply, except that migrations live
  in `migrations/` beside the schema file — what `chetah-db` does.
- `config set` rewrites the file; it is plain JSON, without comments.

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
| A pending migration failed before | refuse, exit 1, names both flags | `apply --retry-failed` replays it unchanged; `repair --yes` replaces it |
| Repair replacement | refuse, exit 1, nothing modified | `repair --yes` |

Blocked statements (objects the schema file cannot express, a `NOT NULL` column
without a default added to a table that has rows, `SET NOT NULL` on a column
holding NULLs) and history conflicts are refused regardless of flags.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success. `diff --check`: the database matches the schema. |
| 1 | The command ran and failed or refused: database error, rolled-back migration, unconfirmed destructive change, invalid schema, history conflict. |
| 2 | Usage or configuration error: bad arguments, invalid `chetah.json`, missing schema file or connection string. Nothing was run. |
| 3 | `diff --check` found pending changes. |
| 130 | Canceled with Ctrl+C. An open migration transaction is rolled back. |

`chetah-db` keeps its own codes (`diff --check` pending = 1).

## JSON output

With `--json`, stdout carries exactly one JSON object — no colors, prompts or
progress — and the exit code is the same as without it:

```json
{
  "command": "diff",
  "ok": false,
  "exitCode": 3,
  "error": null,
  "messages": [
    "Read-only: 3 missing \"$id\" member(s) would be written to /work/chetah-schema.json: users, users.id, users.name.",
    "-- safe",
    "CREATE TABLE \"users\" (...);",
    "",
    "1 statement(s); nothing was written."
  ],
  "data": {
    "schema": "/work/chetah-schema.json",
    "migrations": "/work/migrations",
    "changesPending": true,
    "statements": [
      { "sql": "CREATE TABLE \"users\" (...)", "destructive": false, "reason": null, "refusal": null }
    ],
    "applied": []
  }
}
```

- `messages` is the human log, line by line, without colors.
- `data` per command: migrations as above (`applied` lists committed migration
  ids in order); `generate` → `outputDirectory`, `namespace`, `layout`,
  `written`, `deleted`, `preserved`; `init` → `configPath`, `created`;
  `config list` → `configPath`, `exists`, `values`; `config get` → `key`,
  `value`; `config set` → `configPath`, `key`, `value`.
- `error` is set for usage errors and exceptions (e.g. `Database error: …`);
  `data` may be null then. Argument errors produce the same envelope with exit 2.

## CI recipes

```sh
# Gate a pull request on schema drift (exit 3 = migration pending)
chetah diff --check --json > drift.json

# Deploy: apply, accepting destructive changes that were reviewed in the PR
CHETAH_CONNECTION_STRING=... chetah apply --no-input --allow-destructive

# Regenerate models and fail when the checked-in ones are stale
chetah generate && git diff --exit-code Generated/
```

## The TUI

`chetah` with no arguments on an interactive terminal opens a menu (arrow keys,
Enter):

- **Preview migration** — read-only `diff --check` behind a spinner, shown as a
  count of safe, destructive and refused statements, then one colored block per
  statement with its reason.
- **Apply migrations** — the preview, a confirmation naming the target
  (`host:port/database`, never the password), then `apply` with the interactive
  gates; the run's log follows, closed by a green or red verdict line naming the
  applied migrations.
- **Repair failed migration** — `repair` with the interactive gates.
- **Generate models** — shows schema, output directory, namespace and layout,
  then generates and lists each file written, removed or kept.
- **Configure project** / **Initialize project** — edit `chetah.json` key by key
  with the same validation as `config set`, or create it.

Each action starts on a fresh screen under a header panel — configuration file,
schema (flagged when missing), migrations directory with the number of recorded
and failed migrations (read from the journal, without connecting), and the
database target or the unset connection variable — and ends with
*Press Enter to return to the menu*. Ctrl+C exits with 130. Redirected or dumb
terminals never get the TUI: `chetah` without arguments then prints help and
exits 2. Colors follow the terminal; `NO_COLOR` disables them.
