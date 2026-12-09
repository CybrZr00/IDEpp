namespace IdePlusPlus.Copilot.Diff;

/// <param name="NewPath">move_file's destination, relative to the solution. Null for every other mode.</param>
public sealed record EditOperation(
    string FilePath, string Mode, int? StartLine, int? EndLine, string NewText, string? OldText = null,
    string? NewPath = null)
{
    public const string DeleteFileMode = "delete_file";
    public const string MoveFileMode = "move_file";

    public bool IsWholeFile => Mode == "whole_file";

    public bool IsReplaceText => Mode == "replace_text";

    public bool IsDeleteFile => Mode == DeleteFileMode;

    public bool IsMoveFile => Mode == MoveFileMode;

    /// <summary>Acts on the file itself rather than its content, so it has no new_text.</summary>
    public bool IsFileOperation => IsDeleteFile || IsMoveFile;

    public static bool IsFileOperationMode(string? mode) => mode is DeleteFileMode or MoveFileMode;
}
