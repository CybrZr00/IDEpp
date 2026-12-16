using IdePlusPlus.Copilot.Core;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Headless.Tests;

public sealed class ProposalServiceTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(2);

    private readonly TempRepo _repo = new();
    private readonly CancellationTokenSource _host = new();

    public void Dispose()
    {
        _host.Cancel();
        _repo.Dispose();
    }

    private (ProposalService Service, ScriptedChatClient Client, ProposalStore Store) Create(params string[] checks)
    {
        var config = _repo.Config(checks);
        var client = new ScriptedChatClient();
        var store = new ProposalStore(config.EffectiveDataRoot);
        return (new ProposalService(config, client, new GitCli(), store, _host.Token), client, store);
    }

    private static IReadOnlyList<ChatStreamEvent>[] EditThenSubmit(string newText, string summary) =>
    [
        [ScriptedChatClient.Call("edit_file", $$"""{"file":"Greeter.cs","mode":"replace","old_text":"\"hello\"","new_text":{{System.Text.Json.JsonSerializer.Serialize(newText)}}}""")],
        [ScriptedChatClient.Call("submit_proposal", $$"""{"summary":{{System.Text.Json.JsonSerializer.Serialize(summary)}},"plan":"Greeter.cs: changed the greeting.","risks":"Callers comparing the text.","tests_run":"none"}""")],
    ];

    [Fact]
    public async Task Propose_ThenApply_CommitsTheApprovedDiffToItsOwnBranch()
    {
        var (service, client, _) = Create("exit 0", "echo failing check & exit 3");
        client.Enqueue(EditThenSubmit("\"hi\"", "Say hi instead of hello"));

        var started = await service.ProposeAsync("demo", "Greeter should say hi.", "226601", null, CancellationToken.None);
        var proposal = await service.WaitAsync(started.Id, Wait, CancellationToken.None);

        proposal.Status.ShouldBe(ProposalStatus.Ready, proposal.Error);
        proposal.Branch.ShouldStartWith("rosey/t226601-");
        proposal.Summary.ShouldBe("Say hi instead of hello");
        proposal.DiffHash.ShouldNotBeNull().Length.ShouldBe(16);
        proposal.HasUnappliedChanges.ShouldBeTrue();
        proposal.Checks.Select(c => c.Passed).ShouldBe([true, false]);
        proposal.Checks[1].OutputTail.ShouldContain("failing check");
        service.LoadDiff(proposal.Id).ShouldNotBeNull().ShouldContain("+    string Hello() => \"hi\";");

        // The person's own clone is untouched: the work is in the proposal's worktree.
        File.ReadAllText(Path.Combine(_repo.Repo, "Greeter.cs")).ShouldContain("\"hello\"");
        File.ReadAllText(Path.Combine(proposal.Worktree, "Greeter.cs")).ShouldContain("\"hi\"");

        // The worker saw the goal fenced as data and the repository's instructions slot.
        client.Requests[0][1].Content.ShouldContain("<<<DATA\nGreeter should say hi.\nDATA>>>");

        var wrongHash = await Should.ThrowAsync<HeadlessException>(() => service.ApplyAsync(proposal.Id, "0000000000000000", null, CancellationToken.None));
        wrongHash.Message.ShouldContain("not the change the user approved");

        var (applied, note) = await service.ApplyAsync(proposal.Id, proposal.DiffHash!, null, CancellationToken.None);

        note.ShouldContain("Nothing was pushed");
        applied.Status.ShouldBe(ProposalStatus.Applied);
        applied.AppliedCommit.ShouldNotBeNull();
        var message = TempRepo.GitIn(proposal.Worktree, "log", "-1", "--format=%B");
        message.ShouldStartWith("Say hi instead of hello");
        message.ShouldContain("Ticket: 226601");
        message.ShouldContain("Approved-by: ");
        TempRepo.GitIn(_repo.Repo, "rev-parse", proposal.Branch).ShouldBe(applied.AppliedCommit);
        TempRepo.GitIn(_repo.Repo, "rev-parse", "master").ShouldBe(proposal.BaseCommit);

        await Should.ThrowAsync<HeadlessException>(() => service.ApplyAsync(proposal.Id, proposal.DiffHash!, null, CancellationToken.None));
    }

    [Fact]
    public async Task Revise_StartsAFreshWorkerWithTheFeedbackAndANewHash()
    {
        var (service, client, _) = Create();
        client.Enqueue(EditThenSubmit("\"hi\"", "Say hi"));
        var first = await service.WaitAsync((await service.ProposeAsync("Demo", "Say hi.", null, null, CancellationToken.None)).Id, Wait, CancellationToken.None);
        first.Status.ShouldBe(ProposalStatus.Ready, first.Error);

        client.Enqueue(
            [ScriptedChatClient.Call("edit_file", """{"file":"Greeter.cs","mode":"replace","old_text":"\"hi\"","new_text":"\"hi there\""}""")],
            [ScriptedChatClient.Call("submit_proposal", """{"summary":"Say hi there","plan":"Greeter.cs: friendlier greeting.","risks":"none","tests_run":"none"}""")]);

        await service.ReviseAsync(first.Id, "Make it 'hi there'.", CancellationToken.None);
        var revised = await service.WaitAsync(first.Id, Wait, CancellationToken.None);

        revised.Status.ShouldBe(ProposalStatus.Ready, revised.Error);
        revised.Summary.ShouldBe("Say hi there");
        revised.DiffHash.ShouldNotBe(first.DiffHash);
        revised.Revisions.ShouldHaveSingleItem().DiffHash.ShouldBe(first.DiffHash);
        var reviseTask = client.Requests[2][1].Content;
        reviseTask.ShouldContain("Make it 'hi there'.");
        reviseTask.ShouldContain("+    string Hello() => \"hi\";");
    }

    [Fact]
    public async Task AWorkerThatChangesNothing_Fails()
    {
        var (service, client, _) = Create();
        client.Enqueue([new TextDelta("I looked and everything is fine.")]);

        var proposal = await service.WaitAsync((await service.ProposeAsync("Demo", "Check it.", null, null, CancellationToken.None)).Id, Wait, CancellationToken.None);

        proposal.Status.ShouldBe(ProposalStatus.Failed);
        proposal.Error.ShouldBe("The worker changed nothing.");
        proposal.WorkerNote.ShouldNotBeNull().ShouldContain("everything is fine");
        proposal.DiffHash.ShouldBeNull();
    }

    [Fact]
    public async Task OnlyOneWorkerRunsAtATime_AndStopKeepsTheWorktree()
    {
        var (service, client, _) = Create();
        client.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = await service.ProposeAsync("Demo", "First.", null, null, CancellationToken.None);

        service.IsRunning(running.Id).ShouldBeTrue();
        var busy = await Should.ThrowAsync<HeadlessException>(() => service.ProposeAsync("Demo", "Second.", null, null, CancellationToken.None));
        busy.Message.ShouldContain(running.Id);

        service.Stop(running.Id);
        var stopped = await service.WaitAsync(running.Id, Wait, CancellationToken.None);

        stopped.Status.ShouldBe(ProposalStatus.Stopped);
        Directory.Exists(stopped.Worktree).ShouldBeTrue();
    }

    [Fact]
    public async Task Discard_RemovesTheWorktreeAndTheUnpushedBranch()
    {
        var (service, client, _) = Create();
        client.Enqueue(EditThenSubmit("\"hi\"", "Say hi"));
        var proposal = await service.WaitAsync((await service.ProposeAsync("Demo", "Say hi.", null, null, CancellationToken.None)).Id, Wait, CancellationToken.None);

        await Should.ThrowAsync<HeadlessException>(() => service.PushAsync(proposal.Id, CancellationToken.None));
        var (discarded, note) = await service.DiscardAsync(proposal.Id, CancellationToken.None);

        discarded.Status.ShouldBe(ProposalStatus.Discarded);
        note.ShouldContain("Deleted the local branch");
        Directory.Exists(proposal.Worktree).ShouldBeFalse();
        TempRepo.GitIn(_repo.Repo, "branch", "--list", proposal.Branch).ShouldBeEmpty();
    }

    [Fact]
    public void RecoverInterrupted_MarksARunLeftRunning()
    {
        var (service, _, store) = Create();
        store.Save(new Proposal { Id = "1216-0900-abc", Workspace = "Demo", Status = ProposalStatus.Running, CreatedUtc = DateTimeOffset.UtcNow });

        service.RecoverInterrupted();

        var recovered = service.Get("1216-0900-abc");
        recovered.Status.ShouldBe(ProposalStatus.Interrupted);
        recovered.Error.ShouldNotBeNull().ShouldContain("revise_fix");
    }

    [Fact]
    public async Task Propose_RefusesAnUnknownWorkspaceARefThatLooksLikeAnOptionAndAnEmptyGoal()
    {
        var (service, _, _) = Create();

        (await Should.ThrowAsync<HeadlessException>(() => service.ProposeAsync("Nope", "x", null, null, CancellationToken.None))).Message.ShouldContain("Demo");
        await Should.ThrowAsync<HeadlessException>(() => service.ProposeAsync("Demo", "x", null, "--upload-pack=calc", CancellationToken.None));
        await Should.ThrowAsync<HeadlessException>(() => service.ProposeAsync("Demo", " ", null, null, CancellationToken.None));
    }

    [Theory]
    [InlineData("226601", "Fix it", "rosey/t226601-")]
    [InlineData(null, "Orders page 500s when CustomerID is null!", "rosey/orders-page-500s-when-customerid-")]
    [InlineData("  ", "???", "rosey/fix-")]
    public void BranchName_IsSafeAndReadable(string? ticket, string goal, string prefix)
    {
        var branch = ProposalService.BranchName(ticket, goal, "1216-1432-k3q");

        branch.ShouldStartWith(prefix);
        branch.ShouldEndWith("-1216-1432-k3q");
        branch.ShouldMatch("^rosey/[a-z0-9-]+$");
    }
}
