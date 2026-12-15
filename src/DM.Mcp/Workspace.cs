using System.Diagnostics;
using System.Text;
using System.Text.Json;

public sealed class Workspace
{
    public string Root { get; } = Path.GetFullPath(Environment.GetEnvironmentVariable("DM_MCP_ROOT") ?? Directory.GetCurrentDirectory());
    private readonly SemaphoreSlim gate = new(1, 1);
    public string Dme()
    {
        var explicitPath = Environment.GetEnvironmentVariable("DM_MCP_DME");
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return FileInRoot(explicitPath, ".dme");
        var files = Directory.GetFiles(Root, "*.dme", SearchOption.TopDirectoryOnly);
        return files.Length == 1 ? files[0] : throw new InvalidOperationException("Set DM_MCP_DME to select one .dme; for LSP with multiple environments configure SpacemanDMM.toml.");
    }
    public string FileInRoot(string path, string extension)
    {
        var full = Path.GetFullPath(path, Root);
        var relative = Path.GetRelativePath(Root, full);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(relative))
            throw new ArgumentException("Path outside workspace.");
        if (!Path.GetExtension(full).Equals(extension, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            throw new ArgumentException("Expected an existing " + extension + " file.");
        return full;
    }
    public string Tool(string name, string env)
    {
        var configured = Environment.GetEnvironmentVariable(env);
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        var executable = name + (OperatingSystem.IsWindows() ? ".exe" : "");
        foreach (var dir in new[] { Path.Combine(AppContext.BaseDirectory, "tools"), Path.Combine(AppContext.BaseDirectory, "..", "tools") })
        {
            var path = Path.GetFullPath(Path.Combine(dir, executable));
            if (File.Exists(path)) return path;
        }
        return executable;
    }
    public ProcessStartInfo StartInfo(string executable, IEnumerable<string> arguments)
    {
        var psi = new ProcessStartInfo(executable) { WorkingDirectory = Root, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        return psi;
    }
    public async Task<string> Run(string executable, IEnumerable<string> args, int timeout, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeout, 1, 900)));
        await gate.WaitAsync(limit.Token);
        try
        {
            using var process = Process.Start(StartInfo(executable, args)) ?? throw new InvalidOperationException("Cannot start process.");
            try
            {
                process.StandardInput.Close();
                var stdout = Capture(process.StandardOutput, limit.Token);
                var stderr = Capture(process.StandardError, limit.Token);
                await process.WaitForExitAsync(limit.Token);
                return JsonSerializer.Serialize(new { exitCode = process.ExitCode, stdout = await stdout, stderr = await stderr });
            }
            finally { Kill(process); }
        }
        finally { gate.Release(); }
    }
    internal static void Kill(Process process)
    {
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(3000); } }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
    private static async Task<string> Capture(StreamReader reader, CancellationToken token)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        int n;
        while ((n = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            var take = Math.Min(n, 24000 - output.Length);
            if (take > 0) output.Append(buffer, 0, take);
            if (take < n) truncated = true;
        }
        return output.ToString() + (truncated ? "\n[output truncated]" : "");
    }
    public async Task<string> Semantic(string method, object parameters, string? document, int offset, int limit, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(300));
        await gate.WaitAsync(timeout.Token);
        try
        {
            // A fresh worker sees all on-disk changes, including files modified by another agent.
            using var lsp = new LspSession(StartInfo(Tool("dm-langserver", "DM_MCP_LANGSERVER"), []));
            await lsp.Request("initialize", new { processId = Environment.ProcessId, rootUri = new Uri(Path.TrimEndingDirectorySeparator(Root) + Path.DirectorySeparatorChar).AbsoluteUri, capabilities = new { } }, timeout.Token);
            await lsp.Notify("initialized", new { }, timeout.Token);
            if (document is not null)
            {
                var text = await File.ReadAllTextAsync(document, timeout.Token);
                await lsp.Notify("textDocument/didOpen", new { textDocument = new { uri = new Uri(document).AbsoluteUri, languageId = "dm", version = 1, text } }, timeout.Token);
            }
            var value = await lsp.Request(method, parameters, timeout.Token);
            offset = Math.Max(0, offset);
            limit = Math.Clamp(limit, 1, 100);
            if (value.ValueKind == JsonValueKind.Array)
            {
                var page = new List<JsonElement>();
                var chars = 0;
                foreach (var item in value.EnumerateArray().Skip(offset).Take(limit))
                {
                    chars += item.GetRawText().Length;
                    if (chars > 40000) break;
                    page.Add(item);
                }
                return JsonSerializer.Serialize(new { total = value.GetArrayLength(), offset, nextOffset = page.Count > 0 && offset + page.Count < value.GetArrayLength() ? (int?)(offset + page.Count) : null, items = page, oversizedItem = page.Count == 0 && offset < value.GetArrayLength() });
            }
            var raw = value.GetRawText();
            return raw.Length <= 40000 ? raw : JsonSerializer.Serialize(new { truncated = true, preview = raw[..40000] });
        }
        finally { gate.Release(); }
    }
}
