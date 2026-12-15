param(
    [string]$InstallDir = $PSScriptRoot,
    [switch]$Force,
    [switch]$SkipDependencies
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 is required.' }
if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or (-not $IsWindows -and -not $IsLinux)) { throw 'Only Windows/Linux x64 are supported.' }
$InstallDir = [IO.Path]::GetFullPath($InstallDir)
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
$lockPath = Join-Path $InstallDir '.update.lock'
$lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
$rid = if ($IsWindows) { 'win-x64' } else { 'linux-x64' }
$exe = if ($IsWindows) { 'dm-mcp.exe' } else { 'dm-mcp' }
$app = Join-Path $InstallDir 'app'
$backup = Join-Path $InstallDir 'app.previous'
$tmp = Join-Path $InstallDir ('.stage-' + [guid]::NewGuid().ToString())
try {
    $release = Invoke-RestMethod -Uri 'https://api.github.com/repos/Dominig12/DM-MCP/releases/latest' -TimeoutSec 60
    $tag = $release.tag_name
    $assetName = "dm-mcp-$rid.zip"
    $asset = @($release.assets | Where-Object name -eq $assetName)
    $hashAsset = @($release.assets | Where-Object name -eq "$assetName.sha256")
    if ($asset.Count -ne 1 -or $hashAsset.Count -ne 1) { throw "Release $tag is missing $assetName or checksum." }
    $versionPath = Join-Path $app 'version.txt'
    if ((-not $Force) -and (Test-Path -LiteralPath $versionPath) -and (Get-Content -LiteralPath $versionPath -Raw).Trim() -eq $tag -and (Test-Path -LiteralPath (Join-Path $app $exe))) {
        Write-Host "Already installed: $tag"
        if (-not $SkipDependencies) { & (Join-Path $app 'install-deps.ps1') -Destination (Join-Path $InstallDir 'tools') }
        if ([IO.Path]::GetFullPath($PSCommandPath) -ne (Join-Path $InstallDir 'update.ps1')) { Copy-Item -LiteralPath (Join-Path $app 'update.ps1') -Destination (Join-Path $InstallDir 'update.ps1') -Force }
        return
    }
    if (Get-Process -Name 'dm-mcp' -ErrorAction SilentlyContinue) { throw 'Close MCP clients / dm-mcp processes before updating.' }
    New-Item -ItemType Directory -Path $tmp | Out-Null
    $zip = Join-Path $tmp $assetName
    $checksum = "$zip.sha256"
    Invoke-WebRequest -Uri $asset[0].browser_download_url -OutFile $zip -TimeoutSec 180
    Invoke-WebRequest -Uri $hashAsset[0].browser_download_url -OutFile $checksum -TimeoutSec 60
    $expected = (Get-Content -LiteralPath $checksum -Raw).Trim()
    if ($expected -notmatch '^[A-Fa-f0-9]{64}$' -or (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $expected) { throw 'Invalid release checksum.' }
    $stage = Join-Path $tmp 'app'
    Expand-Archive -LiteralPath $zip -DestinationPath $stage
    $candidate = Join-Path $stage $exe
    if (-not (Test-Path -LiteralPath $candidate) -or (Get-Content -LiteralPath (Join-Path $stage 'version.txt') -Raw).Trim() -ne $tag) { throw 'Invalid package.' }
    if ($IsLinux) {
        & chmod +x $candidate
        if ($LASTEXITCODE) { throw 'chmod failed.' }
        $resourceWorker = Join-Path $stage 'tools/dm-mcp-resources'
        if (Test-Path -LiteralPath $resourceWorker) {
            & chmod +x $resourceWorker
            if ($LASTEXITCODE) { throw 'chmod failed for resource worker.' }
        }
        $treeWorker = Join-Path $stage 'tools/dm-mcp-tree'
        if (Test-Path -LiteralPath $treeWorker) {
            & chmod +x $treeWorker
            if ($LASTEXITCODE) { throw 'chmod failed for semantic tree worker.' }
        }
    }
    & $candidate --version
    if ($LASTEXITCODE) { throw 'New executable failed its smoke check.' }
    if (-not $SkipDependencies) { & (Join-Path $stage 'install-deps.ps1') -Destination (Join-Path $InstallDir 'tools') }
    if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
    if (Test-Path -LiteralPath $app) { Move-Item -LiteralPath $app -Destination $backup }
    try { Move-Item -LiteralPath $stage -Destination $app }
    catch {
        if ((Test-Path -LiteralPath $backup) -and -not (Test-Path -LiteralPath $app)) { Move-Item -LiteralPath $backup -Destination $app }
        throw
    }
    Copy-Item -LiteralPath (Join-Path $app 'update.ps1') -Destination (Join-Path $InstallDir 'update.ps1') -Force
    Write-Host "Installed $tag : $(Join-Path $app $exe)"
} finally {
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    $lock.Dispose()
}
