using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Web.WebView2.Core;
using NovaClip.App.Pages;
using NovaClip.Contracts;
using NovaClip.Core;
using static NovaClip.App.BrowserAcceptanceVideoRoute;
using static NovaClip.App.BrowserPublicVideoRoute;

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
          if (location.origin !== "https://www.bilibili.com") return null;
          const route = location.pathname.match(/^\/(?:(?:s|en|en-US|zh-CN|zh-TW|zh-Hans|zh-Hant)\/)?video\/([Bb][Vv][0-9A-Za-z]{10}|[Aa][Vv][0-9]{1,19})\/?$/);
          if (!route || Number(new URL(location.href).searchParams.get("p") || 1) !== 1) return null;
          const id = route[1], isBv = /^bv/i.test(id);
          const integerText = value => {
            if (typeof value !== "number" && typeof value !== "string") return null;
            const n = Number(value);
            return Number.isSafeInteger(n) && n > 0 ? String(n) : null;
          };
          const readVideo = data => {
            if (!data || typeof data.bvid !== "string" || !/^bv[0-9a-z]{10}$/i.test(data.bvid)) return null;
            const aid = integerText(data.aid ?? data.avid);
            if (!aid || (isBv ? data.bvid.slice(2) !== id.slice(2) : aid !== integerText(id.slice(2)))) return null;
            const pages = Array.isArray(data.pages) ? data.pages.slice(0, 1000) : [];
            const cid = p => integerText(pages.find(item => item && Number(item.page) === p)?.cid);
            const page1Cid = cid(1), page2Cid = cid(2);
            return page1Cid && page2Cid && page1Cid !== page2Cid ? { bvid: data.bvid, aid, page1Cid, page2Cid } : null;
          };
          const inspect = root => {
            const queue = [root], seen = new WeakSet();
            for (let index = 0; index < queue.length; index++) {
              const node = queue[index];
              if (!node || typeof node !== "object" || seen.has(node)) continue;
              seen.add(node);
              for (const key of ["videoData", "videoInfo", "arc"]) {
                const evidence = readVideo(node[key]);
                if (evidence) return evidence;
              }
              for (const key of Object.keys(node).slice(0, 32)) {
                if (queue.length < 128 && node[key] && typeof node[key] === "object") queue.push(node[key]);
              }
            }
            return null;
          };
          const live = inspect(window.__INITIAL_STATE__) || inspect(window.__NEXT_DATA__);
          if (live) return live;
          // Read page-authored JSON directly. Never use bridge messages, execute scripts or copy URLs.
          const scriptData = (script, raw) => {
            if (script.id === "__NEXT_DATA__") return JSON.parse(raw);
            const assignment = /(?:^|\s)window\.__INITIAL_STATE__\s*=\s*(?=\{)/.exec(raw);
            if (!assignment) return null;
            const start = assignment.index + assignment[0].length;
            let depth = 0, quoted = false;
            for (let i = start; i < raw.length; i++) {
              const ch = raw[i];
              if (quoted && ch === "\\") i++;
              else if (ch === '"') quoted = !quoted;
              else if (!quoted && ch === "{") depth++;
              else if (!quoted && ch === "}" && --depth === 0) return JSON.parse(raw.slice(start, i + 1));
            }
            return null;
          };
          let remaining = 1_500_000;
          for (let i = 0; i < Math.min(document.scripts.length, 24); i++) {
            const script = document.scripts[i];
            const raw = script.textContent || "";
            if (!raw || raw.length > remaining) continue;
            remaining -= raw.length;
            try {
              const evidence = inspect(scriptData(script, raw));
              if (evidence) return evidence;
            } catch (_) { /* A delayed JSON script may be incomplete. */ }
          }
          return null;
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
        CoreWebView2? tracedView = null;
        var mediaResponses = new Queue<(string AddressHash, int Status, bool RangeRequested)>();
        void OnMediaResponse(CoreWebView2 sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
        {
            if (!Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) ||
                !IsMediaPath(uri.AbsolutePath)) return;
            if (mediaResponses.Count == 128) mediaResponses.Dequeue();
            mediaResponses.Enqueue((HashAddress(uri), args.Response.StatusCode, args.Request.Headers.Contains("Range")));
        }
        IEnumerable<TransferCandidate> DescribeCandidates(MediaTrack? track)
        {
            foreach (var candidate in track?.Urls.Take(16) ?? [])
            {
                if (!Uri.TryCreate(candidate.Url, UriKind.Absolute, out var uri)) continue;
                var hash = HashAddress(uri);
                var seen = mediaResponses.LastOrDefault(response => response.AddressHash == hash);
                yield return new(track!.Type.ToString(), track.CodecId, track.QualityId, uri.Scheme == "https", uri.IsDefaultPort,
                    seen.Status == 0 ? null : seen.Status, seen.Status == 0 ? null : seen.RangeRequested);
            }
        }
        void OnNavigation(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (report.NativeNavigations.Count == 24) report.NativeNavigations.RemoveAt(0);
            report.NativeNavigations.Add(new(args.NavigationId, SafeRoute(sender.Source), SafeRoute(args.Uri),
                args.IsUserInitiated, args.IsRedirected, args.Cancel, args.NavigationKind.ToString()));
        }
        void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (report.NativeCompletions.Count == 24) report.NativeCompletions.RemoveAt(0);
            report.NativeCompletions.Add(new(args.NavigationId, args.IsSuccess, args.WebErrorStatus.ToString(), SafeRoute(sender.Source)));
        }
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

            tracedView = browser.AcceptanceWebView;
            if (tracedView is not null)
            {
                tracedView.NavigationStarting += OnNavigation;
                tracedView.NavigationCompleted += OnNavigationCompleted;
                tracedView.WebResourceResponseReceived += OnMediaResponse;
            }
            browser.NavigateAddress(uri.ToString());
            Record(report, clock, "AddressBarNavigation", browser.AcceptanceSnapshot);
            var readyMedia = await WaitForReadyPlaybackAsync(browser, uri, report, clock, "Initial", TimeSpan.FromSeconds(75));
            report.DetectionElapsedMs = clock.Elapsed.TotalMilliseconds;
            report.Media = SafeMedia(readyMedia);
            report.InitialMedia = report.Media;
            if (!AppServices.Ffmpeg.IsAvailable) throw new AcceptanceFailure("ACCEPTANCE_FFMPEG_UNAVAILABLE", blocked: true);

            var initialCid = readyMedia.Cid;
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
                var evidenceGeneration = browser.AcceptanceSnapshot.Page?.NavigationGeneration;
                MultipartEvidence? evidence = null;
                for (var attempt = 0; attempt < 4 && evidence is null; attempt++)
                {
                    if (attempt > 0) await Task.Delay(500);
                    if (browser.AcceptanceSnapshot.Page?.NavigationGeneration != evidenceGeneration) break;
                    evidence = JsonSerializer.Deserialize<MultipartEvidence>(await browser.ExecuteAcceptanceScriptAsync(MultipartEvidenceScript), MultipartJsonOptions);
                }
                if (browser.AcceptanceSnapshot.Page?.NavigationGeneration != evidenceGeneration ||
                    !MatchesRequestedMedia(browser.AcceptanceSnapshot.Page, secondVideo, firstPart) ||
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
                // Submit each subsequent address once WebView has started the previous
                // navigation, while it can still have in-flight document callbacks.
                await StartRapidNavigationAsync(browser, uri);
                await StartRapidNavigationAsync(browser, secondPart);
                browser.NavigateAddress(uri.ToString());
                readyMedia = await WaitForReadyPlaybackAsync(browser, uri, report, clock, "RapidReturnPrimary", TimeSpan.FromSeconds(35), generation);
                if (readyMedia.Cid != initialCid) throw new AcceptanceFailure("RAPID_RETURN_MEDIA_IDENTITY_MISMATCH");
                report.SupplementalStatus = "passed";
            }

            // FFprobe expectations must describe the actual card being enqueued,
            // including after an optional second-video/part switch.
            report.Media = SafeMedia(readyMedia);
            var selectedVideo = browser.GetSelectedVideoTrack(readyMedia);
            report.TransferCandidates = DescribeCandidates(selectedVideo)
                .Concat(DescribeCandidates(readyMedia.AudioTrack)).ToArray();
            report.BrowserObservedVideoTracks = readyMedia.Tracks.Where(track => track.Type == TrackType.Video)
                .SelectMany(DescribeCandidates).Where(candidate => candidate.BrowserStatus is 200 or 206)
                .Select(candidate => new VideoTrackEvidence(candidate.CodecId, candidate.QualityId))
                .Distinct().ToArray();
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
            if (task is not null)
                report.Download = new(task.State.ToString(), task.FailedDuring?.ToString(), task.DownloadedBytes, task.TotalBytes, task.ErrorCode);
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
            if (tracedView is not null)
            {
                tracedView.NavigationStarting -= OnNavigation;
                tracedView.NavigationCompleted -= OnNavigationCompleted;
                tracedView.WebResourceResponseReceived -= OnMediaResponse;
            }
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

    private static async Task StartRapidNavigationAsync(BrowserPage browser, Uri target)
    {
        var core = browser.AcceptanceWebView ?? throw new AcceptanceFailure("WEBVIEW_BRIDGE_NOT_READY", blocked: true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (!args.Cancel && Uri.TryCreate(args.Uri, UriKind.Absolute, out var actual) &&
                SameVideoPart(actual, target)) started.TrySetResult();
        }
        core.NavigationStarting += OnStarting;
        try
        {
            browser.NavigateAddress(target.AbsoluteUri);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            throw new AcceptanceFailure("RAPID_NAVIGATION_DID_NOT_START");
        }
        finally { core.NavigationStarting -= OnStarting; }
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
                    playback is { HasVideo: true } && MatchesDocument(uri, playback.TrustedOrigin, playback.Path, playback.PageNumber, browser.CurrentDocumentSource, snapshot.Page))
                {
                    matchingVideoSamples++;
                    report.Playback = playback;
                    if (!playback.Paused)
                    {
                        currentSample = (probeGeneration, playback.CurrentTime);
                        var advancing = previousSample is { } previous && previous.Generation == probeGeneration &&
                            playback.CurrentTime > previous.Time + 0.2;
                        playbackObserved |= advancing;
                        if (advancing && !browser.IsNavigationLoading && playback.DocumentState == "complete" &&
                            snapshot.State == MediaDetectionState.Ready && snapshot.Media is MediaDescriptor media &&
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
            probes, matchingVideoSamples, lastProbe is null ? null : MatchesDocument(uri, lastProbe.TrustedOrigin, lastProbe.Path, lastProbe.PageNumber, browser.CurrentDocumentSource, currentPage),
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
            if (browser.IsPageBridgeReady && !browser.IsNavigationLoading &&
                snapshot.Page is { Cid: null, Aid: null, Bvid: null, EpisodeId: null } page &&
                snapshot.Media is null && snapshot.State != MediaDetectionState.Ready && !browser.IsMediaCardReady)
            {
                var playback = JsonSerializer.Deserialize<PlaybackEvidence>(await browser.ExecuteAcceptanceScriptAsync(InspectPlaybackScript), JsonOptions);
                if (playback is { TrustedOrigin: true } && MatchesHome(playback.Path, browser.CurrentDocumentSource, page) &&
                    browser.AcceptanceSnapshot == snapshot && !browser.IsMediaCardReady)
                {
                    Record(report, clock, phase + "ClearedMedia", snapshot);
                    report.NavigationChecks.Add(new NavigationEvidence(phase, false, true, snapshot.Page.NavigationGeneration, snapshot.Page.Cid));
                    return;
                }
            }
            await Task.Delay(250);
        }
        if (Uri.TryCreate(browser.CurrentDocumentSource, UriKind.Absolute, out var current) && IsTrustedVideoOrigin(current))
            report.FailedHomeRoute = ClassifyPath(current.AbsolutePath);
        throw new AcceptanceFailure(phase + "_HOME_MEDIA_DID_NOT_CLEAR");
    }

    private static TimeSpan Deadline(Stopwatch clock, TimeSpan duration) =>
        TimeSpan.FromTicks(Math.Min((clock.Elapsed + duration).Ticks, AcceptanceBudget.Ticks));

    private static Uri ValidateVideoUri(string input)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || !IsTrustedVideoOrigin(uri) ||
            PublicVideoRoute(uri.AbsolutePath) is null)
            throw new AcceptanceFailure("ACCEPTANCE_REQUIRES_NORMAL_BILIBILI_VIDEO_URL", blocked: true);
        // Keep only the public multipart selector. Tracking/authentication queries never reach the report.
        return new UriBuilder(uri) { Query = "p=" + GetPageNumber(uri), Fragment = string.Empty }.Uri;
    }

    private static bool IsMediaPath(string path) =>
        path.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".flv", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase);

    private static string HashAddress(Uri uri) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(uri.AbsoluteUri)));

    private static ObservedRoute? SafeRoute(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsTrustedVideoOrigin(uri)
            ? new(ClassifyPath(uri.AbsolutePath), PublicVideoRoute(uri.AbsolutePath), GetPageNumber(uri)) : null;

    private static string ClassifyPath(string path)
    {
        if (path == "/") return "home";
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Report short public route prefixes only when they lead to a video ID.
        // Keep arbitrary paths, tracking parameters and query values out of reports.
        if (segments.Length == 3 && segments[1] == "video" && PublicVideoRoute("/video/" + segments[2]) is not null &&
            System.Text.RegularExpressions.Regex.IsMatch(segments[0], "^[a-zA-Z]{1,8}(-[a-zA-Z]{2,4})?$"))
            return segments[0] + "/video/video-id";
        return string.Join("/", segments.Take(5).Select(segment =>
            segment is "s" or "en" or "en-US" or "zh-CN" or "zh-TW" or "zh-Hans" or "zh-Hant" or "video" or "list" or "medialist" or "festival" or "blackboard" or "bangumi" or "play" or "index.html" or "watchlater" or "cheese"
                ? segment : PublicVideoRoute("/video/" + segment) is not null ? "video-id" : "other"));
    }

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
        public string? FailedHomeRoute { get; set; }
        public DetectionEvidence? FinalDetection { get; set; }
        public MediaEvidence? Media { get; set; }
        public MediaEvidence? InitialMedia { get; set; }
        public string SupplementalStatus { get; set; } = "not_requested";
        public string? SupplementalPagePath { get; set; }
        public MultipartEvidence? Multipart { get; set; }
        public List<NativeNavigation> NativeNavigations { get; } = [];
        public List<NativeCompletion> NativeCompletions { get; } = [];
        public List<AcceptanceEvent> Events { get; } = [];
        public List<NavigationEvidence> NavigationChecks { get; } = [];
        public List<double> UiProbeDelayOverrunsMs { get; } = [];
        public double? DetectionElapsedMs { get; set; }
        public double ElapsedMs { get; set; }
        public double AppCpuMs { get; set; }
        public long AppPeakWorkingSetBytes { get; set; }
        public TransferCandidate[]? TransferCandidates { get; set; }
        public VideoTrackEvidence[]? BrowserObservedVideoTracks { get; set; }
        public DownloadEvidence? Download { get; set; }
        public long? OutputBytes { get; set; }
        public string? OutputSha256 { get; set; }
        public string? DownloadDirectoryRelative { get; set; }
        public string? CleanupCode { get; set; }
        public string? JsonField { get; set; }
    }

    private sealed record TransferCandidate(string TrackType, int? CodecId, int? QualityId, bool Https, bool DefaultPort, int? BrowserStatus, bool? BrowserRequestedRange);
    private sealed record VideoTrackEvidence(int? CodecId, int? QualityId);
    private sealed record DownloadEvidence(string State, string? FailedDuring, long DownloadedBytes, long? TotalBytes, string? ErrorCode);
    private sealed record ObservedRoute(string Kind, string? VideoId, int Page);
    private sealed record NativeNavigation(ulong Id, ObservedRoute? SourceRoute, ObservedRoute? TargetRoute, bool UserInitiated, bool Redirected, bool Cancelled, string Kind);
    private sealed record NativeCompletion(ulong Id, bool Succeeded, string Status, ObservedRoute? Source);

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
