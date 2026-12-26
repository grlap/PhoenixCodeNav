using System.Text.Json;
using CodeNav.Mcp;
using static CodeNav.Tests.CSharpToolWorkspace;

namespace CodeNav.Tests;

/// <summary>From a declaration in the index to the symbol of the compiler: properties that a record
/// declares as parameters, and members whose compiler name differs from the written one.</summary>
public sealed class CSharpDeclarationLookupTests
{
    private const string Records = """
        namespace Lib
        {
            public record Plain(int Number);
            public record Below(int Number, int Own) : Plain(Number);
            public record struct Value(
                int Number,
                string Text);
            public partial record Split(int Number);
            public partial record Split { public int Number { get; } = 7; }
            public record Box<T>(T Content);
            public record Filled(int Content) : Box<int>(Content);
            [System.Serializable]
            public record Header(int First,
                int Second) : Hidden(First)
            {
                public int Sum(int Second) => First + Second;
            }
            public record Hidden(int First) : Plain(First) { private int Number { get; } }
            public record Deep(int Number) : Hidden(Number);
            public record Caption(string Value);
            public record Labels(Caption Other, Caption Caption);
        }
        """;

    private static void WithUses(string uses, Action<NavigationTools> assert) => WithFiles(
    [
        ("Lib/Lib.csproj", Project("net10.0", "", "")),
        ("Lib/Records.cs", Records),
        ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
        ("App/Uses.cs", $$"""
            namespace App
            {
                public class Uses
                {
                    public object Run(Lib.Plain plain, Lib.Below below, Lib.Value value, Lib.Split split,
                        Lib.Box<int> box)
                    {
                        {{uses}}
                    }
                }
            }
            """),
    ], assert);

    private static JsonElement Exact(Func<string> query)
    {
        JsonElement result = SemanticRetry.ParseExactWithRetry(query);
        Assert.Equal("exact", Confidence(result));
        return result;
    }

    private static JsonElement Symbol(NavigationTools tools, string name, string container) =>
        JsonDocument.Parse(tools.SearchSymbol(name, match: "exact")).RootElement
            .GetProperty("symbols").EnumerateArray()
            .Single(symbol => symbol.TryGetProperty("containingType", out JsonElement type) &&
                              type.GetString() == container);

    private static string Handle(JsonElement symbol) => symbol.GetProperty("symbolId").GetString()!;

    private static string? DocumentationId(JsonElement references) =>
        references.GetProperty("symbol").GetProperty("documentationCommentId").GetString();

    private static bool IsPositional(JsonElement symbol) =>
        symbol.TryGetProperty("modifiers", out JsonElement modifiers) &&
        modifiers.GetString() == "positional";

    private static int UsesIn(JsonElement references, string project) =>
        references.GetProperty("groups").EnumerateArray()
            .Where(group => group.GetProperty("project").GetString() == project)
            .Sum(group => group.GetProperty("count").GetInt32());

    [Fact]
    public void PropertyOfARecordParameterIsFoundByName()
    {
        WithUses("return value.Text + (value with { Text = \"\" });", tools =>
        {
            JsonElement symbol = Symbol(tools, "Text", "Value");
            Assert.Equal("property", symbol.GetProperty("kind").GetString());
            Assert.Equal("string Text", symbol.GetProperty("signature").GetString());
            Assert.Equal("public", symbol.GetProperty("accessibility").GetString());
            Assert.Equal("positional", symbol.GetProperty("modifiers").GetString());
            Assert.Equal(7, symbol.GetProperty("startLine").GetInt32());

            foreach (JsonElement references in new[]
                     {
                         Exact(() => tools.References(name: "Text", timeoutMs: 60000)),
                         Exact(() => tools.References(symbolId: Handle(symbol), timeoutMs: 60000)),
                         ExactReferences(tools, "P:Lib.Value.Text"),
                         Exact(() => tools.References(path: "Lib/Records.cs", line: 7, column: 16,
                             timeoutMs: 60000)),
                         Exact(() => tools.References(path: "Lib/Records.cs", line: 7,
                             timeoutMs: 60000)),
                     })
            {
                Assert.Equal("P:Lib.Value.Text", DocumentationId(references));
                Assert.Equal(2, UsesIn(references, "App"));
            }
            JsonElement definition = Exact(() => tools.Definition(name: "Text", timeoutMs: 60000));
            Assert.Equal("P:Lib.Value.Text", DocumentationId(definition));
            Assert.Equal(7, definition.GetProperty("declarations")[0].GetProperty("startLine").GetInt32());
        });
    }

    [Theory]
    [InlineData("Below", "P:Lib.Plain.Number", 2)]
    [InlineData("Plain", "P:Lib.Plain.Number", 2)]
    [InlineData("Deep", "P:Lib.Plain.Number", 2)]
    [InlineData("Split", "P:Lib.Split.Number", 1)]
    public void ParameterOfARecordThatAlreadyHasThePropertyMeansThatProperty(string record,
        string documentationId, int uses)
    {
        WithUses("return plain.Number + below.Number + below.Own + split.Number;", tools =>
        {
            JsonElement[] symbols = [.. JsonDocument.Parse(tools.SearchSymbol("Number", match: "exact"))
                .RootElement.GetProperty("symbols").EnumerateArray()
                .Where(symbol => symbol.GetProperty("containingType").GetString() == record)];
            Assert.Contains(symbols, IsPositional);
            foreach (JsonElement symbol in symbols)
            {
                JsonElement references = Exact(() => tools.References(symbolId: Handle(symbol),
                    timeoutMs: 60000));
                Assert.Equal(documentationId, DocumentationId(references));
                Assert.Equal(uses, UsesIn(references, "App"));
            }
        });
    }

    [Fact]
    public void PositionOnAParameterThatDeclaresNoPropertyMeansTheParameter()
    {
        WithUses("return below.Number;", tools =>
        {
            JsonElement references = Exact(() => tools.References(path: "Lib/Records.cs", line: 4,
                column: 33, timeoutMs: 60000));
            Assert.Equal("parameter", references.GetProperty("symbol").GetProperty("kind").GetString());
            Assert.Equal(1, UsesIn(references, "Lib"));
        });
    }

    [Fact]
    public void ParameterOfAMethodIsNotThePropertyWithItsName()
    {
        WithUses("return box;", tools =>
        {
            JsonElement references = Exact(() => tools.References(name: "Second",
                path: "Lib/Records.cs", line: 16, timeoutMs: 60000));
            Assert.Equal("parameter", references.GetProperty("symbol").GetProperty("kind").GetString());
            Assert.Equal(1, UsesIn(references, "Lib"));
        });
    }

    [Fact]
    public void PropertyOfAGenericBaseIsTheDeclaredOne()
    {
        WithUses("return box.Content;", tools =>
        {
            JsonElement references = Exact(() => tools.References(
                symbolId: Handle(Symbol(tools, "Content", "Filled")), timeoutMs: 60000));
            Assert.Equal("P:Lib.Box`1.Content", DocumentationId(references));
            Assert.Equal(1, UsesIn(references, "App"));
        });
    }

    [Fact]
    public void ParameterWithTheNameOfATypeOnItsLineIsNotThatType()
    {
        WithUses("return new Lib.Labels(null, null).Caption;", tools =>
        {
            JsonElement references = Exact(() => tools.References(
                symbolId: Handle(Symbol(tools, "Caption", "Labels")), timeoutMs: 60000));
            Assert.Equal("P:Lib.Labels.Caption", DocumentationId(references));
            Assert.Equal(1, UsesIn(references, "App"));
        });
    }

    [Theory]
    [InlineData(10, "Content", "Box", "T:Lib.Box`1")]
    [InlineData(13, "First", "Header", "T:Lib.Header")]
    [InlineData(14, "Second", "Header", null)]
    [InlineData(16, "First", "Header.Sum", null)]
    public void LineWithParametersOfARecordMeansTheRecord(int line, string text, string symbol,
        string? documentationId)
    {
        WithUses("return box;", tools =>
        {
            JsonElement chain = JsonDocument.Parse(tools.SymbolAt("Lib/Records.cs", line)).RootElement
                .GetProperty("chain");
            Assert.Equal(symbol.Split('.')[^1], chain[0].GetProperty("name").GetString());
            JsonElement hit = JsonDocument.Parse(tools.SearchText(text)).RootElement
                .GetProperty("hits").EnumerateArray()
                .Single(match => match.GetProperty("path").GetString() == "Lib/Records.cs" &&
                                 match.GetProperty("line").GetInt32() == line);
            Assert.Equal(symbol, hit.GetProperty("containingSymbol").GetString());

            if (documentationId is null) return;
            Assert.Equal(documentationId, DocumentationId(Exact(() =>
                tools.References(path: "Lib/Records.cs", line: line, timeoutMs: 60000))));
            Assert.Equal(documentationId, DocumentationId(SemanticRetry.ParseWithRetry(() =>
                    tools.TypeHierarchy(path: "Lib/Records.cs", line: line, timeoutMs: 60000),
                result => result.TryGetProperty("symbol", out _), "hierarchy")));
        });
    }

    [Theory]
    [InlineData(10, "Content", "P:Lib.Box`1.Content")]
    [InlineData(10, "public", "T:Lib.Box`1")]
    [InlineData(10, "record", "T:Lib.Box`1")]
    [InlineData(10, "(", "T:Lib.Box`1")]
    [InlineData(11, "Filled", "T:Lib.Filled")]
    [InlineData(21, "Caption Other", "T:Lib.Caption")]
    [InlineData(21, "Caption Caption", "T:Lib.Caption")]
    [InlineData(21, "Caption)", "P:Lib.Labels.Caption")]
    [InlineData(18, "record", "T:Lib.Hidden")]
    [InlineData(18, "First", "P:Lib.Hidden.First")]
    public void ColumnOnALineOfARecordSelectsWhatIsWrittenThere(int line, string text,
        string documentationId)
    {
        WithUses("return box;", tools =>
        {
            int column = Records.Split('\n')[line - 1].IndexOf(text, StringComparison.Ordinal) + 1;
            Assert.True(column > 0, "the line does not contain the text");
            JsonElement implementations = SemanticRetry.ParseWithRetry(() =>
                    tools.Implementations(path: "Lib/Records.cs", line: line, column: column,
                        timeoutMs: 60000),
                result => result.TryGetProperty("symbol", out _), "implementations");
            Assert.Equal(documentationId, DocumentationId(implementations));
        });
    }

    [Theory]
    [InlineData(7, 5, "public", "T:Lib.User")]
    [InlineData(7, 18, "User", "T:Lib.User")]
    [InlineData(7, 25, "Base", "T:Lib.Base")]
    [InlineData(9, 10, "Mark", "M:Lib.MarkAttribute.#ctor")]
    [InlineData(10, 16, "Base", "T:Lib.Base")]
    [InlineData(10, 21, "Make", "M:Lib.User.Make(Lib.Other)")]
    [InlineData(10, 26, "Other", "T:Lib.Other")]
    [InlineData(10, 42, "Take", "M:Lib.User.Take(Lib.Other)")]
    [InlineData(11, 17, "Other", "T:Lib.Other")]
    [InlineData(11, 23, "Kept", "F:Lib.User.Kept")]
    [InlineData(11, 34, "Other", "M:Lib.Other.#ctor")]
    [InlineData(12, 14, "IRun", "T:Lib.IRun")]
    [InlineData(12, 19, "Run", "M:Lib.User.Lib#IRun#Run")]
    public void ColumnOnAUseInsideADeclarationMeansTheUsedSymbol(int line, int column, string text,
        string documentationId)
    {
        const string source = """
            namespace Lib
            {
                public class Base { }
                public class Other { }
                public class MarkAttribute : System.Attribute { }
                public interface IRun { void Run(); }
                public class User : Base, IRun
                {
                    [Mark]
                    public Base Make(Other other) => Take(other);
                    private Other Kept = new Other();
                    void IRun.Run() { }
                    private Base Take(Other other) => null;
                }
            }
            """;
        Assert.Equal(text, source.Split('\n')[line - 1].Substring(column - 1, text.Length));
        WithFiles([("Lib/Lib.csproj", Project("net10.0", "", "")), ("Lib/User.cs", source)], tools =>
        {
            Assert.Equal(documentationId, DocumentationId(Exact(() =>
                tools.Definition(path: "Lib/User.cs", line: line, column: column, timeoutMs: 60000))));
            Assert.Equal(documentationId, DocumentationId(Exact(() =>
                tools.References(path: "Lib/User.cs", line: line, column: column, timeoutMs: 60000))));
        });
    }

    private static void WithSameNames(Action<NavigationTools> assert) => WithFiles(
    [
        ("Lib/Lib.csproj", Project("net10.0", "", "")),
        ("Lib/Other.cs", """
            namespace Other
            {
                public class C { }
                public class Sized { public long Size() => 1; }
            }
            """),
        ("Lib/Names.cs", """
            namespace Lib
            {
                public class C : Other.C { }
                public class Clock { }
                public class Holder
                {
                    private readonly Clock clock;
                    public Clock Clock { get; }
                    public long Size(Other.Sized other) =>
                        other.Size();
                    public Clock Pick(Clock first,
                        Clock second) => second;
                }
                public class Sized<T> : Other.Sized { }
                public class Derived : Sized<int> { }
                public class Exception<T> : System.Exception { }
            }
            """),
    ], assert);

    [Theory]
    [InlineData(3, 18, "T:Lib.C")]
    [InlineData(3, 28, "T:Other.C")]
    [InlineData(7, 26, "T:Lib.Clock")]
    [InlineData(7, 32, "F:Lib.Holder.clock")]
    [InlineData(8, 16, "T:Lib.Clock")]
    [InlineData(8, 22, "P:Lib.Holder.Clock")]
    public void ColumnTellsATypeFromTheDeclarationWithItsName(int line, int column, string documentationId)
    {
        WithSameNames(tools =>
        {
            List<Func<string>> queries =
            [
                () => tools.Definition(path: "Lib/Names.cs", line: line, column: column, timeoutMs: 60000),
                () => tools.Implementations(path: "Lib/Names.cs", line: line, column: column,
                    timeoutMs: 60000),
            ];
            if (documentationId[0] == 'T')
                queries.Add(() => tools.TypeHierarchy(path: "Lib/Names.cs", line: line, column: column,
                    timeoutMs: 60000));
            foreach (Func<string> query in queries)
            {
                Assert.Equal(documentationId, DocumentationId(SemanticRetry.ParseWithRetry(query,
                    result => result.TryGetProperty("symbol", out _), "symbol")));
            }
        });
    }

    [Theory]
    [InlineData("C", 3, 28, "T:Other.C")]
    [InlineData("C", 3, 18, "T:Lib.C")]
    [InlineData("C", 3, 5, "T:Lib.C")]
    [InlineData("Sized", 14, 35, "T:Other.Sized")]
    [InlineData("Sized", 14, 18, "T:Lib.Sized`1")]
    [InlineData("Sized", 14, 29, "T:Lib.Sized`1")]
    [InlineData("Exception", 16, 40, "T:System.Exception")]
    [InlineData("Exception", 16, 18, "T:Lib.Exception`1")]
    public void NameWithAColumnMeansTheSymbolAtTheColumnBeforeTheRestOfTheLine(string name, int line,
        int column, string documentationId)
    {
        WithSameNames(tools =>
        {
            foreach (Func<string> query in new Func<string>[]
                     {
                         () => tools.Definition(name: name, path: "Lib/Names.cs", line: line,
                             column: column, timeoutMs: 60000),
                         () => tools.Implementations(name: name, path: "Lib/Names.cs", line: line,
                             column: column, timeoutMs: 60000),
                         () => tools.TypeHierarchy(name: name, path: "Lib/Names.cs", line: line,
                             column: column, timeoutMs: 60000),
                     })
            {
                Assert.Equal(documentationId, DocumentationId(SemanticRetry.ParseWithRetry(query,
                    result => result.TryGetProperty("symbol", out _), "symbol")));
            }
        });
    }

    [Fact]
    public void NameOfATypeOutsideTheIndexStillFindsItsImplementationsByName()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Closer.cs", "public class Closer : System.IDisposable { public void Dispose() { } }"),
        ], tools =>
        {
            tools.TestOnlySemanticFailureReason = "semantic_unavailable";
            Assert.Contains("class Closer", tools.Implementations(name: "IDisposable",
                path: "Lib/Closer.cs", line: 1), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void NameWithAColumnOnAnUnresolvedUseIsNotTheDeclarationWithThatName()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Foo.cs", "public class Foo : Missing.Foo { }"),
        ], tools =>
        {
            string Definition(int column) => tools.Definition(name: "Foo", path: "Lib/Foo.cs", line: 1,
                column: column, timeoutMs: 60000);
            Assert.Equal("T:Foo", DocumentationId(Exact(() => Definition(14))));
            Assert.Equal("indexed", Confidence(JsonDocument.Parse(Definition(28)).RootElement));
        });
    }

    [Theory]
    [InlineData(18, true)]
    [InlineData(29, true)]
    [InlineData(35, false)]
    public void UseDoesNotLendTheArityOfTheDeclarationWithItsName(int column, bool isDeclaration)
    {
        WithSameNames(tools =>
        {
            tools.TestOnlySemanticFailureReason = "semantic_unavailable";
            Assert.Equal(isDeclaration, tools.Implementations(name: "Sized", path: "Lib/Names.cs", line: 14,
                column: column).Contains("Derived", StringComparison.Ordinal));
        });
    }

    [Theory]
    [InlineData("Size", 10, "M:Other.Sized.Size")]
    [InlineData("Pick", 12, "M:Lib.Holder.Pick(Lib.Clock,Lib.Clock)")]
    public void NameOnALineInsideADeclarationMeansTheUseOrElseTheDeclaration(string name, int line,
        string documentationId)
    {
        WithSameNames(tools => Assert.Equal(documentationId, DocumentationId(Exact(() =>
            tools.References(name: name, path: "Lib/Names.cs", line: line, timeoutMs: 60000)))));
    }

    [Fact]
    public void NameWithAColumnElsewhereOnItsLineMeansTheOnlyDeclarationThatFits()
    {
        WithSharedNames(tools =>
        {
            Assert.Equal("T:Lib.Right", DocumentationId(Exact(() => tools.Definition(name: "Right",
                path: "Lib/Shared.cs", line: 3, column: 5, timeoutMs: 60000))));
            Assert.Equal("indexed", Confidence(JsonDocument.Parse(tools.Definition(name: "Item",
                path: "Lib/Shared.cs", line: 3, column: 23, timeoutMs: 60000)).RootElement));
        });
    }

    [Fact]
    public void ArityComesOnlyFromDeclarationsThatTheNameCanMean()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Store.cs", """
                namespace Lib;
                public interface IStore { void Save(); void load(); }
                public class Store : IStore { public void Save() { } public void load() { } }
                public interface Load<T> { }
                """),
            ("Fs/Fs.fsproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><Compile Include="Save.fs" /></ItemGroup>
                </Project>
                """),
            ("Fs/Save.fs", "module Fs.Types\ntype Save<'T> = { Value: 'T }\n"),
        ], tools =>
        {
            Assert.Equal([0, 0, 1], JsonDocument.Parse(tools.SearchSymbol("Save", match: "exact"))
                .RootElement.GetProperty("symbols").EnumerateArray().Select(symbol =>
                    symbol.TryGetProperty("arity", out JsonElement arity) ? arity.GetInt32() : 0).Order());
            foreach (string name in new[] { "Save", "load" })
            {
                JsonElement result = SemanticRetry.ParseWithRetry(
                    () => tools.Implementations(name: name, timeoutMs: 60000),
                    answer => answer.TryGetProperty("concreteCount", out _), name);
                Assert.Equal($"M:Lib.IStore.{name}", DocumentationId(result));
                Assert.Equal($"M:Lib.Store.{name}", DocumentationId(
                    Assert.Single(result.GetProperty("implementations").EnumerateArray())));
            }
            Assert.Equal("T:Lib.Load`1", DocumentationId(SemanticRetry.ParseWithRetry(
                () => tools.TypeHierarchy(name: "load", timeoutMs: 60000),
                answer => answer.TryGetProperty("symbol", out _), "hierarchy")));
        });
    }

    [Fact]
    public void ArityOfANameInTheRequestedCaseIsPreferred()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Items.cs", "namespace Lib; public class Item { } public class item<T> { } " +
                             "public class Node<T> { } public class node { } public class node<T> { } " +
                             "public interface Pair { } public class Outer { public class Pair { } }"),
        ], tools =>
        {
            Assert.Equal(["class node", "class node<T>"], JsonDocument.Parse(tools.TypeHierarchy(
                    name: "node", timeoutMs: 60000)).RootElement.GetProperty("candidates").EnumerateArray()
                .Select(candidate => candidate.GetProperty("signature").GetString()));
            foreach ((string name, string? documentationId) in new[]
                     { ("Item", "T:Lib.Item"), ("item", "T:Lib.item`1"), ("ITEM", null), ("Pair", "T:Lib.Pair") })
            {
                foreach (Func<string> query in new Func<string>[]
                         {
                             () => tools.Implementations(name: name, timeoutMs: 60000),
                             () => tools.TypeHierarchy(name: name, timeoutMs: 60000),
                         })
                {
                    JsonElement result = SemanticRetry.ParseWithRetry(query, answer =>
                        answer.TryGetProperty(documentationId is null ? "error" : "symbol", out _), name);
                    if (documentationId is not null) Assert.Equal(documentationId, DocumentationId(result));
                    else Assert.Equal(2, result.GetProperty("candidates").GetArrayLength());
                }
            }
        });
    }

    [Theory]
    [InlineData("clock", "F:Lib.Holder.clock")]
    [InlineData("Clock", "T:Lib.Clock")]
    [InlineData("CLOCK", "T:Lib.Clock")]
    public void NameInTheRequestedCaseIsPreferred(string name, string documentationId)
    {
        WithSameNames(tools =>
        {
            Assert.Equal(documentationId, DocumentationId(Exact(() =>
                tools.Definition(name: name, timeoutMs: 60000))));
            Assert.Equal(documentationId, DocumentationId(Exact(() =>
                tools.References(name: name, timeoutMs: 60000))));
            Assert.Equal(documentationId, DocumentationId(SemanticRetry.ParseWithRetry(() =>
                    tools.Implementations(name: name, timeoutMs: 60000),
                result => result.TryGetProperty("symbol", out _), "implementations")));
        });
    }

    [Theory]
    [InlineData("Lib")]
    [InlineData("Two")]
    [InlineData("Two.Deep")]
    public void NamespaceIsFoundByNameAndByHandle(string name)
    {
        WithSharedNames(tools =>
        {
            string handle = Handle(JsonDocument.Parse(tools.SearchSymbol(name, match: "exact",
                    kinds: "namespace"))
                .RootElement.GetProperty("symbols").EnumerateArray().First());
            foreach (Func<string> query in new Func<string>[]
                     {
                         () => tools.Definition(name: name, timeoutMs: 60000),
                         () => tools.Definition(symbolId: handle, timeoutMs: 60000),
                         () => tools.References(symbolId: handle, timeoutMs: 60000),
                     })
            {
                Assert.Equal("N:" + name, DocumentationId(Exact(query)));
            }
        });
    }

    [Fact]
    public void DocumentationIdSelectsItsDeclarationOnASharedLine()
    {
        WithSharedNames(tools => Assert.Equal("M:Lib.ITwo.Get", DocumentationId(
            SemanticRetry.ParseWithRetry(() => tools.Implementations(
                    documentationCommentId: "M:Lib.ITwo.Get", timeoutMs: 60000),
                result => result.TryGetProperty("symbol", out _), "symbol"))));
    }

    [Fact]
    public void LineOrNameMeansTheDeclarationAlsoWhenAUseIsAtThePosition()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/IMake.cs", """
                namespace Lib;
                public class Made { }
                public interface IMake
                {
                    Made Make();
                }
                """),
        ], tools =>
        {
            foreach (Func<string> query in new Func<string>[]
                     {
                         () => tools.Definition(path: "Lib/IMake.cs", line: 5, timeoutMs: 60000),
                         () => tools.Definition(path: "Lib/IMake.cs", line: 5, column: 1, timeoutMs: 60000),
                         () => tools.Definition(name: "Make", path: "Lib/IMake.cs", line: 5, column: 5,
                             timeoutMs: 60000),
                     })
            {
                Assert.Equal("M:Lib.IMake.Make", DocumentationId(Exact(query)));
            }
        });
    }

    [Theory]
    [InlineData(10, 0, "Filled")]
    [InlineData(10, 8, "Filled")]
    [InlineData(10, 15, "Filled")]
    [InlineData(18, 0, "Header")]
    public void LineOfARecordSelectsItAlsoWithoutTheCompiler(int line, int column, string derived)
    {
        WithUses("return box;", tools =>
        {
            tools.TestOnlySemanticFailureReason = "semantic_unavailable";
            JsonElement implementations = JsonDocument.Parse(
                tools.Implementations(path: "Lib/Records.cs", line: line, column: column)).RootElement;
            Assert.Contains(derived, implementations.GetProperty("implementations").ToString(),
                StringComparison.Ordinal);
        });
    }

    [Fact]
    public void ParameterOfARecordDoesNotReplaceAnotherDeclarationWithItsName()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/A.cs", "namespace Lib { public record Order(int Customer); }"),
            ("Lib/B.cs", """
                namespace Lib
                {
                    public class Customer
                    {
                        public Customer() { }
                        public static object Create() => new Customer();
                    }
                }
                """),
        ], tools =>
        {
            JsonElement caller = Assert.Single(Exact(() =>
                    tools.Callers(name: "Customer", timeoutMs: 60000))
                .GetProperty("callers").EnumerateArray());
            Assert.Equal("M:Lib.Customer.Create", caller.GetProperty("caller")
                .GetProperty("documentationCommentId").GetString());
        });
    }

    [Fact]
    public void ParameterOfARecordDoesNotHideTheOnlyProjectWithATypeOfItsName()
    {
        WithFiles(
        [
            ("Target/Target.csproj", Project("net10.0", "", "")),
            ("Target/T.cs", "namespace Target { public interface ITarget { } }"),
            ("Middle/Middle.csproj", Project("net10.0", "", ReferenceTo("Target"))),
            ("Middle/M.cs", "namespace Middle { public record Marker(int ITarget); }"),
            ("App/App.csproj", $"""
                <Project>
                  <PropertyGroup><TargetFrameworkVersion>v4.7.2</TargetFrameworkVersion></PropertyGroup>
                  <ItemGroup><Compile Include="A.cs" /></ItemGroup>
                  {ReferenceTo("Middle")}
                </Project>
                """),
            ("App/A.cs", "public class Use : Target.ITarget { }"),
        ], tools =>
        {
            JsonElement definition = SemanticRetry.ParseWithRetry(() =>
                    tools.Definition(name: "ITarget", path: "App/A.cs", line: 1, column: 27,
                        timeoutMs: 60000),
                result => result.TryGetProperty("symbol", out _), "definition");
            Assert.Equal("T:Target.ITarget", DocumentationId(definition));
        });
    }

    [Theory]
    [InlineData("Size", "method", "M:Lib.Sized.Lib#ISized#Size")]
    [InlineData("Length", "property", "P:Lib.Sized.Lib#ISized#Length")]
    [InlineData("this[]", "indexer", "P:Lib.Sized.Lib#ISized#Item(System.Int32)")]
    [InlineData("Changed", "event", "E:Lib.Sized.Lib#ISized#Changed")]
    [InlineData("Get", "method", "M:Lib.Sized.Lib#IGet{System#Collections#Generic#List{System#Int32}}#Get``1")]
    public void HandleOfAnExplicitInterfaceImplementationResolves(string name, string kind,
        string documentationId)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Sized.cs", """
                using System.Collections.Generic;
                namespace Lib
                {
                    public interface ISized
                    {
                        int Size();
                        int Length { get; }
                        int this[int index] { get; }
                        event System.Action Changed;
                    }
                    public interface IGet<T> { T Get<TKey>(); }
                    public class Sized : ISized, IGet<List<int>>
                    {
                        int ISized.Size() => 1;
                        int ISized.Length => 1;
                        int ISized.this[int index] => 1;
                        event System.Action ISized.Changed { add { } remove { } }
                        List<int> IGet<List<int>>.Get<TKey>() => null;
                    }
                }
                """),
        ], tools =>
        {
            JsonElement symbol = Symbol(tools, name, "Sized");
            Assert.Equal(kind, symbol.GetProperty("kind").GetString());
            int line = symbol.GetProperty("startLine").GetInt32();
            foreach (JsonElement answer in new[]
                     {
                         Exact(() => tools.Definition(symbolId: Handle(symbol), timeoutMs: 60000)),
                         Exact(() => tools.References(symbolId: Handle(symbol), timeoutMs: 60000)),
                         Exact(() => tools.Definition(name: name, path: "Lib/Sized.cs", line: line,
                             timeoutMs: 60000)),
                     })
            {
                Assert.Equal(documentationId, DocumentationId(answer));
            }
        });
    }

    [Theory]
    [InlineData("Size", "int Size()", "M:Lib.Two.Size")]
    [InlineData("Size", "int IFirst.Size()", "M:Lib.Two.Lib#IFirst#Size")]
    [InlineData("Size", "int ISecond.Size()", "M:Lib.Two.Lib#ISecond#Size")]
    [InlineData("Size", "int Size(int number)", "M:Lib.Two.Size(System.Int32)")]
    [InlineData("Length", "int IFirst.Length", "P:Lib.Two.Lib#IFirst#Length")]
    [InlineData("Length", "int ISecond.Length", "P:Lib.Two.Lib#ISecond#Length")]
    [InlineData("Closed", "event Action Closed", "E:Lib.Two.Closed")]
    [InlineData("One", "int One", "F:Lib.Two.One")]
    [InlineData("Three", "int Three", "F:Lib.Two.Three")]
    [InlineData("Late", "event Action Late", "E:Lib.Two.Late")]
    [InlineData("Two", "Two()", "M:Lib.Two.#ctor")]
    [InlineData("Two", "Two(int size)", "M:Lib.Two.#ctor(System.Int32)")]
    public void HandleSelectsItsOwnDeclarationOnASharedLine(string name, string signature,
        string documentationId)
    {
        WithSharedLine(tools =>
        {
            string handle = Handle(JsonDocument.Parse(tools.SearchSymbol(name, match: "exact"))
                .RootElement.GetProperty("symbols").EnumerateArray()
                .Single(symbol => symbol.GetProperty("signature").GetString() == signature &&
                                  symbol.TryGetProperty("containingType", out JsonElement type) &&
                                  type.GetString() == "Two"));
            Assert.Equal(documentationId, DocumentationId(Exact(() =>
                tools.Definition(symbolId: handle, timeoutMs: 60000))));
            Assert.Equal(documentationId, DocumentationId(Exact(() =>
                tools.References(symbolId: handle, timeoutMs: 60000))));
            JsonElement implementations = SemanticRetry.ParseWithRetry(() =>
                    tools.Implementations(symbolId: handle, timeoutMs: 60000),
                result => result.TryGetProperty("symbol", out _), "implementations");
            Assert.Equal(documentationId, DocumentationId(implementations));
        });
    }

    [Fact]
    public void NameThatSeveralInterfacesShareOnALineIsNotGuessed()
    {
        WithSharedLine(tools =>
        {
            JsonElement definition = JsonDocument.Parse(tools.Definition(name: "Length",
                path: "Lib/Two.cs", line: 11, timeoutMs: 60000)).RootElement;
            Assert.Equal("indexed", Confidence(definition));
            foreach (JsonElement constructor in JsonDocument.Parse(tools.SearchSymbol("Twice", match: "exact"))
                         .RootElement.GetProperty("symbols").EnumerateArray()
                         .Where(symbol => symbol.GetProperty("kind").GetString() == "constructor"))
            {
                Assert.Equal("indexed", Confidence(JsonDocument.Parse(tools.Definition(
                    symbolId: Handle(constructor), timeoutMs: 60000)).RootElement));
            }
            Assert.Equal("M:Lib.Two.Size", DocumentationId(Exact(() => tools.Definition(name: "Size",
                path: "Lib/Two.cs", line: 8, timeoutMs: 60000))));
        });
    }

    [Theory]
    [InlineData("Item", "Lib", "Left", "int Item", "P:Lib.Left.Item")]
    [InlineData("Item", "Lib", "Right", "int Item", "P:Lib.Right.Item")]
    [InlineData("Item", "One", "Same", "int Item", "P:One.Same.Item")]
    [InlineData("Item", "Two.Deep", "Same", "int Item", "P:Two.Deep.Same.Item")]
    [InlineData("Value", "Lib", "C", "int Value", "F:Lib.C.Value")]
    [InlineData("Value", "Lib", "D", "int Value", "F:Lib.D.Value")]
    [InlineData("Value", "Lib", "C", "long Value", "F:Lib.C`1.Value")]
    [InlineData("Inner", "Lib", "Box", "class Inner", "T:Lib.Box.Inner")]
    [InlineData("Inner", "Lib", "Crate", "class Inner : C", "T:Lib.Crate.Inner")]
    [InlineData("Depth", "Lib", "Box.Inner", "int Depth", "F:Lib.Box.Inner.Depth")]
    [InlineData("Depth", "Lib", "Crate.Inner", "int Depth", "F:Lib.Crate.Inner.Depth")]
    [InlineData("C", "Lib", null, "class C", "T:Lib.C")]
    [InlineData("C", "Lib", null, "class C<T>", "T:Lib.C`1")]
    [InlineData("Act", "Lib", null, "delegate void Act()", "T:Lib.Act")]
    [InlineData("Act", "Lib", null, "delegate void Act(T value)", "T:Lib.Act`1")]
    [InlineData("Red", "Lib", "Paint", "Red", "F:Lib.Paint.Red")]
    [InlineData("Red", "Lib", "Light", "Red", "F:Lib.Light.Red")]
    public void HandleSelectsTheDeclarationInItsOwnType(string name, string ns, string? container,
        string signature, string documentationId)
    {
        WithSharedNames(tools =>
        {
            string handle = Handle(JsonDocument.Parse(tools.SearchSymbol(name, match: "exact"))
                .RootElement.GetProperty("symbols").EnumerateArray()
                .Single(symbol => symbol.GetProperty("signature").GetString() == signature &&
                                  symbol.GetProperty("ns").GetString() == ns &&
                                  (symbol.TryGetProperty("containingType", out JsonElement type)
                                      ? type.GetString()
                                      : null) == container));
            Assert.Equal(documentationId, DocumentationId(Exact(() =>
                tools.Definition(symbolId: handle, timeoutMs: 60000))));
            Assert.Equal(documentationId, DocumentationId(Exact(() =>
                tools.References(symbolId: handle, timeoutMs: 60000))));
        });
    }

    [Theory]
    [InlineData("Item", "Right", "P:Lib.Right.Item")]
    [InlineData("Item", "Two", "P:Two.Deep.Same.Item")]
    [InlineData("Value", "D", "F:Lib.D.Value")]
    [InlineData("Inner", "Crate", "T:Lib.Crate.Inner")]
    [InlineData("Run", "Host", "M:Lib.Host.Run")]
    public void NameWithAContainerSelectsTheDeclarationInThatContainer(string name, string container,
        string documentationId)
    {
        WithSharedNames(tools =>
        {
            Assert.Equal(documentationId, DocumentationId(Exact(() =>
                tools.Definition(name: name, container: container, timeoutMs: 60000))));
            Assert.Equal(documentationId, DocumentationId(SemanticRetry.ParseWithRetry(() =>
                    tools.ContextPack(name, container: container, timeoutMs: 60000),
                result => result.TryGetProperty("symbol", out _), "context_pack")));
        });
    }

    [Fact]
    public void CallGraphAndHierarchyAnswerForTheDeclarationThatTheIndexChose()
    {
        WithSharedNames(tools =>
        {
            // The type before the method is private, so its uses would be searched only in Lib.
            Assert.Equal(["M:App.Uses.Start", "M:Lib.Host.Go"], Exact(() =>
                    tools.Callers(name: "Run", timeoutMs: 60000))
                .GetProperty("callers").EnumerateArray().Select(caller => caller.GetProperty("caller")
                    .GetProperty("documentationCommentId").GetString()).Order());
            JsonElement callee = Assert.Single(Exact(() =>
                    tools.Callees(name: "Run", timeoutMs: 60000))
                .GetProperty("callees").EnumerateArray());
            Assert.Equal("M:Lib.Host.Stop", callee.GetProperty("callee")
                .GetProperty("documentationCommentId").GetString());
            JsonElement hierarchy = SemanticRetry.ParseWithRetry(() =>
                    tools.TypeHierarchy(symbolId: Handle(Symbol(tools, "Inner", "Crate")),
                        timeoutMs: 60000),
                result => result.TryGetProperty("symbol", out _), "hierarchy");
            Assert.Equal("T:Lib.Crate.Inner", DocumentationId(hierarchy));
        });
    }

    [Fact]
    public void NameOfATypeSelectsItBehindAMethodWithThatName()
    {
        WithSharedNames(tools =>
        {
            foreach (Func<string> query in new Func<string>[]
                     {
                         () => tools.Definition(name: "Go", timeoutMs: 60000),
                         () => tools.References(name: "Go", timeoutMs: 60000),
                         () => tools.Implementations(name: "Go", timeoutMs: 60000),
                         () => tools.TypeHierarchy(name: "Go", timeoutMs: 60000),
                     })
            {
                Assert.Equal("T:Lib.Tail.Go", DocumentationId(SemanticRetry.ParseWithRetry(query,
                    result => result.TryGetProperty("symbol", out _), "symbol")));
            }
        });
    }

    [Theory]
    [InlineData("Last", "Zeta.Last", "Lib/Z.cs")]
    [InlineData("last", "Zeta.Last", "Lib/Z.cs")]
    [InlineData("Zeta", "Zeta.Last", "Lib/Z.cs")]
    [InlineData("zeta", "Zeta.Last", "Lib/Z.cs")]
    [InlineData("ärzte", "Ångström.Ärzte", "Lib/U.cs")]
    [InlineData("ångström", "Ångström.Ärzte", "Lib/U.cs")]
    public void ContainerFindsADeclarationBehindManyWithItsName(string container, string type, string path)
    {
        string many = string.Join('\n', Enumerable.Range(0, 120).Select(number =>
            $"public class Many{number} {{ public void Close() {{ }} }}"));
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/A.cs", $"namespace Lib;\n{many}"),
            ("Lib/Z.cs", "namespace Zeta;\npublic class Last { public void Close() { } }"),
            ("Lib/U.cs", "namespace Ångström;\npublic class Ärzte { public void Close() { } }"),
            ("Lib/G.cs", "public class Global { public void Open() { } }"),
        ], tools =>
        {
            string documentationId = $"M:{type}.Close";
            Assert.Equal(documentationId, DocumentationId(Exact(() =>
                tools.Definition(name: "Close", container: container, timeoutMs: 60000))));
            Assert.Equal(documentationId, DocumentationId(SemanticRetry.ParseWithRetry(() =>
                    tools.ContextPack("Close", container: container, timeoutMs: 60000),
                result => result.TryGetProperty("symbol", out _), "context_pack")));
            Assert.Equal(path, JsonDocument.Parse(tools.Impact(name: "Close", container: container))
                .RootElement.GetProperty("declaration").GetProperty("path").GetString());

            tools.TestOnlySemanticFailureReason = "semantic_unavailable";
            foreach (string answer in new[]
                     {
                         tools.Definition(name: "Close", container: container),
                         tools.ContextPack("Close", container: container),
                     })
            {
                Assert.Equal(path, Assert.Single(JsonDocument.Parse(answer).RootElement
                    .GetProperty("declarations").EnumerateArray()).GetProperty("path").GetString());
            }
            // A top-level type has no containing type, and a type can have no namespace.
            foreach ((string name, string of, string file) in new[]
                     {
                         ("Global", "", "Lib/G.cs"), ("Open", "Global", "Lib/G.cs"), ("Last", "Zeta", "Lib/Z.cs"),
                     })
            {
                Assert.Equal(file, JsonDocument.Parse(tools.Impact(name: name, container: of))
                    .RootElement.GetProperty("declaration").GetProperty("path").GetString());
            }
        });
    }

    /// <summary>Lines 3 to 9 hold declarations that only their containers tell apart.</summary>
    private static void WithSharedNames(Action<NavigationTools> assert) => WithFiles(
    [
        ("Lib/Lib.csproj", Project("net10.0", "", "")),
        ("Lib/Shared.cs", """
            namespace Lib
            {
                public record Left(int Item); public record Right(int Item);
                public class C { public int Value; } public class D { public int Value; } public class C<T> { public long Value; }
                public class Box { public class Inner { public int Depth; } } public class Crate { public class Inner : C { public int Depth; } }
                public class Shell { class Run { } } public class Host { public void Run() => Stop(); public void Go() => Run(); void Stop() { } } public class Tail { public class Go : C { } }
                public delegate void Act(); public delegate void Act<T>(T value);
                public enum Paint { Red } public enum Light { Red }
                public interface IOne { int Get(); } public interface ITwo { int Get(); }
            }
            namespace One { public record Same(int Item); } namespace Two { namespace Deep { public record Same(int Item); } }
            """),
        ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
        ("App/Uses.cs", "namespace App { class Uses { void Start() => new Lib.Host().Run(); } }"),
    ], assert);

    private static void WithSharedLine(Action<NavigationTools> assert) => WithFiles(
    [
        ("Lib/Lib.csproj", Project("net10.0", "", "")),
        ("Lib/Two.cs", """
            using System;
            namespace Lib
            {
                public interface IFirst { int Size(); int Length { get; } }
                public interface ISecond { int Size(); int Length { get; } }
                public class Two : IFirst, ISecond
                {
                    int ISecond.Size() => 2; int IFirst.Size() => 1; public int Size() => 0; public
                        int Size(int number) => number;
                    [Obsolete]
                    int IFirst.Length => 1; int ISecond.Length => 2;
                    public event Action Opened, Closed; public Two() { } public Two(int size) { }
                    public const int One = 1,
                        Three = 3;
                    public event Action
                        Late;
                }
                public class Twice { static Twice() { } public Twice() { } }
            }
            """),
    ], assert);
}
