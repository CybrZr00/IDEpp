using IdePlusPlus.TestRunner;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Shell.Tests;

/// <summary>
/// run_tests used to report every empty run the same way, so a broken build, a filter typo and a
/// timeout all read as "no tests ran". Each case now says which it was.
/// </summary>
public class ToolReportsTestRunTests
{
    private static TestResult Result(string name, TestOutcome outcome) =>
        new(name, outcome, TimeSpan.Zero, null, null);

    [Fact]
    public void WithResults_CountsEachOutcome()
    {
        var outcome = new TestRunOutcome(
            [Result("A.Pass", TestOutcome.Passed), Result("A.Fail", TestOutcome.Failed), Result("A.Skip", TestOutcome.Skipped)],
            1,
            []);

        ToolReports.DescribeProjectRun("Lib.Tests", outcome, null)
            .ShouldBe("Lib.Tests: 1 passed, 1 failed, 1 skipped.");
    }

    [Fact]
    public void NoResults_AndANonZeroExit_SaysTheRunFailedBeforeAnyTest_WithTheOutputTail()
    {
        var outcome = new TestRunOutcome([], 1, ["Restoring...", "Foo.cs(3,5): error CS1002: ; expected"]);

        var text = ToolReports.DescribeProjectRun("Lib.Tests", outcome, "Foo");

        text.ShouldStartWith("Lib.Tests: the run failed before any test reported a result (exit code 1)");
        text.ShouldContain("error CS1002");
        text.ShouldNotContain("matched");
    }

    [Fact]
    public void NoResults_ExitZero_WithAFilter_SaysTheFilterMatchedNothing()
    {
        ToolReports.DescribeProjectRun("Lib.Tests", new TestRunOutcome([], 0, []), "NoSuchTest")
            .ShouldBe("Lib.Tests: no test matched the filter 'NoSuchTest'.");
    }

    [Fact]
    public void NoResults_ExitZero_WithoutAFilter_SaysTheProjectHasNoTests()
    {
        ToolReports.DescribeProjectRun("Lib.Tests", new TestRunOutcome([], 0, []), null)
            .ShouldBe("Lib.Tests: contains no tests.");
    }
}
