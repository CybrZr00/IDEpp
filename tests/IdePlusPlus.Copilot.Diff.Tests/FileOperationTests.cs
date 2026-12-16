using System.Text.Json.Nodes;
using IdePlusPlus.Copilot.Core;
using IdePlusPlus.Editor;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Copilot.Diff.Tests;

/// <summary>
/// propose_edit's delete_file and move_file: what the parser accepts, what is refused before anything
/// is touched, and that an open document follows the file rather than later saving the old path back.
/// </summary>
public sealed class FileOperationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"idepp-fileop-{Guid.NewGuid():N}");
    private readonly EditorWorkspace _workspace;
    private readonly EditApplicationService _service;

    public FileOperationTests()
    {
        Directory.CreateDirectory(_root);
        _workspace = new EditorWorkspace(Path.Combine(_root, "recent.json"));
        _service = new EditApplicationService(_workspace);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static EditOperation Delete(string file) => new(file, EditOperation.DeleteFileMode, null, null, "");

    private static EditOperation Move(string file, string? newPath, string newText = "") =>
        new(file, EditOperation.MoveFileMode, null, null, newText, null, newPath);

    private (ApplyResult Result, string? Detail) Apply(EditOperation operation)
    {
        var fullPath = Path.Combine(_root, operation.FilePath);
        var snapshot = _service.GetCurrentContent(fullPath);
        var result = _service.Apply(operation, fullPath, snapshot, _root, out var detail);
        return (result, detail);
    }

    private static EditOperation? Parse(string json) =>
        new EditProposalParser().OnToolCallDelta(new ToolCallDelta(0, "call-1", "propose_edit", json)).Operation;

    // ---- The parser ----

    [Fact]
    public void Parser_DeleteFileWithoutNewText_Completes()
    {
        var operation = Parse("""{"file":"Old.cs","mode":"delete_file"}""").ShouldNotBeNull();

        operation.IsDeleteFile.ShouldBeTrue();
        operation.NewText.ShouldBe("");
    }

    [Fact]
    public void Parser_MoveFile_CarriesNewPath()
    {
        var operation = Parse("""{"file":"Old.cs","mode":"move_file","new_path":"Sub/New.cs"}""").ShouldNotBeNull();

        operation.IsMoveFile.ShouldBeTrue();
        operation.NewPath.ShouldBe("Sub/New.cs");
    }

    [Fact]
    public void Parser_ReplaceTextWithoutNewText_StillDoesNotComplete()
    {
        Parse("""{"file":"Old.cs","mode":"replace_text","old_text":"a"}""").ShouldBeNull();
    }

    // ---- Delete ----

    [Fact]
    public void Delete_RemovesTheFile_AndKeepsABak()
    {
        var path = Write("Old.cs", "class Old { }");

        var (result, detail) = Apply(Delete("Old.cs"));

        result.ShouldBe(ApplyResult.Applied, detail);
        File.Exists(path).ShouldBeFalse();
        File.ReadAllText(path + ".bak").ShouldBe("class Old { }");
    }

    [Fact]
    public void Delete_OfAMissingFile_IsRefused()
    {
        var (result, detail) = Apply(Delete("Nope.cs"));

        result.ShouldNotBe(ApplyResult.Applied);
        detail.ShouldNotBeNull().ShouldContain("does not exist");
    }

    [Fact]
    public void Delete_ClosesTheOpenDocument()
    {
        var path = Write("Old.cs", "class Old { }");
        var document = _workspace.Open(path)!;

        Apply(Delete("Old.cs")).Result.ShouldBe(ApplyResult.Applied);

        _workspace.OpenDocuments.ShouldNotContain(document);
    }

    [Fact]
    public void Delete_WithUnsavedChanges_IsRefused_AndTheFileStays()
    {
        var path = Write("Old.cs", "class Old { }");
        _workspace.Open(path)!.TextDocument.Text = "class Old { int x; }";

        var (result, detail) = Apply(Delete("Old.cs"));

        result.ShouldNotBe(ApplyResult.Applied);
        detail.ShouldNotBeNull().ShouldContain("unsaved changes");
        File.Exists(path).ShouldBeTrue();
    }

    // ---- Move ----

    [Fact]
    public void Move_MovesTheFile_AndCreatesTheFolder()
    {
        var path = Write("Old.cs", "class Old { }");

        var (result, detail) = Apply(Move("Old.cs", "Sub/Deeper/New.cs"));

        result.ShouldBe(ApplyResult.Applied, detail);
        File.Exists(path).ShouldBeFalse();
        File.ReadAllText(Path.Combine(_root, "Sub", "Deeper", "New.cs")).ShouldBe("class Old { }");
    }

    [Fact]
    public void Move_OntoAnExistingFile_IsRefused_AndNeitherFileChanges()
    {
        Write("Old.cs", "old");
        var existing = Write("New.cs", "existing");

        var (result, detail) = Apply(Move("Old.cs", "New.cs"));

        result.ShouldNotBe(ApplyResult.Applied);
        detail.ShouldNotBeNull().ShouldContain("already exists");
        File.ReadAllText(existing).ShouldBe("existing");
        File.Exists(Path.Combine(_root, "Old.cs")).ShouldBeTrue();
    }

    [Fact]
    public void Move_OutsideTheWorkspace_IsRefused()
    {
        Write("Old.cs", "old");

        var (result, _) = Apply(Move("Old.cs", "../escaped.cs"));

        result.ShouldBe(ApplyResult.OutsideWorkspace);
        File.Exists(Path.Combine(_root, "Old.cs")).ShouldBeTrue();
    }

    [Fact]
    public void Move_WithADirtySource_IsRefused()
    {
        var path = Write("Old.cs", "old");
        _workspace.Open(path)!.TextDocument.Text = "edited";

        var (result, detail) = Apply(Move("Old.cs", "New.cs"));

        result.ShouldNotBe(ApplyResult.Applied);
        detail.ShouldNotBeNull().ShouldContain("unsaved changes");
    }

    [Fact]
    public void Move_WithoutNewPath_OrWithNewText_IsRefused()
    {
        Write("Old.cs", "old");

        Apply(Move("Old.cs", null)).Detail.ShouldNotBeNull().ShouldContain("requires new_path");
        Apply(Move("Old.cs", "New.cs", newText: "changed")).Detail.ShouldNotBeNull().ShouldContain("takes no new_text");
    }

    [Fact]
    public void Move_RePointsTheOpenDocument_SoSavingItDoesNotRecreateTheOldPath()
    {
        var path = Write("Old.cs", "old");
        var document = _workspace.Open(path)!;

        Apply(Move("Old.cs", "New.cs")).Result.ShouldBe(ApplyResult.Applied);

        var newPath = Path.Combine(_root, "New.cs");
        document.FilePath.ShouldBe(newPath);
        _workspace.Save(document);
        File.Exists(path).ShouldBeFalse();
        File.Exists(newPath).ShouldBeTrue();
    }

    // ---- Team workers keep their three modes ----

    [Fact]
    public void TeamEditTool_OffersExactlyTheThreeContentModes()
    {
        var modes = TeamEditTool.Definition.ParametersSchema["properties"]!["mode"]!["enum"]!.AsArray()
            .Select(n => n!.GetValue<string>());
        var required = TeamEditTool.Definition.ParametersSchema["required"]!.AsArray()
            .Select(n => n!.GetValue<string>());

        modes.ShouldBe(["replace_text", "replace_range", "whole_file"]);
        required.ShouldBe(["file", "mode", "new_text"]);
    }

    [Fact]
    public void ProposeEdit_OffersDeleteAndMove()
    {
        var modes = ProposeEditTool.Definition.ParametersSchema["properties"]!["mode"]!["enum"]!.AsArray()
            .Select(n => n!.GetValue<string>()).ToList();

        modes.ShouldContain("delete_file");
        modes.ShouldContain("move_file");
        ProposeEditTool.Definition.ParametersSchema["properties"]!["new_path"].ShouldBeOfType<JsonObject>();
    }
}
