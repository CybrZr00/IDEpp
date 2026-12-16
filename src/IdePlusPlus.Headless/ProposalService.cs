using System.Text;
using System.Text.RegularExpressions;
using IdePlusPlus.Copilot.Core;

namespace IdePlusPlus.Headless;

/// <summary>
/// The proposal lifecycle: make a worktree and branch, run IDE++'s headless agent loop in it, run the workspace's
/// checks, and stage the result as a diff with a hash. Then, each on the caller's say-so: revise, apply (commit, only
/// if the diff still has the hash the person was shown), push, open a pull request, discard. One worker runs at a
/// time; it keeps going after the call that started it returns, and <see cref="WaitAsync"/> picks it up.
/// </summary>
public sealed partial class ProposalService
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(20);

    private readonly HeadlessConfig _config;
    private readonly IChatClient _client;
    private readonly GitCli _git;
    private readonly ProposalStore _store;
    private readonly CancellationToken _hostStopping;
    private readonly object _gate = new();
    private Job? _job;

    private sealed record Job(string Id, CancellationTokenSource Stop, Task Run);

    private readonly WorkspaceCloner? _clones;

    public ProposalService(HeadlessConfig config, IChatClient client, GitCli git, ProposalStore store, CancellationToken hostStopping, WorkspaceCloner? clones = null)
    {
        _config = config;
        _client = client;
        _git = git;
        _store = store;
        _hostStopping = hostStopping;
        _clones = clones;
    }

    /// <summary>Anything left marked Running belonged to a host that has gone; its worktree is kept for a revision.</summary>
    public void RecoverInterrupted()
    {
        foreach (var proposal in _store.LoadAll().Where(p => p.Status == ProposalStatus.Running))
        {
            proposal.Status = ProposalStatus.Interrupted;
            proposal.Error = "The host stopped while the worker was running (Rosey closed or the PC restarted). revise_fix carries on from the worktree as it was left.";
            _store.Save(proposal);
        }
    }

    public IReadOnlyList<Proposal> List(string? workspace) =>
        [.. _store.LoadAll().Where(p => workspace is null || string.Equals(p.Workspace, workspace, StringComparison.OrdinalIgnoreCase))];

    public Proposal Get(string id) =>
        _store.Load(id) ?? throw new HeadlessException($"No proposal '{id}'. list_proposals shows the ones there are.");

    public async Task<Proposal> ProposeAsync(string workspaceName, string goal, string? ticket, string? baseRef, CancellationToken cancellationToken)
    {
        var workspace = RequireWorkspace(workspaceName);
        if (string.IsNullOrWhiteSpace(goal))
        {
            throw new HeadlessException("A goal is required: what is wrong, what to change and where.");
        }

        RefuseIfBusy();

        var reference = string.IsNullOrWhiteSpace(baseRef) ? workspace.BaseRef : baseRef.Trim();
        if (reference.StartsWith('-'))
        {
            throw new HeadlessException($"'{reference}' is not a git ref.");
        }

        if (reference.StartsWith("origin/", StringComparison.Ordinal))
        {
            var fetch = await _git.FetchAsync(workspace.Path, "origin", cancellationToken);
            if (!fetch.Succeeded)
            {
                throw new HeadlessException($"git fetch origin failed in {workspace.Path}: {ProcessRunner.Tail(fetch.Output, 1500)}");
            }
        }

        var baseCommit = await _git.ResolveCommitAsync(workspace.Path, reference, cancellationToken)
                         ?? throw new HeadlessException($"'{reference}' names no commit in {workspace.Name}.");

        var now = DateTimeOffset.UtcNow;
        var id = ProposalStore.NewId(now);
        var proposal = new Proposal
        {
            Id = id,
            Workspace = workspace.Name,
            Goal = goal.Trim(),
            Ticket = string.IsNullOrWhiteSpace(ticket) ? null : ticket.Trim(),
            BaseRef = reference,
            BaseCommit = baseCommit,
            Branch = BranchName(ticket, goal, id),
            Worktree = Path.Combine(_config.EffectiveWorktreeRoot, id),
            Status = ProposalStatus.Running,
            CreatedUtc = now,
        };

        Directory.CreateDirectory(_config.EffectiveWorktreeRoot);
        await _git.RequireAsync(workspace.Path, cancellationToken, "worktree", "add", "-b", proposal.Branch, proposal.Worktree, baseCommit);
        _store.Save(proposal);

        Start(proposal, workspace, "propose", WorkerPrompts.ProposeTask(proposal, workspace));
        return proposal;
    }

    public async Task<Proposal> ReviseAsync(string id, string feedback, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(feedback))
        {
            throw new HeadlessException("Feedback is required: what the reviewer wants changed.");
        }

        var proposal = Get(id);
        if (proposal.Status is ProposalStatus.Running or ProposalStatus.Discarded)
        {
            throw new HeadlessException($"Proposal {id} is {proposal.Status.ToString().ToLowerInvariant()}, so it can't be revised.");
        }

        var workspace = RequireWorkspace(proposal.Workspace);
        if (!Directory.Exists(proposal.Worktree))
        {
            throw new HeadlessException($"Proposal {id}'s worktree {proposal.Worktree} is gone, so it can't be revised. Start a new proposal.");
        }

        RefuseIfBusy();
        var current = await _git.StageAndDiffAsync(proposal.Worktree, proposal.BaseCommit, cancellationToken);
        proposal.Revisions.Add(new RevisionEntry(DateTimeOffset.UtcNow, feedback.Trim(), proposal.DiffHash));
        proposal.Status = ProposalStatus.Running;
        proposal.Error = null;
        _store.Save(proposal);

        Start(proposal, workspace, $"revise-{proposal.Revisions.Count}", WorkerPrompts.ReviseTask(proposal, workspace, current.Diff, feedback.Trim()));
        return proposal;
    }

    /// <summary>The proposal once its worker is done, or as it stands when <paramref name="wait"/> runs out.</summary>
    public async Task<Proposal> WaitAsync(string id, TimeSpan wait, CancellationToken cancellationToken)
    {
        Job? job;
        lock (_gate)
        {
            job = _job is { } current && current.Id == id ? current : null;
        }

        if (job is not null && wait > TimeSpan.Zero)
        {
            await Task.WhenAny(job.Run, Task.Delay(wait, cancellationToken));
        }

        return Get(id);
    }

    /// <summary>
    /// On shutdown the worker has already been told to stop; this gives it a moment to record where it got to before
    /// the process ends. Rosey allows a stdio server five seconds to exit before it kills it.
    /// </summary>
    public async Task DrainAsync(TimeSpan wait)
    {
        Job? job;
        lock (_gate)
        {
            job = _job;
        }

        if (job is { Run.IsCompleted: false })
        {
            await Task.WhenAny(job.Run, Task.Delay(wait));
        }
    }

    public bool IsRunning(string id)
    {
        lock (_gate)
        {
            return _job is { } job && job.Id == id && !job.Run.IsCompleted;
        }
    }

    public Proposal Stop(string id)
    {
        lock (_gate)
        {
            if (_job is not { } job || job.Id != id || job.Run.IsCompleted)
            {
                throw new HeadlessException($"Proposal {id} isn't running.");
            }

            job.Stop.Cancel();
        }

        return Get(id);
    }

    public async Task<(Proposal Proposal, string Note)> ApplyAsync(string id, string diffHash, string? message, CancellationToken cancellationToken)
    {
        var proposal = Get(id);
        if (proposal.Status is ProposalStatus.Running or ProposalStatus.Discarded)
        {
            throw new HeadlessException($"Proposal {id} is {proposal.Status.ToString().ToLowerInvariant()}, so there is nothing to apply.");
        }

        if (string.IsNullOrWhiteSpace(diffHash))
        {
            throw new HeadlessException("diffHash is required: the hash the user was shown with the diff they approved.");
        }

        var diff = await _git.StageAndDiffAsync(proposal.Worktree, proposal.BaseCommit, cancellationToken);
        if (!string.Equals(diff.Hash, diffHash.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new HeadlessException(
                $"Not applied: the diff's hash is now {diff.Hash}, not {diffHash.Trim()}, so it is not the change the user approved. "
                + "Show them the current diff (get_proposal) and ask again.");
        }

        if (!diff.HasUncommitted)
        {
            throw new HeadlessException($"Nothing new to apply: proposal {id}'s changes are already committed ({Short(proposal.AppliedCommit)}).");
        }

        var approver = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var messagePath = Path.Combine(_store.FolderOf(id), "commit-message.txt");
        File.WriteAllText(messagePath, CommitMessage(proposal, message, approver), new UTF8Encoding(false));
        var commit = await _git.RunAsync(proposal.Worktree, cancellationToken, [.. await IdentityAsync(proposal.Worktree, cancellationToken), "commit", "-F", messagePath]);
        if (!commit.Succeeded)
        {
            throw new HeadlessException($"git commit failed: {ProcessRunner.Tail(commit.Output, 2000)}");
        }

        proposal.AppliedCommit = await _git.RequireAsync(proposal.Worktree, cancellationToken, "rev-parse", "HEAD");
        proposal.ApprovedBy = approver;
        proposal.Status = ProposalStatus.Applied;
        proposal.HasUnappliedChanges = false;
        _store.Save(proposal);
        return (proposal, $"Committed {Short(proposal.AppliedCommit)} to {proposal.Branch} in the proposal's worktree. Nothing was pushed.");
    }

    public async Task<(Proposal Proposal, string Note)> PushAsync(string id, CancellationToken cancellationToken)
    {
        var proposal = Get(id);
        if (proposal.AppliedCommit is null || proposal.Status is ProposalStatus.Discarded or ProposalStatus.Running)
        {
            throw new HeadlessException($"Proposal {id} has nothing committed to push. apply_fix comes first.");
        }

        if (!proposal.Branch.StartsWith("rosey/", StringComparison.Ordinal))
        {
            throw new HeadlessException($"Refused: only rosey/* branches are pushed from here, and {proposal.Branch} isn't one.");
        }

        var push = await _git.PushAsync(proposal.Worktree, proposal.Branch, cancellationToken);
        if (!push.Succeeded)
        {
            throw new HeadlessException($"git push failed: {ProcessRunner.Tail(push.Output, 2000)}");
        }

        proposal.PushedToOrigin = true;
        if (!proposal.HasUnappliedChanges)
        {
            proposal.Status = ProposalStatus.Pushed;
        }

        _store.Save(proposal);
        var note = $"Pushed {proposal.Branch} ({Short(proposal.AppliedCommit)}) to origin.";
        return (proposal, proposal.HasUnappliedChanges ? note + " Changes made since the last apply_fix were not included." : note);
    }

    public async Task<(Proposal Proposal, string Note)> OpenPullRequestAsync(string id, string? title, string? body, CancellationToken cancellationToken)
    {
        var proposal = Get(id);
        if (!proposal.PushedToOrigin)
        {
            throw new HeadlessException($"Proposal {id}'s branch isn't on origin yet. push_fix comes first.");
        }

        if (proposal.PullRequestUrl is not null)
        {
            return (proposal, $"A pull request is already open: {proposal.PullRequestUrl}");
        }

        var workspace = RequireWorkspace(proposal.Workspace);
        var baseBranch = proposal.BaseRef.StartsWith("origin/", StringComparison.Ordinal) ? proposal.BaseRef["origin/".Length..] : workspace.PullRequestBase;
        var remote = await _git.RunAsync(proposal.Worktree, cancellationToken, "remote", "get-url", "origin");
        if (!remote.Succeeded || !remote.Output.Contains("github.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new HeadlessException(
                $"origin is not on GitHub ({remote.Output.Trim()}), so open the pull request with the TFS tools: "
                + $"create_tfs_pull_request with source branch {proposal.Branch}, target branch {baseBranch} and title "
                + $"\"{Subject(proposal, title)}\"; describe it from the proposal's plan, risks and checks.");
        }

        var bodyPath = Path.Combine(_store.FolderOf(id), "pull-request.md");
        File.WriteAllText(bodyPath, string.IsNullOrWhiteSpace(body) ? PullRequestBody(proposal) : body, new UTF8Encoding(false));
        var result = await ProcessRunner.RunAsync(
            "gh",
            ["pr", "create", "--head", proposal.Branch, "--base", baseBranch, "--title", Subject(proposal, title), "--body-file", bodyPath],
            proposal.Worktree,
            TimeSpan.FromMinutes(3),
            cancellationToken);
        if (!result.Succeeded)
        {
            throw new HeadlessException(result.ExitCode == -1 && result.Output.StartsWith("Could not start", StringComparison.Ordinal)
                ? "The GitHub CLI (gh) isn't installed or isn't on PATH, so no pull request was opened. The branch is pushed; open it on GitHub."
                : $"gh pr create failed: {ProcessRunner.Tail(result.Output, 2000)}");
        }

        proposal.PullRequestUrl = UrlPattern().Matches(result.Output).Select(m => m.Value).LastOrDefault() ?? result.Output.Trim();
        _store.Save(proposal);
        return (proposal, $"Opened {proposal.PullRequestUrl}");
    }

    public async Task<(Proposal Proposal, string Note)> DiscardAsync(string id, CancellationToken cancellationToken)
    {
        var proposal = Get(id);
        if (IsRunning(id))
        {
            throw new HeadlessException($"Proposal {id} is running. stop_proposal first.");
        }

        if (proposal.Status == ProposalStatus.Discarded)
        {
            return (proposal, $"Proposal {id} was already discarded.");
        }

        var workspace = RequireWorkspace(proposal.Workspace);
        var notes = new List<string>();
        if (Directory.Exists(proposal.Worktree))
        {
            var remove = await _git.RunAsync(workspace.Path, cancellationToken, "worktree", "remove", "--force", proposal.Worktree);
            notes.Add(remove.Succeeded ? "Removed the worktree." : $"Could not remove the worktree: {ProcessRunner.Tail(remove.Output, 500)}");
        }

        await _git.RunAsync(workspace.Path, cancellationToken, "worktree", "prune");
        if (proposal.PushedToOrigin)
        {
            notes.Add($"{proposal.Branch} is on origin and was left there.");
        }
        else
        {
            var delete = await _git.RunAsync(workspace.Path, cancellationToken, "branch", "-D", proposal.Branch);
            notes.Add(delete.Succeeded ? $"Deleted the local branch {proposal.Branch}." : $"Could not delete {proposal.Branch}: {ProcessRunner.Tail(delete.Output, 500)}");
        }

        proposal.Status = ProposalStatus.Discarded;
        _store.Save(proposal);
        return (proposal, string.Join(" ", notes));
    }

    public string? LoadDiff(string id) => _store.LoadDiff(id);

    private void RefuseIfBusy()
    {
        lock (_gate)
        {
            if (_job is { } job && !job.Run.IsCompleted)
            {
                throw new HeadlessException($"A worker is already running proposal {job.Id}. Wait for it (get_proposal) or stop it (stop_proposal) first.");
            }
        }
    }

    private void Start(Proposal proposal, WorkspaceConfig workspace, string label, string task)
    {
        lock (_gate)
        {
            var stop = CancellationTokenSource.CreateLinkedTokenSource(_hostStopping);
            var run = Task.Run(() => RunWorkerAsync(proposal.Id, workspace, label, task, stop.Token));
            _job = new Job(proposal.Id, stop, run);
        }
    }

    private async Task RunWorkerAsync(string id, WorkspaceConfig workspace, string label, string task, CancellationToken stop)
    {
        var proposal = Get(id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromMinutes(_config.ProposalTimeoutMinutes));

        var toolbox = new WorkerToolbox(proposal.Worktree, proposal.BaseCommit, workspace.AllowBuildFileEdits, _git);
        var loop = new HeadlessAgentLoop(
            _client,
            _config.Model,
            _config.Effort,
            toolbox.Definitions,
            toolbox.ExecuteAsync,
            onModelTurn: (reasoning, text) => _store.AppendTranscript(id, label, reasoning, text));

        List<ChatMessage> history =
        [
            new(ChatRole.System, WorkerPrompts.System(proposal, workspace)),
            new(ChatRole.User, task),
        ];

        try
        {
            var result = await loop.RunAsync(history, _config.MaxIterations, deadline.Token, () => toolbox.Submission is not null);
            proposal.PromptTokens += result.PromptTokens;
            proposal.CompletionTokens += result.CompletionTokens;
            Record(proposal, toolbox.Submission, result);

            foreach (var command in workspace.Checks)
            {
                deadline.Token.ThrowIfCancellationRequested();
                proposal.Checks.RemoveAll(c => c.Command == command);
                var check = await ProcessRunner.RunShellAsync(command, proposal.Worktree, CheckTimeout, deadline.Token);
                proposal.Checks.Add(new CheckResult(command, check.Succeeded, ProcessRunner.Tail(check.Output, 3000)));
            }

            await FinishAsync(proposal, error: null);
        }
        catch (OperationCanceledException)
        {
            var why = _hostStopping.IsCancellationRequested ? "interrupted"
                : stop.IsCancellationRequested ? "stopped"
                : $"ran past {_config.ProposalTimeoutMinutes} minutes";
            Record(proposal, toolbox.Submission, null);
            await FinishAsync(proposal, why);
        }
        catch (Exception ex)
        {
            Record(proposal, toolbox.Submission, null);
            await FinishAsync(proposal, ex.Message);
        }
    }

    private static void Record(Proposal proposal, WorkerSubmission? submission, HeadlessRunResult? result)
    {
        if (submission is not null)
        {
            proposal.Summary = submission.Summary;
            proposal.Plan = submission.Plan;
            proposal.Risks = submission.Risks;
            proposal.TestsRun = submission.TestsRun;
            proposal.Unresolved = submission.Unresolved;
            proposal.WorkerNote = null;
        }
        else if (result is not null)
        {
            var last = result.FinalText.Trim();
            proposal.WorkerNote = (result.HitIterationCap ? "The worker hit its step limit without handing in. " : "The worker stopped without handing in. ")
                                  + (last.Length > 3000 ? last[..3000] + " [cut]" : last);
        }
    }

    /// <summary>Stages the worktree, records the diff and its hash, and settles the status. Never throws: a run must always end recorded.</summary>
    private async Task FinishAsync(Proposal proposal, string? error)
    {
        try
        {
            var diff = await _git.StageAndDiffAsync(proposal.Worktree, proposal.BaseCommit, CancellationToken.None);
            _store.SaveDiff(proposal.Id, diff.Diff);
            proposal.DiffHash = diff.IsEmpty ? null : diff.Hash;
            proposal.DiffStat = diff.Stat;
            proposal.HasUnappliedChanges = diff.HasUncommitted;

            proposal.Status = error switch
            {
                "interrupted" => ProposalStatus.Interrupted,
                "stopped" => ProposalStatus.Stopped,
                not null => ProposalStatus.Failed,
                _ when diff.IsEmpty => ProposalStatus.Failed,
                _ when proposal.AppliedCommit is not null && !diff.HasUncommitted => proposal.PushedToOrigin ? ProposalStatus.Pushed : ProposalStatus.Applied,
                _ => ProposalStatus.Ready,
            };
            proposal.Error = error switch
            {
                "interrupted" => "The host stopped while the worker was running. revise_fix carries on from the worktree as it was left.",
                "stopped" => "Stopped on request. The worktree is as the worker left it.",
                not null => error,
                _ when diff.IsEmpty => "The worker changed nothing.",
                _ => null,
            };
        }
        catch (Exception ex)
        {
            proposal.Status = error == "interrupted" ? ProposalStatus.Interrupted : ProposalStatus.Failed;
            proposal.Error = (error is null ? "" : error + ". ") + $"Reading the worktree's diff failed: {ex.Message}";
        }

        _store.Save(proposal);
    }

    private WorkspaceConfig RequireWorkspace(string name)
    {
        var workspace = _config.FindWorkspace(name)
                        ?? throw new HeadlessException(
                            $"No workspace '{name}'. Configured: {string.Join(", ", _config.Workspaces.Select(w => w.Name))}.");
        _clones?.EnsureReady(workspace);
        return workspace;
    }

    /// <summary>
    /// "-c user.name=... -c user.email=..." when git has no identity for this user, so a first-time user's apply still
    /// commits. IDEPP_HEADLESS_GIT_NAME and _EMAIL (Rosey sets them from the signed-in user) say who; otherwise the Windows
    /// account. A configured identity always wins.
    /// </summary>
    private async Task<string[]> IdentityAsync(string worktree, CancellationToken cancellationToken)
    {
        var name = await _git.RunAsync(worktree, cancellationToken, "config", "user.name");
        var email = await _git.RunAsync(worktree, cancellationToken, "config", "user.email");
        var hasName = name.Succeeded && name.Output.Trim().Length > 0;
        var hasEmail = email.Succeeded && email.Output.Trim().Length > 0;
        if (hasName && hasEmail)
        {
            return [];
        }

        List<string> settings = [];
        if (!hasName)
        {
            var fallback = Environment.GetEnvironmentVariable("IDEPP_HEADLESS_GIT_NAME");
            settings.AddRange(["-c", $"user.name={(string.IsNullOrWhiteSpace(fallback) ? Environment.UserName : fallback.Trim())}"]);
        }

        if (!hasEmail)
        {
            var fallback = Environment.GetEnvironmentVariable("IDEPP_HEADLESS_GIT_EMAIL");
            var address = string.IsNullOrWhiteSpace(fallback) ? $"{Environment.UserName}@{Environment.UserDomainName}".ToLowerInvariant() : fallback.Trim();
            settings.AddRange(["-c", $"user.email={address}"]);
        }

        return [.. settings];
    }

    internal static string BranchName(string? ticket, string goal, string id)
    {
        var source = string.IsNullOrWhiteSpace(ticket) ? goal : "t" + ticket;
        var slug = string.Join('-', NonSlug().Split(source.ToLowerInvariant()).Where(w => w.Length > 0));
        if (slug.Length > 32)
        {
            slug = slug[..32].TrimEnd('-');
        }

        return $"rosey/{(slug.Length == 0 ? "fix" : slug)}-{id}";
    }

    private static string Subject(Proposal proposal, string? requested)
    {
        var subject = !string.IsNullOrWhiteSpace(requested) ? requested
            : !string.IsNullOrWhiteSpace(proposal.Summary) ? proposal.Summary
            : proposal.Goal;
        subject = subject!.Split('\n')[0].Trim();
        return subject.Length > 100 ? subject[..100] : subject;
    }

    internal static string CommitMessage(Proposal proposal, string? requested, string approver)
    {
        var message = new StringBuilder(Subject(proposal, requested)).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(proposal.Plan))
        {
            message.Append(proposal.Plan.Length > 3000 ? proposal.Plan[..3000] + "\n[cut]" : proposal.Plan).Append("\n\n");
        }

        if (!string.IsNullOrWhiteSpace(proposal.Ticket))
        {
            message.Append($"Ticket: {proposal.Ticket.Split('\n')[0].Trim()}\n");
        }

        message.Append($"Proposal: {proposal.Id} (Rosey, through IDE++ headless)\n");
        message.Append($"Approved-by: {approver}\n");
        return message.ToString();
    }

    private static string PullRequestBody(Proposal proposal)
    {
        var body = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(proposal.Ticket))
        {
            body.Append($"Ticket: {proposal.Ticket}\n\n");
        }

        body.Append("## What changed\n\n").Append(proposal.Plan ?? proposal.Goal).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(proposal.Risks))
        {
            body.Append("## What to check\n\n").Append(proposal.Risks).Append("\n\n");
        }

        if (!string.IsNullOrWhiteSpace(proposal.TestsRun))
        {
            body.Append("## Builds and tests run\n\n").Append(proposal.TestsRun).Append("\n\n");
        }

        if (!string.IsNullOrWhiteSpace(proposal.Unresolved))
        {
            body.Append("## Not done\n\n").Append(proposal.Unresolved).Append("\n\n");
        }

        body.Append($"Proposed by Rosey through IDE++ headless (proposal {proposal.Id}); applied with the approval of {proposal.ApprovedBy ?? "a person"}.\n");
        return body.ToString();
    }

    private static string Short(string? commit) => commit is null ? "-" : commit.Length > 10 ? commit[..10] : commit;

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonSlug();

    [GeneratedRegex(@"https://\S+")]
    private static partial Regex UrlPattern();
}
