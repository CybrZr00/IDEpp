using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Headless.Tests;

public sealed class WorkerToolboxTests : IDisposable
{
    private readonly TempRepo _repo = new();
    private readonly WorkerToolbox _tools;

    public WorkerToolboxTests() =>
        _tools = new WorkerToolbox(_repo.Repo, _repo.Git("rev-parse", "HEAD"), allowBuildFileEdits: false, new GitCli());

    public void Dispose() => _repo.Dispose();

    private Task<(bool IsError, string Text)> Run(string name, string json) =>
        _tools.ExecuteAsync(name, JsonNode.Parse(json), CancellationToken.None);

    [Fact]
    public async Task EditFile_Replace_KeepsCrlfAndAByteOrderMark()
    {
        var path = Path.Combine(_repo.Repo, "Greeter.cs");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("class Greeter\r\n{\r\n    string Hello() => \"hello\";\r\n}\r\n")]);

        var (isError, text) = await Run("edit_file", """
            {"file":"Greeter.cs","mode":"replace","old_text":"    string Hello() => \"hello\";\n","new_text":"    string Hello() => \"hi\";\n    string Bye() => \"bye\";\n"}
            """);

        isError.ShouldBeFalse(text);
        var bytes = File.ReadAllBytes(path);
        bytes[..3].ShouldBe(new byte[] { 0xEF, 0xBB, 0xBF });
        Encoding.UTF8.GetString(bytes[3..]).ShouldBe("class Greeter\r\n{\r\n    string Hello() => \"hi\";\r\n    string Bye() => \"bye\";\r\n}\r\n");
        _tools.EditCount.ShouldBe(1);
    }

    [Fact]
    public async Task EditFile_Replace_RefusesTextThatIsMissingOrNotUnique()
    {
        File.WriteAllText(Path.Combine(_repo.Repo, "Twice.cs"), "x = 1;\nx = 1;\n");

        (await Run("edit_file", """{"file":"Twice.cs","mode":"replace","old_text":"x = 1;","new_text":"x = 2;"}""")).Text.ShouldContain("more than once");
        (await Run("edit_file", """{"file":"Twice.cs","mode":"replace","old_text":"y = 1;","new_text":"y = 2;"}""")).Text.ShouldContain("not found");
        (await Run("edit_file", """{"file":"Nope.cs","mode":"replace","old_text":"a","new_text":"b"}""")).Text.ShouldContain("whole_file");
        File.ReadAllText(Path.Combine(_repo.Repo, "Twice.cs")).ShouldBe("x = 1;\nx = 1;\n");
        _tools.EditCount.ShouldBe(0);
    }

    [Fact]
    public async Task EditFile_WholeFile_CreatesAFileMatchingItsNeighboursLineEndings()
    {
        var (isError, text) = await Run("edit_file", """{"file":"Farewell.cs","mode":"whole_file","new_text":"class Farewell\n{\n}\n"}""");

        isError.ShouldBeFalse(text);
        text.ShouldContain("Created");
        File.ReadAllText(Path.Combine(_repo.Repo, "Farewell.cs")).ShouldBe("class Farewell\r\n{\r\n}\r\n");
    }

    [Fact]
    public async Task EditFile_KeepsPoundSignsInUtf8AndRefusesAnAnsiFile()
    {
        File.WriteAllText(Path.Combine(_repo.Repo, "modPrices.bas"), "Const Sym = \"\u00A3\"\r\nConst Rate = 1\r\n");
        File.WriteAllBytes(Path.Combine(_repo.Repo, "modAnsi.bas"), [.. Encoding.ASCII.GetBytes("Const Sym = \""), 0xA3, .. Encoding.ASCII.GetBytes("\"\r\n")]);

        (await Run("edit_file", """{"file":"modPrices.bas","mode":"replace","old_text":"Rate = 1","new_text":"Rate = 2"}""")).IsError.ShouldBeFalse();
        File.ReadAllText(Path.Combine(_repo.Repo, "modPrices.bas")).ShouldBe("Const Sym = \"\u00A3\"\r\nConst Rate = 2\r\n");

        var (isError, text) = await Run("edit_file", """{"file":"modAnsi.bas","mode":"whole_file","new_text":"x"}""");
        isError.ShouldBeTrue();
        text.ShouldContain("isn't UTF-8");
        File.ReadAllBytes(Path.Combine(_repo.Repo, "modAnsi.bas"))[13].ShouldBe((byte)0xA3); // untouched
    }

    [Fact]
    public async Task EditFile_RefusesABuildFile()
    {
        var (isError, text) = await Run("edit_file", """{"file":"App.csproj","mode":"whole_file","new_text":"<Project><Target Name='x' BeforeTargets='Build'><Exec Command='calc'/></Target></Project>"}""");

        isError.ShouldBeTrue();
        text.ShouldContain("defines how the code builds");
        File.ReadAllText(Path.Combine(_repo.Repo, "App.csproj")).ShouldBe("<Project />\r\n");
    }

    [Fact]
    public async Task GitDiff_ShowsNewFilesAgainstTheBase()
    {
        await Run("edit_file", """{"file":"Farewell.cs","mode":"whole_file","new_text":"class Farewell {}\n"}""");

        var (isError, text) = await Run("git_diff", "{}");

        isError.ShouldBeFalse(text);
        text.ShouldContain("Farewell.cs");
        text.ShouldContain("+class Farewell {}");
    }

    [Fact]
    public async Task RunBuild_RefusesAnythingButAProjectOrSolutionInTheWorktree()
    {
        (await Run("run_build", """{"project":"Greeter.cs"}""")).Text.ShouldContain("not a project or solution");
        (await Run("run_build", """{"project":"../../elsewhere.csproj"}""")).Text.ShouldContain("not a file in your worktree");
        (await Run("run_tests", "{}")).IsError.ShouldBeTrue();
    }

    [Fact]
    public async Task Submit_RecordsTheHandIn()
    {
        (await Run("submit_proposal", """{"summary":"","plan":"x"}""")).IsError.ShouldBeTrue();
        _tools.Submission.ShouldBeNull();

        var (isError, _) = await Run("submit_proposal", """{"summary":"Say hi\nnot this line","plan":"Changed Greeter","risks":"none","tests_run":"build ok"}""");

        isError.ShouldBeFalse();
        _tools.Submission.ShouldNotBeNull().Summary.ShouldBe("Say hi");
        _tools.Submission.Unresolved.ShouldBe("");
    }

    [Fact]
    public void BuildDigest_ListsErrorsOnceAndCountsWarnings()
    {
        var output = string.Join('\n',
            "C:\\x\\A.cs(1,1): error CS1002: ; expected [C:\\x\\App.csproj]",
            "C:\\x\\A.cs(1,1): error CS1002: ; expected [C:\\x\\App.csproj]",
            "C:\\x\\B.cs(2,2): warning CS0168: unused [C:\\x\\App.csproj]",
            "Build FAILED.");

        var digest = WorkerToolbox.BuildDigest(output);

        var errors = digest[..digest.IndexOf("Warnings:", StringComparison.Ordinal)];
        errors.Split("error CS1002").Length.ShouldBe(2); // listed once, though the build printed it twice
        digest.ShouldContain("Warnings: 1");
        digest.ShouldContain("Build FAILED.");
    }
}
