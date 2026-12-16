using System.Diagnostics;
using System.Runtime.CompilerServices;
using IdePlusPlus.Copilot.Core;

namespace IdePlusPlus.Headless.Tests;

/// <summary>Replays scripted model turns in order; every request is recorded.</summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private readonly Queue<IReadOnlyList<ChatStreamEvent>> _turns;

    public ScriptedChatClient(params IReadOnlyList<ChatStreamEvent>[] turns) => _turns = new(turns);

    public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

    /// <summary>When set, each turn waits for it first: lets a test hold a worker mid-run.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public void Enqueue(params IReadOnlyList<ChatStreamEvent>[] turns)
    {
        foreach (var turn in turns)
        {
            _turns.Enqueue(turn);
        }
    }

    public async IAsyncEnumerable<ChatStreamEvent> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        string model,
        IReadOnlyList<ToolDefinition>? tools = null,
        ChatEffort effort = ChatEffort.None,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Requests.Add([.. messages]);
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        if (_turns.Count == 0)
        {
            yield return new TextDelta("Nothing more to do.");
            yield break;
        }

        foreach (var streamEvent in _turns.Dequeue())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return streamEvent;
        }
    }

    public static ToolCallDelta Call(string name, string argumentsJson, int index = 0) =>
        new(index, $"call-{Guid.NewGuid():N}", name, argumentsJson);
}

/// <summary>A throwaway git repository with one commit, cleaned up afterwards.</summary>
internal sealed class TempRepo : IDisposable
{
    public TempRepo()
    {
        Root = Path.Combine(Path.GetTempPath(), $"idepp-headless-{Guid.NewGuid():N}"[..28]);
        Repo = Path.Combine(Root, "repo");
        Data = Path.Combine(Root, "data");
        Directory.CreateDirectory(Repo);
        Git("init", "--initial-branch=master");
        Git("config", "user.email", "test@example.com");
        Git("config", "user.name", "Test User");
        Git("config", "commit.gpgsign", "false");
        Git("config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(Repo, "Greeter.cs"), "class Greeter\r\n{\r\n    string Hello() => \"hello\";\r\n}\r\n");
        File.WriteAllText(Path.Combine(Repo, "App.csproj"), "<Project />\r\n");
        Git("add", "--all");
        Git("commit", "-m", "Initial");
    }

    public string Root { get; }
    public string Repo { get; }
    public string Data { get; }

    public HeadlessConfig Config(params string[] checks) => HeadlessConfig.Parse($$"""
        {
          "Provider": "anthropic",
          "Model": "test-model",
          "DataRoot": {{System.Text.Json.JsonSerializer.Serialize(Data)}},
          "Workspaces": [ { "Name": "Demo", "Path": {{System.Text.Json.JsonSerializer.Serialize(Repo)}}, "BaseRef": "master", "Checks": {{System.Text.Json.JsonSerializer.Serialize(checks)}} } ]
        }
        """);

    public string Git(params string[] arguments) => GitIn(Repo, arguments);

    public static string GitIn(string directory, params string[] arguments)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {output}");
        }

        return output.Trim();
    }

    public void Dispose()
    {
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(Root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }

            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a lingering handle on Windows shouldn't fail the run.
        }
    }
}
