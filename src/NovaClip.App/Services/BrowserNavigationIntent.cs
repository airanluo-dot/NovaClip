using System.Diagnostics;
using static NovaClip.App.BrowserPublicVideoRoute;

namespace NovaClip.App;

// WebView can deliver the cancellation of the host navigation on either side of
// the outgoing document's competing NavigationStarting notification.
internal sealed class BrowserNavigationIntent(string? source, Uri target, Uri? previousTarget = null)
{
    private readonly Uri? _outgoing = Uri.TryCreate(source, UriKind.Absolute, out var uri) ? uri : null;
    private long? _cancelledAt;
    private bool _suppressed;
    private bool _retried;

    public Uri Target { get; } = target;
    public ulong? NavigationId { get; private set; }
    public ulong? ActiveId => _cancelledAt is null ? NavigationId : null;

    public bool OwnsStart(ulong id, Uri destination)
    {
        if (NavigationId == id) return true;
        if (NavigationId.HasValue || !Target.AbsoluteUri.Equals(destination.AbsoluteUri, StringComparison.Ordinal)) return false;
        NavigationId = id;
        return true;
    }

    public bool SuppressOutgoing(string? initiator, Uri destination, bool userInitiated)
    {
        if (!Uri.TryCreate(initiator, UriKind.Absolute, out var origin) ||
            !IsDepartingVideo(origin) || !SameVideoPart(origin, destination) ||
            SameVideoPart(Target, destination)) return false;
        if (userInitiated)
        {
            // WebView can mark a language rewrite of the departing video as a
            // user gesture. Both paths above are already verified public routes.
            var from = origin.Segments[1];
            var to = destination.Segments[1];
            if ((!NavigationId.HasValue && !_retried) || from == to || from == "s/" || to == "s/") return false;
        }
        // A cancellation without a competing start restores the original page.
        // Only associate an immediately following callback with that cancellation.
        if (_cancelledAt is long timestamp && Stopwatch.GetElapsedTime(timestamp) > TimeSpan.FromSeconds(1)) return false;
        _suppressed = true;
        return true;
    }

    public bool SuppressCompetingStart(ulong id, string? source, Uri destination, bool userInitiated,
        bool redirected, bool newDocument, bool reload = false) =>
        id != NavigationId && !redirected && (newDocument || reload) &&
        SuppressOutgoing(source, destination, userInitiated || reload);

    // A native completion can succeed while the outgoing document is still
    // current. The last target for this ID includes any server redirects.
    public bool TakeUncommittedRetry(ulong id, string? source, Uri? nativeTarget)
    {
        if (NavigationId != id || _retried || nativeTarget is null ||
            !Uri.TryCreate(source, UriKind.Absolute, out var actual) || !IsDepartingVideo(actual) ||
            SameVideoPart(actual, Target) || SameVideoPart(actual, nativeTarget)) return false;
        BeginRetry();
        return true;
    }

    public bool ObserveInterruption(ulong id, string? survivingSource)
    {
        if (NavigationId != id || _retried ||
            !Uri.TryCreate(survivingSource, UriKind.Absolute, out var current) || !IsDepartingVideo(current))
            return false;
        _cancelledAt = Stopwatch.GetTimestamp();
        return true;
    }

    public bool TakeRetry()
    {
        if (!_cancelledAt.HasValue || !_suppressed || _retried) return false;
        BeginRetry();
        return true;
    }

    private void BeginRetry()
    {
        _retried = true;
        _suppressed = false;
        _cancelledAt = null;
        NavigationId = null;
    }

    public void NoteSupersededStart() => _suppressed = true;

    private bool IsDepartingVideo(Uri uri) =>
        (_outgoing is not null && SameVideoPart(_outgoing, uri)) ||
        (previousTarget is not null && SameVideoPart(previousTarget, uri));
}

// Issue only the latest address queued on this dispatcher turn. Before sending
// a second address, correlate the previous host call with its native start ID.
internal sealed class BrowserAddressNavigation
{
    private BrowserNavigationIntent? _pending;
    private BrowserNavigationIntent? _unacknowledged;
    private BrowserNavigationIntent? _timedOut;
    private readonly HashSet<ulong> _supersededIds = [];

    public BrowserNavigationIntent? Current { get; private set; }
    public BrowserNavigationIntent? WaitingFor => _pending is null ? null : _unacknowledged;
    public bool HasPending => _pending is not null;

    public BrowserNavigationIntent Request(string? source, Uri target)
    {
        if (Current?.ActiveId is ulong oldId) _supersededIds.Add(oldId);
        return Current = _pending = new BrowserNavigationIntent(source, target, Current?.Target);
    }

    public BrowserNavigationIntent? TakeForDispatch()
    {
        if (_unacknowledged is not null) return null;
        var latest = _pending;
        _pending = null;
        return _unacknowledged = latest;
    }

    public bool RejectSupersededStart(ulong id, Uri destination, bool redirected = false)
    {
        if (_supersededIds.Contains(id)) return true;
        if (redirected || Current?.NavigationId == id) return false;
        if (_unacknowledged?.OwnsStart(id, destination) == true)
        {
            var issued = _unacknowledged;
            _unacknowledged = null;
            if (ReferenceEquals(issued, Current)) return false;
            _supersededIds.Add(id);
            return true;
        }
        if (_timedOut?.OwnsStart(id, destination) == true)
        {
            _timedOut = null;
            _supersededIds.Add(id);
            return true;
        }
        return false;
    }

    public bool AcknowledgeSameDocument(Uri source)
    {
        if (_unacknowledged is not { } issued || !source.AbsoluteUri.Equals(issued.Target.AbsoluteUri, StringComparison.Ordinal))
            return false;
        _unacknowledged = null;
        if (ReferenceEquals(Current, issued)) FinishCurrent();
        return true;
    }

    public bool IsSupersededCompletion(ulong id) => _supersededIds.Remove(id);

    public void ScheduleRetry(BrowserNavigationIntent intent)
    {
        if (ReferenceEquals(Current, intent)) _pending = intent;
    }

    public bool CanCommit(ulong id) => Current is null || Current.NavigationId == id;

    public bool ReleaseUnacknowledged(BrowserNavigationIntent expected)
    {
        if (!ReferenceEquals(WaitingFor, expected)) return false;
        _timedOut = _unacknowledged;
        _unacknowledged = null;
        return true;
    }

    public void YieldToPageNavigation()
    {
        if (Current?.ActiveId is ulong oldId) _supersededIds.Add(oldId);
        if (_unacknowledged is not null) _timedOut = _unacknowledged;
        Current = _pending = _unacknowledged = null;
    }

    public void FinishCurrent() => Current = _pending = _unacknowledged = _timedOut = null;

    public void Reset()
    {
        FinishCurrent();
        _supersededIds.Clear();
    }
}
