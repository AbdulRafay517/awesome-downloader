using AwesomeDownloader.Core;

namespace AwesomeDownloader.Core.Tests;

public class ProgressPolicyTests
{
    private static Download D(string? status, bool review = false) =>
        new("id", null, null, null, null, null, null, status, null, null, null, null, null, null,
            review, false, null, null, null);

    [Fact]
    public void NeedsCloseChoice()
    {
        Assert.True(ProgressPolicy.NeedsCloseChoice(D("downloading")));
        Assert.False(ProgressPolicy.NeedsCloseChoice(D("complete")));
        Assert.False(ProgressPolicy.NeedsCloseChoice(D("downloading", review: true)));
        Assert.False(ProgressPolicy.NeedsCloseChoice(null));
    }

    [Fact]
    public void ShouldCancelReviewOnClose()
    {
        Assert.True(ProgressPolicy.ShouldCancelReviewOnClose(D("x", review: true)));
        Assert.False(ProgressPolicy.ShouldCancelReviewOnClose(D("x")));
        Assert.False(ProgressPolicy.ShouldCancelReviewOnClose(null));
    }

    [Fact]
    public void ShouldCloseForCancelled()
    {
        Assert.True(ProgressPolicy.ShouldCloseForCancelled(null));
        Assert.True(ProgressPolicy.ShouldCloseForCancelled(D("cancelled")));
        Assert.False(ProgressPolicy.ShouldCloseForCancelled(D("downloading")));
    }
}
