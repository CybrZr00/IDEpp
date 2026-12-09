using System.Text.Json.Nodes;

namespace IdePlusPlus.Copilot.Core;

/// <summary>
/// Read-only git tools. Definitions only - the handler lives in the chat pane, which is where
/// GitService and the open solution's directory both are.
///
/// These exist mainly so the model can check its own work. An edit that quietly dropped 300 lines
/// is invisible in a tool result that says "applied", but obvious in a diff; and after several
/// edits in one turn, a diff is the only account of what actually changed that does not come from
/// the model's own memory of what it meant to do.
/// </summary>
public static class GitTools
{
    public const string DiffToolName = "git_diff";
    public const string StatusToolName = "git_status";
    public const string LogToolName = "git_log";
    public const string ShowToolName = "git_show";

    /// <summary>A revision longer than this is not a revision anyone typed.</summary>
    public const int MaxRevisionChars = 200;

    /// <summary>Diffs can be enormous - a cap keeps one call from consuming the whole context.</summary>
    public const int MaxOutputChars = 40_000;

    public const int DefaultLogEntries = 20;
    public const int MaxLogEntries = 100;

    public static bool IsGitTool(string toolName) =>
        toolName is DiffToolName or StatusToolName or LogToolName or ShowToolName;

    public static readonly ToolDefinition Diff = new(
        Name: DiffToolName,
        Description: "Show a unified diff of uncommitted changes in the open solution's git repository. " +
                     "Use it to check what your edits actually did - line counts in an edit result tell you " +
                     "how much changed, this tells you what. Untracked (brand new) files do not appear in a " +
                     "diff; use git_status to see those.",
        ParametersSchema: JsonNode.Parse("""
            {
              "type": "object",
              "properties": {
                "path": { "type": "string", "description": "Optional path relative to the solution directory, to limit the diff to one file or folder. Omit for every change in the working tree." },
                "staged": { "type": "boolean", "description": "Diff what is staged against HEAD instead of the unstaged working-tree changes. Defaults to false." }
              }
            }
            """)!);

    public static readonly ToolDefinition Status = new(
        Name: StatusToolName,
        Description: "Show the current branch and which files are modified, staged, or untracked in the open " +
                     "solution's git repository. Cheaper than git_diff when you only need to know which files " +
                     "changed rather than how.",
        ParametersSchema: JsonNode.Parse("""
            {
              "type": "object",
              "properties": {}
            }
            """)!);

    /// <summary>
    /// History, so the model can find out why code is the way it is before changing it. A guard that
    /// looks redundant is often the fix for a bug a commit message names, and removing it in a
    /// "cleanup" brings the bug back.
    /// </summary>
    public static readonly ToolDefinition Log = new(
        Name: LogToolName,
        Description: "Show recent commit history of the open solution's git repository, newest first: short hash, " +
                     "date, author and subject, plus the files each commit touched. Pass a path to see only the " +
                     "commits that changed that file or folder - use it to learn why code looks the way it does " +
                     "before changing something that seems redundant or odd.",
        ParametersSchema: JsonNode.Parse("""
            {
              "type": "object",
              "properties": {
                "path": { "type": "string", "description": "Optional file or folder, relative to the solution directory. Omit for the whole repository." },
                "maxCount": { "type": "integer", "description": "How many commits to show. Defaults to 20, at most 100." }
              }
            }
            """)!);

    /// <summary>git_log names a commit; this reads it. A subject line rarely says enough about why a
    /// change was made - the full message and the diff together usually do.</summary>
    public static readonly ToolDefinition Show = new(
        Name: ShowToolName,
        Description: "Show one commit of the open solution's git repository: its full message, the files it changed " +
                     "and its diff. Use it after git_log to read why a change was made before undoing or reworking it.",
        ParametersSchema: JsonNode.Parse("""
            {
              "type": "object",
              "properties": {
                "revision": { "type": "string", "description": "The commit to show: a hash from git_log, a branch name, or HEAD~N." },
                "path": { "type": "string", "description": "Optional file or folder, relative to the solution directory, to limit the diff to. Omit for the whole commit." }
              },
              "required": ["revision"]
            }
            """)!);

    public static IReadOnlyList<ToolDefinition> All => [Diff, Status, Log, Show];
}
