using IdePlusPlus.Copilot.Core;

namespace IdePlusPlus.Shell.ToolPanes;

/// <summary>git_show's handler, in its own file for the same reason the template tools have theirs.</summary>
public sealed partial class CopilotChatPaneViewModel
{
    /// <summary>
    /// Read-only, but the revision goes on a git command line, so it is checked before git sees it.
    /// GitService already puts it after --end-of-options; refusing a leading '-' here as well means a
    /// git too old to know that flag still never reads it as an option, and the model is told why
    /// instead of getting git's own puzzling error.
    /// </summary>
    private async Task<(bool IsError, string Text)> RunGitShowAsync(
        string? revision, string? path, CancellationToken cancellationToken)
    {
        if (_solutionDirectory is null)
        {
            return (true, "No solution is open, so there is no repository to read a commit from.");
        }

        if (RefuseRevision(revision) is { } refusal)
        {
            return (true, refusal);
        }

        if (path is not null && WorkspaceFileReader.ResolveWithinRoot(_solutionDirectory, path) is null)
        {
            return (true, $"Refused: '{path}' resolves outside the open solution directory.");
        }

        var (success, output) = await _gitService.GetShowAsync(_solutionDirectory, revision!, path, cancellationToken);
        if (!success)
        {
            return (true, $"git show failed: {output.Trim()}");
        }

        if (output.Trim().Length == 0)
        {
            return (false, path is null
                ? $"Commit {revision} has no content to show."
                : $"Commit {revision} does not change '{path}'.");
        }

        return (false, ToolReports.Cap(output.TrimEnd(), GitTools.MaxOutputChars, "commit"));
    }

    /// <summary>Why a revision is refused, or null to let it through.</summary>
    internal static string? RefuseRevision(string? revision)
    {
        if (string.IsNullOrWhiteSpace(revision))
        {
            return "git_show requires a 'revision': a commit hash from git_log, a branch name, or HEAD~N.";
        }

        if (revision.Length > GitTools.MaxRevisionChars)
        {
            return $"Refused: a revision is at most {GitTools.MaxRevisionChars} characters.";
        }

        if (revision.StartsWith('-'))
        {
            return $"Refused: '{revision}' starts with '-', which git would read as an option rather than a revision.";
        }

        if (revision.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return "Refused: a revision cannot contain spaces or control characters.";
        }

        return null;
    }
}
