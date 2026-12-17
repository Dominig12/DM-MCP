# Repository intelligence — agent feedback and implementation priorities

The bottleneck reported by the agent is repository-wide reconnaissance, not reading DM syntax. DM-MCP remains a universal toolkit. Chemistry and modular directories are examples, not special-case features.

| Priority | Workflow | Implementation |
|---|---|---|
| P0 | Many patterns, counts by file or layer, matches with surrounding lines | dm_search_text: standard .NET Regex + FileSystemGlobbing, bounded live scan; first slice implemented, CI pending |
| P0 | Read several ranges in one request, Unicode comments | dm_read_source: raw line-numbered text default, optional JSON sections, multi-range, all UTF-8 extensions; first slice implemented |
| P0 | Discover folders and non-DM files | dm_list_repository: include/exclude globs and grouping; first slice implemented |
| P1 | Query descendants and project selected effective/declared fields | First slice implemented in dm_find_subtypes: optional fields (up to eight), effective/local/declared scope, static initial values, declaration owner, explicit missing/outside-scope/not-evaluated states, revision-aware bounded paging. CI pending. Scalar AND predicates and deterministic sorting implemented in the second slice; group/count and benchmarks remain open. Both slices require CI verification. No chemistry-specific parser. |
| P1 | Check working tree | dm_git_inspect: fixed status/diff operations, bounded output, no arbitrary command; first slice implemented |
| P1 | Find -> open -> count | Search context and batch read cover common fixed workflows now. Next evaluate typed pipeline of read-only operations with bounded input/output and explicit result references, not shell eval or arbitrary tool execution. |
| P2 | Further static analysis | Only for a demonstrated agent need. Do not rebuild retired solvers. |

Read-only survey never authorizes edits. File reads and Git are separate from semantic revisions and refactoring receipts. Use project-relative paths; do not follow links or read metadata directories. Live reads cannot guarantee atomic consistency; no claim that .gitignore is evaluated. Limit large scans and disclose partial counts. Prefer reuse of standard libraries over new parsing infrastructure.

Acceptance: compare against rg -c and plain text reads on a pinned large checkout; measure actual wall time, MCP calls, result bytes, coverage, truncation and agent task success. Test Russian comments, glob patterns, nested modular directories, non-DM files, binary/oversize/regex timeout cases, paths outside workspace, symlinks, Git worktree and cancellation. Measure subtype projection vs repeated get_type_context on the same revision. Do not claim performance gains before measurements.

Git inspection assumes a trusted local worktree and Git configuration; external diff/textconv and fsmonitor are disabled, but Git itself may invoke configured clean filters. Link rejection is best effort, not a race-free filesystem sandbox.

Example: `dm_find_subtypes(path="/datum/example", fields=["name","amount"], fieldScope="effective", limit=20)`. Only descendants on the requested page have their constants serialized. The existing constant serializer is reused; values larger than the projection field budget are explicitly truncated. Pass the returned revision on subsequent pages. No runtime execution, arbitrary expressions or claims about dynamically generated values.

Filters: `filters=[{"field":"amount","op":"ge","value":4}]`, optional `sortField="amount"` and `descending=true`. Numeric/string/null equality is strict by kind (no DM runtime coercion); numeric and string ordering use finite numeric and ordinal string comparisons, respectively. Unknown/compound/incompatible comparisons do not match even for ne. Use op=state for available/missing/outside_scope/not_evaluated. Every filter has an indeterminate count over all scanned descendants. Known sort keys rank number, string, null ascending (reversed descending); unknowns always last, path always ascending for ties. Filtering/sorting can use non-projected fields. No compound predicates or evaluation of user expressions.
