using Microsoft.CodeAnalysis;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml;
using System.Xml.Linq;

namespace CodeNav.Core.Semantic;

/// <summary>
/// Owns: locating the reference assemblies of .NET Framework and of the .NET reference packs for
/// semantic compilation, and resolving NuGet package assemblies from the global package cache.
/// Does not own: project/cluster loading (SemanticWorkspace).
/// </summary>
public static class ReferenceAssemblyLocator
{
    private static readonly (string FileName, string AssemblyName)[] RequiredNet472References =
    [
        ("mscorlib.dll", "mscorlib"),
        ("System.dll", "System"),
        ("System.Core.dll", "System.Core"),
    ];

    private static readonly object Gate = new();
    private static IReadOnlyList<MetadataReference>? _net472Cache;
    private static string? _net472Dir;
    private static readonly Dictionary<string, (IReadOnlyList<string> Paths, string? Directory)>
        FrameworkPathCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(string Directory, string? Profile),
        IReadOnlyList<FrameworkAssembly>> ReferencePackCache = new();
    private static readonly Dictionary<string, FrameworkReferenceSet> FrameworkSetCache =
        new(StringComparer.Ordinal);

    internal const string NetCoreAppPack = "Microsoft.NETCore.App.Ref";
    internal const string AspNetCorePack = "Microsoft.AspNetCore.App.Ref";
    internal const string WindowsDesktopPack = "Microsoft.WindowsDesktop.App.Ref";

    /// <summary>Framework reference assemblies for net472 (+ facades). Cached process-wide.</summary>
    public static IReadOnlyList<MetadataReference> Net472References(out string? sourceDir)
    {
        lock (Gate)
        {
            if (_net472Cache is not null)
            {
                sourceDir = _net472Dir;
                return _net472Cache;
            }

            string? dir = ProbeNet472Dir();
            var refs = new List<MetadataReference>();
            if (dir is not null)
            {
                // Targeting packs also ship native helpers and managed netmodules. Neither
                // is a standalone assembly reference; CreateFromFile can defer that failure
                // until compilation, so apply the same admission rule as the F# path.
                foreach (var dll in EnumerateRefDlls(dir).Where(IsManagedAssemblyPath))
                {
                    try { refs.Add(MetadataReference.CreateFromFile(dll)); }
                    catch (Exception) { /* skip unreadable assembly */ }
                }
            }
            if (refs.Count == 0) dir = null;
            _net472Cache = refs;
            _net472Dir = dir;
            sourceDir = dir;
            return refs;
        }
    }

    private static IEnumerable<string> EnumerateRefDlls(string dir)
    {
        foreach (var dll in Directory.EnumerateFiles(dir, "*.dll"))
        {
            yield return dll;
        }
        string facades = Path.Combine(dir, "Facades");
        if (Directory.Exists(facades))
        {
            foreach (var dll in Directory.EnumerateFiles(facades, "*.dll"))
            {
                yield return dll;
            }
        }
    }

    private static string? ProbeNet472Dir()
    {
        // 1. Explicit override.
        if (TryGetExplicitNet472ReferenceDirectory(out string? explicitDirectory))
            return explicitDirectory;

        // 2. Installed targeting pack (present with VS / Build Tools).
        foreach (var programFiles in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                 })
        {
            if (string.IsNullOrEmpty(programFiles)) continue;
            string dir = Path.Combine(programFiles, "Reference Assemblies", "Microsoft", "Framework", ".NETFramework", "v4.7.2");
            if (IsViableNet472ReferenceDirectory(dir)) return dir;
        }

        // 3. NuGet cache (auto-restored by SDK builds targeting net472 without a pack).
        string nuget = Path.Combine(GlobalPackagesRoot(),
            "microsoft.netframework.referenceassemblies.net472");
        if (Directory.Exists(nuget))
        {
            var candidate = Directory.EnumerateDirectories(nuget)
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .Select(d => Path.Combine(d, "build", ".NETFramework", "v4.7.2"))
                .FirstOrDefault(IsViableNet472ReferenceDirectory);
            if (candidate is not null) return candidate;
        }

        // 4. Runtime assemblies (navigation-grade fallback; no facades).
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var fw in new[] { "Framework64", "Framework" })
        {
            string dir = Path.Combine(windir, "Microsoft.NET", fw, "v4.0.30319");
            if (IsViableNet472ReferenceDirectory(dir)) return dir;
        }
        return null;
    }

    /// <summary>Resolves a NuGet package assembly for net472-ish targets from the global cache.</summary>
    public static string? ResolvePackageDll(string packageId, string version)
        => ResolvePackageDll(packageId, version, requireExactVersion: false);

    /// <summary>Resolves only the selected package version. CPM authority must never drift to the
    /// newest cache directory when the restored central version is absent.</summary>
    internal static string? ResolvePackageDllExact(string packageId, string version,
        out bool exactVersionDirectoryExists)
        => ResolvePackageDll(packageId, version, requireExactVersion: true,
            out exactVersionDirectoryExists);

    private static string? ResolvePackageDll(string packageId, string version,
        bool requireExactVersion)
        => ResolvePackageDll(packageId, version, requireExactVersion,
            out _);

    private static string? ResolvePackageDll(string packageId, string version,
        bool requireExactVersion, out bool exactVersionDirectoryExists)
    {
        string? versionDir = PackageVersionDirectory(packageId, version, requireExactVersion,
            out exactVersionDirectoryExists);
        if (versionDir is null) return null;

        string lib = Path.Combine(versionDir, "lib");
        if (!Directory.Exists(lib)) return null;

        foreach (var tfm in new[] { "net472", "net471", "net47", "net462", "net461", "net46", "net45", "netstandard2.0", "net40", "net35", "net20" })
        {
            string dir = Path.Combine(lib, tfm);
            if (!Directory.Exists(dir)) continue;
            var dll = Directory.EnumerateFiles(dir, "*.dll").FirstOrDefault();
            if (dll is not null) return dll;
        }
        return null;
    }

    private static string? PackageVersionDirectory(string packageId, string version,
        bool requireExactVersion, out bool exactVersionDirectoryExists)
    {
        exactVersionDirectoryExists = false;
        string root = Path.Combine(GlobalPackagesRoot(), packageId.ToLowerInvariant());
        if (!Directory.Exists(root)) return null;

        string exactVersionDir = Path.Combine(root, version);
        exactVersionDirectoryExists = Directory.Exists(exactVersionDir);
        return exactVersionDirectoryExists
            ? exactVersionDir
            : requireExactVersion
                ? null
                : Directory.EnumerateDirectories(root)
                    .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    }

    /// <summary>Compile assets that a .NET Core or .NET Standard 2.1 project receives from a package:
    /// every assembly in the nearest compatible ref folder, or in the nearest lib folder when the
    /// package has no compatible ref folder. .NET Framework folders count only when neither has
    /// anything else. An empty folder is a deliberate answer: the framework supplies those
    /// types.</summary>
    internal static IReadOnlyList<string> ResolvePackageCompileAssets(string packageId,
        string version, CSharpFramework framework, bool requireExactVersion,
        out bool exactVersionDirectoryExists)
    {
        string? versionDir = PackageVersionDirectory(packageId, version, requireExactVersion,
            out exactVersionDirectoryExists);
        if (versionDir is null) return [];
        string? nearest = new[] { "ref", "lib" }
            .Select(assetKind => Path.Combine(versionDir, assetKind))
            .Where(Directory.Exists)
            .Select(assetRoot => Directory.EnumerateDirectories(assetRoot)
                .Select(path => (Path: path,
                    Rank: framework.PackageFolderRank(Path.GetFileName(path))))
                .Where(folder => folder.Rank is not null)
                .OrderByDescending(folder => folder.Rank)
                .ThenBy(folder => folder.Path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault())
            .Where(folder => folder.Rank is not null)
            // The sort is stable, so ref stays ahead of lib within each group.
            .OrderBy(folder => folder.Rank <= CSharpFramework.LegacyFallbackRank)
            .Select(folder => folder.Path)
            .FirstOrDefault();
        return nearest is null
            ? []
            : Directory.EnumerateFiles(nearest, "*.dll")
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Compiler references from the reference pack of one framework, plus the shared
    /// frameworks the project adds to it. Null means that a required pack is not installed; that
    /// answer is not cached, because a later restore can download the pack.</summary>
    internal static FrameworkReferenceSet? FrameworkReferences(CSharpFramework framework,
        IReadOnlyList<SharedFramework> sharedFrameworks)
    {
        string key = string.Join('|', sharedFrameworks
            .Select(shared => $"{shared.Pack}/{shared.Profile}").Prepend(framework.Moniker));
        lock (Gate)
        {
            if (FrameworkSetCache.TryGetValue(key, out FrameworkReferenceSet? cached))
                return cached;

            var directories = new List<string>();
            // Packs repeat some facades at different versions; the build keeps the highest.
            var assemblies = new Dictionary<string, FrameworkAssembly>(
                StringComparer.OrdinalIgnoreCase);
            foreach (SharedFramework shared in sharedFrameworks.Prepend(new(NetCoreAppPack)))
            {
                string? directory = framework.IsNetStandard && shared.Pack == NetCoreAppPack
                    ? ProbeNetStandardReferenceDir(framework.Moniker)
                    : SharedFrameworkReferenceDir(shared.Pack, framework.Moniker,
                        includePackageCache: true);
                if (directory is null ||
                    ReferencePack(directory, shared.Profile) is not { Count: > 0 } pack)
                    return null;
                directories.Add(directory);
                foreach (FrameworkAssembly assembly in pack)
                {
                    if (!assemblies.TryGetValue(assembly.Name, out FrameworkAssembly? present) ||
                        assembly.Version > present.Version)
                        assemblies[assembly.Name] = assembly;
                }
            }
            return FrameworkSetCache[key] = new FrameworkReferenceSet(
                assemblies.Values.OrderBy(assembly => assembly.Name,
                    StringComparer.OrdinalIgnoreCase).ToList(),
                directories.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }
    }

    private static IReadOnlyList<FrameworkAssembly> ReferencePack(string directory, string? profile)
    {
        if (ReferencePackCache.TryGetValue((directory, profile),
                out IReadOnlyList<FrameworkAssembly>? cached)) return cached;
        IReadOnlySet<string>? members = profile is null
            ? null
            : ProfileMembers(directory, profile);
        var assemblies = new List<FrameworkAssembly>();
        foreach (string path in EnumerateRefDlls(directory))
        {
            if ((members is null || members.Contains(Path.GetFileName(path))) &&
                TryReadAssemblyIdentity(path, out string name, out Version version))
                assemblies.Add(new(name, version, MetadataReference.CreateFromFile(path)));
        }
        if (assemblies.Count > 0) ReferencePackCache[(directory, profile)] = assemblies;
        return assemblies;
    }

    /// <summary>File names that the pack's own list assigns to the profile. A file without a profile
    /// belongs only to the whole pack.</summary>
    private static IReadOnlySet<string> ProfileMembers(string referenceDirectory, string profile)
    {
        // <pack>/<version>/ref/<framework> beside <pack>/<version>/data/FrameworkList.xml
        string list = Path.Combine(referenceDirectory, "..", "..", "data", "FrameworkList.xml");
        try
        {
            return XDocument.Load(list).Descendants("File")
                .Where(file => (file.Attribute("Profile")?.Value ?? "").Split(';')
                    .Contains(profile, StringComparer.OrdinalIgnoreCase))
                .Select(file => Path.GetFileName(file.Attribute("Path")?.Value ?? ""))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            return new HashSet<string>();
        }
    }

    /// <summary>.NET versions that have a base reference pack, lowest first.</summary>
    internal static IEnumerable<CSharpFramework> InstalledNetCoreFrameworks() =>
        SharedFrameworkPackRoots(NetCoreAppPack, includePackageCache: true)
            .SelectMany(Directory.EnumerateDirectories)
            .Select(path => ParseVersion(Path.GetFileName(path)))
            .Where(version => version is { Major: >= 5 })
            .Select(version => CSharpFramework.NetCore(version!.Major, version.Minor))
            .Distinct()
            .OrderBy(framework => framework.Version);

    internal static bool TryReadAssemblyIdentity(string path, out string name, out Version version)
    {
        name = "";
        version = new Version(0, 0);
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new PEReader(stream);
            if (!reader.HasMetadata) return false;
            MetadataReader metadata = reader.GetMetadataReader();
            if (!metadata.IsAssembly) return false;
            AssemblyDefinition definition = metadata.GetAssemblyDefinition();
            name = metadata.GetString(definition.Name);
            version = definition.Version;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Exact compiler reference paths for the bounded F# semantic targets supported by
    /// Stage 2A. Unlike Roslyn MetadataReference objects, FCS consumes command-line paths.</summary>
    public static IReadOnlyList<string> FrameworkReferencePaths(string targetFramework,
        out string? sourceDir)
    {
        lock (Gate)
        {
            if (FrameworkPathCache.TryGetValue(targetFramework, out var cached))
            {
                sourceDir = cached.Directory;
                return cached.Paths;
            }

            string normalizedTargetFramework = targetFramework.Trim().ToLowerInvariant();
            string? dir = normalizedTargetFramework.Contains('-', StringComparison.Ordinal)
                ? null
                : normalizedTargetFramework.Equals("net472",
                    StringComparison.OrdinalIgnoreCase)
                ? ProbeStrictNet472Dir()
                : normalizedTargetFramework is "netstandard2.0" or "netstandard2.1"
                    ? ProbeNetStandardReferenceDir(normalizedTargetFramework)
                    : ProbeNetCoreReferenceDir(normalizedTargetFramework);
            IReadOnlyList<string> paths = dir is null
                ? []
                : EnumerateRefDlls(dir)
                    .Where(IsManagedAssemblyPath)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            if (paths.Count == 0) dir = null;
            FrameworkPathCache[targetFramework] = (paths, dir);
            sourceDir = dir;
            return paths;
        }
    }

    /// <summary>Resolve the target-compatible asset for the same pinned FSharp.Core package loaded
    /// by CodeNav.FSharp. ProductVersion carries the package version even when the assembly has been
    /// copied to the application output directory.</summary>
    public static string? FSharpCoreReferencePath(string targetFramework, out bool targetAssetExact)
    {
        targetAssetExact = false;
        string runtimePath = Path.Combine(AppContext.BaseDirectory, "FSharp.Core.dll");
        if (!File.Exists(runtimePath)) return null;

        string? productVersion = FileVersionInfo.GetVersionInfo(runtimePath).ProductVersion;
        string packageVersion = (productVersion ?? "")
            .Split(['-', '+'], 2, StringSplitOptions.RemoveEmptyEntries)[0];
        string baseTargetFramework = targetFramework.Split('-', 2)[0].ToLowerInvariant();
        string targetAsset = FSharpCoreTargetAsset(baseTargetFramework);
        if (packageVersion.Length > 0)
        {
            string packagesRoot = GlobalPackagesRoot();
            string candidate = Path.Combine(packagesRoot, "fsharp.core", packageVersion,
                "lib", targetAsset, "FSharp.Core.dll");
            if (File.Exists(candidate))
            {
                targetAssetExact = !baseTargetFramework.StartsWith("netstandard1.",
                    StringComparison.Ordinal);
                return candidate;
            }
        }

        return runtimePath;
    }

    internal static string GlobalPackagesRoot()
    {
        string? configured = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        return GlobalPackagesRootForEnvironment(configured,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    internal static string GlobalPackagesRootForEnvironment(string? configured,
        string userProfile) => string.IsNullOrWhiteSpace(configured)
        ? Path.Combine(userProfile, ".nuget", "packages")
        : configured;

    private static string? ProbeNetCoreReferenceDir(string targetFramework)
    {
        if (targetFramework is not ("net8.0" or "net9.0" or "net10.0")) return null;
        return SharedFrameworkReferenceDir(NetCoreAppPack, targetFramework,
            includePackageCache: false);
    }

    private static string? SharedFrameworkReferenceDir(string pack, string targetFramework,
        bool includePackageCache) =>
        SharedFrameworkPackRoots(pack, includePackageCache)
            .Select(root => Directory.EnumerateDirectories(root)
                .Select(path => (Path: path, Version: ParseVersion(Path.GetFileName(path))))
                .Where(item => item.Version is not null)
                .OrderByDescending(item => item.Version)
                .Select(item => Path.Combine(item.Path, "ref", targetFramework))
                .FirstOrDefault(Directory.Exists))
            .FirstOrDefault(directory => directory is not null);

    /// <summary>The SDK installs targeting packs beside itself and downloads the ones it lacks into
    /// the package cache during restore.</summary>
    private static IEnumerable<string> SharedFrameworkPackRoots(string pack,
        bool includePackageCache)
    {
        IEnumerable<string> roots = DotNetRoots().Select(root => Path.Combine(root, "packs", pack));
        if (includePackageCache)
            roots = roots.Append(Path.Combine(GlobalPackagesRoot(), pack.ToLowerInvariant()));
        return roots.Where(Directory.Exists);
    }

    private static string? ProbeNetStandardReferenceDir(string targetFramework)
    {
        foreach (string root in DotNetRoots())
        {
            string pack = Path.Combine(root, "packs", "NETStandard.Library.Ref");
            if (!Directory.Exists(pack)) continue;
            string? candidate = Directory.EnumerateDirectories(pack)
                .Select(path => (Path: path, Version: ParseVersion(Path.GetFileName(path))))
                .Where(item => item.Version is not null)
                .OrderByDescending(item => item.Version)
                .Select(item => Path.Combine(item.Path, "ref", targetFramework))
                .FirstOrDefault(Directory.Exists);
            if (candidate is not null) return candidate;
        }

        if (!targetFramework.Equals("netstandard2.0", StringComparison.OrdinalIgnoreCase))
            return null;
        string packageRoot = Path.Combine(GlobalPackagesRoot(), "netstandard.library");
        if (!Directory.Exists(packageRoot)) return null;
        return Directory.EnumerateDirectories(packageRoot)
            .Select(path => (Path: path, Version: ParseVersion(Path.GetFileName(path))))
            .Where(item => item.Version is not null)
            .OrderByDescending(item => item.Version)
            .Select(item => Path.Combine(item.Path, "build", "netstandard2.0", "ref"))
            .FirstOrDefault(Directory.Exists);
    }

    private static string FSharpCoreTargetAsset(string baseTargetFramework)
    {
        if (baseTargetFramework.StartsWith("netstandard", StringComparison.Ordinal))
            return baseTargetFramework.Equals("netstandard2.1", StringComparison.Ordinal)
                ? "netstandard2.1"
                : "netstandard2.0";
        if (baseTargetFramework.StartsWith("netcoreapp", StringComparison.Ordinal) &&
            Version.TryParse(baseTargetFramework["netcoreapp".Length..], out Version? core) &&
            core.Major < 3)
            return "netstandard2.0";
        if (baseTargetFramework.StartsWith("net", StringComparison.Ordinal) &&
            !baseTargetFramework[3..].Contains('.'))
            return "netstandard2.0";
        return "netstandard2.1";
    }

    private static string? ProbeStrictNet472Dir()
    {
        if (TryGetExplicitNet472ReferenceDirectory(out string? explicitDirectory))
            return explicitDirectory;

        foreach (string programFiles in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                 })
        {
            if (string.IsNullOrEmpty(programFiles)) continue;
            string candidate = Path.Combine(programFiles, "Reference Assemblies", "Microsoft",
                "Framework", ".NETFramework", "v4.7.2");
            if (IsViableNet472ReferenceDirectory(candidate)) return candidate;
        }

        string packageRoot = Path.Combine(GlobalPackagesRoot(),
            "microsoft.netframework.referenceassemblies.net472");
        if (!Directory.Exists(packageRoot)) return null;
        return Directory.EnumerateDirectories(packageRoot)
            .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path => Path.Combine(path, "build", ".NETFramework", "v4.7.2"))
            .FirstOrDefault(IsViableNet472ReferenceDirectory);
    }

    private static Version? ParseVersion(string value) =>
        Version.TryParse(value.Split('-', 2)[0], out Version? version) ? version : null;

    private static bool TryGetExplicitNet472ReferenceDirectory(out string? directory)
    {
        string? configured = Environment.GetEnvironmentVariable("CODENAV_NET472_REFS");
        if (string.IsNullOrWhiteSpace(configured))
        {
            directory = null;
            return false;
        }
        directory = Directory.Exists(configured) &&
                    IsViableNet472ReferenceDirectory(configured)
            ? Path.GetFullPath(configured)
            : null;
        return true;
    }

    internal static bool IsViableNet472ReferenceDirectory(string directory)
    {
        if (!Directory.Exists(directory)) return false;

        foreach ((string fileName, string assemblyName) in RequiredNet472References)
        {
            string path = Path.Combine(directory, fileName);
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new PEReader(stream);
                if (!reader.HasMetadata) return false;
                MetadataReader metadata = reader.GetMetadataReader();
                if (!metadata.IsAssembly) return false;
                string actualName = metadata.GetString(metadata.GetAssemblyDefinition().Name);
                if (!actualName.Equals(assemblyName, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    internal static void ResetCachesForTests()
    {
        lock (Gate)
        {
            _net472Cache = null;
            _net472Dir = null;
            FrameworkPathCache.Clear();
            ReferencePackCache.Clear();
            FrameworkSetCache.Clear();
        }
    }

    internal static bool IsManagedAssemblyPath(string path) =>
        TryReadAssemblyIdentity(path, out _, out _);

    private static IEnumerable<string> DotNetRoots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? root in new[]
                 {
                     Environment.GetEnvironmentVariable("DOTNET_ROOT"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"),
                     Path.GetDirectoryName(Environment.ProcessPath),
                 })
        {
            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root) && seen.Add(root))
                yield return root;
        }
    }
}
