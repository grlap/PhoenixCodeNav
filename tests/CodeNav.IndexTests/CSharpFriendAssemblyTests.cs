using System.Text;
using System.Text.Json;
using CodeNav.Core.Semantic;
using CodeNav.Mcp;
using Microsoft.CodeAnalysis;
using static CodeNav.Tests.CSharpToolWorkspace;

namespace CodeNav.Tests;

/// <summary>Uses of internal members in a friend assembly: which grants Phoenix knows, and what it
/// answers when it cannot know them all.</summary>
public sealed class CSharpFriendAssemblyTests
{
    private const string RunMethod = "M:Lib.Engine.Run";

    // Without the grant the compiler does not know what Current is, so the call of Run is not even
    // a candidate.
    private const string Library = """
        namespace Lib
        {
            public class Hub
            {
                internal static Engine Current = new Engine();
            }
            internal class Engine
            {
                internal void Run() { }
            }
        }
        """;

    private const string Consumer = """
        namespace Lib.Tests { public class Consumer { void Start() { Lib.Hub.Current.Run(); } } }
        """;

    private const string GrantingBuildFile = """
        <Project><ItemGroup><InternalsVisibleTo Include="Lib.Tests" /></ItemGroup></Project>
        """;

    [Theory]
    [InlineData("""[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Lib.Tests")]""")]
    [InlineData("""[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Lib.Tests, PublicKey=00240000")]""")]
    [InlineData("""
        using System.Runtime.CompilerServices;
        [assembly: InternalsVisibleToAttribute(assemblyName: "Lib.Tests, PublicKey=" + Keys.Test)]
        internal static class Keys { internal const string Test = "00240000"; }
        """)]
    [InlineData("""
        using System.Runtime.CompilerServices;
        #if SIGNED
        [assembly: InternalsVisibleTo("Lib.Tests, PublicKey=00240000")]
        #else
        [assembly: InternalsVisibleTo("Lib.Tests")]
        #endif
        """)]
    [InlineData("""[assembly: global::System.Runtime.CompilerServices.InternalsVisibleTo("Lib.Tests, PublicKey=00240000")]""")]
    public void FriendNamedInSourceIsKnown(string source)
    {
        WithFiles(
            Workspace(Project("net10.0", "", ""), ("Lib/Grants.cs", source)),
            AssertUseIsFound);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeyedGrantIsReadFromAUtf16FileAndFromTheIndexWhenTheFileIsGone(bool fileExists)
    {
        const string source =
            """[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Lib.Tests, PublicKey=00240000")]""";
        await WithWorkspaceAsync(
            Workspace(Project("net10.0", "", ""), ("Lib/Grants.cs", source)),
            async (root, dbPath) =>
        {
            string path = Path.Combine(root, "Lib", "Grants.cs");
            if (fileExists) File.WriteAllText(path, source, Encoding.Unicode);
            else File.Delete(path);

            using var workspace = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease lease =
                await workspace.EnsureLoadedAsync(["Lib"], CancellationToken.None);
            Compilation? compilation = await Assert.Single(lease.Solution.Projects)
                .GetCompilationAsync();
            Assert.Contains("Lib.Tests", compilation!.Assembly.GetAttributes()
                .SelectMany(attribute => attribute.ConstructorArguments)
                .Select(argument => argument.Value as string));
        });
    }

    [Theory]
    [InlineData("""<InternalsVisibleTo Include="Lib.Tests" />""")]
    [InlineData("""<InternalsVisibleTo Include="Lib.Tests" Key="$(TestKey)" />""")]
    [InlineData("""<InternalsVisibleTo Include="Other;$(AssemblyName).Tests" />""")]
    [InlineData("""
        <AssemblyAttribute Include="System.Runtime.CompilerServices.InternalsVisibleToAttribute">
          <_Parameter1>$(MSBuildProjectName).Tests, PublicKey=$(TestKey)</_Parameter1>
        </AssemblyAttribute>
        """)]
    public void FriendNamedInABuildFileIsKnown(string item)
    {
        string group = $"<ItemGroup>{item}</ItemGroup>";
        string shared = $"<Project>{group}</Project>";

        WithFiles(Workspace(Project("net10.0", "", group)), AssertUseIsFound);
        WithFiles(Workspace(Project("net10.0", "", ""), ("Directory.Build.props", shared)),
            AssertUseIsFound);
        WithFiles(Workspace(Project("net10.0", "", ""), ("Directory.Build.targets", shared)),
            AssertUseIsFound);
    }

    [Theory]
    [InlineData("""<ItemGroup><InternalsVisibleTo Include="Lib.Tests" Condition="'$(Configuration)' == 'Debug'" /></ItemGroup>""")]
    [InlineData("""
        <Target Name="AddFriends" BeforeTargets="GetAssemblyAttributes">
          <ItemGroup><InternalsVisibleTo Include="$(AssemblyName).Tests" /></ItemGroup>
        </Target>
        """)]
    [InlineData("", """
        #if SIGNED
        #if TESTS
        [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Lib.Tests")]
        #endif
        #endif
        """)]
    public void FriendOfSomeBuildsMakesOnlyTheAnswersAboutInternalMembersUnproven(string items,
        string source = "")
    {
        const string library = """
            namespace Lib
            {
                public class Api
                {
                    public void Send(object value) { }
                    internal void Send(string value) { }
                }
            }
            """;
        const string consumer = """
            namespace Lib.Tests { class ApiConsumer { void Start() { new Lib.Api().Send("text"); } } }
            """;
        WithFiles(Workspace(Project("net10.0", "", items), ("Lib/Grants.cs", source),
            ("Lib/Api.cs", library), ("Lib.Tests/ApiConsumer.cs", consumer)), tools =>
        {
            AssertUnproven(() => tools.References(documentationCommentId: RunMethod,
                timeoutMs: 60000));
            // The answer of a build without the grant. A build with it chooses the internal overload.
            Assert.Equal(1, ExactReferences(tools, "M:Lib.Api.Send(System.Object)")
                .GetProperty("totalReferences").GetInt32());
        });
    }

    [Theory]
    // No project has this name.
    [InlineData("Generated.Proxies", 0)]
    // The active grant names the same friend.
    [InlineData("Lib.Tests", 1)]
    public void FriendOfSomeBuildsDoesNotMatterWhenItsAccessIsNotInDoubt(string friend, int uses)
    {
        WithFiles(Workspace(Project("net10.0", "", ""),
            ("Lib/Grants.cs", $"""
                using System.Runtime.CompilerServices;
                #if SIGNED
                [assembly: InternalsVisibleTo("{friend}, PublicKey=00240000")]
                #else
                [assembly: InternalsVisibleTo("{friend}")]
                #endif
                """),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("App/Program.cs", "namespace App { class Program { Lib.Hub hub; void Run() { } } }")),
            tools => Assert.Equal(uses, ExactReferences(tools, RunMethod)
                .GetProperty("totalReferences").GetInt32()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FriendNamedInOneOfTwoCompanionProjectFilesIsKnown(bool inLegacyFile)
    {
        // The SDK writes the attribute. For the legacy file, it depends on a target that is not read.
        const string grant =
            "<ItemGroup><InternalsVisibleTo Include=\"$(AssemblyName).Tests\" /></ItemGroup>";
        WithFiles(
        [
            ("Lib/Lib.csproj", $"""
                <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
                  <PropertyGroup><TargetFrameworkVersion>v4.7.2</TargetFrameworkVersion></PropertyGroup>
                  <ItemGroup><Compile Include="Library.cs" /></ItemGroup>
                  {(inLegacyFile ? grant : "")}
                  <Import Project="../eng/AssemblyInfo.targets" />
                </Project>
                """),
            .. Workspace(null, ("Lib/Lib.Net.csproj", Project("net10.0",
                "<AssemblyName>Lib</AssemblyName>", inLegacyFile ? "" : grant))),
        ], tools =>
        {
            if (inLegacyFile)
                AssertUnproven(() => tools.References(documentationCommentId: RunMethod,
                    timeoutMs: 60000));
            else
                AssertUseIsFound(tools);
        });
    }

    [Theory]
    [InlineData("Old/Directory.Build.targets", GrantingBuildFile)]
    // The other project file can evaluate a file differently that Phoenix read for this one.
    [InlineData("Directory.Build.props",
        """<Project><ItemGroup><InternalsVisibleTo Include="Other.Friend" /></ItemGroup></Project>""")]
    public void DirectoryBuildFileOfASameNamedProjectElsewhereMakesTheAnswerUnproven(string path,
        string content)
    {
        (string, string)[] elsewhere =
        [
            ("Old/Lib.csproj", Project("net10.0", "", "")),
            ("Old/Placeholder.cs", "namespace Old { public class Placeholder { } }"),
        ];
        WithFiles(Workspace(Project("net10.0", "", ""), elsewhere), tools =>
            Assert.Equal(0, ExactReferences(tools, RunMethod)
                .GetProperty("totalReferences").GetInt32()));
        WithFiles(Workspace(Project("net10.0", "", ""),
            [.. elsewhere, (path, content)]), tools =>
            AssertUnproven(() => tools.References(documentationCommentId: RunMethod,
                timeoutMs: 60000)));
    }

    [Theory]
    [InlineData("""<ItemGroup><InternalsVisibleTo Include="@(Partner)" /></ItemGroup>""", "", "")]
    [InlineData("""<ItemGroup><InternalsVisibleTo Include="$(Partner)" /></ItemGroup>""", "", "")]
    [InlineData("""<Import Project="../eng/Friends.targets" />""", "", "eng/Friends.targets")]
    [InlineData("""<Import Project="$(RepoRoot)eng/Common.targets" />""", "", "eng/Friends.targets")]
    [InlineData("""<Import Project="../tools/Directory.Build.targets" />""", "", "tools/Directory.Build.targets")]
    [InlineData("", """<Import Project="../Directory.Build.props" />""", "Directory.Build.props")]
    [InlineData("", "", "", "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(Lib.Names.Tests)]")]
    [InlineData("", "", "", """
        using Grant = System.Runtime.CompilerServices.InternalsVisibleToAttribute;
        [assembly: Grant("Lib.Tests, PublicKey=00240000")]
        """)]
    [InlineData("", "", "", """[assembly: Services.InternalsVisibleTo("Lib.Tests, PublicKey=00240000")]""")]
    // Another attribute with this name grants nothing, so it does not make the friend a known one.
    [InlineData("""<ItemGroup><InternalsVisibleTo Include="@(Partner)" /></ItemGroup>""", "", "", """
        [assembly: Example.CompilerServices.InternalsVisibleTo("Lib.Tests, PublicKey=00240000")]
        [assembly: Example.CompilerServices.InternalsVisibleTo("Lib.Tests")]
        namespace Example.CompilerServices
        {
            [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)]
            internal sealed class InternalsVisibleToAttribute(string name) : System.Attribute
            {
                public string Name { get; } = name;
            }
        }
        """)]
    public void FriendThatPhoenixCannotKnowMakesTheAnswerUnproven(string projectItems,
        string nearestProps, string sharedPath, string source = "")
    {
        var extra = new List<(string, string)>
        {
            ("Lib/Names.cs", """
                global using Services = System.Runtime.CompilerServices;
                namespace Lib { internal static class Names { internal const string Tests = "Lib.Tests, PublicKey=00240000"; } }
                """),
            ("Lib/Grants.cs", source),
        };
        if (nearestProps.Length > 0)
            extra.Add(("Lib/Directory.Build.props", $"<Project>{nearestProps}</Project>"));
        if (sharedPath.Length > 0) extra.Add((sharedPath, GrantingBuildFile));

        // Imports of a project for .NET Standard 2.0 do not make its other inputs unproven.
        WithFiles(Workspace(Project("netstandard2.0", "", projectItems), [.. extra]), tools =>
        {
            JsonElement references = AssertUnproven(() => tools.References(
                documentationCommentId: RunMethod, timeoutMs: 60000));
            Assert.Equal(["Lib"], references.GetProperty("coverage")
                .GetProperty("unprovenFriendAssemblyProjects").EnumerateArray()
                .Select(project => project.GetString()));
            AssertUnproven(() => tools.Callers(path: "Lib/Library.cs", line: 9, timeoutMs: 60000));
        });
    }

    [Theory]
    // The unread file says nothing about friends.
    [InlineData("""<Import Project="../eng/Version.targets" />""", "eng/Version.targets",
        "<Project><PropertyGroup><Version>1.0</Version></PropertyGroup></Project>")]
    // Phoenix has read this file.
    [InlineData("""<Import Project="../eng/Version.targets" />""", "Lib/Directory.Build.props",
        """<Project><ItemGroup><InternalsVisibleTo Include="Other.Friend" /></ItemGroup></Project>""")]
    // The tool set is not a part of the workspace, so it cannot read the file.
    [InlineData("""<Import Project="$(MSBuildExtensionsPath)/Any.targets" />""", "eng/Friends.targets",
        GrantingBuildFile)]
    public void UnreadImportWithoutASignOfFriendsKeepsTheAnswerExact(string import, string path,
        string content)
    {
        WithFiles(Workspace(Project("netstandard2.0", "", import), (path, content)), tools =>
            Assert.Equal(0, ExactReferences(tools, RunMethod)
                .GetProperty("totalReferences").GetInt32()));
    }

    [Fact]
    public void UnknownFriendsDoNotMatterWhenEverySearchedProjectIsAKnownFriend()
    {
        WithFiles(Workspace(Project("net10.0", "", """
            <ItemGroup><InternalsVisibleTo Include="Lib.Tests;@(Partner)" /></ItemGroup>
            """)), AssertUseIsFound);
    }

    [Fact]
    public void ImplementerInAnUnknownFriendIsNotDenied()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "",
                """<ItemGroup><InternalsVisibleTo Include="@(Partner)" /></ItemGroup>""")),
            ("Lib/Jobs.cs", "namespace Lib { internal interface IJob { } internal class LocalJob : IJob { } }"),
            ("Lib.Tests/Lib.Tests.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("Lib.Tests/TestJob.cs", "namespace Lib.Tests { internal class TestJob : Lib.IJob { } }"),
        ], tools =>
        {
            AssertUnproven(() => tools.Implementations(name: "IJob", timeoutMs: 60000));
            AssertUnproven(() => tools.TypeHierarchy(name: "IJob", timeoutMs: 60000));
        });
    }

    [Theory]
    [InlineData("internal class TestJob : Lib.IJob { }")]
    [InlineData("internal class TestJob : Lib.LocalJob { }")]
    [InlineData("internal class MiddleJob : Lib.LocalJob { } internal class TestJob : MiddleJob { }")]
    public void BaseTypeFromAProjectWithAnUnknownFriendMakesTheHierarchyUnproven(string derived)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "",
                """<ItemGroup><InternalsVisibleTo Include="@(Partner)" /></ItemGroup>""")),
            ("Lib/Jobs.cs", "namespace Lib { internal interface IJob : System.IDisposable { } internal class LocalJob { } }"),
            ("Lib.Tests/Lib.Tests.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("Lib.Tests/TestJob.cs", $"namespace Lib.Tests {{ {derived} }}"),
        ], tools =>
        {
            JsonElement hierarchy = AssertUnproven(() =>
                tools.TypeHierarchy(name: "TestJob", timeoutMs: 60000));
            Assert.Equal(["Lib"], hierarchy.GetProperty("coverage")
                .GetProperty("unprovenFriendAssemblyProjects").EnumerateArray()
                .Select(project => project.GetString()));
        });
    }

    private static (string, string)[] Workspace(string? libraryProject,
        params (string, string)[] extra) =>
    [
        .. libraryProject is null
            ? Array.Empty<(string, string)>()
            : [("Lib/Lib.csproj", libraryProject)],
        ("Lib/Library.cs", Library),
        ("Lib.Tests/Lib.Tests.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
        ("Lib.Tests/Consumer.cs", Consumer),
        .. extra,
    ];

    private static void AssertUseIsFound(NavigationTools tools)
    {
        JsonElement references = ExactReferences(tools, RunMethod);
        JsonElement group = Assert.Single(references.GetProperty("groups").EnumerateArray());
        Assert.Equal("Lib.Tests", group.GetProperty("project").GetString());
        Assert.Equal(1, group.GetProperty("count").GetInt32());
        Assert.False(references.TryGetProperty("partialReason", out _));

        JsonElement callers = SemanticRetry.ParseExactWithRetry(() =>
            tools.Callers(path: "Lib/Library.cs", line: 9, timeoutMs: 60000));
        Assert.Contains("Lib.Tests.Consumer.Start", Assert.Single(callers.GetProperty("callers")
            .EnumerateArray()).GetProperty("caller").GetRawText(), StringComparison.Ordinal);
    }

    private static JsonElement AssertUnproven(Func<string> call)
    {
        JsonElement result = SemanticRetry.ParseWithRetry(call,
            json => json.TryGetProperty("coverage", out JsonElement coverage) &&
                    coverage.TryGetProperty("loadedProjects", out _), "a compiler answer");
        Assert.Equal("indexed", Confidence(result));
        Assert.Contains("project_model_unproven", result.GetProperty("partialReason").GetString(),
            StringComparison.Ordinal);
        return result;
    }
}
