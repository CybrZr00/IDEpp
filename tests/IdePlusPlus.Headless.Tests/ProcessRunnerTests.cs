using Shouldly;
using Xunit;

namespace IdePlusPlus.Headless.Tests;

public class ProcessRunnerTests
{
    private static readonly string Here = Path.GetTempPath();

    [Fact]
    public async Task RunShellAsync_PassesAQuotedCommandLineThroughAsWritten()
    {
        var result = await ProcessRunner.RunShellAsync("echo \"a b\" & echo \"c\"", Here, TimeSpan.FromSeconds(30), CancellationToken.None);

        result.Succeeded.ShouldBeTrue(result.Output);
        result.Output.ShouldBe("\"a b\" \n\"c\"");
    }

    [Fact]
    public async Task RunShellAsync_ReportsTheExitCode()
    {
        var result = await ProcessRunner.RunShellAsync("exit 7", Here, TimeSpan.FromSeconds(30), CancellationToken.None);

        result.ExitCode.ShouldBe(7);
        result.Succeeded.ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_KillsTheProcessTreeWhenItRunsPastItsTime()
    {
        var result = await ProcessRunner.RunShellAsync("ping -n 30 127.0.0.1 > nul", Here, TimeSpan.FromSeconds(1), CancellationToken.None);

        result.TimedOut.ShouldBeTrue();
        result.Succeeded.ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_ReportsAProgramThatIsNotThere()
    {
        var result = await ProcessRunner.RunAsync("no-such-program-idepp", [], Here, TimeSpan.FromSeconds(10), CancellationToken.None);

        result.ExitCode.ShouldBe(-1);
        result.Output.ShouldStartWith("Could not start");
    }

    [Fact]
    public async Task RunAsync_KeepsTheEndOfLongOutput()
    {
        var result = await ProcessRunner.RunAsync("cmd.exe", ["/d", "/c", "for /l %i in (1,1,400) do @echo line %i"], Here, TimeSpan.FromSeconds(30), CancellationToken.None, maxOutputChars: 200);

        result.Output.ShouldStartWith("[earlier output cut]");
        result.Output.ShouldEndWith("line 400");
    }
}
