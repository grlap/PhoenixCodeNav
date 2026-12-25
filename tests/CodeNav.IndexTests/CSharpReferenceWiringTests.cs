using System.Text.Json;
using CodeNav.Core.Indexing;
using CodeNav.Core.Semantic;
using CodeNav.Mcp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static CodeNav.Tests.CSharpToolWorkspace;

namespace CodeNav.Tests;

/// <summary>
/// Proves that a search finds uses that bind only through projects which do not mention the symbol,
/// that it reads no project which it did not compare with the index, and that a site which the
/// compiler left undecided is never presented as compiler-exact.
/// </summary>
public sealed class CSharpReferenceWiringTests
{
    private const string BaseRun = "M:Lib.Engine.Run";
    private const string ParseText = "M:Lib.Parser.Parse(System.String)";
    private const string ParseNumber = "M:Lib.Parser.Parse(System.Int32)";
    private const string Settings = """
        namespace Values
        {
            public static class Settings
            {
                public static string Text = "";
                public static int Number = 0;
            }
        }
        """;

    private const string Engine = """
        namespace Lib { public class Engine { public void Run() { } } }
        """;

    private const string Parser = """
        namespace Lib
        {
            public static class Parser
            {
                public static void Parse(string text) { }
                public static void Parse(int number) { }
            }
        }
        """;

    [Theory]
    [InlineData("net472")]
    [InlineData("net10.0")]
    public void CallThroughADerivedTypeOfAnotherProjectIsFound(string targetFramework)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project(targetFramework, "", "")),
            ("Lib/Engine.cs", Engine),
            ("Mid/Mid.csproj", Project(targetFramework, "", ReferenceTo("Lib"))),
            ("Mid/Special.cs", "namespace Mid { public class Special : Lib.Engine { } }"),
            ("App/App.csproj", Project(targetFramework, "", ReferenceTo("Lib") + ReferenceTo("Mid"))),
            ("App/Consumer.cs", """
                namespace App
                {
                    public static class Consumer
                    {
                        public static void Direct(Lib.Engine engine) { engine.Run(); }
                        public static void Derived(Mid.Special special) { special.Run(); }
                    }
                }
                """),
        ], tools =>
        {
            JsonElement result = ExactReferences(tools, BaseRun);
            Assert.Equal(["engine.Run()", "special.Run()"], CallSites(result));
            Assert.Equal(3, result.GetProperty("coverage").GetProperty("loadedProjects").GetInt32());

            JsonElement callers = SemanticRetry.ParseExactWithRetry(() =>
                tools.Callers(name: "Run", timeoutMs: 60000));
            Assert.Equal(["App.Consumer.Derived(Mid.Special)", "App.Consumer.Direct(Lib.Engine)"],
                callers.GetProperty("callers").EnumerateArray()
                    .Select(caller => caller.GetProperty("caller").GetProperty("display").GetString())
                    .Order(StringComparer.Ordinal));
        });
    }

    [Theory]
    [InlineData(ParseText, "Parser.Parse(Settings.Text)")]
    [InlineData(ParseNumber, "Parser.Parse(Settings.Number)")]
    public void ArgumentTypeFromAnotherProjectSelectsTheOverload(string overload, string callSite)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Parser.cs", Parser),
            ("Values/Values.csproj", Project("net10.0", "", "")),
            ("Values/Settings.cs", Settings),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib") + ReferenceTo("Values"))),
            ("App/Consumer.cs", """
                using Lib;
                using Values;
                namespace App
                {
                    public static class Consumer
                    {
                        public static void Text() { Parser.Parse(Settings.Text); }
                        public static void Number() { Parser.Parse(Settings.Number); }
                    }
                }
                """),
        ], tools => Assert.Equal([callSite], CallSites(ExactReferences(tools, overload))));
    }

    [Fact]
    public void QuestionFromAUseSearchesEveryProjectThatCanUseTheDeclaration()
    {
        static string Consumer(string project) => $$"""
            namespace {{project}}
            {
                public class Special : Lib.Engine
                {
                    public static void Start(Lib.Engine engine) { engine.Run(); }
                }
            }
            """;
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Engine.cs", Engine),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("App/Consumer.cs", Consumer("App")),
            ("Other/Other.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("Other/Consumer.cs", Consumer("Other")),
        ], tools =>
        {
            // Every question is the first one about its symbol, so no earlier load can help it.
            JsonElement callers = SemanticRetry.ParseExactWithRetry(() =>
                tools.Callers(name: "Run", path: "App/Consumer.cs", line: 5, timeoutMs: 60000));
            Assert.Equal(["App", "Other"], callers.GetProperty("callers").EnumerateArray()
                .Select(caller => caller.GetProperty("caller").GetProperty("assembly").GetString())
                .Order(StringComparer.Ordinal));
            AssertBothConsumers(SemanticRetry.ParseExactWithRetry(() => tools.References(
                name: "Run", path: "App/Consumer.cs", line: 5, timeoutMs: 60000)));
            AssertBothConsumers(SemanticRetry.ParseExactWithRetry(() => tools.References(
                name: "Engine", path: "App/Consumer.cs", line: 3, timeoutMs: 60000)));
            Assert.Equal(2, SemanticRetry.ParseExactWithRetry(() => tools.Implementations(
                    name: "Engine", path: "App/Consumer.cs", line: 3, timeoutMs: 60000))
                .GetProperty("implementations").GetArrayLength());
            Assert.Equal(2, SemanticRetry.ParseExactWithRetry(() => tools.TypeHierarchy(
                    name: "Engine", path: "App/Consumer.cs", line: 3, timeoutMs: 60000))
                .GetProperty("derivedOrImplementing").GetArrayLength());
        });

        static void AssertBothConsumers(JsonElement result) =>
            Assert.Equal(["App", "Other"], result.GetProperty("groups").EnumerateArray()
                .Select(group => group.GetProperty("project").GetString())
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ProjectWithoutSourcesPassesItsReferencesOn()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Parser.cs", Parser),
            // The search gives App its reference to Lib in any case, but not the one to Values.
            ("Values/Values.csproj", Project("net10.0", "", "")),
            ("Values/Settings.cs", Settings),
            ("All/All.csproj", Project("net10.0", "", ReferenceTo("Lib") + ReferenceTo("Values"))),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("All"))),
            ("App/Consumer.cs", """
                namespace App
                {
                    public static class Consumer
                    {
                        public static void Text() { Lib.Parser.Parse(Values.Settings.Text); }
                        public static void Number() { Lib.Parser.Parse(Values.Settings.Number); }
                    }
                }
                """),
        ], tools =>
        {
            JsonElement result = SemanticRetry.ParseWithRetry(() =>
                    tools.References(documentationCommentId: ParseText, timeoutMs: 60000),
                json => json.TryGetProperty("totalReferences", out _), "references");
            Assert.Equal(["Lib.Parser.Parse(Values.Settings.Text)"], CallSites(result));
            AssertSourceNotIndexed(result, "All");
        });
    }

    [Theory]
    [InlineData("""<Import Project="../Shared/Shared.projitems" Label="Shared" />""")]
    // A generator can produce the whole source, and nothing says so where Phoenix can read it.
    [InlineData("""<ItemGroup><InternalsVisibleTo Include="Tests" /></ItemGroup>""")]
    public void ProjectWhoseSourceIsNotIndexedIsReportedAndKeepsItsBuiltAssembly(string items)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Parser.cs", Parser),
            ("Shared/Settings.cs", Settings),
            ("Shared/Shared.projitems", """
                <Project><ItemGroup>
                  <Compile Include="$(MSBuildThisFileDirectory)Settings.cs" />
                </ItemGroup></Project>
                """),
            ("Values/Values.csproj", Project("net10.0", "", items)),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib") + """
                <ItemGroup><Reference Include="Values">
                  <HintPath>../out/Values.dll</HintPath>
                </Reference></ItemGroup>
                """)),
            ("App/Consumer.cs", """
                namespace App
                {
                    public static class Consumer
                    {
                        public static void Text() { Lib.Parser.Parse(Values.Settings.Text); }
                        public static void Number() { Lib.Parser.Parse(Values.Settings.Number); }
                    }
                }
                """),
        ], (tools, manager) =>
        {
            string output = Directory.CreateDirectory(
                Path.Combine(manager.WorkspaceRoot, "out")).FullName;
            Assert.True(CSharpCompilation.Create("Values", [CSharpSyntaxTree.ParseText(Settings)],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .Emit(Path.Combine(output, "Values.dll")).Success);

            JsonElement result = SemanticRetry.ParseWithRetry(() =>
                    tools.References(documentationCommentId: ParseText, timeoutMs: 60000),
                json => json.TryGetProperty("totalReferences", out _), "references");
            Assert.Equal(["Lib.Parser.Parse(Values.Settings.Text)"], CallSites(result));
            AssertSourceNotIndexed(result, "Values");
            // The built assembly takes the place of the project, so nothing is missing here.
            Assert.True(result.GetProperty("totalIsLowerBound").GetBoolean());
        });
    }

    [Theory]
    // Its source is not indexed, or Phoenix cannot compile its language.
    [InlineData("Generated/Generated.csproj", "", "Other", "project_load_failed")]
    [InlineData("Generated/Generated.fsproj", "", "Other", "unsupported_language_projects_skipped")]
    [InlineData("Generated/Generated.csproj", "Mid", "Other", "project_load_failed")]
    // A C# project of the same name is loaded, but nobody references it.
    [InlineData("Generated/Generated.fsproj", "", "Generated", "unsupported_language_projects_skipped")]
    public void SiteInAProjectWithoutOneOfItsDependenciesIsNoLowerBound(string dependency,
        string through, string unrelated, string reason)
    {
        string missing = $"""<ItemGroup><ProjectReference Include="../{dependency}" /></ItemGroup>""";
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Ping.cs", """
                namespace Shared { public static class ObjectPing { public static void Ping(this object value) { } } }
                """),
            // The better overload for a string: the real build chooses Generated.
            (dependency, Project("net10.0", "", "")),
            ("Mid/Mid.csproj", Project("net10.0", "", missing)),
            ("Mid/Mid.cs", "namespace Mid { public class Marker { } }"),
            ($"Unrelated/{unrelated}.csproj", Project("net10.0", "", "")),
            ("Unrelated/Unrelated.cs", "namespace Unrelated { public class Marker { } }"),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib") +
                (through.Length > 0 ? ReferenceTo(through) : missing))),
            ("App/Consumer.cs", """
                using Shared;
                namespace App
                {
                    public static class Consumer
                    {
                        public static void Start() { "text".Ping(); }
                    }
                }
                """),
        ], tools =>
        {
            JsonElement result = SemanticRetry.ParseWithRetry(() => tools.References(
                    documentationCommentId: "M:Shared.ObjectPing.Ping(System.Object)", timeoutMs: 60000),
                json => json.TryGetProperty("totalReferences", out _), "references");
            Assert.Equal(["\"text\".Ping()"], CallSites(result));
            Assert.Equal("indexed", Confidence(result));
            Assert.Contains(reason, result.GetProperty("partialReason").GetString(),
                StringComparison.Ordinal);
            Assert.False(result.TryGetProperty("totalIsLowerBound", out JsonElement lowerBound) &&
                         lowerBound.ValueKind == JsonValueKind.True);
            Assert.StartsWith("1 ", result.GetProperty("summary").GetString());
        });
    }

    [Fact]
    public async Task EarlierCallDoesNotDecideWhichReferenceACycleLoses()
    {
        // Both files named B are one compilation, so A and B reference each other.
        await WithWorkspaceAsync(
        [
            ("A/A.csproj", Project("net10.0", "", ReferenceTo("B"))),
            ("A/A.cs", "namespace A { public class First { } }"),
            ("B/B.csproj", Project("net10.0", "", "")),
            ("B/B.cs", "namespace B { public class Second { } }"),
            ("Tools/B.csproj", Project("net10.0", "", ReferenceTo("A"))),
            ("Tools/Tool.cs", "namespace B { public class Tool { } }"),
            ("0First/0First.csproj", Project("net10.0", "", ReferenceTo("B"))),
            ("0First/Start.cs", "namespace First { public class Start { } }"),
        ], async (root, dbPath) =>
        {
            using var fresh = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease expected = await fresh.EnsureLoadedAsync(["A", "B"],
                CancellationToken.None);
            Assert.Equal(["B"], References(expected.Solution, "A"));
            Assert.Empty(References(expected.Solution, "B"));
            // B lost its reference to A, and A is compiled against B.
            Assert.Equal(["A", "B"], expected.Coverage.ProjectsMissingDependency!
                .Order(StringComparer.Ordinal));

            using var used = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease wider = await used.EnsureLoadedAsync(["0First", "A", "B"],
                CancellationToken.None);
            using SemanticSolutionLease narrow = await used.EnsureLoadedAsync(["A", "B"],
                CancellationToken.None);
            foreach (Solution solution in new[] { wider.Solution, narrow.Solution })
            {
                Assert.Equal(["B"], References(solution, "A"));
                Assert.Empty(References(solution, "B"));
            }
        });
    }

    [Theory]
    // The tool uses its own project's Api and, through the reference that is left out, A's helper.
    [InlineData("M:B.Api.Run", 1)]
    [InlineData("M:A.Helper.Help", 0)]
    public void ProjectThatLostAReferenceToACycleIsNamedInAnInexactAnswer(string documentationId,
        int found)
    {
        WithFiles(
        [
            ("A/A.csproj", Project("net10.0", "", ReferenceTo("B"))),
            ("A/Helper.cs", "namespace A { public class Helper { public static void Help() { } } }"),
            ("B/B.csproj", Project("net10.0", "", "")),
            ("B/Api.cs", "namespace B { public class Api { public static void Run() { } } }"),
            ("Tools/B.csproj", Project("net10.0", "", ReferenceTo("A"))),
            ("Tools/Tool.cs", "namespace B { public class Tool { void Start() { Api.Run(); A.Helper.Help(); } } }"),
        ], (tools, manager) =>
        {
            JsonElement result = SemanticRetry.ParseWithRetry(() =>
                    tools.References(documentationCommentId: documentationId, timeoutMs: 60000),
                json => json.TryGetProperty("totalReferences", out _), "references");
            Assert.Equal(found, result.GetProperty("totalReferences").GetInt32());
            Assert.Equal("indexed", Confidence(result));
            Assert.True(result.GetProperty("partial").GetBoolean());
            Assert.Equal("project_model_unproven", result.GetProperty("partialReason").GetString());
            Assert.Equal(["dependency_inputs_unproven:A", "project_reference_cycle:B"],
                result.GetProperty("coverage").GetProperty("unprovenCompilerInputs")
                    .EnumerateArray().Select(group => group.GetProperty("cause").GetString() + ":" +
                        string.Join(',', group.GetProperty("projects").EnumerateArray())));

            // The record of an earlier attempt can be there first.
            JsonElement operation = default;
            Assert.True(SpinWait.SpinUntil(() => TryReadLastReferences(manager.WorkspaceRoot,
                    out operation) && operation.GetProperty("result").GetString() == "partial", 10000),
                $"no partial references record reached telemetry, the last one is {operation}");
            Assert.Equal("project_model_unproven", operation.GetProperty("reason").GetString());
        });
    }

    private static bool TryReadLastReferences(string root, out JsonElement operation)
    {
        operation = default;
        string directory = Path.Combine(root, ".codenav", "telemetry");
        // The writer runs in the background and creates the directory with its first record.
        if (!Directory.Exists(directory)) return false;
        foreach (string path in Directory.EnumerateFiles(directory, "phoenix-*.jsonl"))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains("\"semanticOp\"", StringComparison.Ordinal) ||
                    !line.Contains("\"references\"", StringComparison.Ordinal)) continue;
                try
                {
                    operation = JsonDocument.Parse(line).RootElement.Clone();
                }
                catch (JsonException)
                {
                    // The writer has not finished this line.
                }
            }
        }
        return operation.ValueKind == JsonValueKind.Object;
    }

    [Fact]
    public async Task ReferencesDoNotDependOnWhatEarlierCallsLoaded()
    {
        await WithWorkspaceAsync(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Engine.cs", Engine),
            ("Mid/Mid.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("Mid/Special.cs", "namespace Mid { public class Special : Lib.Engine { } }"),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Mid"))),
            ("App/Consumer.cs", "namespace App { public class Consumer : Mid.Special { } }"),
        ], async (root, dbPath) =>
        {
            string[] all = ["Lib", "Mid", "App"];
            using var fresh = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using SemanticSolutionLease expected = await fresh.EnsureLoadedAsync(all,
                CancellationToken.None);
            Assert.Equal(["Lib", "Mid"], References(expected.Solution, "App"));

            using var used = new SemanticWorkspace(root, dbPath, enableRoslynPersistence: false);
            using (await used.EnsureLoadedAsync(["App"], CancellationToken.None)) { }
            using (await used.EnsureLoadedAsync(["Mid", "App"], CancellationToken.None)) { }
            using SemanticSolutionLease complete = await used.EnsureLoadedAsync(all,
                CancellationToken.None);
            foreach (string project in all)
                Assert.Equal(References(expected.Solution, project),
                    References(complete.Solution, project));

            // Another call for the same projects, or for some of them, keeps every compilation.
            using SemanticSolutionLease again = await used.EnsureLoadedAsync(all,
                CancellationToken.None);
            Assert.Same(complete.Solution, again.Solution);
            using SemanticSolutionLease part = await used.EnsureLoadedAsync(["Lib"],
                CancellationToken.None);
            Assert.Same(complete.Solution, part.Solution);
            Assert.Null(complete.SearchScope);
            Assert.Equal(["Lib"], part.SearchScope!.Select(project => project.Name));
        });
    }

    [Fact]
    public void DeletedUseInAProjectOfAnEarlierCallIsNotReported()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Contract.cs", """
                namespace Lib
                {
                    public interface IContract { }
                    public class Origin { public static void Launch() { } }
                }
                """),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("App/Consumer.cs", """
                namespace App
                {
                    public class Implementation : Lib.IContract { }
                    public class Successor : Lib.Origin { }
                    public static class Consumer { public static void Start() { Lib.Origin.Launch(); } }
                }
                """),
        ], (tools, manager) =>
        {
            AssertUses(1);

            Write(manager.WorkspaceRoot, "App/Consumer.cs", "namespace App { public class Empty { } }");
            IndexManagerTestSupport.RefreshAndWait(manager, ["App/Consumer.cs"],
                queries => queries.ContentByPath("App/Consumer.cs")?
                    .Contains("Empty", StringComparison.Ordinal) == true,
                "the deleted use was not indexed");
            AssertUses(0);

            void AssertUses(int count)
            {
                Assert.Equal(count, ExactReferences(tools, "M:Lib.Origin.Launch")
                    .GetProperty("totalReferences").GetInt32());
                AssertCount("callers", () => tools.Callers(name: "Launch", timeoutMs: 60000));
                AssertCount("implementations",
                    () => tools.Implementations(name: "IContract", timeoutMs: 60000));
                AssertCount("derivedOrImplementing",
                    () => tools.TypeHierarchy(name: "Origin", timeoutMs: 60000));

                // Without a compiler-proven implementer the last two are not exact, so the wait for
                // a usable answer cannot look at the confidence.
                void AssertCount(string property, Func<string> call) => SemanticRetry.ParseWithRetry(
                    call, json => json.TryGetProperty(property, out JsonElement items) &&
                                  items.GetArrayLength() == count, $"{count} {property}");
            }
        });
    }

    [Theory]
    [InlineData("public void Read(string text) { }", "public void Read(int number) { }",
        "M:Lib.Reader.Read(System.String)", "new Reader().Read(value)")]
    [InlineData("public Reader(string text) { }", "public Reader(int number) { }",
        "M:Lib.Reader.#ctor(System.String)", "new Reader(value)")]
    [InlineData("public Reader(string text) { }", "public Reader(int[] numbers) { }",
        "M:Lib.Reader.#ctor(System.String)", "new Reader(null)")]
    [InlineData("public string this[string key] => key;", "public string this[int index] => \"\";",
        "P:Lib.Reader.Item(System.String)", "new Reader()[value]", false)]
    public void SiteThatTheCompilerLeftUndecidedIsNotExact(string member, string overload,
        string documentationId, string use, bool isCallee = true)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Reader.cs", $$"""
                namespace Lib
                {
                    public class Reader
                    {
                        {{member}}
                        {{overload}}
                    }
                }
                """),
            ("Lib/Consumer.cs", $$"""
                namespace Lib
                {
                    public static class Consumer
                    {
                        public static object Start(dynamic value) { return {{use}}; }
                    }
                }
                """),
        ], tools =>
        {
            JsonElement references = SemanticRetry.ParseWithRetry(() =>
                    tools.References(documentationCommentId: documentationId, timeoutMs: 60000),
                json => json.TryGetProperty("totalReferences", out _), "references");
            Assert.Equal([$"return {use}"], CallSites(references));
            Assert.False(references.TryGetProperty("totalIsLowerBound", out JsonElement lowerBound) &&
                         lowerBound.ValueKind == JsonValueKind.True);
            AssertUnresolved(references);

            JsonElement callers = SemanticRetry.ParseWithRetry(() =>
                    tools.Callers(path: "Lib/Reader.cs", line: 5, timeoutMs: 60000),
                json => json.TryGetProperty("callers", out _), "callers");
            Assert.Equal(1, callers.GetProperty("callers").GetArrayLength());
            AssertUnresolved(callers);
            if (!isCallee) return;
            AssertUnresolved(SemanticRetry.ParseWithRetry(() =>
                    tools.Callees(name: "Start", timeoutMs: 60000),
                json => json.TryGetProperty("callees", out _), "callees"));
        });

        static void AssertUnresolved(JsonElement result)
        {
            Assert.Equal("indexed", Confidence(result));
            Assert.True(result.GetProperty("partial").GetBoolean());
            Assert.Contains("unresolved_reference_sites",
                result.GetProperty("partialReason").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ProjectThatMakesTheAnswerUnprovenIsNamedBeforeItsConsumersDependencies()
    {
        const string friend = "<ItemGroup><InternalsVisibleTo Include=\"Middle\" /></ItemGroup>";
        WithFiles(
        [
            ("Directory.Build.targets", """
                <Project><ItemGroup><InternalsVisibleTo Remove="Other" /></ItemGroup></Project>
                """),
            ("Zeta/Zeta.csproj", Project("net10.0", "", friend)),
            ("Zeta/Secret.cs", "namespace Zeta { internal static class Secret { } }"),
            ("Alpha/Alpha.csproj", Project("net10.0", "", friend)),
            ("Alpha/Helper.cs", "namespace Alpha { public static class Helper { } }"),
            ("Middle/Middle.csproj",
                Project("net10.0", "", friend + ReferenceTo("Alpha") + ReferenceTo("Zeta"))),
            ("Middle/Consumer.cs", """
                namespace Middle { public static class Consumer { public static string Name = nameof(Zeta.Secret); } }
                """),
        ], tools =>
        {
            JsonElement result = SemanticRetry.ParseWithRetry(
                () => tools.References(name: "Secret", timeoutMs: 60000),
                json => json.TryGetProperty("totalReferences", out _), "references");
            Assert.Contains("project_model_unproven", result.GetProperty("partialReason").GetString(),
                StringComparison.Ordinal);
            Assert.Equal(["Zeta", "Middle", "Alpha"], result.GetProperty("coverage")
                .GetProperty("unprovenFriendAssemblyProjects").EnumerateArray()
                .Select(project => project.GetString()));
        });
    }

    [Fact]
    public void NameOfAnOverloadedMethodStaysExact()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Parser.cs", Parser),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("App/Consumer.cs", """
                namespace App
                {
                    /// <summary>Uses <see cref="Lib.Parser.Parse"/>.</summary>
                    public static class Consumer
                    {
                        public static string Name() { return nameof(Lib.Parser.Parse); }
                        public static void Start() { Lib.Parser.Parse("text"); }
                    }
                }
                """),
        ], tools =>
        {
            JsonElement result = ExactReferences(tools, ParseText);
            Assert.Equal(1, result.GetProperty("kinds").GetProperty("call").GetInt32());
            JsonElement callers = SemanticRetry.ParseExactWithRetry(() =>
                tools.Callers(path: "Lib/Parser.cs", line: 5, timeoutMs: 60000));
            Assert.Equal("App.Consumer.Start()", Assert.Single(callers.GetProperty("callers")
                .EnumerateArray()).GetProperty("caller").GetProperty("display").GetString());
        });
    }

    [Fact]
    public void ProjectOfTheQuestionCountsAsSearchedBeyondTheProjectBudget()
    {
        const string use = """
            namespace Uses { public static class Consumer { public static void Start(Lib.Engine engine) { engine.Run(); } } }
            """;
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Engine.cs", Engine),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("App/Consumer.cs", use),
            ("App/More.cs", use.Replace("Consumer", "More", StringComparison.Ordinal)),
            ("Zeta/Zeta.csproj", Project("$(Undeclared)", "", ReferenceTo("Lib"))),
            ("Zeta/Consumer.cs", use),
        ], tools =>
        {
            JsonElement result = SemanticRetry.ParseWithRetry(() => tools.References(name: "Run",
                    path: "Zeta/Consumer.cs", line: 1, maxProjects: 1, timeoutMs: 60000),
                json => json.TryGetProperty("totalReferences", out _), "references");
            Assert.Equal(3, result.GetProperty("totalReferences").GetInt32());
            Assert.Contains("project_model_unproven", result.GetProperty("partialReason").GetString(),
                StringComparison.Ordinal);
        });
    }

    private static void AssertSourceNotIndexed(JsonElement result, string project)
    {
        Assert.Equal("indexed", Confidence(result));
        Assert.Contains("project_load_failed", result.GetProperty("partialReason").GetString(),
            StringComparison.Ordinal);
        JsonElement cause = Assert.Single(result.GetProperty("coverage")
            .GetProperty("failedProjectCauses").EnumerateArray());
        Assert.Equal("csharp_semantic_source_not_indexed", cause.GetProperty("cause").GetString());
        Assert.Equal(project,
            Assert.Single(cause.GetProperty("projects").EnumerateArray()).GetString());
    }

    private static string[] References(Solution solution, string project) =>
    [
        .. solution.Projects.Single(candidate => candidate.Name == project).ProjectReferences
            .Select(reference => solution.GetProject(reference.ProjectId)!.Name)
            .Order(StringComparer.Ordinal),
    ];

    /// <summary>The call on each reported line, without what surrounds it.</summary>
    private static string[] CallSites(JsonElement result) =>
    [
        .. result.GetProperty("groups").EnumerateArray()
            .SelectMany(group => group.GetProperty("samples").EnumerateArray())
            .Select(sample => sample.GetProperty("text").GetString()!)
            .Select(line => line[(line.IndexOf('{') + 1)..line.IndexOf(';')].Trim())
            .Order(StringComparer.Ordinal),
    ];
}
