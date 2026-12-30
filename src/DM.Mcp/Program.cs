using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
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
var maxConcurrentCalls=ToolRequestAdmission.ConfiguredMaxConcurrentCalls();
var admissions=new SemaphoreSlim(maxConcurrentCalls,maxConcurrentCalls);
builder.Services.AddSingleton<Workspace>();
builder.Services.AddMcpServer()
    .WithRequestFilters(filters=>filters.AddCallToolFilter(next=>
        async (context,token)=>{
            var usage=context.Services!.GetRequiredService<Workspace>().Usage;
            if(!await admissions.WaitAsync(0,token))
            {
                var text=ToolRequestAdmission.RejectionText(maxConcurrentCalls);
                usage.Rejected(text);
                return new CallToolResult { IsError=true,Content=[new TextContentBlock { Text=text }] };
            }
            try
            {
                using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,shutdown.Token);
                return await usage.Track(context,async ()=>
                {
                    try { return await next(context,linked.Token); }
                    catch(DmeSelectionException error)
                    {
                        Console.Error.WriteLine(error.Message);
                        return new CallToolResult { IsError=true,Content=[new TextContentBlock { Text=error.ToJson() }] };
                    }
                },linked.Token);
            }
            finally{admissions.Release();}
        }))
    .WithStreamServerTransport(new CancellationObservingStream(Console.OpenStandardInput(),shutdown,inputLimit),Console.OpenStandardOutput());
ToolGroups.Register(builder.Services);
var app=builder.Build();
using var stopping=app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(()=>shutdown.Cancel());
var workspace=app.Services.GetRequiredService<Workspace>();
await app.RunAsync();
if(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DM_MCP_USAGE_DIR")))
    UsageExport.Save(workspace.Root,workspace.Usage.Report());
