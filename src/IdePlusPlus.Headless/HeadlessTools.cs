using System.ComponentModel;
using IdePlusPlus.Copilot.Core;
using ModelContextProtocol.Server;

namespace IdePlusPlus.Headless;

/// <summary>
/// The MCP surface. Reads are marked ReadOnly; propose, revise and stop change state but nothing anyone else sees;
/// apply, push, pull request and discard are Destructive, so a client that gates on annotations asks about each one.
/// Destructive is set explicitly everywhere: unset, it reads as true.
/// </summary>
[McpServerToolType]
public sealed class HeadlessTools(HeadlessConfig config, ProposalService proposals, GitCli git, WorkspaceCloner clones)
{
    private const int MaxWaitSeconds = 600;
    private const int DefaultProposeWaitSeconds = 240;
    private readonly WorkspaceFileReader _reader = new();

    [McpServerTool(Name = "list_workspaces", ReadOnly = true, Destructive = false)]
    [Description("The repositories IDE++ headless can work on: name, path, the ref proposals start from and its commit, and the checks run after each proposal. Also says if the setup has a problem.")]
    public async Task<string> ListWorkspaces(CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        foreach (var problem in config.Problems())
        {
            lines.Add("Setup problem: " + problem);
        }

        foreach (var workspace in config.Workspaces)
        {
            if (clones.Status(workspace) is { } cloneStatus)
            {
                lines.Add($"{workspace.Name}: {workspace.Path}, {cloneStatus}.");
                continue;
            }

            var head = Directory.Exists(workspace.Path)
                ? await git.ResolveCommitAsync(workspace.Path, workspace.BaseRef, cancellationToken)
                : null;
            lines.Add($"{workspace.Name}: {workspace.Path}, proposals start from {workspace.BaseRef} ({(head is null ? "not found" : head[..10])}), "
                      + $"checks: {(workspace.Checks.Count == 0 ? "none" : string.Join("; ", workspace.Checks))}"
                      + (workspace.AllowBuildFileEdits ? ", build-file edits allowed" : ""));
        }

        lines.Add($"Model: {config.Provider} {config.Model}{(config.Provider == "openai" ? $" at {config.BaseUrl}" : "")}.");
        return string.Join('\n', lines);
    }

    [McpServerTool(Name = "read_file", ReadOnly = true, Destructive = false)]
    [Description("Read a file from a workspace, or from a proposal's worktree when 'proposal' is given. Lines come back numbered ('12: ...'); the numbers are not part of the file.")]
    public string ReadFile(
        [Description("Workspace name, from list_workspaces.")] string workspace,
        [Description("Path relative to the repository root, e.g. FamRestApi/Controllers/V1/OrdersController.cs")] string file,
        [Description("Optional 1-based line to start from.")] int? offset = null,
        [Description("Optional most lines to return.")] int? limit = null,
        [Description("Optional proposal id: read the file as that proposal has changed it.")] string? proposal = null) =>
        Guard(() => _reader.ReadFile(Root(workspace, proposal), file, offset, limit));

    [McpServerTool(Name = "list_files", ReadOnly = true, Destructive = false)]
    [Description("List files and folders in a workspace or a proposal's worktree (bin, obj, .git and .vs left out).")]
    public string ListFiles(
        [Description("Workspace name.")] string workspace,
        [Description("Optional folder relative to the repository root.")] string? directory = null,
        [Description("Include nested folders. Default false.")] bool recursive = false,
        [Description("Optional proposal id.")] string? proposal = null) =>
        Guard(() => _reader.ListFiles(Root(workspace, proposal), directory, recursive));

    [McpServerTool(Name = "search_text", ReadOnly = true, Destructive = false)]
    [Description("Search every file's text in a workspace (or a proposal's worktree) for a word, name or regular expression. Returns file:line matches.")]
    public string SearchText(
        [Description("Workspace name.")] string workspace,
        [Description("Text or regular expression to find.")] string pattern,
        [Description("Treat pattern as a .NET regular expression. Default false.")] bool regex = false,
        [Description("Default false.")] bool caseSensitive = false,
        [Description("Optional globs, e.g. *.cs;*.razor")] string? include = null,
        [Description("Optional folder to search under.")] string? directory = null,
        [Description("Optional most matches to return.")] int? maxResults = null,
        [Description("Optional proposal id.")] string? proposal = null,
        CancellationToken cancellationToken = default) =>
        Guard(() => _reader.SearchText(Root(workspace, proposal), pattern, regex, caseSensitive, include, directory, maxResults, cancellationToken));

    [McpServerTool(Name = "find_files", ReadOnly = true, Destructive = false)]
    [Description("Find files by name in a workspace (or a proposal's worktree), with globs such as *Controller.cs or **/appsettings*.json.")]
    public string FindFiles(
        [Description("Workspace name.")] string workspace,
        [Description("Glob, or several separated by ';'.")] string pattern,
        [Description("Optional folder to search under.")] string? directory = null,
        [Description("Optional proposal id.")] string? proposal = null,
        CancellationToken cancellationToken = default) =>
        Guard(() => _reader.FindFiles(Root(workspace, proposal), pattern, directory, cancellationToken));

    [McpServerTool(Name = "git_log", ReadOnly = true, Destructive = false)]
    [Description("Recent commits on a workspace's base ref, optionally only those touching one path.")]
    public async Task<string> GitLog(
        [Description("Workspace name.")] string workspace,
        [Description("Optional file or folder relative to the repository root.")] string? path = null,
        [Description("How many commits, default 20, at most 100.")] int maxCount = 20,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var ws = RequireWorkspace(workspace);
            List<string> args = ["log", "--no-color", $"-n{Math.Clamp(maxCount, 1, 100)}", "--date=short", "--format=%h %ad %an  %s", ws.BaseRef];
            if (!string.IsNullOrWhiteSpace(path))
            {
                args.AddRange(["--", path]);
            }

            var result = await git.RunAsync(ws.Path, cancellationToken, [.. args]);
            return result.Succeeded ? (result.Output.Trim().Length == 0 ? "No commits." : result.Output.Trim()) : "git log failed: " + ProcessRunner.Tail(result.Output, 1500);
        }
        catch (HeadlessException ex)
        {
            return ex.Message;
        }
    }

    [McpServerTool(Name = "git_show", ReadOnly = true, Destructive = false)]
    [Description("One commit in a workspace: its message, the files it changed and its diff (capped).")]
    public async Task<string> GitShow(
        [Description("Workspace name.")] string workspace,
        [Description("Commit hash or ref.")] string revision,
        [Description("Optional file or folder to limit the diff to.")] string? path = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var ws = RequireWorkspace(workspace);
            if (string.IsNullOrWhiteSpace(revision) || revision.TrimStart().StartsWith('-'))
            {
                return "A commit hash or ref is required.";
            }

            List<string> args = ["show", "--no-color", "--stat", "--patch", revision.Trim()];
            if (!string.IsNullOrWhiteSpace(path))
            {
                args.AddRange(["--", path]);
            }

            var result = await git.RunAsync(ws.Path, cancellationToken, [.. args]);
            if (!result.Succeeded)
            {
                return "git show failed: " + ProcessRunner.Tail(result.Output, 1500);
            }

            var output = result.Output;
            return output.Length <= 30_000 ? output : output[..30_000] + $"\n[{output.Length - 30_000} more characters not shown; pass a path to narrow it]";
        }
        catch (HeadlessException ex)
        {
            return ex.Message;
        }
    }

    [McpServerTool(Name = "list_proposals", ReadOnly = true, Destructive = false)]
    [Description("Proposed fixes, newest first: id, workspace, status, branch, ticket and summary.")]
    public string ListProposals([Description("Optional workspace name to filter by.")] string? workspace = null)
    {
        var all = proposals.List(workspace);
        return all.Count == 0
            ? "No proposals yet."
            : string.Join('\n', all.Take(50).Select(p => ProposalReport.OneLine(p, proposals.IsRunning(p.Id))));
    }

    [McpServerTool(Name = "get_proposal", ReadOnly = true, Destructive = false)]
    [Description("One proposal: status, the worker's summary, plan, risks and tests, the workspace checks, the diff and its hash. Waits up to waitSeconds for a running one to finish.")]
    public async Task<string> GetProposal(
        [Description("Proposal id.")] string id,
        [Description("Seconds to wait for a running proposal, 0 to 600. Default 0.")] int waitSeconds = 0,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var proposal = await proposals.WaitAsync(id, TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, MaxWaitSeconds)), cancellationToken);
            return Report(proposal);
        }
        catch (HeadlessException ex)
        {
            return ex.Message;
        }
    }

    [McpServerTool(Name = "propose_fix", ReadOnly = false, Destructive = false)]
    [Description("Start IDE++'s own agent on a fix, in a new git worktree and branch of its own (nobody's checkout is touched). It reads the code, edits, builds and tests, then the workspace checks run. Returns the result, or 'still running' when waitSeconds runs out: then call get_proposal to wait more. Show the user the plan, checks, diff and diff hash before anything is applied.")]
    public async Task<string> ProposeFix(
        [Description("Workspace name, from list_workspaces.")] string workspace,
        [Description("What is wrong, what to change and where, and why. Include the evidence (file and line, log line, ticket note). The more precise, the better the fix.")] string goal,
        [Description("Optional ticket number or reference, used in the branch name and commit.")] string? ticket = null,
        [Description("Optional git ref or commit to start from. Default: the workspace's base ref (fetched first when it is origin/...).")] string? baseRef = null,
        [Description("Seconds to wait for the worker, 0 to 600. Default 240.")] int waitSeconds = DefaultProposeWaitSeconds,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var proposal = await proposals.ProposeAsync(workspace, goal, ticket, baseRef, cancellationToken);
            proposal = await proposals.WaitAsync(proposal.Id, TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, MaxWaitSeconds)), cancellationToken);
            return Report(proposal);
        }
        catch (HeadlessException ex)
        {
            return ex.Message;
        }
    }

    [McpServerTool(Name = "revise_fix", ReadOnly = false, Destructive = false)]
    [Description("Revise a proposal with the user's feedback: a fresh worker in the same worktree, given the goal, the change so far and the feedback. Returns the new result (with a new diff hash), or 'still running'.")]
    public async Task<string> ReviseFix(
        [Description("Proposal id.")] string id,
        [Description("What the user wants changed, in their words.")] string feedback,
        [Description("Seconds to wait for the worker, 0 to 600. Default 240.")] int waitSeconds = DefaultProposeWaitSeconds,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var proposal = await proposals.ReviseAsync(id, feedback, cancellationToken);
            proposal = await proposals.WaitAsync(proposal.Id, TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, MaxWaitSeconds)), cancellationToken);
            return Report(proposal);
        }
        catch (HeadlessException ex)
        {
            return ex.Message;
        }
    }

    [McpServerTool(Name = "stop_proposal", ReadOnly = false, Destructive = false)]
    [Description("Stop a running proposal's worker. Its worktree stays as the worker left it, so it can be revised or discarded.")]
    public async Task<string> StopProposal([Description("Proposal id.")] string id, CancellationToken cancellationToken = default)
    {
        try
        {
            proposals.Stop(id);
            return Report(await proposals.WaitAsync(id, TimeSpan.FromSeconds(30), cancellationToken));
        }
        catch (HeadlessException ex)
        {
            return ex.Message;
        }
    }

    [McpServerTool(Name = "apply_fix", ReadOnly = false, Destructive = true)]
    [Description("Commit a proposal to its own branch, only after the user has said in this chat to apply it. Pass the diff hash the user was shown: if the diff has changed since, nothing is committed. Never pushes.")]
    public async Task<string> ApplyFix(
        [Description("Proposal id.")] string id,
        [Description("The diff hash shown to the user with the diff they approved.")] string diffHash,
        [Description("Optional commit subject; default the worker's summary.")] string? message = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var (proposal, note) = await proposals.ApplyAsync(id, diffHash, message, cancellationToken);
            return Report(proposal, note, includeDiff: false);
        }
        catch (HeadlessException ex)
        {
            return ex.Message;
        }
    }

    [McpServerTool(Name = "push_fix", ReadOnly = false, Destructive = true)]
    [Description("Push an applied proposal's branch (rosey/...) to origin, only when the user has said to. Never pushes master or any other branch.")]
    public async Task<string> PushFix([Description("Proposal id.")] string id, CancellationToken cancellationToken = default)
    {
        try
        {
            var (proposal, note) = await proposals.PushAsync(id, cancellationToken);
            return Report(proposal, note, includeDiff: false);
        }
        catch (HeadlessException ex)
        {
            return ex.Message;
        }
    }

    [McpServerTool(Name = "open_pull_request", ReadOnly = false, Destructive = true)]
    [Description("Open a GitHub pull request for a pushed proposal (through the gh CLI), only when the user has said to. For a TFS remote it says to use create_tfs_pull_request instead. Never merges.")]
    public async Task<string> OpenPullRequest(
        [Description("Proposal id.")] string id,
        [Description("Optional title; default the worker's summary.")] string? title = null,
        [Description("Optional body in markdown; default built from the plan, risks and tests.")] string? body = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var (proposal, note) = await proposals.OpenPullRequestAsync(id, title, body, cancellationToken);
            return Report(proposal, note, includeDiff: false);
        }
        catch (HeadlessException ex)
        {
            return ex.Message;
        }
    }

    [McpServerTool(Name = "discard_fix", ReadOnly = false, Destructive = true)]
    [Description("Drop a proposal: remove its worktree, and its local branch unless it was pushed. Its record is kept.")]
    public async Task<string> DiscardFix([Description("Proposal id.")] string id, CancellationToken cancellationToken = default)
    {
        try
        {
            var (proposal, note) = await proposals.DiscardAsync(id, cancellationToken);
            return Report(proposal, note, includeDiff: false);
        }
        catch (HeadlessException ex)
        {
            return ex.Message;
        }
    }

    private string Report(Proposal proposal, string? note = null, bool includeDiff = true)
    {
        var running = proposals.IsRunning(proposal.Id);
        return ProposalReport.Describe(proposal, includeDiff && !running ? proposals.LoadDiff(proposal.Id) : null, running, note);
    }

    private WorkspaceConfig RequireWorkspace(string name)
    {
        var workspace = config.FindWorkspace(name)
                        ?? throw new HeadlessException($"No workspace '{name}'. Configured: {string.Join(", ", config.Workspaces.Select(w => w.Name))}.");
        clones.EnsureReady(workspace);
        return workspace;
    }

    /// <summary>The folder a read works in: the workspace's clone, or a proposal's worktree.</summary>
    private string Root(string workspace, string? proposalId)
    {
        var ws = RequireWorkspace(workspace);
        if (string.IsNullOrWhiteSpace(proposalId))
        {
            return ws.Path;
        }

        var proposal = proposals.Get(proposalId.Trim());
        if (!string.Equals(proposal.Workspace, ws.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new HeadlessException($"Proposal {proposal.Id} is in workspace {proposal.Workspace}, not {ws.Name}.");
        }

        return Directory.Exists(proposal.Worktree)
            ? proposal.Worktree
            : throw new HeadlessException($"Proposal {proposal.Id}'s worktree is gone ({proposal.Status.ToString().ToLowerInvariant()}).");
    }

    private static string Guard(Func<string> read)
    {
        try
        {
            // WorkspaceFileReader is shared with the IDE++ window, where the root is "the open solution directory".
            return read().Replace("the open solution directory", "the workspace", StringComparison.Ordinal);
        }
        catch (HeadlessException ex)
        {
            return ex.Message;
        }
    }
}
