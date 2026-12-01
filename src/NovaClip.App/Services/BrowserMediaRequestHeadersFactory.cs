using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using NovaClip.Core;

namespace NovaClip.App;

internal static class BrowserMediaRequestHeadersFactory
{
    private const int MaxCookieHeaderCharacters = 64_000;

    public static async Task<MediaRequestHeaders?> CreateAsync(CoreWebView2? core, string pageUrl,
        MediaTrack? video, MediaTrack? audio, IReadOnlyList<LegacyMediaSegment> segments)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri))
        {
            return null;
        }

        if (core is null)
        {
            return new MediaRequestHeaders(
                Referer: pageUri.ToString(),
                Origin: pageUri.GetLeftPart(UriPartial.Authority),
                RefreshUrl: pageUri.ToString());
        }

        var cookiesByTarget = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var scope in BrowserMediaCookieTargets.GetScopes(video, audio, segments))
        {
            try
            {
                var cookies = await core.CookieManager.GetCookiesAsync(scope);
                var sameSite = MediaCookieScope.IsSameSite(pageUri, new Uri(scope));
                var builder = new StringBuilder();
                foreach (var cookie in cookies)
                {
                    // This is a subresource request. Lax/Strict cookies do not travel cross-site.
                    if (!sameSite && (cookie.SameSite != CoreWebView2CookieSameSiteKind.None || !cookie.IsSecure))
                        continue;
                    if (string.IsNullOrWhiteSpace(cookie.Name) ||
                        cookie.Name.IndexOfAny(['\r', '\n', ';', '=']) >= 0 ||
                        cookie.Value.IndexOfAny(['\r', '\n', ';']) >= 0)
                        continue;
                    var separatorLength = builder.Length == 0 ? 0 : 2;
                    if (builder.Length + separatorLength + cookie.Name.Length + 1 + cookie.Value.Length > MaxCookieHeaderCharacters)
                        break;
                    if (builder.Length > 0) builder.Append("; ");
                    builder.Append(cookie.Name).Append('=').Append(cookie.Value);
                }
                if (builder.Length > 0) cookiesByTarget.Add(scope, builder.ToString());
            }
            catch (Exception)
            {
                StartupDiagnostics.Warning("Could not read WebView2 cookies for a media target.");
            }
        }

        string? userAgent = null;
        try
        {
            var raw = await core.ExecuteScriptAsync("navigator.userAgent");
            userAgent = JsonSerializer.Deserialize<string>(raw);
        }
        catch (Exception exception)
        {
            StartupDiagnostics.Warning("Could not read WebView2 user agent for the media request.", exception);
        }

        return new MediaRequestHeaders(
            pageUri.ToString(),
            pageUri.GetLeftPart(UriPartial.Authority),
            UserAgent: userAgent,
            RefreshUrl: pageUri.ToString()) { CookiesByTarget = cookiesByTarget };
    }
}
