using System.Collections.Concurrent;

namespace IdePlusPlus.Headless;

/// <summary>
/// Clones a workspace that names a <see cref="WorkspaceConfig.Remote"/> but has no folder yet, so a new user's first run
/// needs no git work by hand. The clone runs in the background into a sibling folder and is moved into place only when
/// it is complete; until then the workspace's tools say where it stands instead of working on half a repository.
/// </summary>
public sealed class WorkspaceCloner(HeadlessConfig config)
{
    /// <summary>How long a failed clone waits before the next tool call starts it again.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan CloneTimeout = TimeSpan.FromMinutes(45);

    private readonly ConcurrentDictionary<string, CloneState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private CancellationToken _stopping;

    private sealed class CloneState
    {
        public required DateTimeOffset Started { get; init; }
        public Task Task { get; set; } = Task.CompletedTask;
        public string? Error { get; set; }
    }

    /// <summary>Starts a clone for every workspace that needs one. Called once, when the server starts.</summary>
    public void StartMissing(CancellationToken stopping)
    {
        _stopping = stopping;
        lock (_gate)
        {
            foreach (var workspace in config.Workspaces.Where(NeedsClone))
            {
                Start(workspace);
            }
        }
    }

    /// <summary>Returns when the workspace's clone is there to work on; otherwise says why not, starting a clone if one is due.</summary>
    public void EnsureReady(WorkspaceConfig workspace)
    {
        lock (_gate)
        {
            EnsureReadyLocked(workspace);
        }
    }

    private void EnsureReadyLocked(WorkspaceConfig workspace)
    {
        _states.TryGetValue(workspace.Name, out var state);
        if (state is null || state.Task.IsCompleted && state.Error is null)
        {
            if (!NeedsClone(workspace))
            {
                return;
            }

            Start(workspace);
            throw new HeadlessException(
                $"Started cloning {workspace.Name} from {workspace.Remote} into {workspace.Path}. That takes a few minutes; try again then.");
        }

        if (!state.Task.IsCompleted)
        {
            throw new HeadlessException(
                $"{workspace.Name} is still being cloned from {workspace.Remote} into {workspace.Path} "
                + $"(started {Minutes(state.Started)}). Try again in a few minutes.");
        }

        if (DateTimeOffset.UtcNow - state.Started >= RetryAfter)
        {
            Start(workspace);
            throw new HeadlessException(
                $"Cloning {workspace.Name} failed last time ({state.Error}). Started it again; try again in a few minutes.");
        }

        throw new HeadlessException(
            $"Cloning {workspace.Name} from {workspace.Remote} failed: {state.Error} "
            + "It is tried again on the next request after two minutes. If it keeps failing, check this PC can reach the "
            + "server with git, and that the folder above it can be written to.");
    }

    /// <summary>A line for list_workspaces, or null when there is nothing to say.</summary>
    public string? Status(WorkspaceConfig workspace)
    {
        if (_states.TryGetValue(workspace.Name, out var state))
        {
            if (!state.Task.IsCompleted) return $"being cloned from {workspace.Remote} (started {Minutes(state.Started)})";
            if (state.Error is not null) return $"clone failed: {state.Error}";
        }

        return NeedsClone(workspace) ? $"not cloned yet; the first request clones it from {workspace.Remote}" : null;
    }

    /// <summary>Waits for any clone in progress. For tests.</summary>
    internal Task WhenIdleAsync() => Task.WhenAll(_states.Values.Select(s => s.Task));

    internal static bool NeedsClone(WorkspaceConfig workspace) =>
        workspace.Remote is not null
        && (!Directory.Exists(workspace.Path) || !Directory.EnumerateFileSystemEntries(workspace.Path).Any());

    private void Start(WorkspaceConfig workspace)
    {
        var state = new CloneState { Started = DateTimeOffset.UtcNow };
        state.Task = Task.Run(() => CloneAsync(workspace, state));
        _states[workspace.Name] = state;
    }

    private async Task CloneAsync(WorkspaceConfig workspace, CloneState state)
    {
        try
        {
            var target = Path.GetFullPath(workspace.Path);
            var parent = Path.GetDirectoryName(target) ?? throw new HeadlessException($"{target} has no parent folder.");
            Directory.CreateDirectory(parent);
            if (Directory.Exists(target))
            {
                // NeedsClone said it is empty. Git won't clone into it and Directory.Move won't replace it.
                Directory.Delete(target);
            }

            // Into a sibling first, moved into place when complete: a clone that dies half way leaves no folder that looks
            // like a workspace. A leftover from an earlier attempt is ours to remove.
            var staging = target + ".cloning";
            DeleteTree(staging);

            List<string> arguments = ["-c", "core.longpaths=true", "clone", "--origin", "origin"];
            foreach (var setting in workspace.RemoteGitConfig)
            {
                if (GitSetting.TryParse(setting, out var key, out var value))
                {
                    // --config lands in the new clone's own config and already applies to the clone's fetch.
                    arguments.AddRange(["--config", $"{key}={value}"]);
                }
            }

            arguments.AddRange(["--", workspace.Remote!, staging]);
            var result = await ProcessRunner.RunAsync("git", arguments, parent, CloneTimeout, _stopping).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                DeleteTree(staging);
                state.Error = ProcessRunner.Tail(result.Output.Trim(), 600);
                return;
            }

            Directory.Move(staging, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HeadlessException or OperationCanceledException)
        {
            state.Error = ex.Message;
        }
    }

    private static void DeleteTree(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            // git marks pack files read-only, which Directory.Delete refuses.
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }

    private static string Minutes(DateTimeOffset started)
    {
        var minutes = (int)(DateTimeOffset.UtcNow - started).TotalMinutes;
        return minutes < 1 ? "under a minute ago" : minutes == 1 ? "a minute ago" : $"{minutes} minutes ago";
    }
}
