using System.Text;
using CodeNav.Core.Discovery;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace CodeNav.Core.Semantic;

/// <summary>
/// Owns: which assemblies may use the internal members of one project, and whether its files say it
/// completely. Friends are matched by their simple name: Phoenix compiles without keys, and the
/// compiler rejects a grant with a key for an assembly without one. A grant that only some builds have
/// is not applied: with it, the friend could bind to members that it does not see in the build that
/// Phoenix models, and even a use of a public member would be reported wrongly.
/// Does not own: reading project files (CSharpCompilerInputEvaluator) or whether an unknown friend can
/// change an answer (SemanticService).
/// </summary>
internal sealed class CSharpFriendAssemblies
{
    internal const string GeneratedDocumentName = "__PhoenixCodeNav.InternalsVisibleTo.g.cs";

    /// <summary>The attribute, also in the spelling with its suffix, and the project item.</summary>
    internal const string GrantName = "InternalsVisibleTo";
    internal const string AttributeType = AttributeNamespace + "." + GrantName + "Attribute";
    private const string AttributeNamespace = "System.Runtime.CompilerServices";

    private readonly SortedSet<string> _ofEveryBuild = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _ofSomeBuilds = new(StringComparer.OrdinalIgnoreCase);
    // The build files that were read, for each project file that also uses unread ones.
    private readonly List<HashSet<string>> _readBesideUnread = [];

    /// <summary>Whether a file that was read grants access to an assembly whose name is not known.</summary>
    internal bool Undecided { get; private set; }

    /// <summary>The attributes that give access to the friends that every build has.</summary>
    internal string? GeneratedSource => _ofEveryBuild.Count == 0
        ? null
        : string.Concat(_ofEveryBuild.Select(name =>
            $"[assembly: global::{AttributeType}({SyntaxFactory.Literal(name).Text})]\n"));

    /// <summary>Whether the project can have a friend that is not known or not applied.</summary>
    /// <param name="grantingBuildFiles">The build files of the workspace that contain a grant.</param>
    /// <param name="projects">The projects in which uses are searched.</param>
    internal bool IsUnproven(IReadOnlyCollection<string> grantingBuildFiles,
        IEnumerable<string> projects) => Undecided ||
        _readBesideUnread.Exists(read => grantingBuildFiles.Any(file => !read.Contains(file))) ||
        projects.Any(name => _ofSomeBuilds.Contains(name) && !_ofEveryBuild.Contains(name));

    /// <param name="directoryBuild">The Directory.Build files that apply to this project file, or null
    /// when they were not read.</param>
    internal void AddProjectFile(CSharpDeclaredFriends friends,
        IEnumerable<CSharpDirectoryBuildDocument?>? directoryBuild)
    {
        _ofEveryBuild.UnionWith(friends.Names);
        _ofSomeBuilds.UnionWith(friends.OfSomeBuilds);
        Undecided |= friends.Undecided;
        if (directoryBuild is not null && friends.WorkspaceImportsFollowed) return;
        _readBesideUnread.Add((directoryBuild ?? []).OfType<CSharpDirectoryBuildDocument>()
            .Select(document => document.Path).ToHashSet(WorkspacePaths.FileSystemPathComparer));
    }

    internal static bool MayBeNamedIn(ReadOnlySpan<byte> source, Encoding? encoding) =>
        encoding is null || encoding.IsSingleByte || encoding is UTF8Encoding
            ? source.IndexOf("InternalsVisibleTo"u8) >= 0
            : encoding.GetString(source).Contains(GrantName, StringComparison.Ordinal);

    /// <summary>Adds the friends that this source names. The compiler itself does not accept those
    /// with a key.</summary>
    internal void AddSource(SourceText source, CSharpParseOptions options)
    {
        var root = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(source, options).GetRoot();
        // Behind an alias, the attribute does not show its name.
        Undecided |= root.Usings.Any(directive => directive.Alias is not null &&
            directive.NamespaceOrType.ToString().Contains(GrantName, StringComparison.Ordinal));
        AddAttributes(root, inactive: false);
        // Only another configuration or target framework compiles this part.
        foreach (SyntaxTrivia trivia in root.DescendantTrivia())
        {
            if (trivia.IsKind(SyntaxKind.DisabledTextTrivia) &&
                trivia.ToString() is { } text && text.Contains(GrantName, StringComparison.Ordinal))
                AddAttributes(SyntaxFactory.ParseCompilationUnit(text, options: options),
                    inactive: true);
        }
    }

    private void AddAttributes(CompilationUnitSyntax root, bool inactive)
    {
        foreach (AttributeSyntax attribute in root.AttributeLists
                     .Where(list => list.Target?.Identifier.IsKind(SyntaxKind.AssemblyKeyword) == true)
                     .SelectMany(list => list.Attributes))
        {
            (string qualifier, SimpleNameSyntax? name) = attribute.Name switch
            {
                QualifiedNameSyntax qualified => (qualified.Left.ToString(), qualified.Right),
                AliasQualifiedNameSyntax qualified => (qualified.Alias.ToString(), qualified.Name),
                _ => ("", attribute.Name as SimpleNameSyntax),
            };
            if (name?.Identifier.ValueText is not (GrantName or GrantName + "Attribute") ||
                attribute.ArgumentList?.Arguments.FirstOrDefault(argument =>
                    argument.NameEquals is null)?.Expression is not { } friend) continue;
            // Another qualifier can be an alias, or the namespace of another attribute.
            if (qualifier is not ("" or AttributeNamespace or "global::" + AttributeNamespace) ||
                !TryReadAssemblyName(friend, out string simpleName)) Undecided = true;
            else (inactive ? _ofSomeBuilds : _ofEveryBuild).Add(simpleName);
        }
    }

    /// <summary>Reads the text before the first comma. What follows, usually a constant with the key,
    /// does not have to be known.</summary>
    private static bool TryReadAssemblyName(ExpressionSyntax expression, out string simpleName)
    {
        var text = new StringBuilder();
        var parts = new Stack<SyntaxNode>([expression]);
        bool known = true;
        while (known && parts.TryPop(out SyntaxNode? part))
        {
            switch (part)
            {
                case LiteralExpressionSyntax { Token.Value: string value }:
                    text.Append(value);
                    break;
                case InterpolatedStringTextSyntax value:
                    text.Append(value.TextToken.ValueText);
                    break;
                case BinaryExpressionSyntax sum when sum.IsKind(SyntaxKind.AddExpression):
                    parts.Push(sum.Right);
                    parts.Push(sum.Left);
                    break;
                case InterpolatedStringExpressionSyntax interpolated:
                    foreach (InterpolatedStringContentSyntax content in interpolated.Contents.Reverse())
                        parts.Push(content);
                    break;
                case ParenthesizedExpressionSyntax parenthesized:
                    parts.Push(parenthesized.Expression);
                    break;
                default:
                    known = false;
                    break;
            }
        }
        string read = text.ToString();
        int comma = read.IndexOf(',');
        simpleName = (comma >= 0 ? read[..comma] : read).Trim();
        return simpleName.Length > 0 && (known || comma >= 0);
    }
}
