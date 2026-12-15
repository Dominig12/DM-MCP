param([string]$Destination = (Join-Path $PSScriptRoot '../dist/app/tools'))
$ErrorActionPreference = 'Stop'
$revision = 'a3889854c71b9a259a64092d8937fef60666e668'
$Destination = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force $Destination | Out-Null
$checkout = Join-Path ([IO.Path]::GetTempPath()) ('dm-tree-' + [guid]::NewGuid())
function Assert-Native { if ($LASTEXITCODE -ne 0) { throw "Native build command failed ($LASTEXITCODE)" } }
try {
    git init --quiet $checkout
    Assert-Native
    git -C $checkout fetch --quiet --depth 1 https://github.com/SpaceManiac/SpacemanDMM.git $revision
    Assert-Native
    git -C $checkout checkout --quiet --detach FETCH_HEAD
    Assert-Native
    $actual = git -C $checkout rev-parse HEAD
    Assert-Native
    if ($actual -ne $revision) { throw 'Unexpected SpacemanDMM source revision' }
    $examples = Join-Path $checkout 'crates/dreamchecker/examples'
    New-Item -ItemType Directory -Force $examples | Out-Null
    Copy-Item (Join-Path $PSScriptRoot '../native/dm_mcp_tree.rs') (Join-Path $examples 'dm_mcp_tree.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/call_analysis.rs') (Join-Path $examples 'call_analysis.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/preprocessor_index.rs') (Join-Path $examples 'preprocessor_index.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/diagnostics.rs') (Join-Path $examples 'diagnostics.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/constant_values.rs') (Join-Path $examples 'constant_values.rs')
    Push-Location $checkout
    try {
        rustup toolchain install 1.95.0 --profile minimal
        Assert-Native
        cargo +1.95.0 build --locked --release -p dreamchecker --example dm_mcp_tree
        Assert-Native
    } finally { Pop-Location }
    $suffix = if ($IsWindows) { '.exe' } else { '' }
    Copy-Item (Join-Path $checkout "target/release/examples/dm_mcp_tree$suffix") (Join-Path $Destination "dm-mcp-tree$suffix") -Force
    Copy-Item (Join-Path $checkout 'LICENSE') (Join-Path $Destination 'SpacemanDMM-LICENSE.txt') -Force
    Copy-Item (Join-Path $PSScriptRoot '../native/README.md') (Join-Path $Destination 'dm-mcp-tree-SOURCE.md') -Force
    if ($IsLinux) { chmod +x (Join-Path $Destination "dm-mcp-tree$suffix"); Assert-Native }
} finally {
    Remove-Item -LiteralPath $checkout -Recurse -Force -ErrorAction SilentlyContinue
}
