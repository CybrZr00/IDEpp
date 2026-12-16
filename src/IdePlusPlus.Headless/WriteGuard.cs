using IdePlusPlus.Copilot.Core;

namespace IdePlusPlus.Headless;

/// <summary>
/// Where a worker may write inside its worktree. The same rules as an Ultra worker's edit_file
/// (Shell/Team/TeamToolDispatcher.RefuseWrite), kept as a copy because that class lives in the WPF Shell:
/// - inside the worktree only;
/// - no path Windows could read as a different file (8.3 short names, ':' streams, names ending in a dot or space);
/// - nothing under .git, including the worktree's own .git file, which names the repository git uses;
/// - nothing reached through a junction or symbolic link, which a path check cannot see past;
/// - build-defining files only when the workspace allows them, since an edit to one can make the next build run a command.
/// </summary>
public static class WriteGuard
{
    /// <summary>The full path to write, or a refusal saying why not.</summary>
    public static (string? FullPath, string? Refusal) Check(string worktreeRoot, string file, bool allowBuildFileEdits)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            return (null, "A 'file' path is required.");
        }

        if (WorkspaceFileReader.ResolveWithinRoot(worktreeRoot, file) is not { } fullPath)
        {
            return (null, $"Refused: '{file}' resolves outside your worktree.");
        }

        var root = Path.GetFullPath(worktreeRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var relative = Path.GetRelativePath(root, fullPath);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Windows drops a trailing dot or space while resolving a path, so the name as given is checked as well as the result.
        var given = file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (relative.Contains(':') || file.LastIndexOf(':') > 1 || relative.Contains('~') || file.Contains('~')
            || segments.Concat(given).Any(s => s is not ("" or "." or "..") && (s.EndsWith('.') || s.EndsWith(' '))))
        {
            return (null, $"Refused: '{file}' uses a form of path Windows can read as a different file (a '~' short name, "
                          + "a ':' stream, or a name ending in a dot or space). Use the file's ordinary name.");
        }

        if (segments.Any(segment => segment.Equals(".git", StringComparison.OrdinalIgnoreCase)))
        {
            return (null, $"Refused: '{file}' is inside git's own metadata, which a worker never edits.");
        }

        for (var path = fullPath; path.Length > root.Length; path = Path.GetDirectoryName(path)!)
        {
            if ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            {
                return (null, $"Refused: '{file}' is reached through a symbolic link or junction, so where the write would "
                              + "really land cannot be checked.");
            }
        }

        if (!allowBuildFileEdits && IsBuildDefiningFile(fullPath))
        {
            return (null, $"Refused: '{file}' defines how the code builds, and an edit to it can make the next build run a "
                          + "command. This workspace does not allow build-file edits. If the fix needs one, say so in "
                          + "submit_proposal's 'unresolved' and describe the change for a person to make.");
        }

        return (fullPath, null);
    }

    public static bool IsBuildDefiningFile(string path)
    {
        var name = Path.GetFileName(path);
        var extension = Path.GetExtension(path);
        return extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".vbproj", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".wixproj", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".proj", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".slnf", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".user", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".rsp", StringComparison.OrdinalIgnoreCase)
               || name.Equals("global.json", StringComparison.OrdinalIgnoreCase)
               || name.Equals("nuget.config", StringComparison.OrdinalIgnoreCase)
               || name.Equals("package.json", StringComparison.OrdinalIgnoreCase)
               || name.Equals("gulpfile.js", StringComparison.OrdinalIgnoreCase)
               || name.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase)
               || name.Equals(".gitmodules", StringComparison.OrdinalIgnoreCase);
    }
}
