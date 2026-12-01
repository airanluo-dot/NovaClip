using NovaClip.Core;

namespace NovaClip.App;

internal static class BrowserMediaCookieTargets
{
    public static IEnumerable<string> GetScopes(MediaTrack? video, MediaTrack? audio, IReadOnlyList<LegacyMediaSegment> segments)
    {
        var candidates = video is null && audio is null
            ? segments.SelectMany(segment => segment.Urls)
            : (video?.Urls ?? []).Concat(audio?.Urls ?? []);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (Uri.TryCreate(candidate.Url, UriKind.Absolute, out var target) &&
                MediaCookieScope.ForTarget(target) is { } scope && seen.Add(scope))
                yield return scope;
        }
    }
}
