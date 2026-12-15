param(
    [string]$Destination = (Join-Path $PSScriptRoot '..\tools'),
    [string]$Tag = 'suite-1.12'
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 is required.' }
if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or (-not $IsWindows -and -not $IsLinux)) { throw 'Only Windows/Linux x64 are supported by this installer.' }
$Destination = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$base = "https://github.com/SpaceManiac/SpacemanDMM/releases/download/$Tag"
$tmp = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    $manifest = Join-Path $tmp "$Tag.sha256"
    Invoke-WebRequest -Uri "$base/$Tag.sha256" -OutFile $manifest -TimeoutSec 120
    $lines = Get-Content -LiteralPath $manifest
    foreach ($tool in @('dm-langserver','dreamchecker','dmm-tools','dmdoc')) {
        $name = if ($IsWindows) { "$tool.exe" } else { $tool }
        $escaped = [regex]::Escape($name)
        $match = @($lines | Where-Object { $_ -match "^[a-fA-F0-9]{64}\s+\*?(?:\./)?$escaped$" })
        if ($match.Count -ne 1) { throw "Missing or ambiguous checksum for $name" }
        $expected = $match[0].Substring(0,64)
        $dest = Join-Path $Destination $name
        if ((Test-Path -LiteralPath $dest) -and (Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash -eq $expected) { continue }
        $download = Join-Path $tmp $name
        Invoke-WebRequest -Uri "$base/$name" -OutFile $download -TimeoutSec 120
        if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $expected) { throw "Checksum mismatch: $name" }
        Move-Item -LiteralPath $download -Destination $dest -Force
        if ($IsLinux) { & chmod +x $dest; if ($LASTEXITCODE) { throw "chmod failed for $name" } }
    }
    Write-Host "SpacemanDMM $Tag installed in $Destination"
} finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
