using System.Diagnostics;
using SeaShelf.Domain;
using SeaShelf.Infrastructure;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Media.Tests;

public sealed class FfmpegIntegrationTests
{
    [FfmpegFact]
    [Trait("Category", "ExternalIntegration")]
    public async Task ProbesGeneratedMovieAndExtractsValidJpeg()
    {
        var bin = Environment.GetEnvironmentVariable("SEASHELF_FFMPEG_BIN")!;
        var ffmpeg = Path.Combine(bin, "ffmpeg.exe");
        var ffprobe = Path.Combine(bin, "ffprobe.exe");
        var directory = Directory.CreateTempSubdirectory("SeaShelf-ffmpeg-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var runner = new RealToolExecutor();
        try
        {
            var source = Path.Combine(directory.FullName, "真实 sample.mkv");
            var subtitles = Path.Combine(directory.FullName, "sample.srt");
            await File.WriteAllTextAsync(subtitles, "1\n00:00:00,000 --> 00:00:01,000\nSubtitle\n", ct);
            var process = await runner.ExecuteAsync(new ProcessRequest(ffmpeg, ["-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=10:duration=2", "-f", "lavfi", "-i",
                "sine=frequency=440:duration=2", "-i", subtitles, "-c:v", "mpeg4", "-c:a", "pcm_s16le",
                "-c:s", "srt", "-y", source]), TimeSpan.FromSeconds(20), ct);
            Assert.True(process.ExitCode == 0, process.StandardError);

            var probe = await new MediaProbe(runner, ffprobe).ProbeAsync(source, ct);
            Assert.Equal(160, probe.Width);
            Assert.Equal(90, probe.Height);
            Assert.Equal("mpeg4", probe.VideoCodec);
            Assert.Equal("pcm_s16le", probe.AudioCodec);
            Assert.Contains("subrip", Assert.Single(probe.SubtitleTracks));
            Assert.InRange(probe.DurationMs ?? 0, 1990, 2010);

            var thumbnails = Path.Combine(directory.FullName, "thumbs");
            var extractor = new ThumbnailExtractor(runner, new PhysicalFileSystem(), ffmpeg, thumbnails);
            var path = await extractor.ExtractAsync(source, 500, ct);
            Assert.NotNull(path);
            var jpeg = await File.ReadAllBytesAsync(path, ct);
            Assert.True(jpeg.AsSpan().StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }));
            Assert.True(jpeg.AsSpan().EndsWith(new byte[] { 0xFF, 0xD9 }));
            Assert.Equal(path, await extractor.ExtractAsync(source, 500, ct));
            Assert.Null(await extractor.ExtractAsync(source, 4000, ct));
            Assert.Single(Directory.GetFiles(thumbnails));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [FfmpegFact]
    [Trait("Category", "ExternalIntegration")]
    public async Task VlcSwitchesEmbeddedAudioAndSubtitleTracksAndLoadsAnExternalSubtitle()
    {
        var bin = Environment.GetEnvironmentVariable("SEASHELF_FFMPEG_BIN")!;
        var directory = Directory.CreateTempSubdirectory("SeaShelf-vlc-tracks-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = deadline.Token;
        try
        {
            var source = Path.Combine(directory.FullName, "电影 #音轨.mkv");
            var embedded = Path.Combine(directory.FullName, "internal.srt");
            var external = Path.Combine(directory.FullName, "电影 #音轨.zh.srt");
            const string subtitle = """
                1
                00:00:00,000 --> 00:00:04,000
                字幕

                """;
            await File.WriteAllTextAsync(embedded, subtitle, ct);
            await File.WriteAllTextAsync(external, subtitle, ct);
            var process = await new RealToolExecutor().ExecuteAsync(new ProcessRequest(Path.Combine(bin, "ffmpeg.exe"),
                ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=10:duration=6",
                    "-f", "lavfi", "-i", "sine=frequency=440:duration=6", "-f", "lavfi", "-i", "sine=frequency=550:duration=6",
                    "-i", embedded, "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-c:v", "mpeg4",
                    "-c:a", "pcm_s16le", "-c:s", "srt", "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=jpn",
                    "-metadata:s:s:0", "language=eng", "-y", source]), TimeSpan.FromSeconds(20), ct);
            Assert.True(process.ExitCode == 0, process.StandardError);

            using var host = new VlcHost(new DummyOutputFactory(), null, new PlaybackSettings { HardwareDecoding = false });
            var opened = await host.Video.OpenAsync(2, source, ct);
            Assert.True(opened.IsSuccess, opened.Error);
            var attached = host.Video.AttachExternalSubtitle(external);
            Assert.True(attached.IsSuccess, attached.Error);
            var started = await host.Video.PlayAsync(ct);
            Assert.True(started.IsSuccess, started.Error);

            using var trackDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            trackDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            while ((host.Video.GetAudioTracks().Count < 2 || host.Video.GetSubtitleTracks().Count < 2)
                && !trackDeadline.IsCancellationRequested)
                await Task.Delay(50, ct);

            var audio = host.Video.GetAudioTracks();
            var subtitles = host.Video.GetSubtitleTracks();
            Assert.Equal(2, audio.Count);
            Assert.Equal(2, subtitles.Count);
            Assert.Contains(audio, track => track.Language == "eng");
            Assert.Contains(audio, track => track.Language == "jpn");
            Assert.Contains(subtitles, track => track.Language == "eng");
            Assert.True(host.Video.SelectAudioTrack(audio[1].Id).IsSuccess);
            Assert.All(subtitles, track => Assert.True(host.Video.SelectSubtitle(track.Id).IsSuccess));
            Assert.True(host.Video.SelectSubtitle(null).IsSuccess);
            await host.Video.StopAsync(ct);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class DummyOutputFactory : IVlcFactory
    {
        public IVlcInstance Create(string? libraryDirectory, IReadOnlyList<string> arguments) =>
            new LibVlcFactory().Create(libraryDirectory, [.. arguments, "--aout=adummy", "--vout=vdummy,none"]);
    }

    private sealed class FfmpegFactAttribute : FactAttribute
    {
        public FfmpegFactAttribute()
        {
            var bin = Environment.GetEnvironmentVariable("SEASHELF_FFMPEG_BIN");
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(bin) || !File.Exists(Path.Combine(bin, "ffmpeg.exe"))
                || !File.Exists(Path.Combine(bin, "ffprobe.exe")))
                Skip = "Set SEASHELF_FFMPEG_BIN to a directory containing ffprobe.exe and ffmpeg.exe.";
        }
    }

    private sealed class RealToolExecutor : IProcessExecutor
    {
        public async Task<ProcessOutput> ExecuteAsync(ProcessRequest request, TimeSpan timeout,
            CancellationToken ct = default)
        {
            var startInfo = new ProcessStartInfo(request.FileName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in request.Arguments)
                startInfo.ArgumentList.Add(argument);
            using var process = Process.Start(startInfo)!;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            try
            {
                await process.WaitForExitAsync(deadline.Token);
                return new ProcessOutput(process.ExitCode, await stdout, await stderr);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
        }
    }
}
