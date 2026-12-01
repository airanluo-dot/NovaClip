using System.Text.RegularExpressions;

namespace NovaClip.App;

internal static partial class BrowserPublicVideoRoute
{
    [GeneratedRegex(@"^/(?:(?:s|en|en-US|zh-CN|zh-TW|zh-Hans|zh-Hant)/)?video/((?i:BV)[0-9A-Za-z]{10}|(?i:av)[0-9]{1,19})/?\z", RegexOptions.CultureInvariant)]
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

    internal static bool SameVideoPart(Uri left, Uri right)
    {
        if (!IsTrustedVideoOrigin(left) || !IsTrustedVideoOrigin(right) ||
            GetPageNumber(left) != GetPageNumber(right)) return false;
        var first = PublicVideoRoute(left.AbsolutePath);
        var second = PublicVideoRoute(right.AbsolutePath);
        return first is not null && second is not null &&
            (SameBvid(first, second) ||
             (first.StartsWith("av", StringComparison.OrdinalIgnoreCase) && first.Equals(second, StringComparison.OrdinalIgnoreCase)));
    }

    internal static bool IsTrustedVideoOrigin(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host == "www.bilibili.com" && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo);
}
