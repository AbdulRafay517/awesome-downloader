using AwesomeDownloader.Core;

namespace AwesomeDownloader.Core.Tests;

public class AddFormTests
{
    [Fact]
    public void Urls()
    {
        Assert.Equal(["https://a/x", "http://b/y"], AddForm.Urls(" https://a/x\r\n\r\nhttp://b/y ", ""));
        Assert.Equal(["https://a/x", "http://b/y"], AddForm.Urls("https://a/x\rhttp://b/y", ""));
        Assert.Equal("Enter at least one download address.", Assert.Throws<ArgumentException>(() => AddForm.Urls(" \n ", "")).Message);
        Assert.Equal("Invalid address: nope", Assert.Throws<ArgumentException>(() => AddForm.Urls("nope", "")).Message);
        Assert.Equal("Download addresses must begin with http://, https:// or magnet:.", Assert.Throws<ArgumentException>(() => AddForm.Urls("ftp://a/x", "")).Message);
        Assert.Equal("A custom file name can only be used for a single address.", Assert.Throws<ArgumentException>(() => AddForm.Urls("https://a\nhttps://b", "f.bin")).Message);
    }

    [Fact]
    public void MagnetLinksPassTheAddForm()
    {
        var magnet = "magnet:?xt=urn:btih:" + new string('a', 40);
        Assert.Equal([magnet, "https://a/x"], AddForm.Urls(magnet + "\nhttps://a/x", ""));
        Assert.True(AddForm.IsMagnet(magnet));
        Assert.True(AddForm.IsMagnet(magnet.Replace("magnet", "MAGNET")));
        Assert.False(AddForm.IsMagnet("https://a/magnet:"));
    }

    [Fact]
    public void AFileNameCannotGoWithAMagnetLink()
    {
        var magnet = "magnet:?xt=urn:btih:" + new string('a', 40);
        foreach (var text in new[] { magnet, magnet + "\nhttps://a/x" })
            Assert.Equal("A custom file name cannot be used with a magnet link.", Assert.Throws<ArgumentException>(() => AddForm.Urls(text, "f.bin")).Message);
    }

    [Fact]
    public void ScheduledAt()
    {
        var now = DateTimeOffset.Now;
        Assert.Null(AddForm.ScheduledAt(null, null, now));
        var tomorrow = now.LocalDateTime.Date.AddDays(1);
        var iso = AddForm.ScheduledAt(tomorrow, new TimeSpan(10, 30, 0), now)!;
        Assert.EndsWith("Z", iso);
        Assert.Equal(tomorrow.AddHours(10.5), DateTimeOffset.Parse(iso).LocalDateTime);
        Assert.Throws<ArgumentException>(() => AddForm.ScheduledAt(now.LocalDateTime.Date.AddDays(-1), TimeSpan.Zero, now));
    }
}
