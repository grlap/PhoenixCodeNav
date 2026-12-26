using System.Reflection;
using System.Diagnostics;
using System.Text.Json;
using CodeNav.Mcp;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CodeNav.Tests;

[Collection("Operations Portal MCP process isolation")]
public sealed class McpArgumentValidationTests
{
    [Fact]
    public void EveryAttributedNavigationToolIsRegisteredThroughTheValidationBoundary()
    {
        MethodInfo[] attributed = typeof(NavigationTools)
            .GetMethods(BindingFlags.Instance | BindingFlags.Static |
                        BindingFlags.Public | BindingFlags.NonPublic)
            .Where(method => method.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .ToArray();
        IReadOnlyList<McpServerTool> registered =
            ValidatedMcpToolRegistration.CreateNavigationTools();

        Assert.Equal(attributed.Length, registered.Count);
        Assert.Equal(
            attributed.Select(method => method.GetCustomAttribute<McpServerToolAttribute>()!.Name)
                .Order(StringComparer.Ordinal),
            registered.Select(tool => tool.ProtocolTool.Name).Order(StringComparer.Ordinal));
        Assert.All(registered, tool => Assert.IsType<ValidatingMcpServerTool>(tool));

        McpServerTool findFile = Assert.Single(
            registered,
            tool => tool.ProtocolTool.Name == "find_file");
        Assert.Contains(
            findFile.ProtocolTool.InputSchema.GetProperty("required").EnumerateArray(),
            field => field.GetString() == "nameOrGlob");

        var portal = Assert.IsType<ValidatingMcpServerTool>(Assert.Single(
            registered,
            tool => tool.ProtocolTool.Name == "open_operations_portal"));
        Assert.Null(portal.Validate(new Dictionary<string, JsonElement>
        {
            ["cancellationToken"] = JsonSerializer.SerializeToElement<object?>(null),
        }));
    }

    [Fact]
    public async Task RealStdioServerNamesEveryMissingRequiredFieldAndRepresentativeInvalidType()
    {
        string root = Directory.CreateTempSubdirectory(
            "Phoenix MCP argument validation ").FullName;
        int? startedMcpPid = null;
        bool testSucceeded = false;
        try
        {
            string executable = FindMcpExecutable();
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Phoenix structured argument validation",
                Command = executable,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                Arguments = ["--workspace-root", root, "--standalone"],
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            await using McpClient client = await McpClient.CreateAsync(
                transport,
                cancellationToken: timeout.Token);

            string instructions = Assert.IsType<string>(client.ServerInstructions);
            foreach (string token in new[]
                     {
                         "repo_overview", "context_pack", "impact", "related_tests",
                         "review_pack", "structured domain error", "retryRecommended",
                         "retryHint", "symbol_at", "config_lookup", "C#", "F#",
                     })
            {
                Assert.Contains(token, instructions, StringComparison.Ordinal);
            }
            Assert.Contains(
                "symbol_at(path, line) for stack traces, build errors, and diff hunks",
                instructions, StringComparison.Ordinal);
            Assert.Contains(
                "config_lookup for keys in its indexed configuration partition and search_text " +
                "for literals, messages, comments, other non-symbol text, and configuration " +
                "text outside that partition",
                instructions, StringComparison.Ordinal);

            IList<McpClientTool> tools = await client.ListToolsAsync(
                cancellationToken: timeout.Token);
            Assert.Equal(27, tools.Count);

            int requiredFieldsChecked = 0;
            int invalidFieldsChecked = 0;
            foreach (McpClientTool tool in tools)
            {
                JsonElement schema = tool.JsonSchema;
                if (!schema.TryGetProperty("required", out JsonElement required) ||
                    required.ValueKind != JsonValueKind.Array)
                    continue;

                JsonElement properties = schema.GetProperty("properties");
                string[] requiredFields = required.EnumerateArray()
                    .Select(field => field.GetString())
                    .Where(field => !string.IsNullOrWhiteSpace(field))
                    .Select(field => field!)
                    .ToArray();
                foreach (string omittedField in requiredFields)
                {
                    var arguments = requiredFields
                        .Where(field => field != omittedField)
                        .ToDictionary(
                            field => field,
                            field => ValidValue(properties.GetProperty(field)));

                    CallToolResult result = await client.CallToolAsync(
                        tool.Name,
                        arguments,
                        cancellationToken: timeout.Token);
                    JsonElement error = ParseError(result);

                    Assert.Equal("bad_request", error.GetProperty("error").GetString());
                    Assert.Equal(tool.Name, error.GetProperty("tool").GetString());
                    Assert.Equal(omittedField, error.GetProperty("field").GetString());
                    Assert.Equal(
                        "missing_required_field",
                        error.GetProperty("reason").GetString());
                    Assert.True(error.GetProperty("retryable").GetBoolean());
                    requiredFieldsChecked++;

                    var invalidArguments = requiredFields.ToDictionary(
                        field => field,
                        field => ValidValue(properties.GetProperty(field)));
                    invalidArguments[omittedField] =
                        InvalidValue(properties.GetProperty(omittedField));
                    CallToolResult invalidResult = await client.CallToolAsync(
                        tool.Name,
                        invalidArguments,
                        cancellationToken: timeout.Token);
                    JsonElement invalidError = ParseError(invalidResult);
                    Assert.Equal("bad_request",
                        invalidError.GetProperty("error").GetString());
                    Assert.Equal(tool.Name,
                        invalidError.GetProperty("tool").GetString());
                    Assert.Equal(omittedField,
                        invalidError.GetProperty("field").GetString());
                    Assert.Equal("invalid_field_type",
                        invalidError.GetProperty("reason").GetString());
                    invalidFieldsChecked++;
                }
            }
            Assert.True(requiredFieldsChecked > 0);
            Assert.Equal(requiredFieldsChecked, invalidFieldsChecked);

            CallToolResult invalidType = await client.CallToolAsync(
                "find_file",
                new Dictionary<string, object?> { ["nameOrGlob"] = 42 },
                cancellationToken: timeout.Token);
            JsonElement invalid = ParseError(invalidType);
            Assert.Equal("bad_request", invalid.GetProperty("error").GetString());
            Assert.Equal("find_file", invalid.GetProperty("tool").GetString());
            Assert.Equal("nameOrGlob", invalid.GetProperty("field").GetString());
            Assert.Equal("invalid_field_type", invalid.GetProperty("reason").GetString());
            Assert.Equal("string", invalid.GetProperty("expected").GetString());

            CallToolResult valid = await client.CallToolAsync(
                "server_capabilities",
                new Dictionary<string, object?>(),
                cancellationToken: timeout.Token);
            Assert.False(valid.IsError is true);
            JsonElement capabilities = ParseContent(valid);
            Assert.Equal("phoenixCodeNav", capabilities.GetProperty("server").GetString());
            startedMcpPid = capabilities.GetProperty("runtime").GetProperty("processId").GetInt32();
            using Process mcpProcess = Process.GetProcessById(startedMcpPid.Value);
            await client.DisposeAsync();
            await client.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await mcpProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            testSucceeded = true;
        }
        finally
        {
            try
            {
                ExternalProcessWorkspaceCleanup.DeleteAfterSuccess(testSucceeded, root);
            }
            catch (Exception ex) when (startedMcpPid is int processId)
            {
                throw new IOException(
                    $"The standalone MCP runtime started by this test reported pid={processId}.",
                    ex);
            }
        }
    }

    [Fact]
    public void RepeatedArgumentsAreCutOnlyAsFarAsTheBudgetNeeds()
    {
        string name = string.Concat(Enumerable.Repeat("Größe<\"a\">", 6_000));
        string path = $" {name}\\b ";
        string cut = Json.WithBoundedArguments(
            Json.Serialize(new { name, path = CodeNav.Core.WorkspacePaths.Normalize(path.Trim()), kind = "class" }),
            [name, path, "class"]);

        Assert.InRange(Json.Utf8Bytes(cut), Json.HardBudgetBytes - 64, Json.HardBudgetBytes);
        JsonElement answer = JsonDocument.Parse(cut).RootElement;
        Assert.True(answer.GetProperty("argumentsTruncated").GetBoolean());
        Assert.Equal("class", answer.GetProperty("kind").GetString());
        foreach (string property in new[] { "name", "path" })
        {
            string value = answer.GetProperty(property).GetString()!;
            Assert.NotEmpty(value);
            Assert.StartsWith(value, name, StringComparison.Ordinal);
        }

        string once = new('é', Json.HardBudgetBytes / 2);
        Assert.InRange(Json.Utf8Bytes(Json.WithBoundedArguments(Json.Serialize(new { once }), [once])),
            Json.HardBudgetBytes - 64, Json.HardBudgetBytes);

        // The declaration comes from the index, whoever named it.
        string declared = new('N', 22_000);
        JsonElement impact = JsonDocument.Parse(Json.WithBoundedArguments(Json.Serialize(new
        {
            name = declared,
            declaration = new { name = declared, signature = $"class {declared}" },
        }), [declared])).RootElement;
        Assert.True(impact.GetProperty("argumentsTruncated").GetBoolean());
        Assert.True(impact.GetProperty("name").GetString()!.Length < declared.Length);
        Assert.Equal(declared, impact.GetProperty("declaration").GetProperty("name").GetString());
        Assert.Equal($"class {declared}", impact.GetProperty("declaration").GetProperty("signature").GetString());

        string[] unchanged =
        [
            Json.Serialize(new { name = name[..2_000] }),
            Json.Serialize(new { id = name, responseBudget = new { exceeded = true } }),
            Json.Serialize(new { other = new string('x', Json.HardBudgetBytes) }),
        ];
        foreach (string json in unchanged)
            Assert.Equal(json, Json.WithBoundedArguments(json, [name, name[..2_000]]));
    }

    [Fact]
    public async Task NoToolAnswerPassesTheBudgetBecauseItRepeatsAnArgument()
    {
        string root = Directory.CreateTempSubdirectory("Phoenix MCP long arguments ").FullName;
        bool testSucceeded = false;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "App"));
            File.WriteAllText(Path.Combine(root, "App", "App.csproj"),
                """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
            File.WriteAllText(Path.Combine(root, "App", "Worker.cs"),
                "namespace App;\npublic class Worker { public void Run() { } }");
            string executable = FindMcpExecutable();
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Phoenix long arguments",
                Command = executable,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                Arguments = ["--workspace-root", root, "--standalone"],
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await using McpClient client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
            JsonElement capabilities = await Call("server_capabilities", []);
            while (capabilities.GetProperty("index").GetProperty("state").GetString() != "ready")
            {
                await Task.Delay(100, timeout.Token);
                capabilities = await Call("server_capabilities", []);
            }

            var tooLong = new List<string>();
            string[] longValues =
            [
                new string('x', 34_000), new string('(', 65_536),
                " " + string.Concat(Enumerable.Repeat(@"a\", 40_000)) + "b ",
                $"[\"{new string('k', 65_000)}\"]", string.Join(',', Enumerable.Range(10_000, 11_000)),
            ];
            foreach (McpClientTool tool in await client.ListToolsAsync(cancellationToken: timeout.Token))
            {
                JsonElement properties = tool.JsonSchema.GetProperty("properties");
                Dictionary<string, object?> required = tool.JsonSchema.TryGetProperty("required", out JsonElement names)
                    ? names.EnumerateArray().Select(name => name.GetString()!)
                        .ToDictionary(name => name, name => ValidValue(properties.GetProperty(name)))
                    : [];
                // Without a hit, the answer repeats the filters.
                if (tool.Name == "search_symbol") required["query"] = "Missing";
                // Without a symbol, these tools do not look at their other arguments.
                if (properties.TryGetProperty("name", out _)) required["name"] = "Worker";
                if (tool.Name == "source_context") (required["path"], required["spans"]) = ("App/Worker.cs", "1");
                foreach (JsonProperty parameter in properties.EnumerateObject()
                             .Where(property => SchemaType(property.Value) == "string"))
                    foreach (string value in longValues)
                    {
                        var arguments = new Dictionary<string, object?>(required) { [parameter.Name] = value };
                        // Another selector beside one of these is refused before the answer repeats it.
                        if (parameter.Name is "symbolId" or "documentationCommentId")
                            foreach (string selector in new[] { "name", "path", "spans" }) arguments.Remove(selector);
                        CallToolResult result = await client.CallToolAsync(tool.Name, arguments,
                            cancellationToken: timeout.Token);
                        int bytes = Json.Utf8Bytes(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
                        if (bytes > Json.HardBudgetBytes) tooLong.Add($"{tool.Name} {parameter.Name} {value[..3]}: {bytes}");
                    }
            }
            Assert.True(tooLong.Count == 0, string.Join("\n", tooLong));
            // This looks like a list, but the first character of its item is only half of one.
            JsonElement half = await Call("refresh_index",
                new() { ["force"] = $"[\"\\uD800{new string('x', 65_536)}\"]" });
            Assert.Equal("bad_request", half.GetProperty("error").GetString());
            Assert.True(half.GetProperty("argumentsTruncated").GetBoolean());
            Assert.Equal("bad_request", (await Call("search_symbol",
                new() { ["query"] = "Worker", ["kinds"] = @"[""\uD800""]" })).GetProperty("error").GetString());
            Assert.Equal("bad_request", (await Call("batch_outline",
                new() { ["paths"] = @"[""\uD800""]" })).GetProperty("error").GetString());

            using Process process = Process.GetProcessById(
                capabilities.GetProperty("runtime").GetProperty("processId").GetInt32());
            await client.DisposeAsync();
            await client.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            testSucceeded = true;

            async Task<JsonElement> Call(string tool, Dictionary<string, object?> arguments) => ParseContent(
                await client.CallToolAsync(tool, arguments, cancellationToken: timeout.Token));
        }
        finally
        {
            ExternalProcessWorkspaceCleanup.DeleteAfterSuccess(testSucceeded, root);
        }
    }

    private static object? ValidValue(JsonElement schema)
    {
        return SchemaType(schema) switch
        {
            "string" => "x",
            "integer" => 1,
            "number" => 1.0,
            "boolean" => true,
            "array" => Array.Empty<object>(),
            "object" => new Dictionary<string, object?>(),
            _ => null,
        };
    }

    private static object InvalidValue(JsonElement schema) =>
        SchemaType(schema) switch
        {
            "string" => 42,
            "integer" or "number" or "boolean" or "array" or "object" => "invalid",
            _ => "invalid",
        };

    private static string? SchemaType(JsonElement schema)
    {
        JsonElement type = schema.GetProperty("type");
        return type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray()
                .Select(value => value.GetString())
                .FirstOrDefault(value => value != "null")
            : type.GetString();
    }

    private static JsonElement ParseError(CallToolResult result)
    {
        Assert.True(result.IsError is true);
        return ParseContent(result);
    }

    private static JsonElement ParseContent(CallToolResult result)
    {
        TextContentBlock text = Assert.IsType<TextContentBlock>(
            Assert.Single(result.Content));
        return JsonDocument.Parse(text.Text).RootElement.Clone();
    }

    private static string FindMcpExecutable()
    {
        string repository = FindRepositoryRoot();
        string configuration = new DirectoryInfo(AppContext.BaseDirectory)
            .Parent?.Name ?? "Debug";
        string executable = Path.Combine(
            repository,
            "src",
            "CodeNav.Mcp",
            "bin",
            configuration,
            "net10.0",
            OperatingSystem.IsWindows()
                ? "PhoenixCodeNav.Mcp.exe"
                : "PhoenixCodeNav.Mcp");
        Assert.True(File.Exists(executable), $"MCP apphost missing: {executable}");
        return executable;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "PhoenixCodeNav.sln")))
            directory = directory.Parent;
        return directory?.FullName ??
               throw new InvalidOperationException("Could not locate PhoenixCodeNav.sln.");
    }
}
