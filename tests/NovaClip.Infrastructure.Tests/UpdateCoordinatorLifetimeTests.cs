using NovaClip.Core;
using NovaClip.App;
using Xunit;

namespace NovaClip.Infrastructure.Tests
{
    public sealed class UpdateCoordinatorLifetimeTests
    {
        [Fact]
        public async Task DisposeDuringCheckKeepsCancellationSourceAliveUntilCompletion()
        {
            var service = new HeldUpdateService();
            var coordinator = CreateCoordinator(service);
            var pending = coordinator.CheckAsync();
            coordinator.Dispose();
            coordinator.Stop();
            Assert.True(service.Token.IsCancellationRequested);
            service.Finish.SetResult(null);
            Assert.Null(await pending);
            coordinator.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => coordinator.CheckAsync());
        }

        [Fact]
        public async Task ConcurrentChecksDrainAfterDisposal()
        {
            var service = new HeldUpdateService();
            using var coordinator = CreateCoordinator(service);
            var checks = Enumerable.Range(0, 8).Select(_ => coordinator.CheckAsync()).ToArray();
            coordinator.Dispose();
            service.Finish.SetResult(null);
            await Task.WhenAll(checks);
        }

        [Fact]
        public async Task CheckUsesInjectedApplicationVersion()
        {
            var service = new HeldUpdateService();
            using var coordinator = CreateCoordinator(service);
            var pending = coordinator.CheckAsync();
            Assert.Equal("1.0.0-beta.9", service.Version);
            service.Finish.SetResult(null);
            Assert.Null(await pending);
        }

        [Fact]
        public async Task OlderCheckCannotOverwriteANewerCheck()
        {
            var service = new HeldUpdateService();
            using var coordinator = CreateCoordinator(service);
            var firstResponse = service.Finish;
            var first = coordinator.CheckAsync();
            service.Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = coordinator.CheckAsync();
            var newer = new AppUpdateInfo("3.0.0", false, null, null, []);
            var older = new AppUpdateInfo("2.0.0", false, null, null, []);

            service.Finish.SetResult(newer);
            Assert.Same(newer, await second);
            firstResponse.SetResult(older);
            Assert.Same(older, await first);
            Assert.Same(newer, coordinator.LatestUpdate);
        }

        private static WindowsUpdateCoordinator CreateCoordinator(IUpdateService service) =>
            new(service, new WindowsSettingsStore(), "1.0.0-beta.9", true, () => { });

        private sealed class HeldUpdateService : IUpdateService
        {
            public TaskCompletionSource<AppUpdateInfo?> Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken Token;
            public string? Version;
            public Task<AppUpdateInfo?> CheckForUpdateAsync(string version, UpdateChannel channel, CancellationToken cancellationToken = default)
            { Token = cancellationToken; Version = version; return Finish.Task; }
            public Task<string> DownloadAssetAsync(AppUpdateAsset asset, string path, IProgress<double>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }
    }
}
