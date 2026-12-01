using System.Net;
using System.Text.Json;
using NovaClip.App;
using NovaClip.Core;
using NovaClip.Infrastructure;
using Xunit;

namespace NovaClip.Infrastructure.Tests;

public sealed class BrowserMediaHeaderTests
{
    [Fact]
    public void LooksUpOnlyTheSelectedTracksAndTheirTrustedHttpsBackupPaths()
    {
        var video = Track(TrackType.Video,
            "https://one.bilivideo.com/video?first", "https://one.bilivideo.com/video?second",
            "https://two.bilivideo.com/video", "http://one.bilivideo.com/video", "https://example.test/file");
        var audio = Track(TrackType.Audio, "https://one.bilivideo.com/audio");
        LegacyMediaSegment[] segments = [new(0, [new("https://one.bilivideo.com/seg1")], null, null),
            new(1, [new("https://one.bilivideo.com/seg2")], null, null)];

        Assert.Equal(["https://one.bilivideo.com/video", "https://two.bilivideo.com/video", "https://one.bilivideo.com/audio"],
            BrowserMediaCookieTargets.GetScopes(video, audio, segments));
        Assert.Equal(["https://one.bilivideo.com/seg1", "https://one.bilivideo.com/seg2"],
            BrowserMediaCookieTargets.GetScopes(null, null, segments));
    }

    [Theory]
    [InlineData("https://www.bilibili.com", "https://api.bilibili.com/file", true)]
    [InlineData("http://www.bilibili.com", "https://api.bilibili.com/file", false)]
    [InlineData("https://www.bilibili.com", "https://cache.bilivideo.com/file", false)]
    public void CookieContextUsesTheSchemeAndRegisteredSite(string pageUrl, string targetUrl, bool expected) =>
        Assert.Equal(expected, MediaCookieScope.IsSameSite(new Uri(pageUrl), new Uri(targetUrl)));

    [Theory]
    [InlineData("https://www.bilibili.com/watch", null, "https://www.bilibili.com/video/fixture?from=page")]
    [InlineData("https://one.bilivideo.com/video?session=two", "for_video=1", "https://www.bilibili.com/")]
    [InlineData("https://one.bilivideo.com/Video", null, "https://www.bilibili.com/")]
    [InlineData("https://two.bilivideo.com/video", null, "https://www.bilibili.com/")]
    [InlineData("https://one.bilivideo.com:8443/video", null, "https://www.bilibili.com/")]
    [InlineData("http://one.bilivideo.com/video", null, null)]
    public async Task RequestUsesTheCapturedCookieForItsExactTargetAndTheAppropriateReferrer(
        string url, string? expectedCookie, string? expectedReferrer)
    {
        var root = Directory.CreateTempSubdirectory("NovaClip-headers-");
        const string page = "https://www.bilibili.com/video/fixture?from=page#fragment";
        var headers = new MediaRequestHeaders(Referer: page, Origin: page, Cookie: "legacy_raw=1")
        {
            CookiesByTarget = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["https://one.bilivideo.com/video"] = "for_video=1"
            }
        };
        try
        {
            var media = Track(TrackType.Video, url);
            var request = new DownloadRequest(Guid.NewGuid(), new MediaDescriptor
            {
                Title = "fixture", PageUrl = page, Source = ResolverStrategy.PlayUrlResponse, Tracks = [media]
            }, media, null, root.FullName, "test.mp4", new RetryPolicy(1), RequestHeaders: headers);
            using var client = new HttpClient(new HeaderHandler(message =>
            {
                var cookie = message.Headers.TryGetValues("Cookie", out var values) ? Assert.Single(values) : null;
                Assert.Equal(expectedCookie, cookie);
                Assert.Equal(expectedReferrer, message.Headers.Referrer?.AbsoluteUri);
                Assert.Equal("https://www.bilibili.com", Assert.Single(message.Headers.GetValues("Origin")));
            }));
            await new HttpRangeDownloader(client).DownloadAsync(request, new InlineProgress<DownloadProgress>(_ => { }), CancellationToken.None);

            var manifest = await File.ReadAllTextAsync(Path.Combine(HttpRangeDownloader.GetTaskRoot(root.FullName, request.TaskId), "task.json"));
            foreach (var text in new[] { manifest, JsonSerializer.Serialize(headers) })
            {
                Assert.DoesNotContain("for_video=1", text, StringComparison.Ordinal);
                Assert.DoesNotContain("legacy_raw=1", text, StringComparison.Ordinal);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static MediaTrack Track(TrackType type, params string[] candidates) =>
        new() { Type = type, TrackId = type.ToString(), Urls = candidates.Select(url => new MediaUrlCandidate(url)).ToArray() };

    private sealed class HeaderHandler(Action<HttpRequestMessage> check) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            check(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });
        }
    }
}
