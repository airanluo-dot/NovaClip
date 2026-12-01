using System.Globalization;
using NovaClip.Core;

namespace NovaClip.App;

internal static class BrowserTrackSelection
{
    public static MediaTrack? Select(IReadOnlyList<MediaTrack> videoTracks, string codec, string quality, int? playerQualityId)
    {
        if (videoTracks.Count == 0) return null;

        IReadOnlyList<MediaTrack> candidates = videoTracks;
        if (!codec.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            int? codecId = codec.ToUpperInvariant() switch { "AVC" => 7, "HEVC" => 12, "AV1" => 13, _ => null };
            var matches = videoTracks.Where(track => (codecId.HasValue && track.CodecId == codecId) ||
                string.Equals(track.Codec, codec, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count > 0) candidates = matches;
        }

        if (quality.Equals("Highest", StringComparison.OrdinalIgnoreCase))
            return candidates.MaxBy(track => track.QualityId ?? 0);
        var requested = quality.ToUpperInvariant() switch
        {
            "PLAYER" => playerQualityId,
            "1080P" => 80, "720P" => 64, "480P" => 32, "360P" => 16,
            _ => int.TryParse(quality, CultureInfo.InvariantCulture, out var id) ? id : null
        };
        return requested is > 0
            ? candidates.MinBy(track => Math.Abs((long)(track.QualityId ?? 0) - requested.Value))
            : candidates[0];
    }
}
