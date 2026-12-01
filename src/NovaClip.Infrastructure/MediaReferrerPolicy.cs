namespace NovaClip.Infrastructure;

internal static class MediaReferrerPolicy
{
    internal static Uri? ForDestination(Uri? referrer, Uri destination)
    {
        if (referrer is not { IsAbsoluteUri: true } || !destination.IsAbsoluteUri ||
            referrer.Scheme is not ("http" or "https") || destination.Scheme is not ("http" or "https") ||
            (referrer.Scheme == "https" && destination.Scheme == "http")) return null;

        var safe = new UriBuilder(referrer) { UserName = "", Password = "", Fragment = "" };
        if (!IsSameOrigin(referrer, destination))
        {
            safe.Path = "/";
            safe.Query = "";
        }
        return safe.Uri;
    }

    internal static bool IsSameOrigin(Uri left, Uri right) =>
        left.Scheme == right.Scheme && left.Port == right.Port &&
        string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase);
}
