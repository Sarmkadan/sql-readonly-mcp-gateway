using System.IO.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace SqlReadonlyMcpGateway.Tests;

/// <summary>
/// Drives the real MCP server host (tool registration, parameter binding, annotations) through the SDK client
/// over in-memory pipes, so tool names, parameter names and defaults are pinned at the protocol level.
/// </summary>
public sealed class McpProtocolTests
{
    private static readonly string[] ExpectedTools = ["describe_schema", "explain_query", "find_columns", "run_query", "sample_rows"];

    [Fact]
    public async Task Lists_the_five_tools_with_read_only_annotation()
    {
        await using var session = await McpSession.StartAsync();

        var tools = await session.Client.ListToolsAsync(cancellationToken: session.Ct);

        Assert.Equal(ExpectedTools, tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        foreach (var tool in tools)
        {
            var annotations = tool.ProtocolTool.Annotations;
            Assert.NotNull(annotations);
            Assert.Equal(true, annotations.ReadOnlyHint);
            Assert.Equal(false, annotations.DestructiveHint);
            Assert.Equal(true, annotations.IdempotentHint);
            Assert.Equal(false, annotations.OpenWorldHint);
            Assert.False(string.IsNullOrWhiteSpace(tool.Description), $"tool {tool.Name} has no description");
        }
    }

    [Fact]
    public async Task Run_query_over_protocol_returns_markdown_table()
    {
        await using var session = await McpSession.StartAsync();

        var result = await session.CallAsync("run_query", new Dictionary<string, object?>
        {
            ["sql"] = "SELECT id, name FROM users ORDER BY id",
        });

        Assert.NotEqual(true, result.IsError);
        Assert.StartsWith("| id | name |", TextOf(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_query_csv_format_is_case_insensitive()
    {
        await using var session = await McpSession.StartAsync();

        var result = await session.CallAsync("run_query", new Dictionary<string, object?>
        {
            ["sql"] = "SELECT id, name FROM users ORDER BY id",
            ["format"] = "CSV",
        });

        Assert.NotEqual(true, result.IsError);
        Assert.Equal("id,name", TextOf(result).Split('\n')[0].TrimEnd('\r'));
    }

    [Fact]
    public async Task Rejected_statement_is_a_normal_text_result()
    {
        await using var session = await McpSession.StartAsync();

        var result = await session.CallAsync("run_query", new Dictionary<string, object?>
        {
            ["sql"] = "DROP TABLE users",
        });

        Assert.NotEqual(true, result.IsError);
        Assert.StartsWith("Rejected:", TextOf(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sample_rows_default_row_count()
    {
        await using var session = await McpSession.StartAsync();

        var result = await session.CallAsync("sample_rows", new Dictionary<string, object?>
        {
            ["table"] = "users",
        });

        Assert.NotEqual(true, result.IsError);
        // The policy caps maxRows at 10 and the default rows is 10: expect 10 data rows plus the header.
        // The separator line starts with "|---", so it is not counted.
        var tableLines = TextOf(result).Split('\n').Count(l => l.StartsWith("| ", StringComparison.Ordinal));
        Assert.Equal(10 + 1, tableLines);
    }

    private static string TextOf(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    /// <summary>A host running <see cref="GatewayTools"/> wired to an <see cref="McpClient"/> through in-memory pipes.</summary>
    private sealed class McpSession : IAsyncDisposable
    {
        private readonly TestDatabase _db;
        private readonly IHost _host;
        private readonly Pipe _clientToServer;
        private readonly Pipe _serverToClient;
        private readonly CancellationTokenSource _cts;

        private McpSession(TestDatabase db, IHost host, Pipe clientToServer, Pipe serverToClient, McpClient client, CancellationTokenSource cts)
        {
            _db = db;
            _host = host;
            _clientToServer = clientToServer;
            _serverToClient = serverToClient;
            Client = client;
            _cts = cts;
        }

        public McpClient Client { get; }

        public CancellationToken Ct => _cts.Token;

        public static async Task<McpSession> StartAsync()
        {
            var db = new TestDatabase();
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();

            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            var policies = new PolicyProvider(db.PolicyPath, watch: false);
            builder.Services.AddSingleton(policies);
            builder.Services.AddSingleton<IAuditSink>(new NullAuditSink());
            builder.Services.AddSingleton<GatewayService>();
            builder.Services
                .AddMcpServer()
                .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream())
                .WithTools<GatewayTools>();

            var host = builder.Build();
            await host.StartAsync(cts.Token);

            var transport = new StreamClientTransport(
                clientToServer.Writer.AsStream(),
                serverToClient.Reader.AsStream());
            var client = await McpClient.CreateAsync(transport, cancellationToken: cts.Token);
            return new McpSession(db, host, clientToServer, serverToClient, client, cts);
        }

        public ValueTask<CallToolResult> CallAsync(string tool, IReadOnlyDictionary<string, object?> arguments) =>
            Client.CallToolAsync(tool, arguments, cancellationToken: Ct);

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            _clientToServer.Writer.Complete();
            _serverToClient.Writer.Complete();
            await _host.StopAsync();
            _host.Dispose();
            _cts.Dispose();
            _db.Dispose();
        }
    }
}
