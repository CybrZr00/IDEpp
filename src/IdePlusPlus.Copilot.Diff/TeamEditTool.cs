using System.Text.Json.Nodes;
using IdePlusPlus.Copilot.Core;
using IdePlusPlus.Copilot.Core.Team;

namespace IdePlusPlus.Copilot.Diff;

/// <summary>
/// An Ultra worker's edit tool: propose_edit's three content modes, with the same strict
/// replace_text/replace_range rules and the same wording a model already knows - but written
/// straight to the worker's own worktree instead of becoming a card for the user to accept.
/// Nothing a worker writes reaches the user until the run's result is reviewed, so there is no one
/// to accept it from and nothing to protect by asking.
///
/// Its own schema rather than a clone of propose_edit's: propose_edit also deletes and moves files,
/// which is reviewed by the user, and a worker in a team run has no such review or ownership rules
/// for it. The dispatcher refuses those modes too, should a model try them anyway.
/// </summary>
public static class TeamEditTool
{
    public static readonly ToolDefinition Definition = new(
        Name: TeamTools.EditFileToolName,
        Description: "Edit a file in your worktree; the change is written to disk immediately. Prefer mode " +
                     "'replace_text': you quote the exact snippet you want gone and its replacement, so it cannot " +
                     "be thrown off by line numbers that moved. Use 'replace_range' only with line numbers from a " +
                     "read_file made since your last edit to that file. Use 'whole_file' to create a new file. " +
                     "Call it once per file.",
        ParametersSchema: JsonNode.Parse("""
            {
              "type": "object",
              "properties": {
                "file": { "type": "string", "description": "Path to the file, relative to the open solution's directory. An absolute path is accepted only when it resolves inside that directory - anything outside the open solution is refused." },
                "mode": { "type": "string", "enum": ["replace_text", "replace_range", "whole_file"], "description": "replace_text swaps one exact snippet for another and is preferred - it does not depend on line numbers. replace_range replaces start_line..end_line. whole_file replaces the entire file and is for new files only." },
                "old_text": { "type": "string", "description": "Required when mode is replace_text. The exact text to replace, copied verbatim from read_file WITHOUT the line-number prefixes. It must appear exactly once in the file: include enough surrounding lines to make it unique, and the edit is refused rather than guessed at if it matches nothing or matches more than once." },
                "start_line": { "type": "integer", "description": "1-based first line to replace, as shown by read_file. Required when mode is replace_range." },
                "end_line": { "type": "integer", "description": "1-based last line to replace, inclusive, as shown by read_file. Required when mode is replace_range - it is not optional and there is no default. Use the same value as start_line to replace a single line. Note that line numbers shift after every edit, so re-read a file you have already changed before using them." },
                "new_text": { "type": "string", "description": "Replacement content: the text that takes old_text's place (replace_text), just the replaced lines (replace_range), or the whole file (whole_file). Plain file content only - no line-number prefixes from read_file, and no markdown code fences. Never abbreviate with a placeholder like '... rest of file unchanged ...'; whatever you send is written to disk exactly as given." }
              },
              "required": ["file", "mode", "new_text"]
            }
            """)!);
}
