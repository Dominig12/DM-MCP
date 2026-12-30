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
            if(!await admissions.WaitAsync(0,token))
                return new CallToolResult {
                    IsError=true,
                    Content=[new TextContentBlock { Text=ToolRequestAdmission.RejectionText(maxConcurrentCalls) }]
                };
            try
            {
                using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,shutdown.Token);
                return await next(context,linked.Token);
            }
            catch(DmeSelectionException error)
            {
                Console.Error.WriteLine(error.Message);
                return new CallToolResult {
                    IsError=true,
                    Content=[new TextContentBlock { Text=error.ToJson() }]
                };
            }
            finally{admissions.Release();}
        }))
    .WithStreamServerTransport(new CancellationObservingStream(Console.OpenStandardInput(),shutdown,inputLimit),Console.OpenStandardOutput());
ToolGroups.Register(builder.Services);
var app=builder.Build();
using var stopping=app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(()=>shutdown.Cancel());
await app.RunAsync();
