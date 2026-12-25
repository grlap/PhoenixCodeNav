using System.Collections.Immutable;
using System.Text.RegularExpressions;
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

/// <summary>The assemblies to which the items of a project give access to internal members, by their
/// simple names without keys.</summary>
/// <param name="Names">The friends that every build has.</param>
/// <param name="OfSomeBuilds">The friends that depend on the configuration or the target framework, that
/// a target can take back, or that need a file which was not read.</param>
/// <param name="Undecided">Whether the project can name an assembly that is not in one of the two
/// lists, or one of the files could not be read.</param>
/// <param name="WorkspaceImportsFollowed">False when an unread import may be a file of the workspace,
/// not one of the build tools.</param>
internal sealed record CSharpDeclaredFriends(ImmutableArray<string> Names,
    ImmutableArray<string> OfSomeBuilds, bool Undecided, bool WorkspaceImportsFollowed)
{
    internal static readonly CSharpDeclaredFriends Unreadable = new([], [], true, false);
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
    private const string FriendItem = "InternalsVisibleTo";
    private const string AssemblyAttributeItem = "AssemblyAttribute";
    private const string FriendAttribute = "System.Runtime.CompilerServices.InternalsVisibleTo";
    private const string GenerateAttributes = "GenerateAssemblyInfo";
    private const string GenerateFriendAttributes = "GenerateInternalsVisibleToAttributes";
    private const string AssemblyName = "AssemblyName";
    private const string ImplicitUsings = "ImplicitUsings";
    private const string UseWpf = "UseWPF";
    private const string UseWindowsForms = "UseWindowsForms";
    private const string HostSystem = "OS";

    private static readonly string[] TargetOverrideProperties =
    [
        CSharpCompilerInputs.TargetFrameworkIdentifier, "TargetFrameworkVersion",
        "TargetPlatformIdentifier", "TargetPlatformVersion",
    ];

    /// <summary>Properties whose value is a directory of the installed build tools.</summary>
    private static readonly string[] ToolDirectoryProperties =
    [
        "MSBuildToolsPath", "MSBuildBinPath", "MSBuildExtensionsPath", "VSToolsPath",
    ];

    /// <summary>The item or the attribute, but not another name that ends with it.</summary>
    private static readonly Regex FriendMention = new($@"\b{FriendItem}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The type of the attribute, or the attribute as source text.</summary>
    private static readonly Regex WrittenFriend = new(
        $@"{Regex.Escape(FriendAttribute)}|\b{FriendItem}(Attribute)?\s*\(",
        RegexOptions.CultureInvariant);

    private static readonly BoundedMsBuildProperty Unestablished = new("", Complete: false);

    /// <summary>What one of the two target framework properties holds. It is incomplete when it may
    /// hold more frameworks, and undecided when it may hold only some of the names.</summary>
    private readonly record struct DeclaredFrameworks(ImmutableArray<string> Names, bool Complete,
        bool Decided);

    private readonly string _projectPath;
    private readonly CSharpDirectoryBuildDocument? _props;
    private readonly CSharpDirectoryBuildDocument? _targets;
    private readonly string? _innerBuildTargetFramework;
    // Whether to leave open what another build of the same files can set differently.
    private readonly bool _everyBuild;
    private readonly Dictionary<string, BoundedMsBuildProperty> _properties =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly BoundedMsBuildExpressionEvaluator _expressions;
    private readonly HashSet<string> _undecidedProperties = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<XElement> _undecidedChooses = [];
    private readonly List<(XElement Item, XElement Group, string Document,
        CSharpCompilerInputRole Role)> _items = [];
    private readonly List<(XElement Item, string Document, bool Evaluated)> _friendItems = [];
    private readonly List<string> _sdks = [];
    private DeclaredFrameworks _singleTarget = new([], Complete: true, Decided: true);
    private DeclaredFrameworks _multipleTargets = new([], Complete: true, Decided: true);
    private bool _evaluationStopped;
    private bool _absentPropertiesEstablished = true;
    private bool _usingsEstablished = true;
    private bool _usingItemsUndecided;
    private bool _frameworkReferencesEstablished = true;
    private bool _friendAssembliesUndecided;
    private bool _workspaceImportsFollowed = true;
    private bool _attributesMayBeGenerated;
    private bool _targetTakesFriendsBack;

    private CSharpCompilerInputEvaluator(string projectPath, string? workspaceRoot,
        CSharpDirectoryBuildDocument? props, CSharpDirectoryBuildDocument? targets,
        string? innerBuildTargetFramework, bool everyBuild, CancellationToken cancellationToken)
        : base(cancellationToken, ProjectFileParser.MaxFSharpSemanticEvaluationDepth,
            ProjectFileParser.MaxFSharpSemanticImportDepth)
    {
        _projectPath = projectPath;
        _props = props;
        _targets = targets;
        _innerBuildTargetFramework = innerBuildTargetFramework;
        _everyBuild = everyBuild;
        var pathContext = new BoundedMsBuildProjectContext(projectPath, workspaceRoot);
        pathContext.SeedProperties(_properties);
        _properties[HostSystem] =
            new(System.OperatingSystem.IsWindows() ? "Windows_NT" : "Unix", Complete: !everyBuild);
        if (everyBuild) _undecidedProperties.Add(HostSystem);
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
        if (LoadProject(projectBytes) is not { } project) return CSharpCompilerInputs.Unreadable;
        var evaluator = new CSharpCompilerInputEvaluator(projectPath, workspaceRoot, props, targets,
            innerBuildTargetFramework, everyBuild: false, cancellationToken);
        evaluator.ProcessFiles(project);
        return evaluator.Inputs();
    }

    internal static CSharpDeclaredFriends EvaluateFriends(byte[] projectBytes, string projectPath,
        string? workspaceRoot, CSharpDirectoryBuildDocument? props,
        CSharpDirectoryBuildDocument? targets, CancellationToken cancellationToken = default)
    {
        if (LoadProject(projectBytes) is not { } project) return CSharpDeclaredFriends.Unreadable;
        var evaluator = new CSharpCompilerInputEvaluator(projectPath, workspaceRoot, props, targets,
            innerBuildTargetFramework: null, everyBuild: true, cancellationToken);
        evaluator.FindOtherFriends(project);
        evaluator.ProcessFiles(project);
        return evaluator.Friends();
    }

    private static XElement? LoadProject(byte[] projectBytes)
    {
        try { return ProjectFileParser.LoadSnapshotXml(projectBytes).Root; }
        catch (Exception ex) when (ex is XmlException or InvalidDataException) { return null; }
    }

    private void ProcessFiles(XElement project)
    {
        AddSdks(project.Attribute("Sdk")?.Value);
        ProcessDirectoryBuild(_props, CSharpCompilerInputRole.DirectoryBuildProps);
        // The SDK sets this default after Directory.Build.props and before the project.
        if (Declared(AssemblyName).Value.Length == 0 && !_undecidedProperties.Contains(AssemblyName))
            _properties[AssemblyName] = new(Path.GetFileNameWithoutExtension(_projectPath),
                _absentPropertiesEstablished);
        ProcessEvaluationContainer(project, _projectPath, CSharpCompilerInputRole.Project, 0);
        ProcessDirectoryBuild(_targets, CSharpCompilerInputRole.DirectoryBuildTargets);
    }

    private CSharpCompilerInputs Inputs()
    {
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
            bool isDefault = false;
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
                isDefault = conditionSelf is not null;
            }
            AssignTargetFrameworks(property, documentPath, decided: true);
            // The caller of another build can replace a default, but nobody renames an assembly so.
            bool replaceable = _everyBuild && isDefault && !IsNamed(property, AssemblyName);
            Assign(name, _expressions.TryExpandPropertyValue(property.Value.Trim(),
                documentPath, unsetSelf, out BoundedMsBuildProperty value, out _)
                ? value with { Complete = value.Complete && !replaceable }
                : Unestablished);
        }
    }

    protected override void ProcessItemGroupElement(XElement group, string documentPath,
        CSharpCompilerInputRole role)
    {
        foreach (XElement item in group.Elements())
            if (IsNamed(item, UsingItem) || IsNamed(item, FrameworkReferenceItem))
                _items.Add((item, group, documentPath, role));
        AddFriendItems(group, documentPath, evaluated: true);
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
            MarkImportUnread(import);
    }

    protected override void ProcessOtherElement(XElement element, string documentPath,
        CSharpCompilerInputRole role, int depth)
    {
        if (IsNamed(element, "Sdk"))
            AddSdks(element.Attribute("Name")?.Value);
        else if (IsNamed(element, "Target"))
        {
            // Runs after evaluation.
            MarkUnestablished(element, documentPath: null);
            _attributesMayBeGenerated = true;
        }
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
        _friendAssembliesUndecided = true;
        MarkEverythingUnestablished();
        return false;
    }

    protected override bool ValidateImportedRoot(XElement root)
    {
        if (_everyBuild) FindOtherFriends(root);
        return true;
    }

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

    /// <summary>Collects the items that can name a friend assembly.</summary>
    /// <param name="evaluated">False for items that the build may add or not, because their branch is
    /// undecided.</param>
    private void AddFriendItems(XElement container, string documentPath, bool evaluated)
    {
        foreach (XElement item in container.Descendants())
            if (IsNamed(item, FriendItem) || IsNamed(item, AssemblyAttributeItem))
                _friendItems.Add((item, documentPath, evaluated));
    }

    /// <summary>Notes what the evaluation of the two items does not show: friends that a file names in
    /// another way, and what a target adds or takes back when the evaluation is done.</summary>
    private void FindOtherFriends(XElement root)
    {
        foreach (XElement child in root.Elements())
        {
            bool isTarget = IsNamed(child, "Target");
            foreach (XElement element in child.DescendantsAndSelf())
            {
                CheckEvaluationCancellation();
                if (isTarget)
                    FindFriendsOfTarget(element);
                else if (!IsNamed(element, AssemblyAttributeItem))
                    _friendAssembliesUndecided |= WrittenFriend.IsMatch(OwnText(element));
            }
        }
    }

    private void FindFriendsOfTarget(XElement element)
    {
        string? include = element.Attribute("Include")?.Value;
        string? remove = element.Attribute("Remove")?.Value;
        if (IsNamed(element, AssemblyAttributeItem))
        {
            // Without a list, the element changes every item, which can give it another parameter.
            string items = include ?? remove ?? element.Attribute("Update")?.Value ?? "*";
            if (!MayNameFriendAttribute(items)) return;
            _friendAssembliesUndecided |= remove is null;
            _targetTakesFriendsBack |= include is null;
        }
        else if (IsNamed(element, FriendItem))
        {
            // Without one of the two, the element only changes a key.
            _friendAssembliesUndecided |= include is not null;
            _targetTakesFriendsBack |= remove is not null;
        }
        else
        {
            // A task can assign an item or a property, too.
            bool isOutput = IsNamed(element, "Output");
            string? property = isOutput
                ? element.Attribute("PropertyName")?.Value
                : element.Name.LocalName;
            _friendAssembliesUndecided |= FriendMention.IsMatch(OwnText(element)) ||
                isOutput && AssemblyAttributeItem.Equals(element.Attribute("ItemName")?.Value,
                    StringComparison.OrdinalIgnoreCase);
            _targetTakesFriendsBack |=
                GenerateAttributes.Equals(property, StringComparison.OrdinalIgnoreCase) ||
                GenerateFriendAttributes.Equals(property, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool MayNameFriendAttribute(string items) =>
        items.AsSpan().ContainsAny('(', '*', '?') || FriendMention.IsMatch(items);

    private static string OwnText(XElement element) => string.Join('\n',
        element.Attributes().Select(attribute => attribute.Value)
            .Concat(element.Nodes().OfType<XText>().Select(text => text.Value)));

    /// <summary>The friends that the project names, apart for every build and for some of them.</summary>
    private CSharpDeclaredFriends Friends()
    {
        // The SDK turns the items into attributes. Without it, a target or an unread file can do it.
        bool? generated = _sdks.Count > 0 ? IsLeftOn(GenerateAttributes) : false;
        bool? friendItemsGenerated = generated & IsLeftOn(GenerateFriendAttributes);
        var grants = new List<(bool IsAttribute, string Item, string Friend, bool EveryBuild)>();
        foreach (var (item, document, evaluated) in _friendItems)
        {
            CheckEvaluationCancellation();
            bool groupDecided = TryDecide(item.Parent!, document, out bool groupApplies);
            bool itemDecided = TryDecide(item, document, out bool itemApplies);
            if (groupDecided && !groupApplies || itemDecided && !itemApplies) continue;
            bool everyBuildHasIt = evaluated && groupDecided && itemDecided;
            bool isAttribute = IsNamed(item, AssemblyAttributeItem);
            bool? itemGenerated = isAttribute ? generated : friendItemsGenerated;
            if (itemGenerated == false && !_attributesMayBeGenerated) continue;

            // An update can give an attribute another parameter.
            string? update = isAttribute ? item.Attribute("Update")?.Value : null;
            _friendAssembliesUndecided |= update is not null && MayNameFriendAttribute(update);
            if ((item.Attribute("Remove")?.Value ?? update) is { } changed)
            {
                for (int i = grants.Count - 1; i >= 0; i--)
                {
                    var grant = grants[i];
                    bool? removed = grant.IsAttribute != isAttribute
                        ? false
                        : ListContains(changed, document, grant.Item);
                    if (removed == true && everyBuildHasIt && update is null) grants.RemoveAt(i);
                    else if (removed != false) grants[i] = grant with { EveryBuild = false };
                }
                continue;
            }
            if (item.Attribute("Include")?.Value is not { } include) continue;
            string exclude = item.Attribute("Exclude")?.Value ?? "";
            foreach (var (identity, name, everyBuild) in ItemNames(include, document))
            {
                bool? excluded = ListContains(exclude, document, identity);
                if (excluded == true) continue;
                bool certain = everyBuildHasIt && itemGenerated == true && everyBuild &&
                    excluded == false;
                if (!isAttribute)
                    grants.Add((isAttribute, identity, name, certain));
                else if (name is FriendAttribute or FriendAttribute + "Attribute")
                    grants.AddRange(AttributeFriends(item, document).Select(friend =>
                        (isAttribute, identity, friend.Name, certain && friend.EveryBuild)));
            }
        }
        var names = grants.Where(grant => grant.EveryBuild && !_targetTakesFriendsBack).Select(grant => grant.Friend)
            .ToImmutableSortedSet(StringComparer.OrdinalIgnoreCase);
        return new([.. names],
            [.. grants.Select(grant => grant.Friend)
                .ToImmutableSortedSet(StringComparer.OrdinalIgnoreCase).Except(names)],
            _friendAssembliesUndecided || HasEvaluationError, _workspaceImportsFollowed);

        // Null when it depends on the build. An unread import is not expected to change it.
        bool? IsLeftOn(string property) => Declared(property) is { Undecided: false } value
            ? value.Value.Length == 0 || value.IsTrue
            : null;
    }

    private IEnumerable<(string Name, bool EveryBuild)> AttributeFriends(XElement attribute,
        string documentPath)
    {
        XElement[] parameters =
            [.. attribute.Elements().Where(child => IsNamed(child, "_Parameter1"))];
        // Without a decided parameter, another item or another build names the friend.
        bool decided = parameters.Length > 0 && parameters[^1].Attribute("Condition") is null;
        _friendAssembliesUndecided |= !decided;
        return parameters.Length == 0 ? []
            : ItemNames(parameters[^1].Value, documentPath)
                .Select(friend => (friend.Name, decided && friend.EveryBuild));
    }

    /// <summary>Whether a list in a Remove or an Exclude contains the item. Null when the answer
    /// depends on a value that is not known.</summary>
    private bool? ListContains(string authored, string documentPath, string identity)
    {
        if (!TryExpand(authored, documentPath, out string expanded) ||
            expanded.AsSpan().ContainsAny('*', '?')) return null;
        string[] items = expanded.Split(';', StringSplitOptions.TrimEntries);
        if (!identity.EndsWith(','))
            return items.Contains(identity, StringComparer.OrdinalIgnoreCase);
        return items.Any(item => item.StartsWith(identity, StringComparison.OrdinalIgnoreCase))
            ? null
            : false;
    }

    /// <summary>The items in a list. The name ends before a comma: a key does not matter, because
    /// Phoenix compiles every project without one. The identity contains the key, or only the comma
    /// when the key is not known.</summary>
    private List<(string Identity, string Name, bool EveryBuild)> ItemNames(string authored,
        string documentPath)
    {
        var names = new List<(string, string, bool)>();
        foreach (string entry in authored.Split(';',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (TryExpand(entry, documentPath, out string expanded))
            {
                AddNames(expanded, everyBuild: true);
                continue;
            }
            int comma = entry.IndexOf(',');
            string start = comma < 0 ? entry : entry[..comma];
            bool expands = _expressions.TryExpandProperties(start, documentPath, null,
                out expanded, out bool established, out _);
            IReadOnlyCollection<string> properties = established ? []
                : [.. BoundedMsBuildExpressionEvaluator.ReferencedPropertyNames(start)];
            expands &= established ||
                properties.Count > 0 && properties.All(name => Declared(name).Value.Length > 0);
            // An unread import can replace the value; until then, the text is what the project asks for.
            bool everyBuild = expands && !properties.Any(_undecidedProperties.Contains);
            _friendAssembliesUndecided |= !everyBuild;
            if (expands) AddNames(comma < 0 ? expanded : expanded + ",", everyBuild);
        }
        return names;

        void AddNames(string list, bool everyBuild)
        {
            foreach (string identity in list.Split(';', StringSplitOptions.TrimEntries))
                if (identity.Split(',')[0].Trim() is { Length: > 0 } name)
                    names.Add((identity, name, everyBuild));
        }
    }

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
        if (documentPath is not null) AddFriendItems(undecided, documentPath, evaluated: false);
        foreach (XElement element in undecided.DescendantsAndSelf())
        {
            if (IsNamed(element, "Import"))
            {
                MarkImportUnread(element);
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

    private void MarkImportUnread(XElement import)
    {
        string path = import.Attribute("Project")?.Value.Trim() ?? "";
        bool sdk = import.Attribute("Sdk") is not null;
        bool workspaceFile = !sdk && !ToolDirectoryProperties.Any(property =>
            path.StartsWith($"$({property}", StringComparison.OrdinalIgnoreCase));
        _workspaceImportsFollowed &= !workspaceFile;
        _attributesMayBeGenerated |= workspaceFile || sdk;
        MarkEverythingUnestablished();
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
