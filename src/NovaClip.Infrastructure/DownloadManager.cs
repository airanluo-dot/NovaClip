using System.Collections.Concurrent;
using System.Text.Json;
using NovaClip.Core;

namespace NovaClip.Infrastructure;

public sealed class DownloadManager : IDownloadManager, IDisposable, IAsyncDisposable
{
    private const int MaxManifestCharacters = 2_000_000;
    private readonly IDownloadEngine _engine;
    private readonly IFfmpegService? _ffmpeg;
    private readonly IDownloadTaskRepository? _repository;
    private readonly IHistoryRepository? _history;
    private readonly IDurableObligationStore? _obligations;
    private readonly IOutputReservationService _reservations;
    private readonly bool _ownsReservations;
    private readonly DownloadPersistenceWorker? _persistence;
    private readonly SemaphoreSlim _slots;
    private readonly object _slotsGate = new();
    private readonly object _admissionGate = new();
    private readonly ConcurrentDictionary<Guid, DownloadWork> _work = new();
    private TaskCompletionSource? _admissionsDrained;
    private Task? _disposalTask;
    private int _activeAdmissions;
    private int _maxConcurrentTasks;
    private int _slotDeficit;
    private int _accepting = 1;
    private int _disposed;

    public DownloadManager(
        IDownloadEngine engine,
        IFfmpegService? ffmpeg = null,
        IDownloadTaskRepository? repository = null,
        IHistoryRepository? history = null,
        int maxConcurrentTasks = 2,
        IOutputReservationService? reservations = null,
        IDurableObligationStore? obligations = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _ffmpeg = ffmpeg;
        _repository = repository;
        _history = history;
        _obligations = obligations;
        _reservations = reservations ?? new OutputReservationService();
        _ownsReservations = reservations is null;
        _persistence = repository is null ? null : new DownloadPersistenceWorker(repository);
        _maxConcurrentTasks = Math.Clamp(maxConcurrentTasks, 1, 3);
        _slots = new SemaphoreSlim(_maxConcurrentTasks, 3);
    }

    public event EventHandler<DownloadTaskSnapshot>? TaskChanged;

    public bool IsAcceptingWork => Volatile.Read(ref _accepting) == 1;

    public async Task<Guid> EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        ValidateRequest(request);
        if (request.VideoTrack is null &&
            request.AudioTrack is not null &&
            string.Equals(Path.GetExtension(request.OutputFileName), ".mp4", StringComparison.OrdinalIgnoreCase))
        {
            request = request with { OutputFileName = Path.ChangeExtension(request.OutputFileName, ".m4a") };
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var admission = BeginAdmission();
        if (RequiresFfmpeg(request) &&
            (_ffmpeg is null || !await _ffmpeg.CheckAvailabilityAsync(cancellationToken).ConfigureAwait(false)))
            throw new FfmpegUnavailableException();

        var reservation = await _reservations.ReserveAsync(request.TaskId, request.OutputDirectory, request.OutputFileName, cancellationToken).ConfigureAwait(false);
        var added = false;
        string? newManifest = null;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var snapshot = new DownloadTaskSnapshot
            {
                Id = request.TaskId,
                PageUrl = request.Media.PageUrl,
                Title = request.Media.Title,
                State = DownloadTaskState.Queued,
                OperationState = DurableOperationState.Preparing,
                CreatedAt = now,
                UpdatedAt = now,
                OutputPath = reservation.OutputPath,
                SelectedQualityId = request.VideoTrack?.QualityId,
                SelectedCodec = request.VideoTrack?.Codec,
                TotalBytes = GetTotalBytes(request)
            };
            var work = new DownloadWork(request, snapshot, reservation);
            if (!_work.TryAdd(request.TaskId, work)) throw new InvalidOperationException("A task with this ID already exists.");
            added = true;
            if (_repository is not null)
            {
                var taskRoot = HttpRangeDownloader.GetTaskRoot(request.OutputDirectory, request.TaskId);
                Directory.CreateDirectory(taskRoot);
                var manifestPath = Path.Combine(taskRoot, "task.json");
                if (!File.Exists(manifestPath)) newManifest = manifestPath;
                await HttpRangeDownloader.WriteTaskManifestAsync(request, taskRoot, cancellationToken).ConfigureAwait(false);
            }
            await PersistCriticalAsync(snapshot, retryOnFailure: false).ConfigureAwait(false);
            Publish(snapshot);
            StartRun(work);
            return request.TaskId;
        }
        catch
        {
            if (newManifest is not null) TryDeleteFile(newManifest);
            if (added) _work.TryRemove(request.TaskId, out _);
            await _reservations.ReleaseAsync(reservation, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task PauseAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var admission = TryBeginAdmission();
        if (admission is null) return;
        if (!_work.TryGetValue(taskId, out var work)) return;

        DownloadRun? run;
        Task? runTask;
        lock (work.Gate)
        {
            if (work.Snapshot.State is DownloadTaskState.Completed or DownloadTaskState.Cancelled or DownloadTaskState.Paused or DownloadTaskState.Failed) return;
            work.PauseRequested = true;
            run = work.CurrentRun;
            runTask = work.RunTask;
        }

        if (run is not null) await run.RequestStopAsync().ConfigureAwait(false);
        if (runTask is not null) await ObserveTaskAsync(runTask).ConfigureAwait(false);
    }

    public async Task ResumeAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var admission = BeginAdmission();
        if (!_work.TryGetValue(taskId, out var work)) return;

        Task? previousRun;
        lock (work.Gate)
        {
            if (work.Snapshot.State is not (DownloadTaskState.Paused or DownloadTaskState.Failed)) return;
            previousRun = work.RunTask;
        }

        if (previousRun is not null) await ObserveTaskAsync(previousRun).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        StartRun(work, retrying: true);
    }

    public async Task CancelAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var admission = TryBeginAdmission();
        if (admission is null) return;
        if (!_work.TryGetValue(taskId, out var work)) return;

        DownloadRun? run;
        Task? runTask;
        DownloadTaskSnapshot? cancelled = null;
        lock (work.Gate)
        {
            if (work.Snapshot.State is DownloadTaskState.Completed or DownloadTaskState.Cancelled) return;
            work.CancelRequested = true;
            work.PauseRequested = false;
            if (work.Snapshot.State is DownloadTaskState.Paused or DownloadTaskState.Failed)
            {
                work.Snapshot = work.Snapshot with { State = DownloadTaskState.Cancelled, UpdatedAt = NextUpdate(work.Snapshot) };
                cancelled = work.Snapshot;
                run = null;
                runTask = null;
            }
            else
            {
                run = work.CurrentRun;
                runTask = work.RunTask;
            }
        }

        if (cancelled is not null)
        {
            Publish(cancelled);
            try { await PersistCriticalAsync(cancelled).ConfigureAwait(false); }
            finally { await CleanupCancelledAsync(work).ConfigureAwait(false); }
            return;
        }

        if (run is not null) await run.RequestStopAsync().ConfigureAwait(false);
        if (runTask is not null) await ObserveTaskAsync(runTask).ConfigureAwait(false);
    }

    public IReadOnlyList<DownloadTaskSnapshot> GetTasks() =>
        _work.Values.Select(work => work.GetSnapshot()).OrderByDescending(snapshot => snapshot.UpdatedAt).ToArray();

    public void SetMaxConcurrentTasks(int maxConcurrentTasks)
    {
        using var admission = TryBeginAdmission();
        if (admission is null) return;
        var requested = Math.Clamp(maxConcurrentTasks, 1, 3);
        lock (_slotsGate)
        {
            var current = _maxConcurrentTasks;
            if (requested == current) return;
            _maxConcurrentTasks = requested;
            if (requested > current)
            {
                var increase = requested - current;
                var absorbed = Math.Min(increase, _slotDeficit);
                _slotDeficit -= absorbed;
                if (increase > absorbed) _slots.Release(increase - absorbed);
            }
            else
            {
                var decrease = current - requested;
                for (var index = 0; index < decrease; index++)
                {
                    if (!_slots.Wait(0)) _slotDeficit++;
                }
            }
        }
    }

    public async Task RestoreAsync(CancellationToken cancellationToken = default)
    {
        if (_repository is null) return;
        using var admission = TryBeginAdmission();
        if (admission is null) return;
        await ReplayObligationsAsync(cancellationToken).ConfigureAwait(false);
        var snapshots = await _repository.GetAllAsync(cancellationToken).ConfigureAwait(false);
        foreach (var snapshot in snapshots.Where(item => item.State is not (DownloadTaskState.Completed or DownloadTaskState.Cancelled)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_work.ContainsKey(snapshot.Id)) continue;
            var request = await TryRestoreRequestAsync(snapshot, cancellationToken).ConfigureAwait(false);
            if (snapshot.OperationState is DurableOperationState.Committed or DurableOperationState.CleanupPending)
            {
                var completed = snapshot with
                {
                    State = DownloadTaskState.Completed, OperationState = DurableOperationState.Committed, UpdatedAt = NextUpdate(snapshot)
                };
                if (request?.DeleteTemporaryFilesAfterMerge == true &&
                    !await CleanupTaskRootAsync(request, DurableObligationKind.TemporaryCleanup).ConfigureAwait(false))
                {
                    completed = completed with { OperationState = DurableOperationState.CleanupPending };
                }
                await RecordHistoryAsync(completed).ConfigureAwait(false);
                await PersistCriticalAsync(completed).ConfigureAwait(false);
                continue;
            }
            if (request is null) continue;

            var fileName = request.OutputFileName;
            var directory = Path.GetDirectoryName(snapshot.OutputPath);
            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName)) continue;
            OutputReservation reservation;
            try
            {
                reservation = await _reservations.ReserveAsync(snapshot.Id, directory, fileName, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // An unavailable previous output must not prevent the application or other tasks
                // from opening. Keep its persisted snapshot intact for recovery on a later launch.
                StartupDiagnosticsAdapter.Warning("A persisted download output could not be reserved.", exception);
                continue;
            }

            var shouldResume = snapshot.State is not (DownloadTaskState.Paused or DownloadTaskState.Failed);
            var restored = snapshot with
            {
                State = shouldResume ? DownloadTaskState.Queued : snapshot.State,
                OutputPath = reservation.OutputPath,
                UpdatedAt = NextUpdate(snapshot),
                FailedDuring = shouldResume ? null : snapshot.FailedDuring,
                ErrorCode = shouldResume ? null : snapshot.ErrorCode,
                ErrorMessage = shouldResume ? null : snapshot.ErrorMessage
            };
            var work = new DownloadWork(request, restored, reservation);
            if (!_work.TryAdd(snapshot.Id, work))
            {
                await _reservations.ReleaseAsync(reservation, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            try
            {
                await PersistCriticalAsync(restored, retryOnFailure: false).ConfigureAwait(false);
                Publish(restored);
                if (shouldResume) StartRun(work);
            }
            catch
            {
                _work.TryRemove(snapshot.Id, out _);
                await _reservations.ReleaseAsync(reservation, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
    }

    public async Task ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        Task admissions;
        lock (_admissionGate)
        {
            Volatile.Write(ref _accepting, 0);
            admissions = _activeAdmissions == 0
                ? Task.CompletedTask
                : (_admissionsDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        // Stop existing transfers before waiting for reservations/persistence that
        // may still be admitting a task. Every phase shares the same grace period.
        var runs = CaptureRunsToStop();
        await WaitWithinBudgetAsync(Task.WhenAll(runs.Select(run => run.RequestStopAsync()))).ConfigureAwait(false);
        await WaitWithinBudgetAsync(admissions).ConfigureAwait(false);
        runs.AddRange(CaptureRunsToStop());
        await WaitWithinBudgetAsync(Task.WhenAll(runs.Select(run => run.RequestStopAsync()))).ConfigureAwait(false);
        await WaitWithinBudgetAsync(Task.WhenAll(runs.Distinct().Select(run => ObserveTaskAsync(run.Task)))).ConfigureAwait(false);
        if (_persistence is not null)
            await _persistence.DrainAsync(Remaining(), cancellationToken).ConfigureAwait(false);

        TimeSpan Remaining()
        {
            var remaining = timeout - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("Download shutdown exceeded its grace period.");
            return remaining;
        }

        async Task WaitWithinBudgetAsync(Task task)
        {
            if (task.IsCompleted) await task.ConfigureAwait(false);
            else await task.WaitAsync(Remaining(), cancellationToken).ConfigureAwait(false);
        }
    }

    private List<DownloadRun> CaptureRunsToStop()
    {
        var runs = new List<DownloadRun>();
        foreach (var work in _work.Values)
        {
            lock (work.Gate)
            {
                if (work.CurrentRun is not { } run) continue;
                work.PauseRequested = true;
                runs.Add(run);
            }
        }
        return runs;
    }

    private void StartRun(DownloadWork work, bool retrying = false)
    {
        var start = new TaskCompletionSource();
        lock (work.Gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (work.CurrentRun is not null) return;
            if (retrying)
            {
                if (work.Snapshot.State is not (DownloadTaskState.Paused or DownloadTaskState.Failed)) return;
                work.PauseRequested = false;
                work.CancelRequested = false;
            }
            var runId = ++work.RunId;
            var run = new DownloadRun(runId);
            work.Snapshot = work.Snapshot with
            {
                RunId = runId, State = DownloadTaskState.Queued, UpdatedAt = NextUpdate(work.Snapshot),
                FailedDuring = null, ErrorCode = null, ErrorMessage = null
            };
            work.CurrentRun = run;
            if (work.PauseRequested || work.CancelRequested) _ = run.RequestStopAsync();
            run.Task = RunAsync(work, run, start.Task, retrying);
            work.RunTask = run.Task;
        }
        // Handlers may immediately pause or retry from the first notification.
        // Make the run awaitable before invoking them and release the work lock first.
        start.SetResult();
    }

    private Admission BeginAdmission() => TryBeginAdmission() ??
        throw new InvalidOperationException("The application is shutting down and no new downloads are accepted.");

    private Admission? TryBeginAdmission()
    {
        lock (_admissionGate)
        {
            if (!IsAcceptingWork) return null;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _activeAdmissions++;
            return new Admission(this);
        }
    }

    private void EndAdmission()
    {
        lock (_admissionGate)
        {
            if (--_activeAdmissions == 0) _admissionsDrained?.TrySetResult();
        }
    }

    private async Task RunAsync(DownloadWork work, DownloadRun run, Task start, bool retrying)
    {
        await start.ConfigureAwait(false);
        var slotAcquired = false;
        try
        {
            if (retrying && !await SetStateAsync(work, DownloadTaskState.Queued, run.RunId).ConfigureAwait(false)) return;
            await _slots.WaitAsync(run.StopSource.Token).ConfigureAwait(false);
            slotAcquired = true;
            if (!await SetStateAsync(work, DownloadTaskState.Resolving, run.RunId).ConfigureAwait(false)) return;

            var progress = new InlineProgress<DownloadProgress>(value =>
            {
                DownloadTaskSnapshot? snapshot = null;
                lock (work.Gate)
                {
                    if (work.CurrentRun?.RunId != run.RunId) return;
                    work.Snapshot = work.Snapshot with
                    {
                        DownloadedBytes = Math.Max(0, value.DownloadedBytes),
                        TotalBytes = value.TotalBytes ?? work.Snapshot.TotalBytes,
                        UpdatedAt = NextUpdate(work.Snapshot)
                    };
                    snapshot = work.Snapshot;
                }
                _persistence?.EnqueueProgress(snapshot);
                Publish(snapshot);
            });

            var downloadState = work.Request.FileTrack is not null ? DownloadTaskState.DownloadingFile : IsLegacyRequest(work.Request)
                ? DownloadTaskState.DownloadingSegments
                : work.Request.VideoTrack is not null
                    ? DownloadTaskState.DownloadingVideo
                    : DownloadTaskState.DownloadingAudio;
            if (!await SetStateAsync(work, downloadState, run.RunId).ConfigureAwait(false)) return;

            await _engine.DownloadAsync(work.Request, progress, run.StopSource.Token).ConfigureAwait(false);
            var taskRoot = HttpRangeDownloader.GetTaskRoot(work.Request.OutputDirectory, work.Request.TaskId);
            var requiresDashMerge = work.Request.MergeAfterDownload &&
                work.Request.VideoTrack is not null &&
                work.Request.AudioTrack is not null;
            var requiresSegmentMerge = IsLegacyRequest(work.Request);
            var requiresMerge = requiresDashMerge || requiresSegmentMerge;

            if (!requiresMerge && !await SetStateAsync(work, DownloadTaskState.Finalizing, run.RunId).ConfigureAwait(false)) return;

            if (requiresMerge)
            {
                if (_ffmpeg is null) throw new FfmpegUnavailableException();
                if (!await SetStateAsync(work, DownloadTaskState.Merging, run.RunId).ConfigureAwait(false)) return;
                var staging = Path.Combine(taskRoot, "final-output.tmp");
                TryDeleteFile(staging);
                var result = requiresSegmentMerge
                    ? await _ffmpeg.ConcatenateAsync(
                        work.Request.Media.LegacySegments.OrderBy(segment => segment.Index)
                            .Select(segment => Path.Combine(taskRoot, $"segment-{segment.Index:D4}.part")).ToArray(),
                        staging,
                        run.StopSource.Token).ConfigureAwait(false)
                    : await _ffmpeg.MergeAsync(
                        Path.Combine(taskRoot, "video.m4s.part"),
                        Path.Combine(taskRoot, "audio.m4s.part"),
                        staging,
                        null,
                        run.StopSource.Token).ConfigureAwait(false);
                if (!result.Success) throw new FfmpegMergeException();
                ValidateStagingFile(staging);
                if (!await SetStateAsync(work, DownloadTaskState.Finalizing, run.RunId).ConfigureAwait(false)) return;
                await CommitPrimaryAsync(work, staging, run.StopSource.Token).ConfigureAwait(false);
            }
            else if (work.Request.VideoTrack is not null && work.Request.AudioTrack is not null && !work.Request.MergeAfterDownload)
            {
                var videoStaging = Path.Combine(taskRoot, "video.m4s.part");
                var audioStaging = Path.Combine(taskRoot, "audio.m4s.part");
                ValidateStagingFile(videoStaging);
                ValidateStagingFile(audioStaging);
                var audioName = Path.GetFileNameWithoutExtension(work.GetSnapshot().OutputPath) + "-audio.m4a";
                var audioReservation = await _reservations.ReserveAsync(work.Request.TaskId, work.Request.OutputDirectory, audioName, run.StopSource.Token).ConfigureAwait(false);
                OutputReservation? committedAudio = null;
                try
                {
                    committedAudio = await _reservations.CommitAsync(audioReservation, audioStaging, run.StopSource.Token).ConfigureAwait(false);
                    await CommitPrimaryAsync(work, videoStaging, run.StopSource.Token).ConfigureAwait(false);
                }
                catch
                {
                    if (committedAudio is null)
                        await _reservations.ReleaseAsync(audioReservation, CancellationToken.None).ConfigureAwait(false);
                    else if (work.GetSnapshot().OperationState != DurableOperationState.Committed)
                        File.Move(committedAudio.OutputPath, audioStaging, overwrite: false);
                    throw;
                }
            }
            else
            {
                var track = work.Request.FileTrack ?? work.Request.VideoTrack ?? work.Request.AudioTrack;
                if (track is null) throw new InvalidOperationException("The download request has no finalizable track.");
                var partName = track.Type == TrackType.File ? "file.part" : track.Type == TrackType.Video ? "video.m4s.part" : "audio.m4s.part";
                var staging = Path.Combine(taskRoot, partName);
                ValidateStagingFile(staging, track.Type == TrackType.File);
                await CommitPrimaryAsync(work, staging, run.StopSource.Token).ConfigureAwait(false);
            }

            if (work.Request.DeleteTemporaryFilesAfterMerge)
            {
                var cleanupCompleted = await CleanupTaskRootAsync(work.Request, DurableObligationKind.TemporaryCleanup).ConfigureAwait(false);
                if (!cleanupCompleted)
                {
                    await SetOperationStateAsync(work, DurableOperationState.CleanupPending, run.RunId).ConfigureAwait(false);
                }
            }

            await SetStateAsync(work, DownloadTaskState.Completed, run.RunId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (work.IsCancelRequested)
        {
            await CompleteCancellationAsync(work, run.RunId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (work.IsPauseRequested)
        {
            await SetStateIfCurrentAsync(work, DownloadTaskState.Paused, run.RunId).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var committed = false;
            DownloadTaskSnapshot? failed = null;
            lock (work.Gate)
            {
                if (work.CurrentRun?.RunId == run.RunId)
                {
                    committed = work.Snapshot.OperationState is DurableOperationState.Committed or DurableOperationState.CleanupPending;
                    if (!committed)
                    {
                        work.Snapshot = work.Snapshot with
                        {
                            FailedDuring = HttpRangeDownloader.GetFailureStage(exception, work.Snapshot.State),
                            ErrorCode = DownloadFailureClassifier.GetCode(exception),
                            ErrorMessage = null,
                            UpdatedAt = NextUpdate(work.Snapshot)
                        };
                        failed = work.Snapshot;
                    }
                }
            }
            if (committed)
            {
                StartupDiagnosticsAdapter.Warning($"Download {work.Request.TaskId:D} hit a post-commit failure; preserving the committed output.", exception);
                if (work.GetSnapshot().State == DownloadTaskState.Merging)
                {
                    await SetStateIfCurrentAsync(work, DownloadTaskState.Finalizing, run.RunId).ConfigureAwait(false);
                }
                if (work.GetSnapshot().State != DownloadTaskState.Completed)
                {
                    await SetStateIfCurrentAsync(work, DownloadTaskState.Completed, run.RunId).ConfigureAwait(false);
                }
            }
            else if (failed is not null)
            {
                await SetStateIfCurrentAsync(work, DownloadTaskState.Failed, run.RunId).ConfigureAwait(false);
                System.Diagnostics.Debug.WriteLine($"Download {work.Request.TaskId:D} failed during {failed.FailedDuring} ({failed.ErrorCode}).");
            }
        }
        finally
        {
            if (slotAcquired) ReleaseSlot();
            lock (work.Gate)
            {
                if (work.CurrentRun?.RunId == run.RunId) work.CurrentRun = null;
            }
            run.Dispose();
        }
    }

    private async Task CommitPrimaryAsync(DownloadWork work, string stagingPath, CancellationToken cancellationToken)
    {
        ValidateStagingFile(stagingPath, work.Request.FileTrack is not null);
        OutputReservation reservation;
        lock (work.Gate) reservation = work.Reservation;
        var committed = await _reservations.CommitAsync(reservation, stagingPath, cancellationToken).ConfigureAwait(false);
        DownloadTaskSnapshot snapshot;
        lock (work.Gate)
        {
            work.Reservation = committed;
            work.Snapshot = work.Snapshot with { OutputPath = committed.OutputPath, OperationState = DurableOperationState.Committed, UpdatedAt = NextUpdate(work.Snapshot) };
            snapshot = work.Snapshot;
        }
        Publish(snapshot);
        await PersistCriticalAsync(snapshot).ConfigureAwait(false);
    }

    private async Task CompleteCancellationAsync(DownloadWork work, long runId)
    {
        await SetStateIfCurrentAsync(work, DownloadTaskState.Cancelled, runId).ConfigureAwait(false);
        if (work.GetSnapshot().State == DownloadTaskState.Cancelled)
            await CleanupCancelledAsync(work).ConfigureAwait(false);
    }

    private async Task<bool> SetStateIfCurrentAsync(DownloadWork work, DownloadTaskState state, long runId)
    {
        try { return await SetStateAsync(work, state, runId).ConfigureAwait(false); }
        catch (Exception exception)
        {
            StartupDiagnosticsAdapter.Error($"Task {work.Request.TaskId:D} state transition failed.", exception);
            return false;
        }
    }

    private async Task<bool> SetStateAsync(DownloadWork work, DownloadTaskState state, long? expectedRunId = null)
    {
        DownloadTaskSnapshot snapshot;
        lock (work.Gate)
        {
            if (expectedRunId is long runId && work.CurrentRun?.RunId != runId) return false;
            var current = work.Snapshot.State;
            if (!DownloadTaskStateMachine.CanTransition(current, state))
            {
                if (current == state) return true;
                throw new InvalidOperationException($"Cannot transition task {work.Snapshot.Id} from {current} to {state}.");
            }

            var operationState = state switch
            {
                DownloadTaskState.Queued or DownloadTaskState.Resolving => DurableOperationState.Preparing,
                DownloadTaskState.DownloadingVideo or DownloadTaskState.DownloadingAudio or DownloadTaskState.DownloadingSegments or DownloadTaskState.DownloadingFile => DurableOperationState.Downloading,
                DownloadTaskState.Merging or DownloadTaskState.Finalizing =>
                    work.Snapshot.OperationState is DurableOperationState.Committed or DurableOperationState.CleanupPending
                        ? work.Snapshot.OperationState
                        : DurableOperationState.Finalizing,
                DownloadTaskState.Completed when work.Snapshot.OperationState != DurableOperationState.CleanupPending => DurableOperationState.Committed,
                DownloadTaskState.Failed => DurableOperationState.Failed,
                _ => work.Snapshot.OperationState
            };
            work.Snapshot = work.Snapshot with
            {
                State = state,
                OperationState = operationState,
                UpdatedAt = NextUpdate(work.Snapshot)
            };
            snapshot = work.Snapshot;
        }
        // A restart can replay a finalizing task if interrupted during the history write.
        if (state == DownloadTaskState.Completed) await RecordHistoryAsync(snapshot).ConfigureAwait(false);
        Publish(snapshot);
        await PersistCriticalAsync(snapshot).ConfigureAwait(false);
        return true;
    }

    private async Task SetOperationStateAsync(DownloadWork work, DurableOperationState operationState, long runId)
    {
        DownloadTaskSnapshot snapshot;
        lock (work.Gate)
        {
            if (work.CurrentRun?.RunId != runId) return;
            work.Snapshot = work.Snapshot with
            {
                OperationState = operationState,
                UpdatedAt = NextUpdate(work.Snapshot)
            };
            snapshot = work.Snapshot;
        }

        Publish(snapshot);
        await PersistCriticalAsync(snapshot).ConfigureAwait(false);
    }

    private void Publish(DownloadTaskSnapshot snapshot)
    {
        try { TaskChanged?.Invoke(this, snapshot); }
        catch (Exception exception) { StartupDiagnosticsAdapter.Warning("Download task notification failed.", exception); }
    }

    private static DateTimeOffset NextUpdate(DownloadTaskSnapshot snapshot)
    {
        var now = DateTimeOffset.UtcNow;
        if (now > snapshot.UpdatedAt) return now;
        var previous = snapshot.UpdatedAt.ToUniversalTime();
        return previous == DateTimeOffset.MaxValue ? previous : previous.AddTicks(1);
    }

    private async Task PersistCriticalAsync(DownloadTaskSnapshot snapshot, bool retryOnFailure = true)
    {
        if (_persistence is null) return;
        try { await _persistence.EnqueueCriticalAsync(snapshot, CancellationToken.None).ConfigureAwait(false); }
        catch when (retryOnFailure)
        {
            _persistence.EnqueueProgress(snapshot);
            throw;
        }
    }

    private async Task CleanupCancelledAsync(DownloadWork work)
    {
        try { await _reservations.ReleaseAsync(work.Reservation).ConfigureAwait(false); }
        finally { await CleanupTaskRootAsync(work.Request, DurableObligationKind.TemporaryCleanup).ConfigureAwait(false); }
    }

    private async Task<bool> CleanupTaskRootAsync(DownloadRequest request, DurableObligationKind kind)
    {
        var root = HttpRangeDownloader.GetTaskRoot(request.OutputDirectory, request.TaskId);
        if (!IsSafeTaskRoot(root)) return false;
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await EnqueueObligationAsync(kind, root, exception.Message).ConfigureAwait(false);
            return false;
        }
    }

    private async Task ReplayObligationsAsync(CancellationToken cancellationToken)
    {
        if (_obligations is null) return;
        const int batchSize = 100;
        var attempted = new HashSet<Guid>();
        while (true)
        {
            var pending = await _obligations.GetPendingAsync(batchSize, cancellationToken).ConfigureAwait(false);
            var previousCount = attempted.Count;
            foreach (var obligation in pending)
            {
                if (!attempted.Add(obligation.Id)) continue;
                try
                {
                    switch (obligation.Kind)
                    {
                        case DurableObligationKind.HistoryWrite:
                            if (_history is null) throw new InvalidOperationException("The history repository is not configured.");
                            var snapshot = JsonSerializer.Deserialize<DownloadTaskSnapshot>(obligation.Payload);
                            if (snapshot is null) throw new InvalidDataException("Deferred history payload was invalid.");
                            await _history.AddAsync(snapshot, cancellationToken).ConfigureAwait(false);
                            break;
                        case DurableObligationKind.TemporaryCleanup:
                            if (!IsSafeTaskRoot(obligation.Payload)) throw new InvalidDataException("Deferred cleanup path was outside a task root.");
                            if (Directory.Exists(obligation.Payload)) Directory.Delete(obligation.Payload, true);
                            break;
                        default:
                            throw new InvalidDataException("Unsupported deferred obligation kind.");
                    }

                    await _obligations.CompleteAsync(obligation.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    await _obligations.RecordFailureAsync(obligation.Id, exception.Message, cancellationToken).ConfigureAwait(false);
                }
            }
            if (pending.Count < batchSize || attempted.Count == previousCount) return;
        }
    }

    private async Task RecordHistoryAsync(DownloadTaskSnapshot completed)
    {
        if (_history is null) return;
        try
        {
            await _history.AddAsync(completed, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await EnqueueObligationAsync(DurableObligationKind.HistoryWrite, JsonSerializer.Serialize(completed), exception.Message).ConfigureAwait(false);
            StartupDiagnosticsAdapter.Warning("History write deferred until the next startup.", exception);
        }
    }

    private async Task EnqueueObligationAsync(DurableObligationKind kind, string payload, string? error)
    {
        if (_obligations is null) return;
        try { await _obligations.EnqueueAsync(kind, payload, error, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception exception) { StartupDiagnosticsAdapter.Error("Could not record durable obligation.", exception); }
    }

    private void ReleaseSlot()
    {
        lock (_slotsGate)
        {
            if (_slotDeficit > 0) _slotDeficit--;
            else _slots.Release();
        }
    }

    private static async Task ObserveTaskAsync(Task task)
    {
        try { await task.ConfigureAwait(false); } catch { }
    }

    private static void ValidateStagingFile(string path, bool allowEmpty = false)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The staging output does not exist.", path);
        if (!allowEmpty && new FileInfo(path).Length <= 0) throw new InvalidDataException("The staging output is empty.");
    }

    private static bool IsSafeTaskRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Directory.GetParent(full);
        return parent is not null &&
            string.Equals(parent.Name, ".novaclip", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(Path.GetFileName(full), "N", out _);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StartupDiagnosticsAdapter.Warning("Could not remove a temporary download file.", exception);
        }
    }

    private static long? GetTotalBytes(DownloadRequest request)
    {
        if (request.FileTrack is { } file) return file.Size;
        IEnumerable<long> sizes = IsLegacyRequest(request)
            ? request.Media.LegacySegments.Select(segment => segment.Size ?? 0)
            : new[] { request.VideoTrack, request.AudioTrack }.OfType<MediaTrack>().Select(track => track.Size ?? 0);
        long total = 0;
        foreach (var size in sizes)
        {
            if (size <= 0 || long.MaxValue - total < size) return null;
            total += size;
        }
        return total > 0 ? total : null;
    }

    private static async Task<DownloadRequest?> TryRestoreRequestAsync(DownloadTaskSnapshot snapshot, CancellationToken cancellationToken)
    {
        try
        {
            var outputDirectory = Path.GetDirectoryName(snapshot.OutputPath);
            if (string.IsNullOrWhiteSpace(outputDirectory) || !Path.IsPathFullyQualified(snapshot.OutputPath)) return null;
            var taskRoot = HttpRangeDownloader.GetTaskRoot(outputDirectory, snapshot.Id);
            var manifestPath = Path.Combine(taskRoot, "task.json");
            if (!File.Exists(manifestPath))
            {
                var legacyRoot = Path.Combine(outputDirectory, ".bilinative", snapshot.Id.ToString("N"));
                manifestPath = Path.Combine(legacyRoot, "task.json");
            }

            if (!File.Exists(manifestPath) || new FileInfo(manifestPath).Length > MaxManifestCharacters * sizeof(char)) return null;
            var json = await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false);
            if (json.Length > MaxManifestCharacters) return null;
            var manifest = JsonSerializer.Deserialize<DownloadManifest>(json, ManifestJsonOptions);
            if (manifest?.Tracks is null || manifest.Tracks.Count == 0) return null;

            var tracks = manifest.Tracks
                .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Type) && !string.IsNullOrWhiteSpace(item.TrackId) && Enum.TryParse<TrackType>(item.Type, true, out _) && item.Urls is not null)
                .Select(item => new MediaTrack
                {
                    Type = Enum.Parse<TrackType>(item.Type!, true),
                    TrackId = item.TrackId!,
                    Size = item.Size,
                    Urls = item.Urls!.Where(IsHttpUrl).Select(url => new MediaUrlCandidate(url)).ToArray()
                })
                .Where(track => track.Urls.Count > 0)
                .ToArray();
            if (tracks.Length != manifest.Tracks.Count || tracks.Any(track => !Enum.IsDefined(track.Type))) return null;
            var segmentCount = tracks.Count(track => track.Type == TrackType.Segment);
            if (segmentCount > 0 && segmentCount != tracks.Length) return null;
            if (tracks.Where(track => track.Type != TrackType.Segment).GroupBy(track => track.Type).Any(group => group.Count() > 1)) return null;

            var segmentIndexes = manifest.Tracks
                .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.TrackId))
                .GroupBy(item => item.TrackId!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().SegmentIndex, StringComparer.Ordinal);
            var legacySegments = tracks
                .Where(track => track.Type == TrackType.Segment)
                .Select((track, index) => new LegacyMediaSegment(
                    segmentIndexes.TryGetValue(track.TrackId, out var segmentIndex) && segmentIndex is int value ? value : index,
                    track.Urls,
                    track.Size,
                    null))
                .ToArray();
            var mediaTracks = tracks.Where(track => track.Type is TrackType.Video or TrackType.Audio or TrackType.File).ToArray();
            var video = mediaTracks.FirstOrDefault(track => track.Type == TrackType.Video);
            var audio = mediaTracks.FirstOrDefault(track => track.Type == TrackType.Audio);
            if (legacySegments.Length == 0 && video is null && audio is null && !mediaTracks.Any(track => track.Type == TrackType.File)) return null;

            var media = new MediaDescriptor
            {
                Title = string.IsNullOrWhiteSpace(manifest.Title) ? snapshot.Title : manifest.Title!,
                PageUrl = IsHttpUrl(manifest.PageUrl) ? manifest.PageUrl! : snapshot.PageUrl,
                Source = mediaTracks.Any(track => track.Type == TrackType.File) ? ResolverStrategy.DirectFile : ResolverStrategy.PlayUrlResponse,
                Tracks = mediaTracks,
                LegacySegments = legacySegments
            };
            var outputFileName = Path.GetFileName(snapshot.OutputPath);
            if (string.IsNullOrWhiteSpace(outputFileName)) return null;
            var request = new DownloadRequest(
                snapshot.Id,
                media,
                video,
                audio,
                outputDirectory,
                outputFileName,
                new RetryPolicy(Math.Clamp(manifest.RetryAttempts, 1, 8)),
                manifest.MergeAfterDownload,
                manifest.DeleteTemporaryFiles,
                manifest.RequestHeaders is null ? null : new MediaRequestHeaders(
                    manifest.RequestHeaders.Referer,
                    manifest.RequestHeaders.Origin,
                    manifest.RequestHeaders.UserAgent,
                    null,
                    manifest.RequestHeaders.RefreshUrl));
            if (video is null &&
                audio is not null &&
                string.Equals(Path.GetExtension(request.OutputFileName), ".mp4", StringComparison.OrdinalIgnoreCase))
            {
                request = request with { OutputFileName = Path.ChangeExtension(request.OutputFileName, ".m4a") };
            }
            ValidateRequest(request);
            return request;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or NullReferenceException)
        {
            StartupDiagnosticsAdapter.Warning("A persisted download task could not be restored.", exception);
            return null;
        }
    }

    private static readonly JsonSerializerOptions ManifestJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static bool IsHttpUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 16_384 &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" &&
        !string.IsNullOrWhiteSpace(uri.Host) &&
        string.IsNullOrEmpty(uri.UserInfo);

    private static bool RequiresFfmpeg(DownloadRequest request) =>
        IsLegacyRequest(request) ||
        request.MergeAfterDownload && request.VideoTrack is not null && request.AudioTrack is not null;

    private static bool IsLegacyRequest(DownloadRequest request) =>
        request.FileTrack is null && request.VideoTrack is null && request.AudioTrack is null && request.Media.LegacySegments.Count > 0;

    private static void ValidateRequest(DownloadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.TaskId == Guid.Empty) throw new ArgumentException("The download task ID cannot be empty.", nameof(request));
        ArgumentNullException.ThrowIfNull(request.Media);
        ArgumentNullException.ThrowIfNull(request.Media.LegacySegments);
        ArgumentNullException.ThrowIfNull(request.Media.Tracks);
        ArgumentNullException.ThrowIfNull(request.RetryPolicy);
        if (request.Media.Tracks.Any(track => track is null)) throw new ArgumentException("The download request contains a null media track.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.OutputDirectory) || !Path.IsPathFullyQualified(request.OutputDirectory)) throw new ArgumentException("The output directory must be absolute.", nameof(request));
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
            if (segment is null || segment.Index < 0 || !segmentIds.Add(segment.Index) || segment.Size is < 0 || segment.Urls is null || segment.Urls.Count == 0 || segment.Urls.Any(candidate => candidate is null || !IsHttpUrl(candidate.Url))) throw new ArgumentException("The download request contains an invalid media segment.", nameof(request));
        }
    }

    private static void ValidateTrack(MediaTrack? track, TrackType expectedType)
    {
        if (track is null) return;
        if (track.Type != expectedType || string.IsNullOrWhiteSpace(track.TrackId) || track.Size is < 0 || track.DurationSeconds is < 0 || track.Urls is null || track.Urls.Count == 0 || track.Urls.Any(candidate => candidate is null || !IsHttpUrl(candidate.Url))) throw new ArgumentException("The download request contains an invalid media track.", nameof(track));
    }

    public void Dispose()
    {
        lock (_admissionGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Volatile.Write(ref _accepting, 0);
            var admissions = _activeAdmissions == 0
                ? Task.CompletedTask
                : (_admissionsDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            _disposalTask = DisposeResourcesWhenIdleAsync(admissions);
        }
        GC.SuppressFinalize(this);
    }

    private async Task DisposeResourcesWhenIdleAsync(Task admissions)
    {
        var runs = CaptureRunsToStop();
        await Task.WhenAll(runs.Select(run => run.RequestStopAsync())).ConfigureAwait(false);
        // A timed-out shutdown must leave resources alive while admitted work can
        // still reach them. StartRun rejects disposal; its enqueue rolls back safely.
        await admissions.ConfigureAwait(false);
        runs.AddRange(CaptureRunsToStop());
        await Task.WhenAll(runs.Select(run => run.RequestStopAsync())).ConfigureAwait(false);
        await Task.WhenAll(runs.Distinct().Select(run => ObserveTaskAsync(run.Task))).ConfigureAwait(false);
        if (_persistence is not null) await _persistence.DisposeAsync().ConfigureAwait(false);
        foreach (var work in _work.Values)
        {
            if (work.GetSnapshot().State is DownloadTaskState.Completed or DownloadTaskState.Cancelled) continue;
            try { await _reservations.ReleaseAsync(work.Reservation).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                StartupDiagnosticsAdapter.Warning("Could not release an idle output reservation.", exception);
            }
        }
        _slots.Dispose();
        if (_ownsReservations) _reservations.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            try { await ShutdownAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); }
            catch
            {
                Dispose();
                throw;
            }
            Dispose();
        }
        Task? disposal;
        lock (_admissionGate) disposal = _disposalTask;
        if (disposal is not null) await disposal.ConfigureAwait(false);
    }

    private sealed class DownloadWork
    {
        public DownloadWork(DownloadRequest request, DownloadTaskSnapshot snapshot, OutputReservation reservation)
        {
            Request = request;
            Snapshot = snapshot;
            RunId = snapshot.RunId;
            Reservation = reservation;
        }

        public DownloadRequest Request { get; }
        public object Gate { get; } = new();
        public DownloadTaskSnapshot Snapshot { get; set; }
        public OutputReservation Reservation { get; set; }
        public DownloadRun? CurrentRun { get; set; }
        public Task? RunTask { get; set; }
        public long RunId { get; set; }
        public bool PauseRequested { get; set; }
        public bool CancelRequested { get; set; }

        public bool IsPauseRequested
        {
            get { lock (Gate) return PauseRequested && !CancelRequested; }
        }

        public bool IsCancelRequested
        {
            get { lock (Gate) return CancelRequested; }
        }

        public DownloadTaskSnapshot GetSnapshot()
        {
            lock (Gate) return Snapshot;
        }
    }

    private sealed class Admission(DownloadManager owner) : IDisposable
    {
        private DownloadManager? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndAdmission();
    }

    private sealed class DownloadRun : IDisposable
    {
        private readonly object _lifetimeGate = new();
        private bool _disposed;
        private Task? _stopTask;
        public DownloadRun(long runId)
        {
            RunId = runId;
        }

        public long RunId { get; }
        public CancellationTokenSource StopSource { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;

        public Task RequestStopAsync()
        {
            lock (_lifetimeGate) return _disposed
                ? _stopTask ?? System.Threading.Tasks.Task.CompletedTask
                : _stopTask ??= StopSource.CancelAsync();
        }

        public void Dispose()
        {
            lock (_lifetimeGate)
            {
                if (_disposed) return;
                _disposed = true;
                if (_stopTask is { IsCompleted: false })
                    _ = _stopTask.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                        StopSource, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                else StopSource.Dispose();
            }
        }
    }

    private static class StartupDiagnosticsAdapter
    {
        public static void Warning(string message, Exception exception) => System.Diagnostics.Debug.WriteLine($"{message} {exception}");
        public static void Error(string message, Exception exception) => System.Diagnostics.Debug.WriteLine($"{message} {exception}");
    }

    private sealed class DownloadManifest
    {
        public string? PageUrl { get; set; }
        public string? Title { get; set; }
        public int RetryAttempts { get; set; } = 3;
        public bool MergeAfterDownload { get; set; } = true;
        public bool DeleteTemporaryFiles { get; set; } = true;
        public ManifestRequestHeaders? RequestHeaders { get; set; }
        public List<ManifestTrack> Tracks { get; set; } = [];
    }

    private sealed class ManifestRequestHeaders
    {
        public string? Referer { get; set; }
        public string? Origin { get; set; }
        public string? UserAgent { get; set; }
        public string? RefreshUrl { get; set; }
    }

    private sealed class ManifestTrack
    {
        public string? Type { get; set; }
        public string? TrackId { get; set; }
        public long? Size { get; set; }
        public int? SegmentIndex { get; set; }
        public List<string>? Urls { get; set; }
    }
}
