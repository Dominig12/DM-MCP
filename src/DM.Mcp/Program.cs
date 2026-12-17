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
var shutdown = new CancellationTokenSource();
var inputLimit=CancellationObservingStream.ConfiguredMaxLineBytes();
builder.Services.AddSingleton<Workspace>();
builder.Services.AddMcpServer()
    .WithRequestFilters(filters=>filters.AddCallToolFilter(next=>
        async (context,token)=>{
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,shutdown.Token);
            return await next(context,linked.Token);
        }))
    .WithStreamServerTransport(new CancellationObservingStream(Console.OpenStandardInput(),shutdown,inputLimit),Console.OpenStandardOutput());
ToolGroups.Register(builder.Services);
var app=builder.Build();
using var stopping=app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(()=>shutdown.Cancel());
await app.RunAsync();
