using System.Text;
using CodeNav.Core.Discovery;
using CodeNav.Core.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CodeNav.Core.Semantic;

/// <summary>A target framework whose types come from a reference pack rather than from the
/// .NET Framework 4.7.2 reference assemblies.</summary>
internal sealed record CSharpFramework(string Moniker, bool IsNetStandard, Version Version,
    // The platform version of a Windows target, or null for a target without a platform.
    Version? Windows = null)
{
    /// <summary>The highest rank of a .NET Framework folder. NuGet uses those folders only when a
    /// package has nothing else that the framework can use.</summary>
    internal const int LegacyFallbackRank = 10_000;

    private static readonly Version UnversionedWindowsFolder = new(0, 0);

    internal static readonly CSharpFramework NetStandard21 =
        new("netstandard2.1", true, new Version(2, 1));

    internal static CSharpFramework NetCore(int major, int minor, Version? windows = null) =>
        new($"net{major}.{minor}", false, new Version(major, minor), windows);

    /// <summary>How near a package folder is to this framework; null when a project that targets it
    /// cannot use the folder.</summary>
    internal int? PackageFolderRank(string folder)
    {
        string[] parts = folder.ToLowerInvariant().Split('-', 2);
        string name = parts[0];
        int platformRank = 0;
        if (parts.Length == 2)
        {
            Version platform = UnversionedWindowsFolder;
            if (parts[1] != "windows" && !TryVersion(parts[1], "windows", out platform) ||
                platform > Windows || Windows is null) return null;
            platformRank = 1 + platform.Major;
        }

        if (TryVersion(name, "netstandard", out Version standard))
            return standard <= NetStandard21.Version ? 100_000 + Order(standard) : null;
        if (TryVersion(name, "netcoreapp", out Version core))
            return IsNetStandard ? null : 200_000 + Order(core);
        if (!TryVersion(name, "net", out Version version)) return null;
        if (version.Major >= 5)
            return !IsNetStandard && version <= Version
                ? 300_000 + Order(version) + platformRank
                : null;
        // NuGet falls back to .NET Framework assets, starting with the ones that net461 can use.
        // Their folders are spelled both net45 and net4.5.
        string digits = name["net".Length..].Replace(".", "", StringComparison.Ordinal);
        if (digits.Length > 3 || digits[0] >= '5') return null;
        int legacy = int.Parse(digits.PadRight(3, '0'));
        return legacy <= 461 ? LegacyFallbackRank - 461 + legacy : LegacyFallbackRank - legacy;

        static int Order(Version version) => version.Major * 1_000 + version.Minor * 10;
    }

    internal static bool TryVersion(string moniker, string family, out Version version)
    {
        version = new Version(0, 0);
        if (!moniker.StartsWith(family, StringComparison.Ordinal)) return false;
        string text = moniker[family.Length..];
        if (text.Length == 0 || !text.All(character => char.IsAsciiDigit(character) ||
                character == '.')) return false;
        if (!text.Contains('.')) return true;
        if (!Version.TryParse(text, out Version? parsed)) return false;
        version = parsed;
        return true;
    }
}

internal sealed record FrameworkAssembly(string Name, Version Version, MetadataReference Reference);

/// <summary>A shared framework that a project adds to the base one. The Windows Desktop pack holds
/// two frameworks: a project that uses only WPF or only Windows Forms names one as the profile and
/// receives the assemblies that the pack assigns to it.</summary>
internal readonly record struct SharedFramework(string Pack, string? Profile = null)
{
    internal bool Includes(SharedFramework other) =>
        Pack == other.Pack && (Profile is null || Profile == other.Profile);
}

internal sealed class FrameworkReferenceSet(
    IReadOnlyList<FrameworkAssembly> assemblies, IReadOnlyList<string> directories)
{
    private readonly Dictionary<string, FrameworkAssembly> _byName = assemblies.ToDictionary(
        assembly => assembly.Name, StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyList<FrameworkAssembly> Assemblies { get; } = assemblies;
    internal IReadOnlyList<string> Directories { get; } = directories;
    internal IReadOnlyList<MetadataReference> References { get; } =
        assemblies.Select(assembly => assembly.Reference).ToArray();

    internal Version? VersionOf(string assemblyName) =>
        _byName.GetValueOrDefault(assemblyName)?.Version;
}

/// <summary>Why the compiler inputs of a project are not proven to match its real build. The values
/// are part of the response contract.</summary>
internal static class CSharpCompilerInputCauses
{
    internal const string TargetFrameworkUnresolved = "target_framework_unresolved";
    internal const string TargetFrameworkUnsupported = "target_framework_unsupported";
    internal const string FrameworkReferencesUnavailable = "framework_references_unavailable";
    internal const string FrameworkReferenceUnresolved = "framework_reference_unresolved";
    internal const string ProjectSdkUnsupported = "project_sdk_unsupported";
    internal const string ProjectImportUnevaluated = "project_import_unevaluated";
    internal const string LanguageVersionUnresolved = "language_version_unresolved";
    internal const string GlobalUsingsUnresolved = "global_usings_unresolved";
    internal const string DependencyTargetFrameworkIncompatible =
        "dependency_target_framework_incompatible";
    internal const string DependencyInputsUnproven = "dependency_inputs_unproven";
    internal const string ProjectReferenceCycle = "project_reference_cycle";
}

/// <summary>
/// Owns: which reference assemblies, language version and global usings a C# project is compiled
/// with. .NET Framework projects, and projects that still build for .NET Framework or for
/// .NET Standard 2.0, use the net472 reference set; other projects use the lowest framework they
/// declare that has an installed reference pack.
/// Does not own: reading project files (CSharpCompilerInputEvaluator) or locating reference
/// assemblies (ReferenceAssemblyLocator).
/// </summary>
internal sealed record CSharpCompilerProfile(
    CSharpFramework? Framework,
    // Null for the net472 set, whose assemblies keep taking part alongside package assemblies.
    FrameworkReferenceSet? FrameworkSet,
    IReadOnlyList<SharedFramework> SharedFrameworks,
    IReadOnlyList<MetadataReference> FrameworkReferences,
    IReadOnlyList<string> FrameworkDirectories,
    CSharpParseOptions ParseOptions,
    string? GlobalUsingsSource,
    string? UnprovenCause)
{
    private const string WebSdk = "Microsoft.NET.Sdk.Web";
    private const string WorkerSdk = "Microsoft.NET.Sdk.Worker";
    private const string BlazorWebAssemblySdk = "Microsoft.NET.Sdk.BlazorWebAssembly";

    private static readonly HashSet<string> ModeledSdks = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.NET.Sdk", WebSdk, WorkerSdk, BlazorWebAssemblySdk,
        "Microsoft.NET.Sdk.Razor", "Microsoft.NET.Sdk.WindowsDesktop",
    };

    private static readonly SharedFramework Wpf =
        new(ReferenceAssemblyLocator.WindowsDesktopPack, "WPF");
    private static readonly SharedFramework WindowsForms =
        new(ReferenceAssemblyLocator.WindowsDesktopPack, "WindowsForms");
    // The platform version of a target that names Windows without one.
    private static readonly Version DefaultWindowsVersion = new(7, 0);

    private static readonly CSharpParseOptions LatestLanguage = new(LanguageVersion.Latest);

    /// <summary>Orders frameworks by what they can reference: a project cannot consume a library
    /// that is available only for a higher rank.</summary>
    internal int FrameworkRank => Framework?.Version.Major ?? 0;

    /// <param name="loaded">The project file whose sources and references are compiled.</param>
    /// <param name="rows">Every C# project file indexed under the assembly name. The semantic model
    /// has one compilation for the name, so a legacy file keeps it on .NET Framework even when an
    /// SDK-style companion is the one being loaded.</param>
    /// <param name="readInputs">Evaluates the loaded project file; the argument names the inner build
    /// of a multi-target project, or is null for a single-target evaluation.</param>
    internal static CSharpCompilerProfile Select(ProjectRow loaded,
        IReadOnlyCollection<ProjectRow> rows, Func<string?, CSharpCompilerInputs> readInputs)
    {
        if (rows.Any(row => row.Style.Equals("legacy", StringComparison.OrdinalIgnoreCase)))
            return NetFramework(null, isNetFramework: true, unprovenCause: null);

        CSharpCompilerInputs inputs = readInputs(null);
        CSharpCompilerInputs InputsFor(string framework) =>
            inputs.DeclaresMultipleTargets ? readInputs(framework) : inputs;
        static IEnumerable<string> Indexed(ProjectRow row) => row.Tfms.Split(';',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(framework => !framework.Contains('$'))
            .Select(framework => framework.ToLowerInvariant());

        // The index records frameworks without evaluating conditions or later assignments, so for
        // the loaded file it only replaces an evaluation that found nothing.
        bool evaluated = inputs.TargetFrameworks.Length > 0 || inputs.TargetFrameworksEstablished;
        string[] declared = evaluated ? [.. inputs.TargetFrameworks] : [.. Indexed(loaded)];
        string[] elsewhere =
            [.. rows.Where(row => row.Path != loaded.Path).SelectMany(Indexed)];
        // An undecided choice is harmless when every outcome selects the same references.
        bool decided = elsewhere.Any(UsesNet472References) || evaluated &&
            (inputs.TargetFrameworksDecided || inputs.TargetFrameworksEstablished &&
                (declared.Length <= 1 || declared.All(UsesNet472References)));
        string? undecidedCause = decided
            ? null
            : CSharpCompilerInputCauses.TargetFrameworkUnresolved;
        string[] everywhere = [.. declared, .. elsewhere];
        if (everywhere.FirstOrDefault(IsNetFramework) is { } netFramework)
            return NetFramework(InputsFor(netFramework), isNetFramework: true, undecidedCause);
        if (everywhere.FirstOrDefault(IsNetFrameworkCompatibleStandard) is { } netStandard)
            return NetFramework(InputsFor(netStandard), isNetFramework: false, undecidedCause);

        var modern = declared
            .Select(moniker => (Moniker: moniker, Parsed: TryParse(moniker,
                out CSharpFramework? framework, out bool supported), Framework: framework,
                Supported: supported))
            .Where(candidate => candidate.Parsed)
            .Select(candidate => (candidate.Moniker, Framework: candidate.Framework!,
                candidate.Supported))
            .OrderBy(candidate => candidate.Framework.Version)
            .ThenBy(candidate => candidate.Framework.Windows)
            .ToArray();
        foreach (var candidate in modern.Where(candidate => candidate.Supported))
        {
            CSharpCompilerInputs candidateInputs = InputsFor(candidate.Moniker);
            SharedFramework[] shared = SharedFrameworksFor(candidateInputs);
            if (ReferenceAssemblyLocator.FrameworkReferences(candidate.Framework, shared)
                is { } references)
                return Modern(candidate.Framework, references, shared, candidateInputs,
                    undecidedCause);
        }
        if (modern.Length > 0)
        {
            // Close enough to navigate, never close enough to certify.
            var wanted = modern[0];
            string cause = modern.Any(candidate => candidate.Supported)
                ? CSharpCompilerInputCauses.FrameworkReferencesUnavailable
                : CSharpCompilerInputCauses.TargetFrameworkUnsupported;
            CSharpFramework[] installed =
                ReferenceAssemblyLocator.InstalledNetCoreFrameworks().ToArray();
            CSharpCompilerInputs wantedInputs = InputsFor(wanted.Moniker);
            SharedFramework[] wantedShared = SharedFrameworksFor(wantedInputs);
            foreach (CSharpFramework available in installed
                         .Where(framework => framework.Version >= wanted.Framework.Version)
                         .Concat(installed.Where(framework =>
                             framework.Version < wanted.Framework.Version).Reverse()))
            {
                CSharpFramework nearest = available with { Windows = wanted.Framework.Windows };
                if ((ReferenceAssemblyLocator.FrameworkReferences(nearest, wantedShared) ??
                     ReferenceAssemblyLocator.FrameworkReferences(nearest, [])) is { } references)
                    return Modern(nearest, references, wantedShared, wantedInputs, cause);
            }
            return NetFramework(wantedInputs, isNetFramework: false, cause);
        }

        return NetFramework(inputs, isNetFramework: false,
            declared.Length > 0 || undecidedCause is null && inputs.TargetOverrides.Any(item =>
                item.Name == CSharpCompilerInputs.TargetFrameworkIdentifier &&
                !item.Value.Value.Equals(".NETFramework", StringComparison.OrdinalIgnoreCase))
                ? CSharpCompilerInputCauses.TargetFrameworkUnsupported
                : undecidedCause);
    }

    private static CSharpCompilerProfile NetFramework(CSharpCompilerInputs? inputs,
        bool isNetFramework, string? unprovenCause)
    {
        IReadOnlyList<MetadataReference> references =
            ReferenceAssemblyLocator.Net472References(out string? directory);
        // Usings that an unread import could add are not reported: that would leave no exact answer
        // in a repository whose build comes from an external SDK.
        bool usingsUndecided = inputs is not null && (inputs.UsingItemsUndecided ||
            inputs.ImplicitUsings.Undecided || AddsImplicitUsings(inputs) &&
            (inputs.UseWpf.Undecided || inputs.UseWindowsForms.Undecided));
        return new CSharpCompilerProfile(null, null, [], references,
            directory is null ? [] : [directory],
            LatestLanguage,
            inputs is null ? null : GlobalUsings(inputs, isNetFramework),
            unprovenCause ?? (directory is null
                ? CSharpCompilerInputCauses.FrameworkReferencesUnavailable
                : usingsUndecided
                    ? CSharpCompilerInputCauses.GlobalUsingsUnresolved
                    : null));
    }

    private static CSharpCompilerProfile Modern(CSharpFramework framework,
        FrameworkReferenceSet references, IReadOnlyList<SharedFramework> sharedFrameworks,
        CSharpCompilerInputs inputs, string? unprovenCause)
    {
        bool languageProven = TryLanguageVersion(framework, inputs.LanguageVersion,
            out LanguageVersion language);
        if (unprovenCause is null)
        {
            string? undecided =
                inputs.TargetOverrides.Length > 0
                    ? inputs.TargetOverrides.All(item => item.Value.Established)
                        ? CSharpCompilerInputCauses.TargetFrameworkUnsupported
                        : CSharpCompilerInputCauses.TargetFrameworkUnresolved
                : !inputs.FrameworkReferencesEstablished || !inputs.UseWpf.Established ||
                !inputs.UseWindowsForms.Established ||
                inputs.FrameworkReferences.Any(name => SharedFrameworkNamed(name) is null)
                    ? CSharpCompilerInputCauses.FrameworkReferenceUnresolved
                : !languageProven
                    ? CSharpCompilerInputCauses.LanguageVersionUnresolved
                : !inputs.ImplicitUsings.Established || !inputs.UsingsEstablished
                    ? CSharpCompilerInputCauses.GlobalUsingsUnresolved
                : null;
            unprovenCause = inputs.Sdks.Any(sdk => !ModeledSdks.Contains(sdk))
                ? CSharpCompilerInputCauses.ProjectSdkUnsupported
                : undecided is not null && !inputs.ImportsFollowed
                    ? CSharpCompilerInputCauses.ProjectImportUnevaluated
                    : undecided;
        }
        return new CSharpCompilerProfile(framework, references, sharedFrameworks,
            references.References,
            references.Directories, new CSharpParseOptions(language),
            GlobalUsings(inputs, isNetFramework: false), unprovenCause);
    }

    private static bool IsNetFramework(string moniker) =>
        CSharpFramework.TryVersion(moniker, "net", out Version version) &&
        version.Major <= 4 && moniker["net".Length] <= '4' &&
        (moniker.Contains('.') || moniker.Length <= "net".Length + 3);

    private static bool IsNetFrameworkCompatibleStandard(string moniker) =>
        CSharpFramework.TryVersion(moniker, "netstandard", out Version version) &&
        version <= new Version(2, 0);

    private static bool UsesNet472References(string moniker) =>
        IsNetFramework(moniker) || IsNetFrameworkCompatibleStandard(moniker);

    private static bool TryParse(string moniker, out CSharpFramework? framework, out bool supported)
    {
        framework = null;
        supported = false;
        string[] parts = moniker.Split('-', 2);
        if (CSharpFramework.TryVersion(parts[0], "netcoreapp", out Version core))
        {
            framework = CSharpFramework.NetCore(core.Major, core.Minor);
            return true;
        }
        if (parts[0] == CSharpFramework.NetStandard21.Moniker)
        {
            framework = CSharpFramework.NetStandard21;
            supported = parts.Length == 1;
            return true;
        }
        if (!parts[0].Contains('.') ||
            !CSharpFramework.TryVersion(parts[0], "net", out Version version)) return false;
        Version? platform = null;
        if (parts.Length == 2 && parts[1] == "windows") platform = DefaultWindowsVersion;
        else if (parts.Length == 2 &&
                 CSharpFramework.TryVersion(parts[1], "windows", out Version declared))
            platform = declared;
        framework = CSharpFramework.NetCore(version.Major, version.Minor, platform);
        // From Windows 10 on, the platform version also selects a WinRT projection package.
        supported = parts.Length == 1 || platform is { Major: > 0 and < 10 };
        return true;
    }

    private static SharedFramework? SharedFrameworkNamed(string name) => name.ToLowerInvariant() switch
    {
        "microsoft.netcore.app" => new(ReferenceAssemblyLocator.NetCoreAppPack),
        "microsoft.aspnetcore.app" => new(ReferenceAssemblyLocator.AspNetCorePack),
        "microsoft.windowsdesktop.app" => new(ReferenceAssemblyLocator.WindowsDesktopPack),
        "microsoft.windowsdesktop.app.wpf" => Wpf,
        "microsoft.windowsdesktop.app.windowsforms" => WindowsForms,
        _ => null,
    };

    private static SharedFramework[] SharedFrameworksFor(CSharpCompilerInputs inputs)
    {
        List<SharedFramework> shared = inputs.FrameworkReferences.Select(SharedFrameworkNamed)
            .OfType<SharedFramework>()
            .Where(item => item.Pack != ReferenceAssemblyLocator.NetCoreAppPack)
            .ToList();
        if (inputs.Sdks.Contains(WebSdk, StringComparer.OrdinalIgnoreCase))
            shared.Add(new(ReferenceAssemblyLocator.AspNetCorePack));
        if (inputs.UseWpf.IsTrue && inputs.UseWindowsForms.IsTrue)
            shared.Add(new(ReferenceAssemblyLocator.WindowsDesktopPack));
        else if (inputs.UseWpf.IsTrue) shared.Add(Wpf);
        else if (inputs.UseWindowsForms.IsTrue) shared.Add(WindowsForms);
        return shared.Distinct()
            .OrderBy(item => item.Pack, StringComparer.Ordinal)
            .ThenBy(item => item.Profile, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>The project's language version, or the default that the SDK derives from the target
    /// framework. It affects binding: C# 14, for example, adds span conversions that select other
    /// overloads.</summary>
    private static bool TryLanguageVersion(CSharpFramework framework, CSharpDeclaredValue declared,
        out LanguageVersion version)
    {
        if (LanguageVersionFacts.TryParse(declared.Value.Length > 0
                ? declared.Value
                : framework.Version.Major >= 5 && !framework.IsNetStandard
                    ? $"{framework.Version.Major + 4}.0"
                    : "8.0", out version))
            return declared.Established;
        version = LanguageVersion.Latest;
        return false;
    }

    /// <summary>The source file that the SDK generates from ImplicitUsings and Using items.</summary>
    private static string? GlobalUsings(CSharpCompilerInputs inputs, bool isNetFramework)
    {
        var usings = new List<CSharpGlobalUsing>();
        void Apply(IEnumerable<CSharpGlobalUsingOperation> operations)
        {
            foreach (CSharpGlobalUsingOperation operation in operations)
            {
                if (operation.Remove)
                    usings.RemoveAll(present => present.Target.Equals(operation.Using.Target,
                        StringComparison.OrdinalIgnoreCase));
                else
                    usings.Add(operation.Using);
            }
        }
        Apply(inputs.UsingsBeforeSdk);
        if (AddsImplicitUsings(inputs))
            Apply(ImplicitUsings(inputs, isNetFramework));
        Apply(inputs.UsingsAfterSdk);
        if (usings.Count == 0) return null;

        var source = new StringBuilder("// <auto-generated/>\n");
        foreach (CSharpGlobalUsing item in usings.Distinct())
        {
            source.Append("global using ");
            if (item.IsStatic) source.Append("static ");
            else if (item.Alias.Length > 0) source.Append(item.Alias).Append(" = ");
            source.Append("global::").Append(item.Target).Append(";\n");
        }
        return source.ToString();
    }

    private static bool AddsImplicitUsings(CSharpCompilerInputs inputs) =>
        inputs.ImplicitUsings.IsTrue ||
        inputs.ImplicitUsings.Value.Equals("enable", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<CSharpGlobalUsingOperation> ImplicitUsings(
        CSharpCompilerInputs inputs, bool isNetFramework)
    {
        var namespaces = new List<string>
        {
            "System", "System.Collections.Generic", "System.IO", "System.Linq",
            "System.Threading", "System.Threading.Tasks",
        };
        if (!isNetFramework) namespaces.Add("System.Net.Http");
        if (inputs.UseWindowsForms.IsTrue)
            namespaces.AddRange(["System.Drawing", "System.Windows.Forms"]);
        if (inputs.UseWpf.IsTrue)
            namespaces.RemoveAll(name => name is "System.IO" or "System.Net.Http");
        if (HasSdk(WebSdk))
            namespaces.AddRange(
            [
                "System.Net.Http.Json", "Microsoft.AspNetCore.Builder",
                "Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Http",
                "Microsoft.AspNetCore.Routing",
            ]);
        if (HasSdk(WebSdk) || HasSdk(WorkerSdk) || HasSdk(BlazorWebAssemblySdk))
            namespaces.AddRange(
            [
                "Microsoft.Extensions.Configuration",
                "Microsoft.Extensions.DependencyInjection", "Microsoft.Extensions.Logging",
            ]);
        if (HasSdk(WebSdk) || HasSdk(WorkerSdk)) namespaces.Add("Microsoft.Extensions.Hosting");
        return namespaces.Select(name =>
            new CSharpGlobalUsingOperation(new(name, IsStatic: false, Alias: ""), Remove: false));

        bool HasSdk(string name) => inputs.Sdks.Contains(name, StringComparer.OrdinalIgnoreCase);
    }
}
