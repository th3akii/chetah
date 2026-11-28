# Chetah documentation

Chetah is a schema-first .NET ORM for PostgreSQL and SQLite: one declaration file
defines the tables, the generator produces typed models from it, and the migration
tool keeps the database in step with it. The `chetah` command line (and its menu when
run without arguments) drives both; see [reference/cli.md](reference/cli.md).

This folder is organised by what you are trying to do.

```text
docs/
  guide/       how to write a schema, and how the workflow runs
  reference/   how the tooling and the query API behave, in detail
  project/     what is planned (roadmap) and why things are the way they are (decisions)
  notes/       what is broken or missing, and designs not yet implemented
```

## Start here

| I want to… | Read |
|---|---|
| install the packages and the `chetah` tool, use Chetah from my own project, fix "You must install .NET" on macOS | [guide/installation.md](guide/installation.md) |
| start from zero on PostgreSQL (install, init, migrate, generate, query, transactions) | [guide/postgresql.md](guide/postgresql.md) |
| start from zero on SQLite, or move between the two (file / in-memory databases, storage, differences) | [guide/sqlite.md](guide/sqlite.md) |
| write or change `chetah/schema.json` | [guide/writing-a-schema.md](guide/writing-a-schema.md) |
| read rows (filter, project, order, page, join, group, count) | [guide/select.md](guide/select.md) |
| insert rows, use defaults, upsert, return inserted rows | [guide/insert.md](guide/insert.md) |
| change rows, assign values or expressions, update from joined tables | [guide/update.md](guide/update.md) |
| remove rows, delete using joined tables | [guide/delete.md](guide/delete.md) |
| run `chetah`: commands, `chetah.json`, JSON output, exit codes, CI flags, the TUI | [reference/cli.md](reference/cli.md) |
| understand the diff/apply workflow, ids, gates and history | [reference/schema-tooling.md](reference/schema-tooling.md) |
| know exactly how SQLite differs from PostgreSQL (constructs, storage, migrations) | [reference/sqlite.md](reference/sqlite.md) |
| run Chetah against remote libSQL / Turso | [reference/turso.md](reference/turso.md) |
| use the generated models and the query API | [reference/typed-models.md](reference/typed-models.md), [reference/basic-select.md](reference/basic-select.md) |
| know what the project is for | [project/spec.md](project/spec.md) |
| know why something is the way it is | [project/decisions.md](project/decisions.md) |
| see what is planned or delivered | [project/roadmap.md](project/roadmap.md) |
| know what is unsupported, and whether it is safe to ignore | [notes/migration-limitations.md](notes/migration-limitations.md) |
| see the confirmed bugs from the pre-release correctness audit | [notes/correctness-audit-2026-11-11.md](notes/correctness-audit-2026-11-11.md) |
| understand a design that is not implemented yet | [notes/constraint-metadata.md](notes/constraint-metadata.md) |

## The folders

**`guide/`** — task-oriented, for people writing the project. Everything a schema
author needs (the complete property reference, rules, cookbook, common mistakes)
is in [guide/writing-a-schema.md](guide/writing-a-schema.md), which is also the
file to hand an AI assistant: it ends with an explicit rule set and a template.
Two provider guides walk the whole flow — [guide/postgresql.md](guide/postgresql.md) and
[guide/sqlite.md](guide/sqlite.md) — and there is one guide per statement:
[guide/select.md](guide/select.md) (terminals,
filters, projections, ordering, paging, joins, grouping),
[guide/insert.md](guide/insert.md) (defaults, multi-row, conflicts),
[guide/update.md](guide/update.md) (assignments, scoping, `UPDATE … FROM`) and
[guide/delete.md](guide/delete.md) (scoping, `DELETE … USING`). UPDATE and DELETE
reuse SELECT's `Where` and join rules, and all three writes share `RETURNING`.

**`reference/`** — behaviour that is already implemented, described precisely:
the migration tool (diff, identities, history, safety gates), the generated
models, and the query API.

**`project/`** — the why and the when: the original specification, the roadmap
with its delivery status, and the decision log (D001…D015) with rationale and
revisit triggers.

**`notes/`** — working documents: the register of known limitations and bugs
(with reproductions, severity and suggested fixes), and designs that are planned
but not built.

Conventions: file names are lowercase with hyphens; a document states its status
(delivered / planned / open) near the top; cross-links are relative so the folder
can be moved as a unit.
