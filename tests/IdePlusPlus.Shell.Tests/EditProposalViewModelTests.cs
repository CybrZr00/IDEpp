using IdePlusPlus.Copilot.Diff;
using IdePlusPlus.Editor;
using IdePlusPlus.Shell.ToolPanes;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Shell.Tests;

/// <summary>
/// Covers ToolResultText, which is what the model is told came of its own edit. Before it existed
/// an edit-only iteration put nothing in chat history but a synthetic "- Applied edit to {path}."
/// user message, so the model could not tell an applied edit from a refused one and had no way to
/// notice it had just removed most of a file.
/// </summary>
public class EditProposalViewModelTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "IdePlusPlusProposalTests", Guid.NewGuid().ToString("N"));

    private readonly EditorWorkspace _workspace;
    private readonly EditApplicationService _service;

    public EditProposalViewModelTests()
    {
        Directory.CreateDirectory(_root);
        _workspace = new EditorWorkspace(Path.Combine(_root, "recent-files.json"));
        _service = new EditApplicationService(_workspace);

        // ShowInEditor pushes through this ambient locator - in the real app App.xaml.cs sets it
        // once at startup (see EditorServices' remarks), which never runs here.
        EditorServices.DiffPreview = new DiffPreviewRequest();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }

    private EditProposalViewModel Complete(EditOperation operation, string? workspace, string argumentsJson = "{}")
    {
        var proposal = new EditProposalViewModel("call-1", _service);
        proposal.Complete(
            new EditProposalEvent
            {
                ToolCallId = "call-1",
                Status = EditProposalStatus.Complete,
                Operation = operation,
                ArgumentsJson = argumentsJson,
            },
            workspace);
        return proposal;
    }

    private static EditOperation ReplaceRange(string file, int? start, int? end, string newText) =>
        new(file, "replace_range", start, end, newText);

    [Fact]
    public void ToolResultText_BeforeTheCallEvenCompletes_SaysNothingWasWritten()
    {
        new EditProposalViewModel("call-1", _service).ToolResultText.ShouldContain("cut off");
    }

    [Fact]
    public void Complete_OutsideTheWorkspace_ReportsThatNothingWasApplied()
    {
        var proposal = Complete(ReplaceRange(@"..\..\Evil.cs", 1, 1, "x"), _root);

        proposal.IsDecided.ShouldBeTrue();
        proposal.WasApplied.ShouldBeFalse();
        proposal.ToolResultText.ShouldContain("Not applied");
        proposal.ToolResultText.ShouldContain("outside the open solution");
    }

    [Fact]
    public void Complete_WithNoSolutionOpen_SaysSo()
    {
        Complete(ReplaceRange("Foo.cs", 1, 1, "x"), null)
            .ToolResultText.ShouldContain("no solution is open");
    }

    /// <summary>The refusal message is the model's only route back to a working edit, so the
    /// actionable part of it has to survive into the tool result.</summary>
    [Fact]
    public void Complete_WithAStaleLineRange_PassesTheActionableReasonThrough()
    {
        WriteFile("Foo.cs", "a\nb\nc");

        var result = Complete(ReplaceRange("Foo.cs", 2, 99, "x"), _root).ToolResultText;

        result.ShouldContain("Not applied to Foo.cs");
        result.ShouldContain("99");
        result.ShouldContain("Re-read the file");
    }

    [Fact]
    public void Complete_WithoutAnEndLine_IsReportedAsNotApplied()
    {
        WriteFile("Foo.cs", "a\nb\nc");

        Complete(ReplaceRange("Foo.cs", 2, null, "x"), _root)
            .ToolResultText.ShouldContain("end_line");
    }

    [Fact]
    public void Complete_ButNotYetDecided_SaysItIsWaitingOnTheUser()
    {
        WriteFile("Foo.cs", "a\nb\nc");

        var proposal = Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root);

        proposal.IsDecided.ShouldBeFalse();
        proposal.ToolResultText.ShouldContain("Waiting for the user");
        proposal.ToolResultText.ShouldContain("Nothing has been written");
    }

    [Fact]
    public void Accept_ReportsTheLineCountsAndThatLineNumbersHaveMoved()
    {
        WriteFile("Foo.cs", "a\nb\nc\nd\ne");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 4, "B"), _root);

        proposal.AcceptCommand.Execute(null);

        proposal.WasApplied.ShouldBeTrue();
        proposal.ToolResultText.ShouldContain("Applied to Foo.cs");
        proposal.ToolResultText.ShouldContain("now 3 line(s) long (was 5)");
        proposal.ToolResultText.ShouldContain("line number");
        File.ReadAllText(Path.Combine(_root, "Foo.cs")).ShouldBe("a\nB\ne");
    }

    /// <summary>
    /// ShowInEditor opens the proposal's target file in the editor for review before a decision is
    /// made - which means EditApplicationService.Apply always finds it open by the time Accept runs,
    /// and its buffer-only branch would otherwise leave a closed file's accepted edit sitting only in
    /// memory. openedForReview:true is how Accept() knows to flush it straight to disk itself,
    /// restoring the same immediate-durability guarantee a closed file's edit already had before this
    /// proposal touched it.
    /// </summary>
    [Fact]
    public void Accept_AfterShowInEditorOpenedAPreviouslyClosedFile_StillWritesToDiskImmediately()
    {
        var path = WriteFile("Foo.cs", "a\nb\nc\nd\ne");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 4, "B"), _root);
        var document = _workspace.Open(path)!;
        proposal.ShowInEditor(document, openedForReview: true);

        proposal.AcceptCommand.Execute(null);

        proposal.WasApplied.ShouldBeTrue();
        File.ReadAllText(path).ShouldBe("a\nB\ne");
        document.IsDirty.ShouldBeFalse();
    }

    /// <summary>The review tab can be closed before the accept lands - opening another solution closes
    /// every document while an accept may still be waiting on a PreToolUse hook. Apply then writes the
    /// file itself, and the closed tab's stale buffer must not be saved back over it.</summary>
    [Fact]
    public void Accept_AfterItsReviewTabWasClosed_KeepsTheEditOnDisk()
    {
        var path = WriteFile("Foo.cs", "a\nb\nc\nd\ne");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 4, "B"), _root);
        var document = _workspace.Open(path)!;
        proposal.ShowInEditor(document, openedForReview: true);
        _workspace.Close(document);

        proposal.AcceptCommand.Execute(null);

        proposal.WasApplied.ShouldBeTrue();
        File.ReadAllText(path).ShouldBe("a\nB\ne");
    }

    /// <summary>The other half of the guarantee above: a file the user already had open
    /// independently must keep behaving exactly as before - accepting an edit to it stays buffer-only,
    /// so the user can still review/undo it in the editor before it reaches disk.</summary>
    [Fact]
    public void Accept_ForAFileAlreadyOpenBeforeTheProposal_LeavesDiskUntouchedUntilSaved()
    {
        var path = WriteFile("Foo.cs", "a\nb\nc\nd\ne");
        var document = _workspace.Open(path)!;
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 4, "B"), _root);
        proposal.ShowInEditor(document, openedForReview: false);

        proposal.AcceptCommand.Execute(null);

        proposal.WasApplied.ShouldBeTrue();
        document.TextDocument.Text.ShouldBe("a\nB\ne");
        File.ReadAllText(path).ShouldBe("a\nb\nc\nd\ne");
    }

    /// <summary>The other real gap this closes: a propose_edit that creates a brand-new file targets
    /// a path with nothing open and nothing on disk. Complete()/Apply() already tolerate that (diffing
    /// against "" and writing fresh), but only once something has opened a document for the review
    /// panel to attach to first - EditorWorkspace.OpenOrCreate is that something.</summary>
    [Fact]
    public void Accept_ForANewlyCreatedFileOpenedForReview_WritesItToDisk()
    {
        var path = Path.Combine(_root, "New.md");
        var proposal = Complete(new EditOperation(path, "whole_file", null, null, "hello"), _root);
        var document = _workspace.OpenOrCreate(path)!;
        proposal.ShowInEditor(document, openedForReview: true);

        proposal.AcceptCommand.Execute(null);

        proposal.WasApplied.ShouldBeTrue();
        File.Exists(path).ShouldBeTrue();
        File.ReadAllText(path).ShouldBe("hello");
    }

    /// <summary>The subfolder case specifically - a real crash caught by live-testing this feature:
    /// creating a file inside a subfolder that doesn't exist yet reached EditorWorkspace.Save (via
    /// SaveDocument) before Save started creating the directory itself, throwing an unhandled
    /// DirectoryNotFoundException that aborted Accept partway through, leaving IsDecided false.</summary>
    [Fact]
    public void Accept_ForANewlyCreatedFileInANewSubfolder_CreatesTheDirectoryAndWritesIt()
    {
        var path = Path.Combine(_root, "scratch", "new.md");
        var proposal = Complete(new EditOperation(path, "whole_file", null, null, "hello"), _root);
        var document = _workspace.OpenOrCreate(path)!;
        proposal.ShowInEditor(document, openedForReview: true);

        proposal.AcceptCommand.Execute(null);

        proposal.IsDecided.ShouldBeTrue();
        proposal.WasApplied.ShouldBeTrue();
        File.ReadAllText(path).ShouldBe("hello");
    }

    /// <summary>The tripwire for silent truncation: the model can only notice it deleted most of a
    /// file if the result says how much of it is left.</summary>
    [Fact]
    public void Accept_AfterALargeDeletion_ReportsTheShrinkInTheResult()
    {
        WriteFile("Big.cs", string.Join("\n", Enumerable.Range(1, 400).Select(i => $"line {i}")));
        var proposal = Complete(ReplaceRange("Big.cs", 1, 400, "line 1"), _root);

        proposal.AcceptCommand.Execute(null);

        proposal.IsLargeDeletion.ShouldBeTrue();
        proposal.ToolResultText.ShouldContain("399 removed");
        proposal.ToolResultText.ShouldContain("now 1 line(s) long (was 400)");
    }

    /// <summary>Auto Mode applies edits with nobody looking. Before it does, the model is told that
    /// a mass deletion is being held back and why - so it can say "that was not what I meant"
    /// rather than waiting silently.</summary>
    [Fact]
    public void Complete_WithAMassDeletion_TellsTheModelItIsHeldForConfirmation()
    {
        WriteFile("Big.cs", string.Join("\n", Enumerable.Range(1, 400).Select(i => $"line {i}")));

        var proposal = Complete(ReplaceRange("Big.cs", 1, 400, "line 1"), _root);

        proposal.IsLargeDeletion.ShouldBeTrue();
        proposal.IsDecided.ShouldBeFalse();
        proposal.AcceptCommand.CanExecute(null).ShouldBeTrue();
        proposal.ToolResultText.ShouldContain("Not applied yet");
        proposal.ToolResultText.ShouldContain("400 lines down to 1");
    }

    [Fact]
    public void Complete_WithAnOrdinaryEdit_IsNotFlaggedAsALargeDeletion()
    {
        WriteFile("Foo.cs", "a\nb\nc\nd\ne");

        Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root).IsLargeDeletion.ShouldBeFalse();
    }

    [Fact]
    public void Accept_WhenTheFileChangedAfterTheProposal_ReportsTheConflict()
    {
        var path = WriteFile("Foo.cs", "a\nb\nc");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root);
        File.WriteAllText(path, "totally different");

        proposal.AcceptCommand.Execute(null);

        proposal.WasApplied.ShouldBeFalse();
        proposal.ToolResultText.ShouldContain("changed after this edit was proposed");
        File.ReadAllText(path).ShouldBe("totally different");
    }

    [Fact]
    public void Reject_TellsTheModelNotToReapplyIt()
    {
        WriteFile("Foo.cs", "a\nb\nc");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root);

        proposal.RejectCommand.Execute(null);

        proposal.WasApplied.ShouldBeFalse();
        proposal.ToolResultText.ShouldContain("rejected");
        proposal.ToolResultText.ShouldContain("unless they ask");
    }

    /// <summary>The arguments are replayed verbatim so the call appears in history as the model
    /// actually made it.</summary>
    [Fact]
    public void Complete_KeepsTheArgumentsJsonForReplayIntoHistory()
    {
        WriteFile("Foo.cs", "a\nb\nc");
        const string arguments = """{"file":"Foo.cs","mode":"replace_range","start_line":2,"end_line":2,"new_text":"B"}""";

        Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root, arguments).ArgumentsJson.ShouldBe(arguments);
    }

    [Fact]
    public void Complete_WithAnAnchoredEdit_AppliesAndReportsIt()
    {
        WriteFile("Foo.cs", "int a = 1;\nint b = 2;");
        var proposal = Complete(
            new EditOperation("Foo.cs", "replace_text", null, null, "int b = 3;", "int b = 2;"), _root);

        proposal.AcceptCommand.Execute(null);

        proposal.WasApplied.ShouldBeTrue();
        File.ReadAllText(Path.Combine(_root, "Foo.cs")).ShouldBe("int a = 1;\nint b = 3;");
    }

    [Fact]
    public void TargetsPathUnder_ForAFileInsideTheGivenDirectory_IsTrue()
    {
        WriteFile("Foo.cs", "a\nb\nc");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root);

        proposal.TargetsPathUnder(_root).ShouldBeTrue();
    }

    [Fact]
    public void TargetsPathUnder_ForAFileOutsideTheGivenDirectory_IsFalse()
    {
        WriteFile("Foo.cs", "a\nb\nc");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root);

        proposal.TargetsPathUnder(Path.Combine(_root, "skills")).ShouldBeFalse();
    }

    /// <summary>A same-prefixed sibling ("skills-backup") must not pass as "inside skills" - the
    /// same boundary WorkspaceFileReader.ResolveWithinRoot guards against for the workspace root
    /// itself.</summary>
    [Fact]
    public void TargetsPathUnder_ForASimilarlyNamedSiblingDirectory_IsFalse()
    {
        Directory.CreateDirectory(Path.Combine(_root, "skills-backup"));
        WriteFile("skills-backup/marker.md", "content");
        var proposal = Complete(ReplaceRange("skills-backup/marker.md", 1, 1, "x"), _root);

        proposal.TargetsPathUnder(Path.Combine(_root, "skills")).ShouldBeFalse();
    }

    [Fact]
    public void ExplainHeldForManualReview_OverridesTheWaitingMessageWithTheGivenReason()
    {
        WriteFile("Foo.cs", "a\nb\nc");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root);

        proposal.ExplainHeldForManualReview("this saves a skill");

        proposal.IsDecided.ShouldBeFalse();
        proposal.ToolResultText.ShouldContain("Not applied yet");
        proposal.ToolResultText.ShouldContain("this saves a skill");
    }

    [Fact]
    public void ExplainHeldForManualReview_OnceAlreadyDecided_DoesNothing()
    {
        WriteFile("Foo.cs", "a\nb\nc");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root);
        proposal.AcceptCommand.Execute(null);
        var appliedText = proposal.ToolResultText;

        proposal.ExplainHeldForManualReview("too late");

        proposal.ToolResultText.ShouldBe(appliedText);
    }

    /// <summary>
    /// Discard is how a proposal is withdrawn when its conversation goes away (New Chat, or another
    /// solution being opened). Before it existed, clearing the chat left the diff panel in the editor
    /// with a live Accept button that no conversation would ever hear about.
    /// </summary>
    [Fact]
    public void Discard_AnUndecidedProposal_ClosesItUnappliedAndTakesDownItsPanel()
    {
        var path = WriteFile("Foo.cs", "a\nb\nc");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root);
        var document = _workspace.Open(path)!;
        proposal.ShowInEditor(document, openedForReview: true);
        EditorServices.DiffPreview.CurrentFor(document).ShouldNotBeNull();

        proposal.Discard("Discarded - a new conversation was started.");

        proposal.IsDecided.ShouldBeTrue();
        proposal.WasApplied.ShouldBeFalse();
        proposal.StatusText.ShouldBe("Discarded - a new conversation was started.");
        proposal.ToolResultText.ShouldStartWith("Not applied");
        EditorServices.DiffPreview.CurrentFor(document).ShouldBeNull();
        File.ReadAllText(path).ShouldBe("a\nb\nc");
    }

    /// <summary>The panel's Accept calls AcceptCommand.Execute directly, which does not check
    /// CanExecute - so a panel captured before the discard must not be able to write the edit.</summary>
    [Fact]
    public void Discard_ThenAStaleAcceptFromThePanel_WritesNothing()
    {
        var path = WriteFile("Foo.cs", "a\nb\nc");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root);
        var document = _workspace.Open(path)!;
        proposal.ShowInEditor(document, openedForReview: true);
        var stalePanel = EditorServices.DiffPreview.CurrentFor(document)!;

        proposal.Discard("Discarded.");
        stalePanel.Accept!.Invoke();

        proposal.WasApplied.ShouldBeFalse();
        File.ReadAllText(path).ShouldBe("a\nb\nc");
        document.TextDocument.Text.ShouldBe("a\nb\nc");
    }

    [Fact]
    public void Discard_AnAlreadyAcceptedProposal_KeepsItsOutcomeButClearsItsBanner()
    {
        var path = WriteFile("Foo.cs", "a\nb\nc");
        var proposal = Complete(ReplaceRange("Foo.cs", 2, 2, "B"), _root);
        var document = _workspace.Open(path)!;
        proposal.ShowInEditor(document, openedForReview: true);
        proposal.AcceptCommand.Execute(null);

        proposal.Discard("Discarded.");

        proposal.WasApplied.ShouldBeTrue();
        proposal.DecisionText.ShouldBe("Accepted");
        EditorServices.DiffPreview.CurrentFor(document).ShouldBeNull();
    }

    /// <summary>Two proposals for the same file share one panel slot; withdrawing the older one must
    /// not take down the panel the newer one is showing.</summary>
    [Fact]
    public void Discard_LeavesAPanelThatAnotherProposalHasSinceReplaced()
    {
        var path = WriteFile("Foo.cs", "a\nb\nc");
        var document = _workspace.Open(path)!;
        var older = Complete(ReplaceRange("Foo.cs", 1, 1, "A"), _root);
        older.ShowInEditor(document, openedForReview: false);
        var newer = Complete(ReplaceRange("Foo.cs", 3, 3, "C"), _root);
        newer.ShowInEditor(document, openedForReview: false);
        var newerPanel = EditorServices.DiffPreview.CurrentFor(document);

        older.Discard("Discarded.");

        EditorServices.DiffPreview.CurrentFor(document).ShouldBeSameAs(newerPanel);
    }

    // ---- delete_file and move_file ----

    [Fact]
    public void ADelete_NeedsItsOwnReview_AndAcceptingItRemovesTheFile()
    {
        var path = WriteFile("Old.cs", "a\nb\nc");
        var document = _workspace.Open(path)!;
        var proposal = Complete(new EditOperation("Old.cs", EditOperation.DeleteFileMode, null, null, ""), _root);
        proposal.ShowInEditor(document, openedForReview: true);

        proposal.IsDecided.ShouldBeFalse();
        proposal.RequiresIndividualReview.ShouldBeTrue();
        proposal.ChangeSummary.ShouldBe("Delete Old.cs (3 lines)");

        proposal.AcceptCommand.Execute(null);

        proposal.WasApplied.ShouldBeTrue(proposal.ToolResultText);
        proposal.DecisionText.ShouldBe("Deleted");
        proposal.ToolResultText.ShouldContain("Old.cs.bak");
        File.Exists(path).ShouldBeFalse();
        _workspace.OpenDocuments.ShouldNotContain(document);
    }

    [Fact]
    public void AMove_AcceptingItMovesTheFile_AndTheModelIsToldTheNewPath()
    {
        var path = WriteFile("Old.cs", "class Old { }");
        var proposal = Complete(new EditOperation("Old.cs", EditOperation.MoveFileMode, null, null, "", null, "Sub/New.cs"), _root);

        proposal.RequiresIndividualReview.ShouldBeFalse();
        proposal.ChangeSummary.ShouldBe("Move Old.cs -> Sub/New.cs");
        proposal.DiffLines.ShouldBeEmpty();

        proposal.AcceptCommand.Execute(null);

        proposal.WasApplied.ShouldBeTrue(proposal.ToolResultText);
        proposal.DecisionText.ShouldBe("Moved");
        proposal.ToolResultText.ShouldContain("Sub/New.cs");
        File.Exists(path).ShouldBeFalse();
        File.ReadAllText(Path.Combine(_root, "Sub", "New.cs")).ShouldBe("class Old { }");
    }

    [Fact]
    public void ADeleteOfAMissingFile_IsRefusedOnArrival_WithAcceptDisabled()
    {
        var proposal = Complete(new EditOperation("Nope.cs", EditOperation.DeleteFileMode, null, null, ""), _root);

        proposal.IsDecided.ShouldBeTrue();
        proposal.AcceptCommand.CanExecute(null).ShouldBeFalse();
        proposal.ToolResultText.ShouldContain("does not exist");
    }

    [Fact]
    public void AMoveOntoAnExistingFile_IsRefusedOnArrival_WithAcceptDisabled()
    {
        WriteFile("Old.cs", "old");
        WriteFile("New.cs", "taken");

        var proposal = Complete(new EditOperation("Old.cs", EditOperation.MoveFileMode, null, null, "", null, "New.cs"), _root);

        proposal.IsDecided.ShouldBeTrue();
        proposal.AcceptCommand.CanExecute(null).ShouldBeFalse();
        proposal.ToolResultText.ShouldContain("already exists");
        File.ReadAllText(Path.Combine(_root, "New.cs")).ShouldBe("taken");
    }
}

