using System.Text.Json;

internal static class UsageExport
{
    private const int MaxFiles = 256, MaxBytes = 16 * 1024 * 1024;
    private const string Prefix = "dm-mcp-usage-";

    private static void CheckDirectory(DirectoryInfo directory)
    {
        for (DirectoryInfo? item = directory; item is not null; item = item.Parent)
            if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0 || item.LinkTarget is not null)
                throw new IOException();
    }

    // Best effort at orderly shutdown. Only the operator can select a destination.
    internal static void Save(string root, object report)
    {
        var reason = "expected an existing unlinked directory outside the workspace";
        try
        {
            var raw = Environment.GetEnvironmentVariable("DM_MCP_USAGE_DIR");
            if (string.IsNullOrWhiteSpace(raw)) return;
            var directory = new DirectoryInfo(raw);
            var relative = Path.GetRelativePath(root, directory.FullName);
            if (!Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new IOException();
            CheckDirectory(new DirectoryInfo(root));
            CheckDirectory(directory);

            // Serialize quota checks and publication across cooperating local hosts.
            reason = "export lock unavailable";
            using var mutex = new Mutex(false, "dm-mcp-usage-export-v1");
            try { if (!mutex.WaitOne(1000)) throw new IOException(); }
            catch (AbandonedMutexException) { /* Lock acquired. Recount from disk. */ }
            try
            {
                reason = "directory scan or serialization failed";
                var payload = JsonSerializer.SerializeToUtf8Bytes(report);
                int count = 0;
                long remaining = MaxBytes - payload.Length;
                foreach (var entry in directory.EnumerateFileSystemInfos(Prefix + "*.json"))
                {
                    if (entry is not FileInfo file || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException();
                    if (++count >= MaxFiles || (remaining -= file.Length) < 0) break;
                }
                reason = "report quota reached (256 files or 16 MiB)";
                if (count >= MaxFiles || remaining < 0) throw new IOException();
                reason = "could not write report";
                CheckDirectory(directory);
                var path = Path.Combine(directory.FullName, $"{Prefix}{Guid.NewGuid():N}.json");
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var temp = path + ".tmp";
                var stream = new FileStream(temp, options);
                try
                {
                    using (stream) stream.Write(payload);
                    File.Move(temp, path, overwrite: false);
                }
                catch
                {
                    File.Delete(temp); // Only the file we successfully created above.
                    throw;
                }
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception)
        {
            try { Console.Error.WriteLine($"DM_MCP_USAGE_DIR export skipped: {reason}."); }
            catch (Exception) { /* stderr may already be closed. */ }
        }
    }
}
