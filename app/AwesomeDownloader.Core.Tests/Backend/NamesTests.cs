using AwesomeDownloader.Core.Backend;

namespace AwesomeDownloader.Core.Tests.Backend;

public sealed class NamesTests
{
    [Fact]
    public void ReservedWindowsNamesAreSanitized()
    {
        Assert.Equal("download_con.txt", Names.SafeFilename("con.txt"));
        Assert.Equal("b_.txt", Names.SafeFilename("a:b?.txt"));
        Assert.Equal("foo.txt", Names.SafeFilename("C:foo.txt"));
        Assert.Equal("download_file", Names.SafeFilename("C:"));
        Assert.Equal("a_b.txt", Names.SafeFilename("dir\\a:b.txt"));
        Assert.Equal("x", Names.SafeFilename("x. . "));
    }

    [Fact]
    public void LongFilenamesKeepExtension()
    {
        var name = Names.SafeFilename(new string('a', 300) + ".mp4");
        Assert.Equal(180, name.Length);
        Assert.EndsWith(".mp4", name);
    }

    [Fact]
    public void MalformedExtendedFilenameFallsBackToPlain()
    {
        Assert.Equal("plain.zip", Names.SuggestedName("http://h/p/x.bin", "attachment; filename*=UTF-8''%E0%A4%A; filename=\"plain.zip\""));
        Assert.Equal("x.bin", Names.SuggestedName("http://h/p/x.bin", null));
    }

    [Fact]
    public void CategoryForMapsExtensions()
    {
        Assert.Equal("Video", Names.CategoryFor("a.mkv"));
        Assert.Equal("Audio", Names.CategoryFor("a.flac"));
        Assert.Equal("Archives", Names.CategoryFor("a.iso"));
        Assert.Equal("Documents", Names.CategoryFor("a.epub"));
        Assert.Equal("Programs", Names.CategoryFor("a.msix"));
        Assert.Equal("Other", Names.CategoryFor("a.xyz"));
    }
}
