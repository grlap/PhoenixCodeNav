using System.Text.Json;
using CodeNav.Core.Indexing;
using CodeNav.Core.Semantic;
using CodeNav.Mcp;
using Microsoft.CodeAnalysis;

namespace CodeNav.Tests;

/// <summary>
/// Proves that C# semantic results are bound against inputs matching each project's own target
/// framework, and that a mismatch is never presented as compiler-exact.
/// </summary>
public sealed class CSharpTargetFrameworkBindingTests
{
    private const string StringOverload = "M:Lib.Parser.Parse(System.String)";
    private const string SpanOverload = "M:Lib.Parser.Parse(System.ReadOnlySpan{System.Byte})";
    private const string ArrayOverload = "M:Lib.Parser.Parse(System.Byte[])";
    private const string ListOverload =
        "M:Lib.Collector.Take(System.Collections.Generic.List{System.Int32})";
    private const string DictionaryOverload =
        "M:Lib.Collector.Take(System.Collections.Generic.Dictionary{System.String,System.Int32})";

    [Theory]
    [InlineData(StringOverload, "Parser.Parse(\"text\")")]
    [InlineData(SpanOverload, "Parser.Parse(bytes.AsSpan())")]
    public void ModernFrameworkOverloadsKeepTheirOwnCallSites(string documentationId, string callSite)
    {
        WithWorkspace("net10.0", implicitUsings: false, SpanLibrary, SpanConsumer, tools =>
        {
            JsonElement result = ExactReferences(tools, documentationId);
            AssertSingleExactReference(result, documentationId, callSite);
        });
    }

    [Theory]
    [InlineData(ListOverload, "new List<int>")]
    [InlineData(DictionaryOverload, "new Dictionary<string, int>")]
    public void ImplicitUsingsSupplyTheTypesThatSelectAnOverload(
        string documentationId, string callSite)
    {
        WithWorkspace("net10.0", implicitUsings: true, CollectionLibrary, CollectionConsumer, tools =>
        {
            JsonElement result = ExactReferences(tools, documentationId);
            AssertSingleExactReference(result, documentationId, callSite);
        });
    }

    [Fact]
    public void Net472ProjectsKeepNet472ReferenceAssemblies()
    {
        WithWorkspace("net472", implicitUsings: false, ArrayLibrary, ArrayConsumer, tools =>
        {
            JsonElement result = ExactReferences(tools, ArrayOverload);
            AssertSingleExactReference(result, ArrayOverload, "Parser.Parse(bytes)");
            Assert.True(UsesNet472(result));
        });
    }

    [Theory]
    [InlineData("netcoreapp3.1")]
    [InlineData("$(UnresolvedFramework)")]
    public void UnprovenTargetFrameworkIsNeverReportedAsExact(string targetFramework)
    {
        WithWorkspace(targetFramework, implicitUsings: false, SpanLibrary, SpanConsumer, tools =>
        {
            JsonElement result = SemanticRetry.ParseWithRetry(
                () => tools.References(name: "Parse", timeoutMs: 60000),
                json => json.TryGetProperty("totalReferences", out _),
                "references completes for a project whose framework cannot be modelled");
            Assert.Equal("indexed",
                result.GetProperty("meta").GetProperty("confidence").GetString());
            Assert.True(result.GetProperty("partial").GetBoolean());
            Assert.Contains("project_model_unproven",
                result.GetProperty("partialReason").GetString(), StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("net472;net10.0")]
    [InlineData("$(UnresolvedFramework);netstandard2.0")]
    public void ProjectsThatStillBuildForNetFrameworkStayExactOnNet472(string targetFrameworks)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", MultiTargetProject(targetFrameworks)),
            ("Lib/Library.cs", ArrayLibrary),
            ("App/App.csproj", MultiTargetProject(targetFrameworks, ReferenceTo("Lib"))),
            ("App/Consumer.cs", ArrayConsumer),
        ], tools =>
        {
            JsonElement result = ExactReferences(tools, ArrayOverload);
            AssertSingleExactReference(result, ArrayOverload, "Parser.Parse(bytes)");
            Assert.True(UsesNet472(result));
        });
    }

    [Fact]
    public void SupersededFrameworkDoesNotSelectTheReferences()
    {
        WithFiles(
        [
            ("Directory.Build.props",
                "<Project><PropertyGroup><TargetFramework>net472</TargetFramework></PropertyGroup></Project>"),
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Library.cs", SpanLibrary),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib")).Replace(
                "<TargetFramework>",
                "<TargetFrameworks>net472;net10.0</TargetFrameworks><TargetFramework>")),
            ("App/Consumer.cs", SpanConsumer),
        ], tools =>
        {
            JsonElement result = ExactReferences(tools, SpanOverload);
            AssertSingleExactReference(result, SpanOverload, "Parser.Parse(bytes.AsSpan())");
            Assert.False(UsesNet472(result));
        });
    }

    [Theory]
    [InlineData("net10.0", "net472", "target_framework_unresolved")]
    [InlineData("net472", "net10.0", "target_framework_unresolved")]
    [InlineData("net472", "netstandard2.0", null)]
    public void UndecidedFrameworkIsUnprovenUnlessEveryChoiceUsesTheSameReferences(
        string targetFramework, string alternative, string? cause)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project(targetFramework,
                $"<TargetFramework Condition=\"'$(Alternative)' == 'true'\">{alternative}</TargetFramework>",
                "")),
            ("Lib/Library.cs", ArrayLibrary),
        ], tools =>
        {
            if (cause is null) ExactReferences(tools, ArrayOverload);
            else AssertUnproven(References(tools, "Parse"), "Lib", cause);
        });
    }

    [Theory]
    [InlineData("<PropertyGroup><ImplicitUsings Condition=\"'$(Modern)' == 'true'\">enable</ImplicitUsings></PropertyGroup>",
        false)]
    [InlineData("<ItemGroup><Using Include=\"System.Text\" Condition=\"'$(Modern)' == 'true'\" /></ItemGroup>",
        false)]
    // Without implicit usings, the desktop switches have no effect on the source files.
    [InlineData("<PropertyGroup><UseWPF Condition=\"'$(Modern)' == 'true'\">true</UseWPF></PropertyGroup>",
        true)]
    // Only a declaration in the evaluated files counts here; design.md states this limit.
    [InlineData("<Import Project=\"shared.props\" />", true)]
    // The build of this machine decides the condition, so nothing is open.
    [InlineData("<ItemGroup><Using Include=\"System.Text\" Condition=\"'$(OS)' == 'Windows_NT'\" /></ItemGroup>",
        true)]
    public void UndecidedUsingsWeakenProjectsThatUseNet472References(string declaration, bool exact)
    {
        foreach (string targetFramework in new[] { "netstandard2.0", "net472" })
        {
            WithFiles(
            [
                ("Lib/Lib.csproj", Project(targetFramework, "", declaration)),
                ("Lib/Library.cs", ArrayLibrary),
            ], tools =>
            {
                if (exact) ExactReferences(tools, ArrayOverload);
                else AssertUnproven(References(tools, "Parse"), "Lib", "global_usings_unresolved");
            });
        }
    }

    [Fact]
    public void LegacyFileKeepsItsNetCompanionOnNetFramework()
    {
        WithFiles(
        [
            // The companion sorts first, so it is the file that the loader reads.
            ("Lib/Lib.Net.csproj", Project("net10.0", "<AssemblyName>Lib</AssemblyName>", "")),
            ("Lib/Lib.csproj", """
                <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
                  <PropertyGroup>
                    <AssemblyName>Lib</AssemblyName>
                    <TargetFrameworkVersion>v4.7.2</TargetFrameworkVersion>
                  </PropertyGroup>
                  <ItemGroup><Compile Include="Library.cs" /></ItemGroup>
                </Project>
                """),
            ("Lib/Library.cs", ArrayLibrary),
        ], tools =>
        {
            JsonElement result = ExactReferences(tools, ArrayOverload);
            Assert.Equal(0, result.GetProperty("totalReferences").GetInt32());
            Assert.Equal("exact", Confidence(result));
            Assert.True(UsesNet472(result));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConsumersOnDifferentFrameworksBindTheSameLibrary(bool loadConsumerFirst)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("netstandard2.0", "", "")),
            ("Lib/Library.cs", ArrayLibrary),
            ("Modern/Modern.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("Modern/Consumer.cs", ArrayConsumer),
            ("Desktop/Desktop.csproj", Project("net472", "", ReferenceTo("Lib"))),
            ("Desktop/Consumer.cs", ArrayConsumer),
        ], tools =>
        {
            if (loadConsumerFirst)
            {
                JsonElement callees = SemanticRetry.ParseExactWithRetry(() => tools.Callees(
                    path: "Modern/Consumer.cs", line: 6, timeoutMs: 60000));
                Assert.Contains("Parse", callees.GetRawText(), StringComparison.Ordinal);
            }
            JsonElement result = ExactReferences(tools, ArrayOverload);
            Assert.Equal(2, result.GetProperty("totalReferences").GetInt32());
            Assert.Equal("exact", Confidence(result));
            Assert.Equal(2, result.GetProperty("coverage").GetProperty("frameworkRefsSources")
                .GetArrayLength());
            Assert.True(UsesNet472(result));
        });
    }

    [Fact]
    public void ConsumerOfALibraryBuiltOnlyForAHigherFrameworkIsUnproven()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Library.cs", ArrayLibrary),
            ("App/App.csproj", Project("net472", "", ReferenceTo("Lib"))),
            ("App/Consumer.cs", ArrayConsumer),
        ], tools => AssertUnproven(References(tools, "Parse"), "App",
            "dependency_target_framework_incompatible"));
    }

    [Fact]
    public async Task UnprovenDependencyWeakensAnswersAboutItsConsumers()
    {
        // The argument type selects the overload, and only the project that declares it is unproven.
        (string Path, string Content)[] files =
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Library.cs", ArrayLibrary),
            ("Producer/Producer.csproj",
                Project("$(UnresolvedFramework)", "", ReferenceTo("Lib"))),
            ("Producer/Source.cs", """
                namespace Producer
                {
                    public static class Source
                    {
                        public static byte[] Value() { return new byte[Lib.Parser.Parse("text")]; }
                    }
                }
                """),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib") + ReferenceTo("Producer"))),
            ("App/Consumer.cs", """
                namespace App
                {
                    public class Consumer
                    {
                        public int Run() { return Lib.Parser.Parse(Producer.Source.Value()); }
                    }
                }
                """),
            ("Top/Top.csproj", Project("net10.0", "", ReferenceTo("App"))),
            ("Top/Program.cs", "namespace Top { public class Program : App.Consumer { } }"),
        ];
        WithFiles(files, tools =>
        {
            JsonElement result = References(tools, "Parse");
            Assert.Equal("indexed", Confidence(result));
            Assert.Equal(["dependency_inputs_unproven:App", "target_framework_unresolved:Producer"],
                result.GetProperty("coverage").GetProperty("unprovenCompilerInputs")
                    .EnumerateArray().Select(group => group.GetProperty("cause").GetString() + ":" +
                        string.Join(',', group.GetProperty("projects").EnumerateArray())));
        });
        await WithWorkspaceAsync(files, async (root, dbPath) =>
        {
            using var workspace = new SemanticWorkspace(root, dbPath,
                enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                ["Lib", "Producer", "App", "Top"], CancellationToken.None);
            Assert.Equal(["App", "Producer", "Top"], lease.Coverage.UnprovenCompilerInputs!.Keys
                .Order(StringComparer.Ordinal));
            Assert.Equal("dependency_inputs_unproven",
                lease.Coverage.UnprovenCompilerInputs["Top"]);
        });
    }

    [Fact]
    public void UnprovenProjectOutsideTheSearchDoesNotWeakenIt()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Library.cs", SpanLibrary),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib"))),
            ("App/Consumer.cs", SpanConsumer),
            ("Other/Other.csproj", Project("$(UnresolvedFramework)", "", ReferenceTo("Lib"))),
            ("Other/Unrelated.cs", "namespace Other { public class Unrelated { } }"),
        ], tools => AssertSingleExactReference(ExactReferences(tools, SpanOverload),
            SpanOverload, "Parser.Parse(bytes.AsSpan())"));
    }

    [Theory]
    [InlineData("M:Lib.Owner.Nested.Hidden", true)]
    [InlineData("M:Lib.Owner.IHidden.Hidden", true)]
    [InlineData("M:Lib.Owner.Nested.Shared", false)]
    [InlineData("M:Lib.Owner.IDefault.Lib#IShared#Shared", false)]
    public void UnprovenProjectWeakensOnlyMembersThatItCanReach(string documentationId, bool exact)
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Library.cs", """
                namespace Lib;
                public interface IShared { void Shared(); }
                public class Owner
                {
                    private interface IHidden { void Hidden(); }
                    private interface IDefault : IShared { void IShared.Shared() { } }
                    private class Nested : IHidden, IShared
                    {
                        public void Hidden() { }
                        public void Shared() { }
                    }
                    public static IShared Create()
                    {
                        var nested = new Nested();
                        nested.Hidden();
                        nested.Shared();
                        return nested;
                    }
                }
                """),
            ("App/App.csproj", Project("$(UnresolvedFramework)", "", ReferenceTo("Lib"))),
            ("App/Consumer.cs", """
                namespace App;
                public class Consumer
                {
                    // The qualified name makes this project a candidate for the explicit
                    // implementation, whose own name is Lib.IShared.Shared.
                    public string Name => nameof(Lib.IShared.Shared);
                    public void Hidden() => Lib.Owner.Create().Shared();
                }
                """),
        ], tools =>
        {
            if (exact)
            {
                ExactReferences(tools, documentationId);
                return;
            }
            JsonElement result = SemanticRetry.ParseWithRetry(
                () => tools.References(documentationCommentId: documentationId, timeoutMs: 60000),
                json => json.TryGetProperty("totalReferences", out _),
                $"references of {documentationId}");
            AssertUnproven(result, "App", "target_framework_unresolved");
        });
    }

    [Fact]
    public void MissingDocumentationIdIsNotProofOfAbsenceWhenItsOwnerIsUnproven()
    {
        WithWorkspace("$(UnresolvedFramework)", implicitUsings: false, SpanLibrary, SpanConsumer,
            tools =>
        {
            JsonElement result = SemanticRetry.ParseWithRetry(
                () => tools.References(documentationCommentId: SpanOverload, timeoutMs: 60000),
                json => json.TryGetProperty("error", out JsonElement error) &&
                        error.GetString() == "symbol_not_found",
                "the span overload cannot be resolved without its framework");
            Assert.Equal("indexed", Confidence(result));
            Assert.True(result.GetProperty("partial").GetBoolean());
            Assert.Equal("project_model_unproven", result.GetProperty("partialReason").GetString());
            JsonElement cause = Assert.Single(result.GetProperty("documentationIdCoverage")
                .GetProperty("unprovenCompilerInputs").EnumerateArray());
            Assert.Equal("target_framework_unresolved", cause.GetProperty("cause").GetString());
        });
    }

    [Fact]
    public void LanguageVersionSelectsTheOverloadThatTheProjectCompilerSelects()
    {
        // C# 14 lets an array receiver bind to a span extension; C# 13 does not.
        AssertBinds("", "M:Lib.Extensions.Count(System.ReadOnlySpan{System.Int32})");
        AssertBinds("<LangVersion>13</LangVersion>",
            "M:Lib.Extensions.Count(System.Collections.Generic.IEnumerable{System.Int32})");

        static void AssertBinds(string properties, string documentationId) => WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", properties, "")),
            ("Lib/Library.cs", """
                using System;
                using System.Collections.Generic;
                namespace Lib;
                public static class Extensions
                {
                    public static int Count(this IEnumerable<int> items) => 1;
                    public static int Count(this ReadOnlySpan<int> items) => 2;
                }
                public static class Caller
                {
                    public static int Run(int[] values) => values.Count();
                }
                """),
        ], tools => AssertSingleExactReference(ExactReferences(tools, documentationId),
            documentationId, "values.Count()"));
    }

    [Fact]
    public void DirectoryBuildPropsSupplyFrameworkAndImplicitUsings()
    {
        WithFiles(
        [
            ("Directory.Build.props", """
                <Project>
                  <PropertyGroup>
                    <SharedFramework>net10.0</SharedFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """),
            ("Lib/Lib.csproj", Project("$(SharedFramework)", "", "")),
            ("Lib/Library.cs", CollectionLibrary),
            ("App/App.csproj", Project("$(SharedFramework)", "", ReferenceTo("Lib"))),
            ("App/Consumer.cs", CollectionConsumer),
        ], tools => AssertSingleExactReference(ExactReferences(tools, DictionaryOverload),
            DictionaryOverload, "new Dictionary<string, int>"));
    }

    [Fact]
    public void UnfollowedImportLeavesImplicitUsingsUnproven()
    {
        WithFiles(
        [
            ("Directory.Build.props",
                "<Project><Import Project=\"build/common.props\" /></Project>"),
            ("build/common.props",
                "<Project><PropertyGroup><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"),
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Library.cs", CollectionLibrary),
        ], tools =>
            AssertUnproven(References(tools, "Take"), "Lib", "project_import_unevaluated"));
    }

    [Fact]
    public void StaticGlobalUsingBindsItsMembersWithoutReportingTheGeneratedFile()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Library.cs", ArrayLibrary),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib") +
                "<ItemGroup><Using Include=\"Lib.Parser\" Static=\"true\" /></ItemGroup>")),
            ("App/Consumer.cs", """
                namespace App;
                public static class Consumer
                {
                    public static int FromBytes(byte[] bytes) => Parse(bytes);
                }
                """),
        ], tools =>
        {
            AssertSingleExactReference(ExactReferences(tools, ArrayOverload), ArrayOverload,
                "Parse(bytes)");
            JsonElement type = ExactReferences(tools, "T:Lib.Parser");
            Assert.Equal(0, type.GetProperty("totalReferences").GetInt32());
            Assert.Equal("exact", Confidence(type));
        });
    }

    [Fact]
    public void WebSdkSuppliesAspNetCoreTypesAndNamespaces()
    {
        WithFiles(
        [
            ("Site/Site.csproj", Project("net10.0", "<ImplicitUsings>enable</ImplicitUsings>", "")
                .Replace("Microsoft.NET.Sdk", "Microsoft.NET.Sdk.Web")),
            ("Site/Handlers.cs", """
                namespace Site;
                public static class Handlers
                {
                    public static void Handle(HttpContext context) { }
                    public static void Handle(ILogger logger) { }
                    public static void FromContext(HttpContext context) => Handle(context);
                    public static void FromLogger(ILogger logger) => Handle(logger);
                }
                """),
        ], tools =>
        {
            const string overload =
                "M:Site.Handlers.Handle(Microsoft.AspNetCore.Http.HttpContext)";
            AssertSingleExactReference(ExactReferences(tools, overload), overload,
                "Handle(context)");
        });
    }

    [Fact]
    public void FrameworkReferenceItemSuppliesTheSharedFrameworkToItsConsumersOnlyWhenTheyAlsoHaveIt()
    {
        const string aspNetCore =
            "<ItemGroup><FrameworkReference Include=\"Microsoft.AspNetCore.App\" /></ItemGroup>";
        const string overload = "M:Lib.Handlers.Handle(Microsoft.AspNetCore.Http.HttpContext)";
        foreach (bool consumerHasIt in new[] { true, false })
        {
            WithFiles(
            [
                ("Lib/Lib.csproj", Project("net10.0", "", aspNetCore)),
                ("Lib/Handlers.cs", """
                    using Microsoft.AspNetCore.Http;
                    namespace Lib;
                    public static class Handlers
                    {
                        public static void Handle(HttpContext context) { }
                        public static void Handle(string text) { }
                    }
                    """),
                ("App/App.csproj", Project("net10.0", "",
                    ReferenceTo("Lib") + (consumerHasIt ? aspNetCore : ""))),
                ("App/Consumer.cs", """
                    namespace App;
                    public class Consumer
                    {
                        public void Run(Microsoft.AspNetCore.Http.HttpContext context) =>
                            Lib.Handlers.Handle(context);
                    }
                    """),
            ], tools =>
            {
                if (consumerHasIt)
                    AssertSingleExactReference(ExactReferences(tools, overload), overload,
                        "Handle(context)");
                else
                    AssertUnproven(References(tools, "Handle"), "App",
                        "framework_reference_unresolved");
            });
        }
    }

    [Theory]
    [InlineData("<UseWPF>true</UseWPF>", "PresentationFramework")]
    [InlineData("<UseWindowsForms>true</UseWindowsForms>", "System.Windows.Forms")]
    [InlineData("<UseWPF>true</UseWPF><UseWindowsForms>true</UseWindowsForms>",
        "PresentationFramework;System.Windows.Forms;WindowsFormsIntegration")]
    public async Task DesktopSwitchesSelectOnlyTheirPartOfTheWindowsDesktopPack(
        string switches, string expected)
    {
        if (!OperatingSystem.IsWindows()) return; // Only Windows SDKs carry the desktop pack.
        await WithWorkspaceAsync(
        [
            ("Lib/Lib.csproj", Project("net10.0-windows", switches, "")),
            ("Lib/Library.cs", ArrayLibrary),
        ], async (root, dbPath) =>
        {
            using var workspace = new SemanticWorkspace(root, dbPath,
                enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(["Lib"],
                CancellationToken.None);
            Assert.Null(lease.Coverage.UnprovenCompilerInputs);
            Assert.Equal(expected.Split(';'), Assert.Single(lease.Solution.Projects)
                .MetadataReferences.OfType<PortableExecutableReference>()
                .Select(reference => Path.GetFileNameWithoutExtension(reference.FilePath)!)
                .Where(name => name is "PresentationFramework" or "System.Windows.Forms" or
                    "WindowsFormsIntegration")
                .Order(StringComparer.Ordinal));
        });
    }

    [Fact]
    public void DesktopProjectWithTheWholePackConsumesALibraryThatUsesAPartOfIt()
    {
        if (!OperatingSystem.IsWindows()) return; // Only Windows SDKs carry the desktop pack.
        const string wpf = "<UseWPF>true</UseWPF>";
        const string windowsForms = "<UseWindowsForms>true</UseWindowsForms>";
        foreach (string consumerSwitches in new[] { wpf + windowsForms, windowsForms })
        {
            WithFiles(
            [
                ("Lib/Lib.csproj", Project("net10.0-windows", wpf, "")),
                ("Lib/Library.cs", ArrayLibrary),
                ("App/App.csproj",
                    Project("net10.0-windows", consumerSwitches, ReferenceTo("Lib"))),
                ("App/Consumer.cs", ArrayConsumer),
            ], tools =>
            {
                if (consumerSwitches == windowsForms)
                    AssertUnproven(References(tools, "Parse"), "App",
                        "framework_reference_unresolved");
                else
                    AssertSingleExactReference(ExactReferences(tools, ArrayOverload),
                        ArrayOverload, "Parser.Parse(bytes)");
            });
        }
    }

    [Theory]
    [InlineData("net10.0", "net10.0-windows7.0;net10.0;net8.0", "net10.0")]
    [InlineData("net10.0-windows7.0", "net10.0;net10.0-windows10.0.19041.0;net10.0-windows7.0",
        "net10.0-windows7.0")]
    [InlineData("net10.0-windows7.0", "net9.0-windows7.0;net10.0;net10.0-windows10.0.19041.0",
        "net10.0")]
    [InlineData("net10.0", "net11.0;netstandard2.1;netcoreapp3.1", "netcoreapp3.1")]
    [InlineData("net10.0", "net472;net4.5;net40", "net4.5")]
    [InlineData("net10.0", "net99999999999999999999;net45", "net45")]
    [InlineData("net10.0", "monoandroid10;net11.0;net99999999999999999999", null)]
    [InlineData("netstandard2.1", "net10.0;netcoreapp3.1;netstandard2.0;net461", "netstandard2.0")]
    public void PackageFoldersAreChosenByFrameworkAndWindowsVersion(
        string targetFramework, string folders, string? expected)
    {
        CSharpFramework framework = targetFramework switch
        {
            "netstandard2.1" => CSharpFramework.NetStandard21,
            "net10.0" => CSharpFramework.NetCore(10, 0),
            _ => CSharpFramework.NetCore(10, 0, new Version(7, 0)),
        };
        Assert.Equal(expected, folders.Split(';')
            .Where(folder => framework.PackageFolderRank(folder) is not null)
            .MaxBy(framework.PackageFolderRank));
    }

    [Theory]
    [InlineData("net10.0-windows", "TargetPlatformIdentifier=Windows;TargetPlatformVersion=10.0.19041.0", "",
        "target_framework_unsupported")]
    // The identifier alone turns a portable target into net10.0-windows7.0.
    [InlineData("net10.0", "TargetPlatformIdentifier=Windows", "", "target_framework_unsupported")]
    // The SDK reads this file after it derives the platform, so the version alone counts there.
    [InlineData("net10.0-windows", "", "TargetPlatformVersion=10.0.19041.0",
        "target_framework_unsupported")]
    [InlineData("net10.0-windows", "TargetPlatformVersion=$(WindowsSdk)", "",
        "target_framework_unresolved")]
    [InlineData("net10.0", "TargetFrameworkIdentifier=.NETStandard;TargetFrameworkVersion=v2.1", "",
        "target_framework_unsupported")]
    [InlineData("", "TargetFrameworkIdentifier=.NETCoreApp;TargetFrameworkVersion=v10.0", "",
        "target_framework_unsupported")]
    [InlineData("", "TargetFrameworkIdentifier=.NETFramework;TargetFrameworkVersion=v4.7.2", "", null)]
    [InlineData("net10.0", "DisableImplicitFrameworkReferences=true", "",
        "framework_reference_unresolved")]
    public void TargetThatOtherPropertiesReplaceIsUnproven(string targetFramework,
        string properties, string targetsProperties, string? cause)
    {
        static string Xml(string assignments) => string.Concat(assignments
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(assignment => assignment.Split('=', 2))
            .Select(pair => $"<{pair[0]}>{pair[1]}</{pair[0]}>"));
        WithFiles(
        [
            ("Directory.Build.targets",
                $"<Project><PropertyGroup>{Xml(targetsProperties)}</PropertyGroup></Project>"),
            ("Lib/Lib.csproj", Project(targetFramework, Xml(properties), "")),
            ("Lib/Library.cs", ArrayLibrary),
        ], tools =>
        {
            if (cause is null) ExactReferences(tools, ArrayOverload);
            else AssertUnproven(References(tools, "Parse"), "Lib", cause);
        });
    }

    [Fact]
    public async Task UnprovenCausesReachEveryConsumerOfAWideAndDeepGraph()
    {
        // Every layer uses the whole layer below it, so the graph has far more paths than projects.
        const int layers = 8, width = 4;
        var files = new List<(string Path, string Content)>();
        for (int layer = 0; layer < layers; layer++)
        {
            for (int item = 0; item < width; item++)
            {
                string name = $"L{layer}N{item}";
                string references = layer == 0 ? "" : string.Concat(Enumerable.Range(0, width)
                    .Select(below => ReferenceTo($"L{layer - 1}N{below}")));
                string framework = layer == 3 && item == 0 ? "$(UnresolvedFramework)" : "net10.0";
                files.Add(($"{name}/{name}.csproj", Project(framework, "", references)));
                files.Add(($"{name}/{name}.cs", $"namespace {name} {{ public class Marker {{ }} }}"));
            }
        }
        await WithWorkspaceAsync([.. files], async (root, dbPath) =>
        {
            using var workspace = new SemanticWorkspace(root, dbPath,
                enableRoslynPersistence: false);
            using SemanticSolutionLease lease = await workspace.EnsureLoadedAsync(
                files.Select(file => file.Path.Split('/')[0]).Distinct().ToArray(),
                CancellationToken.None);
            IReadOnlyDictionary<string, string> causes = lease.Coverage.UnprovenCompilerInputs!;
            Assert.Equal("target_framework_unresolved", causes["L3N0"]);
            Assert.Equal(1 + (layers - 4) * width, causes.Count);
            Assert.All(causes.Where(pair => pair.Key != "L3N0"),
                pair => Assert.Equal("dependency_inputs_unproven", pair.Value));
        });
    }

    [Fact]
    public void DefinitionByPositionNamesTheCauseOfAnUnprovenModel()
    {
        WithFiles(
        [
            ("Lib/Lib.csproj", Project("$(UnresolvedFramework)", "", "")),
            ("Lib/Library.cs", ArrayLibrary),
        ], tools => AssertUnproven(SemanticRetry.ParseWithRetry(
            () => tools.Definition(path: "Lib/Library.cs", line: 5, mode: "semantic",
                timeoutMs: 60000),
            json => json.TryGetProperty("declarations", out _), "definition by position"),
            "Lib", "target_framework_unresolved"));
    }

    [Fact]
    public async Task ChangingTheTargetFrameworkReloadsTheResidentProjectOnce()
    {
        await WithWorkspaceAsync(
        [
            ("Lib/Lib.csproj", Project("net472", "", "")),
            ("Lib/Library.cs", ArrayLibrary),
        ], async (root, dbPath) =>
        {
            using var workspace = new SemanticWorkspace(root, dbPath,
                enableRoslynPersistence: false);
            using (SemanticSolutionLease before = await workspace.EnsureLoadedAsync(["Lib"],
                       CancellationToken.None))
                Assert.True(IsNet472Directory(before.Coverage.FrameworkRefsSource!));

            Write(root, "Lib/Lib.csproj", Project("net10.0", "", ""));
            using (var store = new IndexStore(dbPath, createNew: false))
                DeltaRefresher.Refresh(store, root, ["Lib/Lib.csproj"]);

            var changed = new SemanticWorkspace.LoadStatsBox();
            using (SemanticSolutionLease after = await workspace.EnsureLoadedAsync(["Lib"],
                       CancellationToken.None, statsBox: changed))
            {
                Assert.Equal(1, changed.Stats!.Reloaded);
                Assert.EndsWith("net10.0", after.Coverage.FrameworkRefsSource,
                    StringComparison.Ordinal);
                Assert.Null(after.Coverage.UnprovenCompilerInputs);
            }

            var unchanged = new SemanticWorkspace.LoadStatsBox();
            using SemanticSolutionLease again = await workspace.EnsureLoadedAsync(["Lib"],
                CancellationToken.None, statsBox: unchanged);
            Assert.Equal(0, unchanged.Stats!.Reloaded);
            Assert.Equal(0, unchanged.Stats.CommittedProjects);
        });
    }

    [Fact]
    public async Task FrameworkAssemblySuppliedAgainByAReferenceIsUsedOnceAfterRewiring()
    {
        Assert.NotNull(ReferenceAssemblyLocator.FrameworkReferences(
            CSharpFramework.NetCore(10, 0), []));
        string frameworkCollections = Path.Combine(ReferenceAssemblyLocator.FrameworkReferences(
            CSharpFramework.NetCore(10, 0), [])!.Directories[0], "System.Collections.dll");
        await WithWorkspaceAsync(
        [
            ("Lib/Lib.csproj", Project("net10.0", "", "")),
            ("Lib/Library.cs", "namespace Lib { public class Marker { } }"),
            ("App/App.csproj", Project("net10.0", "", ReferenceTo("Lib") + """
                <ItemGroup>
                  <Reference Include="System.Collections">
                    <HintPath>../packages/System.Collections.dll</HintPath>
                  </Reference>
                </ItemGroup>
                """)),
            ("App/Consumer.cs", """
                using System.Collections.Generic;
                namespace App;
                public class Consumer
                {
                    public List<Lib.Marker> Items = new List<Lib.Marker>();
                }
                """),
        ], async (root, dbPath) =>
        {
            Directory.CreateDirectory(Path.Combine(root, "packages"));
            File.Copy(frameworkCollections,
                Path.Combine(root, "packages", "System.Collections.dll"));
            using var workspace = new SemanticWorkspace(root, dbPath,
                enableRoslynPersistence: false);
            using (SemanticSolutionLease alone = await workspace.EnsureLoadedAsync(["App"],
                       CancellationToken.None))
                Assert.Equal(1, SuppliersOfList(alone));
            // Loading the dependency later replaces the references of the resident consumer.
            using SemanticSolutionLease rewired = await workspace.EnsureLoadedAsync(["App", "Lib"],
                CancellationToken.None);
            Project app = rewired.Solution.Projects.Single(project => project.Name == "App");
            Assert.Single(app.ProjectReferences);
            Assert.Equal(1, SuppliersOfList(rewired));
            Compilation compilation = (await app.GetCompilationAsync())!;
            Assert.Empty(compilation.GetDiagnostics().Where(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error));
        });

        static int SuppliersOfList(SemanticSolutionLease lease) => lease.Solution.Projects
            .Single(project => project.Name == "App").MetadataReferences
            .OfType<PortableExecutableReference>()
            .Count(reference => Path.GetFileName(reference.FilePath) == "System.Collections.dll");
    }

    private static JsonElement ExactReferences(NavigationTools tools, string documentationId) =>
        SemanticRetry.ParseExactWithRetry(() =>
            tools.References(documentationCommentId: documentationId, timeoutMs: 60000));

    private static JsonElement References(NavigationTools tools, string name) =>
        SemanticRetry.ParseWithRetry(
            () => tools.References(name: name, timeoutMs: 60000),
            json => json.TryGetProperty("totalReferences", out _), $"references of {name}");

    private static void AssertUnproven(JsonElement result, string project, string cause)
    {
        Assert.Equal("indexed", Confidence(result));
        Assert.True(result.GetProperty("partial").GetBoolean());
        Assert.Contains("project_model_unproven",
            result.GetProperty("partialReason").GetString(), StringComparison.Ordinal);
        JsonElement group = Assert.Single(result.GetProperty("coverage")
            .GetProperty("unprovenCompilerInputs").EnumerateArray());
        Assert.Equal(cause, group.GetProperty("cause").GetString());
        Assert.Equal(project, Assert.Single(group.GetProperty("projects").EnumerateArray())
            .GetString());
    }

    private static string? Confidence(JsonElement result) =>
        result.GetProperty("meta").GetProperty("confidence").GetString();

    private static bool UsesNet472(JsonElement result) => IsNet472Directory(
        result.GetProperty("coverage").GetProperty("frameworkRefsSource").GetString()!);

    // Modern packs repeat the .NET Framework assembly names, but only the .NET Framework
    // directories are named after a version such as v4.7.2.
    private static bool IsNet472Directory(string directory) =>
        ReferenceAssemblyLocator.IsViableNet472ReferenceDirectory(directory) &&
        Path.GetFileName(directory).StartsWith('v');

    private static void AssertSingleExactReference(
        JsonElement result, string documentationId, string callSite)
    {
        Assert.Equal(documentationId, result.GetProperty("symbol")
            .GetProperty("documentationCommentId").GetString());
        Assert.Equal(1, result.GetProperty("totalReferences").GetInt32());
        JsonElement sample = Assert.Single(result.GetProperty("groups").EnumerateArray()
            .SelectMany(group => group.GetProperty("samples").EnumerateArray()));
        Assert.Contains(callSite, sample.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal("exact", Confidence(result));
        Assert.False(result.GetProperty("partial").GetBoolean());
    }

    private static void WithWorkspace(string targetFramework, bool implicitUsings,
        string library, string consumer, Action<NavigationTools> assert)
    {
        string usings = implicitUsings ? "<ImplicitUsings>enable</ImplicitUsings>" : "";
        WithFiles(
        [
            ("Lib/Lib.csproj", Project(targetFramework, usings, "")),
            ("Lib/Library.cs", library),
            ("App/App.csproj", Project(targetFramework, usings, ReferenceTo("Lib"))),
            ("App/Consumer.cs", consumer),
        ], assert);
    }

    private static void WithFiles((string Path, string Content)[] files,
        Action<NavigationTools> assert) =>
        WithWorkspaceAsync(files, (root, dbPath) =>
        {
            using var manager = new IndexManager(root, dbPath);
            manager.Start();
            Assert.True(SpinWait.SpinUntil(() => manager.IsQueryable, 20000),
                "manager did not become queryable");
            using var semantic = new SemanticService(manager, enableRoslynPersistence: false);
            assert(new NavigationTools(manager, semantic));
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();

    private static async Task WithWorkspaceAsync((string Path, string Content)[] files,
        Func<string, string, Task> assert)
    {
        string root = Directory.CreateTempSubdirectory("codenav-tfm").FullName;
        try
        {
            foreach ((string path, string content) in files) Write(root, path, content);
            string dbPath = IndexBuilder.DefaultDbPath(root);
            IndexBuilder.Build(root, dbPath);
            await assert(root, dbPath);
        }
        finally
        {
            TestWorkspaceCleanup.DeleteWorkspace(root);
        }
    }

    private static string ReferenceTo(string project) =>
        $"<ItemGroup><ProjectReference Include=\"../{project}/{project}.csproj\" /></ItemGroup>";

    private static string MultiTargetProject(string targetFrameworks, string items = "") =>
        Project("", "", items).Replace("<TargetFramework></TargetFramework>",
            $"<TargetFrameworks>{targetFrameworks}</TargetFrameworks>");

    private static string Project(string targetFramework, string properties, string items) => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>{targetFramework}</TargetFramework>
            {properties}
          </PropertyGroup>
          {items}
        </Project>
        """;

    private static void Write(string root, string relativePath, string content)
    {
        string path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private const string SpanLibrary = """
        using System;
        namespace Lib;
        public static class Parser
        {
            public static int Parse(string text) => text.Length;
            public static int Parse(ReadOnlySpan<byte> data) => data.Length;
        }
        """;

    private const string SpanConsumer = """
        using System;
        using Lib;
        namespace App;
        public static class Consumer
        {
            public static int FromSpan(byte[] bytes) => Parser.Parse(bytes.AsSpan());
            public static int FromText() => Parser.Parse("text");
        }
        """;

    private const string CollectionLibrary = """
        namespace Lib;
        public static class Collector
        {
            public static int Take(List<int> items) => items.Count;
            public static int Take(Dictionary<string, int> items) => items.Count;
        }
        """;

    private const string CollectionConsumer = """
        using Lib;
        namespace App;
        public static class Consumer
        {
            public static int FromList() => Collector.Take(new List<int> { 1 });
            public static int FromMap() => Collector.Take(new Dictionary<string, int>());
        }
        """;

    private const string ArrayLibrary = """
        namespace Lib
        {
            public static class Parser
            {
                public static int Parse(string text) { return text.Length; }
                public static int Parse(byte[] data) { return data.Length; }
            }
        }
        """;

    private const string ArrayConsumer = """
        using Lib;
        namespace App
        {
            public static class Consumer
            {
                public static int FromBytes(byte[] bytes) { return Parser.Parse(bytes); }
                public static int FromText() { return Parser.Parse("text"); }
            }
        }
        """;
}
