using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IdePlusPlus.Copilot.Diff;
using IdePlusPlus.Editor;
using IdePlusPlus.Editor.Diff;

namespace IdePlusPlus.Shell.ToolPanes;

public sealed partial class EditProposalViewModel : ObservableObject
{
    private readonly EditApplicationService _applicationService;

    private EditOperation? _operation;
    private string? _fullPath;
    private string? _workspaceDirectory;
    private string? _originalContentSnapshot;
    private int _addedLines;
    private int _removedLines;
    private int _linesBefore;
    private int _linesAfter;

    public EditProposalViewModel(string toolCallId, EditApplicationService applicationService)
    {
        ToolCallId = toolCallId;
        _applicationService = applicationService;
    }

    public string ToolCallId { get; }

    /// <summary>
    /// Runs before an accepted edit is written and returns a reason to veto it, or null to let it
    /// through. Unset (the usual case) keeps Accept fully synchronous - the async path only exists
    /// when a PreToolUse hook is configured, because Auto Mode accepts several proposals in a row
    /// while streaming and must not start interleaving them for nothing.
    /// </summary>
    public Func<EditOperation, string, Task<string?>>? PreApplyHook { get; set; }

    /// <summary>Runs after an edit was written and returns feedback for the model, or null.</summary>
    public Func<EditOperation, string, Task<string?>>? PostApplyHook { get; set; }

    private bool _isApplying;

    [ObservableProperty]
    private string filePath = "generating...";

    [ObservableProperty]
    private bool isComplete;

    [ObservableProperty]
    private string previewText = "";

    [ObservableProperty]
    private ObservableCollection<DiffLine> diffLines = [];

    [ObservableProperty]
    private bool isDecided;

    [ObservableProperty]
    private string? decisionText;

    /// <summary>Line counts before and after, shown above the diff. The diff itself is scrollable
    /// but only ever shows a window onto a long file, so a rewrite that quietly drops most of a
    /// file looks much like any other edit until you scroll to where the content used to be. This
    /// puts the magnitude on screen without scrolling.</summary>
    [ObservableProperty]
    private string changeSummary = "";

    /// <summary>Set when the edit removes more than half the file, which is the shape silent
    /// truncation takes. Highlights the summary rather than blocking anything - large deletions
    /// are sometimes exactly what was asked for.</summary>
    [ObservableProperty]
    private bool isLargeDeletion;

    /// <summary>The chat pane's compact status line, now that the diff itself lives in the editor
    /// tab instead: empty while streaming, "Reviewing in editor..." once complete and awaiting a
    /// decision, and DecisionText once one has been made. Kept explicit (set by
    /// RefreshEditorAndStatus) rather than derived via bindings, since it depends on both IsDecided
    /// and DecisionText together.</summary>
    [ObservableProperty]
    private string statusText = "";

    /// <summary>True only once Accept() has actually written the change - false for Reject, and
    /// false for a conflict (the file changed since this was proposed). Auto Mode uses this to
    /// decide whether it's safe to let the model keep going past this proposal.</summary>
    public bool WasApplied { get; private set; }

    /// <summary>True only when the user pressed Reject - not for a proposal the IDE refused or that
    /// could not be applied, which nobody decided on.</summary>
    public bool WasRejectedByUser { get; private set; }

    /// <summary>Where this proposal stands, for the turn loop's decision about whether to carry on.</summary>
    public EditOutcome Outcome =>
        !IsDecided ? EditOutcome.AwaitingDecision
        : WasApplied ? EditOutcome.Applied
        : WasRejectedByUser ? EditOutcome.RejectedByUser
        : EditOutcome.NotApplied;

    /// <summary>The resolved on-disk target once Complete() has run - null before that, and null
    /// (permanently) for a proposal refused on arrival for having no valid target (outside the
    /// workspace, no solution open). CopilotChatPaneViewModel uses this to decide whether there's a
    /// real file to open/focus in the editor.</summary>
    public string? ResolvedFullPath => _fullPath;

    private DocumentViewModel? _attachedDocument;
    private DiffPreview? _pushedPreview;
    private bool _openedForReview;
    private bool _isDiscarded;

    /// <summary>The editor tab, but only when opening this proposal for review is what opened it - a
    /// file the user already had open is theirs and is never closed on their behalf.</summary>
    public DocumentViewModel? ReviewDocument => _openedForReview ? _attachedDocument : null;

    /// <summary>A delete_file or move_file rather than a change to the file's content.</summary>
    public bool IsFileOperation => _operation?.IsFileOperation == true;

    public bool IsDeleteFile => _operation?.IsDeleteFile == true;

    /// <summary>Held back from Auto Mode and from Accept All: an edit that removes most of its file,
    /// and every delete - a deleted file is gone from the editor too, so nobody would notice it.</summary>
    public bool RequiresIndividualReview => IsLargeDeletion || IsDeleteFile;

    /// <summary>Called once the target file has been opened/focused in the editor - pushes this
    /// proposal's diff into that document's editor tab, docked above the code. Accept()/Reject() call
    /// RefreshEditorAndStatus() again once decided, so the panel there stays in sync with the
    /// decision regardless of whether it came from the panel itself or from Auto Mode's synchronous
    /// auto-accept.
    ///
    /// openedForReview is false if the file was already open before this proposal touched it (the
    /// user had it open independently), true if opening it for review is what made it "open" -
    /// which matters to Accept() below, since EditApplicationService.Apply only writes straight to
    /// disk for a file that is closed at the moment it applies. Every proposal now opens its target
    /// before a decision is made, so without this distinction Apply's disk write would silently stop
    /// happening for every closed-file edit, not just the already-open ones it was always meant for.</summary>
    public void ShowInEditor(DocumentViewModel document, bool openedForReview)
    {
        _attachedDocument = document;
        _openedForReview = openedForReview;
        PushEditorPreview();
    }

    /// <summary>Refreshes both the chat pane's compact status line and the editor-docked diff panel
    /// (if the target document has been opened). Called explicitly at the end of every place that
    /// finishes setting IsComplete/IsDecided/DecisionText, rather than from an OnIsDecidedChanged
    /// property-changed hook - IsDecided is set before DecisionText in every caller below, so reading
    /// DecisionText from that hook would see the previous (usually null) value.</summary>
    private void RefreshEditorAndStatus()
    {
        StatusText = IsDecided ? DecisionText ?? "" : "Reviewing in editor...";
        PushEditorPreview();
    }

    private void PushEditorPreview()
    {
        // A discarded proposal's panel stays gone - an accept that was already in flight when the
        // conversation was cleared would otherwise put it back when it finishes.
        if (_attachedDocument is not { } document || _isDiscarded)
        {
            return;
        }

        _pushedPreview = new DiffPreview(
            DiffLines, ChangeSummary, IsLargeDeletion, IsDecided, DecisionText,
            Accept: IsDecided ? null : () => AcceptCommand.Execute(null),
            Reject: IsDecided ? null : () => RejectCommand.Execute(null),
            Dismiss: () => EditorServices.DiffPreview.Request(document, null));
        EditorServices.DiffPreview.Request(document, _pushedPreview);
    }

    /// <summary>
    /// Withdraws this proposal because the conversation it belongs to is going away (New Chat, or a
    /// different solution being opened). Without this the diff panel stayed in its editor tab with a
    /// live Accept button that no conversation would ever hear about - and accepting it ran whatever
    /// hooks the *current* solution had configured, against a file of the previous one.
    ///
    /// An undecided proposal is closed as not applied. One already being accepted (an Auto Mode accept
    /// waiting on a PreToolUse hook) is left to finish - it was already approved, and marking it
    /// decided underneath Apply would race it. Either way the panel is taken down, but only if it is
    /// still this proposal's: another proposal for the same file may have replaced it since.
    /// </summary>
    public void Discard(string reason)
    {
        _isDiscarded = true;

        if (IsComplete && !IsDecided && !_isApplying)
        {
            IsDecided = true;
            DecisionText = reason;
            ToolResultText = $"Not applied: {reason}";
            StatusText = reason;
        }

        if (_attachedDocument is { } document
            && _pushedPreview is { } pushed
            && ReferenceEquals(EditorServices.DiffPreview.CurrentFor(document), pushed))
        {
            EditorServices.DiffPreview.Request(document, null);
        }
    }

    /// <summary>True once this proposal is complete and its resolved target lies inside the given
    /// absolute directory - used to hold specific paths (e.g. saved skills) back from Auto Mode's
    /// auto-accept regardless of IsLargeDeletion. Compared with a trailing separator so a
    /// same-prefixed sibling directory can't pass as "inside".</summary>
    public bool TargetsPathUnder(string absoluteDirectory)
    {
        if (_fullPath is null)
        {
            return false;
        }

        var normalizedDirectory = Path.GetFullPath(absoluteDirectory);
        var withSeparator = normalizedDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedDirectory
            : normalizedDirectory + Path.DirectorySeparatorChar;

        return _fullPath.StartsWith(withSeparator, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Overrides the default "waiting for accept/reject" wording set by Complete() when a
    /// proposal is deliberately held back from Auto Mode's auto-accept for a reason more specific
    /// than IsLargeDeletion - explains why to the model, the same way the large-deletion wording
    /// already does. A no-op once the proposal has already been decided.</summary>
    public void ExplainHeldForManualReview(string reason)
    {
        if (!IsDecided)
        {
            ToolResultText =
                $"Not applied yet: {reason}, so it is waiting for the user to confirm rather than "
                + "being applied automatically.";
        }
    }

    /// <summary>The raw arguments the model sent, replayed into chat history so this appears as a
    /// real propose_edit tool call rather than something that happened off to the side.</summary>
    public string? ArgumentsJson { get; private set; }

    /// <summary>
    /// What the model is told came of this edit. Every propose_edit call gets one: it is the tool
    /// result for the replayed call, so omitting one would leave a tool call unanswered and make
    /// the next request malformed.
    ///
    /// Applied results carry the line counts deliberately. A model that removed 380 lines it did
    /// not mean to remove has no other way to notice, and the reminder that line numbers have moved
    /// is what stops the next edit in the same turn being computed against a file that no longer
    /// looks like that.
    /// </summary>
    public string ToolResultText { get; private set; } =
        "This edit was cut off before it was complete, so nothing was written. Send it again.";

    public void UpdateStreaming(EditProposalEvent proposalEvent)
    {
        if (proposalEvent.FilePathPreview is { } filePathPreview)
        {
            FilePath = filePathPreview;
        }

        if (proposalEvent.NewTextPreview is { } newTextPreview)
        {
            PreviewText = newTextPreview;
        }
    }

    /// <summary>
    /// Closes this proposal as refused because its arguments outgrew what is held in memory - see
    /// <see cref="EditProposalParser.DefaultMaxArgumentChars"/>. Nothing was parsed, so there is no diff
    /// and no Accept button; the text so far is in a temp file, and the model is told so it can split
    /// the change up instead of resending the same thing.
    /// </summary>
    public void RefuseOversized(EditProposalEvent proposalEvent)
    {
        var megabytes = proposalEvent.TotalChars / 1_000_000.0;
        PreviewText = "";
        IsComplete = true;
        IsDecided = true;
        DecisionText = $"Refused - too large to review (over {EditProposalParser.DefaultMaxArgumentChars / 1_000_000.0:0.#}M characters).";
        ToolResultText =
            $"Not applied: this edit's content is far too large to review ({megabytes:0.#}M+ characters "
            + "and still arriving), so it was cut off and nothing was written. Do not write generated "
            + "output, disassembly or other bulk data into the project with propose_edit; write it with "
            + "a command if it is really needed, or propose smaller edits.";
        SpillPath = proposalEvent.SpillPath;
        RefreshEditorAndStatus();
    }

    /// <summary>Where an oversized proposal's content was written instead of being kept in memory.</summary>
    public string? SpillPath { get; private set; }

    /// <summary>Set for a proposal built from a code block in the reply rather than from an edit
    /// tool call, so the card can say where it came from and that the placement was inferred.</summary>
    [ObservableProperty]
    private string? sourceNote;

    public void Complete(EditProposalEvent proposalEvent, string? baseDirectory) =>
        CompleteCore(proposalEvent.Operation!, proposalEvent.ArgumentsJson, baseDirectory);

    /// <summary>For a model that cannot call tools: the operation was worked out from its text
    /// (CodeBlockEditPlanner) instead of streamed as arguments. Reviewed and applied like any other.</summary>
    public void CompleteFromReplyText(EditOperation operation, string? baseDirectory, string note)
    {
        SourceNote = note;
        CompleteCore(operation, null, baseDirectory);
    }

    private void CompleteCore(EditOperation operation, string? argumentsJson, string? baseDirectory)
    {
        _operation = operation;
        ArgumentsJson = argumentsJson;
        FilePath = _operation.FilePath;
        _workspaceDirectory = baseDirectory;
        _fullPath = EditApplicationService.ResolveWithinWorkspace(_operation.FilePath, baseDirectory);

        // Refused outright rather than offered for review: reading the file to diff it would itself
        // be the disclosure half of the problem, and an Accept button that must never be pressed is
        // worse than no button. Decided-on-arrival leaves both commands disabled.
        if (_fullPath is null)
        {
            IsComplete = true;
            IsDecided = true;
            DecisionText = baseDirectory is null
                ? "Refused - no solution is open, so there is nowhere for this edit to go."
                : "Refused - this path is outside the open solution.";
            ToolResultText = baseDirectory is null
                ? "Not applied: no solution is open, so there is nowhere for this edit to go."
                : $"Not applied: {_operation.FilePath} is outside the open solution directory. "
                  + "Only files inside the open solution can be edited.";
            RefreshEditorAndStatus();
            return;
        }

        _originalContentSnapshot = _applicationService.GetCurrentContent(_fullPath);

        if (_operation.IsFileOperation)
        {
            CompleteFileOperation();
            return;
        }

        // A range that doesn't fit the file is refused here rather than diffed. Previously it was
        // clamped, so the proposal that reached this point - and the diff the user reviewed - was
        // already the truncated version.
        if (!EditApplicationService.TryComputeResultingContent(
                _operation, _originalContentSnapshot, out var resultingContent, out var rangeError))
        {
            IsComplete = true;
            IsDecided = true;
            DecisionText = $"Refused - {rangeError}";
            ToolResultText = $"Not applied to {_operation.FilePath}: {rangeError}";
            RefreshEditorAndStatus();
            return;
        }

        var diff = DiffComputer.Compute(_originalContentSnapshot, resultingContent);
        DiffLines = new ObservableCollection<DiffLine>(diff);

        _addedLines = diff.Count(l => l.Kind == DiffLineKind.Added);
        _removedLines = diff.Count(l => l.Kind == DiffLineKind.Removed);
        _linesBefore = CountLines(_originalContentSnapshot);
        _linesAfter = CountLines(resultingContent);
        ChangeSummary = $"+{_addedLines} -{_removedLines} ({_linesBefore} -> {_linesAfter} lines)";
        IsLargeDeletion = _linesBefore > 0 && _linesAfter * 2 < _linesBefore;

        ToolResultText = IsLargeDeletion
            ? $"Not applied yet: this edit removes most of {_operation.FilePath} "
              + $"({_linesBefore} lines down to {_linesAfter}), so it is waiting for the user to "
              + "confirm rather than being applied automatically. If that much deletion was not "
              + "what you intended, say so and propose a smaller edit."
            : $"Waiting for the user to accept or reject this edit to {_operation.FilePath}. "
              + "Nothing has been written yet.";

        IsComplete = true;
        RefreshEditorAndStatus();
    }

    /// <summary>
    /// A delete or move, reviewed like any other edit. Refused on arrival when it cannot happen - a
    /// missing file, unsaved changes, a destination that is taken - the same way a bad range is, so
    /// there is never an Accept button for something that would only fail.
    /// </summary>
    private void CompleteFileOperation()
    {
        var operation = _operation!;
        if (_applicationService.CheckFileOperation(operation, _fullPath!, _workspaceDirectory, out _) is { } refusal)
        {
            IsComplete = true;
            IsDecided = true;
            DecisionText = $"Refused - {refusal}";
            ToolResultText = $"Not applied: {refusal}";
            RefreshEditorAndStatus();
            return;
        }

        _linesBefore = CountLines(_originalContentSnapshot!);
        if (operation.IsDeleteFile)
        {
            var diff = DiffComputer.Compute(_originalContentSnapshot!, "");
            DiffLines = new ObservableCollection<DiffLine>(diff);
            _removedLines = _linesBefore;
            _linesAfter = 0;
            ChangeSummary = $"Delete {operation.FilePath} ({_linesBefore} lines)";
            IsLargeDeletion = _linesBefore > 0;
            ToolResultText =
                $"Not applied yet: deleting {operation.FilePath} always waits for the user to accept or reject it. "
                + "Nothing has been deleted yet.";
        }
        else
        {
            DiffLines = [];
            _linesAfter = _linesBefore;
            ChangeSummary = $"Move {operation.FilePath} -> {operation.NewPath}";
            ToolResultText =
                $"Waiting for the user to accept or reject moving {operation.FilePath} to {operation.NewPath}. "
                + "Nothing has been moved yet.";
        }

        IsComplete = true;
        RefreshEditorAndStatus();
    }

    private static int CountLines(string text) =>
        text.Length == 0 ? 0 : text.Replace("\r\n", "\n").Split('\n').Length;

    /// <summary>Plain-text rendering of this proposal for the chat pane's copy-message button - the
    /// diff itself is otherwise only ever shown as styled, unselectable segments.</summary>
    public string BuildPlainTextSummary()
    {
        var builder = new StringBuilder();
        builder.AppendLine(FilePath);
        if (ChangeSummary.Length > 0)
        {
            builder.AppendLine(ChangeSummary);
        }

        foreach (var line in DiffLines)
        {
            var prefix = line.Kind switch
            {
                DiffLineKind.Added => "+ ",
                DiffLineKind.Removed => "- ",
                _ => "  ",
            };
            builder.AppendLine(prefix + line.Text);
        }

        return builder.ToString();
    }

    private bool CanDecide() => IsComplete && !IsDecided && !_isApplying;

    [RelayCommand(CanExecute = nameof(CanDecide))]
    private async Task AcceptAsync()
    {
        // The editor panel's Accept calls Execute directly, which does not consult CanExecute - so a
        // panel still on screen for a proposal that has since been decided or discarded must not be
        // able to apply it.
        if (!CanDecide() || _isDiscarded)
        {
            return;
        }

        _isApplying = true;
        RejectCommand.NotifyCanExecuteChanged();
        try
        {
            if (PreApplyHook is { } preApply
                && await preApply(_operation!, _fullPath!) is { } vetoReason)
            {
                IsDecided = true;
                DecisionText = "Blocked by a hook";
                ToolResultText =
                    $"Not applied to {FilePath}: a PreToolUse hook blocked this edit. Its reason: {vetoReason}";
                return;
            }

            Apply();
        }
        finally
        {
            _isApplying = false;
            RejectCommand.NotifyCanExecuteChanged();
        }

        if (WasApplied && PostApplyHook is { } postApply
            && await postApply(_operation!, _fullPath!) is { Length: > 0 } feedback)
        {
            HookFeedback = feedback;
            ToolResultText +=
                $"\n\nA PostToolUse hook reported on this file - act on it if it describes a problem:\n{feedback}";
        }
    }

    /// <summary>What a PostToolUse hook said about the file after this edit landed, shown under the
    /// diff so it is visible to the user as well as the model.</summary>
    [ObservableProperty]
    private string? hookFeedback;

    private void Apply()
    {
        var result = _applicationService.Apply(
            _operation!, _fullPath!, _originalContentSnapshot!, _workspaceDirectory, out var failureDetail);

        // Apply just wrote straight to disk if the file was closed, or mutated the now-open buffer
        // if not - and thanks to ShowInEditor, it is now always open. For a file that was already
        // open independently, that buffer-only outcome is correct and expected (see ShowInEditor's
        // remarks). For one that's only open because this proposal opened it for review, flush it
        // ourselves so a closed file's accepted edit is still durable immediately, same as before
        // every proposal started opening its target.
        //
        // Only while that tab is still open, though. Closed in the meantime (opening another solution
        // closes every document while an accept can still be waiting on a PreToolUse hook), Apply has
        // already written the file itself - and saving the closed tab's buffer would put the old text
        // straight back over it.
        if (result == ApplyResult.Applied && _openedForReview && _attachedDocument is { } document
            && _applicationService.IsOpen(document) && !_operation!.IsFileOperation)
        {
            _applicationService.SaveDocument(document);
        }

        WasApplied = result == ApplyResult.Applied;
        IsDecided = true;

        if (_operation!.IsFileOperation)
        {
            DescribeFileOperationOutcome(result, failureDetail);
            RefreshEditorAndStatus();
            return;
        }

        DecisionText = result switch
        {
            ApplyResult.Applied => "Accepted",
            ApplyResult.OutsideWorkspace => "Refused - this path is outside the open solution.",
            ApplyResult.InvalidRange => "Refused - the line range no longer fits the file.",
            _ => "Couldn't apply - the file changed since this was proposed.",
        };
        ToolResultText = result switch
        {
            ApplyResult.Applied =>
                $"Applied to {FilePath}. {_addedLines} line(s) added, {_removedLines} removed; the "
                + $"file is now {_linesAfter} line(s) long (was {_linesBefore}). Every line number "
                + "below the edit has moved, so re-read the file before using start_line/end_line "
                + "on it again.",
            ApplyResult.OutsideWorkspace =>
                $"Not applied: {FilePath} is outside the open solution directory.",
            ApplyResult.InvalidRange =>
                $"Not applied to {FilePath}: {failureDetail} Re-read the file with read_file for "
                + "current line numbers, or use replace_text, which needs no line numbers.",
            _ =>
                $"Not applied to {FilePath}: the file changed after this edit was proposed. {failureDetail} "
                + "Re-read it and send the edit again against its current contents.",
        };
        RefreshEditorAndStatus();
    }

    /// <summary>The decision and the model's tool result for a delete or move, worded for a file rather
    /// than a line range.</summary>
    private void DescribeFileOperationOutcome(ApplyResult result, string? failureDetail)
    {
        var operation = _operation!;
        var verb = operation.IsDeleteFile ? "deleted" : "moved";
        (DecisionText, ToolResultText) = result switch
        {
            ApplyResult.Applied when operation.IsDeleteFile =>
                ("Deleted", $"Deleted {FilePath}; a copy was kept at {FilePath}.bak."),
            ApplyResult.Applied =>
                ("Moved", $"Moved {FilePath} to {operation.NewPath}. Use the new path from now on."),
            ApplyResult.OutsideWorkspace =>
                ("Refused - the path is outside the open solution.",
                 $"Not {verb}: {failureDetail ?? "the path is outside the open solution directory."}"),
            ApplyResult.Conflict =>
                ("Couldn't apply - the file changed since this was proposed.",
                 $"Not {verb}: {FilePath} changed after this was proposed. {failureDetail} Re-read it and decide again."),
            _ =>
                ($"Refused - {failureDetail}", $"Not {verb}: {failureDetail}"),
        };
    }

    [RelayCommand(CanExecute = nameof(CanDecide))]
    private void Reject()
    {
        if (!CanDecide())
        {
            return;
        }

        WasRejectedByUser = true;
        IsDecided = true;
        DecisionText = "Rejected";
        ToolResultText =
            $"The user rejected this edit to {FilePath}; nothing was written. Do not apply it again "
            + "unless they ask for it.";
        RefreshEditorAndStatus();
    }

    partial void OnIsCompleteChanged(bool value)
    {
        AcceptCommand.NotifyCanExecuteChanged();
        RejectCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsDecidedChanged(bool value)
    {
        AcceptCommand.NotifyCanExecuteChanged();
        RejectCommand.NotifyCanExecuteChanged();
    }
}
