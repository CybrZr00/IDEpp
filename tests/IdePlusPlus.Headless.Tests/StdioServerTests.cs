using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Headless.Tests;

/// <summary>Starts the real exe over stdio, as Rosey does, and talks MCP to it.</summary>
public sealed class StdioServerTests : IDisposable
{
    private readonly TempRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    private async Task<McpClient> ConnectAsync(CancellationToken cancellationToken)
    {
        var configPath = Path.Combine(_repo.Root, "headless.json");
        File.WriteAllText(configPath, $$"""
            {
              "Provider": "anthropic",
              "Model": "test-model",
              "DataRoot": {{JsonSerializer.Serialize(_repo.Data)}},
              "Workspaces": [ { "Name": "Demo", "Path": {{JsonSerializer.Serialize(_repo.Repo)}}, "BaseRef": "master" } ]
            }
            """);

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Path.Combine(AppContext.BaseDirectory, "IdePlusPlus.Headless.exe"),
            Arguments = ["mcp", "--config", configPath],
            Name = "ide",
            // Never the real key store in a test; the model is never called here.
            EnvironmentVariables = new Dictionary<string, string?> { ["ANTHROPIC_API_KEY"] = "not-a-real-key" },
            ShutdownTimeout = TimeSpan.FromSeconds(5),
        });
        return await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
    }

    private static async Task<string> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        var result = await client.CallToolAsync(tool, arguments, cancellationToken: cancellationToken);
        return string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
    }

    [Fact]
    public async Task TheExeServesItsToolsWithTheRiskEachCarries()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using var client = await ConnectAsync(timeout.Token);

        client.ServerInfo.ShouldNotBeNull().Name.ShouldBe("ide-plus-plus-headless");
        var tools = (await client.ListToolsAsync(cancellationToken: timeout.Token)).ToDictionary(t => t.Name, t => t.ProtocolTool.Annotations);

        string[] reads = ["list_workspaces", "read_file", "list_files", "search_text", "find_files", "git_log", "git_show", "list_proposals", "get_proposal"];
        string[] changes = ["propose_fix", "revise_fix", "stop_proposal"];
        string[] destructive = ["apply_fix", "push_fix", "open_pull_request", "discard_fix"];
        tools.Keys.Order().ShouldBe(reads.Concat(changes).Concat(destructive).Order());

        foreach (var name in reads)
        {
            tools[name].ShouldNotBeNull().ReadOnlyHint.ShouldBe(true, name);
            tools[name]!.DestructiveHint.ShouldBe(false, name);
        }

        foreach (var name in changes)
        {
            tools[name].ShouldNotBeNull().ReadOnlyHint.ShouldBe(false, name);
            tools[name]!.DestructiveHint.ShouldBe(false, name);
        }

        foreach (var name in destructive)
        {
            tools[name].ShouldNotBeNull().DestructiveHint.ShouldBe(true, name);
        }
    }

    [Fact]
    public async Task ReadsWorkAndRefusalsComeBackAsText()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using var client = await ConnectAsync(timeout.Token);

        (await CallAsync(client, "list_workspaces", [], timeout.Token)).ShouldContain("Demo:");
        (await CallAsync(client, "read_file", new() { ["workspace"] = "Demo", ["file"] = "Greeter.cs" }, timeout.Token)).ShouldContain("\"hello\"");
        (await CallAsync(client, "read_file", new() { ["workspace"] = "Demo", ["file"] = "../../outside.txt" }, timeout.Token)).ShouldContain("outside the workspace");
        (await CallAsync(client, "search_text", new() { ["workspace"] = "Demo", ["pattern"] = "Hello" }, timeout.Token)).ShouldContain("Greeter.cs");
        (await CallAsync(client, "git_log", new() { ["workspace"] = "Demo" }, timeout.Token)).ShouldContain("Initial");
        (await CallAsync(client, "get_proposal", new() { ["id"] = "..\\..\\x" }, timeout.Token)).ShouldContain("No proposal");
        (await CallAsync(client, "propose_fix", new() { ["workspace"] = "Nope", ["goal"] = "x" }, timeout.Token)).ShouldContain("No workspace 'Nope'");
        (await CallAsync(client, "list_proposals", [], timeout.Token)).ShouldBe("No proposals yet.");
    }
}
