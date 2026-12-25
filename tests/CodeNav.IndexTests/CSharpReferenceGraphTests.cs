using CodeNav.Core.Semantic;

namespace CodeNav.Tests;

/// <summary>Which projects a C# project is compiled against, without an index or a compiler.</summary>
public sealed class CSharpReferenceGraphTests
{
    [Fact]
    public void SdkProjectSeesWhatItsProjectReferencesPassOn()
    {
        AssertReferences(Resolve(Sdk("App", ["Mid"]), Sdk("Mid", ["Base"]), Sdk("Base", [])),
            ("App", ["Base", "Mid"]), ("Mid", ["Base"]), ("Base", []));
    }

    [Fact]
    public void LegacyProjectSeesOnlyWhatItNames()
    {
        AssertReferences(Resolve(Legacy("App", ["Mid"]), Sdk("Mid", ["Base"]), Sdk("Base", [])),
            ("App", ["Mid"]), ("Mid", ["Base"]), ("Base", []));
    }

    [Fact]
    public void LegacyProjectPassesItsProjectReferencesOn()
    {
        AssertReferences(Resolve(Sdk("App", ["Mid"]), Legacy("Mid", ["Base"]), Legacy("Base", [])),
            ("App", ["Base", "Mid"]), ("Mid", ["Base"]), ("Base", []));
    }

    [Fact]
    public void AssemblyReferenceIsNotPassedOn()
    {
        AssertReferences(Resolve(
                Sdk("App", ["Mid"], ["Tool"]),
                Sdk("Mid", [], ["Hidden"]),
                Sdk("Tool", ["ToolBase"]),
                Sdk("Hidden", []), Sdk("ToolBase", [])),
            ("App", ["Mid", "Tool"]), ("Mid", ["Hidden"]), ("Tool", ["ToolBase"]),
            ("Hidden", []), ("ToolBase", []));
    }

    [Fact]
    public void ReferenceToAnUnknownProjectIsIgnored()
    {
        AssertReferences(Resolve(Sdk("App", ["Missing", "Base"]), Sdk("Base", [])),
            ("App", ["Base"]), ("Base", []));
    }

    [Fact]
    public void ProjectNamesAreComparedWithoutCase()
    {
        AssertReferences(Resolve(Sdk("App", ["MID"]), Sdk("Mid", ["BASE"]), Sdk("Base", [])),
            ("App", ["Base", "Mid"]), ("Mid", ["Base"]), ("Base", []));
    }

    [Fact]
    public void CycleLosesTheSameReferenceForEveryInputOrder()
    {
        (string, CSharpReferenceNode)[] projects =
            [Sdk("A", ["B"]), Sdk("B", ["C"]), Sdk("C", ["A"]), Sdk("App", ["C"])];
        (string, string[])[] expected =
            [("A", ["B", "C"]), ("App", ["C"]), ("B", ["C"]), ("C", [])];

        AssertReferences(Resolve(projects), expected);
        AssertReferences(Resolve([.. projects.Reverse()]), expected);
    }

    [Fact]
    public void ProjectThatReferencesIntoACycleDoesNotDecideWhichReferenceItLoses()
    {
        (string, CSharpReferenceNode)[] cycles =
        [
            Sdk("A", ["B"]), Sdk("B", ["C"]), Sdk("C", ["A", "D"]),
            Sdk("D", ["E"]), Sdk("E", ["D"]),
        ];
        (string, string[])[] expected =
        [
            ("A", ["B", "C", "D", "E"]), ("B", ["C", "D", "E"]), ("C", ["D", "E"]),
            ("D", ["E"]), ("E", []),
        ];

        AssertReferences(Resolve(cycles), expected);
        AssertReferences(Resolve([.. cycles, Legacy("0First", ["C", "E"])]),
            [.. expected, ("0First", ["C", "E"])]);
    }

    [Fact]
    public void DeepChainResolves()
    {
        const int depth = 20_000;
        var projects = Enumerable.Range(0, depth).Select(i =>
            Legacy($"P{i:D5}", i + 1 < depth ? [$"P{i + 1:D5}"] : [])).ToArray();

        List<(string Name, List<string> References)> resolved = Resolve(projects);

        Assert.Equal(depth, resolved.Count);
        Assert.Equal($"P{depth - 1:D5}", resolved[0].Name);
        Assert.Equal(["P00001"], resolved[^1].References);
    }

    private static List<(string Name, List<string> References)> Resolve(
        params (string Name, CSharpReferenceNode Node)[] projects) =>
        CSharpReferenceGraph.Resolve(projects.ToDictionary(
            project => project.Name, project => project.Node, StringComparer.OrdinalIgnoreCase));

    private static (string, CSharpReferenceNode) Sdk(
        string name, string[] projects, string[]? assemblies = null) =>
        (name, Node(projects, assemblies, seesTransitiveReferences: true));

    private static (string, CSharpReferenceNode) Legacy(
        string name, string[] projects, string[]? assemblies = null) =>
        (name, Node(projects, assemblies, seesTransitiveReferences: false));

    private static CSharpReferenceNode Node(
        string[] projects, string[]? assemblies, bool seesTransitiveReferences) =>
        new(projects.ToHashSet(StringComparer.OrdinalIgnoreCase),
            (assemblies ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase),
            seesTransitiveReferences);

    private static void AssertReferences(List<(string Name, List<string> References)> resolved,
        params (string Name, string[] References)[] expected)
    {
        StringComparer names = StringComparer.OrdinalIgnoreCase;
        Assert.Equal(expected.Select(project => project.Name).Order(names),
            resolved.Select(project => project.Name).Order(names), names);
        var before = new HashSet<string>(names);
        foreach ((string name, List<string> references) in resolved)
        {
            Assert.Equal(expected.Single(project => names.Equals(project.Name, name)).References,
                references.Order(names), names);
            Assert.True(before.IsSupersetOf(references),
                $"{name} comes before a project that it is compiled against");
            before.Add(name);
        }
    }
}
