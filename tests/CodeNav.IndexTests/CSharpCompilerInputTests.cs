using System.Text;
using CodeNav.Core.Discovery;

namespace CodeNav.Tests;

/// <summary>Pins how the declarations that select C# compiler inputs are read, and in particular
/// that a declaration Phoenix cannot decide is never replaced by a guess.</summary>
public sealed class CSharpCompilerInputTests
{
    [Fact]
    public void ProjectOverridesDirectoryBuildPropsAndTargetsOverrideTheProject()
    {
        CSharpCompilerInputs inputs = Evaluate("""
            <TargetFramework>net10.0</TargetFramework>
            <LangVersion>13</LangVersion>
            <ImplicitUsings>disable</ImplicitUsings>
            """,
            props: "<TargetFramework>net8.0</TargetFramework><LangVersion>12</LangVersion>" +
                   "<ImplicitUsings>enable</ImplicitUsings><UseWPF>true</UseWPF>",
            targets: "<ImplicitUsings>enable</ImplicitUsings>");

        Assert.Equal(["net10.0"], inputs.TargetFrameworks.ToArray());
        Assert.Equal(new CSharpDeclaredValue("13", true), inputs.LanguageVersion);
        Assert.Equal(new CSharpDeclaredValue("enable", true), inputs.ImplicitUsings);
        Assert.True(inputs.UseWpf.IsTrue);
    }

    [Theory]
    [InlineData("<LangVersion Condition=\"'$(LangVersion)' == ''\">12</LangVersion>", "13", true)]
    [InlineData("<LangVersion Condition=\"'$(TargetFramework)' == 'net10.0'\">12</LangVersion>",
        "12", true)]
    [InlineData("<LangVersion Condition=\"'$(TargetFramework)' == 'net8.0'\">12</LangVersion>",
        "13", true)]
    [InlineData("<LangVersion Condition=\"'$(Configuration)' == 'Debug'\">12</LangVersion>",
        "", false)]
    [InlineData("<LangVersion>$(ProvidedByTheBuildMachine)</LangVersion>", "", false)]
    public void ConditionedLanguageVersionIsEstablishedOnlyWhenTheConditionIsDecidable(
        string declaration, string expected, bool established)
    {
        CSharpCompilerInputs inputs = Evaluate(
            $"<TargetFramework>net10.0</TargetFramework><LangVersion>13</LangVersion>{declaration}");

        Assert.Equal(established, inputs.LanguageVersion.Established);
        if (established) Assert.Equal(expected, inputs.LanguageVersion.Value);
    }

    [Fact]
    public void InnerBuildDecidesFrameworkConditions()
    {
        const string properties = """
            <TargetFrameworks>net472;net10.0</TargetFrameworks>
            <ImplicitUsings Condition="'$(TargetFramework)' == 'net10.0'">enable</ImplicitUsings>
            """;

        Assert.False(Evaluate(properties).ImplicitUsings.Established);
        Assert.Equal("enable",
            Evaluate(properties, innerBuild: "net10.0").ImplicitUsings.Value);
        Assert.Equal(new CSharpDeclaredValue("", true),
            Evaluate(properties, innerBuild: "net472").ImplicitUsings);
    }

    [Fact]
    public void UndecidedBranchKeepsItsFrameworkAsAnAlternativeButLeavesValuesOpen()
    {
        CSharpCompilerInputs inputs = EvaluateDocument("""
            <Project Sdk="Microsoft.NET.Sdk">
              <Choose>
                <When Condition="'$(BuildingInsideContainer)' == 'true'">
                  <PropertyGroup>
                    <TargetFramework>net9.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </When>
                <Otherwise>
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Otherwise>
              </Choose>
            </Project>
            """);

        Assert.Equal(["net9.0", "net10.0"], inputs.TargetFrameworks.ToArray());
        Assert.False(inputs.TargetFrameworksDecided);
        Assert.False(inputs.ImplicitUsings.Established);
    }

    [Theory]
    // MSBuild builds for TargetFramework alone when both properties are set.
    [InlineData("<TargetFrameworks>net472;net10.0</TargetFrameworks><TargetFramework>net10.0</TargetFramework>",
        "net10.0", true, false)]
    [InlineData("<TargetFrameworks>net472;net10.0</TargetFrameworks><TargetFrameworks>net10.0</TargetFrameworks>",
        "net10.0", true, true)]
    [InlineData("<TargetFrameworks>net10.0</TargetFrameworks><TargetFrameworks>$(TargetFrameworks);net472</TargetFrameworks>",
        "net10.0;net472", true, true)]
    [InlineData("<TargetFramework Condition=\"'net472' == 'net48'\">net472</TargetFramework><TargetFramework>net10.0</TargetFramework>",
        "net10.0", true, false)]
    [InlineData("<TargetFramework>net10.0</TargetFramework><TargetFramework Condition=\"'$(Desktop)' == 'true'\">net472</TargetFramework>",
        "net10.0;net472", false, false)]
    [InlineData("<TargetFrameworks>net10.0</TargetFrameworks><TargetFramework Condition=\"'$(Desktop)' == 'true'\">net472</TargetFramework>",
        "net472;net10.0", false, true)]
    public void TargetFrameworksAreWhatRemainsAfterAllAssignments(string declarations,
        string expected, bool decided, bool multipleTargets)
    {
        CSharpCompilerInputs inputs = Evaluate(declarations);

        Assert.Equal(expected.Split(';'), inputs.TargetFrameworks.ToArray());
        Assert.True(inputs.TargetFrameworksEstablished);
        Assert.Equal(decided, inputs.TargetFrameworksDecided);
        Assert.Equal(multipleTargets, inputs.DeclaresMultipleTargets);
    }

    [Fact]
    public void ImportLeavesOpenOnlyWhatIsNotAssignedAfterIt()
    {
        CSharpCompilerInputs inputs = EvaluateDocument("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <LangVersion>12</LangVersion>
              </PropertyGroup>
              <Import Project="shared.props" />
              <PropertyGroup><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
            </Project>
            """);

        Assert.False(inputs.ImportsFollowed);
        Assert.False(inputs.LanguageVersion.Established);
        Assert.False(inputs.UseWpf.Established);
        Assert.Equal(new CSharpDeclaredValue("enable", true), inputs.ImplicitUsings);
        Assert.Equal(["net10.0"], inputs.TargetFrameworks.ToArray());
    }

    [Fact]
    public void UndecidedSdkImportLeavesOpenWhatThatSdkCouldSet()
    {
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Import Sdk="Microsoft.NET.Sdk.Web" Project="Sdk.props" CONDITION />
            </Project>
            """;
        CSharpCompilerInputs undecided = EvaluateDocument(
            project.Replace("CONDITION", "Condition=\"'$(IsSite)' == 'true'\""));
        CSharpCompilerInputs unconditional = EvaluateDocument(project.Replace("CONDITION", ""));

        Assert.Equal(["Microsoft.NET.Sdk"], undecided.Sdks.ToArray());
        Assert.False(undecided.FrameworkReferencesEstablished);
        Assert.False(undecided.ImplicitUsings.Established);
        Assert.Contains("Microsoft.NET.Sdk.Web", unconditional.Sdks);
        Assert.True(unconditional.FrameworkReferencesEstablished);
    }

    [Fact]
    public void UsingItemsKeepTheirOrderRelativeToTheSdk()
    {
        CSharpCompilerInputs inputs = CSharpCompilerInputEvaluator.Evaluate(
            Encoding.UTF8.GetBytes("""
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <Using Remove="System.IO" />
                    <Using Include="Lib.Parser" Static="true" />
                    <Using Include="Lib.Long.Name" Alias="Short" />
                  </ItemGroup>
                </Project>
                """), "App/App.csproj", null,
            new("Directory.Build.props", "<Project><ItemGroup><Using Include=\"Lib\" /></ItemGroup></Project>"),
            targets: null);

        Assert.True(inputs.UsingsEstablished);
        Assert.Equal([new(new("Lib", false, ""), Remove: false)], inputs.UsingsBeforeSdk.ToArray());
        Assert.Equal(
        [
            new(new("System.IO", false, ""), Remove: true),
            new(new("Lib.Parser", true, ""), Remove: false),
            new(new("Lib.Long.Name", false, "Short"), Remove: false),
        ], inputs.UsingsAfterSdk.ToArray());
    }

    [Fact]
    public void UncapturedDirectoryBuildFileEstablishesNothing()
    {
        CSharpCompilerInputs inputs = CSharpCompilerInputEvaluator.Evaluate(
            Encoding.UTF8.GetBytes("<Project Sdk=\"Microsoft.NET.Sdk\" />"), "App/App.csproj",
            null, new("Directory.Build.props", Content: null), targets: null);

        Assert.Empty(inputs.TargetFrameworks);
        Assert.False(inputs.TargetFrameworksEstablished);
        Assert.False(inputs.ImplicitUsings.Established);
        Assert.True(inputs.UsingItemsUndecided);
    }

    private static CSharpCompilerInputs Evaluate(string properties, string? props = null,
        string? targets = null, string? innerBuild = null) =>
        CSharpCompilerInputEvaluator.Evaluate(
            Encoding.UTF8.GetBytes(
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>{properties}</PropertyGroup></Project>"),
            "App/App.csproj", null,
            Shared("Directory.Build.props", props), Shared("Directory.Build.targets", targets),
            innerBuild);

    private static CSharpCompilerInputs EvaluateDocument(string project) =>
        CSharpCompilerInputEvaluator.Evaluate(Encoding.UTF8.GetBytes(project), "App/App.csproj",
            null, props: null, targets: null);

    private static CSharpDirectoryBuildDocument? Shared(string path, string? properties) =>
        properties is null
            ? null
            : new(path, $"<Project><PropertyGroup>{properties}</PropertyGroup></Project>");
}
