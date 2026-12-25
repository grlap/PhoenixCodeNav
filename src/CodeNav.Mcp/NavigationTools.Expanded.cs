using System.ComponentModel;
using System.Text.Json;
using CodeNav.Core.Indexing;
using CodeNav.Core.Semantic;
using ModelContextProtocol.Server;

namespace CodeNav.Mcp;

/// <summary>
/// Owns: the expanded tool surface (call graph, hierarchy, tests, dependency paths,
/// config lookup, batches, context packs, impact) — split out of NavigationTools.cs.
/// Same conventions: budgets, confidence labels, indexed fallbacks.
/// </summary>
public sealed partial class NavigationTools
{
    // ---------------------------------------------------------------- call graph

    [McpServerTool(Name = "callers")]
    [Description("Who calls a method/property (compiler-exact, direct callers with call sites), scoped to candidate projects. C# accepts name or position. F# is compiler-semantic and position-only for compile-owned .fs/.fsi; it scans the selected closure, distinct declaring project, and proven workspace dependents, with explicit coverage and filters.")]
    public string Callers(
        [Description("Method/property name. Optional when path+line given.")] string? name = null,
        [Description("Workspace-relative path of the declaration or a usage.")] string? path = null,
        [Description("1-based line.")] int line = 0,
        [Description("1-based column (optional).")] int column = 0,
        [Description("Candidate-project budget; 0 (default) loads all matching projects, while a positive value opts into a bound.")] int maxProjects = SemanticService.DefaultCandidateProjectBudget,
        [Description("Deadline in ms (default 15000).")] int timeoutMs = 15000,
        [Description("F# position mode only: workspace-relative physical .fsproj path; pair with targetFramework when selection is ambiguous.")] string? projectPath = null,
        [Description("F# position mode only: exact target framework; pair with projectPath when selection is ambiguous.")] string? targetFramework = null,
        [Description("F# position mode only: include callers in test projects (default true).")] bool includeTests = true,
        [Description("F# position mode only: include callers in generated files (default false).")] bool includeGenerated = false)
    {
        if (NotReady() is { } notReady) return notReady;
        if (!string.IsNullOrWhiteSpace(path))
        {
            path = NormalizePath(path);
            FileHit? indexedFile;
            bool compileOwnedFSharp = false;
            using (var languageQueries = _manager.OpenQueries())
            {
                indexedFile = languageQueries.FileByPath(path);
                if (indexedFile is { Language: "fs" } && !IsFSharpScriptPath(path) &&
                    (Path.GetExtension(path).Equals(".fs", StringComparison.OrdinalIgnoreCase) ||
                     Path.GetExtension(path).Equals(".fsi", StringComparison.OrdinalIgnoreCase)))
                {
                    compileOwnedFSharp = languageQueries.ProjectsContaining(path)
                        .Any(project => project.Language == "fs");
                }
            }
            if (indexedFile is { Language: "fs" })
            {
                if (!compileOwnedFSharp)
                    return UnsupportedLanguage(path, indexedFile.Language, "callers");
                if (line <= 0 || column <= 0)
                {
                    return Json.Serialize(new
                    {
                        error = "fsharp_semantic_position_required",
                        operation = "callers",
                        detail = "F# callers requires an explicit path + line + column; bare-name and line-only resolution are unavailable.",
                    });
                }
                string? incompatibleField = name is { Length: > 0 }
                    ? "name"
                    : maxProjects > 0 ? "maxProjects" : null;
                if (incompatibleField is not null)
                {
                    return Json.Serialize(new
                    {
                        error = "bad_request",
                        field = incompatibleField,
                        reason = "incompatible_filter",
                        expected = incompatibleField == "maxProjects" ? "0" : "omit name",
                        operation = "callers",
                        detail = "F# callers is position-only and does not apply C# selectors or a candidate-project cap.",
                        meta = FSharpSemanticMeta(_manager.Health(), "bad_request"),
                    });
                }
                return FSharpCallers(path, line, column, projectPath, targetFramework,
                    includeTests, includeGenerated, timeoutMs);
            }
        }
        string? incompatibleCSharpField = projectPath is { Length: > 0 }
            ? "projectPath"
            : targetFramework is { Length: > 0 }
                ? "targetFramework"
                : !includeTests
                    ? "includeTests"
                    : includeGenerated ? "includeGenerated" : null;
        if (incompatibleCSharpField is not null)
        {
            return Json.Serialize(new
            {
                error = "bad_request",
                field = incompatibleCSharpField,
                reason = "incompatible_filter",
                expected = incompatibleCSharpField == "includeTests"
                    ? "true"
                    : incompatibleCSharpField == "includeGenerated"
                        ? "false"
                        : $"omit {incompatibleCSharpField}",
                operation = "callers",
                detail = "projectPath, targetFramework, includeTests, and includeGenerated are F# position-mode arguments and are not ignored for C# requests.",
                meta = Meta.From(_manager.Health(), "indexed", "syntax"),
            });
        }
        if (UnsupportedLanguageAtPath(path, "callers") is { } unsupportedLanguage)
            return unsupportedLanguage;
        if (name is null && (path is null || line <= 0))
        {
            return Json.Serialize(new { error = "bad_request", detail = "Provide 'name', or 'path'+'line'." });
        }
        int deadlineMs = Math.Clamp(timeoutMs, 500, SemanticNavigationDeadlineMaxMs);

        var (target, hint, identity) = ResolveSemanticTarget(name, null,
            ["method", "property", "constructor"], path, line, column);
        if (target is { } t)
        {
            List<SemanticCaller>? result;
            ClusterCoverage? coverage;
            List<string>? skippedCandidateProjects;
            List<string>? outOfGraphCandidates;
            bool projectModelUnproven;
            bool unresolvedSites;
            string? reason;
            if (TestOnlySemanticFailureReason is { } forcedFailure)
            {
                result = null;
                coverage = null;
                skippedCandidateProjects = null;
                outOfGraphCandidates = null;
                projectModelUnproven = false;
                unresolvedSites = false;
                reason = forcedFailure;
            }
            else
            {
                (result, coverage, skippedCandidateProjects, outOfGraphCandidates,
                        projectModelUnproven, unresolvedSites, reason) = _semantic
                    .CallersAsync(t.Path, t.Line, t.Column, hint, maxProjects, deadlineMs, identity)
                    .GetAwaiter().GetResult();
            }
            reason = ExpandReason(reason); // t2b: cold-load token gains inline retry advice
            if (result is not null)
            {
                bool unsupportedLanguageSkipped = coverage is { SkippedProjects.Count: > 0 };
                bool candidateBounded = (skippedCandidateProjects?.Count ?? 0) > 0;
                bool coverageGap = coverage is not null &&
                    coverage.LoadedProjects < coverage.RequestedProjects;
                bool loadIncomplete = (coverage?.FailedProjects.Count ?? 0) > 0 ||
                    (coverageGap && !candidateBounded && !unsupportedLanguageSkipped);
                int outOfGraphCandidateCount = outOfGraphCandidates?.Count ?? 0;
                bool unproven = unsupportedLanguageSkipped || loadIncomplete ||
                    outOfGraphCandidateCount > 0 || projectModelUnproven || unresolvedSites;
                bool partial = unproven || candidateBounded;
                string? partialCause = SemanticCoverageReasons.Primary(coverage,
                    candidateProjectsSkipped: candidateBounded,
                    outOfGraphCandidates: outOfGraphCandidateCount > 0,
                    projectModelUnproven: projectModelUnproven, unresolvedSites: unresolvedSites);
                var meta = Meta.From(_manager.Health(),
                    unproven
                        ? "indexed"
                        : "exact", "semantic");
                var skippedProjects = skippedCandidateProjects ?? new List<string>();
                return Json.WithAuxiliaryListsBudget(result, skippedProjects,
                    BoundedProjectNames(outOfGraphCandidates),
                    (items, truncated, skippedItems, skippedTruncated, outOfGraphItems, _) => new
                    {
                        callers = items.Select(c => new
                        {
                            caller = SemanticSymbolJson(c.Caller),
                            callSites = c.CallSites.Select(s => new { s.Path, s.Line, text = s.LineText }),
                        }),
                        coverage = coverage is null ? null : CoverageJson(coverage),
                        skippedCandidateProjects = skippedItems.Count > 0 ? skippedItems : null,
                        skippedCandidateProjectCount = skippedProjects.Count > 0
                        ? skippedProjects.Count
                        : (int?)null,
                        skippedCandidateProjectsTruncated = skippedTruncated ? true : (bool?)null,
                        outOfGraphCandidates = outOfGraphItems.Count > 0
                            ? outOfGraphItems.Select(item => item.Value)
                            : null,
                        outOfGraphCandidateCount = outOfGraphCandidateCount > 0
                            ? outOfGraphCandidateCount
                            : (int?)null,
                        outOfGraphCandidatesReturned = outOfGraphCandidateCount > 0
                            ? outOfGraphItems.Count
                            : (int?)null,
                        outOfGraphCandidatesTruncated =
                            outOfGraphItems.Count < outOfGraphCandidateCount ? true : (bool?)null,
                        outOfGraphCandidateItemsTruncated =
                            outOfGraphItems.Any(item => item.Truncated) ? true : (bool?)null,
                        partial = partial ? true : (bool?)null,
                        partialReason = partialCause,
                        retryRecommended = SemanticRetryRecommended(partialCause)
                            ? true
                            : (bool?)null,
                        retryHint = SemanticRetryHint(partialCause, "callers", deadlineMs,
                            SemanticNavigationDeadlineMaxMs),
                        truncated,
                        meta,
                    });
            }
            return IndexedReferencesFallback(name ?? hint, reason, "callers", deadlineMs,
                SemanticNavigationDeadlineMaxMs);
        }
        return IndexedReferencesFallback(name, "target_not_found_in_index", "callers",
            deadlineMs, SemanticNavigationDeadlineMaxMs);
    }

    [McpServerTool(Name = "callees")]
    [Description("What a method calls (compiler-resolved invocations and constructions inside its body). C# accepts name or position. F# is compiler-semantic and position-only for compile-owned .fs/.fsi; it scans only the innermost selected body while resolving targets through that project's source-ProjectReference closure.")]
    public string Callees(
        [Description("Method name. Optional when path+line given.")] string? name = null,
        [Description("Workspace-relative path of the declaration.")] string? path = null,
        [Description("1-based line.")] int line = 0,
        [Description("1-based column (optional).")] int column = 0,
        [Description("Deadline in ms (default 10000).")] int timeoutMs = 10000,
        [Description("F# position mode only: workspace-relative physical .fsproj path; pair with targetFramework when selection is ambiguous.")] string? projectPath = null,
        [Description("F# position mode only: exact target framework; pair with projectPath when selection is ambiguous.")] string? targetFramework = null,
        [Description("F# position mode only: include a selected test-project body (default true).")] bool includeTests = true,
        [Description("F# position mode only: include calls from generated source (default false).")] bool includeGenerated = false)
    {
        if (NotReady() is { } notReady) return notReady;
        if (!string.IsNullOrWhiteSpace(path))
        {
            path = NormalizePath(path);
            FileHit? indexedFile;
            bool compileOwnedFSharp = false;
            using (var languageQueries = _manager.OpenQueries())
            {
                indexedFile = languageQueries.FileByPath(path);
                if (indexedFile is { Language: "fs" } && !IsFSharpScriptPath(path) &&
                    (Path.GetExtension(path).Equals(".fs", StringComparison.OrdinalIgnoreCase) ||
                     Path.GetExtension(path).Equals(".fsi", StringComparison.OrdinalIgnoreCase)))
                {
                    compileOwnedFSharp = languageQueries.ProjectsContaining(path)
                        .Any(project => project.Language == "fs");
                }
            }
            if (indexedFile is { Language: "fs" })
            {
                if (!compileOwnedFSharp)
                    return UnsupportedLanguage(path, indexedFile.Language, "callees");
                if (line <= 0 || column <= 0)
                {
                    return Json.Serialize(new
                    {
                        error = "fsharp_semantic_position_required",
                        operation = "callees",
                        detail = "F# callees requires an explicit path + line + column; bare-name and line-only resolution are unavailable.",
                    });
                }
                if (name is { Length: > 0 })
                {
                    return Json.Serialize(new
                    {
                        error = "bad_request",
                        field = "name",
                        reason = "incompatible_filter",
                        expected = "omit name",
                        operation = "callees",
                        detail = "F# callees is position-only and does not apply C# selectors.",
                        meta = FSharpSemanticMeta(_manager.Health(), "bad_request"),
                    });
                }
                return FSharpCallees(path, line, column, projectPath, targetFramework,
                    includeTests, includeGenerated, timeoutMs);
            }
        }
        string? incompatibleCSharpField = projectPath is { Length: > 0 }
            ? "projectPath"
            : targetFramework is { Length: > 0 }
                ? "targetFramework"
                : !includeTests
                    ? "includeTests"
                    : includeGenerated ? "includeGenerated" : null;
        if (incompatibleCSharpField is not null)
        {
            return Json.Serialize(new
            {
                error = "bad_request",
                field = incompatibleCSharpField,
                reason = "incompatible_filter",
                expected = incompatibleCSharpField == "includeTests"
                    ? "true"
                    : incompatibleCSharpField == "includeGenerated"
                        ? "false"
                        : $"omit {incompatibleCSharpField}",
                operation = "callees",
                detail = "projectPath, targetFramework, includeTests, and includeGenerated are F# position-mode arguments and are not ignored for C# requests.",
                meta = Meta.From(_manager.Health(), "indexed", "syntax"),
            });
        }
        if (UnsupportedLanguageAtPath(path, "callees") is { } unsupportedLanguage)
            return unsupportedLanguage;
        if (name is null && (path is null || line <= 0))
        {
            return Json.Serialize(new { error = "bad_request", detail = "Provide 'name', or 'path'+'line'." });
        }
        int deadlineMs = Math.Clamp(timeoutMs, 500, SemanticNavigationDeadlineMaxMs);

        var (target, hint, identity) = ResolveSemanticTarget(name, null,
            ["method", "constructor"], path, line, column);
        if (target is not { } t)
        {
            return Json.Serialize(new { error = "target_not_found_in_index", name });
        }
        List<SemanticCallee>? result;
        ClusterCoverage? coverage;
        bool projectModelUnproven;
        bool unresolvedSites;
        string? reason;
        if (TestOnlySemanticFailureReason is { } forcedFailure)
        {
            result = null;
            coverage = null;
            projectModelUnproven = false;
            unresolvedSites = false;
            reason = forcedFailure;
        }
        else
        {
            (result, coverage, projectModelUnproven, unresolvedSites, reason) = _semantic
                .CalleesAsync(t.Path, t.Line, t.Column, hint, deadlineMs, identity)
                .GetAwaiter().GetResult();
        }
        reason = ExpandReason(reason); // t2b: cold-load token gains inline retry advice
        if (result is null)
        {
            return Json.Serialize(new
            {
                error = "semantic_unavailable",
                partialReason = reason,
                retryRecommended = SemanticRetryRecommended(reason) ? true : (bool?)null,
                retryHint = SemanticRetryHint(reason, "callees", deadlineMs,
                    SemanticNavigationDeadlineMaxMs),
                meta = Meta.From(_manager.Health(), "indexed", "semantic"),
            });
        }
        bool unsupportedLanguageSkipped = coverage is { SkippedProjects.Count: > 0 };
        bool loadIncomplete = (coverage?.FailedProjects.Count ?? 0) > 0 ||
            (coverage is not null && coverage.LoadedProjects < coverage.RequestedProjects &&
             !unsupportedLanguageSkipped);
        bool partial = unsupportedLanguageSkipped || loadIncomplete || projectModelUnproven ||
            unresolvedSites;
        string? partialCause = SemanticCoverageReasons.Primary(coverage,
            projectModelUnproven: projectModelUnproven, unresolvedSites: unresolvedSites);
        var meta0 = Meta.From(_manager.Health(), partial ? "indexed" : "exact", "semantic");
        return Json.WithListBudget(result, (items, truncated) => new
        {
            callees = items.Select(c => new
            {
                callee = SemanticSymbolJson(c.Callee),
                callLines = c.CallLines,
            }),
            coverage = coverage is null ? null : CoverageJson(coverage),
            partial = partial ? true : (bool?)null,
            partialReason = partialCause,
            retryRecommended = SemanticRetryRecommended(partialCause) ? true : (bool?)null,
            retryHint = SemanticRetryHint(partialCause, "callees", deadlineMs,
                SemanticNavigationDeadlineMaxMs),
            truncated,
            meta = meta0,
        });
    }

    [McpServerTool(Name = "type_hierarchy")]
    [Description("Base types, implemented interfaces, and derived/implementing types for a type (compiler-exact within the loaded cluster). Generic declarations may be selected by arity or symbolId; a bare name spanning multiple arities returns symbol_ambiguous. Non-type handles, including operator handles, are rejected.")]
    public string TypeHierarchy(
        [Description("Type name. Optional when path+line given.")] string? name = null,
        [Description("Workspace-relative path of the declaration or a usage.")] string? path = null,
        [Description("1-based line.")] int line = 0,
        [Description("1-based column (optional).")] int column = 0,
        [Description("Candidate-project budget; 0 (default) loads all matching projects, while a positive value opts into a bound.")] int maxProjects = SemanticService.DefaultCandidateProjectBudget,
        [Description("Deadline in ms (default 15000).")] int timeoutMs = 15000,
        [Description("Optional generic type-parameter count. Use 0 for a non-generic declaration, 1 for Foo<T>, etc. A bare name with multiple available arities is refused.")] int? arity = null,
        [Description("Resolve by a search_symbol candidate's current idx: type handle. Takes precedence over name, path+line, and arity; operator handles return bad_request.")] string? symbolId = null)
    {
        if (NotReady() is { } notReady) return notReady;
        if (symbolId is not { Length: > 0 } &&
            UnsupportedLanguageAtPath(path, "type_hierarchy") is { } unsupportedLanguage)
            return unsupportedLanguage;
        var (selection, selectionError) = ResolveArityTarget(
            name, path, line, column, arity, symbolId, typeOnly: true);
        if (selectionError is not null) return selectionError;
        name = selection!.Name;
        path = selection.Path;
        line = selection.Line;
        column = selection.Column;
        arity = selection.Arity;
        bool allowHeuristicFallback = selection.AllowHeuristicFallback;

        // Deadline visibility (field 0.7.0: type_hierarchy was the one exact tool without timing).
        int deadlineMs = Math.Clamp(timeoutMs, 500, SemanticNavigationDeadlineMaxMs);
        var swSem = System.Diagnostics.Stopwatch.StartNew();
        var coldStartTiming = new SemanticColdStartTimingBox();
        var (target, hint, identity) = ResolveSemanticTarget(
            name, null, ["class", "interface", "struct", "record", "enum"], path,
            line, column, arity);
        if (target is not { } t)
        {
            return Json.Serialize(new { error = "target_not_found_in_index", name });
        }
        SemanticTypeHierarchy? result;
        ClusterCoverage? coverage;
        List<string>? skippedCandidateProjects;
        string? reason;
        if (TestOnlySemanticFailureReason is { } forcedFailure)
        {
            result = null;
            coverage = null;
            skippedCandidateProjects = null;
            reason = forcedFailure;
            SemanticColdStartTiming timing = coldStartTiming.Publish(
                swSem.ElapsedMilliseconds);
            _semantic.EmitTerminalTelemetry(
                "type_hierarchy", "degraded", forcedFailure, timing);
        }
        else
        {
            (result, coverage, skippedCandidateProjects, reason) = _semantic
                .TypeHierarchyAsync(t.Path, t.Line, t.Column, hint, maxProjects, deadlineMs,
                    arity, coldStartTiming, selection.DeclarationIdentity ?? identity)
                .GetAwaiter().GetResult();
        }
        reason = ExpandReason(reason); // t2b: cold-load token gains inline retry advice
        if (result is null)
        {
            // dve (a), parity with implementations: semantic failure (cold load, timeout, scope
            // miss) degraded to a BARE error here while implementations surfaces base-list
            // candidates — same question, different generosity. baseTypes/interfaces are
            // OMITTED, not empty-claimed — they need the compiler.
            // NOT for 'not_a_type' (review, reproduced): that is the compiler's DEFINITIVE
            // refusal, not an availability gap — the name-mode kind gate does not cover
            // POSITION mode (path+line resolves with no kind filter), and degrading there
            // presented a class as "deriving from" a same-named METHOD. A definitive answer
            // is never overridden by a heuristic sweep.
            string fallbackName = reason is "not_a_type" ? "" : name ?? hint ?? "";
            List<SymbolHit> candidates = new();
            if (fallbackName.Length > 0 && allowHeuristicFallback)
            {
                using var qf = _manager.OpenQueries();
                candidates = qf.ImplementationCandidates(fallbackName, 50, arity);
            }
            if (candidates.Count > 0)
            {
                var metaH = Meta.From(_manager.Health(), "heuristic", "syntax");
                return Json.WithListBudget(candidates, (items, truncated) => new
                {
                    name = fallbackName,
                    derivedOrImplementing = items.Select(SymbolJson),
                    derivedConfidence = "heuristic",
                    noteId = NoteIds.HierarchyHeuristicFallback, // a0b: stable, machine-matchable
                    partialReason = reason,
                    retryRecommended = SemanticRetryRecommended(reason) ? true : (bool?)null,
                    retryHint = SemanticRetryHint(reason, "type_hierarchy", deadlineMs,
                        SemanticNavigationDeadlineMaxMs),
                    note = "Semantic resolution unavailable (see partialReason) — these types name it in their base list (confidence heuristic). baseTypes/interfaces are omitted: they need the compiler. Verify with source_context, or retry for exact.",
                    timing = new
                    {
                        deadlineMs,
                        elapsedMs = swSem.ElapsedMilliseconds,
                        semanticColdStart = coldStartTiming.Timing,
                    },
                    truncated = truncated || candidates.Count >= 50,
                    meta = metaH,
                });
            }
            return Json.Serialize(new
            {
                error = "semantic_unavailable",
                partialReason = reason,
                retryRecommended = SemanticRetryRecommended(reason) ? true : (bool?)null,
                retryHint = SemanticRetryHint(reason, "type_hierarchy", deadlineMs,
                    SemanticNavigationDeadlineMaxMs),
                hint = "Use 'implementations' for its indexed fallback, or search_symbol.",
                timing = new
                {
                    deadlineMs,
                    elapsedMs = swSem.ElapsedMilliseconds,
                    semanticColdStart = coldStartTiming.Timing,
                },
                meta = Meta.From(_manager.Health(), "indexed", "semantic"),
            });
        }
        var down = result.DerivedOrImplementing;
        var skippedProjects = skippedCandidateProjects ?? new List<string>();
        bool unsupportedLanguageSkipped = coverage is { SkippedProjects.Count: > 0 };
        bool candidateBounded = (skippedCandidateProjects?.Count ?? 0) > 0;
        bool coverageGap = coverage is not null &&
            coverage.LoadedProjects < coverage.RequestedProjects;
        bool loadIncomplete = (coverage?.FailedProjects.Count ?? 0) > 0 ||
            (coverageGap && !candidateBounded && !unsupportedLanguageSkipped);
        bool coverageBounded = unsupportedLanguageSkipped || candidateBounded ||
            loadIncomplete || result.ProjectModelUnproven;
        var meta1 = Meta.From(_manager.Health(),
            unsupportedLanguageSkipped || loadIncomplete || result.ProjectModelUnproven
                ? "indexed"
                : "exact", "semantic");

        // Parity with implementations: when compiler-exact finds no derived/implementing types — often
        // a type-twin identity mismatch across assemblies, or bounded coverage — surface the index
        // base-list implementers with an honest note instead of a bare exact []. Only
        // derivedOrImplementing becomes heuristic; baseTypes/interfaces stay exact.
        if (down.Count == 0)
        {
            using var q0 = _manager.OpenQueries();
            string lookupName = name ?? hint ?? "";
            string? targetKind = null;
            if (path is not null)
            {
                string normalizedPath = NormalizePath(path);
                var lineSymbols = q0.SymbolsStartingAt(normalizedPath, line);
                SymbolHit? lineTarget = lineSymbols.FirstOrDefault(hit =>
                    IsMeantByLine(hit, lookupName) &&
                    (arity is null || hit.Arity == arity.Value));
                if (lineTarget is not null)
                {
                    targetKind = lineTarget.Kind;
                    if (lookupName.Length == 0) lookupName = lineTarget.Name;
                }
                var chain = q0.SymbolAt(normalizedPath, line);
                if (chain.Count > 0)
                {
                    targetKind ??= chain[0].Kind;
                    if (lookupName.Length == 0) lookupName = chain[0].Name;
                }
            }
            targetKind ??= lookupName.Length > 0
                ? q0.SearchSymbols(lookupName, "exact", null, 1, arity: arity,
                    language: "cs").FirstOrDefault()?.Kind
                : null;
            // Only a TYPE has a meaningful base-list implementer set — guard the member-position edge
            // so we don't sweep in every type whose base list contains a member name.
            bool isType = targetKind is null or "interface" or "class" or "struct" or "record" or "record_struct";
            var heuristic = allowHeuristicFallback && isType && lookupName.Length > 0
                ? q0.ImplementationCandidates(lookupName, 50, arity)
                : new List<SymbolHit>();
            if (heuristic.Count > 0)
            {
                return Json.WithAuxiliaryListBudget(heuristic, skippedProjects,
                    (items, truncated, skippedItems, skippedTruncated) => new
                    {
                        symbol = SemanticSymbolJson(result.Symbol),
                        baseTypes = result.BaseTypes.Select(SemanticSymbolJson),
                        interfaces = result.Interfaces.Select(SemanticSymbolJson),
                        derivedOrImplementing = items.Select(SymbolJson),
                        derivedConfidence = "heuristic",
                        noteId = NoteIds.HierarchyHeuristicFallback, // a0b: stable, machine-matchable
                        skippedCandidateProjects = skippedItems.Count > 0 ? skippedItems : null,
                        skippedCandidateProjectCount = skippedProjects.Count > 0
                        ? skippedProjects.Count
                        : (int?)null,
                        skippedCandidateProjectsTruncated = skippedTruncated ? true : (bool?)null,
                        partial = coverageBounded ? true : (bool?)null,
                        partialReason = SemanticCoverageReasons.Primary(coverage,
                        candidateProjectsSkipped: candidateBounded,
                        projectModelUnproven: result.ProjectModelUnproven)
                        ?? "no_semantic_derived",
                        // Field (lhg): stale "generated twin" wording replaced — key on the causes we
                        // can actually still hit post-edge-recovery, with the remediation inline.
                        note = "Compiler resolution found no derived/implementing types, but these name it in their base list (derivedOrImplementing is heuristic here). Implementer projects were likely not loaded into the semantic cluster (raise maxProjects, or scope with pathGlob), the implementers bind the name to a declaration outside the workspace, or imported project authority can change a friend grant (see partialReason). baseTypes/interfaces are compiler-resolved; verify with source_context.",
                        coverage = coverage is null ? null : CoverageJson(coverage),
                        timing = new
                        {
                            deadlineMs,
                            elapsedMs = swSem.ElapsedMilliseconds,
                            semanticColdStart = coldStartTiming.Timing,
                        },
                        truncated = truncated || heuristic.Count >= 50,
                        meta = meta1,
                    });
            }
        }

        return Json.WithAuxiliaryListBudget(down, skippedProjects,
            (items, truncated, skippedItems, skippedTruncated) => new
            {
                symbol = SemanticSymbolJson(result.Symbol),
                baseTypes = result.BaseTypes.Select(SemanticSymbolJson),
                interfaces = result.Interfaces.Select(SemanticSymbolJson),
                derivedOrImplementing = items.Select(SemanticSymbolJson),
                coverage = coverage is null ? null : CoverageJson(coverage),
                skippedCandidateProjects = skippedItems.Count > 0 ? skippedItems : null,
                skippedCandidateProjectCount = skippedProjects.Count > 0
                ? skippedProjects.Count
                : (int?)null,
                skippedCandidateProjectsTruncated = skippedTruncated ? true : (bool?)null,
                partial = coverageBounded ? true : (bool?)null,
                partialReason = SemanticCoverageReasons.Primary(coverage,
                candidateProjectsSkipped: candidateBounded,
                projectModelUnproven: result.ProjectModelUnproven),
                timing = new
                {
                    deadlineMs,
                    elapsedMs = swSem.ElapsedMilliseconds,
                    semanticColdStart = coldStartTiming.Timing,
                },
                truncated,
                meta = meta1,
            });
    }

    // ---------------------------------------------------------------- tests / graph / config

    [McpServerTool(Name = "related_tests")]
    [Description("Likely tests for a symbol: test files referencing its name, {Name}Tests naming convention, and test projects referencing its owning project. Call before behavior changes.")]
    public string RelatedTests(
        [Description("Symbol name (class/method).")] string name,
        [Description("Owning project name to include project-reference-based test discovery (optional; inferred from the top declaration when omitted).")] string? owningProject = null,
        [Description("Max test-project groups (default 10).")] int limit = 10)
    {
        if (NotReady() is { } notReady) return notReady;
        using var q = _manager.OpenQueries();
        if (owningProject is null)
        {
            var decl = q.SearchSymbols(name, "exact", null, 1,
                includeGenerated: false, language: "cs").FirstOrDefault();
            if (decl is not null)
            {
                owningProject = q.ProjectsContaining(decl.FilePath).FirstOrDefault(p => !p.IsTest)?.Name;
            }
        }
        var groups = q.RelatedTests(name, owningProject, Math.Clamp(limit, 1, 50));
        // Test association is inferred from naming conventions, project references, and
        // symbol-name co-occurrence — leads, not compiler facts: confidence 'heuristic'.
        var meta = Meta.From(_manager.Health(), "heuristic", "text");
        return Json.WithListBudget(groups, (items, truncated) => new
        {
            name,
            owningProject,
            testGroups = items.Select(g => new
            {
                project = g.TestProject,
                g.Reason,
                // 49k (field): the strongest usage SHAPE among the sampled mention lines —
                // callSite > typeUsage > nameMention — so a test that CALLS the symbol ranks
                // legibly above one that merely names it in a string. Omitted on the
                // non-mention reasons (naming convention / project reference).
                signal = g.Signal,
                matchingFiles = g.MatchingFiles,
                samples = g.Samples.Select(s => new { path = s.FilePath, s.Line, text = s.LineText.Length > 0 ? s.LineText : null }),
            }),
            truncated,
            meta,
        });
    }

    [McpServerTool(Name = "dependency_path")]
    [Description("Shortest project-reference chains explaining why one project depends on another. Project selectors accept an exact project-file path, project-file name, or AssemblyName metadata; ambiguous logical names return every physical match instead of choosing one. Graph answers are assembly-name-keyed; exact project-file selectors still identify physical index rows.")]
    public string DependencyPath(
        [Description("Depending project selector: exact .csproj/.fsproj path, project-file name, or AssemblyName.")] string fromProject,
        [Description("Dependency project selector: exact .csproj/.fsproj path, project-file name, or AssemblyName.")] string toProject,
        [Description("Max distinct shortest paths (default 3).")] int maxPaths = 3)
    {
        if (NotReady() is { } notReady) return notReady;
        using var q = _manager.OpenQueries();
        string fromSelector = fromProject;
        string toSelector = toProject;
        (ResolvedProjectSelector? fromSelection, string? fromError) =
            ResolveProjectSelector(q, fromSelector, "fromProject", "dependency_path");
        if (fromError is not null) return fromError;
        (ResolvedProjectSelector? toSelection, string? toError) =
            ResolveProjectSelector(q, toSelector, "toProject", "dependency_path");
        if (toError is not null) return toError;
        ProjectRow from = fromSelection!.Project;
        ProjectRow to = toSelection!.Project;
        fromProject = from!.Name;
        toProject = to!.Name;
        var paths = q.DependencyPaths(fromProject, toProject, Math.Clamp(maxPaths, 1, 10));
        // Edge provenance per hop (bxw, schema v10): 'projectReference' = a real
        // <ProjectReference>; 'hintPathReference' = recovered from <Reference>+HintPath / bare
        // Include (the monorepo's multi-staged build). The distinction matters for change
        // planning: a hintPathReference consumer binds to the last-BUILT dll, so refactors ripple
        // only after the staged build re-emits it, and ProjectReference-aware tooling (rename,
        // IDE "find dependent projects") won't see the coupling at all. Arrow strings stay for
        // display; structuredPaths carries the detail. Every consecutive pair in a returned path
        // IS a project_refs row read on this same connection, so the lookup cannot miss.
        var kinds = q.EdgeKindMap();
        string Via(string from, string to) =>
            kinds.TryGetValue((from.ToLowerInvariant(), to.ToLowerInvariant()), out var k)
                ? EdgeKind(k) : EdgeKind("project");
        // Budget-bounded (review F3): structuredPaths ~2.4x the old payload, and deep monorepo
        // chains with several path variants measured past the hard wire cap under plain
        // Serialize. Paths trim as PAIRS — the display string and its hops stay in lockstep —
        // and shortest paths are first in, last dropped. found reflects the pre-trim truth.
        var pathItems = paths.Select(p => new
        {
            display = string.Join(" -> ", p),
            hops = p.Select((proj, i) => i == 0
                ? new { project = proj, via = (string?)null }
                : new { project = proj, via = (string?)Via(p[i - 1], proj) }).ToList(),
        }).ToList();
        bool found = paths.Count > 0;
        // eja (field): dependency_path(X, X) returns a trivially-true single-node path — real,
        // but callers had to compare paths[0] == fromProject to notice. One-token clarity,
        // omitted on every normal query (house style: silent when nothing to say).
        bool? sameProject = fromProject.Equals(toProject, StringComparison.OrdinalIgnoreCase) ? true : null;
        var meta = Meta.From(_manager.Health(), "indexed", "text");
        var selectorShadows = fromSelection.ShadowedMatches
            .Select(match => new ProjectSelectorShadow("fromProject", match))
            .Concat(toSelection.ShadowedMatches.Select(match =>
                new ProjectSelectorShadow("toProject", match)))
            .ToList();
        string BuildPayload(bool dropStructured,
            string boundedFromSelector, bool fromSelectorTruncated,
            string boundedToSelector, bool toSelectorTruncated) =>
            Json.WithDiagnosticListBudget(pathItems, selectorShadows,
                (items, truncated, shadowed, _) =>
                {
                    List<ProjectSelectorMatch> fromShadowed = shadowed
                        .Where(item => item.Field == "fromProject")
                        .Select(item => item.Match).ToList();
                    List<ProjectSelectorMatch> toShadowed = shadowed
                        .Where(item => item.Field == "toProject")
                        .Select(item => item.Match).ToList();
                    return new
                    {
                        fromProject,
                        toProject,
                        fromProjectSelector = boundedFromSelector,
                        fromProjectSelectorTruncated = fromSelectorTruncated
                            ? true
                            : (bool?)null,
                        fromProjectSelectorBytes = fromSelectorTruncated
                            ? Json.Utf8Bytes(fromSelector)
                            : (int?)null,
                        toProjectSelector = boundedToSelector,
                        toProjectSelectorTruncated = toSelectorTruncated
                            ? true
                            : (bool?)null,
                        toProjectSelectorBytes = toSelectorTruncated
                            ? Json.Utf8Bytes(toSelector)
                            : (int?)null,
                        fromProjectSelectorResolution = ProjectSelectorResolutionJson(
                            fromSelection.ShadowedMatches.Count, fromShadowed,
                            shadowedMatchesTruncated: false),
                        toProjectSelectorResolution = ProjectSelectorResolutionJson(
                            toSelection.ShadowedMatches.Count, toShadowed,
                            shadowedMatchesTruncated: false),
                        found,
                        sameProject,
                        paths = items.Select(i => i.display),
                        structuredPaths = dropStructured
                            ? null
                            : (object?)items.Select(i => i.hops),
                        structuredPathsOmitted = dropStructured
                            ? "a single path exceeded the byte budget — structured hops dropped; the 'paths' strings carry the full chains"
                            : null,
                        truncated,
                        meta,
                    };
                }, TestOnlyProjectSelectorResponseMaxBytes);
        string BuildToSelector(bool dropStructured,
            string boundedFromSelector, bool fromSelectorTruncated) =>
            Json.WithStringBudget(toSelector, Json.HardBudgetBytes,
                (boundedToSelector, toSelectorTruncated) =>
                    System.Text.Json.Nodes.JsonNode.Parse(BuildPayload(
                        dropStructured, boundedFromSelector, fromSelectorTruncated,
                        boundedToSelector, toSelectorTruncated))!,
                TestOnlyProjectSelectorResponseMaxBytes);
        string BuildJson(bool dropStructured) =>
            Json.WithStringBudget(fromSelector, Json.HardBudgetBytes,
                (boundedFromSelector, fromSelectorTruncated) =>
                    System.Text.Json.Nodes.JsonNode.Parse(BuildToSelector(
                        dropStructured, boundedFromSelector, fromSelectorTruncated))!,
                TestOnlyProjectSelectorResponseMaxBytes);
        string json = BuildJson(dropStructured: false);
        // Lone-item overflow (review, verification round): a single very deep path's hops array
        // ALONE can breach the hard cap (repro: a 300-hop chain with ~90-char names → over 64KB).
        // WithListBudget's floor moved from one item to ZERO (batch-43 envelope honesty for
        // worktrees), so the overflow no longer ships over-budget — it ships found=true with the
        // ANSWER trimmed away. Either symptom degrades the same way: drop the STRUCTURED
        // dimension this batch added — flagged, never silent — while the arrow strings keep the
        // full answer at the pre-provenance payload's weight. (A lone DISPLAY string over the
        // cap would be the pre-existing arrow-string exposure, unchanged.)
        bool answerTrimmedAway = false;
        if (paths.Count > 0)
        {
            using var shipped = System.Text.Json.JsonDocument.Parse(json);
            answerTrimmedAway =
                shipped.RootElement.GetProperty("paths").GetArrayLength() == 0;
        }
        if (answerTrimmedAway || Json.Utf8Bytes(json) > Json.HardBudgetBytes)
        {
            json = BuildJson(dropStructured: true);
        }
        return json;
    }

    [McpServerTool(Name = "config_lookup")]
    [Description("Find a key/value across configuration files (appsettings*.json, web/app.config, Directory.Build.props, NuGet.config, packages.config).")]
    public string ConfigLookup(
        [Description("Key or value fragment to find.")] string key,
        [Description("Max hits (default 20).")] int limit = 20)
    {
        if (NotReady() is { } notReady) return notReady;
        using var q = _manager.OpenQueries();
        var hits = q.SearchText(key, Math.Clamp(limit, 1, 100), new IndexQueries.TextFilter(Lang: "config"));
        var meta = Meta.From(_manager.Health(), "indexed", "text");
        return Json.WithListBudget(hits, (items, truncated) => new
        {
            key,
            // Surface the same match grading as search_text so a multi-token key whose parts
            // sit on separate config lines is not presented as a full (precise) hit.
            hits = items.Select(h => new
            {
                path = h.FilePath,
                h.Line,
                text = h.LineText,
                matchKind = h.MatchKind,
                matched = h.MatchKind == "partial" ? h.Matched : null,
            }),
            truncated,
            meta,
        });
    }

    [McpServerTool(Name = "batch_outline")]
    [Description("Outlines for several files at once (types only per file, budget-shared). Use before deciding which files to read.")]
    public string BatchOutline(
        [Description("One to 12 exact workspace-relative paths as comma-separated text or a JSON-array string within the shared 64 KiB input bound; invalid or over-limit input returns bad_request.")] string paths,
        [Description("1 = types only (default), 2 = + members.")] int depth = 1)
    {
        if (NotReady() is { } notReady) return notReady;
        if (!TryParsePathList(paths, BatchOutlinePathLimit,
                out List<string> list, out string? detail))
        {
            return Json.Serialize(new { error = "bad_request", detail });
        }
        var results = list
            .Select(p => System.Text.Json.JsonSerializer.Deserialize<object>(Outline(p, depth), Json.Options)!)
            .ToList();
        return Json.WithListBudget(results, (items, truncated) => new
        {
            outlines = items,
            truncated,
        });
    }

    private const int BatchOutlinePathLimit = 12;

    // ---------------------------------------------------------------- composites

    [McpServerTool(Name = "context_pack")]
    [Description("A compact, deterministic bundle for starting work on a symbol: exact/indexed definition with source, reference summary by project, related tests, owner project edges, and file siblings — within a byte budget. The fastest way to orient before an edit.")]
    public string ContextPack(
        [Description("Symbol name (class/interface/method).")] string name,
        [Description("Optional containing type/namespace fragment to disambiguate.")] string? container = null,
        [Description("Byte budget (default 12288, max 65536).")] int maxBytes = 12288,
        [Description("Semantic definition deadline in ms (default 5000; indexed fallback after).")] int timeoutMs = 5000)
    {
        if (NotReady() is { } notReady) return notReady;
        maxBytes = Math.Clamp(maxBytes, 2048, Json.HardBudgetBytes);
        int deadlineMs = Math.Clamp(timeoutMs, 500, DefinitionDeadlineMaxMs);
        using var q = _manager.OpenQueries();

        // 1. Definition (semantic first, indexed fallback).
        var (target, _, identity) = ResolveSemanticTarget(name, container, null, null, 0, 0);
        SemanticDeclaration? semDecl = null;
        string? semanticFailReason = null;
        string? semanticPartialReason = null;
        if (TestOnlySemanticFailureReason is { } forcedFailure)
        {
            semanticFailReason = forcedFailure;
        }
        else if (target is { } t)
        {
            (semDecl, semanticFailReason, _, semanticPartialReason) = _semantic
                .DefinitionAsync(t.Path, t.Line, t.Column, name, deadlineMs, identity)
                .GetAwaiter().GetResult();
        }
        string? semanticReason = ExpandReason(semanticPartialReason ?? semanticFailReason);
        var indexedDecls = q.SearchSymbols(name, "exact", null, 5,
            includeGenerated: false, language: "cs");
        if (container is { } c)
        {
            indexedDecls = indexedDecls.Where(h =>
                (h.Container?.Contains(c, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (h.Ns?.Contains(c, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        }
        // Same compiled-declaration preference as impact (3tz gate parity): the semantic path is
        // already gated via ResolveSemanticTarget; this indexed fallback wasn't.
        var orphanedIdx = q.OrphanedPaths(indexedDecls.Select(d => d.FilePath).Distinct(StringComparer.Ordinal).ToList());
        var primaryDecl = indexedDecls.FirstOrDefault(d => !orphanedIdx.Contains(d.FilePath)) ?? indexedDecls.FirstOrDefault();
        string? declPath = semDecl?.Declarations.FirstOrDefault()?.Path ?? primaryDecl?.FilePath;
        int declStart = semDecl?.Declarations.FirstOrDefault()?.StartLine ?? primaryDecl?.StartLine ?? 0;
        int declEnd = Math.Min(semDecl?.Declarations.FirstOrDefault()?.EndLine ?? primaryDecl?.EndLine ?? 0, declStart + 60);

        // 2. Primary source snippet.
        object? primarySource = null;
        if (declPath is not null && declStart > 0)
        {
            string? content = q.ContentByPath(declPath);
            if (content is not null)
            {
                var lines = content.Split('\n');
                var slice = lines.Skip(declStart - 1).Take(declEnd - declStart + 1)
                    .Select((l, i) => $"{declStart + i,5}| {l.TrimEnd('\r')}");
                primarySource = new { path = declPath, startLine = declStart, endLine = declEnd, source = string.Join("\n", slice) };
            }
        }

        // 3. Reference summary (indexed — fast).
        var (refTotal, _, _, refGroups) = q.ReferenceCandidates(name, 300, 1);

        // 4. Related tests.
        string? owner = declPath is not null
            ? q.ProjectsContaining(declPath).FirstOrDefault(p => !p.IsTest)?.Name
            : null;
        var tests = q.RelatedTests(name, owner, 4);

        // 5. Owner project edges.
        var edges = owner is not null ? q.ProjectGraph(owner, 1, "both").Take(14).ToList() : new();

        // 6. Siblings (types in the declaration file).
        var siblings = declPath is not null
            ? q.Outline(declPath).Where(s => s.Kind is "class" or "interface" or "struct" or "enum" && s.Name != name)
                .Select(s => new { s.Name, s.Kind, s.StartLine }).Take(10).ToList<object>()
            : new List<object>();

        var meta = Meta.From(TestOnlyContextPackHealth ?? _manager.Health(),
            semDecl is not null && semanticReason is null ? "exact" : "indexed",
            semDecl is not null ? "semantic" : "syntax");
        var omitted = new List<string>();

        object Build(bool dropSiblings, bool dropEdges, bool dropTests, bool dropSource) => new
        {
            name,
            summary = $"{name}: declared in {owner ?? "unknown project"}; {refTotal} candidate references across {refGroups.Count} projects; {tests.Count} related test groups.",
            symbol = semDecl is not null ? SemanticSymbolJson(semDecl) : null,
            partial = semanticReason is not null ? true : (bool?)null,
            partialReason = semanticReason,
            retryRecommended = SemanticRetryRecommended(semanticReason)
                ? true
                : (bool?)null,
            retryHint = SemanticRetryHint(semanticReason, "context_pack", deadlineMs,
                DefinitionDeadlineMaxMs),
            declarations = indexedDecls.Select(SymbolJson),
            primarySource = dropSource ? null : primarySource,
            references = new
            {
                totalCandidates = refTotal,
                topProjects = refGroups.Take(6).Select(g => new
                {
                    project = GroupProject(g.Project),
                    orphaned = GroupOrphaned(g.Project), // was the magic "(no project)" string (bxw)
                    g.Count,
                    isTest = g.IsTestProject,
                }),
                confidence = "indexed",
            },
            relatedTests = dropTests ? null : new
            {
                confidence = "heuristic", // naming/project inference, not a compiler fact
                groups = tests.Select(g => new { project = g.TestProject, g.Reason, signal = g.Signal, g.MatchingFiles }),
            },
            // kind rides only on hintPathReference edges (bxw) — plain ProjectReferences omit it
            // (WhenWritingNull) so the orientation bundle stays compact; unusual coupling is the signal.
            ownerProjectEdges = dropEdges ? null : edges.Select(e => new
            {
                from = e.FromProject,
                to = e.ToProject,
                kind = e.Kind == "assembly" ? EdgeKind(e.Kind) : null,
            }),
            siblings = dropSiblings ? null : siblings,
            omittedBecauseBudget = omitted.Count > 0 ? omitted : null,
            meta,
        };

        // Deterministic budget trim: drop lowest-priority categories in order.
        string json = Json.Serialize(Build(false, false, false, false));
        foreach (var (drop, apply) in new (string, Func<string>)[]
                 {
                     ("siblings", () => Json.Serialize(Build(true, false, false, false))),
                     ("ownerProjectEdges", () => Json.Serialize(Build(true, true, false, false))),
                     ("relatedTests", () => Json.Serialize(Build(true, true, true, false))),
                     ("primarySource", () => Json.Serialize(Build(true, true, true, true))),
                 })
        {
            if (Json.Utf8Bytes(json) <= maxBytes) break;
            omitted.Add(drop);
            json = apply();
        }
        if (Json.Utf8Bytes(json) <= maxBytes) return json;

        string[] fullyOmitted =
        [
            "symbol",
            "declarations",
            "primarySource",
            "references",
            "relatedTests",
            "ownerProjectEdges",
            "siblings",
        ];
        string[]? omittedMeta = meta.IncompleteSourcePaths is { Count: > 0 }
            ? ["incompleteSourcePaths"]
            : null;
        return Json.WithStringBudget(name, maxBytes, (boundedName, nameTruncated) => new
        {
            name = boundedName,
            nameTruncated = nameTruncated ? true : (bool?)null,
            nameBytes = nameTruncated ? Json.Utf8Bytes(name) : (int?)null,
            summary = "Context details were omitted to satisfy maxBytes; retry with a larger maxBytes for the full bundle.",
            partial = semanticReason is not null ? true : (bool?)null,
            partialReason = semanticReason,
            retryRecommended = SemanticRetryRecommended(semanticReason)
                ? true
                : (bool?)null,
            retryHint = SemanticRetryHint(semanticReason, "context_pack", deadlineMs,
                DefinitionDeadlineMaxMs),
            declarations = Array.Empty<object>(),
            omittedBecauseBudget = fullyOmitted,
            meta = new
            {
                meta.IndexStatus,
                meta.IndexVersion,
                meta.IndexedAtUtc,
                meta.LastRefreshUtc,
                meta.PendingChanges,
                meta.Confidence,
                meta.NavigationLayer,
                meta.ConfidenceNote,
                meta.StatusNote,
                meta.Build,
                meta.IndexSchema,
                meta.IndexMode,
                meta.PartialReason,
                meta.IncompleteSourcePathCount,
                meta.IncompleteSourcePathCountLowerBound,
                incompleteSourcePathsTruncated = omittedMeta is not null ||
                    meta.IncompleteSourcePathsTruncated == true
                    ? true
                    : (bool?)null,
                omittedBecauseBudget = omittedMeta,
            },
        }, maxBytes: maxBytes);
    }

    [McpServerTool(Name = "impact")]
    [Description("First-pass blast radius before changing a symbol: reference volume by project, dependent-project count, public API exposure, related tests, and deterministic risk notes. Owner and dependent-project answers are assembly-name-keyed; physical project rows remain separate.")]
    public string Impact(
        [Description("Symbol name to assess. Optional when symbolId given.")] string? name = null,
        [Description("Optional containing type/namespace fragment.")] string? container = null,
        [Description("Resolve by a prior result's handle instead of name: 'idx:NNN~fp' (from search_symbol / symbol_at / definition). Takes precedence over name+container and PINS the primary declaration to that exact row — no name-ambiguity re-disambiguation.")] string? symbolId = null)
    {
        if (NotReady() is { } notReady) return notReady;
        // 5u5 (the P1's last tool): impact was the one symbolId emitter that could not take a
        // handle back, so every follow-up redid name+container disambiguation. A handle PINS the
        // primary declaration (the caller already chose the row — even an orphaned one is their
        // deliberate target); name-based reference counting below is unchanged.
        SymbolHit? pinned = null;
        if (symbolId is { Length: > 0 })
        {
            var (hit, error) = ResolveSymbolIdHandle(symbolId);
            if (error is not null) return error;
            pinned = hit;
            name = hit!.Name;
        }
        if (string.IsNullOrEmpty(name))
        {
            return Json.Serialize(new { error = "bad_request", detail = "Provide 'name' or 'symbolId'." });
        }
        using var q = _manager.OpenQueries();

        var decls = pinned is not null
            ? new List<SymbolHit> { pinned }
            : q.SearchSymbols(name, "exact", null, 10, includeGenerated: true,
                language: "cs");
        if (pinned is null && container is { } c) // a handle outranks container, like references
        {
            decls = decls.Where(h =>
                (h.Container?.Contains(c, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (h.Ns?.Contains(c, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        }
        // Prefer a COMPILED declaration for ownership — the 3tz resolution-gate parity this
        // indexed path never got (field 0.7.4: the ORPHANED Core copy of the flagship interface
        // sorted first, ProjectsContaining(orphanedPath) came back empty, owner stayed null, and
        // transitiveDependentProjects reported 0 on an interface referenced across 91 projects).
        var orphanedDecls = q.OrphanedPaths(decls.Select(d => d.FilePath).Distinct(StringComparer.Ordinal).ToList());
        var primary = decls.FirstOrDefault(d => !orphanedDecls.Contains(d.FilePath)) ?? decls.FirstOrDefault();
        string? owner = primary is not null
            ? q.ProjectsContaining(primary.FilePath).FirstOrDefault(p => !p.IsTest)?.Name
            : null;

        // Physical prod/test split (0ok): the old per-group sums double-counted files linked into
        // several projects, so impact could report more prod+test references than lines exist.
        var (refTotal, prodRefs, testRefs, refGroups) = q.ReferenceCandidates(name, 500, 0);
        int dependents = owner is not null ? q.DependentClosure(owner).Count : 0;
        // Direct-dependent provenance split (bxw, schema v10): a dependent wired ONLY via
        // <Reference>+HintPath (kind 'assembly' on every edge — same-name pair rows can mint two)
        // binds to the last-BUILT dll of the multi-staged build, and ProjectReference-aware
        // tooling (rename, IDE "find dependent projects") won't follow the edge. A dependent with
        // ANY real ProjectReference edge is excluded — that wiring does carry refactors.
        // Grouped by NAME (the graph is name-keyed; pair rows must not count twice).
        var directDependentGroups = owner is null
            ? new List<IGrouping<string, GraphEdge>>()
            : q.ProjectGraph(owner, 1, "upstream").GroupBy(e => e.FromProject, StringComparer.OrdinalIgnoreCase).ToList();
        int hintPathOnlyConsumers = directDependentGroups.Count(g => g.All(e => e.Kind == "assembly"));
        var tests = q.RelatedTests(name, owner, 6);
        bool isPublic = primary?.Accessibility == "public";
        bool isPartial = primary?.IsPartial ?? false;

        var risks = new List<string>();
        if (isPublic && dependents > 0) risks.Add($"Public symbol; {dependents} projects transitively depend on {owner}.");
        if (hintPathOnlyConsumers > 0) risks.Add(
            $"{hintPathOnlyConsumers} of {directDependentGroups.Count} direct dependents consume {owner} only via <Reference>/HintPath (multi-staged build) — they bind to the last-built dll and ProjectReference-aware refactor tooling won't follow those edges.");
        if (refGroups.Count > 10) risks.Add($"Referenced in {refGroups.Count} projects — wide blast radius.");
        if (testRefs == 0 && prodRefs > 0) risks.Add("No test references found — behavior changes are unguarded.");
        if (isPartial) risks.Add("Partial declarations — check all declaration files before editing.");
        if (decls.Count > 1) risks.Add($"{decls.Count} declarations share this name — verify you target the right one (use 'container').");
        if (risks.Count == 0) risks.Add("Narrow surface: few references and dependents detected.");

        return Json.Serialize(new
        {
            name,
            declaration = primary is null ? null : SymbolJson(primary),
            owningProject = owner,
            references = new
            {
                totalCandidates = refTotal,
                production = prodRefs,
                test = testRefs,
                projects = refGroups.Count,
                topProjects = refGroups.Take(8).Select(g => new
                {
                    project = GroupProject(g.Project),
                    orphaned = GroupOrphaned(g.Project), // was the magic "(no project)" string (bxw)
                    g.Count,
                }),
            },
            // Kind split only at depth 1 — transitive stays a single number: a mixed path
            // (projectRef hop then hintPathRef hop) has no honest single per-kind bucket.
            directDependentProjects = owner is null ? null : new
            {
                total = directDependentGroups.Count,
                viaProjectReference = directDependentGroups.Count - hintPathOnlyConsumers,
                viaHintPathOnly = hintPathOnlyConsumers,
            },
            transitiveDependentProjects = dependents,
            // ctx (field): the bare number next to the split READ as an oversight — make the
            // design decision visible in the response, but only when assembly wiring is actually
            // in the picture (all-projectReference graphs have nothing to explain).
            transitiveNote = dependents > 0 && directDependentGroups.Any(g => g.Any(e => e.Kind == "assembly"))
                ? "transitiveDependentProjects is a single count by design: transitive paths can mix projectReference and hintPathReference hops, so a per-kind transitive split would be dishonest — directDependentProjects carries the per-kind split at depth 1."
                : null,
            transitiveNoteId = dependents > 0 && directDependentGroups.Any(g => g.Any(e => e.Kind == "assembly"))
                ? NoteIds.ImpactTransitiveSingleCount : null, // a0b: stable, machine-matchable
            relatedTests = new
            {
                confidence = "heuristic", // naming/project inference, not a compiler fact
                groups = tests.Select(g => new { project = g.TestProject, g.Reason, signal = g.Signal }),
            },
            publicApi = isPublic,
            risks,
            note = "Reference counts are indexed candidates; run references(mode='semantic') for compiler-exact counts before risky changes.",
            meta = Meta.From(_manager.Health(), "indexed", "text"),
        });
    }

    // ---------------------------------------------------------------- shared fallback

    private string IndexedReferencesFallback(string? name, string? reason, string operation,
        int deadlineMs, int maxDeadlineMs)
    {
        if (string.IsNullOrEmpty(name))
        {
            return Json.Serialize(new
            {
                error = "symbol_not_resolved",
                partialReason = reason,
                retryRecommended = SemanticRetryRecommended(reason) ? true : (bool?)null,
                retryHint = SemanticRetryHint(reason, operation, deadlineMs, maxDeadlineMs),
            });
        }
        using var q = _manager.OpenQueries();
        var (total, _, _, groups) = q.ReferenceCandidates(name, 300, 2);
        var meta = Meta.From(_manager.Health(), "indexed", "text");
        return Json.WithListBudget(groups, (items, truncated) => new
        {
            name,
            partialReason = reason,
            retryRecommended = SemanticRetryRecommended(reason) ? true : (bool?)null,
            retryHint = SemanticRetryHint(reason, operation, deadlineMs, maxDeadlineMs),
            note = "Semantic resolution unavailable — indexed whole-identifier candidates instead.",
            totalCandidates = total,
            groups = items.Select(g => new
            {
                // Structured orphan attribution here too (review F1): this fallback serves
                // callers/callees, and it was the ONE group emitter still shipping the magic
                // "(no project)" string after bxw replaced it everywhere else.
                project = GroupProject(g.Project),
                orphaned = GroupOrphaned(g.Project),
                isTest = g.IsTestProject,
                count = g.Count,
                samples = g.Samples.Select(s => new { path = s.FilePath, s.Line, text = s.LineText }),
            }),
            truncated,
            meta,
        });
    }
}
