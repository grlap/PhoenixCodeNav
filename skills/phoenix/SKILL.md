---
name: phoenix
description: "In this repository, prefer Phoenix for symbols, references, implementations, callers, impact, tests, and review; use shell search only within Phoenix's stated language and indexed-text boundary. Tool parameters come from `help TOOL`."
---

# Phoenix code navigation

In this repository, prefer Phoenix for symbols, references, implementations, callers, impact, tests, and review; use shell search only within the language and indexed-text boundary below.

If Phoenix MCP tools are registered in this session, call them directly; otherwise use the CLI exactly as below. The CLI is a view of the MCP tool surface: validated calls join the same workspace daemon and return the tool's JSON envelope unchanged.

## This repository

Executable: `{{PHOENIX_EXE}}`

Run commands from the repository root. Workspace precedence is `--workspace-root`, then `CODENAV_WORKSPACE_ROOT`, then the current directory; use `--index-db` when the index lives outside `.codenav/index.db`.

```sh
{{PHOENIX_EXE}} repo_overview --workspace-root "$PWD"
```

## Discover the live contract

Discovery is executable-local, accepts but ignores workspace/index flags, does not start a daemon, and is safe before an index exists:

```sh
{{PHOENIX_EXE}} tools
{{PHOENIX_EXE}} help search_symbol
{{PHOENIX_EXE}} schema search_symbol
```

`tools` and `help` carry `meta.build` and `meta.indexSchema`. `schema` is the bare registration-backed JSON Schema. Treat `{{PHOENIX_EXE}} help TOOL` and `{{PHOENIX_EXE}} schema TOOL` as the only sources of truth for parameters, defaults, and tool availability. Do not maintain a copied tool catalog or parameter list.

## Invoke tools

Direct flags use the exact case-sensitive camelCase wire names returned by discovery.

- Scalars accept `--name value` or `--name=value`.
- A bare boolean flag means `true`; use `--flag=false` for false.
- Pass one complete JSON object with `--json '{"field":"value"}'`.
- Pass JSON from a regular file (not a symlink, FIFO, or device) with `--args-file PATH`, or from UTF-8 stdin terminated by EOF with `--args-file -`.
- Do not mix `--json` or `--args-file` with direct tool flags.
- Use `--pretty` only for human reading; compact output is the machine contract.

The CLI reserves `--workspace-root`/`-w`, `--index-db`, `--json`, `--args-file`, and `--pretty`. It rejects host lifecycle flags `--rebuild`, `--keepalive`, and `--daemon-idle-ms`; call `refresh_index` explicitly when a rebuild is intended. Tool help is `{{PHOENIX_EXE}} help TOOL`, not `--help` or `-h`.

Keep stdout and stderr separate. Every non-interrupted completed command writes exactly one JSON document to stdout; diagnostics go to stderr. Parse the JSON rather than scraping prose.

## Interpret results and retry

- `0`: success, including honestly marked partial results
- `1`: tool-domain error, `daemon_request_rejected`, invalid tool-result contract, or internal CLI failure
- `2`: invalid CLI or tool input
- `3`: shared daemon unavailable
- `130`: interrupted

Always inspect the JSON even when the process exits nonzero. CLI-generated envelopes use `retryable`; relayed tool-domain results preserve `retryRecommended` and `retryHint`. Follow the stated recovery before retrying; never invent an unbounded loop or a name-based fallback.

`timing.semanticColdStart` is diagnostic attribution, not an additive total or a cold/cache verdict. C# retains its phase shape (`metadataReferenceWorkMs` is summed worker activity, not wall time). F# semantic calls use `engine: "fcs"` with `admissionWaitMs`, `snapshotCaptureMs`, `fcsSetupMs`, `projectParseAndCheckMs` and, when entered, `fileParseAndCheckMs`. Values are whole observed milliseconds, including interrupted work; zero means entered below 1 ms, omission means unentered. Warm calls also carry attribution. Syntax-only F# and calls ending before semantic admission omit it. Answers and confidence are unchanged.

`server_capabilities` is the exception: when the daemon is unavailable it has no top-level `error`; read `meta.indexMode == "unavailable"`, `meta.cause`, `meta.recovery`, and `meta.retryable`. Every other tool returns top-level `error: "phoenix_daemon_unavailable"` with `cause`, `recovery`, and `retryable`.

Ordinary launches bind the default or explicit `--index-db` destination to the physical worktree plus a host-canonical database path. On Windows, drive-letter case, slash direction, a trailing workspace separator, `.` from that workspace, and workspace junction/symlink aliases join the same daemon. A same-version `daemon_index_destination_mismatch` therefore means a genuinely different destination. A newer client replaces an older daemon automatically; an old client refused by a new daemon must follow the returned recovery by relaunching with the daemon's `--workspace-root` spelling or upgrading the client.

`symbolId` handles (`idx:NNN`) are valid only against the same index snapshot that returned them; `documentationCommentId` is the stable C# selector across sessions. A zero-hit answer carries suggestions and retry arguments; act on them explicitly, never guess a substitute.

When `daemon_request_rejected` is retryable, rerun the unchanged call once so it can join the successor daemon.

For `index_building` or `index_unavailable`, follow `retryRecommended` and `retryHint`: when retry is recommended, inspect `server_capabilities.index.progress` and `server_capabilities.index.state`, wait until the state is `ready`, then retry once; otherwise, read `server_capabilities.index.error` and the stated recovery instead of waiting. For `cluster_cold_load`, the index was already queryable: follow the returned deadline-aware hint, using a larger `timeoutMs` when the prior request was below the documented maximum or retrying unchanged when it was already at that maximum. Do not replace structured navigation with broad shell search.

## Route code-navigation work

1. Start with `repo_overview`.
2. Use `search_symbol`, then `context_pack`, to orient on an identifier.
3. From a stack trace, build error, or diff hunk, call `symbol_at` with its path and line.
4. Use `definition`, `references`, and `implementations` for compiler-bound C# evidence and their
   documented position-based F# subset.
5. Use `impact` and `related_tests` before risky changes.
6. Use `review_pack` for a bounded change-set surface.
7. Use `search_text` for literals, messages, comments, and other non-symbol text; use `config_lookup` for configuration keys.
8. Run `outline` on a large file before fetching only needed spans with `source_context`.

A transport-successful response can still contain a structured domain error. Inspect `error`, `coverage`, `confidence`, `partial`, and truncation fields before drawing conclusions. F# semantic navigation is intentionally narrower; respect explicit unsupported and partial boundaries.

## Language boundary

- C# supports compiler-exact semantic navigation when its project model closes.
- C# `partialReason: project_model_unproven` means that Phoenix could not prove part of the project
  model, so a call can bind to another overload or be missing. `coverage.unprovenCompilerInputs`
  names one cause per project; for `framework_references_unavailable`, install the matching .NET SDK
  or restore the project, then restart Phoenix. `coverage.unprovenFriendAssemblyProjects` lists
  projects that may have a friend assembly (`InternalsVisibleTo`) that Phoenix does not know, or that
  have one only in some builds; uses of their internal members can be missing. For projects on the
  .NET Framework references (`frameworkRefsSource`), global usings that come from an import Phoenix
  does not read are not reported, so confirm a surprising zero there with a text search.
- C# code can create a class or struct with `new(...)`, without its name. `references` for the type
  misses a project that does only that. Ask for the constructors that the type declares, too. This
  does not work for an implicit or a primary constructor.
- C# `partialReason: unresolved_reference_sites` means that the compiler found possible uses but did
  not choose one symbol for them, for example because an argument is `dynamic`. These sites are in the
  answer; read them before you count them as uses.
- F# `.fs` and `.fsi` files support indexed declarations, outlines, position-based
  `symbol_at`, definitions through the selected root's F# `ProjectReference` closure under the
  evaluated MSBuild transitivity and bounded child-TFM policies, and compiler-bound references plus
  position-only implementations across the selected closure, distinct declaring projects, and
  proven workspace dependents. Implementations accept type or dispatch-slot positions, retarget
  override positions with disclosure, return named implementers/derived types/exact overrides/typed
  object expressions, and rank concrete hits before abstract scaffolding. Literal physical
  project paths are authoritative; non-F# targets, cycles, unsupported metadata, missing projects,
  and unavailable target frameworks fail closed without borrowing a last-built DLL. Exact child
  TFMs win; if exact is absent, only a single-target `netstandard` child is table-selectable.
  `netstandard2.0`/`netstandard2.1` resolve end to end; `netstandard1.x` compile inputs and
  multi-target compatibility fail closed.
  SDK-style projects are transitive by default; `DisableTransitiveProjectReferences=true` and
  legacy-style projects are direct-only. Child compiler diagnostics retain their physical source
  paths and downgrade confidence through `fsharp_semantic_diagnostics_present` like root errors.
  Reference discovery augments indexed structural edges with bounded evaluation of every indexed
  F# project/TFM from the same pinned snapshot; coverage reports evaluated and unevaluated potential
  consumers. Physical sites are deduplicated across contexts. Unevaluated, excluded, failed, or
  deadline-pending scope makes the total a workspace lower bound without discarding completely
  scanned groups, while test-project and generated-file filters remain explicit. Quotation bodies
  are excluded from implementation/call traversal and disclosed through the operation-neutral
  `fsharp_workspace_quotation_bodies_excluded` reason. F# callers uses that same proven workspace
  scope and returns typed direct, partial, pipeline, computation-expression, first-class,
  construction, union-case, active-pattern, operator, and indirect call sites. F# callees selects
  only the innermost checked body and resolves targets through the selected ProjectReference
  closure, without a dependent scan; bare function values are excluded. Uniquely unresolved FCS
  trait calls use `fsharp_workspace_trait_calls_unresolved`. F# semantic confidence is
  exact when the selected context carries only disclosed assumptions or immutable-evidence
  provenance; it is indexed when anything was substituted, errored, or removed from the context.
  F# hierarchy may return an explicit unsupported reason. `.fsx`
  remains text-only.
- When `search_symbol.fsharpParseCoverage` is present, `unrepresentedOwnerProjects` means an
  affected owner retained no syntax parse context; `partiallyTruncatedOwnerProjects` means it
  retained some but not all. Their sum is `truncatedOwnerProjects`. These are owner incidences
  summed per affected file, not distinct projects, and both classes retain
  `partialReason:"fsharp_parse_contexts_truncated"`.
- Mixed-language results are only as complete as the reported per-language coverage. Treat
  an F# parse or project-option failure as missing F# evidence, not proof that the requested
  C# symbol is absent.

Fall back to shell search only for true regex work, files outside the indexed workspace,
transient build output, or when Phoenix explicitly reports that the required layer is
unavailable. When the user asks to open the Phoenix Operations Portal, call
`open_operations_portal` and return its URL verbatim; do not open a browser yourself.

## Example investigation

Use discovery first if any argument is uncertain. From the repository root, follow one symbol from workspace orientation through review:

Replace `OrderService` with the symbol under investigation.

```sh
{{PHOENIX_EXE}} repo_overview
{{PHOENIX_EXE}} search_symbol --query OrderService
{{PHOENIX_EXE}} definition --name OrderService
{{PHOENIX_EXE}} references --name OrderService --mode semantic
{{PHOENIX_EXE}} impact --name OrderService
{{PHOENIX_EXE}} related_tests --name OrderService
{{PHOENIX_EXE}} review_pack
```
