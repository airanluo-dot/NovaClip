using NovaClip.App;
using Xunit;

namespace NovaClip.Bilibili.Tests;

public sealed class BrowserAddressNavigationTests
{
    private static readonly Uri Primary = new("https://www.bilibili.com/video/BV17x411w7KC/");
    private static readonly Uri SecondPart = new("https://www.bilibili.com/video/BV1wD4y1o7AS/?p=2");
    private static readonly Uri SecondAlias = new("https://www.bilibili.com/en/video/BV1wD4y1o7AS/?p=2");

    [Fact]
    public void ThreeAddressesInOneDispatcherTurnIssueOnlyTheFinalAddress()
    {
        var requests = new BrowserAddressNavigation();
        requests.Request(SecondPart.AbsoluteUri, Primary);
        requests.Request(SecondPart.AbsoluteUri, SecondPart);
        var latest = requests.Request(SecondPart.AbsoluteUri, Primary);
        Assert.Same(latest, requests.TakeForDispatch());
        Assert.Null(requests.TakeForDispatch());
        Assert.False(requests.RejectSupersededStart(40, Primary));
        Assert.Equal(40ul, latest.NavigationId);
    }

    [Fact]
    public void ReplacingAnIssuedAddressWaitsForItsStartAndSupersedesItsCallbacks()
    {
        var requests = new BrowserAddressNavigation();
        var second = requests.Request(Primary.AbsoluteUri, SecondPart);
        Assert.Same(second, requests.TakeForDispatch());
        var latest = requests.Request(Primary.AbsoluteUri, Primary);
        Assert.Null(requests.TakeForDispatch());
        Assert.False(requests.CanCommit(10));
        Assert.True(requests.RejectSupersededStart(11, SecondPart));
        Assert.Same(latest, requests.TakeForDispatch());
        Assert.True(requests.RejectSupersededStart(11, SecondAlias, redirected: true));
        Assert.False(requests.RejectSupersededStart(12, Primary));
        Assert.False(requests.RejectSupersededStart(12, SecondAlias, redirected: true)); // the live navigation's own HTTP redirect
        Assert.True(requests.IsSupersededCompletion(11));
        Assert.False(requests.IsSupersededCompletion(12));
        Assert.True(requests.CanCommit(12));
    }

    [Fact]
    public void RapidSequenceAcrossNativeStartsKeepsLatestAddressAndRejectsOldAutomaticPopup()
    {
        var requests = new BrowserAddressNavigation();
        var first = requests.Request(SecondPart.AbsoluteUri, Primary);
        Assert.Same(first, requests.TakeForDispatch());
        Assert.False(requests.RejectSupersededStart(1, Primary));
        var second = requests.Request(Primary.AbsoluteUri, SecondPart);
        Assert.Same(second, requests.TakeForDispatch());
        Assert.False(requests.RejectSupersededStart(2, SecondPart));
        // WebView Source can still name the first document while the second address owns a native ID.
        var latest = requests.Request(Primary.AbsoluteUri, Primary);
        Assert.False(requests.CanCommit(2));
        Assert.True(requests.RejectSupersededStart(2, SecondAlias));
        Assert.True(latest.SuppressOutgoing(SecondPart.AbsoluteUri, SecondAlias, userInitiated: false));
        Assert.False(latest.SuppressOutgoing(SecondPart.AbsoluteUri, SecondAlias, userInitiated: true));
        Assert.Same(latest, requests.TakeForDispatch());
        Assert.False(requests.RejectSupersededStart(3, Primary));
        Assert.True(requests.CanCommit(3));
        Assert.False(requests.CanCommit(1));
    }

    [Fact]
    public void SameDocumentSourceCanAcknowledgeAHostNavigationWithoutAStartingEvent()
    {
        var requests = new BrowserAddressNavigation();
        var fragment = new Uri(Primary, "#section");
        requests.Request(Primary.AbsoluteUri, fragment);
        requests.TakeForDispatch();
        var latest = requests.Request(Primary.AbsoluteUri, SecondPart);
        Assert.False(requests.AcknowledgeSameDocument(Primary));
        Assert.True(requests.AcknowledgeSameDocument(fragment));
        Assert.Same(latest, requests.TakeForDispatch());
        Assert.False(requests.RejectSupersededStart(6, SecondPart));
    }

    [Fact]
    public void UserLinkPreemptsTheHostAndMayRedirectToItsOldTarget()
    {
        var requests = new BrowserAddressNavigation();
        requests.Request(Primary.AbsoluteUri, SecondPart);
        requests.TakeForDispatch();
        var clicked = new Uri("https://www.bilibili.com/");
        Assert.False(requests.RejectSupersededStart(7, clicked));
        requests.YieldToPageNavigation();
        Assert.Null(requests.Current);
        Assert.False(requests.RejectSupersededStart(7, SecondPart, redirected: true));
        Assert.True(requests.RejectSupersededStart(8, SecondPart));
        Assert.Null(requests.TakeForDispatch());
    }

    [Fact]
    public void MissingNativeStartCannotStrandANewerAddressOrStealItsRedirect()
    {
        var requests = new BrowserAddressNavigation();
        var noStart = requests.Request(Primary.AbsoluteUri, SecondPart);
        requests.TakeForDispatch();
        var latest = requests.Request(Primary.AbsoluteUri, Primary);
        Assert.Same(noStart, requests.WaitingFor);
        Assert.True(requests.ReleaseUnacknowledged(noStart));
        Assert.Same(latest, requests.TakeForDispatch());
        Assert.False(requests.RejectSupersededStart(5, Primary));
        Assert.False(requests.RejectSupersededStart(5, SecondPart));
        Assert.True(requests.RejectSupersededStart(4, SecondPart));
    }
}
