# PhoenixCodeNav — Architecture & Design

This document describes how PhoenixCodeNav is built. For *why* it exists and how it
compares to grep / Cursor / other tools, see [`intro.md`](./intro.md).

## Nested worktrees and refresh-worker failure (v0.12.110, schema 43)

A nested linked Git worktree is a separate indexing boundary, regardless of its folder name
or which repository owns it. The scanner recognizes the regular `.git` pointer, `commondir`,
and reciprocal `gitdir` registration. Ordinary `.worktrees` folders, nested independent
repositories and submodules remain traversable. An explicitly opened worktree root is indexed
normally. Unrecognizable or unavailable registration metadata does not establish a boundary.
Each scan/refresh caches ancestor classification for that operation; the watcher checks current
metadata and requests a sweep on nested `.git` creation/removal. A concurrent registration can
temporarily precede/follow a scan; subsequent convergence applies the current boundary.
Since v0.12.112, Created/Changed events for existing nested `.git` directories and all metadata
events below default-excluded parents do not trigger sweeps or invalidate directory knowledge.
Pointer-file changes still reconcile. Deleted/rename-away events remain conservative even if
a directory has already replaced the pointer before dispatch; that transition admits new sources.
After registration changes, unknown absent paths under that directory conservatively request
sweeps: the original directory seed may have skipped descendants, including dotted directories.
Both full sweeps and targeted refreshes treat excluded stored files as missing, removing their
file, symbol and ownership rows. Schema 43 rebuilds older stored output; row deletion alone does
not promise an immediate reduction in SQLite's allocated file size.

The single refresh pump has an outer exception supervisor in addition to ordinary per-delta
handling. An unexpected outer fault seals its channel before draining queued requests and logs
the exception through a guarded sink. Health and query readiness report terminal `failed` with
`refresh_worker_failed`, even if startup subsequently writes its own state. Such faults can involve
mutation/publication invariants: the supervisor does not reset epochs, open read gates, touch the
startup-owned store, erase the committed database, clear an incomplete marker or release the lease.
It does not start another worker. `refresh_index` (including `force='full'`) refuses with
`queued:false`, `retryRecommended:false` and daemon-restart advice. A new process uses normal
startup ownership and freshness convergence. Handled delta exceptions retain existing stale-index
and recovery behavior. A hang without an exception is not diagnosed by this supervisor.

Flat `pendingProcessed` and `pendingChanges` counters are not proof of a dead worker: the latter
counts watcher backlog, not the refresh channel. Refresh snapshot events use telemetry IPC, not
the workspace JSONL semantic-operation stream; absence from JSONL is not failure evidence.

## Compiler inputs of C# projects (v0.12.115)

A C# project is compiled with inputs that match its own build. One compilation exists for each
assembly name, so a project that builds for several frameworks is answered for one of them:

| What the project files with that assembly name declare | Reference assemblies |
|---|---|
| A legacy project file, a .NET Framework or .NET Standard 2.0 (or lower) target, or no target at all | net472 |
| Only newer targets | The lowest declared target that has an installed reference pack |
| Only targets without an installed pack, or with a platform Phoenix does not model | The nearest installed pack; the answer is not exact |
| Only targets that Phoenix cannot resolve or recognize | net472; the answer is not exact |

A declared target is what remains after all property assignments: a target that a later assignment
replaces or a false condition excludes does not count, and `TargetFrameworks` does not count when
`TargetFramework` is also set.

Projects on the net472 set keep the latest C# language version, as before. Projects on a newer
framework use their own `LangVersion`, or the SDK default for that framework. `ImplicitUsings` and
`Using` items become a generated source file, which never appears as a result location. The Web SDK,
`FrameworkReference`, `UseWPF` and `UseWindowsForms` add the ASP.NET Core and Windows Desktop
packs; a project that uses only WPF or only Windows Forms receives only that part of the desktop
pack. A package assembly that the framework also ships is used only when its version is higher.
Reference packs come from the installed .NET SDKs, then from the NuGet cache.

Phoenix reads these values from the project file and from the nearest `Directory.Build.props` and
`Directory.Build.targets`. It does not follow other imports. `$(OS)` has the value of the machine
that Phoenix runs on. A value that depends on a condition or
import Phoenix cannot decide is unproven: navigation still answers, with `indexed` confidence and
`partialReason: project_model_unproven`. An unproven project weakens an answer only when it was
searched and its code can reach the symbol; it cannot weaken an answer about a private member of
another project. `coverage.unprovenCompilerInputs` groups the unproven projects by cause:

| Cause | Meaning |
|---|---|
| `target_framework_unresolved` | The target framework, or the choice between targets with different reference assemblies, depends on something Phoenix does not evaluate |
| `target_framework_unsupported` | Phoenix has no reference assemblies for this kind of target, or the project sets its framework or platform with properties other than `TargetFramework` and `TargetFrameworks`, such as `TargetPlatformIdentifier` |
| `framework_references_unavailable` | The reference pack is not installed; install the SDK or restore the project, then restart Phoenix |
| `framework_reference_unresolved` | A shared framework reference is unknown or undecided, or a dependency uses one that the project itself does not have |
| `project_sdk_unsupported` | The project uses an SDK whose defaults Phoenix does not know |
| `project_import_unevaluated` | An import that Phoenix does not follow can change the inputs |
| `language_version_unresolved` | `LangVersion` is unknown or undecided |
| `global_usings_unresolved` | `ImplicitUsings` or `Using` items are undecided |
| `dependency_target_framework_incompatible` | A dependency is compiled for a newer framework than its consumer |
| `project_reference_cycle` | The references of the project form a cycle, so Phoenix compiles it without one of them |
| `dependency_inputs_unproven` | The project itself is sound, but it uses types from a loaded project that is not, directly or through other projects |

Some gaps have no cause yet:

- Packages that Phoenix does not resolve, transitive ones included.
- Preprocessor symbols. Phoenix parses C# without any, so code inside `#if` is read as if no symbol
  were defined.
- What a project file does to stop references from being passed on: `PrivateAssets`,
  `ExcludeAssets`, `IncludeAssets`, `ReferenceOutputAssembly` and `DisableTransitiveProjectReferences`.
  Phoenix then compiles the project against more projects than its build does.
- Sources that a project takes from an imported `.projitems` file, a `Directory.Build` file or a
  generator. Uses in them are missing from the answer. If a project has no other source, a search
  does not even consider it as a consumer.
- References to projects that are not in the index, such as Visual Basic projects or projects outside
  the workspace. Phoenix compiles the consumer without them.
- A use that the compiler cannot bind to anything, and a target-typed `new(...)` for which it cannot
  choose a constructor. They are missing from the answer.
- Public members in a friend assembly that Phoenix does not know or that only some builds have. A use
  is missing when the code reaches the member through an internal one, and a call that such a build
  binds to an internal overload is reported for a public one. Only answers about internal symbols say
  that a friend may be missing.
- A friend assembly that a build file outside the project file and its nearest `Directory.Build` files
  takes back. Phoenix still gives it access.
- What a target does to the source files that the compiler gets. Phoenix reads targets, but it does not
  run them.
- Friend assemblies that an SDK or a package names, and friends whose own `AssemblyName` is not a
  literal in the project file. Phoenix knows such a project by its file name, so the grant does not
  match.
- Projects that name a type only through an alias declared in a `Using` item, and projects that
  create a class or struct only with `new(...)`. A search for the type does not consider them. A
  search for a constructor does, but an implicit or a primary constructor cannot be searched for.
- On the net472 set, what an unread import or an unknown SDK could change: it could add usings or
  replace a target framework that was assigned before the import. Only undecidable declarations in
  the files that Phoenix reads are reported there. The strict rule would leave no exact answer in a
  repository that takes its build from an external SDK, such as Roslyn.

## Which projects a C# project is compiled against (v0.12.116)

A search loads the projects that can use the symbol together with everything that those projects
reference, directly or through others. Without the last part, a call through a type that comes from
a missing project does not bind, and the answer would lack it without a sign.

Each project is compiled against the projects that its own build gives it:

| Project file | Is compiled against |
|---|---|
| Legacy | What it references itself |
| SDK-style | What it references itself, and what its project references pass on |

A project passes on its project references. It does not pass on a project whose output it references
as an assembly (`Reference` with a `HintPath`). Project files with the same assembly name share one
compilation, so their references are merged. If the merged references form a cycle, Phoenix leaves
out the reference that closes it; the choice depends only on the projects that form the cycle. A
use that binds only through that reference is missing from the answer, so the project appears in
`coverage.unprovenCompilerInputs` with the cause `project_reference_cycle`.

Phoenix does not load a project for which the index has no source. The project may only collect
references, but its source may also come from an imported `.projitems` file, a `Directory.Build`
file or a generator, and Phoenix cannot tell. If a project that the search loads depends on it, it
appears in `coverage.failedProjects` with the cause `csharp_semantic_source_not_indexed`, and the
answer is not exact. It still passes its references on, and a consumer that references its built
assembly keeps that assembly.

Without one of its dependencies, a project can bind a call to another overload than its real build
does. If a counted use is in such a project, `references` does not call the total a lower bound.

The result does not depend on what earlier calls loaded, and a project whose references are already
right keeps its compilation.

The projects that can use a symbol are those that reach the project that declares it. This also holds
when the question comes from a use in another project.

Most uses write the name of the symbol, so a search loads only those of these projects whose text
contains it. Since v0.12.117, `references` and `callers` do not rely on the name in two cases.

If only its own assembly can use the symbol, such as a private method, they search the declaring
project alone, wherever else the name occurs. This does not apply if another project compiles the
same source file, because that project has the symbol too.

Some members can be used without their name: constructors (`new(1)`), indexers, operators and
conversions, and the methods that a language construct calls, such as `Add`, `GetEnumerator`,
`Dispose`, `GetAwaiter` or `Deconstruct`. For these, they search every project that can use the
member:

- The projects that reach the project that declares the member, or one that declares a member that it
  implements or overrides. Code that knows only the interface can still call the member. An interface
  that only a derived type names counts too, as in `class Store : Base, IStore`. `references` shows
  the calls through the interface. `callers` does not, because they name another member; ask for the
  callers of the interface member. Known gap in `references`: if `Store` and `Base` are compiled for
  different frameworks, the compiler search does not see that `Base.Put(int)` implements
  `IStore.Put(int)`, because `int` is in another assembly. The answer then lacks the calls through
  `IStore`, but is still exact.
- For a constructor, a project in another language counts only if its text names the type. Only C# can
  leave the name out.

If one of these projects cannot be searched, the answer is not exact. The text search still decides
which projects come first when `maxProjects` limits them.

A project whose text names the symbol, but that does not reach its declaration, is not searched.
`references` and `callers` then report `out_of_graph_candidates`, because Phoenix may not know a
reference of that project.

The workspace keeps the projects of earlier calls, but a search reads only the projects that its own
call requested. Only those were compared with the index, so a use in any other project may no longer
exist.

The compiler can find a site without choosing one symbol for it, for example when an argument is
`dynamic` or an overload does not match. Phoenix counts such a site, but the answer has `indexed`
confidence and `partialReason: unresolved_reference_sites`.

## Async failure boundaries (v0.12.111)

Git HEAD and recovery timer entrypoints contain exceptions, including calls from GitWatcher.
Diagnostic sink failures are isolated separately so logging cannot prevent queue publication.
An operational callback failure emits code-only telemetry/IPC and increments a process-local failure
generation. Since v0.12.112, server logs retain full exception details through a guarded formatter/sink.
HEAD snapshot-read exceptions use the existing five-retry, two-second budget, before any tuple or
request publication; failures of operations with an unknown outcome are not retried.
Failure generations are latched inside the observation gate, but diagnostic callbacks execute
outside it. A successful read queues recovery even for unchanged HEAD while uncertainty is pending.
It does not kill/restart the pump, write SQLite from a timer, or
claim that recovery completed. A readable writer is stale until a later admitted request completes
a full sweep. That request widens even an empty/targeted batch, captures the failure generation,
and acknowledges only that generation after successful convergence; a concurrent newer failure
remains outstanding. Startup and post-rebuild convergence use the same pump. Existing incomplete
reasons take precedence. Followers see persisted state, not this local uncertainty (like pending
writer queues); this overlay does not change stored output or schema 43.

`refresh_callback_failed` is an authority-loss freshness reason: exact confidence becomes indexed,
including F# confidence classification. `refresh_index` can recover it, unlike terminal
`refresh_worker_failed`. Failure during a targeted request cannot be cleared by that already-running
request; the next request must sweep. No indefinite-hang detection is claimed.

Daemon session accounting encloses setup, registration, RunAsync, unregistration and asynchronous
disposal. Cleanup faults cannot skip counter release or permanently prevent idle retirement.
Unexpected session faults are observed and safely logged with the local session ID; requested
cancellation and transport disconnects from RunAsync stay quiet. Setup/disposal I/O errors are not
classified as ordinary peer disconnects. Telemetry diagnostic failures cannot escape Emit or kill
the consumer from an ordinary file-error handler; terminal consumer exit seals admission.

## Solution layout

```
PhoenixCodeNav.sln
├── src/CodeNav.Core/          # all the engine: discovery, index, semantic layer
│   ├── Discovery/             # WorkspaceScanner, ProjectFileParser (legacy+SDK csproj), SolutionParser (.sln/.slnx/.slnf)
│   ├── Indexing/              # IndexStore (SQLite schema/writes), IndexQueries (reads), IndexBuilder (build pipeline),
│   │                          #   SyntaxIndexer (Roslyn parse), DeltaRefresher (incremental), WorkspaceWatcher (FSW),
│   │                          #   IndexManager (lifecycle), CompileItemResolver, FileClassifier
│   ├── Semantic/              # SemanticWorkspace (AdhocWorkspace, lazy clusters, LRU),
│   │                          #   SemanticService(+.Graph) (definition/references/impls/callers/callees/hierarchy),
│   │                          #   ReferenceAssemblyLocator
│   └── WorkspacePaths.cs      # path-containment + reparse-point safety
├── src/CodeNav.FSharp/        # isolated, pinned FCS syntax-declaration/semantic adapter
├── src/CodeNav.Mcp/           # the server, published as PhoenixCodeNav.Mcp.exe
│   ├── Program.cs             # host + stdio transport; starts indexing in the background
│   ├── NavigationTools*.cs             # 27 MCP tools across partial-class files
│   └── Responses.cs          # JSON policy, response budgets, the Meta envelope
├── src/CodeNav.WorkspaceGen/  # deterministic generator for workspaces with thousands of projects
├── src/CodeNav.Bench/         # cold-build + warm-query benchmarks vs the latency targets
├── tests/CodeNav.Tests/       # fast unit and contract checks
├── tests/CodeNav.IndexTests/  # index/semantic behavior; shared immutable functional index
├── tests/CodeNav.GitTests/    # isolated repositories, worktrees, diffs, and Git safety
├── tests/CodeNav.WatcherTests/ # isolated watcher timing checks
└── tests/CodeNav.LifecycleTests/ # writer leases, publication, and process lifecycle
```

The functional index collection builds its standard generated workspace once and reuses it
for read-only behavior checks. Tests that mutate files, SQLite state, Git repositories, or
watchers keep exclusive workspaces and writer ownership.

`CodeNav.Core` has no dependency on the MCP SDK — it is a plain library that could back a
different front end. `CodeNav.Mcp` is a thin protocol/shaping layer over it.

### Core distribution and API compatibility

Phoenix is delivered as one product, used through MCP or the CLI. `CodeNav.Core` and
its `CodeNav.FSharp` compiler adapter are internal implementation libraries, not
separately distributed NuGet packages; both projects declare `IsPackable=false`.
This does not remove either library from Phoenix or change its use through project
references. The operations portal remains a companion application.

`WorktreeIndexer.Ensure` now requires an explicit `ProjectModelMode` before its `log`
argument. Direct callers must migrate from
`Ensure(mainRoot, mainDbPath, worktreePath, mode, log)` to
`Ensure(mainRoot, mainDbPath, worktreePath, mode, manager.SelectedFSharpProjectModel, log)`
and recompile against the updated Core assembly. Removing the five-argument overload is a
source- and binary-breaking CLR API change; it does not change the MCP tool contract.
The supplied model must be the owning index manager's captured selection. The old overload
is not retained because resolving the process environment again could choose a different
model when publishing a sibling index.

## The four navigation layers

### F# project models

F# now defaults to the same simple raw-project construction used for C#:
`SimpleProjectModelBuilder`. No environment setting is needed. Roslyn and FCS remain
separate compiler adapters; F# retains authored Compile order, explicit .fsi signatures
and literal parser options. Imports and build conditions are not evaluated by this model.
Glob/default expansions use sorted paths; default F# items contain .fs, not implicit .fsi.
Literal includes, globs, excludes and removes use the host filesystem's case policy.

To use the previous advanced implementation, set `PHOENIX_FSHARP_PROJECT_MODEL=evaluated`
in the MCP launch environment **before starting the workspace daemon**. Proxy/bootstrap
children inherit it; an already-running daemon must be restarted. Unset the variable or use
`simple` to return to the default. The manager captures this selection once, and semantic
services inherit it unless explicitly overridden. `server_capabilities.semantic.fsharpProjectModel`
reports the selected query model. There is no automatic fallback between builders.
`ProjectModelMode.Simple` / `ProjectModelMode.Evaluated` names the language-neutral
construction choice. Configuration remains F#-scoped; this does not enable evaluated C#.
Composition boundaries resolve the choice once. Internal build, refresh and sibling-worktree
publication require a concrete model argument without a default, including transient retries.

A successful FCS binding can report `exact`, just as Roslyn can with raw C# project inputs.
`fsharp_semantic_simple_project_model`, its package-heuristic provenance and the imported-input
advisory alone no longer force `indexed`. Errors, diagnostics, actual omitted references and
unclassified partial reasons still degrade confidence; their reasons remain visible.
This is compiler binding within the selected model, **not proof of a reproduced build**.
Ignored conditions can over-include sources; imports can supply inputs the model omits.
Your deployment-only imports can work well with this model without establishing that guarantee
for arbitrary projects.

References, callers, callees and implementations expose `totalIsApproximate: true`,
`countScope: "approximate_project_model"` and `coverage.approximateModel: true`, even with
exact binding confidence. They never claim real-workspace/body completeness or a real-build
`totalIsLowerBound`: totals can be too high or too low. `scanIncomplete` separately reports
unfinished scanning **within** the approximate model; retries may find more model results.
Consumer-evaluation counters describe actual projections, not proof of import coverage.

Package lookup reuses the direct global-cache heuristic of C# net472 projects, disclosed by
`fsharp_semantic_simple_package_heuristic`. It may choose a lexically highest cached version
rather than semantic-version order, uses a fixed net472-ish framework preference even for modern
targets, and does not close transitive package dependencies. Missing projects, unsupported-language
project references, unresolved bare references, unreadable HintPath binaries and missing package
assets have distinct `fsharp_simple_*` reasons. Actual HintPath and package copies retain separate
snapshot-provenance reasons. Physical source/binary checks, FCS execution and existing
closure/framework limits remain.

Simple cold builds and delta refreshes do **not** run the advanced F# Exists evaluator.
Schema 42 establishes this stored-input policy through the normal one-time migration rebuild.
Switching to simple discards evaluated Exists facts; switching back prepares them through a full
rediscovery in the existing index writer transaction, including an empty-diff startup. This first
evaluated refresh can be slow and hold the writer longer; startup logs announce the work.
Readiness and facts publish atomically and queries read both from one pinned snapshot.
An evaluated query without prepared facts returns `fsharp_evaluated_inputs_not_ready`:
restart the daemon in evaluated mode and let its startup sweep complete. A service override
does not reconfigure the index writer. Mode toggles do not otherwise require a full index rebuild.
C# composition is unchanged. No monorepo latency measurement or general import-parity claim is made.

The common builder owns bounded XML loading and raw input projection; FCS-specific source
ordering and parse switches are its adapter. One XML document feeds those projections. SDK projects
never read packages.config, and dependent discovery projects only direct project references once
per physical project, without materializing source membership or package inputs. The advanced
entry point is `EvaluatedProjectModelBuilder`, retaining the bounded evaluator rather than
duplicating it. Existing advanced regression fixtures explicitly select Evaluated.

### Layer responsibilities

Agents use the cheapest layer that answers the question, preferring compiler-backed facts
for code identifiers.

1. **Indexed text** — `find_file`, `search_text`, `source_context`, `config_lookup`. SQLite FTS5
   over C#, F#, Markdown, SQL, project, solution, and configuration contents with workspace-aware
   ranking and byte/line offsets. Markdown and SQL are text-only: they do not enter syntax or
   compiler-semantic services. `search_text` applies every caller filter before ranking, grades
   at most 300 matching files, and exposes `filesScanned`, `filesAtLeast`, `partial`, and
   `partialReason:"candidate_file_cap"` when that bound clips coverage. Each graded line is
   `precise` (contains all query tokens as whole tokens) or `partial` (a token-covering lead), so
   a partial-token match is never presented as a full hit. Token and regex hits, plus structured
   `elsewhere`/`didYouMean` samples, carry `orphaned:true` only for `.cs`/`.fs`/`.fsi` files in no
   indexed project's compile set. The field is omitted for compile-owned sources and text-only
   files, including `.fsx`, Markdown, SQL and configuration files. This is additive indexed-model
   evidence, not proof a native build excludes the file: shared/imported compile items and ignored
   conditions remain model limitations. Absence of the flag is not proof the file compiles either.
   Results are never hidden by this annotation; ranking, counts, filters and cursor semantics are
   unchanged, though the added bytes can reduce hits per page. Path-only suggestion lists retain
   their shape.
2. **Syntax (C#)** — `outline`, `search_symbol`, `symbol_at`, `batch_outline`. Roslyn
   *syntax-only* parsing (no compilation) extracts namespaces/types/members with spans,
   signatures, accessibility, partial flags, and generated/test classification. This is the
   token-saver: `outline` before any large-file read, then `source_context` for the spans.
3. **Syntax (F#)** — `search_symbol` over persisted `.fs` / `.fsi` declaration rows and `outline`
    for compile-owned `.fs` and `.fsi`. A pinned, isolated FSharp.Compiler.Service adapter parses
    without type checking; `.fsx` stays text-only. Stored symbol search deterministically composes
    every available owner/TFM parser context, reserves one context per valid compile owner while
    the 64-context budget has capacity, fills the remainder in global ordinal order, and persists exact
    total/processed/truncated counts. `truncatedOwnerProjects` remains the compatibility total for
    owner/file incidences missing at least one context; `unrepresentedOwnerProjects` retained none,
    while `partiallyTruncatedOwnerProjects` retained some but not all, and the two disjoint counts
    sum to the total. These scope aggregates are incidences per affected file rather than distinct
    project identities. The counts sit alongside FCS parse failures and project-option
    unavailable/partial causes, so a hit or miss remains explicitly partial whenever actionable
    context authority is incomplete or contexts were omitted. Ordinary SDK/import limitations remain advisory structured
    coverage rather than making every search partial. Cold build and delta refresh use the same
    context-selection model. Ordinary project changes parse only their old/new owned F# files
    before the SQLite persistence phase; a malformed-project authority transition refreshes global
    coverage, but reparses only files whose effective parser-context set changes.
    An exact same-directory legacy `Project.fsproj` + dual-target `Project.Net.fsproj` ownership
    pair selects the single-target legacy parse context and discloses up to 64 project/TFM parse
    contexts with complete coverage counts. A parse context controls only F# `#if` symbols and
    parser options; it does not select assemblies, builds, reference resolution, or semantic
    workspaces. Without that base owner, a multi-target project selects its first declared TFM and
    marks the result partial.
4. **Semantic** — C# uses lazy Roslyn compilations for `definition`, `references`,
   `implementations`, `callers`, `callees`, and `type_hierarchy`. F# uses a bounded FCS
   type check for position-based `symbol_at` and `definition` through the selected root's
   F# `ProjectReference` closure under the evaluated MSBuild transitivity and bounded child-TFM
   policies, plus `references`, `callers`, and position-only `implementations` across the selected physical
   root, its checked closure, distinct declaring projects, and every proven source-`ProjectReference`
   F# workspace dependent. References return compiler-bound non-definition uses. Callers return
   typed direct, partial, pipeline, computation-expression, first-class, construction, union-case,
   active-pattern, operator, and indirect sites; override positions stay bound to their concrete
   implementation and disclose abstract dispatch slots for a separate query. `callees` is body-local:
   it selects the innermost checked function, member, constructor, object-expression override, or
   module initializer and uses only that root's ProjectReference closure for target identities.
   Implementations
   use FCS entity identity, exact implemented abstract signatures, and typed AssemblyContents to
   return named interface implementers, derived types, exact overrides, and object expressions;
   positions on overrides retarget to their abstract slots with disclosure. Each applicable
   dependent TFM is checked, physical sites are deduplicated across all contexts, and response lists
   are byte-budgeted. Binary, unsupported, failed, or deadline-pending dependents are attributed
   explicitly and make the returned total a workspace lower bound. An F# type-check
   context is exactly one physical `.fsproj` plus one target framework; ambiguous files require
   explicit selection, and the selection never changes or merges ownership/reference graph facts.
   C# regular and conversion operator handles bridge syntax rows to Roslyn with the uncapped
   declaration key, not the display name or capped display signature. Compiler-bound operation
   tree scans enumerate implicit, explicit, checked, stacked, nullable-tuple, and interface-dispatch
   user-defined conversions across the selected dependent closure; supplemental Roslyn APIs cover
   full C# compound-assignment input/output conversions,
   primary-constructor base arguments, `foreach` elements, and deconstruction conversions that
   are not operation-tree children. The corresponding reference
   kinds are `implicitConversion`, `explicitConversion`, and `checkedConversion`, and source-span
   dedup preserves distinct same-line operations. Indexed definition retains the handle-resolved
   operator row; indexed or failed-automatic references fail closed rather than widening by name.
   Operator implementations remain explicitly unsupported, including the meaningful static
   abstract interface subcase. Semantic `definition` and `references` retain the ordinary 64 KiB
   target and remove optional declaration sites first with truthful counts and stable note id
   `semantic.declaration_sites_budget`, but one intrinsically larger identity remains
   complete and carries measured `responseBudget` exception metadata rather than being truncated
   or rejected.

   A project gives other assemblies access to its internal members with `InternalsVisibleTo`. Phoenix
   compiles every project without a key, so it matches these friends by their simple name and ignores
   the keys. It takes the names from the project file, from its nearest `Directory.Build` files and
   from the source.

   Only a grant that every build has is applied. A grant can also depend on the configuration, the
   target framework or an `#if` that is not active, a target can take it back, and an item of a project
   without an SDK needs a build file that writes the attribute. With such a grant, the friend could bind
   to an internal overload where the build that Phoenix models uses a public one. Phoenix therefore
   treats the friend as unproven.

   A friend can also stay unknown: when the name cannot be computed, as in `Include="@(Partner)"`, when
   a target names it or a build file writes the attribute in another way, or when the project imports a
   file that Phoenix does not read and another `.props` or `.targets` file in the workspace contains a
   grant. The last rule also applies to a project file of the same name
   in another directory, because Phoenix does not read its `Directory.Build` files.

   A use in an unknown or unproven friend does not bind, so nothing in the results shows that it is
   missing. For an internal symbol, the projects that were searched therefore decide, not those with
   results: if one of them is not a known friend, the answer is `project_model_unproven`.
   `type_hierarchy` answers the same when the compiler denies access to a base type.

`open_operations_portal` is an explicit operational tool outside the navigation layers. It starts
or reuses the separately packaged, loopback-only, read-only portal for the current workspace and
returns its authenticated URL; the agent must show that URL verbatim and the tool never opens a
browser. The companion speaks one bounded private JSON handshake over redirected pipes, so its
output cannot enter the MCP stdout framing. A per-workspace runtime lock and descriptor allow
independent MCP processes to converge on one live portal while stale owner state is recoverable;
reuse requires `/healthz` to echo the descriptor's private session identity and PID. Coordination
state lives below the current user's profile. Unix rejects unsafe writable ancestors and forces
each Phoenix-owned directory to owner-only modes. Every platform rejects reparse-point ancestors;
Windows otherwise relies on inherited current-user profile ACLs. These checks run before lock or
descriptor access. The startup/reuse attempt is bounded to 30 seconds and cleanup
terminates only that newly launched helper/owner attempt. Portal absence or failure has no effect
on index or navigation correctness. The portal does not infer `ready` or freshness from file
presence. It derives the narrower `queryable` presentation only when the current anchored
index-file generation, a connected Phoenix process, and a successful retained operation from that
same process agree. Any observed index stamp change invalidates earlier query evidence; failed
operations, stale processes, and index-only observations remain `unknown`. Workspace
bootstrap data carries the retained operation count independently of the default operation page,
so unchanged polling neither changes the value nor restarts its animation.

Exact path identity is never fuzzy. When `outline` or `source_context` cannot resolve a path, or
the first page of an exact-path `find_file` query is empty, the MCP layer asks `IndexQueries` for
up to three recovery candidates. The query considers only pinned-index paths with the same
basename, ranks them by longest matching path-segment suffix and then preserved prefix, and
returns a byte-budgeted `pathSuggestions` object with `paths`, exact `total`, and observable
`truncated` state. The original result remains a not-found error or empty list; suggestions are
never substituted, never read from the mutable filesystem, and never widen into Git history.

F# `.fs/.fsi/.fsx` content and `.fsproj` ownership/reference graphs are indexed. The syntax index
unions `.fs/.fsi` declaration rows deterministically across at most 64 indexed owning-project and
declared-target-framework parse contexts per file. It reserves one context per valid compile owner
while capacity remains, then fills in global ordinal order. Paired signature/implementation declarations remain
separate rows, linked multi-owner files are stored once, generic arity is retained where syntax
exposes it, and source or project-option refreshes replace affected rows transactionally. Search
filters, generated-file policy, namespace scoping, ownership/orphan disclosure, paging, and indexed
confidence use the same shared contract as C#. Per-file FCS parse coverage records total, processed,
truncated, and failed contexts plus a compatibility total for owners with omitted contexts,
partitioned into owners with no retained context and owners with some but not all retained.
Search scopes sum those owner/file incidences, so one physical project can contribute once for each
affected file; they do not claim a distinct-project census. Bounded `outline` and semantic recovery
lists retain their separate total/returned/truncated contract and do not reuse these stored counts;
affected search scopes report `fsharp_parse_failed` and/or
`fsharp_parse_contexts_truncated`, including partial-context recovery where successful declarations
remain searchable. `.fsx` remains text-only, so script-only scopes fail
closed and mixed scopes disclose the skipped script files.

The C# Roslyn cold-start loader supports the standard unconditional central-package shape without
invoking MSBuild or restore. For a versionless project `PackageReference`, it reads the nearest
applicable `Directory.Packages.props` from the same pinned index snapshot, requires
`ManagePackageVersionsCentrally=true`, and projects one unconditioned simple `PackageVersion` for
that identity. Its version may contain simple `$(Name)` references to local, unconditional root-level
property assignments. Properties are expanded at assignment time in document order, so bounded
chains, reassignment, and self-reassignment through the previous value are supported; the final
property value supplies the later item pass. When a `PackageVersion` consumes a property, evaluation
is bounded to 1,024 central property assignments, 1,024 project property names, 4,096 substitutions,
16 KiB per raw or expanded value, and 256 KiB of aggregate expanded text; literal versions do not pay
those property-table budgets. Undefined or forward-only references, cycles, property functions,
conditioned/non-root assignments, project-side reassignment of a consumed version property, explicit
project imports, applicable `Directory.Build.targets`, and exceeded limits retain the established
unresolved-reference behavior. The central path and indexed hash are part of the targeted
semantic model identity, so an indexed central-property or version change reloads an already-warm
project while unrelated config changes do not. Centrally selected packages resolve only from the
exact global-cache version directory;
missing versions never fall back to the newest installed version, while an existing analyzer-only
or target-incompatible package keeps the established unresolved-reference degradation. Imports, conditions, duplicate
`PackageVersion` declarations, invalid versions, missing authority, and
Windows path ambiguity are not projected and retain established unresolved-reference behavior. A
selected exact version whose cache directory is absent fails with the stable
`csharp_semantic_central_package_asset_unavailable` cause. Direct-version
`PackageReference` and legacy `packages.config` keep their established behavior. This is deliberately
the existing C# direct-package assembly model with central version authority, not the target-specific
transitive `project.assets.json` closure implemented for F# below.

The FCS semantic adapter consumes one immutable source/project snapshot captured from a pinned index epoch, copies
workspace `HintPath` assemblies and restored package compile assets through verified open handles into request-private snapshots, releases
SQLite before type checking, and bounds source count/bytes, references, concurrency, cache size,
deadline, diagnostics, contexts, and response bytes. In the opt-in evaluated model, the bounded evaluator deliberately accepts only literal
ordered compile items and a bounded evaluation-lite project subset: simple property
assignment/expansion before semantic items, comparisons and boolean/`Exists` conditions, `Choose`, and recursively loaded
literal workspace-local `.props` imports with count/depth/aggregate-byte limits and cycle detection.
`Exists` is distinct from import loading. Since v0.12.94 (evaluated mode only as of schema 42), the index writer runs the same bounded
project evaluator for each indexed F# project/TFM to capture reached concrete file probes, including
literal and supported property-expanded paths. Relative operands use the owning project directory,
also inside imported `.props`/`.targets` (not the directory containing the imported document).
This includes `Exists('Web.config')`: a genuinely missing file is
`false`, not an evaluation error. The existing anchored, no-follow metadata classifier observes
only these referenced paths, without reading their contents. Excluded or non-indexed kinds, links,
non-regular files, and unavailable observations remain unknown. Project/import edits rediscover
project probes through indexed authority in the writer transaction. Every refresh recaptures retained
targets so native aliases cannot evade invalidation through a differently spelled watcher event;
changed facts reevaluate their owning projects to discover newly reachable branches. Ordinary
source edits do not enumerate the files table for probe discovery. This is not a workspace-wide filesystem scan. Queries consume
the pinned snapshot and never read the live filesystem. Computed paths without a captured fact can
still prove presence from an indexed file row, but a missing row alone never proves absence.
The established `.props` import resolver remains a deliberate compatibility exception: it decides
presence and absence from indexed import content under its existing budgets, so its missing-row
result retains the index's excluded/no-follow blind spot. Every decided normalized path participates
in the FCS fingerprint. The
probe set needs no separate cap: existing condition/expression budgets transitively bound it, and a
decision that cannot enter the identity is incomplete. Import traversal remains restricted to the
documented `.props`/`.targets` authority. This deliberate behavior extension invalidates the earlier
byte-identical extraction parity baseline. Schema v32 persists owning-project-to-probe dependencies and
their nullable presence state in `msbuild_exists_inputs`, requiring an index rebuild. Existing
numeric limits are unchanged.
Unique imported files, active import occurrences, condition depth, and evaluator nesting are bounded
separately. Only the conventional self-default property idiom may treat an unset property as empty.
Since v0.12.95, a property's own empty-equality guard can be combined with `And`, `Or`, `!`, and
parentheses, including a target-framework guard. Every occurrence of that self property must be
an exact equality operand against an empty quoted scalar (either operand order and quote style).
Literal whitespace is not empty. Existing complete or incomplete property values remain authoritative;
other unresolved ambient/global inputs still fail closed, including in short-circuited branches
because property expansion precedes boolean evaluation. Group-level conditions receive no self exemption.
Schema v33 forces a rebuild because these newly accepted conditions can expose additional persisted
`Exists` probes; no numeric limit changes accompany this extension.
Since v0.12.97, F# semantic evaluation starts with an analysis context of `Configuration=Debug`
and `Platform=AnyCPU`, available before every import, including `Directory.Build.props` and
`Directory.Packages.props`. This replaces v0.12.96's late SDK-default timing: Phoenix deliberately
selects an initial analysis context rather than emulating an unconfigured MSBuild invocation.
These are mutable Phoenix defaults, not detected IDE state or immutable command-line global
properties. Ordinary project/import assignments can replace them, including explicit empty or
incomplete values. A self-empty guard does not replace an already populated default, including
inside early imports. Only the caller-selected `TargetFramework` remains immutable; other
unresolved properties still fail closed.
Every such evaluation discloses `fsharp_semantic_default_context_assumed` through `partialReason`,
even if the initial values are unused or later overwritten. This records the starting context,
not a claim that a particular condition consumed a default. Semantic confidence can remain exact
within that disclosed context; it does not claim agreement with the user's actual build context.
No caller configuration/platform override is exposed yet, and these defaults do not themselves
add `DEBUG`/`TRACE` constants or set `PlatformTarget`. Schema v35 rebuilds the index to re-harvest
`Exists` dependencies under the same defaults used by semantic queries; numeric limits are unchanged.
Since v0.12.99, a shared Core SDK-context reader derives `UsingMicrosoftNETSdk=true` and
`UsingNETSdkDefaults=true` from the admitted single literal root `Sdk="Microsoft.NET.Sdk"`
declaration (trimmed, case-insensitive). F# seeds both properties before `Directory.Build.props`,
`Directory.Packages.props`, and the project body, matching the flags' placement in `Sdk.props`
before `Microsoft.Common.props`. These are SDK-derived values, not universal analysis defaults:
neither a `.csproj`/`.fsproj` suffix nor a target framework confers SDK authority. Ordinary later
assignments remain authoritative, including false, empty, and incomplete values. The existing
`fsharp_semantic_sdk_implicit_authority` disclosure still records the bounded SDK model.
C# consumes the same context only within its already admitted unconditional CPM scalar-property
expansion; this does not admit new conditioned or imported C# inputs. Because that adapter does
not evaluate early `Directory.Build.props`, indexed Directory.Build authority withholds its implicit
SDK seeds: an unproven SDK-dependent version stays unresolved, while literal versions and explicit
central assignments remain supported. The existing separate late-targets guard still rejects
property-dependent versions under late authority. F# evaluates early imports and retains their
actual overrides. A root SDK plus a child `Sdk` declaration is refused without claiming
`fsharp_semantic_sdk_implicit_authority`, since the combined declaration was not admitted.
SDK-less projects receive
no inferred flags; unknown, derived, version-qualified, child, and explicit-import SDK forms do
not gain new support. Schema v37 rebuilds persisted F# `Exists` dependencies because SDK-conditioned
probes are now reachable during indexing as well as queries. Existing numeric limits are unchanged.
Since v0.12.100, both language adapters derive the reserved `MSBuildProjectExtension` from the
root project path, independently of SDK admission: `.fsproj` for an F# project, `.csproj` for a
C# project. Imported `.props` or `.targets` files keep that project value, not their own extension.
F# makes it available before early imports; C# uses it within its existing CPM scalar authority,
including under early Directory.Build authority because the value is reserved, not overridable.
An admitted assignment to this reserved property fails closed (F# `fsharp_semantic_property_unsupported`,
C# unresolved-reference fallback). A missing project path confers no guessed extension, and this
does not infer SDK flags. The original extension-only boundary is expanded below in v0.12.102.
Schema v38 rebuilds extension-dependent persisted F# `Exists` probes; cold and delta capture use
the same root context as semantic queries.
Since v0.12.101, a shared bounded condition proof prevents permanently inactive semantic items
from starting the F# ordering guard. For example, a shared props group guarded by
`'$(MSBuildProjectExtension)' == '.csproj' And '$(IsNet8OrGreater)' == 'true'` cannot contribute
items to an `.fsproj`, regardless of later changes to `IsNet8OrGreater`. After ordinary condition
evaluation succeeds with false, F# applies the proof to skipped item groups and individual items.
The existing skipped-Choose callback also uses it defensively, but MSBuild rejects a `Condition`
attribute on `Choose`; this is not an advertised valid-project shape. Completed Choose scheduling
and potentially live items retain their conservative guards. This does not provide general
property-before-item evaluation.
The proof uses the existing quote-aware raw boolean grammar (`And`, `Or`, `!`, parentheses)
and three-valued reasoning: only proven false suppresses the guard. Its leaves admit literal
booleans and equality/inequality between literals or single complete invariant properties.
The invariant predicate admits only complete reserved root-project values (originally
`MSBuildProjectExtension`); soundness depends on refusing assignments to those values.
Document-relative reserved values are not globally invariant and never enter this proof.
Mutable properties, including SDK flags, and unsupported proof atoms remain unknown. Values are
compared as scalars, never reparsed as condition syntax; the proof performs no intrinsic expansion
or `Exists` probes. Ordinary condition evaluation shares that raw grammar and expands scalar
operands (including quoted comparisons, booleans, admitted string functions and `Exists` paths)
without letting their values introduce operators or delimiters. Whole-condition expansion
admission, completeness and size checks still run even for skipped operands; an arbitrary
property value containing a boolean expression is not itself condition syntax. C# does not use
this F# ordering guard and this change does not broaden its
existing imported-item/condition evaluation. Schema v39 re-harvests newly reachable persisted F#
`Exists` probes through the same cold/delta evaluator. Existing limits are unchanged.
Since v0.12.102, F# admits `Private` on `ProjectReference` as copy-local-only metadata,
using language-neutral reference-metadata roles in Core. Attribute and child forms do not
change compiler inclusion; copy-local values and conditions need no compiler authority,
while the existing child-metadata shape checks remain. `ReferenceOutputAssembly=false`
still excludes the compiler reference; unsupported compiler-affecting metadata such as
`Aliases` remains refused. C# structural discovery already retains the build edge without
evaluating reference metadata, and its compiler loader keeps that dependency. This is not
a claim that C# now evaluates imported reference metadata or honors every compiler-only
metadata rule. Structural build edges must not be removed for `ReferenceOutputAssembly=false`.
F#-to-C# compiler closure remains a separate unsupported boundary; admitting `Private`
does not authorize substituting a stale last-built C# DLL.

The same release selects an assumed-empty analysis default for an exact `PropertyGroup`
nonempty guard such as `'$(OptionalBuildToolsRoot)' != ''`. An absent user-property entry may
be treated as empty to skip that group, including before the project in early imports.
This is an explicitly selected analysis context, not detected environment or `/p` state.
Normal condition evaluation takes precedence, so complete values (including explicit empty)
and incomplete assignments remain authoritative. The shared expression helper recognizes
only a single property operand compared with empty using `!=` (quoted or unquoted property,
either operand order); concatenation, functions and compound conditions gain no exemption.
Only F# PropertyGroup traversal enables this policy: imports, items and child-property or
reference-metadata conditions retain their existing unknown-property behavior. No assumed
value is inserted into the property bag or used by the invariant-condition proof, and the
item/property ordering guards remain intact. General missing-property expansion is unchanged.
Each consumed assumption adds `fsharp_semantic_optional_property_assumed_empty` to public
`partialReason`; semantic confidence remains `indexed` rather than claiming the user's actual
build configuration. Evaluation never reads process environment for these guards. Schema v40
re-harvests newly reachable `Exists` dependencies under the same cold/delta/query policy,
including those reached after admitting copy-local project metadata and the path context below.
Numeric limits are unchanged.

Since v0.12.103, an exact `Import` guard comparing one absent user property to `true` with
`!=` may select an assumed-empty analysis context, in either operand order. The resolved
imported document must itself contain a direct unconditional `PropertyGroup` assignment of
that property to literal `true`; conditional assignments, nested imports, arbitrary switches
without that assignment, and `== ''` guards gain no exemption. Normal evaluation wins for
assigned values, including empty and incomplete values; known built-ins are never defaulted.
This is not detected SDK, command-line, or environment state: an external assignment can
change the real build's import decision. Public `fsharp_semantic_import_property_assumed_empty`
discloses that limitation with `indexed` confidence. The assumed value never enters the property
bag or the invariant-false proof. The file's actual assignment determines later import guards;
neither duplicate-import suppression nor repeated-import idempotence is assumed.

Since v0.12.104, `PHOENIX_MSBUILD_DIAGNOSTICS=1` enables a separate local diagnostic sidecar
under `.codenav/telemetry/msbuild-<pid>-<run>.jsonl`. The common F# semantic evaluator entry
creates one diagnostic session per project/TFM evaluation, including cold (`index.build`),
delta (`index.refresh`) and query (`semantic.query`) paths; standalone parser calls are
labelled `snapshot`. XML/context refusals before evaluator construction are outside this trace.
The shared scalar evaluator receives the optional session explicitly and never reads diagnostic
environment flags or files itself. C# callers leave that session null and remain unchanged.
Per-evaluation IDs, ordered sequence numbers and paired span IDs distinguish condition attempts
and expansions. Records include exact input/name/self-property strings, found/stored-complete
state, the actual property branch, function completeness, residual property/item/metadata tokens,
marker eligibility/retry and import outcomes. Start records identify the Core build and module.
No property dictionary is dumped; evaluated expressions and individual values are nevertheless
sensitive, unlike privacy-safe telemetry. The portal's `phoenix-*` selection excludes these files.
Writes are opt-in synchronous best-effort appends, serialized within the process with each handle
closed after its record; no background queues, size limits or retention deletion are introduced.
I/O failures do not change evaluation results, but enabled logging can change timing. Disable it
after reproducing the issue. Diagnostic files are neither indexed nor automatically uploaded.
Schema v41 and all evaluation limits/results remain unchanged; this is instrumentation only.

Import relevance discovery still retains every `Import` attribute's property dependencies.
Relevance is distinct from item-phase consumption: successfully admitted live `Compile`,
`Reference`, and `ProjectReference` items freeze their read property names (own attributes,
child metadata, and enclosing item-group conditions). Later writes to those names remain
`fsharp_semantic_evaluation_order_unsupported`; unrelated assignments, including import markers,
may proceed. Directory.Build.targets relevance filtering includes these consumed names, even
when they occur only in child metadata. Item-name matching follows the case-insensitive dispatch.
A property alias is a captured scalar, not a live link to its earlier RHS.
Unknown read syntax, potentially-live skipped items/groups, and semantic `Choose` paths retain
the conservative ordering barrier. This remains a bounded sequential projection, not full
MSBuild property/item evaluation. C# is unchanged. Schema v41 re-harvests the newly reachable
F# `Exists` dependencies with the same cold/delta/query policy; numeric limits are unchanged.

The shared Core path resolver supplies six root-project properties: `MSBuildProjectDirectory`,
`MSBuildProjectDirectoryNoRoot`, `MSBuildProjectFullPath`, `MSBuildProjectFile`,
`MSBuildProjectName`, and `MSBuildProjectExtension`; and six current-document properties:
`MSBuildThisFileDirectory`, `MSBuildThisFileDirectoryNoRoot`, `MSBuildThisFileFullPath`,
`MSBuildThisFile`, `MSBuildThisFileName`, and `MSBuildThisFileExtension`.
Project values remain tied to the owning project throughout imports. Document values use the
lexical document of each expression, including nested imports and return; an assignment captures
the expanded value in its defining document. Both families are reserved against assignment, but
only the root family is eligible for the invariant-false proof. File includes the extension;
Name excludes it. ProjectDirectory has no added trailing separator, ThisFileDirectory has one;
NoRoot removes the host filesystem root, not the workspace root, and is not a portable path.
At a filesystem root, ProjectDirectoryNoRoot is empty while ThisFileDirectoryNoRoot retains
one host separator; the ordinary Directory values both retain the root itself.

Absolute values require captured published workspace-root authority, not CWD or Phoenix's runtime.
Filename components remain available from a known relative project/document path without a root.
Unavailable supported properties and known unprovided MSBuild/toolchain inputs (including
`MSBuildToolsPath`, `MSBuildExtensionsPath`, `MSBuildRuntimeType` and `OS`) never receive the
optional-empty exemption. An admitted explicit assignment to an unprovided non-path property
retains its existing authority; no installed toolset or environment value is guessed.
With path authority, nonempty directory guards evaluate true and contribute their compiler inputs
without the assumed-empty reason. C# consumes the same resolver only within its existing
unconditional CPM projection: central assignments use the indexed Directory.Packages document,
while project-local package metadata uses the project document. Imports, conditions and other
unsupported C# expressions do not gain admission.

Cold capture receives the published root separately from its anchored I/O root; delta and semantic
queries read the publication identity from their pinned metadata. Contained absolute Import,
Compile, ProjectReference, HintPath and Exists paths normalize to workspace-relative identities.
Expansion retains both scalar spelling and path spelling, assembling the latter per fragment:
authored MSBuild backslashes become separators on Unix, while captured native path components
retain literal backslashes. Assignments and helper-item snapshots carry both spellings through
aliases; only path consumers select the path spelling, so scalar comparisons remain unchanged.
Relative Import paths still use the current document directory; relative item and Exists paths
still use the project directory. Outside-workspace paths retain their existing refusals.
Derived identity columns remain relative, including foreign-key item/reference identities;
intentional `meta.workspace_root` and original source snapshots are not subject to that rule.
Moving a workspace still requires an explicit rebuild. After rebuild, root-independent inputs
remain equivalent and root-sensitive conditions legitimately change. Existing index-version and
semantic-input fingerprints invalidate warm models; no property bag is persisted.
Sibling-worktree publication rebinds the logical root and recaptures all F# Exists dependencies
in the same refresh transaction, even for an unchanged commit with no working-tree dirt. This
does not force a source-file sweep: the expanded property/item state is query-time state, while
the root-sensitive persisted projection is the Exists dependency set and its observed presence.

The declared property-function allowlist contains two exact shapes. The path-only
`$([MSBuild]::MakeRelative($(MSBuildProjectDirectory), $(MSBuildThisFileDirectory)))`
shape allows optional matching single or double quotes around either reserved property. It is
evaluated lexically without loading MSBuild: the first operand remains the selected project's
directory, the second tracks the currently evaluated project or imported `.props` document, and
the scalar result preserves current MSBuild behavior: `.` for the same directory, host-native
separators, filesystem path identity, and the directory-valued second operand's trailing separator.
Both operands are canonical workspace-contained identities captured from the pinned index;
parent segments in the relative result are valid and are checked only when a consuming import,
source, reference, or ProjectReference resolves them back against its contained base. Reversed
operands, extra arguments, nested calls, arbitrary properties, and every other property function
retain `fsharp_semantic_property_function_unsupported` rather than being approximated. The scalar
`$(Property.StartsWith('literal'))` uses ordinal, case-sensitive matching after one MSBuild-style
percent-unescape of both the receiver and literal, and returns the native `True`/`False` scalar;
the double-quoted literal form is equivalent, while nested expressions and all other string
methods remain unsupported.
Consumers normalize repeated separators, so repositories that spell an explicit separator after
the property remain compatible with MSBuild releases whose trailing-separator behavior differed;
Phoenix does not detect or host the repository's MSBuild version.
The same projection discovers the nearest indexed ancestor `Directory.Build.props` and
`Directory.Build.targets` independently, evaluates props before the project and targets afterward,
and applies bounded metadata-free reference input lists plus top-level `Reference Include`/`Remove`.
Local chained `.props`/`.targets` files are inspected without executing targets: unrelated target
logic is ignored, but a target or task that can mutate compile/reference/compiler facts remains a
hard boundary.
For central package management, the nearest indexed ancestor `Directory.Packages.props` is evaluated
after `Directory.Build.props` and before the project with the same bounded property/condition/import
machinery. Since v0.12.98, C# and F# use one shared package-item evaluator for `PackageReference`,
`PackageVersion` Include/Update/Remove, and enabled `VersionOverride`. C# retains its unconditional
indexed-XML admission and existing local-property budgets; F# retains bounded import/condition authority.
F# package-only item groups do not start the ordinary semantic-item phase: their group, item and
metadata conditions and expansions run after property evaluation, using final project properties.
Helper `@(ItemList)` expansion instead uses the state at each package item's document position,
including within one ItemGroup and across imports. Immutable helper/error snapshots share unchanged
state without copying every list per package; they contain no property state. The existing conservative
ordering guard still applies to `Choose`, non-package semantic items, and later assignments to properties
consumed by helper items. Unknown or incomplete positional helpers remain unresolved.
Reference Include/Update/Remove operations finish before surviving references consume the final
central-version item set; transient removed references need no version. Global identity collisions
are rejected before this resolution, so a global version cannot heal an ordinary colliding reference.
Unmatched Update/Remove items do not create
references. A `PackageReference` declared in the central file contributes to either language's result,
including when the project has no direct package references. Versionless
`PackageReference` items must resolve through that authority, direct Version metadata is rejected
under CPM, and disabled VersionOverride authority fails closed. Ambiguous Windows host-case matches
and unsupported central constructs remain explicit. Active `ExcludeAssets`, `IncludeAssets`, or
`Aliases` metadata fails closed because the bounded evaluator does not model package compile-asset
filtering or reference aliases.

`GlobalPackageReference` has one fixed, fenced exception to that asset-filtering refusal: with CPM
enabled and `RestoreEnableGlobalPackageReference` not disabled, NuGet projects simple Include/Version
global items after ordinary items with `IncludeAssets=Runtime;Build;Native;contentFiles;Analyzers` and
`PrivateAssets=All`. **Compile is absent from that include mask**; PrivateAssets alone does not remove
this project's compiler references. The shared engine exposes distinct compile and restore projections:
C# consumes the former, while F# validates global identities/versions and a non-compile restored include
mask, but excludes them from compile-asset traversal. Disabled globals are ignored; unknown flags,
duplicate ordinary/global identities, extra global metadata and unsupported versions fail closed.
This does not execute or model package build targets/analyzers. Each declared global retains one item
budget charge; existing numeric limits are unchanged. Schema v36 recaptures persisted F# `Exists`
dependencies reached by the deferred package conditions in both cold build and delta refresh.
An explicit `CODENAV_NET472_REFS` directory is likewise authoritative for net472 compiler metadata:
Phoenix does not fall through to installed targeting packs or package caches when that override is
missing or unusable, and availability remains false unless valid assemblies with the expected
`mscorlib`, `System`, and `System.Core` identities are present. C# semantic coverage reports the
exact selected `frameworkRefsSource` and counts only package DLLs successfully admitted as compiler
metadata in `resolvedPackageDllCount`. When the loaded projects use several frameworks,
`frameworkRefsSources` lists every selected directory.
Since v0.12.90, C# framework-reference admission also requires managed assembly
metadata for every root/facade DLL, matching the F# path. Native targeting-pack helpers
and standalone managed netmodules are not admitted as assembly references; valid
assemblies remain eligible and companion files stay on disk. This filtering happens
once while populating the process-wide framework-reference cache.
Active package identities are matched against the selected target in the project's existing
`obj/project.assets.json`; Phoenix never restores or invokes MSBuild. The assets snapshot must name
the same physical project, selected framework, exact case-insensitive explicit direct package identity set, and evaluated version
constraints, select a package version satisfying each constraint, and must be newer than the
project plus every live evaluated package/build/import authority file whose content must still
match the pinned index snapshot. Well-formed package dependencies marked `autoReferenced: true`
by restore are validated against the selected target but excluded from the explicit identity-set
comparison; they do not become PackageReference closure roots.
Direct versions support one-to-four-part numeric versions with optional prerelease/build labels,
bounded NuGet ranges (including exact `[version]`), and numeric-prefix floating versions from `major.*`
through `major.minor.patch.*`; unsupported shapes fail closed. Central `PackageVersion` authority
remains restricted to simple versions.
Only target packages reachable from the evaluated direct PackageReference roots contribute
transitive `compile` assets. Each reachable package resolves its containing root once beneath
declared package folders that remain inside the workspace or match the explicit `NUGET_PACKAGES`
root exclusively when it is set; when it is absent, the ordinary user-profile global cache remains
supported. Resolution is bounded by the existing dependency/reference/byte budgets and request cancellation,
copied to immutable request-private files, and reverified
after FCS. Missing, stale, mismatched, changed, non-managed, or path-unsafe package inputs fail with
explicit `fsharp_semantic_package_*` causes. Selected-project references use that identical captured
context and post-check binary reverification boundary; sample text comes only from captured root
source strings and never from a live filesystem or index reread. Active F# `ProjectReference`
items are evaluated from the same pinned index snapshot and recursively captured dependency-first.
Exact child-TFM matches always win. Only when exact is absent, a referenced project with exactly one
evaluated `netstandard1.0`–`netstandard2.1` TFM may be selected according to Microsoft's public
[.NET Standard implementation table](https://learn.microsoft.com/dotnet/standard/net-standard).
The .NET Framework 4.6.1 row is treated as compile-applicable to .NET Standard 1.5–2.0, while the
table's footnote recommending .NET Framework 4.7.2 for runtime compatibility remains explicit.
Multi-target children are exact-only. `netstandard2.0` and `netstandard2.1` compile inputs resolve
end to end. A compatible `netstandard1.x` choice is recognized but fails closed because this build
does not materialize the granular auto-referenced `NETStandard.Library` compile closure; it never
substitutes the wider `netstandard2.0` reference pack. The chosen child TFM controls its project
evaluation, package-assets target, framework references, `FSharp.Core`, fingerprint, virtual output,
and FCS arguments. Each FCS project receives in-memory referenced-project options plus a matching
virtual `-r:` output identity; SDK-style projects receive the flat transitive compiler reference set
unless `DisableTransitiveProjectReferences=true`, while legacy-style projects remain direct-only.
Phoenix neither emits nor reads a project DLL. Every physical node is checked once dependency-first;
child diagnostics retain their source provenance and use the existing
`fsharp_semantic_diagnostics_present` confidence downgrade. The closure memoizes
physical path + exact TFM and separately reports returned dependency declarations through
`declarationsFromProjectReferenceClosureCount`; `declarationsOutsideSelectedProjectCount` remains
the count of declarations omitted from the response. It fingerprints
children into parents, applies source, binary, import,
property, and item-list budgets across the aggregate request, and reverifies every captured binary
after the root check. Literal physical Include paths remain authoritative for legacy/`.Net` companion
pairs. Missing or unreadable projects, unsupported metadata, cycles, same-assembly conflicts,
non-F# targets, unavailable TFMs, and incompatible or ambiguous compatibility choices fail closed
with stable causes.
Exact-path opened-handle verification is available on Windows, Linux, and macOS; the macOS
`proc_pidfdinfo` path added in v0.12.56 applies equally to workspace `HintPath` binaries and restored
package assets. A platform verification failure remains fail-closed and produces no semantic result.
Import paths are selected only from canonical paths in the pinned index using the host path policy;
ambiguous Windows case aliases fail closed, and semantic evaluation never walks the mutable live
filesystem to resolve casing.
Known compiler target imports are terminal boundaries. It never runs MSBuild, targets, or tasks and
rejects property functions other than the exact bounded `MakeRelative` path intrinsic and
`Property.StartsWith` scalar shape described above, compiler-item transforms/metadata outside
restored PackageReference
authority, imported compile items, and unsupported conditions
with stable causes. Standard `Microsoft.NET.Sdk` and recognized toolchain implicit authority are
partial, including unobservable build authority above the workspace root; custom/child/qualified SDK
declarations, Directory.Build mutations outside the bounded reference projection, and ordinary
project/import property assignment after semantic items fail closed. Workspace-contained managed `HintPath` snapshots have their original identity
verified after the check; declarations may come from the captured F# project-reference closure while
reference and implementation scans cover proven F# workspace dependents from the same pinned index
snapshot. Because
the persisted structural graph intentionally keeps raw, non-expanding project-file facts, reference
discovery augments it with the bounded F# evaluator for every indexed F# project/TFM and reports
`potentialConsumers`, `potentialConsumersEvaluated`, and `potentialConsumersUnevaluated`. Any
unevaluated potential consumer makes the workspace total an attributed lower bound while preserving
the exact counts of completed groups. A distinct declaring project is counted once, and test-project
or generated-file filters remain explicit in group status and summary prose. F# implementations
match generic instantiations by their generic entity definition and admit implementing classes,
structs, records, unions, and interfaces. Their closed `implementationKind` vocabulary is
`interfaceImplementation`, `derivedType`, `override`, and `objectExpression`; concrete hits rank
before abstract scaffolding, and `likelyImplementation` appears only for one concrete result with
complete, untruncated coverage and exact semantic confidence. Group counts use first-discovery
attribution under request-wide physical-site deduplication; each returned item's `project` remains
its exact compiler owner. Typed expression traversal visits every FCS child form but excludes
quotation bodies with `fsharp_workspace_quotation_bodies_excluded`. Callers reuse the same pinned
workspace discovery, filters, per-context binary reverification, and global site deduplication;
callees never performs a workspace-dependent scan. Bare function values are caller evidence but not
callee invocations, partial applications and pipeline operands are calls, and no interprocedural
function-value flow is inferred. FCS `TraitCall` nodes do not expose one unique compiler target and
therefore emit `fsharp_workspace_trait_calls_unresolved` with incomplete coverage. The closed
`callKind` vocabulary is `directApplication`, `partialApplication`, `pipelineApplication`,
`computationExpression`, `firstClassReference`, `construction`, `unionCaseConstruction`,
`activePattern`, `operator`, and `indirectApplication`. A separate
`keepAssemblyContents=true` checker cache prevents these scans from evicting the cache used by
`symbol_at`, `definition`, and `references`. The host's target-compatible
`FSharp.Core` fallback is always disclosed as partial because it was not selected by evaluated
project authority. C#-targeted F# project references, multi-target compatibility, netstandard1.x
compile-input materialization, and hierarchy still disclose stable
unsupported boundaries. Generic indexed search
is language-neutral for C# and F# `.fs/.fsi`: an `.fsx`-only or other text-only scope is refused,
while a mixed scope reports `unsupported_language_files_skipped`. This keeps
cross-language graph holes visible without fabricating semantics for unsupported F# project shapes.
Exact-name type declarations receive a soft ordering preference over same-named members, but both
remain pageable results. A first-page empty result probes the same name/match semantics without
generated/path/namespace/kind filters: `existsUnfiltered` distinguishes genuine absence from
filter exclusion, `appliedFilters` echoes the active narrowing, and `unfilteredKinds` reports the
declaration kinds hidden by that narrowing.

Structural facts (`project_graph`, `projects_containing`, `dependency_path`,
`repo_overview`) come from the physical project-file and optional solution parse. Composites (`context_pack`, `impact`,
`related_tests`) synthesize the lower layers.

### Confidence model

Every response carries a `confidence`:

- `exact` — compiler-verified by a closed Roslyn project model, or by an F# selected context whose
  disclosed partial reasons preserve authority under the table below.
- `indexed` — trustworthy indexed/syntax evidence, including F# semantic checks whose selected
  context substituted, lost, or removed authority.
- `heuristic` — inferred from naming, base-list text, or project relationships
  (`implementations` fallback, `related_tests`) — leads, not facts.
- degradation flags: `partial` (a deadline/coverage limit was hit), `stale` (index older
  than the working tree), plus `coverage` counts.

F# semantic confidence is exact when the selected context carries only disclosed assumptions or
immutable-evidence provenance; it is indexed when anything was substituted, errored, or removed
from the context. `partial:true` and `partialReason` remain visible independently of that confidence:

| F# semantic partial reason | Confidence | Authority meaning |
| --- | --- | --- |
| `fsharp_semantic_sdk_implicit_authority` | exact | The selected standard SDK supplied disclosed implicit authority. |
| `fsharp_semantic_default_context_assumed` | exact | Evaluation started with Phoenix's mutable Debug/AnyCPU analysis context before imports, not a detected build/IDE context; the reason persists after overrides or unused defaults. |
| `fsharp_semantic_import_property_assumed_empty` | indexed | An absent import marker was assumed empty in the selected analysis context; the imported document sets the marker, but external SDK/global/environment assignments are not detected. |
| `fsharp_semantic_toolchain_implicit_authority` | exact | The selected recognized compiler toolchain supplied disclosed implicit authority. |
| `fsharp_core_reference_defaulted` | exact | The selected context used the expected `FSharp.Core` default without host fallback. |
| `fsharp_binary_references_snapshotted` | exact | Binary inputs were copied and verified as immutable request evidence. |
| `fsharp_package_references_snapshotted` | exact | Evaluated mode records declared restored package references, even when the selected package set has no compile assets; Simple mode records actual cache-heuristic DLL copies. Any selected package compile assets are copied and verified as immutable request evidence. |
| `fsharp_workspace_dependents_not_scanned` | exact | The selected-context result is compiler-exact; this operation-neutral references/implementations/callers token separately discloses that its workspace total is a lower bound. |
| `fsharp_workspace_deadline` | exact | Completely scanned project groups remain compiler-exact, while unvisited dependents make the workspace total a lower bound. |
| `fsharp_workspace_dependent_failed` | exact | A dependent context failed independently; successful groups remain compiler-exact and the failed group is attributed. |
| `fsharp_workspace_dependent_discovery_incomplete` | exact | At least one potential F# consumer could not be evaluated from the pinned snapshot; completed groups remain compiler-exact while the workspace total is a lower bound. |
| `fsharp_workspace_declaring_project_failed` | exact | The selected consumer was checked, but its distinct declaring-project context could not be counted; completed groups remain compiler-exact and the total is a lower bound. |
| `fsharp_workspace_quotation_bodies_excluded` | exact | Quotation bodies were not traversed for implementations or call graphs; completed contexts remain compiler-exact and the total is a lower bound. |
| `fsharp_workspace_trait_calls_unresolved` | exact | FCS exposed a statically resolved trait call without one unique target identity; completed call sites remain compiler-exact while callers/callees coverage is incomplete. |
| `fsharp_workspace_unsupported_boundary` | exact | A non-F# project-reference path was excluded from dependent scanning. |
| `fsharp_workspace_binary_dependents_not_scanned` | exact | An assembly/HintPath-coupled consumer was identified but cannot be proven from source ProjectReference authority. |
| `fsharp_core_reference_host_fallback` | indexed | A host-selected `FSharp.Core` substituted for project authority. |
| `fsharp_semantic_simple_project_model` | exact | Default raw inputs qualify model/count scope, not successful FCS binding. Imports/conditions are not evaluated. |
| `fsharp_semantic_simple_package_heuristic` | exact | The simple model uses the C# direct-package DLL heuristic instead of restored asset authority; package versions, framework selection and transitive inputs may differ from the build. |
| `fsharp_project_options_imported` | exact only with simple-model provenance | Imports/SDK inputs are advisory for raw-model binding; alone this remains indexed. |
| `fsharp_simple_project_reference_missing` | indexed | A direct project reference was absent from the index and omitted. |
| `fsharp_simple_project_reference_language_unsupported` | indexed | A non-F# direct project reference was omitted from the FCS model. |
| `fsharp_simple_bare_reference_unresolved` | indexed | A bare assembly reference was unresolved and omitted. |
| `fsharp_simple_hint_reference_unavailable` | indexed | A HintPath binary could not be captured and was omitted. |
| `fsharp_simple_package_reference_unavailable` | indexed | The cache heuristic found no usable direct package DLL. |
| `fsharp_semantic_diagnostics_present` | indexed | Compiler errors mean the selected context did not close cleanly. |

Successful responses use a closed partial-reason classifier: any unclassified partial reason is
`indexed` until deliberately admitted. Every error envelope is `indexed` regardless of its
partial reasons; this includes bounded `*_limit`, `*_unavailable`, and `*_unresolved` error causes.
Indexed-layer
`fsharp_parse_failed`, `fsharp_parse_contexts_truncated`, and
`fsharp_alternate_parse_contexts` coverage reasons are not copied into semantic results merely to
influence confidence.

The MCP registration boundary wraps every attributed navigation tool without changing its
generated required-field schema. Missing or mistyped arguments are rejected before SDK method
binding as structured `bad_request` tool results naming the tool and field. This avoids the SDK's
generic non-`McpException` failure while keeping required parameters required.
Because this rejection occurs before the navigation-tool instance and workspace health exist, its
minimal documented envelope intentionally omits the ordinary `meta` object.

Transient `implementations` fallback is similarly actionable without changing resource policy:
`cluster_cold_load` and `semantic_timeout` remain machine-readable as `partialReason`, or as
`semanticReason` when a member fallback needs its established policy-specific `partialReason`.
Heuristic confidence is preserved and `retryRecommended`/`retryHint` are added. No automatic
second call or deadline increase is hidden behind those fields.

## The index substrate

**Storage** is SQLite with FTS5 (`IndexStore`). Schema: `files` (path, hash, generated/test
flags, freshness), `file_contents` + an external-content `fts_content` virtual table,
`projects` / `project_refs` / `package_refs` / `compile_items`, `solutions` /
`solution_projects`, `symbols` (kind, name facets, spans, parent links), `type_base_edges`
(syntax-derived direct base name/arity keyed to the derived declaration and deletion file), and `meta`
(index version, timestamps, coverage). The MCP deployment exposes one daemon writer. The Core
library also retains a Windows-only read-only WAL attachment for direct compatibility tests; those
readers use committed snapshots, never open a writer connection, and are not an MCP process mode.
Explicitly live source/Git and compiler-backed semantic evidence may use newer workspace bytes.

**Build** (`IndexBuilder`): scan the tree (excluding `.git`, `bin`, `obj`, `packages`,
`node_modules`, `.vs`, generated files, and symlink/junction targets); parse every `.csproj` and
`.fsproj` directly, independent of solution membership; index `.cs`, `.fs`, `.fsi`, `.fsx`, `.md`,
and `.sql` text, while parsing only `.cs` with Roslyn syntax during indexing. Parsed C# rows cross a
bounded synchronous queue to the single writer, so backpressure cannot strand every parser behind a
ThreadPool-scheduled async continuation. Since v0.12.69, startup and explicit full-build orchestration
plus the cold C# producer run on dedicated long-running execution lanes. Parser concurrency and queue
capacity are unchanged, while lightweight MCP dispatch remains independent of synchronous build
coordination. Since v0.12.39, cold builds schedule C# files by descending
scanned byte size with an ordinal-path tie-breaker, overlapping giant Roslyn parses with ordinary
parse-and-persist work instead of leaving them as final stragglers. Since v0.12.24, that writer
caches raw SQLite statements for every exact symbol-batch size from 1 through 32 and binds by
ordinal, avoiding provider-level
parameter-name lookup and per-execution parameter allocation without changing row or ID semantics;
the same insertion path is used by delta refresh. Since v0.12.35, file ids are also assigned by the
single writer and persisted through cached raw ordinal statements; full C# builds batch exact
groups of up to 32 files, while delta and structural writes use the same one-row statement. Since
v0.12.37, each cold C# wave persists its associated `file_contents` through cached raw ordinal
statements at the same exact width. Since v0.12.38, cold builds defer FTS5 population until every
`file_contents` row is present, then issue one external-content rebuild during the unpublished
finalization transaction; live delta writes still update content and FTS together. Cold builds
create tables, primary keys, and uniqueness constraints first, bulk-load every row, then complete
FTS and construct all nine query-facing secondary indexes before writing the compatible schema
marker. `IndexStore` rejects that marker while either deferred structure remains pending, making
the compatibility boundary an enforced store invariant rather than straight-line builder ordering.
The writer split reports schema, secondary-index groups, project/graph/compile-item SQL,
file/content/FTS statement counts, commits, analysis, and checkpoint costs independently. Since
v0.12.36, supported
Windows/Linux workspace-local full rebuilds perform
that complete load in a pinned private database using MEMORY/OFF journaling while the previous live
WAL database remains queryable. Only final publication closes local reads, marks the destination
`rebuilding`, drains every admitted writer query, pinned review snapshot, and old compatibility-reader handle
under one three-minute deadline shared by the local drain and remaining install retries, and
atomically installs the stage. The anchored stage must match the writer's retained destination
identity before its build and again before installation, so a Linux lexical directory replacement
cannot split publication from the manager's read authority; a fresh no-follow destination open is
also compared with the installed stage identity after installation before reads reopen. Linux maps
`O_DIRECTORY` and `O_NOFOLLOW` through the running architecture ABI, preserving the same anchored
authority on x64 and ARM64. Linux scans
through the retained workspace
handle. Windows scans the lexical path, then relies on the same pre/post-build and post-install
identity checks to refuse publication if that path changes. Both store the original lexical root
only as publication metadata and revalidate it against the workspace ownership lease before
publication. Replacing the whole root therefore fails closed instead of serving the replacement
tree. A
platform/path layout that requires anchoring also fails closed when the anchor cannot be opened;
the destructive compatibility path is reserved for macOS or an index outside the workspace and
first revalidates the acquisition-time workspace identity. A pre-install failure or local-drain
timeout cleans the stage, refreshes cached metadata, schedules a convergence sweep, and returns the
prior publication to `ready` only while workspace authority still matches. Compatible startup
force-rebuilds expose that prior publication through the new writer while the private stage builds;
responses preserve `building` even when that prior publication also carries a freshness-convergence
warning. After a crash, the next elected writer first holds the physical-workspace lease and
destination claim and validates any existing publication's stored workspace ownership. Only then
does it enumerate the retained destination authority and remove exact GUID-named Phoenix stage,
publish-link, and SQLite sidecar artifacts whose complete link set is accounted for. Candidate
discovery is capped at 256 matching names and five seconds before any handles are opened; a refusal
names the exceeded bound and observed candidate count separately from an unsafe-link-set refusal. A
live claimed stage denies successor ownership, foreign publications are retained, and unrelated
names are retained.
F# outline response trees are parsed on demand; the normalized declaration rows used by
`search_symbol` are stored in the shared syntax index.
Solution files are
optional editor inventory: they never select projects or provide build, dependency, ownership,
or symbol-resolution authority. A cold build of a
multi-thousand-project workspace completes in minutes at most; live progress counters
(phase, files, throughput) report the real numbers for any given machine.

**Compile-item ownership**: legacy projects list `<Compile Include>` explicitly (exact,
including linked files). C# SDK projects use longest-dir-prefix approximation for implicit `.cs`;
F# stays ordered/explicit unless the project literally enables default items, whose SDK glob owns
only `.fs` (not unlisted `.fsi` signatures or `.fsx` scripts).

### Project and symbol-resolution authority

Phoenix keeps two project-identity layers, and they are keyed differently on purpose.

The index is keyed by physical project file. Each discovered `.csproj` or `.fsproj` is one row
with its own compile items, language, style (`legacy` or `sdk`), and parsed references. Project
selectors first resolve an exact workspace-relative project-file path. For a bare selector, they
next use either the exact suffixed project filename (when the selector ends in `.csproj` or
`.fsproj`) or the extensionless stem, then `AssemblyName`. Lower-precedence matches are kept in
`shadowedMatches`, and several physical matches return `project_ambiguous` instead of a first-match
guess. A side-by-side legacy `project.csproj` and SDK-style `project.Net.csproj` are therefore two
index rows.

C# semantic compilation and the reference graph are keyed by assembly name. This is deliberate.
A project's assembly name is its literal `<AssemblyName>` property when present, otherwise its
project file name without extension; a `<Reference>` is matched by its `Include` simple name only,
the `HintPath` directory serves solely to classify a binary as external when it points into a
never-indexed location, the `HintPath` file name is never used for matching, and output paths are
never consulted.
`<Reference>` items with a `HintPath` — the multi-staged monorepo idiom, where an early phase builds
assemblies into a common folder and later phases reference the assembly rather than the project —
carry an assembly identity and no referenced project file, and physical-project-keyed alternatives
that were tried failed to bind those consumers to their source project, which truncated
`references` and `impact` answers. Graph edges therefore bind a referenced simple name to the
in-workspace project with that assembly name: a same-language name collision binds to one physical
row deterministically (the first), mixed C#/F# collisions keep one target per language, and a
`HintPath` into a never-indexed directory is external and produces no edge. Solution membership is
editor inventory only, and FTS is never project-identity authority.

At this layer the legacy `project.csproj` / SDK `project.Net.csproj` companion pair is one project,
never two competing ones: exactly two C# rows with one assembly name, one legacy-style and one
SDK-style, where the SDK file is the exact `.Net` companion of the legacy file, are recognized as
the pair and are not a collision. Any other set of same-name physical rows is a name-keyed
collision, and the index rows are never merged. Documentation-comment-ID resolution discloses a
non-pair collision in its owner set through `nameKeyedOwnerCollisionGroups` and the
`documentation_id_name_keyed_owner_collision` note. Other semantic selectors and graph/composite
tools use the same assembly-name-keyed model but do not currently emit that collision coverage;
project selectors continue to expose the physical rows separately. The current architecture does
not create duplicate Roslyn projects per target framework, select projects by output directory, or
merge physical index rows solely because they share an assembly name; any such change requires a
separately justified design backed by a concrete reproducer.

`review_pack` preserves changed `.sln`, `.slnx`, and `.slnf` paths in
`changedProjectFiles` and emits `review.solution_files_changed`, while treating those files as
non-authoritative. Only changed project or build inputs can invalidate exact ownership, move,
or declaration evidence.

Explicit `review_pack` and targeted `refresh_index` path lists share one bounded input grammar:
one to 256 exact workspace-relative paths within a 64 KiB input string, as comma-separated text or
a serialized JSON string array. The JSON form preserves commas inside path strings. Blank, rooted,
traversing, control-character, malformed, and over-limit inputs fail with `bad_request` before
lookup or queueing. A null `refresh_index.paths` alone requests the full sweep; a non-null blank
value is invalid rather than silently widening a targeted request.

After its last workspace-dependent aggregation read, `review_pack` revalidates every bounded live
file digest and safe existence classification it consumed. Contradictory repeated observations
latch the call unstable even when the path later returns to its first state. Git-diff mode then
recaptures the exact patch, typed dirt, link/repository classification, move evidence, and only the
bounded untracked move-candidate bytes it actually hashed. Unreadable, non-regular, oversized, or
cap-excluded candidates stay conservatively uncorrelated rather than hard-failing a stable review.
A mismatch returns `git_worktree_changed` without a partial digest, so one response never combines
evidence from different worktree epochs; explicit-path mode applies the same live-evidence
revalidation without requiring Git.

`review_pack.movedFiles[].match` distinguishes evidence strength. `exact_blob` means the staged or
unstaged C# relocation is byte-identical. A unique untracked worktree candidate whose CRLF bytes
normalize to the stored LF blob is reported as `normalized_blob`; the reverse direction remains
uncorrelated. Normalized evidence is never promoted to byte-exact evidence, exact matches reserve
their targets first, each target is claimed at most once, and ambiguous candidates remain
uncorrelated.

For symbol search, FTS generates and ranks candidates; syntax or compiler evidence decides
identity. `implementations` and `type_hierarchy` select generic declarations by the stored
syntax arity (explicit `arity`, or a `search_symbol` `symbolId`). A bare exact name spanning
multiple arities is refused rather than merging generic and non-generic symbols. FTS text
matches remain candidate evidence only and cannot accept, reject, or merge symbol identities.

Direct C# base-list entries are normalized at syntax-index time into `type_base_edges` using
the right-most simple name and generic arity. Extraction happens before the 400-character
display-signature cap, so long declarations cannot disappear from implementation discovery.
Qualification is deliberately not stored as identity: same-name namespace collisions remain
candidate over-inclusion and are pruned by the compiler-backed verification step. Exact closure
lookups use the table's `(base_name, base_arity, derived_symbol_id)` primary key; incremental
refresh deletes edges by `file_id` in the same transaction as the replaced symbol rows.

## The semantic layer — MSBuild-free, lazy, snapshot-pinned

This is the part designed specifically for net472 enterprise scale.

- **No MSBuild.** `SemanticWorkspace` builds a Roslyn `AdhocWorkspace` by hand from parsed
  csproj facts: documents from live files, reference assemblies of a framework the project
  declares (see [Compiler inputs of C# projects](#compiler-inputs-of-c-projects-v012115)),
  hint-path/NuGet package dlls, and in-cluster project references. The net472 set comes from a
  targeting pack, the NuGet reference-assembly package, or the installed .NET Framework. This avoids `MSBuildWorkspace.OpenSolutionAsync`, which does not scale to a
  few-thousand-project solution.
- **Lazy, FTS-scoped clusters.** A reference query loads the declaring project's dependency
  closure plus every matching FTS-candidate dependent project by default (`maxProjects: 0`).
  A positive value opts into a bound; bounded responses report the total skipped count and a
  size-limited sample. Phoenix has no hidden candidate-project ceiling.
- **One snapshot per operation.** Each op resolves the symbol against, *and* runs
  `SymbolFinder` against, a single pinned `Solution` — so a background reload/eviction can't
  orphan the symbol mid-query (which previously produced empty "exact" results).
- **Dependency-first compilation preparation for references.** Before a `references` search,
  the operation prepares the owner and its graph dependents among the selected scan projects,
  plus their actual Roslyn dependencies, in topological waves. Ready siblings share the loader's
  bounded process-wide project lanes. The exact leased `Solution` is then passed to `SymbolFinder`,
  so its `CompilationTracker` reuses the work; no cross-snapshot compilation cache is introduced.
  Privacy-safe work attribution records the summed slot-held compilation wall, slowest project,
  current wave-barrier floor, and measured weighted dependency critical path. The difference
  between the wave floor and the lane-aware ready-queue floor — the greater of the dependency
  critical path and summed work divided by the lane limit — decides whether a completion-driven
  queue has material headroom; the scheduler itself remains unchanged until field evidence
  establishes that gap.
- **Exact document narrowing for references.** After preparation, eligible name-addressable
  symbols use a conservative candidate-document superset derived from the cached text of that
  same leased `Solution`. This is intentionally not committed FTS: compatibility readers cannot see a
  writer's pending queue and live bytes can move after an index snapshot is pinned. FTS chooses the
  candidate projects; case-exact, identifier-bounded live-text matches choose documents inside the
  leased solution. Global using aliases widen their entire project; documents with C# escapes, numeric
  XML entities, or Unicode format scalars are retained because Roslyn transforms them in token
  `ValueText`; and constructors, instantiable types, operators, accessors, indexers,
  compiler-pattern members, unsupported kinds, or any planning uncertainty silently use
  full-solution `SymbolFinder`. Confidence and candidate project coverage are unchanged; only
  documents inside the already selected solution are narrowed. Since v0.12.21, large
  `SourceText` instances are scanned through pooled bounded windows rather than virtual per-character
  indexing, with exact state carried across windows for escapes, numeric entities, and Unicode
  format scalars. Candidate syntax roots are materialized for alias widening only when raw text
  contains the unordered case-sensitive `global`, `using`, and `=` token spellings; comments and
  strings may conservatively over-admit, while the syntax tree remains the final authority.
- **Persistent Roslyn syntax indexes.** The semantic `AdhocWorkspace` uses a stable synthetic
  solution path and deterministic solution/project/document ids solely as Roslyn cache identity.
  Roslyn can therefore reload checksum-validated `SyntaxTreeIndex` records from its local
  application-data SQLite store after an MCP process restart instead of rebuilding them across
  every project touched by named-type global-alias discovery. The synthetic path is never read,
  solution files remain non-authoritative, and changed bytes or parse options invalidate through
  Roslyn's existing checksums. `SemanticService` and `SemanticWorkspace` accept an explicit
  per-instance `enableRoslynPersistence` constructor option, defaulting to `true`. An opt-out
  leaves only `Solution.FilePath` null; stable IDs and Phoenix index connection pooling are
  unchanged. Ordinary in-process tests opt out to avoid overlapping Unix Roslyn write caches.
  A separate-process product canary retains actual persistence coverage: disk reuse after exit,
  source/preprocessor invalidation, and enabled/disabled semantic parity. A two-project canary
  additionally proves cold misses and fresh-process warm hits for both `SyntaxTreeIndex` and
  `TopLevelSyntaxTreeIndex` before checking exact cross-project reference sites, implementations,
  derived types, and overrides. Its phases run disabled, enabled cold, then enabled warm in
  separate processes over the same fixture. The parent takes the existing process-heavy test
  lease; the 60-second child deadline is unchanged, and timeout diagnostics preserve phase and
  partial stdout/stderr through the shared bounded process teardown. This temporary embedding
  option does not change the daemon default or repair Roslyn's shared Unix cache namespace; see
  [the investigation and repair stages](roslyn-unix-sqlite-write-cache-investigation.md).
- **Pinned long scans.** Candidate enumeration and semantic cluster loading pin one local SQLite
  read epoch. A writer drains its own pinned snapshots before rebuilding. A database-destination
  claim stops new Windows compatibility-reader opens before replacement while already-open bounded operations
  retain their consistent old SQLite handle; no sidecar reader registration is required.
- **Reload keeps identity and retention is byte-governed.** A changed project reloads under its
  *existing* `ProjectId`, and eviction only removes projects nothing loaded references — so
  dependents' references never dangle. Since v0.12.22, the legacy ~160-project proxy is gone:
  process-wide accounted semantic inputs trigger a strict safe-project LRU at 2 GiB and drain
  toward 1.5 GiB, while 2.6/3 GiB managed-heap signals request progressively stronger drains.
  Triggering is process-wide, but each workspace evicts only its own residents; requested,
  referenced, and concurrently active projects are never candidates. Multi-phase semantic
  operations defer the owner load's pressure pass until the scan load has protected its complete
  project set, preserving one Roslyn `Solution` and its document-scope cache across the operation;
  a terminal `finally` completes the deferred pass if resolution, planning, cancellation, or scan
  loading ends early. Each pass iteratively peels dependency layers that become safe after their
  final dependent is selected, rather than waiting for later operations to rediscover them.
  The thresholds are pressure signals with hysteresis, not candidate-project ceilings: if every
  resident is protected, Phoenix stays over target rather than silently reducing exact coverage.
  The runtime-corpus measurement behind these thresholds retained about 636 MiB of accounted input
  at about 903 MiB managed heap (`k ~= 1.42`); the 2 GiB input trigger therefore projects to roughly
  2.8 GiB heap, between the 2.6 GiB soft and 3 GiB hard signals. Soft pressure targets the smaller
  of 1.5 GiB or 75% of current retained input; hard pressure uses the smaller of 1.5 GiB or 50%.
  Any actual eviction creates one new Roslyn `Solution`, so the next operation performs one new
  document-scope scan; no-pressure steady state preserves both solution identity and the cache.

### F# semantic operation attribution

Since v0.12.109 the six F# semantic tools carry a distinct `engine: "fcs"` object at
`timing.semanticColdStart`. Core owns request-local admission and whole snapshot-capture
spans; the F# adapter reports typed setup and combined project/file parse-and-check spans
through an explicit collector. Repeated closure/dependent checks accumulate into the same
request, without a global last-operation value. The frozen integer-millisecond snapshot
includes interrupted spans and cannot be changed by late completion; unentered phases are
omitted. Neither warm calls nor checker reuse are relabeled as cold or cache misses.

The MCP wrapper owns the tool identity and emits one `semanticOp` only after final response
budgeting, using that same snapshot. It distinguishes errors, unresolved `found:false`,
indexed success, exact partial success and exact success without changing confidence or
retry behavior. C# load/query fields are not synthesized. These partial attributions are
not an additive elapsed-time total; traversal, verification and shaping remain outside
the named spans. Field semantics and portal normalization are in
[the telemetry contract](features/telemetry.md#f-semantic-attribution-v012109).

### Semantic cold-start loader: parallel prepare, ordered commit

Before 0.12.9, the C# semantic cold path held one `SemaphoreSlim(1, 1)` for the complete
`EnsureLoadedAsync` operation and loaded projects sequentially in dependency-first order. Source
open/read/decode within one project fanned out to at most eight workers, but the next project could
not begin until the current project had been parsed, captured, wired, and added to the
`AdhocWorkspace`. A concurrent semantic request waited behind that whole batch. This was safe, but
it left independent projects idle on wide dependency graphs and made the gate a cold-start
throughput governor rather than a narrow workspace-mutation lock.

Version 0.12.9 replaces that path with a two-phase loader:

1. **Prepare immutable project inputs with bounded parallelism.** From one planned project set,
   capture each project file and `packages.config`, parse the supported project facts, read and
   decode its source documents, collect framework/package/HintPath metadata candidates, and
   produce a `PreparedSemanticProject`. Preparation may create or reuse immutable metadata
   reference objects, but it does not finalize the project's metadata-reference list.
   `PreparedSemanticProject` retains only caller-independent compiler inputs plus binary
   candidates. The declared references are retained with the resident project;
   operation-specific `ensureReferenceTo` intent remains only on each caller's plan. Commit
   computes the references of the requested projects from those two sources instead of inheriting
   the previous solution's edges, so concurrent searches can share capture without leaking one
   caller's wiring into the next. `ensureReferenceTo` recovers a consumer that reaches the declaring
   project in the graph but whose own reference to it the index does not know. Position-based definition resolution supplies its own operation edge only when the index
   proves one bounded, unambiguous C# declaration project; it does not depend on a prior scan's
   transient edge. Preparation must not read or mutate
   `AdhocWorkspace`, `_loaded`, the LRU counters, or SQLite. The coordinator prefetches project
   rows, file lists, and graph facts from one pinned index snapshot into immutable inputs before
   worker fan-out; after the live-read workers join, it resolves any disk-miss text fallbacks
   through that same snapshot. New and reused `ProjectId` values are assigned before preparation,
   so prepared references name stable ids rather than depending on completion order.
2. **Commit prepared projects deterministically.** Acquire the workspace-mutation gate only after
   preparation completes. Revalidate the planned index epoch/fingerprints, then add the successful
   prepared projects and wire their references, dependencies first. Every loaded project whose
   current references differ from the computed ones is rewired in place; the others keep their
   compilations. A resident consumer that this operation did not request keeps its references and
   regains a declared one when that dependency is reloaded or recovers from an earlier preparation
   failure. Requested consumers get exactly the computed set: newly requested edges are added and
   edges retained from a prior caller are removed, including strict-subset and empty successor
   calls. Only
   after the successfully committed dependencies and cycle-safe wired edges are known does commit
   finalize metadata references: a valid HintPath/assembly candidate is suppressed only when its
   source project edge was actually wired, and is restored if that source edge later cannot be
   wired. If preparation failed for that dependency or the cycle guard rejected the edge, the valid
   binary candidate remains available; preparation must never leave the consumer with neither
   binding merely because it anticipated source substitution. Prefer
   building one immutable `Solution` value and applying it once; publish `_loaded`, fingerprints,
   LRU state, and coverage only after the Roslyn change succeeds. Reload keeps its existing
   `ProjectId`, the cycle guard remains in force, and eviction still cannot remove a project
   referenced by another resident project.

```text
Before:   gate -> load A -> load B -> load C -> publish -> release

Now:      plan -> prepare A --\
             prepare B ----+-> gate -> commit A -> B -> C -> publish -> release
             prepare C --/
```

Planning briefly acquires the mutation gate to snapshot the resident solution generation,
existing/reusable project ids, and LRU state, then releases it before preparation. Project rows,
file lists, graph facts, and fallback text come from one pinned index snapshot. The coordinator
uses batched row/fingerprint/file/edge/authority queries and reserves a conservative aggregate
descriptor charge before materializing those lists, including every ancestor
`Directory.Build.props`/`.targets` candidate path. Immediately before commit it checks the
fingerprint and targeted model identity for every requested project, including warm residents that
did not need preparation. That identity covers the schema/index format plus the paths and hashes of
the nearest applicable Directory.Build authority; an unrelated project refresh does not invalidate
otherwise valid preparation. Commit proceeds only if those facts and the workspace generation
still match. A concurrent relevant commit or index refresh therefore causes bounded re-planning
rather than installing preparation derived from stale workspace state. Independent callers share
an in-flight preparation keyed by project identity, fingerprint, and targeted model identity. One
caller's cancellation does
not cancel work still awaited by another; cancellation of the final waiter retires and cancels the
unpublished preparation.

`EnsureLoadedAsync` returns an operation-scoped `SemanticSolutionLease`, not an unowned `Solution`
snapshot. The lease references every project-owned source/metadata reservation reachable from the
immutable solution and the caller holds it through symbol resolution and the complete
`SymbolFinder`/compilation operation. Reload or LRU eviction drops only the workspace's resident
owner; an old project version and its retired metadata references remain charged while any
preparation, resident project, or active semantic operation can still reach them. Cancellation,
failure, and normal completion dispose the operation lease in `finally`, and only the final owner
releases the underlying reservations. This preserves the same-snapshot invariant even when another
request commits, reloads, or evicts projects concurrently.

Metadata-reference reuse becomes an explicit process-wide single-flight cache rather than the
current gate-confined `Dictionary`. The key is the canonical path plus the observed modification
time and size. Concurrent preparations of the same DLL await one creation and receive the same
immutable `PortableExecutableReference` identity. The cache returns a reference-counted lease,
not an unowned raw entry: replacing a changed stamp retires the old version, but its byte
reservation remains charged until the last prepared, resident, or active-operation lease releases
it. A failed or cancelled creation does not permanently poison the key, and cancellation by one
waiter does not cancel a creation that still has other waiters. Candidate creation may happen
before commit, but the source-over-binary filtering above remains a commit decision. Tests must
cover simultaneous same-DLL preparation, identity sharing, stamp invalidation while the old
reference remains in a resident or actively searched solution, and failure/cancellation followed
by retry.

Preparation uses one process-wide runtime, not one scheduler per request or batch. Bounded
descriptor, project, source-read, and large-file lanes cap concurrent work. Project files and
file/reference sizes produce a conservative whole-project byte estimate for observability and
resource ownership; that estimate is not a completeness gate. Once the semantic planner selects a
candidate project, aggregate byte accounting cannot omit it or turn an otherwise usable solution
into partial coverage. Live file sizes are folded into the estimate immediately before capture,
and the bounded reader still refuses an individual file that grows past its type-specific maximum.
After shared metadata and actual capture sizes are known, pessimistic accounting is reduced to the
retained inputs.

Project and `packages.config` parsing uses a separate descriptor charge based on the pinned and
live structural-file sizes. It is recorded before either file is captured and released before the
whole-project retained-input charge replaces it. Structural-file and source-file reads remain
individually bounded, so malformed growth is rejected at the input boundary rather than by
discarding a candidate because unrelated projects already consume an aggregate allowance.

The same accounting covers owned input bytes retained by in-flight work, prepared results,
metadata leases, resident semantic projects, and active solution generations. Since v0.12.22,
process-wide accounted-input and managed-heap pressure signals drive a strict safe-project LRU;
there is no production resident-count boundary. The managed-heap signals cover Roslyn's internal
allocations, which cannot be measured exactly by input size. Charges remain held while
prepared results wait to commit or re-plan. Shared preparations and metadata leases are charged
once, not once per waiter or project. On commit, source/reference reservations transfer to the
resident project; reload, cancellation, failed preparation, stale-plan discard, safe LRU eviction,
operation-lease disposal, retired-cache lease release, and workspace disposal release their
respective ownership when the final owner is gone.

No worker waits for aggregate byte capacity while holding the workspace-mutation gate. Selected
projects proceed through the process-wide bounded preparation and source-read lanes, whose caps are
not multiplied by the number of requests or projects. Large files use one sequential process lane,
so parallelism cannot multiply the per-file maximum into an unbounded transient working set. The
retention pass never evicts a requested, concurrently active, dependency-protected, or otherwise
unsafe candidate merely to meet a target; when no safe candidate exists it publishes
`no_safe_candidates` and remains above target. Cancellation stops work that has no remaining waiter
and is observed by every worker and pinned-index fallback query. A two-phase operation's terminal
path still completes any pressure pass deferred by its owner load.
Indexed fallback resolution remains part of the preparation phase for timing and cancellation;
it cannot continue invisibly past the caller's deadline. No prepared result becomes visible after
cancellation, a fingerprint or workspace-generation mismatch, or a failed Roslyn apply.

The process-global reference-assembly sets, one for net472 and one for each reference pack in use,
remain bootstrap caches owned by `ReferenceAssemblyLocator`; their constant baseline is outside
incremental semantic-input accounting. HintPath and package candidates, source inputs, prepared results, residents, and active
solution snapshots are accounted and leased by the cold-start runtime.

Failure and honesty policy does not weaken. Unsupported-language projects remain explicit skips;
project capture or preparation failures remain in `FailedProjects`; unloaded references remain
disclosed navigation-grade holes. A successful subset may be committed only when it produces the
same coverage semantics as today's sequential loader. The owning project cannot earn
compiler-backed evidence if its own preparation or required closure fails. Live source capture,
project-resolution authority, exact-first path handling, reload identity, snapshot pinning, and
fail-closed project-model boundaries remain unchanged.

Aggregate semantic input accounting has no failure cause and cannot populate `FailedProjects`.
Real project capture, parse, metadata, model, or Roslyn-apply failures continue through the generic
`project_load_failed` coverage path, with bounded per-project cause samples where a stable concrete
cause exists. This keeps memory estimates observable without allowing an internal estimate to
change the compiler-visible candidate set.

The load telemetry must separate `planMs`, preparation queue/wall time, prepared project count,
effective project concurrency, process-wide accounted/retained-byte high-water marks,
workspace-gate wait, commit/apply time, and committed/failed counts. The existing cold/warm
attribution and aggregate
`projectLoadMs` remain available during migration. This makes a wide-graph preparation bottleneck
distinguishable from Roslyn commit cost or contention with another semantic request.

Since v0.12.23, references telemetry adds two process-wide CPU brackets without changing the
scheduler: one exactly around compilation preparation and one around the complete cluster-load
interval. Both include GC/runtime and concurrent MCP work, so wall time remains the duration
authority and production comparisons use an idle, sweep-settled, single-operation capture.
Cluster-load CPU includes planning through scan-set resolution and stops before compilation
preparation begins, so the brackets are disjoint; an unavailable process counter is omitted
rather than represented as a clean-looking zero.
The `PhoenixCodeNav-Semantic` EventSource brackets owner load, scan load, compilation preparation,
document scoping, and Roslyn finding; its phase markers and the matching `semanticOp` record carry
the same privacy-safe correlation id for EventPipe attribution. Raw processor count and the
preparation lane limit are published together so capacity assumptions stay visible. Marker
scopes are decided at phase start: a trace attached mid-phase does not receive that phase's pair.

The executable regression matrix covers deterministic order and cancellable indexed-text fallback,
reload/`ProjectId` and cycle behavior, distinct concurrent caller wiring (including reciprocal
absence) on one shared preparation, atomic planned-id cleanup after concurrent terminal failures,
   operation-local definition binding through a transitive project-reference shape, sequential
   operation-edge narrowing from a superset to a subset and then to empty without recapture, warm-resident
refresh immediately before another project's commit, unrelated-refresh stability, bounded planning
descriptors including deep Directory.Build ancestor candidates, failed/dependency-recovered/reload
source-over-binary transitions when only the dependency is requested, and cycle-rejected fallback,
simultaneous metadata-cache identity/invalidation/lease-lifetime tests, cancellation before
commit, stale-plan rejection, partial-coverage parity, aggregate-accounting candidate completeness,
eight-project `type_hierarchy`/`implementations` parity on one index epoch, individually bounded
oversize-input rejection, active-search snapshot survival across eviction/reload, concurrent
disjoint-cluster scheduling and reservation-leak tests, and cancellation telemetry after partial
preparation completion. `CodeNav.Bench --semantic` remains the
deployment benchmark;
rollout comparisons should include both wide independent layers and deep dependency chains. Wide
graphs should gain from concurrent preparation; deep chains may still require ordered commit but
can overlap their independent capture work. Warm operations must not regress.

For a C# declaration already resolved by Roslyn, an unsupported-language dependency remains
visible in coverage but does not by itself downgrade the declaration from exact to indexed: an F#
project cannot contain another C# declaration for that symbol. Failed C# loads, incomplete C#
coverage, and unproven project-model authority still downgrade the result.

This implementation changes only C# semantic cluster materialization. Initial indexing already uses
parallel file capture/parsing with a single SQLite writer and is a separate pipeline. Since v0.12.20,
C# declaration extraction traverses nested namespaces and types with an explicit depth-first work
stack rather than recursive calls, so machine-generated nesting remains fully indexed on bounded-stack
parallel workers without changing symbol order or parent links. Since v0.12.46 / schema v21, that
syntax index also persists implicit and explicit C# conversions as `operator` rows with
target-bearing display names, canonical target/parameter declaration identity, modifiers, source
order, and parent links. From schema v22 through v23, a persisted context key was the full SHA-256 digest of
the parent context digest plus each local declaration key, so a rebuilt `idx:` row cannot validate
against an identical-looking declaration from another namespace or containing type. The fixed-size
digest retains complete chained identity without quadratic deep-nesting storage. Since schema v23,
explicit-interface regular operator rows persist private accessibility, matching
Roslyn and preventing syntax/search/review evidence from overstating public API. Schema v24 removes
the per-symbol context digest: v3 handle fingerprints instead bind the existing per-file content
hash to the declaration's deterministic syntax ordinal among declarations on its source line. That
ordinal is projected with the symbol row from existing indexed order, distinguishing same-file twins
without follow-up queries and conservatively invalidating every handle when that file changes without
adding hashing, allocation, or storage to the cold symbol-index path.

Since schema v44 (v0.12.119) the parameters of a C# record are `property` rows with
`modifiers: positional`, because the compiler creates a public property from each of them. The index
reads one file at a time, so it cannot see that a base record or another part of a partial record
already has the property. Semantic resolution decides: asked by name or handle, such a row means the
property that exists. A bare position on the parameter then means the parameter. A line on which the
record starts means the record, and `symbol_at` and `containingSymbol` name the record for every line
of its parameter list. `review_pack` shows the record of a changed parameter, because the constructor
changes with it, and lists the property of a removed parameter in `formerSymbols`. When another part
of the record or a base record still declares a property with that name, the entry has
`danglingStatus: ambiguous_survivor` and `survivingDeclarationPaths`. It keeps `danglingCandidates`,
because the index knows a base record only by its simple name and cannot prove that the property
remains usable. The parameters of a class or struct with a primary constructor are not properties and
have no rows.

A line does not identify a declaration, because several can start on it. A handle therefore takes the
namespace, the containing types and the declaration key along to semantic resolution. The key contains
the parameter types and the explicit interface. The declaration that the index chooses for a name is
selected in the same way; one with the name in another case is chosen only when no other exists. A
name with a line has no such identity, so it gives an `indexed` answer when explicit implementations
of several interfaces match. A column means the symbol that is written there: on the type of a
parameter it is that type, and on a keyword it is the declaration. When a name is given as well and
the column is on something else, the name must fit exactly one declaration of the line.

F# semantic resolution captures one selected physical root plus its F# `ProjectReference` closure
under the evaluated MSBuild transitivity and bounded child-TFM policies behind
one single-slot gate. The pinned SQLite snapshot is released before dependency-first FCS checking;
selected-root definition and callee resolution share the source closure, while references,
implementations, and callers can additionally scan proven F# workspace dependents with explicit
lower-bound coverage when discovery or evaluation is incomplete. Parallel FCS requests and semantic
navigation through C#-targeted `ProjectReference` edges remain outside this design. Exact child-TFM
selection is supported; compatibility fallback from multi-target children and netstandard1.x
compile-input materialization fail closed.

Cold-cluster latency and working set still scale with the selected project budget. Use
`CodeNav.Bench --db <scratch.db> --rebuild --build-only` as the non-destructive cold-index
regression gate against the target repository, and the ordinary query/`--semantic` modes for
deployment sizing. Warm clusters avoid
reloading unchanged projects.

## Freshness — and how git operations are handled

The index is kept live without rebuilding on every keystroke:

- **`IndexManager`** owns the lifecycle. The shared daemon acquires the index writer lease, opens or
  builds in the background (never blocking the MCP handshake), and runs the serialized refresh
  pump. Ordinary MCP relays never open SQLite or instantiate a competing `IndexManager`.
- **`WorkspaceWatcher`** (a `FileSystemWatcher`) debounces working-tree changes (600 ms
  quiet window) into batches. `DeltaRefresher` applies them: re-hash changed C#, F#, Markdown,
  and SQL files, update FTS, re-parse C# symbols, mark deletes, and rebuild compile ownership plus the
  authoritative project graph when a `.csproj` or `.fsproj` changes. Solution changes can update
  non-authoritative editor inventory only.
  Directory-level changes (folder rename/move/delete) escalate to a full detect-all sweep, since
  the OS emits no per-child events for them.
- **Startup sweep.** When an existing index is reopened by the daemon, a detect-all sweep
  reconciles edits made while the server was down.
- Every response reports `indexStatus`, `indexVersion`, and `meta.indexMode`. The two fields answer
  different questions: `index.mode` is the database ownership role (`writer` or `unavailable` for
  served MCP sessions), while `meta.indexMode` is the public runtime topology (`daemon`,
  `standalone`, or `unavailable`). Ordinary launches always report `daemon` once connected. An
  explicit diagnostics-only standalone process reports `standalone` only if it owns the writer
  lease; otherwise it serves a typed unavailable shim. The Core library retains a Windows
  read-only WAL attachment mechanism for direct lifecycle compatibility tests, but `McpApplication`
  never exposes that attachment as a server topology or automatic fallback.
- There is no cross-process reader registry or writer-intent turnstile. The writer still drains its
  own in-process ordinary queries and pinned review snapshots at the final publication boundary.
  The sole writer also holds
  `<index-db>.phoenix-owner`, a fixed-size claim containing its physical workspace identity and a
  `ready`/`rebuilding` state. Internal Windows compatibility readers validate the claim before and after each SQLite
  open. Once the writer publishes `rebuilding`, new opens fail honestly while existing bounded
  handles retain their consistent old database; the already-complete private replacement waits
  only for those handles to drain before atomic install. One three-minute publication budget covers
  the writer's local reader drain plus the remaining OS-handle install retries; a local timeout
  restores the prior publication before its store is released. That budget is above Phoenix's
  longest semantic operation deadline
  (120 seconds). The claim is not a reader registry: compatibility readers never write it or
  register slots. This mechanism is not an advertised MCP launch mode.

### Filesystem notification and refresh serialization

The writer detects workspace edits through a recursive `.NET FileSystemWatcher`. It observes file
and directory names, last-write changes, and size changes; create/change/delete events record one
canonical workspace-relative path, while rename records both the old and new path. A concurrent
set deduplicates paths during a 600 ms quiet window. A directory-level operation, incomplete
directory classification, or watcher-buffer error supersedes the path batch with a detect-all
sweep because the operating system may not emit one event per affected child.

After debounce, the watcher removes the collected paths from its pending set and publishes one
`RefreshRequest` to the `IndexManager` channel. Git reconciliation, explicit refresh requests, and
the post-startup sweep use the same channel. Exactly one refresh pump consumes it, so all SQLite
mutations are serialized and each delta is applied in one transaction. A detect-all sweep still
uses `DeltaRefresher`; it is not a destructive rebuild. Full rebuild is reserved for a missing,
incompatible, corrupt, or explicitly rebuilt index.

Before that pump mutates rows it commits a reader-visible `refresh_sweep_pending` marker. A new
database writes the same marker before its schema-version compatibility barrier, and startup keeps
it through watcher attachment. The marker is cleared only after the serialized post-build/startup
or ordinary refresh transaction succeeds. Thus a writer and any internal Windows compatibility readers report a
queryable-but-stale epoch while convergence is pending; neither can publish `ready` in the gap
between build capture and watcher-backed reconciliation. The manager tracks durable marker
publication separately from its in-memory state: if the marker transaction fails, it refuses the
refresh and every later request retries marker persistence before reading or mutating source rows.
Response metadata advises callers to retry `refresh_index` if that pending state persists; the same
marker also covers ordinary refresh convergence, not only the build/open handoff.

The index writer lease is one named mutex per physical workspace/worktree directory, independent of
the replaceable database file or its configured spelling. Only the process holding that mutex owns
the watcher, queue, build, and refresh pump. Its adjacent destination claim prevents different
workspace identities from sharing one `--index-db`. The Core library can attach an internal
Windows compatibility reader to committed WAL state when the claim proves that its configured
database is the writer's destination; that reader never watches, enqueues, refreshes, rebuilds, or
appears in the normal MCP process model. macOS and Linux Core contenders remain unavailable.
When a database moves with its workspace and its stored lexical root no longer exists, an ordinary
open refuses to infer ownership from temporary unreachability. An explicit full rebuild may rebind
`workspace_root` to the current location under the mutex and claim; an existing different physical
workspace still fails the ownership check.
Each worktree is an independent lock domain. `index_worktree` may make a zero-wait acquisition
attempt for a target worktree while the caller owns its own workspace; it never blocks on that
second mutex, so there is no cross-worktree wait cycle. Once acquired, the one-shot publisher
holds the target destination claim in rebuilding state through the anchored install and rewrites
the staged database's `workspace_root` to the target before publication. A target Phoenix relay
started mid-publication remains unavailable until it can elect or join the target daemon.

### Unavailable source capture and retry contract

Schema 17 and server version 0.12.7 keep these outcomes distinct:

- `Success`: complete bounded bytes from one held regular-file handle.
- `Missing`: the path is authoritatively absent, so an existing row may be deleted.
- `DefinitelyNonRegular`: the leaf is a directory, link/reparse point, device, FIFO, or another
  refused file type; it must never be opened as source evidence.
- `Unavailable`: a regular file could not be captured completely because of a transient open/read,
  sharing, permission, replacement, or length-stability failure.
- `Oversized`: a regular file exceeds the configured source-byte limit; retry cannot repair it.

On Unix, source capture walks from an anchored directory with relative `openat` calls using
read-only, no-follow, non-blocking, close-on-exec, and no-controlling-terminal flags; directory
components also require directory-only opens. Linux resolves its directory/no-follow flag values
from the process architecture rather than assuming the x86 ABI. The leaf must pass regular-file `fstat`, remain under
the byte limit, and produce exactly its measured bytes with no extra byte. Windows uses relative
`NtCreateFile` calls with `FILE_OPEN` semantics, read-data/read-attributes access,
read/write/delete sharing, reparse-point refusal, and a non-directory leaf requirement. These
flags avoid following workspace-controlled links and avoid blocking on special files, but they
cannot eliminate an editor save/rename race.

`Unavailable` and `Oversized` regular sources are refresh failures, not skipped files. `Missing`
and `DefinitelyNonRegular` scan entries are omitted with skipped-input accounting. `DeltaRefresher` throws a
typed failure inside the transaction so every row and commit-metadata change in the complete batch
rolls back while the previously persisted sweep marker remains visible to compatibility readers; the manager
then refines that marker to the specific incomplete-source latch. The single pump retains an
unavailable request ahead of later
refreshes and retries the complete transaction
after short bounded delays (100 ms, 250 ms, then 1 second); it must not sleep while a SQLite
transaction is open. A retry success may publish the rows and commit metadata normally. While
retries are pending, health reports a known incomplete refresh and does not publish `ready`,
advance `indexed_commit`, report worktree `inSync`, or allow semantic coverage to claim
exact/current source evidence.

If the quick retries are exhausted, the writer keeps a stable `refresh_input_unavailable` cause,
persists that latch for read-only compatibility readers, and remains stale until a complete recovery or full
rebuild succeeds. It schedules autonomous detect-all recovery sweeps after 5, 10, 30, and then
capped 60 second delays, with one capture attempt per timer-initiated sweep so a permanently
unreadable source cannot amplify into a tight full-workspace scan loop. A successful sweep clears
the durable latch, cancels the pending timer, and resets the next unavailable episode to 5 seconds;
if row publication succeeds but clearing the durable latch fails, paced recovery remains armed.
The next queued targeted event is also widened to detect-all and retains the short bounded capture
retry ladder. Recovery therefore never relies on the operating system producing a second identical
notification, and no request can clear the incomplete-freshness latch unless its complete sweep
captures the previously unavailable source.

When the failed request carries a Git target, every later recovery request inherits that pending
baseline and re-resolves the current commit plus attached/detached state in one status-aware
`HEAD` snapshot immediately before capture. An unresolvable snapshot
leaves the writer stale, rearms paced recovery, and forces every older queued Git tuple to
revalidate before it can publish; a successful complete sweep publishes rows, `indexed_commit`,
and `indexed_branch` in the same transaction before the durable latch is cleared. Recovery samples
carry a monotonic generation, so a resolved request may clear that latch only when it is at or after
the latest unavailable generation; an older resolved request that was already queued may commit its
internally consistent rows and metadata, but it remains explicitly stale with paced recovery armed.
Because the recovery request is already active when it samples that tuple, it appends the
revalidated request at the channel tail under the observation gate instead of publishing in place.
Any older Git observation already queued therefore commits first, and the recovery snapshot remains
the final baseline until a genuinely newer observation is appended after it. A successful full
rebuild retires every ordered recovery generation sampled for the replaced database before it
installs the replacement; a retired request already queued behind the rebuild completes without
touching rows, Git metadata, or the replacement's convergence marker.
Ordinary Git signals compare both commit and branch identity, so detaching, attaching, or switching
branch names at the same commit still queues an atomic metadata reconcile. Only a resolved detached
snapshot deletes `indexed_branch`; a failed Git invocation cannot impersonate detachment.
The Git watcher is attached before the startup sample, and snapshot acquisition, comparison, and
request publication share one observation gate. Overlapping watcher/retry callbacks therefore
cannot return snapshots in one order and publish them in another. The latest resolved HEAD
observation is tracked independently of published metadata, so an inverse transition is still
queued while an older snapshot waits in the refresh pump. Commit-changing requests resolve their
changed-file scope at execution time against the baseline actually published ahead of them; rapid
A-to-B-to-A movement therefore restores both A's rows and its attachment state.

`Oversized` is persistent rather than transient and receives no rapid retry loop. The failure
identifies the regular source that prevented the atomic batch and propagates bounded partial
coverage through refresh health, compatibility-reader metadata, worktree-index results, and response metadata.
Because capture aborts on the first known-incomplete input, its path count is explicitly a lower
bound rather than a complete workspace total. It cannot advance the Git
baseline or earn `inSync`/exact claims. Strict worktree reconciliation follows the same rule and
does not install a staged database as `created` or `refreshed` when a regular source is unavailable
or oversized. Cold and explicit full builds also fail closed on any scanned regular source they
cannot capture, so a lossy new database is never published as ready. Regression coverage pins
transient failure followed by success, transaction rollback,
retry exhaustion and recovery, oversize behavior, Git-baseline preservation, queued-request
ordering, compatibility-reader propagation (including a specific-latch persistence failure), post-build
publication gating, normal writer refresh, and strict worktree refusal.

### `git checkout <branch>` / `git pull` / `merge` / `rebase`

These are **bulk working-tree mutations** handled by two complementary signals:

- Git rewrites the affected working-tree files, which the watcher sees as ordinary
  create/change/delete events → a (possibly large) delta batch. If enough events arrive at
  once to overflow the FSW buffer, the watcher's overflow handler triggers a full detect-all
  sweep. Directory add/remove on a branch also escalates to a sweep. The startup sweep is a
  final backstop after any restart.
- `GitWatcher` observes repository HEAD changes explicitly. `IndexManager` diffs the stored
  `indexed_commit` against the new HEAD and enqueues that changed-file set through the same
  serialized refresh channel. If Git cannot provide the diff or it exceeds the configured cap,
  the manager enqueues a detect-all sweep. The new commit baseline is recorded only in the same
  successful reconcile that applies the corresponding rows.
- `.git/` itself is excluded, so git's internal churn never pollutes the index.

**So switching branches or pulling *does* converge the index to the new tree** — with two honest
caveats:

1. **Brief staleness window.** During the ~600 ms debounce, watcher-backed responses may report
   `stale` with non-zero `pendingChanges`. The watcher drains those paths when it enqueues the
   serialized request, so the pump can report `refreshing` with `pendingChanges: 0`; Git-triggered
   requests never contribute to that watcher-derived count. State and the incomplete-source fields,
   rather than a zero pending count alone, determine whether current-source evidence is earned.
2. **Git can be unavailable.** An unresolved configured Git executable logs watcher-only degraded
   mode. Unresolved repository metadata can leave Git tracking unattached, while a failed or
   over-cap commit diff falls back to a detect-all reconcile instead of logging watcher-only mode.
   A watcher overflow also escalates to a detect-all sweep; `refresh_index()` remains the manual
   recovery hatch when the reported commit/freshness state is uncertain.

## Shared MCP daemon and per-agent proxies

Phoenix's original deployment put one full stdio MCP process behind every client. Phoenix v0.12.60
replaces that public topology with one **Phoenix daemon per current user and canonical physical
worktree**. The existing executable remains the MCP command configured by Claude, Codex, and other
hosts, but every ordinary invocation is now a small stdio proxy with no flag or environment opt-in:

```text
Claude/Codex --stdio--> Phoenix proxy --named pipe / UDS--> Phoenix daemon
                                                       |-- IndexManager
                                                       |-- WorkspaceWatcher + refresh pump
                                                       |-- SQLite read/write pools
                                                       |-- shared Roslyn workspace
                                                       `-- shared F# semantic service
```

The daemon is the sole ordinary live-index reader and writer. Proxies never load Core indexing or
semantic state and never open SQLite. Cross-worktree seeding is not an ordinary query path: it keeps
the existing destination and file-level claim protocol. `--standalone` is an explicit diagnostic
and isolated-test mode only; it is never selected automatically and refuses to serve unless it
acquires the writer lease. Every daemon startup, endpoint, identity, ownership, workspace, protocol,
or schema failure stays visible through the typed unavailable MCP shim.

### Transport and session contract

Phoenix runs MCP itself over the local transport rather than defining a second request RPC. The MCP
SDK's stream server transport binds one accepted pipe/socket stream to one `McpServer` session;
all sessions receive the same daemon service provider and therefore the same `IndexManager` and
`SemanticService` singletons. Tool registration, JSON schemas, cancellation notifications, progress,
and error envelopes remain single-sourced. CLI discovery and structural argument validation create
the same reflection-backed `McpServerTool` registrations locally; their request-time factories do
not construct `NavigationTools` or touch Core state. Only a validated tool invocation opens an MCP
client on the private daemon stream and writes the returned structured content as one JSON document.
Complete JSON files/stdin are parsed directly from UTF-8 streams; stdin is EOF-framed, and the CLI
does not invent a second input-size limit. Discovery results carry the producing build/schema stamp.
A daemon response that is not the expected structured or single-JSON-text MCP result is an honest
non-retryable `phoenix_tool_result_invalid` exit-1 response, never daemon-unavailable. The CLI never
opens SQLite or selects standalone mode. The proxy owns only stdio/CLI transport
adaptation, discovery, autostart, the pre-MCP handshake, liveness, and reconnect before an MCP
session is initialized.
The short-lived bootstrap severs caller stdout/stderr handle inheritance as well as process-tree
ancestry before it launches the daemon; the daemon receives fresh private startup output streams
and initializes the persistent log before detaching its standard streams. Logging opens and
announces its path on stderr and attempts retention first, or fails open with a diagnostic;
the daemon then detaches its standard streams immediately.
Each accepted stream is dispatched before any session handler runs, so a first client whose MCP
reads and requests keep completing synchronously cannot monopolize the accept loop and starve a
second client's preamble. If a connected endpoint nevertheless fails to answer the bounded preamble,
the proxy reports the retryable `daemon_handshake_timeout` cause rather than a generic proxy failure.

Before the first MCP `initialize` message, the proxy and daemon exchange one bounded preamble. It
contains:

- fixed magic and preamble version;
- `BuildInfo.Version` and `IndexBuilder.SchemaVersion`;
- canonical physical-worktree identity and normalized lexical workspace root;
- current-user identity plus client PID/name;
- requested mode (`connect` or `retire-and-replace`); and
- a random connection nonce echoed by the response.

The wire prefix containing the magic, the preamble-version field, and the framed
`retire-and-replace` request is frozen permanently. Every future daemon version must continue to
parse that prefix even when it cannot parse the remainder of an older or newer ordinary-connect
preamble. Fields after the frozen prefix may evolve under an explicit preamble version. This keeps
graceful retirement available across an otherwise incompatible version distance without allowing a
new proxy to kill a process it could not authenticate.

The preamble is length-prefixed and capped independently of MCP response budgets. Malformed,
truncated, over-limit, rooted/mismatched-workspace, wrong-user, incompatible-protocol, or incompatible-
schema input receives a typed refusal and the stream closes before MCP parsing. A successful
response repeats daemon PID, version, schema, workspace identity, mode, and nonce. This is an
authority handshake, not merely discovery metadata: the proxy never trusts a descriptor without a
successful live exchange.

The stable transport address is derived from current-user identity plus the same canonical physical-
worktree identity used by the ownership lease; it does not contain the Phoenix version. Windows uses
a named pipe. Unix first uses a short identity hash beneath the owner-only
`/tmp/phoenix-codenav-<uid>/` directory so sessions with different `XDG_RUNTIME_DIR` or `TMPDIR`
environments still discover one daemon; environment-specific runtime directories remain availability
fallbacks. During the v0.12.60-to-v0.12.61 address migration, a proxy also probes already-existing,
owner-authorized legacy directories derived from its environment and uses the frozen preamble to
connect or retire an older daemon before electing at the stable address. If an older daemon was
started with an environment the new client cannot reconstruct, startup fails with explicit safe
remediation to close or restart that older session; it never identifies or kills a process by PID.
The socket is never placed beneath a possibly deep worktree because Unix socket paths are
short. A bounded, endpoint-keyed descriptor
beside the pipe/socket startup lock publishes address, PID, version, schema, workspace identity, and
start time for discovery and operations visibility. The descriptor is never written through the
untrusted worktree; on Unix it remains beneath the owner-only runtime directory. It is still only an
untrusted hint, and the live handshake remains authoritative.

### Election, upgrades, and shutdown

The proxy first connects to the stable address. A failed connect does not make the descriptor or its
PID authoritative: the proxy enters the endpoint-keyed startup election and retries the live
authority handshake. A workspace-keyed startup mutex provides single-flight daemon creation: one
proxy launches the daemon, losers wait within a bounded startup deadline and then connect. The daemon
acquires the existing index ownership lease before publishing its endpoint ready; inability to prove
the configured database belongs to this worktree fails closed.
Launch passes through a short-lived bootstrap process before the long-lived daemon is started. The
daemon sends exactly one bounded private ready/refusal frame to the bootstrap, which relays it to the
electing proxy and exits. Standard output exists only as inherited Phoenix-to-Phoenix startup IPC and
is detached as soon as that frame is written; it is not a public command, option, or MCP protocol.
The bootstrap therefore removes the daemon from any one stdio proxy's process tree without hiding an
index-authority refusal behind a generic timeout. If the daemon dies or closes the pipe first, the
proxy reports `daemon_died_before_report` rather than inferring meaning from an exit code.

The electing proxy publishes a bounded advisory refusal beside the startup lock so concurrent
proxies can expose the same exact typed cause instead of launching duplicate doomed daemons. The
record is decisive only while its exact owner PID and process start time remain live and its build,
workspace, database, endpoint, and rebuild intent all match. Stale, corrupt, mismatched, linked, or
foreign records are ignored; a later election clears them before launch and successful readiness
removes them. This is refusal sharing, not durable failure state: once the owner session ends, the
next ordinary launch retries and auto-repairs whenever the local blocker has cleared. The unavailable
shim is intentionally terminal for its one MCP session: repeated tool calls are cheap and return the
same cause; retryable conditions are retried by reconnecting, never by a per-call daemon spawn loop.
Core's local manager error may mention the in-band `refresh_index force:'full'` recovery available to
an already-running server. A daemon that is refused before MCP initialization cannot serve that tool,
so its typed shim instead names the equivalent existing launch-time `--rebuild` action.

Version negotiation replaces versioned endpoint names. The initial compatibility predicate is exact
`BuildInfo.Version` equality **and** exact `IndexBuilder.SchemaVersion` equality. Any difference is
ordered by semantic tool version first and schema version second for the older/newer diagnosis; a
broader compatible range requires a later explicit contract and evidence.

- exactly compatible versions connect normally;
- an older client facing a newer daemon receives a typed `daemon_newer_than_client` response that
  tells the host to restart/update its agent;
- a newer client may request `retire-and-replace`; a compatible older daemon stops accepting new
  sessions, removes its endpoint, drains admitted sessions under the existing operation deadline
  ceiling, then follows the final-shutdown sequence described below and exits. Endpoint
  disappearance alone is not completion: unless another successor generation already owns
  discovery, the newer client must acquire and release a transient lease probe before starting its
  successor;
- if graceful retirement exceeds the bounded drain, the new client reports the typed
  `daemon_takeover_timeout` cause instead of killing an unverified process or serving mixed-version
  results; and
- if the lease probe itself cannot establish whether writer ownership is free, the client reports
  the distinct retryable `daemon_writer_lease_unverifiable` cause rather than claiming that the
  older daemon still holds the lease.

The daemon stays alive for a 15-minute linger after its last client disconnects so normal agent
restarts retain the watcher and semantic estate. Another connection cancels the idle shutdown. A
keep-alive option supports build servers. At final shutdown the daemon stops accepting connections
and removes its endpoint, drains admitted work, then disposes semantic/index services and removes
only its own verified descriptor. Index disposal releases the workspace writer lease after its
owned SQLite resources. If background index work outlives bounded disposal, resource and lease
release is deferred until that work settles; cleanup failure can also retain ownership. Descriptor
removal therefore does not prove that the writer lease is free. A retire-and-replace client performs
the transient lease probe described above; an ordinary successor daemon instead attempts to acquire
its own writer lease during index startup. On every platform, the shared daemon rejects a non-writer
index manager with a typed startup refusal and exits before creating its listener. An initialized
raw-relay MCP session ends if its daemon dies; the proxy does not replace its transport under the
existing protocol session. The MCP host then restarts its stdio proxy; replacement proxies use the
same bounded autostart election, so one starts the successor while peers wait. Negotiation failures
before initialization remain visible through the typed unavailable shim rather than silently opening
the database.
Retirement or shutdown during an in-flight private staged rebuild abandons that GUID-named stage;
the existing verified orphan-scavenging contract reaps it after the successor acquires ownership,
without publishing partial output or deleting another owner's stage.

A fail-closed negotiation refusal must remain visible through MCP. Instead of simply exiting, the
proxy completes an MCP initialize handshake as a bounded unavailable shim: `server_capabilities`
reports `meta.indexMode: "unavailable"` plus the stable refusal id and actionable recovery, and every
other advertised tool returns the same typed unavailable cause. Hosts therefore see messages such as
"daemon is newer; restart/update this agent" or "takeover timed out" rather than an unexplained dead
stdio server.

Since v0.12.100 an eligible pre-relay failure starts a recovery-capable MCP server
named `phoenix-codenav`, with the same tool schemas. Each later tool call can retry
the authority handshake against the existing daemon; concurrent callers share an
in-flight attempt. Recovery never launches or replaces a daemon, repeats `--rebuild`, raises a deadline,
or switches an initialized stdio conversation to a raw stream. The proxy initializes
an upstream MCP client and forwards complete tool parameters/results, progress and
logging notifications, and cancellation. A cancelled waiter does not cancel a peer's
connection attempt; session shutdown cancels and disposes the owned connection.
After recovery, `server_capabilities` comes from the daemon, not a cached failure.
Before recovery, the unavailable manifest already advertises `shared-daemon-session-recovery`
while the session remains eligible. A later terminal refusal withdraws that feature and stops
further connection attempts; terminal shims do not advertise it.
Cached startup failures append advice to retry inside this session only for eligible causes;
the separate close-and-reconnect advice remains available for terminal causes.
When no endpoint responds, recovery rereads an exact live-owner startup report if present;
its typed cause is retained as the owner's last-reported diagnosis, not proof that the original
condition still holds. A successful connection takes precedence over any retained refusal record.
Permanent authority refusals remain unavailable. Lost or unreadable dispatched results are never
replayed and report `daemon_request_outcome_unknown` with `retryable:false`, because
the operation may have executed. Later calls can reconnect. A received JSON-RPC tool rejection
remains a protocol error and retains the connection; an initialization rejection leaves no usable
client and may be retried on a later call. Connection cleanup failures do not replace the
primary unavailable/uncertain result, caller cancellation, or orderly shutdown status;
stream cleanup still runs when client disposal fails. Unexpected non-transport cleanup
faults emit one stderr warning per failure with the operation and exception type only,
never exception messages or paths. The connect diagnostic says the attempt failed and was
observed at shutdown, including a previously completed fault; it does not label the attempt's
failure as a cleanup failure or date the fault to shutdown.
Diagnostic writes are serialized, and a failing stderr sink cannot replace the primary result. Normal raw-relay sessions
still disconnect on transport loss; they never start a second MCP server on consumed
stdio. Relay shutdown cancellation exits successfully; a failed output flush returns the
controlled failure exit code without bypassing copy-task cleanup.
Non-recovery shims retain `phoenix-codenav-unavailable`.

Since v0.12.108 client-facing `retryable` advice is independent of in-session recovery
eligibility. The latter is a local rule derived from the typed cause, including after startup
report/record deserialization; it does not depend on the advice boolean. Local causes
are declared in a typed catalog with an explicit recovery decision; local failure
constructor/factory APIs require a catalog member or a received handshake response. Handshake
refusal factories also require a catalog member; successful session/retirement factories have
fixed statuses, and cause properties cannot be changed by record copies. JSON decoding retains
unknown external causes as terminal; it is not a local failure-emission API. The four-field
serialized failure shape and the frozen handshake JSON are unchanged. Existing transient
startup, connection and older-daemon causes allow recovery; terminal endpoint/response authority,
compatibility and destination refusals, unknown causes, and `daemon_proxy_failed` do not.
The last advises `retryable:true` for a new MCP connection,
but remains a terminal shim in the current session. This does not permit automatic replay of
`daemon_request_outcome_unknown`, which retains `retryable:false`; recovery availability follows
the session state rather than that per-call cause.
The singular `shared-daemon-recovery-cause-policy` feature identifies this policy in both
ordinary and unavailable manifests, including terminal shims. It describes the implementation,
not a promise that this session can reconnect; only `shared-daemon-session-recovery` makes that
conditional promise in the unavailable manifest.
Known runtime-directory preparation failures (`IOException` or `UnauthorizedAccessException`)
report `daemon_runtime_directory_unavailable` with `retryable:false`: repair the path or its
permissions before reconnecting. On Unix the earlier connect-time authority check can instead
report `daemon_endpoint_authority_failed`, also non-retryable. Unclassified proxy failures retain
the generic advice above; the runtime classification is scoped to directory preparation only.
On orderly shutdown, a recovery-capable shim exits 0 if an upstream MCP initialize completed
and no subsequent transport loss was observed; a never-recovered or subsequently lost session
exits 4. The state is read before disposing the connection. Exit 0 does not prove the daemon
is still alive or that every tool succeeded; even an attempt whose waiting caller cancelled can
complete the shared initialize. No new liveness probe or change to cancellation policy is implied.
Transport failure while forwarding a caller's cancellation invalidates only that failed
connection, allowing the next independent call to reconnect without replaying the cancelled call.
The caller's cancellation survives even a cleanup error. Lifetime-token cancellation during
orderly shutdown alone is not transport-loss evidence; an actual I/O failure still is.

### Security boundary

The daemon is per user and per worktree, never system-wide:

- Windows pipe ACLs grant only the current user SID. The proxy also verifies the named-pipe server
  process belongs to that user before accepting the preamble, preventing a same-machine pipe-squatting
  process running as another account from becoming authority.
- Unix runtime directories are mode `0700`; socket operations are owner-checked and refuse unsafe
  filesystem objects. The descriptor stays outside the worktree in that same owner-only directory,
  refuses link/reparse entries, and never becomes authority. The short address is derived from
  identity, while the full canonical workspace identity is still checked in the preamble.
- The daemon serves exactly one physical worktree and one configured index destination. A proxy
  cannot select an arbitrary database path after connection.
- Daemon executable launch authority is the currently running proxy's verified executable, not a
  path taken from the workspace or descriptor.

There is no standalone fallback. Availability, security, and identity failures all stay in the
typed unavailable surface. Responses expose
`meta.indexMode: "daemon" | "standalone" | "unavailable"`, plus daemon/client identity diagnostics
without publishing raw user or workspace paths.

### Multi-client isolation and sizing

Sharing semantic state increases the failure blast radius, so daemon admission is client-aware.
Each connection receives a stable runtime client id and separate concurrency counters. Global
semantic and index budgets remain hard ceilings, while weighted fair admission prevents one client
from monopolizing all semantic slots, refresh requests, pinned snapshots, or response memory.
Cancellation is scoped to the originating MCP session; closing one proxy cancels only that client's
outstanding requests. Refresh mutation remains the existing single serialized writer pump, and all
clients observe the same committed epoch and warm semantic identities.

Tools that launch a companion process, currently `open_operations_portal`, execute in daemon context.
Their executable resolution, working directory, environment isolation, and child-lifetime contract
must therefore be derived explicitly from packaged daemon authority rather than inherited implicitly
from an individual MCP host process.

The current 2.6/3.0 GiB semantic retention tiers are per-process measurements and are not copied
unchanged into the daemon. The daemon budget is calibrated on the runtime corpus and must grow
sublinearly with client count. Initial gates require three concurrent clients to remain at or below
approximately 1.5 times standalone RSS, no statistically meaningful single-client latency regression
against direct stdio, and no rebuild-wall regression relative to the established cold-index gate.

### Transparent default and decisive gates

There is one normal topology: every stdio launch proxies to the shared daemon. The obsolete
`--shared-daemon` spelling remains an unnecessary compatibility alias, and the obsolete
`--daemon-fallback-standalone` spelling is accepted as an inert no-op so stale configurations do not
fail argument parsing. Neither changes runtime behavior. Only an explicit `--standalone` selects the
diagnostic server, and that server must own the writer lease.

The implementation gate adds tests for the handshake/version/schema/workspace matrix, two-proxy cold-
start election, stale descriptor recovery, pipe squatting refusal, daemon crash during a write with
WAL recovery, host reconnect/new-proxy re-election, cancellation isolation, multi-client refresh storms, fairness
under a pathological semantic request, explicit-standalone refusal while a daemon owns the lease, idle linger and keep-alive,
single-client latency, multi-client RSS, and rebuild-wall parity. A test passes only when exactly one
ordinary database owner and one watcher exist for the physical worktree and every client converges to
the same committed index and semantic model identity.

## Result discipline

- **Budgets.** ~8 KB soft target and ~64 KB ordinary hard target per response; oversized lists
  shrink (precise-first) and set `truncated: true`. Optional semantic declaration sites are removed
  with truthful counts and `semantic.declaration_sites_budget` before the single indivisible
  compiler-identity exception is considered; that identity remains
  complete and reports its measured overage in `responseBudget`. Where the call returns, an argument
  of the caller that an answer repeats is cut when the answer would pass the budget with it, and the
  answer has `argumentsTruncated: true`. A declaration in the answer stays as the index has it. The
  tools themselves can repeat an argument without a bound.
- **Cursors.** List tools return `nextCursor` for paging.
- **Stable, line-addressable hits.** Every result carries enough path/line/span metadata
  for a follow-up `source_context`.

## Deployment

In shared-daemon mode, a process-owned synchronous file logger is initialized before standard
streams are detached and remains alive through host disposal. It receives server diagnostics
through an MCP-local non-owning ILoggerProvider and records best-effort unhandled/unobserved
exceptions directly. Full details go to `.codenav/logs/phoenix-{pid}-{startUtc}.log`, not to
privacy-safe telemetry. Startup prunes regular `phoenix-*.log` files written by any Phoenix
daemon process for this workspace whose mtime is older than 14 days. This includes a live
daemon's log if it has not been written for over 14 days: Unix can unlink the file while that
process continues writing to the orphaned inode until close; on Windows, the writer's
`FileShare.Read` prevents deletion and the failure is logged as `daemon_log_prune_failed`.
Pruning failures do not stop startup; sink I/O failures disable logging without failing the daemon. See
[`features/telemetry.md`](features/telemetry.md#persistent-daemon-error-log-v012113) for lifecycle,
retention, privacy and crash-capture limitations. Explicit standalone logging is unchanged.

Published as a self-contained `PhoenixCodeNav.Mcp.exe` plus adjacent `FSharp.Core.dll` reference
sidecar and a separate `portal/` companion directory (no installed runtime prerequisite), or a
framework-dependent build (needs .NET 10). Attach over MCP (`.mcp.json` for Claude Code,
`config.toml` for Codex). First run builds the index in the background; it lives in
`<workspace>/.codenav/index.db`. See [`../README.md`](../README.md) for exact commands.
