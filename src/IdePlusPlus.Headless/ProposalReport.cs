using System.Text;

namespace IdePlusPlus.Headless;

/// <summary>How a proposal reads to the calling model: enough to show a person and ask them to decide.</summary>
public static class ProposalReport
{
    public const int MaxDiffChars = 30_000;

    public static string Describe(Proposal proposal, string? diff, bool running, string? note = null)
    {
        var text = new StringBuilder();
        if (note is not null)
        {
            text.Append(note).Append("\n\n");
        }

        text.Append($"Proposal {proposal.Id} in {proposal.Workspace}: {Status(proposal, running)}\n");
        text.Append($"Branch {proposal.Branch}, from {proposal.BaseRef} ({Short(proposal.BaseCommit)})\n");
        if (proposal.Ticket is not null)
        {
            text.Append($"Ticket: {proposal.Ticket}\n");
        }

        if (running)
        {
            var minutes = (int)(DateTimeOffset.UtcNow - proposal.UpdatedUtc).TotalMinutes;
            text.Append($"\nThe worker is still running ({minutes} min since its last update). Call get_proposal with wait_seconds to wait for it.\n");
            return text.ToString();
        }

        if (proposal.Error is not null)
        {
            text.Append($"\nProblem: {proposal.Error}\n");
        }

        Section(text, "Summary", proposal.Summary);
        Section(text, "Plan", proposal.Plan);
        Section(text, "What to check", proposal.Risks);
        Section(text, "Builds and tests the worker ran", proposal.TestsRun);
        Section(text, "Not done or unsure", proposal.Unresolved);
        Section(text, "Worker's note (it never handed in)", proposal.WorkerNote);

        if (proposal.Checks.Count > 0)
        {
            text.Append("\nWorkspace checks:\n");
            foreach (var check in proposal.Checks)
            {
                text.Append($"- {(check.Passed ? "PASS" : "FAIL")}: {check.Command}\n");
                if (!check.Passed)
                {
                    text.Append(Indent(check.OutputTail)).Append('\n');
                }
            }
        }

        if (proposal.AppliedCommit is not null)
        {
            text.Append($"\nApplied as {Short(proposal.AppliedCommit)} (approved by {proposal.ApprovedBy})")
                .Append(proposal.PushedToOrigin ? ", pushed to origin" : ", not pushed")
                .Append(proposal.PullRequestUrl is null ? "" : $", pull request {proposal.PullRequestUrl}")
                .Append(".\n");
        }

        if (proposal.DiffHash is not null)
        {
            text.Append($"\nDiff hash: {proposal.DiffHash}");
            text.Append(proposal.HasUnappliedChanges
                ? " (apply_fix needs this exact hash; show it to the user with the diff)\n"
                : " (everything in it is already committed)\n");
        }

        if (!string.IsNullOrWhiteSpace(proposal.DiffStat))
        {
            text.Append("\nFiles changed:\n").Append(proposal.DiffStat).Append('\n');
        }

        if (!string.IsNullOrEmpty(diff))
        {
            text.Append("\nDiff against the base:\n");
            text.Append(diff.Length <= MaxDiffChars
                ? diff
                : diff[..MaxDiffChars] + $"\n[{diff.Length - MaxDiffChars} more characters not shown; read changed files with read_file and proposal={proposal.Id}]");
            text.Append('\n');
        }

        text.Append($"\nTokens so far: {proposal.PromptTokens:N0} in, {proposal.CompletionTokens:N0} out.\n");
        return text.ToString();
    }

    public static string OneLine(Proposal proposal, bool running) =>
        $"{proposal.Id}  {proposal.Workspace}  {Status(proposal, running)}  {proposal.Branch}"
        + (proposal.Ticket is null ? "" : $"  ticket {proposal.Ticket}")
        + $"  {Truncate(proposal.Summary ?? proposal.Goal, 90)}";

    private static string Status(Proposal proposal, bool running) =>
        running ? "running" : proposal.Status.ToString().ToLowerInvariant();

    private static void Section(StringBuilder text, string title, string? body)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            text.Append($"\n{title}:\n{body.Trim()}\n");
        }
    }

    private static string Indent(string text) => string.Join('\n', text.Split('\n').Select(l => "    " + l));

    private static string Short(string? commit) => commit is null ? "-" : commit.Length > 10 ? commit[..10] : commit;

    private static string Truncate(string text, int max)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length <= max ? line : line[..max] + "...";
    }
}
