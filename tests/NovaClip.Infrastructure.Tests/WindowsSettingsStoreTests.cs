using NovaClip.App;
using NovaClip.Core;
using Xunit;

namespace NovaClip.Infrastructure.Tests;

public sealed class WindowsSettingsStoreTests
{
    [Fact]
    public async Task MissingCustomFfmpegDoesNotPreventSavingOtherPreferences()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            var settings = new WindowsSettingsStore(path) { FfmpegPath = Path.Combine(directory.FullName, "ffmpeg.exe"), Theme = "Dark" };
            settings.Save();
            var loaded = new WindowsSettingsStore(path);
            await loaded.LoadAsync();
            Assert.Equal(settings.FfmpegPath, loaded.FfmpegPath);
            Assert.Equal("Dark", loaded.Theme);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task NewInstallsUseStableAndExistingPreviewSelectionSurvives()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            var settings = new WindowsSettingsStore(path);
            await settings.LoadAsync();
            Assert.Equal(UpdateChannel.Stable, settings.UpdateChannel);
            settings.UpdateChannel = UpdateChannel.Preview;
            settings.Save();

            var existing = new WindowsSettingsStore(path);
            await existing.LoadAsync();
            Assert.Equal(UpdateChannel.Preview, existing.UpdateChannel);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task FutureSchemaSurvivesAnAutomaticSave()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            var futureSettings = """{"SchemaVersion":999,"UpdateChannel":"Future","UserPreference":42}""";
            await File.WriteAllTextAsync(path, futureSettings);
            var loaded = new WindowsSettingsStore(path);
            await loaded.LoadAsync();
            Assert.Throws<InvalidDataException>(loaded.Save);
            Assert.Equal(futureSettings, await File.ReadAllTextAsync(path));
        }
        finally { directory.Delete(true); }
    }
}
