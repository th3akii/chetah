using System.Data;
using System.Data.Common;

namespace Chetah.Sqlite;

/// <summary>
/// A provider-neutral parameter: the name, <see cref="System.Data.DbType"/> and value the binder chose.
/// <see cref="SqliteProvider.BindParameters"/> copies it onto whichever driver's command runs the statement,
/// so the binder never depends on one driver's parameter class (Microsoft.Data.Sqlite or a libSQL adapter).
/// </summary>
internal sealed class BoundParameter(string name, DbType dbType, object value) : DbParameter
{
    public override DbType DbType { get; set; } = dbType;

    public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;

    public override bool IsNullable { get; set; }

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string ParameterName { get; set; } = name;

    public override int Size { get; set; }

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string SourceColumn { get; set; } = "";

    public override bool SourceColumnNullMapping { get; set; }

    public override object? Value { get; set; } = value;

    public override void ResetDbType() => DbType = DbType.String;
}
