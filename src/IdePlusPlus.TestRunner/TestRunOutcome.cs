namespace IdePlusPlus.TestRunner;

/// <summary>
/// How one `dotnet test` run ended, not just what it reported. An empty <see cref="Results"/> on
/// its own cannot tell "the filter matched nothing" from "the project did not build" - the exit code
/// and the tail of the output are what can, so a caller can say which instead of guessing.
/// </summary>
/// <param name="Results">What the .trx recorded. Empty when the run failed before any test ran.</param>
/// <param name="ExitCode">The process's exit code, or null if it could not be read.</param>
/// <param name="OutputTail">The last <see cref="TestRunService.OutputTailLines"/> lines of output.</param>
public sealed record TestRunOutcome(IReadOnlyList<TestResult> Results, int? ExitCode, IReadOnlyList<string> OutputTail);
