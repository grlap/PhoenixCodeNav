using System.Text;
using CodeNav.Core;
using CodeNav.Core.Discovery;
using CodeNav.Core.Indexing;
using CodeNav.Core.Semantic;
using Microsoft.CodeAnalysis;

namespace CodeNav.Tests;

// DisableParallelization keeps the process-global NUGET_PACKAGES redirect from overlapping any
// other xUnit collection in this assembly, not merely the tests declared in this class.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CSharpCpmEnvironmentIsolationCollection
{
    public const string Name = "C# CPM environment isolation";
}

[Collection(CSharpCpmEnvironmentIsolationCollection.Name)]
public sealed class CSharpCentralPackageManagementTests
{
    private const string PackageId = "Microsoft.CodeAnalysis.CSharp";

    [Theory]
    [InlineData("MSBuildThisFileName", false, "directory.packages")]
    [InlineData("MSBuildThisFile", false, "directory.packages.props")]
    [InlineData("MSBuildThisFileExtension", false, "kind.props")]
    [InlineData("MSBuildProjectName", false, "cpm")]
    [InlineData("MSBuildProjectFile", false, "cpm.csproj")]
    [InlineData("MSBuildThisFileName", true, "cpm")]
    [InlineData("CapturedName", true, "directory.packages")]
    public async Task SharedPathPropertiesReachTheActualCSharpCompilerModel(string property, bool projectOverride, string suffix)
    {
        _ = ReferenceAssemblyLocator.Net472References(out _);
        string sandbox = Directory.CreateTempSubdirectory("codenav-path-cpm").FullName;
        string root = Path.Combine(sandbox, "workspace");
        string packagesRoot = Path.Combine(sandbox, "packages");
        string? priorPackagesRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        try
        {
            Directory.CreateDirectory(root);
            string version = "5.6.0-" + suffix;
            WritePackageFixture(packagesRoot, PackageId, version);
            WritePackageFixture(packagesRoot, PackageId, "5.6.0-wrong");
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", packagesRoot);
            WriteWorkspace(root, "5.6.0-wrong");
            string expression = "5.6.0-" + (property.EndsWith("Extension", StringComparison.Ordinal) ? "kind" : "") + "$(" + property + ")";
            File.WriteAllText(Path.Combine(root, "Directory.Packages.props"),
                CentralXml(projectOverride ? "5.6.0-wrong" : expression,
                    extraProperty: "<CapturedName>$(MSBuildThisFileName)</CapturedName>"));
            if (projectOverride)
            {
                string projectPath = Path.Combine(root, "src", "Cpm.csproj");
                File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace(
                    $"<PackageReference Include=\"{PackageId}\" />",
                    $"<PackageReference Include=\"{PackageId}\" VersionOverride=\"{expression}\" />", StringComparison.Ordinal));
            }
            string db = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, db);
            using var workspace = new SemanticWorkspace(root, db, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(["Cpm.Consumer"], CancellationToken.None);
            Assert.Empty(lease.Coverage.FailedProjects);
            Assert.Equal(Path.Combine(packagesRoot, PackageId.ToLowerInvariant(), version, "lib", "netstandard2.0", "Microsoft.CodeAnalysis.CSharp.dll"),
                PackageReferencePath(Assert.Single(lease.Solution.Projects)), WorkspacePaths.FileSystemPathComparer);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", priorPackagesRoot);
            TestWorkspaceCleanup.DeleteWorkspace(sandbox);
        }
    }

    [Fact]
    public void ModernFrameworkUsesEveryAssemblyOfTheNearestReferenceFolder()
    {
        string packagesRoot = Directory.CreateTempSubdirectory("codenav-assets").FullName;
        string? priorPackagesRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        try
        {
            foreach (string file in new[]
                     {
                         "split/1.0.0/ref/net8.0/A.dll", "split/1.0.0/ref/net8.0/B.dll",
                         "split/1.0.0/ref/net472/Desktop.dll", "split/1.0.0/lib/net10.0/Runtime.dll",
                         "platform/1.0.0/ref/net8.0/_._", "platform/1.0.0/lib/net8.0/Runtime.dll",
                         "plain/1.0.0/lib/netstandard2.0/Plain.dll",
                         "mixed/1.0.0/ref/net472/Desktop.dll",
                         "mixed/1.0.0/lib/netstandard2.0/Portable.dll",
                         "desktop/1.0.0/ref/net45/Reference.dll",
                         "desktop/1.0.0/lib/net45/Runtime.dll",
                     })
            {
                string path = Path.Combine(packagesRoot, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "");
            }
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", packagesRoot);

            Assert.Equal(["A.dll", "B.dll"], Assets("Split"));
            Assert.Empty(Assets("Platform")); // The framework itself supplies those types.
            Assert.Equal(["Plain.dll"], Assets("Plain"));
            // .NET Framework assets are a fallback for the whole package, not for each folder kind.
            Assert.Equal(["Portable.dll"], Assets("Mixed"));
            Assert.Equal(["Reference.dll"], Assets("Desktop"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", priorPackagesRoot);
            TestWorkspaceCleanup.DeleteWorkspace(packagesRoot);
        }

        static string[] Assets(string packageId) => ReferenceAssemblyLocator
            .ResolvePackageCompileAssets(packageId, "1.0.0", CSharpFramework.NetCore(10, 0),
                requireExactVersion: true, out _)
            .Select(path => Path.GetFileName(path)).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectExtensionSuppliesCSharpCompilerReferenceThroughProductionCaller(bool earlyProps)
    {
        _ = ReferenceAssemblyLocator.Net472References(out _);
        string sandbox = Directory.CreateTempSubdirectory("codenav-ext-cpm").FullName;
        string root = Path.Combine(sandbox, "workspace");
        string packagesRoot = Path.Combine(sandbox, "packages");
        string? priorPackagesRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        try
        {
            Directory.CreateDirectory(root);
            WritePackageFixture(packagesRoot, PackageId, "5.6.0-kind.csproj");
            WritePackageFixture(packagesRoot, PackageId, "5.6.0-kind.props");
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", packagesRoot);
            WriteWorkspace(root, "5.6.0-kind.csproj");
            if (earlyProps)
                File.WriteAllText(Path.Combine(root, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(root, "Directory.Packages.props"),
                CentralXml("5.6.0-kind$(MSBuildProjectExtension)"));
            string db = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, db);
            using var workspace = new SemanticWorkspace(root, db, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(["Cpm.Consumer"], CancellationToken.None);
            Assert.Empty(lease.Coverage.FailedProjects);
            Assert.Equal(Path.Combine(packagesRoot, PackageId.ToLowerInvariant(), "5.6.0-kind.csproj",
                "lib", "netstandard2.0", "Microsoft.CodeAnalysis.CSharp.dll"),
                PackageReferencePath(Assert.Single(lease.Solution.Projects)), WorkspacePaths.FileSystemPathComparer);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", priorPackagesRoot);
            TestWorkspaceCleanup.DeleteWorkspace(sandbox);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CentralPackageVersionSuppliesCSharpCompilerReference(bool centralReference)
    {
        string root = Directory.CreateTempSubdirectory("codenav-csharp-cpm").FullName;
        try
        {
            WriteWorkspace(root, "5.6");
            if (centralReference)
            {
                File.WriteAllText(Path.Combine(root, "Directory.Packages.props"), CentralXml("5.6",
                    extraItem: $"<PackageReference Include=\"{PackageId}\" />"));
                string projectPath = Path.Combine(root, "src", "Cpm.csproj");
                File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace(
                    $"<PackageReference Include=\"{PackageId}\" />", "", StringComparison.Ordinal));
            }
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var workspace = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                ["Cpm.Consumer"], CancellationToken.None);

            Project project = Assert.Single(lease.Solution.Projects);
            Assert.Contains("5.6.0", PackageReferencePath(project),
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public async Task LocalCentralPackagePropertySuppliesCSharpCompilerReference()
    {
        string root = Directory.CreateTempSubdirectory("codenav-csharp-cpm-property").FullName;
        try
        {
            WriteWorkspace(root, "5.6.0");
            WriteDirectoryPackagesWithProperty(root, "5.6.0");
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var workspace = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                ["Cpm.Consumer"], CancellationToken.None);

            Project project = Assert.Single(lease.Solution.Projects);
            Assert.Empty(lease.Coverage.FailedProjects);
            Assert.Contains("5.6.0", PackageReferencePath(project),
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Theory]
    [InlineData("UsingMicrosoftNETSdk", "sdk", "5.6.0-true")]
    [InlineData("UsingNETSdkDefaults", "sdk", "5.6.0-true")]
    [InlineData("UsingMicrosoftNETSdk", "early-override", null)]
    [InlineData("UsingNETSdkDefaults", "early-override", null)]
    [InlineData("UsingMicrosoftNETSdk", "literal", "5.6.0-true")]
    [InlineData("UsingNETSdkDefaults", "literal", "5.6.0-true")]
    [InlineData("UsingMicrosoftNETSdk", "central-override", "5.6.0-false")]
    [InlineData("UsingNETSdkDefaults", "central-override", "5.6.0-false")]
    public async Task SdkPackageVersionsRespectEarlyDirectoryBuildPropertyAuthority(
        string property, string scenario, string? expectedVersion)
    {
        _ = ReferenceAssemblyLocator.Net472References(out _);
        string sandbox = Directory.CreateTempSubdirectory("codenav-sdk-cpm").FullName;
        string root = Path.Combine(sandbox, "workspace");
        string packagesRoot = Path.Combine(sandbox, "packages");
        string? priorPackagesRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        try
        {
            Directory.CreateDirectory(root);
            // Both candidate versions exist, so an unjustified seed loads the wrong DLL
            // instead of merely degrading because its guessed version is unavailable.
            WritePackageFixture(packagesRoot, PackageId, "5.6.0-true");
            WritePackageFixture(packagesRoot, PackageId, "5.6.0-false");
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", packagesRoot);
            WriteWorkspace(root, "5.6.0-true");
            if (scenario != "sdk")
                File.WriteAllText(Path.Combine(root, "Directory.Build.props"),
                    $"<Project><PropertyGroup><{property}>false</{property}></PropertyGroup></Project>");
            string version = scenario == "literal" ? "5.6.0-true" : $"5.6.0-$({property})";
            File.WriteAllText(Path.Combine(root, "Directory.Packages.props"), CentralXml(version,
                extraProperty: scenario == "central-override" ? $"<{property}>false</{property}>" : null));
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var workspace = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                ["Cpm.Consumer"], CancellationToken.None);
            Project project = Assert.Single(lease.Solution.Projects);
            Assert.Empty(lease.Coverage.FailedProjects);
            if (expectedVersion is null)
                Assert.DoesNotContain(project.MetadataReferences.OfType<PortableExecutableReference>(),
                    IsPackageReference);
            else
                Assert.Equal(Path.Combine(packagesRoot, PackageId.ToLowerInvariant(), expectedVersion,
                    "lib", "netstandard2.0", "Microsoft.CodeAnalysis.CSharp.dll"), PackageReferencePath(project),
                    WorkspacePaths.FileSystemPathComparer);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", priorPackagesRoot);
            TestWorkspaceCleanup.DeleteWorkspace(sandbox);
        }
    }

    [Fact]
    public async Task LateDirectoryBuildTargetsPropertyAuthorityPreservesDirectReference()
    {
        string root = Directory.CreateTempSubdirectory("codenav-csharp-cpm-late-targets").FullName;
        try
        {
            WriteWorkspace(root, "5.6.0");
            WriteDirectoryPackagesWithProperty(root, "5.6.0");
            File.WriteAllText(Path.Combine(root, "Directory.Build.targets"), """
                <Project>
                  <PropertyGroup>
                    <NetLibVersion>3.6.0</NetLibVersion>
                  </PropertyGroup>
                </Project>
                """);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var workspace = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                ["Cpm.Consumer"], CancellationToken.None);

            Project project = Assert.Single(lease.Solution.Projects);
            Assert.Empty(lease.Coverage.FailedProjects);
            Assert.DoesNotContain(project.MetadataReferences.OfType<PortableExecutableReference>(),
                IsPackageReference);
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public async Task CentralPackageVersionRefreshReloadsTheWarmCSharpProject()
    {
        // Prime the permanent process-wide framework-reference cache before redirecting the
        // process-global NuGet root to this deliberately minimal fixture.
        _ = ReferenceAssemblyLocator.Net472References(out _);
        string sandbox = Directory.CreateTempSubdirectory(
            "codenav-csharp-cpm-refresh").FullName;
        string root = Path.Combine(sandbox, "workspace");
        string packagesRoot = Path.Combine(sandbox, "packages");
        string? priorPackagesRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        try
        {
            Directory.CreateDirectory(root);
            WritePackageFixture(packagesRoot, PackageId, "5.6.0");
            WritePackageFixture(packagesRoot, PackageId, "3.6.0");
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", packagesRoot);
            WriteWorkspace(root, "5.6.0");
            WriteDirectoryPackagesWithProperty(root, "5.6.0");
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);
            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(WaitUntil(() => manager.IsQueryable, 20000));

            var log = new List<string>();
            using var workspace = new SemanticWorkspace(root, dbPath, log.Add, enableRoslynPersistence: false);
            using (SemanticSolutionLease before = await workspace.EnsureLoadedAsync(
                       ["Cpm.Consumer"], CancellationToken.None))
            {
                Assert.Contains("5.6.0", PackageReferencePath(
                    Assert.Single(before.Solution.Projects)), StringComparison.OrdinalIgnoreCase);
            }

            WriteDirectoryPackagesWithProperty(root, "3.6.0");
            Assert.True(manager.RequestRefresh(["Directory.Packages.props"]));
            Assert.True(WaitUntil(() =>
            {
                using IndexQueries queries = manager.OpenQueries();
                return queries.ContentByPath("Directory.Packages.props")?.Contains(
                    "<NetLibVersion>3.6.0</NetLibVersion>",
                    StringComparison.Ordinal) == true;
            }, 20000));

            using SemanticSolutionLease after = await workspace.EnsureLoadedAsync(
                ["Cpm.Consumer"], CancellationToken.None);
            Assert.Contains("3.6.0", PackageReferencePath(
                Assert.Single(after.Solution.Projects)), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(log, message => message.Contains(
                "Semantic reload (files changed): Cpm.Consumer", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", priorPackagesRoot);
            TestWorkspaceCleanup.DeleteWorkspace(sandbox);
        }
    }

    [Fact]
    public async Task NearestCentralPackageAuthoritySuppliesTheProjectVersion()
    {
        string root = Directory.CreateTempSubdirectory("codenav-csharp-cpm-nearest").FullName;
        try
        {
            WriteWorkspace(root, "99.0.0");
            WriteDirectoryPackages(Path.Combine(root, "src"), "5.6.0");
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var workspace = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                ["Cpm.Consumer"], CancellationToken.None);

            Project project = Assert.Single(lease.Solution.Projects);
            Assert.Empty(lease.Coverage.FailedProjects);
            Assert.Contains("5.6.0", PackageReferencePath(project),
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Theory]
    [InlineData("conditioned")]
    [InlineData("imported")]
    [InlineData("project-item-conditioned")]
    [InlineData("project-group-conditioned")]
    [InlineData("project-target")]
    [InlineData("project-choose")]
    public async Task UnsupportedCentralAuthorityPreservesEstablishedCSharpLoading(
        string scenario)
    {
        string root = Directory.CreateTempSubdirectory("codenav-csharp-cpm-fail").FullName;
        try
        {
            WriteWorkspace(root, "5.6.0");
            if (scenario == "conditioned")
            {
                File.WriteAllText(Path.Combine(root, "Directory.Packages.props"), """
                    <Project>
                      <PropertyGroup>
                        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                      </PropertyGroup>
                      <ItemGroup Condition="'$(Configuration)' == 'Release'">
                        <PackageVersion Include="Microsoft.CodeAnalysis.CSharp" Version="5.6.0" />
                      </ItemGroup>
                    </Project>
                    """);
            }
            else if (scenario == "imported")
            {
                File.WriteAllText(Path.Combine(root, "Directory.Packages.props"), """
                    <Project>
                      <PropertyGroup>
                        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                      </PropertyGroup>
                      <Import Project="eng/Packages.props" />
                    </Project>
                    """);
            }
            else
            {
                WriteProjectWithUnsupportedPackageScope(root, scenario);
            }
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var workspace = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                ["Cpm.Consumer"], CancellationToken.None);

            Project project = Assert.Single(lease.Solution.Projects);
            Assert.DoesNotContain(project.MetadataReferences.OfType<PortableExecutableReference>(),
                IsPackageReference);
            Assert.Empty(lease.Coverage.FailedProjects);
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public async Task ConfiguredGlobalPackagesRootSuppliesExactCentralPackage()
    {
        const string packageId = "Phoenix.Redirected.Cpm";
        const string version = "1.2.3";
        // Net472References is a permanent process-wide cache. Prime it from the caller's real
        // environment before this test redirects NUGET_PACKAGES to its deliberately isolated
        // fixture, otherwise test order can permanently cache an empty framework reference set.
        IReadOnlyList<MetadataReference> net472BeforeRedirect =
            ReferenceAssemblyLocator.Net472References(out string? net472SourceBeforeRedirect);
        string sandbox = Directory.CreateTempSubdirectory("codenav-csharp-cpm-redirect").FullName;
        string packagesRoot = Path.Combine(sandbox, "packages");
        string fixtureDirectory = Path.Combine(packagesRoot, packageId.ToLowerInvariant(), version,
            "lib", "netstandard2.0");
        string fixturePath = Path.Combine(fixtureDirectory, "Phoenix.Redirected.Cpm.dll");
        string workspaceRoot = Path.Combine(sandbox, "workspace");
        string? priorPackagesRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        try
        {
            Directory.CreateDirectory(fixtureDirectory);
            File.Copy(typeof(Microsoft.CodeAnalysis.CSharp.CSharpCompilation).Assembly.Location,
                fixturePath);
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", packagesRoot);
            IReadOnlyList<MetadataReference> net472DuringRedirect =
                ReferenceAssemblyLocator.Net472References(out string? net472SourceDuringRedirect);
            Assert.Same(net472BeforeRedirect, net472DuringRedirect);
            Assert.Equal(net472SourceBeforeRedirect, net472SourceDuringRedirect);
            string? resolvedFixture = ReferenceAssemblyLocator.ResolvePackageDllExact(
                packageId, version, out bool exactVersionDirectoryExists);
            Assert.True(exactVersionDirectoryExists);
            Assert.Equal(fixturePath, resolvedFixture);

            Directory.CreateDirectory(workspaceRoot);
            WriteWorkspace(workspaceRoot, version, packageId);
            string dbPath = IndexBuilder.DefaultDbPath(workspaceRoot);
            IndexBuilder.Build(workspaceRoot, dbPath);

            var log = new List<string>();
            using var workspace = new SemanticWorkspace(workspaceRoot, dbPath, log.Add, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                ["Cpm.Consumer"], CancellationToken.None);

            Project project = Assert.Single(lease.Solution.Projects);
            Assert.Empty(lease.Coverage.FailedProjects);
            Assert.Equal(1, lease.Coverage.ResolvedPackageDllCount);
            string net10Directory = Assert.Single(ReferenceAssemblyLocator.FrameworkReferences(
                CSharpFramework.NetCore(10, 0), [])!.Directories);
            Assert.Equal(net10Directory, lease.Coverage.FrameworkRefsSource);
            Assert.Contains(project.MetadataReferences.OfType<PortableExecutableReference>(),
                reference => WorkspacePaths.FileSystemPathComparer.Equals(
                    reference.FilePath, fixturePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", priorPackagesRoot);
            TestWorkspaceCleanup.DeleteWorkspace(sandbox);
        }
    }

    [Fact]
    public async Task ResolvedButInvalidPackageDllIsNotReportedAsCompilerInput()
    {
        const string packageId = "Phoenix.Invalid.Cpm";
        const string version = "1.2.3";
        _ = ReferenceAssemblyLocator.Net472References(out _);
        string sandbox = Directory.CreateTempSubdirectory(
            "codenav-csharp-cpm-invalid-metadata").FullName;
        string packagesRoot = Path.Combine(sandbox, "packages");
        string fixtureDirectory = Path.Combine(packagesRoot, packageId.ToLowerInvariant(),
            version, "lib", "netstandard2.0");
        string fixturePath = Path.Combine(fixtureDirectory, "Phoenix.Invalid.Cpm.dll");
        string workspaceRoot = Path.Combine(sandbox, "workspace");
        string? priorPackagesRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        try
        {
            Directory.CreateDirectory(fixtureDirectory);
            File.WriteAllText(fixturePath, "not a portable executable");
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", packagesRoot);
            Assert.Equal(fixturePath, ReferenceAssemblyLocator.ResolvePackageDllExact(
                packageId, version, out bool exactVersionDirectoryExists));
            Assert.True(exactVersionDirectoryExists);

            Directory.CreateDirectory(workspaceRoot);
            WriteWorkspace(workspaceRoot, version, packageId);
            string dbPath = IndexBuilder.DefaultDbPath(workspaceRoot);
            IndexBuilder.Build(workspaceRoot, dbPath);

            using var workspace = new SemanticWorkspace(workspaceRoot, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                ["Cpm.Consumer"], CancellationToken.None);

            Project project = Assert.Single(lease.Solution.Projects);
            Assert.Empty(lease.Coverage.FailedProjects);
            Assert.Equal(0, lease.Coverage.ResolvedPackageDllCount);
            Assert.DoesNotContain(project.MetadataReferences.OfType<PortableExecutableReference>(),
                reference => WorkspacePaths.FileSystemPathComparer.Equals(
                    reference.FilePath, fixturePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", priorPackagesRoot);
            TestWorkspaceCleanup.DeleteWorkspace(sandbox);
        }
    }

    [Theory]
    [InlineData("duplicate-package-version")]
    [InlineData("remove-package-version")]
    [InlineData("range-version")]
    [InlineData("floating-version")]
    [InlineData("missing-mpvc")]
    [InlineData("project-disables-mpvc")]
    [InlineData("sdk-central-project")]
    [InlineData("conditioned-package-reference")]
    [InlineData("conditioned-project-item-group")]
    [InlineData("target-scoped-package-reference")]
    [InlineData("choose-scoped-package-reference")]
    [InlineData("ambiguous-authority")]
    public void UnsupportedEvaluatorShapePreservesDirectReference(string scenario)
    {
        (string projectXml, string centralXml, bool ambiguous) = EvaluatorScenario(scenario);

        List<CSharpPackageReferenceSnapshot> result =
            ProjectFileParser.EvaluateCSharpPackageReferencesSnapshot(
                Encoding.UTF8.GetBytes(projectXml), [(PackageId, "")], centralXml, ambiguous);

        CSharpPackageReferenceSnapshot reference = Assert.Single(result);
        Assert.Equal(PackageId, reference.Id);
        Assert.Equal("", reference.Version);
        Assert.False(reference.CentrallyManaged);
    }

    [Theory]
    [InlineData("version-override", "5.6.0")]
    [InlineData("global-package-reference", "5.6.0")]
    [InlineData("update-package-version", "5.7.0")]
    public void SharedPackageOperationsSupplyTheExactCSharpVersion(string scenario, string expected)
    {
        (string project, string central, bool ambiguous) = EvaluatorScenario(scenario);
        var result = ProjectFileParser.EvaluateCSharpPackageReferencesSnapshot(
            Encoding.UTF8.GetBytes(project), [(PackageId, "")], central, ambiguous);
        var reference = Assert.Single(result);
        Assert.Equal(PackageId, reference.Id);
        Assert.Equal(expected, reference.Version);
        Assert.True(reference.CentrallyManaged);
    }

    [Theory]
    [InlineData("1", "1.0.0")]
    [InlineData("01.002", "1.2.0")]
    [InlineData("01.002.0003.0+BUILD.7", "1.2.3")]
    [InlineData("1.2.3.4", "1.2.3.4")]
    [InlineData("1.2.3-Preview.01+Build.9", "1.2.3-preview.01")]
    public void SupportedCentralVersionIsNormalizedForTheNuGetCache(string input,
        string expected)
    {
        List<CSharpPackageReferenceSnapshot> result =
            ProjectFileParser.EvaluateCSharpPackageReferencesSnapshot(
                Encoding.UTF8.GetBytes(ProjectXml()), [(PackageId, "")],
                CentralXml(input), hasAmbiguousDirectoryPackagesAuthority: false);

        CSharpPackageReferenceSnapshot reference = Assert.Single(result);
        Assert.Equal(expected, reference.Version);
        Assert.True(reference.CentrallyManaged);
    }

    [Theory]
    [InlineData("<NetLibVersion>10.0.2</NetLibVersion>", "10.0.2")]
    [InlineData("<Major>10</Major><Minor>0</Minor><NetLibVersion>$(Major).$(Minor).2</NetLibVersion>", "10.0.2")]
    [InlineData("<NetLibVersion>10.0.1</NetLibVersion><NetLibVersion>10.0.2</NetLibVersion>", "10.0.2")]
    [InlineData("<NetLibVersion>10.0</NetLibVersion><NetLibVersion>$(NetLibVersion).2</NetLibVersion>", "10.0.2")]
    public void SupportedLocalCentralPropertyExpressionResolvesVersion(
        string propertyAssignments, string expected)
    {
        List<CSharpPackageReferenceSnapshot> result =
            ProjectFileParser.EvaluateCSharpPackageReferencesSnapshot(
                Encoding.UTF8.GetBytes(ProjectXml()), [(PackageId, "")],
                CentralXml("$(NetLibVersion)", extraProperty: propertyAssignments),
                hasAmbiguousDirectoryPackagesAuthority: false);

        CSharpPackageReferenceSnapshot reference = Assert.Single(result);
        Assert.Equal(expected, reference.Version);
        Assert.True(reference.CentrallyManaged);
    }

    [Theory]
    [InlineData("undefined-property")]
    [InlineData("conditioned-property")]
    [InlineData("conditioned-property-group")]
    [InlineData("property-function")]
    [InlineData("startswith-property-function")]
    [InlineData("forward-property-reference")]
    [InlineData("cyclic-property-reference")]
    [InlineData("item-reference")]
    [InlineData("metadata-reference")]
    [InlineData("project-property-override")]
    [InlineData("project-import")]
    [InlineData("valid-then-conditioned-reassignment")]
    [InlineData("valid-then-nonroot-reassignment")]
    [InlineData("valid-then-unresolved-reassignment")]
    [InlineData("dotted-property-name")]
    public void UnsupportedLocalCentralPropertyExpressionPreservesDirectReference(
        string scenario)
    {
        string project = ProjectXml();
        string central = scenario switch
        {
            "undefined-property" => CentralXml("$(MissingVersion)"),
            "conditioned-property" => CentralXml("$(NetLibVersion)", extraProperty:
                "<NetLibVersion Condition=\"'$(Configuration)' == 'Release'\">10.0.2</NetLibVersion>"),
            "conditioned-property-group" => CentralXml("$(NetLibVersion)")
                .Replace("</PropertyGroup>",
                    "</PropertyGroup><PropertyGroup Condition=\"'$(Configuration)' == 'Release'\"><NetLibVersion>10.0.2</NetLibVersion></PropertyGroup>",
                    StringComparison.Ordinal),
            "property-function" => CentralXml("$(NetLibVersion)", extraProperty:
                "<NetLibVersion>$([System.String]::Copy('10.0.2'))</NetLibVersion>"),
            "startswith-property-function" =>
                CentralXml("1.0.0-$(Prefix.StartsWith('10.'))", extraProperty:
                    "<Prefix>10.</Prefix>"),
            "forward-property-reference" => CentralXml("$(NetLibVersion)", extraProperty:
                "<NetLibVersion>$(LaterVersion)</NetLibVersion><LaterVersion>10.0.2</LaterVersion>"),
            "cyclic-property-reference" => CentralXml("$(NetLibVersion)", extraProperty:
                "<NetLibVersion>$(OtherVersion)</NetLibVersion><OtherVersion>$(NetLibVersion)</OtherVersion>"),
            "item-reference" => CentralXml("$(NetLibVersion)", extraProperty:
                "<NetLibVersion>1.0.@(Items)</NetLibVersion>"),
            "metadata-reference" => CentralXml("$(NetLibVersion)", extraProperty:
                "<NetLibVersion>1.0.%(Identity)</NetLibVersion>"),
            "project-property-override" => CentralXml("$(NetLibVersion)", extraProperty:
                "<NetLibVersion>10.0.2</NetLibVersion>"),
            "project-import" => CentralXml("$(NetLibVersion)", extraProperty:
                "<NetLibVersion>10.0.2</NetLibVersion>"),
            "valid-then-conditioned-reassignment" => CentralXml("$(NetLibVersion)",
                extraProperty:
                "<NetLibVersion>10.0.2</NetLibVersion><NetLibVersion Condition=\"'$(Configuration)' == 'Release'\">99.0.0</NetLibVersion>"),
            "valid-then-nonroot-reassignment" => CentralXml("$(NetLibVersion)",
                    extraProperty: "<NetLibVersion>10.0.2</NetLibVersion>")
                .Replace("</PropertyGroup>",
                    "</PropertyGroup><Target Name=\"Late\"><PropertyGroup><NetLibVersion>99.0.0</NetLibVersion></PropertyGroup></Target>",
                    StringComparison.Ordinal),
            "valid-then-unresolved-reassignment" => CentralXml("$(NetLibVersion)",
                extraProperty:
                "<NetLibVersion>10.0.2</NetLibVersion><NetLibVersion>$(MissingVersion)</NetLibVersion>"),
            "dotted-property-name" => CentralXml("$(Net.LibVersion)", extraProperty:
                "<Net.LibVersion>10.0.2</Net.LibVersion>"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        if (scenario == "project-property-override")
            project = ProjectXml(extraProperty:
                "<NetLibVersion>99.0.0</NetLibVersion>");
        else if (scenario == "project-import")
            project = ProjectXml(
                $"<Import Project=\"eng/Versions.props\" /><ItemGroup><PackageReference Include=\"{PackageId}\" /></ItemGroup>");

        List<CSharpPackageReferenceSnapshot> result =
            ProjectFileParser.EvaluateCSharpPackageReferencesSnapshot(
                Encoding.UTF8.GetBytes(project), [(PackageId, "")], central,
                hasAmbiguousDirectoryPackagesAuthority: false);

        CSharpPackageReferenceSnapshot reference = Assert.Single(result);
        Assert.Equal("", reference.Version);
        Assert.False(reference.CentrallyManaged);
    }

    [Fact]
    public void LiteralCentralVersionIgnoresUnrelatedPropertyBudgets()
    {
        var assignments = new StringBuilder();
        for (int index = 0;
             index < ProjectFileParser.MaxCSharpCentralPackageProperties;
             index++)
        {
            assignments.Append("<P").Append(index).Append(">1</P")
                .Append(index).Append('>');
        }

        List<CSharpPackageReferenceSnapshot> result =
            ProjectFileParser.EvaluateCSharpPackageReferencesSnapshot(
                Encoding.UTF8.GetBytes(ProjectXml(extraProperty: assignments.ToString())),
                [(PackageId, "")],
                CentralXml("5.6.0", extraProperty: assignments.ToString()),
                hasAmbiguousDirectoryPackagesAuthority: false);

        CSharpPackageReferenceSnapshot reference = Assert.Single(result);
        Assert.Equal("5.6.0", reference.Version);
        Assert.True(reference.CentrallyManaged);
    }

    [Fact]
    public void CentralPropertyCountOverBudgetPreservesDirectReference()
    {
        var assignments = new StringBuilder();
        for (int index = 0;
             index < ProjectFileParser.MaxCSharpCentralPackageProperties;
             index++)
        {
            assignments.Append("<P").Append(index).Append(">1</P")
                .Append(index).Append('>');
        }

        AssertCentralPropertyAuthorityFallsBack(
            CentralXml("$(P0)", extraProperty: assignments.ToString()));
    }

    [Fact]
    public void CentralPropertyValueOverBudgetPreservesDirectReference()
    {
        string oversized = new('1',
            ProjectFileParser.MaxCSharpCentralPackagePropertyValueChars + 1);
        AssertCentralPropertyAuthorityFallsBack(CentralXml("$(NetLibVersion)",
            extraProperty: $"<NetLibVersion>{oversized}</NetLibVersion>"));
    }

    [Fact]
    public void CentralPropertyExpansionCountOverBudgetPreservesDirectReference()
    {
        string expressions = string.Concat(Enumerable.Repeat("$(P)",
            ProjectFileParser.MaxCSharpCentralPackagePropertyExpansions));
        AssertCentralPropertyAuthorityFallsBack(CentralXml("$(NetLibVersion)",
            extraProperty: $"<P>1</P><NetLibVersion>{expressions}</NetLibVersion>"));
    }

    [Fact]
    public void UnresolvedAssignmentsDoNotChargeLaterCentralPropertySubstitutions()
    {
        string suffix = string.Concat(Enumerable.Repeat("$(P)",
            ProjectFileParser.MaxCSharpCentralPackagePropertyExpansions / 4));
        var assignments = new StringBuilder("<P>1</P>");
        for (int index = 0; index < 4; index++)
        {
            assignments.Append("<Unused").Append(index).Append(">$(Missing)")
                .Append(suffix).Append("</Unused").Append(index).Append('>');
        }
        assignments.Append("<NetLibVersion>1.2.3</NetLibVersion>");

        CSharpPackageReferenceSnapshot reference = Assert.Single(
            ProjectFileParser.EvaluateCSharpPackageReferencesSnapshot(
                Encoding.UTF8.GetBytes(ProjectXml()), [(PackageId, "")],
                CentralXml("$(NetLibVersion)", extraProperty: assignments.ToString()),
                hasAmbiguousDirectoryPackagesAuthority: false));

        Assert.Equal("1.2.3", reference.Version);
        Assert.True(reference.CentrallyManaged);
    }

    [Fact]
    public void CentralPropertyAggregateCharactersOverBudgetPreservesDirectReference()
    {
        string value = new('1', ProjectFileParser.MaxCSharpCentralPackagePropertyValueChars);
        int propertyCount =
            ProjectFileParser.MaxCSharpCentralPackageExpandedPropertyChars / value.Length + 1;
        var assignments = new StringBuilder();
        for (int index = 0; index < propertyCount; index++)
        {
            assignments.Append("<P").Append(index).Append('>')
                .Append(value).Append("</P").Append(index).Append('>');
        }

        AssertCentralPropertyAuthorityFallsBack(CentralXml("$(P0)",
            extraProperty: assignments.ToString()));
    }

    [Fact]
    public async Task SelectedCentralVersionWithoutExactCacheAssetFailsClosed()
    {
        string root = Directory.CreateTempSubdirectory("codenav-csharp-cpm-missing").FullName;
        try
        {
            WriteWorkspace(root, "99.0.0");
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var workspace = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                ["Cpm.Consumer"], CancellationToken.None);

            Assert.Empty(lease.Solution.Projects);
            Assert.Equal(["Cpm.Consumer"], lease.Coverage.FailedProjects);
            Assert.NotNull(lease.Coverage.FailedProjectCauses);
            Assert.Equal("csharp_semantic_central_package_asset_unavailable",
                lease.Coverage.FailedProjectCauses["Cpm.Consumer"]);
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    [Fact]
    public async Task RestoredCentralPackageWithoutCompatibleCompilerAssetKeepsEstablishedLoading()
    {
        const string packageId = "Microsoft.CodeAnalysis.Analyzers";
        const string version = "5.3.0";
        string packageDirectory = Path.Combine(ReferenceAssemblyLocator.GlobalPackagesRoot(),
            packageId.ToLowerInvariant(), version);
        Assert.True(Directory.Exists(packageDirectory),
            $"Required restored package fixture is missing: {packageDirectory}");
        Assert.False(Directory.Exists(Path.Combine(packageDirectory, "lib")),
            $"Package fixture unexpectedly contains compiler libraries: {packageDirectory}");

        string root = Directory.CreateTempSubdirectory("codenav-csharp-cpm-analyzer").FullName;
        try
        {
            WriteWorkspace(root, version, packageId);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);

            using var workspace = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                ["Cpm.Consumer"], CancellationToken.None);

            Assert.Single(lease.Solution.Projects);
            Assert.Empty(lease.Coverage.FailedProjects);
            Assert.DoesNotContain(lease.Solution.Projects.Single().MetadataReferences
                .OfType<PortableExecutableReference>(), reference =>
                    reference.FilePath?.Contains(packageId,
                        StringComparison.OrdinalIgnoreCase) == true);
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    private static void WriteWorkspace(string root, string version,
        string packageId = PackageId)
    {
        Directory.CreateDirectory(Path.Combine(root, "src"));
        WriteDirectoryPackages(root, version, packageId);
        File.WriteAllText(Path.Combine(root, "src", "Cpm.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>Cpm.Consumer</AssemblyName>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="{{packageId}}" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(root, "src", "Marker.cs"),
            "namespace Cpm.Consumer; public sealed class Marker { }");
    }

    private static void WritePackageFixture(string packagesRoot, string packageId,
        string version)
    {
        string fixtureDirectory = Path.Combine(packagesRoot, packageId.ToLowerInvariant(),
            version, "lib", "netstandard2.0");
        Directory.CreateDirectory(fixtureDirectory);
        File.Copy(typeof(Microsoft.CodeAnalysis.CSharp.CSharpCompilation).Assembly.Location,
            Path.Combine(fixtureDirectory, "Microsoft.CodeAnalysis.CSharp.dll"));
    }

    private static void WriteDirectoryPackages(string root, string version,
        string packageId = PackageId) =>
        File.WriteAllText(Path.Combine(root, "Directory.Packages.props"), $$"""
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="{{packageId}}" Version="{{version}}" />
              </ItemGroup>
            </Project>
            """);

    private static void WriteDirectoryPackagesWithProperty(string root, string version,
        string packageId = PackageId) =>
        File.WriteAllText(Path.Combine(root, "Directory.Packages.props"), $$"""
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <NetLibVersion>{{version}}</NetLibVersion>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="{{packageId}}" Version="$(NetLibVersion)" />
              </ItemGroup>
            </Project>
            """);

    private static void WriteProjectWithUnsupportedPackageScope(string root, string scenario)
    {
        string item = scenario switch
        {
            "project-item-conditioned" =>
                $"<ItemGroup><PackageReference Include=\"{PackageId}\" Condition=\"'$(TargetFramework)' == 'net472'\" /></ItemGroup>",
            "project-group-conditioned" =>
                $"<ItemGroup Condition=\"'$(TargetFramework)' == 'net472'\"><PackageReference Include=\"{PackageId}\" /></ItemGroup>",
            "project-target" =>
                $"<Target Name=\"CollectPackages\"><ItemGroup><PackageReference Include=\"{PackageId}\" /></ItemGroup></Target>",
            "project-choose" =>
                $"<Choose><When Condition=\"'$(TargetFramework)' == 'net472'\"><ItemGroup><PackageReference Include=\"{PackageId}\" /></ItemGroup></When></Choose>",
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        File.WriteAllText(Path.Combine(root, "src", "Cpm.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>Cpm.Consumer</AssemblyName>
              </PropertyGroup>
              {{item}}
            </Project>
            """);
    }

    private static (string ProjectXml, string CentralXml, bool Ambiguous)
        EvaluatorScenario(string scenario)
    {
        string project = ProjectXml();
        string central = CentralXml("5.6.0");
        bool ambiguous = false;
        switch (scenario)
        {
            case "version-override":
                project = ProjectXml($"<ItemGroup><PackageReference Include=\"{PackageId}\" VersionOverride=\"5.6.0\" /></ItemGroup>");
                break;
            case "global-package-reference":
                central = CentralXml("5.6.0", $"<GlobalPackageReference Include=\"Other.Package\" Version=\"1.0.0\" />");
                break;
            case "duplicate-package-version":
                central = CentralXml("5.6.0", $"<PackageVersion Include=\"{PackageId}\" Version=\"5.6.0\" />");
                break;
            case "update-package-version":
                central = CentralXml("5.6.0", $"<PackageVersion Update=\"{PackageId}\" Version=\"5.7.0\" />");
                break;
            case "remove-package-version":
                central = CentralXml("5.6.0", $"<PackageVersion Remove=\"{PackageId}\" />");
                break;
            case "range-version":
                central = CentralXml("[5.6.0,6.0.0)");
                break;
            case "floating-version":
                central = CentralXml("5.*");
                break;
            case "missing-mpvc":
                central = CentralXml("5.6.0", managePackageVersionsCentrally: null);
                break;
            case "project-disables-mpvc":
                project = ProjectXml(extraProperty: "<ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>");
                break;
            case "sdk-central-project":
                central = CentralXml("5.6.0").Replace("<Project>",
                    "<Project Sdk=\"Custom.Cpm.Sdk\">", StringComparison.Ordinal);
                break;
            case "conditioned-package-reference":
                project = ProjectXml($"<ItemGroup><PackageReference Include=\"{PackageId}\" Condition=\"'$(TargetFramework)' == 'net472'\" /></ItemGroup>");
                break;
            case "conditioned-project-item-group":
                project = ProjectXml($"<ItemGroup Condition=\"'$(TargetFramework)' == 'net472'\"><PackageReference Include=\"{PackageId}\" /></ItemGroup>");
                break;
            case "target-scoped-package-reference":
                project = ProjectXml($"<Target Name=\"Packages\"><ItemGroup><PackageReference Include=\"{PackageId}\" /></ItemGroup></Target>");
                break;
            case "choose-scoped-package-reference":
                project = ProjectXml($"<Choose><When Condition=\"'$(TargetFramework)' == 'net472'\"><ItemGroup><PackageReference Include=\"{PackageId}\" /></ItemGroup></When></Choose>");
                break;
            case "ambiguous-authority":
                ambiguous = true;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }
        return (project, central, ambiguous);
    }

    private static string ProjectXml(string? packageItems = null, string? extraProperty = null) =>
        $$"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            {{extraProperty}}
          </PropertyGroup>
          {{packageItems ?? $"<ItemGroup><PackageReference Include=\"{PackageId}\" /></ItemGroup>"}}
        </Project>
        """;

    private static string CentralXml(string version, string? extraItem = null,
        bool? managePackageVersionsCentrally = true, string? extraProperty = null) =>
        $$"""
        <Project>
          <PropertyGroup>
            {{(managePackageVersionsCentrally.HasValue ? $"<ManagePackageVersionsCentrally>{managePackageVersionsCentrally.Value.ToString().ToLowerInvariant()}</ManagePackageVersionsCentrally>" : "")}}
            {{extraProperty}}
          </PropertyGroup>
          <ItemGroup>
            <PackageVersion Include="{{PackageId}}" Version="{{version}}" />
            {{extraItem}}
          </ItemGroup>
        </Project>
        """;

    private static void AssertCentralPropertyAuthorityFallsBack(string centralXml)
    {
        CSharpPackageReferenceSnapshot reference = Assert.Single(
            ProjectFileParser.EvaluateCSharpPackageReferencesSnapshot(
                Encoding.UTF8.GetBytes(ProjectXml()), [(PackageId, "")], centralXml,
                hasAmbiguousDirectoryPackagesAuthority: false));
        Assert.Equal("", reference.Version);
        Assert.False(reference.CentrallyManaged);
    }

    private static string PackageReferencePath(Project project) =>
        Assert.Single(project.MetadataReferences.OfType<PortableExecutableReference>(),
            IsPackageReference).FilePath!;

    private static bool IsPackageReference(PortableExecutableReference reference) =>
        reference.FilePath is { } filePath && Path.GetFileName(filePath).Equals(
            "Microsoft.CodeAnalysis.CSharp.dll", StringComparison.OrdinalIgnoreCase);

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
