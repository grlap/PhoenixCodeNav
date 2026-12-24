using System.Collections.Immutable;
using System.Xml;
using System.Xml.Linq;

namespace CodeNav.Core.Discovery;

/// <summary>A property as the project declares it. The text of an unestablished value is the last one
/// that the evaluated files assign, or empty; something the bounded evaluation cannot decide may
/// replace it. An established empty value is a property that the evaluated files leave unset.</summary>
/// <param name="Undecided">Whether the evaluated files themselves assign the value in a way that cannot
/// be decided, as opposed to an unread import that may assign it.</param>
internal readonly record struct CSharpDeclaredValue(string Value, bool Established,
    bool Undecided = false)
{
    internal bool IsTrue => Value.Equals("true", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One namespace, static type or alias that the project adds to every source file.</summary>
internal readonly record struct CSharpGlobalUsing(string Target, bool IsStatic, string Alias);

/// <summary>
/// The declarations that decide how the C# compiler binds a project, read from the project file and
/// its nearest Directory.Build files. It records what the files say; choosing reference assemblies
/// and compiler options from it belongs to the semantic layer.
/// </summary>
internal sealed record CSharpCompilerInputs(
    ImmutableArray<string> Sdks,
    // What the project builds for after all assignments, not every framework that it mentions.
    ImmutableArray<string> TargetFrameworks,
    // False when an expression or an import may declare frameworks that are not in the list.
    bool TargetFrameworksEstablished,
    // False when an undecidable condition selects from the list, so that a listed framework may not
    // be a target of the project.
    bool TargetFrameworksDecided,
    // True when TargetFrameworks is set, so MSBuild evaluates the project once per framework.
    bool DeclaresMultipleTargets,
    CSharpDeclaredValue ImplicitUsings,
    CSharpDeclaredValue LanguageVersion,
    CSharpDeclaredValue UseWpf,
    CSharpDeclaredValue UseWindowsForms,
    // Other properties that the project sets, or may set, to replace what the SDK derives from the
    // target framework.
    ImmutableArray<(string Name, CSharpDeclaredValue Value)> TargetOverrides,
    // The SDK adds its implicit namespaces between these two lists, so a removal can only take
    // effect when it comes from the project or from Directory.Build.targets.
    ImmutableArray<CSharpGlobalUsingOperation> UsingsBeforeSdk,
    ImmutableArray<CSharpGlobalUsingOperation> UsingsAfterSdk,
    // False when the evaluated files or an unread import may change the usings.
    bool UsingsEstablished,
    // True when the evaluated files themselves contain a Using item that cannot be decided, or when
    // one of these files could not be read.
    bool UsingItemsUndecided,
    ImmutableArray<string> FrameworkReferences,
    bool FrameworkReferencesEstablished,
    // False when an import was not followed, which leaves every value it could set unestablished.
    bool ImportsFollowed)
{
    internal const string TargetFrameworkIdentifier = "TargetFrameworkIdentifier";

    private static readonly CSharpDeclaredValue Unknown = new("", Established: false);

    internal static readonly CSharpCompilerInputs Unreadable = new([], [], false, false, false,
        Unknown, Unknown, Unknown, Unknown, [], [], [], false, true, [], false, false);
}

internal readonly record struct CSharpGlobalUsingOperation(CSharpGlobalUsing Using, bool Remove);

/// <summary>A captured Directory.Build file. Null content means that the file applies to the project
/// but could not be captured.</summary>
internal sealed record CSharpDirectoryBuildDocument(string Path, string? Content);

internal enum CSharpCompilerInputRole
{
    DirectoryBuildProps,
    Project,
    DirectoryBuildTargets,
}

/// <summary>
/// C# projection of the bounded MSBuild traversal. Unlike the F# projection, an undecidable
/// condition or an unfollowed import does not stop the evaluation: the C# loader always has a usable
/// fallback, so each value that the undecided part could assign becomes unestablished instead.
/// </summary>
internal sealed class CSharpCompilerInputEvaluator :
    BoundedMsBuildProjectEvaluator<CSharpCompilerInputRole, bool>
{
    private const string TargetFramework = "TargetFramework";
    private const string TargetFrameworksProperty = "TargetFrameworks";
    private const string UsingItem = "Using";
    private const string FrameworkReferenceItem = "FrameworkReference";
    private const string ImplicitUsings = "ImplicitUsings";
    private const string UseWpf = "UseWPF";
    private const string UseWindowsForms = "UseWindowsForms";
    private const string HostSystem = "OS";

    private static readonly string[] TargetOverrideProperties =
    [
        CSharpCompilerInputs.TargetFrameworkIdentifier, "TargetFrameworkVersion",
        "TargetPlatformIdentifier", "TargetPlatformVersion",
    ];

    private static readonly BoundedMsBuildProperty Unestablished = new("", Complete: false);

    /// <summary>What one of the two target framework properties holds. It is incomplete when it may
    /// hold more frameworks, and undecided when it may hold only some of the names.</summary>
    private readonly record struct DeclaredFrameworks(ImmutableArray<string> Names, bool Complete,
        bool Decided);

    private readonly string _projectPath;
    private readonly CSharpDirectoryBuildDocument? _props;
    private readonly CSharpDirectoryBuildDocument? _targets;
    private readonly string? _innerBuildTargetFramework;
    private readonly Dictionary<string, BoundedMsBuildProperty> _properties =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly BoundedMsBuildExpressionEvaluator _expressions;
    private readonly HashSet<string> _undecidedProperties = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<XElement> _undecidedChooses = [];
    private readonly List<(XElement Item, XElement Group, string Document,
        CSharpCompilerInputRole Role)> _items = [];
    private readonly List<string> _sdks = [];
    private DeclaredFrameworks _singleTarget = new([], Complete: true, Decided: true);
    private DeclaredFrameworks _multipleTargets = new([], Complete: true, Decided: true);
    private bool _evaluationStopped;
    private bool _absentPropertiesEstablished = true;
    private bool _usingsEstablished = true;
    private bool _usingItemsUndecided;
    private bool _frameworkReferencesEstablished = true;

    private CSharpCompilerInputEvaluator(string projectPath, string? workspaceRoot,
        CSharpDirectoryBuildDocument? props, CSharpDirectoryBuildDocument? targets,
        string? innerBuildTargetFramework, CancellationToken cancellationToken)
        : base(cancellationToken, ProjectFileParser.MaxFSharpSemanticEvaluationDepth,
            ProjectFileParser.MaxFSharpSemanticImportDepth)
    {
        _projectPath = projectPath;
        _props = props;
        _targets = targets;
        _innerBuildTargetFramework = innerBuildTargetFramework;
        var pathContext = new BoundedMsBuildProjectContext(projectPath, workspaceRoot);
        pathContext.SeedProperties(_properties);
        _properties[HostSystem] =
            new(System.OperatingSystem.IsWindows() ? "Windows_NT" : "Unix", Complete: true);
        // Each inner build of a multi-target project receives TargetFramework as a global property,
        // which is visible in Directory.Build.props and which no project assignment can replace.
        if (innerBuildTargetFramework is not null)
            _properties[TargetFramework] = new(innerBuildTargetFramework, true);
        _expressions = new BoundedMsBuildExpressionEvaluator(_properties,
            static (_, _) => new BoundedMsBuildExpansion(false, ""),
            static (_, _) => new BoundedMsBuildExistsResult(false, false),
            cancellationToken,
            ProjectFileParser.MaxFSharpSemanticPropertyValueChars,
            ProjectFileParser.MaxFSharpSemanticConditionDepth,
            pathContext);
    }

    /// <param name="innerBuildTargetFramework">The framework whose inner build is evaluated, or null
    /// to read the project as a single-target build.</param>
    internal static CSharpCompilerInputs Evaluate(byte[] projectBytes, string projectPath,
        string? workspaceRoot, CSharpDirectoryBuildDocument? props,
        CSharpDirectoryBuildDocument? targets, string? innerBuildTargetFramework = null,
        CancellationToken cancellationToken = default)
    {
        XElement? project;
        try { project = ProjectFileParser.LoadSnapshotXml(projectBytes).Root; }
        catch (Exception ex) when (ex is XmlException or InvalidDataException) { project = null; }
        return project is null
            ? CSharpCompilerInputs.Unreadable
            : new CSharpCompilerInputEvaluator(projectPath, workspaceRoot, props, targets,
                innerBuildTargetFramework, cancellationToken).Evaluate(project);
    }

    private CSharpCompilerInputs Evaluate(XElement project)
    {
        AddSdks(project.Attribute("Sdk")?.Value);
        ProcessDirectoryBuild(_props, CSharpCompilerInputRole.DirectoryBuildProps);
        ProcessEvaluationContainer(project, _projectPath, CSharpCompilerInputRole.Project, 0);
        ProcessDirectoryBuild(_targets, CSharpCompilerInputRole.DirectoryBuildTargets);

        var beforeSdk = ImmutableArray.CreateBuilder<CSharpGlobalUsingOperation>();
        var afterSdk = ImmutableArray.CreateBuilder<CSharpGlobalUsingOperation>();
        var frameworkReferences = ImmutableArray.CreateBuilder<string>();
        // MSBuild evaluates items after all properties, so their conditions see final values.
        foreach (var (item, group, document, role) in _items)
        {
            CheckEvaluationCancellation();
            bool isUsing = IsNamed(item, UsingItem);
            if (!TryDecide(group, document, out bool included) ||
                included && !TryDecide(item, document, out included))
            {
                MarkItemUnestablished(isUsing);
                continue;
            }
            if (!included) continue;
            if (isUsing)
                AddUsing(item, document, role == CSharpCompilerInputRole.DirectoryBuildProps
                    ? beforeSdk
                    : afterSdk);
            else if (TryItemList(item, "Include", document, out ImmutableArray<string> names))
                frameworkReferences.AddRange(names);
            else
                _frameworkReferencesEstablished = false;
        }

        // MSBuild builds once per entry of TargetFrameworks only while TargetFramework is empty.
        bool singleTarget = _singleTarget.Decided &&
            (_singleTarget.Names.Length > 0 || !_singleTarget.Complete);
        DeclaredFrameworks targets = singleTarget ? _singleTarget
            : _singleTarget.Decided ? _multipleTargets
            : Either(_singleTarget, _multipleTargets);
        bool declaresTarget = targets.Names.Length > 0 || !targets.Complete;

        return new CSharpCompilerInputs(
            [.. _sdks.Distinct(StringComparer.OrdinalIgnoreCase)],
            targets.Names,
            !HasEvaluationError && targets.Complete &&
                (declaresTarget || _absentPropertiesEstablished),
            !HasEvaluationError && targets.Decided,
            !singleTarget &&
                (_multipleTargets.Names.Length > 0 || !_multipleTargets.Complete),
            Declared(ImplicitUsings),
            Declared("LangVersion"),
            Declared(UseWpf),
            Declared(UseWindowsForms),
            [.. TargetOverrideProperties.Select(name => (name, Declared(name)))
                .Where(item => item.Item2 is not { Value: "", Established: true })],
            beforeSdk.ToImmutable(),
            afterSdk.ToImmutable(),
            _usingsEstablished,
            _usingItemsUndecided,
            frameworkReferences.ToImmutable(),
            // This property removes the references that an SDK adds by itself.
            _frameworkReferencesEstablished &&
                Declared("DisableImplicitFrameworkReferences") is { Established: true, IsTrue: false },
            _absentPropertiesEstablished);
    }

    protected override bool HasEvaluationError => _evaluationStopped;

    protected override void SetEvaluationError(string cause)
    {
        _evaluationStopped = true;
        MarkEverythingUnestablished();
    }

    protected override bool ShouldProcessElement(XElement element, string documentPath,
        out bool process)
    {
        process = false;
        if (element.Parent is { } parent && _undecidedChooses.Contains(parent)) return true;
        if (TryDecide(element, documentPath, out process)) return true;
        process = false;
        if (IsNamed(element, "When") && element.Parent is { } choose)
        {
            // An undecided branch also leaves open whether a later branch applies.
            _undecidedChooses.Add(choose);
            MarkUnestablished(choose, documentPath);
        }
        else
        {
            MarkUnestablished(element, documentPath);
        }
        return true;
    }

    protected override bool ValidateContainer(XElement container) => true;

    protected override void ProcessPropertyGroupElement(XElement group, string documentPath,
        CSharpCompilerInputRole role)
    {
        if (!ShouldProcessElement(group, documentPath, out bool process) || !process) return;
        foreach (XElement property in group.Elements())
        {
            CheckEvaluationCancellation();
            string name = property.Name.LocalName;
            // An unset property is empty in its own default condition. That stops being provable once
            // an unread import could have assigned it.
            string? unsetSelf = _absentPropertiesEstablished && !_properties.ContainsKey(name)
                ? name
                : null;
            string? condition = property.Attribute("Condition")?.Value;
            if (!string.IsNullOrWhiteSpace(condition))
            {
                string? conditionSelf = unsetSelf is not null &&
                    _expressions.IsSelfDefaultCondition(condition, name) ? name : null;
                if (!_expressions.TryEvaluateCondition(condition, documentPath, out bool assign,
                        out _, conditionSelf))
                {
                    MarkUnestablished(property, documentPath);
                    continue;
                }
                if (!assign) continue;
            }
            AssignTargetFrameworks(property, documentPath, decided: true);
            Assign(name, _expressions.TryExpandPropertyValue(property.Value.Trim(),
                documentPath, unsetSelf, out BoundedMsBuildProperty value, out _)
                ? value
                : Unestablished);
        }
    }

    protected override void ProcessItemGroupElement(XElement group, string documentPath,
        CSharpCompilerInputRole role)
    {
        foreach (XElement item in group.Elements())
            if (IsNamed(item, UsingItem) || IsNamed(item, FrameworkReferenceItem))
                _items.Add((item, group, documentPath, role));
    }

    protected override void ProcessImportElement(XElement import, string documentPath,
        CSharpCompilerInputRole role, int depth)
    {
        bool decided = TryDecide(import, documentPath, out bool imported);
        if (decided && !imported) return;
        if (decided && role == CSharpCompilerInputRole.Project &&
            import.Attribute("Sdk")?.Value is { } sdk)
            AddSdks(sdk);
        else
            MarkEverythingUnestablished();
    }

    protected override void ProcessOtherElement(XElement element, string documentPath,
        CSharpCompilerInputRole role, int depth)
    {
        if (IsNamed(element, "Sdk"))
            AddSdks(element.Attribute("Name")?.Value);
        else if (IsNamed(element, "Target"))
            MarkUnestablished(element, documentPath: null); // Runs after evaluation.
    }

    protected override bool TryReserveImportOccurrence() => true;

    protected override bool TryResolveImportRootCore(string importPath, out XElement? root)
    {
        string? content = importPath == _props?.Path ? _props.Content
            : importPath == _targets?.Path ? _targets.Content : null;
        root = null;
        try
        {
            if (content is not null) root = ProjectFileParser.LoadSnapshotXml(content).Root;
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException) { }
        if (root is not null) return true;
        _usingItemsUndecided = true;
        MarkEverythingUnestablished();
        return false;
    }

    protected override bool ValidateImportedRoot(XElement root) => true;
    protected override bool CaptureChooseState(XElement choose) => false;
    protected override void OnChooseSkipped(XElement choose, bool state) { }
    protected override void OnChooseCompleted(XElement choose, bool state) { }

    private void ProcessDirectoryBuild(CSharpDirectoryBuildDocument? document,
        CSharpCompilerInputRole role)
    {
        if (document is not null && !HasEvaluationError)
            ProcessResolvedEvaluationImport(document.Path, role, 0);
    }

    private void Assign(string name, BoundedMsBuildProperty value)
    {
        if (BoundedMsBuildProjectContext.IsReservedProperty(name) ||
            _innerBuildTargetFramework is not null &&
            name.Equals(TargetFramework, StringComparison.OrdinalIgnoreCase)) return;
        _properties[name] = value;
        if (value.Complete) _undecidedProperties.Remove(name);
        else _undecidedProperties.Add(name);
    }

    private bool TryDecide(XElement element, string documentPath, out bool applies)
    {
        applies = true;
        string? condition = element.Attribute("Condition")?.Value;
        return string.IsNullOrWhiteSpace(condition) ||
               _expressions.TryEvaluateCondition(condition, documentPath, out applies, out _);
    }

    private CSharpDeclaredValue Declared(string name) =>
        _properties.TryGetValue(name, out BoundedMsBuildProperty value)
            ? new(value.Value.Trim(), value.Complete, _undecidedProperties.Contains(name))
            : new("", _absentPropertiesEstablished);

    /// <summary>Follows the two framework properties apart from the others, because a list with one
    /// undecidable entry still declares its literal entries.</summary>
    private void AssignTargetFrameworks(XElement property, string documentPath, bool decided)
    {
        bool multiple = IsNamed(property, TargetFrameworksProperty);
        if (!multiple && !IsNamed(property, TargetFramework)) return;
        DeclaredFrameworks previous = multiple ? _multipleTargets : _singleTarget;
        var assigned = new DeclaredFrameworks([], Complete: true, Decided: true);
        foreach (string authored in property.Value.Split(';',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            DeclaredFrameworks entry = authored.Equals($"$({property.Name.LocalName})",
                StringComparison.OrdinalIgnoreCase)
                ? previous
                : _expressions.TryExpandProperties(authored, documentPath, null,
                      out string expanded, out bool complete, out _) && complete
                    ? new([.. expanded.ToLowerInvariant().Split(';',
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
                        Complete: true, Decided: true)
                    : new([], Complete: false, Decided: true);
            assigned = Union(assigned, entry, assigned.Decided && entry.Decided);
        }
        if (!decided) assigned = Either(previous, assigned);
        if (multiple) _multipleTargets = assigned;
        else _singleTarget = assigned;
    }

    /// <summary>One of the two holds, and nothing says which.</summary>
    private DeclaredFrameworks Either(DeclaredFrameworks first, DeclaredFrameworks second)
    {
        // An unread import may have assigned what looks unset here.
        bool complete = _absentPropertiesEstablished || first.Names.Length > 0;
        return Union(first with { Complete = first.Complete && complete }, second, decided: false);
    }

    private static DeclaredFrameworks Union(DeclaredFrameworks first, DeclaredFrameworks second,
        bool decided) => new([.. first.Names.Union(second.Names)],
        first.Complete && second.Complete, decided);

    private void AddUsing(XElement item, string documentPath,
        ImmutableArray<CSharpGlobalUsingOperation>.Builder operations)
    {
        bool remove = item.Attribute("Remove") is not null;
        if (item.Attribute("Update") is not null || item.Attribute("Exclude") is not null ||
            !TryItemList(item, remove ? "Remove" : "Include", documentPath,
                out ImmutableArray<string> targets) ||
            !TryItemMetadata(item, "Static", documentPath, out string isStatic) ||
            !TryItemMetadata(item, "Alias", documentPath, out string alias))
        {
            MarkItemUnestablished(isUsing: true);
            return;
        }
        foreach (string target in targets)
            operations.Add(new(new(target,
                isStatic.Equals("true", StringComparison.OrdinalIgnoreCase), alias), remove));
    }

    private bool TryItemList(XElement item, string attribute, string documentPath,
        out ImmutableArray<string> values)
    {
        values = [];
        string? authored = item.Attribute(attribute)?.Value;
        if (authored is null || !TryExpand(authored, documentPath, out string expanded) ||
            expanded.Contains('*')) return false;
        values = [.. expanded.Split(';',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        return true;
    }

    private bool TryItemMetadata(XElement item, string name, string documentPath, out string value)
    {
        value = "";
        XElement? element = item.Elements().FirstOrDefault(child => IsNamed(child, name));
        if (element?.Attribute("Condition") is not null) return false;
        string? authored = item.Attribute(name)?.Value ?? element?.Value;
        return authored is null || TryExpand(authored.Trim(), documentPath, out value);
    }

    private bool TryExpand(string authored, string documentPath, out string expanded) =>
        _expressions.TryExpandProperties(authored, documentPath, null, out expanded,
            out bool complete, out _) && complete;

    private void AddSdks(string? names)
    {
        foreach (string name in (names ?? "").Split(';',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            _sdks.Add(name.Split('/', 2)[0]);
    }

    /// <param name="documentPath">The document that owns the element, or null when its frameworks
    /// are not something the project can be evaluated for.</param>
    private void MarkUnestablished(XElement undecided, string? documentPath)
    {
        foreach (XElement element in undecided.DescendantsAndSelf())
        {
            if (IsNamed(element, "Import"))
            {
                MarkEverythingUnestablished();
            }
            else if (element.Parent is { } parent && IsNamed(parent, "PropertyGroup"))
            {
                // The framework itself is still declared; only its selection is undecided.
                if (documentPath is not null)
                    AssignTargetFrameworks(element, documentPath, decided: false);
                Assign(element.Name.LocalName, Unestablished);
            }
            else if (IsNamed(element, UsingItem) || IsNamed(element, FrameworkReferenceItem))
            {
                MarkItemUnestablished(IsNamed(element, UsingItem));
            }
        }
    }

    private void MarkEverythingUnestablished()
    {
        _absentPropertiesEstablished = false;
        _usingsEstablished = false;
        _frameworkReferencesEstablished = false;
        // Keep the text: it is still the best evidence of what the project asks for.
        foreach ((string name, BoundedMsBuildProperty value) in _properties.ToArray())
        {
            if (!BoundedMsBuildProjectContext.IsReservedProperty(name) && name != HostSystem &&
                (_innerBuildTargetFramework is null ||
                 !name.Equals(TargetFramework, StringComparison.OrdinalIgnoreCase)))
                _properties[name] = value with { Complete = false };
        }
    }

    private void MarkItemUnestablished(bool isUsing)
    {
        if (isUsing)
        {
            _usingsEstablished = false;
            _usingItemsUndecided = true;
        }
        else
        {
            _frameworkReferencesEstablished = false;
        }
    }

    private static bool IsNamed(XElement element, string name) =>
        element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);
}
