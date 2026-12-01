using NovaClip.App;
using Xunit;

namespace NovaClip.Infrastructure.Tests;

public sealed class StartupDiagnosticsTests
{
    [Fact]
    public void RedactsEveryCookieValueAndPreservesFollowingLines()
    {
        var diagnostic = "Cookie: first=one; second=two; third=three\r\nRetrying request";
        Assert.Equal("Cookie=[REDACTED]\r\nRetrying request", StartupDiagnostics.Redact(diagnostic));
    }
}
