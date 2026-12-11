using System.ComponentModel;
using ModelContextProtocol.Server;

namespace SqlReadonlyMcpGateway;

[McpServerToolType]
public sealed class GatewayTools
{
    private readonly GatewayService _service;

    public GatewayTools(GatewayService service)
    {
        _service = service;
    }

    [McpServerTool(Name = "describe_schema", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Lists the tables and columns this gateway permits, with types, masking and comments.")]
    public Task<string> DescribeSchema(
        [Description("Optional substring to filter table names.")] string? table = null,
        CancellationToken cancellationToken = default) =>
        _service.DescribeSchemaAsync(table, cancellationToken);

    [McpServerTool(Name = "sample_rows", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Returns a few rows from a permitted table (permitted columns only, masking applied).")]
    public Task<string> SampleRows(
        [Description("Table name, optionally schema-qualified (schema.table).")] string table,
        [Description("Number of rows, capped by the policy's maxRows.")] int rows = 10,
        CancellationToken cancellationToken = default) =>
        _service.SampleRowsAsync(table, rows, cancellationToken);

    [McpServerTool(Name = "run_query", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Runs a single read-only SELECT or WITH ... SELECT statement under the gateway policy.")]
    public Task<string> RunQuery(
        [Description("The SQL statement.")] string sql,
        [Description("Output format: markdown or csv.")] string format = "markdown",
        CancellationToken cancellationToken = default) =>
        _service.RunQueryAsync(sql, string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase) ? ResultFormat.Csv : ResultFormat.Markdown, cancellationToken);

    [McpServerTool(Name = "explain_query", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Shows the execution plan and estimated cost of a statement without running it.")]
    public Task<string> ExplainQuery(
        [Description("The SQL statement.")] string sql,
        CancellationToken cancellationToken = default) =>
        _service.ExplainQueryAsync(sql, cancellationToken);

    [McpServerTool(Name = "find_columns", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Fuzzy search over permitted table names, column names and column comments.")]
    public Task<string> FindColumns(
        [Description("Search term, for example 'customer email' or 'createdAt'.")] string query,
        [Description("Maximum number of matches.")] int limit = 20,
        CancellationToken cancellationToken = default) =>
        _service.FindColumnsAsync(query, limit, cancellationToken);
}
