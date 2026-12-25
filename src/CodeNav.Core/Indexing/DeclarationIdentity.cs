using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeNav.Core.Indexing;

/// <summary>Tells a C# declaration apart from the others in its file, which can have the same name and
/// start on the same line: by its namespace, the types that contain it and its declaration key.</summary>
internal static class DeclarationIdentity
{
    internal static string Of(SymbolHit declaration, IEnumerable<SymbolHit> containingTypes) =>
        Join(declaration.Ns, containingTypes.Select(type => (type.Name, type.Arity)),
            declaration.DeclarationKey);

    internal static string? Of(SyntaxNode node) => SyntaxIndexer.DeclarationKey(node) is { } key
        ? Join(SyntaxIndexer.NamespaceName(node.Ancestors()), node.Ancestors().OfType<BaseTypeDeclarationSyntax>()
            .Select(type => (type.Identifier.ValueText, SyntaxIndexer.Arity(type))), key)
        : null;

    private static string Join(string? ns, IEnumerable<(string Name, int Arity)> containingTypes,
        string? key) =>
        string.Join('\u001f', containingTypes.Select(type => $"{type.Name}`{type.Arity}")
            .Prepend(ns ?? "").Append(key));
}
