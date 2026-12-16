using System.Security.Cryptography;
using System.Text;

namespace IdePlusPlus.Headless;

/// <summary>The git commands the headless host runs, each as an argument list against one directory.</summary>
public sealed class GitCli
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromMinutes(5);

    public Task<ProcessResult> RunAsync(string directory, CancellationToken cancellationToken, params string[] arguments) =>
        RunAsync(directory, DefaultTimeout, cancellationToken, arguments);

    public Task<ProcessResult> RunAsync(string directory, TimeSpan timeout, CancellationToken cancellationToken, params string[] arguments) =>
        ProcessRunner.RunAsync(
            "git",
            ["-c", "core.quotepath=false", "-c", "core.longpaths=true", "-C", directory, .. arguments],
            directory,
            timeout,
            cancellationToken);

    public async Task<string> RequireAsync(string directory, CancellationToken cancellationToken, params string[] arguments)
    {
        var result = await RunAsync(directory, cancellationToken, arguments).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new HeadlessException($"git {string.Join(' ', arguments)} failed: {ProcessRunner.Tail(result.Output, 2000)}");
        }

        return result.Output.Trim();
    }

    public Task<ProcessResult> FetchAsync(string directory, string remote, CancellationToken cancellationToken) =>
        RunAsync(directory, NetworkTimeout, cancellationToken, "fetch", "--prune", remote);

    public Task<ProcessResult> PushAsync(string directory, string branch, CancellationToken cancellationToken) =>
        RunAsync(directory, NetworkTimeout, cancellationToken, "push", "-u", "origin", $"refs/heads/{branch}:refs/heads/{branch}");

    /// <summary>The commit a ref names, or null when it names nothing.</summary>
    public async Task<string?> ResolveCommitAsync(string directory, string reference, CancellationToken cancellationToken)
    {
        var result = await RunAsync(directory, cancellationToken, "rev-parse", "--verify", "--quiet", reference + "^{commit}").ConfigureAwait(false);
        return result.Succeeded ? result.Output.Trim() : null;
    }

    /// <summary>
    /// Stages everything in the worktree (new files included, ignored ones not) and returns the staged diff against
    /// <paramref name="baseCommit"/>: what the reviewer sees and what a commit would hold, together with work already
    /// committed on the branch.
    /// </summary>
    public async Task<StagedDiff> StageAndDiffAsync(string worktree, string baseCommit, CancellationToken cancellationToken)
    {
        await RequireAsync(worktree, cancellationToken, "add", "--all").ConfigureAwait(false);
        var diff = await RunAsync(worktree, cancellationToken, "diff", "--cached", "--binary", "--no-color", "--no-ext-diff", baseCommit).ConfigureAwait(false);
        if (!diff.Succeeded)
        {
            throw new HeadlessException($"git diff failed: {ProcessRunner.Tail(diff.Output, 2000)}");
        }

        var stat = await RunAsync(worktree, cancellationToken, "diff", "--cached", "--stat", "--no-color", baseCommit).ConfigureAwait(false);
        var uncommitted = await RunAsync(worktree, cancellationToken, "diff", "--cached", "--quiet").ConfigureAwait(false);
        return new StagedDiff(diff.Output, stat.Succeeded ? stat.Output.Trim() : "", HashOf(diff.Output), HasUncommitted: uncommitted.ExitCode == 1);
    }

    /// <summary>The first 16 hex digits of the diff's SHA-256: enough to tell two diffs apart, short enough to read out.</summary>
    public static string HashOf(string diff)
    {
        var normalised = diff.Replace("\r\n", "\n").TrimEnd('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalised)))[..16].ToLowerInvariant();
    }
}

public sealed record StagedDiff(string Diff, string Stat, string Hash, bool HasUncommitted)
{
    public bool IsEmpty => Diff.Trim().Length == 0;
}

/// <summary>A failure to report to the caller as it is, without a stack trace.</summary>
public sealed class HeadlessException(string message) : Exception(message);
