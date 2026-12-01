using System.Globalization;
using System.Text.RegularExpressions;
using NovaClip.Bilibili;
using NovaClip.Contracts;
using NovaClip.Core;

namespace NovaClip.App;

internal static partial class BrowserAcceptanceVideoRoute
{
    [GeneratedRegex(@"^/(?:(?:s|en|en-US|zh-CN|zh-TW)/)?video/((?i:BV)[0-9A-Za-z]{10}|(?i:av)[0-9]{1,19})/?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VideoPath();

    internal static string? PublicVideoRoute(string path) =>
        VideoPath().Match(path) is { Success: true } match ? match.Groups[1].Value : null;

    internal static bool SameBvid(string? left, string? right) =>
        left is not null && right is not null && left.StartsWith("BV", StringComparison.OrdinalIgnoreCase) &&
        right.StartsWith("BV", StringComparison.OrdinalIgnoreCase) && left.AsSpan(2).SequenceEqual(right.AsSpan(2));

    internal static int GetPageNumber(Uri uri)
    {
        foreach (var component in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = component.Split('=', 2);
            if (pair[0] == "p" && pair.Length == 2 && int.TryParse(pair[1], out var value) && value > 0) return value;
        }
        return 1;
    }

    internal static bool MatchesDocument(Uri requested, bool trustedOrigin, string documentPath, int part,
        string? nativeSource, PageIdentity? page)
    {
        // A different route may represent the same video, but the two observations
        // of the current document must agree on its real route and part first.
        return trustedOrigin && part == GetPageNumber(requested) && page is not null &&
            Uri.TryCreate(nativeSource, UriKind.Absolute, out var source) && IsTrustedVideoOrigin(source) &&
            source.AbsolutePath.Equals(documentPath, StringComparison.Ordinal) && GetPageNumber(source) == part &&
            Uri.TryCreate(page.PageUrl, UriKind.Absolute, out var pageUri) &&
            BilibiliMediaIdentity.IsSamePage(source, pageUri) && MatchesRoute(requested, pageUri, page.Bvid, page.Aid);
    }

    internal static bool MatchesHome(string documentPath, string? nativeSource, PageIdentity page)
    {
        if (!Uri.TryCreate(nativeSource, UriKind.Absolute, out var source) || !IsTrustedVideoOrigin(source) ||
            source.AbsolutePath != documentPath || !Uri.TryCreate(page.PageUrl, UriKind.Absolute, out var detected) ||
            !BilibiliMediaIdentity.IsSamePage(source, detected)) return false;
        return documentPath is "/" or "/en" or "/en/" or "/en-US" or "/en-US/" or
            "/zh-CN" or "/zh-CN/" or "/zh-TW" or "/zh-TW/";
    }

    internal static bool MatchesRequestedMedia(PageIdentity? page, MediaDescriptor media, Uri requested)
    {
        if (page is not { Cid: > 0 } || page.Cid != media.Cid || page.PageNumber != GetPageNumber(requested) ||
            !Uri.TryCreate(page.PageUrl, UriKind.Absolute, out var pageUri)) return false;
        if (page.Bvid is not null && !SameBvid(page.Bvid, media.Bvid)) return false;
        if (page.Aid.HasValue && media.Aid.HasValue && page.Aid != media.Aid) return false;
        return MatchesRoute(requested, pageUri, page.Bvid, page.Aid) &&
            MatchesRoute(requested, pageUri, media.Bvid, media.Aid);
    }

    private static bool MatchesRoute(Uri requested, Uri current, string? bvid, long? pageAid)
    {
        if (!IsTrustedVideoOrigin(requested) || !IsTrustedVideoOrigin(current) || GetPageNumber(current) != GetPageNumber(requested) ||
            PublicVideoRoute(requested.AbsolutePath) is not { } requestedId ||
            PublicVideoRoute(current.AbsolutePath) is not { } actualId) return false;
        if (SameBvid(requestedId, actualId)) return SameBvid(actualId, bvid);
        // A native AV URL may redirect to BV only with an independently matching AID.
        return ReadAid(requestedId) is long aid && pageAid == aid &&
            (ReadAid(actualId) == aid || SameBvid(actualId, bvid));
    }

    private static long? ReadAid(string id) =>
        id.StartsWith("av", StringComparison.OrdinalIgnoreCase) &&
        long.TryParse(id.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var aid) && aid > 0 ? aid : null;

    internal static bool IsTrustedVideoOrigin(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host == "www.bilibili.com" && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo);
}
