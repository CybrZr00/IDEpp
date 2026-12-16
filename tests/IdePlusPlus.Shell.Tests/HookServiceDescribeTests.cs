using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Shell.Tests;

/// <summary>
/// What a hook script is shown for a propose_edit. A delete or move has no content, so it must not
/// be presented as a Write of an empty file; it is matched as "Edit" with the operation named.
/// </summary>
public class HookServiceDescribeTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "hook-describe");

    [Fact]
    public void ADelete_IsAnEditNamingTheOperation_WithNoContent()
    {
        var (names, payloadName, input, filePath) = HookService.Describe(
            "propose_edit", new JsonObject { ["file"] = "Old.cs", ["mode"] = "delete_file", ["new_text"] = "" }, Root);

        names.ShouldBe(["Edit", "propose_edit"]);
        payloadName.ShouldBe("Edit");
        input["operation"]!.GetValue<string>().ShouldBe("delete_file");
        input.ContainsKey("content").ShouldBeFalse();
        filePath.ShouldBe(Path.GetFullPath(Path.Combine(Root, "Old.cs")));
    }

    [Fact]
    public void AMove_CarriesTheNewAbsolutePath()
    {
        var (_, payloadName, input, _) = HookService.Describe(
            "propose_edit",
            new JsonObject { ["file"] = "Old.cs", ["mode"] = "move_file", ["new_path"] = "Sub/New.cs" },
            Root);

        payloadName.ShouldBe("Edit");
        input["operation"]!.GetValue<string>().ShouldBe("move_file");
        input["new_file_path"]!.GetValue<string>().ShouldBe(Path.GetFullPath(Path.Combine(Root, "Sub/New.cs")));
    }

    [Fact]
    public void AWholeFileWrite_IsStillAWriteWithItsContent()
    {
        var (names, payloadName, input, _) = HookService.Describe(
            "propose_edit", new JsonObject { ["file"] = "New.cs", ["mode"] = "whole_file", ["new_text"] = "class New { }" }, Root);

        names.ShouldBe(["Write", "propose_edit"]);
        payloadName.ShouldBe("Write");
        input["content"]!.GetValue<string>().ShouldBe("class New { }");
        input.ContainsKey("operation").ShouldBeFalse();
    }
}
