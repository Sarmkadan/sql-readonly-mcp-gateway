namespace SqlReadonlyMcpGateway;

public sealed record ColumnInfo(string Schema, string Table, string Column, string DataType, string? Comment);

public sealed record TableRef(string? Schema, string Table)
{
    public string Display => Schema is null ? Table : $"{Schema}.{Table}";
}

/// <summary>
/// Snapshot of the physical columns of the database, as reported by the dialect adapter.
/// </summary>
public sealed class SchemaCatalog
{
    private readonly Dictionary<(string Schema, string Table), List<ColumnInfo>> _byTable;

    public SchemaCatalog(IEnumerable<ColumnInfo> columns)
    {
        Columns = [.. columns];
        _byTable = Columns
            .GroupBy(c => (c.Schema.ToUpperInvariant(), c.Table.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.ToList());
    }

    public IReadOnlyList<ColumnInfo> Columns { get; }

    public IReadOnlyList<ColumnInfo> ColumnsOf(string schema, string table) =>
        _byTable.TryGetValue((schema.ToUpperInvariant(), table.ToUpperInvariant()), out var list) ? list : [];

    /// <summary>Returns only the schemas, tables and columns the policy permits.</summary>
    public SchemaCatalog FilterBy(SqlPolicy policy) =>
        new(Columns.Where(c => policy.FindTable(c.Schema, c.Table)?.IsColumnAllowed(c.Column) == true));
}
