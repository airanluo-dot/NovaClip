using System.Diagnostics;
using System.Globalization;
using NovaClip.Core;
using NovaClip.Infrastructure;

namespace NovaClip.App;

public sealed class WindowsUpdateCoordinator : IDisposable
{
    private readonly IUpdateService _updateService;
    private readonly WindowsSettingsStore _settings;
    private readonly string _currentVersion;
    private readonly bool _isPortableInstall;
    private readonly Action _requestClose;
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private int _disposed;
    private readonly object _lifecycleLock = new();
    private int _activeOperations;
    private bool _handedOff;
    private long _checkSequence;

    public WindowsUpdateCoordinator(
        IUpdateService updateService,
        WindowsSettingsStore settings,
        string currentVersion,
        bool isPortableInstall,
        Action requestClose)
    {
        _updateService = updateService ?? throw new ArgumentNullException(nameof(updateService));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        ArgumentException.ThrowIfNullOrWhiteSpace(currentVersion);
        _currentVersion = currentVersion;
        _isPortableInstall = isPortableInstall;
        _requestClose = requestClose ?? throw new ArgumentNullException(nameof(requestClose));
    }

    public AppUpdateInfo? LatestUpdate { get; private set; }
    public event EventHandler<AppUpdateInfo>? UpdateAvailable;

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            if (_disposed == 0) _lifetime.Cancel();
        }
    }

    public async Task<AppUpdateInfo?> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        long sequence;
        lock (_lifecycleLock) sequence = ++_checkSequence;
        var update = await _updateService.CheckForUpdateAsync(_currentVersion, _settings.UpdateChannel, linked.Token).ConfigureAwait(false);
        lock (_lifecycleLock)
        {
            if (sequence != _checkSequence || _disposed != 0 || linked.IsCancellationRequested) return update;
            LatestUpdate = update;
        }
        if (update is not null)
        {
            try { UpdateAvailable?.Invoke(this, update); }
            catch (Exception exception) { StartupDiagnostics.Warning("Update notification failed.", exception); }
        }

        return update;
    }

    public async Task CheckSilentlyAsync(CancellationToken cancellationToken = default)
    {
        if (!_settings.AutoCheckUpdates || _lifetime.IsCancellationRequested) return;
        try { await CheckAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { StartupDiagnostics.Warning("Silent update check failed.", exception); }
    }

    public async Task<bool> DownloadAndApplyAsync(
        AppUpdateInfo update,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        using var operation = EnterOperation();
        if (!await _applyGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return false;

        var stagingRoot = Path.Combine(Path.GetTempPath(), "NovaClip", "updates");
        var tempRoot = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        var handedOff = false;
        try
        {
            if (_handedOff) return false;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
            var usePortable = _isPortableInstall;
            var packageType = usePortable ? "portable" : "setup";
            var asset = usePortable ? update.PortableAsset : update.SetupAsset;
            if (asset is null || !UpdatePackagePolicy.IsExpectedAsset(asset, usePortable)) return false;

            var updater = Path.Combine(AppContext.BaseDirectory, "NovaClip.Updater.exe");
            if (!File.Exists(updater)) return false;

            CleanFinishedBootstraps(stagingRoot);
            Directory.CreateDirectory(tempRoot);
            var downloadedPath = Path.Combine(tempRoot, asset.Name);
            await _updateService.DownloadAssetAsync(asset, downloadedPath, progress, linked.Token).ConfigureAwait(false);

            var bootstrap = Path.Combine(tempRoot, "NovaClip.Updater.bootstrap.exe");
            File.Copy(updater, bootstrap);
            var info = new ProcessStartInfo(bootstrap)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            info.ArgumentList.Add("--bootstrap");
            info.ArgumentList.Add("--pid");
            info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

            if (usePortable)
            {
                var extracted = Path.Combine(tempRoot, "extracted");
                Directory.CreateDirectory(extracted);
                await PortablePackageExtractor.ExtractAsync(downloadedPath, extracted, linked.Token).ConfigureAwait(false);
                PortablePackageExtractor.ValidateApplicationFiles(extracted);
                File.Delete(downloadedPath);
                info.ArgumentList.Add("--source");
                info.ArgumentList.Add(extracted);
                info.ArgumentList.Add("--target");
                info.ArgumentList.Add(AppContext.BaseDirectory);
            }
            else
            {
                info.ArgumentList.Add("--installer");
                info.ArgumentList.Add(downloadedPath);
                info.ArgumentList.Add("--target");
                info.ArgumentList.Add(AppContext.BaseDirectory);
            }

            info.ArgumentList.Add("--restart");
            info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "NovaClip.exe"));

            // It waits for this process to exit before touching application files.
            linked.Token.ThrowIfCancellationRequested();
            using var updaterProcess = Process.Start(info);
            if (updaterProcess is null) return false;
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                _requestClose();
                handedOff = true;
                _handedOff = true;
            }
            catch
            {
                try { if (!updaterProcess.HasExited) updaterProcess.Kill(); }
                catch (InvalidOperationException) { }
                throw;
            }
            StartupDiagnostics.Info($"Update handoff completed: version={update.Version}, package={packageType}.");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            StartupDiagnostics.Warning($"Update rejected or failed before handoff: version={update.Version}.", exception);
            return false;
        }
        finally
        {
            if (!handedOff) TryDeleteDirectory(tempRoot);
            _applyGate.Release();
        }
    }

    private static void CleanFinishedBootstraps(string stagingRoot)
    {
        if (!Directory.Exists(stagingRoot)) return;
        try
        {
            foreach (var directory in new DirectoryInfo(stagingRoot).EnumerateDirectories())
            {
                if (!Guid.TryParseExact(directory.Name, "N", out _) || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (!File.Exists(Path.Combine(directory.FullName, "finished"))) continue;
                TryDeleteDirectory(directory.FullName);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // The temporary update directory is safe to retry on the next cleanup sweep.
        }
        catch (UnauthorizedAccessException)
        {
            // The temporary update directory is safe to retry on the next cleanup sweep.
        }
    }

    private OperationLease EnterOperation()
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _activeOperations++;
            return new OperationLease(this);
        }
    }

    private void ExitOperation()
    {
        lock (_lifecycleLock)
        {
            if (--_activeOperations == 0 && _disposed != 0) DisposeResources();
        }
    }

    private void DisposeResources()
    {
        _lifetime.Dispose();
        _applyGate.Dispose();
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            _lifetime.Cancel();
            // An in-flight apply still owns the semaphore and cancellation source.
            // Its finally block must release the gate before these can be disposed.
            if (_activeOperations == 0) DisposeResources();
        }
        GC.SuppressFinalize(this);
    }

    private sealed class OperationLease(WindowsUpdateCoordinator owner) : IDisposable
    {
        private WindowsUpdateCoordinator? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ExitOperation();
    }
}
