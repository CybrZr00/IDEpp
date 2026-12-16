using System.Diagnostics;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Headless.Tests;

public sealed class WriteGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"idepp-guard-{Guid.NewGuid():N}");

    public WriteGuardTests() => Directory.CreateDirectory(Path.Combine(_root, "src"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("src/Orders.cs")]
    [InlineData("src\\New\\Folder\\Thing.cs")]
    [InlineData("README.md")]
    public void Check_AllowsOrdinaryFilesInsideTheWorktree(string file)
    {
        var (fullPath, refusal) = WriteGuard.Check(_root, file, allowBuildFileEdits: false);

        refusal.ShouldBeNull();
        fullPath.ShouldStartWith(_root);
    }

    [Theory]
    [InlineData("../outside.cs", "outside your worktree")]
    [InlineData("C:\\Windows\\win.ini", "outside your worktree")]
    [InlineData(".git/config", "git's own metadata")]
    [InlineData(".git", "git's own metadata")]
    [InlineData("src/.GIT/hooks/pre-commit", "git's own metadata")]
    [InlineData("PROGRA~1/x.cs", "short name")]
    [InlineData("src/Orders.cs:hidden", "different file")]
    [InlineData("src/Orders.cs.", "different file")]
    [InlineData("src /Orders.cs", "different file")]
    [InlineData("App.csproj", "defines how the code builds")]
    [InlineData("Directory.Build.props", "defines how the code builds")]
    [InlineData("NuGet.Config", "defines how the code builds")]
    [InlineData("FamWholesale/package.json", "defines how the code builds")]
    [InlineData("", "required")]
    public void Check_RefusesWhatCouldEscapeOrRunCode(string file, string reason)
    {
        var (fullPath, refusal) = WriteGuard.Check(_root, file, allowBuildFileEdits: false);

        fullPath.ShouldBeNull();
        refusal.ShouldNotBeNull().ShouldContain(reason, Case.Insensitive);
    }

    [Fact]
    public void Check_AllowsBuildFilesWhenTheWorkspaceDoes()
    {
        WriteGuard.Check(_root, "App.csproj", allowBuildFileEdits: true).Refusal.ShouldBeNull();
    }

    [Fact]
    public void Check_RefusesAWriteThroughAJunction()
    {
        var target = Path.Combine(Path.GetTempPath(), $"idepp-junction-target-{Guid.NewGuid():N}");
        Directory.CreateDirectory(target);
        try
        {
            var link = Path.Combine(_root, "linked");
            using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
                   { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            {
                mklink.WaitForExit();
                mklink.ExitCode.ShouldBe(0);
            }

            var (fullPath, refusal) = WriteGuard.Check(_root, "linked/escape.cs", allowBuildFileEdits: false);

            fullPath.ShouldBeNull();
            refusal.ShouldNotBeNull().ShouldContain("junction");
            Directory.Delete(link);
        }
        finally
        {
            Directory.Delete(target, recursive: true);
        }
    }
}
