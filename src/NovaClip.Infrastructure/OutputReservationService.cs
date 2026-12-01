using System.Diagnostics;
using System.Globalization;
using System.Text;
using NovaClip.Core;

namespace NovaClip.Infrastructure;

public sealed class OutputReservationService : IOutputReservationService
{
    private const string MarkerSuffix = ".novaclip-reservation";
    private readonly object _gate = new();
    private bool _disposed;

    public Task<OutputReservation> ReserveAsync(Guid taskId, string directory, string fileName, CancellationToken cancellationToken = default)
    {
        if (taskId == Guid.Empty) throw new ArgumentException("The task ID cannot be empty.", nameof(taskId));
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("The output directory must be absolute.", nameof(directory));
        if (Path.GetFileName(fileName) != fileName || fileName is "." or ".." || fileName.IndexOfAny(['/', '\\', '\0']) >= 0)
        {
            throw new ArgumentException("The output file name must be a single file name.", nameof(fileName));
        }

        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Directory.CreateDirectory(directory);
        }

        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var index = 0; index < 100_000; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidateName = index == 0 ? fileName : $"{baseName} ({index}){extension}";
            var outputPath = Path.Combine(directory, candidateName);
            if (PathExists(outputPath)) continue;

            var markerPath = outputPath + MarkerSuffix;
            FileStream? marker;
            try
            {
                marker = new FileStream(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (Exception exception) when (IsCollision(exception, markerPath, outputPath))
            {
                marker = TryOpenStaleMarker(markerPath);
                if (marker is null) continue;
            }

            using (marker)
            {
                var content = $"{taskId:D}|{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}|{DateTimeOffset.UtcNow:O}";
                var bytes = Encoding.UTF8.GetBytes(content);
                marker.Position = 0;
                marker.Write(bytes);
                marker.SetLength(bytes.Length);
                marker.Flush(true);
            }
            return Task.FromResult(new OutputReservation(taskId, outputPath, markerPath));
        }

        throw new IOException("Unable to reserve a unique output path.");
    }

    public async Task<OutputReservation> CommitAsync(OutputReservation reservation, string stagingPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingPath);
        if (!Path.IsPathRooted(stagingPath) || !File.Exists(stagingPath)) throw new FileNotFoundException("The staging output does not exist.", stagingPath);
        cancellationToken.ThrowIfCancellationRequested();

        var current = reservation;
        try
        {
            for (var attempt = 0; attempt < 100_000; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureOwnership(current);
                if (!PathExists(current.OutputPath))
                {
                    try
                    {
                        File.Move(stagingPath, current.OutputPath, overwrite: false);
                        TryDeleteMarker(current.MarkerPath);
                        if (current != reservation) TryDeleteMarker(reservation.MarkerPath);
                        return current;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && PathExists(current.OutputPath))
                    {
                        // Another writer committed between the existence check and move.
                    }
                }

                if (current != reservation) await ReleaseAsync(current, CancellationToken.None).ConfigureAwait(false);
                current = await ReserveAsync(reservation.TaskId, Path.GetDirectoryName(reservation.OutputPath)!,
                    Path.GetFileName(reservation.OutputPath), cancellationToken).ConfigureAwait(false);
            }
            throw new IOException("Unable to commit the output without replacing an existing file.");
        }
        catch
        {
            // Keep the caller's reservation valid so the same task can retry.
            if (current != reservation) await ReleaseAsync(current, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public Task ReleaseAsync(OutputReservation reservation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        cancellationToken.ThrowIfCancellationRequested();
        if (reservation.TaskId == Guid.Empty) return Task.CompletedTask;
        try
        {
            EnsureOwnership(reservation);
            TryDeleteMarker(reservation.MarkerPath);
        }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // A committed reservation has no marker.
        }
        return Task.CompletedTask;
    }

    private static void EnsureOwnership(OutputReservation reservation)
    {
        var content = File.ReadAllText(reservation.MarkerPath, Encoding.UTF8);
        if (!content.StartsWith(reservation.TaskId.ToString("D", CultureInfo.InvariantCulture) + "|", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("The output reservation belongs to another task.");
        }
    }

    private static FileStream? TryOpenStaleMarker(string path)
    {
        FileStream? stream = null;
        try
        {
            using (var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (!BelongsToExitedProcess(probe)) return null;
            }

            stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (!BelongsToExitedProcess(stream)) return null;
            var stale = stream;
            stream = null;
            return stale;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private static bool BelongsToExitedProcess(FileStream stream)
    {
        // Unrelated files with this suffix are occupied paths, including malformed or empty markers.
        if (stream.Length > 256) return false;
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var parts = reader.ReadToEnd().Split('|');
        return parts.Length == 3 && Guid.TryParse(parts[0], out _) &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var processId) &&
            DateTimeOffset.TryParse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _) &&
            !IsProcessAlive(processId);
    }

    private static bool IsProcessAlive(int processId)
    {
        if (processId <= 0) return false;
        if (processId == Environment.ProcessId) return true;
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsCollision(Exception error, string markerPath, string outputPath) =>
        error is IOException or UnauthorizedAccessException &&
        (PathExists(markerPath) || PathExists(outputPath) || (error.HResult & 0xffff) is 17 or 80 or 183);

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    private static void TryDeleteMarker(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        GC.SuppressFinalize(this);
    }
}
