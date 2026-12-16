using System.Text;
using System.Text.Json.Nodes;
using IdePlusPlus.Copilot.Core;

namespace IdePlusPlus.Headless;

/// <summary>What the worker handed in with submit_proposal.</summary>
public sealed record WorkerSubmission(string Summary, string Plan, string Risks, string TestsRun, string Unresolved);

/// <summary>
/// The worker's tools, all confined to one worktree: read and search (IDE++'s own WorkspaceFileReader), edit_file,
/// git status and diff, dotnet build and test with fixed arguments, and submit_proposal, which ends the run.
/// </summary>
public sealed class WorkerToolbox
{
    public const string SubmitToolName = "submit_proposal";
    private const int MaxToolOutputChars = 24_000;
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromMinutes(20);

    private readonly string _worktree;
    private readonly string _baseCommit;
    private readonly bool _allowBuildFileEdits;
    private readonly GitCli _git;
    private readonly WorkspaceFileReader _reader = new();

    public WorkerToolbox(string worktree, string baseCommit, bool allowBuildFileEdits, GitCli git)
    {
        _worktree = worktree;
        _baseCommit = baseCommit;
        _allowBuildFileEdits = allowBuildFileEdits;
        _git = git;
    }

    public WorkerSubmission? Submission { get; private set; }

    public int EditCount { get; private set; }

    public IReadOnlyList<ToolDefinition> Definitions { get; } =
    [
        Define("read_file",
            "Read a file in your worktree. Lines come back prefixed with their 1-based number and ': '; the prefix is not "
            + "part of the file. Long files come back a page at a time; the reply says how to read the rest.",
            """{"type":"object","properties":{"file":{"type":"string","description":"Path relative to the worktree root, e.g. src/Foo/Bar.cs"},"offset":{"type":"integer","description":"1-based line to start from."},"limit":{"type":"integer","description":"Most lines to return."}},"required":["file"]}"""),
        Define("list_files",
            "List files and folders in your worktree (bin, obj, .git and .vs left out).",
            """{"type":"object","properties":{"directory":{"type":"string","description":"Folder relative to the worktree root. Omit for the root."},"recursive":{"type":"boolean","description":"Include nested folders. Default false."}}}"""),
        Define("search_text",
            "Search the text of every file in your worktree for a word, a name or a regular expression. Returns file:line matches.",
            """{"type":"object","properties":{"pattern":{"type":"string"},"regex":{"type":"boolean","description":"Treat pattern as a .NET regular expression. Default false."},"caseSensitive":{"type":"boolean","description":"Default false."},"include":{"type":"string","description":"Optional globs, e.g. *.cs;*.razor"},"directory":{"type":"string","description":"Optional folder to search under."},"maxResults":{"type":"integer"}},"required":["pattern"]}"""),
        Define("find_files",
            "Find files in your worktree by name, with globs such as *Controller.cs or **/appsettings*.json.",
            """{"type":"object","properties":{"pattern":{"type":"string"},"directory":{"type":"string"}},"required":["pattern"]}"""),
        Define("edit_file",
            "Change one file in your worktree. mode 'replace': old_text must occur exactly once in the file and is replaced by "
            + "new_text (copy old_text exactly, without read_file's line-number prefixes, with enough lines around it to be "
            + "unique). mode 'whole_file': new_text becomes the whole file; use it to create a file. Line endings and a UTF-8 "
            + "byte order mark are kept as the file had them.",
            """{"type":"object","properties":{"file":{"type":"string"},"mode":{"type":"string","enum":["replace","whole_file"]},"old_text":{"type":"string"},"new_text":{"type":"string"}},"required":["file","mode","new_text"]}"""),
        Define("git_status",
            "Files changed, added or deleted in your worktree compared with the commit it started from.",
            """{"type":"object","properties":{}}"""),
        Define("git_diff",
            "The diff of your worktree against the commit it started from, new files included.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Optional file or folder to limit the diff to."}}}"""),
        Define("run_build",
            "Run 'dotnet build' on one project or solution file in your worktree and get its errors and warnings. Build the "
            + "smallest project that contains your change.",
            """{"type":"object","properties":{"project":{"type":"string","description":"Path to a .csproj, .vbproj, .sln, .slnx or .slnf relative to the worktree root."}},"required":["project"]}"""),
        Define("run_tests",
            "Run 'dotnet test' on one test project in your worktree, optionally filtered, and get the summary and failures.",
            """{"type":"object","properties":{"project":{"type":"string","description":"Path to the test .csproj relative to the worktree root."},"filter":{"type":"string","description":"Optional dotnet test --filter expression, e.g. FullyQualifiedName~OrderTests"}},"required":["project"]}"""),
        Define(SubmitToolName,
            "Hand in your work. Call it once, when you are done or cannot go further. Your run ends when it is accepted.",
            """{"type":"object","properties":{"summary":{"type":"string","description":"One line, under 72 characters, saying what the change does. It becomes the commit subject."},"plan":{"type":"string","description":"What you changed and why, file by file."},"risks":{"type":"string","description":"What a reviewer should check, and what could break."},"tests_run":{"type":"string","description":"Each build and test run you did and its result."},"unresolved":{"type":"string","description":"Anything you could not do, are unsure of, or that needs a person. Empty if nothing."}},"required":["summary","plan","risks","tests_run"]}"""),
    ];

    private static ToolDefinition Define(string name, string description, string schema) =>
        new(name, description, JsonNode.Parse(schema)!);

    public async Task<(bool IsError, string Text)> ExecuteAsync(string name, JsonNode? args, CancellationToken cancellationToken)
    {
        try
        {
            return name switch
            {
                "read_file" => Required(args, "file") is { } file
                    ? (false, _reader.ReadFile(_worktree, file, Int(args, "offset"), Int(args, "limit")))
                    : (true, "read_file requires 'file'."),
                "list_files" => (false, _reader.ListFiles(_worktree, Str(args, "directory"), Bool(args, "recursive") ?? false)),
                "search_text" => Required(args, "pattern") is { } pattern
                    ? Report(await Task.Run(() => _reader.SearchText(_worktree, pattern, Bool(args, "regex") ?? false,
                        Bool(args, "caseSensitive") ?? false, Str(args, "include"), Str(args, "directory"), Int(args, "maxResults"),
                        cancellationToken), cancellationToken))
                    : (true, "search_text requires 'pattern'."),
                "find_files" => Required(args, "pattern") is { } glob
                    ? Report(await Task.Run(() => _reader.FindFiles(_worktree, glob, Str(args, "directory"), cancellationToken), cancellationToken))
                    : (true, "find_files requires 'pattern'."),
                "edit_file" => EditFile(args),
                "git_status" => await GitStatusAsync(cancellationToken),
                "git_diff" => await GitDiffAsync(Str(args, "path"), cancellationToken),
                "run_build" => await RunDotnetAsync("build", Required(args, "project"), null, cancellationToken),
                "run_tests" => await RunDotnetAsync("test", Required(args, "project"), Str(args, "filter"), cancellationToken),
                SubmitToolName => Submit(args),
                _ => (true, $"'{name}' is not a tool you have."),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HeadlessException or InvalidOperationException or FormatException)
        {
            return (true, $"{name} failed: {ex.Message}");
        }
    }

    private static (bool, string) Report(string text) =>
        (text.StartsWith("Refused:", StringComparison.Ordinal) || text.StartsWith("Directory not found:", StringComparison.Ordinal)
         || text.StartsWith("Invalid regular expression:", StringComparison.Ordinal), text);

    private (bool IsError, string Text) EditFile(JsonNode? args)
    {
        var file = Str(args, "file");
        var mode = Str(args, "mode");
        var newText = Str(args, "new_text");
        if (file is null || mode is null || newText is null)
        {
            return (true, "edit_file requires 'file', 'mode' and 'new_text'.");
        }

        var (fullPath, refusal) = WriteGuard.Check(_worktree, file, _allowBuildFileEdits);
        if (refusal is not null)
        {
            return (true, refusal);
        }

        var exists = File.Exists(fullPath);
        string current;
        bool bom, crlf;
        try
        {
            (current, bom, crlf) = exists ? ReadText(fullPath!) : ("", false, false);
        }
        catch (DecoderFallbackException)
        {
            return (true, $"{file} isn't UTF-8 (an ANSI or UTF-16 file, as some VBA exports are), so editing it here would corrupt its "
                          + "non-ASCII characters. Leave it, and say under 'unresolved' what it needs.");
        }

        string result;
        switch (mode)
        {
            case "whole_file":
                result = newText.Replace("\r\n", "\n");
                if (!exists)
                {
                    // A new file follows the repository's usual Windows line endings when its neighbours do.
                    crlf = NeighbourUsesCrlf(fullPath!);
                }

                break;

            case "replace":
                if (!exists)
                {
                    return (true, $"{file} does not exist. Use mode 'whole_file' to create it.");
                }

                var oldText = Str(args, "old_text");
                if (string.IsNullOrEmpty(oldText))
                {
                    return (true, "mode 'replace' needs 'old_text': the exact text to replace.");
                }

                oldText = oldText.Replace("\r\n", "\n");
                var first = current.IndexOf(oldText, StringComparison.Ordinal);
                if (first < 0)
                {
                    return (true, $"old_text was not found in {file}. Read the file again and copy the text exactly, without the line-number prefixes.");
                }

                if (current.IndexOf(oldText, first + 1, StringComparison.Ordinal) >= 0)
                {
                    return (true, $"old_text occurs more than once in {file}. Include more of the surrounding lines so it is unique.");
                }

                result = string.Concat(current.AsSpan(0, first), newText.Replace("\r\n", "\n"), current.AsSpan(first + oldText.Length));
                break;

            default:
                return (true, "mode must be 'replace' or 'whole_file'.");
        }

        var toWrite = crlf ? result.Replace("\n", "\r\n") : result;
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath!, toWrite, new UTF8Encoding(bom));
        EditCount++;

        var before = exists ? CountLines(current) : 0;
        var after = CountLines(result);
        return (false, exists ? $"Edited {file} ({before} -> {after} lines)." : $"Created {file} ({after} lines).");
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The text with '\n' line endings, whether it had a UTF-8 BOM, and whether it used CRLF. Throws on bytes that aren't UTF-8.</summary>
    private static (string Text, bool Bom, bool Crlf) ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var text = StrictUtf8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        var crlf = text.Contains("\r\n", StringComparison.Ordinal);
        return (text.Replace("\r\n", "\n"), bom, crlf);
    }

    private static bool NeighbourUsesCrlf(string path)
    {
        var folder = Path.GetDirectoryName(path);
        if (folder is null || !Directory.Exists(folder))
        {
            return false;
        }

        var neighbour = Directory.EnumerateFiles(folder).FirstOrDefault(f =>
            string.Equals(Path.GetExtension(f), Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));
        return neighbour is not null && File.ReadAllText(neighbour).Contains("\r\n", StringComparison.Ordinal);
    }

    private static int CountLines(string text) => text.Length == 0 ? 0 : text.Count(c => c == '\n') + (text.EndsWith('\n') ? 0 : 1);

    private async Task<(bool, string)> GitStatusAsync(CancellationToken cancellationToken)
    {
        var result = await _git.RunAsync(_worktree, cancellationToken, "status", "--short", "--untracked-files=all");
        return result.Succeeded
            ? (false, result.Output.Trim().Length == 0 ? "No changes yet." : ProcessRunner.Tail(result.Output, MaxToolOutputChars))
            : (true, "git status failed: " + ProcessRunner.Tail(result.Output, 2000));
    }

    private async Task<(bool, string)> GitDiffAsync(string? path, CancellationToken cancellationToken)
    {
        // Intent-to-add makes new files show in the diff without staging their content.
        await _git.RunAsync(_worktree, cancellationToken, "add", "--intent-to-add", "--all");
        string[] arguments = path is null
            ? ["diff", "--no-color", "--no-ext-diff", _baseCommit]
            : ["diff", "--no-color", "--no-ext-diff", _baseCommit, "--", path];
        if (path is not null && WorkspaceFileReader.ResolveWithinRoot(_worktree, path) is null)
        {
            return (true, $"Refused: '{path}' resolves outside your worktree.");
        }

        var result = await _git.RunAsync(_worktree, cancellationToken, arguments);
        if (!result.Succeeded)
        {
            return (true, "git diff failed: " + ProcessRunner.Tail(result.Output, 2000));
        }

        return (false, result.Output.Trim().Length == 0 ? "No changes yet." : Cap(result.Output));
    }

    private async Task<(bool, string)> RunDotnetAsync(string verb, string? project, string? filter, CancellationToken cancellationToken)
    {
        if (project is null)
        {
            return (true, $"run_{(verb == "build" ? "build" : "tests")} requires 'project'.");
        }

        if (WorkspaceFileReader.ResolveWithinRoot(_worktree, project) is not { } fullPath || !File.Exists(fullPath))
        {
            return (true, $"'{project}' is not a file in your worktree.");
        }

        var extension = Path.GetExtension(fullPath).ToLowerInvariant();
        if (extension is not (".csproj" or ".vbproj" or ".fsproj" or ".sln" or ".slnx" or ".slnf"))
        {
            return (true, $"'{project}' is not a project or solution file.");
        }

        List<string> arguments = [verb, fullPath, "-nologo", "-nodeReuse:false", "-v:minimal"];
        if (verb == "test" && !string.IsNullOrWhiteSpace(filter))
        {
            arguments.AddRange(["--filter", filter]);
        }

        var result = await ProcessRunner.RunAsync(
            "dotnet", arguments, _worktree, verb == "build" ? BuildTimeout : TestTimeout, cancellationToken);
        var verdict = result.TimedOut ? "timed out" : result.ExitCode == 0 ? "succeeded" : $"failed (exit {result.ExitCode})";
        var body = verb == "build" ? BuildDigest(result.Output) : ProcessRunner.Tail(result.Output, 8000);
        return (result.ExitCode != 0 || result.TimedOut, $"dotnet {verb} {project} {verdict}.\n{body}");
    }

    /// <summary>A build's errors and warnings, each once, then its last lines.</summary>
    internal static string BuildDigest(string output)
    {
        var lines = output.Split('\n');
        var problems = lines
            .Where(l => l.Contains(": error ", StringComparison.Ordinal) || l.Contains(": warning ", StringComparison.Ordinal))
            .Select(l => l.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var errors = problems.Where(l => l.Contains(": error ", StringComparison.Ordinal)).Take(60).ToList();
        var warnings = problems.Where(l => l.Contains(": warning ", StringComparison.Ordinal)).ToList();
        var report = new StringBuilder();
        if (errors.Count > 0)
        {
            report.Append("Errors:\n").AppendJoin('\n', errors).Append('\n');
        }

        if (warnings.Count > 0)
        {
            report.Append($"Warnings: {warnings.Count}").Append(warnings.Count > 20 ? " (first 20)" : "").Append(":\n")
                .AppendJoin('\n', warnings.Take(20)).Append('\n');
        }

        report.Append("Last lines:\n").Append(string.Join('\n', lines.TakeLast(12)));
        return report.ToString();
    }

    private (bool, string) Submit(JsonNode? args)
    {
        var summary = Str(args, "summary")?.Trim();
        var plan = Str(args, "plan")?.Trim();
        if (string.IsNullOrEmpty(summary) || string.IsNullOrEmpty(plan))
        {
            return (true, "submit_proposal needs at least 'summary' and 'plan'.");
        }

        Submission = new WorkerSubmission(
            summary.Split('\n')[0].Trim(),
            plan,
            Str(args, "risks")?.Trim() ?? "",
            Str(args, "tests_run")?.Trim() ?? "",
            Str(args, "unresolved")?.Trim() ?? "");
        return (false, "Accepted. Your run ends here.");
    }

    private static string Cap(string text) =>
        text.Length <= MaxToolOutputChars ? text : text[..MaxToolOutputChars] + $"\n[{text.Length - MaxToolOutputChars} more characters not shown]";

    private static string? Str(JsonNode? args, string key) => args?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string? Required(JsonNode? args, string key) => Str(args, key) is { Length: > 0 } s ? s : null;

    private static int? Int(JsonNode? args, string key) => args?[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static bool? Bool(JsonNode? args, string key) => args?[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
}
