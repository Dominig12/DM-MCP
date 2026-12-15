using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

if (args.Contains("--version"))
{
    Console.WriteLine(typeof(Workspace).Assembly.GetName().Version);
    return;
}

var builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton<Workspace>();
builder.Services.AddMcpServer().WithStdioServerTransport();
ToolGroups.Register(builder.Services);
await builder.Build().RunAsync();
