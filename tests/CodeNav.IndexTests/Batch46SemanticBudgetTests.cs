using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using CodeNav.Core.Discovery;
using CodeNav.Core.Indexing;
using CodeNav.Core.Semantic;
using CodeNav.Mcp;

namespace CodeNav.Tests;

/// <summary>Large-repository semantic candidate-budget regressions.</summary>
public class Batch46SemanticBudgetTests
{
    [Theory]
    [InlineData(nameof(NavigationTools.Implementations))]
    [InlineData(nameof(NavigationTools.References))]
    [InlineData(nameof(NavigationTools.Callers))]
    [InlineData(nameof(NavigationTools.TypeHierarchy))]
    public void SemanticToolsShareTheLargeRepositoryDefault(string methodName)
    {
        MethodInfo method = Assert.Single(typeof(NavigationTools).GetMethods(),
            candidate => candidate.Name == methodName);
        ParameterInfo parameter = Assert.Single(method.GetParameters(),
            candidate => candidate.Name == "maxProjects");

        Assert.Equal(SemanticService.DefaultCandidateProjectBudget, parameter.DefaultValue);
        string description = Assert.IsType<DescriptionAttribute>(
            parameter.GetCustomAttribute<DescriptionAttribute>()).Description;
        Assert.Contains("0 (default) loads all matching projects", description, StringComparison.Ordinal);
        Assert.Contains("positive value opts into a bound", description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, int.MaxValue)]
    [InlineData(1, 1)]
    [InlineData(128, 128)]
    [InlineData(512, 512)]
    [InlineData(513, 513)]
    [InlineData(2_001, 2_001)]
    [InlineData(10_000, 10_000)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void CandidateProjectBudgetHasNoPhoenixImposedMaximum(int requested, int expected)
        => Assert.Equal(expected, SemanticService.NormalizeCandidateProjectBudget(requested));

    [Fact]
    public void CandidateDiscoveryEnumeratesProjectsBeyondFormerFileAndSeedCaps()
    {
        const int projectCount = 2_001;
        string root = Directory.CreateTempSubdirectory("codenav-candidate-budget").FullName;
        string dbPath = Path.Combine(root, "candidates.db");
        try
        {
            using (var store = new IndexStore(dbPath, createNew: true))
            using (var transaction = store.BeginTransaction())
            {
                for (int i = 0; i < projectCount; i++)
                {
                    string projectName = $"P{i:D4}";
                    long projectId = store.InsertProject(transaction, new ParsedProject(
                        RelPath: $"{projectName}/{projectName}.csproj",
                        Name: projectName,
                        Style: "sdk",
                        Guid: null,
                        TargetFrameworks: "net10.0",
                        IsTest: false,
                        ProjectRefRelPaths: [],
                        PackageRefs: [],
                        ExplicitCompileItems: null,
                        AssemblyRefs: [],
                        LoadStatus: "parsed"));
                    string content = $"public sealed class Impl{i:D4} : IProbe {{ }}";
                    long fileId = store.InsertFile(transaction,
                        $"{projectName}/Impl{i:D4}.cs", content.Length, 0, (ulong)(i + 1),
                        "cs", 1, isGenerated: false, hasTestAttrs: false);
                    store.InsertContent(transaction, fileId, content);
                    store.InsertSymbols(transaction, fileId,
                    [
                        new SymbolRow(
                            OrdinalInFile: 0,
                            ParentOrdinal: -1,
                            Kind: "class",
                            Name: $"Impl{i:D4}",
                            Namespace: null,
                            Container: null,
                            Signature: $"public sealed class Impl{i:D4} : IProbe",
                            Accessibility: "public",
                            StartLine: 1,
                            EndLine: 1,
                            IsPartial: false,
                            Arity: 0,
                            AttrMarkers: null,
                            BaseTypes: [new BaseTypeIdentity("IProbe", 0)])
                    ]);
                    store.InsertCompileItem(transaction, projectId, fileId);
                }
                transaction.Commit();
            }

            using var queries = new IndexQueries(dbPath);
            var textCandidates = queries.CandidateProjectsForName("IProbe");
            Assert.Equal(projectCount, textCandidates.Count);
            Assert.Contains(textCandidates, candidate => candidate.Project == "P2000");

            var implementationCandidates = queries.ImplementationCandidateProjects("IProbe");
            Assert.Equal(projectCount, implementationCandidates.Count);
            Assert.Contains("P2000", implementationCandidates);
        }
        finally
        {
            TestWorkspaceCleanup.ClearIndexPools(root);
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public async Task DefaultBudgetLoadsImplementersBeyondTheFormerTwentyFourProjectWindow()
    {
        const int implementerCount = 54;
        string root = Directory.CreateTempSubdirectory("codenav-semantic-budget").FullName;
        try
        {
            WriteWorkspace(root, implementerCount);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 30_000), "index did not become queryable");

            SymbolHit target;
            using (var queries = manager.OpenQueries())
            {
                target = Assert.Single(queries.SearchSymbols(
                    "IBudgetProbe", "exact", new[] { "interface" }, 10));
            }

            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            if (!semantic.FrameworkRefsAvailable) return;

            // n7ly: startup publishes queryability before its queued freshness sweep has
            // necessarily completed. Under full-suite CPU pressure that sweep can hold the
            // snapshot epoch beyond the bounded acquisition window, whose contract is retry.
            // Retry only the two documented transient semantic states; a stable wrong result
            // or any other failure reason still reaches the decisive assertions below.
            var implementationAttempt = await SemanticRetry.UntilAsync(
                () => semantic.ImplementationsAsync(
                    target.FilePath,
                    target.StartLine,
                    column: null,
                    nameHint: target.Name,
                    maxProjects: SemanticService.DefaultCandidateProjectBudget,
                    timeoutMs: 120_000),
                outcome => outcome.Result is not null ||
                    !SemanticRetry.IsDocumentedTransient(outcome.FailReason));
            (SemanticImplementations? result, string? reason) = implementationAttempt;

            Assert.True(result is not null, $"semantic implementations failed: {reason}");
            Assert.False(result!.DeadlineExhausted);
            Assert.Equal(implementerCount, result.Implementations.Count);
            Assert.Empty(result.Coverage.SkippedProjects);
            Assert.True(result.Coverage.RequestedProjects >= implementerCount + 1);
        }
        finally
        {
            TestWorkspaceCleanup.ClearIndexPools(root);
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public async Task TypeHierarchyAndImplementationsLoadTheSameEightCandidatesInOneIndexEpoch()
    {
        const int implementerCount = 8;
        string root = Directory.CreateTempSubdirectory("codenav-semantic-parity").FullName;
        try
        {
            WriteWorkspace(root, implementerCount);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 30_000), manager.Health().Error);
            string? indexVersion = manager.Health().IndexVersion;

            SymbolHit target;
            using (var queries = manager.OpenQueries())
            {
                target = Assert.Single(queries.SearchSymbols(
                    "IBudgetProbe", "exact", new[] { "interface" }, 10));
            }

            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            if (!semantic.FrameworkRefsAvailable) return;

            var hierarchyAttempt = await SemanticRetry.UntilAsync(
                () => semantic.TypeHierarchyAsync(
                        target.FilePath, target.StartLine, column: null, nameHint: target.Name,
                        maxProjects: SemanticService.DefaultCandidateProjectBudget,
                        timeoutMs: 120_000),
                outcome => outcome.Result is not null ||
                    !SemanticRetry.IsDocumentedTransient(outcome.FailReason),
                attempts: 4);
            (SemanticTypeHierarchy? hierarchy, ClusterCoverage? hierarchyCoverage,
                List<string>? hierarchySkipped, string? hierarchyReason) = hierarchyAttempt;
            Assert.True(hierarchy is not null, $"semantic hierarchy failed: {hierarchyReason}");
            Assert.Null(hierarchyReason);
            Assert.Equal(implementerCount, hierarchy!.DerivedOrImplementing.Count);
            AssertCompleteCandidateCoverage(hierarchyCoverage, hierarchySkipped);

            var implementationsAttempt = await SemanticRetry.UntilAsync(
                () => semantic.ImplementationsAsync(
                    target.FilePath, target.StartLine, column: null, nameHint: target.Name,
                    maxProjects: SemanticService.DefaultCandidateProjectBudget,
                    timeoutMs: 120_000),
                outcome => outcome.Result is not null ||
                    !SemanticRetry.IsDocumentedTransient(outcome.FailReason),
                attempts: 4);
            (SemanticImplementations? implementations, string? implementationsReason) =
                implementationsAttempt;
            Assert.True(implementations is not null,
                $"semantic implementations failed: {implementationsReason}");
            Assert.Null(implementationsReason);
            Assert.Equal(implementerCount, implementations!.Implementations.Count);
            AssertCompleteCandidateCoverage(implementations.Coverage,
                implementations.SkippedCandidateProjects);
            Assert.Equal(indexVersion, manager.Health().IndexVersion);

            static void AssertCompleteCandidateCoverage(ClusterCoverage? coverage,
                IReadOnlyCollection<string>? skipped)
            {
                ClusterCoverage complete = Assert.IsType<ClusterCoverage>(coverage);
                Assert.Equal(implementerCount + 1, complete.RequestedProjects);
                Assert.Equal(complete.RequestedProjects, complete.LoadedProjects);
                Assert.Empty(complete.FailedProjects);
                Assert.Empty(complete.SkippedProjects);
                Assert.Empty(skipped ?? []);
            }
        }
        finally
        {
            TestWorkspaceCleanup.ClearIndexPools(root);
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public void ExplicitBudgetReportsPartialAcrossExactSemanticListTools()
    {
        string root = Directory.CreateTempSubdirectory("codenav-semantic-partial").FullName;
        try
        {
            WriteWorkspace(root, implementerCount: 4);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 30_000), "index did not become queryable");

            using (var probe = new SemanticService(manager, enableRoslynPersistence: false))
            {
                if (!probe.FrameworkRefsAvailable) return;
            }

            JsonElement implementations = Invoke(tools => tools.Implementations(
                name: "IBudgetProbe", maxProjects: 1, timeoutMs: 120_000));
            AssertPartial(implementations);
            Assert.False(implementations.TryGetProperty("likelyImplementation", out _));

            JsonElement hierarchy = Invoke(tools => tools.TypeHierarchy(
                name: "IBudgetProbe", maxProjects: 1, timeoutMs: 120_000));
            AssertPartial(hierarchy);

            JsonElement callers = Invoke(tools => tools.Callers(
                name: "Run", maxProjects: 1, timeoutMs: 120_000));
            AssertPartial(callers);

            using (var referenceSemantic = new SemanticService(manager, enableRoslynPersistence: false))
            {
                var referenceTools = new NavigationTools(manager, referenceSemantic);
                JsonElement references = SemanticRetry.ParseWithRetry(
                    () => referenceTools.References(name: "Run", maxProjects: 1,
                        timeoutMs: 120_000),
                    json => json.TryGetProperty("partialReason", out JsonElement reason) &&
                            (reason.GetString() ?? "").Contains(
                                "candidate_cluster_bounded", StringComparison.Ordinal),
                    "bounded reference census");
                Assert.True(references.GetProperty("partial").GetBoolean());
                Assert.True(references.GetProperty("totalIsLowerBound").GetBoolean());
                Assert.StartsWith("at least ", references.GetProperty("summary").GetString());
                Assert.Equal("indexed", references.GetProperty("meta")
                    .GetProperty("confidence").GetString());
                Assert.NotEmpty(references.GetProperty("skippedCandidateProjects")
                    .EnumerateArray());
            }

            JsonElement Invoke(Func<NavigationTools, string> invoke)
            {
                using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
                var tools = new NavigationTools(manager, semantic);
                // n7ly: the deliberate budget-partial answers at EXACT confidence; transient
                // degrades do not — retry rides them out (a fresh cold cluster per Invoke made
                // this the suite's most cold-load-exposed site, red at 1.17s under load).
                return SemanticRetry.ParseExactWithRetry(() => invoke(tools));
            }

            static void AssertPartial(JsonElement response)
            {
                Assert.True(response.GetProperty("partial").GetBoolean());
                Assert.Equal("candidate_cluster_bounded",
                    response.GetProperty("partialReason").GetString()!.Split(':')[0]);
                Assert.NotEmpty(response.GetProperty("skippedCandidateProjects").EnumerateArray());
                Assert.Equal("exact", response.GetProperty("meta").GetProperty("confidence").GetString());
            }
        }
        finally
        {
            TestWorkspaceCleanup.ClearIndexPools(root);
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public void MandatoryOwnerClosureDoesNotCreateFalsePartialCoverage()
    {
        string root = Directory.CreateTempSubdirectory("codenav-semantic-owner-coverage").FullName;
        try
        {
            WriteWorkspace(root, implementerCount: 1);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 30_000), manager.Health().Error);
            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            if (!semantic.FrameworkRefsAvailable) return;
            var tools = new NavigationTools(manager, semantic);
            using JsonDocument document = JsonDocument.Parse(SemanticRetry.ParseExactWithRetry( // n7ly sweep
                () => tools.Implementations(name: "IBudgetProbe", maxProjects: 1, timeoutMs: 120_000)).GetRawText());
            JsonElement response = document.RootElement;

            Assert.Equal("exact", response.GetProperty("meta").GetProperty("confidence").GetString());
            Assert.Single(response.GetProperty("implementations").EnumerateArray());
            Assert.False(response.TryGetProperty("partial", out _));
            Assert.False(response.TryGetProperty("skippedCandidateProjects", out _));
            Assert.EndsWith("Impl000", response.GetProperty("likelyImplementation").GetString(),
                StringComparison.Ordinal);
        }
        finally
        {
            TestWorkspaceCleanup.ClearIndexPools(root);
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Theory]
    [InlineData("implementations")]
    [InlineData("groups")]
    [InlineData("callers")]
    [InlineData("derivedOrImplementing")]
    public void SemanticAuxiliaryProjectSamplesHonorTheHardResponseBudget(string resultField)
    {
        var skipped = Enumerable.Range(0, 2_001)
            .Select(i => $"Project_{i:D4}_{new string('x', 96)}")
            .ToList();
        string json = Json.WithAuxiliaryListBudget(new List<int> { 1 }, skipped,
            (items, truncated, sample, sampleTruncated) => new Dictionary<string, object?>
            {
                [resultField] = items,
                ["truncated"] = truncated,
                ["skippedCandidateProjects"] = sample,
                ["skippedCandidateProjectCount"] = skipped.Count,
                ["skippedCandidateProjectsTruncated"] = sampleTruncated,
            });

        Assert.True(Json.Utf8Bytes(json) <= Json.HardBudgetBytes,
            $"{resultField} response used {Json.Utf8Bytes(json)} bytes");
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement response = document.RootElement;
        Assert.Equal(skipped.Count,
            response.GetProperty("skippedCandidateProjectCount").GetInt32());
        Assert.True(response.GetProperty("skippedCandidateProjectsTruncated").GetBoolean());
        Assert.InRange(response.GetProperty("skippedCandidateProjects").GetArrayLength(), 1, 16);
    }

    [Fact]
    public void CompleteSemanticIdentityExceptionStartsOnlyAboveOrdinaryBoundary()
    {
        int emptyEnvelopeBytes = Json.Utf8Bytes(Json.Serialize(new { identity = "" }));
        int identityBytesAtBoundary = Json.HardBudgetBytes - emptyEnvelopeBytes;
        string completeIdentity = new('x', identityBytesAtBoundary);
        string atBoundary = Json.Serialize(new { identity = completeIdentity });
        Assert.Equal(Json.HardBudgetBytes, Json.Utf8Bytes(atBoundary));
        Assert.Equal(atBoundary, Json.WithCompleteSemanticIdentity(atBoundary));

        string overBoundaryIdentity = completeIdentity + "x";
        string overBoundary = Json.Serialize(new { identity = overBoundaryIdentity });
        Assert.Equal(Json.HardBudgetBytes + 1, Json.Utf8Bytes(overBoundary));
        string wrapped = Json.WithCompleteSemanticIdentity(overBoundary);
        using JsonDocument document = JsonDocument.Parse(wrapped);
        JsonElement response = document.RootElement;
        Assert.Equal(overBoundaryIdentity, response.GetProperty("identity").GetString());
        JsonElement budget = response.GetProperty("responseBudget");
        Assert.Equal(Json.Utf8Bytes(wrapped),
            budget.GetProperty("serializedBytes").GetInt32());
        Assert.Equal("indivisible_semantic_identity",
            budget.GetProperty("reason").GetString());
    }

    [Fact]
    public void OptionalSemanticDeclarationPathsCannotTriggerIdentityException()
    {
        var declarations = Enumerable.Range(0, 20)
            .Select(index => new
            {
                path = $"Generated/{index:D2}/{new string('x', 4_000)}.cs",
                startLine = index + 1,
                endLine = index + 1,
                project = "P",
            })
            .ToArray();
        string oversized = Json.Serialize(new
        {
            symbol = new
            {
                display = "BudgetProbe",
                documentationCommentId = "T:BudgetProbe",
                kind = "NamedType",
                declarations,
                declarationsTotal = 22,
                declarationsReturned = declarations.Length,
                declarationsTruncated = "more than 20 declaration sites",
                declarationsNoteId = NoteIds.SemanticDeclarationSitesBudget,
            },
            totalReferences = 0,
        });
        Assert.True(Json.Utf8Bytes(oversized) > Json.HardBudgetBytes);

        string bounded = Json.WithCompleteSemanticIdentity(oversized);
        Assert.True(Json.Utf8Bytes(bounded) <= Json.HardBudgetBytes,
            $"optional declaration trimming returned {Json.Utf8Bytes(bounded)} bytes");
        using JsonDocument document = JsonDocument.Parse(bounded);
        JsonElement response = document.RootElement;
        Assert.False(response.TryGetProperty("responseBudget", out _));
        JsonElement symbol = response.GetProperty("symbol");
        Assert.Equal("T:BudgetProbe",
            symbol.GetProperty("documentationCommentId").GetString());
        Assert.False(symbol.TryGetProperty("declarations", out _));
        Assert.Equal(22, symbol.GetProperty("declarationsTotal").GetInt32());
        Assert.Equal(0, symbol.GetProperty("declarationsReturned").GetInt32());
        Assert.Equal(NoteIds.SemanticDeclarationSitesBudget,
            symbol.GetProperty("declarationsNoteId").GetString());
        Assert.Contains("ordinary response budget",
            symbol.GetProperty("declarationsTruncated").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void SemanticSymbolCarriesExactDeclarationTotalPastSerializationCap()
    {
        string root = Directory.CreateTempSubdirectory(
            "codenav-semantic-declaration-total").FullName;
        try
        {
            string project = Path.Combine(root, "P");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "P.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>" +
                "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            for (int index = 0; index < 22; index++)
            {
                File.WriteAllText(Path.Combine(project, $"Wide{index:D2}.cs"),
                    $"namespace BudgetDeclarations; public partial class Wide {{ " +
                    $"public void M{index}() {{ }} }}");
            }

            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);
            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            IndexManagerTestSupport.WaitUntilReady(manager, TimeSpan.FromSeconds(30),
                "declaration-budget index did not become fresh");
            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            if (!semantic.FrameworkRefsAvailable) return;
            var tools = new NavigationTools(manager, semantic);

            JsonElement response = SemanticRetry.ParseExactWithRetry(() =>
                tools.References(name: "Wide", mode: "semantic", timeoutMs: 90_000));
            JsonElement symbol = response.GetProperty("symbol");
            Assert.Equal(20, symbol.GetProperty("declarations").GetArrayLength());
            Assert.Equal(22, symbol.GetProperty("declarationsTotal").GetInt32());
            Assert.Equal(20, symbol.GetProperty("declarationsReturned").GetInt32());
            Assert.Equal(NoteIds.SemanticDeclarationSitesBudget,
                symbol.GetProperty("declarationsNoteId").GetString());
            Assert.Contains("more than 20 declaration sites",
                symbol.GetProperty("declarationsTruncated").GetString(),
                StringComparison.Ordinal);
        }
        finally
        {
            TestWorkspaceCleanup.ClearIndexPools(root);
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public void IndivisibleMultibyteSemanticIdentityStaysCompleteAboveOrdinaryBudget()
    {
        string root = Directory.CreateTempSubdirectory(
            "codenav-semantic-indivisible-identity").FullName;
        try
        {
            string project = Path.Combine(root, "P");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "P.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>" +
                "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            string identifier = "超" + new string('界', 24_000);
            File.WriteAllText(Path.Combine(project, "Huge.cs"),
                $"namespace OversizedIdentity;\npublic sealed class {identifier} {{ }}\n" +
                $"public static class Use {{ public static {identifier} Value => new(); }}\n");

            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);
            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 30_000),
                manager.Health().Error);
            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            if (!semantic.FrameworkRefsAvailable) return;
            var tools = new NavigationTools(manager, semantic);

            AssertCompleteOversizedIdentity(
                () => tools.Definition(path: "P/Huge.cs", line: 2,
                    mode: "semantic", timeoutMs: 120_000),
                "definition");
            AssertCompleteOversizedIdentity(
                () => tools.References(path: "P/Huge.cs", line: 2,
                    mode: "semantic", timeoutMs: 120_000),
                "references");

            void AssertCompleteOversizedIdentity(Func<string> invoke, string operation)
            {
                string raw = "";
                JsonElement response = SemanticRetry.ParseWithRetry(
                    () => raw = invoke(),
                    value => value.TryGetProperty("responseBudget", out _) &&
                             value.TryGetProperty("meta", out JsonElement meta) &&
                             meta.GetProperty("confidence").GetString() == "exact",
                    $"{operation} with indivisible multibyte semantic identity");
                int serializedBytes = Json.Utf8Bytes(raw);
                Assert.True(serializedBytes > Json.HardBudgetBytes,
                    $"{operation} unexpectedly fit in {serializedBytes} bytes");
                JsonElement budget = response.GetProperty("responseBudget");
                Assert.Equal(Json.HardBudgetBytes,
                    budget.GetProperty("hardBytes").GetInt32());
                Assert.Equal(serializedBytes,
                    budget.GetProperty("serializedBytes").GetInt32());
                Assert.True(budget.GetProperty("exceeded").GetBoolean());
                Assert.True(budget.GetProperty("completeIdentity").GetBoolean());
                Assert.Equal("indivisible_semantic_identity",
                    budget.GetProperty("reason").GetString());
                JsonElement symbol = response.GetProperty("symbol");
                Assert.Equal($"T:OversizedIdentity.{identifier}",
                    symbol.GetProperty("documentationCommentId").GetString());
                Assert.EndsWith(identifier, symbol.GetProperty("display").GetString(),
                    StringComparison.Ordinal);
            }
        }
        finally
        {
            TestWorkspaceCleanup.ClearIndexPools(root);
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public void LongSemanticScanDefersLocalFullRebuildUntilItsSnapshotReleases()
    {
        string root = Directory.CreateTempSubdirectory("codenav-semantic-rebuild-guard").FullName;
        using var waiting = new ManualResetEventSlim(false);
        using var destructiveBoundary = new ManualResetEventSlim(false);
        using var rebuildCompleted = new ManualResetEventSlim(false);
        int activeAtBoundary = -1;
        try
        {
            WriteWorkspace(root, implementerCount: 4);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var manager = new IndexManager(root, dbPath)
            {
                FullRebuildWaitingForLocalSnapshotsForTest = () => waiting.Set(),
                FullRebuildDestructiveBoundaryForTest = activeReaders =>
                {
                    activeAtBoundary = activeReaders;
                    destructiveBoundary.Set();
                },
                FullRebuildCompletedForTest = () => rebuildCompleted.Set(),
            };
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 30_000), manager.Health().Error);

            int rebuildRequested = 0;
            manager.ReviewSnapshotAfterQueryForTest = _ =>
            {
                if (Interlocked.Exchange(ref rebuildRequested, 1) != 0) return;
                Assert.True(manager.RequestFullRebuild());
                Assert.True(waiting.Wait(TimeSpan.FromSeconds(30)),
                    "full rebuild never observed the semantic read guard");
            };
            try
            {
                using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
                var tools = new NavigationTools(manager, semantic);
                using JsonDocument response = JsonDocument.Parse(SemanticRetry.ParseExactWithRetry( // n7ly sweep
                    () => tools.Implementations(name: "IBudgetProbe", maxProjects: 4, timeoutMs: 120_000)).GetRawText());
                JsonElement result = response.RootElement;
                Assert.Equal("exact", result.GetProperty("meta").GetProperty("confidence").GetString());
            }
            finally
            {
                manager.ReviewSnapshotAfterQueryForTest = null;
            }

            Assert.Equal(1, Volatile.Read(ref rebuildRequested));
            Assert.True(destructiveBoundary.Wait(TimeSpan.FromSeconds(10)),
                "the original queued rebuild did not resume after the semantic guard released");
            Assert.Equal(0, Volatile.Read(ref activeAtBoundary));
            Assert.True(rebuildCompleted.Wait(TimeSpan.FromSeconds(40)));
            Assert.True(WaitUntil(() => manager.IsQueryable, 20_000), manager.Health().Error);
        }
        finally
        {
            TestWorkspaceCleanup.ClearIndexPools(root);
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    private static void WriteWorkspace(string root, int implementerCount)
    {
        string contracts = Path.Combine(root, "Contracts");
        Directory.CreateDirectory(contracts);
        File.WriteAllText(Path.Combine(contracts, "Contracts.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(contracts, "IBudgetProbe.cs"),
            "namespace Budget.Contracts; public interface IBudgetProbe { }");
        File.WriteAllText(Path.Combine(contracts, "ProbeApi.cs"),
            "namespace Budget.Contracts; public static class ProbeApi { public static void Run() { } }");

        for (int i = 0; i < implementerCount; i++)
        {
            string projectName = $"Impl{i:D3}";
            string directory = Path.Combine(root, projectName);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, $"{projectName}.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>" +
                "<ItemGroup><ProjectReference Include=\"../Contracts/Contracts.csproj\" /></ItemGroup></Project>");
            File.WriteAllText(Path.Combine(directory, $"{projectName}.cs"),
                $"namespace Budget.Implementers; public sealed class {projectName} : Budget.Contracts.IBudgetProbe " +
                "{ public void Invoke() => Budget.Contracts.ProbeApi.Run(); }");
        }
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return condition();
    }
}
