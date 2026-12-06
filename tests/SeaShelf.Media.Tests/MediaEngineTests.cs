using System.Text;
using SeaShelf.Infrastructure;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media.Tests;

public sealed class MediaEngineTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("SeaShelf-media-").FullName;
    private readonly PhysicalFileSystem fileSystem = new();
    private readonly MediaTextEncoding encoding = new();

    [Fact]
    public async Task DiscoversSameBaseSubtitlesWithSupportedSuffixes()
    {
        foreach (var name in new[] { "片名.SRT", "片名.chs.ass", "片名.cht.ssa", "片名.en.vtt", "片名.ZH.srt",
            "别的片名.srt", "片名.fr.srt", "片名.zh.extra.srt", "片名.zh.txt" })
            File.WriteAllText(Path.Combine(root, name), "text");
        Directory.CreateDirectory(Path.Combine(root, "片名.ass"));

        var subtitles = await new SubtitleLoader(fileSystem, encoding, root)
            .DiscoverAsync(Path.Combine(root, "片名.mkv"));

        Assert.Equal(5, subtitles.Count);
        Assert.Equal(new string?[] { null, "chs", "cht", "en", "zh" },
            subtitles.Select(item => item.Language).OrderBy(language => language, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginalUtf8SubtitleIsPlayableWithoutWritingCache(bool bom)
    {
        var path = Path.Combine(root, "电影.srt");
        File.WriteAllText(path, new string('a', 4095) + "字幕", new UTF8Encoding(bom));
        var cache = Path.Combine(root, "cache");
        var loader = new SubtitleLoader(fileSystem, encoding, cache);

        Assert.Equal(path, await loader.PrepareAsync(new ExternalSubtitle(path, null)));
        Assert.False(Directory.Exists(cache));
        await Assert.ThrowsAsync<FileNotFoundException>(() => loader.PrepareAsync(new ExternalSubtitle(path + ".missing", null)));
    }

    [Fact]
    public async Task ConvertsGbkSubtitlesAtomicallyAndInvalidatesWhenSourceStampChanges()
    {
        var path = Path.Combine(root, "电影.chs.ass");
        var gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        var original = gbk.GetBytes("简体字幕");
        File.WriteAllBytes(path, original);
        var cache = Path.Combine(root, "cache");
        var loader = new SubtitleLoader(fileSystem, encoding, cache);
        var subtitle = new ExternalSubtitle(path, "chs");

        var first = await loader.PrepareAsync(subtitle);
        Assert.Equal("简体字幕", File.ReadAllText(first));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(first, await loader.PrepareAsync(subtitle));

        File.WriteAllText(path, "更新字幕", gbk);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        var second = await loader.PrepareAsync(subtitle);
        Assert.NotEqual(first, second);
        Assert.Equal("更新字幕", File.ReadAllText(second));
        Assert.Empty(Directory.GetFiles(cache, "*.tmp"));
    }

    [Fact]
    public async Task ProbeParsesFormatsDimensionsAndTracksAndPassesPathLiterally()
    {
        var path = Path.Combine(root, "电影 & 空格.mkv");
        var executor = new Executor((request, timeout, _) =>
        {
            Assert.Equal("ffprobe.exe", request.FileName);
            Assert.Equal(path, request.Arguments.Last());
            Assert.Equal(TimeSpan.FromSeconds(30), timeout);
            return new ProcessOutput(0, """
                {"format":{"duration":"12.3455","format_name":"matroska,webm"},"streams":[
                  {"codec_type":"video","codec_name":"mjpeg","width":32,"height":32,"disposition":{"attached_pic":1}},
                  {"codec_type":"video","codec_name":"hevc","width":1920,"height":1080},
                  {"codec_type":"audio","codec_name":"aac","index":2,"tags":{"language":"zho","title":"Main"}},
                  {"codec_type":"subtitle","codec_name":"ass","index":3,"tags":{"language":"eng"}}]}
                """, "");
        });

        var result = await new MediaProbe(executor, "ffprobe.exe").ProbeAsync(path);
        Assert.Equal(12346, result.DurationMs);
        Assert.Equal(1920, result.Width);
        Assert.Equal(1080, result.Height);
        Assert.Equal("matroska,webm", result.Container);
        Assert.Equal("hevc", result.VideoCodec);
        Assert.Equal("aac", result.AudioCodec);
        Assert.Equal("#2 Main · zho · aac", Assert.Single(result.AudioTracks));
        Assert.Equal("#3 eng · ass", Assert.Single(result.SubtitleTracks));
    }

    [Theory]
    [InlineData(0, "{", MediaProbeFailure.MalformedOutput)]
    [InlineData(2, "{}", MediaProbeFailure.ProcessExit)]
    public async Task ProbeClassifiesProcessAndParsingFailures(int exitCode, string stdout, MediaProbeFailure failure)
    {
        var probe = new MediaProbe(new Executor((_, _, _) => new ProcessOutput(exitCode, stdout, "secret")), "probe");
        var error = await Assert.ThrowsAsync<MediaProbeException>(() => probe.ProbeAsync(Path.Combine(root, "a.mp4")));
        Assert.Equal(failure, error.Failure);
        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public async Task ProbeToleratesMissingFieldsAndKeepsTimeoutAndCancellationDistinct()
    {
        var path = Path.Combine(root, "a.mp4");
        var probe = new MediaProbe(new Executor((_, _, _) => new ProcessOutput(0, "{}", "")), "probe");
        var result = await probe.ProbeAsync(path);
        Assert.Null(result.DurationMs);
        Assert.Null(result.Width);
        Assert.Empty(result.AudioTracks);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            new MediaProbe(new Executor((_, _, _) => throw new TimeoutException()), "probe").ProbeAsync(path));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ProbeAsync(path, new CancellationToken(true)));
    }

    [Fact]
    public async Task ThumbnailCachesPerPositionAndFileVersion()
    {
        var path = Path.Combine(root, "片名.mkv");
        File.WriteAllText(path, "sample");
        var cache = Path.Combine(root, "cache");
        var calls = 0;
        var runner = new Executor((request, _, _) =>
        {
            calls++;
            Assert.Contains(calls == 2 ? "3" : "1.501", request.Arguments);
            Assert.EndsWith(".tmp.jpg", request.Arguments.Last());
            File.WriteAllText(request.Arguments.Last(), "frame");
            return new ProcessOutput(0, "", "");
        });
        var extractor = new ThumbnailExtractor(runner, fileSystem, "ffmpeg", cache);
        var first = await extractor.ExtractAsync(path, 1501);
        Assert.NotNull(first);
        Assert.Equal(first, await extractor.ExtractAsync(path, 1501));
        Assert.Equal(1, calls);
        Assert.NotEqual(first, await extractor.ExtractAsync(path, 3000));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        Assert.NotEqual(first, await extractor.ExtractAsync(path, 1501));
        Assert.Equal(3, calls);
        Assert.Empty(Directory.GetFiles(cache, "*.tmp.jpg"));
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, true, false)]
    [InlineData(0, true, true)]
    public async Task ThumbnailNeverPublishesNoFrameFailureOrCancellation(int code, bool write, bool cancel)
    {
        var source = Path.Combine(root, "film.mkv");
        File.WriteAllText(source, "source");
        var cache = Path.Combine(root, "cache");
        using var cancellation = new CancellationTokenSource();
        var runner = new Executor((request, _, _) =>
        {
            if (write)
                File.WriteAllText(request.Arguments.Last(), "partial");
            if (cancel)
                cancellation.Cancel();
            return new ProcessOutput(code, "", "");
        });
        var extractor = new ThumbnailExtractor(runner, fileSystem, "ffmpeg", cache);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extractor.ExtractAsync(source, 0, cancellation.Token));
        else
            Assert.Null(await extractor.ExtractAsync(source, 0, cancellation.Token));
        Assert.Empty(Directory.GetFiles(cache));
    }

    [Theory]
    [InlineData(65001)]
    [InlineData(936)]
    public async Task ExternalLyricsTakePrecedenceAndSupportMultipleTimestamps(int codePage)
    {
        var audio = Path.Combine(root, "album song.flac");
        var textEncoding = codePage == 65001 ? new UTF8Encoding(true) : CodePagesEncodingProvider.Instance.GetEncoding(codePage)!;
        File.WriteAllText(Path.ChangeExtension(audio, ".lrc"), "[00:10.05][00:01]歌词\n[00:03.125]下一行", textEncoding);
        var parser = new LyricsParser(fileSystem, encoding, new Tags("[00:00]Embedded"));
        var lyrics = Assert.IsType<Lyrics>(await parser.LoadAsync(audio));

        Assert.Equal(new[] { 1000d, 3125d, 10050d }, lyrics.Lines.Select(line => line.At.TotalMilliseconds));
        Assert.Equal(new[] { "歌词", "下一行", "歌词" }, lyrics.Lines.Select(line => line.Text));
        Assert.Null(LyricsParser.FindLine(lyrics, TimeSpan.FromMilliseconds(999)));
        Assert.Equal(0, LyricsParser.FindLine(lyrics, TimeSpan.FromSeconds(1)));
        Assert.Equal(1, LyricsParser.FindLine(lyrics, TimeSpan.FromSeconds(9)));
        Assert.Equal(2, LyricsParser.FindLine(lyrics, TimeSpan.FromSeconds(11)));
    }

    [Fact]
    public async Task UnreadableOrUntimedLyricsFallBackToEmbedded()
    {
        var audio = Path.Combine(root, "file.flac");
        var lrc = Path.ChangeExtension(audio, ".lrc");
        var parser = new LyricsParser(fileSystem, encoding, new Tags("[offset:-500]\n[00:01]Embedded"));
        File.WriteAllBytes(lrc, [0x81]);
        var embedded = Assert.IsType<Lyrics>(await parser.LoadAsync(audio));
        Assert.Equal(new LyricsLine(TimeSpan.FromMilliseconds(500), "Embedded"), Assert.Single(embedded.Lines));
        File.WriteAllText(lrc, "[ar:Artist]\nuntimed");
        Assert.Null(await new LyricsParser(fileSystem, encoding, new Tags(null)).LoadAsync(audio));
        File.WriteAllText(lrc, "");
        Assert.Null(await new LyricsParser(fileSystem, encoding, new Tags(null)).LoadAsync(audio));
    }

    [Fact]
    public async Task TagLibReadsActualWaveTagsCoverLyricsAndMissingFieldsWithoutWriting()
    {
        var path = Path.Combine(root, "music.wav");
        WriteWave(path);
        var reader = new TagReader(fileSystem);
        var untagged = Assert.IsType<MusicTag>(await reader.ReadAsync(path));
        Assert.Null(untagged.Title);
        Assert.Null(untagged.Track);
        Assert.Null(untagged.EmbeddedCover);
        Assert.Equal(100, untagged.DurationMs);

        var picture = new byte[] { 1, 2, 3 };
        using (var wave = TagLib.File.Create(path))
        {
            var tag = wave.GetTag(TagLib.TagTypes.Id3v2, true);
            tag.Title = "标题";
            tag.Performers = ["曲目艺术家"];
            tag.AlbumArtists = ["专辑艺术家"];
            tag.Album = "专辑";
            tag.Year = 2024;
            tag.Disc = 2;
            tag.Track = 7;
            tag.Lyrics = "[00:00]歌词";
            tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(picture))
                { Type = TagLib.PictureType.FrontCover, MimeType = "image/png" }];
            wave.Save();
        }

        var before = File.ReadAllBytes(path);
        var result = Assert.IsType<MusicTag>(await reader.ReadAsync(path));
        Assert.Equal("标题", result.Title);
        Assert.Equal("曲目艺术家", result.Artist);
        Assert.Equal("专辑艺术家", result.AlbumArtist);
        Assert.Equal("专辑", result.Album);
        Assert.Equal(2024, result.Year);
        Assert.Equal(2, result.Disc);
        Assert.Equal(7, result.Track);
        Assert.Equal("[00:00]歌词", result.EmbeddedLyrics);
        Assert.Equal(picture, result.EmbeddedCover);
        Assert.Equal(before, File.ReadAllBytes(path));
        File.WriteAllText(path, "broken");
        Assert.Null(await reader.ReadAsync(path));
    }

    private static void WriteWave(string path)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + 1600);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(8000);
        writer.Write(16000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(1600);
        writer.Write(new byte[1600]);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private sealed class Executor(Func<ProcessRequest, TimeSpan, CancellationToken, ProcessOutput> execute) : IProcessExecutor
    {
        public Task<ProcessOutput> ExecuteAsync(ProcessRequest request, TimeSpan timeout, CancellationToken ct = default) =>
            Task.FromResult(execute(request, timeout, ct));
    }

    private sealed class Tags(string? lyrics) : IMusicTagReader
    {
        public Task<MusicTag?> ReadAsync(string filePath, CancellationToken ct = default) =>
            Task.FromResult<MusicTag?>(new MusicTag(null, null, null, null, null, null, null, null, null, lyrics));
    }
}
