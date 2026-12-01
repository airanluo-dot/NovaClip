using NovaClip.App;
using NovaClip.Contracts;
using NovaClip.Core;
using Xunit;

namespace NovaClip.Bilibili.Tests;

public sealed class BrowserAcceptanceVideoRouteTests
{
    private const string Origin = "https://www.bilibili.com";
    private const string Bvid = "BV17x411w7KC";
    private const string Standard = "/video/" + Bvid + "/";
    private const string Share = "/s" + Standard;
    private static readonly Uri Requested = new(Origin + Standard + "?p=2");
    private static PageIdentity Page(string url) => new(url, Bvid, 170001, 279786, null, 9, PageNumber: 2);

    private static MediaDescriptor Media(string? bvid = Bvid, long? aid = 170001, long? cid = 279786) =>
        new() { Title = Bvid, PageUrl = Requested.AbsoluteUri, Bvid = bvid, Aid = aid, Cid = cid };

    [Theory]
    [InlineData("")]
    [InlineData("/s")]
    [InlineData("/en")]
    [InlineData("/en-US")]
    [InlineData("/zh-CN")]
    [InlineData("/zh-TW")]
    [InlineData("/zh-Hans")]
    [InlineData("/zh-Hant")]
    public void RecognizesOnlyTheCurrentDocumentAndMatchingMediaOnPublicRoutes(string prefix)
    {
        var path = prefix + Standard;
        var source = Origin + path + "?p=2&from=search";
        var page = Page(source);
        Assert.True(BrowserAcceptanceVideoRoute.MatchesDocument(Requested, true, path, 2, source, page));
        Assert.True(BrowserAcceptanceVideoRoute.MatchesRequestedMedia(page, Media(), Requested));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesRequestedMedia(page, Media(cid: 279787), Requested));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesRequestedMedia(page, Media(bvid: "BV17X411w7KC"), Requested));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesRequestedMedia(page, Media(aid: 170002), Requested));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesRequestedMedia(page with { Cid = null }, Media(), Requested));
    }

    [Theory]
    [InlineData("/arbitrary/video/BV17x411w7KC/")]
    [InlineData("/S/video/BV17x411w7KC/")]
    [InlineData("/s/en/video/BV17x411w7KC/")]
    [InlineData("/s/video/BV17X411w7KC/")]
    [InlineData("/s/video/BV17x411w7KC/player")]
    public void RejectsOtherIdsAndUnrecognizedRoutesEvenWithRequestedMetadata(string path)
    {
        var source = Origin + path + "?p=2";
        Assert.False(BrowserAcceptanceVideoRoute.MatchesDocument(Requested, true, path, 2, source, Page(source)));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesRequestedMedia(Page(source), Media(), Requested));
    }

    [Fact]
    public void SimilarContentDoesNotMakeDifferentDocumentsInterchangeable()
    {
        var source = Origin + Share + "?p=2";
        var page = Page(source);
        Assert.False(BrowserAcceptanceVideoRoute.MatchesDocument(Requested, false, Share, 2, source, page));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesDocument(Requested, true, Standard, 2, source, page));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesDocument(Requested, true, Share, 2, source, Page(Requested.AbsoluteUri)));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesDocument(Requested, true, Share, 1, source, page));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesDocument(Requested, true, Share, 2, Origin + Share, page));
        foreach (var origin in new[] { "http://www.bilibili.com", "https://www.bilibili.com:8443", "https://m.bilibili.com", "https://example.org" })
        {
            var other = origin + Share + "?p=2";
            Assert.False(BrowserAcceptanceVideoRoute.MatchesDocument(Requested, true, Share, 2, other, Page(other)));
        }
    }

    [Theory]
    [InlineData("/", true)]
    [InlineData("/en/", true)]
    [InlineData("/zh-CN", true)]
    [InlineData("/zh-Hans/", true)]
    [InlineData("/error", false)]
    [InlineData("/en/video/BV17x411w7KC/", false)]
    public void RecognizesOnlyTheCommittedStandardOrLocalizedHome(string path, bool expected)
    {
        var source = Origin + path;
        var home = new PageIdentity(source, null, null, null, null, 8);
        Assert.Equal(expected, BrowserAcceptanceVideoRoute.MatchesHome(path, source, home));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesHome(path, Origin + Standard, home));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesHome(path, source, Page(Requested.AbsoluteUri)));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesHome(path, "https://example.com" + path, home));
    }

    [Fact]
    public void IntermediateNavigationMayStartAtTheLanguageRouteForTheSameVideoPart()
    {
        var english = new Uri(Origin + "/en" + Standard + "?p=2");
        Assert.True(BrowserPublicVideoRoute.SameVideoPart(Requested, english));
        Assert.False(BrowserPublicVideoRoute.SameVideoPart(Requested, new Uri(Origin + "/en" + Standard + "?p=1")));
        Assert.False(BrowserPublicVideoRoute.SameVideoPart(Requested, new Uri("https://example.org" + Standard + "?p=2")));
        Assert.False(BrowserPublicVideoRoute.SameVideoPart(Requested, new Uri(Origin + "/en/video/BV1wD4y1o7AS/?p=2")));
    }

    [Fact]
    public void AvRedirectRequiresTheRequestedAidAndTheCurrentBvid()
    {
        var av = new Uri(Origin + "/video/av170001/?p=2");
        var source = Origin + Share + "?p=2";
        var page = Page(source);
        Assert.True(BrowserAcceptanceVideoRoute.MatchesDocument(av, true, Share, 2, source, page));
        Assert.True(BrowserAcceptanceVideoRoute.MatchesRequestedMedia(page, Media(), av));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesDocument(av, true, Share, 2, source, page with { Aid = null }));
        Assert.False(BrowserAcceptanceVideoRoute.MatchesRequestedMedia(page, Media(aid: null), av));
    }
}
