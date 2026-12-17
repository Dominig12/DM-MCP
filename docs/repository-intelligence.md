# Repository intelligence — agent feedback and implementation priorities

The bottleneck reported by the agent is repository-wide reconnaissance, not reading DM syntax. DM-MCP remains a universal toolkit. Chemistry and modular directories are examples, not special-case features.

| Priority | Workflow | Implementation |
|---|---|---|
| P0 | Many patterns, counts by file or layer, matches with surrounding lines | dm_search_text: standard .NET Regex + FileSystemGlobbing, bounded live scan; first slice implemented, CI pending |
| P0 | Read several ranges in one request, Unicode comments | dm_read_source: raw line-numbered text default, optional JSON sections, multi-range, all UTF-8 extensions; first slice implemented |
| P0 | Discover folders and non-DM files | dm_list_repository: include/exclude globs and grouping; first slice implemented |
| P1 | Query descendants and project selected effective/declared fields | Native SpacemanDMM Object Tree projection; design next. Include canonical type path, declaring owner, constant value/evaluation status and unknowns. Support predicates, sort, group/count and bounded paging without per-type RPC. No chemistry-specific parser. |
| P1 | Check working tree | dm_git_inspect: fixed status/diff operations, bounded output, no arbitrary command; first slice implemented |
| P1 | Find -> open -> count | Search context and batch read cover common fixed workflows now. Next evaluate typed pipeline of read-only operations with bounded input/output and explicit result references, not shell eval or arbitrary tool execution. |
| P2 | Further static analysis | Only for a demonstrated agent need. Do not rebuild retired solvers. |

Read-only survey never authorizes edits. File reads and Git are separate from semantic revisions and refactoring receipts. Use project-relative paths; do not follow links or read metadata directories. Live reads cannot guarantee atomic consistency; no claim that .gitignore is evaluated. Limit large scans and disclose partial counts. Prefer reuse of standard libraries over new parsing infrastructure.

Acceptance: compare against rg -c and plain text reads on a pinned large checkout; measure actual wall time, MCP calls, result bytes, coverage, truncation and agent task success. Test Russian comments, glob patterns, nested modular directories, non-DM files, binary/oversize/regex timeout cases, paths outside workspace, symlinks, Git worktree and cancellation. Measure subtype projection vs repeated get_type_context on the same revision. Do not claim performance gains before measurements.

Git inspection assumes a trusted local worktree and Git configuration; external diff/textconv and fsmonitor are disabled, but Git itself may invoke configured clean filters. Link rejection is best effort, not a race-free filesystem sandbox.
