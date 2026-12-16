using System.Text.Json;
using IdePlusPlus.Copilot.Core;

namespace IdePlusPlus.Headless;

/// <summary>
/// One repository the headless host may work on. Everything here is written by a person: the model can pick a
/// workspace by name, never add one, and never add a command to <see cref="Checks"/>.
/// </summary>
public sealed class WorkspaceConfig
{
    public string Name { get; set; } = "";

    /// <summary>The clone the host works from. Proposals never edit it: each one gets a worktree of its own.</summary>
    public string Path { get; set; } = "";

    /// <summary>What a proposal starts from when the caller names nothing else. An <c>origin/...</c> ref is fetched first.</summary>
    public string BaseRef { get; set; } = "origin/master";

    /// <summary>Commands run in the worktree after the worker finishes (through cmd.exe), each a pass or a fail.</summary>
    public List<string> Checks { get; set; } = [];

    /// <summary>Whether the worker may edit .csproj, .props, .sln, nuget.config and the like. An edit to one can make the next
    /// build run a command, so it is off unless a person turns it on for this workspace.</summary>
    public bool AllowBuildFileEdits { get; set; }

    /// <summary>The branch a pull request targets when the base is not an <c>origin/...</c> ref. Default master.</summary>
    public string PullRequestBase { get; set; } = "master";
}

public sealed class HeadlessConfig
{
    public static string DefaultDataRoot =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IdePlusPlus", "headless");

    public static string DefaultConfigPath => System.IO.Path.Combine(DefaultDataRoot, "headless.json");

    /// <summary>anthropic or openrouter.</summary>
    public string Provider { get; set; } = "anthropic";

    public string Model { get; set; } = "claude-sonnet-5-5";

    public ChatEffort Effort { get; set; } = ChatEffort.High;

    /// <summary>Model requests one worker run may make.</summary>
    public int MaxIterations { get; set; } = 60;

    /// <summary>Wall-clock cap on one worker run, checks included.</summary>
    public int ProposalTimeoutMinutes { get; set; } = 40;

    /// <summary>Where proposals, logs and (unless <see cref="WorktreeRoot"/> is set) worktrees live.</summary>
    public string? DataRoot { get; set; }

    /// <summary>Where worktrees go. Keep it short: a deep repository built inside a long path can pass Windows' 260-character limit.</summary>
    public string? WorktreeRoot { get; set; }

    public List<WorkspaceConfig> Workspaces { get; set; } = [];

    public string EffectiveDataRoot => string.IsNullOrWhiteSpace(DataRoot) ? DefaultDataRoot : DataRoot!;

    public string EffectiveWorktreeRoot =>
        string.IsNullOrWhiteSpace(WorktreeRoot) ? System.IO.Path.Combine(EffectiveDataRoot, "worktrees") : WorktreeRoot!;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static HeadlessConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"No headless config at {path}. Create it (see docs/headless-mcp-host.md in the IDE++ repository) and run 'IdePlusPlus.Headless.exe doctor'.",
                path);
        }

        var config = JsonSerializer.Deserialize<HeadlessConfig>(File.ReadAllText(path), Json)
                     ?? throw new InvalidDataException($"{path} is empty.");
        config.Normalise();
        return config;
    }

    public static HeadlessConfig Parse(string json)
    {
        var config = JsonSerializer.Deserialize<HeadlessConfig>(json, Json) ?? throw new InvalidDataException("Empty config.");
        config.Normalise();
        return config;
    }

    private void Normalise()
    {
        Workspaces = [.. Workspaces.Where(w => w is not null)];
        foreach (var workspace in Workspaces)
        {
            workspace.Name = workspace.Name.Trim();
            workspace.Path = workspace.Path.Trim();
            workspace.BaseRef = string.IsNullOrWhiteSpace(workspace.BaseRef) ? "origin/master" : workspace.BaseRef.Trim();
            workspace.Checks = [.. workspace.Checks.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim())];
        }

        MaxIterations = Math.Clamp(MaxIterations, 5, 200);
        ProposalTimeoutMinutes = Math.Clamp(ProposalTimeoutMinutes, 5, 240);
    }

    /// <summary>What is wrong with this config, one line each. Empty means usable.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (Provider is not ("anthropic" or "openrouter"))
        {
            problems.Add($"Provider '{Provider}' is not supported here: use anthropic or openrouter.");
        }

        if (string.IsNullOrWhiteSpace(Model))
        {
            problems.Add("Model is empty.");
        }

        if (Workspaces.Count == 0)
        {
            problems.Add("No workspaces: add at least one under Workspaces.");
        }

        foreach (var group in Workspaces.GroupBy(w => w.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            problems.Add($"Workspace name '{group.Key}' is used {group.Count()} times.");
        }

        foreach (var workspace in Workspaces)
        {
            if (workspace.Name.Length == 0)
            {
                problems.Add("A workspace has no Name.");
            }

            if (workspace.Path.Length == 0 || !System.IO.Path.IsPathFullyQualified(workspace.Path))
            {
                problems.Add($"Workspace '{workspace.Name}': Path must be a full path.");
            }
            else if (!Directory.Exists(workspace.Path))
            {
                problems.Add($"Workspace '{workspace.Name}': {workspace.Path} does not exist.");
            }
        }

        return problems;
    }

    public WorkspaceConfig? FindWorkspace(string? name) =>
        Workspaces.FirstOrDefault(w => string.Equals(w.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
}
