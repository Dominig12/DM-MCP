# dm-mcp-tree source

SPDX-License-Identifier: GPL-3.0-or-later

This standalone executable uses SpacemanDMM (Tad Hardesty and contributors) at commit a3889854c71b9a259a64092d8937fef60666e668, release suite-1.12. Full upstream corresponding source, Cargo.lock and GPL license: https://github.com/SpaceManiac/SpacemanDMM/tree/a3889854c71b9a259a64092d8937fef60666e668

DM-MCP's worker source is native/dm_mcp_tree.rs, native/call_analysis.rs and native/preprocessor_index.rs and native/diagnostics.rs and native/constant_values.rs and its build script is scripts/build-tree.ps1 at the DM-MCP release tag: https://github.com/Dominig12/DM-MCP/releases

Run pwsh ./scripts/build-tree.ps1 from a checkout with Git and rustup installed. The script checks out the pinned upstream source, adds the worker as a dreamchecker crate example and builds with Cargo --locked on Rust 1.95.0. The compiled worker is a separate process with a JSON-lines protocol; the C# MCP host does not link the Rust library. The upstream GPL license is included with the binary.

The separate resource helper is native/dm_mcp_resources.rs, built as a dmm-tools-cli example in the same pinned upstream checkout. scripts/build-tree.ps1 contains the corresponding DMM parser allocation/coordinate guard patch. Both workers are distributed under GPL-3.0-or-later with the upstream license and source links.

Resource reference index source: native/resource_index.rs.

Native navigation source: native/navigation.rs (GPL-3.0-or-later).

Position annotation source: native/position_index.rs (GPL-3.0-or-later).
