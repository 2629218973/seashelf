using System.IO.Compression;
using SeaShelf.Domain;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace SeaShelf.Infrastructure.Tests;

public sealed class LoggingTests
{
    [Fact]
    public void WritesSafeStructuredEventsWithStableIdsAndRedactedStack()
    {
        var sink = new TestSink();
        using var output = new LoggerConfiguration().MinimumLevel.Warning().WriteTo.Sink(sink).CreateLogger();
        var redactor = new LogRedactor();
        redactor.RegisterSecret("literal+test/key");
        var clock = new FixedClock();
        using var logger = new SerilogAppLogger(output, redactor, clock);
        logger.Info("filtered information");
        logger.Warn("item {ItemId} at {Path} token {ApiKey} uri {Request}", 42, @"C:\Users\River\Movie.mkv",
            "arbitrary-secret", new Uri("https://proxy:private-pass@example.test/?api_key=unregistered-query"));
        logger.Warn("api_key={Value} found item {ItemId}", "unregistered-argument", 43);
        logger.Error(CaptureFailure(), "request failed for file {FileId}", 81);

        Assert.Equal([LogEventLevel.Warning, LogEventLevel.Warning, LogEventLevel.Error], sink.Events.Select(e => e.Level));
        var warning = sink.Events[0];
        Assert.Equal(clock.GetUtcNow(), warning.Timestamp);
        Assert.Equal(42, Assert.IsType<ScalarValue>(warning.Properties["ItemId"]).Value);
        Assert.Contains(@"C:\Users\River\Movie.mkv", warning.RenderMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("arbitrary-secret", warning.RenderMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-pass", warning.RenderMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("unregistered-query", warning.RenderMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("unregistered-argument", sink.Events[1].RenderMessage(), StringComparison.Ordinal);
        Assert.Empty(sink.Events[1].Properties);
        var error = sink.Events[2];
        Assert.Null(error.Exception);
        var detail = Assert.IsType<string>(Assert.IsType<ScalarValue>(error.Properties["ErrorDetail"]).Value);
        Assert.Contains(nameof(CaptureFailure), detail, StringComparison.Ordinal);
        Assert.DoesNotContain("literal", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("header-credential", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void FileLoggerUsesDailyFileAndConfiguredRetention()
    {
        using var directory = new TestDirectory();
        var oldDate = DateTime.Today.AddDays(-5);
        var oldLog = Path.Combine(directory.Paths.LogsDirectory, FormattableString.Invariant($"seashelf-{oldDate:yyyyMMdd}.log"));
        File.WriteAllText(oldLog, "old log");
        File.SetLastWriteTime(oldLog, oldDate);
        using (var logger = SerilogAppLogger.CreateFileLogger(directory.Paths,
            new LoggingSettings { MinimumLevel = "Warning", RetainDays = 2 }, new LogRedactor()))
        {
            logger.Info("filtered information");
            logger.Warn("item {ItemId}", 42);
            logger.Error(CaptureFailure(), "recorded error");
        }

        Assert.False(File.Exists(oldLog));
        var log = Path.Combine(directory.Paths.LogsDirectory, FormattableString.Invariant($"seashelf-{DateTime.Today:yyyyMMdd}.log"));
        var text = File.ReadAllText(log);
        Assert.Contains("SeaShelf item 42", text, StringComparison.Ordinal);
        Assert.Contains(nameof(CaptureFailure), text, StringComparison.Ordinal);
        Assert.DoesNotContain("filtered information", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportsOnlyLogsAndAnonymizesProfilePathsOnRequest(bool hideUserName)
    {
        using var directory = new TestDirectory();
        var original = Path.Combine(directory.Paths.LogsDirectory, "seashelf-20261207.log");
        const string message = "File C:\\Users\\River Song\\Video\\film.mkv and file:///C:/Users/River%20Song/film.mkv";
        File.WriteAllText(original, message);
        File.WriteAllText(Path.Combine(directory.Paths.LogsDirectory, "config.json"), "not a log");
        var exporter = new LogExporter(directory.Paths, new PhysicalFileSystem(), new TestLogger(), new FixedClock());

        var result = await exporter.ExportAsync(directory.Root, hideUserName);

        Assert.True(result.IsSuccess);
        using var archive = ZipFile.OpenRead(result.Value!);
        var entry = Assert.Single(archive.Entries);
        Assert.Equal("seashelf-20261207.log", entry.FullName);
        using var reader = new StreamReader(entry.Open());
        var copy = await reader.ReadToEndAsync();
        Assert.Equal(message, File.ReadAllText(original));
        if (hideUserName)
        {
            Assert.DoesNotContain("River", copy, StringComparison.Ordinal);
            Assert.Contains(@"C:\Users\[已隐藏]\Video\film.mkv", copy, StringComparison.Ordinal);
            Assert.Contains("file:///C:/Users/[已隐藏]/film.mkv", copy, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(message, copy);
        }
    }

    [Fact]
    public async Task ReportsFailedExportAndRemovesTemporaryArchive()
    {
        using var directory = new TestDirectory();
        var log = Path.Combine(directory.Paths.LogsDirectory, "seashelf-20261207.log");
        File.WriteAllText(log, "original");
        var files = new TestFileSystem { ReadingFile = _ => throw new UnauthorizedAccessException() };
        var logger = new TestLogger();
        var exporter = new LogExporter(directory.Paths, files, logger, new FixedClock());
        var destination = Path.Combine(directory.Root, "exports");

        var result = await exporter.ExportAsync(destination, hideUserName: false);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Single(logger.Errors);
        Assert.Empty(Directory.GetFiles(destination));
        Assert.Equal("original", File.ReadAllText(log));
    }

    private static Exception CaptureFailure()
    {
        try
        {
            throw new InvalidOperationException("Authorization: Bearer header-credential literal%2Btest%2Fkey");
        }
        catch (InvalidOperationException ex)
        {
            return ex;
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class TestSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
