using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SqlReadonlyMcpGateway;

var policyPath = args.SkipWhile(a => a != "--policy").Skip(1).FirstOrDefault()
    ?? Environment.GetEnvironmentVariable("SQL_GATEWAY_POLICY")
    ?? "policy.yaml";

if (!File.Exists(policyPath))
{
    await Console.Error.WriteLineAsync($"Policy file not found: {Path.GetFullPath(policyPath)}. Pass --policy <path> or set SQL_GATEWAY_POLICY.");
    return 2;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

var policies = new PolicyProvider(policyPath);
builder.Services.AddSingleton(policies);
builder.Services.AddSingleton(SqliteAuditSink.Create(policies.Current.Audit));
builder.Services.AddSingleton<GatewayService>();
builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithTools<GatewayTools>();

await builder.Build().RunAsync();
return 0;
