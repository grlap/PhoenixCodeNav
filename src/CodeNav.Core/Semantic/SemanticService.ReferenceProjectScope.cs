using CodeNav.Core.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace CodeNav.Core.Semantic;

/// <summary>
/// Owns: which projects can use a symbol if a text search for its name does not tell. The name of a
/// private method can occur everywhere, and <c>new(1)</c> does not name the constructor that it calls.
/// Does not own: which members can be used without their name
/// (SemanticService.ReferenceDocumentScope.cs) or the choice of the projects to load
/// (LoadScanSetAndResolveAsync).
/// </summary>
public sealed partial class SemanticService
{
    /// <param name="WrittenName">The name that most code around a use contains: that of the symbol, or
    /// of its type if it has none.</param>
    /// <param name="DeclaringProjects">The project that declares the symbol, and those that declare
    /// what it implements or overrides, because a call to these can be a call to the symbol.</param>
    /// <param name="OnlyDeclaringProject">No other project can use the symbol.</param>
    /// <param name="OnlyCSharpOmitsName">Code in another language always contains
    /// <paramref name="WrittenName"/>. Only C# can create an object without the name of its type.
    /// </param>
    private sealed record ReferenceProjectScope(string WrittenName,
        IReadOnlyList<string> DeclaringProjects, bool OnlyDeclaringProject,
        bool OnlyCSharpOmitsName);

    /// <summary>Null if other projects can use the symbol, but only by its name. That is not quite
    /// true of classes and structs, because <c>new(1)</c> uses the type as well as its
    /// constructor.</summary>
    private ReferenceProjectScope? ReferenceProjectScopeOf(Solution solution, ISymbol symbol,
        string owningProject, IndexQueries queries, CancellationToken cancellationToken)
    {
        ISymbol? member = NormalizeReferenceScopeSymbol(symbol);
        if (member is null) return null;
        if (OnlyItsAssemblyCanUse(member) && !IsAlsoDeclaredElsewhere())
        {
            return new ReferenceProjectScope(member.Name, [owningProject],
                OnlyDeclaringProject: true, OnlyCSharpOmitsName: false);
        }
        if (member is not (IMethodSymbol { MethodKind: not MethodKind.LocalFunction } or
                IPropertySymbol or IEventSymbol) ||
            TryGetReferenceCandidateNames(member, out _)) return null;

        ISymbol named = (member as IMethodSymbol)?.AssociatedSymbol ?? member;
        named = named switch
        {
            IMethodSymbol { ExplicitInterfaceImplementations: [var required, ..] } => required,
            IPropertySymbol { ExplicitInterfaceImplementations: [var required, ..] } => required,
            IEventSymbol { ExplicitInterfaceImplementations: [var required, ..] } => required,
            _ => named,
        };
        return new ReferenceProjectScope(
            named.CanBeReferencedByName ? named.Name : member.ContainingType.Name,
            [
                .. ImplementedOrOverridden(member)
                    .Select(required => DeclaringProject(solution, required, owningProject))
                    .Prepend(owningProject).Distinct(StringComparer.OrdinalIgnoreCase),
            ],
            OnlyDeclaringProject: false,
            OnlyCSharpOmitsName: member is IMethodSymbol { MethodKind: MethodKind.Constructor });

        // A source file can belong to several projects. Each of them then has the private member.
        bool IsAlsoDeclaredElsewhere() => queries.ProjectsContaining(
            [
                .. member.DeclaringSyntaxReferences
                    .Select(declaration => ToRelPath(declaration.SyntaxTree.FilePath)),
            ], cancellationToken)
            .Any(project => !project.Name.Equals(owningProject, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<ISymbol> ImplementedOrOverridden(ISymbol member)
    {
        var found = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<ISymbol>([member]);
        while (pending.TryPop(out ISymbol? current))
        {
            INamedTypeSymbol type = current.ContainingType;
            IEnumerable<ISymbol> required = InterfaceMembersImplementedBy(current, type);
            if (Overridden(current) is { } overridden) required = required.Append(overridden);
            foreach (ISymbol item in required.Select(item => item.OriginalDefinition))
            {
                if (found.Add(item)) pending.Push(item);
            }
        }
        return found;
    }

    /// <summary>The interface members of <paramref name="type"/> whose call can run
    /// <paramref name="member"/>.</summary>
    private static IEnumerable<ISymbol> InterfaceMembersImplementedBy(ISymbol member,
        INamedTypeSymbol type)
    {
        // If the member overrides one that a base type binds to the interface, the compiler names
        // that one as the implementation. If a derived type overrides only one accessor of a
        // property, only the other accessor is still the implementation. Another compilation can
        // have its own symbols for the same source.
        var sameSlot = new HashSet<(string? Id, string Assembly)>();
        for (ISymbol? current = member; current is not null; current = Overridden(current))
        {
            var property = current as IPropertySymbol;
            foreach (ISymbol? part in new[] { current, property?.GetMethod, property?.SetMethod })
            {
                if (part is not null) sameSlot.Add(Identity(part));
            }
        }
        return type.AllInterfaces.SelectMany(contract => contract.GetMembers())
            .Where(required =>
                type.FindImplementationForInterfaceMember(required) is { } implementation &&
                sameSlot.Contains(Identity(implementation)));

        static (string? Id, string Assembly) Identity(ISymbol symbol) =>
            (symbol.OriginalDefinition.GetDocumentationCommentId(), symbol.ContainingAssembly.Name);
    }

    /// <summary>The projects of the interfaces that a public member implements in a derived type only,
    /// as in <c>class Store : Base, IStore { }</c>. The solution must contain the projects that can
    /// derive from the type of the member.</summary>
    private static async Task<string[]> ProjectsOfInterfacesOfDerivedTypesAsync(ISymbol symbol,
        SemanticSolutionLease lease, string owningProject, CancellationToken cancellationToken)
    {
        if (NormalizeReferenceScopeSymbol(symbol) is not
            {
                DeclaredAccessibility: Accessibility.Public,
                ContainingType: { TypeKind: TypeKind.Class, IsSealed: false, IsStatic: false } type,
            } member || member is IMethodSymbol { MethodKind: MethodKind.Constructor }) return [];
        IEnumerable<INamedTypeSymbol> derivedTypes = await SymbolFinder.FindDerivedClassesAsync(type,
            lease.Solution, transitive: true, lease.SearchScope, cancellationToken)
            .ConfigureAwait(false);
        return
        [
            .. derivedTypes.SelectMany(derived => InterfaceMembersImplementedBy(member, derived))
                .Select(required => DeclaringProject(lease.Solution, required.OriginalDefinition,
                    owningProject))
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
    }
}
