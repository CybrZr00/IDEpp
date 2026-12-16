namespace IdePlusPlus.Headless;

/// <summary>Checks a machine's setup the way a person would before trusting it, and says what to fix.</summary>
public static class Doctor
{
    public static async Task<int> RunAsync(string configPath, TextWriter output)
    {
        var failures = 0;
        void Pass(string text) => output.WriteLine("  ok    " + text);
        void Fail(string text)
        {
            failures++;
            output.WriteLine("  FIX   " + text);
        }

        void Note(string text) => output.WriteLine("  note  " + text);

        output.WriteLine($"IDE++ headless doctor, config {configPath}");
        HeadlessConfig config;
        try
        {
            config = HeadlessConfig.Load(configPath).ApplyEnvironment();
            Pass("config read");
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
            return 1;
        }

        foreach (var problem in config.Problems())
        {
            Fail(problem);
        }

        Note($"worker model: {config.Provider} {config.Model}{(config.Provider == "openai" ? $" at {config.BaseUrl}" : "")}");
        var key = ApiKeys.Resolve(config.Provider);
        if (key.Found)
        {
            Pass($"{config.Provider} API key found in {key.Source}");
        }
        else if (config.Provider == "openai")
        {
            Note("no API key for the openai provider: fine for a local server, not for a gateway.");
        }
        else
        {
            var variable = ApiKeys.ProviderVariable(config.Provider) ?? ApiKeys.HeadlessVariable;
            Fail($"No {config.Provider} API key. Set the {variable} environment variable for this Windows user, "
                 + $"or run: IdePlusPlus.Headless.exe set-key {config.Provider}");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var git = await ProcessRunner.RunAsync("git", ["--version"], Environment.CurrentDirectory, TimeSpan.FromSeconds(30), timeout.Token);
        if (git.Succeeded) Pass(git.Output.Trim()); else Fail("git is not on PATH. Install Git for Windows.");

        var dotnet = await ProcessRunner.RunAsync("dotnet", ["--version"], Environment.CurrentDirectory, TimeSpan.FromSeconds(60), timeout.Token);
        if (dotnet.Succeeded) Pass($".NET SDK {dotnet.Output.Trim()}"); else Fail("The .NET SDK (dotnet) is not on PATH. run_build and run_tests need it.");

        var gh = await ProcessRunner.RunAsync("gh", ["auth", "status"], Environment.CurrentDirectory, TimeSpan.FromSeconds(30), timeout.Token);
        if (gh.Succeeded) Pass("GitHub CLI signed in");
        else if (gh.Output.StartsWith("Could not start", StringComparison.Ordinal)) Note("GitHub CLI (gh) not installed: open_pull_request won't work, push_fix still will.");
        else Note("GitHub CLI is not signed in (gh auth login): open_pull_request won't work until it is.");

        foreach (var workspace in config.Workspaces.Where(WorkspaceCloner.NeedsClone))
        {
            Note($"workspace {workspace.Name}: {workspace.Path} isn't there yet; the server clones it from {workspace.Remote} when it starts.");
        }

        foreach (var workspace in config.Workspaces.Where(w => Directory.Exists(w.Path) && !WorkspaceCloner.NeedsClone(w)))
        {
            output.WriteLine($"Workspace {workspace.Name} ({workspace.Path})");
            var top = await new GitCli().RunAsync(workspace.Path, timeout.Token, "rev-parse", "--show-toplevel");
            if (!top.Succeeded)
            {
                Fail($"{workspace.Path} is not a git repository.");
                continue;
            }

            if (workspace.BaseRef.StartsWith("origin/", StringComparison.Ordinal))
            {
                var fetch = await new GitCli().FetchAsync(workspace.Path, "origin", timeout.Token);
                if (fetch.Succeeded) Pass("git fetch origin works without a prompt");
                else Fail($"git fetch origin failed (credentials? network?): {ProcessRunner.Tail(fetch.Output, 400)}");
            }

            var head = await new GitCli().ResolveCommitAsync(workspace.Path, workspace.BaseRef, timeout.Token);
            if (head is null) Fail($"{workspace.BaseRef} names no commit."); else Pass($"{workspace.BaseRef} is {head[..10]}");

            var user = await new GitCli().RunAsync(workspace.Path, timeout.Token, "config", "user.name");
            if (user.Succeeded && user.Output.Trim().Length > 0) Pass($"commits will be authored by {user.Output.Trim()}");
            else Fail("git user.name is not set, so apply_fix can't commit. Run: git config --global user.name \"Your Name\" (and user.email).");

            if (workspace.Checks.Count == 0)
            {
                Note("no Checks: proposals are reviewed on the worker's word and the diff alone.");
            }

            foreach (var check in workspace.Checks)
            {
                Note($"check: {check}");
            }
        }

        var root = config.EffectiveWorktreeRoot;
        Note($"worktrees go under {root} ({root.Length} characters; keep it short, deep repositories hit Windows' 260-character limit).");
        output.WriteLine(failures == 0 ? "All good." : $"{failures} thing(s) to fix.");
        return failures == 0 ? 0 : 1;
    }
}
