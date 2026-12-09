using System.IO;
using System.Text;
using IdePlusPlus.Build;
using IdePlusPlus.Copilot.Core;
using IdePlusPlus.TestRunner;

namespace IdePlusPlus.Shell;

/// <summary>
/// How build, test and capped tool output is reported to a model - shared by the chat pane's own
/// tools and an Ultra worker's, so a worker reads a build failure in exactly the words the primary
/// conversation does and the two cannot drift.
/// </summary>
internal static class ToolReports
{
    /// <summary>
    /// Builds the report for one solution or project build.
    ///
    /// <paramref name="skippedProjects"/> names the projects the build did not cover because the user
    /// has them unloaded in IDE++ (see SolutionBuildTarget). It is reported as its own line right after
    /// the summary: a passing build that quietly left a project out would otherwise read as proof that
    /// the whole solution compiles. Null or empty appends nothing, so a build with nothing unloaded
    /// reports exactly what it always did.
    /// </summary>
    public static string FormatBuildReport(
        int exitCode,
        string configuration,
        IReadOnlyList<string> saved,
        List<string> outputLines,
        IReadOnlyList<string>? skippedProjects = null)
    {
        var diagnostics = outputLines
            .Select(BuildDiagnosticParser.TryParse)
            .OfType<BuildDiagnostic>()
            .ToList();

        var errors = diagnostics.Where(d => d.Severity == BuildDiagnosticSeverity.Error).ToList();
        var warnings = diagnostics.Where(d => d.Severity == BuildDiagnosticSeverity.Warning).ToList();

        var report = new StringBuilder();
        report.Append(exitCode == 0 ? $"Build succeeded ({configuration})." : $"Build FAILED ({configuration}), exit code {exitCode}.");
        report.Append($" {errors.Count} error(s), {warnings.Count} warning(s).");

        if (saved.Count > 0)
        {
            report.Append($" Saved {saved.Count} file(s) with unsaved changes first.");
        }

        if (skippedProjects is { Count: > 0 })
        {
            // Project names, not paths: this is read by a model that has to match the sentence
            // against the project it was asked to build.
            var names = string.Join(", ", skippedProjects.Select(p => Path.GetFileNameWithoutExtension(p)));
            report.Append($"\nSkipped {skippedProjects.Count} unloaded project(s): {names}.");
        }

        // Errors first and in full; warnings only fill whatever room is left, since a build that
        // failed is about its errors.
        var reported = errors.Concat(warnings).Take(BuildTools.MaxReportedDiagnostics).ToList();
        foreach (var diagnostic in reported)
        {
            var severity = diagnostic.Severity == BuildDiagnosticSeverity.Error ? "error" : "warning";
            report.Append(
                $"\n{diagnostic.FilePath}({diagnostic.Line},{diagnostic.Column}): {severity} {diagnostic.Code}: {diagnostic.Message}");
        }

        if (diagnostics.Count > reported.Count)
        {
            report.Append($"\n\n[{diagnostics.Count - reported.Count} more diagnostic(s) not shown]");
        }

        // BuildDiagnosticParser only matches MSBuild's "path(line,col): severity CODE:" form, so a
        // failure from MSBuild itself (MSB####), the SDK (NETSDK####), or a missing project parses
        // to nothing at all. Falling back to the raw tail is what keeps those from being reported
        // as "0 errors" on a failed build.
        if (exitCode != 0 && errors.Count == 0)
        {
            var raw = string.Join("\n", outputLines.TakeLast(60));
            if (raw.Length > BuildTools.MaxRawOutputChars)
            {
                raw = raw[^BuildTools.MaxRawOutputChars..];
            }

            report.Append($"\n\nNo compiler diagnostics were parsed. Raw build output (tail):\n{raw}");
        }

        return report.ToString();
    }

    /// <summary>Runs each test project in turn under one overall timeout and reports totals plus
    /// the first failures. The caller has already validated the projects and checked the service
    /// is idle.</summary>
    public static async Task<(bool IsError, string Text)> RunTestProjectsAsync(
        TestRunService testRunService,
        IReadOnlyList<string> projects,
        string? filter,
        TimeSpan testTimeout,
        CancellationToken cancellationToken)
    {
        var filters = string.IsNullOrWhiteSpace(filter) ? null : new[] { filter };
        var report = new StringBuilder();
        var totals = (Passed: 0, Failed: 0, Skipped: 0);
        var failures = new List<TestResult>();
        var anyResults = false;
        var couldNotRun = false;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(testTimeout);

        foreach (var projectPath in projects)
        {
            var name = Path.GetFileNameWithoutExtension(projectPath);
            TestRunOutcome outcome;
            try
            {
                outcome = await testRunService.RunForOutcomeAsync(projectPath, filters, _ => { }, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // What finished before the timeout is still reported - throwing it away made a long
                // run look like nothing had happened at all.
                report.Append(
                    $"\n{name}: still running after {testTimeout.TotalMinutes:0} minutes and was stopped; projects "
                    + "after it were not run. Narrow it with project or filter.");
                couldNotRun = true;
                break;
            }
            catch (InvalidOperationException ex)
            {
                return (true, ex.Message);
            }

            report.Append('\n').Append(DescribeProjectRun(name, outcome, filter));
            if (outcome.Results.Count == 0)
            {
                couldNotRun |= outcome.ExitCode is not 0;
                continue;
            }

            anyResults = true;
            var results = outcome.Results;
            totals = (totals.Passed + results.Count(r => r.Outcome == TestOutcome.Passed),
                totals.Failed + results.Count(r => r.Outcome == TestOutcome.Failed),
                totals.Skipped + results.Count(r => r.Outcome == TestOutcome.Skipped));
            failures.AddRange(results.Where(r => r.Outcome == TestOutcome.Failed));
        }

        var headline = totals.Failed > 0
            ? $"{totals.Failed} test(s) FAILED, {totals.Passed} passed."
            : totals.Passed + totals.Skipped == 0
                ? "No tests ran."
                : $"All {totals.Passed} test(s) passed.";
        if (totals.Skipped > 0)
        {
            headline += $" {totals.Skipped} skipped.";
        }

        foreach (var failure in failures.Take(TestTools.MaxReportedFailures))
        {
            report.Append($"\n\nFAILED {failure.FullyQualifiedName}");
            if (failure.ErrorMessage is { Length: > 0 } message)
            {
                report.Append($"\n{Cap(message, TestTools.MaxFailureMessageChars, "message")}");
            }
        }

        if (failures.Count > TestTools.MaxReportedFailures)
        {
            report.Append($"\n\n[{failures.Count - TestTools.MaxReportedFailures} more failure(s) not shown]");
        }

        // Failing tests are a result, not a tool error. A run that produced nothing because it timed
        // out or never got as far as a test is one.
        return (!anyResults && couldNotRun, headline + report);
    }

    /// <summary>
    /// One project's line in a run_tests report. An empty result used to be reported as "no tests ran
    /// (the project may have failed to build, or the filter matched nothing)" - true of a broken build,
    /// a filter typo and a timeout alike, so the model could not tell which to fix. The exit code tells
    /// them apart: dotnet test exits 0 when a filter matches nothing.
    /// </summary>
    internal static string DescribeProjectRun(string projectName, TestRunOutcome outcome, string? filter)
    {
        var results = outcome.Results;
        if (results.Count > 0)
        {
            var passed = results.Count(r => r.Outcome == TestOutcome.Passed);
            var failed = results.Count(r => r.Outcome == TestOutcome.Failed);
            var skipped = results.Count(r => r.Outcome == TestOutcome.Skipped);
            return $"{projectName}: {passed} passed, {failed} failed, {skipped} skipped.";
        }

        if (outcome.ExitCode is not 0)
        {
            var raw = string.Join("\n", outcome.OutputTail);
            if (raw.Length > BuildTools.MaxRawOutputChars)
            {
                raw = raw[^BuildTools.MaxRawOutputChars..];
            }

            var exit = outcome.ExitCode is { } code ? $"exit code {code}" : "exit code unknown";
            return $"{projectName}: the run failed before any test reported a result ({exit}) - usually the test "
                   + "project or something it references does not build, or another build holds its files. "
                   + $"Output (tail):\n{raw}";
        }

        return string.IsNullOrWhiteSpace(filter)
            ? $"{projectName}: contains no tests."
            : $"{projectName}: no test matched the filter '{filter}'.";
    }

    /// <summary>Length reported from the original text, not the cut copy, so the notice says how
    /// much there actually was.</summary>
    public static string Cap(string text, int maxChars, string what) =>
        text.Length <= maxChars
            ? text
            : text[..maxChars] + $"\n\n[truncated - the {what} is {text.Length} chars, showing the first {maxChars}. "
                                 + "Pass a 'path' to narrow it down.]";
}
