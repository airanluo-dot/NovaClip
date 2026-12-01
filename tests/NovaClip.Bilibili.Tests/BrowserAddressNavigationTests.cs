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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnglishEntryKeepsPendingPrimaryWhenDepartingPartSwitchesLanguage(bool cancelledFirst)
    {
        var requests = new BrowserAddressNavigation();
        var englishPrimary = new Uri("https://www.bilibili.com/en/video/BV17x411w7KC/");
        foreach (var (id, uri) in new[] { (36ul, englishPrimary), (37ul, SecondPart), (38ul, englishPrimary) })
        {
            var intent = requests.Request(SecondPart.AbsoluteUri, uri);
            Assert.Same(intent, requests.TakeForDispatch());
            Assert.False(requests.RejectSupersededStart(id, uri));
            Assert.Equal(id, intent.NavigationId);
        }

        var latest = Assert.IsType<BrowserNavigationIntent>(requests.Current);
        if (cancelledFirst) Assert.True(latest.ObserveInterruption(38, SecondPart.AbsoluteUri));
        Assert.False(requests.RejectSupersededStart(39, SecondAlias));
        Assert.True(latest.SuppressCompetingStart(39, SecondPart.AbsoluteUri, SecondAlias,
            userInitiated: true, redirected: false, newDocument: true));
        if (!cancelledFirst) Assert.True(latest.ObserveInterruption(38, SecondPart.AbsoluteUri));
        Assert.True(latest.TakeRetry());
        requests.ScheduleRetry(latest);
        Assert.Same(latest, requests.TakeForDispatch());
        Assert.Equal(englishPrimary, latest.Target);
        Assert.False(requests.RejectSupersededStart(40, englishPrimary));
        Assert.False(latest.TakeRetry());
    }

    [Fact]
    public void EnglishEntryAllowsOtherLinksReloadsRedirectsAndExplicitChanges()
    {
        var requests = new BrowserAddressNavigation();
        var englishPrimary = new Uri("https://www.bilibili.com/en/video/BV17x411w7KC/");
        var latest = requests.Request(SecondPart.AbsoluteUri, englishPrimary);
        requests.TakeForDispatch();
        Assert.False(requests.RejectSupersededStart(38, englishPrimary));
        bool Suppressed(Uri target, ulong id = 39, bool redirected = false, bool newDocument = true) =>
            latest.SuppressCompetingStart(id, SecondPart.AbsoluteUri, target, true, redirected, newDocument);
        Assert.False(Suppressed(new Uri("https://www.bilibili.com/en/video/BV1xx411c7mD/?p=2")));
        Assert.False(Suppressed(new Uri("https://www.bilibili.com/en/video/BV1wD4y1o7AS/?p=3")));
        Assert.False(Suppressed(new Uri("https://www.bilibili.com/s/video/BV1wD4y1o7AS/?p=2")));
        Assert.False(Suppressed(SecondPart));
        Assert.False(Suppressed(SecondAlias, newDocument: false));
        Assert.False(Suppressed(SecondAlias, id: 38, redirected: true));
        Assert.False(Suppressed(SecondAlias, redirected: true));

        var explicitAlias = requests.Request(SecondPart.AbsoluteUri, SecondAlias);
        Assert.Same(explicitAlias, requests.TakeForDispatch());
        Assert.False(requests.RejectSupersededStart(40, SecondAlias));
        Assert.False(explicitAlias.SuppressCompetingStart(40, SecondPart.AbsoluteUri, SecondAlias, true, false, true));
        requests.FinishCurrent();
        Assert.Null(requests.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HomeSuccessOnTheDepartingVideoCannotReleaseTheAddressToItsLanguageRewrite(bool reportedReload)
    {
        var requests = new BrowserAddressNavigation();
        var home = new Uri("https://www.bilibili.com/");
        var english = new Uri("https://www.bilibili.com/en/video/BV17x411w7KC/");
        var intent = requests.Request(Primary.AbsoluteUri, home);
        Assert.Same(intent, requests.TakeForDispatch());
        Assert.False(requests.RejectSupersededStart(14, home));

        Assert.False(BrowserPageContextGate.AcceptsSource(Primary, home));
        Assert.True(intent.TakeUncommittedRetry(14, Primary.AbsoluteUri, home));
        Assert.False(requests.RejectSupersededStart(15, english));
        Assert.True(intent.SuppressCompetingStart(15, Primary.AbsoluteUri, english, true, false,
            newDocument: !reportedReload, reload: reportedReload));
        Assert.False(intent.SuppressCompetingStart(15, Primary.AbsoluteUri, Primary, false, false,
            newDocument: false, reload: true));
        Assert.False(intent.SuppressCompetingStart(15, Primary.AbsoluteUri, english, true, false,
            newDocument: false, reload: false)); // Back/Forward

        requests.ScheduleRetry(intent);
        Assert.Same(intent, requests.TakeForDispatch());
        Assert.False(requests.RejectSupersededStart(16, home));
        Assert.False(intent.TakeUncommittedRetry(16, Primary.AbsoluteUri, home));
        Assert.False(intent.TakeRetry());
    }

    [Fact]
    public void ValidLandingAndTheNativeRedirectTargetNeverRetryTheOriginalAddress()
    {
        var home = new Uri("https://www.bilibili.com/");
        var intent = new BrowserNavigationIntent(Primary.AbsoluteUri, home);
        Assert.True(intent.OwnsStart(14, home));
        Assert.False(intent.TakeUncommittedRetry(13, Primary.AbsoluteUri, home));
        Assert.False(intent.TakeUncommittedRetry(14, home.AbsoluteUri, home));
        Assert.False(intent.TakeUncommittedRetry(14, "https://www.bilibili.com/en/", home));
        Assert.False(intent.TakeUncommittedRetry(14, SecondPart.AbsoluteUri, home));
        Assert.False(intent.TakeUncommittedRetry(14, Primary.AbsoluteUri, null));
        var alias = new Uri("https://www.bilibili.com/en/video/BV17x411w7KC/");
        Assert.True(intent.OwnsStart(14, alias));
        Assert.False(intent.TakeUncommittedRetry(14, alias.AbsoluteUri, alias));

        var sameVideo = new BrowserNavigationIntent(Primary.AbsoluteUri, alias);
        Assert.True(sameVideo.OwnsStart(16, alias));
        Assert.False(sameVideo.TakeUncommittedRetry(16, Primary.AbsoluteUri, alias));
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
