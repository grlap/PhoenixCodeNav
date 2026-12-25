# Semantic Operation Telemetry (epuc.1, epuc.3, epuc.4, epuc.5, epuc.10)

Consumed live by: [`../internal-operations-portal.md`](../internal-operations-portal.md)

## Persistent daemon error log (v0.12.113)

The shared daemon additionally writes a plain-text server log to
`{workspace}/.codenav/logs/phoenix-{pid}-{startUtc}.log`. The path is announced on stderr
before stream detachment. CodeNav/PhoenixCodeNav categories retain Information and above;
framework and MCP SDK categories retain Warning and above. Explicit standalone stdio
logging is unchanged. This file is separate from the privacy-safe JSONL/IPC telemetry:
it contains full exception messages and stacks, and can contain workspace paths or other
sensitive diagnostic details. Copy it before sharing or resetting `.codenav`: deleting
that directory also deletes these logs. The Operations Portal does not read this log.

Each process writes and flushes records synchronously, with no background queue or size
rotation. At daemon startup, only regular `phoenix-*.log` files in this directory with
mtime older than 14 days are pruned; deletion failures are logged and do not prevent startup.
The first record identifies build, PID, workspace, index database and mode. On orderly
shutdown, the final record includes index state, shutdown reason, uptime and dropped count.

Caught daemon failures and best-effort `AppDomain.UnhandledException` diagnostics retain
full exception detail; the latter requests a durable flush before runtime termination.
Since v0.12.114, requested shutdown cancellation (an `OperationCanceledException`, or a
nonempty aggregate containing only cancellation exceptions) is not logged as `daemon_run_failed`;
unexpected cancellation, mixed aggregates and other failures still are.
`TaskScheduler.UnobservedTaskException` is logged and marked observed when the runtime raises
it, not for every faulted task. These hooks cannot guarantee a record for hard kills,
FailFast, stack overflow, severe memory exhaustion or storage failure. No crash dump is
enabled by this feature. A log is evidence to inspect, not proof that every failure was captured.

An unwritable log directory disables file logging with one stderr diagnostic before detach;
the daemon continues. Mid-run I/O failure disables the sink and counts subsequent dropped
records; stderr reporting is best effort and may be invisible after detach. Formatting and
sink exceptions never replace the operational failure. The log remains alive through host
disposal so daemon startup, session and shutdown failures can still be reported.

Phoenix writes one JSONL record per semantic operation to a bounded, privacy-safe,
per-process file. This is the live semantic-operations data layer consumed by the local Operations
Portal and remains useful directly.

Refresh outcome snapshots (`index.refresh.snapshot`) use telemetry IPC, not this JSONL stream.
Missing JSONL refresh records or flat watcher counters do not establish a dead pump. Since
v0.12.110, an unexpected refresh-worker exception is logged and exposes `refresh_worker_failed`
in index health; restart the daemon. This detects termination, not a worker hanging without an
exception. The terminal handler preserves the database and refuses incremental and full refresh.

Since v0.12.26, that independent loopback portal reads telemetry through anchored no-follow
regular-file handles and reports only an equally anchored `index.db` file's presence and size.
It does not open SQLite by workspace pathname, load Core/MCP implementation assemblies, follow
workspace reparse points, scan index tables, or mutate the workspace. Per-line, per-refresh,
retained-object/byte, cursor-page, string, source-discovery, and response limits remain observable
through the portal's completeness metadata.

The same bounded file also carries these operational record types:

- `serverInfo`, emitted exactly once per MCP process startup, identifies the Phoenix version,
  build stamp, index schema, bounded feature-ID list, platform, process, and writer/follower mode;
- `buildProgress`, emitted for full cold/recovery/explicit rebuilds at start, every real phase
  transition, approximately once per second during long phases, and once at terminal
  `completed`, `failed`, or `cancelled`. It reports only bounded counters: build identity,
  reason, phase, phase/build elapsed time, files done/total, skipped/failed counts, symbols
  written, bytes read, measured file rate, and measured ETA;
- `refreshCallbackFailed` (v0.12.111), emitted when a Git HEAD or recovery-sweep callback
  fails operationally. It contains only `ts`, `callback` (`git_head` or `recovery_sweep`),
  and `exceptionType`, never the exception message. The IPC `index.refresh.snapshot`
  also reports `state:failed`, `errorCode:refresh_callback_failed`, zero applied rows,
  and zero mutation time: the callback itself does not mutate the index.

These records include no paths, source text, symbols, queries, or prompts. Delta-refresh progress
remains outside this JSONL MVP.

```json
{"e":"refreshCallbackFailed","ts":"2026-09-23T20:00:00Z","callback":"git_head","exceptionType":"IOException"}
```

A broken diagnostic sink alone does not cancel callback work. JSONL serialization and file-error
reporting also tolerate a throwing sink: file I/O failure leaves the bounded ring and consumer
running; terminal consumer exit seals its channel. Callback failure is not a dead refresh pump.
It adds writer-local `refresh_callback_failed` freshness uncertainty until a subsequent successful
complete sweep. Since v0.12.112, only side-effect-free HEAD snapshot reads retry automatically,
using the existing five-retry, two-second budget. A successful read does not itself clear uncertainty;
the queued reconcile must complete its sweep, including when the successful retry finds unchanged
HEAD. Exhaustion waits for another signal or manual refresh.
Server logs retain the full exception; JSONL/IPC remain code-only even if formatting or logging throws.
Existing incomplete-source reasons take precedence.

## Record: `serverInfo`

```json
{"e":"serverInfo","ts":"2026-07-24T10:00:00.000Z","version":"0.12.26",
 "buildStamp":"0.12.26+abc123","schemaVersion":"18",
 "featureIds":["operations-portal-jsonl-readonly","operations-portal-live-build-status"],
 "featureCount":104,"platform":"Microsoft Windows 11","accessMode":"writer","processId":14832}
```

## Record: `buildProgress`

```json
{"e":"buildProgress","ts":"2026-07-24T10:00:04.000Z","buildId":"...",
 "state":"running","reason":"startup_missing","accessMode":"writer",
 "phase":"indexing_files","phaseElapsedMs":2400,"elapsedMs":4300,
 "filesDone":18432,"filesTotal":24108,"filesSkipped":4,"projectsFailed":0,
 "symbolsWritten":592104,"bytesRead":734003200,"filesPerSecond":1296.0,
 "estimatedRemainingMs":4400}
```

## Where

```
{workspace}/.codenav/telemetry/phoenix-{pid}-{utcstart}-{seq}.jsonl
```

One file per `TelemetryLog` instance (`{seq}` uniquifies two managers opened in the same
second). Files older than 7 days are deleted best-effort at startup. The file is size-capped
at 16 MiB and ends with a `telemetry_truncated` record when the cap is reached (the in-memory
ring keeps rolling regardless).

**Reader contract:** the writer holds the file open with `FileShare.Read`. Live readers MUST
open with `FileShare.ReadWrite` (a plain `File.ReadAllText` is refused on Windows while the
process is alive).

## F# semantic attribution (v0.12.109)

`symbol_at`, semantic `definition`/`references`, `implementations`, `callers` and `callees`
return the following distinct shape and emit the identical frozen snapshot in one `semanticOp`.
The values here are illustrative, not performance measurements:

```json
{"e":"semanticOp","ts":"2026-09-11T23:49:12.482Z","corr":"a1b2c3d4",
 "tool":"definition","accessMode":"writer","result":"partial",
 "reason":"fsharp_semantic_simple_project_model",
 "semanticColdStart":{"engine":"fcs","admissionWaitMs":0,"snapshotCaptureMs":8,
                      "fcsSetupMs":2,"projectParseAndCheckMs":49,"fileParseAndCheckMs":1}}
```

| F# field | Observed work |
| --- | --- |
| `engine` | `fcs`, not a C# phase schema |
| `admissionWaitMs` | Wall time waiting for the Core FCS gate, including interrupted waits |
| `snapshotCaptureMs` | Sum of whole input-capture attempts: selected context, indexed project-option evaluation and immutable source/binary capture, including failed attempts |
| `fcsSetupMs` | Sum of runtime/checker lookup or creation, source arrays, FCS command-line project options and project-reference wiring |
| `projectParseAndCheckMs` | Sum of actual FCS `ParseAndCheckProject` awaits across root/closure and repeated dependent passes |
| `fileParseAndCheckMs` | Sum of actual `ParseAndCheckFileInProject` awaits, only when entered |

These are fixed scalar monotonic wall spans. Ticks are summed before flooring to whole
milliseconds: zero means entered for less than 1 ms; unentered phases are omitted, never
filled with zero. Interrupted spans retain elapsed work, not a claim of completion. Warm
calls also carry the shape: the historical `semanticColdStart` name does not assert cold,
cache hit/miss or checker creation. Parse and check are measured together, not fabricated
as separate FCS phases. Discovery, symbol traversal, post-check reference verification,
response shaping and cleanup are not attributed here; this is not an additive total.
Existing `elapsedMs`/`semanticMs` and `deadlineMs` retain their meanings. Syntax-only F#,
unsupported F# `type_hierarchy`, and calls ending before admission omit the shape.

MCP emits once after choosing the final budgeted response, never inside repeated shaping
callbacks or once per dependent project. Error/unresolved responses retain those outcomes;
successful `indexed` responses map to `degraded`; successful `exact` responses map to
`partial` only when the final response actually has `partial:true`, otherwise `exact`.
An unresolved `found:false` response need not have a top-level error. The original response's
confidence is never changed. `reason` carries disclosed codes, not source/path/diagnostic text.
The record has no invented C# `ownerLoad`, `scanLoad`, `clusterLoadMs` or `queryMs`.
The portal therefore shows unknown total duration/cold state for F# records. Its existing
`partial` normalization is completed/unknown-confidence/partial, even when the original
tool response was exact; `degraded` remains degraded/unknown-confidence/partial.

## Record: `semanticOp`

```json
{"e":"semanticOp","ts":"2026-07-13T23:49:12.482Z","corr":"a1b2c3d4",
 "tool":"references","accessMode":"writer","result":"exact","clusterLoadMs":15400,
 "clusterLoadProcessWideCpuMs":18920.4,"queryMs":47642,"cold":true,
 "ownerLoad":{"gateWaitMs":0.2,"fingerprintMs":1.5,"topoMs":48.0,"projectLoadMs":8917.3,
              "planMs":51.0,"preparationMs":8800.0,"preparationQueueMs":12.0,
              "preparedProjects":4,"committedProjects":4,"effectiveProjectConcurrency":4,
              "admittedBytesHighWater":18350080,"retainedBytes":12582912,
              "retainedInputBytes":12582912,
              "residentProjects":4,"evictedProjects":0,"evictedInputBytes":0,
              "managedHeapBytes":73400320,
              "replanCount":0,"totalElapsedMs":8968.5,
              "loadedBefore":0,"requested":4,"reloaded":0,"loaded":4,"failed":0},
 "scanLoad":{"gateWaitMs":0.1,"fingerprintMs":3.9,"topoMs":95.2,"projectLoadMs":6120.4,
             "planMs":101.0,"preparationMs":5980.0,"preparationQueueMs":46.0,
             "preparedProjects":17,"committedProjects":17,"effectiveProjectConcurrency":8,
             "admittedBytesHighWater":62914560,"retainedBytes":52428800,
             "retainedInputBytes":52428800,
             "residentProjects":21,"evictedProjects":0,"evictedInputBytes":0,
             "managedHeapBytes":167772160,
             "replanCount":0,"totalElapsedMs":6220.1,
             "loadedBefore":4,"requested":21,"reloaded":0,"loaded":21,"failed":0}}
```

C# `implementations` and `type_hierarchy` add a privacy-safe planning block after type
resolution. `references` emits the same `seedDiscovery`/`scanSet` shape (with
`mode:"directCandidates"` for type targets) but no `implementationClosure`:

```json
"planning":{
  "implementationClosure":{"totalMs":12.4,"dbQueryAndMapMs":8.1,
    "managedFilterMs":0,"otherMs":4.3,"dbQueries":9,"rowsReturned":8,
    "frontierExpansions":9,"matches":8,"capped":false},
  "seedDiscovery":{"mode":"closureOwners","totalMs":11.4,"inputs":8,"projects":19},
  "scanSet":{"totalMs":83.6,"dependentGraphMs":15.1,"candidateDiscoveryMs":42.7,
    "dependencyGraphMs":13.2,"otherMs":12.6,"seedProjects":19,
    "candidateProjects":37,"selectedProjects":37,"scanProjects":41,
    "skippedProjects":0,"outOfGraphProjects":0,"unsupportedLanguageProjects":0}}
```

`references` also owns the post-resolution query split that field evidence identified as
the remaining dominant wall:

```json
"queryStages":{"path":"symbol_finder",
  "compilationPreparation":{"totalMs":2410.7,"processWideCpuMs":5980.2,"gcPauseMs":17,"queueMs":386.2,
    "busySumMs":8234.5,"maxProjectBusyMs":712.1,
    "waveMaxSumMs":1924.6,"criticalPathMs":1540.3,
    "requestedProjects":41,"graphProjects":41,"cacheHits":1,"preparedProjects":40,
    "failedProjects":0,"skippedProjects":0,"unfinishedProjects":0,"waves":7,
    "laneLimit":8,"processorCount":8,"effectiveConcurrency":8},
  "findReferencesMs":6823.4,
  "postProcessMs":947.6,"syntaxRootLoadMs":621.4,"classificationMs":42.8,
  "sampleTextMs":18.2,"postProcessOtherMs":265.2,"otherMs":186.3,
  "referencedSymbols":4,"rawLocations":531,"sourceLocations":525,
  "uniqueSyntaxTrees":194,"uniqueSites":525,"samplesRead":159}
```

The numbers above illustrate the shape; they are not a benchmark baseline.

Fields that are `null` are omitted from the JSON entirely (`reason` on success, `scanLoad`
on single-phase tools, `cold` when not cold, both load blocks when the op failed before any
load ran).

| Field | Meaning |
|---|---|
| `ts` | UTC, `yyyy-MM-ddTHH:mm:ss.fffZ` |
| `tool` | `references` \| `implementations` \| `type_hierarchy` \| `definition` \| `callers` \| `callees` \| F# `symbol_at` |
| `accessMode` | `writer` \| `follower` \| `unattached`; compare planning samples within the same mode |
| `result` | `exact` \| `partial` \| `degraded` (see `reason`) \| `unresolved` (position/symbol did not resolve) \| `error`; F# mapping below preserves the final response's confidence and partial distinction |
| `reason` | Stable primary cause, including `cluster_cold_load`, `semantic_timeout`, `project_load_failed`, `index_snapshot_unavailable`, symbol-resolution causes, or an exception type name. A `semantic_timeout` with `queryStages.compilationPreparation.unfinishedProjects > 0` expired during eager preparation |
| `semanticColdStart` | Immutable request-local attribution also returned at `timing.semanticColdStart`; C# retains its phase fields, F# uses the distinct `engine:"fcs"` shape below |
| `clusterLoadMs` | the op's LOAD+RESOLVE wall (all phases through symbol resolution) — restored after a field regression hid a 48s query behind load-only telemetry |
| `clusterLoadProcessWideCpuMs` | `references` only: process-wide CPU consumed while `clusterLoadMs` was open. It includes GC, runtime, and every concurrent MCP thread; it is diagnostic attribution, never elapsed duration |
| `queryMs` | the op's FIND wall after scan-set planning/loading/resolution (compilation preparation, SymbolFinder, and result processing). Null when the op died during load |
| `cold` | present+true when phase 1 found zero projects already loaded — the workspace was cold before this op |
| `ownerLoad` | stage split of phase 1: loading the owning project's dependency closure (all six tools) |
| `scanLoad` | stage split of phase 2: loading the dependent scan set (`references`/`implementations`/`callers`/`type_hierarchy` only) |
| `planning` | pre-load seed and scan-set attribution for `references`/`implementations`/`type_hierarchy`, plus implementation closure for the latter two; omitted before the relevant planning runs |
| `planning.implementationClosure.totalMs` | complete transitive implementation-closure wall time |
| `planning.implementationClosure.dbQueryAndMapMs` | SQLite command execution plus returned-row materialization; this is deliberately not labeled pure engine time |
| `planning.implementationClosure.managedFilterMs/otherMs` | compatibility filter bucket (zero on schema v18's exact normalized edge lookup), then the remaining frontier/deduplication bookkeeping |
| `planning.implementationClosure.dbQueries/rowsReturned/frontierExpansions/matches/capped` | bounded closure work volume and completeness; no names or paths |
| `planning.seedDiscovery` | maps closure rows to declaring projects (`closureOwners`), expands a capped walk to the complete graph-valid dependent set (`dependentClosure`), or records direct candidate discovery (`directCandidates`); `inputs` is present only for closure-owner mapping |
| `planning.scanSet.totalMs` | complete scan-set planning wall before `EnsureLoadedAsync` |
| `planning.scanSet.dependentGraphMs/candidateDiscoveryMs/dependencyGraphMs/otherMs` | dependent-graph query+walk, candidate discovery, mandatory dependency-graph query+walk, and remaining selection/set bookkeeping |
| `planning.scanSet.*Projects` | privacy-safe input/output counts for seed, candidate, selected, final scan, skipped, out-of-graph, and unsupported-language project sets. `candidateProjects` counts the projects whose text contains the name. Since v0.12.117 it counts the C# projects that can use the symbol if only its own assembly can use it, or if code can use it without its name, such as a constructor. If the loaded projects show that the search needs more of them, planning and loading run again: the planning and load figures are those of the second run, and `clusterLoadMs` covers both |
| `queryStages` | Per-tool post-resolution attribution discriminated by `path`: `symbol_finder` (`references`), `closure_verified`, or `exhaustive_fallback` (`implementations`/`type_hierarchy`). Emitted on exact/partial success and on post-load degraded/error records when query wall is available |
| `queryStages.compilationPreparation` | `references` only: dependency-first eager preparation on the same pinned `Solution` later passed to SymbolFinder; omitted if the operation never reached preparation |
| `queryStages.compilationPreparation.totalMs/queueMs` | preparation wall and summed project time queued for the shared process-wide project lanes; summed queue time may exceed wall time |
| `queryStages.compilationPreparation.processWideCpuMs` | process-wide CPU between the exact preparation entry/exit brackets, including GC/runtime/concurrent work. Compare with `totalMs` and `busySumMs`; do not interpret it as a duration or as CPU owned exclusively by the query |
| `queryStages.compilationPreparation.gcPauseMs` | whole-millisecond process-wide GC pause time between the same preparation entry/exit samples. Concurrent operations can attribute the same overlapping pauses, so this is diagnostic attribution rather than pause time owned exclusively by the query. `0` means a measured interval below 1 ms; omission means the process counter was unavailable |
| `queryStages.compilationPreparation.busySumMs/maxProjectBusyMs` | sum of slot-held compilation-call wall across projects, and its single-project maximum. `busySumMs / totalMs` is the observed work parallelism; cache hits and lane wait are excluded |
| `queryStages.compilationPreparation.waveMaxSumMs/criticalPathMs` | measured scheduling floors over the same project busy times: the sum of the slowest project in each current barrier wave, and the longest weighted dependency path. A lane-aware ready-queue floor is `max(criticalPathMs, busySumMs / laneLimit)`; subtract it from `waveMaxSumMs` to estimate recoverable barrier wall. When `unfinishedProjects > 0`, all four busy-work scalars are lower bounds because unmeasured projects contribute zero |
| `queryStages.compilationPreparation.requestedProjects/graphProjects` | successfully loaded projects requested by this operation, narrowed to the owner and its graph dependents when available, then closed over actual Roslyn project dependencies; unrelated warm resident projects are excluded |
| `queryStages.compilationPreparation.cacheHits/preparedProjects/failedProjects/skippedProjects/unfinishedProjects` | terminal work counts. Failures do not change the search contract: SymbolFinder remains authoritative. `unfinishedProjects` is nonzero when cancellation stops preparation |
| `queryStages.compilationPreparation.waves/laneLimit/processorCount/effectiveConcurrency` | dependency waves, configured process-wide preparation cap, raw `Environment.ProcessorCount`, and this operation's observed concurrent compilation high-water |
| `queryStages.documentScope` | `references` only: exact document-scope planning after compilation preparation; always emitted once reached, including full-solution fallbacks |
| `queryStages.documentScope.mode/reason/candidateSource` | `documentScoped`, `fullSolution`, or `notCompleted`; a stable decision reason (`eligible`, `ineligible_kind`, `forced_full_solution`, `unsupported_language`, `no_documents`, `no_candidates`, `no_reduction`, `planning_error`, or `cancelled`); and `leasedSolutionText` as the exact live-snapshot candidate authority |
| `queryStages.documentScope.totalMs/cacheHit` | cached leased-solution text scan plus conservative global-alias inspection, separate from Roslyn finding; repeated queries on the same immutable `Solution` reuse the exact scope and report `cacheHit:true` |
| `queryStages.documentScope.solutionDocuments/candidateDocuments/scopedDocuments/scopedProjects/documentsInScopedProjects/aliasWidenedProjects/transformedIncludedDocuments` | privacy-safe scope volume. Document/project counts are omitted on early full-solution fallbacks that do not enumerate the complete regular-plus-generated universe. Candidate documents contain a case-exact, identifier-bounded candidate name or a lexical transformation Roslyn can decode into one: complete C# `\\u`/`\\U`/`\\x` escapes, numeric XML entities, or Unicode `Format` scalars; scoped documents also include whole projects widened for global using aliases. `documentsInScopedProjects` is the project-wide named-type global-alias index census, not the binding scope |
| `queryStages.findReferencesMs/postProcessMs/otherMs` | Roslyn `SymbolFinder.FindReferencesAsync` wall, complete filtering/counting/sampling wall, and remaining response/coverage shaping residue; together with `compilationPreparation.totalMs` and `documentScope.totalMs` explain `queryMs` subject to 0.1 ms rounding |
| `queryStages.syntaxRootLoadMs/classificationMs/sampleTextMs/postProcessOtherMs` | nested subsets of `postProcessMs`: syntax-root fetches, usage-kind classification, sampled line fetches, and remaining filter/dedup/group bookkeeping |
| `queryStages.referencedSymbols/rawLocations/sourceLocations` | returned Roslyn work volume before Phoenix filtering; scalar counts only |
| `queryStages.uniqueSyntaxTrees/uniqueSites/samplesRead` | post-filter trees visited, deduplicated physical sites, and sample lines fetched; scalar counts only |
| `*.gateWaitMs` | cumulative time queued for the brief plan/commit workspace-mutation sections |
| `*.fingerprintMs` | warm-set freshness check |
| `*.topoMs` | dependency-closure discovery (index queries + topo order) |
| `*.projectLoadMs` | compatibility aggregate: preparation wall plus ordered commit/apply wall |
| `*.planMs` | pinned-snapshot project/graph/file planning wall |
| `*.preparationMs` | gate-free bounded parallel preparation wall, including cancellable pinned-index text fallback after live reads join |
| `*.preparationQueueMs` | summed project time queued for the process-wide descriptor/project lanes; it can exceed wall time |
| `*.projectParseMs/sourceReadMs/metadataResolveMs` | summed worker phase durations; parallel durations may overlap and can exceed preparation wall |
| `*.workspaceMutationMs` | ordered `ProjectInfo` construction, reference wiring, and the single Roslyn apply |
| `*.preparedProjects/committedProjects/effectiveProjectConcurrency` | preparation volume, successfully published projects, and the effective process-wide project concurrency cap |
| `*.admittedBytesHighWater/retainedBytes/retainedInputBytes` | process-wide accounted-input high-water and current retained-input ownership; `retainedBytes` is the compatibility name and `retainedInputBytes` makes the unit explicit; observational only, never a candidate-project completeness gate. Lease disposal can make this gauge settle down/up between owner and scan blocks without any project eviction |
| `*.residentProjects` | projects resident in this semantic workspace after the load's retention pass |
| `*.evictedProjects/evictedInputBytes` | safe LRU projects removed by this load and the process-wide accounted bytes their released ownership actually reclaimed |
| `*.evictionReason` | present when a pressure pass was requested: `pressure_inputs`, `pressure_heap_soft`, `pressure_heap_hard`, or `no_safe_candidates`; the last means every resident was requested, referenced, concurrently active, or dependency-protected |
| `*.managedHeapBytes` | observational managed-heap sample used by the retention pressure decision; it is not a candidate completeness gate |
| `*.replanCount/totalElapsedMs` | stale-plan retries and complete per-call wall time |
| `*.loadedBefore/requested/reloaded/loaded/failed` | warm-set size before this load, and this load's compatibility work volume |

The load blocks are **per-call**: each operation's record carries the splits of the loads
that operation itself ran, filled even when the load died mid-flight (a `cluster_cold_load`
record shows how far the load got — the phase that was running absorbs the remaining wall,
phases never entered report 0). Concurrent operations cannot contaminate each other's stats.

One special shape remains: a load cancelled before it acquires its first brief workspace gate
reports `gateWaitMs` as the whole wall, all other phase times 0, and omits `loadedBefore`.
Absent `loadedBefore` means unknown, not 0, and such records carry no `cold` flag.

Any actual eviction creates a new Roslyn `Solution`; a later operation therefore performs one
new document-scope scan even when its selected projects survived. Since v0.12.21 that scan is
buffered and cheap. No-pressure steady state performs no eviction and retains the same `Solution`
and scope cache. Deferred owner-phase pressure is completed from the operation's terminal path even
when resolution, planning, or scan loading fails.

Since v0.12.16, `references` forces the operation-selected scan set's compilations before
`FindReferencesAsync`. The same immutable `Solution` instance is used for preparation and search,
so Roslyn's `CompilationTracker` reuses the work; dependencies finish before their dependents and
ready siblings share one bounded process-wide lane. Unrelated projects resident from earlier calls
are deliberately not prepared. If SymbolFinder needs one of those, its residual lazy work remains
honestly inside `findReferencesMs`.

Since v0.12.17, eligible reference searches narrow Roslyn to a conservative document superset
derived from the exact leased `Solution` text already materialized by compilation preparation.
Committed FTS is deliberately not the authority because follower pending state and live edits can
diverge from the pinned index. FTS remains the project-discovery authority for symbols whose
uses write their name, while exact leased text is the document-narrowing authority. The planner retains every document containing the case-exact,
identifier-bounded candidate name or a conservative Roslyn `ValueText` transformation hazard,
scans source-generated documents, and widens a whole project when a candidate document declares a global using alias. Unsafe symbol
kinds and every uncertain/error case silently retain the existing full-solution search.
Since v0.12.116 a search reads only the projects that its own call requested, and `documentScope`
describes those projects alone. `fullSolution` means every document of the requested projects, and
`solutionDocuments` counts these documents. Projects that an earlier call left in the workspace are
in neither.

`documentScope` makes both the exclusion ratio and the fallback reason visible without exposing
names, text, or paths. `scopedProjects` is the number of Roslyn projects containing the final
document set; `documentsInScopedProjects` is the complete regular-plus-generated document census
inside those projects. For named types, Roslyn proves global-alias completeness across that latter
project-wide census before honoring its document filter, so it is the cold syntax-index work
predictor while `scopedDocuments` describes the later binding scope.

Since v0.12.21, this live-text pass scans large `SourceText` instances through pooled bounded
windows with a streaming, boundary-exact `ValueText` hazard detector. It also avoids materializing
a candidate document's syntax root unless the raw text contains the unordered case-sensitive
`global`, `using`, and `=` spellings required by a global using alias. The check is deliberately
substring-conservative; the syntax tree still decides whether an alias exists and whether the
project must widen.

Since v0.12.18, the semantic `AdhocWorkspace` has deterministic storage-only solution, project,
and document identities plus a stable synthetic solution path. This enables Roslyn's shipped
SQLite persistent storage to reuse checksum-validated `SyntaxTreeIndex` data across MCP processes.
The synthetic path is never opened and grants no solution/build authority; Phoenix continues to
derive project, source, reference, and live-text truth from its existing index/workspace model.
Changed source bytes and parse options retain Roslyn's normal checksum invalidation.

Since v0.12.19, preparation records measured compilation-work floors without changing the
scheduler. `waveMaxSumMs - max(criticalPathMs, busySumMs / laneLimit)` is the lane-aware ready-queue
headroom on a completed capture: a gap below roughly 15% of `totalMs` is treated as structure-bound,
while a larger gap justifies testing a completion-driven scheduler against that floor. A wave wider
than the lane limit can make `totalMs` exceed `waveMaxSumMs`; that is expected lane serialization,
not unexplained residue. This is a decision signal, not a promise that scheduling overhead can
reach the theoretical floor.

Since v0.12.23, `references` also records process-wide CPU for two deliberately broad brackets:
the exact `compilationPreparation` call and the complete `clusterLoad` interval. CPU can exceed
wall time and can include unrelated work. A comparable capture therefore uses an otherwise idle
host, waits for `refresh_sweep_pending` to clear, and runs one semantic operation at a time.
`clusterLoadProcessWideCpuMs` covers the complete load+resolve interval through scan-set
resolution, including intervening planning; `compilationPreparation.processWideCpuMs` covers its
later preparation phase only, so the two brackets do not overlap. A missing CPU field means the
process counter was unavailable; `0.0` means a measured near-zero interval.
Since v0.12.79, `compilationPreparation.gcPauseMs` samples the process-wide cumulative GC-pause
counter at the same preparation entry and exit. The emitted non-negative delta is floored to
whole milliseconds: `0` means a measured interval below 1 ms, while omission means the process
counter was unavailable. Concurrent semantic operations can report the same overlapping pauses,
so compare it with `compilationPreparation.totalMs` as diagnostic attribution, never as GC time
owned exclusively by one query.
`PhoenixCodeNav-Semantic` EventSource emits `PhaseStart`/`PhaseStop` markers for `ownerLoad`,
`scanLoad`, `compilationPreparation`, `documentScope`, and `findReferences`. Each marker carries
the same privacy-safe operation id published as `semanticOp.corr`, so EventPipe samples can be
joined to the JSON record without exposing symbols or paths. A phase is marked only when its
start occurs while the provider is enabled; attaching mid-phase misses that phase, while detaching
mid-phase can omit its stop marker.

`dbQueryAndMapMs` was the decision field for `epuc.3`. Field captures showed roughly
600–700 ms per frontier query even when only 5–322 rows were returned, and an identical warm
re-hit repeated the same cost. Schema v18 therefore replaces the leading-wildcard symbol scan
and per-row signature reparse with an indexed normalized edge lookup. On v18,
`managedFilterMs` is retained for telemetry compatibility but is always zero; use
`dbQueryAndMapMs`, query/frontier counts, and the seed/scan split to verify the closure has
collapsed and to locate any remaining planning cost. Measure writer and follower processes
separately.

Auxiliary records: `telemetry_dropped` (backpressure dropped N oldest queued records — the
channel never blocks a request) and `telemetry_truncated` (file cap reached).

## Privacy posture (matches the portal spec)

No source code, no query arguments, no symbol names or payloads, no absolute or relative
paths. Correlation ids are random per operation. Pinned by
`Batch51TelemetryTests.SemanticOperationEmitsBoundedPrivacySafeTelemetry`, its unguarded
references query-stage wire-shape test, and the planning canaries in
`Batch57TransitiveImplementationsTests.DeepChainAndInterfaceHopImplementersAreAllFound`.

## Guarantees

- Every semantic operation emits exactly one `semanticOp` record — success, unresolved,
  degraded, or error.
- Emission never blocks or throws into a request path (bounded channel, drop-oldest,
  disclosed in-band; I/O failure disables the file quietly and logs once).
- Bounded everywhere: 1024-record queue, 256-record in-memory ring
  (`TelemetryLog.Snapshot()` — available to a future IPC expansion), 16 MiB file
  (pinned by `Batch51TelemetryTests.FileCapTruncatesHonestlyWhileRingKeepsRolling`).
- One `TelemetryLog` per `IndexManager`; disposed with it (2 s flush cap).
