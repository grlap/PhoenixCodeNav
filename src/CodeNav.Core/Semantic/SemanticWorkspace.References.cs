using CodeNav.Core.Indexing;
using Microsoft.CodeAnalysis;

namespace CodeNav.Core.Semantic;

/// <summary>
/// Owns: giving every loaded project the project references that the reference graph selects, and
/// the assembly references that these do not replace.
/// Does not own: which projects a project is compiled against (CSharpReferenceGraph).
/// </summary>
public sealed partial class SemanticWorkspace
{
    /// <summary>What the index says about the references of the requested C# projects. Project files
    /// that share an assembly name share one compilation, so their references are merged, and one
    /// SDK-style file among them is enough to see transitive references.</summary>
    private static Dictionary<string, CSharpReferenceNode> DeclaredReferences(
        IReadOnlyDictionary<string, List<ProjectRow>> rowsByProject,
        IEnumerable<SemanticProjectEdge> edges)
    {
        ILookup<string, SemanticProjectEdge> edgesByProject = edges
            .Where(edge => edge.ToLanguage.Equals("cs", StringComparison.OrdinalIgnoreCase))
            .ToLookup(edge => edge.FromProject, StringComparer.OrdinalIgnoreCase);
        var declared = new Dictionary<string, CSharpReferenceNode>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, List<ProjectRow> rows) in rowsByProject)
        {
            if (!rows.Any(row => row.Language == "cs")) continue;
            HashSet<string> Referenced(string kind) => edgesByProject[name]
                .Where(edge => edge.Kind == kind &&
                               !edge.ToProject.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(edge => edge.ToProject)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            declared[name] = new CSharpReferenceNode(Referenced("project"), Referenced("assembly"),
                SeesTransitiveReferences: rows.Any(row => row.Language == "cs" &&
                    !row.Style.Equals("legacy", StringComparison.OrdinalIgnoreCase)));
        }
        return declared;
    }

    /// <summary>Adds the new projects and brings the references of the other loaded projects up to
    /// date. A project whose references are already right is left alone, because changing them
    /// discards its compilation and every compilation that uses it.</summary>
    /// <param name="loaded">Every project of the resulting solution.</param>
    /// <param name="added">The projects among them that the solution does not contain yet.</param>
    /// <param name="requested">Current declarations of the projects that this call requested. When
    /// the request includes the dependencies of its projects, the result does not depend on what
    /// earlier calls loaded.</param>
    /// <param name="ensured">Additional references for this call only: the declaring project of the
    /// symbol, for a consumer that reaches it in the project graph but whose own reference to it the
    /// index does not know.</param>
    private static Solution AddAndWireProjects(Solution solution,
        IReadOnlyDictionary<string, LoadedProject> loaded,
        IReadOnlyDictionary<string, ProjectInfo> added,
        IReadOnlyDictionary<string, CSharpReferenceNode> requested,
        IReadOnlyDictionary<string, HashSet<string>> ensured, out int rewired)
    {
        Dictionary<ProjectId, string> names = loaded.ToDictionary(
            pair => pair.Value.Id, pair => pair.Key);
        var current = new Dictionary<string, HashSet<ProjectId>>(StringComparer.OrdinalIgnoreCase);
        var projects = new Dictionary<string, CSharpReferenceNode>(requested,
            StringComparer.OrdinalIgnoreCase);
        foreach ((string name, HashSet<string> references) in ensured)
        {
            if (projects.TryGetValue(name, out CSharpReferenceNode? project))
                projects[name] = WithAssemblyReferences(project, references);
        }
        foreach ((string name, LoadedProject project) in loaded)
        {
            if (added.ContainsKey(name)) continue;
            // AllProjectReferences also lists a reference to a project that was removed for its
            // reload, which ProjectReferences hides.
            current[name] = solution.GetProject(project.Id)!.AllProjectReferences
                .Select(reference => reference.ProjectId).ToHashSet();
            if (requested.ContainsKey(name)) continue;
            projects[name] = WithAssemblyReferences(project.References, current[name]
                .Select(id => names.GetValueOrDefault(id)).OfType<string>()) with
            {
                SeesTransitiveReferences = false,
            };
        }

        var pending = new List<(LoadedProject Project, ProjectInfo? Added, string[] References)>();
        foreach ((string name, List<string> references) in CSharpReferenceGraph.Resolve(projects))
        {
            if (!loaded.TryGetValue(name, out LoadedProject? project)) continue;
            string[] available = references.Where(loaded.ContainsKey).ToArray();
            if (added.TryGetValue(name, out ProjectInfo? info) ||
                !current[name].SetEquals(available.Select(reference => loaded[reference].Id)))
                pending.Add((project, info, available));
        }

        // Roslyn rejects a reference that closes a cycle, even if a later step would break the cycle.
        foreach ((LoadedProject project, ProjectInfo? info, _) in pending)
        {
            if (info is null)
                solution = solution.WithProjectReferences(project.Id, []);
        }
        rewired = 0;
        foreach ((LoadedProject project, ProjectInfo? info, string[] references) in pending)
        {
            ProjectReference[] projectReferences =
                [.. references.Select(reference => new ProjectReference(loaded[reference].Id))];
            IEnumerable<MetadataReference> metadataReferences =
                MetadataReferencesBeside(project, references);
            if (info is not null)
            {
                solution = solution.AddProject(info.WithProjectReferences(projectReferences)
                    .WithMetadataReferences(metadataReferences));
                continue;
            }
            solution = solution.WithProjectReferences(project.Id, projectReferences)
                .WithProjectMetadataReferences(project.Id, metadataReferences);
            rewired++;
        }
        return solution;
    }

    /// <summary>Loaded projects that are compiled neither against the source nor against the built
    /// assembly of a project that they reference, and the projects that depend on these.</summary>
    /// <param name="inCycle">Those that lack a project although it is loaded. Only a reference that
    /// closes a cycle is left out in that way, and nothing else reports it.</param>
    private HashSet<string> ProjectsMissingDependency(Solution solution,
        IReadOnlyCollection<SemanticProjectEdge> edges, out HashSet<string> inCycle)
    {
        StringComparer names = StringComparer.OrdinalIgnoreCase;
        inCycle = new HashSet<string>(names);
        var pending = new Stack<string>();
        foreach (IGrouping<string, SemanticProjectEdge> declared in
                 edges.GroupBy(edge => edge.FromProject, names))
        {
            if (!_loaded.TryGetValue(declared.Key, out LoadedProject? project)) continue;
            Project compiled = solution.GetProject(project.Id)!;
            HashSet<string> sources = compiled.ProjectReferences
                .Select(reference => solution.GetProject(reference.ProjectId)!.Name)
                .Append(declared.Key).ToHashSet(names);
            // A C# project can have the same name as a project in another language.
            SemanticProjectEdge[] withoutSource = declared
                .Where(edge => !names.Equals(edge.ToLanguage, "cs") ||
                               !sources.Contains(edge.ToProject)).ToArray();
            if (withoutSource.Length == 0) continue;
            HashSet<MetadataReference> kept = compiled.MetadataReferences.ToHashSet();
            HashSet<string> assemblies = project.MetadataCandidates
                .Where(candidate => kept.Contains(candidate.Reference))
                .SelectMany(NamesOf).ToHashSet(names);
            SemanticProjectEdge[] missing =
                [.. withoutSource.Where(edge => !assemblies.Contains(edge.ToProject))];
            if (missing.Length == 0) continue;
            pending.Push(declared.Key);
            if (missing.Any(edge => names.Equals(edge.ToLanguage, "cs") &&
                                    _loaded.ContainsKey(edge.ToProject)))
                inCycle.Add(declared.Key);
        }

        ILookup<string, string> consumers = edges.ToLookup(edge => edge.ToProject,
            edge => edge.FromProject, names);
        var found = new HashSet<string>(names);
        while (pending.TryPop(out string? name))
        {
            if (!found.Add(name)) continue;
            foreach (string consumer in consumers[name]) pending.Push(consumer);
        }
        return found;
    }

    private static CSharpReferenceNode WithAssemblyReferences(CSharpReferenceNode project,
        IEnumerable<string> more) => project with
        {
            AssemblyReferences = project.AssemblyReferences.Concat(more)
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
        };

    /// <summary>The source of a loaded project replaces its built assembly. An assembly whose project
    /// is not loaded stays, so that the consumer always has one of the two.</summary>
    private static IEnumerable<MetadataReference> MetadataReferencesBeside(LoadedProject project,
        IEnumerable<string> projectReferences)
    {
        var replaced = projectReferences.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return project.FrameworkReferences.Concat(project.MetadataCandidates
                .Where(candidate => !NamesOf(candidate).Any(replaced.Contains))
                .Select(candidate => candidate.Reference))
            .Distinct();
    }

    /// <summary>The names under which a project can produce this assembly.</summary>
    private static string[] NamesOf(PreparedMetadataCandidate candidate) =>
        candidate.AssemblyName is { } assembly
            ? [assembly, Path.GetFileNameWithoutExtension(candidate.FullPath)]
            : [];
}
