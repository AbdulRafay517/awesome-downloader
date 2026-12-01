using AwesomeDownloader.Core;

namespace AwesomeDownloader.Core.Tests;

public class FormatTests
{
    private static Download D(string? status = null, long? downloaded = null, long? total = null, double? speed = null,
        bool estimated = false, string? kind = null, string? category = null, StreamProgress? sp = null,
        string? filename = null, string? url = null) =>
        new("id", url, filename, null, null, category, null, status, downloaded, total, speed, null, null, null,
            false, estimated, kind, sp, null);

    [Fact]
    public void BytesMatchesJs()
    {
        Assert.Equal("0 B", Format.Bytes(0));
        Assert.Equal("1023 B", Format.Bytes(1023));
        Assert.Equal("1.50 KB", Format.Bytes(1536));
        Assert.Equal("5120.00 TB", Format.Bytes(5 * Math.Pow(1024, 5)));
    }

    [Fact]
    public void DurationMatchesJs()
    {
        Assert.Equal("59 sec", Format.Duration(59));
        Assert.Equal("1 min", Format.Duration(60));
        Assert.Equal("60 min", Format.Duration(3599));
        Assert.Equal("1 hr 1 min", Format.Duration(3661));
    }

    [Fact]
    public void TimeLeft()
    {
        Assert.Equal("6 sec", Format.TimeLeft(D(downloaded: 400, total: 1000, speed: 100)));
        Assert.Equal("≈ 6 sec", Format.TimeLeft(D(downloaded: 400, total: 1000, speed: 100, estimated: true)));
        Assert.Equal("", Format.TimeLeft(D(downloaded: 400, total: 1000, speed: 0)));
    }

    [Fact]
    public void SizeLabel()
    {
        Assert.Equal("Calculating from segments…", Format.SizeLabel(D(kind: "hls")));
        Assert.Equal("Not supplied by server", Format.SizeLabel(D()));
    }

    [Fact]
    public void Percentage()
    {
        Assert.Equal(100, Format.Percentage(D(status: "complete")));
        Assert.Null(Format.Percentage(D(total: 0)));
        Assert.Equal(25, Format.Percentage(D(downloaded: 50, total: 200)));
    }

    [Fact]
    public void StatusAndCategory()
    {
        Assert.Equal("downloading", Format.StatusOf(D("active")));
        Assert.Equal("connecting", Format.StatusOf(D("probing")));
        Assert.Equal("cancelled", Format.StatusOf(D("canceled")));
        Assert.Equal("queued", Format.StatusOf(D()));
        Assert.Equal("Archives", Format.CategoryOf(D(category: "Compressed")));
        Assert.Equal("Audio", Format.CategoryOf(D(category: "Music")));
        Assert.Equal("Other", Format.CategoryOf(D(category: "")));
    }

    [Fact]
    public void CanResumeAndPause()
    {
        Assert.True(Format.CanResume(D("paused")));
        Assert.False(Format.CanResume(D("active")));
        Assert.True(Format.CanPause(D("active")));
        Assert.False(Format.CanPause(D("paused")));
    }

    [Fact]
    public void Matches()
    {
        Assert.True(Format.Matches(D("paused"), "queued", null, ""));
        Assert.False(Format.Matches(D("active"), "queued", null, ""));
        Assert.True(Format.Matches(D(filename: "Movie.MKV", url: "http://x/y"), "all", "", "movie"));
        Assert.True(Format.Matches(D(filename: "a", url: "http://X/Y"), "all", null, "X/y"));
        Assert.False(Format.Matches(D(category: "Music"), "all", "Video", ""));
    }

    [Fact]
    public void ExtensionKeyMatchesFileIcons()
    {
        Assert.Equal(".zip", Format.ExtensionKey(D(filename: "Archive.ZIP")));
        Assert.Equal(".mp4", Format.ExtensionKey(D(filename: "a.b.mp4")));
        Assert.Equal("", Format.ExtensionKey(D(filename: "noext")));
        Assert.Equal("", Format.ExtensionKey(D(filename: "bad.ex-e")));
        Assert.Equal("", Format.ExtensionKey(D(filename: "long.abcdefghijklm")));
        Assert.Equal(".abcdefghijkl", Format.ExtensionKey(D(filename: "ok.abcdefghijkl")));
        Assert.Equal("", Format.ExtensionKey(D()));
    }
}
