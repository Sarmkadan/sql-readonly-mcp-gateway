namespace SqlReadonlyMcpGateway;

/// <summary>
/// SQL dialects supported by the gateway.
/// </summary>
public enum SqlDialect
{
    Sqlite,
    Postgres,
    SqlServer,
}

/// <summary>
/// The enforcement policy loaded from YAML: what may be read, and how much.
/// </summary>
public sealed class SqlPolicy
{
    public SqlDialect Dialect { get; set; } = SqlDialect.Sqlite;

    public string? ConnectionString { get; set; }

    /// <summary>Name of an environment variable holding the connection string; takes precedence when set.</summary>
    public string? ConnectionStringEnv { get; set; }

    public int MaxRows { get; set; } = 200;

    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>Maximum planner cost reported by EXPLAIN; 0 disables the check.</summary>
    public double MaxCost { get; set; }

    /// <summary>Approximate token budget for a single tool response.</summary>
    public int TokenBudget { get; set; } = 4000;

    /// <summary>
    /// Seconds before the cached database catalog is reloaded, so columns added to the database are enforced.
    /// Zero or a negative value keeps the catalog until the policy is reloaded.
    /// </summary>
    public int CatalogTtlSeconds { get; set; } = 300;

    public string MaskValue { get; set; } = "***";

    /// <summary>Additional function names to deny on top of the built-in denylist.</summary>
    public List<string> DeniedFunctions { get; set; } = [];

    public List<SchemaRule> Schemas { get; set; } = [];

    public AuditOptions Audit { get; set; } = new();

    public string ResolveConnectionString()
    {
        if (!string.IsNullOrWhiteSpace(ConnectionStringEnv))
        {
            var fromEnv = Environment.GetEnvironmentVariable(ConnectionStringEnv);
            if (!string.IsNullOrWhiteSpace(fromEnv))
            {
                return fromEnv;
            }
        }

        return !string.IsNullOrWhiteSpace(ConnectionString)
            ? ConnectionString
            : throw new InvalidOperationException("Policy does not define a connection string.");
    }

    /// <summary>
    /// Schema that unqualified table names resolve to, and the PostgreSQL search_path. Must name a schema listed in
    /// <see cref="Schemas"/>. Null keeps the dialect default (public, dbo or main).
    /// </summary>
    public string? DefaultSchemaName { get; set; }

    public string DefaultSchema => DefaultSchemaName ?? (Dialect switch
    {
        SqlDialect.Postgres => "public",
        SqlDialect.SqlServer => "dbo",
        _ => "main",
    });

    /// <summary>Finds the table rule for a possibly unqualified table name, or null if it is not allowed.</summary>
    public TableRule? FindTable(string? schema, string table)
    {
        var schemaName = string.IsNullOrEmpty(schema) ? DefaultSchema : schema;
        var schemaRule = Schemas.FirstOrDefault(s => Eq(s.Name, schemaName));
        return schemaRule?.Tables.FirstOrDefault(t => Eq(t.Name, table));
    }

    public bool IsSchemaAllowed(string schema) => Schemas.Any(s => Eq(s.Name, schema));

    /// <summary>Validates internal consistency and throws with a readable message on error.</summary>
    public void Validate()
    {
        Schemas ??= [];
        DeniedFunctions ??= [];
        Audit ??= new();

        if (MaxRows <= 0)
        {
            throw new InvalidOperationException("maxRows must be positive.");
        }

        if (MaxRows > 100000)
        {
            throw new InvalidOperationException("maxRows cannot exceed 100000.");
        }

        if (TimeoutSeconds <= 0)
        {
            throw new InvalidOperationException("timeoutSeconds must be positive.");
        }

        if (TimeoutSeconds > 3600)
        {
            throw new InvalidOperationException("timeoutSeconds cannot exceed 3600.");
        }

        if (TokenBudget < 100)
        {
            throw new InvalidOperationException("tokenBudget must be at least 100.");
        }

        if (TokenBudget > 1000000)
        {
            throw new InvalidOperationException("tokenBudget cannot exceed 1000000.");
        }

        if (MaxCost < 0)
        {
            throw new InvalidOperationException("maxCost cannot be negative.");
        }

        if (double.IsNaN(MaxCost) || double.IsInfinity(MaxCost))
        {
            throw new InvalidOperationException("maxCost must be a finite number.");
        }

        if (MaskValue is null)
        {
            throw new InvalidOperationException("maskValue cannot be null.");
        }

        if (DefaultSchemaName is not null && !Schemas.Any(s => Eq(s.Name, DefaultSchemaName)))
        {
            throw new InvalidOperationException($"defaultSchemaName '{DefaultSchemaName}' must name a schema listed in schemas.");
        }

        if (DeniedFunctions.Any(f => string.IsNullOrWhiteSpace(f)))
        {
            throw new InvalidOperationException("deniedFunctions cannot contain blank names.");
        }

        if (Audit.Kind != AuditKind.None && string.IsNullOrWhiteSpace(Audit.Path))
        {
            throw new InvalidOperationException("audit.path is required when audit.kind is not none.");
        }

        var seenSchemas = new List<string>();
        foreach (var schema in Schemas)
        {
            if (string.IsNullOrWhiteSpace(schema.Name))
            {
                throw new InvalidOperationException("Every schema needs a name.");
            }

            var earlierSchema = seenSchemas.Find(s => Eq(s, schema.Name));
            if (earlierSchema is not null)
            {
                throw new InvalidOperationException($"Schema '{earlierSchema}' is defined more than once.");
            }

            seenSchemas.Add(schema.Name);
            schema.Tables ??= [];

            var seenTables = new List<string>();
            foreach (var table in schema.Tables)
            {
                if (string.IsNullOrWhiteSpace(table.Name))
                {
                    throw new InvalidOperationException($"Schema '{schema.Name}' has a table without a name.");
                }

                var earlierTable = seenTables.Find(t => Eq(t, table.Name));
                if (earlierTable is not null)
                {
                    throw new InvalidOperationException(
                        $"Table '{schema.Name}.{earlierTable}' is defined more than once.");
                }

                seenTables.Add(table.Name);
                table.Columns ??= [];
                table.Masked ??= [];

                var owner = $"{schema.Name}.{table.Name}";
                ValidateNameList(table.Columns, owner, "columns");
                ValidateNameList(table.Masked, owner, "masked");

                foreach (var masked in table.Masked)
                {
                    if (table.Columns.Count > 0 && !table.Columns.Any(c => Eq(c, masked)))
                    {
                        throw new InvalidOperationException(
                            $"Masked column '{masked}' on '{schema.Name}.{table.Name}' is not in its column allowlist.");
                    }
                }
            }
        }
    }

    private static void ValidateNameList(List<string> names, string owner, string listKey)
    {
        var seen = new List<string>();
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidOperationException($"'{owner}' has a blank entry in {listKey}.");
            }

            var earlier = seen.Find(n => Eq(n, name));
            if (earlier is not null)
            {
                throw new InvalidOperationException($"Column '{earlier}' on '{owner}' is listed more than once in {listKey}.");
            }

            seen.Add(name);
        }
    }

    internal static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

public sealed class SchemaRule
{
    public string Name { get; set; } = "";

    public List<TableRule> Tables { get; set; } = [];
}

public sealed class TableRule
{
    public string Name { get; set; } = "";

    /// <summary>Allowed columns; empty means every column is allowed.</summary>
    public List<string> Columns { get; set; } = [];

    /// <summary>Columns whose values are replaced after the query runs.</summary>
    public List<string> Masked { get; set; } = [];

    public bool IsColumnAllowed(string column) => Columns.Count == 0 || Columns.Any(c => SqlPolicy.Eq(c, column));

    public bool IsMasked(string column) => Masked.Any(c => SqlPolicy.Eq(c, column));

    public bool HasColumnAllowlist => Columns.Count > 0;
}

public enum AuditKind
{
    None,
    Jsonl,
    Sqlite,
}

public sealed class AuditOptions
{
    public AuditKind Kind { get; set; } = AuditKind.Jsonl;

    public string Path { get; set; } = "audit.jsonl";
}
