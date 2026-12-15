using System.Text.Json;
using System.Text.RegularExpressions;

internal static class CompilerDiagnostics
{
    // DreamMaker emits file:line:error: message (or warning / warning (code)).
    // A project build may wrap or transform these lines. Keep unmatched log output.
    private static readonly Regex Pattern = new(
        @"^(?<file>.+?):(?<line>[0-9]+):\s*(?<severity>error|warning|info)(?:\s*\((?<code>[^)]+)\))?\s*:\s*(?<message>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    public static object Extract(JsonElement result)
    {
        var stdout = result.GetProperty("stdout").GetString() ?? "";
        var stderr = result.GetProperty("stderr").GetString() ?? "";
        var items = new List<object>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int matched = 0;
        foreach (var line in (stdout + "\n" + stderr).Split('\n'))
        {
            var match = Pattern.Match(line.TrimEnd('\r'));
            if (!match.Success || !int.TryParse(match.Groups["line"].Value, out var lineNumber)) continue;
            if (!seen.Add(line.Trim())) continue;
            matched++;
            if (items.Count >= 100) continue;
            items.Add(new {
                file = match.Groups["file"].Value, line = lineNumber,
                severity = match.Groups["severity"].Value.ToLowerInvariant(),
                code = match.Groups["code"].Success ? match.Groups["code"].Value : null,
                message = match.Groups["message"].Value
            });
        }
        return new { source = "dreammaker-output-best-effort", totalMatched = matched, items,
            truncated = matched > items.Count || stdout.Contains("[output truncated; end follows]") || stderr.Contains("[output truncated; end follows]"),
            complete = false };
    }
}
