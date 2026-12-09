using System.Security.AccessControl;
using System.Security.Principal;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Copilot.Core.Tests;

/// <summary>
/// A folder or file the current user may not read must not take a whole tool call down with it.
/// The walk used to catch only IOException, and only around creating its lazy enumerables, so an
/// access-denied folder threw from the middle of list_files, search_text and find_files. Windows-only:
/// the denial is a real ACL deny rule for the current user, removed again before the folder is deleted.
/// </summary>
public sealed class WorkspaceFileReaderAccessTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ideplusplus-access-{Guid.NewGuid():N}");
    private readonly WorkspaceFileReader _reader = new();
    private readonly List<(FileSystemInfo Target, FileSystemAccessRule Rule)> _denials = [];

    public WorkspaceFileReaderAccessTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        Directory.CreateDirectory(Path.Combine(_root, "Locked"));
        File.WriteAllText(Path.Combine(_root, "src", "Visible.cs"), "class Visible { string Marker = \"needle\"; }");
        File.WriteAllText(Path.Combine(_root, "Locked", "Hidden.cs"), "class Hidden { string Marker = \"needle\"; }");
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var (target, rule) in _denials)
            {
                if (target is DirectoryInfo directory)
                {
                    var security = directory.GetAccessControl();
                    security.RemoveAccessRule(rule);
                    directory.SetAccessControl(security);
                }
                else if (target is FileInfo file)
                {
                    var security = file.GetAccessControl();
                    security.RemoveAccessRule(rule);
                    file.SetAccessControl(security);
                }
            }
        }

        Directory.Delete(_root, recursive: true);
    }

    private void DenyListing(string relativeDirectory)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = new DirectoryInfo(Path.Combine(_root, relativeDirectory));
        var rule = new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = directory.GetAccessControl();
        security.AddAccessRule(rule);
        directory.SetAccessControl(security);
        _denials.Add((directory, rule));
    }

    private void DenyReading(string relativeFile)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var file = new FileInfo(Path.Combine(_root, relativeFile));
        var rule = new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        var security = file.GetAccessControl();
        security.AddAccessRule(rule);
        file.SetAccessControl(security);
        _denials.Add((file, rule));
    }

    [Fact]
    public void AnUnlistableFolder_DoesNotStopListFiles()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        DenyListing("Locked");

        var listing = _reader.ListFiles(_root, null, recursive: true);

        listing.ShouldContain("src/Visible.cs");
        listing.ShouldContain("Locked"); // the folder itself is still listed
        listing.ShouldNotContain("Hidden.cs");
    }

    [Fact]
    public void AnUnlistableFolder_DoesNotStopSearchTextOrFindFiles()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        DenyListing("Locked");

        _reader.SearchText(_root, "needle").ShouldContain("src/Visible.cs:1:");
        _reader.FindFiles(_root, "*.cs").ShouldBe("src/Visible.cs");
    }

    [Fact]
    public void AnUnreadableFile_IsReportedByReadFile_RatherThanThrown()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        DenyReading("src/Visible.cs");

        _reader.ReadFile(_root, "src/Visible.cs").ShouldStartWith("Could not read src/Visible.cs");
    }

    [Fact]
    public void AnUnreadableFile_IsSkippedBySearchText()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        DenyReading("src/Visible.cs");

        _reader.SearchText(_root, "needle").ShouldContain("Locked/Hidden.cs:1:");
    }
}
