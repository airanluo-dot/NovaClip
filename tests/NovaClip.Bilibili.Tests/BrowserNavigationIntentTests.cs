using NovaClip.App;
using Xunit;

namespace NovaClip.Bilibili.Tests;

public sealed class BrowserNavigationIntentTests
{
    private const string OldUrl = "https://www.bilibili.com/video/BV17x411w7KC/?p=1";
    private const string AliasUrl = "https://www.bilibili.com/en/video/BV17x411w7KC/";
    private static readonly Uri Alias = new(AliasUrl);
    private static readonly Uri Home = new("https://www.bilibili.com/");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LeavingVideoForHomeRetriesOnlyWhenCancellationAndOutgoingRedirectBothOccur(bool cancellationFirst)
    {
        var intent = new BrowserNavigationIntent(OldUrl, Home);
        Assert.True(intent.OwnsStart(42, Home));
        Assert.False(intent.OwnsStart(43, Alias));
        if (cancellationFirst)
        {
            Assert.True(intent.ObserveInterruption(42, OldUrl));
            Assert.False(intent.TakeRetry());
            Assert.True(intent.SuppressOutgoing(OldUrl, Alias, userInitiated: false));
        }
        else
        {
            Assert.True(intent.SuppressOutgoing(OldUrl, Alias, userInitiated: false));
            Assert.False(intent.TakeRetry());
            Assert.True(intent.ObserveInterruption(42, OldUrl));
        }

        Assert.True(intent.TakeRetry());
        Assert.Same(Home, intent.Target);
        Assert.Null(intent.NavigationId);
        Assert.False(intent.TakeRetry());
        Assert.True(intent.OwnsStart(44, Home));
        Assert.False(intent.ObserveInterruption(42, OldUrl));
        Assert.False(intent.ObserveInterruption(44, OldUrl));
    }

    [Fact]
    public void ProtectsExplicitDestinationBeforeItsFirstCallbackAndKeepsServerRedirects()
    {
        var intent = new BrowserNavigationIntent(OldUrl, Home);
        Assert.False(intent.OwnsStart(10, Alias));
        Assert.True(intent.SuppressOutgoing(OldUrl, Alias, userInitiated: false));
        Assert.False(intent.TakeRetry());
        Assert.True(intent.OwnsStart(11, Home));
        Assert.True(intent.OwnsStart(11, Alias));
        Assert.False(intent.ObserveInterruption(11, Home.AbsoluteUri));
    }

    [Theory]
    [InlineData(OldUrl, AliasUrl, true)] // A real click can override the host request.
    [InlineData("https://www.bilibili.com/", AliasUrl, false)] // Another document opened the popup.
    [InlineData(OldUrl, "https://www.bilibili.com/en/video/BV17X411w7KC/", false)]
    [InlineData(OldUrl, "https://www.bilibili.com/en/video/BV17x411w7KC/?p=2", false)]
    [InlineData(OldUrl, "https://www.bilibili.com/unknown/video/BV17x411w7KC/", false)]
    [InlineData(null, AliasUrl, false)]
    public void LeavesUnrelatedNavigationsAlone(string? initiator, string url, bool userInitiated)
    {
        var intent = new BrowserNavigationIntent(OldUrl, Home);
        Assert.False(intent.SuppressOutgoing(initiator, new Uri(url), userInitiated));
        Assert.False(intent.TakeRetry());
    }

    [Fact]
    public void ExplicitlyReopeningTheOutgoingVideoAllowsItsCanonicalization()
    {
        var intent = new BrowserNavigationIntent(OldUrl, Alias);
        Assert.False(intent.SuppressOutgoing(OldUrl, new Uri(OldUrl), userInitiated: false));
    }
}
