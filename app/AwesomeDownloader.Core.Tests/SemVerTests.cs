using AwesomeDownloader.Core;

namespace AwesomeDownloader.Core.Tests;

public class SemVerTests
{
    [Fact]
    public void Compares()
    {
        Assert.True(SemVer.Compare("0.1.3", "0.1.2") > 0);
        Assert.True(SemVer.Compare("0.1.2", "0.1.2-preview.4") > 0);
        Assert.True(SemVer.Compare("0.1.0-preview.10", "0.1.0-preview.4") > 0);
        Assert.Equal(0, SemVer.Compare("v0.2.0", "0.2.0"));
        Assert.True(SemVer.Compare("0.1.2", "0.1.10") < 0);
    }
}
