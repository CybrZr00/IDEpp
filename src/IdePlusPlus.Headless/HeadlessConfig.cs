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

    /// <summary>Where to clone the repository from when <see cref="Path"/> doesn't exist yet. The host starts the clone
    /// itself, in the background, and the workspace's tools say so until it is done. Empty: never clone.</summary>
    public string? Remote { get; set; }

    /// <summary>git settings ("key=value") for cloning <see cref="Remote"/>, which are then kept in that clone's own
    /// config for later fetches and pushes. For example http.https://tfs.example:8079.allowNTLMAuth=true.</summary>
    public List<string> RemoteGitConfig { get; set; } = [];
}

public sealed class HeadlessConfig
{
    public static string DefaultDataRoot =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IdePlusPlus", "headless");

    public static string DefaultConfigPath => System.IO.Path.Combine(DefaultDataRoot, "headless.json");

    /// <summary>The providers the worker can use. openai means any OpenAI-compatible endpoint, at <see cref="BaseUrl"/>.</summary>
    public static readonly IReadOnlyList<string> Providers = ["anthropic", "deepseek", "openrouter", "openai"];

    /// <summary>One of <see cref="Providers"/>. IDEPP_HEADLESS_PROVIDER overrides it.</summary>
    public string Provider { get; set; } = "anthropic";

    /// <summary>The model id. IDEPP_HEADLESS_MODEL overrides it. Empty: the provider's default, where it has one.</summary>
    public string Model { get; set; } = "";

    /// <summary>For the openai provider: the address that /chat/completions is added to, usually ending in /v1.
    /// IDEPP_HEADLESS_BASE_URL overrides it.</summary>
    public string? BaseUrl { get; set; }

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

    /// <summary>The model a provider gets when the config names none.</summary>
    public static string? DefaultModel(string provider) => provider switch
    {
        "anthropic" => "claude-sonnet-5-5",
        "deepseek" => "deepseek-v4-pro",
        _ => null,
    };

    /// <summary>Applies IDEPP_HEADLESS_PROVIDER, _MODEL and _BASE_URL. The app that starts the host (Rosey) sets them from
    /// the user's own choice, so one config file serves whoever runs it.</summary>
    public HeadlessConfig ApplyEnvironment(Func<string, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        if (read("IDEPP_HEADLESS_PROVIDER") is { Length: > 0 } provider) Provider = provider;
        if (read("IDEPP_HEADLESS_MODEL") is { Length: > 0 } model) Model = model;
        if (read("IDEPP_HEADLESS_BASE_URL") is { Length: > 0 } baseUrl) BaseUrl = baseUrl;
        Normalise();
        return this;
    }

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
        Provider = (Provider ?? "").Trim().ToLowerInvariant();
        Model = (Model ?? "").Trim();
        if (Model.Length == 0 && DefaultModel(Provider) is { } fallback)
        {
            Model = fallback;
        }

        BaseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? null : BaseUrl.Trim().TrimEnd('/');
        Workspaces = [.. Workspaces.Where(w => w is not null)];
        foreach (var workspace in Workspaces)
        {
            workspace.Name = workspace.Name.Trim();
            workspace.Path = workspace.Path.Trim();
            workspace.BaseRef = string.IsNullOrWhiteSpace(workspace.BaseRef) ? "origin/master" : workspace.BaseRef.Trim();
            workspace.Checks = [.. workspace.Checks.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim())];
            workspace.Remote = string.IsNullOrWhiteSpace(workspace.Remote) ? null : workspace.Remote.Trim();
            workspace.RemoteGitConfig = [.. workspace.RemoteGitConfig.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim())];
        }

        MaxIterations = Math.Clamp(MaxIterations, 5, 200);
        ProposalTimeoutMinutes = Math.Clamp(ProposalTimeoutMinutes, 5, 240);
    }

    /// <summary>What is wrong with this config, one line each. Empty means usable.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (!Providers.Contains(Provider))
        {
            problems.Add($"Provider '{Provider}' is not supported here: use {string.Join(", ", Providers)}.");
        }

        if (string.IsNullOrWhiteSpace(Model))
        {
            problems.Add($"Model is empty: {Provider} has no default, so name one.");
        }

        if (Provider == "openai"
            && (BaseUrl is null || !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
        {
            problems.Add("The openai provider needs BaseUrl: the address /chat/completions is added to, e.g. https://gateway.example/v1.");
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
            else if (!Directory.Exists(workspace.Path) && workspace.Remote is null)
            {
                problems.Add($"Workspace '{workspace.Name}': {workspace.Path} does not exist.");
            }

            foreach (var setting in workspace.RemoteGitConfig.Where(s => !GitSetting.TryParse(s, out _, out _)))
            {
                problems.Add($"Workspace '{workspace.Name}': RemoteGitConfig entry '{setting}' is not key=value.");
            }
        }

        return problems;
    }

    public WorkspaceConfig? FindWorkspace(string? name) =>
        Workspaces.FirstOrDefault(w => string.Equals(w.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>A "key=value" git setting from the config.</summary>
public static class GitSetting
{
    public static bool TryParse(string text, out string key, out string value)
    {
        var index = text.IndexOf('=');
        key = index > 0 ? text[..index].Trim() : "";
        value = index > 0 ? text[(index + 1)..].Trim() : "";
        // A key is section.name or section.subsection.name; no spaces, no leading dash (it goes after -c).
        return key.Length > 0 && key.Contains('.') && !key.StartsWith('-') && !key.Any(char.IsWhiteSpace);
    }
}
