using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;
using Serilog;
using Serilog.Events;
using Serilog.Parsing;

namespace SeaShelf.Infrastructure;

public sealed class SerilogAppLogger : IAppLogger, IDisposable
{
    private readonly ILogger logger;
    private readonly LogRedactor redactor;
    private readonly TimeProvider clock;
    private readonly bool ownsLogger;
    private readonly MessageTemplateParser parser = new();

    public SerilogAppLogger(ILogger logger, LogRedactor redactor, TimeProvider? clock = null)
        : this(logger, redactor, clock ?? TimeProvider.System, ownsLogger: false)
    {
    }

    private SerilogAppLogger(ILogger logger, LogRedactor redactor, TimeProvider clock, bool ownsLogger)
    {
        this.logger = logger;
        this.redactor = redactor;
        this.clock = clock;
        this.ownsLogger = ownsLogger;
    }

    public static SerilogAppLogger CreateFileLogger(IAppPaths paths, LoggingSettings settings, LogRedactor redactor)
    {
        var level = Enum.TryParse<LogEventLevel>(settings.MinimumLevel, ignoreCase: true, out var parsed) &&
            Enum.IsDefined(parsed) ? parsed : LogEventLevel.Information;
        var logger = new LoggerConfiguration()
            .MinimumLevel.Is(level)
            .Enrich.WithProperty("SourceContext", "SeaShelf")
            .WriteTo.File(Path.Combine(paths.LogsDirectory, "seashelf-.log"),
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext} {Message:lj}{NewLine}{ErrorDetail:l}",
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: null,
                retainedFileTimeLimit: TimeSpan.FromDays(settings.RetainDays > 0 ? settings.RetainDays : 30),
                fileSizeLimitBytes: null,
                shared: true)
            .CreateLogger();
        return new SerilogAppLogger(logger, redactor, TimeProvider.System, ownsLogger: true);
    }

    public void Info(string template, params object?[] args) => Write(LogEventLevel.Information, null, template, args);

    public void Warn(string template, params object?[] args) => Write(LogEventLevel.Warning, null, template, args);

    public void Error(Exception ex, string template, params object?[] args) => Write(LogEventLevel.Error, ex, template, args);

    public void Dispose()
    {
        if (ownsLogger && logger is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private void Write(LogEventLevel level, Exception? exception, string template, object?[] args)
    {
        if (!logger.IsEnabled(level))
        {
            return;
        }

        var placeholders = parser.Parse(template).Tokens.OfType<PropertyToken>().ToArray();
        var values = new object?[args.Length];
        for (var index = 0; index < args.Length; index++)
        {
            var name = index < placeholders.Length ? placeholders[index].PropertyName : string.Empty;
            values[index] = redactor.CleanArgument(name, args[index]);
        }

        var cleanTemplate = redactor.Clean(template)!;
        // Redaction can remove placeholders. Drop their original bindings before passing the template to a sink.
        logger.BindMessageTemplate(cleanTemplate, cleanTemplate == template ? values : [], out var message, out var properties);
        var safeProperties = properties?.ToList() ?? [];
        if (exception is not null)
        {
            safeProperties.RemoveAll(property => property.Name == "ErrorDetail");
            safeProperties.Add(new LogEventProperty("ErrorDetail", new ScalarValue(redactor.Clean(exception.ToString()))));
        }

        logger.Write(new LogEvent(clock.GetLocalNow(), level, null, message ?? parser.Parse(string.Empty), safeProperties));
    }
}
