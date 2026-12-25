using System.Text.Json;
using CodeNav.Core.Indexing;
using CodeNav.Core.Semantic;
using CodeNav.Mcp;

namespace CodeNav.Tests;

/// <summary>Small C# repositories for tests that ask the navigation tools about them.</summary>
internal static class CSharpToolWorkspace
{
    internal static void WithFiles((string Path, string Content)[] files,
        Action<NavigationTools> assert) =>
        WithFiles(files, (tools, _) => assert(tools));

    internal static void WithFiles((string Path, string Content)[] files,
        Action<NavigationTools, IndexManager> assert) =>
        WithWorkspaceAsync(files, (root, dbPath) =>
        {
            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(SpinWait.SpinUntil(() => manager.IsQueryable, 20000),
                "manager did not become queryable");
            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            assert(new NavigationTools(manager, semantic), manager);
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();

    internal static async Task WithWorkspaceAsync((string Path, string Content)[] files,
        Func<string, string, Task> assert)
    {
        string root = Directory.CreateTempSubdirectory("codenav-cs").FullName;
        try
        {
            foreach ((string path, string content) in files) Write(root, path, content);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);
            await assert(root, dbPath);
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    internal static string ReferenceTo(string project) =>
        $"<ItemGroup><ProjectReference Include=\"../{project}/{project}.csproj\" /></ItemGroup>";

    internal static string Project(string targetFramework, string properties, string items) => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>{targetFramework}</TargetFramework>
            {properties}
          </PropertyGroup>
          {items}
        </Project>
        """;

    internal static void Write(string root, string relativePath, string content)
    {
        string path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    internal static JsonElement ExactReferences(NavigationTools tools, string documentationId) =>
        SemanticRetry.ParseExactWithRetry(() =>
            tools.References(documentationCommentId: documentationId, timeoutMs: 60000));

    internal static string? Confidence(JsonElement result) =>
        result.GetProperty("meta").GetProperty("confidence").GetString();
}
