namespace Chetah.Db;

/// <summary>The vocabulary the journal records, so a pending migration can be re-validated
/// against the live catalog instead of being replayed blindly.</summary>
internal static class OperationKinds
{
    public const string CreateTable = "create_table";
    public const string AddColumn = "add_column";
    public const string DropColumn = "drop_column";
    public const string DropTable = "drop_table";
    public const string AlterType = "alter_type";
    public const string SetNotNull = "set_not_null";
    public const string DropNotNull = "drop_not_null";
    public const string RenameTable = "rename_table";
    public const string RenameColumn = "rename_column";
    public const string AddConstraint = "add_constraint";
    public const string DropConstraint = "drop_constraint";
    public const string CreateIndex = "create_index";
    public const string DropIndex = "drop_index";
    public const string AlterDefault = "alter_default";
    public const string DropDefault = "drop_default";
    public const string AddIdentity = "add_identity";
    public const string DropIdentity = "drop_identity";
}

/// <summary>What a statement acts on. Only the drop kinds drive replay validation, but every
/// statement records its target so the journal stays self-describing. <paramref name="Name"/> is the
/// dropped object's own name, so replay can tell what the entry itself removes.</summary>
internal sealed record OperationTarget(string Kind, string Table, string? Column, string? Name = null);

/// <summary>One DDL statement the plan wants to execute. <paramref name="Reason"/> is the
/// destructive justification and is null for safe statements; <paramref name="Dependents"/> names
/// foreign objects whose removal the statement would cause, which blocks the plan.
/// <paramref name="Refusal"/> blocks a statement for a reason that is not a removal — a relation the
/// schema file cannot express already holds the name the statement would use.</summary>
internal sealed record Operation(
    string Statement,
    string Slug,
    string? Reason,
    IReadOnlyList<string>? Dependents = null,
    OperationTarget? Target = null,
    string? Refusal = null)
{
    public bool Destructive => Reason is not null;

    public bool Blocked => Refusal is not null || Dependents is { Count: > 0 };
}

internal sealed record MigrationPlan(IReadOnlyList<Operation> Operations)
{
    public bool IsEmpty => Operations.Count == 0;

    public IReadOnlyList<Operation> Destructive =>
        Operations.Where(operation => operation.Destructive).ToArray();

    /// <summary>Statements that would silently remove a constraint or index. Never executed.</summary>
    public IReadOnlyList<Operation> Blocked =>
        Operations.Where(operation => operation.Blocked).ToArray();

    /// <summary>Names the migration file: one operation, or the first plus a count.</summary>
    public string Slug => Operations.Count switch
    {
        0 => "empty",
        1 => Operations[0].Slug,
        _ => $"{Operations[0].Slug}_plus_{Operations.Count - 1}",
    };
}
