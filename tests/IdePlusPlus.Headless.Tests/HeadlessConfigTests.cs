using IdePlusPlus.Copilot.Core;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Headless.Tests;

public class HeadlessConfigTests
{
    [Fact]
    public void Parse_ReadsWorkspacesAndClampsLimits()
    {
        var config = HeadlessConfig.Parse("""
            {
              // comments and trailing commas are fine: a person edits this by hand
              "provider": "anthropic",
              "model": "claude-sonnet-5-5",
              "effort": "Medium",
              "maxIterations": 1000,
              "proposalTimeoutMinutes": 1,
              "workspaces": [
                { "name": " FamRestApi ", "path": "A:\\RoseyWork\\FamRestApi", "checks": [ "dotnet build x.csproj", "  " ] },
              ],
            }
            """);

        config.Effort.ShouldBe(ChatEffort.Medium);
        config.MaxIterations.ShouldBe(200);
        config.ProposalTimeoutMinutes.ShouldBe(5);
        var workspace = config.Workspaces.ShouldHaveSingleItem();
        workspace.Name.ShouldBe("FamRestApi");
        workspace.BaseRef.ShouldBe("origin/master");
        workspace.Checks.ShouldBe(["dotnet build x.csproj"]);
        workspace.AllowBuildFileEdits.ShouldBeFalse();
        config.FindWorkspace("famrestapi").ShouldBeSameAs(workspace);
    }

    [Fact]
    public void Problems_NamesAMissingPathAnUnknownProviderAndDuplicates()
    {
        var config = HeadlessConfig.Parse("""
            { "provider": "lmstudio", "workspaces": [
                { "name": "A", "path": "Z:\\nowhere\\at\\all" },
                { "name": "a", "path": "relative\\path" } ] }
            """);

        var problems = config.Problems();

        problems.ShouldContain(p => p.Contains("lmstudio"));
        problems.ShouldContain(p => p.Contains("does not exist"));
        problems.ShouldContain(p => p.Contains("must be a full path"));
        problems.ShouldContain(p => p.Contains("used 2 times"));
    }

    [Fact]
    public void Load_WhenTheFileIsMissing_SaysWhatToDo()
    {
        var ex = Should.Throw<FileNotFoundException>(() => HeadlessConfig.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json")));
        ex.Message.ShouldContain("doctor");
    }

    [Fact]
    public void ApplyEnvironment_LetsTheHostChooseProviderModelAndAddress()
    {
        var config = HeadlessConfig.Parse("""{ "provider": "anthropic", "model": "claude-sonnet-5-5" }""");
        var variables = new Dictionary<string, string>
        {
            ["IDEPP_HEADLESS_PROVIDER"] = " OpenAI ",
            ["IDEPP_HEADLESS_MODEL"] = "anthropic/claude-sonnet-5.5",
            ["IDEPP_HEADLESS_BASE_URL"] = "https://gateway.example/v1/",
        };

        config.ApplyEnvironment(name => variables.GetValueOrDefault(name));

        config.Provider.ShouldBe("openai");
        config.Model.ShouldBe("anthropic/claude-sonnet-5.5");
        config.BaseUrl.ShouldBe("https://gateway.example/v1");
        config.Problems().ShouldNotContain(p => p.Contains("BaseUrl") || p.Contains("Provider") || p.Contains("Model"));
    }

    [Fact]
    public void Model_DefaultsPerProvider_AndOpenAiNeedsAnAddress()
    {
        HeadlessConfig.Parse("""{ "provider": "deepseek" }""").Model.ShouldBe("deepseek-v4-pro");
        HeadlessConfig.Parse("""{ "provider": "anthropic" }""").Model.ShouldBe("claude-sonnet-5-5");

        var openai = HeadlessConfig.Parse("""{ "provider": "openai" }""").Problems();
        openai.ShouldContain(p => p.Contains("BaseUrl"));
        openai.ShouldContain(p => p.Contains("Model is empty"));
    }

    [Fact]
    public void Problems_AllowAMissingFolderThatWillBeCloned_ButNotABadGitSetting()
    {
        var config = HeadlessConfig.Parse("""
            { "provider": "deepseek", "workspaces": [
                { "name": "FamRestApi", "path": "Z:\\nowhere\\FamRestApi", "remote": "https://tfs.example/_git/FamRestApi",
                  "remoteGitConfig": [ "http.https://tfs.example.allowNTLMAuth=true", "no equals sign", "-c=x" ] } ] }
            """);

        var problems = config.Problems();

        problems.ShouldNotContain(p => p.Contains("does not exist"));
        problems.ShouldContain(p => p.Contains("'no equals sign'"));
        problems.ShouldContain(p => p.Contains("'-c=x'"));
        problems.Count.ShouldBe(2);
    }
}
