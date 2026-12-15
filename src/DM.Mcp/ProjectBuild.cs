using System.Text.RegularExpressions;

internal sealed record BuildPlan(string backend, string profile, string executable, string[] arguments, string root, Dictionary<string,string> dependencies, string[] supportedProfiles, bool enabled);

internal static class ProjectBuild
{
    private static readonly string[] Ss13Profiles = ["auto", "direct", "dm", "low-memory", "full", "tgui", "test-hermetic", "test-full-map"];
    private static readonly string[] GenericProfiles = ["auto", "direct"];
    public static bool HasSs13Pipeline(Workspace workspace)
        => File.Exists(Path.Combine(workspace.Root, "tgstation.dme"))
           && File.Exists(Path.Combine(workspace.Root, "dependencies.sh"))
           && File.Exists(Path.Combine(workspace.Root, "tools", "build", "build.js"))
           && File.Exists(Path.Combine(workspace.Root, "tools", "build", OperatingSystem.IsWindows() ? "build.bat" : "build"));

    private static Dictionary<string,string> ReadVersions(string root)
    {
        var result = new Dictionary<string,string>(StringComparer.Ordinal);
        var file = Path.Combine(root, "dependencies.sh");
        if (!File.Exists(file) || new FileInfo(file).Length > 128 * 1024) return result;
        foreach (var line in File.ReadLines(file))
        {
            // Read only literal version assignments; never source the shell file.
            var m = Regex.Match(line, @"^\s*export\s+(BYOND_MAJOR|BYOND_MINOR|NODE_VERSION_LTS|NODE_VERSION_COMPAT|PYTHON_VERSION|RUST_G_VERSION|SPACEMAN_DMM_VERSION|EXTOOLS_VERSION)\s*=\s*['""]?([A-Za-z0-9._-]+)['""]?\s*(?:#.*)?$");
            if (m.Success) result[m.Groups[1].Value] = m.Groups[2].Value;
        }
        if (result.TryGetValue("BYOND_MAJOR", out var major) && result.TryGetValue("BYOND_MINOR", out var minor))
            result["BYOND"] = major + "." + minor;
        return result;
    }

    public static BuildPlan Plan(Workspace workspace, string profile)
    {
        var ss13 = HasSs13Pipeline(workspace);
        var supported = ss13 ? Ss13Profiles : GenericProfiles;
        if (profile == "auto" && !string.IsNullOrWhiteSpace(workspace.Options.DefaultBuildProfile))
            profile = workspace.Options.DefaultBuildProfile;
        if (!supported.Contains(profile, StringComparer.Ordinal))
            throw new ArgumentException("Unsupported build profile. Available: " + string.Join(", ", supported));
        if (profile == "auto") profile = ss13 ? "low-memory" : "direct";
        var versions = ReadVersions(workspace.Root);
        var enabled = Environment.GetEnvironmentVariable("DM_MCP_ALLOW_BUILD") == "1";
        if (profile == "direct")
            return new("dreammaker", profile, workspace.Tool(OperatingSystem.IsWindows() ? "dm" : "DreamMaker", "DM_MCP_DREAMMAKER"), [workspace.Dme()], workspace.Root, versions, supported, enabled);
        // All project commands and arguments are fixed allowlisted constants.
        string[] targets = profile switch
        {
            "dm" => ["dm"],
            "low-memory" => ["dm", "-DLOWMEMORYMODE"],
            "full" => [],
            "tgui" => ["tgui", "tg-font"],
            "test-hermetic" => ["--ci", "dm-test-build", "--unit-test-profile=hermetic", "--warnings-as-errors"],
            "test-full-map" => ["--ci", "dm-test-build", "--unit-test-profile=full-map", "--warnings-as-errors"],
            _ => throw new ArgumentException("Unknown profile.")
        };
        // Use the relative batch path with a fixed command; ProcessStartInfo.WorkingDirectory
        // selects the project, even when its absolute path contains spaces.
        return OperatingSystem.IsWindows()
            ? new("ss13", profile, Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", @"tools\build\build.bat", ..targets], workspace.Root, versions, supported, enabled)
            : new("ss13", profile, "bash", ["tools/build/build", ..targets], workspace.Root, versions, supported, enabled);
    }
}
