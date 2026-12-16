using Shouldly;
using Xunit;

namespace IdePlusPlus.Headless.Tests;

public class WorkspaceClonerTests
{
    [Fact]
    public async Task AMissingWorkspace_IsClonedInTheBackground_AndKeepsItsGitSettings()
    {
        using var repo = new TempRepo();
        var target = Path.Combine(repo.Root, "clones", "Demo");
        var workspace = new WorkspaceConfig
        {
            Name = "Demo",
            Path = target,
            Remote = repo.Repo,
            RemoteGitConfig = ["http.https://tfs.example:8079.allowNTLMAuth=true"],
        };
        var cloner = new WorkspaceCloner(new HeadlessConfig { Workspaces = [workspace] });

        Should.Throw<HeadlessException>(() => cloner.EnsureReady(workspace)).Message.ShouldContain("Started cloning Demo");
        cloner.Status(workspace).ShouldNotBeNull();
        await cloner.WhenIdleAsync();

        cloner.EnsureReady(workspace);
        cloner.Status(workspace).ShouldBeNull();
        File.Exists(Path.Combine(target, "Greeter.cs")).ShouldBeTrue();
        Directory.Exists(target + ".cloning").ShouldBeFalse();
        TempRepo.GitIn(target, "config", "http.https://tfs.example:8079.allowNTLMAuth").Trim().ShouldBe("true");
        TempRepo.GitIn(target, "remote", "get-url", "origin").Trim().ShouldBe(repo.Repo);
    }

    [Fact]
    public async Task AFailedClone_SaysWhy_AndLeavesNoFolderBehind()
    {
        using var repo = new TempRepo();
        var target = Path.Combine(repo.Root, "clones", "Gone");
        var workspace = new WorkspaceConfig { Name = "Gone", Path = target, Remote = Path.Combine(repo.Root, "no-such-repo") };
        var cloner = new WorkspaceCloner(new HeadlessConfig { Workspaces = [workspace] });

        cloner.StartMissing(CancellationToken.None);
        await cloner.WhenIdleAsync();

        cloner.Status(workspace).ShouldNotBeNull().ShouldStartWith("clone failed:");
        var message = Should.Throw<HeadlessException>(() => cloner.EnsureReady(workspace)).Message;
        message.ShouldContain("Cloning Gone from");
        message.ShouldContain("failed");
        Directory.Exists(target).ShouldBeFalse();
        Directory.Exists(target + ".cloning").ShouldBeFalse();
    }

    [Fact]
    public void AWorkspaceWithoutARemote_IsLeftAlone()
    {
        var workspace = new WorkspaceConfig { Name = "Local", Path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) };
        var cloner = new WorkspaceCloner(new HeadlessConfig { Workspaces = [workspace] });

        cloner.EnsureReady(workspace);
        cloner.Status(workspace).ShouldBeNull();
    }
}
