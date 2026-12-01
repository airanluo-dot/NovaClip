using System.ComponentModel;
using System.Net;
using NovaClip.Core;
using NovaClip.Infrastructure;
using Xunit;

namespace NovaClip.Infrastructure.Tests;

public sealed class DownloadFailureClassifierTests
{
    [Theory]
    [InlineData(403, null, "DOWNLOAD_HTTP_403")]
    [InlineData(403, "Bearer realm=\"private, realm\", error=\"insufficient_scope\"", "DOWNLOAD_HTTP_403_INSUFFICIENT_SCOPE")]
    [InlineData(403, "bearer error=invalid_token, error_description=\"private token detail\"", "DOWNLOAD_HTTP_403_INVALID_TOKEN")]
    [InlineData(412, "Bearer error=invalid_token", "DOWNLOAD_HTTP_412")]
    [InlineData(200, null, "DOWNLOAD_INVALID_MEDIA_RESPONSE")]
    public async Task QueueAndDatabaseDistinguishHttpStatusFromInvalidResponse(int status, string? challenge, string expected)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var repository = new SqliteDownloadTaskRepository(Path.Combine(root.FullName, "tasks.db"));
            await repository.InitializeAsync();
            using var client = new HttpClient(new MediaHandler((HttpStatusCode)status, challenge));
            await using var manager = new DownloadManager(new HttpRangeDownloader(client), repository: repository);
            var failed = new TaskCompletionSource<DownloadTaskSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.TaskChanged += (_, snapshot) =>
            {
                if (snapshot.State == DownloadTaskState.Failed) failed.TrySetResult(snapshot);
            };

            var track = new MediaTrack
            {
                Type = TrackType.Video, TrackId = "video", Size = 1,
                Urls = [new MediaUrlCandidate("https://cdn.example.test/video?token=private")]
            };
            var media = new MediaDescriptor { Title = "test", PageUrl = "https://example.test/", Tracks = [track] };
            var request = new DownloadRequest(Guid.NewGuid(), media, track, null, root.FullName, "out.mp4", new RetryPolicy(1));
            await manager.EnqueueAsync(request);
            var snapshot = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await manager.ShutdownAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expected, snapshot.ErrorCode);
            Assert.Equal(DownloadTaskState.DownloadingVideo, snapshot.FailedDuring);
            Assert.Equal(0, snapshot.DownloadedBytes);
            Assert.Equal(1, snapshot.TotalBytes);
            Assert.Null(snapshot.ErrorMessage);
            Assert.Equal(snapshot, await repository.GetAsync(snapshot.Id));
        }
        finally { root.Delete(true); }
    }

    private sealed class MediaHandler(HttpStatusCode status, string? challenge) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status)
            {
                Content = status == HttpStatusCode.OK ? new ByteArrayContent([1]) : new UnreadableErrorContent(),
                ReasonPhrase = "private reason"
            };
            if (status == HttpStatusCode.OK) response.Content.Headers.ContentEncoding.Add("gzip");
            if (challenge is not null) response.Headers.TryAddWithoutValidation("WWW-Authenticate", challenge);
            return Task.FromResult(response);
        }
    }

    private sealed class UnreadableErrorContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("Error classification must not read the body.");
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Theory]
    [InlineData("Basic error=invalid_token")]
    [InlineData("Bearer error_description=\"private, error=invalid_token\"")]
    [InlineData("Bearer error=invalid_token, error=insufficient_scope")]
    [InlineData("Bearer error=unknown")]
    [InlineData("Bearer error=invalid_token, Basic realm=private")]
    [InlineData("Bearer error=invalid_token, error_uri=\"unterminated")]
    public void UnsupportedOrAmbiguousChallengesKeepGeneric403(string challenge)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
        response.Headers.TryAddWithoutValidation("WWW-Authenticate", challenge);
        var failure = DownloadFailureClassifier.FromHttpResponse(response);
        Assert.Equal("DOWNLOAD_HTTP_403", DownloadFailureClassifier.GetCode(failure));
        Assert.DoesNotContain(challenge, failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void OversizedOrMultipleChallengesAreIgnored()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
        response.Headers.TryAddWithoutValidation("WWW-Authenticate", "Bearer error=invalid_token, realm=" + new string('a', 2048));
        Assert.Equal("DOWNLOAD_HTTP_403", DownloadFailureClassifier.GetCode(DownloadFailureClassifier.FromHttpResponse(response)));
        response.Headers.Remove("WWW-Authenticate");
        response.Headers.TryAddWithoutValidation("WWW-Authenticate", "Bearer error=invalid_token");
        response.Headers.TryAddWithoutValidation("WWW-Authenticate", "Bearer error=insufficient_scope");
        Assert.Equal("DOWNLOAD_HTTP_403", DownloadFailureClassifier.GetCode(DownloadFailureClassifier.FromHttpResponse(response)));
    }

    [Theory]
    [InlineData("audio", DownloadTaskState.DownloadingAudio)]
    [InlineData("video", DownloadTaskState.DownloadingVideo)]
    [InlineData(null, null)]
    public async Task ParallelDashRecordsTheTrackThatFailedAndLeavesCancellationUnclassified(
        string? failingTrack, DownloadTaskState? failedDuring)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var repository = new SqliteDownloadTaskRepository(Path.Combine(root.FullName, "tasks.db"));
            await repository.InitializeAsync();
            var handler = new ParallelMediaHandler(failingTrack);
            using var client = new HttpClient(handler);
            await using var manager = new DownloadManager(new HttpRangeDownloader(client), repository: repository);
            var finished = new TaskCompletionSource<DownloadTaskSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.TaskChanged += (_, snapshot) =>
            {
                if (snapshot.State is DownloadTaskState.Failed or DownloadTaskState.Cancelled) finished.TrySetResult(snapshot);
            };
            var video = new MediaTrack { Type = TrackType.Video, TrackId = "video", Urls = [new("https://fixture.test/video")] };
            var audio = new MediaTrack { Type = TrackType.Audio, TrackId = "audio", Urls = [new("https://fixture.test/audio")] };
            var media = new MediaDescriptor { Title = "test", PageUrl = "https://fixture.test/", Tracks = [video, audio] };
            var id = await manager.EnqueueAsync(new DownloadRequest(Guid.NewGuid(), media, video, audio, root.FullName,
                "out.mp4", new RetryPolicy(1), MergeAfterDownload: false));
            await handler.BothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (failingTrack is null) await manager.CancelAsync(id);
            var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await manager.ShutdownAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(failingTrack is null ? DownloadTaskState.Cancelled : DownloadTaskState.Failed, result.State);
            Assert.Equal(failedDuring, result.FailedDuring);
            Assert.Equal(failingTrack is null ? null : "DOWNLOAD_HTTP_403", result.ErrorCode);
            Assert.Equal(result, await repository.GetAsync(id));
        }
        finally { root.Delete(true); }
    }

    private sealed class ParallelMediaHandler(string? failingTrack) : HttpMessageHandler
    {
        private int _started;
        public TaskCompletionSource BothStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _started) == 2) BothStarted.TrySetResult();
            await BothStarted.Task.WaitAsync(cancellationToken);
            if (request.RequestUri!.AbsolutePath != "/" + failingTrack)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public void ClassifiesKnownFailuresWithoutUsingExceptionMessagesOrArbitraryNativeValues()
    {
        const string sensitive = "https://cdn.example.test/?token=private C:\\private\\file.mp4";
        Assert.Equal("DOWNLOAD_NETWORK_DNS", DownloadFailureClassifier.GetCode(new HttpRequestException(HttpRequestError.NameResolutionError, sensitive)));
        Assert.Equal("DOWNLOAD_NETWORK_TLS", DownloadFailureClassifier.GetCode(new HttpRequestException(HttpRequestError.SecureConnectionError, sensitive)));
        Assert.Equal("DOWNLOAD_RESPONSE_INCOMPLETE", DownloadFailureClassifier.GetCode(new HttpIOException(HttpRequestError.ResponseEnded, sensitive)));
        Assert.Equal("DOWNLOAD_TIMEOUT", DownloadFailureClassifier.GetCode(new TimeoutException(sensitive)));
        Assert.Equal("DOWNLOAD_DISK_FULL", DownloadFailureClassifier.GetCode(new IOException(sensitive, unchecked((int)0x80070070))));
        Assert.Equal("DOWNLOAD_FILE_IN_USE", DownloadFailureClassifier.GetCode(new Win32Exception(32, sensitive)));
        Assert.Equal("DOWNLOAD_IO", DownloadFailureClassifier.GetCode(new IOException(sensitive, 112)));
        Assert.Equal("DOWNLOAD_FAILED", DownloadFailureClassifier.GetCode(new InvalidOperationException(sensitive)));
    }
}
