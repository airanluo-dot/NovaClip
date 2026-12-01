using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using NovaClip.App.Pages;
using NovaClip.Bilibili;
using NovaClip.Contracts;
using NovaClip.Core;

namespace NovaClip.App;

// Opt-in acceptance drives the real browser and the same queue command as the UI.
// It records identities and state codes, never media URLs, cookies or page HTML.
internal static class BrowserMediaAcceptance
{
    private static readonly TimeSpan AcceptanceBudget = TimeSpan.FromSeconds(330);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = true };
    private static readonly JsonSerializerOptions MultipartJsonOptions = new(JsonOptions) { NumberHandling = JsonNumberHandling.AllowReadingFromString };
    private const string PlaybackProbe = """
        (allowPlay => {
          const video = document.querySelector('video');
          const probe = window.__novaClipAcceptancePlayback ??= { elements: new WeakMap(), attempts: 0 };
          let element = video ? probe.elements.get(video) : null;
          if (allowPlay && video && video.paused && probe.attempts < 6 &&
              (!element || (element.attempts < 2 && element.error === 'AbortError' && video.readyState >= 2))) {
            element ??= { attempts: 0, error: null };
            probe.elements.set(video, element);
            element.attempts++;
            probe.attempts++;
            element.error = null;
            video.muted = true;
            video.play().catch(error => {
              const names = ['NotAllowedError', 'NotSupportedError', 'AbortError'];
              element.error = names.includes(error && error.name) ? error.name : 'OtherError';
            });
          }
          return {
            trustedOrigin: location.origin === "https://www.bilibili.com",
            path: location.pathname,
            pageNumber: Number(new URL(location.href).searchParams.get('p') || 1),
            documentState: document.readyState,
            hasVideo: !!video,
            paused: video ? video.paused : true,
            readyState: video ? video.readyState : 0,
            currentTime: video && Number.isFinite(video.currentTime) ? video.currentTime : 0,
            errorCode: video && video.error ? video.error.code : null,
            playAttemptError: element?.error ?? null
          };
        })
        """;
    private const string PlaybackScript = PlaybackProbe + "(true)";
    private const string InspectPlaybackScript = PlaybackProbe + "(false)";
    private const string MultipartEvidenceScript = """
        (() => {
          const initial = window.__INITIAL_STATE__ || {};
          const next = window.__NEXT_DATA__ && window.__NEXT_DATA__.props && window.__NEXT_DATA__.props.pageProps || {};
          const data = initial.videoData || initial.videoInfo || next.videoData || {};
          const pages = Array.isArray(data.pages) ? data.pages.slice(0, 1000) : [];
          const page1 = pages.find(page => Number(page.page) === 1);
          const page2 = pages.find(page => Number(page.page) === 2);
          const integerText = value => {
            const number = Number(value);
            return Number.isSafeInteger(number) && number > 0 ? number.toFixed(0) : null;
          };
          return {
            bvid: typeof data.bvid === 'string' ? data.bvid : null,
            aid: integerText(data.aid),
            page1Cid: page1 ? integerText(page1.cid) : null,
            page2Cid: page2 ? integerText(page2.cid) : null
          };
        })()
        """;

    public static async Task RunAsync(BrowserPage browser, string input)
    {
        var report = new AcceptanceReport
        {
            Version = AppServices.CurrentVersion,
            BuildCommit = Environment.GetEnvironmentVariable("NOVACLIP_BUILD_COMMIT"),
            BaselineHarnessOverlay = Environment.GetEnvironmentVariable("NOVACLIP_ACCEPTANCE_BASELINE") == "1",
            StartedAt = DateTimeOffset.UtcNow
        };
        var clock = Stopwatch.StartNew();
        using var process = Process.GetCurrentProcess();
        var startingCpu = process.TotalProcessorTime;
        var originalSettings = AppServices.Settings.Capture();
        Guid? downloadId = null;
        try
        {
            var uri = ValidateVideoUri(input);
            report.PagePath = uri.AbsolutePath;
            report.PageNumber = GetPageNumber(uri);
            var outputRoot = Path.Combine(AppContext.BaseDirectory, "media-acceptance");
            Directory.CreateDirectory(outputRoot);
            report.DownloadDirectoryRelative = Path.Combine("downloads", Guid.NewGuid().ToString("N"));
            AppServices.Settings.DownloadDirectory = Path.Combine(outputRoot, report.DownloadDirectoryRelative);
            AppServices.Settings.DefaultQuality = "720P";
            AppServices.Settings.DefaultCodec = "AVC";
            AppServices.Settings.MergeAfterDownload = true;
            AppServices.Settings.DeleteTemporaryFilesAfterMerge = true;
            AppServices.Settings.MaxRetryAttempts = 2;
            var ffmpegPath = Environment.GetEnvironmentVariable("NOVACLIP_MEDIA_ACCEPTANCE_FFMPEG");
            if (!string.IsNullOrWhiteSpace(ffmpegPath))
            {
                if (!Path.IsPathRooted(ffmpegPath) || !File.Exists(ffmpegPath))
                    throw new AcceptanceFailure("ACCEPTANCE_FFMPEG_CONFIG_INVALID", blocked: true);
                AppServices.Settings.FfmpegPath = ffmpegPath;
                report.FfmpegExplicitlyConfigured = true;
            }

            var initializationDeadline = clock.Elapsed + TimeSpan.FromSeconds(25);
            while (!browser.IsPageBridgeReady && clock.Elapsed < initializationDeadline)
                await Task.Delay(250);
            if (!browser.IsPageBridgeReady) throw new AcceptanceFailure("WEBVIEW_BRIDGE_NOT_READY", blocked: true);

            browser.NavigateAddress(uri.ToString());
            Record(report, clock, "AddressBarNavigation", browser.AcceptanceSnapshot);
            var readyMedia = await WaitForReadyPlaybackAsync(browser, uri, report, clock, "Initial", TimeSpan.FromSeconds(75));
            report.DetectionElapsedMs = clock.Elapsed.TotalMilliseconds;
            report.Media = SafeMedia(readyMedia);
            report.InitialMedia = report.Media;
            if (!AppServices.Ffmpeg.IsAvailable) throw new AcceptanceFailure("ACCEPTANCE_FFMPEG_UNAVAILABLE", blocked: true);

            var initialCid = readyMedia.Cid;
            // The UI button stops a pending load. Wait for it to become Refresh.
            var loadDeadline = Deadline(clock, TimeSpan.FromSeconds(25));
            while (browser.IsNavigationLoading && clock.Elapsed < loadDeadline) await Task.Delay(100);
            if (browser.IsNavigationLoading) throw new AcceptanceFailure("INITIAL_NAVIGATION_NOT_COMPLETED", blocked: true);
            var generation = browser.AcceptanceSnapshot.Page?.NavigationGeneration ?? 0;
            browser.Reload();
            readyMedia = await WaitForReadyPlaybackAsync(browser, uri, report, clock, "Refresh", TimeSpan.FromSeconds(35), generation);
            if (readyMedia.Cid != initialCid) throw new AcceptanceFailure("REFRESH_MEDIA_IDENTITY_CHANGED");

            // Establish a known history entry rather than depending on the user's
            // startup preference. Each home visit must clear the old media card.
            browser.NavigateAddress("https://www.bilibili.com/");
            await WaitForHomeAsync(browser, report, clock, "Home");
            generation = browser.AcceptanceSnapshot.Page?.NavigationGeneration ?? 0;
            browser.GoBack();
            readyMedia = await WaitForReadyPlaybackAsync(browser, uri, report, clock, "Back", TimeSpan.FromSeconds(35), generation);
            browser.GoForward();
            await WaitForHomeAsync(browser, report, clock, "Forward");
            generation = browser.AcceptanceSnapshot.Page?.NavigationGeneration ?? 0;
            browser.GoBack();
            readyMedia = await WaitForReadyPlaybackAsync(browser, uri, report, clock, "ReturnToDownload", TimeSpan.FromSeconds(35), generation);
            if (readyMedia.Cid != initialCid) throw new AcceptanceFailure("HISTORY_MEDIA_IDENTITY_CHANGED");

            if (Environment.GetEnvironmentVariable("NOVACLIP_MEDIA_ACCEPTANCE_MULTIPART_URL") is { Length: > 0 } multipartInput)
            {
                report.SupplementalStatus = "running";
                var multipart = ValidateVideoUri(multipartInput);
                var firstPart = new UriBuilder(multipart) { Query = "p=1" }.Uri;
                report.SupplementalPagePath = firstPart.AbsolutePath;
                generation = browser.AcceptanceSnapshot.Page?.NavigationGeneration ?? 0;
                browser.NavigateAddress(firstPart.ToString());
                var secondVideo = await WaitForReadyPlaybackAsync(browser, firstPart, report, clock, "SecondVideo", TimeSpan.FromSeconds(35), generation);
                if (SameBvid(secondVideo.Bvid, readyMedia.Bvid) || secondVideo.Cid == initialCid)
                    throw new AcceptanceFailure("SUPPLEMENTAL_REQUIRES_DIFFERENT_VIDEO", blocked: true);

                Record(report, clock, "MultipartEvidenceRequested", browser.AcceptanceSnapshot, browser.IsMediaCardReady);
                var evidence = JsonSerializer.Deserialize<MultipartEvidence>(await browser.ExecuteAcceptanceScriptAsync(MultipartEvidenceScript), MultipartJsonOptions);
                if (!MatchesRequestedMedia(browser.AcceptanceSnapshot.Page, secondVideo, firstPart) ||
                    evidence is null || !SameBvid(evidence.Bvid, secondVideo.Bvid) ||
                    evidence.Aid is null or <= 0 || evidence.Aid != secondVideo.Aid || evidence.Page1Cid != secondVideo.Cid ||
                    evidence.Page2Cid is null or <= 0 || evidence.Page2Cid == evidence.Page1Cid || evidence.Page2Cid == initialCid)
                    throw new AcceptanceFailure("SUPPLEMENTAL_MULTIPART_EVIDENCE_UNAVAILABLE", blocked: true);
                report.Multipart = evidence;
                var secondPart = new UriBuilder(firstPart) { Query = "p=2" }.Uri;
                generation = browser.AcceptanceSnapshot.Page?.NavigationGeneration ?? 0;
                browser.NavigateAddress(secondPart.ToString());
                var partMedia = await WaitForReadyPlaybackAsync(browser, secondPart, report, clock, "PartSwitch", TimeSpan.FromSeconds(35), generation);
                if (!SameBvid(partMedia.Bvid, secondVideo.Bvid) ||
                    partMedia.Aid != secondVideo.Aid || partMedia.Cid != evidence.Page2Cid)
                    throw new AcceptanceFailure("SUPPLEMENTAL_PART_MEDIA_IDENTITY_MISMATCH");

                generation = browser.AcceptanceSnapshot.Page?.NavigationGeneration ?? 0;
                browser.NavigateAddress(uri.ToString());
                browser.NavigateAddress(secondPart.ToString());
                browser.NavigateAddress(uri.ToString());
                readyMedia = await WaitForReadyPlaybackAsync(browser, uri, report, clock, "RapidReturnPrimary", TimeSpan.FromSeconds(35), generation);
                if (readyMedia.Cid != initialCid) throw new AcceptanceFailure("RAPID_RETURN_MEDIA_IDENTITY_MISMATCH");
                report.SupplementalStatus = "passed";
            }

            // FFprobe expectations must describe the actual card being enqueued,
            // including after an optional second-video/part switch.
            report.Media = SafeMedia(readyMedia);
            browser.SelectLowestAcceptanceQuality();
            downloadId = await browser.EnqueueCurrentMediaAsync();
            if (downloadId is null) throw new AcceptanceFailure("MEDIA_UI_ENQUEUE_REJECTED");
            var downloadDeadline = Deadline(clock, TimeSpan.FromMinutes(4));
            DownloadTaskSnapshot? task = null;
            DownloadTaskState? previousDownloadState = null;
            while (clock.Elapsed < downloadDeadline)
            {
                task = AppServices.Downloads.GetTasks().FirstOrDefault(candidate => candidate.Id == downloadId);
                if (task is not null && task.State != previousDownloadState)
                {
                    report.Events.Add(new AcceptanceEvent(clock.Elapsed.TotalMilliseconds, "DownloadState", task.State.ToString(), ErrorCode: task.ErrorCode));
                    previousDownloadState = task.State;
                }
                if (task?.State is DownloadTaskState.Completed or DownloadTaskState.Failed or DownloadTaskState.Cancelled) break;
                await Task.Delay(500);
            }
            if (task?.State != DownloadTaskState.Completed)
                throw new AcceptanceFailure(task?.ErrorCode ?? "REAL_DOWNLOAD_NOT_COMPLETED");
            if (!File.Exists(task.OutputPath) || new FileInfo(task.OutputPath).Length == 0)
                throw new AcceptanceFailure("COMPLETED_OUTPUT_MISSING");
            report.OutputBytes = new FileInfo(task.OutputPath).Length;
            using (var stream = File.OpenRead(task.OutputPath))
                report.OutputSha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
            report.Status = "passed";
            report.ResultCode = "REAL_PLAYBACK_DETECTION_DOWNLOAD_COMPLETED";
        }
        catch (AcceptanceFailure failure)
        {
            report.Status = failure.Blocked ? "blocked" : "failed";
            report.ResultCode = failure.Message;
        }
        catch (JsonException exception)
        {
            report.Status = "failed";
            report.ResultCode = "ACCEPTANCE_EXCEPTION_JsonException";
            // Only schema field names are diagnostic; never retain returned JSON,
            // exception messages, document contents or arbitrary property paths.
            report.JsonField = exception.Path switch
            {
                "$.bvid" or "$.aid" or "$.page1Cid" or "$.page2Cid" or "$.pageNumber" or "$.currentTime" => exception.Path,
                _ => "other"
            };
        }
        catch (Exception exception)
        {
            report.Status = "failed";
            report.ResultCode = "ACCEPTANCE_EXCEPTION_" + exception.GetType().Name;
        }
        finally
        {
            report.FinalDetection = SafeSnapshot(browser.AcceptanceSnapshot, browser.IsMediaCardReady);
            if (downloadId is Guid id)
            {
                var task = AppServices.Downloads.GetTasks().FirstOrDefault(candidate => candidate.Id == id);
                if (task is not null && task.State is not (DownloadTaskState.Completed or DownloadTaskState.Failed or DownloadTaskState.Cancelled))
                {
                    try { await AppServices.Downloads.CancelAsync(id); }
                    catch (Exception exception) { report.CleanupCode = exception.GetType().Name; }
                }
            }
            AppServices.Settings.Restore(originalSettings);
            process.Refresh();
            report.ElapsedMs = clock.Elapsed.TotalMilliseconds;
            report.AppCpuMs = (process.TotalProcessorTime - startingCpu).TotalMilliseconds;
            report.AppPeakWorkingSetBytes = process.PeakWorkingSet64;
            report.CompletedAt = DateTimeOffset.UtcNow;
            var directory = Path.Combine(AppContext.BaseDirectory, "media-acceptance");
            Directory.CreateDirectory(directory);
            var resultPath = Path.Combine(directory, "result.json");
            var temporaryPath = resultPath + ".tmp";
            await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(report, JsonOptions));
            File.Move(temporaryPath, resultPath, overwrite: true);
            StartupDiagnostics.Info($"MediaAcceptance.Completed:{report.Status}:{report.ResultCode}");
        }
    }

    private static async Task<MediaDescriptor> WaitForReadyPlaybackAsync(BrowserPage browser, Uri uri, AcceptanceReport report,
        Stopwatch clock, string phase, TimeSpan budget, long? afterGeneration = null)
    {
        var deadline = Deadline(clock, budget);
        (long Generation, double Time)? previousSample = null;
        var playbackObserved = false;
        string? previousStateKey = null;
        var probes = 0;
        var matchingVideoSamples = 0;
        while (clock.Elapsed < deadline)
        {
            var snapshot = browser.AcceptanceSnapshot;
            var stateKey = $"{snapshot.State}:{snapshot.Page?.NavigationGeneration}:{snapshot.Page?.Bvid}:{snapshot.Page?.Cid}:{snapshot.ErrorCode}:{browser.IsMediaCardReady}";
            if (stateKey != previousStateKey)
            {
                Record(report, clock, phase + "DetectionState", snapshot, browser.IsMediaCardReady);
                previousStateKey = stateKey;
            }
            (long Generation, double Time)? currentSample = null;
            if (snapshot.Page?.NavigationGeneration is long probeGeneration && browser.IsPageBridgeReady &&
                (afterGeneration is null || probeGeneration > afterGeneration))
            {
                var playback = JsonSerializer.Deserialize<PlaybackEvidence>(await browser.ExecuteAcceptanceScriptAsync(PlaybackScript), JsonOptions);
                snapshot = browser.AcceptanceSnapshot;
                probes++;
                if (browser.IsPageBridgeReady && snapshot.Page?.NavigationGeneration == probeGeneration &&
                    playback is { HasVideo: true } && IsRequestedPage(playback, uri, snapshot.Page))
                {
                    matchingVideoSamples++;
                    report.Playback = playback;
                    if (!playback.Paused)
                    {
                        currentSample = (probeGeneration, playback.CurrentTime);
                        var advancing = previousSample is { } previous && previous.Generation == probeGeneration &&
                            playback.CurrentTime > previous.Time + 0.2;
                        playbackObserved |= advancing;
                        if (advancing && snapshot.State == MediaDetectionState.Ready && snapshot.Media is MediaDescriptor media &&
                            browser.IsMediaCardReady && MatchesRequestedMedia(snapshot.Page, media, uri))
                        {
                            report.PlaybackObserved = true;
                            report.NavigationChecks.Add(new NavigationEvidence(phase, true, true, probeGeneration, media.Cid, media.Bvid, GetPageNumber(uri)));
                            return media;
                        }
                    }
                }
            }
            // A missing, paused or mismatched sample breaks continuity. Never
            // combine a previous document's clock with the current media card.
            previousSample = currentSample;
            var beforeDelay = clock.Elapsed;
            await Task.Delay(500);
            report.UiProbeDelayOverrunsMs.Add(Math.Max(0, (clock.Elapsed - beforeDelay).TotalMilliseconds - 500));
        }
        // A handshake failure also prevents the normal probe. Take one passive
        // sample for the failed phase without starting playback or changing its result.
        PlaybackEvidence? lastProbe = null;
        try
        {
            var raw = await browser.ExecuteAcceptanceScriptAsync(InspectPlaybackScript).WaitAsync(TimeSpan.FromSeconds(1));
            lastProbe = JsonSerializer.Deserialize<PlaybackEvidence>(raw, JsonOptions);
        }
        catch (Exception exception)
        {
            StartupDiagnostics.Debug("MediaAcceptance.FinalProbe:" + exception.GetType().Name);
        }
        var currentPage = browser.AcceptanceSnapshot.Page;
        // Record only public video identifiers from the expected origin. Unknown
        // routes, query strings and page content stay out of the report.
        var route = lastProbe is { TrustedOrigin: true } ? PublicVideoRoute(lastProbe.Path) : null;
        Uri.TryCreate(browser.CurrentDocumentSource, UriKind.Absolute, out var nativeSource);
        report.FailedPlaybackPhase = new(phase, afterGeneration, currentPage?.NavigationGeneration, browser.IsPageBridgeReady,
            probes, matchingVideoSamples, lastProbe is null ? null : IsRequestedPage(lastProbe, uri, currentPage),
            lastProbe?.HasVideo, lastProbe?.DocumentState, lastProbe?.Paused, lastProbe?.ReadyState, lastProbe?.CurrentTime,
            lastProbe?.ErrorCode, lastProbe?.PlayAttemptError, lastProbe?.TrustedOrigin, route, lastProbe?.PageNumber,
            lastProbe?.TrustedOrigin == true ? ClassifyPath(lastProbe.Path) : null,
            nativeSource?.GetLeftPart(UriPartial.Authority) == "https://www.bilibili.com" ? ClassifyPath(nativeSource.AbsolutePath) : null);
        report.PlaybackObserved |= playbackObserved;
        report.NavigationChecks.Add(new NavigationEvidence(phase, playbackObserved, false, browser.AcceptanceSnapshot.Page?.NavigationGeneration, browser.AcceptanceSnapshot.Page?.Cid,
            browser.AcceptanceSnapshot.Page?.Bvid, GetPageNumber(uri)));
        if (!playbackObserved) throw new AcceptanceFailure(phase + "_REAL_PLAYBACK_NOT_OBSERVED", blocked: true);
        throw new AcceptanceFailure(phase + "_PLAYBACK_OBSERVED_MEDIA_NOT_READY");
    }

    private static async Task WaitForHomeAsync(BrowserPage browser, AcceptanceReport report, Stopwatch clock, string phase)
    {
        var deadline = Deadline(clock, TimeSpan.FromSeconds(25));
        while (clock.Elapsed < deadline)
        {
            var snapshot = browser.AcceptanceSnapshot;
            if (browser.IsPageBridgeReady && snapshot.Page is not null &&
                Uri.TryCreate(snapshot.Page.PageUrl, UriKind.Absolute, out var page) && page.AbsolutePath == "/" &&
                snapshot.State != MediaDetectionState.Ready && !browser.IsMediaCardReady)
            {
                var playback = JsonSerializer.Deserialize<PlaybackEvidence>(await browser.ExecuteAcceptanceScriptAsync(PlaybackScript), JsonOptions);
                if (playback is { TrustedOrigin: true, Path: "/" })
                {
                    Record(report, clock, phase + "ClearedMedia", snapshot);
                    report.NavigationChecks.Add(new NavigationEvidence(phase, false, true, snapshot.Page.NavigationGeneration, snapshot.Page.Cid));
                    return;
                }
            }
            await Task.Delay(250);
        }
        throw new AcceptanceFailure(phase + "_HOME_MEDIA_DID_NOT_CLEAR");
    }

    private static TimeSpan Deadline(Stopwatch clock, TimeSpan duration) =>
        TimeSpan.FromTicks(Math.Min((clock.Elapsed + duration).Ticks, AcceptanceBudget.Ticks));

    private static Uri ValidateVideoUri(string input)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.Host.Equals("www.bilibili.com", StringComparison.OrdinalIgnoreCase) ||
            !System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath, @"^/video/(BV[0-9A-Za-z]+|av[0-9]+)/?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo))
            throw new AcceptanceFailure("ACCEPTANCE_REQUIRES_NORMAL_BILIBILI_VIDEO_URL", blocked: true);
        // Keep only the public multipart selector. Tracking/authentication queries never reach the report.
        return new UriBuilder(uri) { Query = "p=" + GetPageNumber(uri), Fragment = string.Empty }.Uri;
    }

    private static int GetPageNumber(Uri uri)
    {
        foreach (var component in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = component.Split('=', 2);
            if (pair[0] == "p" && pair.Length == 2 && int.TryParse(pair[1], out var value) && value > 0) return value;
        }
        return 1;
    }

    private static string? PublicVideoRoute(string path)
    {
        var match = System.Text.RegularExpressions.Regex.Match(path, @"^/video/(BV[0-9A-Za-z]{10}|av[0-9]{1,19})/?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string ClassifyPath(string path)
    {
        if (path == "/") return "home";
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Report known public route names and shapes without user-derived segments.
        return string.Join("/", segments.Take(5).Select(segment =>
            segment is "video" or "list" or "medialist" or "festival" or "blackboard" or "bangumi" or "play" or "index.html" or "watchlater" or "cheese"
                ? segment : PublicVideoRoute("/video/" + segment) is not null ? "video-id" : "other"));
    }

    private static bool IsRequestedPage(PlaybackEvidence evidence, Uri requested, PageIdentity? page)
    {
        if (!evidence.TrustedOrigin || evidence.PageNumber != GetPageNumber(requested)) return false;
        var actual = new UriBuilder(requested) { Path = evidence.Path, Query = "p=" + evidence.PageNumber }.Uri;
        if (BilibiliMediaIdentity.IsSamePage(actual, requested)) return true;
        var id = requested.AbsolutePath.TrimEnd('/').Split('/')[^1];
        // Bilibili can canonicalize an AV address to BV. Match its trusted current
        // page AID as well as the actual playback path, rather than rejecting the redirect.
        return id.StartsWith("av", StringComparison.OrdinalIgnoreCase) && long.TryParse(id[2..], out var aid) &&
            page?.Aid == aid && Uri.TryCreate(page.PageUrl, UriKind.Absolute, out var canonical) &&
            BilibiliMediaIdentity.IsSamePage(canonical, actual);
    }

    private static bool MatchesRequestedMedia(PageIdentity? page, MediaDescriptor media, Uri requested)
    {
        if (page is null || !Uri.TryCreate(page.PageUrl, UriKind.Absolute, out var pageUri) ||
            !pageUri.Host.Equals("www.bilibili.com", StringComparison.OrdinalIgnoreCase) ||
            GetPageNumber(pageUri) != GetPageNumber(requested) ||
            page.Cid is null || page.Cid != media.Cid) return false;
        var id = requested.AbsolutePath.TrimEnd('/').Split('/')[^1];
        return id.StartsWith("BV", StringComparison.OrdinalIgnoreCase)
            ? BilibiliMediaIdentity.IsSamePage(pageUri, requested) && SameBvid(id, media.Bvid) && SameBvid(page.Bvid, media.Bvid)
            : long.TryParse(id[2..], out var aid) && media.Aid == aid && page.Aid == aid;
    }

    private static bool SameBvid(string? left, string? right) =>
        left is not null && right is not null && left.Length >= 2 && right.Length >= 2 &&
        left.StartsWith("BV", StringComparison.OrdinalIgnoreCase) && right.StartsWith("BV", StringComparison.OrdinalIgnoreCase) &&
        left.AsSpan(2).SequenceEqual(right.AsSpan(2));

    private static DetectionEvidence SafeSnapshot(MediaDetectionSnapshot snapshot, bool cardReady) =>
        new(snapshot.State.ToString(), snapshot.Page?.NavigationGeneration, snapshot.Page?.Bvid, snapshot.Page?.Aid,
            snapshot.Page?.Cid, snapshot.Page is not null && Uri.TryCreate(snapshot.Page.PageUrl, UriKind.Absolute, out var pageUri) ? GetPageNumber(pageUri) : null, cardReady, snapshot.ErrorCode,
            snapshot.Diagnostics.TakeLast(30).Select(item => new DiagnosticEvidence(item.EventCode, item.State.ToString(), item.Timestamp)).ToArray());

    private static MediaEvidence SafeMedia(MediaDescriptor media) =>
        new(media.Bvid, media.Aid, media.Cid, media.Source.ToString(),
            media.Tracks.Count(track => track.Type == TrackType.Video),
            media.Tracks.Count(track => track.Type == TrackType.Audio), media.LegacySegments.Count,
            media.Tracks.Where(track => track.Type == TrackType.Video).Select(track => track.QualityId).Distinct().ToArray());

    private static void Record(AcceptanceReport report, Stopwatch clock, string phase, MediaDetectionSnapshot snapshot, bool cardReady = false) =>
        report.Events.Add(new AcceptanceEvent(clock.Elapsed.TotalMilliseconds, phase, snapshot.State.ToString(),
            snapshot.Page?.NavigationGeneration, snapshot.Page?.Bvid, snapshot.Page?.Cid, cardReady, snapshot.ErrorCode));

    private sealed class AcceptanceFailure(string code, bool blocked = false) : Exception(code)
    {
        public bool Blocked { get; } = blocked;
    }

    private sealed class AcceptanceReport
    {
        public int SchemaVersion { get; } = 1;
        public string Version { get; set; } = string.Empty;
        public string? BuildCommit { get; set; }
        public string BuildCommitSource { get; } = "WorkflowDeclared";
        public bool BaselineHarnessOverlay { get; set; }
        public bool FfmpegExplicitlyConfigured { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset CompletedAt { get; set; }
        public string? PagePath { get; set; }
        public int PageNumber { get; set; }
        public string Status { get; set; } = "failed";
        public string? ResultCode { get; set; }
        public bool PlaybackObserved { get; set; }
        public PlaybackEvidence? Playback { get; set; }
        public FailedPhaseEvidence? FailedPlaybackPhase { get; set; }
        public DetectionEvidence? FinalDetection { get; set; }
        public MediaEvidence? Media { get; set; }
        public MediaEvidence? InitialMedia { get; set; }
        public string SupplementalStatus { get; set; } = "not_requested";
        public string? SupplementalPagePath { get; set; }
        public MultipartEvidence? Multipart { get; set; }
        public List<AcceptanceEvent> Events { get; } = [];
        public List<NavigationEvidence> NavigationChecks { get; } = [];
        public List<double> UiProbeDelayOverrunsMs { get; } = [];
        public double? DetectionElapsedMs { get; set; }
        public double ElapsedMs { get; set; }
        public double AppCpuMs { get; set; }
        public long AppPeakWorkingSetBytes { get; set; }
        public long? OutputBytes { get; set; }
        public string? OutputSha256 { get; set; }
        public string? DownloadDirectoryRelative { get; set; }
        public string? CleanupCode { get; set; }
        public string? JsonField { get; set; }
    }

    private sealed record FailedPhaseEvidence(string Phase, long? AfterGeneration, long? Generation, bool BridgeReady,
        int VerificationProbes, int MatchingVideoSamples, bool? OnRequestedPage, bool? HasVideo, string? DocumentState,
        bool? Paused, int? ReadyState, double? CurrentTime, int? MediaErrorCode, string? PlayAttemptError,
        bool? TrustedOrigin, string? PublicVideoId, int? DocumentPageNumber, string? DocumentRoute, string? NativeRoute);
    private sealed record PlaybackEvidence(bool TrustedOrigin, string Path, int PageNumber, string DocumentState, bool HasVideo, bool Paused, int ReadyState, double CurrentTime, int? ErrorCode, string? PlayAttemptError);
    private sealed record DiagnosticEvidence(string EventCode, string State, DateTimeOffset Timestamp);
    private sealed record DetectionEvidence(string State, long? Generation, string? Bvid, long? Aid, long? Cid, int? PageNumber, bool CardReady, string? ErrorCode, DiagnosticEvidence[] Diagnostics);
    private sealed record MediaEvidence(string? Bvid, long? Aid, long? Cid, string Source, int VideoTracks, int AudioTracks, int LegacySegments, int?[] Qualities);
    private sealed record NavigationEvidence(string Phase, bool PlaybackObserved, bool Converged, long? Generation, long? Cid, string? Bvid = null, int? PageNumber = null);
    private sealed record MultipartEvidence(string? Bvid, long? Aid, long? Page1Cid, long? Page2Cid);
    private sealed record AcceptanceEvent(double ElapsedMs, string Phase, string State, long? Generation = null, string? Bvid = null, long? Cid = null, bool CardReady = false, string? ErrorCode = null);
}
