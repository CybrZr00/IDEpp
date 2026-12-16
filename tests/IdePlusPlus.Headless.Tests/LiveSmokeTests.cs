using IdePlusPlus.Copilot.Core;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Headless.Tests;

/// <summary>Runs only when IDEPP_HEADLESS_LIVE=1: it calls the real provider, so it needs a key and costs a few pence.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("IDEPP_HEADLESS_LIVE") != "1")
        {
            Skip = "Set IDEPP_HEADLESS_LIVE=1 to run against the real provider (uses the configured API key).";
        }
    }
}

public sealed class LiveSmokeTests : IDisposable
{
    private readonly TempRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    [LiveFact]
    public async Task ARealModelProposesASmallFixThroughTheWholeLoop()
    {
        var provider = Environment.GetEnvironmentVariable("IDEPP_HEADLESS_PROVIDER") ?? "anthropic";
        var config = _repo.Config("findstr /c:\"\\\"hi\\\"\" Greeter.cs");
        config.Provider = provider;
        config.Model = Environment.GetEnvironmentVariable("IDEPP_HEADLESS_MODEL") ?? "claude-sonnet-5-5";
        config.Effort = ChatEffort.Low;
        config.MaxIterations = 15;

        var keys = ApiKeys.Resolve(provider);
        keys.Found.ShouldBeTrue($"No {provider} key in {keys.Source}");
        var service = new ProposalService(config, ChatClients.Create(provider, keys.Store), new GitCli(), new ProposalStore(config.EffectiveDataRoot), CancellationToken.None);

        var started = await service.ProposeAsync(
            "Demo",
            "Greeter.Hello() in Greeter.cs returns \"hello\"; it should return \"hi\". There is no real project here, so don't try to build: just make the change and hand in.",
            "smoke-1",
            null,
            CancellationToken.None);
        var proposal = await service.WaitAsync(started.Id, TimeSpan.FromMinutes(5), CancellationToken.None);

        proposal.Status.ShouldBe(ProposalStatus.Ready, $"{proposal.Error} {proposal.WorkerNote}");
        proposal.Summary.ShouldNotBeNullOrWhiteSpace();
        service.LoadDiff(proposal.Id).ShouldNotBeNull().ShouldContain("\"hi\"");
        proposal.Checks.ShouldHaveSingleItem().Passed.ShouldBeTrue();
        proposal.PromptTokens.ShouldBeGreaterThan(0);
    }
}
