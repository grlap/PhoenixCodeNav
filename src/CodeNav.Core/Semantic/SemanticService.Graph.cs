using System.Collections.Immutable;
using CodeNav.Core.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace CodeNav.Core.Semantic;

public sealed record SemanticCaller(SemanticDeclaration Caller, List<SemanticLocation> CallSites);

public sealed record SemanticCallee(SemanticDeclaration Callee, List<int> CallLines);

public sealed record SemanticTypeHierarchy(
    SemanticDeclaration Symbol,
    List<SemanticDeclaration> BaseTypes,
    List<SemanticDeclaration> Interfaces,
    List<SemanticDeclaration> DerivedOrImplementing,
    bool ProjectModelUnproven = false);

/// <summary>
/// Owns: call-graph and type-hierarchy operations (split out of SemanticService.cs).
/// Same ownership rules: deadline-bounded, exact-confidence, null + reason on failure.
/// </summary>
public sealed partial class SemanticService
{
    public async Task<(List<SemanticCaller>? Result, ClusterCoverage? Coverage,
        List<string>? SkippedCandidateProjects, List<string>? OutOfGraphCandidates,
        bool ProjectModelUnproven, bool UnresolvedSites, string? FailReason)> CallersAsync(
        string path, int line, int? column, string? nameHint, int maxProjects, int timeoutMs,
        string? declarationIdentity = null)
    {
        using var cts = new CancellationTokenSource(Math.Clamp(timeoutMs, 500, 120000));
        bool clusterLoadInProgress = true;
        var swOp = System.Diagnostics.Stopwatch.StartNew(); // field 48s gap: op wall split
        long loadMs = 0;
        var ownerBox = new SemanticWorkspace.LoadStatsBox(); // epuc.1
        var scanBox = new SemanticWorkspace.LoadStatsBox();
        bool deferredRetentionPending = false;
        try
        {
            using var indexSnapshot = _manager.TryOpenReviewSnapshot(cts.Token);
            if (indexSnapshot is null)
            {
                EmitOpTelemetry("callers", "unresolved", "index_snapshot_unavailable"); // epuc.1
                return (null, null, null, null, false, false, "index_snapshot_unavailable");
            }

            deferredRetentionPending = true;
            var (ownerLease, symbolA, positionProject, ownerCoverage) = await LoadOwnerAndResolveAsync(
                path, line, column, nameHint, cts.Token, indexSnapshot.Queries,
                statsBox: ownerBox, deferRetentionEviction: true,
                declarationIdentity: declarationIdentity).ConfigureAwait(false);
            using var ownerOperation = ownerLease;
            clusterLoadInProgress = false;
            loadMs = swOp.ElapsedMilliseconds; // review q2: progressive stamp (see references)
            if (symbolA is null || positionProject is null)
            {
                string reason = SemanticCoverageReasons.FailedProjects(ownerCoverage)
                    ?? "symbol_not_resolved";
                EmitOpTelemetry("callers", "unresolved", reason, ownerBox.Stats); // epuc.1
                return (null, null, null, null, false, false, reason);
            }
            string owningProject = DeclaringProject(ownerLease!.Solution, symbolA, positionProject);

            clusterLoadInProgress = true;
            var (scanLease, symbol, coverage, skipped, outOfGraph, potentialAccessingProjects) =
                await LoadScanSetAndResolveAsync(
                symbolA.Name, owningProject, positionProject, path, line, column, nameHint, maxProjects,
                indexSnapshot.Queries, cts.Token, statsBox: scanBox,
                declarationIdentity: declarationIdentity,
                projectScope: ReferenceProjectScopeOf(ownerLease.Solution, symbolA, owningProject,
                    indexSnapshot.Queries, cts.Token)).ConfigureAwait(false);
            deferredRetentionPending = false;
            using var scanOperation = scanLease;
            Solution solution = scanLease.Solution;
            clusterLoadInProgress = false;
            loadMs = swOp.ElapsedMilliseconds;
            if (symbol is null)
            {
                string reason = SemanticCoverageReasons.FailedProjects(coverage)
                    ?? "symbol_not_resolved_in_scope";
                EmitOpTelemetry("callers", "unresolved", reason,
                    ownerBox.Stats, scanBox.Stats); // epuc.1
                return (null, null, null, null, false, false, reason);
            }

            List<(ISymbol Symbol, List<Location> Sites)> callers = await FindDirectCallersAsync(
                symbol, scanLease, cts.Token).ConfigureAwait(false);
            var testFlags = ProjectTestFlags();
            var results = new List<SemanticCaller>();
            bool unresolvedSites = await AnyUnresolvedAsync(symbol, solution,
                callers.SelectMany(caller => caller.Sites), cts.Token).ConfigureAwait(false);
            foreach (var info in callers)
            {
                var sites = new List<SemanticLocation>();
                foreach (var loc in info.Sites.Where(l => l.IsInSource).Take(5))
                {
                    var lineSpan = loc.GetLineSpan();
                    string relPath = ToRelPath(lineSpan.Path);
                    string text = (await loc.SourceTree!.GetTextAsync(cts.Token).ConfigureAwait(false))
                        .Lines[lineSpan.StartLinePosition.Line].ToString().Trim();
                    string project = solution.GetDocument(loc.SourceTree)?.Project.Name ?? "";
                    sites.Add(new SemanticLocation(relPath, lineSpan.StartLinePosition.Line + 1, Truncate(text),
                        project, testFlags.TryGetValue(project, out bool t) && t));
                }
                results.Add(new SemanticCaller(Describe(info.Symbol), sites));
            }
            bool projectModelUnproven = IsProjectModelUnproven(symbol, potentialAccessingProjects,
                coverage);
            bool unsupportedLanguageSkipped = coverage.SkippedProjects.Count > 0;
            bool candidateProjectsSkipped = skipped.Count > 0;
            bool failedLoads = coverage.FailedProjects.Count > 0;
            bool coverageIncomplete = coverage.LoadedProjects < coverage.RequestedProjects;
            bool outOfGraphCandidates = outOfGraph.Count > 0;
            bool incomplete = unsupportedLanguageSkipped || candidateProjectsSkipped ||
                failedLoads || coverageIncomplete || outOfGraphCandidates ||
                projectModelUnproven || unresolvedSites;
            string? telemetryReason = SemanticCoverageReasons.Primary(coverage,
                candidateProjectsSkipped: candidateProjectsSkipped,
                outOfGraphCandidates: outOfGraphCandidates,
                projectModelUnproven: projectModelUnproven, unresolvedSites: unresolvedSites);
            EmitOpTelemetry("callers", incomplete ? "partial" : "exact",
                telemetryReason,
                ownerBox.Stats, scanBox.Stats,
                clusterLoadMs: loadMs, queryMs: swOp.ElapsedMilliseconds - loadMs); // epuc.1
            return (results, coverage, skipped, outOfGraph, projectModelUnproven, unresolvedSites,
                null);
        }
        catch (OperationCanceledException)
        {
            // t2b: see DefinitionAsync — a deadline dying during LOAD is warm-up, not a timeout.
            string reason = clusterLoadInProgress ? "cluster_cold_load" : "semantic_timeout";
            EmitOpTelemetry("callers", "degraded", reason, ownerBox.Stats, scanBox.Stats,
                clusterLoadMs: clusterLoadInProgress ? swOp.ElapsedMilliseconds : loadMs,
                queryMs: clusterLoadInProgress ? null : swOp.ElapsedMilliseconds - loadMs); // epuc.1
            return (null, null, null, null, false, false, reason);
        }
        catch (Exception ex)
        {
            _log($"Semantic callers failed: {ex}");
            EmitOpTelemetry("callers", "error", ex.GetType().Name, ownerBox.Stats, scanBox.Stats,
                clusterLoadMs: clusterLoadInProgress ? swOp.ElapsedMilliseconds : loadMs,
                queryMs: clusterLoadInProgress ? null : swOp.ElapsedMilliseconds - loadMs); // epuc.1
            return (null, null, null, null, false, false, $"semantic_error:{ex.GetType().Name}");
        }
        finally
        {
            if (deferredRetentionPending)
                await Workspace.CompleteDeferredRetentionAsync().ConfigureAwait(false);
        }
    }

    private async Task<List<(ISymbol Symbol, List<Location> Sites)>> FindDirectCallersAsync(
        ISymbol symbol, SemanticSolutionLease lease, CancellationToken cancellationToken)
    {
        if (!IsUserDefinedConversion(symbol, cancellationToken))
        {
            return (await SymbolFinder.FindCallersAsync(symbol, lease.Solution,
                    lease.SearchScopeDocuments, cancellationToken).ConfigureAwait(false))
                .Where(caller => caller.IsDirect)
                .Select(caller => (caller.CallingSymbol, caller.Locations.ToList())).ToList();
        }

        // Roslyn finds a conversion only where the code contains a cast.
        ConversionReferenceSearch search = await FindUserDefinedConversionReferencesAsync(
            (IMethodSymbol)symbol, lease.Solution, lease.SearchScope,
            new ReferenceDocumentScopeStatsBox(), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var callers = new Dictionary<ISymbol, List<Location>>(SymbolEqualityComparer.Default);
        foreach (SemanticReferenceSite site in search.Sites)
        {
            SemanticModel? model = await site.Document.GetSemanticModelAsync(cancellationToken)
                .ConfigureAwait(false);
            if (model?.GetEnclosingSymbol(site.Location.SourceSpan.Start, cancellationToken)
                is not { } enclosing) continue;
            ISymbol caller = CallingMember(enclosing);
            if (!callers.TryGetValue(caller, out List<Location>? sites))
                callers.Add(caller, sites = []);
            sites.Add(site.Location);
        }
        return callers.Select(caller => (caller.Key, caller.Value)).ToList();

        // The same members that Roslyn names as callers.
        static ISymbol CallingMember(ISymbol enclosing)
        {
            for (ISymbol? current = enclosing; current is not null; current = current.ContainingSymbol)
            {
                if (current is IMethodSymbol { AssociatedSymbol: { } property }) return property;
                if (current is IFieldSymbol or IPropertySymbol or
                    IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction }) return current;
            }
            return enclosing;
        }
    }

    /// <summary>Whether the compiler could not bind one of these call sites to a single symbol, so
    /// that the call is only a candidate. SymbolFinder knows that about each reference, but leaves it
    /// out of the callers that it derives from them, so the documents with a call are searched once
    /// more.</summary>
    private static async Task<bool> AnyUnresolvedAsync(ISymbol symbol, Solution solution,
        IEnumerable<Location> callSites, CancellationToken cancellationToken)
    {
        HashSet<Location> sites = callSites.ToHashSet();
        ImmutableHashSet<Document> documents = sites
            .Select(site => solution.GetDocument(site.SourceTree)).OfType<Document>()
            .ToImmutableHashSet();
        if (documents.IsEmpty) return false;
        IEnumerable<ReferencedSymbol> references = await SymbolFinder.FindReferencesAsync(
            symbol, solution, documents, cancellationToken).ConfigureAwait(false);
        return references.SelectMany(reference => reference.Locations).Any(reference =>
            IsUnresolved(reference.CandidateReason) && sites.Contains(reference.Location));
    }

    public async Task<(List<SemanticCallee>? Result, ClusterCoverage? Coverage,
        bool ProjectModelUnproven, bool UnresolvedSites, string? FailReason)> CalleesAsync(
        string path, int line, int? column, string? nameHint, int timeoutMs,
        string? declarationIdentity = null)
    {
        using var cts = new CancellationTokenSource(Math.Clamp(timeoutMs, 500, 120000));
        bool loadCompleted = false; // t2b: cold-cluster warm-up vs real scan timeout
        var swOp = System.Diagnostics.Stopwatch.StartNew(); // field 48s gap: op wall split
        long loadMs = 0;
        var ownerBox = new SemanticWorkspace.LoadStatsBox(); // epuc.1
        try
        {
            using var indexSnapshot = _manager.TryOpenReviewSnapshot(cts.Token);
            if (indexSnapshot is null)
            {
                EmitOpTelemetry("callees", "unresolved", "index_snapshot_unavailable"); // epuc.1
                return (null, null, false, false, "index_snapshot_unavailable");
            }
            var (ownerLease, symbol, owningProject, coverage) = await LoadOwnerAndResolveAsync(
                path, line, column, nameHint, cts.Token, indexSnapshot.Queries,
                statsBox: ownerBox, declarationIdentity: declarationIdentity).ConfigureAwait(false);
            using var ownerOperation = ownerLease;
            Solution? solution = ownerLease?.Solution;
            loadCompleted = true;
            loadMs = swOp.ElapsedMilliseconds;
            if (symbol is null || solution is null)
            {
                string reason = SemanticCoverageReasons.FailedProjects(coverage)
                    ?? "symbol_not_resolved";
                EmitOpTelemetry("callees", "unresolved", reason, ownerBox.Stats); // epuc.1
                return (null, coverage, false, false, reason);
            }

            var byTarget = new Dictionary<ISymbol, List<int>>(SymbolEqualityComparer.Default);
            bool unresolvedSites = false;
            foreach (var syntaxRef in symbol.DeclaringSyntaxReferences)
            {
                var node = await syntaxRef.GetSyntaxAsync(cts.Token).ConfigureAwait(false);
                var declDoc = solution.GetDocument(syntaxRef.SyntaxTree);
                if (declDoc is null) continue;
                var model = await declDoc.GetSemanticModelAsync(cts.Token).ConfigureAwait(false);
                if (model is null) continue;

                foreach (var call in node.DescendantNodes().Where(n =>
                             n is InvocationExpressionSyntax or ObjectCreationExpressionSyntax))
                {
                    SymbolInfo bound = model.GetSymbolInfo(call, cts.Token);
                    var target = bound.Symbol ?? bound.CandidateSymbols.FirstOrDefault();
                    if (target is null) continue;
                    if (target.Kind is not (SymbolKind.Method or SymbolKind.Property)) continue;
                    unresolvedSites |= IsUnresolved(bound.CandidateReason);
                    int callLine = syntaxRef.SyntaxTree.GetLineSpan(call.Span).StartLinePosition.Line + 1;
                    (byTarget.TryGetValue(target, out var lines) ? lines : byTarget[target] = new()).Add(callLine);
                }
            }

            var results = byTarget
                .Select(kv => new SemanticCallee(Describe(kv.Key), kv.Value.Distinct().Take(8).ToList()))
                .OrderBy(c => c.Callee.SymbolDisplay, StringComparer.Ordinal)
                .ToList();
            bool projectModelUnproven = owningProject is not null &&
                (coverage?.UnprovenCompilerInputs?.ContainsKey(owningProject) == true ||
                 byTarget.Keys.Any(target =>
                     IsProjectModelUnproven(target, [owningProject], coverage)));
            bool unsupportedLanguageSkipped = coverage is { SkippedProjects.Count: > 0 };
            bool failedLoads = coverage is { FailedProjects.Count: > 0 };
            bool coverageIncomplete = coverage is not null &&
                coverage.LoadedProjects < coverage.RequestedProjects;
            bool incomplete = unsupportedLanguageSkipped || failedLoads || coverageIncomplete ||
                projectModelUnproven || unresolvedSites;
            string? telemetryReason = SemanticCoverageReasons.Primary(coverage,
                projectModelUnproven: projectModelUnproven, unresolvedSites: unresolvedSites);
            EmitOpTelemetry("callees", incomplete ? "partial" : "exact",
                telemetryReason, ownerBox.Stats,
                clusterLoadMs: loadMs, queryMs: swOp.ElapsedMilliseconds - loadMs); // epuc.1
            return (results, coverage, projectModelUnproven, unresolvedSites, null);
        }
        catch (OperationCanceledException)
        {
            // t2b: see DefinitionAsync — a deadline dying during LOAD is warm-up, not a timeout.
            string reason = loadCompleted ? "semantic_timeout" : "cluster_cold_load";
            EmitOpTelemetry("callees", "degraded", reason, ownerBox.Stats,
                clusterLoadMs: loadCompleted ? loadMs : swOp.ElapsedMilliseconds,
                queryMs: loadCompleted ? swOp.ElapsedMilliseconds - loadMs : null); // epuc.1
            return (null, null, false, false, reason);
        }
        catch (Exception ex)
        {
            _log($"Semantic callees failed: {ex}");
            // Shape parity with the two-phase ops (review q2-r2): in-load error = whole wall.
            EmitOpTelemetry("callees", "error", ex.GetType().Name, ownerBox.Stats,
                clusterLoadMs: loadCompleted ? loadMs : swOp.ElapsedMilliseconds,
                queryMs: loadCompleted ? swOp.ElapsedMilliseconds - loadMs : null); // epuc.1
            return (null, null, false, false, $"semantic_error:{ex.GetType().Name}");
        }
    }

    public async Task<(SemanticTypeHierarchy? Result, ClusterCoverage? Coverage,
        List<string>? SkippedCandidateProjects, string? FailReason)> TypeHierarchyAsync(
        string path, int line, int? column, string? nameHint, int maxProjects, int timeoutMs,
        int? arityHint = null,
        SemanticColdStartTimingBox? coldStartTiming = null,
        string? declarationIdentity = null)
    {
        coldStartTiming ??= new SemanticColdStartTimingBox();
        using var cts = new CancellationTokenSource(Math.Clamp(timeoutMs, 500, 120000));
        bool clusterLoadInProgress = true;
        var swOp = System.Diagnostics.Stopwatch.StartNew(); // field 48s gap: op wall split
        long loadMs = 0;
        var ownerBox = new SemanticWorkspace.LoadStatsBox(); // epuc.1
        var scanBox = new SemanticWorkspace.LoadStatsBox();
        var planning = new SemanticPlanningStats(); // epuc.3
        bool deferredRetentionPending = false;
        try
        {
            using var indexSnapshot = _manager.TryOpenReviewSnapshot(cts.Token);
            if (indexSnapshot is null)
            {
                EmitOpTelemetry("type_hierarchy", "unresolved", "index_snapshot_unavailable",
                    semanticColdStart: coldStartTiming.Publish(
                        swOp.ElapsedMilliseconds)); // epuc.1
                return (null, null, null, "index_snapshot_unavailable");
            }

            deferredRetentionPending = true;
            var (ownerLease, symbolA, positionProject, ownerCoverage) = await LoadOwnerAndResolveAsync(
                path, line, column, nameHint, cts.Token, indexSnapshot.Queries, arityHint,
                statsBox: ownerBox, deferRetentionEviction: true,
                declarationIdentity: declarationIdentity, coldStartTiming: coldStartTiming)
                .ConfigureAwait(false);
            using var ownerOperation = ownerLease;
            clusterLoadInProgress = false;
            loadMs = swOp.ElapsedMilliseconds; // review q2: progressive stamp (see references)
            if (symbolA is null || positionProject is null)
            {
                string reason = SemanticCoverageReasons.FailedProjects(ownerCoverage)
                    ?? "symbol_not_resolved";
                EmitOpTelemetry("type_hierarchy", "unresolved", reason, ownerBox.Stats,
                    semanticColdStart: coldStartTiming.Publish(
                        loadMs, ownerBox.Stats)); // epuc.1
                return (null, null, null, reason);
            }
            if (symbolA is not INamedTypeSymbol)
            {
                EmitOpTelemetry("type_hierarchy", "unresolved", "not_a_type", ownerBox.Stats,
                    semanticColdStart: coldStartTiming.Publish(
                        loadMs, ownerBox.Stats)); // epuc.1
                return (null, null, null, "not_a_type");
            }
            string owningProject = DeclaringProject(ownerLease!.Solution, symbolA, positionProject);

            // Implementer seeds, same as ImplementationsAsync (field 0.7.0: type_hierarchy showed
            // 8 exact hits with coverage 1/1 — the hits were RESIDUE from a prior implementations
            // call's loads, not this call's own discovery; unseeded, a cold type_hierarchy on a
            // cross-project interface finds nothing). Seeding makes it self-sufficient AND makes
            // coverage describe the projects this answer actually needed.
            // jj1q: transitive-closure seeds (see ImplementationsAsync — level-1 seeding
            // was a correctness hole for deep chains, not just a perf ceiling).
            var typeA = (INamedTypeSymbol)symbolA;
            planning.ImplementationClosure = new ImplementationClosureStatsBox();
            var swClosure = System.Diagnostics.Stopwatch.StartNew();
            var typeClosure = indexSnapshot.Queries.TransitiveImplementationClosure(
                typeA.Name, typeA.Arity, out bool closureCapped,
                maxTypes: Math.Max(1, TestOnlyImplementationClosureMaxTypes ?? 2000),
                cancellationToken: cts.Token,
                statsBox: planning.ImplementationClosure);
            long closureMs = swClosure.ElapsedMilliseconds;
            planning.SeedDiscoveryMode = closureCapped
                ? "dependentClosure"
                : "closureOwners";
            planning.SeedInputs = closureCapped ? null : typeClosure.Count;
            List<string> implementerSeeds;
            var swSeeds = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                implementerSeeds = closureCapped
                    ? CompleteDependentSeeds(indexSnapshot.Queries, owningProject)
                    : ClosureSeedProjects(indexSnapshot.Queries, typeClosure);
            }
            finally
            {
                planning.SeedDiscoveryMs = swSeeds.Elapsed.TotalMilliseconds;
            }
            planning.SeedProjects = implementerSeeds.Count;

            clusterLoadInProgress = true;
            var (scanLease, symbol, coverage, skipped, _, potentialAccessingProjects) =
                await LoadScanSetAndResolveAsync(
                symbolA.Name, owningProject, positionProject, path, line, column, nameHint, maxProjects,
                indexSnapshot.Queries, cts.Token, implementerSeeds, arityHint,
                statsBox: scanBox, planStatsBox: planning.ScanSet,
                declarationIdentity: declarationIdentity,
                coldStartTiming: coldStartTiming).ConfigureAwait(false);
            deferredRetentionPending = false;
            using var scanOperation = scanLease;
            Solution solution = scanLease.Solution;
            clusterLoadInProgress = false;
            loadMs = swOp.ElapsedMilliseconds;
            if (symbol is not INamedTypeSymbol type)
            {
                string why = symbol is null
                    ? SemanticCoverageReasons.FailedProjects(coverage)
                      ?? "symbol_not_resolved_in_scope"
                    : "not_a_type";
                EmitOpTelemetry("type_hierarchy", "unresolved", why, ownerBox.Stats, scanBox.Stats,
                    planning: planning,
                    semanticColdStart: coldStartTiming.Publish(
                        loadMs, ownerBox.Stats, scanBox.Stats)); // epuc.1 + epuc.3
                return (null, null, null, why);
            }

            var baseTypes = new List<SemanticDeclaration>();
            for (var b = type.BaseType; b is not null && b.SpecialType != SpecialType.System_Object; b = b.BaseType)
                baseTypes.Add(Describe(b));
            var interfaces = type.AllInterfaces.Select(i => Describe((ISymbol)i)).ToList();

            var down = new List<SemanticDeclaration>();
            // jj1q: closure-verified downward direction — same walk as implementations (the
            // global SymbolFinder scan materialized all loaded compilations; field row 83 was
            // type_hierarchy blowing its deadline on exactly this).
            object? queryStages;
            if (!closureCapped)
            {
                var verification = await VerifyClosureImplementersAsync(type, solution,
                    scanLease.SearchScope, typeClosure,
                    impl => down.Add(Describe(impl)),
                    cts.Token, coldStartTiming).ConfigureAwait(false);
                queryStages = new
                {
                    path = "closure_verified",
                    closureMs,
                    verifyMs = verification.VerifyMs,
                    candidates = typeClosure.Count,
                    verified = verification.Verified,
                    documentCandidates = verification.DocumentCandidates,
                    declarationsMatched = verification.DeclarationsMatched,
                    symbolsResolved = verification.SymbolsResolved,
                    directBaseLinks = verification.DirectBaseLinks,
                    errorDirectBaseLinks = verification.ErrorDirectBaseLinks,
                    targetDirectMatches = verification.TargetDirectMatches,
                };
            }
            else
            {
                if (type.TypeKind == TypeKind.Interface)
                {
                    var impls = await SymbolFinder.FindImplementationsAsync(type, solution, projects: scanLease.SearchScope, cancellationToken: cts.Token).ConfigureAwait(false);
                    down.AddRange(impls.OfType<ISymbol>().Select(Describe));
                }
                else
                {
                    var derived = await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive: true, projects: scanLease.SearchScope, cancellationToken: cts.Token).ConfigureAwait(false);
                    down.AddRange(derived.OfType<ISymbol>().Select(Describe));
                }
                queryStages = new { path = "exhaustive_fallback", closureCapped };
            }

            // Review r2: materialize BEFORE the emit — see DefinitionAsync.
            string[] deniedBases = ProjectsWithAnInaccessibleBase(type);
            if (deniedBases.Length > 0)
                coverage = coverage with
                {
                    UnprovenFriendAssemblyProjects = (coverage.UnprovenFriendAssemblyProjects ?? [])
                        .Union(deniedBases, StringComparer.OrdinalIgnoreCase).ToList(),
                };
            bool projectModelUnproven = deniedBases.Length > 0 ||
                IsProjectModelUnproven(type, potentialAccessingProjects, coverage);
            var payload = new SemanticTypeHierarchy(
                Describe(type), baseTypes, interfaces, down, projectModelUnproven);
            bool unsupportedLanguageSkipped = coverage.SkippedProjects.Count > 0;
            bool candidateProjectsSkipped = skipped.Count > 0;
            bool failedLoads = coverage.FailedProjects.Count > 0;
            bool coverageIncomplete = coverage.LoadedProjects < coverage.RequestedProjects;
            bool incomplete = unsupportedLanguageSkipped || candidateProjectsSkipped ||
                failedLoads || coverageIncomplete || projectModelUnproven;
            string? telemetryReason = SemanticCoverageReasons.Primary(coverage,
                candidateProjectsSkipped: candidateProjectsSkipped,
                projectModelUnproven: projectModelUnproven);
            EmitOpTelemetry("type_hierarchy", incomplete ? "partial" : "exact",
                telemetryReason,
                ownerBox.Stats, scanBox.Stats,
                clusterLoadMs: loadMs, queryMs: swOp.ElapsedMilliseconds - loadMs,
                queryStages: queryStages, planning: planning,
                semanticColdStart: coldStartTiming.Publish(
                    loadMs, ownerBox.Stats, scanBox.Stats)); // epuc.1 + jj1q + epuc.3 stages
            return (payload, coverage, skipped, null);
        }
        catch (OperationCanceledException)
        {
            // t2b: see DefinitionAsync — a deadline dying during LOAD is warm-up, not a timeout.
            string reason = clusterLoadInProgress ? "cluster_cold_load" : "semantic_timeout";
            EmitOpTelemetry("type_hierarchy", "degraded", reason, ownerBox.Stats, scanBox.Stats,
                clusterLoadMs: clusterLoadInProgress ? swOp.ElapsedMilliseconds : loadMs,
                queryMs: clusterLoadInProgress ? null : swOp.ElapsedMilliseconds - loadMs,
                planning: planning,
                semanticColdStart: coldStartTiming.Publish(
                    clusterLoadInProgress ? swOp.ElapsedMilliseconds : loadMs,
                    ownerBox.Stats, scanBox.Stats)); // epuc.1 + epuc.3
            return (null, null, null, reason);
        }
        catch (Exception ex)
        {
            _log($"Semantic type hierarchy failed: {ex}");
            EmitOpTelemetry("type_hierarchy", "error", ex.GetType().Name, ownerBox.Stats, scanBox.Stats,
                clusterLoadMs: clusterLoadInProgress ? swOp.ElapsedMilliseconds : loadMs,
                queryMs: clusterLoadInProgress ? null : swOp.ElapsedMilliseconds - loadMs,
                planning: planning,
                semanticColdStart: coldStartTiming.Publish(
                    clusterLoadInProgress ? swOp.ElapsedMilliseconds : loadMs,
                    ownerBox.Stats, scanBox.Stats)); // epuc.1 + epuc.3 review F3
            return (null, null, null, $"semantic_error:{ex.GetType().Name}");
        }
        finally
        {
            if (deferredRetentionPending)
                await Workspace.CompleteDeferredRetentionAsync().ConfigureAwait(false);
        }
    }
}
