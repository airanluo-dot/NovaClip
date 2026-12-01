namespace NovaClip.Core;

public static class MediaCookieScope
{
    public static string? ForTarget(Uri target) => TrustedSite(target) is null
        ? null : target.GetLeftPart(UriPartial.Path);

    public static bool IsSameSite(Uri page, Uri target)
    {
        if (!page.IsAbsoluteUri || !target.IsAbsoluteUri || page.Scheme != target.Scheme || TrustedSite(target) is not { } site)
            return false;
        var host = page.IdnHost.TrimEnd('.');
        return host.Equals(site, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TrustedSite(Uri target)
    {
        if (!target.IsAbsoluteUri || target.Scheme != "https" || target.UserInfo.Length != 0) return null;
        var host = target.IdnHost.TrimEnd('.');
        if (host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase)) return "b23.tv";
        if (host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase)) return "bilibili.com";
        if (host.EndsWith(".bilivideo.com", StringComparison.OrdinalIgnoreCase)) return "bilivideo.com";
        if (host.EndsWith(".bilivideo.cn", StringComparison.OrdinalIgnoreCase)) return "bilivideo.cn";
        if (host.EndsWith(".biliapi.com", StringComparison.OrdinalIgnoreCase)) return "biliapi.com";
        return null;
    }
}
