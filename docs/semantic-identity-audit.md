# Semantic identity and revision audit (P0-1)

Date: 2026-12-16. Scope: native navigation, call/flow graph, resources, diagnostics and refactoring contracts exposed by the current host.

## Identity contract

Symbol IDs remain versioned, revision-local structural JSON arrays. They do not depend on resident worker state and are invalidated when the source/analyzer revision changes.

| Entity | Shape | Basis |
| --- | --- | --- |
| Type | `[1,"type",path]` | Canonical Object Tree path; `/` for root. |
| Procedure definition | `[1,"proc",owner,name,definitionIndex]` | Owner path, procedure name and same-type definition index. |
| Field declaration | `[1,"var",name,file,line,column]` | Physical declaration location. |
| Macro, local, parameter declaration | `[1,kind,name,file,line,column]` | Physical declaration location. |
| Effective inherited value without a source declaration | `[1,"var_effective",owner,name,file,line,column]` | Distinct non-declaration identity for effective value evidence. It is never merged with a declaration ID. |

Graph, CFG, dominator, reaching-definition and SSA node IDs are procedure-local numeric IDs, not SymbolIds. Procedure objects carry `symbolId`; CFG/RD/SSA node IDs remain scoped to the procedure and response revision.

### Where the identity is emitted

- **Navigation:** `dm_search_symbols`, `dm_get_type` (types, children, vars, procedures), `dm_document_symbols`, `dm_get_definition`, `dm_hover`, `dm_find_implementations`, `dm_find_symbol_references`, and resolved use rows use the same shapes. `dm_get_type_context`, subtype results and override results now include `symbolId` on the owning type and modeled members.
- **Variable/resource evidence:** `dm_get_var_context`, `dm_list_variables`, and `dm_find_resource_references` expose declaration identities for source-backed fields and procedure identities for procedure resource literals. Inherited builtin/baseline members without a source-backed declaration remain `symbolId: null` instead of receiving a guessed identity.
- **Call/flow graph:** call sites, call graphs, impact rows, dispatch targets, procedure contexts and runtime procedure resolution carry canonical procedure/type identities; every CFG, dominator, reaching-definition, SSA and summary procedure object carries its procedure `symbolId`.
- **Macros/resources:** historical macro definitions expose per-definition IDs; macro uses expose `definitionSymbolId` when the recorded historical definition is available. Type-move and type-constant resource evidence keeps `declarationSymbolId`/`type` IDs where a physical declaration is verified.
- **Refactoring:** rename/signature/type-move plans and semantic receipts bind their identity to the revision and existing SymbolId/precondition checks.

## Revision contract

- The host maintains one monotonic workspace revision. Native graph workers are discarded and rebuilt when the revision or configuration changes; reference shards and query caches are revision-scoped.
- Every successful object result from `Workspace.Graph` is stamped with the host `revision`. Errors already include the current revision. This now applies uniformly to call graph, type/proc context, subtypes/overrides, preprocessor and constant-evaluation responses as well as the previously stamped navigation/CFG/resource responses.
- All state-dependent Graph tool wrappers accept optional `expectedRevision`; a mismatch returns an error with the current revision before publishing a worker result. `dm_evaluate_constant` remains context-free and takes no expected revision, while its response is still stamped with the workspace revision.
- Pagination callers pass the original `expectedRevision` with each subsequent page. A revision change invalidates the old cursor/receipt rather than combining pages from different indexes.
- Revision is an observed host counter, not a transactional filesystem snapshot. File-watcher events are bounded/coalescible; compilation, process launch, reference-cache restoration and refactoring receipts retain their own stronger hash/permission evidence where documented.

## Explicit gaps and unknown coverage

- Diagnostics remain source location/message evidence; a parser or DreamChecker message is not assumed to identify a SymbolId.
- `dm_get_data_flow` input labels are syntactic dependency names, not resolved variable identities. Call sites are bounded AST evidence and dynamic/unresolved calls keep `target: null` rather than inventing a SymbolId.
- CFG/RD/SSA node IDs are local to one procedure revision. Unsupported control flow, dynamic dispatch, implicit exceptions and truncation remain explicit unknown/partial states.
- Reference searches are bounded and partial; absence of a witness is not proof that no references exist. Local/parameter identities use parser scope locations, and dynamic aliases, macro-generated tokens and runtime dispatch can be unknown.
- Historical macro definitions can share a name but have distinct location-based IDs. Inactive branches, nested expansions and generated tokens are not covered.
- DMM/DMI/DMF evidence uses type/declaration identities only where the resource scanner links a verified declaration; arbitrary string paths, runtime loading, override migration and resource truth remain outside complete semantic coverage.
- `dm_list_procedures`/profile-coverage groups with multiple same-type definitions expose `symbolIds` candidates and set the single `symbolId` to `null`; runtime profile names do not encode an override index, so no candidate is promoted to a unique identity.
- Identity and revision checks support review and invalidation; they do not by themselves authorize source writes or prove semantic equivalence after an edit.

## Regression evidence

`tests/navigation.py` and `tests/smoke.py` assert:

1. revision is present on previously unstamped graph/preprocessor/call/type-context responses and `expectedRevision` rejects stale requests;
2. document symbols, type context/members, procedure context/parameters, var context/list, macro histories/uses, resource references, call sites/graphs/impact and CFG/dominance/RD/SSA procedures agree on their supported SymbolIds;
3. stale pagination returns an error, stale/wrong `expectedSymbolId` and stale handle checks fail, and ambiguous shadow/macro/duplicate identities stay distinct;
4. builtin/inherited resource members without source declarations remain explicitly unknown (`null`) rather than receiving a guessed identity.
