param(
    [string]$InstallDir = $PSScriptRoot,
    [switch]$Force,
    [switch]$SkipDependencies,
    [switch]$Startup
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 is required.' }
if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or (-not $IsWindows -and -not $IsLinux)) { throw 'Only Windows/Linux x64 are supported.' }
if ($Startup -and $Force) { throw 'Forced installation requires a manual update.' }
$InstallDir = [IO.Path]::GetFullPath($InstallDir)
[IO.Directory]::CreateDirectory($InstallDir) | Out-Null
$rid = if ($IsWindows) { 'win-x64' } else { 'linux-x64' }
$suffix = if ($IsWindows) { '.exe' } else { '' }
$exe = "dm-mcp$suffix"
$marker = Join-Path $InstallDir 'active.txt'
$tmp = Join-Path $InstallDir ('.stage-' + [guid]::NewGuid().ToString('N'))
$slotLock = $null
$tag = $null

function Get-ReleaseBytes([string]$Uri, [int]$Seconds, [long]$MaxBytes) {
    # HttpClient.Timeout covers buffering the body as well as connecting.
    $client = [Net.Http.HttpClient]::new()
    try {
        $client.DefaultRequestHeaders.UserAgent.ParseAdd('DM-MCP-Updater/1')
        $client.Timeout = [TimeSpan]::FromSeconds($Seconds)
        $client.MaxResponseContentBufferSize = $MaxBytes
        return ,$client.GetByteArrayAsync($Uri).GetAwaiter().GetResult()
    } finally { $client.Dispose() }
}

function Set-UpdateStatus([string]$State) {
    try {
        $status = @{ utc = [DateTime]::UtcNow.ToString('o'); status = $State; release = $tag } | ConvertTo-Json -Compress
        [IO.File]::WriteAllText((Join-Path $InstallDir 'last-update.json'), $status)
    } catch { [Console]::Error.WriteLine('Cannot save DM-MCP update status.') }
}

function Assert-NoRecoveryReceipt {
    $journal = $env:DM_MCP_REFACTOR_JOURNAL_DIR
    if (-not [string]::IsNullOrWhiteSpace($journal)) {
        if ([IO.Directory]::GetFiles([IO.Path]::GetFullPath($journal), 'dm-mcp-rename-*.json').Length) {
            throw 'Resolve the outstanding DM-MCP recovery journal before upgrading.'
        }
    }
}

function Install-EntryPoints([string]$Source) {
    foreach ($name in 'start.ps1', 'update.ps1', 'usage.py') {
        $file = Join-Path $Source $name
        $target = Join-Path $InstallDir $name
        if ([IO.File]::Exists($target) -and (Get-FileHash -LiteralPath $file).Hash -eq (Get-FileHash -LiteralPath $target).Hash) { continue }
        $copy = Join-Path $tmp $name
        [IO.File]::Copy($file, $copy)
        [IO.File]::Move($copy, $target, $true)
    }
}

function Test-ReleaseHost([string]$Path, [version]$Version) {
    $info = [Diagnostics.ProcessStartInfo]::new($Path, '--version')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(5000)) { $process.Kill($true); throw 'Release check timed out.' }
        if ($process.ExitCode -ne 0 -or $process.StandardOutput.ReadToEnd().Trim() -ne "$Version.0") {
            throw 'Executable version does not match release.'
        }
    } finally { $process.Dispose() }
}

try { $lock = [IO.File]::Open((Join-Path $InstallDir '.update.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
catch [IO.IOException] {
    if ($Startup) { return }
    throw
}
try {
    $active = if ([IO.File]::Exists($marker)) { [IO.File]::ReadAllText($marker).Trim() } else { 'app' }
    if ($active -cnotin 'app', 'app.alt') { throw 'Invalid active.txt slot.' }
    $app = Join-Path $InstallDir $active
    $installed = [IO.File]::Exists((Join-Path $app $exe))
    $timeout = if ($Startup) { 4 } else { 60 }
    $api = 'https://api.github.com/repos/Dominig12/DM-MCP/releases/latest'
    $release = [Text.Encoding]::UTF8.GetString((Get-ReleaseBytes $api $timeout 2MB)) | ConvertFrom-Json
    if ($release.draft -or $release.prerelease -or $release.tag_name -cnotmatch '^v([0-9]+\.[0-9]+\.[0-9]+)$') { throw 'Invalid stable release.' }
    $tag = $release.tag_name
    $version = [version]$Matches[1]
    if ($Startup -and ($version.Major -ne 0 -or $version.Minor -ne 1)) { throw 'New release series requires a manual upgrade.' }
    if ($installed -and -not $Force) {
        $local = [IO.File]::ReadAllText((Join-Path $app 'version.txt')).Trim()
        if ($local -cnotmatch '^v([0-9]+\.[0-9]+\.[0-9]+)(?:[-+].+)?$') { throw 'Unknown installed version. Inspect before forcing a repair.' }
        if ([version]$Matches[1] -ge $version) {
            if (-not $Startup) {
                if (-not $SkipDependencies) { & (Join-Path $app 'install-deps.ps1') -Destination (Join-Path $InstallDir 'tools') }
                if ([IO.File]::Exists((Join-Path $app 'start.ps1'))) {
                    [IO.Directory]::CreateDirectory($tmp) | Out-Null
                    Install-EntryPoints $app
                }
                Write-Host "Already installed: $local"
            }
            Set-UpdateStatus 'current'
            return
        }
    }
    Assert-NoRecoveryReceipt
    $next = if ($active -eq 'app' -and ($installed -or [IO.Directory]::Exists($app))) { 'app.alt' } else { 'app' }
    $target = Join-Path $InstallDir $next
    # Preserve the pre-launcher app directory once, when that slot is first reused.
    $legacy = $false
    $slotLock = [IO.File]::Open((Join-Path $InstallDir ".$next.lock"), 'OpenOrCreate', 'ReadWrite', 'None')
    if (Test-Path -LiteralPath $target) {
        if ((Get-Item -Force -LiteralPath $target).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked installation slots are unsupported.' }
        $path = Join-Path $target $exe
        $legacy = -not [IO.File]::Exists((Join-Path $target '.dm-mcp-slot'))
        if ($legacy -and ($next -ne 'app' -or -not [IO.File]::Exists($path) -or -not [IO.File]::Exists((Join-Path $target 'version.txt')))) {
            throw "Preserve or move the unmanaged directory $target before upgrading."
        }
        if (Get-Process -Name 'dm-mcp' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $path }) { throw 'Previous DM-MCP slot still in use.' }
    }
    $assetName = "dm-mcp-$rid.zip"
    $assets = @($release.assets | Where-Object name -ceq $assetName)
    $checksums = @($release.assets | Where-Object name -ceq "$assetName.sha256")
    if ($assets.Count -ne 1 -or $checksums.Count -ne 1) { throw "Release $tag is missing $assetName or checksum." }
    $url = "https://github.com/Dominig12/DM-MCP/releases/download/$tag/$assetName"
    $expected = [Text.Encoding]::ASCII.GetString((Get-ReleaseBytes "$url.sha256" $timeout 256)).Trim()
    if ($expected -notmatch '^[A-Fa-f0-9]{64}$' -or ($assets[0].digest -and $assets[0].digest -ne "sha256:$expected")) { throw 'Invalid release digest.' }
    [IO.Directory]::CreateDirectory($tmp) | Out-Null
    $zip = Join-Path $tmp $assetName
    $downloadTimeout = if ($Startup) { 35 } else { 180 }
    [IO.File]::WriteAllBytes($zip, (Get-ReleaseBytes $url $downloadTimeout 128MB))
    if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $expected) { throw 'Invalid release checksum.' }
    $stage = Join-Path $tmp 'app'
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $stage)
    $programs = @($exe, "tools/dm-mcp-tree$suffix", "tools/dm-mcp-resources$suffix")
    foreach ($name in $programs + @('version.txt','start.ps1','update.ps1','install-deps.ps1','usage.py')) {
        $file = Join-Path $stage $name
        if (-not [IO.File]::Exists($file) -or (Get-Item -LiteralPath $file).Length -eq 0) { throw "Missing release file $name." }
        if ($IsLinux -and $name -in $programs) {
            & chmod +x $file
            if ($LASTEXITCODE) { throw "chmod failed for $name." }
        }
    }
    if ([IO.File]::ReadAllText((Join-Path $stage 'version.txt')).Trim() -cne $tag) { throw 'Invalid package version.' }
    Test-ReleaseHost (Join-Path $stage $exe) $version
    if (-not $Startup -and -not $SkipDependencies) { & (Join-Path $stage 'install-deps.ps1') -Destination (Join-Path $InstallDir 'tools') }
    Assert-NoRecoveryReceipt
    [IO.File]::WriteAllText((Join-Path $stage '.dm-mcp-slot'), $tag)
    if ($legacy) { [IO.Directory]::Move($target, (Join-Path $InstallDir ('app.saved-' + [guid]::NewGuid().ToString('N')))) }
    elseif ([IO.Directory]::Exists($target)) { [IO.Directory]::Move($target, (Join-Path $tmp 'retired')) }
    [IO.Directory]::Move($stage, $target)
    Install-EntryPoints $target
    $pending = Join-Path $tmp 'active.txt'
    [IO.File]::WriteAllText($pending, $next)
    [IO.File]::Move($pending, $marker, $true)
    Set-UpdateStatus 'installed'
    Write-Host "Installed $tag in $target"
} catch {
    Set-UpdateStatus 'failed'
    throw
} finally {
    if ($slotLock) { $slotLock.Dispose() }
    if ([IO.Directory]::Exists($tmp)) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    $lock.Dispose()
}
