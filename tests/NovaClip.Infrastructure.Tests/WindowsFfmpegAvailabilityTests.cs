using NovaClip.App;
using Xunit;

namespace NovaClip.Infrastructure.Tests;

public sealed class WindowsFfmpegAvailabilityTests
{
    [Fact]
    public async Task ExistingUnusableExecutableFailsPreflight()
    {
        var path = Path.GetTempFileName();
        try
        {
            var ffmpeg = new WindowsFfmpegService(new WindowsSettingsStore { FfmpegPath = path });
            Assert.Equal(path, ffmpeg.Locate());
            Assert.False(await ffmpeg.CheckAvailabilityAsync());
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("ffmpeg version 8.0", true)]
    [InlineData("different tool version 1.0", false)]
    public async Task VersionProbeRecognizesFfmpeg(string banner, bool expected)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, $"#!/bin/sh\necho '{banner}'\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var ffmpeg = new WindowsFfmpegService(new WindowsSettingsStore { FfmpegPath = path });
            Assert.Equal(expected, await ffmpeg.CheckAvailabilityAsync());
        }
        finally { File.Delete(path); }
    }
}
