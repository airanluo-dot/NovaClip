using Microsoft.Data.Sqlite;
using NovaClip.Core;
using NovaClip.Infrastructure;
using Xunit;

namespace NovaClip.Infrastructure.Tests;

public sealed class SqliteRepositoryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unreadable database")]
    public async Task RestoresTheLastHealthyBackupWhenDatabaseIsDamaged(string? content)
    {
        var root = Directory.CreateTempSubdirectory();
        var database = Path.Combine(root.FullName, "novaclip.db");
        try
        {
            using var repository = new SqliteDownloadTaskRepository(database);
            await repository.InitializeAsync();
            var snapshot = CreateSnapshot();
            await repository.UpsertAsync(snapshot);
            await repository.AddAsync(snapshot);
            await repository.InitializeAsync();
            if (content is null) File.Delete(database);
            else await File.WriteAllTextAsync(database, content);

            await repository.InitializeAsync();

            Assert.Equal(snapshot, await repository.GetAsync(snapshot.Id));
            Assert.Equal(snapshot, Assert.Single(await ((IHistoryRepository)repository).GetAllAsync()));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task MigratesVersionThreeWithoutLosingFailedDownloadsOrHistory()
    {
        var root = Directory.CreateTempSubdirectory();
        var database = Path.Combine(root.FullName, "novaclip.db");
        try
        {
            using var repository = new SqliteDownloadTaskRepository(database);
            await repository.InitializeAsync();
            var original = CreateSnapshot() with { State = DownloadTaskState.Failed, ErrorCode = "DOWNLOAD_FAILED" };
            await repository.UpsertAsync(original);
            await repository.AddAsync(original);
            using (var connection = new SqliteConnection($"Data Source={database};Pooling=false"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    ALTER TABLE DownloadTasks DROP COLUMN FailedDuring;
                    ALTER TABLE DownloadHistory DROP COLUMN FailedDuring;
                    UPDATE SchemaVersion SET Version = 3;
                    """;
                command.ExecuteNonQuery();
            }

            await repository.InitializeAsync();
            Assert.Equal(original, await repository.GetAsync(original.Id));
            Assert.Equal(original, Assert.Single(await ((IHistoryRepository)repository).GetAllAsync()));
            var updated = original with { UpdatedAt = original.UpdatedAt.AddSeconds(1), FailedDuring = DownloadTaskState.Merging };
            await repository.UpsertAsync(updated);
            await repository.AddAsync(updated);
            Assert.Equal(updated, await repository.GetAsync(updated.Id));
            Assert.Equal(updated, Assert.Single(await ((IHistoryRepository)repository).GetAllAsync()));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task MalformedRowDoesNotHideLaterPages()
    {
        var root = Directory.CreateTempSubdirectory();
        var database = Path.Combine(root.FullName, "novaclip.db");
        try
        {
            using var repository = new SqliteDownloadTaskRepository(database);
            await repository.InitializeAsync();
            var snapshot = CreateSnapshot();
            await repository.UpsertAsync(snapshot);
            await repository.UpsertAsync(snapshot with { Id = Guid.NewGuid(), UpdatedAt = snapshot.UpdatedAt.AddMinutes(-1) });
            using (var connection = new SqliteConnection($"Data Source={database};Pooling=false"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO DownloadTasks (Id, PageUrl, Title, Status, CreatedAt, UpdatedAt, OutputPath)
                    VALUES ('bad', '', '', 0, '', 'invalid', '');
                    """;
                command.ExecuteNonQuery();
            }

            var first = await repository.GetPageAsync(1);
            Assert.Equal(snapshot, Assert.Single(first.Items));
            Assert.True(first.HasMore);
            var second = await repository.GetPageAsync(1, first.NextUpdatedAt, first.NextId);
            Assert.Single(second.Items);
            Assert.False(second.HasMore);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task PreviousRunCannotOverwriteRetriedTaskAfterClockChange()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var repository = new SqliteDownloadTaskRepository(Path.Combine(root.FullName, "novaclip.db"));
            await repository.InitializeAsync();
            var previous = CreateSnapshot();
            var retried = previous with { RunId = previous.RunId + 1, UpdatedAt = previous.UpdatedAt.AddMinutes(-1) };
            await repository.UpsertAsync(previous);
            await repository.UpsertAsync(retried);
            await repository.UpsertAsync(previous);
            Assert.Equal(retried, await repository.GetAsync(previous.Id));
        }
        finally { root.Delete(true); }
    }

    private static DownloadTaskSnapshot CreateSnapshot() => new()
    {
        Id = Guid.NewGuid(), PageUrl = "https://example.test", Title = "fixture",
        OutputPath = "output.mp4", State = DownloadTaskState.Completed,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, RunId = 1
    };

    [Fact]
    public async Task KeysetPaginationReturnsStableNonOverlappingPages()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "NovaClipTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = Path.Combine(root, "novaclip.db");
        var repository = new SqliteDownloadTaskRepository(database);
        try
        {
            await repository.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var snapshots = Enumerable.Range(0, 5).Select(index => new DownloadTaskSnapshot
            {
                Id = Guid.NewGuid(),
                PageUrl = "https://www.bilibili.com/video/BV1TEST",
                Title = "fixture-" + index,
                State = DownloadTaskState.Completed,
                CreatedAt = now.AddMinutes(index),
                UpdatedAt = now.AddMinutes(index),
                OutputPath = Path.Combine(root, "fixture-" + index + ".mp4")
            }).ToArray();

            foreach (var snapshot in snapshots)
            {
                await repository.UpsertAsync(snapshot);
                await Task.Delay(2);
            }

            var first = await repository.GetPageAsync(2);
            Assert.Equal(2, first.Items.Count);
            Assert.True(first.HasMore);
            Assert.NotNull(first.NextId);
            Assert.NotNull(first.NextUpdatedAt);

            var second = await repository.GetPageAsync(
                2,
                first.NextUpdatedAt,
                first.NextId);
            Assert.Equal(2, second.Items.Count);
            Assert.True(second.HasMore);
            Assert.Empty(first.Items.Select(item => item.Id).Intersect(second.Items.Select(item => item.Id)));

            var third = await repository.GetPageAsync(
                2,
                second.NextUpdatedAt,
                second.NextId);
            Assert.Single(third.Items);
            Assert.False(third.HasMore);
        }
        finally
        {
            repository.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
