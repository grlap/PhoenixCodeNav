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
        byte[] project = Encoding.UTF8.GetBytes("<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var uncaptured = new CSharpDirectoryBuildDocument("Directory.Build.props", Content: null);
        CSharpCompilerInputs inputs = CSharpCompilerInputEvaluator.Evaluate(project,
            "App/App.csproj", null, uncaptured, targets: null);

        Assert.Empty(inputs.TargetFrameworks);
        Assert.False(inputs.TargetFrameworksEstablished);
        Assert.False(inputs.ImplicitUsings.Established);
        Assert.True(inputs.UsingItemsUndecided);
        Assert.True(CSharpCompilerInputEvaluator.EvaluateFriends(project, "App/App.csproj", null,
            uncaptured, targets: null).Undecided);
    }

    [Fact]
    public void FriendsOfEveryBuildAreNamedApartFromThoseOfSomeBuilds()
    {
        CSharpDeclaredFriends friends = EvaluateFriends("""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <InternalsVisibleTo Include="Friend.One; Friend.Two" />
                <InternalsVisibleTo Include="friend.one" />
                <InternalsVisibleTo Include="Excluded.Friend;Included.Friend" Exclude="Excluded.Friend" />
                <InternalsVisibleTo Include="Removed.Friend" />
                <InternalsVisibleTo Remove="Removed.Friend" />
                <InternalsVisibleTo Include="Kept.Friend" />
                <InternalsVisibleTo Remove="Kept.Friend" Condition="'$(Configuration)' == 'Debug'" />
                <InternalsVisibleTo Include="Updated.Friend" />
                <InternalsVisibleTo Update="Updated.Friend" PublicKey="001122" />
                <InternalsVisibleTo Include="Keyed.Friend" Key="$(FriendKey)" />
                <InternalsVisibleTo Include="Strong.Friend, PublicKey=$(FriendKey)" />
                <InternalsVisibleTo Include="$(Partners)" />
                <internalsvisibletO Include="$(AssemblyName).Tests" />
                <InternalsVisibleTo Include="Unused.Friend" Condition="'$(AssemblyName)' == 'Other'" />
                <AssemblyAttribute Include="System.Runtime.CompilerServices.InternalsVisibleToAttribute">
                  <_Parameter1>Attribute.Friend</_Parameter1>
                </AssemblyAttribute>
              </ItemGroup>
              <ItemGroup Condition="'$(Configuration)' == 'Debug'">
                <InternalsVisibleTo Include="Conditional.Friend;Friend.Two" />
              </ItemGroup>
              <Choose>
                <When Condition="'$(Configuration)' == 'Release'">
                  <ItemGroup><InternalsVisibleTo Include="Chosen.Friend" /></ItemGroup>
                </When>
              </Choose>
              <PropertyGroup>
                <AssemblyName>Product.App</AssemblyName>
                <Partners>Listed.One;Listed.Two, PublicKey=001122</Partners>
              </PropertyGroup>
            </Project>
            """);

        Assert.Equal(
        [
            "Attribute.Friend", "Friend.One", "Friend.Two", "Included.Friend", "Keyed.Friend",
            "Listed.One", "Listed.Two", "Product.App.Tests", "Strong.Friend", "Updated.Friend",
        ], friends.Names.ToArray());
        Assert.Equal(["Chosen.Friend", "Conditional.Friend", "Kept.Friend"],
            friends.OfSomeBuilds.ToArray());
        Assert.False(friends.Undecided);
        Assert.True(friends.WorkspaceImportsFollowed);
    }

    [Fact]
    public void DirectoryBuildFilesAddFriendsAndTakeThemBack()
    {
        // Another build does not give the assembly another name, although this is a default.
        const string props = """
            <Project>
              <PropertyGroup>
                <AssemblyName Condition="'$(AssemblyName)' == ''">$(MSBuildProjectName)</AssemblyName>
              </PropertyGroup>
              <ItemGroup><InternalsVisibleTo Include="$(AssemblyName).Tests" /></ItemGroup>
            </Project>
            """;
        CSharpDeclaredFriends friends = CSharpCompilerInputEvaluator.EvaluateFriends(
            Encoding.UTF8.GetBytes("""
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup><InternalsVisibleTo Include="Project.Friend;Removed.Friend" /></ItemGroup>
                </Project>
                """),
            "App/App.csproj", null,
            new("Directory.Build.props", props),
            new("Directory.Build.targets",
                "<Project><ItemGroup><InternalsVisibleTo Remove=\"Removed.Friend\" /></ItemGroup></Project>"));

        Assert.Equal(["App.Tests", "Project.Friend"], friends.Names.ToArray());
        Assert.False(friends.Undecided);
    }

    [Theory]
    // Friends that the two evaluated items do not show.
    [InlineData("<ItemGroup><InternalsVisibleTo Include=\"Other\" /></ItemGroup>", true, true)]
    [InlineData("<ItemGroup><AssemblyAttribute Include=\"System.Runtime.CompilerServices.InternalsVisibleTo\"><_Parameter1>Other</_Parameter1></AssemblyAttribute></ItemGroup>", true, true)]
    [InlineData("<ItemGroup><AssemblyAttribute Include=\"$(Any)\"><_Parameter1>Other</_Parameter1></AssemblyAttribute></ItemGroup>", true, true)]
    [InlineData("<ItemGroup><Friend Include=\"system.runtime.compilerservices.internalsvisibleto\"><_Parameter1>Other</_Parameter1></Friend></ItemGroup>", true, true)]
    [InlineData("<WriteLinesToFile File=\"Friends.cs\" Lines=\"[assembly: InternalsVisibleTo(&quot;Other&quot;)]\" />", true, true)]
    [InlineData("<Read><Output TaskParameter=\"Friends\" ItemName=\"InternalsVisibleTo\" /></Read>", true, true)]
    [InlineData("<Read><Output TaskParameter=\"Attributes\" ItemName=\"AssemblyAttribute\" /></Read>", true, true)]
    [InlineData("<PropertyGroup><Line>[assembly: InternalsVisibleTo(\"Other\")]</Line></PropertyGroup>", true, true)]
    // Friends that the evaluated items name and the build does not have.
    [InlineData("<ItemGroup><InternalsVisibleTo Remove=\"Friend\" /></ItemGroup>", false, false)]
    [InlineData("<ItemGroup><AssemblyAttribute Remove=\"System.Runtime.CompilerServices.InternalsVisibleTo\" /></ItemGroup>", false, false)]
    [InlineData("<ItemGroup><AssemblyAttribute Remove=\"@(AssemblyAttribute)\" /></ItemGroup>", false, false)]
    [InlineData("<ItemGroup><AssemblyAttribute Remove=\"System.*\" /></ItemGroup>", false, false)]
    // The new parameter can name another friend.
    [InlineData("<ItemGroup><AssemblyAttribute><_Parameter1>Other</_Parameter1></AssemblyAttribute></ItemGroup>", false, true)]
    [InlineData("<PropertyGroup><GenerateAssemblyInfo>false</GenerateAssemblyInfo></PropertyGroup>", false, false)]
    [InlineData("<PropertyGroup><GenerateInternalsVisibleToAttributes>false</GenerateInternalsVisibleToAttributes></PropertyGroup>", false, false)]
    [InlineData("<CreateProperty Value=\"false\"><Output TaskParameter=\"Value\" PropertyName=\"GenerateAssemblyInfo\" /></CreateProperty>", false, false)]
    [InlineData("<CreateProperty Value=\"false\"><Output TaskParameter=\"Value\" PropertyName=\"generateinternalsvisibletoattributes\" /></CreateProperty>", false, false)]
    // Other attributes, the key of a friend, and another item with a similar name.
    [InlineData("<ItemGroup><AssemblyAttribute Include=\"System.Reflection.AssemblyMetadata\"><_Parameter1>Other</_Parameter1></AssemblyAttribute></ItemGroup>", true, false)]
    [InlineData("<ItemGroup><AssemblyAttribute Remove=\"System.Reflection.AssemblyMetadata\" /></ItemGroup>", true, false)]
    [InlineData("<ItemGroup><InternalsVisibleTo><Key>01</Key></InternalsVisibleTo></ItemGroup>", true, false)]
    [InlineData("<ItemGroup><Any Include=\"Example.RestrictedInternalsVisibleTo\" /></ItemGroup>", true, false)]
    public void TargetCanChangeTheFriendsWhereverItStands(string content, bool keepsFriend,
        bool undecided)
    {
        // The evaluated value of the switch is the last one, but the target runs later.
        const string items = """
            <PropertyGroup>
              <GenerateAssemblyInfo>true</GenerateAssemblyInfo>
              <GenerateInternalsVisibleToAttributes>true</GenerateInternalsVisibleToAttributes>
            </PropertyGroup>
            <ItemGroup><InternalsVisibleTo Include="Friend" /></ItemGroup>
            """;
        string target = $"<Target Name=\"ChangeFriends\">{content}</Target>";
        string shared = $"<Project>{target}</Project>";
        foreach (var (project, props) in new[]
                 {
                     (target + items, null), (items + target, null),
                     (items, new CSharpDirectoryBuildDocument("Directory.Build.props", shared)),
                 })
        {
            CSharpDeclaredFriends friends = CSharpCompilerInputEvaluator.EvaluateFriends(
                Encoding.UTF8.GetBytes($"<Project Sdk=\"Microsoft.NET.Sdk\">{project}</Project>"),
                "App/App.csproj", null, props, targets: null);

            Assert.Equal(keepsFriend ? ["Friend"] : [], friends.Names.ToArray());
            Assert.Equal(keepsFriend ? [] : ["Friend"], friends.OfSomeBuilds.ToArray());
            Assert.Equal(undecided, friends.Undecided);
        }
    }

    [Theory]
    // MSBuild compares the whole item, so the name alone does not take back a friend with a key.
    [InlineData("Friend, PublicKey=01", "Friend", "Friend", "")]
    [InlineData("Friend, PublicKey=01", "friend, PublicKey=01", "", "")]
    [InlineData("Friend, PublicKey=01", "Friend, PublicKey=02", "Friend", "")]
    // The key can be the same one.
    [InlineData("Friend, PublicKey=$(FriendKey)", "Friend, PublicKey=02", "", "Friend")]
    [InlineData("Friend, PublicKey=$(FriendKey)", "Friend", "Friend", "")]
    [InlineData("Friend, PublicKey=$(FriendKey)", "Friend,", "", "Friend")]
    [InlineData("Friend, PublicKey=$(FriendKey)", "Friend.Tests, PublicKey=02", "Friend", "")]
    [InlineData("Friend", "Friend.Tests;Friend, PublicKey=01", "Friend", "")]
    [InlineData("Friend", "Other;$(Friends)", "", "Friend")]
    [InlineData("Friend", "@(InternalsVisibleTo)", "", "Friend")]
    [InlineData("Friend", "Fr*", "", "Friend")]
    [InlineData("Friend", "Frien?", "", "Friend")]
    public void FriendIsTakenBackByItsWholeItem(string include, string takenBack, string names,
        string ofSomeBuilds)
    {
        foreach (string items in new[]
                 {
                     $"<InternalsVisibleTo Include=\"{include}\" /><InternalsVisibleTo Remove=\"{takenBack}\" />",
                     $"<InternalsVisibleTo Include=\"{include}\" Exclude=\"{takenBack}\" />",
                 })
        {
            CSharpDeclaredFriends friends = EvaluateFriends(
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{items}</ItemGroup></Project>");

            Assert.Equal(names, string.Join(";", friends.Names));
            Assert.Equal(ofSomeBuilds, string.Join(";", friends.OfSomeBuilds));
            Assert.False(friends.Undecided);
        }
    }

    [Theory]
    [InlineData("<InternalsVisibleTo Include=\"$(Unknown);Friend\" />")]
    [InlineData("<InternalsVisibleTo Include=\"@(Partner);Friend\" />")]
    [InlineData("<InternalsVisibleTo Include=\"Friend\" />" +
        "<AssemblyAttribute Include=\"System.Runtime.CompilerServices.InternalsVisibleTo\"><_Parameter1>$(Unknown)</_Parameter1></AssemblyAttribute>")]
    [InlineData("<InternalsVisibleTo Include=\"Friend\" />" +
        "<AssemblyAttribute Include=\"System.Runtime.CompilerServices.InternalsVisibleTo\"><_Parameter1>Friend.Release</_Parameter1>" +
        "<_Parameter1 Condition=\"'$(Configuration)' == 'Debug'\">Friend.Debug</_Parameter1></AssemblyAttribute>")]
    // Another item gives the attribute its parameter.
    [InlineData("<InternalsVisibleTo Include=\"Friend\" />" +
        "<AssemblyAttribute Include=\"System.Runtime.CompilerServices.InternalsVisibleTo\" />")]
    [InlineData("<InternalsVisibleTo Include=\"Friend\" />" +
        "<AssemblyAttribute Update=\"System.Runtime.CompilerServices.InternalsVisibleTo\"><_Parameter1>Other</_Parameter1></AssemblyAttribute>")]
    // A file can write the attribute with any item.
    [InlineData("<InternalsVisibleTo Include=\"Friend\" />" +
        "<Attribute Include=\"System.Runtime.CompilerServices.InternalsVisibleToAttribute\"><_Parameter1>Other</_Parameter1></Attribute>")]
    [InlineData("<InternalsVisibleTo Include=\"Friend\" />",
        "<GrantAttribute>System.Runtime.CompilerServices.InternalsVisibleTo</GrantAttribute>")]
    [InlineData("<InternalsVisibleTo Include=\"Friend\" />" +
        "<Line Include=\"[assembly: InternalsVisibleTo(&quot;Other&quot;)]\" />")]
    [InlineData("<InternalsVisibleTo Include=\"Friend\" />",
        "<Line>[assembly: InternalsVisibleToAttribute (\"Other\")]</Line>")]
    // Nothing says which attribute it is.
    [InlineData("<InternalsVisibleTo Include=\"Friend\" />" +
        "<AssemblyAttribute Include=\"$(Unknown)\"><_Parameter1>Other</_Parameter1></AssemblyAttribute>")]
    [InlineData("<InternalsVisibleTo Include=\"$(OS).Friend;Friend\" />")]
    // Nothing says which value the property has.
    [InlineData("<InternalsVisibleTo Include=\"$(Partner);Friend\" />",
        "<Partner Condition=\"'$(Configuration)' == 'Debug'\">Other</Partner>")]
    public void FriendWithAnUnknownNameIsReportedNextToTheKnownOnes(string items,
        string properties = "")
    {
        CSharpDeclaredFriends friends = EvaluateFriends($"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><Partner>First</Partner>{properties}</PropertyGroup>
              <ItemGroup>{items}</ItemGroup>
            </Project>
            """);

        Assert.Equal(["Friend"], friends.Names.ToArray());
        Assert.True(friends.Undecided);
    }

    [Theory]
    [InlineData("Sdk=\"Microsoft.NET.Sdk\"",
        "<PropertyGroup><generateassemblyinfo>false</generateassemblyinfo></PropertyGroup>")]
    // The SDK writes the attributes only for the value true.
    [InlineData("Sdk=\"Microsoft.NET.Sdk\"",
        "<PropertyGroup><GenerateInternalsVisibleToAttributes>no</GenerateInternalsVisibleToAttributes></PropertyGroup>")]
    // Without an SDK or a file of the workspace, the item is only a list.
    [InlineData("ToolsVersion=\"15.0\"", "")]
    [InlineData("ToolsVersion=\"15.0\"",
        "<Import Project=\"$(MSBuildToolsPath)\\Microsoft.CSharp.targets\" />")]
    public void ItemThatTheBuildDoesNotTurnIntoAnAttributeNamesNoFriend(string root,
        string before)
    {
        CSharpDeclaredFriends friends = EvaluateFriends($"""
            <Project {root}>
              {before}
              <ItemGroup><InternalsVisibleTo Include="Friend" /></ItemGroup>
            </Project>
            """);

        Assert.Empty(friends.Names);
        Assert.Empty(friends.OfSomeBuilds);
        Assert.False(friends.Undecided);
    }

    [Theory]
    [InlineData("ToolsVersion=\"15.0\"", "<Import Project=\"../eng/AssemblyInfo.targets\" />")]
    [InlineData("ToolsVersion=\"15.0\"", "<Target Name=\"WriteAssemblyInfo\" />")]
    [InlineData("ToolsVersion=\"15.0\"",
        "<Import Project=\"Sdk.props\" Sdk=\"Microsoft.NET.Sdk\" Condition=\"'$(UseSdk)' == 'true'\" />")]
    [InlineData("Sdk=\"Microsoft.NET.Sdk\"",
        "<PropertyGroup><GenerateAssemblyInfo>false</GenerateAssemblyInfo></PropertyGroup><Target Name=\"WriteAssemblyInfo\" />")]
    [InlineData("Sdk=\"Microsoft.NET.Sdk\"",
        "<PropertyGroup><GenerateAssemblyInfo>false</GenerateAssemblyInfo></PropertyGroup><Import Project=\"../eng/AssemblyInfo.targets\" />")]
    public void ItemThatOnlyAnotherPartOfTheBuildCanTurnIntoAnAttributeNamesAFriendOfSomeBuilds(
        string root, string before)
    {
        CSharpDeclaredFriends friends = EvaluateFriends($"""
            <Project {root}>
              {before}
              <ItemGroup><InternalsVisibleTo Include="Friend" /></ItemGroup>
            </Project>
            """);

        Assert.Empty(friends.Names);
        Assert.Equal(["Friend"], friends.OfSomeBuilds.ToArray());
    }

    [Theory]
    [InlineData("<Import Project=\"$(RepoRoot)eng/Common.targets\" />", false)]
    [InlineData("<Import Project=\"$(MSBuildToolsPath)\\Microsoft.CSharp.targets\" />", true)]
    [InlineData("<Import Project=\"Any.targets\" Condition=\"Exists('Any.targets')\" />", false)]
    [InlineData("<Import Project=\"Any.targets\" Condition=\"'1' == '2'\" />", true)]
    [InlineData("<PropertyGroup><GenerateAssemblyInfo>True</GenerateAssemblyInfo></PropertyGroup>", true)]
    public void NameSurvivesAnUnreadImportThatIsReportedIfItCanBeAWorkspaceFile(string import,
        bool followed)
    {
        CSharpDeclaredFriends friends = EvaluateFriends($"""
            <Project Sdk="Microsoft.NET.Sdk">
              {import}
              <ItemGroup><InternalsVisibleTo Include="$(AssemblyName).Tests" /></ItemGroup>
            </Project>
            """);

        Assert.Equal(["App.Tests"], friends.Names.ToArray());
        Assert.False(friends.Undecided);
        Assert.Equal(followed, friends.WorkspaceImportsFollowed);
    }

    [Theory]
    [InlineData("<ItemGroup Condition=\"'$(Configuration)' == 'Release'\"><InternalsVisibleTo Include=\"Friend\" /></ItemGroup>")]
    [InlineData("<ItemGroup><InternalsVisibleTo Include=\"Friend\" Condition=\"'$(Configuration)' != 'Debug'\" /></ItemGroup>")]
    [InlineData("<Choose><When Condition=\"'$(Configuration)' == 'Release'\"><ItemGroup><InternalsVisibleTo Include=\"Friend\" /></ItemGroup></When></Choose>")]
    [InlineData("<ItemGroup><InternalsVisibleTo Include=\"Friend\" Condition=\"'$(OS)' == 'None'\" /></ItemGroup>")]
    // The value depends on one that another build sets.
    [InlineData("<PropertyGroup><Optimized Condition=\"'$(Configuration)' == 'Release'\">true</Optimized></PropertyGroup>" +
        "<ItemGroup Condition=\"'$(Optimized)' == 'true'\"><InternalsVisibleTo Include=\"Friend\" /></ItemGroup>")]
    [InlineData("<PropertyGroup><GenerateAssemblyInfo Condition=\"'$(Configuration)' == 'Debug'\">false</GenerateAssemblyInfo></PropertyGroup>" +
        "<ItemGroup><InternalsVisibleTo Include=\"Friend\" /></ItemGroup>")]
    [InlineData("<PropertyGroup><GenerateAssemblyInfo Condition=\"'$(GenerateAssemblyInfo)' == ''\">true</GenerateAssemblyInfo></PropertyGroup>" +
        "<ItemGroup><InternalsVisibleTo Include=\"Friend\" /></ItemGroup>")]
    public void DefaultOfAPropertyDoesNotDecideTheFriendsOfAnotherBuild(string items)
    {
        const string defaults = """
            <Project>
              <PropertyGroup>
                <Configuration Condition="'$(Configuration)' == ''">Debug</Configuration>
              </PropertyGroup>
            </Project>
            """;
        foreach (bool inProject in new[] { true, false })
        {
            CSharpDeclaredFriends friends = CSharpCompilerInputEvaluator.EvaluateFriends(
                Encoding.UTF8.GetBytes($"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      {(inProject ? defaults.Replace("<Project>", "").Replace("</Project>", "") : "")}
                      {items}
                    </Project>
                    """),
                "App/App.csproj", null,
                inProject ? null : new("Directory.Build.props", defaults), targets: null);

            Assert.Empty(friends.Names);
            Assert.Equal(["Friend"], friends.OfSomeBuilds.ToArray());
            Assert.False(friends.Undecided);
        }
    }

    [Fact]
    public void DefaultOfAPropertyNamesNoFriendOfEveryBuildAndMayTakeOneBack()
    {
        CSharpDeclaredFriends friends = EvaluateFriends("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><Company Condition="'$(Company)' == ''">Acme</Company></PropertyGroup>
              <ItemGroup>
                <InternalsVisibleTo Include="Acme.Tools" />
                <AssemblyAttribute Include="System.Runtime.CompilerServices.InternalsVisibleTo">
                  <_Parameter1>Attribute.Friend</_Parameter1>
                </AssemblyAttribute>
                <InternalsVisibleTo Remove="$(Company).Tools" />
                <InternalsVisibleTo Include="Acme.Shell" Exclude="$(Company).Shell" />
                <InternalsVisibleTo Include="$(Company).Tests;Later.Friend" />
              </ItemGroup>
            </Project>
            """);

        Assert.Equal(["Attribute.Friend", "Later.Friend"], friends.Names.ToArray());
        Assert.Equal(["Acme.Shell", "Acme.Tests", "Acme.Tools"], friends.OfSomeBuilds.ToArray());
        // Another build can name another company.
        Assert.True(friends.Undecided);
    }

    [Fact]
    public void AssemblyAttributeIsAFriendUntilTheProjectRemovesIt()
    {
        CSharpDeclaredFriends friends = EvaluateFriends("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <GrantAttribute>System.Runtime.CompilerServices.InternalsVisibleTo</GrantAttribute>
                <DefaultAttribute Condition="'$(DefaultAttribute)' == ''">$(GrantAttribute)</DefaultAttribute>
              </PropertyGroup>
              <ItemGroup>
                <InternalsVisibleTo Include="Item.Friend" />
                <AssemblyAttribute Include="System.Runtime.CompilerServices.InternalsVisibleTo">
                  <_Parameter1>Removed.Friend</_Parameter1>
                </AssemblyAttribute>
                <AssemblyAttribute Include="System.Runtime.CompilerServices.InternalsVisibleToAttribute">
                  <_Parameter1>Replaced.Friend</_Parameter1>
                  <_Parameter1>Other.Friend, PublicKey=01</_Parameter1>
                </AssemblyAttribute>
                <AssemblyAttribute Include="System.Runtime.CompilerServices.InternalsVisibleToAttributes">
                  <_Parameter1>No.Friend</_Parameter1>
                </AssemblyAttribute>
                <AssemblyAttribute Remove="$(GrantAttribute)" />
                <AssemblyAttribute Include="$(GrantAttribute)" Exclude="$(GrantAttribute)">
                  <_Parameter1>Excluded.Friend</_Parameter1>
                </AssemblyAttribute>
                <AssemblyAttribute Include="System.Reflection.AssemblyTitleAttribute;$(GrantAttribute)">
                  <_Parameter1>Later.Friend</_Parameter1>
                </AssemblyAttribute>
                <AssemblyAttribute Remove="System.Runtime.CompilerServices.InternalsVisibleTo" Condition="'$(Configuration)' == 'Release'" />
                <AssemblyAttribute Include="$(GrantAttribute)">
                  <_Parameter1>Updated.Friend</_Parameter1>
                </AssemblyAttribute>
                <AssemblyAttribute Update="$(GrantAttribute)"><_Parameter1>New.Friend</_Parameter1></AssemblyAttribute>
                <AssemblyAttribute Include="$(DefaultAttribute)">
                  <_Parameter1>Default.Friend</_Parameter1>
                </AssemblyAttribute>
              </ItemGroup>
            </Project>
            """);

        Assert.Equal(["Item.Friend", "Other.Friend"], friends.Names.ToArray());
        Assert.Equal(["Default.Friend", "Later.Friend", "Updated.Friend"],
            friends.OfSomeBuilds.ToArray());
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

    private static CSharpDeclaredFriends EvaluateFriends(string project) =>
        CSharpCompilerInputEvaluator.EvaluateFriends(Encoding.UTF8.GetBytes(project),
            "App/App.csproj", null, props: null, targets: null);

    private static CSharpDirectoryBuildDocument? Shared(string path, string? properties) =>
        properties is null
            ? null
            : new(path, $"<Project><PropertyGroup>{properties}</PropertyGroup></Project>");
}
