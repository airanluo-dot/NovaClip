using NovaClip.Core;
using NovaClip.Bilibili;
using Xunit;

namespace NovaClip.Bilibili.Tests;

public sealed class PlayUrlNormalizerTests
{
    [Theory]
    [InlineData("/clip%3c1%3e.m4s?token=%7bpart%7c1%7d&name=%5estart")]
    [InlineData("/one%2ftwo.m4s?q=a%26b%3Dc%23d&twice=%252f%2526&k=1&k=2")]
    public void PreservesEscapedHttpRequestTargetInPrimaryAndBackupUrls(string target)
    {
        var original = "https://cdn.example" + target;
        var backup = "https://backup.example" + target;
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            durl = new[] { new { url = original, backup_url = new[] { backup } } }
        });
        var result = new PlayUrlNormalizer().Normalize(payload, new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Fixture"));
        var urls = Assert.Single(result.Media!.LegacySegments).Urls;
        Assert.Equal(new[] { original, backup }, urls.Select(candidate => candidate.Url));
        Assert.All(urls, candidate => Assert.Equal(target, new Uri(candidate.Url).PathAndQuery));
    }

    [Fact]
    public void NormalizesDashWithCamelCaseBackupsAndQualityMetadata()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "dash-basic.json"));
        var context = new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Fixture title", "BV1TEST", 1, 2);
        var result = new PlayUrlNormalizer().Normalize(json, context);
        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Media!.Tracks.Count);
        Assert.Equal(2, result.Media.VideoTrack!.Urls.Count);
        Assert.Equal("1080P 高清", result.Media.QualityOptions.Single(item => item.Id == 80).Description);
        Assert.Equal(new CodecOption(7, "AVC"), Assert.Single(result.Media.CodecOptions));
    }

    [Fact]
    public void PreservesQualityLabelsWhenDescriptionsAreIncomplete()
    {
        const string json = """
            {"accept_quality":[80,null,64,32],"accept_description":["Full HD","unused","HD"],
             "support_formats":[{"quality":32,"new_description":"SD"},{"quality":16,"new_description":"Low"}],
             "durl":[{"url":"https://media.example/part"}]}
            """;
        var result = new PlayUrlNormalizer().Normalize(json, new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Legacy"));
        Assert.Equal([new(80, "Full HD"), new(64, "HD"), new(32, "SD"), new(16, "Low")], result.Media!.QualityOptions);
    }

    [Fact]
    public void NormalizesLegacyDurl()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "durl.json"));
        var result = new PlayUrlNormalizer().Normalize(json, new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Legacy"));
        Assert.True(result.IsSuccess);
        Assert.Empty(result.Media!.Tracks);
        var segment = Assert.Single(result.Media.LegacySegments);
        Assert.Equal(["https://cdn.example/legacy.mp4", "https://backup.example/legacy.mp4"],
            segment.Urls.Select(candidate => candidate.Url));
    }

    [Fact]
    public void DurlWithAMissingPartNeverProducesATruncatedDownload()
    {
        const string segments = """
            [{"url":"https://media.example/part1"}, {}, {"url":"https://media.example/part3"}]
            """;
        var context = new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Legacy");
        var result = new PlayUrlNormalizer().Normalize("{\"durl\":" + segments + "}", context);
        Assert.False(result.IsSuccess);
        var mixed = new PlayUrlNormalizer().Normalize(
            "{\"dash\":{\"video\":[{\"base_url\":\"https://media.example/video\"}]},\"durl\":" + segments + "}", context);
        Assert.True(mixed.IsSuccess);
        Assert.NotNull(mixed.Media!.VideoTrack);
        Assert.Empty(mixed.Media.LegacySegments);
    }

    [Fact]
    public void LegacyPartWithOnlyABackupIsStillDownloadable()
    {
        const string json = """{"durl":[{"url":"", "backupUrl":["https://media.example/part"]}]}""";
        var result = new PlayUrlNormalizer().Normalize(json, new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Legacy"));
        var segment = Assert.Single(result.Media!.LegacySegments);
        Assert.Equal("https://media.example/part", Assert.Single(segment.Urls).Url);
    }

    [Fact]
    public void ReturnsPermissionErrorWithoutThrowing()
    {
        var result = new PlayUrlNormalizer().Normalize("{\"code\":-10403,\"message\":\"需要大会员\"}", new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Restricted"));
        Assert.False(result.IsSuccess);
        Assert.Equal("RESOLVE_VIP_REQUIRED", result.Error!.Code);
    }

    [Fact]
    public void RejectsBridgeMessagesFromUnknownSchemaOrType()
    {
        Assert.False(BilibiliBridgeMessageParser.TryParse("{\"schemaVersion\":2,\"type\":\"pageContextChanged\",\"payload\":{}}", out _));
        Assert.False(BilibiliBridgeMessageParser.TryParse("{\"schemaVersion\":1,\"type\":\"execute\",\"payload\":{}}", out _));
    }

    [Fact]
    public void IgnoresMalformedTrackEntriesInsteadOfThrowing()
    {
        const string json = "{\"code\":0,\"data\":{\"dash\":{\"video\":[null,42,{\"id\":80,\"base_url\":\"javascript:alert(1)\"}],\"audio\":[]}}}";
        var result = new PlayUrlNormalizer().Normalize(json, new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Malformed"));
        Assert.False(result.IsSuccess);
        Assert.Equal("RESOLVE_PLAYURL_NOT_FOUND", result.Error!.Code);
    }

    [Fact]
    public void AcceptsB23BridgePageContextAndRejectsUnknownHosts()
    {
        const string valid = "{\"schemaVersion\":1,\"type\":\"pageContextChanged\",\"payload\":{\"url\":\"https://b23.tv/abc\",\"kind\":\"video\",\"title\":\"x\"}}";
        Assert.True(BilibiliBridgeMessageParser.TryParse(valid, out var message));
        Assert.True(BilibiliBridgeMessageParser.TryReadPageContext(message!, out var context));
        Assert.Equal("b23.tv", new Uri(context!.Url).Host);

        const string unknown = "{\"schemaVersion\":1,\"type\":\"pageContextChanged\",\"payload\":{\"url\":\"https://example.com/video\",\"kind\":\"video\"}}";
        Assert.True(BilibiliBridgeMessageParser.TryParse(unknown, out var unknownMessage));
        Assert.False(BilibiliBridgeMessageParser.TryReadPageContext(unknownMessage!, out _));
    }

    [Theory]
    [InlineData("\"is_drm\":true,")]
    [InlineData("\"is_drm\":1,")]
    [InlineData("\"drm_tech_type\":2,")]
    public void ExplicitPositiveDrmMarkersPreventDownloadCandidates(string marker)
    {
        var json = "{\"code\":0,\"data\":{" + marker + "\"dash\":{\"video\":[{\"id\":80,\"base_url\":\"https://media.example/video\"}]}}}";
        var result = new PlayUrlNormalizer().Normalize(json, new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Protected"));
        Assert.False(result.IsSuccess);
        Assert.Null(result.Media);
        Assert.Equal("RESOLVE_DRM_UNSUPPORTED", result.Error!.Code);
    }

    [Fact]
    public void UnprotectedDrmMarkerValuesRetainOrdinaryMedia()
    {
        const string json = "{\"code\":0,\"data\":{\"is_drm\":false,\"drm_tech_type\":0,\"dash\":{\"video\":[{\"id\":80,\"base_url\":\"https://media.example/video\"}]}}}";
        var result = new PlayUrlNormalizer().Normalize(json, new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Ordinary"));
        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Media!.VideoTrack);
    }

    [Theory]
    [InlineData("bv1TEST", true)]
    [InlineData("BV1Test", false)]
    public void BvidComparisonNormalizesPrefixAndPreservesPayloadCase(string bvid, bool expectedSuccess)
    {
        var json = "{\"code\":0,\"data\":{\"bvid\":\"" + bvid + "\",\"dash\":{\"video\":[{\"id\":80,\"base_url\":\"https://media.example/video\"}]}}}";
        var result = new PlayUrlNormalizer().Normalize(json, new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Current", "BV1TEST"));
        Assert.Equal(expectedSuccess, result.IsSuccess);
        if (!expectedSuccess) Assert.Equal("RESOLVE_IDENTITY_MISMATCH", result.Error!.Code);
    }

    [Theory]
    [InlineData("{\"code\":0,\"cid\":102,\"data\":{\"video_info\":MEDIA}}")]
    [InlineData("{\"code\":0,\"data\":{\"cid\":102,\"video_info\":MEDIA}}")]
    [InlineData("{\"code\":0,\"result\":{\"cid\":102,\"video_info\":MEDIA}}")]
    public void EnvelopeIdentityCannotBeDroppedWhenUnwrappingVideoInfo(string envelope)
    {
        const string media = "{\"dash\":{\"video\":[{\"id\":80,\"base_url\":\"https://media.example/video\"}]}}";
        var result = new PlayUrlNormalizer().Normalize(envelope.Replace("MEDIA", media),
            new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Current", "BV1TEST", Cid: 101));
        Assert.False(result.IsSuccess);
        Assert.Equal("RESOLVE_IDENTITY_MISMATCH", result.Error!.Code);
    }

    [Theory]
    [InlineData("{\"code\":0,\"is_drm\":true,\"data\":{\"video_info\":MEDIA}}")]
    [InlineData("{\"code\":0,\"data\":{\"drm_tech_type\":2,\"video_info\":MEDIA}}")]
    public void EnvelopeDrmMarkerCannotBeDroppedWhenUnwrappingVideoInfo(string envelope)
    {
        const string media = "{\"dash\":{\"video\":[{\"id\":80,\"base_url\":\"https://media.example/video\"}]}}";
        var result = new PlayUrlNormalizer().Normalize(envelope.Replace("MEDIA", media),
            new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Current", "BV1TEST", Cid: 101));
        Assert.False(result.IsSuccess);
        Assert.Equal("RESOLVE_DRM_UNSUPPORTED", result.Error!.Code);
    }

    [Fact]
    public void MatchingEnvelopeIdentityIsPreservedForNetworkCorrelation()
    {
        const string json = "{\"code\":0,\"data\":{\"cid\":101,\"bvid\":\"BV1TEST\",\"video_info\":{\"dash\":{\"video\":[{\"id\":80,\"base_url\":\"https://media.example/video\"}]}}}}";
        var result = new PlayUrlNormalizer().Normalize(json, new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Current"));
        Assert.True(result.IsSuccess);
        Assert.Equal(101, result.Media!.Cid);
        Assert.Equal("BV1TEST", result.Media.Bvid);
    }

    [Fact]
    public void ConflictingEnvelopeAndInnerIdentityRejectsIdentityFreeRequest()
    {
        const string json = "{\"code\":0,\"data\":{\"cid\":102,\"video_info\":{\"cid\":101,\"dash\":{\"video\":[{\"id\":80,\"base_url\":\"https://media.example/video\"}]}}}}";
        var result = new PlayUrlNormalizer().Normalize(json, new PlayUrlContext("https://www.bilibili.com/video/BV1TEST", "Current"));
        Assert.False(result.IsSuccess);
        Assert.Equal("RESOLVE_IDENTITY_MISMATCH", result.Error!.Code);
    }
}
