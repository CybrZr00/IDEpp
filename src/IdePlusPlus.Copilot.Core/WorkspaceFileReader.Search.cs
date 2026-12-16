using System.Text;
using System.Text.RegularExpressions;

namespace IdePlusPlus.Copilot.Core;

/// <summary>
/// search_text and find_files. Same containment, exclusions and unsaved-buffer rule as read_file:
/// the model chooses every path and pattern here, and a search that reported the disk copy of a file
/// the model has just edited in the editor would contradict the read_file it does next.
/// </summary>
public sealed partial class WorkspaceFileReader
{
    public const int DefaultSearchResults = 100;
    public const int MaxSearchResults = 300;
    public const int MaxMatchLineChars = 300;

    /// <summary>Larger files are skipped rather than read: past this they are almost always generated,
    /// minified or data, and reading them costs more than any match in them is worth.</summary>
    public const long MaxSearchedFileBytes = 2 * 1024 * 1024;

    /// <summary>A model-written regex runs against every line of the solution, so a catastrophic one
    /// has to fail fast rather than hang the turn.</summary>
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    public string SearchText(
        string? solutionDirectory,
        string pattern,
        bool isRegex = false,
        bool caseSensitive = false,
        string? include = null,
        string? relativeDirectory = null,
        int? maxResults = null,
        CancellationToken cancellationToken = default)
    {
        if (solutionDirectory is null)
        {
            return "No solution is open, so there is nothing to search.";
        }

        if (string.IsNullOrEmpty(pattern))
        {
            return "search_text requires a non-empty 'pattern'.";
        }

        if (ResolveSearchRoot(solutionDirectory, relativeDirectory) is not { } searchRoot)
        {
            return DescribeBadDirectory(solutionDirectory, relativeDirectory);
        }

        Regex matcher;
        try
        {
            var options = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
            matcher = new Regex(isRegex ? pattern : Regex.Escape(pattern), options, RegexTimeout);
        }
        catch (ArgumentException ex)
        {
            return $"Invalid regular expression: {ex.Message}";
        }

        var globs = GlobSet.Parse(include);
        var limit = Math.Clamp(maxResults ?? DefaultSearchResults, 1, MaxSearchResults);
        var root = Path.GetFullPath(solutionDirectory);

        var report = new StringBuilder();
        var shown = 0;
        var totalMatches = 0;
        var filesWithMatches = 0;
        var skippedLarge = 0;

        foreach (var fullPath in EnumerateFilesUnder(searchRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
            if (!globs.Matches(relative))
            {
                continue;
            }

            string? text;
            try
            {
                text = _unsavedContentProvider?.Invoke(fullPath) ?? ReadSearchableText(fullPath, ref skippedLarge);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (text is null)
            {
                continue;
            }

            var lines = text.Replace("\r\n", "\n").Split('\n');
            var fileHadMatch = false;
            for (var i = 0; i < lines.Length; i++)
            {
                bool isMatch;
                try
                {
                    isMatch = matcher.IsMatch(lines[i]);
                }
                catch (RegexMatchTimeoutException)
                {
                    return $"The regular expression took too long on {relative}:{i + 1} and was abandoned. "
                           + "Simplify it - nested quantifiers such as (a+)+ are the usual cause.";
                }

                if (!isMatch)
                {
                    continue;
                }

                totalMatches++;
                fileHadMatch = true;
                if (shown < limit)
                {
                    var line = lines[i].Trim();
                    if (line.Length > MaxMatchLineChars)
                    {
                        line = line[..MaxMatchLineChars] + " [...]";
                    }

                    report.Append($"{relative}:{i + 1}: {line}\n");
                    shown++;
                }
            }

            if (fileHadMatch)
            {
                filesWithMatches++;
            }
        }

        if (totalMatches == 0)
        {
            var scope = globs.IsEmpty ? "" : $" in files matching '{include}'";
            return $"No matches for '{pattern}'{scope}."
                   + (skippedLarge > 0 ? $" ({skippedLarge} file(s) over {MaxSearchedFileBytes / (1024 * 1024)} MB were skipped.)" : "");
        }

        var summary = $"{totalMatches} matching line(s) in {filesWithMatches} file(s)";
        if (totalMatches > shown)
        {
            summary += $" - showing the first {shown}. Narrow it with 'include' or 'directory', or raise maxResults (at most {MaxSearchResults})";
        }

        if (skippedLarge > 0)
        {
            summary += $". {skippedLarge} file(s) over {MaxSearchedFileBytes / (1024 * 1024)} MB were skipped";
        }

        return summary + ":\n" + report.ToString().TrimEnd('\n');
    }

    public string FindFiles(
        string? solutionDirectory,
        string pattern,
        string? relativeDirectory = null,
        CancellationToken cancellationToken = default)
    {
        if (solutionDirectory is null)
        {
            return "No solution is open, so there are no files to find.";
        }

        var globs = GlobSet.Parse(pattern);
        if (globs.IsEmpty)
        {
            return "find_files requires a non-empty 'pattern'.";
        }

        if (ResolveSearchRoot(solutionDirectory, relativeDirectory) is not { } searchRoot)
        {
            return DescribeBadDirectory(solutionDirectory, relativeDirectory);
        }

        var root = Path.GetFullPath(solutionDirectory);
        var found = new List<string>();
        foreach (var fullPath in EnumerateFilesUnder(searchRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
            if (globs.Matches(relative))
            {
                found.Add(relative);
            }
        }

        if (found.Count == 0)
        {
            return $"No files match '{pattern}'.";
        }

        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found.Count > MaxListedEntries
            ? string.Join("\n", found.Take(MaxListedEntries)) + $"\n\n[truncated - {found.Count} files match; narrow the pattern or the directory]"
            : string.Join("\n", found);
    }

    private static string? ResolveSearchRoot(string solutionDirectory, string? relativeDirectory)
    {
        var target = string.IsNullOrWhiteSpace(relativeDirectory)
            ? Path.GetFullPath(solutionDirectory)
            : ResolveWithinRoot(solutionDirectory, relativeDirectory);
        return target is not null && Directory.Exists(target) ? target : null;
    }

    private static string DescribeBadDirectory(string solutionDirectory, string? relativeDirectory) =>
        relativeDirectory is not null && ResolveWithinRoot(solutionDirectory, relativeDirectory) is null
            ? $"Refused: '{relativeDirectory}' resolves outside the open solution directory."
            : $"Directory not found: {relativeDirectory ?? "."}";

    private static IEnumerable<string> EnumerateFilesUnder(string directory) =>
        EnumerateEntries(directory, recursive: true).Where(File.Exists);

    /// <summary>Null for a file too large to search or one that looks binary - a NUL in its first
    /// block is the same heuristic git uses.</summary>
    private static string? ReadSearchableText(string fullPath, ref int skippedLarge)
    {
        var info = new FileInfo(fullPath);
        if (info.Length > MaxSearchedFileBytes)
        {
            skippedLarge++;
            return null;
        }

        var bytes = File.ReadAllBytes(fullPath);
        var probe = Math.Min(bytes.Length, 8000);
        for (var i = 0; i < probe; i++)
        {
            if (bytes[i] == 0)
            {
                return null;
            }
        }

        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// A comma- or semicolon-separated set of globs. '*' and '?' stay within one path segment, '**'
    /// spans any number of them. A glob with no '/' is matched against the file name alone, so '*.cs'
    /// means what everyone expects rather than only matching files at the root.
    /// </summary>
    internal sealed class GlobSet
    {
        private readonly List<(Regex Pattern, bool NameOnly)> _globs;

        private GlobSet(List<(Regex, bool)> globs) => _globs = globs;

        public bool IsEmpty => _globs.Count == 0;

        public static GlobSet Parse(string? globs)
        {
            var parsed = new List<(Regex, bool)>();
            if (!string.IsNullOrWhiteSpace(globs))
            {
                foreach (var raw in globs.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var glob = raw.Replace('\\', '/').TrimStart('/');
                    if (glob.StartsWith("./", StringComparison.Ordinal))
                    {
                        glob = glob[2..];
                    }

                    if (glob.Length > 0)
                    {
                        parsed.Add((ToRegex(glob), !glob.Contains('/')));
                    }
                }
            }

            return new GlobSet(parsed);
        }

        /// <summary>An empty set matches everything, so 'include' can be left out.</summary>
        public bool Matches(string relativePath)
        {
            if (IsEmpty)
            {
                return true;
            }

            var name = relativePath[(relativePath.LastIndexOf('/') + 1)..];
            return _globs.Any(g => g.Pattern.IsMatch(g.NameOnly ? name : relativePath));
        }

        private static Regex ToRegex(string glob)
        {
            var pattern = new StringBuilder("^");
            for (var i = 0; i < glob.Length; i++)
            {
                var c = glob[i];
                if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    // '**/' matches zero or more whole folders; a bare '**' matches anything.
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        pattern.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        pattern.Append(".*");
                        i++;
                    }
                }
                else if (c == '*')
                {
                    pattern.Append("[^/]*");
                }
                else if (c == '?')
                {
                    pattern.Append("[^/]");
                }
                else
                {
                    pattern.Append(Regex.Escape(c.ToString()));
                }
            }

            pattern.Append('$');
            return new Regex(pattern.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
