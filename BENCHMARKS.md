# DM-MCP benchmarks

## Exploration context

Local Windows 11 run on 2026-12-31, Python 3.12.9, .NET 10 target, native navigation, pinned BlueMoon `5114c946b581d1d3e13f455f44e52dd680d65fc8` (8,480 DM files). One fresh stdio server per profile. `full` ran first. All tool groups were enabled. [The test](tests/benchmark_explore.py) checks expanded search data against the direct response and source lines, checks the excerpt against the exact definition and compares type paths, revision and page evidence. It also verifies that server-side client-call counts and response bytes match the client observations.

| Measurement | Full | Explore |
| --- | ---: | ---: |
| Tools in `tools/list` | 116 | 2 |
| Compact tools array, UTF-8 bytes | 69,955 | 1,693 |
| Compact tools array, tokens | 14,734 | 414 |
| Calls for the three tasks, excluding discovery | 4 | 3 |
| Text result bytes including one schema lookup in explore | 14,551 | 6,277 |
| Request and result tokens including that lookup | 3,750 | 1,728 |

| Task | Full request + result tokens | Explore request + result tokens | Full / explore RPC ms |
| --- | ---: | ---: | ---: |
| Match 28 lines in `code/controllers/subsystem.dm` | 31 + 1,429 | 43 + 722 | 1,124.4 / 1,003.4 |
| Find `fire` at line 133 and read eight lines | 61 + 315 | 85 + 227 | 12,788.7 / 10,740.8 |
| Return 30 path strings under `/datum/controller/subsystem` | 30 + 1,884 | 49 + 340 | 359.5 / 500.5 |
| Fetch the complete `dm_search_symbols` schema once | included in full catalog | 19 + 243 | — / 30.8 |

Token counts use `tiktoken` 0.14.0 `o200k_base` on compact JSON for the tools array and each `{name,arguments}` plus the actual response `content[0].text`. The tool list shrank by 97.2%. The three tasks including one schema lookup used 53.9% fewer tokens in these representations. A client may defer schemas, cache a prefix, encode messages differently or need more lookups. This measures payloads only. It excludes framing, initialization, model reasoning and client-specific billing. Both runs needed four calls when counting the schema lookup. The path-only view intentionally drops unrequested fields. The fixed order, cold parser startup and filesystem cache preclude a general latency claim.

After the normal build and worker installation, run the following from the repository root. Set `$station` to the pinned checkout. Omit `--tokens` for offline runs without a tokenizer, as in CI. Token counting uses a separate Python environment with `tiktoken==0.14.0` and may fetch the encoding dictionary. `--usage-dir` is optional and requires an existing, unlinked directory outside the analyzed project.

```powershell
$exe = Join-Path $PWD 'dist/app/dm-mcp.exe'
python tests/benchmark_explore.py $exe --output dist/explore-fixture.json --tokens
$usage = New-Item -ItemType Directory -Path (Join-Path $PWD 'dist/usage-sample') -Force
python tests/benchmark_explore.py $exe --root $station --dme tgstation.dme --output dist/explore-station.json --tokens --usage-dir $usage.FullName
python scripts/usage.py $usage.FullName --sort bytes
python scripts/usage.py $usage.FullName --view steps --sort bytes --json
```

The two session reports above show a 7,457-byte raw prefix search in the steps view and a 1,511-byte client result after path projection. In the client view the combined definition and source read costs 819 bytes. The raw steps cost 845 and 474 bytes. These are synthetic examples, separate from usage of an installed server. The small fixture passed with 40 matching lines and 19 type paths. CI uploads JSON byte and equivalence reports for both platforms and the pinned station.

## Fixture procedure

Build both revisions with the same .NET and Rust versions, using the worker and dependencies from each corresponding build. The baseline for this iteration is `f3c6c21be388654ea255d9c6ab924ab8cc80e8b9`.

```powershell
python tests/benchmark_incremental.py dist/app/dm-mcp.exe --baseline dist/baseline-sdk10/app/dm-mcp.exe --runs 3 --output dist/benchmark-incremental.json
```

The harness generates an isolated DME with two selected shards and a 600-procedure source file. Each sample measures a cold request, repeated reference queries and a separate warm host. Reference results are checked against clean rebuilds after changing a procedure body, a declaration, a macro, inheritance and 128 additional source files. It reports client RPC time, native worker startup and parse time, the available native dependency/shard phase times, process peak working set, cache bytes, reference batch hits, shard counts and worker starts. The 350 ms edit-settle delay occurs outside the reported query times. The baseline warm step rebuilds and compares rows. The new warm step requests persistent restoration.

## Windows fixture results

Medians of three paired runs on Windows 11 with an Intel Core i5-11400F, Python 3.12.9, .NET SDK 10.0.405 and Rust 1.95.0. Timings include MCP transport and host processing unless the row names a worker phase.

| Metric | Baseline | This change |
| --- | ---: | ---: |
| Cold reference query | 190.4 ms | 177.1 ms |
| Cold worker startup and parse | 62.1 ms | 60.3 ms |
| Cold worker peak RSS | 14.11 MiB | 14.16 MiB |
| Repeated reference query | 5.63 ms | 5.00 ms |
| Bundle capture | 351.5 ms | 415.1 ms |
| Bundle bytes | 526,636 | 666,308 |
| Warm validation or restoration RPC | 379.6 ms | 237.3 ms |
| First reference query after warm-up | 25.29 ms | 21.18 ms |
| Shards rebuilt during warm-up | 2 | 0 |
| Shards loaded from disk | 0 | 2 |
| Worker shard hit fraction after the first warmed query | 93% | 100% |
| Resident native worker starts by the first warmed query | 1 | 1 |

Restoration used a median of 48.2 ms for worker startup and parse, then 17.7 ms for the restore request and its IPC inside the host’s workspace gate. Its worker peaked at 12.85 MiB. The new capture spent a median of 10.3 ms exporting dependency evidence and 147.5 ms exporting shard rows. The timing comparison characterizes this fixture and machine. The capture now collects additional dependency evidence and the bundle stores it.

| Edit | Changed files | Baseline plan / reference RPC | This change plan / reference RPC |
| --- | ---: | ---: | ---: |
| Procedure body | 1 | 57.4 / 128.5 ms | 62.2 / 131.4 ms |
| Declaration | 1 | 53.4 / 124.0 ms | 66.7 / 131.7 ms |
| Macro | 1 | 56.6 / 129.7 ms | 62.4 / 143.5 ms |
| Inheritance | 1 | 56.7 / 130.4 ms | 60.8 / 115.0 ms |
| Bulk source changes | 130 | 172.0 / 148.7 ms | 179.2 / 121.1 ms |

All edit results matched clean reference runs. Each DM edit caused one native worker replacement and two fresh shard builds in both versions. These edit measurements therefore characterize conservative invalidation, including the cost of loading the expanded dependency graph.

## BlueMoon navigation procedure

```powershell
python tests/bluemoon.py C:/path/to/BlueMoon-Station dist/app/dm-mcp.exe --native-navigation
```

Use the revision pinned in [the BlueMoon workflow](.github/workflows/bluemoon.yml). This scenario checks native navigation, bounded pages, a repeated query, annotation loading and single-worker residency. Keep the fixture measurements and large-project navigation measurements distinct. A navigation run does not exercise persistent cache capture or restoration on BlueMoon.

Use `--reference-cache` to add explicit capture and restoration on the subsystem source file. Run this variant on a clean source checkout so build output, package directories and links do not consume the workspace scan budget or make reference input coverage incomplete.

On the pinned BlueMoon revision `5114c946b581d1d3e13f455f44e52dd680d65fc8`, the Windows reference-cache runs captured 265 uses and 151 candidate-count rows for `code/controllers/subsystem.dm`. Native navigation used one worker with a peak RSS of 936 MiB. The bundle was 11,234,016 bytes. Capture took 24.4–27.0 s and restoration took 22.8–28.2 s end to end. Within restoration, startup and parse took 11.5–16.2 s, and the restore request took 4.2–5.0 ms with zero shard builds. The restoration worker peaked at 963 MiB. A shard export after restoration hit the live cache and found the original count. The original verbose edge transport reached its existing 8 MiB limit on this project. The compact preprocessor path table allowed capture under the same limit.

## Selective DM edit results

```powershell
python tests/benchmark_incremental.py dist/app/dm-mcp.exe --runs 3 --output dist/benchmark-dm-edit.json
```

Three paired runs on the same Windows fixture and SDK versions compare `restore=true, selective=true` against a new host with an empty index at the edited revision. The benchmark drains all reference pages and compares the symbol, every reference row, totals and access counts. The clean query includes native startup and a full reference rebuild. The selective column includes validation and the first reference query. For each column the median is computed from its end-to-end times.

| Edit | Result | Selective workflow | Clean rebuild | Shards rebuilt, selective / clean |
| --- | --- | ---: | ---: | ---: |
| Procedure body | One shard restored | 214.5 ms | 203.0 ms | 1 / 2 |
| Field declaration | Fresh reference index | 212.0 ms | 203.1 ms | 2 / 2 |
| Procedure signature | Fresh reference index | 206.6 ms | 172.9 ms | 2 / 2 |
| Macro | Fresh reference index | 206.5 ms | 164.2 ms | 2 / 2 |
| Inheritance | Fresh reference index | 193.3 ms | 150.5 ms | 2 / 2 |
| Bulk source changes | Fresh reference index | 252.7 ms | 151.1 ms | 2 / 2 |

All reference pages matched the clean rebuild in all 18 comparisons. After the procedure-body edit, the first query following validation took a median of 24.5 ms and built one shard. The complete validation-plus-query workflow took longer than a clean rebuild on this fixture. Validation includes a full DME parse and source hash scans.

On the pinned BlueMoon checkout, project-wide declaration, preprocessor and implementation fingerprint capture streamed 872,429,854 bytes into digests in 4.13 s. The 12,416,679-byte bundle restored one shard with zero shard builds. That run verified fingerprint capture and exact restoration on the unchanged checkout. The edit comparison used the isolated fixture above.

## Parallel source fingerprint scans (pending measurements)

Compare the same binary and checkout with `DM_MCP_SNAPSHOT_HASH_CONCURRENCY=1` and `=4` using the existing incremental harness, at least three runs per setting. The JSON report records `capture_host_metrics`, `warm_host_metrics` and validation `hostMetrics` alongside native phases. Compare median `beforeScanMs + afterScanMs`, end-to-end warm RPC and peak worker memory; confirm all clean-rebuild reference comparisons still pass. Keep storage medium, checkout and analyzer constant. The new implementation has no measured speedup yet.

## Host export allocation reduction (pending measurements)

Compare the previous revision and current host using identical fixture and pinned BlueMoon inputs. Record native `projectionAssemblyMs`, `ipc.queryCount`, `ipc.requestBytes`, `ipc.responseBytes`, existing host phase metrics and end-to-end time. Current IPC counts are UTF-8 payload bytes excluding LF delimiters; older development measurements used UTF-16 code units and must not be compared directly. This change removes repeated full-export host JSON conversions; it does not change the native wire format or eliminate the full parse. No measured improvement is claimed yet.

## Native UTF-8 framing (pending measurements)

Compare host allocation/working set, native payload bytes, and reference capture/restore times before and after direct UTF-8 framing. Keep the 32 MiB frame bound and regression suite enabled. The native JSON protocol remains line-delimited; no throughput improvement has been measured yet.

## Pinned fingerprint pagination (pending measurements)

Compare unpinned dm_get_semantic_fingerprint with subsequent expectedFingerprint pages in the same host. Report elapsedMs, host scan timings, observationReused and observationAgeMs. A hit avoids one fresh native parse, but repeats both full SHA-256 scans and the projection verification. Check identical fingerprints and paginated observedFiles, stale-source rejection and unchanged resident graph state. The cache holds at most one bounded native environment export for 30 seconds. No observed speedup claimed yet.

## Verified Object Tree retention (pending measurements)

Compare an unpinned fingerprint followed by a semantic query against `dm_get_semantic_fingerprint(retainWorker=true)` followed by the same query. Check observationWorkerAdopted, graphStarts and graphDirty; compare exact semantic outputs and end-to-end wall time. The retained fresh worker avoids a second parse; stale pins and incomplete input coverage must not permit adoption. No measured latency gain claimed yet.

## Automated observation equivalence benchmark

```powershell
python tests/benchmark_observations.py dist/app/dm-mcp.exe --runs 3 --output dist/observation-benchmark.json
```

Compare three RPCs in isolated hosts on the same checkout: initial fingerprint, second observed-file page, and type navigation. Baseline uses independent fresh observations; retained mode uses retainWorker=true and expectedFingerprint. Compare fingerprints, observed pages and full type results except session revision. The isolated fixture requires three versus one native worker starts; the pinned BlueMoon run records actual coverage fallback and does not require the optimization to succeed. Timings are not pass/fail thresholds. Reports include phase medians, individual samples, hash concurrency and process telemetry. The CI artifacts are `observation-benchmark-win-x64`, `observation-benchmark-linux-x64` and `bluemoon-observation-benchmark`. Actual measurements are pending the new CI run.

### First verified observation benchmark results (159b54e)

| Scenario | Fresh | Retained/pinned | Native parse starts |
| --- | ---: | ---: | ---: |
| Linux fixture, median of three pairs | 172.495 ms | 105.466 ms | 3 / 1 |
| Pinned BlueMoon, one pair | 22,822.785 ms | 8,879.011 ms | 3 / 1 |
| BlueMoon second page | 8,072.218 ms | 726.212 ms | |
| BlueMoon following type query | 6,597.409 ms | 37.430 ms | |

Both comparisons passed exact semantic equivalence checks. Linux fixture time fell by 38.9%; BlueMoon combined scenario time fell by 61.1%. These are scenario-specific observations, not a general throughput or incremental parser speedup. See [core CI](https://github.com/Dominig12/DM-MCP/actions/runs/49790927132) and [BlueMoon CI](https://github.com/Dominig12/DM-MCP/actions/runs/49790927103). Windows results pending at observation.

## Local P0-1 revalidation (938544a, Windows)

Measured locally on Windows 11 (`Windows-11-10.0.22631-SP0`), Python 3.12.9, .NET SDK 11.0.101 targeting `net10.0`; this is a local observation, not a CI or BlueMoon result. The command was:

```powershell
python tests/benchmark_incremental.py dist/app/dm-mcp.exe --runs 3 --output dist/benchmark-incremental-p0.json
```

The three paired runs passed every clean-rebuild reference comparison. Medians:

| Metric | Current (938544a, local) |
| --- | ---: |
| Cold reference query | 184.6 ms |
| Cold worker startup/parse phase | 58.8 ms |
| Cold worker peak RSS | 13.68 MiB |
| Repeated reference query (per-run median samples) | 5.43 ms |
| Capture RPC | 534.5 ms |
| Restored bundle bytes | 779,772 |
| Warm validation RPC | 301.3 ms |
| Restore phase / worker startup+parse within warm workflow | 20.9 ms / 47.5 ms |
| Warm worker peak RSS | 12.38 MiB |
| First reference query after warm-up | 24.1 ms |
| Warm reference shard builds / restored shards | 0 / 2 |
| Resident native worker starts by first warmed query | 1 |

| Edit | Status | Plan ms | Validation ms | Query ms | Clean query ms | Rebuilt shards, selective / clean |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Procedure body | selective | 86.1 | 180.1 | 23.9 | 180.1 | 1 / 2 |
| Field declaration | rebuild_required | 90.8 | 245.0 | 74.6 | 176.5 | 2 / 2 |
| Procedure signature | rebuild_required | 85.1 | 159.6 | 66.8 | 179.5 | 2 / 2 |
| Macro | rebuild_required | 86.8 | 149.5 | 65.9 | 176.9 | 2 / 2 |
| Inheritance | rebuild_required | 93.9 | 155.0 | 62.8 | 170.4 | 2 / 2 |
| Bulk source changes | rebuild_required | 171.9 | 176.2 | 66.8 | 188.4 | 2 / 2 |

The same build passed `tests/benchmark_observations.py --runs 3` with exact equivalence: fresh median 406.2 ms (3 native parse starts) versus retained/pinned median 234.9 ms (1 parse start). These fixture timings do not establish BlueMoon or general throughput; see [the incremental Object Tree design and experiment](docs/incremental-object-tree-design.md) for the separation between reference-shard reuse and genuine incremental parsing.

## Annotation-branch experiment (P0-2, local)

Measured on Windows 11, Python 3.12.9, targeting `net10.0`; these are local observations, not CI results. The script measures a fresh full parse separately from a bounded `DefineHistory::branch_at_file` + `Parser::parse_annotations_only` pass and compares document/source-origin output semantically with a fresh host. It is derived annotation reuse, not incremental Object Tree parsing.

```powershell
python tests/benchmark_annotation_branch.py dist/app/dm-mcp.exe --runs 3 --output dist/annotation-branch-fixture.json
python tests/benchmark_annotation_branch.py dist/app/dm-mcp.exe --root C:/.../BlueMoon-Station --dme tgstation.dme --type-path /datum/controller/subsystem --runs 2 --output dist/annotation-branch-bluemoon.json
```

Fixture, median of three runs (all fresh/warm semantic comparisons matched):

| Metric | Result |
| --- | ---: |
| Full semantic worker startup + parse | 47.9 ms |
| One-file annotation branch after full parse | 0.20 ms |
| Document-symbol RPC after warm full parse | 14.1 ms |
| Fresh-host document-symbol RPC (full parse + branch + RPC) | 119.2 ms |

Pinned BlueMoon checkout `5114c946b581d1d3e13f455f44e52dd680d65fc8`, `code/controllers/subsystem.dm` (1,059 annotations, 89 document symbols, one annotation load per query), two warm-disk samples; all document/source-origin semantic comparisons matched:

| Metric | Result (median) |
| --- | ---: |
| Full semantic worker startup + parse | 13,023.7 ms |
| One-file annotation branch after full parse | 22.2 ms |
| Document-symbol RPC after warm full parse | 41.0 ms |
| Source-origin RPC with annotation cache hit | 3.9 ms |
| Repeated document-symbol RPC (host graph cache hit) | 2.7 ms |
| Fresh-host document-symbol RPC (full parse + branch + RPC) | 13,433.4 ms |
| Worker peak RSS | 940.8 MiB |

One earlier cold-disk BlueMoon sample spent 79.5 s on the first worker parse, versus 12.9–13.2 s in the warm-disk samples; the annotation branch remained ~20–25 ms. The cold outlier is retained in the raw run and is not used to claim a parse-speedup percentage.

Pinned BlueMoon native navigation and unchanged-revision reference capture/restore (`tests/bluemoon.py --reference-cache`, local Windows) also matched the captured 265 uses / 151 candidate counts for `code/controllers/subsystem.dm` after restoration. Capture took 34.1 s (bundle 12,416,863 bytes, 1 shard) and restoration 22.8 s (worker startup/parse 13.2 s, restore 6.2 ms, 0 shard builds, 1 restored shard, persisted rows imported). These numbers measure derived reference reuse after a fresh parse, not incremental Object Tree updates or edit-time selective invalidation.
