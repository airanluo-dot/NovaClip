using System.Diagnostics;
using NovaClip.Bilibili;
using static NovaClip.App.BrowserPublicVideoRoute;

namespace NovaClip.App;

// WebView can deliver the cancellation of the host navigation on either side of
// the outgoing document's competing NavigationStarting notification.
internal sealed class BrowserNavigationIntent(string? source, Uri target)
{
    private readonly Uri? _outgoing = Uri.TryCreate(source, UriKind.Absolute, out var uri) ? uri : null;
    private long? _cancelledAt;
    private bool _suppressed;
    private bool _retried;

    public Uri Target { get; } = target;
    public ulong? NavigationId { get; private set; }

    public bool OwnsStart(ulong id, Uri destination)
    {
        if (NavigationId == id) return true;
        if (NavigationId.HasValue || !BilibiliMediaIdentity.IsSamePage(Target, destination)) return false;
        NavigationId = id;
        return true;
    }

    public bool SuppressOutgoing(string? initiator, Uri destination, bool userInitiated)
    {
        if (userInitiated || _outgoing is null || !Uri.TryCreate(initiator, UriKind.Absolute, out var origin) ||
            !SameVideoPart(_outgoing, origin) || !SameVideoPart(_outgoing, destination) ||
            SameVideoPart(Target, destination)) return false;
        // A cancellation without a competing start restores the original page.
        // Only associate an immediately following callback with that cancellation.
        if (_cancelledAt is long timestamp && Stopwatch.GetElapsedTime(timestamp) > TimeSpan.FromSeconds(1)) return false;
        _suppressed = true;
        return true;
    }

    public bool ObserveInterruption(ulong id, string? survivingSource)
    {
        if (NavigationId != id || _retried || _outgoing is null ||
            !Uri.TryCreate(survivingSource, UriKind.Absolute, out var current) || !SameVideoPart(_outgoing, current))
            return false;
        _cancelledAt = Stopwatch.GetTimestamp();
        return true;
    }

    public bool TakeRetry()
    {
        if (!_cancelledAt.HasValue || !_suppressed || _retried) return false;
        _retried = true;
        _suppressed = false;
        _cancelledAt = null;
        NavigationId = null;
        return true;
    }

    private static bool SameVideoPart(Uri left, Uri right)
    {
        if (!IsTrustedVideoOrigin(left) || !IsTrustedVideoOrigin(right) ||
            GetPageNumber(left) != GetPageNumber(right)) return false;
        var first = PublicVideoRoute(left.AbsolutePath);
        var second = PublicVideoRoute(right.AbsolutePath);
        return first is not null && second is not null &&
            (SameBvid(first, second) ||
             (first.StartsWith("av", StringComparison.OrdinalIgnoreCase) && first.Equals(second, StringComparison.OrdinalIgnoreCase)));
    }
}
