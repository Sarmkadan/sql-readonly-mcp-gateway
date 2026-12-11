# sql-readonly-mcp-gateway

A security-first [Model Context Protocol](https://modelcontextprotocol.io) server that gives agents
**read-only** SQL access to PostgreSQL, SQL Server or SQLite. Every statement passes a parse-level
allowlist, row, time and cost limits, column masking and an audit log. The agent never sees the
connection string.

## Why

Handing an agent a connection string means trusting every query it writes. Exploration tools like
`mcp-sqlite-explorer` or `efcore-mcp` focus on browsing a schema. This project focuses on the
**policy and enforcement layer**:

- **StatementGuard**: a dialect-aware lexer (dollar quotes, `E''` strings, brackets, backticks, nested
  comments) that accepts exactly one `SELECT` or `WITH ... SELECT`. It rejects stacked queries,
  DML/DDL, `SELECT INTO`, `FOR UPDATE`, variables, denylisted functions (`pg_sleep`, `pg_read_file`,
  `dblink`, `xp_cmdshell`, `load_extension`, ...), table-valued functions in `FROM`, cross-database
  names and any table or column the policy does not list.
- **Masked columns** may only be projected under their own name. Filtering, sorting, joining,
  renaming, `UNION`-ing or transforming them is rejected, so they cannot be used as an oracle.
  Values are replaced after the query runs.
- **Defence in depth**: SQLite opens with `Mode=ReadOnly` and `PRAGMA query_only`. PostgreSQL runs
  inside `BEGIN READ ONLY` with a `statement_timeout`. SQL Server uses `ApplicationIntent=ReadOnly`
  and a transaction that is always rolled back. Denied columns are also dropped from result sets by name.
- **Limits**: `maxRows`, `timeoutSeconds` (long SQLite statements are interrupted), and `maxCost`,
  checked against `EXPLAIN` before the query runs.
- **Token-budgeted output**: markdown or CSV that notes when it truncates. CSV cells are protected
  against formula injection.
- **Audit**: every call is logged as allowed, rejected, error or cancelled (the client cancelled the request), to JSONL or SQLite.

## Tools

| tool | purpose |
|---|---|
| `describe_schema` | tables and columns permitted by the policy, with types, masking and comments |
| `sample_rows` | a few rows from a permitted table (permitted columns only) |
| `run_query` | run one read-only statement (`format`: `markdown` or `csv`) |
| `explain_query` | plan and estimated cost, compared to `maxCost` |
| `find_columns` | fuzzy search across table names, column names and comments |

## Install

Requires the .NET 10 SDK.

```bash
git clone <this repository>
cd sql-readonly-mcp-gateway
dotnet build -c Release
```

## Quick start

1. Copy `examples/policy.yaml` and list the schemas, tables and columns the agent may read.
   Prefer `connectionStringEnv` over an inline connection string.
   Relative `Data Source` and `audit.path` values are resolved against the folder that contains the policy file.
2. Register the server with your MCP client (stdio):

```json
{
  "mcpServers": {
    "shop-db": {
      "command": "dotnet",
      "args": ["run", "--project", "/path/to/src/sql-readonly-mcp-gateway", "--", "--policy", "/path/to/policy.yaml"],
      "env": { "SHOP_DB": "Host=db;Database=shop;Username=reader;Password=..." }
    }
  }
}
```

3. Edit the policy whenever you like. The file is watched and reloaded. An invalid edit is ignored
   and the last good policy stays active.

Policy reference:

```yaml
dialect: postgres          # sqlite | postgres | sqlServer
defaultSchemaName: public  # optional; must name a schema below. Unqualified names resolve here (Postgres search_path). Default: public, dbo or main by dialect. SQL Server rejects unqualified names.
connectionStringEnv: SHOP_DB
maxRows: 200
timeoutSeconds: 15
maxCost: 5000              # 0 disables the EXPLAIN cost check
tokenBudget: 4000
catalogTtlSeconds: 300     # reload the cached schema after this many seconds; 0 keeps it until the policy changes
maskValue: "***"
deniedFunctions: []        # added to the built-in denylist
audit: { kind: jsonl, path: audit.jsonl }   # jsonl | sqlite | none
schemas:
  - name: public
    tables:
      - name: customers
        columns: [id, name, email]   # omit to allow every column
        masked: [email]
```

Use a database login that can only read. The gateway is one layer, not the only one.

SQLite costs are a relative heuristic (full scan = 100, index scan = 20, search = 5, temp B-tree = 50).
PostgreSQL uses the planner's `Total Cost`. SQL Server uses `StatementSubTreeCost`.

## Development

```bash
dotnet test
```

The tests run offline against temporary SQLite files. They include an adversarial corpus of injection
and bypass attempts for all three dialects.

### Integration tests (PostgreSQL and SQL Server)

`tests/sql-readonly-mcp-gateway.IntegrationTests` runs the PostgreSQL and SQL Server adapters against real servers.
Each test is skipped unless its environment variable holds a connection string:

- `SQLGW_PG`: PostgreSQL, e.g. `Host=127.0.0.1;Port=5432;Username=<user>;Password=<password>;Database=<database>`
- `SQLGW_MSSQL`: SQL Server, e.g. `Server=127.0.0.1,1433;Database=<database>;User Id=<user>;Password=<password>;TrustServerCertificate=True`

```bash
SQLGW_PG='Host=127.0.0.1;Port=5432;Username=<user>;Password=<password>;Database=<database>' \
SQLGW_MSSQL='Server=127.0.0.1,1433;Database=<database>;User Id=<user>;Password=<password>;TrustServerCertificate=True' \
dotnet test tests/sql-readonly-mcp-gateway.IntegrationTests
```

Point them at a disposable database. Each test creates its own schema and drops it afterwards, so the login needs
rights to create schemas and tables. Run the servers in throwaway containers bound to localhost, for example
`docker run --rm -p 127.0.0.1:5432:5432 ...`, and never against a shared server.

## Roadmap

- v0.2: per-tool rate limits and per-client policies; parameterised queries; integration tests against
  PostgreSQL and SQL Server; masking strategies (hash, partial, null); row-level filters per table.
- Later: optional AST-based parsing backends, audit log shipping, policy linting CLI.

Out of scope: writes, natural-language-to-SQL and cross-database joins.

## License

MIT, see [LICENSE](LICENSE).
