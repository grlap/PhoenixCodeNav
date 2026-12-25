using System.Collections;

namespace CodeNav.Core.Semantic;

/// <summary>What one C# project declares about the projects that it is compiled against.</summary>
/// <param name="ProjectReferences">Projects that it references as projects.</param>
/// <param name="AssemblyReferences">Projects whose output it references as an assembly. MSBuild does
/// not pass these on to the projects that reference this one.</param>
/// <param name="SeesTransitiveReferences">Whether its build also passes it what its project references
/// reference in turn. The SDK does that; a legacy project file gets only what it names.</param>
internal sealed record CSharpReferenceNode(
    IReadOnlySet<string> ProjectReferences,
    IReadOnlySet<string> AssemblyReferences,
    bool SeesTransitiveReferences)
{
    internal static readonly CSharpReferenceNode None = new(
        new HashSet<string>(), new HashSet<string>(), SeesTransitiveReferences: false);

    internal IEnumerable<string> DirectReferences => ProjectReferences.Union(AssemblyReferences,
        StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Owns: which projects each C# project is compiled against, from what the projects declare.
/// Does not own: reading the declarations (IndexQueries, CSharpCompilerInputEvaluator) or applying
/// the result to the Roslyn solution (SemanticWorkspace).
/// </summary>
internal static class CSharpReferenceGraph
{
    /// <summary>Returns the projects in an order in which each one comes after everything that it is
    /// compiled against. Projects with the same assembly name share one compilation, so their merged
    /// references can form a cycle that no single build has. The reference that closes a cycle is
    /// left out; which one that is depends only on the projects that form the cycle.</summary>
    internal static List<(string Name, List<string> References)> Resolve(
        IReadOnlyDictionary<string, CSharpReferenceNode> projects)
    {
        List<string> order = DependenciesFirst(projects);
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < order.Count; i++) positions[order[i]] = i;

        var passedOn = new BitArray[order.Count];
        var result = new List<(string, List<string>)>(order.Count);
        for (int position = 0; position < order.Count; position++)
        {
            CSharpReferenceNode project = projects[order[position]];
            var flowing = new BitArray(order.Count);
            foreach (string name in project.ProjectReferences)
            {
                if (!positions.TryGetValue(name, out int dependency) || dependency >= position)
                    continue;
                flowing[dependency] = true;
                flowing.Or(passedOn[dependency]);
            }
            passedOn[position] = flowing;

            var references = new List<string>();
            if (project.SeesTransitiveReferences)
            {
                for (int i = 0; i < position; i++)
                    if (flowing[i]) references.Add(order[i]);
            }
            foreach (string name in project.DirectReferences)
            {
                if (positions.TryGetValue(name, out int dependency) && dependency < position &&
                    !(project.SeesTransitiveReferences && flowing[dependency]))
                    references.Add(order[dependency]);
            }
            result.Add((order[position], references));
        }
        return result;
    }

    private static List<string> DependenciesFirst(
        IReadOnlyDictionary<string, CSharpReferenceNode> projects)
    {
        StringComparer names = StringComparer.OrdinalIgnoreCase;
        IEnumerable<string> References(string name) => projects[name].DirectReferences;
        ILookup<string, string> dependents = projects
            .SelectMany(project => project.Value.DirectReferences,
                (project, reference) => (Dependent: project.Key, reference))
            .ToLookup(edge => edge.reference, edge => edge.Dependent, names);

        // Kosaraju's algorithm: walking against the references, from the last project to the first,
        // collects the projects that reach each other.
        List<string> reached = Walk(projects.Keys, References, projects.Keys.ToHashSet(names));
        var remaining = projects.Keys.ToHashSet(names);
        var groups = new List<List<string>>();
        for (int i = reached.Count - 1; i >= 0; i--)
        {
            if (remaining.Contains(reached[i]))
                groups.Add(Walk([reached[i]], name => dependents[name], remaining));
        }
        groups.Reverse();

        // Each group is ordered by itself. A project that only references into a cycle must not
        // decide where the cycle opens: only an earlier call may have loaded it.
        return groups.SelectMany(group => group.Count == 1
            ? group
            : Walk(group, References, group.ToHashSet(names))).ToList();
    }

    /// <summary>Takes the projects that can be reached from the given ones out of the remaining ones,
    /// and returns them so that each one follows those that it leads to.</summary>
    private static List<string> Walk(IEnumerable<string> from,
        Func<string, IEnumerable<string>> next, HashSet<string> remaining)
    {
        var order = new List<string>();
        var pending = new Stack<(string Name, Queue<string> Next)>();

        void Enter(string name)
        {
            if (remaining.Remove(name))
                pending.Push((name, new Queue<string>(
                    next(name).Order(StringComparer.OrdinalIgnoreCase))));
        }

        foreach (string start in from.Order(StringComparer.OrdinalIgnoreCase))
        {
            Enter(start);
            while (pending.TryPeek(out (string Name, Queue<string> Next) current))
            {
                if (current.Next.TryDequeue(out string? name)) Enter(name);
                else order.Add(pending.Pop().Name);
            }
        }
        return order;
    }
}
