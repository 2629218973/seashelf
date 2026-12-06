using System.Runtime.InteropServices;
using SeaShelf.Domain;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media.Tests;

public sealed class VlcIntegrationTests
{
    [WindowsVlcFact]
    [Trait("Category", "ExternalIntegration")]
    public async Task LoadsBundledVlcPluginsAndDecodesGeneratedWaveWithDummyAudioOutput()
    {
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var libraryDirectory = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-" + architecture);
        Assert.True(File.Exists(Path.Combine(libraryDirectory, "libvlc.dll")), libraryDirectory);
        Assert.True(Directory.Exists(Path.Combine(libraryDirectory, "plugins")), libraryDirectory);
        var directory = Directory.CreateTempSubdirectory("SeaShelf-vlc-");
        try
        {
            var audioPath = Path.Combine(directory.FullName, "本地 #测试.wav");
            WriteWave(audioPath);
            using var host = new VlcHost(new DummyAudioFactory(), libraryDirectory, new PlaybackSettings());
            var tick = new TaskCompletionSource<MediaSessionState>(TaskCreationOptions.RunContinuationsAsynchronously);
            var end = new TaskCompletionSource<MediaSessionState>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Audio.PositionChanged += (_, args) =>
            {
                if (args.State.PositionMs > 0 && args.State.DurationMs is not null)
                    tick.TrySetResult(args.State);
            };
            host.Audio.Ended += (_, args) => end.TrySetResult(args.State);

            using var initialization = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var opened = await host.Audio.OpenAsync(1, audioPath, initialization.Token);
            Assert.True(opened.IsSuccess, opened.Error);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var played = await host.Audio.PlayAsync(deadline.Token);
            Assert.True(played.IsSuccess, played.Error);
            var sample = await tick.Task.WaitAsync(deadline.Token);
            Assert.InRange(sample.DurationMs ?? 0, 1490, 1510);
            Assert.False((await end.Task.WaitAsync(deadline.Token)).IsPlaying);
            await host.Audio.StopAsync(deadline.Token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void WriteWave(string path)
    {
        const int sampleRate = 16000;
        const short blockAlign = 2;
        const int sampleCount = sampleRate * 3 / 2;
        const int dataSize = sampleCount * blockAlign;
        using var output = new BinaryWriter(File.Create(path));
        output.Write("RIFF"u8);
        output.Write(36 + dataSize);
        output.Write("WAVEfmt "u8);
        output.Write(16);
        output.Write((short)1);
        output.Write((short)1);
        output.Write(sampleRate);
        output.Write(sampleRate * blockAlign);
        output.Write(blockAlign);
        output.Write((short)16);
        output.Write("data"u8);
        output.Write(dataSize);
        for (var i = 0; i < sampleCount; i++)
            output.Write((short)(Math.Sin(2 * Math.PI * 440 * i / sampleRate) * 1000));
    }

    private sealed class DummyAudioFactory : IVlcFactory
    {
        public IVlcInstance Create(string? libraryDirectory, IReadOnlyList<string> arguments) =>
            new LibVlcFactory().Create(libraryDirectory, [.. arguments, "--aout=adummy"]);
    }

    private sealed class WindowsVlcFactAttribute : FactAttribute
    {
        public WindowsVlcFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
                Skip = "The bundled VLC plugins are native Windows components.";
        }
    }
}
