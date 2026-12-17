using System.Text.Json;

// Zero-queue admission for concurrent MCP call-tool requests. Excess calls
// fail immediately with a structured tool error instead of accumulating as
// unbounded SDK tasks or waiting on the workspace gate.
internal static class ToolRequestAdmission
{
    internal const int DefaultMaxConcurrentCalls=8;
    internal const int MaxConcurrentCallsCeiling=64;
    internal static int ConfiguredMaxConcurrentCalls()
    {
        var raw=Environment.GetEnvironmentVariable("DM_MCP_MAX_CONCURRENT_TOOL_CALLS");
        if(string.IsNullOrWhiteSpace(raw))return DefaultMaxConcurrentCalls;
        if(!int.TryParse(raw,out var value)||value<1||value>MaxConcurrentCallsCeiling)
            throw new ArgumentException("DM_MCP_MAX_CONCURRENT_TOOL_CALLS must be an integer from 1 to 64.");
        return value;
    }
    internal static string RejectionText(int limit)=>JsonSerializer.Serialize(new {
        error="MCP tool concurrency limit reached; retry after an active call completes.",
        code="tool_concurrency_limit",
        maxConcurrentCalls=limit,
        queued=false,
        recovery="No request was queued. Retry after an in-flight tool call finishes or cancel it explicitly."
    });
}
