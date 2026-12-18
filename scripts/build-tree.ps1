param([string]$Destination = (Join-Path $PSScriptRoot '../dist/app/tools'))
$ErrorActionPreference = 'Stop'
$revision = 'a3889854c71b9a259a64092d8937fef60666e668'
$Destination = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force $Destination | Out-Null
$checkout = Join-Path ([IO.Path]::GetTempPath()) ('dm-tree-' + [guid]::NewGuid())
$targetDirectory = if ($env:CARGO_TARGET_DIR) { [IO.Path]::GetFullPath($env:CARGO_TARGET_DIR) } else { Join-Path $checkout 'target' }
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
    # Reuse DreamChecker's normal analysis pass and export its existing facts.
    # No extra dependency or fork checkout; exact anchors fail on upstream drift.
    $checkerLib = Join-Path $checkout 'crates/dreamchecker/src/lib.rs'
    $checker = [IO.File]::ReadAllText($checkerLib).Replace("`r`n", "`n")
    $checkerReplacements = @(
        @{ Old = 'mod type_expr;'; New = "mod type_expr;`npub mod dm_mcp_export;" }
        @{ Old = 'run_inner(context, objtree, false)'; New = 'run_inner(context, objtree, false);' }
        @{ Old = 'run_inner(context, objtree, true)'; New = 'run_inner(context, objtree, true);' }
        @{ Old = 'fn run_inner(context: &Context, objtree: &ObjectTree, cli: bool) {'; New = "fn run_inner<'o>(context: &'o Context, objtree: &'o ObjectTree, cli: bool) -> AnalyzeObjectTree<'o> {" }
        @{ Old = "    analyzer.check_proc_call_tree();`n}"; New = "    analyzer.check_proc_call_tree();`n    analyzer`n}" }
    )
    foreach ($pair in $checkerReplacements) {
        if ([regex]::Matches($checker, [regex]::Escape($pair.Old)).Count -ne 1) {
            throw ('DreamChecker export anchor changed: ' + $pair.Old)
        }
        $checker = $checker.Replace($pair.Old, $pair.New)
    }
    [IO.File]::WriteAllText($checkerLib, $checker)
    Copy-Item (Join-Path $PSScriptRoot '../native/dreamchecker_export.rs') (Join-Path $checkout 'crates/dreamchecker/src/dm_mcp_export.rs')
    # Reuse the SHA-256 crate already pinned by the upstream lockfile.
    $crateManifest = Join-Path $checkout 'crates/dreamchecker/Cargo.toml'
    $manifestText = [IO.File]::ReadAllText($crateManifest).Replace("`r`n", "`n")
    $lockfile = Join-Path $checkout 'Cargo.lock'
    $lockText = [IO.File]::ReadAllText($lockfile).Replace("`r`n", "`n")
    $manifestAnchor = 'serde_json = "1.0"'
    $lockAnchor = @'
name = "dreamchecker"
version = "1.12.0"
dependencies = [
 "bitflags 2.13.1",
 "chrono",
 "dreammaker",
 "foldhash",
 "git2",
 "serde_json",
]
'@
    $lockAnchor = $lockAnchor.Replace("`r`n", "`n").TrimEnd()
    if (-not $manifestText.Contains($manifestAnchor) -or -not $lockText.Contains($lockAnchor)) {
        throw 'SHA-256 dependency anchors changed'
    }
    [IO.File]::WriteAllText($crateManifest, $manifestText.Replace($manifestAnchor, $manifestAnchor + "`n" + 'sha2 = "=0.10.9"'))
    [IO.File]::WriteAllText($lockfile, $lockText.Replace($lockAnchor, $lockAnchor.Substring(0,$lockAnchor.Length-1) + ' "sha2",' + "`n]"))
    # Add only the two new locked registry packages. Reuse upstream indexmap.
    # Checksums match the published crates.io lock entries.
    $manifestText = [IO.File]::ReadAllText($crateManifest).Replace("`r`n", "`n")
    $lockText = [IO.File]::ReadAllText($lockfile).Replace("`r`n", "`n")
    $petgraphAnchor = "[[package]]`nname = `"phf`""
    $fixedbitsetAnchor = "[[package]]`nname = `"flate2`""
    $checkerLockAnchor = $lockAnchor.Substring(0,$lockAnchor.Length-1) + ' "sha2",' + "`n]"
    if (-not $manifestText.Contains('sha2 = "=0.10.9"') -or
        -not $lockText.Contains($checkerLockAnchor) -or
        -not $lockText.Contains($petgraphAnchor) -or -not $lockText.Contains($fixedbitsetAnchor) -or
        $lockText.Contains('name = "petgraph"') -or $lockText.Contains('name = "fixedbitset"')) {
        throw 'Petgraph dependency anchors changed'
    }
    $petgraphLock = @'
[[package]]
name = "petgraph"
version = "0.6.5"
source = "registry+https://github.com/rust-lang/crates.io-index"
checksum = "b4c5cc86750666a3ed20bdaf5ca2a0344f9c67674cae0515bec2da16fbaa47db"
dependencies = [
 "fixedbitset",
 "indexmap",
]
'@
    $fixedbitsetLock = @'
[[package]]
name = "fixedbitset"
version = "0.4.2"
source = "registry+https://github.com/rust-lang/crates.io-index"
checksum = "0ce7134b9999ecaf8bcd65542e436736ef32ddca1b3e06094cb6ec5755203b80"
'@
    $checkerGraphLock = $checkerLockAnchor.Replace(' "serde_json",', ' "petgraph",' + "`n" + ' "serde_json",')
    $lockText = $lockText.Replace($checkerLockAnchor, $checkerGraphLock)
    $lockText = $lockText.Replace($fixedbitsetAnchor, $fixedbitsetLock.Replace("`r`n", "`n").TrimEnd() + "`n`n" + $fixedbitsetAnchor)
    $lockText = $lockText.Replace($petgraphAnchor, $petgraphLock.Replace("`r`n", "`n").TrimEnd() + "`n`n" + $petgraphAnchor)
    [IO.File]::WriteAllText($crateManifest, $manifestText.Replace('sha2 = "=0.10.9"', 'sha2 = "=0.10.9"' + "`n" + 'petgraph = { version = "=0.6.5", default-features = false }'))
    [IO.File]::WriteAllText($lockfile, $lockText)
    # Both native examples use SHA-256; each package needs its own
    # direct dependency and matching locked package dependency list.
    $resourceManifest = Join-Path $checkout 'crates/dmm-tools-cli/Cargo.toml'
    $resourceText = [IO.File]::ReadAllText($resourceManifest).Replace("`r`n", "`n")
    $lockText = [IO.File]::ReadAllText($lockfile).Replace("`r`n", "`n")
    $resourceAnchor = 'serde_json = "1.0.132"'
    $resourceLockAnchor = @'
name = "dmm-tools-cli"
version = "1.12.0"
dependencies = [
 "chrono",
 "clap",
 "dmm-tools",
 "dreammaker",
 "foldhash",
 "git2",
 "rayon",
 "serde",
 "serde_derive",
 "serde_json",
]
'@
    $resourceLockAnchor = $resourceLockAnchor.Replace("`r`n", "`n").TrimEnd()
    if (-not $resourceText.Contains($resourceAnchor) -or -not $lockText.Contains($resourceLockAnchor)) {
        throw 'Resource SHA-256 dependency anchors changed'
    }
    [IO.File]::WriteAllText($resourceManifest, $resourceText.Replace($resourceAnchor, $resourceAnchor + "`n" + 'sha2 = "=0.10.9"'))
    [IO.File]::WriteAllText($lockfile, $lockText.Replace($resourceLockAnchor, $resourceLockAnchor.Substring(0,$resourceLockAnchor.Length-1) + ' "sha2",' + "`n]"))
    $examples = Join-Path $checkout 'crates/dreamchecker/examples'
    New-Item -ItemType Directory -Force $examples | Out-Null
    Copy-Item (Join-Path $PSScriptRoot '../native/dm_mcp_tree.rs') (Join-Path $examples 'dm_mcp_tree.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/call_analysis.rs') (Join-Path $examples 'call_analysis.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/control_flow.rs') (Join-Path $examples 'control_flow.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/semantic_ir.rs') (Join-Path $examples 'semantic_ir.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/preprocessor_index.rs') (Join-Path $examples 'preprocessor_index.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/diagnostics.rs') (Join-Path $examples 'diagnostics.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/checker_reverse.rs') (Join-Path $examples 'checker_reverse.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/constant_values.rs') (Join-Path $examples 'constant_values.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/constant_format.rs') (Join-Path $examples 'constant_format.rs')
    $resourceExamples = Join-Path $checkout 'crates/dmm-tools-cli/examples'
    New-Item -ItemType Directory -Force $resourceExamples | Out-Null
    Copy-Item (Join-Path $PSScriptRoot '../native/dm_mcp_resources.rs') (Join-Path $resourceExamples 'dm_mcp_resources.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/constant_format.rs') (Join-Path $resourceExamples 'constant_format.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/type_constant_paths.rs') (Join-Path $resourceExamples 'type_constant_paths.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/type_constant_paths.rs') (Join-Path $examples 'type_constant_paths.rs')
    # Guard the pinned upstream DMM parser before dense-grid allocation.
    $readerPath = Join-Path $checkout 'crates/dmm-tools/src/dmm/read.rs'
    $reader = [IO.File]::ReadAllText($readerPath)
    $anchor = '    map.grid = Array3::from_shape_fn((max_z, max_y, max_x), |(z, y, x)| {'
    if (-not $reader.Contains($anchor)) { throw 'DMM allocation guard anchor changed' }
    $guard = @'
    if max_x == 0 || max_y == 0 || max_z == 0 ||
        max_x.checked_mul(max_y).and_then(|n| n.checked_mul(max_z)).is_none_or(|n| n > 4_000_000) {
        return Err(DMError::new(chars.location(), "Map dimensions exceed DM-MCP resource limit"));
    }
'@
    $reader = $reader.Replace($anchor, $guard + "`n" + $anchor)
    $anchor = 'Some(x) => curr_num = 10 * curr_num + x as usize,'
    if (-not $reader.Contains($anchor)) { throw 'DMM coordinate guard anchor changed' }
    $reader = $reader.Replace($anchor, 'Some(x) => curr_num = curr_num.checked_mul(10).and_then(|n| n.checked_add(x as usize)).filter(|n| *n <= 4_000_000).ok_or_else(|| DMError::new(chars.location(), "Map coordinate exceeds DM-MCP resource limit"))?,')
    $anchor = '                    max_x = max(max_x, curr_x);'
    if (-not $reader.Contains($anchor)) { throw 'DMM sparse grid guard anchor changed' }
    $reader = $reader.Replace($anchor, '                    if grid.len() > 4_000_000 { return Err(DMError::new(chars.location(), "Map tile count exceeds DM-MCP resource limit")); }' + "`n" + $anchor)
    $reader = $reader.Replace('let mut curr_num = 0;', 'let mut curr_num: usize = 0;')
    $reader = $reader.Replace('let (mut max_x, mut max_y, mut max_z) = (0, 0, 0);', 'let (mut max_x, mut max_y, mut max_z) = (0usize, 0usize, 0usize);')
    [IO.File]::WriteAllText($readerPath, $reader)
    Copy-Item (Join-Path $PSScriptRoot '../native/resource_index.rs') (Join-Path $examples 'resource_index.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/navigation.rs') (Join-Path $examples 'navigation.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/position_index.rs') (Join-Path $examples 'position_index.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/semantic_dependencies.rs') (Join-Path $examples 'semantic_dependencies.rs')
    Copy-Item (Join-Path $PSScriptRoot '../native/edit_fingerprints.rs') (Join-Path $examples 'edit_fingerprints.rs')
    Push-Location $checkout
    try {
        rustup toolchain install 1.95.0 --profile minimal
        Assert-Native
        cargo +1.95.0 build --locked --release --target-dir $targetDirectory -p dreamchecker --example dm_mcp_tree
        Assert-Native
        cargo +1.95.0 build --locked --release --target-dir $targetDirectory -p dmm-tools-cli --example dm_mcp_resources
        Assert-Native
    } finally { Pop-Location }
    $suffix = if ($IsWindows) { '.exe' } else { '' }
    Copy-Item (Join-Path $targetDirectory "release/examples/dm_mcp_tree$suffix") (Join-Path $Destination "dm-mcp-tree$suffix") -Force
    Copy-Item (Join-Path $targetDirectory "release/examples/dm_mcp_resources$suffix") (Join-Path $Destination "dm-mcp-resources$suffix") -Force
    Copy-Item (Join-Path $checkout 'LICENSE') (Join-Path $Destination 'SpacemanDMM-LICENSE.txt') -Force
    # Ship the license notices of the newly introduced crates from the sources
    # Cargo actually unpacked while resolving the pinned registry packages.
    $cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $HOME '.cargo' }
    $registrySources = Join-Path $cargoHome 'registry/src'
    foreach ($crate in @('petgraph-0.6.5', 'fixedbitset-0.4.2')) {
        $crateDir = Get-ChildItem -LiteralPath $registrySources -Directory |
            ForEach-Object { Get-Item -LiteralPath (Join-Path $_.FullName $crate) -ErrorAction SilentlyContinue } |
            Select-Object -First 1
        if (-not $crateDir) { throw "Missing locked source for $crate" }
        $licenses = @(Get-ChildItem -LiteralPath $crateDir.FullName -File | Where-Object { $_.Name -match '^(LICENSE|COPYING|NOTICE)' })
        if ($licenses.Count -eq 0) { throw "Missing license notices for $crate" }
        foreach ($license in $licenses) {
            Copy-Item -LiteralPath $license.FullName -Destination (Join-Path $Destination "$crate-$($license.Name)") -Force
        }
    }
    Copy-Item (Join-Path $PSScriptRoot '../native/README.md') (Join-Path $Destination 'dm-mcp-tree-SOURCE.md') -Force
    if ($IsLinux) { chmod +x (Join-Path $Destination "dm-mcp-tree$suffix") (Join-Path $Destination "dm-mcp-resources$suffix"); Assert-Native }
} finally {
    Remove-Item -LiteralPath $checkout -Recurse -Force -ErrorAction SilentlyContinue
}
