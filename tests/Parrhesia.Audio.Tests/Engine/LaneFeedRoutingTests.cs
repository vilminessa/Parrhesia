using Parrhesia.Audio.Engine;

namespace Parrhesia.Audio.Tests.Engine;

/// <summary>
/// Ф4-2: суффикс фида по лану — каждый кабель пишет в свой фид
/// (нумерация та же, что у endpoints: отсортированные root-devnode'ы).
/// </summary>
public class LaneFeedRoutingTests
{
    private static readonly string[] Roots =
    [
        @"ROOT\MEDIA\0000",
        @"ROOT\ParrhesiaLane1",
        @"ROOT\ParrhesiaLane2",
    ];

    [Fact]
    public void FeedSuffixForLane_MapsLaneToSortedRoot()
    {
        Assert.Equal("ROOT_MEDIA_0000", VirtualEndpointResolver.FeedSuffixForLane(Roots, 1));
        Assert.Equal("ROOT_ParrhesiaLane1", VirtualEndpointResolver.FeedSuffixForLane(Roots, 2));
        Assert.Equal("ROOT_ParrhesiaLane2", VirtualEndpointResolver.FeedSuffixForLane(Roots, 3));
    }

    [Fact]
    public void FeedSuffixForLane_OutOfRange_IsNull()
    {
        Assert.Null(VirtualEndpointResolver.FeedSuffixForLane(Roots, 0));
        Assert.Null(VirtualEndpointResolver.FeedSuffixForLane(Roots, 4));
        Assert.Null(VirtualEndpointResolver.FeedSuffixForLane([], 1));
    }
}
