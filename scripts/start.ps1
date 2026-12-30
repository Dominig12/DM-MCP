# PowerShell 7 stdio entry point. Keep the host's three OS handles intact.
$ErrorActionPreference = 'Stop'
if ($env:DM_MCP_AUTO_UPDATE -ne '0') {
    try { & (Join-Path $PSScriptRoot 'update.ps1') -Startup *> $null }
    catch { [Console]::Error.WriteLine('DM-MCP update skipped: ' + $_.Exception.Message) }
}

$exe = if ($IsWindows) { 'dm-mcp.exe' } else { 'dm-mcp' }
$slots = @('app', 'app.alt')
$marker = Join-Path $PSScriptRoot 'active.txt'
if ([IO.File]::Exists($marker) -and [IO.File]::ReadAllText($marker).Trim() -ceq 'app.alt') {
    [array]::Reverse($slots)
}
foreach ($slot in $slots) {
    $lease = $null
    try {
        # An updater may reuse only an idle slot. Directly inherit stdin/stdout
        # instead of putting PowerShell's text pipeline between client and server.
        $lease = [IO.File]::Open((Join-Path $PSScriptRoot ".$slot.lock"), 'OpenOrCreate', 'Read', 'Read')
        $path = Join-Path $PSScriptRoot "$slot/$exe"
        $info = [Diagnostics.ProcessStartInfo]::new($path)
        $info.UseShellExecute = $false
        $info.WorkingDirectory = $PWD.ProviderPath
        foreach ($argument in $args) { $info.ArgumentList.Add($argument) }
        $server = [Diagnostics.Process]::Start($info)
    } catch {
        if ($lease) { $lease.Dispose() }
        [Console]::Error.WriteLine("Cannot start DM-MCP from $slot. " + $_.Exception.Message)
        continue
    }
    try {
        $server.WaitForExit()
        exit $server.ExitCode
    } finally {
        $server.Dispose()
        $lease.Dispose()
    }
}
throw 'No runnable DM-MCP installation. Run update.ps1 to install or repair it.'
