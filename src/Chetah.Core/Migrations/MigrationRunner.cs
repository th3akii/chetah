using System.Data.Common;
using System.Globalization;
using Chetah.Schemas;

namespace Chetah.Db;

/// <summary>What to do with a migration that was attempted and rolled back. <see langword="null"/>
/// from the chooser means there is no interactive terminal, so recovery must be explicit.</summary>
internal enum PendingMigrationAction
{
    Retry,
    Repair,
    Cancel,
}

/// <summary>One statement of a plan as a front end presents it. <see cref="Refusal"/> is set when
/// the statement blocks the plan.</summary>
internal sealed record PlannedStatement(string Sql, bool Destructive, string? Reason, string? Refusal);

/// <summary>What a run decided, in structured form, beside the text it writes. Front ends that
/// cannot show text (JSON output, the TUI's preview table) read this instead of parsing messages.</summary>
internal sealed class MigrationReport
{
    /// <summary>The plan the run computed last: the diff, the new migration, or the repair replacement.</summary>
    public List<PlannedStatement> Statements { get; } = [];

    /// <summary>Migration ids this run committed, in order.</summary>
    public List<string> Applied { get; } = [];

    /// <summary>The database differs from the schema: a diff found statements to run.</summary>
    public bool ChangesPending { get; set; }

    internal void Record(MigrationPlan plan)
    {
        Statements.Clear();
        foreach (var operation in plan.Operations)
            Statements.Add(new PlannedStatement(
                operation.Statement,
                operation.Destructive,
                operation.Reason,
                operation.Blocked ? Refusal(operation) : null));
    }

    internal static string Refusal(Operation operation) =>
        operation.Refusal ?? $"would remove {string.Join(", ", operation.Dependents!)}";
}

/// <summary>Runs the three commands: <c>diff</c> prints the catalog comparison, <c>apply</c> records
/// and executes it in one transaction, and <c>repair</c> replaces a migration that failed. The
/// sequence is provider-neutral; catalog reading, DDL spelling, metadata storage, locking and
/// transactions come from the <see cref="IMigrationProvider"/>.</summary>
internal sealed class MigrationRunner
{
    private readonly IMigrationProvider _provider;
    private readonly string _schemaPath;
    private readonly IReadOnlySet<string> _dropAdd;
    private readonly MigrationStore _store;
    private readonly TextWriter _output;
    private readonly Func<IReadOnlyList<Operation>, bool> _confirm;
    private readonly Func<JournalEntry, MigrationFailure, PendingMigrationAction?>? _recover;
    private readonly Func<JournalEntry, bool>? _confirmRepair;
    private readonly bool _check;
    private readonly MigrationReport _report;
    private readonly string _repairCommand;

    /// <param name="provider">Catalog, DDL, metadata storage, lock and transaction strategy.</param>
    /// <param name="schemaPath">The schema file itself: the tool writes missing <c>"$id"</c> members
    /// back into it, because that is where identity has to survive a rename.</param>
    /// <param name="confirm">Destructive confirmation gate; called only when the plan contains
    /// statements that cannot be undone.</param>
    /// <param name="dropAdd">Objects explicitly declared as new (<c>table</c> or <c>table.column</c>),
    /// which resolves "one object gone, one new" into a drop plus an add instead of a rename.</param>
    /// <param name="check">Read-only inspection: no file is written, no DDL runs, no lock is taken and
    /// no internal table is created. Suitable for CI.</param>
    /// <param name="recover">Interactive choice for a migration with a recorded failure. Null, or a
    /// null result, means no confirmation is available: apply refuses instead of waiting for input.</param>
    /// <param name="confirmRepair">Explicit confirmation after the replacement SQL has been printed.
    /// Null means repair is unavailable.</param>
    /// <param name="report">Receives the structured outcome of the run; optional.</param>
    /// <param name="repairCommand">The front end's repair command, suggested when a failed migration
    /// cannot be recovered without input; the schema and migrations paths are appended.</param>
    public MigrationRunner(
        IMigrationProvider provider,
        string schemaPath,
        string migrationsDirectory,
        TextWriter output,
        Func<IReadOnlyList<Operation>, bool> confirm,
        IReadOnlySet<string>? dropAdd = null,
        bool check = false,
        Func<JournalEntry, MigrationFailure, PendingMigrationAction?>? recover = null,
        Func<JournalEntry, bool>? confirmRepair = null,
        MigrationReport? report = null,
        string repairCommand = "chetah migrate repair")
    {
        _provider = provider;
        _schemaPath = schemaPath;
        _dropAdd = dropAdd ?? new HashSet<string>(StringComparer.Ordinal);
        _store = new MigrationStore(migrationsDirectory);
        _output = output;
        _confirm = confirm;
        _check = check;
        _recover = recover;
        _confirmRepair = confirmRepair;
        _report = report ?? new MigrationReport();
        _repairCommand = repairCommand;
    }

    /// <summary>Runs a command, holding the migration lock unless the run is read-only. Acquisition
    /// and release bracket the body, so a pooled session never keeps the lock after the run.</summary>
    private async Task<int> WithLockAsync(
        Func<DbConnection, CancellationToken, Task<int>> body,
        CancellationToken cancellationToken)
    {
        await using var connection = await _provider.OpenAsync(cancellationToken);

        // A read-only run changes nothing, so it needs no lock: in CI it must not queue behind a
        // migration, and it must not make anything wait on it.
        if (!_check)
            await _provider.AcquireLockAsync(connection, cancellationToken);

        try
        {
            return await body(connection, cancellationToken);
        }
        finally
        {
            if (!_check)
                await _provider.ReleaseLockAsync(connection);
        }
    }

    /// <summary>Prints the DDL the catalog comparison produces and writes no DDL. Missing
    /// <c>"$id"</c> members are still persisted to the schema file: identity has to be recorded when
    /// it is decided, or the next run would allocate different ones.</summary>
    public Task<int> DiffAsync(Schema schema, CancellationToken cancellationToken = default) =>
        WithLockAsync((connection, token) => DiffCoreAsync(connection, schema, token), cancellationToken);

    /// <summary>Applies pending journal entries, records new ones, then executes them.
    /// Every migration runs in one transaction together with its applied-state row.</summary>
    public Task<int> ApplyAsync(Schema schema, CancellationToken cancellationToken = default) =>
        WithLockAsync((connection, token) => ApplyCoreAsync(connection, schema, token), cancellationToken);

    /// <summary>Replaces the single pending migration with a fresh plan from the current schema,
    /// then executes it. Refuses when more than one migration is pending, because a replanned
    /// migration would otherwise absorb the later entries.</summary>
    public Task<int> RepairAsync(Schema schema, CancellationToken cancellationToken = default) =>
        WithLockAsync((connection, token) => RepairCoreAsync(connection, schema, token), cancellationToken);

    /// <summary>Reports schema declarations the migration engine cannot manage and returns true when
    /// anything was refused. Nothing is written in that case: a half-managed schema is worse than a
    /// clear stop.</summary>
    private bool RefuseUnsupported(Schema schema)
    {
        var problems = _provider.Dialect.Unsupported(schema);
        if (problems.Count == 0)
            return false;

        _output.WriteLine("This schema declares objects the migration engine cannot manage yet:");
        foreach (var problem in problems)
            _output.WriteLine($"  - {problem}");
        _output.WriteLine("Nothing was written. Remove those declarations, or use them only with code generation.");
        return true;
    }

    /// <summary>Why a statement is refused: the objects it would remove, or the conflict the plan
    /// reported itself.</summary>
    private static string Refusal(Operation operation) => MigrationReport.Refusal(operation);

    private async Task<int> DiffCoreAsync(
        DbConnection connection,
        Schema schema,
        CancellationToken cancellationToken)
    {
        if (RefuseUnsupported(schema))
            return 1;

        // A read-only run reports a history problem but does not act on it; --check turns it into a
        // failing exit code so CI notices before anything is applied.
        var history = History(_store.ReadJournal(), await _provider.ReadAppliedAsync(connection, cancellationToken));
        if (history.Conflicts.Count > 0)
        {
            foreach (var problem in history.Conflicts)
                _output.WriteLine($"warning: {problem}");
        }
        else if (history.UnknownApplied.Count > 0)
        {
            _output.WriteLine(
                "warning: this database has migrations this checkout does not ("
                + string.Join(", ", history.UnknownApplied)
                + "), so no migration can be generated here.");
        }

        var (ids, identities, _) = await ResolveIdentitiesAsync(connection, schema, cancellationToken);
        if (!identities.CanApply)
            return RefuseIdentity(identities);

        // Only now, with identity resolved and consistent, does the run record what it resolved.
        // Not when the history is inconsistent: that database must be reconciled before anything is
        // written on its behalf, including identity metadata.
        if (history.Any)
            _output.WriteLine("Identity members were not written: resolve the history problem first.");
        else
            await PersistIdentitiesAsync(schema, ids, cancellationToken);

        var plan = await ComputePlanAsync(connection, _provider.Dialect.DesiredCatalog(schema), identities, cancellationToken);

        _report.Record(plan);
        _report.ChangesPending = !plan.IsEmpty;

        if (plan.IsEmpty)
        {
            _output.WriteLine($"No changes: {Path.GetFileName(_schemaPath)} matches the live database.");
            // A history problem makes the database unsafe to build on even when the schema agrees.
            return _check && history.Any ? 1 : 0;
        }

        foreach (var operation in plan.Operations)
        {
            if (operation.Blocked)
                _output.WriteLine($"-- refused: {Refusal(operation)}");
            if (operation.Destructive)
                _output.WriteLine($"-- destructive: {operation.Reason}");
            else if (!operation.Blocked)
                _output.WriteLine("-- safe");
            _output.WriteLine(operation.Statement + ";");
            _output.WriteLine();
        }

        _output.WriteLine(plan.Blocked.Count > 0
            ? $"{plan.Operations.Count} statement(s); {plan.Blocked.Count} refused, nothing was written."
            : $"{plan.Operations.Count} statement(s); nothing was written.");

        // A check run reports pending work through its exit code, which is what CI gates on.
        return _check ? 1 : 0;
    }

    private async Task<int> ApplyCoreAsync(
        DbConnection connection,
        Schema schema,
        CancellationToken cancellationToken)
    {
        if (RefuseUnsupported(schema))
            return 1;

        await _provider.EnsureMetadataAsync(connection, cancellationToken);

        var journal = _store.ReadJournal();
        var applied = await _provider.ReadAppliedAsync(connection, cancellationToken);

        // Checked before identities are resolved or written: a database whose history this checkout
        // does not know is not something to build on.
        var history = History(journal, applied);
        if (history.Conflicts.Count > 0)
        {
            _output.WriteLine("Refusing to apply: migration history is inconsistent, so nothing was executed.");
            foreach (var problem in history.Conflicts)
                _output.WriteLine($"  - {problem}");
            _output.WriteLine(
                "Restore the files this database ran, fetch the migrations it already has, or apply from the "
                + "checkout that owns them. History is never rewritten or merged automatically.");
            return 1;
        }

        var pending = journal.Entries.Where(entry => !applied.ContainsKey(entry.Id)).ToArray();

        // The recovery question comes before any file write. Cancel and a non-interactive refusal
        // must leave the schema file byte-identical, and a repair refusal (drift, several pending)
        // must not persist identities on the way to saying no.
        JournalEntry? chosen = null;
        PendingMigrationAction? chosenAction = null;
        foreach (var candidate in pending)
        {
            var candidateFailure = _store.ReadFailure(candidate.Id);
            if (candidateFailure is null)
                continue;

            chosenAction = _recover?.Invoke(candidate, candidateFailure);
            if (chosenAction is null)
            {
                WriteRecoveryHelp(candidate, candidateFailure);
                return 1;
            }

            if (chosenAction == PendingMigrationAction.Cancel)
            {
                _output.WriteLine($"Canceled: {candidate.Id} was not executed and nothing was modified.");
                return 1;
            }

            if (chosenAction == PendingMigrationAction.Repair)
            {
                if (pending.Length > 1)
                {
                    WriteRepairRequiresOnePending(candidate, pending);
                    return 1;
                }

                if (!await VerifyPendingRolledBackAsync(connection, journal, candidate, cancellationToken))
                    return 1;
            }

            chosen = candidate;
            break;
        }

        var desired = _provider.Dialect.DesiredCatalog(schema);

        // Identity is resolved before anything runs: every statement this command executes, replayed
        // or new, records identities in the registry, and that registry must describe the schema
        // file, not a guess.
        var (ids, identities, registry) = await ResolveIdentitiesAsync(connection, schema, cancellationToken);
        if (!identities.CanApply)
            return RefuseIdentity(identities);

        if (history.Any)
            _output.WriteLine("Identity members were not written: resolve the history problem first.");
        else
            await PersistIdentitiesAsync(schema, ids, cancellationToken);

        foreach (var entry in pending)
        {
            var action = entry.Id == chosen?.Id ? chosenAction : null;
            if (action is null && _store.ReadFailure(entry.Id) is { } failure)
            {
                // A second marked entry can only follow an unmarked one here; normal runs have one.
                action = _recover?.Invoke(entry, failure);
                if (action is null)
                {
                    WriteRecoveryHelp(entry, failure);
                    return 1;
                }

                if (action == PendingMigrationAction.Cancel)
                {
                    _output.WriteLine($"Canceled: {entry.Id} was not executed and no migration was modified.");
                    return 1;
                }

                if (action == PendingMigrationAction.Repair)
                {
                    if (pending.Length > 1)
                    {
                        WriteRepairRequiresOnePending(entry, pending);
                        return 1;
                    }

                    if (!await VerifyPendingRolledBackAsync(connection, journal, entry, cancellationToken))
                        return 1;
                }
            }

            if (action == PendingMigrationAction.Repair)
            {
                var repairPlan = await ComputePlanAsync(connection, desired, identities, cancellationToken);
                var repaired = await RepairPendingAsync(
                    connection,
                    entry,
                    repairPlan,
                    desired,
                    ids,
                    registry,
                    cancellationToken);
                if (repaired is null)
                    return 1;

                applied[repaired.Id] = repaired.Hash;
                _report.Applied.Add(repaired.Id);
                continue;
            }

            var sql = _store.ReadSql(entry.Id);
            if (MigrationStore.Hash(sql) != entry.Hash)
            {
                _output.WriteLine(
                    $"Refusing to apply {entry.Id}: the SQL file no longer matches the hash recorded in the journal. "
                    + "Nothing was executed.");
                return 1;
            }

            if (!await ValidatePendingAsync(connection, entry, cancellationToken))
                return 1;

            if (!await ApplyMigrationAsync(connection, desired, entry, sql, ids, registry, cancellationToken))
            {
                _output.WriteLine($"Migration {entry.Id} was rolled back. It stays in the journal; the next apply will offer to retry or repair it.");
                return 1;
            }

            _store.ClearFailure(entry.Id);
            _output.WriteLine($"Applied {entry.Id}.");
            _report.Applied.Add(entry.Id);
            applied[entry.Id] = entry.Hash;
        }

        var live = await _provider.ReadCatalogAsync(connection, cancellationToken);

        // A baseline describes an adopted database once. Another checkout sharing the database must
        // not add its own copy of that same record.
        if (journal.Entries.Count == 0 && live.Tables.Count > 0 && applied.Count == 0)
        {
            var baseline = _store.Write(Stamp(), "baseline", [], live);
            await using var transaction = await _provider.BeginTransactionAsync(connection, cancellationToken);
            await _provider.RecordAppliedAsync(connection, transaction, baseline, cancellationToken);
            await _provider.SynchronizeIdentitiesAsync(
                connection,
                transaction,
                desired,
                ids,
                CatalogDefaults.Of(live),
                registry,
                cancellationToken,
                recordDeclarations: false);
            await transaction.CommitAsync(cancellationToken);
            _output.WriteLine($"Recorded baseline {baseline.Id} (no DDL executed).");
        }

        // Replayed or repaired entries and a baseline synchronized the registry after it was read.
        // Planning on the identities from before would compare each default against a record that
        // no longer describes the column, and a default PostgreSQL rewrites (`'true'` → `true`) would
        // come back as a redundant SET DEFAULT migration.
        registry = await _provider.ReadIdentitiesAsync(connection, null, cancellationToken);
        identities = Identity.Resolve(schema, ids, registry, _dropAdd);

        var plan = await ComputePlanAsync(connection, desired, identities, cancellationToken);
        _report.Record(plan);

        if (plan.IsEmpty)
        {
            if (history.UnknownApplied.Count > 0)
                _output.WriteLine(
                    "note: this database has migrations this checkout does not ("
                    + string.Join(", ", history.UnknownApplied)
                    + "); there is nothing to generate, so nothing was written.");
            _output.WriteLine("Schema is in sync with the database.");
            return 0;
        }

        // A migration would land on top of history this checkout cannot see: that is merging two
        // histories, which this tool never does on its own.
        if (history.UnknownApplied.Count > 0)
        {
            _output.WriteLine(
                "Refusing to apply: this database has migrations this checkout does not "
                + $"({string.Join(", ", history.UnknownApplied)}), so a new migration cannot be generated on top "
                + "of that history. Nothing was written.");
            _output.WriteLine(
                "Fetch those migrations, or apply from the checkout that owns them. History is never merged "
                + "automatically.");
            return 1;
        }

        var blocked = plan.Blocked;
        if (blocked.Count > 0)
        {
            _output.WriteLine("Refusing to apply: these statements cannot run as planned.");
            foreach (var operation in blocked)
                _output.WriteLine($"  - {operation.Statement};  {Refusal(operation)}");
            _output.WriteLine("No migration was written. Resolve each refusal above before this schema change.");
            return 1;
        }

        var destructive = plan.Destructive;
        if (destructive.Count > 0 && !_confirm(destructive))
        {
            _output.WriteLine("Aborted: destructive changes were not confirmed. Nothing was written.");
            return 1;
        }

        var migration = _store.Write(Stamp(), plan.Slug, plan.Operations, desired);

        if (!await ApplyMigrationAsync(
                connection,
                desired,
                migration,
                _store.ReadSql(migration.Id),
                ids,
                registry,
                cancellationToken))
        {
            _output.WriteLine($"Migration {migration.Id} was rolled back. It stays in the journal; the next apply will offer to retry or repair it.");
            return 1;
        }

        _output.WriteLine($"Applied {migration.Id}: {plan.Operations.Count} statement(s) written to {_store.SqlPath(migration.Id)}.");
        _report.Applied.Add(migration.Id);
        return 0;
    }

    private void WriteRecoveryHelp(JournalEntry entry, MigrationFailure failure)
    {
        _output.WriteLine($"Migration {entry.Id} previously failed and was rolled back:");
        _output.WriteLine($"  {failure.Error}");
        _output.WriteLine("Nothing was executed. Recover explicitly with:");
        _output.WriteLine($"  {_repairCommand} --schema {_schemaPath} --migrations {_store.MigrationsDirectory}");
    }

    private void WriteRepairRequiresOnePending(JournalEntry entry, IReadOnlyList<JournalEntry> pending)
    {
        _output.WriteLine(
            $"Refusing to repair {entry.Id}: {pending.Count} migrations are pending "
            + $"({string.Join(", ", pending.Select(candidate => candidate.Id))}).");
        _output.WriteLine(
            "Repair is only safe when exactly one migration is pending; a replanned migration would "
            + "otherwise absorb the later entries. No migration file was modified.");
    }

    private async Task<int> RepairCoreAsync(
        DbConnection connection,
        Schema schema,
        CancellationToken cancellationToken)
    {
        if (RefuseUnsupported(schema))
            return 1;

        await _provider.EnsureMetadataAsync(connection, cancellationToken);

        var journal = _store.ReadJournal();
        var applied = await _provider.ReadAppliedAsync(connection, cancellationToken);

        var history = History(journal, applied);
        if (history.Conflicts.Count > 0)
        {
            _output.WriteLine("Refusing to repair: migration history is inconsistent, so nothing was modified.");
            foreach (var problem in history.Conflicts)
                _output.WriteLine($"  - {problem}");
            _output.WriteLine(
                "Restore the files this database ran, fetch the migrations it already has, or apply from the "
                + "checkout that owns them. History is never rewritten or merged automatically.");
            return 1;
        }

        var pending = journal.Entries.Where(entry => !applied.ContainsKey(entry.Id)).ToArray();
        if (pending.Length == 0)
        {
            _output.WriteLine("No failed or pending migration to repair.");
            return 0;
        }

        if (pending.Length > 1)
        {
            WriteRepairRequiresOnePending(pending[0], pending);
            return 1;
        }

        var entry = pending[0];
        if (_store.ReadFailure(entry.Id) is { } failure)
        {
            _output.WriteLine($"Previous failure for {entry.Id}:");
            _output.WriteLine($"  {failure.Error}");
            _output.WriteLine();
        }

        var desired = _provider.Dialect.DesiredCatalog(schema);
        var (ids, identities, registry) = await ResolveIdentitiesAsync(connection, schema, cancellationToken);
        if (!identities.CanApply)
            return RefuseIdentity(identities);

        // Checked before the schema file is touched: a drift refusal must leave the checkout alone.
        if (!await VerifyPendingRolledBackAsync(connection, journal, entry, cancellationToken))
            return 1;

        await PersistIdentitiesAsync(schema, ids, cancellationToken);

        var plan = await ComputePlanAsync(connection, desired, identities, cancellationToken);
        var repaired = await RepairPendingAsync(
            connection,
            entry,
            plan,
            desired,
            ids,
            registry,
            cancellationToken);
        if (repaired is null)
            return 1;

        _report.Applied.Add(repaired.Id);
        return 0;
    }

    private async Task<MigrationPlan> ComputePlanAsync(
        DbConnection connection,
        CatalogState desired,
        ResolvedIdentities identities,
        CancellationToken cancellationToken)
    {
        var live = await _provider.ReadCatalogAsync(connection, cancellationToken);
        var plan = await SchemaDiff.ComputeAsync(
            _provider.Dialect,
            desired,
            live,
            (table, column) => _provider.HasNullsAsync(connection, table, column, cancellationToken),
            identities,
            table => _provider.HasRowsAsync(connection, table, cancellationToken));
        return _provider.Dialect.Finalize(plan, desired, live, identities);
    }

    /// <summary>Prints what differs between the previous migration's snapshot and the live catalog.
    /// A failed migration's transaction rolled back, so the database must still look exactly like the
    /// state the previous migration left. Anything else is drift the repair must not plan over.</summary>
    private async Task<bool> VerifyPendingRolledBackAsync(
        DbConnection connection,
        Journal journal,
        JournalEntry entry,
        CancellationToken cancellationToken)
    {
        var index = journal.Entries.ToList().FindIndex(candidate => candidate.Id == entry.Id);
        if (index < 0)
        {
            _output.WriteLine($"Refusing to repair {entry.Id}: it is not in the journal.");
            return false;
        }

        CatalogState expected;
        string before;
        if (index == 0)
        {
            expected = new CatalogState([]);
            before = "an empty database";
        }
        else
        {
            var previous = journal.Entries[index - 1];
            var snapshot = _store.ReadSnapshot(previous.Id);
            if (snapshot is null)
            {
                _output.WriteLine(
                    $"Refusing to repair {entry.Id}: the snapshot for {previous.Id} is missing, so the state "
                    + "before the failed migration cannot be verified.");
                return false;
            }

            expected = snapshot;
            before = previous.Id;
        }

        var drift = await SchemaDiff.ComputeAsync(
            _provider.Dialect,
            expected,
            await _provider.ReadCatalogAsync(connection, cancellationToken),
            (table, column) => _provider.HasNullsAsync(connection, table, column, cancellationToken),
            RecordedDefaults(await _provider.ReadIdentitiesAsync(connection, null, cancellationToken)));

        if (drift.IsEmpty)
            return true;

        _output.WriteLine($"Refusing to repair {entry.Id}: the database no longer matches the state before it ({before}).");
        foreach (var operation in drift.Operations)
            _output.WriteLine($"  - {operation.Statement};");
        _output.WriteLine(
            "No migration file was modified. Reconcile those changes before repairing; recovery never "
            + "plans over unexplained drift.");
        return false;
    }

    /// <summary>The snapshot holds each default as declared; the catalog holds what PostgreSQL made of
    /// it (<c>'true'</c> on a boolean becomes <c>true</c>). The registry recorded both when the
    /// previous migration ran, so the drift check compares through those records, exactly like a
    /// plan does. Only defaults: no table identities, so the check never pairs renames.</summary>
    private static ResolvedIdentities RecordedDefaults(IdentityRegistry registry)
    {
        var tables = registry.Live("table").ToDictionary(row => row.Id, row => row.Name);
        var columns = new Dictionary<(string Table, string Column), ResolvedColumn>();
        foreach (var row in registry.Live("column"))
        {
            if (row.TableId is { } tableId && tables.TryGetValue(tableId, out var table))
                columns[(table, row.Name)] = new ResolvedColumn(table, tableId, row.Name, row.Id, null, row.DeclaredDefault, row.AppliedDefault);
        }

        return new ResolvedIdentities(new Dictionary<string, ResolvedTable>(), columns, []);
    }

    /// <summary>Replaces a pending entry and applies it through the normal transaction. Returns the
    /// repaired entry only when it was applied; any failure leaves the entry pending and recoverable.</summary>
    private async Task<JournalEntry?> RepairPendingAsync(
        DbConnection connection,
        JournalEntry entry,
        MigrationPlan plan,
        CatalogState desired,
        SchemaIds ids,
        IdentityRegistry registry,
        CancellationToken cancellationToken)
    {
        _report.Record(plan);
        if (plan.Blocked.Count > 0)
        {
            _output.WriteLine($"Refusing to repair {entry.Id}: these statements cannot run as planned.");
            foreach (var operation in plan.Blocked)
                _output.WriteLine($"  - {operation.Statement};  {Refusal(operation)}");
            _output.WriteLine("No migration file was modified. Resolve each refusal above before repairing.");
            return null;
        }

        _output.WriteLine($"Replacement for {entry.Id}:");
        if (plan.IsEmpty)
        {
            _output.WriteLine("-- no statements: the current schema already matches the database.");
        }
        else
        {
            foreach (var operation in plan.Operations)
            {
                _output.WriteLine(operation.Destructive
                    ? $"-- destructive: {operation.Reason}"
                    : "-- safe");
                _output.WriteLine(operation.Statement + ";");
                _output.WriteLine();
            }
        }

        var destructive = plan.Destructive;
        if (destructive.Count > 0 && !_confirm(destructive))
        {
            _output.WriteLine("Aborted: destructive changes were not confirmed. No migration file was modified.");
            return null;
        }

        if (_confirmRepair is null || !_confirmRepair(entry))
        {
            _output.WriteLine("Aborted: the repair was not confirmed. No migration file was modified.");
            return null;
        }

        var repaired = _store.Replace(entry, plan.Slug, plan.Operations, desired);
        _output.WriteLine(
            $"Repaired {entry.Id}"
            + (repaired.Id == entry.Id ? "" : $", renamed {repaired.Id} after its replacement")
            + $": {plan.Operations.Count} statement(s) replaced; the previous attempt is archived in "
            + $"{Path.Combine(_store.MigrationDirectory(repaired.Id), "meta")}.");

        if (!await ApplyMigrationAsync(
                connection,
                desired,
                repaired,
                _store.ReadSql(repaired.Id),
                ids,
                registry,
                cancellationToken))
        {
            _output.WriteLine($"Repair of {repaired.Id} was rolled back. It remains pending and can be repaired again.");
            return null;
        }

        _store.ClearFailure(repaired.Id);
        _output.WriteLine($"Applied repaired migration {repaired.Id}.");
        return repaired;
    }

    /// <summary>Matches declared objects to recorded identities. Nothing is written: a run that ends
    /// in a refusal must not have touched the schema file.</summary>
    private async Task<(SchemaIds Ids, ResolvedIdentities Identities, IdentityRegistry Registry)> ResolveIdentitiesAsync(
        DbConnection connection,
        Schema schema,
        CancellationToken cancellationToken)
    {
        var registry = await _provider.ReadIdentitiesAsync(connection, null, cancellationToken);
        var ids = SchemaFile.ResolveIds(schema, registry);
        return (ids, Identity.Resolve(schema, ids, registry, _dropAdd), registry);
    }

    /// <summary>Records the ids this run resolved into the schema file, unless the run is read-only.
    /// Writing is what makes the next run's rename detection possible.</summary>
    private async Task PersistIdentitiesAsync(
        Schema schema,
        SchemaIds ids,
        CancellationToken cancellationToken)
    {
        var missing = SchemaFile.Missing(schema);
        if (missing.Count == 0)
            return;

        if (_check)
        {
            _output.WriteLine(
                $"Read-only: {missing.Count} missing \"$id\" member(s) would be written to {_schemaPath}: "
                + $"{string.Join(", ", missing)}.");
            return;
        }

        var written = await SchemaFile.PersistIdsAsync(_schemaPath, schema, ids, cancellationToken);
        _output.WriteLine($"Assigned {written} missing \"$id\" member(s) in {_schemaPath}.");
    }

    private int RefuseIdentity(ResolvedIdentities identities)
    {
        _output.WriteLine(
            "Refusing to plan: the schema file and this database disagree about object identity, "
            + "so no migration was written and nothing was renamed or replaced.");
        foreach (var refusal in identities.Refusals)
            _output.WriteLine($"  - {refusal}");
        return 1;
    }

    /// <summary>The differences between this checkout's journal and the database's migration history.
    /// <para><see cref="Conflicts"/> are provably inconsistent: a migration that ran no longer matches
    /// its journal entry or SQL file, or each side has migrations the other lacks.</para>
    /// <para><see cref="UnknownApplied"/> are migrations the database has and this checkout does not.
    /// They do not prove divergence — another checkout may simply have applied them — but a migration
    /// must never be generated on top of a history this checkout cannot see, so they rule out
    /// generating one while still allowing an inspection that changes nothing.</para>
    /// Ordinary schema drift is neither: a database that merely differs from the file is the normal
    /// work of the tool.</summary>
    private sealed record HistoryReport(IReadOnlyList<string> Conflicts, IReadOnlyList<string> UnknownApplied)
    {
        public bool Any => Conflicts.Count > 0 || UnknownApplied.Count > 0;
    }

    private HistoryReport History(Journal journal, IReadOnlyDictionary<string, string> applied)
    {
        var conflicts = new List<string>();
        var known = journal.Entries.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var entry in journal.Entries)
        {
            if (!applied.TryGetValue(entry.Id, out var recorded))
                continue;

            if (!string.Equals(recorded, entry.Hash, StringComparison.Ordinal))
            {
                conflicts.Add(
                    $"{entry.Id}: the journal records {Short(entry.Hash)} but the database ran {Short(recorded)}. "
                    + "A migration that already ran was edited.");
                continue;
            }

            var path = _store.SqlPath(entry.Id);
            if (File.Exists(path) && MigrationStore.Hash(_store.ReadSql(entry.Id)) != recorded)
                conflicts.Add(
                    $"{entry.Id}: the SQL file no longer matches what the database ran. "
                    + "Applied migrations are history, not drafts: add a new one instead of editing it.");
        }

        var pending = journal.Entries.Where(entry => !applied.ContainsKey(entry.Id)).ToArray();

        // An empty journal is adoption, not divergence: a fresh checkout pointed at a database that
        // already has history is the supported way to take one over, and there is no checkout history
        // that could be merged with it. With a journal, extra migrations on the database mean this
        // checkout is missing part of its own lineage.
        var unknown = journal.Entries.Count == 0
            ? []
            : applied.Keys
                .Where(id => !known.Contains(id) && !MigrationStore.IsBaseline(id))
                .Order(StringComparer.Ordinal)
                .ToArray();

        if (pending.Length > 0 && unknown.Length > 0)
        {
            conflicts.Add(
                "the database has migrations this checkout does not have ("
                + string.Join(", ", unknown)
                + "), and this checkout has migrations the database has not run ("
                + string.Join(", ", pending.Select(entry => entry.Id).Order(StringComparer.Ordinal))
                + "). The two histories diverged.");
        }

        return new HistoryReport(conflicts, unknown);
    }

    /// <summary>Hashes are opaque; the first characters are enough to tell two apart in a message.</summary>
    private static string Short(string hash) => hash.Length <= 12 ? hash : hash[..12];

    /// <summary>A pending entry was recorded earlier and is being replayed now — possibly against a
    /// database that changed since. Re-check the recorded drops and the statements that depend on the
    /// rows (NOT NULL without a fill) against the current catalog, and ask before executing anything
    /// destructive; a hash match alone proves nothing about the live state.</summary>
    private async Task<bool> ValidatePendingAsync(
        DbConnection connection,
        JournalEntry entry,
        CancellationToken cancellationToken)
    {
        if (entry.Statements == 0)
            return true;

        if (entry.Operations is null)
        {
            _output.WriteLine($"Migration {entry.Id} carries no recorded operation metadata, so what it does cannot be checked.");
            if (_confirm([new Operation(entry.Id, entry.Slug, "a recorded migration with unknown contents")]))
                return true;

            _output.WriteLine("Aborted: the recorded migration was not confirmed. Nothing was executed.");
            return false;
        }

        // The catalog is read once, as it stands before the entry runs, and the entry's own drops are
        // honoured in journal order: an object a recorded statement removes is not an unexplained
        // dependent of a later one.
        if (entry.Operations.Any(operation => operation.Kind is OperationKinds.DropColumn or OperationKinds.DropTable))
        {
            var live = await _provider.ReadCatalogAsync(connection, cancellationToken);
            var removed = new HashSet<(string Table, string Name)>();

            // PostgreSQL takes a dropped table's own keys and indexes with it, so the entry never drops
            // them explicitly and they are not dependents of anything.
            var droppedTables = entry.Operations
                .Where(operation => operation.Kind == OperationKinds.DropTable)
                .Select(operation => operation.Table)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var operation in entry.Operations)
            {
                if (operation.Kind is OperationKinds.DropIndex or OperationKinds.DropConstraint)
                {
                    if (operation.Name is { } name)
                        removed.Add((operation.Table, name));
                    continue;
                }

                if (operation.Kind is not (OperationKinds.DropColumn or OperationKinds.DropTable))
                    continue;

                var dependents = SchemaDiff.ReplayDependents(
                    _provider.Dialect,
                    live,
                    operation.Table,
                    operation.Kind == OperationKinds.DropTable ? null : operation.Column,
                    removed,
                    droppedTables);
                if (dependents is not null)
                {
                    _output.WriteLine(
                        $"Refusing to replay {entry.Id}: {operation.Statement} would remove {string.Join(", ", dependents)}.");
                    _output.WriteLine("Nothing was executed. Remove those objects yourself first.");
                    return false;
                }
            }
        }

        if (await ReplayRefusalAsync(connection, entry.Id, entry.Operations, cancellationToken) is { } refusal)
        {
            _output.WriteLine($"Refusing to replay {entry.Id}: {refusal.Statement} cannot succeed.");
            _output.WriteLine($"  {refusal.Reason}");
            _output.WriteLine("Nothing was executed. Fix the schema file, then repair this migration.");
            return false;
        }

        var destructive = entry.Operations
            .Where(operation => operation.Destructive)
            .Select(operation => new Operation(operation.Statement, entry.Slug, "recorded destructive change"))
            .ToArray();

        if (destructive.Length == 0)
            return true;

        if (_confirm(destructive))
            return true;

        _output.WriteLine("Aborted: the recorded destructive change was not confirmed. Nothing was executed.");
        return false;
    }

    /// <summary>The first recorded statement PostgreSQL would now reject because of the rows in the
    /// table: the checks a fresh plan makes. Objects the entry renames first are not in the catalog
    /// under their new names and are left to the transaction.</summary>
    private async Task<(string Statement, string Reason)?> ReplayRefusalAsync(
        DbConnection connection,
        string id,
        IReadOnlyList<JournalOperation> recorded,
        CancellationToken cancellationToken)
    {
        var operations = recorded
            .Where(operation => operation.Kind is OperationKinds.AddColumn or OperationKinds.SetNotNull)
            .ToArray();
        if (operations.Length == 0)
            return null;

        var live = await _provider.ReadCatalogAsync(connection, cancellationToken);
        var snapshot = _store.ReadSnapshot(id);
        foreach (var operation in operations)
        {
            if (operation.Column is not { } column || live.Table(operation.Table) is not { } table)
                continue;

            if (operation.Kind == OperationKinds.AddColumn
                && table.Column(column) is null
                && snapshot?.Table(operation.Table)?.Column(column) is { } added
                && SchemaDiff.NeedsFill(added)
                && await _provider.HasRowsAsync(connection, operation.Table, cancellationToken))
                return (operation.Statement, _provider.Dialect.AddNotNullRefusal(operation.Table));

            if (operation.Kind == OperationKinds.SetNotNull
                && table.Column(column) is not null
                && await _provider.HasNullsAsync(connection, operation.Table, column, cancellationToken))
                return (operation.Statement, _provider.Dialect.SetNotNullRefusal(operation.Table, column));
        }

        return null;
    }

    /// <summary>Executes the recorded SQL and the applied-state row in one transaction: a failed
    /// statement leaves the database and the state table untouched.</summary>
    /// <remarks>The identity registry is updated inside the same transaction, from the catalog as it
    /// is after the DDL, so it can neither describe a migration that rolled back nor drift from what
    /// the database actually holds.</remarks>
    private async Task<bool> ApplyMigrationAsync(
        DbConnection connection,
        CatalogState desired,
        JournalEntry entry,
        string sql,
        SchemaIds ids,
        IdentityRegistry registry,
        CancellationToken cancellationToken)
    {
        var statements = sql
            .Split(MigrationStore.StatementBreakpoint)
            .Select(statement => statement.Trim())
            .Where(statement => statement.Length > 0 && !statement.StartsWith("--", StringComparison.Ordinal))
            .ToArray();

        await using var transaction = await _provider.BeginTransactionAsync(connection, cancellationToken);
        var current = "";
        try
        {
            foreach (var statement in statements)
            {
                current = statement;
                await _provider.ExecuteAsync(connection, transaction, statement, cancellationToken);
            }

            var applied = await _provider.ReadDefaultsAsync(connection, transaction, cancellationToken);
            await _provider.SynchronizeIdentitiesAsync(
                connection,
                transaction,
                desired,
                ids,
                applied,
                registry,
                cancellationToken);

            await _provider.RecordAppliedAsync(connection, transaction, entry, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (_provider.Errors.IsDatabaseError(exception))
        {
            await transaction.RollbackAsync(cancellationToken);
            try
            {
                _store.MarkFailed(entry, exception.Message);
            }
            catch (IOException markFailure)
            {
                _output.WriteLine($"warning: could not record the failure marker: {markFailure.Message}");
            }

            _output.WriteLine($"Migration {entry.Id} failed and was rolled back at:");
            _output.WriteLine($"  {current}");
            _output.WriteLine($"  {exception.Message}");
            _output.WriteLine("Nothing was applied. Fix the schema, then apply again to retry or repair the migration.");
            return false;
        }
    }

    private static string Stamp() => DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
}
