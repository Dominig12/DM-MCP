using System.Text;
using System.Text.Json;

static void Check(bool condition,string message)
{
    if(!condition)throw new Exception(message);
}
static async Task Reject<T>(Func<Task> action) where T:Exception
{
    try{await action();}
    catch(T){return;}
    throw new Exception("Expected "+typeof(T).Name);
}
static byte[] Bytes(string text)=>Encoding.UTF8.GetBytes(text);
var first="{\"text\":\"Привет 🌹\\nline\"}";
var second="{\"number\":42}";
using var output=new MemoryStream();
using var input=new ChunkedStream(Bytes(first+"\r\n"+second+"\n"),3);
var frames=new NativeJsonFrames(input,output,128);
var a=await frames.Read(default);
var b=await frames.Read(default);
Check(a.GetProperty("text").GetString()=="Привет 🌹\nline","UTF-8 split or escaped newline corrupted");
Check(b.GetProperty("number").GetInt32()==42,"Second frame lost");
await Reject<EndOfStreamException>(async()=>{await frames.Read(default);});
await frames.Write(new {message="Привет 🌹"},default);
var written=output.ToArray();
Check(written[^1]==(byte)'\n',"No LF terminator");
using(var doc=JsonDocument.Parse(written.AsMemory(0,written.Length-1)))
    Check(doc.RootElement.GetProperty("message").GetString()=="Привет 🌹","Wrong request JSON");
var traffic=JsonSerializer.SerializeToElement(frames.Traffic());
Check(traffic.GetProperty("queryCount").GetInt64()==1,"Query count");
Check(traffic.GetProperty("requestBytes").GetInt64()==written.Length-1,"Request bytes");
Check(traffic.GetProperty("responseBytes").GetInt64()==Bytes(first+"\r"+second).Length,"Response bytes");

using var bufferedInput=new MemoryStream(Bytes("{\"x\":1}\n{\"x\":2}\n"));
var buffered=new NativeJsonFrames(bufferedInput,Stream.Null);
var old=await buffered.Read(default);
Check((await buffered.Read(default)).GetProperty("x").GetInt32()==2,"Buffered second frame lost");
Check(old.GetProperty("x").GetInt32()==1,"Returned document lost ownership");
using var exactInput=new ChunkedStream(Bytes("\"123456\"\n"),2);
var exact=new NativeJsonFrames(exactInput,Stream.Null,8);
Check((await exact.Read(default)).GetString()=="123456","Exact limit rejected");
using var overInput=new ChunkedStream(Bytes("\"1234567\"\n"),2);
await Reject<InvalidDataException>(async()=>{await new NativeJsonFrames(overInput,Stream.Null,8).Read(default);});
using var partialInput=new MemoryStream(Bytes("{}"));
await Reject<EndOfStreamException>(async()=>{await new NativeJsonFrames(partialInput,Stream.Null).Read(default);});
using var repeatedPartialInput=new MemoryStream(Bytes("{}"));
var repeatedPartial=new NativeJsonFrames(repeatedPartialInput,Stream.Null);
await Reject<EndOfStreamException>(async()=>{await repeatedPartial.Read(default);});
await Reject<InvalidOperationException>(async()=>{await repeatedPartial.Read(default);});
using var malformedInput=new MemoryStream(Bytes("{oops}\n"));
await Reject<JsonException>(async()=>{await new NativeJsonFrames(malformedInput,Stream.Null).Read(default);});
using var malformedAgainInput=new MemoryStream(Bytes("{oops}\n{\"x\":1}\n"));
var malformedAgain=new NativeJsonFrames(malformedAgainInput,Stream.Null);
await Reject<JsonException>(async()=>{await malformedAgain.Read(default);});
await Reject<InvalidOperationException>(async()=>{await malformedAgain.Read(default);});
var accumulatedMalformed=new NativeJsonFrames(new ChunkedStream(Bytes("{oops}\n{\"x\":1}\n"),2),Stream.Null);
await Reject<JsonException>(async()=>{await accumulatedMalformed.Read(default);});
await Reject<InvalidOperationException>(async()=>{await accumulatedMalformed.Read(default);});
var oversizedAgain=new NativeJsonFrames(new ChunkedStream(Bytes("\"1234567\"\n"),2),Stream.Null,8);
await Reject<InvalidDataException>(async()=>{await oversizedAgain.Read(default);});
await Reject<InvalidOperationException>(async()=>{await oversizedAgain.Read(default);});
using var cleanEofInput=new MemoryStream();
var cleanEof=new NativeJsonFrames(cleanEofInput,Stream.Null);
await Reject<EndOfStreamException>(async()=>{await cleanEof.Read(default);});
await Reject<EndOfStreamException>(async()=>{await cleanEof.Read(default);});
using var failedWriteOutput=new FailSecondWriteStream();
var failedWriteFrames=new NativeJsonFrames(Stream.Null,failedWriteOutput);
await Reject<IOException>(()=>failedWriteFrames.Write(new {x=1},default));
await Reject<InvalidOperationException>(()=>failedWriteFrames.Write(new {x=2},default));
Check(failedWriteOutput.WriteCalls==2,"Poisoned write reached the output stream again");
Check(JsonSerializer.SerializeToElement(failedWriteFrames.Traffic()).GetProperty("queryCount").GetInt64()==0,"Failed write counted as a query");
using var writeLimit=new MemoryStream();
await Reject<InvalidDataException>(()=>new NativeJsonFrames(Stream.Null,writeLimit,8).Write("1234567",default));
Check(writeLimit.Length==0,"Oversized request partially written");
using var recoverRequestOutput=new MemoryStream();
var recoverRequestFrames=new NativeJsonFrames(Stream.Null,recoverRequestOutput,8);
await Reject<InvalidDataException>(()=>recoverRequestFrames.Write("1234567",default));
await recoverRequestFrames.Write("x",default);
Check(recoverRequestOutput.ToArray()[^1]==(byte)'\n',"Rejected oversized request poisoned the output stream");
using var canceled=new CancellationTokenSource();
canceled.Cancel();
await Reject<OperationCanceledException>(async()=>{await buffered.Read(canceled.Token);});
await Reject<OperationCanceledException>(()=>buffered.Write(new {},canceled.Token));

using var lineShutdown=new CancellationTokenSource();
using var boundedLines=new CancellationObservingStream(new ChunkedStream(Bytes("12345678\n12345678\n"),3),lineShutdown,8);
using(var reader=new StreamReader(boundedLines,Encoding.UTF8))
{
    Check(await reader.ReadLineAsync()=="12345678","Bounded first line failed");
    Check(await reader.ReadLineAsync()=="12345678","Newline did not reset input frame budget");
    Check(!lineShutdown.IsCancellationRequested,"Line limit cancelled a valid stream");
}
using var overShutdown=new CancellationTokenSource();
using var oversizeLine=new CancellationObservingStream(new ChunkedStream(Bytes("123456789\n"),2),overShutdown,8);
await Reject<InvalidDataException>(async()=>{await oversizeLine.CopyToAsync(Stream.Null);});
Check(overShutdown.IsCancellationRequested,"Oversized input line did not trigger shutdown");
using var eofShutdown=new CancellationTokenSource();
using var emptyInput=new CancellationObservingStream(Stream.Null,eofShutdown,8);
Check(await emptyInput.ReadAsync(new byte[1])==0,"Empty input did not report EOF");
Check(eofShutdown.IsCancellationRequested,"EOF did not trigger shutdown");
var configured=Environment.GetEnvironmentVariable("DM_MCP_MAX_MCP_INPUT_FRAME_BYTES");
try
{
    Environment.SetEnvironmentVariable("DM_MCP_MAX_MCP_INPUT_FRAME_BYTES",null);
    Check(CancellationObservingStream.ConfiguredMaxLineBytes()==CancellationObservingStream.DefaultMaxLineBytes,"Default input frame limit changed");
    Environment.SetEnvironmentVariable("DM_MCP_MAX_MCP_INPUT_FRAME_BYTES","1024");
    Check(CancellationObservingStream.ConfiguredMaxLineBytes()==1024,"Configured input frame limit ignored");
    Environment.SetEnvironmentVariable("DM_MCP_MAX_MCP_INPUT_FRAME_BYTES","100");
    try{CancellationObservingStream.ConfiguredMaxLineBytes();throw new Exception("Invalid input frame limit accepted");}
    catch(ArgumentException){}
}
finally{Environment.SetEnvironmentVariable("DM_MCP_MAX_MCP_INPUT_FRAME_BYTES",configured);}
var concurrentPrevious=Environment.GetEnvironmentVariable("DM_MCP_MAX_CONCURRENT_TOOL_CALLS");
try
{
    Environment.SetEnvironmentVariable("DM_MCP_MAX_CONCURRENT_TOOL_CALLS",null);
    Check(ToolRequestAdmission.ConfiguredMaxConcurrentCalls()==ToolRequestAdmission.DefaultMaxConcurrentCalls,"Default tool concurrency limit changed");
    Environment.SetEnvironmentVariable("DM_MCP_MAX_CONCURRENT_TOOL_CALLS","1");
    Check(ToolRequestAdmission.ConfiguredMaxConcurrentCalls()==1,"Configured tool concurrency limit ignored");
    Environment.SetEnvironmentVariable("DM_MCP_MAX_CONCURRENT_TOOL_CALLS","0");
    try{ToolRequestAdmission.ConfiguredMaxConcurrentCalls();throw new Exception("Invalid tool concurrency limit accepted");}
    catch(ArgumentException){}
    using var rejected=JsonDocument.Parse(ToolRequestAdmission.RejectionText(1));
    Check(rejected.RootElement.GetProperty("code").GetString()=="tool_concurrency_limit"&&
        rejected.RootElement.GetProperty("maxConcurrentCalls").GetInt32()==1&&
        !rejected.RootElement.GetProperty("queued").GetBoolean(),"Rejection text not structured");
}
finally{Environment.SetEnvironmentVariable("DM_MCP_MAX_CONCURRENT_TOOL_CALLS",concurrentPrevious);}
Console.WriteLine("Native JSON frame regression checks passed.");
ExploreTablesTests.Run();

sealed class ChunkedStream(byte[] data,int chunk):MemoryStream(data)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
        =>base.ReadAsync(buffer[..Math.Min(chunk,buffer.Length)],cancellationToken);
}

sealed class FailSecondWriteStream:MemoryStream
{
    internal int WriteCalls;
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancellationToken=default)
    {
        WriteCalls++;
        if(WriteCalls==2)return ValueTask.FromException(new IOException("simulated request flush failure"));
        return base.WriteAsync(buffer,cancellationToken);
    }
}
