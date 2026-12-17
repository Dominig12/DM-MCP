# dm-mcp-tree source

SPDX-License-Identifier: GPL-3.0-or-later

This standalone executable uses SpacemanDMM (Tad Hardesty and contributors) at commit a3889854c71b9a259a64092d8937fef60666e668, release suite-1.12. Full upstream corresponding source, Cargo.lock and GPL license: https://github.com/SpaceManiac/SpacemanDMM/tree/a3889854c71b9a259a64092d8937fef60666e668

DM-MCP’s Rust worker sources are in this directory. The build script copies them into examples in the pinned workspace. [Corresponding DM-MCP release sources](https://github.com/Dominig12/DM-MCP/releases)

Run pwsh ./scripts/build-tree.ps1 from a checkout with Git and rustup installed. The script checks out the pinned upstream source, adds the worker as a dreamchecker crate example and builds with Cargo --locked on Rust 1.95.0. The compiled worker is a separate process with a JSON-lines protocol; the C# MCP host does not link the Rust library. The upstream GPL license is included with the binary.

The semantic worker also copies `dreamchecker_export.rs` into the pinned DreamChecker crate and patches its normal entry point to return the existing analyzer internally. Only observed call, annotation and direct violation maps are retained for query/diagnostic reuse. See [reuse-first architecture](../docs/reuse-first-architecture.md). The GPL corresponding source includes this adapter and the exact build-script patch.

The semantic worker also uses [Petgraph 0.6.5](https://crates.io/crates/petgraph) and its [fixedbitset 0.4.2](https://crates.io/crates/fixedbitset) dependency for graph traversal and immediate dominators. Both are MIT OR Apache-2.0; the build script adds exact locked registry entries (reusing upstream indexmap) and copies the new crate license notices into the binary distribution. The worker's DM-specific CFG and frontier projection remain in DM-MCP, exposed together through dm_get_control_flow(includeDominance: true). The single-binding reaching-definitions/SSA solver and its effect/visibility overlay are retired.

The separate resource helper is native/dm_mcp_resources.rs, built as a dmm-tools-cli example in the same pinned upstream checkout. scripts/build-tree.ps1 contains the corresponding DMM parser allocation/coordinate guard patch. Both workers are distributed under GPL-3.0-or-later with the upstream license and source links.

Resource reference index source: native/resource_index.rs.

Native navigation source: native/navigation.rs (GPL-3.0-or-later).

Position annotation source: native/position_index.rs (GPL-3.0-or-later).

Dependency evidence uses the finished Object Tree, the call resolver and resolved reference shard rows. The worker limits project evidence to 32,768 edges and 4 MiB of serialized edge data. Selected reference shards each have a separate 512 KiB dependency budget. Truncated evidence stays visible to the host invalidation planner. [Semantic dependency source](semantic_dependencies.rs)

The pinned parser builds a complete Object Tree from the active token stream. `DefineHistory::branch_at_file` can seed a fresh file annotation pass with its historical macro context. Branching creates a new preprocessor and supplies no mechanism to update the project Object Tree or rebind cached AST and FileId values after an edit. DM-MCP keeps the upstream parser unchanged and restores bounded derived reference rows after a fresh parse with equivalent reference inputs.

The edit fingerprints stream analyzer-versioned Object Tree projections into SHA-256. The declaration projection covers the ordered file registry, types and parent edges, fields and effective values, procedure declarations and parameter lists. The implementation projection covers parsed procedure bodies and their ranges. A separate digest covers the preprocessor definition intervals in per-name history order. Capture records project-wide per-file body digests and bounded per-procedure details for selected shards. On an edit, the worker compares declarations and preprocessor history first. It computes body digests for the selected and changed DM files when those fingerprints match. The build reuses the SHA-256 dependency already pinned by SpacemanDMM’s lockfile. [Native fingerprint implementation](edit_fingerprints.rs)
