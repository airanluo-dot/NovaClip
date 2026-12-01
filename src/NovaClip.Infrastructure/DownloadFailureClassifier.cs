using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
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
        BearerRejection rejection => rejection.Code,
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

    internal static HttpRequestException FromHttpResponse(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Forbidden &&
            response.Headers.NonValidated.TryGetValues("WWW-Authenticate", out var values) && values.Count == 1)
        {
            var header = values.First();
            if (header.Length <= 2048 && !header.AsSpan().ContainsAny('\r', '\n') &&
                AuthenticationHeaderValue.TryParse(header, out var challenge) &&
                challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) &&
                challenge.Parameter is { } parameters && GetBearerErrorCode(parameters) is { } code)
                return new BearerRejection(code);
        }

        return new HttpRequestException($"HTTP {(int)response.StatusCode} while downloading media.", null, response.StatusCode);
    }

    private static string? GetBearerErrorCode(string parameters)
    {
        // Commas inside quoted values are data. Validate each complete auth-param
        // and only use RFC 6750's error field, never realm, description or error_uri.
        var start = 0;
        var quoted = false;
        string? code = null;
        for (var i = 0; i <= parameters.Length; i++)
        {
            if (i < parameters.Length)
            {
                var character = parameters[i];
                if (quoted && character == '\\') { i++; continue; }
                if (character == '"') { quoted = !quoted; continue; }
                if (quoted || character != ',') continue;
            }

            if (quoted || !NameValueHeaderValue.TryParse(parameters[start..i], out var field) || string.IsNullOrEmpty(field.Value))
                return null;
            if (field.Name.Equals("error", StringComparison.OrdinalIgnoreCase))
            {
                if (code is not null) return null;
                code = field.Value switch
                {
                    "invalid_token" or "\"invalid_token\"" => "DOWNLOAD_HTTP_403_INVALID_TOKEN",
                    "insufficient_scope" or "\"insufficient_scope\"" => "DOWNLOAD_HTTP_403_INSUFFICIENT_SCOPE",
                    _ => null
                };
                if (code is null) return null;
            }
            start = i + 1;
        }
        return quoted ? null : code;
    }

    private sealed class BearerRejection(string code)
        : HttpRequestException("HTTP 403 while downloading media.", null, HttpStatusCode.Forbidden)
    {
        internal string Code { get; } = code;
    }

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
