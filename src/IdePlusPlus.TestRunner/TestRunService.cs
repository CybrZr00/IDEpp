using System.Diagnostics;
using IdePlusPlus.Infrastructure;

namespace IdePlusPlus.TestRunner;

/// <summary>
/// Runs `dotnet test` with a TRX logger, streaming raw output lines live (mirroring BuildService's
/// ProcessStartInfo/ArgumentList/OutputDataReceived pattern) and parsing the resulting .trx once the
/// process exits.
///
/// Cancel() kills the process tree and then a <see cref="ProcessJob"/> the run was assigned to. The
/// tree kill alone is not enough: its walk is over parent PIDs, so a grandchild whose own parent has
/// already exited is orphaned and survives it - measured under a real `npm run watch`, and reachable
/// here through any test that leaves a process behind. `dotnet test` has plenty under it to lose
/// track of, testhost and MSBuild's worker nodes included.
/// </summary>
public sealed class TestRunService
{
    private readonly object _stateLock = new();
    private Process? _process;
    private ProcessJob? _job;
    private bool _starting;

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _starting || _process is { HasExited: false };
            }
        }
    }

    /// <summary>How many of the last output lines a <see cref="TestRunOutcome"/> keeps.</summary>
    public const int OutputTailLines = 60;

    /// <summary>The results alone. Throws OperationCanceledException when <paramref name="ct"/> stops
    /// the run - see <see cref="RunForOutcomeAsync"/>.</summary>
    public async Task<IReadOnlyList<TestResult>> RunAsync(
        string testProjectPath,
        IReadOnlyList<string>? filterFullyQualifiedNames,
        Action<string> onOutputLine,
        CancellationToken ct = default) =>
        (await RunForOutcomeAsync(testProjectPath, filterFullyQualifiedNames, onOutputLine, ct)).Results;

    /// <summary>
    /// Runs the tests and reports how the run ended: its results, exit code and output tail.
    ///
    /// A run stopped by <paramref name="ct"/> is killed and then throws OperationCanceledException.
    /// It used to return an empty list instead - the .trx is only written when the run ends, so a
    /// killed run never has one - and every caller's timeout branch was dead code: a timed-out run
    /// read as "no tests ran", which a gate then treated as nothing to fail. A run stopped by
    /// <see cref="Cancel"/> without the token still returns normally, as the Test Explorer expects.
    /// </summary>
    public async Task<TestRunOutcome> RunForOutcomeAsync(
        string testProjectPath,
        IReadOnlyList<string>? filterFullyQualifiedNames,
        Action<string> onOutputLine,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // _process is only assigned after Process.Start, so an IsRunning check alone left a window
        // where two callers could both pass it. That was theoretical while the Test Explorer button
        // was the only caller and is not once the copilot can start a run too.
        lock (_stateLock)
        {
            if (_starting || _process is { HasExited: false })
            {
                throw new InvalidOperationException("A test run is already in progress; call Cancel first.");
            }

            _starting = true;
        }

        var resultsDirectory = Path.Combine(Path.GetTempPath(), "IdePlusPlus.TestRunner", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(resultsDirectory);
        var trxFileName = $"{Guid.NewGuid():N}.trx";
        var trxFilePath = Path.Combine(resultsDirectory, trxFileName);

        try
        {
            var startInfo = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(testProjectPath),
            };
            MSBuildLocatorEnvironment.RemoveFrom(startInfo);
            startInfo.ArgumentList.Add("test");
            startInfo.ArgumentList.Add(testProjectPath);
            startInfo.ArgumentList.Add("--logger");
            startInfo.ArgumentList.Add($"trx;LogFileName={trxFileName}");
            startInfo.ArgumentList.Add("--results-directory");
            startInfo.ArgumentList.Add(resultsDirectory);

            if (filterFullyQualifiedNames is { Count: > 0 })
            {
                var filter = string.Join('|', filterFullyQualifiedNames.Select(name => $"FullyQualifiedName~{name}"));
                startInfo.ArgumentList.Add("--filter");
                startInfo.ArgumentList.Add(filter);
            }

            var tail = new Queue<string>();
            void Record(string? line)
            {
                if (line is null)
                {
                    return;
                }

                lock (tail)
                {
                    tail.Enqueue(line);
                    if (tail.Count > OutputTailLines)
                    {
                        tail.Dequeue();
                    }
                }

                onOutputLine(line);
            }

            using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => Record(e.Data);
            process.ErrorDataReceived += (_, e) => Record(e.Data);

            // Created before Start so assignment can happen as soon as possible afterwards - see
            // ProcessJob for the race that narrows but cannot fully close. Disposing it at the end
            // of the run is the backstop for anything a finished run left behind, which is also why
            // the temp results directory becomes deletable again.
            using var job = ProcessJob.TryCreate();

            process.Start();
            job?.TryAssign(process);

            lock (_stateLock)
            {
                _process = process;
                _job = job;
                _starting = false;
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // WaitForExitAsync only stops awaiting; without this the token left `dotnet test`
            // running. Callers had to know to call Cancel() themselves, which a timeout path is
            // exactly the sort of place to forget.
            var cancelled = false;
            using (ct.Register(Cancel))
            {
                try
                {
                    await process.WaitForExitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    // Killed by the registration above. Thrown below, once the state is cleared.
                    cancelled = true;
                }
            }

            lock (_stateLock)
            {
                if (ReferenceEquals(_process, process))
                {
                    _process = null;
                    _job = null;
                }
            }

            if (cancelled)
            {
                throw new OperationCanceledException(ct);
            }

            // The no-argument wait drains the redirected output, so the tail is complete.
            await process.WaitForExitAsync(CancellationToken.None);

            int? exitCode;
            try
            {
                exitCode = process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                exitCode = null;
            }

            List<string> outputTail;
            lock (tail)
            {
                outputTail = [.. tail];
            }

            var results = File.Exists(trxFilePath) ? TrxParser.Parse(trxFilePath) : [];
            return new TestRunOutcome(results, exitCode, outputTail);
        }
        finally
        {
            lock (_stateLock)
            {
                _starting = false;
            }

            try
            {
                if (Directory.Exists(resultsDirectory))
                {
                    Directory.Delete(resultsDirectory, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup only - a locked/undeletable temp directory shouldn't fail the run.
            }
        }
    }

    public void Cancel()
    {
        Process? process;
        ProcessJob? job;
        lock (_stateLock)
        {
            process = _process;
            job = _job;
        }

        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone, or refused to die - nothing further to do, and throwing from a
            // cancellation callback would replace the caller's cancellation with a worse error.
        }

        // After the tree kill, not instead of it: the tree kill reaches anything spawned in the
        // window before the job assignment, and the job reaches the orphans the tree walk cannot.
        job?.Kill();
    }
}
