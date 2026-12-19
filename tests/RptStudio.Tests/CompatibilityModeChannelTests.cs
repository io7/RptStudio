using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

public sealed class CompatibilityModeChannelTests
{
    [Fact]
    public void RepeatedAttachDoesNotDuplicateNotificationsAndDetachStopsDelivery()
    {
        var channel = new CompatibilityModeChannel();
        var seen = new List<bool>();
        Action<bool> listener = seen.Add;

        channel.Attach(listener);
        channel.Attach(listener);
        Assert.Equal(1, channel.Count);

        channel.Publish(true);
        Assert.Equal([true], seen);

        channel.Detach(listener);
        channel.Detach(listener);
        Assert.Equal(0, channel.Count);

        channel.Publish(false);
        Assert.Equal([true], seen);
    }

    [Fact]
    public void DetachingDuringPublishStillNotifiesOtherOpenPanes()
    {
        var channel = new CompatibilityModeChannel();
        var first = new List<bool>();
        var second = new List<bool>();
        Action<bool>? closing = null;
        closing = mode =>
        {
            first.Add(mode);
            channel.Detach(closing!);
        };

        channel.Attach(closing);
        channel.Attach(second.Add);
        channel.Publish(true);
        channel.Publish(false);

        Assert.Equal([true], first);
        Assert.Equal([true, false], second);
        Assert.Equal(1, channel.Count);
    }
}
