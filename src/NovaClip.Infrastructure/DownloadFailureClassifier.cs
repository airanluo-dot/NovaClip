using System.ComponentModel;
using System.Globalization;
using System.Net.Http;
using Microsoft.Data.Sqlite;
using NovaClip.Core;

namespace NovaClip.Infrastructure;

internal static class DownloadFailureClassifier
{
    // These codes cross the database, UI and acceptance-report boundary. Never include exception text,
    // request URLs, response bodies, FFmpeg output or local filesystem paths.
    internal static string GetCode(Exception error) => error switch
    {
        FfmpegUnavailableException => "DOWNLOAD_FFMPEG_REQUIRED",
        FfmpegMergeException => "DOWNLOAD_FFMPEG_FAILED",
        TimeoutException or OperationCanceledException => "DOWNLOAD_TIMEOUT",
        HttpRequestException { HttpRequestError: HttpRequestError.InvalidResponse } => "DOWNLOAD_INVALID_MEDIA_RESPONSE",
        HttpRequestException { StatusCode: { } status } when (int)status is >= 100 and <= 599 =>
            "DOWNLOAD_HTTP_" + ((int)status).ToString(CultureInfo.InvariantCulture),
        HttpRequestException request => NetworkCode(request.HttpRequestError),
        HttpIOException body => NetworkCode(body.HttpRequestError),
        SqliteException => "DOWNLOAD_DATABASE",
        UnauthorizedAccessException => "DOWNLOAD_FILE_ACCESS_DENIED",
        FileNotFoundException or DirectoryNotFoundException => "DOWNLOAD_FILE_NOT_FOUND",
        PathTooLongException => "DOWNLOAD_PATH_TOO_LONG",
        Win32Exception native => FileCode(native.NativeErrorCode),
        IOException io when ((uint)io.HResult >> 16) == 0x8007 => FileCode(io.HResult & 0xffff),
        IOException => "DOWNLOAD_IO",
        InvalidDataException => "DOWNLOAD_INVALID_DATA",
        _ => "DOWNLOAD_FAILED"
    };

    private static string NetworkCode(HttpRequestError error) => error switch
    {
        HttpRequestError.NameResolutionError => "DOWNLOAD_NETWORK_DNS",
        HttpRequestError.ConnectionError => "DOWNLOAD_NETWORK_CONNECTION",
        HttpRequestError.SecureConnectionError => "DOWNLOAD_NETWORK_TLS",
        HttpRequestError.ResponseEnded => "DOWNLOAD_RESPONSE_INCOMPLETE",
        HttpRequestError.InvalidResponse or HttpRequestError.HttpProtocolError => "DOWNLOAD_INVALID_MEDIA_RESPONSE",
        _ => "DOWNLOAD_NETWORK"
    };

    private static string FileCode(int code) => code switch
    {
        2 or 3 => "DOWNLOAD_FILE_NOT_FOUND",
        5 => "DOWNLOAD_FILE_ACCESS_DENIED",
        32 or 33 => "DOWNLOAD_FILE_IN_USE",
        39 or 112 => "DOWNLOAD_DISK_FULL",
        206 => "DOWNLOAD_PATH_TOO_LONG",
        _ => "DOWNLOAD_IO"
    };
}

internal sealed class FfmpegMergeException() : Exception("FFmpeg could not produce the requested output.");
