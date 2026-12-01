using System.Globalization;
using NovaClip.Bilibili;
using NovaClip.Contracts;
using NovaClip.Core;
using static NovaClip.App.BrowserPublicVideoRoute;

namespace NovaClip.App;

internal static class BrowserAcceptanceVideoRoute
{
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
            "/zh-CN" or "/zh-CN/" or "/zh-TW" or "/zh-TW/" or
            "/zh-Hans" or "/zh-Hans/" or "/zh-Hant" or "/zh-Hant/";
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
}
