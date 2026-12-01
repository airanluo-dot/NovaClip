using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using NovaClip.Bilibili;
using NovaClip.Contracts;
using NovaClip.Core;
using NovaClip.Infrastructure;
using Xunit;

namespace NovaClip.Infrastructure.Tests;

public sealed class DownloaderTests
{
    [Fact]
    public async Task QueueDownloadsCurrentPlayUrlAfterOlderPageDataIsReplayed()
    {
        const string pageUrl = "https://www.bilibili.com/video/BV1ab411c7mD";
        const string currentUrl = "https://cdn.example/current";
        static string PlaybackData(string url) => JsonSerializer.Serialize(new
        {
            data = new { cid = 101, dash = new { video = new[] { new { id = 80, base_url = url } } } }
        });
        var detector = new MediaDetectionCoordinator([]);
        var generation = detector.BeginNavigation(new Uri(pageUrl));
        var page = new PageIdentity(pageUrl, "BV1ab411c7mD", 10, 101, null, generation, "Fixture");
        detector.UpdatePageContext(page);
        var bootstrap = PlaybackData("https://cdn.example/expired");
        await detector.ObservePageDataAsync(bootstrap, page, generation);
        var endpoint = new Uri("https://api.bilibili.com/x/player/playurl?avid=10&cid=101");
        await detector.ObserveAsync(new PlayUrlObservation(endpoint, PlaybackData(currentUrl), generation, DateTimeOffset.UnixEpoch));
        await detector.ObservePageDataAsync(bootstrap, page, generation);
        var media = Assert.IsType<MediaDescriptor>(detector.Snapshot.Media);

        var root = CreateRoot();
        try
        {
            byte[] bytes = [1, 2, 3, 4];
            var requestedUrls = new List<string>();
            using var client = new HttpClient(new ResponseHandler(request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                requestedUrls.Add(url);
                return url == currentUrl
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                    : new HttpResponseMessage(HttpStatusCode.Forbidden);
            }));
            await using var queue = new DownloadManager(new HttpRangeDownloader(client));
            var terminal = new TaskCompletionSource<DownloadTaskSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.TaskChanged += (_, task) =>
            {
                if (task.State is DownloadTaskState.Completed or DownloadTaskState.Failed) terminal.TrySetResult(task);
            };
            await queue.EnqueueAsync(new DownloadRequest(Guid.NewGuid(), media, media.VideoTrack, null, root, "clip.mp4", new RetryPolicy(1)));
            var result = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(currentUrl, Assert.Single(requestedUrls));
            Assert.Equal(DownloadTaskState.Completed, result.State);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(result.OutputPath));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task ResumesWith206WithoutAppendingDuplicateBytes()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "video.part");
            await File.WriteAllBytesAsync(path, [1, 2]);
            await WriteResumeMetadataAsync(path, "https://cdn.example/video.m4s", "\"fixture-v1\"", 4);
            var handler = new StaticHandler([1, 2, 3, 4], supportsRange: true);
            var downloader = new HttpRangeDownloader(new HttpClient(handler));
            var track = new MediaTrack
            {
                Type = TrackType.Video,
                TrackId = "video",
                Urls = [new MediaUrlCandidate("https://cdn.example/video.m4s")],
                Size = 4
            };

            var received = await downloader.DownloadTrackAsync(
                track, path, new RetryPolicy(1), null, null, CancellationToken.None);

            Assert.Equal(4, received);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(path));
            Assert.Equal(2, handler.LastRangeStart);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RejectsResumeWhenResourceValidatorChanges()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "video.part");
            await File.WriteAllBytesAsync(path, [1, 2]);
            await WriteResumeMetadataAsync(path, "https://cdn.example/video.m4s", "\"fixture-v1\"", 4);
            var downloader = new HttpRangeDownloader(new HttpClient(new ChangedValidatorHandler()));
            var track = new MediaTrack
            {
                Type = TrackType.Video,
                TrackId = "video",
                Urls = [new MediaUrlCandidate("https://cdn.example/video.m4s")],
                Size = 4
            };

            await Assert.ThrowsAsync<HttpRequestException>(() =>
                downloader.DownloadTrackAsync(track, path, new RetryPolicy(1), null, null, CancellationToken.None));
            Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task FallsBackToBackupUrlAfterServerFailure(HttpStatusCode status)
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "audio.part");
            var handler = new FallbackHandler(status);
            var downloader = new HttpRangeDownloader(new HttpClient(handler));
            var track = new MediaTrack
            {
                Type = TrackType.Audio,
                TrackId = "audio",
                Urls =
                [
                    new MediaUrlCandidate("https://cdn.example/bad"),
                    new MediaUrlCandidate("https://cdn.example/good")
                ],
                Size = 3
            };

            await downloader.DownloadTrackAsync(
                track, path, new RetryPolicy(1), null, null, CancellationToken.None);

            Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(path));
            Assert.Equal(2, handler.RequestCount);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task DownloadsLegacyDurlContainersSeparatelyForRemux()
    {
        var root = CreateRoot();
        try
        {
            var output = Path.Combine(root, "legacy.mp4");
            var handler = new LegacyHandler();
            var downloader = new HttpRangeDownloader(new HttpClient(handler));
            var segments = new[]
            {
                new LegacyMediaSegment(
                    0,
                    [new MediaUrlCandidate("https://cdn.example/segment-0")],
                    2,
                    1),
                new LegacyMediaSegment(
                    1,
                    [new MediaUrlCandidate("https://cdn.example/segment-1")],
                    2,
                    1)
            };
            var media = new MediaDescriptor
            {
                Title = "Legacy fixture",
                PageUrl = "https://www.bilibili.com/video/BV1TEST",
                Source = ResolverStrategy.PlayUrlResponse,
                LegacySegments = segments
            };
            var request = new DownloadRequest(
                Guid.NewGuid(),
                media,
                null,
                null,
                root,
                Path.GetFileName(output),
                new RetryPolicy(1));

            await downloader.DownloadAsync(
                request, new Progress<DownloadProgress>(), CancellationToken.None);

            var taskRoot = HttpRangeDownloader.GetTaskRoot(root, request.TaskId);
            Assert.False(File.Exists(output));
            Assert.Equal(
                new byte[] { 1, 2 },
                await File.ReadAllBytesAsync(Path.Combine(taskRoot, "segment-0000.part")));
            Assert.Equal(new byte[] { 3, 4 }, await File.ReadAllBytesAsync(Path.Combine(taskRoot, "segment-0001.part")));
            Assert.False(File.Exists(Path.Combine(taskRoot, "legacy.mp4.part")));
            Assert.True(File.Exists(Path.Combine(taskRoot, "task.json")));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteByteRangeReplacesTheEntireTrack(bool resuming)
    {
        const string url = "https://cdn.example/video.m4s";
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "video.part");
            if (resuming)
            {
                await File.WriteAllBytesAsync(path, [1, 2]);
                await WriteResumeMetadataAsync(path, url, "\"old\"", 4);
            }

            var calls = 0;
            using var client = new HttpClient(new ResponseHandler(request =>
            {
                calls++;
                Assert.Equal(resuming, request.Headers.Range is not null);
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StreamContent(new UnknownLengthStream([5, 6, 7, 8]))
                };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 3, 4);
                return response;
            }));
            var downloader = new HttpRangeDownloader(client);
            var track = new MediaTrack { Type = TrackType.Video, TrackId = "video", Urls = [new MediaUrlCandidate(url)] };

            Assert.Equal(4, await downloader.DownloadTrackAsync(track, path, new RetryPolicy(1), null, null, CancellationToken.None));
            Assert.Equal(1, calls);
            Assert.Equal(new byte[] { 5, 6, 7, 8 }, await File.ReadAllBytesAsync(path));
        }
        finally { DeleteRoot(root); }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task CompleteRangeHeadersCannotMaskAnIncorrectBodyLength(int bodyLength)
    {
        const string url = "https://cdn.example/video.m4s";
        var root = CreateRoot();
        try
        {
            using var client = new HttpClient(new ResponseHandler(_ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StreamContent(new UnknownLengthStream(new byte[bodyLength]))
                };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 3, 4);
                return response;
            }));
            var downloader = new HttpRangeDownloader(client);
            var track = new MediaTrack { Type = TrackType.Video, TrackId = "video", Urls = [new MediaUrlCandidate(url)] };

            var error = await Record.ExceptionAsync(() => downloader.DownloadTrackAsync(track, Path.Combine(root, "video.part"),
                new RetryPolicy(1), null, null, CancellationToken.None));
            Assert.True(error is IOException or InvalidDataException);
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task RejectsWrongPartialRangeWithoutOverwritingExistingBytes()
    {
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "video.part");
            await File.WriteAllBytesAsync(path, [1, 2]);
            await WriteResumeMetadataAsync(path, "https://cdn.example/video.m4s", "\"fixture-v1\"", 4);
            var downloader = new HttpRangeDownloader(new HttpClient(new WrongRangeHandler()));
            var track = new MediaTrack
            {
                Type = TrackType.Video,
                TrackId = "video",
                Urls = [new MediaUrlCandidate("https://cdn.example/video.m4s")],
                Size = 4
            };

            await Assert.ThrowsAsync<HttpRequestException>(() =>
                downloader.DownloadTrackAsync(track, path, new RetryPolicy(1), null, null, CancellationToken.None));
            Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Theory]
    [InlineData("range-unsatisfiable")]
    [InlineData("wrong-unit")]
    [InlineData("unknown-total")]
    [InlineData("wrong-end")]
    [InlineData("changed-validator")]
    public async Task UnusableRangeRestartsFromTheFullRepresentation(string mode)
    {
        const string url = "https://cdn.example/video.m4s";
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "video.part");
            await File.WriteAllBytesAsync(path, [1, 2]);
            await WriteResumeMetadataAsync(path, url, "\"fixture-v1\"", mode == "unknown-total" ? null : 4);
            var calls = 0;
            using var client = new HttpClient(new ResponseHandler(request =>
            {
                calls++;
                if (request.Headers.Range is null)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([5, 6, 7, 8]) };

                if (mode == "range-unsatisfiable") return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([7, 8]) };
                partial.Headers.ETag = new EntityTagHeaderValue(mode == "changed-validator" ? "\"fixture-v2\"" : "\"fixture-v1\"");
                partial.Content.Headers.ContentRange = mode == "unknown-total"
                    ? new ContentRangeHeaderValue(2, 3)
                    : new ContentRangeHeaderValue(2, mode == "wrong-end" ? 2 : 3, 4)
                      { Unit = mode == "wrong-unit" ? "items" : "bytes" };
                return partial;
            }));
            var downloader = new HttpRangeDownloader(client);
            var track = new MediaTrack { Type = TrackType.Video, TrackId = "video", Urls = [new MediaUrlCandidate(url)] };

            Assert.Equal(4, await downloader.DownloadTrackAsync(track, path, new RetryPolicy(1), null, null, CancellationToken.None));
            Assert.Equal(2, calls);
            Assert.Equal(new byte[] { 5, 6, 7, 8 }, await File.ReadAllBytesAsync(path));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task PartialFileCannotBeResumedAgainstADifferentEscapedRequestTarget()
    {
        const string prefix = "https://cdn.example/video?resource=";
        var root = CreateRoot();
        try
        {
            var file = Path.Combine(root, "video.part");
            var calls = 0;
            using var client = new HttpClient(new ResponseHandler(request =>
            {
                Assert.Null(request.Headers.Range);
                byte[] body = ++calls == 1 ? [1, 2] : [5, 6, 7, 8];
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
                response.Headers.ETag = new EntityTagHeaderValue("\"fixture\"");
                response.Content.Headers.ContentLength = 4;
                return response;
            }));
            var downloader = new HttpRangeDownloader(client);
            Task<long> Get(string resource) => downloader.DownloadTrackAsync(
                new MediaTrack { Type = TrackType.Video, TrackId = "video", Urls = [new MediaUrlCandidate(prefix + resource)] },
                file, new RetryPolicy(1), null, null, CancellationToken.None);

            await Assert.ThrowsAnyAsync<IOException>(() => Get("%7b1%7d"));
            Assert.Equal(4, await Get("%7B1%7D"));
            Assert.Equal(new byte[] { 5, 6, 7, 8 }, await File.ReadAllBytesAsync(file));
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task WeakETagCannotAuthorizeAppendingToAnEarlierRepresentation()
    {
        const string url = "https://cdn.example/video.m4s";
        var root = CreateRoot();
        try
        {
            var path = Path.Combine(root, "video.part");
            var calls = 0;
            using var client = new HttpClient(new ResponseHandler(request =>
            {
                Assert.Null(request.Headers.Range);
                byte[] bytes = ++calls == 1 ? [1, 2] : [5, 6, 7, 8];
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                response.Headers.ETag = new EntityTagHeaderValue("\"equivalent\"", isWeak: true);
                response.Content.Headers.ContentLength = 4;
                return response;
            }));
            var downloader = new HttpRangeDownloader(client);
            var track = new MediaTrack { Type = TrackType.Video, TrackId = "video", Urls = [new MediaUrlCandidate(url)] };

            await Assert.ThrowsAsync<HttpIOException>(() => downloader.DownloadTrackAsync(track, path, new RetryPolicy(1), null, null, CancellationToken.None));
            Assert.Equal(4, await downloader.DownloadTrackAsync(track, path, new RetryPolicy(1), null, null, CancellationToken.None));
            Assert.Equal(new byte[] { 5, 6, 7, 8 }, await File.ReadAllBytesAsync(path));
        }
        finally { DeleteRoot(root); }
    }

    [Theory]
    [InlineData("https://www.bilibili.com/media", true)]
    [InlineData("http://www.bilibili.com/media", false)]
    [InlineData("https://media.example.test/file", false)]
    public async Task BrowserCookiesAreSentOnlyToTrustedHttpsMediaUrls(string url, bool expectsCookie)
    {
        var root = CreateRoot();
        try
        {
            using var client = new HttpClient(new ResponseHandler(request =>
            {
                Assert.Equal(expectsCookie, request.Headers.Contains("Cookie"));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
            }));
            var downloader = new HttpRangeDownloader(client);
            var track = new MediaTrack { Type = TrackType.Video, TrackId = "video", Urls = [new MediaUrlCandidate(url)] };

            await downloader.DownloadTrackAsync(track, Path.Combine(root, "video.part"), new RetryPolicy(1),
                null, new MediaRequestHeaders(Cookie: "fixture=1"), CancellationToken.None);
        }
        finally { DeleteRoot(root); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DashReportsCombinedLengthsFromHttpAndCountsChunkedTracksAtCompletion(bool chunked)
    {
        var root = CreateRoot();
        try
        {
            var body = new byte[200_000];
            using var client = new HttpClient(new ResponseHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = chunked ? new StreamContent(new UnknownLengthStream(body)) : new ByteArrayContent(body)
                }));
            var request = DashRequest(root);
            var reports = new List<DownloadProgress>();
            await new HttpRangeDownloader(client).DownloadAsync(request,
                new InlineProgress<DownloadProgress>(reports.Add), CancellationToken.None);

            var expected = 2L * body.Length;
            Assert.Equal(expected, reports[^1].DownloadedBytes);
            Assert.Equal(expected, reports[^1].TotalBytes);
            if (chunked)
                Assert.Contains(reports, item => item.DownloadedBytes > 0 && item.TotalBytes is null);
            else
                Assert.Contains(reports, item => item.TotalBytes == expected && item.DownloadedBytes < expected);
        }
        finally { DeleteRoot(root); }
    }

    [Fact]
    public async Task TerminalTrackFailureCancelsTheOtherTransferAndPreservesTheCause()
    {
        var root = CreateRoot();
        try
        {
            var handler = new FailingDashHandler();
            using var client = new HttpClient(handler);
            var downloader = new HttpRangeDownloader(client);
            using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => downloader.DownloadAsync(
                DashRequest(root), new InlineProgress<DownloadProgress>(_ => { }), watchdog.Token));
            Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
            Assert.False(watchdog.IsCancellationRequested);
            Assert.True(handler.AudioCancelled);
            Assert.Equal(0, downloader.Connections.Active);
        }
        finally { DeleteRoot(root); }
    }

    private static DownloadRequest DashRequest(string root)
    {
        var video = new MediaTrack { TrackId = "video", Type = TrackType.Video, Urls = [new MediaUrlCandidate("https://cdn.example/video")] };
        var audio = new MediaTrack { TrackId = "audio", Type = TrackType.Audio, Urls = [new MediaUrlCandidate("https://cdn.example/audio")] };
        var media = new MediaDescriptor
        {
            Title = "fixture", PageUrl = "https://www.bilibili.com/video/BV1TEST",
            Source = ResolverStrategy.PlayUrlResponse, Tracks = [video, audio]
        };
        return new DownloadRequest(Guid.NewGuid(), media, video, audio, root, "fixture.mp4", new RetryPolicy(1));
    }

    private sealed class UnknownLengthStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class FailingDashHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _audioStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool AudioCancelled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/video")
            {
                await _audioStarted.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            _audioStarted.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            finally { AudioCancelled = cancellationToken.IsCancellationRequested; }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "NovaClipTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private static async Task WriteResumeMetadataAsync(
        string path,
        string url,
        string etag,
        long? totalLength)
    {
        var metadata = new
        {
            Url = url,
            CandidateIndex = 0,
            ETag = etag,
            LastModified = (string?)null,
            TotalLength = totalLength
        };
        await File.WriteAllTextAsync(
            HttpRangeDownloader.GetResumeMetadataPath(path),
            JsonSerializer.Serialize(metadata));
    }

    private sealed class StaticHandler(byte[] bytes, bool supportsRange) : HttpMessageHandler
    {
        public long? LastRangeStart { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRangeStart = request.Headers.Range?.Ranges.FirstOrDefault()?.From;
            var offset = supportsRange && LastRangeStart is long start ? (int)start : 0;
            var body = bytes[offset..];
            var response = new HttpResponseMessage(
                offset > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            };
            response.Content.Headers.ContentLength = body.Length;
            response.Headers.ETag = new EntityTagHeaderValue("\"fixture-v1\"");
            if (offset > 0)
            {
                response.Content.Headers.ContentRange =
                    new ContentRangeHeaderValue(offset, bytes.Length - 1, bytes.Length);
            }

            return Task.FromResult(response);
        }
    }

    private sealed class ChangedValidatorHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent([9, 10])
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"fixture-v2\"");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, 3, 4);
            response.Content.Headers.ContentLength = 2;
            return Task.FromResult(response);
        }
    }

    private sealed class FallbackHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            if (request.RequestUri!.AbsoluteUri.EndsWith("bad", StringComparison.Ordinal))
            {
                return Task.FromResult(
                    new HttpResponseMessage(status));
            }

            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([9, 8, 7])
                });
        }
    }

    private sealed class LegacyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var bytes = request.RequestUri!.AbsolutePath.EndsWith(
                "segment-0",
                StringComparison.Ordinal)
                ? new byte[] { 1, 2 }
                : new byte[] { 3, 4 };
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                });
        }
    }

    private sealed class WrongRangeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent([1, 2])
            };
            response.Content.Headers.ContentRange =
                new ContentRangeHeaderValue(0, 1, 4);
            response.Content.Headers.ContentLength = 2;
            return Task.FromResult(response);
        }
    }
}
