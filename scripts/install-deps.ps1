param(
    [string]$Destination = (Join-Path $PSScriptRoot '..\tools'),
    [string]$Tag = 'suite-1.12',
    [switch]$SkipLangserver
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 is required.' }
if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or (-not $IsWindows -and -not $IsLinux)) { throw 'Only Windows/Linux x64 are supported by this installer.' }
$Destination = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
if ($Tag -ne 'suite-1.12') { throw 'Unsupported release; update the pinned digests together with the version.' }
# SHA-256 digests from GitHub release asset metadata for suite-1.12.
$hashes = @{
    'dm-langserver' = '69dc792fd325cf00bb4b74c10bcbfe60b71fc2017eacaf27432e380656e0aeda'
    'dm-langserver.exe' = '0eb9545dc7b88449bb36ab9c1685a60c3c60cd10236ead5890b2810424e357db'
    'dmdoc' = '7bef61d11df8d06f2308ffe6eaf99ab43a347866a6c955f5a8c9b54927dcdac1'
    'dmdoc.exe' = '7340d80038a539df4b8fd540116350130df03984a092efd6557c3a8a05713718'
    'dmm-tools' = '9476d0b2a823d1adea852cdaf90c313ff0193eac50e5ddda824f823e123e10c7'
    'dmm-tools.exe' = 'e3967f7d954567497b297e4671d36baef50755126fea5db8608ba6d94042fb82'
    'dreamchecker' = '793f603c463bf2d10e618d1ab8934f1a9726e178b5636bee76cf64620e52282e'
    'dreamchecker.exe' = 'bc17039e9e999bdedeb0aca55880bb3ee73fa75a9b3a18346beb2a6dadc123bf'
}
$base = "https://github.com/SpaceManiac/SpacemanDMM/releases/download/$Tag"
$tmp = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    $selectedTools = @('dreamchecker','dmm-tools','dmdoc')
    if (-not $SkipLangserver) { $selectedTools = @('dm-langserver') + $selectedTools }
    foreach ($tool in $selectedTools) {
        $name = if ($IsWindows) { "$tool.exe" } else { $tool }
        $expected = $hashes[$name]
        if (-not $expected) { throw "Missing pinned checksum: $name" }
        $dest = Join-Path $Destination $name
        if ((Test-Path -LiteralPath $dest) -and (Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash -eq $expected) { if ($IsLinux) { & chmod +x $dest; if ($LASTEXITCODE) { throw "chmod failed for $name" } }; continue }
        $download = Join-Path $tmp $name
        Invoke-WebRequest -Uri "$base/$name" -OutFile $download -TimeoutSec 120
        if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $expected) { throw "Checksum mismatch: $name" }
        Move-Item -LiteralPath $download -Destination $dest -Force
        if ($IsLinux) { & chmod +x $dest; if ($LASTEXITCODE) { throw "chmod failed for $name" } }
    }
    Write-Host "SpacemanDMM $Tag installed in $Destination"
} finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
