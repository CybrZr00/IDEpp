using IdePlusPlus.Copilot.Core;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Copilot.Core.Tests;

public sealed class WorkspaceFileReaderSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ideplusplus-search-{Guid.NewGuid()}");
    private readonly WorkspaceFileReader _reader = new();

    public WorkspaceFileReaderSearchTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "Views"));
        Directory.CreateDirectory(Path.Combine(_root, "bin"));
        Directory.CreateDirectory(Path.Combine(_root, "obj"));
        File.WriteAllText(Path.Combine(_root, "src", "Foo.cs"), "class Foo\n{\n    string Key = \"ChatProvider\";\n}");
        File.WriteAllText(Path.Combine(_root, "src", "Views", "Main.xaml"), "<TextBlock Text=\"{Binding ChatProvider}\" />");
        File.WriteAllText(Path.Combine(_root, "appsettings.json"), "{ \"chatprovider\": \"x\" }");
        File.WriteAllText(Path.Combine(_root, "bin", "Foo.cs"), "ChatProvider in build output");
        File.WriteAllText(Path.Combine(_root, "obj", "gen.cs"), "ChatProvider generated");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void SearchText_FindsMatchesAcrossFileTypes_WithPathAndLineNumber()
    {
        var report = _reader.SearchText(_root, "ChatProvider", caseSensitive: true);

        report.ShouldContain("src/Foo.cs:3: string Key = \"ChatProvider\";");
        report.ShouldContain("src/Views/Main.xaml:1:");
        report.ShouldStartWith("2 matching line(s) in 2 file(s)");
    }

    [Fact]
    public void SearchText_IsCaseInsensitiveByDefault()
    {
        _reader.SearchText(_root, "ChatProvider").ShouldContain("appsettings.json:1:");
    }

    [Fact]
    public void SearchText_SkipsBuildOutputAndGeneratedFolders()
    {
        var report = _reader.SearchText(_root, "ChatProvider");

        report.ShouldNotContain("bin/");
        report.ShouldNotContain("obj/");
    }

    [Fact]
    public void SearchText_IncludeGlobWithoutSlash_MatchesFileNameAnywhere()
    {
        var report = _reader.SearchText(_root, "ChatProvider", include: "*.xaml");

        report.ShouldContain("src/Views/Main.xaml:1:");
        report.ShouldNotContain("src/Foo.cs");
    }

    [Fact]
    public void SearchText_PlainTextPattern_IsNotTreatedAsARegex()
    {
        File.WriteAllText(Path.Combine(_root, "regexy.txt"), "call Foo(bar) here\ncall Foox here");

        var report = _reader.SearchText(_root, "Foo(bar)");

        report.ShouldContain("regexy.txt:1:");
        report.ShouldNotContain("regexy.txt:2:");
    }

    [Fact]
    public void SearchText_Regex_MatchesAsARegex()
    {
        _reader.SearchText(_root, @"Key\s*=", isRegex: true).ShouldContain("src/Foo.cs:3:");
    }

    [Fact]
    public void SearchText_InvalidRegex_ExplainsRatherThanThrowing()
    {
        _reader.SearchText(_root, "(unclosed", isRegex: true).ShouldStartWith("Invalid regular expression:");
    }

    [Fact]
    public void SearchText_MoreMatchesThanTheLimit_SaysHowManyThereWere()
    {
        File.WriteAllText(Path.Combine(_root, "many.txt"), string.Join("\n", Enumerable.Repeat("hit", 10)));

        var report = _reader.SearchText(_root, "hit", include: "many.txt", maxResults: 3);

        report.ShouldStartWith("10 matching line(s) in 1 file(s) - showing the first 3");
        report.Split('\n').Count(l => l.StartsWith("many.txt:")).ShouldBe(3);
    }

    [Fact]
    public void SearchText_SkipsBinaryFiles()
    {
        File.WriteAllBytes(Path.Combine(_root, "blob.dat"), [(byte)'C', 0, (byte)'h', .. "ChatProvider"u8.ToArray()]);

        _reader.SearchText(_root, "ChatProvider").ShouldNotContain("blob.dat");
    }

    [Fact]
    public void SearchText_UsesTheEditorsUnsavedText_WhenAFileIsOpen()
    {
        var foo = Path.GetFullPath(Path.Combine(_root, "src", "Foo.cs"));
        var reader = new WorkspaceFileReader(path => string.Equals(path, foo, StringComparison.OrdinalIgnoreCase)
            ? "class Foo { string Renamed; }"
            : null);

        var report = reader.SearchText(_root, "Renamed");

        report.ShouldContain("src/Foo.cs:1:");
    }

    [Fact]
    public void SearchText_DirectoryOutsideTheSolution_IsRefused()
    {
        _reader.SearchText(_root, "x", relativeDirectory: "../").ShouldStartWith("Refused:");
    }

    [Fact]
    public void SearchText_NoMatches_SaysSo()
    {
        _reader.SearchText(_root, "NothingLikeThis").ShouldStartWith("No matches for 'NothingLikeThis'");
    }

    [Fact]
    public void FindFiles_NameGlob_MatchesAtAnyDepth()
    {
        _reader.FindFiles(_root, "*.cs").ShouldBe("src/Foo.cs");
    }

    [Fact]
    public void FindFiles_PathGlobWithDoubleStar_SpansFolders()
    {
        _reader.FindFiles(_root, "src/**/*.xaml").ShouldBe("src/Views/Main.xaml");
    }

    [Fact]
    public void FindFiles_DoubleStarSlash_AlsoMatchesZeroFolders()
    {
        _reader.FindFiles(_root, "**/appsettings.json").ShouldBe("appsettings.json");
    }

    [Fact]
    public void FindFiles_SeveralGlobs_AreCommaSeparated()
    {
        _reader.FindFiles(_root, "*.xaml, *.json").ShouldBe("appsettings.json\nsrc/Views/Main.xaml");
    }

    [Fact]
    public void FindFiles_NoMatch_SaysSo()
    {
        _reader.FindFiles(_root, "*.vb").ShouldBe("No files match '*.vb'.");
    }
}
