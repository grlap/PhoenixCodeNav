using System.Text.Json;
using static CodeNav.Tests.CSharpToolWorkspace;

namespace CodeNav.Tests;

/// <summary>Symbols whose name does not tell which projects use them: which projects a search reads,
/// and when it may call the answer exact.</summary>
public sealed class CSharpImplicitUseTests
{
    private const string Library = """
        using System.Collections;
        using System.Collections.Generic;
        namespace Lib
        {
            public interface ISized { int Size(); }
            public class Api
            {
                public Api(int number) { }
                public int this[int index] { get { return index; } }
                public static Api operator +(Api left, Api right) { return left; }
            }
            public class Bag : IEnumerable
            {
                public void Add(int item) { }
                public IEnumerator<int> GetEnumerator() { yield break; }
                IEnumerator IEnumerable.GetEnumerator() { return null; }
            }
            public class Scoped : ISized, System.IDisposable
            {
                public void Dispose() { }
                public System.Runtime.CompilerServices.TaskAwaiter GetAwaiter() { return default; }
                public void Deconstruct(out int left, out int right) { left = 0; right = 0; }
                int ISized.Size() { return 1; }
            }
        }
        """;

    // The consumer only knows this project's own names, so its text never names a type of Lib.
    private const string Facade = """
        namespace Mid
        {
            public class Things
            {
                public static Lib.Api First;
                public static Lib.Bag Second;
                public static Lib.Scoped Third;
                public static Lib.ISized Fourth;
                public static void One(Lib.Api value) { }
                public static void Many(Lib.Bag value) { }
            }
        }
        """;

    [Theory]
    [InlineData("M:Lib.Api.#ctor(System.Int32)", "Mid.Things.One(new(1));")]
    [InlineData("P:Lib.Api.Item(System.Int32)", "int value = Mid.Things.First[1];")]
    [InlineData("M:Lib.Api.op_Addition(Lib.Api,Lib.Api)", "var sum = Mid.Things.First + Mid.Things.First;")]
    [InlineData("M:Lib.Bag.Add(System.Int32)", "Mid.Things.Many(new() { 1 });")]
    [InlineData("M:Lib.Bag.GetEnumerator", "foreach (int item in Mid.Things.Second) { }")]
    [InlineData("M:Lib.Scoped.Deconstruct(System.Int32@,System.Int32@)", "var (left, right) = Mid.Things.Third;")]
    [InlineData("M:Lib.Scoped.GetAwaiter", "async void Wait() { await Mid.Things.Third; }")]
    [InlineData("M:Lib.Scoped.Dispose", "using (Mid.Things.Third) { }")]
    [InlineData("M:Lib.Scoped.Lib#ISized#Size", "int size = Mid.Things.Fourth.Size();")]
    public void UseWithoutTheNameOfTheMemberIsFoundInAnotherProject(string documentationId,
        string use)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Library.cs", Library),
            ("Mid/Mid.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("Mid/Things.cs", Facade),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Mid"))),
            ("App/Consumer.cs", $$"""
                namespace App
                {
                    public class Consumer
                    {
                        public static void Start()
                        {
                            {{use}}
                        }
                    }
                }
                """),
        ], tools =>
        {
            Assert.Equal([use], UsesInApp(ExactReferences(tools, documentationId)));
        });
    }

    [Fact]
    public void CallersIncludesUsesThatDoNotNameTheMember()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Api.cs", """
                namespace Lib
                {
                    public class Api
                    {
                        public Api(int number) { }
                    }
                }
                """),
            ("Mid/Mid.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("Mid/Things.cs", "namespace Mid { public class Things { public static void One(Lib.Api value) { } } }"),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Mid"))),
            ("App/Consumer.cs", "namespace App { public class Consumer { public static void Start() { Mid.Things.One(new(1)); } } }"),
        ], tools =>
        {
            JsonElement result = SemanticRetry.ParseExactWithRetry(() =>
                tools.Callers(path: "Lib/Api.cs", line: 5, timeoutMs: 60000));
            JsonElement caller = Assert.Single(result.GetProperty("callers").EnumerateArray());
            Assert.Equal("App/Consumer.cs", Assert.Single(caller.GetProperty("callSites")
                .EnumerateArray()).GetProperty("path").GetString());
        });
    }

    [Fact]
    public void CallersIncludesImplicitConversions()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Api.cs", """
                namespace Lib
                {
                    public class Api
                    {
                        public static implicit operator int(Api value) { return 1; }
                        public static Api First;
                    }
                }
                """),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("App/Consumer.cs", """
                namespace App
                {
                    public class Consumer
                    {
                        private int field = Lib.Api.First;
                        public int Size { get { int size = Lib.Api.First; return size; } }
                        public void Start() { System.Action later = () => { int local = Lib.Api.First; }; }
                        public int Cast() { return (int)Lib.Api.First + (int)Lib.Api.First; }
                    }
                }
                """),
        ], tools =>
        {
            JsonElement result = SemanticRetry.ParseExactWithRetry(() =>
                tools.Callers(path: "Lib/Api.cs", line: 5, timeoutMs: 60000));
            Assert.Equal(["App.Consumer.Cast(): 8", "App.Consumer.Size: 6", "App.Consumer.Start(): 7",
                    "App.Consumer.field: 5"],
                result.GetProperty("callers").EnumerateArray().Select(caller =>
                    caller.GetProperty("caller").GetProperty("display").GetString() + ": " + string.Join(
                        ',', caller.GetProperty("callSites").EnumerateArray()
                            .Select(site => site.GetProperty("line").GetInt32()).Distinct()))
                    .Order(StringComparer.Ordinal));
        });
    }

    [Theory]
    [InlineData("M:Lib.Api.#ctor(System.Int32)", "let value = 1", null)]
    [InlineData("M:Lib.Api.#ctor(System.Int32)", "let value = Lib.Api(1)", "unsupported_language_projects_skipped")]
    [InlineData("P:Lib.Api.Item(System.Int32)", "let value = 1", "unsupported_language_projects_skipped")]
    public void FSharpProjectMattersIfItCanUseTheMemberWithThisText(string documentationId,
        string code, string? reason)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Library.cs", Library),
            ("Script/Script.fsproj", Project("net10.0", "", ReferenceTo("Lib") +
                "<ItemGroup><Compile Include=\"Program.fs\" /></ItemGroup>")),
            ("Script/Program.fs", $"module Program\n{code}\n"),
        ], tools => AssertReason(reason, () => tools.References(
            documentationCommentId: documentationId, timeoutMs: 60000)));
    }

    [Fact]
    public void ProjectThatOnlyKnowsTheInterfaceIsSearchedForItsImplementation()
    {
        WithFiles(
        [
            ("Contract/Contract.csproj", Project("net10.0", "", "")),
            ("Contract/IStore.cs", "namespace Contract { public interface IStore { int this[int index] { get; } } }"),
            ("Lib/Lib.csproj", Project("net10.0", "", ReferenceTo("Contract"))),
            ("Lib/Store.cs", "namespace Lib { public class Store : Contract.IStore { public int this[int index] { get { return index; } } } }"),
            // It does not depend on Lib, but its call can reach Lib's indexer.
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Contract"))),
            ("App/Consumer.cs", "namespace App { public class Consumer { int Read(Contract.IStore store) { return store[1]; } } }"),
        ], tools =>
        {
            Assert.Single(UsesInApp(ExactReferences(tools, "P:Lib.Store.Item(System.Int32)")));
        });
    }

    [Theory]
    [InlineData("net10.0", "int this[int index] { get; }", "int this[int index] { get { return index; } }",
        "int value = store[1];", "P:Lib.Base.Item(System.Int32)")]
    // The compiler gives a project for another framework its own symbols for the same source.
    [InlineData("netstandard2.0", "void Dispose();", "void Dispose() { }", "store.Dispose();",
        "M:Lib.Base.Dispose")]
    public void InterfaceThatOnlyADerivedTypeNamesIsSearchedToo(string targetFramework,
        string required, string implementation, string use, string documentationId)
    {
        WithFiles(
        [
            ("Contract/Contract.csproj", Project(targetFramework, "", "")),
            ("Contract/IStore.cs", $$"""namespace Contract { public interface IStore { {{required}} } }"""),
            ("Lib/Lib.csproj", Project(targetFramework, "", "")),
            // Lib does not know the interface that its member implements here.
            ("Lib/Base.cs", $$"""namespace Lib { public class Base { public {{implementation}} } }"""),
            ("Adapter/Adapter.csproj", Project("net10.0", "", ReferenceTo("Lib") + ReferenceTo("Contract"))),
            ("Adapter/Store.cs", "namespace Adapter { public class Store : Lib.Base, Contract.IStore { } }"),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Contract"))),
            ("App/Consumer.cs", $$"""namespace App { public class Consumer { void Read(Contract.IStore store) { {{use}} } } }"""),
        ], tools =>
        {
            Assert.Single(UsesInApp(ExactReferences(tools, documentationId)));
        });
    }

    [Theory]
    // For the compiler, the member of Base implements the interface, but the call runs Cached.
    [InlineData("""
        public class Store : Lib.Base, Contract.IStore { }
        public class Cached : Store { public override int this[int index] { get { return 2; } } }
        """, "P:Adapter.Cached.Item(System.Int32)")]
    // The indexer of Store implements the interface, but its getter is the one of Base.
    [InlineData("public class Store : Lib.Base, Contract.IStore { public override int this[int index] { set { } } }",
        "P:Lib.Base.Item(System.Int32)")]
    public void InterfaceCallThatRunsAnotherMemberThanTheImplementationIsSearchedToo(string stores,
        string documentationId)
    {
        WithFiles(
        [
            ("Contract/Contract.csproj", Project("net10.0", "", "")),
            ("Contract/IStore.cs", "namespace Contract { public interface IStore { int this[int index] { get; } } }"),
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Base.cs", "namespace Lib { public class Base { public virtual int this[int index] { get { return index; } set { } } } }"),
            ("Adapter/Adapter.csproj", Project("net10.0", "", ReferenceTo("Lib") + ReferenceTo("Contract"))),
            ("Adapter/Stores.cs", $$"""namespace Adapter { {{stores}} }"""),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Contract"))),
            ("App/Consumer.cs", "namespace App { public class Consumer { int Read(Contract.IStore store) { return store[1]; } } }"),
        ], tools =>
        {
            Assert.Single(UsesInApp(ExactReferences(tools, documentationId)));
        });
    }

    [Theory]
    [InlineData("<InternalsVisibleTo Include=\"App\" />", "", null)]
    // Phoenix does not read the second file, so it knows that it may not know every friend.
    [InlineData("<InternalsVisibleTo Include=\"Other\" />", "<InternalsVisibleTo Include=\"App\" />",
        "project_model_unproven")]
    public void FriendThatDoesNotNameTheTypeIsSearched(string projectGrant, string importedGrant,
        string? reason)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", $"<ItemGroup>{projectGrant}</ItemGroup>")),
            ("Lib/Api.cs", """
                namespace Lib
                {
                    internal class Api
                    {
                        public Api(int number) { }
                    }
                    public class Things { internal static void One(Api value) { } }
                }
                """),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("App/Use.cs", "namespace App { class Use { void Start() { Lib.Things.One(new(1)); } } }"),
            .. importedGrant.Length == 0
                ? Array.Empty<(string, string)>()
                : [("Directory.Build.targets", $"<Project><ItemGroup>{importedGrant}</ItemGroup></Project>")],
        ], tools =>
        {
            int found = reason is null ? 1 : 0;
            Assert.Equal(found, UsesInApp(AssertReason(reason, () => tools.References(
                documentationCommentId: "M:Lib.Api.#ctor(System.Int32)", timeoutMs: 60000))).Length);
            Assert.Equal(found, AssertReason(reason,
                    () => tools.Callers(path: "Lib/Api.cs", line: 5, timeoutMs: 60000))
                .GetProperty("callers").EnumerateArray()
                .Count(caller => caller.GetProperty("callSites")[0].GetProperty("path").GetString() ==
                    "App/Use.cs"));
        });
    }

    [Theory]
    // The project names the type, but Phoenix knows no reference from it to Lib.
    [InlineData("public", false, "out_of_graph_candidates")]
    // It references Lib, but the index has no source for it.
    [InlineData("public", true, "project_load_failed")]
    // No other project can use a private constructor, whatever it contains.
    [InlineData("private", false, null)]
    [InlineData("private", true, null)]
    public void ProjectThatCannotBeSearchedMattersOnlyIfItCanUseTheMember(string constructor,
        bool referencesLib, string? reason)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Api.cs", $$"""
                namespace Lib
                {
                    public class Api
                    {
                        {{constructor}} Api(int number) { }
                        public static Api Create() { return new Api(1); }
                    }
                }
                """),
            .. referencesLib
                ? new[] { ("Other/Other.csproj", Project("net10.0", "", ReferenceTo("Lib"))) }
                : [
                    ("Other/Other.csproj", Project("net10.0", "", "")),
                    ("Other/Use.cs", "namespace Other { class Use { object value = new Lib.Api(2); } }"),
                ],
        ], tools =>
        {
            AssertReason(reason, () => tools.References(
                documentationCommentId: "M:Lib.Api.#ctor(System.Int32)", timeoutMs: 60000));
            JsonElement callers = AssertReason(reason,
                () => tools.Callers(path: "Lib/Api.cs", line: 5, timeoutMs: 60000));
            Assert.Equal(reason == "out_of_graph_candidates" ? ["Other"] : [],
                callers.TryGetProperty("outOfGraphCandidates", out JsonElement projects)
                    ? projects.EnumerateArray().Select(project => project.GetString())
                    : []);
        });
    }

    [Theory]
    [InlineData("M:Lib.Api.Refresh")]
    [InlineData("T:Lib.Api.Hidden")]
    [InlineData("F:Lib.Api.state")]
    public void PrivateDeclarationIsNotSearchedWhereOnlyItsNameOccurs(string documentationId)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Api.cs", """
                namespace Lib
                {
                    public class Api
                    {
                        private void Refresh() { }
                        private class Hidden { }
                        private int state;
                        public void Start() { Refresh(); object value = typeof(Hidden); state = 1; }
                    }
                }
                """),
            ("Script/Script.fsproj", Project("net10.0", "", ReferenceTo("Lib") +
                "<ItemGroup><Compile Include=\"Program.fs\" /></ItemGroup>")),
            ("Script/Program.fs", "module Program\nlet Refresh, Hidden, state = 1, 2, 3\n"),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("App/Same.cs", "namespace App { class Hidden { int state; void Refresh() { state = 1; } } }"),
            ("Other/Other.csproj", Project("net10.0", "", "")),
            ("Other/Same.cs", "namespace Other { class Hidden { } class Use : Hidden { int state; void Refresh() { state = 1; } } }"),
        ], tools =>
        {
            JsonElement result = ExactReferences(tools, documentationId);
            Assert.Equal(1, result.GetProperty("totalReferences").GetInt32());
            Assert.Equal(1, result.GetProperty("coverage").GetProperty("requestedProjects").GetInt32());
            if (documentationId[0] != 'M') return;
            Assert.Single(SemanticRetry.ParseExactWithRetry(() => tools.Callers(path: "Lib/Api.cs",
                line: 5, timeoutMs: 60000)).GetProperty("callers").EnumerateArray());
        });
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void PrivateMemberOfASharedFileIsNotOnlyUsedInOneProject(int line)
    {
        const string link = "<ItemGroup><Compile Include=\"../Shared/Api.cs\" /></ItemGroup>";
        WithFiles(
        [
            ("Shared/Api.cs", """
                namespace Shared
                {
                    public partial class Api
                    {
                        private Api(int number) { }
                        private void Refresh() { }
                    }
                }
                """),
            ("First/First.csproj", Project("net10.0", "", link)),
            ("First/Part.cs", "namespace Shared { public partial class Api { void Start() { new Api(1).Refresh(); } } }"),
            ("Second/Second.csproj", Project("net10.0", "", link)),
            ("Second/Part.cs", "namespace Shared { public partial class Api { void Stop() { new Api(2).Refresh(); } } }"),
        ], tools =>
        {
            JsonElement result = SemanticRetry.ParseWithRetry(
                () => tools.References(path: "Shared/Api.cs", line: line, timeoutMs: 60000),
                json => json.TryGetProperty("totalReferences", out _), "references");
            Assert.Equal(1, result.GetProperty("totalReferences").GetInt32());
            Assert.StartsWith("out_of_graph_candidates",
                result.GetProperty("partialReason").GetString(), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void ProjectBudgetKeepsTheProjectThatNamesTheType()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Api.cs", "namespace Lib { public class Api { public Api(int number) { } } }"),
            ("Early/Early.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("Early/Other.cs", "namespace Early { public class Other { } }"),
            ("Late/Late.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("Late/Consumer.cs", "namespace Late { public class Consumer { object value = new Lib.Api(1); } }"),
        ], tools =>
        {
            JsonElement result = SemanticRetry.ParseWithRetry(() => tools.References(
                    documentationCommentId: "M:Lib.Api.#ctor(System.Int32)", maxProjects: 2,
                    timeoutMs: 60000),
                json => json.TryGetProperty("totalReferences", out _), "references");
            Assert.Equal(1, result.GetProperty("totalReferences").GetInt32());
            Assert.Equal(["Early"], result.GetProperty("skippedCandidateProjects").EnumerateArray()
                .Select(project => project.GetString()));
            Assert.StartsWith("candidate_cluster_bounded",
                result.GetProperty("partialReason").GetString(), StringComparison.Ordinal);
        });
    }

    private static JsonElement AssertReason(string? reason, Func<string> call)
    {
        JsonElement result = reason is null
            ? SemanticRetry.ParseExactWithRetry(call)
            : SemanticRetry.ParseWithRetry(call, json => json.TryGetProperty("coverage",
                out JsonElement coverage) && coverage.TryGetProperty("loadedProjects", out _),
                "a compiler answer");
        Assert.Equal(reason, result.TryGetProperty("partialReason", out JsonElement partial)
            ? partial.GetString()!.Split(':')[0]
            : null);
        return result;
    }

    private static string[] UsesInApp(JsonElement result) =>
    [
        .. result.GetProperty("groups").EnumerateArray()
            .Where(group => group.GetProperty("project").GetString() == "App")
            .SelectMany(group => group.GetProperty("samples").EnumerateArray())
            .Select(sample => sample.GetProperty("text").GetString()!.Trim()),
    ];
}
