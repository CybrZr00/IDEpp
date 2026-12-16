using System.Diagnostics;
using System.Text;

namespace IdePlusPlus.Headless;

public sealed record ProcessResult(int ExitCode, string Output, bool TimedOut)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

/// <summary>
/// Runs a program with an argument list (never a command line a model wrote), captures stdout and stderr together,
/// and kills the whole process tree when it runs past its time or the caller cancels.
/// </summary>
public static class ProcessRunner
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null,
        int maxOutputChars = 400_000,
        string? rawArguments = null)
    {
        var info = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };

        if (rawArguments is not null)
        {
            info.Arguments = rawArguments;
        }
        else
        {
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }
        }

        // Nothing here may wait for a person at a console or keep a build node alive holding the worktree open.
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["DOTNET_NOLOGO"] = "1";
        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                info.Environment[key] = value;
            }
        }

        var output = new StringBuilder();
        var truncated = false;
        void Append(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (output)
            {
                if (output.Length + line.Length + 1 > maxOutputChars)
                {
                    // Keep the end: a build's errors and a test run's summary come last.
                    var excess = output.Length + line.Length + 1 - maxOutputChars;
                    output.Remove(0, Math.Min(excess, output.Length));
                    truncated = true;
                }

                output.Append(line).Append('\n');
            }
        }

        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.ErrorDataReceived += (_, e) => Append(e.Data);

        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new ProcessResult(-1, $"Could not start {fileName}: {ex.Message}", TimedOut: false);
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already gone.
            }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            if (!timedOut)
            {
                throw;
            }
        }

        // WaitForExitAsync returns once the process ends; the last output lines can still be in flight.
        process.WaitForExit();

        string text;
        lock (output)
        {
            text = (truncated ? "[earlier output cut]\n" : "") + output.ToString().TrimEnd('\n');
        }

        return new ProcessResult(timedOut ? -1 : process.ExitCode, text, timedOut);
    }

    /// <summary>
    /// Runs a command line a person wrote (a workspace check) through cmd.exe exactly as written. Not through
    /// <see cref="ProcessStartInfo.ArgumentList"/>: its quoting is for programs that parse arguments the C way, and cmd.exe
    /// doesn't, so a check with a quoted path would arrive mangled. With /s cmd.exe strips only the outer pair added here.
    /// </summary>
    public static Task<ProcessResult> RunShellAsync(string command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken) =>
        RunAsync("cmd.exe", [], workingDirectory, timeout, cancellationToken, rawArguments: $"/d /s /c \"{command}\"");

    /// <summary>The last <paramref name="maxChars"/> characters, marked when cut.</summary>
    public static string Tail(string text, int maxChars) =>
        text.Length <= maxChars ? text : "[...]\n" + text[^maxChars..];
}
