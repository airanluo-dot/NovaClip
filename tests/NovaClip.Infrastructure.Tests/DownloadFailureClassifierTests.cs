using System.ComponentModel;
using System.Net;
using NovaClip.Core;
using NovaClip.Infrastructure;
using Xunit;

namespace NovaClip.Infrastructure.Tests;

public sealed class DownloadFailureClassifierTests
{
    [Theory]
    [InlineData(403, "DOWNLOAD_HTTP_403")]
    [InlineData(412, "DOWNLOAD_HTTP_412")]
    [InlineData(200, "DOWNLOAD_INVALID_MEDIA_RESPONSE")]
    public async Task QueueAndDatabaseDistinguishHttpStatusFromInvalidResponse(int status, string expected)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var repository = new SqliteDownloadTaskRepository(Path.Combine(root.FullName, "tasks.db"));
            await repository.InitializeAsync();
            using var client = new HttpClient(new MediaHandler((HttpStatusCode)status));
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

    private sealed class MediaHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent([1]), ReasonPhrase = "private reason" };
            if (status == HttpStatusCode.OK) response.Content.Headers.ContentEncoding.Add("gzip");
            return Task.FromResult(response);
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
