using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using NovaClip.Core;

namespace NovaClip.Infrastructure;

public sealed class HttpRangeDownloader : IDownloadEngine
{
    private const int BufferSize = 128 * 1024;
    private const int MaxManifestCharacters = 2_000_000;
    private const string TaskDirectoryName = ".novaclip";
    private const string LegacyTaskDirectoryName = ".bilinative";
    private const string ResumeMetadataSuffix = ".resume.json";
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly RetryExecutor _retryExecutor;
    private readonly HttpTransferDeadline _deadline;
    public DownloadConnectionBudget Connections { get; } = new();
    public DownloadBandwidthLimiter Bandwidth { get; } = new();

    public HttpRangeDownloader(HttpClient? httpClient = null, RetryExecutor? retryExecutor = null, TimeSpan? idleTimeout = null)
    {
        _httpClient = httpClient ?? new HttpClient(new MediaRedirectHandler(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false,
            UseCookies = false
        }));
        _retryExecutor = retryExecutor ?? new RetryExecutor();
        _deadline = new HttpTransferDeadline(idleTimeout);
    }

    public static string GetTaskRoot(string outputDirectory, Guid taskId) =>
        Path.Combine(outputDirectory, TaskDirectoryName, taskId.ToString("N"));

    public static string GetResumeMetadataPath(string destinationPath) => destinationPath + ResumeMetadataSuffix;

    public async Task DownloadAsync(DownloadRequest request, IProgress<DownloadProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ValidateRequest(request);
        Directory.CreateDirectory(request.OutputDirectory);
        var taskRoot = GetTaskRoot(request.OutputDirectory, request.TaskId);
        Directory.CreateDirectory(taskRoot);

        var tracks = new List<(MediaTrack Track, string Path)>();
        if (request.VideoTrack is not null) tracks.Add((request.VideoTrack, Path.Combine(taskRoot, "video.m4s.part")));
        if (request.AudioTrack is not null) tracks.Add((request.AudioTrack, Path.Combine(taskRoot, "audio.m4s.part")));
        if (request.FileTrack is not null) tracks.Add((request.FileTrack, Path.Combine(taskRoot, "file.part")));
        await WriteTaskManifestAsync(request, taskRoot, cancellationToken).ConfigureAwait(false);

        if (tracks.Count == 0 && request.Media.LegacySegments.Count > 0)
        {
            await DownloadLegacySegmentsAsync(request, taskRoot, progress, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (tracks.Count == 0) throw new InvalidOperationException("The download request has no media tracks.");

        var gate = new object();
        var received = new long[tracks.Count];
        var sizes = tracks.Select(item => item.Track.Size is > 0 ? item.Track.Size : null).ToArray();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var trackTasks = tracks.Select(async (item, index) =>
        {
            var type = item.Track.Type == TrackType.File ? DownloadTaskState.DownloadingFile :
                item.Track.Type == TrackType.Video ? DownloadTaskState.DownloadingVideo : DownloadTaskState.DownloadingAudio;
            var trackProgress = new InlineProgress<TrackProgress>(value =>
            {
                lock (gate)
                {
                    received[index] = value.DownloadedBytes;
                    sizes[index] = value.TotalBytes ?? (item.Track.Size is > 0 ? item.Track.Size : null);
                    progress.Report(new DownloadProgress(request.TaskId, type, received.Sum(), SumKnownSizes(sizes), value));
                }
            });

            try
            {
                await DownloadTrackAsync(item.Track, item.Path, request.RetryPolicy, trackProgress, request.RequestHeaders, stop.Token).ConfigureAwait(false);
            }
            catch
            {
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        });

        await Task.WhenAll(trackTasks).ConfigureAwait(false);
    }

    private static long? SumKnownSizes(IEnumerable<long?> sizes)
    {
        long sum = 0;
        foreach (var size in sizes)
        {
            if (!size.HasValue || size.Value > long.MaxValue - sum) return null;
            sum += size.Value;
        }
        return sum;
    }

    private async Task DownloadLegacySegmentsAsync(
        DownloadRequest request,
        string taskRoot,
        IProgress<DownloadProgress> progress,
        CancellationToken cancellationToken)
    {
        var completed = 0L;
        var sizes = request.Media.LegacySegments.Select(segment => segment.Size is > 0 ? segment.Size : null).ToArray();
        var total = SumKnownSizes(sizes);

        for (var index = 0; index < request.Media.LegacySegments.Count; index++)
        {
            var segment = request.Media.LegacySegments[index];
            var track = new MediaTrack
            {
                Type = TrackType.Segment,
                TrackId = $"segment-{segment.Index:D4}",
                Size = segment.Size,
                DurationSeconds = segment.DurationSeconds,
                Urls = segment.Urls
            };
            var segmentPath = Path.Combine(taskRoot, $"segment-{segment.Index:D4}.part");
            var completedBefore = completed;
            var segmentProgress = new InlineProgress<TrackProgress>(value =>
            {
                if (value.TotalBytes is long length && sizes[index] != length)
                {
                    sizes[index] = length;
                    total = SumKnownSizes(sizes);
                }
                progress.Report(new DownloadProgress(
                    request.TaskId,
                    DownloadTaskState.DownloadingSegments,
                    completedBefore + value.DownloadedBytes,
                    total,
                    value));
            });
            var bytes = await DownloadTrackAsync(track, segmentPath, request.RetryPolicy, segmentProgress, request.RequestHeaders, cancellationToken).ConfigureAwait(false);
            completed += bytes;
        }

        // DURL may contain FLV or independent MP4 containers. Leave every input
        // intact; the manager owns FFmpeg remux and the atomic final output commit.
        progress.Report(new DownloadProgress(request.TaskId, DownloadTaskState.Finalizing, completed, completed));
    }

    internal static async Task WriteTaskManifestAsync(DownloadRequest request, string taskRoot, CancellationToken cancellationToken)
    {
        var manifest = new
        {
            schemaVersion = 2,
            taskId = request.TaskId,
            pageUrl = request.Media.PageUrl,
            title = request.Media.Title,
            retryAttempts = request.RetryPolicy.MaxAttempts,
            mergeAfterDownload = request.MergeAfterDownload,
            deleteTemporaryFiles = request.DeleteTemporaryFilesAfterMerge,
            requestHeaders = request.RequestHeaders is null ? null : new
            {
                referer = request.RequestHeaders.Referer,
                origin = request.RequestHeaders.Origin,
                userAgent = request.RequestHeaders.UserAgent,
                refreshUrl = request.RequestHeaders.RefreshUrl
            },
            tracks = request.FileTrack is not null || request.VideoTrack is not null || request.AudioTrack is not null
                ? new[] { request.VideoTrack, request.AudioTrack, request.FileTrack }.Where(track => track is not null).Select(track => new
                {
                    type = track!.Type.ToString(),
                    trackId = track.TrackId,
                    size = track.Size,
                    segmentIndex = (int?)null,
                    urls = track.Urls.Select(candidate => candidate.Url).ToArray()
                }).ToArray()
                : request.Media.LegacySegments.Select(segment => new
                {
                    type = TrackType.Segment.ToString(),
                    trackId = $"segment-{segment.Index:D4}",
                    size = segment.Size,
                    segmentIndex = (int?)segment.Index,
                    urls = segment.Urls.Select(candidate => candidate.Url).ToArray()
                }).ToArray()
        };
        var json = JsonSerializer.Serialize(manifest, ManifestJsonOptions);
        if (json.Length > MaxManifestCharacters) throw new InvalidDataException("The task manifest exceeded the safety limit.");

        await WriteAtomicTextAsync(Path.Combine(taskRoot, "task.json"), json, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> DownloadTrackAsync(
        MediaTrack track,
        string destinationPath,
        RetryPolicy retryPolicy,
        IProgress<TrackProgress>? progress,
        MediaRequestHeaders? requestHeaders,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(track.Urls);
        cancellationToken.ThrowIfCancellationRequested();
        if (track.Urls.Count == 0) throw new InvalidOperationException("The media track has no URL candidates.");
        if (string.IsNullOrWhiteSpace(destinationPath) || !Path.IsPathFullyQualified(destinationPath)) throw new ArgumentException("The destination path must be absolute.", nameof(destinationPath));
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath) ?? throw new ArgumentException("The destination path must include a directory.", nameof(destinationPath)));

        if (track.Type != TrackType.File && track.Size is > 0 && File.Exists(destinationPath))
        {
            var existingLength = new FileInfo(destinationPath).Length;
            if (existingLength == track.Size && !File.Exists(GetResumeMetadataPath(destinationPath)))
            {
                progress?.Report(new TrackProgress(track.Type, existingLength, track.Size));
                return existingLength;
            }
        }

        Exception? last = null;
        for (var candidateIndex = 0; candidateIndex < track.Urls.Count; candidateIndex++)
        {
            var candidate = track.Urls[candidateIndex];
            if (candidate is null || !TryCreateHttpUri(candidate.Url, out var candidateUri))
            {
                last = new UriFormatException("The media URL candidate is not an HTTP(S) URI.");
                continue;
            }

            try
            {
                if (track.Type == TrackType.File && requestHeaders is null)
                {
                    var parallel = new ParallelHttpFileDownloader(_httpClient, _deadline.Timeout, Connections, Bandwidth);
                    var result = await parallel.TryDownloadAsync(candidateUri, destinationPath, Connections.Limit, retryPolicy, progress, cancellationToken).ConfigureAwait(false);
                    if (result is long size)
                    {
                        if (track.Size is > 0 && size != track.Size)
                            throw new HttpIOException(HttpRequestError.InvalidResponse, $"Expected {track.Size} file bytes but received {size}.");
                        return size;
                    }
                }
                return await _retryExecutor.ExecuteAsync(
                    token => DownloadCandidateAsync(track, candidateUri, candidateIndex, destinationPath, progress, requestHeaders, token),
                    retryPolicy,
                    IsTransient,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (candidateIndex < track.Urls.Count - 1 && IsFallbackEligible(exception))
            {
                last = exception;
            }
        }

        throw last ?? new InvalidOperationException("All media URL candidates failed.");
    }

    private async Task<long> DownloadCandidateAsync(
        MediaTrack track,
        Uri url,
        int candidateIndex,
        string destinationPath,
        IProgress<TrackProgress>? progress,
        MediaRequestHeaders? requestHeaders,
        CancellationToken cancellationToken)
    {
        var metadataPath = GetResumeMetadataPath(destinationPath);
        var existingLength = File.Exists(destinationPath) ? new FileInfo(destinationPath).Length : 0L;
        var metadata = existingLength > 0 ? TryReadResumeMetadata(metadataPath) : null;

        if (metadata is { HasValidator: true } && metadata.CandidateIndex == candidateIndex &&
            string.Equals(metadata.Url, url.ToString(), StringComparison.Ordinal) &&
            (track.Size is not > 0 || existingLength < track.Size) &&
            (metadata.TotalLength is null || existingLength < metadata.TotalLength))
        {
            try
            {
                return await TransferAsync(track, url, candidateIndex, destinationPath, existingLength, metadata,
                    progress, requestHeaders, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // The saved prefix can no longer be validated. Request the whole resource once.
            }
        }

        return await TransferAsync(track, url, candidateIndex, destinationPath, 0, null,
            progress, requestHeaders, cancellationToken).ConfigureAwait(false);
    }

    private async Task<long> TransferAsync(MediaTrack track, Uri url, int candidateIndex, string destinationPath,
        long existingLength, ResumeMetadata? metadata, IProgress<TrackProgress>? progress,
        MediaRequestHeaders? requestHeaders, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyRequestHeaders(request, requestHeaders);
        if (existingLength > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingLength, null);
            ApplyIfRange(request, metadata);
        }

        using var lease = await Connections.AcquireAsync(cancellationToken).ConfigureAwait(false);
        using var response = await _deadline.RunAsync(token => _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token), cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} while downloading media.", null, response.StatusCode);
        }

        if (response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new HttpRequestException(HttpRequestError.InvalidResponse, "The server returned an encoded representation despite the identity request.", null, HttpStatusCode.PreconditionFailed);

        var partialResponse = response.StatusCode == HttpStatusCode.PartialContent;
        var range = response.Content.Headers.ContentRange;
        var contentLength = response.Content.Headers.ContentLength;
        // Some media servers describe a complete GET using 206. Such a response can
        // replace a saved prefix only when its headers describe the entire entity.
        var fullRange = partialResponse && range is { From: 0, Length: > 0 } &&
            range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
            range.To == range.Length - 1 && (!contentLength.HasValue || contentLength == range.Length);
        var append = partialResponse && !fullRange && existingLength > 0;
        if (partialResponse && !fullRange && !append)
        {
            throw new HttpRequestException(HttpRequestError.InvalidResponse, "The server returned a partial response without a resumable partial file.", null, HttpStatusCode.PreconditionFailed);
        }

        long? totalLength = fullRange ? range!.Length : contentLength;
        if (append)
        {
            totalLength = range?.Length ?? metadata?.TotalLength ?? (track.Size is > 0 ? track.Size : null);
            if (range is null || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) ||
                range.From != existingLength || totalLength is not > 0 || range.To != totalLength - 1 ||
                (response.Content.Headers.ContentLength is long bodyLength && bodyLength != totalLength - existingLength))
            {
                throw new HttpRequestException(HttpRequestError.InvalidResponse, "The server returned a partial response for the wrong byte range.", null, HttpStatusCode.PreconditionFailed);
            }

            if (metadata is null || !ResponseMatchesMetadata(response, metadata))
            {
                throw new HttpRequestException(HttpRequestError.InvalidResponse, "The media resource validator changed while resuming.", null, HttpStatusCode.PreconditionFailed);
            }
        }

        var startingLength = append ? existingLength : 0L;
        if (append && metadata?.TotalLength is > 0 && totalLength is > 0 && totalLength != metadata.TotalLength.Value)
        {
            throw new HttpRequestException(HttpRequestError.InvalidResponse, "The media resource length changed while resuming.", null, HttpStatusCode.PreconditionFailed);
        }
        if (track.Size is > 0 && totalLength.HasValue && totalLength != track.Size.Value)
        {
            throw new HttpIOException(HttpRequestError.InvalidResponse, $"Expected {track.Size.Value} media bytes but the response declares {totalLength}.");
        }

        var nextMetadata = new ResumeMetadata(
            url.ToString(),
            candidateIndex,
            response.Headers.ETag?.ToString(),
            response.Content.Headers.LastModified?.ToString("R"),
            totalLength);
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(destinationPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        // A full response must truncate the old prefix before publishing its new validator.
        var metadataPath = GetResumeMetadataPath(destinationPath);
        await WriteResumeMetadataAsync(metadataPath, nextMetadata, cancellationToken).ConfigureAwait(false);
        var buffer = new byte[BufferSize];
        var downloaded = startingLength;
        var expectedLength = totalLength ?? (track.Size is > 0 ? track.Size : null);
        progress?.Report(new TrackProgress(track.Type, downloaded, expectedLength));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        int read;
        while ((read = await _deadline.RunAsync(token => input.ReadAsync(buffer.AsMemory(), token).AsTask(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (expectedLength.HasValue && read > expectedLength.Value - downloaded)
                throw new InvalidDataException("The server returned more bytes than declared.");
            await Bandwidth.ConsumeAsync(read, cancellationToken).ConfigureAwait(false);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            downloaded += read;
            var speed = stopwatch.Elapsed.TotalSeconds > 0 ? (downloaded - startingLength) / stopwatch.Elapsed.TotalSeconds : 0;
            progress?.Report(new TrackProgress(track.Type, downloaded, totalLength, speed));
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (expectedLength.HasValue && downloaded != expectedLength) throw new HttpIOException(HttpRequestError.ResponseEnded, $"Expected {expectedLength} bytes but received {downloaded}.");

        TryDelete(metadataPath);
        if (!expectedLength.HasValue)
            progress?.Report(new TrackProgress(track.Type, downloaded, downloaded));
        return downloaded;
    }

    private static Task WriteResumeMetadataAsync(string path, ResumeMetadata metadata, CancellationToken cancellationToken) =>
        WriteAtomicTextAsync(path, JsonSerializer.Serialize(metadata, ManifestJsonOptions), cancellationToken);

    private static async Task WriteAtomicTextAsync(string path, string content, CancellationToken cancellationToken)
    {
        var temporaryPath = path + ".tmp";
        try
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private static ResumeMetadata? TryReadResumeMetadata(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 16_384) return null;
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<ResumeMetadata>(json, ManifestJsonOptions);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void ApplyIfRange(HttpRequestMessage request, ResumeMetadata? metadata)
    {
        if (metadata is null) return;
        if (metadata.StrongETag is { } tag)
            request.Headers.IfRange = new RangeConditionHeaderValue(tag);
        else if (DateTimeOffset.TryParse(metadata.LastModified, out var modified))
            request.Headers.IfRange = new RangeConditionHeaderValue(modified);
    }

    private static bool ResponseMatchesMetadata(HttpResponseMessage response, ResumeMetadata metadata)
    {
        if (metadata.StrongETag is { } tag)
            return tag.Equals(response.Headers.ETag);

        return response.Content.Headers.LastModified is { } modified &&
            DateTimeOffset.TryParse(metadata.LastModified, out var expected) && modified == expected;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }

    private static void ApplyRequestHeaders(HttpRequestMessage request, MediaRequestHeaders? headers)
    {
        request.Headers.Accept.TryParseAdd("*/*");
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (headers is null) return;
        if (!string.IsNullOrWhiteSpace(headers.Referer) && TryCreateHttpUri(headers.Referer, out var referer)) request.Headers.Referrer = referer;
        if (!string.IsNullOrWhiteSpace(headers.Origin) && headers.Origin.Length <= 4_096 && !ContainsHeaderInjection(headers.Origin) && TryCreateHttpUri(headers.Origin, out _)) request.Headers.TryAddWithoutValidation("Origin", headers.Origin);
        if (!string.IsNullOrWhiteSpace(headers.UserAgent) && headers.UserAgent.Length <= 4_096 && !ContainsHeaderInjection(headers.UserAgent)) request.Headers.UserAgent.TryParseAdd(headers.UserAgent);
        if (!string.IsNullOrWhiteSpace(headers.Cookie) && headers.Cookie.Length <= 64_000 && !ContainsHeaderInjection(headers.Cookie) && request.RequestUri is { Scheme: "https" } uri && IsTrustedMediaHost(uri.Host)) request.Headers.TryAddWithoutValidation("Cookie", headers.Cookie);
    }

    private static bool IsTransient(Exception exception) => exception switch
    {
        OperationCanceledException => false,
        HttpRequestException http when http.StatusCode is HttpStatusCode.RequestTimeout or (HttpStatusCode)429 => true,
        HttpRequestException http when http.StatusCode is null => true,
        HttpRequestException http when (int?)http.StatusCode >= 500 => true,
        IOException or TimeoutException => true,
        _ => false
    };

    private static bool IsFallbackEligible(Exception exception) => exception switch
    {
        HttpRequestException http => http.StatusCode is null || (int?)http.StatusCode >= 500 || http.StatusCode is HttpStatusCode.RequestTimeout or (HttpStatusCode)429 or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.PreconditionFailed,
        IOException or TimeoutException => true,
        _ => false
    };

    private static bool TryCreateHttpUri(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 16_384 ||
            !Uri.TryCreate(value, UriKind.Absolute, out var candidate) ||
            candidate is null ||
            candidate.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(candidate.Host) ||
            !string.IsNullOrEmpty(candidate.UserInfo))
        {
            return false;
        }

        uri = candidate;
        return true;
    }

    private static bool ContainsHeaderInjection(string value) => value.IndexOfAny(['\r', '\n']) >= 0;

    private static bool IsTrustedMediaHost(string host)
    {
        var normalized = host.TrimEnd('.');
        return normalized.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("b23.tv", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".biliapi.com", StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateRequest(DownloadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.TaskId == Guid.Empty) throw new ArgumentException("The download task ID cannot be empty.", nameof(request));
        ArgumentNullException.ThrowIfNull(request.Media);
        ArgumentNullException.ThrowIfNull(request.Media.LegacySegments);
        if (string.IsNullOrWhiteSpace(request.OutputDirectory) || !Path.IsPathFullyQualified(request.OutputDirectory)) throw new ArgumentException("The output directory must be an absolute path.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.OutputFileName) || request.OutputFileName is "." or ".." || request.OutputFileName.IndexOfAny(['/', '\\', '\0']) >= 0 || Path.GetFileName(request.OutputFileName) != request.OutputFileName) throw new ArgumentException("The output file name must be a single safe file name.", nameof(request));
        if (request.FileTrack is null && request.VideoTrack is null && request.AudioTrack is null && request.Media.LegacySegments.Count == 0) throw new ArgumentException("The download request has no media tracks.", nameof(request));
        ValidateTrack(request.FileTrack, TrackType.File);
        if (request.FileTrack is not null && (request.VideoTrack is not null || request.AudioTrack is not null || request.Media.LegacySegments.Count != 0 || request.Media.Tracks.Count != 1))
            throw new ArgumentException("A file download cannot mix media tracks.", nameof(request));
        ValidateTrack(request.VideoTrack, TrackType.Video);
        ValidateTrack(request.AudioTrack, TrackType.Audio);
        if (request.VideoTrack is not null && request.AudioTrack is not null && string.Equals(request.VideoTrack.TrackId, request.AudioTrack.TrackId, StringComparison.Ordinal)) throw new ArgumentException("The media track IDs must be unique.", nameof(request));
        var segmentIds = new HashSet<int>();
        foreach (var segment in request.Media.LegacySegments)
        {
            if (segment is null || segment.Index < 0 || !segmentIds.Add(segment.Index) || segment.Size is < 0 || segment.Urls is null || segment.Urls.Count == 0 || segment.Urls.Any(candidate => candidate is null || !TryCreateHttpUri(candidate.Url, out _))) throw new ArgumentException("The download request contains an invalid media segment.", nameof(request));
        }
    }

    private static void ValidateTrack(MediaTrack? track, TrackType expectedType)
    {
        if (track is null) return;
        if (track.Type != expectedType || string.IsNullOrWhiteSpace(track.TrackId) || track.Size is < 0 || track.DurationSeconds is < 0 || track.Urls is null || track.Urls.Count == 0 || track.Urls.Any(candidate => candidate is null || !TryCreateHttpUri(candidate.Url, out _))) throw new ArgumentException("The download request contains an invalid media track.", nameof(track));
    }

    private sealed record ResumeMetadata(string Url, int CandidateIndex, string? ETag, string? LastModified, long? TotalLength)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public EntityTagHeaderValue? StrongETag => EntityTagHeaderValue.TryParse(ETag, out var tag) &&
            !tag.IsWeak && tag.Tag != "*" ? tag : null;

        [System.Text.Json.Serialization.JsonIgnore]
        public bool HasValidator => StrongETag is not null || DateTimeOffset.TryParse(LastModified, out _);
    }
}
