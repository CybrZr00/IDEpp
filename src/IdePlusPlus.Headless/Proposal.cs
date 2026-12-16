using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdePlusPlus.Headless;

public enum ProposalStatus
{
    /// <summary>A worker is on it now.</summary>
    Running,

    /// <summary>The worker finished; there is a diff to review.</summary>
    Ready,

    /// <summary>The worker finished without changing anything, or the run broke.</summary>
    Failed,

    /// <summary>Stopped by the caller; the worktree is as the worker left it.</summary>
    Stopped,

    /// <summary>Was running when the host stopped (Rosey closed, the PC restarted). The worktree is as it was left.</summary>
    Interrupted,

    /// <summary>Committed to the proposal branch.</summary>
    Applied,

    /// <summary>The branch is on origin.</summary>
    Pushed,

    /// <summary>Worktree removed.</summary>
    Discarded,
}

public sealed record CheckResult(string Command, bool Passed, string OutputTail);

public sealed record RevisionEntry(DateTimeOffset At, string Feedback, string? DiffHash);

/// <summary>One proposed fix: where it is, what the worker said about it, and where it has got to.</summary>
public sealed class Proposal
{
    public string Id { get; set; } = "";
    public string Workspace { get; set; } = "";
    public string Goal { get; set; } = "";
    public string? Ticket { get; set; }
    public string BaseRef { get; set; } = "";
    public string BaseCommit { get; set; } = "";
    public string Branch { get; set; } = "";
    public string Worktree { get; set; } = "";
    public ProposalStatus Status { get; set; }

    public string? Summary { get; set; }
    public string? Plan { get; set; }
    public string? Risks { get; set; }
    public string? TestsRun { get; set; }
    public string? Unresolved { get; set; }

    /// <summary>The worker's last words when it never called submit_proposal.</summary>
    public string? WorkerNote { get; set; }

    public List<CheckResult> Checks { get; set; } = [];
    public string? DiffStat { get; set; }
    public string? DiffHash { get; set; }
    public bool HasUnappliedChanges { get; set; }

    public List<RevisionEntry> Revisions { get; set; } = [];
    public string? AppliedCommit { get; set; }
    public string? ApprovedBy { get; set; }
    public bool PushedToOrigin { get; set; }
    public string? PullRequestUrl { get; set; }

    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}

/// <summary>Proposals on disk: <c>{DataRoot}\proposals\{id}\proposal.json</c>, the full diff beside it as <c>diff.patch</c>.</summary>
public sealed class ProposalStore(string dataRoot)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _gate = new();

    public string ProposalsRoot { get; } = Path.Combine(dataRoot, "proposals");

    public string FolderOf(string id) => Path.Combine(ProposalsRoot, id);

    public void Save(Proposal proposal)
    {
        proposal.UpdatedUtc = DateTimeOffset.UtcNow;
        var folder = FolderOf(proposal.Id);
        lock (_gate)
        {
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, "proposal.json");
            var temp = target + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(proposal, Json));
            File.Move(temp, target, overwrite: true);
        }
    }

    public Proposal? Load(string id)
    {
        if (!IsSafeId(id))
        {
            return null;
        }

        var path = Path.Combine(FolderOf(id), "proposal.json");
        lock (_gate)
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Proposal>(File.ReadAllText(path), Json) : null;
        }
    }

    public IReadOnlyList<Proposal> LoadAll()
    {
        if (!Directory.Exists(ProposalsRoot))
        {
            return [];
        }

        var proposals = new List<Proposal>();
        foreach (var folder in Directory.EnumerateDirectories(ProposalsRoot))
        {
            try
            {
                if (Load(Path.GetFileName(folder)) is { } proposal)
                {
                    proposals.Add(proposal);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // One unreadable record must not hide the rest.
            }
        }

        return [.. proposals.OrderByDescending(p => p.CreatedUtc)];
    }

    public void SaveDiff(string id, string diff)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(FolderOf(id));
            File.WriteAllText(Path.Combine(FolderOf(id), "diff.patch"), diff);
        }
    }

    public string? LoadDiff(string id)
    {
        var path = Path.Combine(FolderOf(id), "diff.patch");
        lock (_gate)
        {
            return IsSafeId(id) && File.Exists(path) ? File.ReadAllText(path) : null;
        }
    }

    public void AppendTranscript(string id, string label, string? reasoning, string text)
    {
        var line = JsonSerializer.Serialize(new { at = DateTimeOffset.UtcNow, label, reasoning, text });
        lock (_gate)
        {
            Directory.CreateDirectory(FolderOf(id));
            File.AppendAllText(Path.Combine(FolderOf(id), "transcript.jsonl"), line + "\n");
        }
    }

    /// <summary>Ids are made here (see <see cref="NewId"/>); anything else, a path in particular, is refused.</summary>
    public static bool IsSafeId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 40 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public static string NewId(DateTimeOffset now)
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        var suffix = string.Concat(Enumerable.Range(0, 3).Select(_ => alphabet[Random.Shared.Next(alphabet.Length)]));
        return $"{now.ToLocalTime():MMdd-HHmm}-{suffix}";
    }
}
