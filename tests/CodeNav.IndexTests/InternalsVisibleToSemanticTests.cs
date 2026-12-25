using System.Text.Json;
using CodeNav.Core.Indexing;
using CodeNav.Core.Semantic;
using CodeNav.Mcp;

namespace CodeNav.Tests;

public sealed class InternalsVisibleToSemanticTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LiteralFriendAssemblyControlsExactSubtypeVerification(bool grantInternals)
    {
        string root = Directory.CreateTempSubdirectory("codenav-ivt").FullName;
        try
        {
            WriteWorkspace(root, grantInternals);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 20000),
                "manager did not become queryable");

            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            Assert.True(semantic.FrameworkRefsAvailable,
                "reference assemblies are required for the semantic friend-assembly regression");
            var tools = new NavigationTools(manager, semantic);

            Func<string> implementationsCall = () => tools.Implementations(
                name: "ISecretContract", arity: 0, timeoutMs: 60000);
            JsonElement implementations = grantInternals
                ? SemanticRetry.ParseExactWithRetry(implementationsCall)
                : SemanticRetry.ParseWithRetry(
                    implementationsCall,
                    json => json.TryGetProperty("meta", out JsonElement meta) &&
                            meta.TryGetProperty("confidence", out JsonElement confidence) &&
                            confidence.GetString() == "heuristic" &&
                            json.TryGetProperty("implementationsConfidence",
                                out JsonElement implementationsConfidence) &&
                            implementationsConfidence.GetString() == "heuristic" &&
                            json.TryGetProperty("partialReason", out JsonElement reason) &&
                            reason.GetString() == "no_semantic_implementers",
                    "grant=false retains the heuristic no_semantic_implementers denial");
            JsonElement hierarchy = SemanticRetry.ParseExactWithRetry(() =>
                tools.TypeHierarchy(
                    name: "ISecretContract", arity: 0, timeoutMs: 60000));

            Assert.Equal(1, implementations.GetProperty("implementations").GetArrayLength());
            Assert.Equal(1, hierarchy.GetProperty("derivedOrImplementing").GetArrayLength());

            if (grantInternals)
            {
                Assert.Equal("exact",
                    implementations.GetProperty("meta").GetProperty("confidence").GetString());
                Assert.False(implementations.TryGetProperty("implementationsConfidence", out _));
                Assert.False(implementations.TryGetProperty("partialReason", out _));

                Assert.Equal("exact",
                    hierarchy.GetProperty("meta").GetProperty("confidence").GetString());
                Assert.False(hierarchy.TryGetProperty("derivedConfidence", out _));
                Assert.False(hierarchy.TryGetProperty("partialReason", out _));
            }
            else
            {
                // The negative half proves that the fix modeled a real project declaration; it
                // did not grant every project blanket access to internal source symbols.
                Assert.Equal("heuristic",
                    implementations.GetProperty("meta").GetProperty("confidence").GetString());
                Assert.Equal("heuristic",
                    implementations.GetProperty("implementationsConfidence").GetString());
                Assert.Equal("no_semantic_implementers",
                    implementations.GetProperty("partialReason").GetString());

                Assert.Equal("exact",
                    hierarchy.GetProperty("meta").GetProperty("confidence").GetString());
                Assert.Equal("heuristic", hierarchy.GetProperty("derivedConfidence").GetString());
                Assert.Equal("no_semantic_derived",
                    hierarchy.GetProperty("partialReason").GetString());
            }
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    // Phoenix compiles every project without a key, so a key is no reason to deny access.
    public static TheoryData<string, string> KeyedGenerationShapes => new()
    {
        {
            "PublicKey metadata",
            SdkContractsProject("""
                <ItemGroup><InternalsVisibleTo Include="Friend.Consumer" PublicKey="001122" /></ItemGroup>
                """)
        },
        {
            "Key update",
            SdkContractsProject("""
                <ItemGroup>
                  <InternalsVisibleTo Include="Friend.Consumer" />
                  <InternalsVisibleTo Update="Friend.Consumer" Key="001122" />
                </ItemGroup>
                """)
        },
        {
            "item-definition PublicKey",
            SdkContractsProject("""
                <ItemDefinitionGroup>
                  <InternalsVisibleTo><PublicKey>001122</PublicKey></InternalsVisibleTo>
                </ItemDefinitionGroup>
                <ItemGroup><InternalsVisibleTo Include="Friend.Consumer" /></ItemGroup>
                """)
        },
        {
            "signed project",
            SdkContractsProject("""
                <PropertyGroup>
                  <SignAssembly>true</SignAssembly>
                  <PublicSign>true</PublicSign>
                  <AssemblyOriginatorKeyFile>friend.snk</AssemblyOriginatorKeyFile>
                </PropertyGroup>
                <ItemGroup><InternalsVisibleTo Include="Friend.Consumer" /></ItemGroup>
                """)
        },
    };

    [Theory]
    [MemberData(nameof(KeyedGenerationShapes))]
    public void KeyDoesNotDenyCompilerAccess(string _, string contractsProject)
    {
        string root = Directory.CreateTempSubdirectory("codenav-ivt-keyed").FullName;
        try
        {
            WriteWorkspace(root, contractsProject);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);
            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 20000));
            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            var tools = new NavigationTools(manager, semantic);

            JsonElement implementations = SemanticRetry.ParseExactWithRetry(() =>
                tools.Implementations(name: "ISecretContract", arity: 0, timeoutMs: 60000));

            Assert.Equal(1, implementations.GetProperty("implementations").GetArrayLength());
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    public static TheoryData<string, string> UnsupportedGenerationShapes => new()
    {
        {
            "GenerateAssemblyInfo=false",
            SdkContractsProject("""
                <PropertyGroup><GenerateAssemblyInfo>false</GenerateAssemblyInfo></PropertyGroup>
                <ItemGroup><InternalsVisibleTo Include="Friend.Consumer" /></ItemGroup>
                """)
        },
        {
            "GenerateInternalsVisibleToAttributes=false",
            SdkContractsProject("""
                <PropertyGroup><GenerateInternalsVisibleToAttributes>false</GenerateInternalsVisibleToAttributes></PropertyGroup>
                <ItemGroup><InternalsVisibleTo Include="Friend.Consumer" /></ItemGroup>
                """)
        },
        {
            "Remove",
            SdkContractsProject("""
                <ItemGroup>
                  <InternalsVisibleTo Include="Friend.Consumer" />
                  <InternalsVisibleTo Remove="Friend.Consumer" />
                </ItemGroup>
                """)
        },
        {
            "Exclude",
            SdkContractsProject("""
                <ItemGroup><InternalsVisibleTo Include="Friend.Consumer" Exclude="Friend.Consumer" /></ItemGroup>
                """)
        },
        {
            "mixed-case GenerateAssemblyInfo",
            SdkContractsProject("""
                <PropertyGroup><generateassemblyinfo>false</generateassemblyinfo></PropertyGroup>
                <ItemGroup><InternalsVisibleTo Include="Friend.Consumer" /></ItemGroup>
                """)
        },
        {
            "legacy custom item",
            """
            <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <PropertyGroup>
                <TargetFrameworkVersion>v4.7.2</TargetFrameworkVersion>
                <AssemblyName>Friend.Contracts</AssemblyName>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="ISecretContract.cs" />
                <InternalsVisibleTo Include="Friend.Consumer" />
              </ItemGroup>
            </Project>
            """
        },
    };

    [Theory]
    [MemberData(nameof(UnsupportedGenerationShapes))]
    public void UnsupportedGenerationShapeNeverGrantsCompilerAccess(string _, string contractsProject)
    {
        string root = Directory.CreateTempSubdirectory("codenav-ivt-boundary").FullName;
        try
        {
            WriteWorkspace(root, contractsProject);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);
            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 20000));
            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            if (!semantic.FrameworkRefsAvailable) return;

            var tools = new NavigationTools(manager, semantic);
            JsonElement result = SemanticRetry.ParseWithRetry(
                () => tools.Implementations(
                    name: "ISecretContract", arity: 0, timeoutMs: 60000),
                json => json.TryGetProperty("partialReason", out JsonElement reason) &&
                        new[] { "no_semantic_implementers", "symbol_not_resolved" }
                            .Contains(reason.GetString()),
                "unsupported IVT shape denies compiler access");

            Assert.Equal("heuristic", result.GetProperty("meta").GetProperty("confidence").GetString());
            Assert.Contains(result.GetProperty("partialReason").GetString(),
                new[] { "no_semantic_implementers", "symbol_not_resolved" });
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public void WarmSemanticProjectReloadsWhenOnlyFriendGrantIsRemoved()
    {
        string root = Directory.CreateTempSubdirectory("codenav-ivt-warm").FullName;
        try
        {
            WriteWorkspace(root, grantInternals: true);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);
            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 20000));
            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            if (!semantic.FrameworkRefsAvailable) return;
            var tools = new NavigationTools(manager, semantic);

            JsonElement before = SemanticRetry.ParseExactWithRetry(() =>
                tools.Implementations(
                    name: "ISecretContract", arity: 0, timeoutMs: 60000));
            Assert.Equal("exact", before.GetProperty("meta").GetProperty("confidence").GetString());

            (long FileCount, long HashSum) oldFingerprint;
            using (var q = manager.OpenQueries())
                oldFingerprint = q.ProjectFingerprint("Friend.Contracts");
            WriteWorkspace(root, grantInternals: false);
            Assert.True(manager.RequestRefresh(new[] { "Contracts/Contracts.csproj" }));
            Assert.True(WaitUntil(() =>
            {
                using var q = manager.OpenQueries();
                return q.ProjectFingerprint("Friend.Contracts") != oldFingerprint;
            }, 20000), "index did not publish the project-only IVT edit");

            JsonElement after = Parse(tools.Implementations(
                name: "ISecretContract", arity: 0, timeoutMs: 60000));
            Assert.Equal("heuristic", after.GetProperty("meta").GetProperty("confidence").GetString());
            Assert.Equal("no_semantic_implementers", after.GetProperty("partialReason").GetString());
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public void UnknownFriendKeepsTheFoundCandidatesFromBeingExact()
    {
        string root = Directory.CreateTempSubdirectory("codenav-ivt-imported").FullName;
        try
        {
            // Friend.Consumer is a known friend. Partner contains the same code, and Phoenix cannot
            // know whether the item list names it.
            WriteWorkspace(root, SdkContractsProject("""
                <ItemGroup><InternalsVisibleTo Include="Friend.Consumer;@(Partner)" /></ItemGroup>
                """));
            string partner = Path.Combine(root, "Partner");
            Directory.CreateDirectory(partner);
            File.WriteAllText(Path.Combine(partner, "Partner.csproj"),
                File.ReadAllText(Path.Combine(root, "Consumer", "Consumer.csproj"))
                    .Replace("Friend.Consumer", "Friend.Partner", StringComparison.Ordinal));
            File.Copy(Path.Combine(root, "Consumer", "SecretImplementation.cs"),
                Path.Combine(partner, "SecretImplementation.cs"));
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 20000));
            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            if (!semantic.FrameworkRefsAvailable) return;
            var tools = new NavigationTools(manager, semantic);

            JsonElement ParseUnproven(Func<string> call) => SemanticRetry.ParseWithRetry(
                call,
                json => json.TryGetProperty("partialReason", out JsonElement reason) &&
                        reason.GetString() == "project_model_unproven",
                "project_model_unproven semantic result");

            JsonElement implementations = ParseUnproven(() => tools.Implementations(
                name: "ISecretContract", arity: 0, timeoutMs: 60000));
            JsonElement hierarchy = ParseUnproven(() => tools.TypeHierarchy(
                name: "ISecretContract", arity: 0, timeoutMs: 60000));
            JsonElement definition = ParseUnproven(() => tools.Definition(
                name: "ISecretContract", path: "Partner/SecretImplementation.cs", line: 2,
                mode: "semantic", timeoutMs: 60000));
            JsonElement references = ParseUnproven(() => tools.References(
                name: "ISecretContract", path: "Contracts/ISecretContract.cs", line: 2,
                mode: "semantic", timeoutMs: 60000));
            JsonElement conversionHit = Parse(tools.SearchSymbol(
                    "implicit operator SecretValue", kinds: "operator", match: "exact", limit: 10))
                .GetProperty("symbols").EnumerateArray().Single();
            JsonElement conversionReferences = SemanticRetry.ParseWithRetry(
                () => tools.References(
                    symbolId: conversionHit.GetProperty("symbolId").GetString(),
                    mode: "semantic", timeoutMs: 60000),
                json => json.TryGetProperty("partialReason", out JsonElement reason) &&
                        reason.GetString() == "project_model_unproven",
                "conversion references retain project-model uncertainty");
            JsonElement callers = ParseUnproven(() => tools.Callers(
                name: "Run", path: "Contracts/ISecretContract.cs", line: 4,
                timeoutMs: 60000));
            JsonElement callees = ParseUnproven(() => tools.Callees(
                name: "Invoke", path: "Partner/SecretImplementation.cs", line: 6,
                timeoutMs: 60000));

            // What the known friend contains is found, but the same code in the other project does
            // not bind. The answer must not claim to be complete.
            Assert.Equal(1, implementations.GetProperty("implementations").GetArrayLength());
            Assert.Equal("indexed",
                implementations.GetProperty("meta").GetProperty("confidence").GetString());
            Assert.True(implementations.GetProperty("partial").GetBoolean());
            Assert.Equal("project_model_unproven",
                implementations.GetProperty("partialReason").GetString());

            Assert.Equal(1, hierarchy.GetProperty("derivedOrImplementing").GetArrayLength());
            Assert.Equal("indexed",
                hierarchy.GetProperty("meta").GetProperty("confidence").GetString());
            Assert.True(hierarchy.GetProperty("partial").GetBoolean());
            Assert.Equal("project_model_unproven",
                hierarchy.GetProperty("partialReason").GetString());

            AssertProjectModelUnproven(definition);
            AssertProjectModelUnproven(references);
            AssertProjectModelUnproven(callers);
            AssertProjectModelUnproven(callees);
            Assert.False(references.TryGetProperty("totalIsLowerBound", out _));
            string summary = references.GetProperty("summary").GetString()!;
            Assert.False(summary.StartsWith("at least ", StringComparison.OrdinalIgnoreCase),
                $"non-monotonic project-model uncertainty is not a lower bound: {summary}");

            AssertProjectModelUnproven(conversionReferences);
            Assert.Equal(1,
                conversionReferences.GetProperty("totalReferences").GetInt32());
            Assert.Equal(1, conversionReferences.GetProperty("kinds")
                .GetProperty(SemanticReferenceKinds.ImplicitConversion).GetInt32());
            Assert.False(conversionReferences.TryGetProperty("noteId", out _));
            Assert.False(conversionReferences.TryGetProperty("totalIsLowerBound", out _));
            string conversionTelemetryLine = manager.Telemetry.Snapshot().Last(line =>
                line.Contains("\"tool\":\"references\"", StringComparison.Ordinal));
            using JsonDocument conversionTelemetry = JsonDocument.Parse(conversionTelemetryLine);
            Assert.Equal("partial",
                conversionTelemetry.RootElement.GetProperty("result").GetString());
            Assert.Equal("project_model_unproven",
                conversionTelemetry.RootElement.GetProperty("reason").GetString());
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public void UnknownFriendIsReportedAlsoWhenItsCandidatesDoNotBind()
    {
        string root = Directory.CreateTempSubdirectory("codenav-ivt-unbound").FullName;
        try
        {
            WriteWorkspace(root, SdkContractsProject("""
                <ItemGroup><InternalsVisibleTo Include="@(Partner)" /></ItemGroup>
                """));
            File.WriteAllText(Path.Combine(root, "Contracts", "ContractFactory.cs"),
                """
                namespace FriendContracts;
                internal static class ContractFactory
                {
                    internal static ISecretContract? Current;
                }
                """);
            File.WriteAllText(Path.Combine(root, "Consumer", "SecretImplementation.cs"),
                """
                namespace FriendConsumer;
                // ISecretContract is a candidate in this dependent project, but nothing says
                // whether the project is a friend.
                internal sealed class UnrelatedConsumer { }
                """);

            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);
            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 20000));
            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            if (!semantic.FrameworkRefsAvailable) return;
            var tools = new NavigationTools(manager, semantic);

            JsonElement references = SemanticRetry.ParseWithRetry(
                () => tools.References(
                    name: "ISecretContract", path: "Contracts/ISecretContract.cs", line: 2,
                    mode: "semantic", timeoutMs: 60000),
                json => json.TryGetProperty("partialReason", out JsonElement reason) &&
                        reason.GetString() == "project_model_unproven",
                "unbound friend candidate retains project-model uncertainty");

            AssertProjectModelUnproven(references);
            Assert.Equal(1, references.GetProperty("totalReferences").GetInt32());
            JsonElement group = Assert.Single(references.GetProperty("groups").EnumerateArray());
            Assert.Equal("Friend.Contracts", group.GetProperty("project").GetString());
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    private static void WriteWorkspace(string root, bool grantInternals)
    {
        string contracts = Path.Combine(root, "Contracts");
        Directory.CreateDirectory(contracts);
        string friendItem = grantInternals
            ? "<InternalsVisibleTo Include=\"Friend.Consumer\" />"
            : "";
        WriteWorkspace(root, SdkContractsProject($$"""
            <ItemGroup>{{friendItem}}</ItemGroup>
            """));
    }

    private static void WriteWorkspace(string root, string contractsProject)
    {
        string contracts = Path.Combine(root, "Contracts");
        Directory.CreateDirectory(contracts);
        File.WriteAllText(Path.Combine(contracts, "Contracts.csproj"), contractsProject);
        File.WriteAllText(Path.Combine(contracts, "ISecretContract.cs"),
            """
            namespace FriendContracts;
            internal interface ISecretContract
            {
                void Run();
            }
            """);
        File.WriteAllText(Path.Combine(contracts, "SecretValue.cs"),
            """
            namespace FriendContracts;
            internal readonly struct SecretValue
            {
                private readonly int _value;
                private SecretValue(int value) => _value = value;
                public static implicit operator SecretValue(int value) => new(value);
                public static explicit operator int(SecretValue value) => value._value;
            }
            """);

        string consumer = Path.Combine(root, "Consumer");
        Directory.CreateDirectory(consumer);
        File.WriteAllText(Path.Combine(consumer, "Consumer.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>Friend.Consumer</AssemblyName>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Contracts/Contracts.csproj" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(consumer, "SecretImplementation.cs"),
            """
            namespace FriendConsumer;
            internal sealed class SecretImplementation : FriendContracts.ISecretContract
            {
                public void Run() { }

                internal static void Invoke(FriendContracts.ISecretContract contract) => contract.Run();

                internal static int Convert()
                {
                    FriendContracts.SecretValue value = 7;
                    return (int)value;
                }
            }
            """);
    }

    private static string SdkContractsProject(string extra) => $$"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <AssemblyName>Friend.Contracts</AssemblyName>
          </PropertyGroup>
          {{extra}}
        </Project>
        """;

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static void AssertProjectModelUnproven(JsonElement result)
    {
        Assert.False(result.TryGetProperty("error", out JsonElement error),
            error.ValueKind == JsonValueKind.Undefined ? null : error.GetString());
        Assert.Equal("indexed", result.GetProperty("meta").GetProperty("confidence").GetString());
        Assert.True(result.GetProperty("partial").GetBoolean());
        Assert.Equal("project_model_unproven", result.GetProperty("partialReason").GetString());
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return condition();
    }
}
