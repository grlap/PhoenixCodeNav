using Microsoft.CodeAnalysis;

namespace CodeNav.Core.Semantic;

/// <summary>
/// Owns: whether unproven inputs of the loaded projects can change an answer about one symbol.
/// Does not own: which inputs are unproven (SemanticWorkspace) or the authority of friend assembly
/// grants (SemanticService.cs).
/// </summary>
public sealed partial class SemanticService
{
    /// <summary>Whether the modeled project inputs leave a relationship between the symbol and these
    /// projects unproven. Pass every project that was searched, not only those with results: the
    /// failure to find a use is exactly what wrong inputs cause.</summary>
    private static bool IsProjectModelUnproven(ISymbol symbol,
        IReadOnlyCollection<string> accessingProjects, ClusterCoverage? coverage) =>
        FriendAssemblyAuthorityUnproven(symbol, accessingProjects, coverage) ||
        CompilerInputsUnproven(symbol, accessingProjects, coverage);

    /// <summary>The projects that declare a base of this type to which the compiler denies access. The
    /// code compiles in the real build, so Phoenix does not know a friend of these projects, and what
    /// the type inherits through such a base is missing.</summary>
    private static string[] ProjectsWithAnInaccessibleBase(INamedTypeSymbol type)
    {
        var bases = new List<INamedTypeSymbol>(type.AllInterfaces);
        for (INamedTypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
            bases.Add(current);
        return bases.OfType<IErrorTypeSymbol>()
            .Where(item => item.CandidateReason == CandidateReason.Inaccessible)
            .SelectMany(item => item.CandidateSymbols)
            .Select(candidate => candidate.ContainingAssembly?.Name)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool CompilerInputsUnproven(ISymbol symbol,
        IEnumerable<string> accessingProjects, ClusterCoverage? coverage)
    {
        if (coverage?.UnprovenCompilerInputs is not { Count: > 0 } unproven) return false;
        return unproven.ContainsKey(symbol.ContainingAssembly?.Name ?? "") ||
               accessingProjects.Any(unproven.ContainsKey) && !OnlyItsAssemblyCanUse(symbol);
    }

    /// <summary>Whether no code in another assembly can use the symbol, so that searching there finds
    /// nothing whatever its compiler inputs are. A private member can still be called from outside
    /// through a public member that it implements or overrides.</summary>
    private static bool OnlyItsAssemblyCanUse(ISymbol symbol)
    {
        symbol = symbol.OriginalDefinition;
        if (!IsPrivate(symbol)) return false;
        if (symbol is not (IMethodSymbol or IPropertySymbol or IEventSymbol) ||
            symbol.ContainingType is not { } scope) return true;
        while (scope.ContainingType is { } outer) scope = outer;

        // Whatever can see a private declaration is nested in the same outermost type.
        var sameCallTarget = new List<(ISymbol Member, ISymbol Base)>();
        var types = new Stack<INamedTypeSymbol>([scope]);
        while (types.TryPop(out INamedTypeSymbol? type))
        {
            foreach (INamedTypeSymbol nested in type.GetTypeMembers()) types.Push(nested);
            foreach (ISymbol member in type.GetMembers())
            {
                if (Overridden(member) is { } overridden)
                    sameCallTarget.Add((member, overridden.OriginalDefinition));
            }
            foreach (ISymbol required in type.AllInterfaces.SelectMany(item => item.GetMembers()))
            {
                if (type.FindImplementationForInterfaceMember(required) is { } implementation)
                    sameCallTarget.Add(
                        (implementation.OriginalDefinition, required.OriginalDefinition));
            }
        }

        var reached = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { symbol };
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach ((ISymbol member, ISymbol baseMember) in sameCallTarget)
            {
                if (reached.Contains(member) == reached.Contains(baseMember)) continue;
                if (!IsPrivate(member) || !IsPrivate(baseMember)) return false;
                reached.Add(member);
                reached.Add(baseMember);
                grew = true;
            }
        }
        return true;

        static bool IsPrivate(ISymbol symbol)
        {
            for (ISymbol? current = symbol; current is not null; current = current.ContainingType)
            {
                if (current.DeclaredAccessibility == Accessibility.Private ||
                    current is INamedTypeSymbol { IsFileLocal: true }) return true;
            }
            return false;
        }
    }

    private static ISymbol? Overridden(ISymbol member) => member switch
    {
        IMethodSymbol method => method.OverriddenMethod,
        IPropertySymbol property => property.OverriddenProperty,
        IEventSymbol @event => @event.OverriddenEvent,
        _ => null,
    };
}
